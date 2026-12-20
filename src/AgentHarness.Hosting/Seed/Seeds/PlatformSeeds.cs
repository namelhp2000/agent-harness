using AgentHarness.Data;

namespace AgentHarness.Hosting.Seed.Seeds;

/// <summary>平台层：模型档案（profile=standard，layer=platform）。密钥只记录环境变量名。</summary>
[SeedData(210, Profile = SeedProfiles.Standard, Layer = SeedLayers.Platform)]
public sealed class PlatformModelSeed : ISqlSugarEntitySeedData<ModelConfigEntity>
{
    public IEnumerable<ModelConfigEntity> HasData() => Create();

    public static IReadOnlyList<ModelConfigEntity> Create() =>
    [
        new()
        {
            Name = "default",
            Provider = "openai",
            Model = "gpt-4o-mini",
            BaseUrl = "https://api.openai.com/v1",
            ApiVersion = "2024-10-21",
            TimeoutSeconds = 180,
            MaxRetries = 2,
            ApiKeyEnv = "OPENAI_API_KEY",
            Enabled = true,
            IsDefault = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Name = "deepseek",
            Provider = "deepseek",
            Model = "deepseek-chat",
            BaseUrl = "https://api.deepseek.com/v1",
            ApiVersion = "2024-10-21",
            TimeoutSeconds = 120,
            MaxRetries = 2,
            ApiKeyEnv = "DEEPSEEK_API_KEY",
            Description = "DeepSeek 官方 API；密钥只从 DEEPSEEK_API_KEY 读取",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Name = "ollama",
            Provider = "ollama",
            Model = "llama3.2",
            BaseUrl = "http://localhost:11434/v1",
            ApiVersion = "2024-10-21",
            TimeoutSeconds = 300,
            MaxRetries = 1,
            Description = "本地或远程 Ollama（OpenAI 兼容 /v1），无需 API Key；可用 OLLAMA_HOST / HARNESS_OLLAMA_BASE_URL 覆盖地址",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Name = "openai",
            Provider = "openai",
            Model = "gpt-4o-mini",
            BaseUrl = "https://api.openai.com/v1",
            ApiVersion = "2024-10-21",
            TimeoutSeconds = 180,
            MaxRetries = 2,
            ApiKeyEnv = "OPENAI_API_KEY",
            Description = "OpenAI 官方 API（系统内置基线）",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Name = "azure-openai",
            Provider = "azure-openai",
            Model = "gpt-4o-mini",
            BaseUrl = "https://YOUR-RESOURCE.openai.azure.com",
            ApiVersion = "2024-10-21",
            TimeoutSeconds = 180,
            MaxRetries = 2,
            ApiKeyEnv = "AZURE_OPENAI_API_KEY",
            Description = "Azure OpenAI；运行时用 AZURE_OPENAI_ENDPOINT / AZURE_OPENAI_API_VERSION 覆盖（系统内置基线）",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
        new()
        {
            Name = "mock",
            Provider = "mock",
            Model = "mock",
            BaseUrl = string.Empty,
            ApiVersion = "2024-10-21",
            TimeoutSeconds = 30,
            MaxRetries = 0,
            Description = "离线 Mock 模型，用于无密钥演示与自测（系统内置基线）",
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        },
    ];
}

/// <summary>平台层：智能体档案（profile=standard，layer=platform）。</summary>
[SeedData(220, Profile = SeedProfiles.Standard, Layer = SeedLayers.Platform)]
public sealed class PlatformAgentSeed : ISqlSugarEntitySeedData<AgentConfigEntity>
{
    public IEnumerable<AgentConfigEntity> HasData() => Create();

    public static IReadOnlyList<AgentConfigEntity> Create() =>
    [
        Agent(
            id: "default",
            name: "HarnessAgent",
            description: "通用任务智能体（默认档案）",
            model: "default",
            instructions: null,
            mode: "execute",
            enableMemory: true,
            toolsJson: """{"include":[],"exclude":[],"excludeCategories":[]}""",
            skillsJson: """{"mode":"all","names":[],"include":[],"exclude":[],"additionalPaths":[]}""",
            isDefault: true),
        Agent(
            id: "researcher",
            name: "只读研究员",
            description: "只做调查与总结，禁用写文件/命令/脚本，适合资料检索与代码阅读。",
            model: "default",
            instructions: "你是一名只读研究员。只使用只读工具调查事实并给出带引用的结论；绝不修改文件、执行命令或运行脚本。",
            mode: "execute",
            enableMemory: true,
            toolsJson: """
                {"include":["read_file","list_directory","search_files","grep","now","http_get","memory_*","todos_*","demo__*","get_agent_mode","set_agent_mode"],"exclude":["write_file","create_directory","delete_file","run_command"],"excludeCategories":["shell"]}
                """,
            skillsJson: """{"mode":"selected","names":["workspace-inspector"],"enableScripts":false,"include":[],"exclude":[],"additionalPaths":[]}"""),
        Agent(
            id: "coder",
            name: "编码助手",
            description: "面向代码修改：文件写工具 + 技能 + 待办，禁用网络抓取。",
            model: "default",
            instructions: "你是一名严谨的编码助手。修改前先阅读相关代码，写操作前说明意图，完成后给出改动摘要与验证方式。",
            mode: "execute",
            enableMemory: true,
            toolsJson: """{"include":[],"exclude":["http_get"],"excludeCategories":["network"]}""",
            skillsJson: """{"mode":"all","names":[],"include":[],"exclude":[],"additionalPaths":[]}"""),
        Agent(
            id: "planner",
            name: "计划模式助手",
            description: "以 plan 模式启动：先只读分析并给出计划；切换到 execute 后获得完整工具（写/命令按审批执行）。",
            model: "default",
            instructions: "你是一名规划助手。先输出可执行计划并等待用户同意；plan 模式下写文件、命令与技能脚本会被运行时拦截，切换到 execute 后即可按审批规则执行。",
            mode: "plan",
            enableMemory: false,
            // 不能按模式静态裁剪工具：plan 模式由运行时的受限模式拦截写/命令/脚本，
            // 否则 set_agent_mode 切到 execute 后仍然缺工具（web-search 等技能无法执行）。
            toolsJson: """{"include":[],"exclude":[],"excludeCategories":[]}""",
            skillsJson: """{"mode":"all","names":[],"include":[],"exclude":[],"additionalPaths":[]}"""),
    ];

    private static AgentConfigEntity Agent(
        string id,
        string name,
        string description,
        string model,
        string? instructions,
        string mode,
        bool enableMemory,
        string toolsJson,
        string skillsJson,
        bool isDefault = false) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Model = model,
        Instructions = instructions,
        Mode = mode,
        MaxIterations = 12,
        MaxToolCalls = 40,
        MaxToolResultChars = 32000,
        ToolTimeoutSeconds = 120,
        Temperature = 0.3,
        CompactionTokenBudget = 48000,
        EnableAgentMode = true,
        EnableTodo = true,
        EnableMemory = enableMemory,
        EnableSkills = true,
        EnableCompaction = true,
        ToolsJson = Normalize(toolsJson),
        SkillsJson = Normalize(skillsJson),
        McpServersJson = null,
        Enabled = true,
        IsDefault = isDefault,
        IsSystem = true,
        UpdatedAt = DateTime.UtcNow,
    };

    private static string Normalize(string json)
        => string.Join(' ', json.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>平台层：工具配置（profile=standard，layer=platform）。</summary>
[SeedData(230, Profile = SeedProfiles.Standard, Layer = SeedLayers.Platform)]
public sealed class PlatformToolSeed : ISqlSugarEntitySeedData<ToolConfigEntity>
{
    public IEnumerable<ToolConfigEntity> HasData() => Create();

    public static IReadOnlyList<ToolConfigEntity> Create() =>
    [
        Module("file", "file", true, "文件工具：读/写/删除/搜索",
            """{"enableWrite":true,"enableDelete":true,"maxReadBytes":2000000,"maxSearchResults":300}"""),
        Module("shell", "shell", false, "命令工具：受黑名单与超时约束",
            """{"timeoutSeconds":30,"maxOutputChars":8000}"""),
        Module("http", "http", true, "网络抓取工具：可限制字符数与主机",
            """{"maxChars":12000,"timeoutSeconds":25}"""),
        Module("time", "time", true, "时间工具：返回指定时区的当前时间",
            """{"defaultTimezone":"Asia/Shanghai"}"""),
        Module("todo", "todo", true, "待办上下文提供器（计划跟踪）", "{}"),
        Tool("read_file", "file", "读取工作区文本文件"),
        Tool("list_directory", "file", "列出工作区目录"),
        Tool("search_files", "file", "按文件名搜索"),
        Tool("grep", "file", "按内容搜索"),
        Tool("write_file", "file", "写入文本文件"),
        Tool("edit_file", "file", "精确替换文件片段并返回 diff"),
        Tool("create_directory", "file", "创建目录"),
        Tool("delete_file", "file", "删除文件"),
        Tool("run_command", "shell", "执行受限 shell 命令"),
        Tool("http_get", "http", "抓取 HTTP 页面"),
        Tool("now", "time", "获取当前时间"),
        Tool("get_agent_mode", "system", "读取计划/执行模式"),
        Tool("set_agent_mode", "system", "切换计划/执行模式"),
        Tool("todos_add", "todo", "添加待办"),
        Tool("todos_complete", "todo", "完成待办"),
        Tool("todos_remove", "todo", "删除待办"),
        Tool("todos_get_remaining", "todo", "读取未完成待办"),
        Tool("memory_write", "memory", "写入会话记忆"),
        Tool("memory_read", "memory", "读取会话记忆"),
        Tool("memory_list", "memory", "列出会话记忆"),
    ];

    private static ToolConfigEntity Module(
        string name,
        string category,
        bool enabled,
        string description,
        string settingsJson) => Row(name, "module", category, enabled, description, settingsJson);

    private static ToolConfigEntity Tool(string name, string category, string description)
        => Row(name, "tool", category, true, description, "{}");

    private static ToolConfigEntity Row(
        string name,
        string kind,
        string category,
        bool enabled,
        string description,
        string settingsJson) => new()
    {
        Name = name,
        Kind = kind,
        Category = category,
        Enabled = enabled,
        Description = description,
        SettingsJson = settingsJson,
        IsSystem = true,
        UpdatedAt = DateTime.UtcNow,
    };
}

/// <summary>
/// 平台层：MCP 服务器（profile=standard，layer=platform）。
/// - demo 使用仓库内 .NET 服务器，默认启用，用于离线连通性验证；
/// - npx 系列引用官方 npm 包，无需密钥的默认停用：首次启动要联网下载依赖，
///   无 npx/无网络时启用会刷错误日志，管理员确认环境后一键启用即可；
/// - 需要密钥的只作为禁用示例，env 使用 ${ENV} 占位符，绝不写入真实密钥。
/// </summary>
[SeedData(240, Profile = SeedProfiles.Standard, Layer = SeedLayers.Platform)]
public sealed class PlatformMcpSeed : ISqlSugarEntitySeedData<McpServerConfigEntity>
{
    /// <summary>仓库相对路径；Web 启动时解析为最新构建产物。</summary>
    public const string DemoServerAssembly =
        "mcp-servers/AgentHarness.DemoMcpServer/bin/Debug/net11.0/AgentHarness.DemoMcpServer.dll";

    /// <summary>工作目录占位符：运行期解析为 &lt;repo&gt;/workspace，迁移机器无需改配置。</summary>
    public const string WorkspacePlaceholder = "${WORKSPACE}";

    public IEnumerable<McpServerConfigEntity> HasData() => Create();

    public static IReadOnlyList<McpServerConfigEntity> Create() =>
    [
        Demo(),
        Npx(
            "filesystem",
            "@modelcontextprotocol/server-filesystem",
            ["${WORKSPACE}"],
            "内置示例（npx stdio，默认停用）：官方 filesystem 服务器，仅暴露 ${WORKSPACE} 目录；无需密钥。"),
        Npx(
            "memory",
            "@modelcontextprotocol/server-memory",
            [],
            "内置示例（npx stdio，默认停用）：官方 memory 知识图谱服务器；无需密钥。"),
        Npx(
            "sequential-thinking",
            "@modelcontextprotocol/server-sequential-thinking",
            [],
            "内置示例（npx stdio，默认停用）：官方顺序思考服务器；无需密钥。"),
        Npx(
            "everything",
            "@modelcontextprotocol/server-everything",
            [],
            "内置示例（npx stdio，默认停用）：官方 everything 全能力服务器，适合验证握手与工具发现；无需密钥。"),
        Npx(
            "puppeteer",
            "@modelcontextprotocol/server-puppeteer",
            [],
            "内置示例（npx stdio，默认停用）：官方 Puppeteer 浏览器服务器；无需密钥，" +
            "但首次运行会下载 Chromium，耗时与体积较大，仅在需要浏览器自动化时启用。",
            timeoutSeconds: 180),
        Npx(
            "github",
            "@modelcontextprotocol/server-github",
            [],
            "禁用示例（npx stdio）：官方 GitHub 服务器，需要 GITHUB_PERSONAL_ACCESS_TOKEN。" +
            "种子只保存环境变量占位符，请设置真实令牌后再启用。",
            env: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["GITHUB_PERSONAL_ACCESS_TOKEN"] = "${GITHUB_PERSONAL_ACCESS_TOKEN}",
            }),
        Npx(
            "brave-search",
            "@modelcontextprotocol/server-brave-search",
            [],
            "禁用示例（npx stdio）：官方 Brave Search 服务器，需要 BRAVE_API_KEY。" +
            "种子只保存环境变量占位符，请设置真实密钥后再启用。",
            env: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["BRAVE_API_KEY"] = "${BRAVE_API_KEY}",
            }),
        Npx(
            "slack",
            "@modelcontextprotocol/server-slack",
            [],
            "禁用示例（npx stdio）：官方 Slack 服务器，需要 SLACK_BOT_TOKEN 与 SLACK_TEAM_ID。" +
            "种子只保存环境变量占位符，请设置真实令牌后再启用。",
            env: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SLACK_BOT_TOKEN"] = "${SLACK_BOT_TOKEN}",
                ["SLACK_TEAM_ID"] = "${SLACK_TEAM_ID}",
            }),
    ];

    /// <summary>仓库内 demo：本地 dotnet 进程，不依赖网络，保持默认启用。</summary>
    private static McpServerConfigEntity Demo() => Row(
        name: "demo",
        command: "dotnet",
        args: [DemoServerAssembly],
        description: "内置演示 MCP：仓库内 .NET stdio 服务器，离线可用（含资源/提示词示例）。",
        enabled: true,
        timeoutSeconds: 60,
        exposeResourcesAsTools: true,
        exposePromptsAsTools: true,
        toolDeny: new[] { "skills_*" });

    private static McpServerConfigEntity Npx(
        string name,
        string package,
        string[] extraArgs,
        string description,
        int timeoutSeconds = 120,
        Dictionary<string, string>? env = null,
        bool enabled = false) => Row(
        name,
        "npx",
        ["-y", package, .. extraArgs],
        description,
        enabled,
        timeoutSeconds,
        env: env);

    private static McpServerConfigEntity Row(
        string name,
        string command,
        string[] args,
        string description,
        bool enabled,
        int timeoutSeconds,
        Dictionary<string, string>? env = null,
        bool exposeResourcesAsTools = false,
        bool exposePromptsAsTools = false,
        string[]? toolDeny = null) => new()
    {
        Name = name,
        Transport = "stdio",
        Command = command,
        Description = description,
        ArgsJson = System.Text.Json.JsonSerializer.Serialize(args),
        EnvJson = System.Text.Json.JsonSerializer.Serialize(
            env ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Cwd = WorkspacePlaceholder,
        Url = string.Empty,
        HeadersJson = "{}",
        Source = "seed",
        Enabled = enabled,
        RequireApproval = false,
        Required = false,
        TimeoutSeconds = timeoutSeconds,
        ReconnectEnabled = true,
        MaxReconnectAttempts = 2,
        ReconnectBaseDelayMs = 2000,
        ReconnectMaxDelayMs = 30000,
        MaxOutputChars = 100000,
        ToolAllowJson = "[]",
        ToolDenyJson = System.Text.Json.JsonSerializer.Serialize(toolDeny ?? Array.Empty<string>()),
        ExposeResourcesAsTools = exposeResourcesAsTools,
        ExposePromptsAsTools = exposePromptsAsTools,
        IsSystem = true,
        UpdatedAt = DateTime.UtcNow,
    };
}
