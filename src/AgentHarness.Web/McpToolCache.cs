using System.Collections.Concurrent;
using AgentHarness.Core.Mcp;

namespace AgentHarness.Web;

/// <summary>管理页展示用的工具快照（名称、暴露名、说明、输入 schema）。</summary>
public sealed record McpToolSnapshot(
    string Name,
    string ExposedName,
    string? Description,
    string? InputSchema);

/// <summary>
/// 进程内 MCP 工具清单缓存：连接成功或测试连接后写入，供管理页在没有活跃连接时
/// （服务器已停用、尚未被智能体引用）仍能展示“这个服务器能调用哪些方法”。
/// 只是展示缓存，不参与运行时工具注册。
/// </summary>
public sealed class McpToolCache
{
    private const int MaxSchemaChars = 16_000;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<McpToolSnapshot> Get(string serverName)
        => this._entries.TryGetValue(serverName, out Entry? entry) ? entry.Tools : [];

    public DateTimeOffset? GetUpdatedAt(string serverName)
        => this._entries.TryGetValue(serverName, out Entry? entry) ? entry.UpdatedAt : null;

    /// <summary>用远端 tools/list 结果覆盖缓存；默认按 `{server}__{tool}` 生成暴露名。</summary>
    public void Update(string serverName, IEnumerable<McpToolInfo> tools)
    {
        List<McpToolSnapshot> snapshots = tools
            .Select(tool => new McpToolSnapshot(
                tool.Name,
                McpToolLoader.ExposedName(serverName, tool.Name),
                tool.Description,
                Truncate(tool.InputSchema?.GetRawText())))
            .ToList();
        this._entries[serverName] = new Entry(snapshots, DateTimeOffset.UtcNow);
    }

    public void Remove(string serverName) => this._entries.TryRemove(serverName, out _);

    private static string? Truncate(string? schema)
        => schema is null || schema.Length <= MaxSchemaChars ? schema : schema[..MaxSchemaChars] + "…";

    private sealed record Entry(IReadOnlyList<McpToolSnapshot> Tools, DateTimeOffset UpdatedAt);
}
