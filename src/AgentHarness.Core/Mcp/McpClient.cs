using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Mcp;

/// <summary>MCP 服务器配置。支持 stdio 子进程与 Streamable HTTP 两种传输。</summary>
public sealed class McpServerConfig
{
    public string Name { get; set; } = "mcp";

    /// <summary>stdio | http。</summary>
    public string Transport { get; set; } = "stdio";

    public string Command { get; set; } = "dotnet";

    public List<string> Args { get; set; } = [];

    public Dictionary<string, string> Env { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>HTTP 传输的端点（Streamable HTTP）。</summary>
    public string Url { get; set; } = string.Empty;

    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Enabled { get; set; } = true;

    /// <summary>该服务器的工具是否需要人工审批（默认否，仅当工具本身有副作用时建议开启）。</summary>
    public bool RequireApproval { get; set; }

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>启动失败时是否让整个 harness 启动失败（默认否：降级并告警）。</summary>
    public bool Required { get; set; }

    /// <summary>工具白名单（名称模式，匹配远端工具名）；为空表示不限制。</summary>
    public List<string> ToolAllow { get; set; } = [];

    /// <summary>工具黑名单（名称模式）。</summary>
    public List<string> ToolDeny { get; set; } = [];

    /// <summary>把 MCP 资源适配成 Agent 工具（{server}__resource__*）。</summary>
    public bool ExposeResourcesAsTools { get; set; }

    /// <summary>把 MCP 提示词适配成 Agent 工具（{server}__prompt__*）。</summary>
    public bool ExposePromptsAsTools { get; set; }

    public bool IsHttp => string.Equals(this.Transport, "http", StringComparison.OrdinalIgnoreCase);
}

public sealed record McpToolInfo(string Name, string? Description, JsonElement? InputSchema);

public sealed record McpToolResult(string Text, bool IsError);

/// <summary>
/// 极简 MCP 客户端（JSON-RPC 2.0），实现 initialize / tools / resources / prompts。
/// 传输层可替换：stdio（换行分隔）与 Streamable HTTP（JSON / SSE 响应）。
/// 对应 agent-framework 的 Microsoft.Agents.AI.Mcp。
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    private readonly McpServerConfig _config;
    private readonly IHarnessLogger _logger;
    private readonly IMcpTransport _transport;

    private McpClient(McpServerConfig config, IMcpTransport transport, IHarnessLogger logger)
    {
        this._config = config;
        this._transport = transport;
        this._logger = logger;
    }

    public string ServerName => this._config.Name;

    public string? ServerNameFromServer { get; private set; }

    public string? ServerVersion { get; private set; }

    public string? ProtocolVersion { get; private set; }

    public bool IsAlive => this._transport.IsAlive;

    public static async Task<McpClient> ConnectAsync(McpServerConfig config, IHarnessLogger? logger = null, CancellationToken cancellationToken = default)
    {
        logger ??= new ConsoleHarnessLogger();
        if (!McpTransportRegistry.TryGet(config.Transport, out IMcpTransportFactory factory))
        {
            string available = string.Join(" / ", McpTransportRegistry.List().Select(item => item.Name));
            throw new InvalidOperationException(
                $"未知的 MCP 传输 '{config.Transport}'（可用：{available}）。可通过插件注册自定义传输。");
        }

        IMcpTransport transport = await factory
            .CreateAsync(config, logger, cancellationToken)
            .ConfigureAwait(false);

        var client = new McpClient(config, transport, logger);
        try
        {
            await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this._transport.SendRequestAsync(
            "initialize",
            new
            {
                protocolVersion = "2024-11-05",
                capabilities = new
                {
                    roots = new { listChanged = false },
                    sampling = new { },
                },
                clientInfo = new { name = "AgentHarness", version = "1.0.0" },
            },
            cancellationToken).ConfigureAwait(false);

        this.ProtocolVersion = GetString(result, "protocolVersion");
        if (result.TryGetProperty("serverInfo", out JsonElement serverInfo))
        {
            this.ServerNameFromServer = GetString(serverInfo, "name");
            this.ServerVersion = GetString(serverInfo, "version");
        }

        await this._transport.SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
        this._logger.Info(
            "mcp",
            $"已连接 '{this._config.Name}'（{this._config.Transport}，{this.ServerNameFromServer} {this.ServerVersion}，协议 {this.ProtocolVersion}）");
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this._transport.SendRequestAsync("tools/list", new { }, cancellationToken).ConfigureAwait(false);
        var tools = new List<McpToolInfo>();

        if (result.TryGetProperty("tools", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                string name = GetString(item, "name") ?? string.Empty;
                if (name.Length == 0)
                {
                    continue;
                }

                JsonElement? schema = item.TryGetProperty("inputSchema", out JsonElement inputSchema) &&
                                      inputSchema.ValueKind == JsonValueKind.Object
                    ? inputSchema.Clone()
                    : null;

                tools.Add(new McpToolInfo(name, GetString(item, "description"), schema));
            }
        }

        return tools;
    }

    public async Task<McpToolResult> CallToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        object argumentsObject = arguments.ValueKind == JsonValueKind.Object
            ? arguments
            : new Dictionary<string, object?>();

        JsonElement result = await this._transport.SendRequestAsync(
            "tools/call",
            new { name = toolName, arguments = argumentsObject },
            cancellationToken).ConfigureAwait(false);

        var text = new StringBuilder();
        if (result.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in content.EnumerateArray())
            {
                string type = GetString(item, "type") ?? "text";
                if (type == "text")
                {
                    text.AppendLine(GetString(item, "text"));
                }
                else if (type == "resource" && item.TryGetProperty("resource", out JsonElement resource))
                {
                    text.AppendLine(GetString(resource, "text") ?? $"[resource {GetString(resource, "uri")}]");
                }
                else
                {
                    text.AppendLine(item.GetRawText());
                }
            }
        }
        else
        {
            text.AppendLine(result.GetRawText());
        }

        bool isError = result.TryGetProperty("isError", out JsonElement errorFlag) && errorFlag.ValueKind == JsonValueKind.True;
        return new McpToolResult(text.ToString().TrimEnd(), isError);
    }

    public async Task<IReadOnlyList<(string Uri, string? Name, string? Description)>> ListResourcesAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this._transport.SendRequestAsync("resources/list", new { }, cancellationToken).ConfigureAwait(false);
        var resources = new List<(string, string?, string?)>();

        if (result.TryGetProperty("resources", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                string? uri = GetString(item, "uri");
                if (uri is not null)
                {
                    resources.Add((uri, GetString(item, "name"), GetString(item, "description")));
                }
            }
        }

        return resources;
    }

    public async Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default)
    {
        JsonElement result = await this._transport.SendRequestAsync("resources/read", new { uri }, cancellationToken).ConfigureAwait(false);
        var sb = new StringBuilder();
        if (result.TryGetProperty("contents", out JsonElement contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in contents.EnumerateArray())
            {
                string text = GetString(item, "text") ?? item.GetRawText();
                sb.AppendLine(text);
            }
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<IReadOnlyList<(string Name, string? Description)>> ListPromptsAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this._transport.SendRequestAsync("prompts/list", new { }, cancellationToken).ConfigureAwait(false);
        var prompts = new List<(string, string?)>();
        if (result.TryGetProperty("prompts", out JsonElement array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in array.EnumerateArray())
            {
                string? name = GetString(item, "name");
                if (name is not null)
                {
                    prompts.Add((name, GetString(item, "description")));
                }
            }
        }

        return prompts;
    }

    public async Task<string> GetPromptAsync(string name, Dictionary<string, string>? arguments = null, CancellationToken cancellationToken = default)
    {
        JsonElement result = await this._transport.SendRequestAsync(
            "prompts/get",
            new { name, arguments = arguments ?? new Dictionary<string, string>() },
            cancellationToken).ConfigureAwait(false);

        var sb = new StringBuilder();
        if (result.TryGetProperty("messages", out JsonElement messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement message in messages.EnumerateArray())
            {
                string role = GetString(message, "role") ?? "user";
                if (message.TryGetProperty("content", out JsonElement content))
                {
                    string text = content.ValueKind == JsonValueKind.Object
                        ? GetString(content, "text") ?? content.GetRawText()
                        : content.GetRawText();
                    sb.AppendLine($"[{role}] {text}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    public ValueTask DisposeAsync() => this._transport.DisposeAsync();

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(property, out JsonElement value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>MCP 传输通道：只负责 JSON-RPC 请求/通知的收发，协议语义由 McpClient 处理。</summary>
public interface IMcpTransport : IAsyncDisposable
{
    bool IsAlive { get; }

    Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken);

    Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken);
}

/// <summary>stdio 传输：子进程 + 换行分隔 JSON-RPC。</summary>
internal sealed class McpStdioTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly IHarnessLogger _logger;
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private long _nextId;

    private McpStdioTransport(McpServerConfig config, Process process, IHarnessLogger logger)
    {
        this._config = config;
        this._logger = logger;
        this._process = process;
        this._stdin = process.StandardInput;
        this._stdin.AutoFlush = true;
        this._stdoutLoop = Task.Run(this.ReadStdoutAsync);
        this._stderrLoop = Task.Run(this.ReadStderrAsync);
    }

    public bool IsAlive => !this._process.HasExited;

    public static Task<McpStdioTransport> StartAsync(McpServerConfig config, IHarnessLogger logger)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = config.Command,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (string argument in config.Args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (KeyValuePair<string, string> variable in config.Env)
        {
            startInfo.Environment[variable.Key] = ExpandEnvironment(variable.Value);
        }

        logger.Info("mcp", $"启动 MCP 服务器 '{config.Name}'：{config.Command} {string.Join(' ', config.Args)}");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            throw new InvalidOperationException($"无法启动 MCP 服务器 '{config.Name}'。");
        }

        return Task.FromResult(new McpStdioTransport(config, process, logger));
    }

    public async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        long id = Interlocked.Increment(ref this._nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (this._pending)
        {
            this._pending[id] = completion;
        }

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };

        if (parameters is not null)
        {
            message["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        try
        {
            await this.WriteLineAsync(message.ToJsonString(), cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(this._config.TimeoutSeconds));

            using (timeoutCts.Token.Register(() => completion.TrySetCanceled(timeoutCts.Token)))
            {
                try
                {
                    return await completion.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"MCP 请求 '{method}' 超时（{this._config.TimeoutSeconds}s，服务器 '{this._config.Name}'）。");
                }
            }
        }
        finally
        {
            lock (this._pending)
            {
                this._pending.Remove(id);
            }
        }
    }

    public async Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (parameters is not null)
        {
            message["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        await this.WriteLineAsync(message.ToJsonString(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        this._disposeCts.Cancel();

        lock (this._pending)
        {
            foreach (TaskCompletionSource<JsonElement> pending in this._pending.Values)
            {
                pending.TrySetException(new ObjectDisposedException($"MCP 服务器 '{this._config.Name}' 已关闭。"));
            }

            this._pending.Clear();
        }

        try
        {
            if (!this._process.HasExited)
            {
                this._process.StandardInput.Close();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await this._process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    this._process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException)
        {
            this._logger.Debug("mcp", $"关闭 MCP 服务器 '{this._config.Name}' 时出现异常：{ex.Message}");
        }

        try
        {
            await Task.WhenAll(this._stdoutLoop, this._stderrLoop).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 读取循环未及时结束，进程已终止，忽略。
        }
        catch (OperationCanceledException)
        {
            // 忽略关闭期间的取消。
        }

        this._process.Dispose();
        this._writeLock.Dispose();
        this._disposeCts.Dispose();
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        await this._writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await this._stdin.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await this._stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this._writeLock.Release();
        }
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            while (!this._disposeCts.IsCancellationRequested)
            {
                string? line = await this._process.StandardOutput
                    .ReadLineAsync(this._disposeCts.Token)
                    .ConfigureAwait(false);

                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                this.HandleLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭。
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            this._logger.Debug("mcp", $"读取 '{this._config.Name}' 输出结束：{ex.Message}");
        }
        finally
        {
            this.FailPendingRequests(new InvalidOperationException($"MCP 服务器 '{this._config.Name}' 的连接已关闭。"));
        }
    }

    private void HandleLine(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            // 某些服务器会把日志写到 stdout，忽略非 JSON 行。
            this._logger.Debug("mcp", $"忽略非 JSON 行（{this._config.Name}）：{Truncate(line, 200)}");
            return;
        }

        using (document)
        {
            JsonElement root = document.RootElement;

            // 服务器发来的请求（如 sampling/createMessage）：简单拒绝，避免挂起。
            if (root.TryGetProperty("method", out JsonElement methodElement) &&
                root.TryGetProperty("id", out JsonElement requestId) &&
                requestId.ValueKind == JsonValueKind.Number)
            {
                string? method = methodElement.GetString();
                this._logger.Debug("mcp", $"服务器请求 {method}，暂不支持，返回错误。");
                _ = this.WriteLineAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = requestId.GetInt64(),
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32601,
                            ["message"] = $"AgentHarness 不支持服务器发起的 {method} 请求。",
                        },
                    }.ToJsonString(),
                    this._disposeCts.Token);
                return;
            }

            if (!root.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.Number)
            {
                return;
            }

            long id = idElement.GetInt64();
            TaskCompletionSource<JsonElement>? completion;
            lock (this._pending)
            {
                this._pending.TryGetValue(id, out completion);
            }

            if (completion is null)
            {
                return;
            }

            if (root.TryGetProperty("error", out JsonElement error))
            {
                string message = McpJson.GetString(error, "message") ?? error.GetRawText();
                completion.TrySetException(new InvalidOperationException($"MCP 错误：{message}"));
            }
            else if (root.TryGetProperty("result", out JsonElement result))
            {
                completion.TrySetResult(result.Clone());
            }
            else
            {
                completion.TrySetResult(JsonDocument.Parse("{}").RootElement.Clone());
            }
        }
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            while (!this._disposeCts.IsCancellationRequested)
            {
                string? line = await this._process.StandardError.ReadLineAsync(this._disposeCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                this._logger.Debug("mcp:" + this._config.Name, line);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭。
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 进程结束。
        }
    }

    private void FailPendingRequests(Exception exception)
    {
        lock (this._pending)
        {
            foreach (TaskCompletionSource<JsonElement> pending in this._pending.Values)
            {
                pending.TrySetException(exception);
            }

            this._pending.Clear();
        }
    }

    private static string ExpandEnvironment(string value)
    {
        if (!value.Contains("${", StringComparison.Ordinal))
        {
            return value;
        }

        return System.Text.RegularExpressions.Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match =>
            Environment.GetEnvironmentVariable(match.Groups[1].Value) ?? string.Empty);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

/// <summary>
/// Streamable HTTP 传输：JSON-RPC over POST，兼容 application/json 与 text/event-stream 两种响应。
/// 会话 ID 通过 Mcp-Session-Id 头维护。
/// </summary>
internal sealed class McpHttpTransport : IMcpTransport
{
    private readonly McpServerConfig _config;
    private readonly IHarnessLogger _logger;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _sessionId;
    private long _nextId;

    public McpHttpTransport(McpServerConfig config, IHarnessLogger logger)
    {
        this._config = config;
        this._logger = logger;
        this._httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 5, 3600)),
        };
    }

    public bool IsAlive => true;

    public async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        long id = Interlocked.Increment(ref this._nextId);
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };

        if (parameters is not null)
        {
            message["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        JsonElement response = await this.PostAsync(message.ToJsonString(), expectResponse: true, cancellationToken).ConfigureAwait(false);
        if (response.TryGetProperty("error", out JsonElement error))
        {
            string messageText = McpJson.GetString(error, "message") ?? error.GetRawText();
            throw new InvalidOperationException($"MCP 错误：{messageText}");
        }

        return response.TryGetProperty("result", out JsonElement result) ? result.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
    }

    public async Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (parameters is not null)
        {
            message["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        await this.PostAsync(message.ToJsonString(), expectResponse: false, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        this._httpClient.Dispose();
        this._gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<JsonElement> PostAsync(string json, bool expectResponse, CancellationToken cancellationToken)
    {
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, this._config.Url)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

            foreach (KeyValuePair<string, string> header in this._config.Headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (!string.IsNullOrEmpty(this._sessionId))
            {
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", this._sessionId);
            }

            using HttpResponseMessage response = await this._httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string>? values))
            {
                this._sessionId = values.FirstOrDefault() ?? this._sessionId;
            }

            if (!response.IsSuccessStatusCode)
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"MCP HTTP 请求失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}（{Truncate(body, 300)}）");
            }

            if (!expectResponse)
            {
                return JsonDocument.Parse("{}").RootElement.Clone();
            }

            string mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/json";
            if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return await this.ReadSseResponseAsync(response, cancellationToken).ConfigureAwait(false);
            }

            string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(content))
            {
                return JsonDocument.Parse("{}").RootElement.Clone();
            }

            using JsonDocument document = JsonDocument.Parse(content);
            return document.RootElement.Clone();
        }
        finally
        {
            this._gate.Release();
        }
    }

    private async Task<JsonElement> ReadSseResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string payload = line[5..].Trim();
            if (payload.Length == 0)
            {
                continue;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
                {
                    return root.Clone();
                }
            }
            catch (JsonException)
            {
                this._logger.Debug("mcp", $"忽略非 JSON 的 SSE 数据（{this._config.Name}）：{Truncate(payload, 200)}");
            }
        }

        throw new InvalidOperationException($"MCP HTTP 服务器 '{this._config.Name}' 未返回 JSON-RPC 响应。");
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

internal static class McpJson
{
    public static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(property, out JsonElement value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
