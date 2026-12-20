using AgentHarness.Data;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Hosting.Seed.Seeds;

/// <summary>核心层：多智能体演示团队（引用配置中已有的 researcher/coder/planner 档案）。</summary>
[SeedData(45, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class DemoTeamSeed : ISqlSugarEntitySeedData<AgentTeamEntity>
{
    public const string TeamId = "demo-supervisor";

    public IEnumerable<AgentTeamEntity> HasData() =>
    [
        new()
        {
            Id = TeamId,
            Name = "演示 · 监督者团队",
            Description = "默认智能体监督并交接给 researcher / coder；用于验证多智能体闭环。",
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
    ];
}

/// <summary>演示团队成员。</summary>
[SeedData(46, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class DemoTeamMemberSeed : ISqlSugarEntitySeedData<AgentTeamMemberEntity>
{
    public IEnumerable<AgentTeamMemberEntity> HasData() =>
    [
        new()
        {
            TeamId = DemoTeamSeed.TeamId,
            MemberId = "lead",
            AgentId = "default",
            Name = "协调者",
            Role = "supervisor",
            SortOrder = 0,
            Weight = 1,
            Enabled = true,
            Instructions = "先拆解目标，再选择最合适的成员；每次只交接一个成员，并给出自包含简报。",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            TeamId = DemoTeamSeed.TeamId,
            MemberId = "researcher",
            AgentId = "researcher",
            Name = "研究员",
            Role = "worker",
            SortOrder = 10,
            Weight = 1,
            Enabled = true,
            Instructions = "只做调查与总结，给出事实、引用与不确定性；不要修改文件。",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            TeamId = DemoTeamSeed.TeamId,
            MemberId = "coder",
            AgentId = "coder",
            Name = "编码者",
            Role = "worker",
            SortOrder = 20,
            Weight = 1,
            Enabled = true,
            Instructions = "根据研究员结论实现改动；只输出变更说明与验证结果。",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}
