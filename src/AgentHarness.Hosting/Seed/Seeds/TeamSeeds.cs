using System.Text.Json;
using AgentHarness.Data;
using AgentHarness.Hosting.Seed;
using SqlSugar;

namespace AgentHarness.Hosting.Seed.Seeds;

/// <summary>
/// 核心层：多智能体内置演示团队。成员只引用现有内置 agent profile，
/// 不复制模型/密钥；默认启用但不会自动运行。自然键为团队 Id，
/// missing-only 与重复执行只补缺失项，不覆盖用户改过的同名团队。
/// </summary>
[SeedData(45, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
[IgnoreUpdateSeed]
public sealed class DemoTeamSeed : ISqlSugarEntitySeedData<AgentTeamEntity>
{
    public const string SupervisorTeamId = "demo-supervisor";

    public const string SequentialTeamId = "demo-sequential";

    public const string ParallelTeamId = "demo-parallel";

    public IEnumerable<AgentTeamEntity> HasData() =>
    [
        new()
        {
            Id = SupervisorTeamId,
            Name = "演示 · 监督者团队",
            Description = "默认智能体监督并交接给 researcher / coder；用于验证多智能体监督与交接闭环。",
            Strategy = "supervisor",
            FailurePolicy = "continue",
            MaxMembers = 3,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 50_000,
            MaxWallClockSeconds = 300,
            MaxHandoffs = 4,
            MaxRetries = 1,
            SupervisorMemberId = "lead",
            Enabled = true,
            IsSystem = true,
            SeedSource = "code:DemoTeamSeed",
            CreatedBy = "seed",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Id = SequentialTeamId,
            Name = "演示 · 顺序写作流水线",
            Description = "研究员 → 写作者 → 审校者：顺序执行并逐级传递结构化结果，用于验证 sequential 编排。",
            Strategy = "sequential",
            FailurePolicy = "continue",
            MaxMembers = 3,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 60_000,
            MaxWallClockSeconds = 600,
            MaxHandoffs = 0,
            MaxRetries = 1,
            Enabled = true,
            IsSystem = true,
            SeedSource = "code:DemoTeamSeed",
            CreatedBy = "seed",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Id = ParallelTeamId,
            Name = "演示 · 并行研究团队",
            Description = "三个只读研究 worker 并行 fan-out，再按权重聚合；用于验证 parallel 编排与并发上限。",
            Strategy = "parallel",
            FailurePolicy = "continue",
            MaxMembers = 3,
            MaxConcurrency = 3,
            MaxDepth = 1,
            MaxTokens = 80_000,
            MaxWallClockSeconds = 600,
            MaxHandoffs = 0,
            MaxRetries = 1,
            Enabled = true,
            IsSystem = true,
            SeedSource = "code:DemoTeamSeed",
            CreatedBy = "seed",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>
/// 内置团队成员的只读工具收窄修复：仅补齐 ToolAllowJson 为空的内置行，
/// 不覆盖用户自行配置过的能力收窄；供旧库升级使用。
/// </summary>
public static class DemoTeamSeedRepair
{
    public static async Task<int> ApplyAsync(HarnessDatabase database)
    {
        using SqlSugarClient db = database.CreateIsolatedClient();
        string[] demoIds = [DemoTeamSeed.SupervisorTeamId, DemoTeamSeed.SequentialTeamId, DemoTeamSeed.ParallelTeamId];
        List<string> teamIds = await db.Queryable<AgentTeamEntity>()
            .Where(team => demoIds.Contains(team.Id))
            .Select(team => team.Id)
            .ToListAsync()
            .ConfigureAwait(false);
        if (teamIds.Count == 0)
        {
            return 0;
        }

        List<int> memberIds = await db.Queryable<AgentTeamMemberEntity>()
            .Where(member => teamIds.Contains(member.TeamId) && member.ToolAllowJson == null)
            .Select(member => member.Id)
            .ToListAsync()
            .ConfigureAwait(false);
        if (memberIds.Count == 0)
        {
            return 0;
        }

        string json = JsonSerializer.Serialize(DemoTeamMemberSeed.ReadOnlyTools);
        await db.Updateable<AgentTeamMemberEntity>()
            .SetColumns(member => new AgentTeamMemberEntity
            {
                ToolAllowJson = json,
                UpdatedAt = DateTime.UtcNow,
            })
            .In(memberIds.Cast<object>().ToArray())
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return memberIds.Count;
    }
}
[SeedData(46, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
[IgnoreUpdateSeed]
public sealed class DemoTeamMemberSeed : ISqlSugarEntitySeedData<AgentTeamMemberEntity>
{
    public IEnumerable<AgentTeamMemberEntity> HasData() => CreateAll();

    /// <summary>供单测直接复用，避免测试复制种子内容。</summary>
    public static IReadOnlyList<AgentTeamMemberEntity> CreateAll() =>
    [
        // supervisor + handoff
        Member(DemoTeamSeed.SupervisorTeamId, "lead", "default", "协调者", "supervisor", 0,
            "先拆解目标，再选择最合适的成员；每次只交接一个成员，并给出自包含简报。"),
        Member(DemoTeamSeed.SupervisorTeamId, "researcher", "researcher", "研究员", "worker", 10,
            "只做调查与总结，给出事实、引用与不确定性；不要修改文件。"),
        Member(DemoTeamSeed.SupervisorTeamId, "coder", "coder", "编码者", "worker", 20,
            "根据研究员结论给出实现方案与验证步骤；不要直接写入文件。"),

        // sequential：研究 → 写作 → 审校
        Member(DemoTeamSeed.SequentialTeamId, "research", "researcher", "研究员", "worker", 0,
            "先做只读调查，输出可核验的事实清单、引用与未决问题，供写作者使用。"),
        Member(DemoTeamSeed.SequentialTeamId, "writer", "default", "写作者", "worker", 10,
            "基于上一阶段的研究结果撰写完整初稿；不要臆造来源，缺少信息时明确标注假设。"),
        Member(DemoTeamSeed.SequentialTeamId, "reviewer", "coder", "审校者", "reviewer", 20,
            "审校初稿的事实一致性、结构与可执行性；输出最终稿与仍需确认的问题清单。"),

        // parallel：三个只读研究 worker
        Member(DemoTeamSeed.ParallelTeamId, "research-a", "researcher", "研究员 A", "worker", 0,
            "从架构与可维护性角度独立调查，输出要点与风险。"),
        Member(DemoTeamSeed.ParallelTeamId, "research-b", "researcher", "研究员 B", "worker", 10,
            "从安全、权限与数据隔离角度独立调查，输出要点与风险。"),
        Member(DemoTeamSeed.ParallelTeamId, "research-c", "researcher", "研究员 C", "worker", 20,
            "从测试、可观测性与运维角度独立调查，输出要点与风险。"),
    ];

    /// <summary>
    /// 种子成员统一收窄为只读工具：避免小模型误调用写工具触发审批而卡住演示。
    /// 只保留 default/researcher/coder 三个档案都实际注册的基础工具。
    /// </summary>
    public static readonly IReadOnlyList<string> ReadOnlyTools =
    [
        "read_file",
        "list_directory",
        "search_files",
        "grep",
        "now",
    ];

    private static AgentTeamMemberEntity Member(
        string teamId,
        string memberId,
        string agentId,
        string name,
        string role,
        int sortOrder,
        string instructions) => new()
    {
        TeamId = teamId,
        MemberId = memberId,
        AgentId = agentId,
        Name = name,
        Role = role,
        SortOrder = sortOrder,
        Weight = 1,
        Enabled = true,
        ToolAllowJson = JsonSerializer.Serialize(ReadOnlyTools),
        Instructions = instructions,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
}
