using System.Collections.Concurrent;

namespace AgentHarness.Core.Mcp;

/// <summary>按服务器名查找运行时 MCP 连接（技能来源等扩展点使用）。</summary>
public interface IMcpClientProvider
{
    bool TryGet(string serverName, out McpClient client);
}

/// <summary>
/// 运行时 MCP 连接表：普通 MCP 工具连接由 <see cref="McpToolset"/> 持有并释放；
/// 仅为技能源额外建立的连接标记为 owned，由本对象统一释放，避免重复释放或泄漏。
/// </summary>
public sealed class McpClientProvider : IMcpClientProvider, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, McpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpClient> _owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly IMcpClientFactory? _factory;

    public McpClientProvider(IMcpClientFactory? factory = null) => this._factory = factory;

    public IReadOnlyList<McpClient> Clients => this._clients.Values.ToList();

    /// <summary>登记一个由其他对象（如 McpToolset）持有生命周期的连接。</summary>
    public void Register(string serverName, McpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!string.IsNullOrWhiteSpace(serverName))
        {
            this._clients[serverName.Trim()] = client;
        }
    }

    /// <summary>登记一个由本对象负责释放的连接（例如仅用于技能源的 MCP 服务器）。</summary>
    public void RegisterOwned(string serverName, McpClient client)
    {
        this.Register(serverName, client);
        if (!string.IsNullOrWhiteSpace(serverName))
        {
            this._owned[serverName.Trim()] = client;
        }
    }

    public bool TryGet(string serverName, out McpClient client)
    {
        if (!string.IsNullOrWhiteSpace(serverName) && this._clients.TryGetValue(serverName.Trim(), out McpClient? found))
        {
            client = found;
            return true;
        }

        client = null!;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (McpClient client in this._owned.Values.Distinct())
        {
            if (this._factory is null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await this._factory.ReleaseAsync(client).ConfigureAwait(false);
            }
        }

        this._owned.Clear();
        this._clients.Clear();
    }
}
