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

    /// <summary>stdio 子进程工作目录；为空时继承宿主进程目录。必须是已存在的目录。</summary>
    public string Cwd { get; set; } = string.Empty;

    /// <summary>说明/禁用原因（只用于展示，不参与连接）。</summary>
    public string? Description { get; set; }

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

    /// <summary>进程意外退出后是否自动重连（指数退避，有上限）。</summary>
    public bool ReconnectEnabled { get; set; } = true;

    /// <summary>最多重连次数；每次失败后等待时间翻倍。</summary>
    public int MaxReconnectAttempts { get; set; } = 5;

    /// <summary>首次重连等待毫秒数。</summary>
    public int ReconnectBaseDelayMs { get; set; } = 1000;

    /// <summary>单次重连等待上限毫秒数。</summary>
    public int ReconnectMaxDelayMs { get; set; } = 30000;

    /// <summary>单次工具调用返回内容的最大字符数，超出截断并标注。</summary>
    public int MaxOutputChars { get; set; } = 100000;

    public bool IsHttp => string.Equals(this.Transport, "http", StringComparison.OrdinalIgnoreCase);

    /// <summary>连接前校验命令/参数/目录，避免把非法配置交给 Process.Start。</summary>
    public void ValidateForConnect()
    {
        if (string.IsNullOrWhiteSpace(this.Name))
        {
            throw new InvalidOperationException("MCP 服务器名称不能为空。");
        }

        if (this.IsHttp)
        {
            if (!Uri.TryCreate(this.Url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"MCP 服务器 '{this.Name}' 的 URL 必须是 http/https 绝对地址。");
            }

            return;
        }

        if (!string.Equals(this.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"MCP 服务器 '{this.Name}' 的传输方式 '{this.Transport}' 不是 stdio/http。");
        }

        if (string.IsNullOrWhiteSpace(this.Command))
        {
            throw new InvalidOperationException($"MCP 服务器 '{this.Name}' 缺少启动命令。");
        }

        McpCommandValidator.ValidateToken(this.Command, this.Name, "command");
        if (this.Args.Count > McpCommandValidator.MaxArgs)
        {
            throw new InvalidOperationException($"MCP 服务器 '{this.Name}' 的参数过多（最多 {McpCommandValidator.MaxArgs} 个）。");
        }

        foreach (string argument in this.Args)
        {
            McpCommandValidator.ValidateToken(argument, this.Name, "args");
        }

        if (!string.IsNullOrWhiteSpace(this.Cwd))
        {
            if (!Directory.Exists(this.Cwd))
            {
                throw new InvalidOperationException($"MCP 服务器 '{this.Name}' 的工作目录不存在：{this.Cwd}");
            }
        }

        if (this.TimeoutSeconds is < 1 or > 3600)
        {
            throw new InvalidOperationException($"MCP 服务器 '{this.Name}' 的 timeoutSeconds 必须在 1-3600 之间。");
        }
    }
}

/// <summary>stdio 命令与参数的安全边界：进程不经过 shell，仍然拒绝换行/NUL 与 shell 拼接形式。</summary>
public static class McpCommandValidator
{
    public const int MaxArgs = 128;
    public const int MaxTokenChars = 8192;

    private static readonly HashSet<string> ShellCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe",
    };

    public static void ValidateToken(string? value, string serverName, string field)
    {
        if (value is null)
        {
            throw new InvalidOperationException($"MCP 服务器 '{serverName}' 的 {field} 不能为 null。");
        }

        if (value.Contains('\0') || value.Contains('\r') || value.Contains('\n'))
        {
            throw new InvalidOperationException($"MCP 服务器 '{serverName}' 的 {field} 不能包含换行或 NUL 字符。");
        }

        if (value.Length > MaxTokenChars)
        {
            throw new InvalidOperationException($"MCP 服务器 '{serverName}' 的 {field} 过长（最多 {MaxTokenChars} 字符）。");
        }
    }

    /// <summary>
    /// 拒绝“sh -c / cmd /c / powershell -Command”这类字符串拼接启动方式；
    /// 正常可执行文件 + 分离参数不受影响。
    /// </summary>
    public static void RejectShellWrapping(string command, IEnumerable<string> args, string serverName)
    {
        string fileName = Path.GetFileName(command.Trim());
        if (!ShellCommands.Contains(fileName) && !ShellCommands.Contains(command.Trim()))
        {
            return;
        }

        foreach (string argument in args)
        {
            string token = argument.Trim();
            if (token is "-c" or "/c" or "/C" or "-Command" or "-command" or "/Command" or "/command")
            {
                throw new InvalidOperationException(
                    $"MCP 服务器 '{serverName}' 禁止通过 shell 拼接命令；请把可执行文件与参数分开配置。");
            }
        }
    }
}

public enum McpConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Failed,
    Disposed,
}

public sealed record McpToolInfo(string Name, string? Description, JsonElement? InputSchema);

public sealed record McpToolResult(string Text, bool IsError);

/// <summary>MCP 连接不可用（进程退出、握手失败、重连耗尽）。消息已包含服务器名与最近 stderr。</summary>
public sealed class McpConnectionException : Exception
{
    public McpConnectionException(string serverName, string message, Exception? inner = null)
        : base(message, inner) => this.ServerName = serverName;

    public string ServerName { get; }
}

/// <summary>
/// MCP 客户端（JSON-RPC 2.0），实现 initialize / tools / resources / prompts。
/// 传输层可替换：stdio（换行分隔）与 Streamable HTTP（JSON / SSE 响应）。
/// 连接生命周期由本对象负责：握手、进程退出检测、指数退避重连与状态上报。
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    private readonly McpServerConfig _config;
    private readonly IHarnessLogger _logger;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _reconnectLock = new();
    private IMcpTransport? _transport;
    private Task? _reconnectTask;
    private int _toolCount;
    private IReadOnlyList<McpToolInfo> _tools = [];
    private int _disposed;
    private int _reconnectAttempts;
    private DateTimeOffset _retryAfter;

    private McpClient(McpServerConfig config, IHarnessLogger logger)
    {
        this._config = config;
        this._logger = logger;
    }

    public string ServerName => this._config.Name;

    public string? ServerNameFromServer { get; private set; }

    public string? ServerVersion { get; private set; }

    public string? ProtocolVersion { get; private set; }

    public McpConnectionState State { get; private set; } = McpConnectionState.Disconnected;

    public bool IsAlive => this.State == McpConnectionState.Connected && this._transport?.IsAlive == true;

    public string? LastError { get; private set; }

    public DateTimeOffset? LastConnectedAt { get; private set; }

    public int ReconnectAttempts => Volatile.Read(ref this._reconnectAttempts);

    public int ToolCount => Volatile.Read(ref this._toolCount);

    /// <summary>最近一次 tools/list 的完整结果（管理页展示名称/说明/参数 schema）。</summary>
    public IReadOnlyList<McpToolInfo> Tools => Volatile.Read(ref this._tools);

    /// <summary>最近一次成功同步工具清单的时间。</summary>
    public DateTimeOffset? ToolsFetchedAt { get; private set; }

    /// <summary>stdio 子进程 PID（HTTP 传输为 null），用于诊断与管理页排查。</summary>
    public int? ProcessId => (this._transport as McpStdioTransport)?.ProcessId;

    /// <summary>最近捕获的 stderr（有上限），用于诊断启动失败与崩溃。</summary>
    public string? LastStderr => this._transport?.LastError;

    public static async Task<McpClient> ConnectAsync(McpServerConfig config, IHarnessLogger? logger = null, CancellationToken cancellationToken = default)
    {
        logger ??= new ConsoleHarnessLogger();
        if (!McpTransportRegistry.TryGet(config.Transport, out IMcpTransportFactory factory))
        {
            string available = string.Join(" / ", McpTransportRegistry.List().Select(item => item.Name));
            throw new InvalidOperationException(
                $"未知的 MCP 传输 '{config.Transport}'（可用：{available}）。可通过插件注册自定义传输。");
        }

        config.ValidateForConnect();

        var client = new McpClient(config, logger);
        try
        {
            await client.ConnectTransportAsync(factory, isReconnect: false, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }    /// <summary>确保连接可用；连接已断开时先尝试一次同步重连，失败则交给后台退避重连并抛出可读错误。</summary>
    public async Task EnsureConnectedAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this._disposed) == 1, this);
        if (this.IsAlive)
        {
            return;
        }

        if (this.State == McpConnectionState.Failed && this._retryAfter > DateTimeOffset.UtcNow)
        {
            throw new McpConnectionException(
                this.ServerName,
                $"MCP 服务器 '{this.ServerName}' 重连已耗尽，将在 {Math.Max(1, (int)(this._retryAfter - DateTimeOffset.UtcNow).TotalSeconds)} 秒后允许再次尝试；" +
                "可在管理页测试连接或停用/启用立即恢复。");
        }

        await this._connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this.IsAlive)
            {
                return;
            }

            if (!McpTransportRegistry.TryGet(this._config.Transport, out IMcpTransportFactory factory))
            {
                throw new McpConnectionException(this.ServerName, $"MCP 服务器 '{this.ServerName}' 的传输 '{this._config.Transport}' 未注册。");
            }

            try
            {
                bool isReconnect = this._transport is not null || this.LastConnectedAt is not null;
                await this.ConnectTransportAsync(factory, isReconnect, cancellationToken).ConfigureAwait(false);
            }
            catch (McpConnectionException)
            {
                this.ScheduleReconnect();
                throw;
            }
        }
        finally
        {
            this._connectGate.Release();
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
        => await this.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this.SendRequestAsync("tools/list", new { }, retryOnReconnect: true, cancellationToken)
            .ConfigureAwait(false);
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

        Volatile.Write(ref this._toolCount, tools.Count);
        this._tools = tools;
        this.ToolsFetchedAt = DateTimeOffset.UtcNow;
        return tools;
    }

    public async Task<McpToolResult> CallToolAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        object argumentsObject = arguments.ValueKind == JsonValueKind.Object
            ? arguments
            : new Dictionary<string, object?>();

        // 工具调用可能产生副作用，连接中断后不自动重放，避免重复执行。
        JsonElement result = await this.SendRequestAsync(
            "tools/call",
            new { name = toolName, arguments = argumentsObject },
            retryOnReconnect: false,
            cancellationToken).ConfigureAwait(false);

        int maxChars = Math.Clamp(this._config.MaxOutputChars, 1000, 10_000_000);
        var text = new StringBuilder();
        int remaining = maxChars;
        if (result.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in content.EnumerateArray())
            {
                if (remaining <= 0)
                {
                    break;
                }

                string type = GetString(item, "type") ?? "text";
                string chunk = type == "text"
                    ? GetString(item, "text") ?? string.Empty
                    : type == "resource" && item.TryGetProperty("resource", out JsonElement resource)
                        ? GetString(resource, "text") ?? $"[resource {GetString(resource, "uri")}]"
                        : item.GetRawText();
                remaining -= AppendLimited(text, chunk, remaining);
                text.AppendLine();
                remaining -= 1;
            }
        }
        else
        {
            AppendLimited(text, result.GetRawText(), remaining);
        }

        if (remaining <= 0)
        {
            text.AppendLine();
            text.Append("…（MCP 输出已截断，maxOutputChars=").Append(maxChars).Append("）");
        }

        bool isError = result.TryGetProperty("isError", out JsonElement errorFlag) && errorFlag.ValueKind == JsonValueKind.True;
        return new McpToolResult(text.ToString().TrimEnd(), isError);
    }

    public async Task<IReadOnlyList<(string Uri, string? Name, string? Description)>> ListResourcesAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this.SendRequestAsync("resources/list", new { }, retryOnReconnect: true, cancellationToken)
            .ConfigureAwait(false);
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
        JsonElement result = await this.SendRequestAsync("resources/read", new { uri }, retryOnReconnect: true, cancellationToken)
            .ConfigureAwait(false);
        int maxChars = Math.Clamp(this._config.MaxOutputChars, 1000, 10_000_000);
        var sb = new StringBuilder();
        int remaining = maxChars;
        if (result.TryGetProperty("contents", out JsonElement contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in contents.EnumerateArray())
            {
                if (remaining <= 0)
                {
                    break;
                }

                string text = GetString(item, "text") ?? item.GetRawText();
                remaining -= AppendLimited(sb, text, remaining);
                sb.AppendLine();
                remaining -= 1;
            }
        }

        if (remaining <= 0)
        {
            sb.AppendLine().Append("…（MCP 输出已截断，maxOutputChars=").Append(maxChars).Append("）");
        }

        return sb.ToString().TrimEnd();
    }

    public async Task<IReadOnlyList<(string Name, string? Description)>> ListPromptsAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await this.SendRequestAsync("prompts/list", new { }, retryOnReconnect: true, cancellationToken)
            .ConfigureAwait(false);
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
        JsonElement result = await this.SendRequestAsync(
            "prompts/get",
            new { name, arguments = arguments ?? new Dictionary<string, string>() },
            retryOnReconnect: true,
            cancellationToken).ConfigureAwait(false);

        int maxChars = Math.Clamp(this._config.MaxOutputChars, 1000, 10_000_000);
        var sb = new StringBuilder();
        int remaining = maxChars;
        if (result.TryGetProperty("messages", out JsonElement messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement message in messages.EnumerateArray())
            {
                if (remaining <= 0)
                {
                    break;
                }

                string role = GetString(message, "role") ?? "user";
                if (message.TryGetProperty("content", out JsonElement content))
                {
                    string text = content.ValueKind == JsonValueKind.Object
                        ? GetString(content, "text") ?? content.GetRawText()
                        : content.GetRawText();
                    remaining -= AppendLimited(sb, $"[{role}] {text}", remaining);
                    sb.AppendLine();
                    remaining -= 1;
                }
            }
        }

        if (remaining <= 0)
        {
            sb.AppendLine().Append("…（MCP 输出已截断，maxOutputChars=").Append(maxChars).Append("）");
        }

        return sb.ToString().TrimEnd();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        this.State = McpConnectionState.Disposed;
        this._disposeCts.Cancel();

        Task? reconnect;
        lock (this._reconnectLock)
        {
            reconnect = this._reconnectTask;
        }

        IMcpTransport? transport = this._transport;
        this._transport = null;
        if (transport is not null)
        {
            transport.Closed -= this.OnTransportClosed;
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        if (reconnect is not null)
        {
            try
            {
                await reconnect.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // 重连循环会在下一次等待时观察到取消信号；连接门闩交给 GC，避免后台任务释放时竞争。
            }
        }

        // 不在 Dispose 中释放 SemaphoreSlim/CancellationTokenSource：后台任务可能仍在等待，
        // 提前释放会产生 ObjectDisposedException；这些托管对象由 GC 回收即可。
    }

    private async Task ConnectTransportAsync(
        IMcpTransportFactory factory,
        bool isReconnect,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this._disposed) == 1, this);

        // 缺少必需环境变量时不拉起子进程：直接给出“缺少环境变量 X”，避免 stderr 里的无关报错掩盖根因。
        string? missingEnv = McpEnvironmentInspector.DescribeMissing(this._config);
        if (missingEnv is not null)
        {
            this.LastError = missingEnv;
            this.State = McpConnectionState.Failed;
            throw new McpConnectionException(this._config.Name, missingEnv);
        }

        this.State = isReconnect ? McpConnectionState.Reconnecting : McpConnectionState.Connecting;
        IMcpTransport? transport = null;
        try
        {
            transport = await factory.CreateAsync(this._config, this._logger, cancellationToken).ConfigureAwait(false);
            transport.Closed += this.OnTransportClosed;
            await this.InitializeTransportAsync(transport, cancellationToken).ConfigureAwait(false);

            IMcpTransport? previous = this._transport;
            this._transport = transport;
            if (previous is not null && !ReferenceEquals(previous, transport))
            {
                previous.Closed -= this.OnTransportClosed;
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            this.State = McpConnectionState.Connected;
            this.LastConnectedAt = DateTimeOffset.UtcNow;
            this.LastError = null;
            this._retryAfter = default;
            this._logger.Info(
                "mcp",
                (isReconnect ? "已重连" : "已连接") +
                $" '{this._config.Name}'（{this._config.Transport}，{this.ServerNameFromServer} {this.ServerVersion}，协议 {this.ProtocolVersion}）");
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref this._disposed) == 1)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (transport is not null)
            {
                transport.Closed -= this.OnTransportClosed;
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            string detail = this.BuildConnectionFailure(ex, transport);
            this.LastError = detail;
            this.State = McpConnectionState.Failed;
            throw new McpConnectionException(this._config.Name, detail, ex);
        }
    }

    private async Task InitializeTransportAsync(IMcpTransport transport, CancellationToken cancellationToken)
    {
        JsonElement result = await transport.SendRequestAsync(
            "initialize",
            new
            {
                protocolVersion = "2024-11-05",
                capabilities = new
                {
                    roots = new { listChanged = false },
                    sampling = new { },
                },
                clientInfo = new { name = "AgentHarness", version = "1.1.0" },
            },
            cancellationToken).ConfigureAwait(false);

        this.ProtocolVersion = GetString(result, "protocolVersion");
        if (result.TryGetProperty("serverInfo", out JsonElement serverInfo))
        {
            this.ServerNameFromServer = GetString(serverInfo, "name");
            this.ServerVersion = GetString(serverInfo, "version");
        }

        await transport.SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
    }

    private string BuildConnectionFailure(Exception ex, IMcpTransport? transport)
    {
        string stderr = transport?.LastError ?? string.Empty;
        string message = $"MCP 服务器 '{this._config.Name}' 连接失败：{ex.Message}";
        if (!string.IsNullOrWhiteSpace(stderr) && !message.Contains(stderr, StringComparison.Ordinal))
        {
            message += $"；stderr：{Truncate(stderr, 800)}";
        }

        return message;
    }

    private void OnTransportClosed(object? sender, McpTransportClosedEventArgs e)
    {
        if (Volatile.Read(ref this._disposed) == 1 || sender is not IMcpTransport transport ||
            !ReferenceEquals(transport, this._transport))
        {
            return;
        }

        this.LastError = e.Reason;
        this.State = McpConnectionState.Disconnected;
        bool willReconnect = this._config.ReconnectEnabled && this._config.MaxReconnectAttempts > 0;
        if (!willReconnect)
        {
            this._retryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
        }

        this._logger.Warn(
            "mcp",
            $"MCP 服务器 '{this._config.Name}' 连接已断开：{e.Reason}。" +
            (willReconnect ? "将按指数退避自动重连。" : "自动重连已关闭。"));
        this.ScheduleReconnect();
    }

    private void ScheduleReconnect()
    {
        if (!this._config.ReconnectEnabled || this._config.MaxReconnectAttempts <= 0 ||
            Volatile.Read(ref this._disposed) == 1)
        {
            this.State = McpConnectionState.Failed;
            return;
        }

        lock (this._reconnectLock)
        {
            if (this._reconnectTask is { IsCompleted: false })
            {
                return;
            }

            this._reconnectTask = Task.Run(() => this.ReconnectLoopAsync(this._disposeCts.Token));
        }
    }

    private async Task ReconnectLoopAsync(CancellationToken cancellationToken)
    {
        int maxAttempts = Math.Clamp(this._config.MaxReconnectAttempts, 1, 50);
        int baseDelay = Math.Clamp(this._config.ReconnectBaseDelayMs, 200, 60000);
        int maxDelay = Math.Clamp(this._config.ReconnectMaxDelayMs, baseDelay, 300000);
        int delay = baseDelay;
        int attempts = 0;

        while (!cancellationToken.IsCancellationRequested && attempts < maxAttempts)
        {
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            attempts++;
            Volatile.Write(ref this._reconnectAttempts, attempts);
            try
            {
                await this._connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (this.IsAlive)
                    {
                        return;
                    }

                    if (!McpTransportRegistry.TryGet(this._config.Transport, out IMcpTransportFactory factory))
                    {
                        return;
                    }

                    await this.ConnectTransportAsync(factory, isReconnect: true, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    this._connectGate.Release();
                }

                Volatile.Write(ref this._reconnectAttempts, 0);
                await this.SyncToolCountAsync(cancellationToken).ConfigureAwait(false);
                this._logger.Info("mcp", $"MCP 服务器 '{this._config.Name}' 第 {attempts} 次重连成功。");
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is McpConnectionException or TimeoutException or IOException or InvalidOperationException)
            {
                // 只在首次与最后一次记录 WARN，其余保持 DEBUG，避免进程崩溃时日志刷屏。
                string message = $"MCP 服务器 '{this._config.Name}' 第 {attempts}/{maxAttempts} 次重连失败：{ex.Message}";
                if (attempts == 1 || attempts >= maxAttempts)
                {
                    this._logger.Warn("mcp", message);
                }
                else
                {
                    this._logger.Debug("mcp", message);
                }
            }

            delay = Math.Min(maxDelay, delay * 2);
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            this.State = McpConnectionState.Failed;
            this._retryAfter = DateTimeOffset.UtcNow.AddSeconds(30);
            this._logger.Warn(
                "mcp",
                $"MCP 服务器 '{this._config.Name}' 已停止自动重连（{maxAttempts} 次失败），" +
                "相关工具调用将返回不可用错误；可在管理页测试连接或停用后重新启用。");
        }
    }

    private async Task SyncToolCountAsync(CancellationToken cancellationToken)
    {
        try
        {
            await this.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Debug("mcp", $"MCP 服务器 '{this._config.Name}' 重连后同步 tools/list 失败：{ex.Message}");
        }
    }

    private async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        bool retryOnReconnect,
        CancellationToken cancellationToken)
    {
        await this.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        IMcpTransport transport = this._transport
            ?? throw new McpConnectionException(this.ServerName, $"MCP 服务器 '{this.ServerName}' 尚未建立连接。");

        try
        {
            return await transport.SendRequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (retryOnReconnect && IsConnectionLoss(transport, ex))
        {
            this.LastError = ex.Message;
            this.State = McpConnectionState.Disconnected;
            this._logger.Debug("mcp", $"MCP 请求 '{method}' 失败，连接已断开，尝试重连后重试一次：{ex.Message}");
            try
            {
                await this.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
                IMcpTransport current = this._transport
                    ?? throw new McpConnectionException(this.ServerName, $"MCP 服务器 '{this.ServerName}' 重连后仍不可用。");
                return await current.SendRequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            }
            catch (McpConnectionException)
            {
                throw;
            }
            catch (Exception retryEx) when (retryEx is not OperationCanceledException)
            {
                throw new McpConnectionException(
                    this.ServerName,
                    $"MCP 服务器 '{this.ServerName}' 在重连后仍无法完成 '{method}'：{retryEx.Message}",
                    retryEx);
            }
        }
        catch (Exception ex) when (IsConnectionLoss(transport, ex))
        {
            this.LastError = ex.Message;
            this.State = McpConnectionState.Disconnected;
            this.ScheduleReconnect();
            throw new McpConnectionException(
                this.ServerName,
                $"MCP 服务器 '{this.ServerName}' 连接中断，无法完成 '{method}'：{ex.Message}",
                ex);
        }
    }

    private static bool IsConnectionLoss(IMcpTransport transport, Exception exception)
    {
        if (!transport.IsAlive)
        {
            return true;
        }

        return exception is IOException or ObjectDisposedException ||
               exception is InvalidOperationException invalid &&
               (invalid.Message.Contains("连接已关闭", StringComparison.Ordinal) ||
                invalid.Message.Contains("连接中断", StringComparison.Ordinal) ||
                invalid.Message.Contains("Broken pipe", StringComparison.OrdinalIgnoreCase) ||
                invalid.Message.Contains("pipe", StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(property, out JsonElement value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int AppendLimited(StringBuilder builder, string value, int remaining)
    {
        if (remaining <= 0 || value.Length == 0)
        {
            return 0;
        }

        string slice = value.Length <= remaining ? value : value[..remaining];
        builder.Append(slice);
        return slice.Length;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}

/// <summary>MCP 传输通道：只负责 JSON-RPC 请求/通知的收发，协议语义由 McpClient 处理。</summary>
public interface IMcpTransport : IAsyncDisposable
{
    bool IsAlive { get; }

    /// <summary>最近一次传输层错误（stdio 为 stderr 摘要），用于连接失败诊断。</summary>
    string? LastError { get; }

    /// <summary>进程退出或 stdout 关闭时触发；McpClient 用它驱动重连。</summary>
    event EventHandler<McpTransportClosedEventArgs>? Closed;

    Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken);

    Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken);
}

public sealed record McpTransportClosedEventArgs(string Reason);

/// <summary>stdio 传输：子进程 + 换行分隔 JSON-RPC。</summary>
internal sealed class McpStdioTransport : IMcpTransport
{
    private const int MaxStderrLines = 40;
    private const int MaxStderrChars = 8000;
    private const int MaxStdoutLineChars = 8 * 1024 * 1024;

    private readonly McpServerConfig _config;
    private readonly IHarnessLogger _logger;
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Queue<string> _stderrLines = new();
    private readonly object _stderrLock = new();
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private long _nextId;
    private int _stderrChars;
    private int _disposed;
    private int _closedRaised;

    private McpStdioTransport(McpServerConfig config, Process process, IHarnessLogger logger)
    {
        this._config = config;
        this._logger = logger;
        this._process = process;
        this._stdin = process.StandardInput;
        this._stdin.AutoFlush = true;
        this._process.Exited += this.OnProcessExited;
        this._stdoutLoop = Task.Run(this.ReadStdoutAsync);
        this._stderrLoop = Task.Run(this.ReadStderrAsync);
    }

    public bool IsAlive
    {
        get
        {
            try
            {
                return Volatile.Read(ref this._disposed) == 0 && !this._process.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return false;
            }
        }
    }

    public string? LastError
    {
        get
        {
            lock (this._stderrLock)
            {
                return this._stderrLines.Count == 0 ? null : string.Join(Environment.NewLine, this._stderrLines);
            }
        }
    }

    public event EventHandler<McpTransportClosedEventArgs>? Closed;

    public int? ProcessId
    {
        get
        {
            try
            {
                return this._process.Id;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return null;
            }
        }
    }

    /// <summary>解析可执行文件；解析失败时给管理页与日志一致的可读错误。</summary>
    private static string ResolveExecutable(McpServerConfig config)
    {
        string command = config.Command.Trim();
        bool hasDirectory = command.Contains(Path.DirectorySeparatorChar) ||
                            command.Contains(Path.AltDirectorySeparatorChar);

        // 相对路径由 Process 结合 WorkingDirectory 解析，避免按宿主进程目录误判。
        if (hasDirectory && !Path.IsPathRooted(command))
        {
            return command;
        }

        if (McpCommandResolver.TryResolve(command, out string? resolved))
        {
            return resolved!;
        }

        return Path.IsPathRooted(command) ? command : throw new InvalidOperationException(
            McpCommandResolver.DescribeMissing(config.Command));
    }

    public static Task<McpStdioTransport> StartAsync(McpServerConfig config, IHarnessLogger logger)
    {
        config.ValidateForConnect();
        McpCommandValidator.RejectShellWrapping(config.Command, config.Args, config.Name);

        // Windows 的 npx/npm 是 .cmd 垫片，必须解析成绝对路径；否则 Process.Start 直接报 Win32Exception。
        string executable = ResolveExecutable(config);
        // .cmd/.bat 不能被 CreateProcess 直接执行，只能交给 cmd.exe；F 参数仍与命令分离，不做字符串拼接。
        bool viaCommandShell = McpCommandResolver.RequiresCommandShell(executable);
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        string effectiveCommand;
        if (viaCommandShell)
        {
            startInfo.FileName = CommandInterpreterPath();
            startInfo.Arguments = McpCommandResolver.BuildCommandShellArguments(executable, config.Args);
            effectiveCommand = $"{startInfo.FileName} {startInfo.Arguments}";
        }
        else
        {
            startInfo.FileName = executable;
            foreach (string argument in config.Args)
            {
                startInfo.ArgumentList.Add(argument);
            }

            effectiveCommand = $"{executable} {string.Join(' ', config.Args)}";
        }

        if (!string.IsNullOrWhiteSpace(config.Cwd))
        {
            startInfo.WorkingDirectory = config.Cwd;
        }

        foreach (KeyValuePair<string, string> variable in config.Env)
        {
            startInfo.Environment[variable.Key] = McpEnvironmentInspector.Expand(variable.Value);
        }

        logger.Info(
            "mcp",
            $"启动 MCP 服务器 '{config.Name}'：{effectiveCommand}" +
            (viaCommandShell ? "（经 cmd.exe 包装批处理）" : string.Empty) +
            (string.IsNullOrWhiteSpace(config.Cwd) ? string.Empty : $"（cwd={config.Cwd}）"));

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"无法启动 MCP 服务器 '{config.Name}'。");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();
            string hint = McpCommandResolver.IsMissingHint(config.Command)
                ? " " + McpCommandResolver.DescribeMissing(config.Command)
                : string.Empty;
            throw new InvalidOperationException(
                $"无法启动 MCP 服务器 '{config.Name}'（{config.Command}）：{ex.Message}{hint}", ex);
        }

        return Task.FromResult(new McpStdioTransport(config, process, logger));
    }

    /// <summary>Windows 命令解释器；优先 ComSpec，缺失时回退到 System32\cmd.exe。</summary>
    private static string CommandInterpreterPath()
    {
        string? comSpec = Environment.GetEnvironmentVariable("ComSpec");
        if (!string.IsNullOrWhiteSpace(comSpec) && File.Exists(comSpec))
        {
            return comSpec;
        }

        string system = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "cmd.exe");
        return File.Exists(system) ? system : "cmd.exe";
    }

    public async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        if (!this.IsAlive)
        {
            throw new InvalidOperationException(
                $"MCP 服务器 '{this._config.Name}' 不可用：{this.DescribeUnavailable()}");
        }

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
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(this._config.TimeoutSeconds, 1, 3600)));

            using (timeoutCts.Token.Register(() => completion.TrySetCanceled(timeoutCts.Token)))
            {
                try
                {
                    return await completion.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"MCP 请求 '{method}' 超时（{this._config.TimeoutSeconds}s，服务器 '{this._config.Name}'）。");
                }
            }
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"MCP 服务器 '{this._config.Name}' 的 stdin 已关闭：{ex.Message}", ex);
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
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        this._disposeCts.Cancel();
        try
        {
            this._process.Exited -= this.OnProcessExited;
        }
        catch (InvalidOperationException)
        {
            // 进程已释放。
        }

        lock (this._pending)
        {
            foreach (TaskCompletionSource<JsonElement> pending in this._pending.Values)
            {
                pending.TrySetException(new ObjectDisposedException($"MCP 服务器 '{this._config.Name}' 已关闭。"));
            }

            this._pending.Clear();
        }

        await KillProcessTreeAsync().ConfigureAwait(false);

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

    private async Task KillProcessTreeAsync()
    {
        try
        {
            if (!this._process.HasExited)
            {
                try
                {
                    this._process.StandardInput.Close();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                {
                    // stdin 已关闭。
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await this._process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    this._process.Kill(entireProcessTree: true);
                    await this._process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            else
            {
                // 进程已退出但其子进程可能仍在运行（npx 包装器等），统一清理进程树。
                this._process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            this._logger.Debug("mcp", $"关闭 MCP 服务器 '{this._config.Name}' 时出现异常：{ex.Message}");
        }
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (!this.IsAlive)
        {
            throw new InvalidOperationException(
                $"MCP 服务器 '{this._config.Name}' 不可用：{this.DescribeUnavailable()}");
        }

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

                if (line.Length > MaxStdoutLineChars)
                {
                    this._logger.Warn("mcp", $"忽略超长 stdout 行（{this._config.Name}，{line.Length} 字符）。");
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
            if (Volatile.Read(ref this._disposed) == 0)
            {
                string reason = this.DescribeUnavailable();
                this.FailPendingRequests(new InvalidOperationException(reason));
                this.RaiseClosed(reason);
            }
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

                this.CaptureStderr(line);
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

    private void CaptureStderr(string line)
    {
        lock (this._stderrLock)
        {
            this._stderrLines.Enqueue(line);
            this._stderrChars += line.Length + 1;
            while (this._stderrLines.Count > MaxStderrLines || this._stderrChars > MaxStderrChars)
            {
                string removed = this._stderrLines.Dequeue();
                this._stderrChars -= removed.Length + 1;
            }
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref this._disposed) == 1)
        {
            return;
        }

        string reason = this.DescribeUnavailable();
        this.FailPendingRequests(new InvalidOperationException(reason));
        this.RaiseClosed(reason);
    }

    private string DescribeUnavailable()
    {
        int? exitCode = null;
        try
        {
            if (this._process.HasExited)
            {
                exitCode = this._process.ExitCode;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 忽略。
        }

        string reason = exitCode is null
            ? "stdout 已关闭"
            : $"进程已退出（exit code {exitCode}）";
        string? stderr = this.LastError;
        return string.IsNullOrWhiteSpace(stderr)
            ? reason
            : $"{reason}；stderr：{Truncate(stderr, 1200)}";
    }

    private void RaiseClosed(string reason)
    {
        if (Interlocked.Exchange(ref this._closedRaised, 1) == 1 ||
            Volatile.Read(ref this._disposed) == 1)
        {
            return;
        }

        this.Closed?.Invoke(this, new McpTransportClosedEventArgs(reason));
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
    private int _disposed;

    public McpHttpTransport(McpServerConfig config, IHarnessLogger logger)
    {
        this._config = config;
        this._logger = logger;
        this._httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 5, 3600)),
        };
    }

    public bool IsAlive => Volatile.Read(ref this._disposed) == 0;

    public string? LastError { get; private set; }

    public event EventHandler<McpTransportClosedEventArgs>? Closed
    {
        add { }
        remove { }
    }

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
        if (Interlocked.Exchange(ref this._disposed, 1) == 0)
        {
            this._httpClient.Dispose();
            this._gate.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task<JsonElement> PostAsync(string json, bool expectResponse, CancellationToken cancellationToken)
    {
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                McpEnvironmentInspector.Expand(this._config.Url ?? string.Empty))
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

            foreach (KeyValuePair<string, string> header in this._config.Headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, McpEnvironmentInspector.Expand(header.Value));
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
                string error = $"MCP HTTP 请求失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}（{Truncate(body, 300)}）";
                this.LastError = error;
                throw new InvalidOperationException(error);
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
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            this.LastError = ex.Message;
            throw;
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
