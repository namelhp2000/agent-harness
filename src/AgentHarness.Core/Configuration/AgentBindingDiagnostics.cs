using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Skills;

namespace AgentHarness.Core.Configuration;

/// <summary>诊断级别：error 表示配置按现状无法生效；warning 表示会静默丢失能力；info 仅提示。</summary>
public static class BindingDiagnosticLevels
{
    public const string Error = "error";

    public const string Warning = "warning";

    public const string Info = "info";
}

/// <summary>一条绑定诊断：Code 稳定可供前端/测试断言，Field 指向配置字段。</summary>
public sealed record BindingDiagnostic(
    string Code,
    string Level,
    string Field,
    string Message,
    string? Suggestion = null);

/// <summary>工具名称与类别（用于白名单/类别排除的交叉检测）。</summary>
public sealed record ToolBindingInfo(string Name, string Category);

/// <summary>工具绑定的分析输入（不含 Hosting 类型，便于 Core 单测）。</summary>
public sealed record ToolBindingFacts(
    IReadOnlyList<string> Include,
    IReadOnlyList<string> Exclude,
    IReadOnlyList<string> ExcludeCategories,
    IReadOnlyList<ToolBindingInfo> KnownTools,
    IReadOnlyList<string> FilteredOutTools);

/// <summary>技能绑定的分析输入。</summary>
public sealed record SkillBindingFacts(
    bool ModuleEnabled,
    string? Mode,
    IReadOnlyList<string> Names,
    IReadOnlyList<string> CatalogNames,
    IReadOnlyList<string> AdditionalPaths,
    IReadOnlyList<string> McpSources,
    bool? EnableScripts,
    bool GlobalScriptsEnabled);

/// <summary>一个 MCP 服务器在配置层的状态：是否配置、是否启用、缺失的环境变量。</summary>
public sealed record McpServerFacts(
    string Name,
    bool Configured,
    bool Enabled,
    IReadOnlyList<string> MissingEnvironmentVariables);

/// <summary>MCP 绑定的分析输入。</summary>
public sealed record McpBindingFacts(
    IReadOnlyList<string> Selection,
    IReadOnlyList<McpServerFacts> Servers,
    IReadOnlyList<string> RuntimeIssues);

/// <summary>一个智能体档案的绑定事实。</summary>
public sealed record AgentBindingFacts(
    string AgentId,
    ToolBindingFacts Tools,
    SkillBindingFacts Skills,
    McpBindingFacts Mcp);

/// <summary>
/// 智能体能力绑定诊断：把「配置写了什么」与「运行时实际能拿到什么」之间的静默差异显式化。
/// 纯函数、无 IO，Web 管理端与单元测试共用同一套规则。
/// </summary>
public static class AgentBindingDiagnostics
{
    private static readonly HashSet<string> SystemCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "skill", "elicitation", "system",
    };

    public static IReadOnlyList<BindingDiagnostic> Analyze(AgentBindingFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var results = new List<BindingDiagnostic>();
        AnalyzeTools(facts.Tools, results);
        AnalyzeSkills(facts.Skills, facts.Mcp, results);
        AnalyzeMcp(facts.Mcp, results);
        return Deduplicate(results);
    }

    private static void AnalyzeTools(ToolBindingFacts tools, List<BindingDiagnostic> results)
    {
        List<string> include = Clean(tools.Include);
        List<string> exclude = Clean(tools.Exclude);
        List<string> categories = Clean(tools.ExcludeCategories);
        List<ToolBindingInfo> known = (tools.KnownTools ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        List<string> knownCategories = known
            .Select(item => item.Category)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool hasNone = include.Any(item => item.Equals("none", StringComparison.OrdinalIgnoreCase));
        if (hasNone && include.Count > 1)
        {
            results.Add(new BindingDiagnostic(
                "tools.include.none-mixed",
                BindingDiagnosticLevels.Error,
                "tools.include",
                "tools.include 中的 none 表示不使用任何工具，必须单独出现。",
                "移除其它白名单项，或删除 none 后改为枚举工具名。"));
        }
        else if (hasNone)
        {
            results.Add(new BindingDiagnostic(
                "tools.include.none",
                BindingDiagnosticLevels.Info,
                "tools.include",
                "该档案显式声明不使用任何可配置工具；技能、反问等系统工具仍会注入。",
                "如需连系统工具也关闭，请同时关闭技能模块或相关能力开关。"));
        }

        foreach (string pattern in include.Where(item => !item.Equals("none", StringComparison.OrdinalIgnoreCase)))
        {
            if (known.Count > 0 && !known.Any(item => ApprovalRuleSet.GlobMatch(item.Name, pattern)))
            {
                results.Add(new BindingDiagnostic(
                    "tools.include.unmatched",
                    BindingDiagnosticLevels.Warning,
                    "tools.include",
                    $"白名单项 '{pattern}' 没有匹配到任何已知工具，保存后不会带来任何能力。",
                    "检查工具名/通配符拼写，或先在「工具」页启用对应模块。"));
            }
        }

        // 白名单与黑名单同时命中：黑名单优先，属于用户最容易漏看的静默丢失。
        if (include.Count > 0 && !hasNone)
        {
            List<ToolBindingInfo> included = known
                .Where(item => include.Any(pattern => ApprovalRuleSet.GlobMatch(item.Name, pattern)))
                .ToList();
            List<ToolBindingInfo> shadowedByExclude = included
                .Where(item => exclude.Any(pattern => ApprovalRuleSet.GlobMatch(item.Name, pattern)))
                .ToList();
            if (shadowedByExclude.Count > 0)
            {
                results.Add(new BindingDiagnostic(
                    "tools.exclude.shadows-include",
                    BindingDiagnosticLevels.Warning,
                    "tools.exclude",
                    $"白名单命中的 {shadowedByExclude.Count} 个工具被黑名单排除：{Sample(shadowedByExclude.Select(item => item.Name).ToList())}。",
                    "黑名单优先；如需保留这些工具，请从 exclude 中移除。"));
            }

            List<ToolBindingInfo> shadowedByCategory = included
                .Where(item => !shadowedByExclude.Contains(item))
                .Where(item => !SystemCategories.Contains(item.Category))
                .Where(item => categories.Any(category =>
                    string.Equals(category, item.Category, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (shadowedByCategory.Count > 0)
            {
                results.Add(new BindingDiagnostic(
                    "tools.category.shadows-include",
                    BindingDiagnosticLevels.Warning,
                    "tools.excludeCategories",
                    $"白名单命中的 {shadowedByCategory.Count} 个工具被类别排除：{Sample(shadowedByCategory.Select(item => item.Name).ToList())}。",
                    "类别排除优先于白名单；请调整 excludeCategories。"));
            }
        }

        foreach (string category in categories)
        {
            if (SystemCategories.Contains(category))
            {
                results.Add(new BindingDiagnostic(
                    "tools.category.system-ignored",
                    BindingDiagnosticLevels.Warning,
                    "tools.excludeCategories",
                    $"类别 '{category}' 属于运行时系统工具，不参与档案工具过滤，排除不会生效。",
                    "系统工具只能通过技能模块/反问开关整体启停。"));
            }
            else if (knownCategories.Count > 0 &&
                     !knownCategories.Contains(category, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new BindingDiagnostic(
                    "tools.category.unknown",
                    BindingDiagnosticLevels.Warning,
                    "tools.excludeCategories",
                    $"类别 '{category}' 不在当前工具表的已知类别中（{Sample(knownCategories)}），排除不会命中任何工具。",
                    "从下拉建议中选择类别，避免手写拼写错误。"));
            }
        }

        if (tools.FilteredOutTools.Count > 0)
        {
            results.Add(new BindingDiagnostic(
                "tools.filtered-out",
                BindingDiagnosticLevels.Info,
                "tools",
                $"运行时装配后被过滤的静态工具 {tools.FilteredOutTools.Count} 个：{Sample(Clean(tools.FilteredOutTools))}。",
                "确认这是预期结果；可在生效配置的工具清单中查看原因。"));
        }
    }

    private static void AnalyzeSkills(
        SkillBindingFacts skills,
        McpBindingFacts mcp,
        List<BindingDiagnostic> results)
    {
        string? normalized = SkillBinding.NormalizeMode(skills.Mode);
        if (!string.IsNullOrWhiteSpace(skills.Mode) && normalized is null)
        {
            results.Add(new BindingDiagnostic(
                "skills.mode.invalid",
                BindingDiagnosticLevels.Error,
                "skills.mode",
                $"技能绑定模式 '{skills.Mode}' 无效。",
                "可选：inherit / all / selected / off。"));
        }

        List<string> names = Clean(skills.Names);
        if (normalized == SkillBinding.ModeSelected && names.Count == 0)
        {
            results.Add(new BindingDiagnostic(
                "skills.selected.empty",
                BindingDiagnosticLevels.Error,
                "skills.names",
                "selected 模式没有选择任何技能，等同于关闭技能，但语义不清晰。",
                "至少选择一个技能，或把模式改为 off。"));
        }

        if (normalized == SkillBinding.ModeSelected)
        {
            List<string> catalog = Clean(skills.CatalogNames);
            foreach (string name in names.Where(name => !catalog.Contains(name, StringComparer.OrdinalIgnoreCase)))
            {
                results.Add(new BindingDiagnostic(
                    "skills.selected.missing",
                    BindingDiagnosticLevels.Warning,
                    "skills.names",
                    $"选中的技能 '{name}' 当前不在技能库中，运行时会被忽略。",
                    "确认技能已导入/目录已扫描，或在「技能」页重新添加。"));
            }
        }

        if (normalized == SkillBinding.ModeOff &&
            (names.Count > 0 || Clean(skills.AdditionalPaths).Count > 0 || Clean(skills.McpSources).Count > 0))
        {
            results.Add(new BindingDiagnostic(
                "skills.off-with-selection",
                BindingDiagnosticLevels.Info,
                "skills",
                "技能模式为 off，但配置里仍有技能名/附加目录/MCP 技能源；它们不会生效。",
                "清理这些残留配置，避免切换模式后出现意外能力。"));
        }

        if (!skills.ModuleEnabled && (normalized != SkillBinding.ModeOff || names.Count > 0))
        {
            results.Add(new BindingDiagnostic(
                "skills.module-disabled",
                BindingDiagnosticLevels.Warning,
                "enableSkills",
                "该档案关闭了技能模块，任何技能绑定都不会生效。",
                "如需使用技能，请开启 enableSkills 并重新保存。"));
        }

        if (skills.EnableScripts == true && !skills.GlobalScriptsEnabled)
        {
            results.Add(new BindingDiagnostic(
                "skills.scripts.global-off",
                BindingDiagnosticLevels.Warning,
                "skills.enableScripts",
                "档案允许运行技能脚本，但全局技能脚本开关已关闭，实际仍不能执行。",
                "需要管理员在全局技能配置中开启脚本执行。"));
        }

        List<string> mcpSources = Clean(skills.McpSources);
        bool hasNone = mcpSources.Any(item => item.Equals("none", StringComparison.OrdinalIgnoreCase));
        if (hasNone && mcpSources.Count > 1)
        {
            results.Add(new BindingDiagnostic(
                "skills.mcpSources.none-mixed",
                BindingDiagnosticLevels.Error,
                "skills.mcpSources",
                "MCP 技能源中的 none 表示不使用任何 MCP 技能，必须单独出现。",
                "移除其它服务器项，或删除 none。"));
        }

        foreach (string source in mcpSources.Where(item => !item.Equals("none", StringComparison.OrdinalIgnoreCase)))
        {
            McpServerFacts? server = mcp.Servers.FirstOrDefault(item =>
                string.Equals(item.Name, source, StringComparison.OrdinalIgnoreCase));
            if (server is null || !server.Configured)
            {
                results.Add(new BindingDiagnostic(
                    "skills.mcpSources.missing",
                    BindingDiagnosticLevels.Warning,
                    "skills.mcpSources",
                    $"MCP 技能源 '{source}' 未配置，相关技能不会加载。",
                    "先在「MCP」页创建服务器，或移除该技能源。"));
            }
            else if (mcp.Selection.Count > 0 &&
                     !mcp.Selection.Contains(source, StringComparer.OrdinalIgnoreCase) &&
                     !mcp.Selection.Any(item => item.Equals("none", StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(new BindingDiagnostic(
                    "skills.mcpSources.unbound",
                    BindingDiagnosticLevels.Warning,
                    "skills.mcpSources",
                    $"MCP 技能源 '{source}' 不在该档案绑定的 MCP 服务器列表内，运行时会被跳过。",
                    "把该服务器加入档案的 MCP 绑定，或移除该技能源。"));
            }
        }
    }

    private static void AnalyzeMcp(McpBindingFacts mcp, List<BindingDiagnostic> results)
    {
        List<string> selection = Clean(mcp.Selection);
        bool hasNone = selection.Any(item => item.Equals("none", StringComparison.OrdinalIgnoreCase));
        if (hasNone && selection.Count > 1)
        {
            results.Add(new BindingDiagnostic(
                "mcp.selection.none-mixed",
                BindingDiagnosticLevels.Error,
                "mcpServers",
                "MCP 绑定中的 none 表示不使用任何 MCP 服务器，必须单独出现。",
                "移除其它服务器项，或删除 none。"));
        }

        foreach (string name in selection.Where(item => !item.Equals("none", StringComparison.OrdinalIgnoreCase)))
        {
            McpServerFacts? server = mcp.Servers.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (server is null || !server.Configured)
            {
                results.Add(new BindingDiagnostic(
                    "mcp.binding.missing",
                    BindingDiagnosticLevels.Error,
                    "mcpServers",
                    $"绑定的 MCP 服务器 '{name}' 不存在，保存后不会提供任何工具。",
                    "在「MCP」页创建该服务器，或从档案绑定中移除。"));
                continue;
            }

            if (!server.Enabled)
            {
                results.Add(new BindingDiagnostic(
                    "mcp.binding.disabled",
                    BindingDiagnosticLevels.Warning,
                    "mcpServers",
                    $"绑定的 MCP 服务器 '{name}' 已停用，运行时会跳过它。",
                    "启用服务器，或从档案绑定中移除。"));
            }

            if (server.MissingEnvironmentVariables.Count > 0)
            {
                results.Add(new BindingDiagnostic(
                    "mcp.env.missing",
                    BindingDiagnosticLevels.Warning,
                    "mcpServers",
                    $"MCP 服务器 '{name}' 缺少环境变量：{Sample(Clean(server.MissingEnvironmentVariables))}；连接会失败或挂起。",
                    "在服务器配置中填写密钥，或在宿主环境变量中提供后再启用。"));
            }
        }

        foreach (string issue in Clean(mcp.RuntimeIssues))
        {
            results.Add(new BindingDiagnostic(
                "mcp.runtime.failed",
                BindingDiagnosticLevels.Error,
                "mcpServers",
                issue,
                "查看「MCP」页的最近错误与连接目标，修复后重新保存配置。"));
        }
    }

    private static List<BindingDiagnostic> Deduplicate(List<BindingDiagnostic> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<BindingDiagnostic>();
        foreach (BindingDiagnostic item in items)
        {
            if (seen.Add(item.Code + "|" + item.Field + "|" + item.Message))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static List<string> Clean(IReadOnlyList<string>? values)
    {
        var result = new List<string>();
        foreach (string value in values ?? [])
        {
            string item = (value ?? string.Empty).Trim();
            if (item.Length > 0 && !result.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static string Sample(IReadOnlyList<string> values, int max = 6)
    {
        if (values.Count == 0)
        {
            return "（无）";
        }

        string joined = string.Join(", ", values.Take(max));
        return values.Count > max ? joined + $" 等 {values.Count} 项" : joined;
    }
}
