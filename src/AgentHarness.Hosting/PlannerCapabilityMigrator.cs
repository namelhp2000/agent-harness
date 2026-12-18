using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;

namespace AgentHarness.Hosting;

/// <summary>
/// 修复历史 planner 档案：旧种子把写/命令/脚本/网络工具静态裁掉，导致 set_agent_mode
/// 切到 execute 后仍然缺工具（例如 web-search 需要 run_skill_script）。
///
/// 正确语义是：planner 保留完整工具表，plan 模式由运行时受限模式拦截写/命令/脚本；
/// 切到 execute 后即可按审批规则执行。迁移只处理平台种子的 system planner，且只执行一次。
/// </summary>
public static class PlannerCapabilityMigrator
{
    public const string Marker = "agents.planner.execution.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<int> RunAsync(
        HarnessDatabase database,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (await database.HasMarkerAsync(Marker).ConfigureAwait(false))
        {
            return 0;
        }

        logger ??= new ConsoleHarnessLogger();
        var repo = new AgentConfigRepository(database);
        List<AgentConfigEntity> rows = await repo.GetAllAsync().ConfigureAwait(false);
        int converted = 0;

        foreach (AgentConfigEntity row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(row.Id, "planner", StringComparison.OrdinalIgnoreCase) || !row.IsSystem)
            {
                continue;
            }

            ToolSelectionSettings tools = DatabaseConfigStore.Deserialize(row.ToolsJson, new ToolSelectionSettings());
            SkillSelectionSettings skills = DatabaseConfigStore.Deserialize(row.SkillsJson, new SkillSelectionSettings());

            // 仅迁移旧种子的只读裁剪形态，避免覆盖用户自定义的 planner 工具配置。
            bool legacyTools = tools.Include.Count > 0 ||
                               tools.Exclude.Count > 0 ||
                               tools.ExcludeCategories.Count > 0;
            bool scriptsDisabled = skills.EnableScripts == false;
            if (!legacyTools && !scriptsDisabled)
            {
                continue;
            }

            row.ToolsJson = """{"include":[],"exclude":[],"excludeCategories":[]}""";
            skills.Mode = "all";
            skills.Names = [];
            skills.Include = [];
            skills.Exclude = [];
            skills.EnableScripts = null;
            row.SkillsJson = JsonSerializer.Serialize(skills, JsonOptions);
            await repo.UpdateAsync(row).ConfigureAwait(false);
            converted++;
        }

        await database.SetMarkerAsync(Marker).ConfigureAwait(false);
        if (converted > 0)
        {
            logger.Info("skills", $"planner 档案能力迁移完成：{converted} 个档案恢复完整工具表与技能脚本能力。");
        }

        return converted;
    }
}
