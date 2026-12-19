using AgentHarness.Data;

namespace AgentHarness.Hosting.Seed.Samples;

// 代码种子示例：只在 demo profile 下加载，避免影响 standard/minimal 的基线数量。
// 适合“需要类型安全、复用常量/枚举、或随插件程序集分发的数据”；
// 大量可运营的静态数据优先使用 seed/*.json。

/// <summary>代码种子示例：模型档案。</summary>
[SeedData(100, Profile = SeedProfiles.Demo)]
public sealed class CodeDemoModelSeedData : ISqlSugarEntitySeedData<ModelConfigEntity>
{
    public IEnumerable<ModelConfigEntity> HasData() =>
    [
        new()
        {
            Name = "code-demo-model",
            Provider = "mock",
            Model = "mock",
            Description = "代码种子示例模型：离线回显，可在 demo profile 下直接体验。",
            TimeoutSeconds = 60,
            MaxRetries = 0,
            ExtraHeadersJson = "{}",
            Enabled = true,
            IsDefault = false,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>代码种子示例：智能体。</summary>
[SeedData(110, Profile = SeedProfiles.Demo)]
public sealed class CodeDemoAgentSeedData : ISqlSugarEntitySeedData<AgentConfigEntity>
{
    public IEnumerable<AgentConfigEntity> HasData() =>
    [
        new()
        {
            Id = "code-demo-agent",
            Name = "代码种子演示助手",
            Description = "代码种子示例智能体：引用 code-demo-model，演示类型安全的数据定义。",
            Model = "code-demo-model",
            Instructions = "你是代码种子演示助手。用简洁中文回答，并说明当前数据来自 C# 种子类。",
            Mode = "execute",
            MaxIterations = 8,
            MaxToolCalls = 20,
            MaxToolResultChars = 16000,
            ToolTimeoutSeconds = 60,
            Temperature = 0.2,
            CompactionTokenBudget = 24000,
            EnableAgentMode = true,
            EnableTodo = true,
            EnableMemory = true,
            EnableSkills = true,
            EnableCompaction = true,
            ToolsJson = "{\"include\":[\"now\"],\"exclude\":[],\"excludeCategories\":[]}",
            SkillsJson = "{\"include\":[],\"exclude\":[],\"additionalPaths\":[]}",
            Enabled = true,
            IsDefault = false,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>代码种子示例：MCP 服务器（默认禁用，避免演示数据尝试拉起外部进程）。</summary>
[SeedData(120, Profile = SeedProfiles.Demo)]
public sealed class CodeDemoMcpSeedData : ISqlSugarEntitySeedData<McpServerConfigEntity>
{
    public IEnumerable<McpServerConfigEntity> HasData() =>
    [
        new()
        {
            Name = "code-demo-mcp",
            Transport = "stdio",
            Command = "dotnet",
            ArgsJson = "[\"--version\"]",
            EnvJson = "{}",
            Source = "seed",
            Enabled = false,
            RequireApproval = false,
            Required = false,
            TimeoutSeconds = 30,
            ToolAllowJson = "[]",
            ToolDenyJson = "[]",
            ExposeResourcesAsTools = false,
            ExposePromptsAsTools = false,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>代码种子示例：技能；已有数据时不覆盖用户修改。</summary>
[SeedData(130, Profile = SeedProfiles.Demo)]
[IgnoreUpdateSeed]
public sealed class CodeDemoSkillSeedData : ISqlSugarEntitySeedData<SkillConfigEntity>
{
    public IEnumerable<SkillConfigEntity> HasData() =>
    [
        new()
        {
            Name = "code-demo-skill",
            Kind = "inline",
            Description = "代码种子示例技能：统一演示回答格式。",
            Body = "## 演示格式\n先说明数据来自代码种子，再给出结论。",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}
