using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Hosting;

/// <summary>工具插件描述（用于配置中心与诊断接口展示）。</summary>
public sealed record ToolPluginDescriptor(string Name, string Description, string Category);

public sealed class ToolPluginContext
{
    public required HarnessConfig Config { get; init; }

    public required AgentSettings Agent { get; init; }

    public required ResolvedProfile Profile { get; init; }

    public required string WorkspaceRoot { get; init; }

    public required IHarnessLogger Logger { get; init; }
}

/// <summary>
/// 工具插件：以“一组工具”为粒度扩展智能体能力（如数据库查询、浏览器、企业内网 API）。
/// 实现后注册到 <see cref="ToolPluginRegistry"/>，可用 tools.disabledPlugins 按档案/全局关闭。
/// </summary>
public interface IToolPlugin
{
    string Name { get; }

    string Description { get; }

    /// <summary>工具分类，用于前端分组与按类别排除。</summary>
    string Category { get; }

    /// <summary>是否对当前档案启用；默认启用。</summary>
    bool IsEnabled(ToolPluginContext context) => true;

    IEnumerable<AITool> CreateTools(ToolPluginContext context);
}

/// <summary>工具插件注册表：静态内置工具由 harness 装配器创建，插件工具在此汇总。</summary>
public static class ToolPluginRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IToolPlugin> Plugins = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ToolPluginDescriptor> List()
    {
        lock (Gate)
        {
            return Plugins.Values
                .OrderBy(plugin => plugin.Name, StringComparer.Ordinal)
                .Select(plugin => new ToolPluginDescriptor(plugin.Name, plugin.Description, plugin.Category))
                .ToList();
        }
    }

    public static void Register(IToolPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (string.IsNullOrWhiteSpace(plugin.Name))
        {
            throw new ArgumentException("工具插件名称不能为空。", nameof(plugin));
        }

        lock (Gate)
        {
            Plugins[plugin.Name.Trim()] = plugin;
        }
    }

    public static IReadOnlyList<IToolPlugin> Snapshot()
    {
        lock (Gate)
        {
            return Plugins.Values.ToList();
        }
    }

    /// <summary>创建所有启用插件的工具；单个插件失败只告警，不影响其他能力。</summary>
    public static List<AITool> CreateTools(ToolPluginContext context)
    {
        var tools = new List<AITool>();
        foreach (IToolPlugin plugin in Snapshot())
        {
            if (context.Config.Tools.DisabledPlugins.Contains(plugin.Name, StringComparer.OrdinalIgnoreCase))
            {
                context.Logger.Debug("plugin", $"工具插件 {plugin.Name} 已被配置禁用。");
                continue;
            }

            try
            {
                if (!plugin.IsEnabled(context))
                {
                    continue;
                }

                tools.AddRange(plugin.CreateTools(context));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Logger.Warn("plugin", $"工具插件 {plugin.Name} 创建工具失败，已跳过：{ex.Message}");
            }
        }

        return tools;
    }
}
