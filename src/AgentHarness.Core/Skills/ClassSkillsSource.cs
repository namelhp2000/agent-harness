using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Skills;

/// <summary>
/// 类技能来源：把 <see cref="ClassSkillRegistry"/> 中注册的 C# 类技能转换为统一技能。
/// 配置示例：{ "type": "class", "options": { "names": "release-notes,review-*" } }
/// </summary>
public sealed class ClassSkillsSource : ISkillSource
{
    public string Type => "class";

    public string Description => "C# 类技能（插件程序集 + ClassSkillRegistry）";

    public Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentSkill> all = ClassSkillRegistry.DiscoverAll();
        if (all.Count == 0)
        {
            context.Logger.Debug("skills", "未发现类技能（请在插件中注册 IAgentClassSkill 或加载插件程序集）。");
            return Task.FromResult<IReadOnlyList<AgentSkill>>([]);
        }

        context.Request.Options.TryGetValue("names", out string? names);
        List<string> patterns = SplitPatterns(names);
        IReadOnlyList<AgentSkill> selected = patterns.Count == 0
            ? all
            : all.Where(skill => patterns.Any(pattern => AgentSkillsSource.GlobMatch(skill.Name, pattern))).ToList();

        context.Logger.Info("skills", $"类技能来源加载 {selected.Count}/{all.Count} 个技能（{string.Join(", ", selected.Select(skill => skill.Name))}）");
        return Task.FromResult(selected);
    }

    private static List<string> SplitPatterns(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
