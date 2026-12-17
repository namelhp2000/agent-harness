namespace AgentHarness.Core.Skills;

/// <summary>
/// 智能体技能绑定的唯一语义入口：绑定只回答“启用哪些技能”，不关心技能从哪发现。
/// 模式取值：
/// <list type="bullet">
/// <item><description><c>inherit</c>：沿用全局/基线绑定（档案未显式配置时的默认值）。</description></item>
/// <item><description><c>all</c>：启用技能库中当前全部可见技能。</description></item>
/// <item><description><c>selected</c>：只启用 <c>names</c> 中列出的技能（显式清单，按名称匹配）。</description></item>
/// <item><description><c>off</c>：显式关闭，不加载任何技能。</description></item>
/// </list>
/// 旧的 include/exclude（含通配与 none）只在模式为空时按遗留语义生效，由迁移器展开为显式清单。
/// </summary>
public static class SkillBinding
{
    public const string ModeInherit = "inherit";

    public const string ModeAll = "all";

    public const string ModeSelected = "selected";

    public const string ModeOff = "off";

    /// <summary>旧配置中表示“显式关闭”的保留值（与 MCP 的 none 语义一致）。</summary>
    public const string None = "none";

    public static bool IsKnownMode(string? mode)
        => NormalizeMode(mode) is not null;

    /// <summary>归一化模式；未知值返回 null（调用方按遗留 include/exclude 处理）。</summary>
    public static string? NormalizeMode(string? mode)
    {
        string value = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            ModeInherit => ModeInherit,
            ModeAll => ModeAll,
            ModeSelected => ModeSelected,
            ModeOff => ModeOff,
            _ => null,
        };
    }

    /// <summary>技能名清单去空、去重并排序（绑定按集合理解，顺序不影响生效）。</summary>
    public static List<string> NormalizeNames(IEnumerable<string>? names)
    {
        var result = new List<string>();
        foreach (string name in names ?? [])
        {
            string value = (name ?? string.Empty).Trim();
            if (value.Length == 0 || result.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(value);
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>
    /// 把绑定应用到技能来源上。模式为空时保持旧语义（include/exclude 通配），
    /// 保证未迁移的历史配置行为不变。
    /// </summary>
    public static AgentSkillsSource Apply(
        AgentSkillsSource source,
        string? mode,
        IReadOnlyList<string>? names,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude)
    {
        string? normalized = NormalizeMode(mode);
        return normalized switch
        {
            ModeOff => source.FilterNames([]),
            ModeSelected => source.FilterNames(names ?? []),
            ModeAll => source.Filter([], exclude ?? []),
            _ => source.Filter(include ?? [], exclude ?? []),
        };
    }

    /// <summary>
    /// 把旧的 include/exclude（可能含通配与 none）按当前技能库展开为显式名称清单。
    /// 返回的 Warnings 用于在迁移报告中显式提示语义变化（例如通配不再纳入未来新增技能）。
    /// </summary>
    public static (string Mode, List<string> Names, List<string> Warnings) FromLegacy(
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude,
        IReadOnlyList<string> catalogNames)
    {
        List<string> includes = Clean(include);
        List<string> excludes = Clean(exclude);
        var warnings = new List<string>();

        bool none = includes.Any(item => item.Equals(None, StringComparison.OrdinalIgnoreCase));
        if (none)
        {
            if (includes.Count > 1)
            {
                warnings.Add($"include 同时包含 none 与其它条目（{string.Join(", ", includes)}），已按「显式关闭」处理。");
            }

            return (ModeOff, [], warnings);
        }

        if (includes.Count == 0 && excludes.Count == 0)
        {
            return (ModeInherit, [], warnings);
        }

        List<string> matched = catalogNames
            .Where(name => includes.Count == 0 || includes.Any(pattern => AgentSkillsSource.GlobMatch(name, pattern)))
            .Where(name => !excludes.Any(pattern => AgentSkillsSource.GlobMatch(name, pattern)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (string pattern in includes.Concat(excludes))
        {
            if (pattern.Contains('*'))
            {
                warnings.Add($"通配规则 '{pattern}' 已按当前技能库展开为显式清单；之后新增的技能不会自动纳入。");
            }
            else if (!catalogNames.Contains(pattern, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"技能 '{pattern}' 当前不在技能库中，已忽略。");
            }
        }

        return (ModeSelected, matched, warnings);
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
}
