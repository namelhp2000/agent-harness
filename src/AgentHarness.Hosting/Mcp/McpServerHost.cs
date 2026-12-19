using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;

namespace AgentHarness.Hosting.Mcp;

/// <summary>
/// Web 宿主级 MCP 连接宿主：按“服务器名 + 配置指纹”复用连接，多个智能体档案共享同一子进程。
/// - 引用计数为 0 时立即释放（进程树一起结束）；
/// - 连接失败按指纹缓存 8 秒，避免多个档案同时启动时重复拉起失败进程、刷屏日志；
/// - 配置变化会产生新指纹，新运行时用新连接，旧连接在旧运行时释放后退出。
/// </summary>
public sealed class McpServerHost : IMcpClientFactory, IAsyncDisposable
{
    private static readonly TimeSpan FailureCacheDuration = TimeSpan.FromSeconds(8);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Failure> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<McpClient>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly IHarnessLogger _logger;
    private int _disposed;

    public McpServerHost(IHarnessLogger logger) => this._logger = logger;

    /// <summary>当前仍被运行时持有的连接快照（管理页展示状态用）。</summary>
    public IReadOnlyList<(string Key, McpClient Client, int RefCount)> Snapshot()
    {
        this._gate.Wait();
        try
        {
            return this._entries.Select(pair => (pair.Key, pair.Value.Client, pair.Value.RefCount)).ToList();
        }
        finally
        {
            this._gate.Release();
        }
    }

    /// <summary>最近失败的服务器（配置指纹 + 错误 + 过期时间），用于管理页显示“最近错误”。</summary>
    public IReadOnlyDictionary<string, (string Message, DateTimeOffset Until)> Failures()
    {
        this._gate.Wait();
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return this._failures
                .Where(pair => pair.Value.Until > now)
                .ToDictionary(pair => pair.Key, pair => (pair.Value.Message, pair.Value.Until), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            this._gate.Release();
        }
    }

    /// <summary>显式测试/启用/保存后清除失败缓存，允许立即重新拉起进程。</summary>
    public void ClearFailures(string serverName)
    {
        this._gate.Wait();
        try
        {
            foreach (string key in this._failures.Keys
                         .Where(key => key.StartsWith(serverName + "#", StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                this._failures.Remove(key);
            }
        }
        finally
        {
            this._gate.Release();
        }
    }

    public async Task<McpClient> AcquireAsync(
        McpServerConfig config,
        IHarnessLogger logger,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this._disposed) == 1, this);
        string fingerprint = Fingerprint(config);
        string key = $"{config.Name}#{fingerprint}";

        Task<McpClient> pending;
        TaskCompletionSource<McpClient>? owner = null;
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this._entries.TryGetValue(key, out Entry? existing))
            {
                existing.RefCount++;
                return existing.Client;
            }

            if (this._failures.TryGetValue(key, out Failure? failure) && failure.Until > DateTimeOffset.UtcNow)
            {
                throw new McpConnectionException(
                    config.Name,
                    $"MCP 服务器 '{config.Name}' 最近连接失败，{Math.Max(0, (int)(failure.Until - DateTimeOffset.UtcNow).TotalSeconds)} 秒内不再重复尝试：{failure.Message}");
            }

            if (this._inflight.TryGetValue(key, out Task<McpClient>? running))
            {
                pending = running;
            }
            else
            {
                owner = new TaskCompletionSource<McpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = owner.Task;
                this._inflight[key] = pending;
            }
        }
        finally
        {
            this._gate.Release();
        }

        if (owner is null)
        {
            McpClient shared = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            // 等待同一次握手的调用方也要各占一个引用，否则首个持有者释放时会误杀共享连接。
            await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (this._entries.TryGetValue(key, out Entry? joined) &&
                    ReferenceEquals(joined.Client, shared))
                {
                    joined.RefCount++;
                }
            }
            finally
            {
                this._gate.Release();
            }

            return shared;
        }

        try
        {
            McpClient client = await McpClient.ConnectAsync(config, logger, cancellationToken).ConfigureAwait(false);
            await this._gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                this._entries[key] = new Entry(client, 1);
                this._failures.Remove(key);
            }
            finally
            {
                this._gate.Release();
            }

            owner.TrySetResult(client);
            return client;
        }
        catch (Exception ex)
        {
            await this._gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                this._failures[key] = new Failure(ex.Message, DateTimeOffset.UtcNow + FailureCacheDuration);
            }
            finally
            {
                this._gate.Release();
            }

            owner.TrySetException(ex);
            throw;
        }
        finally
        {
            await this._gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                this._inflight.Remove(key);
            }
            finally
            {
                this._gate.Release();
            }
        }
    }

    public async ValueTask ReleaseAsync(McpClient client, CancellationToken cancellationToken = default)
    {
        if (client is null)
        {
            return;
        }

        if (Volatile.Read(ref this._disposed) == 1)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return;
        }

        Entry? entry = null;
        string? key = null;
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach ((string candidateKey, Entry candidate) in this._entries)
            {
                if (!ReferenceEquals(candidate.Client, client))
                {
                    continue;
                }

                candidate.RefCount--;
                if (candidate.RefCount <= 0)
                {
                    entry = candidate;
                    key = candidateKey;
                }

                break;
            }

            if (key is not null)
            {
                this._entries.Remove(key);
            }
        }
        finally
        {
            this._gate.Release();
        }

        if (entry is not null)
        {
            this._logger.Debug("mcp", $"释放 MCP 服务器 '{client.ServerName}' 的共享连接（引用计数归零）。");
            await entry.Client.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        List<McpClient> clients;
        await this._gate.WaitAsync().ConfigureAwait(false);
        try
        {
            clients = this._entries.Values
                .Select(entry => entry.Client)
                .Distinct()
                .ToList();
            this._entries.Clear();
            this._failures.Clear();
            this._inflight.Clear();
        }
        finally
        {
            this._gate.Release();
        }

        foreach (McpClient client in clients)
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }

        this._gate.Dispose();
    }

    /// <summary>配置指纹包含所有会影响子进程握手/工具暴露的字段。</summary>
    private static string Fingerprint(McpServerConfig config)
    {
        var env = config.Env
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value)
            .ToList();
        var headers = config.Headers
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value)
            .ToList();
        string payload = JsonSerializer.Serialize(new
        {
            config.Transport,
            config.Command,
            config.Args,
            Env = env,
            config.Cwd,
            config.Url,
            Headers = headers,
            config.TimeoutSeconds,
            config.ToolAllow,
            config.ToolDeny,
            config.ExposeResourcesAsTools,
            config.ExposePromptsAsTools,
            config.RequireApproval,
            config.MaxOutputChars,
        });
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private sealed class Entry(McpClient client, int refCount)
    {
        public McpClient Client { get; } = client;

        public int RefCount { get; set; } = refCount;
    }

    private sealed record Failure(string Message, DateTimeOffset Until);
}
