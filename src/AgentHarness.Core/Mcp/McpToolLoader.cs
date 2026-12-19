using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Mcp;

/// <summary>
/// MCP 客户端工厂：Web 宿主用共享连接宿主实现它，使多个智能体档案复用同一服务器进程；
/// CLI / 自测不传工厂时，每个工具集独占一个连接。
/// </summary>
public interface IMcpClientFactory
{
    Task<McpClient> AcquireAsync(McpServerConfig config, IHarnessLogger logger, CancellationToken cancellationToken);

    ValueTask ReleaseAsync(McpClient client, CancellationToken cancellationToken = default);
}

/// <summary>MCP 工具集：把远端 MCP 工具适配成本地 <see cref="AITool"/>，并持有客户端生命周期。</summary>
public sealed class McpToolset : IAsyncDisposable
{
    private readonly Dictionary<string, string> _remoteNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<McpClient, ValueTask>? _release;

    public McpToolset(McpClient client, IReadOnlyList<AITool> tools, Func<McpClient, ValueTask>? release = null)
    {
        this.Client = client;
        this.Tools = tools;
        this._release = release;
    }

    public McpClient Client { get; }

    public IReadOnlyList<AITool> Tools { get; }

    public string ServerName => this.Client.ServerName;

    public McpConnectionState State => this.Client.State;

    public int ToolCount => this.Client.ToolCount;

    public string? LastError => this.Client.LastError;

    public string RemoteToolName(string exposedName)
        => this._remoteNames.TryGetValue(exposedName, out string? remote) ? remote : exposedName;

    internal void Map(string exposedName, string remoteName) => this._remoteNames[exposedName] = remoteName;

    public ValueTask DisposeAsync()
        => this._release is null ? this.Client.DisposeAsync() : this._release(this.Client);
}

/// <summary>连接 MCP 服务器并把其工具 / 资源 / 提示词转换成 AITool。</summary>
public static class McpToolLoader
{
    public static async Task<McpToolset> LoadAsync(
        McpServerConfig config,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default,
        IMcpClientFactory? clientFactory = null)
    {
        logger ??= new ConsoleHarnessLogger();
        McpClient client = clientFactory is null
            ? await McpClient.ConnectAsync(config, logger, cancellationToken).ConfigureAwait(false)
            : await clientFactory.AcquireAsync(config, logger, cancellationToken).ConfigureAwait(false);

        try
        {
            IReadOnlyList<McpToolInfo> infos = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            var tools = new List<AITool>();
            Func<McpClient, ValueTask>? release = clientFactory is null
                ? null
                : current => clientFactory.ReleaseAsync(current);
            var toolset = new McpToolset(client, tools, release);
            var exposedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int skipped = 0;
            int renamed = 0;

            foreach (McpToolInfo info in infos)
            {
                if (!IsToolSelected(info.Name, config))
                {
                    skipped++;
                    continue;
                }

                string exposedName = ExposedName(config.Name, info.Name);
                if (!exposedNames.Add(exposedName))
                {
                    // 同一服务器内 sanitize 后重名：加序号保证工具名唯一，远端名仍按映射调用。
                    string baseName = exposedName;
                    int suffix = 2;
                    while (!exposedNames.Add(exposedName = $"{baseName}_{suffix}"))
                    {
                        suffix++;
                    }

                    renamed++;
                }

                toolset.Map(exposedName, info.Name);

                tools.Add(new AIFunction(
                    exposedName,
                    info.Description ?? $"{config.Name} MCP 工具 {info.Name}",
                    info.InputSchema ?? JsonSchemaFactory.EmptyObjectSchema,
                    (arguments, token) => CallAsync(client, info.Name, arguments, token),
                    config.RequireApproval,
                    "mcp"));
            }

            if (config.ExposeResourcesAsTools)
            {
                tools.AddRange(await CreateResourceToolsAsync(client, config, logger, cancellationToken).ConfigureAwait(false));
            }

            if (config.ExposePromptsAsTools)
            {
                tools.AddRange(await CreatePromptToolsAsync(client, config, logger, cancellationToken).ConfigureAwait(false));
            }

            logger.Info(
                "mcp",
                $"'{config.Name}' 提供 {tools.Count} 个可用工具" +
                (skipped > 0 ? $"（白/黑名单跳过 {skipped} 个）" : " ") +
                (renamed > 0 ? $"（{renamed} 个重名工具已加序号）" : string.Empty) +
                $"{string.Join(", ", tools.Select(t => t.Name))}");
            return toolset;
        }
        catch
        {
            if (clientFactory is null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await clientFactory.ReleaseAsync(client).ConfigureAwait(false);
            }

            throw;
        }
    }

    internal static bool IsToolSelected(string remoteName, McpServerConfig config)
    {
        if ((config.ToolDeny ?? []).Any(pattern => ApprovalRuleSet.GlobMatch(remoteName, pattern)))
        {
            return false;
        }

        List<string> allow = config.ToolAllow ?? [];
        return allow.Count == 0 || allow.Any(pattern => ApprovalRuleSet.GlobMatch(remoteName, pattern));
    }

    private static async Task<IReadOnlyList<AITool>> CreateResourceToolsAsync(
        McpClient client,
        McpServerConfig config,
        IHarnessLogger logger,
        CancellationToken cancellationToken)
    {
        var tools = new List<AITool>();
        IReadOnlyList<(string Uri, string? Name, string? Description)> resources;

        try
        {
            resources = await client.ListResourcesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            logger.Warn("mcp", $"读取 '{config.Name}' 资源列表失败，无法暴露资源工具：{ex.Message}");
            return tools;
        }

        foreach ((string uri, string? name, string? description) in resources)
        {
            string exposedName = Sanitize($"{config.Name}__resource__{name ?? ShortName(uri)}");
            string fixedUri = uri;
            tools.Add(new AIFunction(
                exposedName,
                description ?? $"读取 MCP 资源 {uri}（{config.Name}）",
                JsonSchemaFactory.EmptyObjectSchema,
                async (_, token) =>
                {
                    string text = await client.ReadResourceAsync(fixedUri, token).ConfigureAwait(false);
                    return text;
                },
                config.RequireApproval,
                "mcp"));
        }

        return tools;
    }

    private static async Task<IReadOnlyList<AITool>> CreatePromptToolsAsync(
        McpClient client,
        McpServerConfig config,
        IHarnessLogger logger,
        CancellationToken cancellationToken)
    {
        var tools = new List<AITool>();
        IReadOnlyList<(string Name, string? Description)> prompts;

        try
        {
            prompts = await client.ListPromptsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            logger.Warn("mcp", $"读取 '{config.Name}' 提示词列表失败，无法暴露提示词工具：{ex.Message}");
            return tools;
        }

        JsonElement schema = JsonSchemaFactory.Parse("""
            {
              "type": "object",
              "properties": {
                "arguments": {
                  "type": "string",
                  "description": "提示词参数，JSON 对象字符串；无参数时留空。"
                }
              }
            }
            """);

        foreach ((string name, string? description) in prompts)
        {
            string exposedName = Sanitize($"{config.Name}__prompt__{name}");
            string promptName = name;
            tools.Add(new AIFunction(
                exposedName,
                description ?? $"渲染 MCP 提示词 {name}（{config.Name}）",
                schema,
                async (arguments, token) =>
                {
                    Dictionary<string, string> values = ParsePromptArguments(arguments);
                    string text = await client.GetPromptAsync(promptName, values, token).ConfigureAwait(false);
                    return text;
                },
                config.RequireApproval,
                "mcp"));
        }

        return tools;
    }

    private static Dictionary<string, string> ParsePromptArguments(AIFunctionArguments arguments)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!arguments.TryGetValue("arguments", out object? raw) || raw is null)
        {
            return result;
        }

        string json = raw switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonElement element => element.GetRawText(),
            string text => text,
            _ => string.Empty,
        };

        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    result[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? string.Empty
                        : property.Value.GetRawText();
                }
            }
        }
        catch (JsonException)
        {
            // 参数不是合法 JSON 时忽略，按无参数渲染。
        }

        return result;
    }

    private static string ShortName(string uri)
    {
        string trimmed = uri.TrimEnd('/');
        int index = trimmed.LastIndexOfAny(['/', ':']);
        return index >= 0 && index + 1 < trimmed.Length ? trimmed[(index + 1)..] : trimmed;
    }

    private static async ValueTask<object?> CallAsync(
        McpClient client,
        string remoteName,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        JsonElement payload = arguments.Raw.ValueKind == JsonValueKind.Object
            ? arguments.Raw
            : JsonDocument.Parse("{}").RootElement;

        McpToolResult result = await client.CallToolAsync(remoteName, payload, cancellationToken).ConfigureAwait(false);
        if (result.IsError)
        {
            throw new InvalidOperationException(result.Text);
        }

        return result.Text;
    }

    /// <summary>
    /// 远端工具在智能体里的暴露名：{server}__{tool}，非字母数字下划线短横线替换为下划线。
    /// 管理页展示与运行时注册共用，保证“页面看到的工具名”就是“模型可调用的工具名”。
    /// </summary>
    public static string ExposedName(string serverName, string remoteToolName)
        => Sanitize($"{serverName}__{remoteToolName}");

    private static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        }

        return sb.ToString();
    }
}
