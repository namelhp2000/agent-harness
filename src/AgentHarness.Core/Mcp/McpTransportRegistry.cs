using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Mcp;

/// <summary>
/// MCP 传输工厂：把一种传输方式（stdio / http / 自定义 WebSocket 等）适配为统一的 JSON-RPC 通道。
/// 插件实现该接口并注册到 <see cref="McpTransportRegistry"/> 即可被配置中的 transport 名称直接引用。
/// </summary>
public interface IMcpTransportFactory
{
    /// <summary>传输名称，对应 mcpServers[].transport（大小写不敏感）。</summary>
    string Name { get; }

    string Description { get; }

    Task<IMcpTransport> CreateAsync(McpServerConfig config, IHarnessLogger logger, CancellationToken cancellationToken);
}

/// <summary>MCP 传输注册表：内置 stdio / http，支持插件追加自定义传输。</summary>
public static class McpTransportRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IMcpTransportFactory> Factories = new(StringComparer.OrdinalIgnoreCase);

    static McpTransportRegistry()
    {
        Register(new StdioMcpTransportFactory());
        Register(new HttpMcpTransportFactory());
    }

    public static IReadOnlyList<IMcpTransportFactory> List()
    {
        lock (Gate)
        {
            return Factories.Values.OrderBy(factory => factory.Name, StringComparer.Ordinal).ToList();
        }
    }

    public static void Register(IMcpTransportFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (string.IsNullOrWhiteSpace(factory.Name))
        {
            throw new ArgumentException("MCP 传输名称不能为空。", nameof(factory));
        }

        lock (Gate)
        {
            Factories[factory.Name.Trim()] = factory;
        }
    }

    public static bool TryGet(string? name, out IMcpTransportFactory factory)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(name) && Factories.TryGetValue(name.Trim(), out IMcpTransportFactory? found))
            {
                factory = found;
                return true;
            }
        }

        factory = null!;
        return false;
    }
}

internal sealed class StdioMcpTransportFactory : IMcpTransportFactory
{
    public string Name => "stdio";

    public string Description => "本地子进程 + 换行分隔 JSON-RPC";

    public async Task<IMcpTransport> CreateAsync(McpServerConfig config, IHarnessLogger logger, CancellationToken cancellationToken)
        => await McpStdioTransport.StartAsync(config, logger).ConfigureAwait(false);
}

internal sealed class HttpMcpTransportFactory : IMcpTransportFactory
{
    public string Name => "http";

    public string Description => "Streamable HTTP（JSON / SSE 响应）";

    public Task<IMcpTransport> CreateAsync(McpServerConfig config, IHarnessLogger logger, CancellationToken cancellationToken)
        => Task.FromResult<IMcpTransport>(new McpHttpTransport(config, logger));
}
