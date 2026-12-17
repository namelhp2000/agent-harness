using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Skills;
using AgentHarness.Data;

namespace AgentHarness.Hosting;

/// <summary>旧技能绑定迁移结果（仅首次迁移产生）。</summary>
public sealed record SkillBindingMigrationReport(
    bool Applied,
    int Converted,
    IReadOnlyList<string> Warnings)
{
    public static SkillBindingMigrationReport None { get; } = new(false, 0, []);
}

/// <summary>
/// 把旧技能绑定（include/exclude 通配、none）迁移为显式绑定（mode + names）。
/// 迁移只在首次运行时执行一次（meta 标记 <see cref="Marker"/>），之后按新模型读写。
/// 迁移原则：
/// <list type="number">
/// <item><description>按当前技能库展开通配，保证迁移当下“哪些技能可用”完全不变；</description></item>
/// <item><description>旧的 <c>run_skill_script</c> 工具排除转换为档案级脚本开关，避免改为系统工具后失去限制；</description></item>
/// <item><description>所有语义变化写进 Warnings，由配置页显式提示。</description></item>
/// </list>
/// </summary>
public static class SkillBindingMigrator
{
    public const string Marker = "skills.binding.v2";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<SkillBindingMigrationReport> RunAsync(
        HarnessDatabase database,
        IReadOnlyList<string> catalogNames,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (await database.HasMarkerAsync(Marker).ConfigureAwait(false))
        {
            return SkillBindingMigrationReport.None;
        }

        logger ??= new ConsoleHarnessLogger();
        var repo = new AgentConfigRepository(database);
        List<AgentConfigEntity> rows = await repo.GetAllAsync().ConfigureAwait(false);
        var warnings = new List<string>();
        int converted = 0;

        foreach (AgentConfigEntity row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SkillSelectionSettings skills = DatabaseConfigStore.Deserialize(row.SkillsJson, new SkillSelectionSettings());
            if (SkillBinding.NormalizeMode(skills.Mode) is not null)
            {
                continue;
            }

            ToolSelectionSettings tools = DatabaseConfigStore.Deserialize(row.ToolsJson, new ToolSelectionSettings());
            (string mode, List<string> names, List<string> bindingWarnings) =
                SkillBinding.FromLegacy(skills.Include, skills.Exclude, catalogNames);

            List<string> removed = tools.Exclude
                .Where(IsSkillSystemToolPattern)
                .ToList();
            if (removed.Any(pattern => AgentSkillsSource.GlobMatch(
                    AgentSkillsProvider.RunSkillScriptToolName, pattern)))
            {
                // 旧规则用“排除脚本工具”表达“不许跑脚本”，迁移为档案级脚本开关。
                skills.EnableScripts ??= false;
                bindingWarnings.Add("原工具黑名单中的 run_skill_script 已转换为该档案的技能脚本开关「关闭」。");
            }

            bool toolsChanged = RemoveSkillToolEntries(tools, row.Id, bindingWarnings);
            bool skillsChanged = mode != skills.Mode ||
                                 !names.SequenceEqual(skills.Names, StringComparer.OrdinalIgnoreCase) ||
                                 skills.Include.Count > 0 ||
                                 skills.Exclude.Count > 0 ||
                                 skills.EnableScripts is false;
            if (!skillsChanged && !toolsChanged)
            {
                continue;
            }

            skills.Mode = mode;
            skills.Names = names;
            skills.Include = [];
            skills.Exclude = [];

            row.SkillsJson = JsonSerializer.Serialize(skills, JsonOptions);
            if (toolsChanged)
            {
                row.ToolsJson = JsonSerializer.Serialize(tools, JsonOptions);
            }

            await repo.UpdateAsync(row).ConfigureAwait(false);
            converted++;
            warnings.AddRange(bindingWarnings.Select(warning => $"[{row.Id}] {warning}"));
        }

        await database.SetMarkerAsync(Marker).ConfigureAwait(false);
        if (converted > 0)
        {
            logger.Info("skills", $"技能绑定迁移完成：{converted} 个档案已转换为显式清单。");
        }

        return new SkillBindingMigrationReport(true, converted, warnings);
    }

    /// <summary>工具清单里针对技能系统工具的条目（名称或通配）——它们已不再由用户配置。</summary>
    private static bool IsSkillSystemToolPattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        return AgentSkillsProvider.ToolNames.Any(name => AgentSkillsSource.GlobMatch(name, pattern.Trim()));
    }

    private static bool RemoveSkillToolEntries(
        ToolSelectionSettings tools,
        string agentId,
        List<string> warnings)
    {
        int includeCount = tools.Include.RemoveAll(IsSkillSystemToolPattern);
        int excludeCount = tools.Exclude.RemoveAll(IsSkillSystemToolPattern);
        int categoryCount = tools.ExcludeCategories.RemoveAll(category =>
            category.Equals(AgentSkillsProvider.ToolCategory, StringComparison.OrdinalIgnoreCase));
        if (includeCount + excludeCount + categoryCount == 0)
        {
            return false;
        }

        _ = agentId;
        warnings.Add("工具白名单/黑名单中的技能工具条目已移除：技能工具改为系统内置，" +
                     "能否使用由技能绑定与技能总开关决定。");
        return true;
    }
}
