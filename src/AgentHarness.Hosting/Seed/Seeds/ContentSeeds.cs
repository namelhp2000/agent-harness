using AgentHarness.Data;

namespace AgentHarness.Hosting.Seed.Seeds;

/// <summary>内容层：技能配置（profile=standard，layer=content）。</summary>
[SeedData(250, Profile = SeedProfiles.Standard, Layer = SeedLayers.Content)]
public sealed class ContentSkillSeed : ISqlSugarEntitySeedData<SkillConfigEntity>
{
    public IEnumerable<SkillConfigEntity> HasData() => Create();

    public static IReadOnlyList<SkillConfigEntity> Create() =>
    [
        new()
        {
            Name = "skills",
            Kind = "directory",
            Path = "skills",
            Description = "技能目录",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Name = "answer-format",
            Kind = "inline",
            Description = "统一回答格式：结论先行，再给依据与下一步。",
            Body = "## 回答格式\n1. 先给一句结论；\n2. 再列 2-4 条依据；\n3. 最后给出下一步建议或待确认问题。",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>内容层：审批规则（profile=standard，layer=content）。自然键为 tool|category。</summary>
[SeedData(260, Profile = SeedProfiles.Standard, Layer = SeedLayers.Content)]
public sealed class ContentApprovalRuleSeed : ISqlSugarEntitySeedData<ApprovalRuleEntity>
{
    public IEnumerable<ApprovalRuleEntity> HasData() => Create();

    public static IReadOnlyList<ApprovalRuleEntity> Create() =>
    [
        Allow("read_file"),
        Allow("list_directory"),
        Allow("search_files"),
        Allow("grep"),
        Allow("now"),
        Allow("memory_*"),
        Allow("todos_*"),
    ];

    private static ApprovalRuleEntity Allow(string tool) => new()
    {
        ToolPattern = tool,
        Category = null,
        Decision = "allow",
        IsSystem = true,
        CreatedAt = DateTime.UtcNow,
    };
}

/// <summary>演示层：示例模型（profile=demo，layer=demo）。</summary>
[SeedData(410, Profile = SeedProfiles.Demo, Layer = SeedLayers.Demo)]
public sealed class DemoModelSeed : ISqlSugarEntitySeedData<ModelConfigEntity>
{
    public IEnumerable<ModelConfigEntity> HasData() =>
    [
        new()
        {
            Name = "demo-echo",
            Provider = "mock",
            Model = "mock",
            Description = "演示层示例模型：离线回显，用于体验多智能体与配置继承。",
            TimeoutSeconds = 30,
            MaxRetries = 0,
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>演示层：示例智能体（profile=demo，layer=demo）。</summary>
[SeedData(420, Profile = SeedProfiles.Demo, Layer = SeedLayers.Demo)]
public sealed class DemoAgentSeed : ISqlSugarEntitySeedData<AgentConfigEntity>
{
    public IEnumerable<AgentConfigEntity> HasData() =>
    [
        new()
        {
            Id = "demo-assistant",
            Name = "演示助手",
            Description = "演示层示例智能体：使用离线回显模型，适合首次体验。",
            Model = "demo-echo",
            Instructions = "你是演示助手。用简洁中文回答，并在需要时说明这是演示数据。",
            Mode = "execute",
            MaxIterations = 12,
            MaxToolCalls = 40,
            MaxToolResultChars = 32000,
            ToolTimeoutSeconds = 120,
            Temperature = 0.3,
            CompactionTokenBudget = 48000,
            EnableAgentMode = true,
            EnableTodo = true,
            EnableMemory = true,
            EnableSkills = true,
            EnableCompaction = true,
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>演示层：示例内联技能（profile=demo，layer=demo）。</summary>
[SeedData(430, Profile = SeedProfiles.Demo, Layer = SeedLayers.Demo)]
public sealed class DemoSkillSeed : ISqlSugarEntitySeedData<SkillConfigEntity>
{
    public IEnumerable<SkillConfigEntity> HasData() =>
    [
        new()
        {
            Name = "demo-greeting",
            Kind = "inline",
            Description = "演示层内联技能：统一问候语。",
            Body = "## 问候\n先问候用户，再用一句话说明当前是演示模式。",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>演示层：示例审批规则（profile=demo，layer=demo）。</summary>
[SeedData(440, Profile = SeedProfiles.Demo, Layer = SeedLayers.Demo)]
public sealed class DemoApprovalRuleSeed : ISqlSugarEntitySeedData<ApprovalRuleEntity>
{
    public IEnumerable<ApprovalRuleEntity> HasData() =>
    [
        new()
        {
            ToolPattern = "demo__*",
            Category = null,
            Decision = "allow",
            IsSystem = true,
            CreatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>
/// 演示层：示例公告（profile=demo，layer=demo）。
/// 公告与系统告警共用 ah_notifications；自然键使用 DedupKey（seed:demo-welcome），
/// 只在 demo profile 注入，避免标准/生产库出现运营噪声。
/// </summary>
[SeedData(450, Profile = SeedProfiles.Demo, Layer = SeedLayers.Demo)]
public sealed class DemoNoticeSeed : ISqlSugarEntitySeedData<NotificationEntity>
{
    public const string DedupKey = "seed:demo-welcome";

    public IEnumerable<NotificationEntity> HasData() =>
    [
        new()
        {
            Type = "announcement",
            Level = "info",
            Title = "欢迎使用 Agent Harness（示例公告）",
            Body = "这是一条演示公告：可在「系统管理 → 公告管理」中编辑、下架或删除；" +
                   "标准/生产 profile 不会注入示例公告，避免干扰真实运营。",
            Source = "seed",
            TargetScope = "all",
            Status = "published",
            PublishAt = DateTime.UtcNow,
            Enabled = true,
            DedupKey = DedupKey,
            CreatedByName = "系统种子",
            Occurrences = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}
