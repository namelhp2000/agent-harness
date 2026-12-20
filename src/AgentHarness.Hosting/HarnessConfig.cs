using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;

namespace AgentHarness.Hosting;

/// <summary>
/// 非敏感配置（可提交到仓库）。密钥只能来自环境变量。
/// 配置分三层：
/// 1) 全局能力层（models / tools / skills / mcpServers / 各 harness 模块）；
/// 2) 智能体档案层（agents）：每个档案可以覆盖模型、指令、工具白名单、技能、MCP 与模块开关；
/// 3) 运行期覆盖（环境变量 / CLI 参数），只影响敏感信息与少量运行参数。
/// </summary>
public sealed class HarnessConfig
{
    /// <summary>配置结构版本；v2 引入 agents / models / 细粒度工具配置。</summary>
    public int Version { get; set; } = 2;

    /// <summary>默认模型（同时是模型档案 "default" 的定义）。</summary>
    public ModelSettings Model { get; set; } = new();

    /// <summary>额外模型档案：名称 → 连接参数。智能体通过 agent.model 引用。</summary>
    public Dictionary<string, ModelSettings> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>默认智能体的基础设置（所有档案都从它继承）。</summary>
    public AgentSettings Agent { get; set; } = new();

    /// <summary>默认智能体档案 ID。</summary>
    public string DefaultAgent { get; set; } = "default";

    /// <summary>智能体档案：名称 → 覆盖项。为空时只有 "default" 一个档案。</summary>
    public Dictionary<string, AgentProfileSettings> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ToolsSettings Tools { get; set; } = new();

    public SkillsSettings Skills { get; set; } = new();

    public MemorySettings Memory { get; set; } = new();

    public SessionsSettings Sessions { get; set; } = new();

    public ApprovalSettings Approval { get; set; } = new();

    public CompactionSettings Compaction { get; set; } = new();

    public TelemetrySettings Telemetry { get; set; } = new();

    public WebSettings Web { get; set; } = new();

    /// <summary>运行中消息注入（对应 agent-framework 的 MessageInjectingChatClient）。</summary>
    public MessageInjectionSettings MessageInjection { get; set; } = new();

    /// <summary>反问 / 澄清：信息不全时先提问，回答后继续本轮。</summary>
    public ElicitationSettings Elicitation { get; set; } = new();

    /// <summary>评测循环（对应 agent-framework 的 LoopAgent）。</summary>
    public LoopAgentSettings LoopAgent { get; set; } = new();

    /// <summary>后台智能体（对应 agent-framework 的 BackgroundAgentsProvider）。</summary>
    public BackgroundAgentsSettings BackgroundAgents { get; set; } = new();

    public List<McpServerConfig> McpServers { get; set; } = [];

    /// <summary>多模态图片对话（/api/chat 的 images 字段）。</summary>
    public MultimodalSettings Multimodal { get; set; } = new();

    /// <summary>项目规则文件（AGENTS.md / CLAUDE.md / .harness/rules）的发现与注入。</summary>
    public ProjectRulesSettings ProjectRules { get; set; } = new();

    /// <summary>自定义斜杠命令（只展开为提示词，不执行外部命令）。</summary>
    public CommandsSettings Commands { get; set; } = new();

    /// <summary>固定扩展点 hooks（默认关闭；开启后执行管理员配置的本地命令）。</summary>
    public HooksSettings Hooks { get; set; } = new();

    /// <summary>工作区结构摘要（仓库地图）。</summary>
    public RepoMapSettings RepoMap { get; set; } = new();

    /// <summary>系统提示组装：稳定前缀 + 动态上下文，以及可选的前缀缓存标记。</summary>
    public SystemPromptSettings SystemPrompt { get; set; } = new();

    /// <summary>数据库持久化配置（默认 SQLite；改连接串即可切 MySQL/PostgreSQL）。</summary>
    public DatabaseSettings Database { get; set; } = new();

    /// <summary>启动种子：missing-only 补齐缺失基线，force 重置系统内置项（用户新增项始终保留）。</summary>
    public SeedSettings Seed { get; set; } = new();

    /// <summary>日志中心：异常/操作/登录日志的级别、保留天数、异步队列与脱敏策略。</summary>
    public LogSettings Logs { get; set; } = new();

    /// <summary>会话事件/分支/检查点的保留与配额；默认保守（180 天、50 分支/会话）。</summary>
    public RetentionSettings Retention { get; set; } = new();

    /// <summary>插件加载配置：程序集路径或目录扫描。</summary>
    public PluginsSettings Plugins { get; set; } = new();

    /// <summary>
    /// 运行期工具排除规则（来自数据库中的工具开关），不写入 appsettings。
    /// 与智能体档案的工具选择规则叠加：任一排除即不暴露。
    /// </summary>
    [JsonIgnore]
    public List<string> ToolExcludes { get; set; } = [];
}

/// <summary>
/// 项目规则文件：把仓库里的 AGENTS.md / CLAUDE.md / .harness/rules/*.md 分层注入系统指令。
/// 只读发现，不写入、不执行；文件内容按字符上限截断并标注来源。
/// </summary>
public sealed class ProjectRulesSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>规则文件名（同一目录内按顺序决定优先级）。</summary>
    public List<string> FileNames { get; set; } = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>相对各目录的规则目录，其中的 *.md 全部加载。</summary>
    public List<string> Directories { get; set; } = [".harness/rules"];

    /// <summary>工作区下的扫描深度：0 只扫根目录，1 含一级子目录。</summary>
    public int MaxDepth { get; set; } = 2;

    /// <summary>是否加载工作区上层目录的规则。</summary>
    public bool IncludeParentDirectories { get; set; } = true;

    public int MaxFileChars { get; set; } = 12000;

    public int MaxTotalChars { get; set; } = 32000;
}

/// <summary>自定义斜杠命令：只做提示词展开，不执行任何外部命令。</summary>
public sealed class CommandsSettings
{
    public bool Enabled { get; set; } = true;

    public List<CommandSettings> Items { get; set; } = [];
}

public sealed class CommandSettings
{
    /// <summary>命令名（不含前导 /），大小写不敏感。</summary>
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>提示词模板；{args} 替换为用户参数，不含占位符时参数追加到末尾。</summary>
    public string Template { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public bool AllowArguments { get; set; } = true;
}

/// <summary>
/// 固定扩展点 hooks：默认关闭。开启后会在 run_start / run_end / pre_tool / post_tool
/// 执行管理员配置的本地命令；命令不是模型生成的，且有超时、输出上限与审计。
/// </summary>
public sealed class HooksSettings
{
    public bool Enabled { get; set; }

    public int MaxOutputChars { get; set; } = 4000;

    public List<HookSettings> Items { get; set; } = [];
}

public sealed class HookSettings
{
    /// <summary>run_start | run_end | pre_tool | post_tool。</summary>
    public string Event { get; set; } = "pre_tool";

    public string Command { get; set; } = string.Empty;

    /// <summary>工具名通配，仅对 pre_tool/post_tool 生效。</summary>
    public string Match { get; set; } = "*";

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>ignore（默认）| abort（pre_tool/run_start 失败即中止运行）。</summary>
    public string FailurePolicy { get; set; } = "ignore";
}

/// <summary>仓库地图：工作区结构摘要，限制深度/条目/字符并按 TTL 缓存。</summary>
public sealed class RepoMapSettings
{
    public bool Enabled { get; set; } = true;

    public int MaxDepth { get; set; } = 3;

    public int MaxEntries { get; set; } = 400;

    public int MaxChars { get; set; } = 6000;

    public int RefreshSeconds { get; set; } = 60;
}

public sealed class PluginsSettings
{    public bool Enabled { get; set; } = true;

    /// <summary>显式声明的插件程序集（相对仓库根或绝对路径）。</summary>
    public List<PluginAssemblySettings> Assemblies { get; set; } = [];

    /// <summary>插件目录：扫描其中所有 *.dll 并发现 IHarnessPlugin 实现。</summary>
    public List<string> Directories { get; set; } = [];
}

public sealed class PluginAssemblySettings
{
    public string Path { get; set; } = string.Empty;

    /// <summary>限定加载的类型（全名或短名）；为空表示扫描程序集内所有 IHarnessPlugin。</summary>
    public List<string> Types { get; set; } = [];

    public bool Enabled { get; set; } = true;

    /// <summary>为 true 时程序集缺失会导致启动失败。</summary>
    public bool Required { get; set; }
}

public sealed class SeedSettings
{
    /// <summary>是否在启动时执行种子；关闭后不会自动创建管理员/菜单/基线配置。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>missing-only（默认，只补缺失）| force（重置系统内置项）。</summary>
    public string Mode { get; set; } = "missing-only";

    /// <summary>种子 profile：minimal（核心）/ standard（核心+平台+内容）/ demo（全部含演示数据）。</summary>
    public string Profile { get; set; } = "standard";

    /// <summary>
    /// 初始管理员明文密码（仅限首次初始化；优先级：环境变量 &gt; 此处 &gt; 随机生成）。
    /// 明文只用于创建那一刻写入哈希，不会回写配置文件；生产环境建议留空并改用环境变量。
    /// </summary>
    public string AdminPassword { get; set; } = string.Empty;

    /// <summary>初始管理员密码来源环境变量名；未设置该变量时随机生成并写入 InitialPasswordFile。</summary>
    public string AdminPasswordEnv { get; set; } = "HARNESS_ADMIN_PASSWORD";

    /// <summary>初始管理员是否必须首次登录改密（默认 true）。</summary>
    public bool AdminMustChangePassword { get; set; } = true;

    /// <summary>随机生成初始密码时的写入位置（相对仓库根；仅权限受限账号可读）。</summary>
    public string InitialPasswordFile { get; set; } = ".harness/initial-admin-password.txt";

    /// <summary>
    /// 多实例启动时等待种子锁的最长秒数：0 表示不等待（抢不到直接跳过），默认 60。
    /// 等待期间每 300ms 重试；另一个实例完成后本实例通常会因 missing-only 无事可做。
    /// </summary>
    public int LockWaitSeconds { get; set; } = 60;

    public bool IsForce => string.Equals(this.Mode, "force", StringComparison.OrdinalIgnoreCase);

    public AgentHarness.Hosting.Seed.SeedMode ToMode()
        => this.IsForce ? AgentHarness.Hosting.Seed.SeedMode.Force : AgentHarness.Hosting.Seed.SeedMode.MissingOnly;
}

/// <summary>
/// 日志中心配置（appsettings 的 logs 段，环境变量 HARNESS_LOG_* 可覆盖）。
/// 级别只影响“是否落库”，不影响控制台输出；保留天数用于启动与每日清理。
/// </summary>
public sealed class LogSettings
{
    /// <summary>关闭后异常/操作日志只写控制台与调试日志，不落库。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>最低落库级别：debug / info / warn / error。</summary>
    public string MinimumLevel { get; set; } = "info";

    public bool OperationEnabled { get; set; } = true;

    public bool ErrorEnabled { get; set; } = true;

    /// <summary>日志保留天数；1-3650，启动与每日自动清理。</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>异步写入队列容量；队列满时丢弃并计数，绝不阻塞请求。</summary>
    public int QueueCapacity { get; set; } = 2048;

    /// <summary>单批落库条数。</summary>
    public int BatchSize { get; set; } = 64;

    /// <summary>是否采集请求体作为参数摘要（默认开启，敏感字段会脱敏）。</summary>
    public bool CaptureRequestBody { get; set; } = true;

    public int MaxParameterChars { get; set; } = 2000;

    public int MaxStackChars { get; set; } = 8000;

    /// <summary>单次导出的最大行数，避免大表导出拖垮服务。</summary>
    public int ExportMaxRows { get; set; } = 5000;

    /// <summary>不记录操作日志的路径前缀（默认排除流式对话与认证接口）。</summary>
    public List<string> IgnoredPaths { get; set; } = ["/api/chat", "/api/auth"];

    /// <summary>额外的敏感字段名（不区分大小写，包含匹配）。</summary>
    public List<string> SensitiveKeys { get; set; } = [];
}

public sealed class DatabaseSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>sqlite | mysql | postgresql | sqlserver | oracle。</summary>
    public string Provider { get; set; } = "sqlite";

    /// <summary>连接串；SQLite 相对路径以仓库根为基准（默认 .harness/harness.db）。</summary>
    public string ConnectionString { get; set; } = "Data Source=.harness/harness.db";

    /// <summary>启动时自动建库建表（CodeFirst）。</summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>首次启动时把 appsettings 中的配置实体写入数据库（之后以数据库为准）。</summary>
    public bool SeedFromConfig { get; set; } = true;

    public AgentHarness.Data.DatabaseOptions ToOptions() => new()
    {
        Enabled = this.Enabled,
        Provider = this.Provider,
        ConnectionString = this.ConnectionString,
        AutoMigrate = this.AutoMigrate,
        SeedFromConfig = this.SeedFromConfig,
    };
}

public sealed class ModelSettings
{
    /// <summary>openai | azure-openai | deepseek | openai-compatible | mock。</summary>
    public string Provider { get; set; } = "openai";

    public string Model { get; set; } = "gpt-4o-mini";

    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    public string ApiVersion { get; set; } = "2024-10-21";

    public int TimeoutSeconds { get; set; } = 180;

    /// <summary>模型调用重试次数（429/5xx/超时）。</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>附加请求头（非敏感），例如自定义网关需要的 X-Org。</summary>
    public Dictionary<string, string> ExtraHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 密钥引用：优先读取该环境变量的值作为 API Key。
    /// 留空时按 provider 使用内置回退链（HARNESS_API_KEY / OPENAI_API_KEY / DEEPSEEK_API_KEY / AZURE_OPENAI_API_KEY）。
    /// 配置文件不保存密钥本身；数据库档案可用 <see cref="ApiKey"/>（加密列解密后注入）。
    /// </summary>
    public string? ApiKeyEnv { get; set; }

    /// <summary>
    /// 数据库模型档案中保存的 API Key（运行时解密后注入）。
    /// 不参与配置序列化/反序列化，避免明文回写到 appsettings 或接口输出；
    /// 非空时优先级高于 <see cref="ApiKeyEnv"/> 与内置回退链。
    /// </summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// 模型是否支持图片输入。null 表示按 provider 默认（mock=true，其它=false）；
    /// 接入 gpt-4o / qwen-vl 等视觉模型时显式设为 true。
    /// </summary>
    public bool? SupportsVision { get; set; }
}

/// <summary>多模态图片对话设置：大小 / 数量 / MIME 白名单，启动时校验。</summary>
public sealed class MultimodalSettings
{
    /// <summary>是否允许在 /api/chat 中发送图片。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>单条消息最多图片数。</summary>
    public int MaxImagesPerMessage { get; set; } = 4;

    /// <summary>单张图片解码后的最大字节数（默认 4MB）。</summary>
    public long MaxImageBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>单条消息所有图片合计最大字节数（默认 12MB）。</summary>
    public long MaxTotalImageBytes { get; set; } = 12 * 1024 * 1024;

    /// <summary>允许的图片 MIME（data URL 声明与实际字节需同时匹配）。</summary>
    public List<string> AllowedMimeTypes { get; set; } =
        ["image/png", "image/jpeg", "image/webp", "image/gif"];

    /// <summary>是否允许 http(s) 图片直链（由模型服务侧拉取，服务端不做代理下载）。</summary>
    public bool AllowRemoteUrls { get; set; } = true;

    /// <summary>图片地址最大长度（data URL 与直链统一限制），防止超长请求。</summary>
    public int MaxUrlLength { get; set; } = 12 * 1024 * 1024;
}

public sealed class AgentSettings
{
    public string Name { get; set; } = "HarnessAgent";

    public string? Description { get; set; }

    /// <summary>引用的模型档案名；default 表示根配置的 model。</summary>
    public string Model { get; set; } = "default";

    public string? Instructions { get; set; }

    /// <summary>指令文件（相对仓库根）；与 Instructions 同时存在时 Instructions 优先。</summary>
    public string? InstructionsFile { get; set; }

    /// <summary>初始运行模式：execute | plan | readonly。</summary>
    public string Mode { get; set; } = "execute";

    public int MaxIterations { get; set; } = 12;

    public int MaxToolCalls { get; set; } = 40;

    public int MaxToolResultChars { get; set; } = 32000;

    public int ToolTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// 单轮运行的墙钟预算（秒）；默认 3600（1 小时），0 表示不限制。
    /// 超时只在两次模型调用/工具批次之间协作式检查，不会中断在途工具（在途工具仍受单工具超时约束）；
    /// 也不影响 SSE 空闲心跳、反问等待与审批等待。运行期可由系统参数 <c>agent.runTimeoutSeconds</c> 热覆盖。
    /// </summary>
    public int RunTimeoutSeconds { get; set; } = 3600;

    /// <summary>同一批工具调用的最大并行度；1 表示保持串行（默认）。仅对标记为并行安全的只读工具生效。</summary>
    public int MaxParallelToolCalls { get; set; } = 1;

    /// <summary>只读且并行安全工具的重试次数；0 表示不重试。有副作用工具永不自动重试。</summary>
    public int ToolMaxRetries { get; set; }

    public double? Temperature { get; set; } = 0.3;

    public int? MaxOutputTokens { get; set; }

    public int CompactionTokenBudget { get; set; } = 48000;

    /// <summary>计划 / 执行模式跟踪（AgentModeProvider）。</summary>
    public bool EnableAgentMode { get; set; } = true;

    public bool EnableTodo { get; set; } = true;

    public bool EnableMemory { get; set; } = true;

    public bool EnableSkills { get; set; } = true;

    public bool EnableCompaction { get; set; } = true;

    /// <summary>是否向前端推送模型思考过程（reasoning_delta）；关闭后仍会持久化到会话。</summary>
    public bool ShowReasoning { get; set; } = true;

    /// <summary>是否允许该智能体派生后台子任务。</summary>
    public bool EnableBackgroundAgents { get; set; } = true;

    /// <summary>工具白名单 / 黑名单（在所有工具装配完成后统一过滤）。</summary>
    public ToolSelectionSettings Tools { get; set; } = new();

    public SkillSelectionSettings Skills { get; set; } = new();

    /// <summary>该档案可用的 MCP 服务器名称；为空表示全部启用的服务器。</summary>
    public List<string> McpServers { get; set; } = [];
}

/// <summary>智能体档案：所有字段可空，未设置时继承默认智能体与全局配置。</summary>
public sealed class AgentProfileSettings
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    public string? Model { get; set; }

    public string? Instructions { get; set; }

    public string? InstructionsFile { get; set; }

    public string? Mode { get; set; }

    public int? MaxIterations { get; set; }

    public int? MaxToolCalls { get; set; }

    public int? MaxToolResultChars { get; set; }

    public int? ToolTimeoutSeconds { get; set; }

    /// <summary>单轮运行墙钟预算（秒）覆盖；0 表示不限制。</summary>
    public int? RunTimeoutSeconds { get; set; }

    public double? Temperature { get; set; }

    public int? MaxOutputTokens { get; set; }

    public int? CompactionTokenBudget { get; set; }

    public bool? EnableAgentMode { get; set; }

    public bool? EnableTodo { get; set; }

    public bool? EnableMemory { get; set; }

    public bool? EnableSkills { get; set; }

    public bool? EnableCompaction { get; set; }

    /// <summary>档案级覆盖：是否向前端推送思考过程（null 继承 agent.showReasoning）。</summary>
    public bool? ShowReasoning { get; set; }

    public bool? EnableBackgroundAgents { get; set; }

    public ToolSelectionSettings? Tools { get; set; }

    public SkillSelectionSettings? Skills { get; set; }

    public List<string>? McpServers { get; set; }
}

public sealed class ToolSelectionSettings
{
    /// <summary>允许的工具名模式（支持 * 通配）；为空表示不限制。</summary>
    public List<string> Include { get; set; } = [];

    /// <summary>排除的工具名模式。</summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>排除的工具类别（file / shell / network / mcp / skill / todo / memory / system）。</summary>
    public List<string> ExcludeCategories { get; set; } = [];
}

public sealed class SkillSelectionSettings
{
    /// <summary>
    /// 绑定模式：inherit（沿用基线）/ all（全部可见）/ selected（仅 names）/ off（关闭）。
    /// 为空表示旧配置，按 include/exclude 的遗留语义处理。
    /// </summary>
    public string? Mode { get; set; }

    /// <summary>selected 模式下启用的技能名（显式清单，按名称匹配，不含通配）。</summary>
    public List<string> Names { get; set; } = [];

    /// <summary>旧配置：技能名模式白名单（支持 * 通配）；mode 为空时生效。</summary>
    public List<string> Include { get; set; } = [];

    /// <summary>旧配置：技能名模式黑名单；mode 为空时生效。</summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>该档案额外追加的技能目录。</summary>
    public List<string> AdditionalPaths { get; set; } = [];

    /// <summary>该档案可用的 MCP 技能服务器；为空表示全部，none 表示禁用。</summary>
    public List<string> McpSources { get; set; } = [];

    public bool? EnableScripts { get; set; }
}

public sealed class ToolsSettings
{
    /// <summary>兼容旧配置：文件工具总开关。</summary>
    public bool EnableFileTools { get; set; } = true;

    public bool EnableShellTool { get; set; }

    public bool EnableHttpTool { get; set; } = true;

    /// <summary>待办上下文提供器（计划跟踪）。</summary>
    public bool EnableTodo { get; set; } = true;

    public FileToolSettings File { get; set; } = new();

    public ShellToolSettings Shell { get; set; } = new();

    public HttpToolSettings Http { get; set; } = new();

    public TimeToolSettings Time { get; set; } = new();

    /// <summary>按名称禁用工具插件（插件仍加载，但不为智能体创建工具）。</summary>
    public List<string> DisabledPlugins { get; set; } = [];

    /// <summary>生效的文件沙箱根目录（兼容旧字段）。</summary>
    public string WorkspaceRoot { get; set; } = "workspace";

    /// <summary>工具沙箱（进程级受控实现或插件提供的自定义实现）。</summary>
    public SandboxSettings Sandbox { get; set; } = new();

    /// <summary>超长工具结果 spill（落盘 + 预览 + 按标识回读）。</summary>
    public ResultSpillSettings ResultSpill { get; set; } = new();
}

/// <summary>
/// 系统提示组装配置：稳定前缀（基础指令 + 项目规则）在前，动态上下文（仓库地图、技能清单、
/// 待办、时间等）统一后置；可选下发 prompt cache key（仅 provider 支持时生效）。
/// </summary>
public sealed class SystemPromptSettings
{
    /// <summary>是否启用稳定 system head；关闭时退回旧顺序（按提供器顺序拼接）。</summary>
    public bool StableHead { get; set; } = true;

    /// <summary>是否在模型请求中携带 prompt_cache_key。</summary>
    public bool EnablePromptCacheKey { get; set; }

    /// <summary>prompt cache key 前缀；为空时使用 harness-{agentName}。</summary>
    public string PromptCacheKeyPrefix { get; set; } = "";
}

/// <summary>会话事件/分支/检查点保留与配额（多实例下由租约保证同一时刻只有一个实例清理）。</summary>
public sealed class RetentionSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>会话事件/快照保留天数；超过且会话已不活跃时整段删除。</summary>
    public int SessionEventDays { get; set; } = 180;

    /// <summary>事件总量上限；超过时按最旧会话整段删除（不破坏单会话 Seq 连续性）。</summary>
    public int MaxSessionEvents { get; set; } = 500_000;

    /// <summary>每个会话保留的分支快照数量上限，超出删除最旧分支。</summary>
    public int BranchPerSession { get; set; } = 50;

    /// <summary>检查点目录保留天数；只清理已不活跃/已删除会话的目录。</summary>
    public int CheckpointDays { get; set; } = 30;

    /// <summary>清理周期（小时）；0 表示只允许手动触发。</summary>
    public int IntervalHours { get; set; } = 6;

    /// <summary>启动后是否执行一次清理（延迟 30s，避免与种子/装配争抢）。</summary>
    public bool RunOnStartup { get; set; } = true;

    /// <summary>近期活跃保护天数：更新在此窗口内的会话永不清理。</summary>
    public int MinActiveDays { get; set; } = 7;
}

/// <summary>超长工具结果 spill 配置（受工作区约束，带单条/总量上限与过期清理）。</summary>
public sealed class ResultSpillSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>超过该字符数才落盘；小结果保持原样。</summary>
    public int ThresholdChars { get; set; } = 12000;

    /// <summary>模型可见预览字符数。</summary>
    public int PreviewChars { get; set; } = 2000;

    /// <summary>单个 spill 文件字符上限（默认 24M，覆盖 20MB 级输出；仍受总量/数量上限约束）。</summary>
    public int MaxPerFileChars { get; set; } = 24_000_000;

    /// <summary>spill 目录总字节上限（按最旧优先清理）。</summary>
    public long MaxTotalBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>spill 文件数量上限。</summary>
    public int MaxFiles { get; set; } = 500;

    /// <summary>保留小时数；0 表示不按时间过期。</summary>
    public int RetentionHours { get; set; } = 24;

    /// <summary>相对工作区根目录的存放目录。</summary>
    public string Directory { get; set; } = ".harness/tool-results";
}

/// <summary>
/// 工具沙箱配置：默认值与历史行为一致（工作区根目录、进程沙箱、200k 输出、60s 默认超时）。
/// 该配置可在管理端「系统维护 → 沙箱」修改，保存前校验，保存后热生效。
/// </summary>
public sealed class SandboxSettings
{
    /// <summary>process（内置进程级）| custom（插件注册的自定义实现）。</summary>
    public string Implementation { get; set; } = "process";

    /// <summary>自定义实现的注册名；implementation=process 时忽略。</summary>
    public string CustomProvider { get; set; } = "";

    /// <summary>沙箱根目录；为空表示沿用 tools.workspaceRoot。</summary>
    public string WorkspaceRoot { get; set; } = "";

    /// <summary>可继承的环境变量白名单；为空表示使用内置白名单。</summary>
    public List<string> EnvironmentWhitelist { get; set; } = [];

    public int MaxStdoutChars { get; set; } = 200_000;

    public int MaxStderrChars { get; set; } = 200_000;

    public int DefaultTimeoutSeconds { get; set; } = 60;

    public int MaxTimeoutSeconds { get; set; } = 600;

    /// <summary>解析出生效根目录（空则回退 tools.workspaceRoot）。</summary>
    public string ResolveRoot(string toolsWorkspaceRoot)
        => string.IsNullOrWhiteSpace(this.WorkspaceRoot) ? toolsWorkspaceRoot : this.WorkspaceRoot;
}

public sealed class FileToolSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>是否暴露写操作（write_file / create_directory）。</summary>
    public bool EnableWrite { get; set; } = true;

    /// <summary>是否暴露删除操作（delete_file）。</summary>
    public bool EnableDelete { get; set; } = true;

    public long MaxReadBytes { get; set; } = 2_000_000;

    public int MaxSearchResults { get; set; } = 300;
}

public sealed class ShellToolSettings
{
    public bool Enabled { get; set; }

    public int TimeoutSeconds { get; set; } = 60;

    public int MaxOutputChars { get; set; } = 20000;

    /// <summary>禁止的命令片段；为空时使用内置黑名单。</summary>
    public List<string> DeniedPatterns { get; set; } = [];

    /// <summary>允许的命令前缀（可选）；为空表示除黑名单外都允许。</summary>
    public List<string> AllowedCommands { get; set; } = [];
}

public sealed class HttpToolSettings
{
    public bool Enabled { get; set; } = true;

    public int MaxChars { get; set; } = 12000;

    public int TimeoutSeconds { get; set; } = 25;

    /// <summary>允许访问的主机（含子域匹配）；为空表示不限制。</summary>
    public List<string> AllowedHosts { get; set; } = [];
}

public sealed class TimeToolSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>默认时区（IANA），空表示本地时区。</summary>
    public string DefaultTimezone { get; set; } = "";
}

public sealed class SkillsSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>兼容旧配置：目录列表。</summary>
    public List<string> Paths { get; set; } = [];

    public List<SkillSourceSettings> Sources { get; set; } = [];

    /// <summary>内联技能（不依赖文件系统，适合在配置中直接声明轻量能力）。</summary>
    public List<InlineSkillSettings> Inline { get; set; } = [];

    /// <summary>全局技能白名单（名称模式）；为空表示不限制。</summary>
    public List<string> Include { get; set; } = [];

    public List<string> Exclude { get; set; } = [];

    public bool EnableScripts { get; set; } = true;

    public bool RequireApprovalForScripts { get; set; } = true;

    /// <summary>
    /// 内置技能是否默认对每个智能体档案可见。默认 true（继承全局）；
    /// 设为 false 后，技能 include 为空的档案不再自动获得 builtin 技能，必须显式 include。
    /// </summary>
    public bool BuiltinVisibleToAgents { get; set; } = true;

    public int MaxBodyChars { get; set; } = 24000;

    public int ScriptTimeoutSeconds { get; set; } = 60;
}

public sealed class SkillSourceSettings
{
    /// <summary>来源类型：内置 directory / inline，或插件注册的类型。</summary>
    public string Type { get; set; } = "directory";

    public string Path { get; set; } = "skills";

    /// <summary>传给来源实现的附加参数（自定义来源使用）。</summary>
    public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Enabled { get; set; } = true;
}

public sealed class InlineSkillSettings
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

public sealed class MemorySettings
{
    public bool Enabled { get; set; } = true;

    public string Directory { get; set; } = ".harness/memory";

    public int MaxFilesPerSession { get; set; } = 200;
}

public sealed class SessionsSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>database（默认，SqlSugar）| file | memory。</summary>
    public string Store { get; set; } = "database";

    public string Directory { get; set; } = ".harness/sessions";

    /// <summary>每次运行后自动保存。</summary>
    public bool AutoSave { get; set; } = true;

    /// <summary>每个模型/工具步骤后落盘，支持崩溃恢复（对应 PerServiceCallChatHistoryPersisting）。</summary>
    public bool CheckpointEachStep { get; set; } = true;

    /// <summary>
    /// 检查点目录：保存每个会话最近若干步的历史快照，支持回退到指定步骤。
    /// 为空表示只保存在内存（进程重启后丢失）。
    /// </summary>
    public string CheckpointDirectory { get; set; } = ".harness/checkpoints";

    /// <summary>每个会话保留的检查点数量（按时间淘汰最旧的）。</summary>
    public int MaxCheckpoints { get; set; } = 20;

    /// <summary>检查点是否记录被修改文件的快照（支持文件级回退）。</summary>
    public bool FileSnapshots { get; set; } = true;

    /// <summary>单文件快照上限（字节）；超过的文件不会记录，回退时明确提示无法还原。</summary>
    public long MaxSnapshotBytes { get; set; } = 512 * 1024;

    /// <summary>
    /// 回退时是否覆盖“与工具执行结果不一致”的文件（用户可能已手工修改）。
    /// 默认 false：检测到外部修改就跳过该文件并在结果中报告冲突。
    /// </summary>
    public bool RollbackOverwriteExternal { get; set; }

    /// <summary>
    /// 是否启用事件溯源（仅 database 会话存储生效）：追加式事件 + 快照，支持重启/断流/回退后重放。
    /// 关闭时保持旧行为（仅投影 payload）。
    /// </summary>
    public bool EnableEventSourcing { get; set; } = true;

    /// <summary>每新增多少条事件写一次快照（5-500）；历史被替换时立即写快照。</summary>
    public int EventSnapshotEvery { get; set; } = 50;
}

public sealed class ApprovalSettings
{
    /// <summary>readonly | all | deny。</summary>
    public string Mode { get; set; } = "readonly";

    /// <summary>静态审批规则（优先于模式判断）。</summary>
    public List<ApprovalRuleSettings> Rules { get; set; } = [];

    /// <summary>持久化规则文件（记住“总是允许/总是拒绝”）。</summary>
    public string RulesPath { get; set; } = ".harness/approval-rules.json";

    public bool PersistRules { get; set; } = true;

    public ApprovalMode ToMode() => ParseMode(this.Mode);

    public static ApprovalMode ParseMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "all" or "approveall" or "auto" => ApprovalMode.ApproveAll,
        "deny" or "denyall" or "strict" => ApprovalMode.DenyAll,
        _ => ApprovalMode.ReadOnly,
    };
}

public sealed class ApprovalRuleSettings
{
    /// <summary>工具名模式（支持 *），与 Category 二选一或同时使用。</summary>
    public string? Tool { get; set; }

    public string? Category { get; set; }

    /// <summary>allow | deny。</summary>
    public string Decision { get; set; } = "allow";

    /// <summary>global | agent | session；静态配置默认 global。</summary>
    public string? ScopeKind { get; set; }

    public string? ScopeId { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public string? CreatedBy { get; set; }
}

public sealed class CompactionSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>sliding | summarize | toolResults | pipeline。</summary>
    public string Strategy { get; set; } = "sliding";

    public int TokenBudget { get; set; } = 48000;

    public int MinRetainedMessages { get; set; } = 6;

    public int MaxSummaryChars { get; set; } = 2000;

    public string? SummaryPrompt { get; set; }

    /// <summary>模型上下文窗口（token）；&gt;0 时预算被钳制到窗口内。</summary>
    public int ContextWindowTokens { get; set; }

    /// <summary>窗口内为输出与系统开销预留的 token。</summary>
    public int ReserveTokens { get; set; } = 2048;

    /// <summary>strategy=pipeline 时的子策略顺序（默认 toolResults → sliding）。</summary>
    public List<string> Pipeline { get; set; } = [];
}

public sealed class TelemetrySettings
{
    public bool Enabled { get; set; } = true;

    public string JournalPath { get; set; } = ".harness/journal.jsonl";

    /// <summary>OTLP/HTTP 收集端点（如 http://localhost:4318）；留空表示不导出。</summary>
    public string? OtlpEndpoint { get; set; }

    public string ServiceName { get; set; } = "agent-harness";

    /// <summary>单次 OTLP 导出超时（秒）。</summary>
    public int ExportTimeoutSeconds { get; set; } = 10;
}

/// <summary>Web 宿主配置。</summary>
public sealed class WebSettings
{
    public int Port { get; set; } = 5170;

    public string Host { get; set; } = "0.0.0.0";

    /// <summary>审批等待超时（秒），超时按拒绝处理。</summary>
    public int ApprovalTimeoutSeconds { get; set; } = 300;

    public string Title { get; set; } = "Agent Harness";

    /// <summary>是否开放 MCP 调试调用接口（绕过审批，仅建议在可信网络开启）。</summary>
    public bool EnableMcpDebugApi { get; set; } = true;

    /// <summary>是否开放配置诊断接口 /api/config。</summary>
    public bool EnableConfigApi { get; set; } = true;

    /// <summary>允许的 CORS 来源（为空表示不启用 CORS）。</summary>
    public List<string> AllowedOrigins { get; set; } = [];

    /// <summary>对话页展示开关（前端按 meta.chatUi 渲染，关闭时不下发空面板）。</summary>
    public ChatUiSettings Chat { get; set; } = new();

    /// <summary>
    /// 多实例配置轮询间隔（秒）。0 表示关闭；数据库中的配置版本变化且本实例无运行中会话时自动热重载。
    /// </summary>
    public int ConfigWatchSeconds { get; set; } = 5;
}

/// <summary>对话页内容展示开关：只影响展示，不改变后端采集与持久化。</summary>
public sealed class ChatUiSettings
{
    /// <summary>是否展示 token 用量（无 usage 数据时仍不渲染）。</summary>
    public bool ShowTokenUsage { get; set; } = true;

    /// <summary>是否展示单轮运行统计卡片。</summary>
    public bool ShowRunStats { get; set; } = true;

    /// <summary>工具卡片明细默认折叠（展开后查看参数与结果）。</summary>
    public bool CollapseToolDetails { get; set; } = true;

    /// <summary>
    /// 审批弹窗键盘快捷键：数字键只高亮选项，Enter 需二次确认，Esc 取消（按拒绝处理）。
    /// 输入框/文本域/富文本聚焦或输入法组合期间不响应，避免误触放行。
    /// </summary>
    public bool ApprovalKeyboardShortcuts { get; set; } = true;

    /// <summary>SSE 空闲超时（秒）：超过该时间没有任何事件视为断流，前端中止并核对终态。</summary>
    public int StreamIdleTimeoutSeconds { get; set; } = 45;
}

public sealed class MessageInjectionSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>单轮运行最多注入的消息数。</summary>
    public int MaxQueuedMessages { get; set; } = 8;
}

/// <summary>
/// 反问 / 澄清配置。判定有两层：preflight 用确定性规则在模型调用前短路，
/// tool 把 ask_user 暴露给模型自行判断；两层共用同一套暂停/恢复链路。
/// </summary>
public sealed class ElicitationSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 是否启用确定性规则的前置判定。默认关闭：由模型调用 ask_user 决定何时提问，
    /// 避免规则误命中正常请求；需要“模型调用前拦截”的场景可显式开启。
    /// </summary>
    public bool Preflight { get; set; }

    /// <summary>是否向模型暴露 ask_user 工具。</summary>
    public bool Tool { get; set; } = true;

    /// <summary>等待回答的秒数；超时按「未回答」处理，本轮结束。</summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>自定义规则；为空时使用内置规则（见 ElicitationDetector.DefaultRules）。</summary>
    public List<ElicitationRuleSettings> Rules { get; set; } = [];
}

/// <summary>单条反问规则：命中任一关键词且缺少任一必备信息时触发。</summary>
public sealed class ElicitationRuleSettings
{
    public string Id { get; set; } = "rule";

    public List<string> Keywords { get; set; } = [];

    /// <summary>出现任一即表示信息完整、不再反问。</summary>
    public List<string> RequireAny { get; set; } = [];

    public string Question { get; set; } = string.Empty;

    public List<string> Options { get; set; } = [];

    public bool AllowFreeText { get; set; } = true;

    /// <summary>仅对不超过该长度的消息生效；null 表示不限制。</summary>
    public int? MaxLength { get; set; }
}

public sealed class LoopAgentSettings
{
    public bool Enabled { get; set; }

    public int MaxAttempts { get; set; } = 2;

    /// <summary>成功条件：最终回答必须包含该文本（空表示只要无错误即成功）。</summary>
    public string? SuccessContains { get; set; }

    /// <summary>重试时追加给模型的反馈前缀。</summary>
    public string RetryPrompt { get; set; } = "上一次回答未满足要求，请根据以下反馈继续改进：";
}

/// <summary>后台智能体：派生 / 并发 / 超时 / 深度限制。</summary>
public sealed class BackgroundAgentsSettings
{
    public bool Enabled { get; set; } = true;

    public int MaxConcurrent { get; set; } = 2;

    /// <summary>单个后台任务的总超时（含排队时间）。</summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>同一父会话最多派生的任务数。</summary>
    public int MaxTasksPerSession { get; set; } = 8;

    /// <summary>保留的已完成任务数。</summary>
    public int MaxRetainedTasks { get; set; } = 100;

    /// <summary>结果回读的最大字符数。</summary>
    public int MaxResultChars { get; set; } = 8000;

    /// <summary>允许的派生深度：1 表示只允许父智能体派生一层。</summary>
    public int MaxDepth { get; set; } = 1;

    /// <summary>派生工具是否需要人工审批。</summary>
    public bool RequireApproval { get; set; }

    /// <summary>后台任务审批策略：inherit（继承父运行）/ deny / all。</summary>
    public string ApprovalMode { get; set; } = "inherit";

    /// <summary>允许派生的智能体档案；为空表示不限制。</summary>
    public List<string> AllowedAgents { get; set; } = [];
}

/// <summary>解析后的模型连接信息。</summary>
public sealed record ModelConnection(
    string Provider,
    string Model,
    string BaseUrl,
    string? ApiKey,
    string? ApiVersion,
    int MaxRetries = 2,
    string? ApiKeySource = null)
{
    public bool HasCredentials => !string.IsNullOrWhiteSpace(this.ApiKey);

    public bool IsMock => string.Equals(this.Provider, "mock", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(this.Provider, "offline", StringComparison.OrdinalIgnoreCase);

    /// <summary>用于展示与诊断的名称（不含密钥）。</summary>
    public string DisplayName => this.IsMock ? "mock（离线）" : $"{this.Provider} / {this.Model}";
}

/// <summary>某个智能体档案解析后的完整运行参数。</summary>
public sealed class ResolvedProfile
{
    public required HarnessConfig Config { get; init; }

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required AgentSettings Agent { get; init; }

    public required ModelSettings ModelSettings { get; init; }

    public required ModelConnection Model { get; init; }

    /// <summary>档案引用了不存在的模型时记录原名称，便于宿主告警（已回退默认模型）。</summary>
    public string? ModelFallbackFrom { get; init; }

    public required IReadOnlyList<McpServerConfig> McpServers { get; init; }

    public required IReadOnlyList<string> SkillPaths { get; init; }

    public required bool EnableCompaction { get; init; }

    public required string CompactionStrategy { get; init; }

    public required int MinRetainedMessages { get; init; }

    public required bool CheckpointEachStep { get; init; }

    public required bool EnableMessageInjection { get; init; }

    /// <summary>是否向前端推送思考过程（agent.showReasoning 或档案覆盖）。</summary>
    public required bool ShowReasoning { get; init; }

    /// <summary>当前模型是否支持图片输入（多模态）。</summary>
    public required bool SupportsVision { get; init; }

    public required LoopAgentSettings LoopAgent { get; init; }

    public bool IsDefault { get; init; }

    public string DisplayModel => this.Model.DisplayName;
}

public static class ConfigLoader
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// 统一的 appsettings 加载链路：
    /// appsettings.json → appsettings.{环境}.json（HARNESS_ENVIRONMENT / ASPNETCORE_ENVIRONMENT）
    /// → HARNESS_CFG__* 通用环境变量覆盖 → HARNESS_* 兼容环境变量覆盖。
    /// </summary>
    public static HarnessConfig Load(string? configPath, string repoRoot, bool validate = true)
    {
        string file = configPath
            ?? Environment.GetEnvironmentVariable("HARNESS_CONFIG")
            ?? FindDefaultConfig(repoRoot);

        JsonNode? root = LoadJsonNode(file);

        string environment = Environment.GetEnvironmentVariable("HARNESS_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(environment))
        {
            string directory = Path.GetDirectoryName(file) ?? repoRoot;
            string overlayFile = Path.Combine(directory, $"appsettings.{environment.Trim()}.json");
            JsonNode? overlay = LoadJsonNode(overlayFile);
            if (overlay is not null)
            {
                root = Merge(root, overlay);
            }
        }

        root ??= new JsonObject();
        ApplyGenericEnvironmentOverrides(root);

        HarnessConfig config;
        try
        {
            config = root.Deserialize<HarnessConfig>(ConfigJsonOptions) ?? new HarnessConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"配置文件解析失败（{file}）：{ex.Message}", ex);
        }

        ApplyEnvironmentOverrides(config);
        NormalizeModelSettings(config.Model);
        foreach (ModelSettings model in config.Models.Values)
        {
            NormalizeModelSettings(model);
        }

        ResolvePaths(config, repoRoot);

        if (validate)
        {
            ValidateOrThrow(config, repoRoot, file);
        }

        return config;
    }

    /// <summary>数据库覆盖完成后再次校验最终生效配置。</summary>
    public static ConfigValidationResult Validate(HarnessConfig config, string repoRoot)
        => ConfigValidator.Validate(config, repoRoot);

    public static void ValidateOrThrow(HarnessConfig config, string repoRoot, string? source = null)
    {
        ConfigValidationResult result = ConfigValidator.Validate(config, repoRoot);
        if (result.Errors.Count > 0)
        {
            string origin = string.IsNullOrWhiteSpace(source) ? "配置" : $"配置（{source}）";
            throw new InvalidOperationException(
                $"{origin}校验失败：\n  - " + string.Join("\n  - ", result.Errors));
        }
    }

    private static JsonNode? LoadJsonNode(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        string json = File.ReadAllText(path);
        try
        {
            return JsonNode.Parse(
                json,
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"配置文件解析失败（{path}）：{ex.Message}", ex);
        }
    }

    /// <summary>深度合并 JSON 对象；数组与标量整体覆盖（与 appsettings 语义一致）。</summary>
    private static JsonNode? Merge(JsonNode? baseline, JsonNode? overlay)
    {
        if (baseline is JsonObject baselineObject && overlay is JsonObject overlayObject)
        {
            foreach ((string key, JsonNode? value) in overlayObject)
            {
                string targetKey = baselineObject
                    .Select(pair => pair.Key)
                    .FirstOrDefault(existing => existing.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;

                if (baselineObject.TryGetPropertyValue(targetKey, out JsonNode? existing) &&
                    existing is JsonObject existingObject && value is JsonObject valueObject)
                {
                    baselineObject[targetKey] = Merge(existingObject, valueObject);
                }
                else
                {
                    baselineObject[targetKey] = value?.DeepClone();
                }
            }

            return baselineObject;
        }

        return overlay?.DeepClone() ?? baseline;
    }

    /// <summary>
    /// 通用环境变量覆盖：HARNESS_CFG__Web__Port=5180 等价于 web.port=5180。
    /// 支持 __ 与 : 作为层级分隔符；值按 JSON 字面量解析，失败则按字符串处理。
    /// </summary>
    private static void ApplyGenericEnvironmentOverrides(JsonNode root)
    {
        if (root is not JsonObject rootObject)
        {
            return;
        }

        const string prefix = "HARNESS_CFG__";
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key || entry.Value is not string rawValue ||
                !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string path = key[prefix.Length..];
            string[] segments = path.Split(["__", ":"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0)
            {
                continue;
            }

            SetJsonPath(rootObject, segments, ParseEnvironmentValue(rawValue), rawValue);
        }
    }

    private static void SetJsonPath(JsonObject root, string[] segments, JsonNode? value, string? rawValue = null)
    {
        JsonObject current = root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            string target = current
                .Select(pair => pair.Key)
                .FirstOrDefault(existing => existing.Equals(segments[i], StringComparison.OrdinalIgnoreCase)) ?? segments[i];

            if (current[target] is not JsonObject child)
            {
                child = new JsonObject();
                current[target] = child;
            }

            current = child;
        }

        string leaf = current
            .Select(pair => pair.Key)
            .FirstOrDefault(existing => existing.Equals(segments[^1], StringComparison.OrdinalIgnoreCase)) ?? segments[^1];

        // 目标字段在 JSON 里是字符串时，环境变量的数字/布尔字面量必须按字符串写入，
        // 否则 HARNESS_CFG__SEED__ADMINPASSWORD=123456 会解析成数字导致配置绑定失败。
        if (rawValue is not null &&
            current[leaf] is JsonValue existingValue &&
            existingValue.GetValueKind() == JsonValueKind.String &&
            value is JsonValue incoming &&
            incoming.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
        {
            current[leaf] = JsonValue.Create(rawValue);
            return;
        }

        current[leaf] = value;
    }

    private static JsonNode? ParseEnvironmentValue(string raw)
    {
        string text = raw.Trim();
        if (text.Length == 0)
        {
            return JsonValue.Create(string.Empty);
        }

        bool looksLikeJson = text[0] is '{' or '[' or '"' ||
                             text is "true" or "false" or "null" ||
                             double.TryParse(text, System.Globalization.NumberStyles.Float,
                                 System.Globalization.CultureInfo.InvariantCulture, out _);
        if (looksLikeJson)
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // 非法 JSON 字面量按普通字符串处理。
            }
        }

        return JsonValue.Create(raw);
    }

    public static string FindDefaultConfig(string repoRoot)
    {
        string[] candidates =
        [
            // Web 项目内的 appsettings 是唯一权威来源；CLI 通过仓库根定位到它。
            Path.Combine(repoRoot, "src", "AgentHarness.Web", "appsettings.json"),
            // 发布/运行目录（Web 项目会把 appsettings 复制到输出目录）。
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            // 兼容旧布局与显式从仓库根启动的场景。
            Path.Combine(repoRoot, "appsettings.json"),
            Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"),
        ];

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    /// <summary>密钥只从环境变量读取，并支持多组常见变量名回退。</summary>
    public static ModelConnection ResolveModel(HarnessConfig config) => ResolveModel(config, "default");

    public static ModelConnection ResolveModel(HarnessConfig config, string? modelName)
    {
        ModelSettings settings = ResolveModelSettings(config, modelName);
        return ResolveModel(settings);
    }

    public static ModelSettings ResolveModelSettings(HarnessConfig config, string? modelName)
    {
        string name = string.IsNullOrWhiteSpace(modelName) ? "default" : modelName.Trim();
        if (!name.Equals("default", StringComparison.OrdinalIgnoreCase) &&
            config.Models.TryGetValue(name, out ModelSettings? found))
        {
            return found;
        }

        return config.Model;
    }

    public static ModelConnection ResolveModel(ModelSettings settings)
    {
        ModelSettings normalized = CopyModelSettings(settings);
        NormalizeModelSettings(normalized);

        string provider = normalized.Provider;
        (string? apiKey, string? source) = ResolveApiKey(normalized);

        string baseUrl = normalized.BaseUrl;
        bool isAzure = provider is "azure-openai" or "azure";
        if (isAzure && string.IsNullOrWhiteSpace(baseUrl))
        {
            baseUrl = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT") ?? baseUrl;
        }

        if (string.IsNullOrWhiteSpace(baseUrl) &&
            ModelProviderRegistry.TryGet(provider, out IModelProviderFactory factory))
        {
            baseUrl = factory.DefaultBaseUrl ?? baseUrl;
        }

        return new ModelConnection(
            provider,
            normalized.Model,
            baseUrl,
            apiKey,
            normalized.ApiVersion,
            normalized.MaxRetries,
            source);
    }

    /// <summary>
    /// 密钥解析顺序：
    /// 0) 数据库档案加密保存的密钥（<see cref="ModelSettings.ApiKey"/>，仅运行时注入）；
    /// 1) model.apiKeyEnv 指定的环境变量（每模型可独立引用不同密钥）；
    /// 2) HARNESS_API_KEY；
    /// 3) provider 专属变量；
    /// 4) 常见 OpenAI 兼容变量回退。
    /// 返回值包含变量名/来源（用于诊断，不暴露密钥）。
    /// </summary>
    private static (string? ApiKey, string? Source) ResolveApiKey(ModelSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            return (settings.ApiKey.Trim(), "模型档案密钥");
        }

        if (!string.IsNullOrWhiteSpace(settings.ApiKeyEnv))
        {
            string name = settings.ApiKeyEnv.Trim();
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return (value, name);
            }
        }

        string provider = settings.Provider;
        if (provider.Equals("ollama", StringComparison.OrdinalIgnoreCase))
        {
            return Pick(
                ("HARNESS_API_KEY", Environment.GetEnvironmentVariable("HARNESS_API_KEY")),
                ("OLLAMA_API_KEY", Environment.GetEnvironmentVariable("OLLAMA_API_KEY")));
        }

        string providerVariable = provider switch
        {
            "azure-openai" or "azure" => "AZURE_OPENAI_API_KEY",
            "deepseek" => "DEEPSEEK_API_KEY",
            _ => "OPENAI_API_KEY",
        };

        (string? key, string? source) = Pick(
            ("HARNESS_API_KEY", Environment.GetEnvironmentVariable("HARNESS_API_KEY")),
            (providerVariable, Environment.GetEnvironmentVariable(providerVariable)));
        if (key is not null)
        {
            return (key, source);
        }

        return Pick(
            ("OPENAI_API_KEY", Environment.GetEnvironmentVariable("OPENAI_API_KEY")),
            ("DEEPSEEK_API_KEY", Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY")),
            ("AZURE_OPENAI_API_KEY", Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY")));
    }

    private static (string? ApiKey, string? Source) Pick(params (string Name, string? Value)[] candidates)
    {
        foreach ((string name, string? value) in candidates)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return (value, name);
            }
        }

        return (null, null);
    }

    /// <summary>
    /// 按 provider 补齐易错默认值：
    /// Ollama 使用 OpenAI 兼容的 /v1 端点，默认 http://localhost:11434/v1，默认模型 llama3.2；
    /// 支持 HARNESS_OLLAMA_*、OLLAMA_MODEL / OLLAMA_BASE_URL / OLLAMA_HOST 覆盖。
    /// </summary>
    public static void NormalizeModelSettings(ModelSettings settings)
    {
        string provider = string.IsNullOrWhiteSpace(settings.Provider)
            ? "openai"
            : settings.Provider.Trim().ToLowerInvariant();
        settings.Provider = provider;

        if (provider != "ollama")
        {
            // DeepSeek 使用独立域名；常见错误是沿用 OpenAI 默认 BaseUrl。
            if (provider == "deepseek" &&
                (string.IsNullOrWhiteSpace(settings.BaseUrl) ||
                 settings.BaseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase)))
            {
                settings.BaseUrl = "https://api.deepseek.com/v1";
            }
            else if (provider is not ("azure" or "azure-openai") &&
                     string.IsNullOrWhiteSpace(settings.BaseUrl) &&
                     ModelProviderRegistry.TryGet(provider, out IModelProviderFactory factory) &&
                     !string.IsNullOrWhiteSpace(factory.DefaultBaseUrl))
            {
                settings.BaseUrl = factory.DefaultBaseUrl;
            }

            return;
        }

        // provider 专属环境变量优先于 appsettings，便于同一份配置切换本地/远程 Ollama。
        string environmentModel = FirstNonEmpty(
            Environment.GetEnvironmentVariable("HARNESS_OLLAMA_MODEL"),
            Environment.GetEnvironmentVariable("OLLAMA_MODEL"));
        if (environmentModel.Length > 0)
        {
            settings.Model = environmentModel;
        }
        else if (string.IsNullOrWhiteSpace(settings.Model) ||
                 settings.Model.Trim().Equals("gpt-4o-mini", StringComparison.OrdinalIgnoreCase))
        {
            settings.Model = "llama3.2";
        }

        string baseUrl = settings.BaseUrl?.Trim() ?? string.Empty;
        string environmentBaseUrl = FirstNonEmpty(
            Environment.GetEnvironmentVariable("HARNESS_OLLAMA_BASE_URL"),
            Environment.GetEnvironmentVariable("OLLAMA_BASE_URL"),
            Environment.GetEnvironmentVariable("OLLAMA_HOST"));
        if (environmentBaseUrl.Length > 0)
        {
            baseUrl = environmentBaseUrl;
        }
        else if (string.IsNullOrWhiteSpace(baseUrl) ||
                 baseUrl.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = "http://localhost:11434/v1";
        }

        settings.BaseUrl = NormalizeOllamaBaseUrl(baseUrl);
    }

    private static string NormalizeOllamaBaseUrl(string baseUrl)
    {
        string value = baseUrl.Trim();
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "http://" + value;
        }

        value = value.TrimEnd('/');

        const string chatSuffix = "/chat/completions";
        if (value.EndsWith(chatSuffix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[..^chatSuffix.Length].TrimEnd('/');
        }

        // 只给了主机/端口时补 /v1；用户显式写的路径（如 /v1 或反向代理前缀）保持不变。
        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
            (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"))
        {
            value += "/v1";
        }

        return value;
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static ModelSettings CopyModelSettings(ModelSettings source) => new()
    {
        Provider = source.Provider,
        Model = source.Model,
        BaseUrl = source.BaseUrl,
        ApiVersion = source.ApiVersion,
        TimeoutSeconds = source.TimeoutSeconds,
        MaxRetries = source.MaxRetries,
        ExtraHeaders = source.ExtraHeaders is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(source.ExtraHeaders, StringComparer.OrdinalIgnoreCase),
        ApiKeyEnv = source.ApiKeyEnv,
        ApiKey = source.ApiKey,
        Description = source.Description,
        SupportsVision = source.SupportsVision,
    };

    /// <summary>把生效配置序列化为诊断 JSON（不含密钥，连接串密码会脱敏）。</summary>
    public static string ToJson(HarnessConfig config)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        string json = JsonSerializer.Serialize(config, options);
        JsonNode? root = JsonNode.Parse(json);
        if (root?["database"] is JsonObject database &&
            database["connectionString"] is JsonValue connection &&
            connection.TryGetValue(out string? value) &&
            !string.IsNullOrEmpty(value))
        {
            database["connectionString"] = AgentHarness.Data.HarnessDatabase.MaskConnectionString(value);
        }

        return root is null ? json : root.ToJsonString(options);
    }

    private static void ApplyEnvironmentOverrides(HarnessConfig config)
    {
        string? Get(string name) => Environment.GetEnvironmentVariable(name);

        ApplyModelEnvironmentOverrides(config);
        ApplyToolSwitchEnvironmentOverrides(config);

        if (int.TryParse(Get("HARNESS_MAX_ITERATIONS"), out int maxIterations))
        {
            config.Agent.MaxIterations = maxIterations;
        }

        if (int.TryParse(Get("HARNESS_MAX_TOOL_CALLS"), out int maxToolCalls))
        {
            config.Agent.MaxToolCalls = maxToolCalls;
        }

        ApplyAgentRuntimeOverrides(config);

        if (int.TryParse(Get("HARNESS_MAX_OUTPUT_TOKENS"), out int maxOutputTokens))
        {
            config.Agent.MaxOutputTokens = maxOutputTokens;
        }

        if (double.TryParse(Get("HARNESS_TEMPERATURE"), out double temperature))
        {
            config.Agent.Temperature = temperature;
        }

        if (int.TryParse(Get("HARNESS_COMPACTION_BUDGET"), out int budget))
        {
            config.Agent.CompactionTokenBudget = budget;
            config.Compaction.TokenBudget = budget;
        }

        config.Approval.Mode = Get("HARNESS_APPROVAL_MODE") ?? config.Approval.Mode;
        config.Tools.WorkspaceRoot = Get("HARNESS_WORKSPACE") ?? config.Tools.WorkspaceRoot;
        config.Memory.Directory = Get("HARNESS_MEMORY_DIR") ?? config.Memory.Directory;
        config.Sessions.Directory = Get("HARNESS_SESSIONS_DIR") ?? config.Sessions.Directory;
        config.Sessions.Store = Get("HARNESS_SESSIONS_STORE") ?? config.Sessions.Store;

        config.Database.Provider = Get("HARNESS_DB_PROVIDER") ?? config.Database.Provider;
        config.Database.ConnectionString = Get("HARNESS_DB_CONNECTION") ?? config.Database.ConnectionString;
        if (Get("HARNESS_DB_ENABLED") is { Length: > 0 } dbEnabled)
        {
            config.Database.Enabled = IsTrue(dbEnabled);
        }

        if (Get("HARNESS_DB_AUTO_MIGRATE") is { Length: > 0 } dbMigrate)
        {
            config.Database.AutoMigrate = IsTrue(dbMigrate);
        }

        if (Get("HARNESS_SEED_ENABLED") is { Length: > 0 } seedEnabled)
        {
            config.Seed.Enabled = IsTrue(seedEnabled);
        }

        config.Seed.Mode = Get("HARNESS_SEED_MODE") ?? config.Seed.Mode;
        config.Seed.Profile = Get("HARNESS_SEED_PROFILE") ?? config.Seed.Profile;
        if (!config.Database.SeedFromConfig)
        {
            // 兼容旧配置：database.seedFromConfig=false 等价于关闭种子。
            config.Seed.Enabled = false;
        }
        config.Telemetry.JournalPath = Get("HARNESS_JOURNAL_PATH") ?? config.Telemetry.JournalPath;
        config.Telemetry.OtlpEndpoint = Get("HARNESS_OTLP_ENDPOINT") ?? config.Telemetry.OtlpEndpoint;
        config.Telemetry.ServiceName = Get("HARNESS_SERVICE_NAME") ?? config.Telemetry.ServiceName;
        config.Approval.RulesPath = Get("HARNESS_APPROVAL_RULES") ?? config.Approval.RulesPath;
        config.DefaultAgent = Get("HARNESS_AGENT") ?? config.DefaultAgent;

        if (int.TryParse(Get("HARNESS_WEB_PORT"), out int webPort))
        {
            config.Web.Port = webPort;
        }

        config.Web.Host = Get("HARNESS_WEB_HOST") ?? config.Web.Host;
        config.Web.Title = Get("HARNESS_WEB_TITLE") ?? config.Web.Title;

        if (int.TryParse(Get("HARNESS_APPROVAL_TIMEOUT"), out int approvalTimeout))
        {
            config.Web.ApprovalTimeoutSeconds = approvalTimeout;
        }

        if (Get("HARNESS_ENABLE_COMPACTION") is { Length: > 0 } compactionFlag)
        {
            config.Compaction.Enabled = IsTrue(compactionFlag);
        }

        config.Compaction.Strategy = Get("HARNESS_COMPACTION_STRATEGY") ?? config.Compaction.Strategy;

        if (Get("HARNESS_CHECKPOINT") is { Length: > 0 } checkpointFlag)
        {
            config.Sessions.CheckpointEachStep = IsTrue(checkpointFlag);
        }

        if (Get("HARNESS_ENABLE_MESSAGE_INJECTION") is { Length: > 0 } injectionFlag)
        {
            config.MessageInjection.Enabled = IsTrue(injectionFlag);
        }

        if (Get("HARNESS_ENABLE_BACKGROUND_AGENTS") is { Length: > 0 } backgroundFlag)
        {
            config.BackgroundAgents.Enabled = IsTrue(backgroundFlag);
        }

        // ---------------- 日志中心 ----------------
        if (Get("HARNESS_LOG_ENABLED") is { Length: > 0 } logEnabled)
        {
            config.Logs.Enabled = IsTrue(logEnabled);
        }

        if (Get("HARNESS_LOG_OPERATION") is { Length: > 0 } logOperation)
        {
            config.Logs.OperationEnabled = IsTrue(logOperation);
        }

        if (Get("HARNESS_LOG_ERROR") is { Length: > 0 } logError)
        {
            config.Logs.ErrorEnabled = IsTrue(logError);
        }

        config.Logs.MinimumLevel = Get("HARNESS_LOG_LEVEL")?.Trim().ToLowerInvariant() ?? config.Logs.MinimumLevel;

        if (int.TryParse(Get("HARNESS_LOG_RETENTION_DAYS"), out int logRetention))
        {
            config.Logs.RetentionDays = logRetention;
        }

        if (int.TryParse(Get("HARNESS_LOG_QUEUE_CAPACITY"), out int logQueue))
        {
            config.Logs.QueueCapacity = logQueue;
        }

        if (int.TryParse(Get("HARNESS_LOG_BATCH_SIZE"), out int logBatch))
        {
            config.Logs.BatchSize = logBatch;
        }

        if (int.TryParse(Get("HARNESS_LOG_EXPORT_MAX_ROWS"), out int logExport))
        {
            config.Logs.ExportMaxRows = logExport;
        }

        if (Get("HARNESS_SKILLS_PATHS") is { Length: > 0 } skillPaths && config.Skills.Paths.Count == 0)
        {
            config.Skills.Paths = skillPaths
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }
    }

    /// <summary>
    /// 部署级环境覆盖：数据库配置最后生效是既定设计（保护管理端修改），但模型端点、
    /// 模型名、凭据来源与工具总开关属于「部署环境事实」，必须在数据库覆盖之后再次生效，
    /// 否则已有数据库的实例无法通过 HARNESS_BASE_URL / HARNESS_MODEL / HARNESS_ENABLE_SHELL
    /// 切换模型服务或开启命令工具。其余配置仍以数据库为准。
    /// </summary>
    public static void ApplyDeploymentOverrides(HarnessConfig config)
    {
        ApplyModelEnvironmentOverrides(config);
        ApplyToolSwitchEnvironmentOverrides(config);
        ApplyAgentRuntimeOverrides(config);
        NormalizeModelSettings(config.Model);
    }

    /// <summary>
    /// 部署级并发开关：maxParallelToolCalls 不在智能体档案的管理端 DTO 里（不可通过界面编辑），
    /// 若被数据库覆盖层吞掉就等于该能力在“有库”部署下不可配置，故跟随部署级覆盖一起重新应用。
    /// </summary>
    private static void ApplyAgentRuntimeOverrides(HarnessConfig config)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("HARNESS_MAX_PARALLEL_TOOL_CALLS"), out int parallel))
        {
            config.Agent.MaxParallelToolCalls = parallel;
        }
    }

    private static void ApplyModelEnvironmentOverrides(HarnessConfig config)
    {
        string? Get(string name) => Environment.GetEnvironmentVariable(name);

        config.Model.Provider = Get("HARNESS_MODEL_PROVIDER") ?? config.Model.Provider;
        config.Model.Model = Get("HARNESS_MODEL") ?? config.Model.Model;
        config.Model.BaseUrl = Get("HARNESS_BASE_URL") ?? config.Model.BaseUrl;
        config.Model.ApiVersion = Get("HARNESS_API_VERSION") ?? config.Model.ApiVersion;
    }

    private static void ApplyToolSwitchEnvironmentOverrides(HarnessConfig config)
    {
        string? Get(string name) => Environment.GetEnvironmentVariable(name);

        if (Get("HARNESS_ENABLE_SHELL") is { Length: > 0 } shellFlag)
        {
            config.Tools.EnableShellTool = IsTrue(shellFlag);
            config.Tools.Shell.Enabled = config.Tools.EnableShellTool;
        }

        if (Get("HARNESS_ENABLE_HTTP") is { Length: > 0 } httpFlag)
        {
            config.Tools.EnableHttpTool = IsTrue(httpFlag);
            config.Tools.Http.Enabled = config.Tools.EnableHttpTool;
        }

        if (Get("HARNESS_ENABLE_TODO") is { Length: > 0 } todoFlag)
        {
            config.Tools.EnableTodo = IsTrue(todoFlag);
        }

        if (Get("HARNESS_ENABLE_AGENT_MODE") is { Length: > 0 } modeFlag)
        {
            config.Agent.EnableAgentMode = IsTrue(modeFlag);
        }
    }

    private static bool IsTrue(string value)
        => value is "1" or "true" or "yes" or "on";

    /// <summary>把配置里的相对路径统一解析为绝对路径（以仓库根为基准）。</summary>
    internal static void ResolvePaths(HarnessConfig config, string repoRoot)
    {
        config.Tools.WorkspaceRoot = Absolute(repoRoot, config.Tools.WorkspaceRoot);
        if (!string.IsNullOrWhiteSpace(config.Tools.Sandbox.WorkspaceRoot))
        {
            config.Tools.Sandbox.WorkspaceRoot = Absolute(repoRoot, config.Tools.Sandbox.WorkspaceRoot);
        }
        config.Memory.Directory = Absolute(repoRoot, config.Memory.Directory);
        config.Sessions.Directory = Absolute(repoRoot, config.Sessions.Directory);
        config.Telemetry.JournalPath = Absolute(repoRoot, config.Telemetry.JournalPath);
        config.Approval.RulesPath = Absolute(repoRoot, config.Approval.RulesPath);

        if (config.Agent.InstructionsFile is { Length: > 0 } baseInstructionFile)
        {
            config.Agent.InstructionsFile = Absolute(repoRoot, baseInstructionFile);
        }

        foreach (AgentProfileSettings profile in config.Agents.Values)
        {
            if (profile.InstructionsFile is { Length: > 0 } file)
            {
                profile.InstructionsFile = Absolute(repoRoot, file);
            }

            if (profile.Skills is not null)
            {
                profile.Skills.AdditionalPaths = profile.Skills.AdditionalPaths
                    .Select(path => Absolute(repoRoot, path))
                    .ToList();
            }
        }

        var skillPaths = new List<string>(config.Skills.Paths);
        foreach (SkillSourceSettings source in config.Skills.Sources.Where(s => s.Enabled))
        {
            if (string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(source.Path))
            {
                skillPaths.Add(source.Path);
            }
        }

        config.Skills.Paths = skillPaths.Count > 0
            ? skillPaths.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => Absolute(repoRoot, p)).ToList()
            : [Path.Combine(repoRoot, "skills")];

        foreach (McpServerConfig server in config.McpServers)
        {
            server.Args = (server.Args ?? []).Select(arg => ResolveMcpArgument(repoRoot, arg)).ToList();
            if (!string.IsNullOrWhiteSpace(server.Cwd))
            {
                server.Cwd = Absolute(repoRoot, ExpandMcpPath(repoRoot, server.Cwd));
            }
        }
    }

    /// <summary>
    /// 展开 MCP 参数/工作目录里的仓库占位符：<c>${REPO_ROOT}</c>、<c>${WORKSPACE}</c>、<c>${HARNESS_WORKSPACE}</c>。
    /// 种子用占位符保存，迁移到其他机器时无需改配置。
    /// </summary>
    public static string ExpandMcpPath(string repoRoot, string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("${", StringComparison.Ordinal))
        {
            return value;
        }

        string root = Path.GetFullPath(repoRoot);
        string workspace = Path.Combine(root, "workspace");
        return value
            .Replace("${REPO_ROOT}", root, StringComparison.OrdinalIgnoreCase)
            .Replace("${WORKSPACE}", workspace, StringComparison.OrdinalIgnoreCase)
            .Replace("${HARNESS_WORKSPACE}", workspace, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析 MCP 参数中的相对 .dll 路径；数据库覆盖层（DatabaseConfigStore）也复用此逻辑。</summary>
    public static string ResolveMcpArgument(string repoRoot, string argument)
    {
        argument = ExpandMcpPath(repoRoot, argument);
        if (!argument.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(argument))
        {
            return argument;
        }

        string candidate = Path.Combine(repoRoot, argument);
        if (File.Exists(candidate))
        {
            return candidate;
        }

        // 支持 Debug/Release 混用：在 bin 下寻找同名程序集，取最新构建。
        string assemblyName = Path.GetFileName(argument);
        string projectDirectory = Path.GetDirectoryName(argument) ?? string.Empty;
        string? projectRoot = projectDirectory.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        string searchRoot = projectRoot is null ? repoRoot : Path.Combine(repoRoot, projectRoot);

        if (Directory.Exists(searchRoot))
        {
            string? found = Directory.EnumerateFiles(searchRoot, assemblyName, SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (found is not null)
            {
                return found;
            }
        }

        return candidate;
    }

    private static string Absolute(string repoRoot, string path)
        => Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(repoRoot, path));
}

/// <summary>配置校验结果。</summary>
public sealed class ConfigValidationResult
{
    public List<string> Errors { get; } = [];

    public List<string> Warnings { get; } = [];

    public bool IsValid => this.Errors.Count == 0;
}

/// <summary>启动期配置校验：把“配置写错”从运行期错误提前到启动期。</summary>
public static class ConfigValidator
{
    private static readonly HashSet<string> KnownCompactionStrategies = new(StringComparer.OrdinalIgnoreCase)
    {
        "sliding", "summarize", "toolresults", "tool-results", "pipeline",
    };

    public static ConfigValidationResult Validate(HarnessConfig config, string repoRoot)
    {
        var result = new ConfigValidationResult();

        ValidateModel("model", config.Model, result);

        foreach ((string name, ModelSettings model) in config.Models)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                result.Errors.Add("models 中存在空名称。");
                continue;
            }

            if (name.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                result.Warnings.Add("models.default 会被根配置 model 覆盖。");
            }

            ValidateModel($"models.{name}", model, result);
        }

        ValidateAgent("agent", config.Agent, result);

        if (config.Agents.Count > 0 && !config.Agents.ContainsKey(config.DefaultAgent) &&
            !string.Equals(config.DefaultAgent, "default", StringComparison.OrdinalIgnoreCase))
        {
            result.Errors.Add($"defaultAgent '{config.DefaultAgent}' 未在 agents 中定义。");
        }

        foreach ((string name, AgentProfileSettings profile) in config.Agents)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                result.Errors.Add("agents 中存在空名称。");
                continue;
            }

            string modelName = profile.Model ?? config.Agent.Model;
            if (!modelName.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                !config.Models.ContainsKey(modelName))
            {
                result.Errors.Add($"agents.{name}.model 引用了不存在的模型档案 '{modelName}'。");
            }

            if (profile.InstructionsFile is { Length: > 0 } file && !File.Exists(file))
            {
                result.Errors.Add($"agents.{name}.instructionsFile 不存在：{file}");
            }

            if (profile.Mode is { Length: > 0 } mode && !IsKnownMode(mode))
            {
                result.Errors.Add($"agents.{name}.mode 非法：'{mode}'（可选 execute / plan / readonly）。");
            }

            if (profile.McpServers is { Count: > 0 } servers)
            {
                if (servers.Any(server => server.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)) &&
                    servers.Count > 1)
                {
                    result.Errors.Add($"agents.{name}.mcpServers 中的 '{AgentProfileResolver.NoMcp}' 必须单独使用。");
                }

                foreach (string server in servers.Where(server =>
                             !server.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!config.McpServers.Any(s => string.Equals(s.Name, server, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Errors.Add($"agents.{name}.mcpServers 引用了不存在的服务器 '{server}'。");
                    }
                }
            }

            if (profile.Skills?.McpSources is { Count: > 0 } mcpSources)
            {
                if (mcpSources.Any(item => item.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)) &&
                    mcpSources.Count > 1)
                {
                    result.Errors.Add($"agents.{name}.skills.mcpSources 中的 '{AgentProfileResolver.NoMcp}' 必须单独使用。");
                }

                foreach (string server in mcpSources.Where(item =>
                             !item.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!config.McpServers.Any(s => string.Equals(s.Name, server, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Errors.Add($"agents.{name}.skills.mcpSources 引用了不存在的服务器 '{server}'。");
                    }
                }
            }

            ValidateProfileNumbers($"agents.{name}", profile, result);
        }

        if (config.Agent.InstructionsFile is { Length: > 0 } baseFile && !File.Exists(baseFile))
        {
            result.Errors.Add($"agent.instructionsFile 不存在：{baseFile}");
        }

        if (!IsKnownMode(config.Agent.Mode))
        {
            result.Errors.Add($"agent.mode 非法：'{config.Agent.Mode}'（可选 execute / plan / readonly）。");
        }

        ValidateApproval(config.Approval, result);
        ValidateTools(config.Tools, result);
        ValidateSkills(config, result);
        ValidateMcp(config.McpServers, repoRoot, result);
        ValidateMultimodal(config.Multimodal, result);

        if (!KnownCompactionStrategies.Contains(config.Compaction.Strategy))
        {
            result.Errors.Add($"compaction.strategy 非法：'{config.Compaction.Strategy}'（可选 sliding / summarize / toolResults / pipeline）。");
        }

        foreach (string step in config.Compaction.Pipeline)
        {
            if (!KnownCompactionStrategies.Contains(step) ||
                string.Equals(step, "pipeline", StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"compaction.pipeline 含非法子策略：'{step}'（不能嵌套 pipeline）。");
            }
        }

        if (config.Compaction.ContextWindowTokens is < 0 or > 10_000_000)
        {
            result.Errors.Add("compaction.contextWindowTokens 必须在 0-10000000 之间（0 表示不启用窗口钳制）。");
        }

        if (config.Compaction.ReserveTokens is < 0 or > 1_000_000)
        {
            result.Errors.Add("compaction.reserveTokens 必须在 0-1000000 之间。");
        }

        if (config.Compaction.ContextWindowTokens > 0 &&
            config.Compaction.ContextWindowTokens <= config.Compaction.ReserveTokens + 1000)
        {
            result.Errors.Add("compaction.contextWindowTokens 必须大于 reserveTokens + 1000，否则压缩预算不足。");
        }

        if (config.Compaction.TokenBudget < 1000)
        {
            result.Errors.Add("compaction.tokenBudget 必须 >= 1000。");
        }

        if (config.Compaction.MinRetainedMessages < 2)
        {
            result.Errors.Add("compaction.minRetainedMessages 必须 >= 2。");
        }

        if (config.Web.Port is < 1 or > 65535)
        {
            result.Errors.Add($"web.port 非法：{config.Web.Port}。");
        }

        foreach (string origin in config.Web.AllowedOrigins)
        {
            if (origin.Contains('*') ||
                !Uri.TryCreate(origin, UriKind.Absolute, out Uri? parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
                parsed.AbsolutePath != "/" ||
                !string.IsNullOrEmpty(parsed.Query) ||
                !string.IsNullOrEmpty(parsed.Fragment))
            {
                result.Errors.Add(
                    $"web.allowedOrigins 含非法来源：'{origin}'（需为 http/https 绝对来源，不能使用 *、路径或查询串）。");
            }
        }

        if (config.Web.ApprovalTimeoutSeconds is < 5 or > 3600)
        {
            result.Errors.Add("web.approvalTimeoutSeconds 必须在 5-3600 之间。");
        }

        if (config.Sessions.Store is not ("database" or "db" or "sqlite" or "file" or "memory"))
        {
            result.Errors.Add($"sessions.store 非法：'{config.Sessions.Store}'（可选 database / file / memory）。");
        }

        if (config.Sessions.Store is "database" or "db" or "sqlite" && !config.Database.Enabled)
        {
            result.Warnings.Add("sessions.store=database 但 database.enabled=false，会话将回退到文件存储。");
        }

        if (config.Database.Enabled)
        {
            string provider = config.Database.Provider.Trim().ToLowerInvariant();
            if (provider is not ("sqlite" or "sqlite3" or "mysql" or "mariadb" or "postgresql" or "postgres" or "pgsql" or "npgsql" or "sqlserver" or "mssql" or "oracle"))
            {
                result.Errors.Add($"database.provider 非法：'{config.Database.Provider}'（可选 sqlite / mysql / postgresql / sqlserver / oracle）。");
            }

            if (string.IsNullOrWhiteSpace(config.Database.ConnectionString))
            {
                result.Errors.Add("database.connectionString 不能为空。");
            }
        }

        string seedMode = (config.Seed.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (seedMode is not ("missing-only" or "force"))
        {
            result.Errors.Add($"seed.mode 非法：'{config.Seed.Mode}'（可选 missing-only / force）。");
        }

        string seedProfile = (config.Seed.Profile ?? string.Empty).Trim().ToLowerInvariant();
        if (seedProfile is not ("minimal" or "standard" or "demo"))
        {
            result.Errors.Add($"seed.profile 非法：'{config.Seed.Profile}'（可选 minimal / standard / demo）。");
        }

        if (string.IsNullOrWhiteSpace(config.Seed.AdminPasswordEnv))
        {
            result.Errors.Add("seed.adminPasswordEnv 不能为空（默认 HARNESS_ADMIN_PASSWORD）。");
        }

        if (config.Seed.LockWaitSeconds is < 0 or > 600)
        {
            result.Errors.Add("seed.lockWaitSeconds 需在 0-600 之间。");
        }

        if (!string.IsNullOrWhiteSpace(config.Seed.AdminPassword))
        {
            List<string> policy = Security.PasswordHasher.Validate(config.Seed.AdminPassword, "admin");
            if (policy.Count > 0)
            {
                result.Warnings.Add(
                    "seed.adminPassword 不符合密码策略：" + string.Join(" ", policy) +
                    " 仍会写入并强制首次登录改密；生产环境建议改用环境变量或留空随机生成。");
            }
        }

        if (string.IsNullOrWhiteSpace(config.Seed.InitialPasswordFile))
        {
            result.Errors.Add("seed.initialPasswordFile 不能为空（默认 .harness/initial-admin-password.txt）。");
        }

        if (config.Seed.Enabled && !config.Database.Enabled)
        {
            result.Warnings.Add("seed.enabled=true 但 database.enabled=false，种子不会执行。");
        }

        if (config.Seed.Enabled && seedMode == "force")
        {
            result.Warnings.Add("seed.mode=force：启动时会把系统内置菜单/角色/模型/智能体/工具/MCP/技能/审批规则重置为基线；用户新增项保留。");
        }

        if (config.MessageInjection.MaxQueuedMessages is < 1 or > 100)
        {
            result.Errors.Add("messageInjection.maxQueuedMessages 必须在 1-100 之间。");
        }

        if (config.Elicitation.TimeoutSeconds is < 5 or > 3600)
        {
            result.Errors.Add("elicitation.timeoutSeconds 必须在 5-3600 之间。");
        }

        foreach (ElicitationRuleSettings rule in config.Elicitation.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Question))
            {
                result.Errors.Add($"elicitation.rules[{rule.Id}].question 不能为空。");
            }

            if (rule.Keywords.Count == 0)
            {
                result.Errors.Add($"elicitation.rules[{rule.Id}].keywords 至少需要一个关键词。");
            }

            if (rule.MaxLength is <= 0)
            {
                result.Errors.Add($"elicitation.rules[{rule.Id}].maxLength 必须大于 0。");
            }

            if (rule.Options.Count > ElicitationValidation.MaxOptionCount)
            {
                result.Errors.Add(
                    $"elicitation.rules[{rule.Id}].options 最多 {ElicitationValidation.MaxOptionCount} 项。");
            }

            if (rule.Options.Any(option => (option ?? string.Empty).Length > ElicitationValidation.MaxOptionLength))
            {
                result.Errors.Add(
                    $"elicitation.rules[{rule.Id}].options 单项长度不能超过 {ElicitationValidation.MaxOptionLength} 字符。");
            }

            if (!rule.AllowFreeText && rule.Options.All(string.IsNullOrWhiteSpace))
            {
                result.Errors.Add(
                    $"elicitation.rules[{rule.Id}] 既不允许自由输入又没有候选选项，用户将无法回答。");
            }
        }

        if (config.LoopAgent.Enabled && config.LoopAgent.MaxAttempts is < 1 or > 10)
        {
            result.Errors.Add("loopAgent.maxAttempts 必须在 1-10 之间。");
        }

        ValidateBackgroundAgents(config, result);
        ValidateLogs(config.Logs, result);
        ValidateCommands(config.Commands, result);
        ValidateHooks(config.Hooks, result);
        ValidateRepoMap(config.RepoMap, result);
        ValidateSessions(config.Sessions, result);
        ValidateRetention(config.Retention, result);

        return result;
    }

    private static void ValidateRetention(RetentionSettings retention, ConfigValidationResult result)
    {
        if (retention.SessionEventDays is < 1 or > 3650)
        {
            result.Errors.Add("retention.sessionEventDays 需在 1-3650 之间。");
        }

        if (retention.MaxSessionEvents is < 1000 or > 50_000_000)
        {
            result.Errors.Add("retention.maxSessionEvents 需在 1000-50000000 之间。");
        }

        if (retention.BranchPerSession is < 1 or > 1000)
        {
            result.Errors.Add("retention.branchPerSession 需在 1-1000 之间。");
        }

        if (retention.CheckpointDays is < 1 or > 3650)
        {
            result.Errors.Add("retention.checkpointDays 需在 1-3650 之间。");
        }

        if (retention.IntervalHours is < 0 or > 720)
        {
            result.Errors.Add("retention.intervalHours 需在 0-720 之间。");
        }

        if (retention.MinActiveDays is < 1 or > 365)
        {
            result.Errors.Add("retention.minActiveDays 需在 1-365 之间。");
        }
    }

    private static void ValidateLogs(LogSettings logs, ConfigValidationResult result)
    {
        string level = (logs.MinimumLevel ?? string.Empty).Trim().ToLowerInvariant();
        if (level is not ("debug" or "info" or "warn" or "warning" or "error"))
        {
            result.Errors.Add($"logs.minimumLevel 非法：'{logs.MinimumLevel}'（可选 debug / info / warn / error）。");
        }

        if (logs.RetentionDays is < 1 or > 3650)
        {
            result.Errors.Add("logs.retentionDays 需在 1-3650 之间。");
        }

        if (logs.QueueCapacity is < 16 or > 200_000)
        {
            result.Errors.Add("logs.queueCapacity 需在 16-200000 之间。");
        }

        if (logs.BatchSize is < 1 || logs.BatchSize > Math.Max(1, logs.QueueCapacity))
        {
            result.Errors.Add("logs.batchSize 需在 1 与 queueCapacity 之间。");
        }

        if (logs.MaxParameterChars is < 128 or > 32_000)
        {
            result.Errors.Add("logs.maxParameterChars 需在 128-32000 之间。");
        }

        if (logs.MaxStackChars is < 512 or > 64_000)
        {
            result.Errors.Add("logs.maxStackChars 需在 512-64000 之间。");
        }

        if (logs.ExportMaxRows is < 1 or > 100_000)
        {
            result.Errors.Add("logs.exportMaxRows 需在 1-100000 之间。");
        }
    }

    private static void ValidateCommands(CommandsSettings commands, ConfigValidationResult result)
    {
        if (!commands.Enabled)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < commands.Items.Count; index++)
        {
            CommandSettings item = commands.Items[index];
            string prefix = $"commands.items[{index}]";
            string name = (item.Name ?? string.Empty).Trim().TrimStart('/');
            if (name.Length == 0)
            {
                result.Errors.Add($"{prefix}.name 不能为空。");
                continue;
            }

            if (name.Any(char.IsWhiteSpace) || name.Contains('/'))
            {
                result.Errors.Add($"{prefix}.name 不能包含空白或斜杠：'{item.Name}'。");
            }

            if (!seen.Add(name))
            {
                result.Errors.Add($"commands.items 中存在重复命令名 '{name}'。");
            }

            if (string.IsNullOrWhiteSpace(item.Template))
            {
                result.Errors.Add($"{prefix}.template 不能为空。");
            }
        }
    }

    private static void ValidateHooks(HooksSettings hooks, ConfigValidationResult result)
    {
        if (!hooks.Enabled)
        {
            return;
        }

        if (hooks.MaxOutputChars is < 256 or > 64_000)
        {
            result.Errors.Add("hooks.maxOutputChars 需在 256-64000 之间。");
        }

        if (hooks.Items.Count == 0)
        {
            result.Warnings.Add("hooks.enabled=true 但 items 为空，不会执行任何 hook。");
        }

        string[] events = ["run_start", "run_end", "pre_tool", "post_tool"];
        for (int index = 0; index < hooks.Items.Count; index++)
        {
            HookSettings item = hooks.Items[index];
            string prefix = $"hooks.items[{index}]";
            if (!events.Contains(item.Event, StringComparer.OrdinalIgnoreCase))
            {
                result.Errors.Add($"{prefix}.event 非法：'{item.Event}'（可选 {string.Join(" / ", events)}）。");
            }

            if (string.IsNullOrWhiteSpace(item.Command))
            {
                result.Errors.Add($"{prefix}.command 不能为空。");
            }

            if (item.TimeoutSeconds is < 1 or > 120)
            {
                result.Errors.Add($"{prefix}.timeoutSeconds 需在 1-120 之间。");
            }

            if (!item.FailurePolicy.Equals("ignore", StringComparison.OrdinalIgnoreCase) &&
                !item.FailurePolicy.Equals("abort", StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"{prefix}.failurePolicy 非法：'{item.FailurePolicy}'（可选 ignore / abort）。");
            }
        }
    }

    private static void ValidateRepoMap(RepoMapSettings repoMap, ConfigValidationResult result)
    {
        if (repoMap.MaxDepth is < 0 or > 8)
        {
            result.Errors.Add("repoMap.maxDepth 需在 0-8 之间。");
        }

        if (repoMap.MaxEntries is < 20 or > 20_000)
        {
            result.Errors.Add("repoMap.maxEntries 需在 20-20000 之间。");
        }

        if (repoMap.MaxChars is < 200 or > 64_000)
        {
            result.Errors.Add("repoMap.maxChars 需在 200-64000 之间。");
        }

        if (repoMap.RefreshSeconds is < 1 or > 3600)
        {
            result.Errors.Add("repoMap.refreshSeconds 需在 1-3600 之间。");
        }
    }

    private static void ValidateSessions(SessionsSettings sessions, ConfigValidationResult result)
    {
        if (sessions.MaxCheckpoints is < 1 or > 200)
        {
            result.Errors.Add("sessions.maxCheckpoints 需在 1-200 之间。");
        }

        if (sessions.MaxSnapshotBytes is < 0 or > 16 * 1024 * 1024)
        {
            result.Errors.Add("sessions.maxSnapshotBytes 需在 0-16777216 之间（0 表示禁用文件快照）。");
        }

        if (sessions.EventSnapshotEvery is < 5 or > 500)
        {
            result.Errors.Add("sessions.eventSnapshotEvery 需在 5-500 之间。");
        }
    }

    private static void ValidateBackgroundAgents(HarnessConfig config, ConfigValidationResult result)
    {
        BackgroundAgentsSettings background = config.BackgroundAgents;
        if (background.MaxConcurrent is < 1 or > 32)
        {
            result.Errors.Add("backgroundAgents.maxConcurrent 必须在 1-32 之间。");
        }

        if (background.TimeoutSeconds is < 5 or > 3600)
        {
            result.Errors.Add("backgroundAgents.timeoutSeconds 必须在 5-3600 之间。");
        }

        if (background.MaxTasksPerSession is < 1 or > 100)
        {
            result.Errors.Add("backgroundAgents.maxTasksPerSession 必须在 1-100 之间。");
        }

        if (background.MaxDepth is < 0 or > 4)
        {
            result.Errors.Add("backgroundAgents.maxDepth 必须在 0-4 之间（0 表示禁止派生）。");
        }

        if (background.MaxResultChars is < 500 or > 200000)
        {
            result.Errors.Add("backgroundAgents.maxResultChars 必须在 500-200000 之间。");
        }

        if (background.ApprovalMode.Trim().ToLowerInvariant() is not ("inherit" or "deny" or "denyall" or "strict" or "all" or "approveall" or "auto"))
        {
            result.Errors.Add($"backgroundAgents.approvalMode 非法：'{background.ApprovalMode}'（可选 inherit / deny / all）。");
        }

        foreach (string agent in background.AllowedAgents)
        {
            if (!config.Agents.ContainsKey(agent) &&
                !string.Equals(agent, AgentProfileResolver.DefaultId, StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"backgroundAgents.allowedAgents 引用了不存在的智能体档案 '{agent}'。");
            }
        }
    }

    public static void ValidateOrThrow(HarnessConfig config, string repoRoot)
    {
        ConfigValidationResult result = Validate(config, repoRoot);
        if (result.Errors.Count > 0)
        {
            throw new InvalidOperationException("配置校验失败：\n  - " + string.Join("\n  - ", result.Errors));
        }
    }

    private static void ValidateModel(string path, ModelSettings model, ConfigValidationResult result)
    {
        if (string.IsNullOrWhiteSpace(model.Provider) || !ModelProviderRegistry.IsKnown(model.Provider))
        {
            result.Errors.Add($"{path}.provider 非法：'{model.Provider}'（可用：{ModelProviderRegistry.Names}；插件可注册更多）。");
        }

        if (string.IsNullOrWhiteSpace(model.Model))
        {
            result.Errors.Add($"{path}.model 不能为空。");
        }

        if (!string.Equals(model.Provider, "mock", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(model.Provider, "offline", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                result.Errors.Add($"{path}.baseUrl 必须是 http/https 绝对地址：'{model.BaseUrl}'。");
            }
        }

        if (model.TimeoutSeconds is < 5 or > 3600)
        {
            result.Errors.Add($"{path}.timeoutSeconds 必须在 5-3600 之间。");
        }

        if (model.MaxRetries is < 0 or > 10)
        {
            result.Errors.Add($"{path}.maxRetries 必须在 0-10 之间。");
        }

        if (model.ApiKeyEnv is { Length: > 0 } keyEnv)
        {
            if (!keyEnv.All(character => char.IsLetterOrDigit(character) || character == '_'))
            {
                result.Errors.Add($"{path}.apiKeyEnv 必须是环境变量名（字母、数字、下划线）：'{keyEnv}'。");
            }
            else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(keyEnv)))
            {
                result.Warnings.Add($"{path}.apiKeyEnv 指向的 {keyEnv} 尚未设置；运行时会尝试内置回退变量。");
            }
        }
    }

    private static void ValidateAgent(string path, AgentSettings agent, ConfigValidationResult result)
    {
        if (agent.MaxIterations is < 1 or > 100)
        {
            result.Errors.Add($"{path}.maxIterations 必须在 1-100 之间。");
        }

        if (agent.MaxToolCalls is < 1 or > 1000)
        {
            result.Errors.Add($"{path}.maxToolCalls 必须在 1-1000 之间。");
        }

        if (agent.RunTimeoutSeconds is < 0 or > 86400)
        {
            result.Errors.Add($"{path}.runTimeoutSeconds 必须在 0-86400 之间（0 表示不限制）。");
        }

        if (agent.ToolTimeoutSeconds is < 1 or > 3600)
        {
            result.Errors.Add($"{path}.toolTimeoutSeconds 必须在 1-3600 之间。");
        }

        if (agent.MaxParallelToolCalls is < 1 or > 16)
        {
            result.Errors.Add($"{path}.maxParallelToolCalls 必须在 1-16 之间。");
        }

        if (agent.ToolMaxRetries is < 0 or > 3)
        {
            result.Errors.Add($"{path}.toolMaxRetries 必须在 0-3 之间。");
        }

        if (agent.Temperature is < 0 or > 2)
        {
            result.Errors.Add($"{path}.temperature 必须在 0-2 之间。");
        }
    }

    private static void ValidateProfileNumbers(string path, AgentProfileSettings profile, ConfigValidationResult result)
    {
        if (profile.MaxIterations is < 1 or > 100)
        {
            result.Errors.Add($"{path}.maxIterations 必须在 1-100 之间。");
        }

        if (profile.MaxToolCalls is < 1 or > 1000)
        {
            result.Errors.Add($"{path}.maxToolCalls 必须在 1-1000 之间。");
        }

        if (profile.Temperature is < 0 or > 2)
        {
            result.Errors.Add($"{path}.temperature 必须在 0-2 之间。");
        }

        if (profile.RunTimeoutSeconds is < 0 or > 86400)
        {
            result.Errors.Add($"{path}.runTimeoutSeconds 必须在 0-86400 之间（0 表示不限制）。");
        }

        if (profile.ToolTimeoutSeconds is < 1 or > 3600)
        {
            result.Errors.Add($"{path}.toolTimeoutSeconds 必须在 1-3600 之间。");
        }
    }

    private static void ValidateApproval(ApprovalSettings approval, ConfigValidationResult result)
    {
        string mode = approval.Mode.Trim().ToLowerInvariant();
        if (mode is not ("readonly" or "read-only" or "all" or "approveall" or "auto" or "deny" or "denyall" or "strict"))
        {
            result.Errors.Add($"approval.mode 非法：'{approval.Mode}'。");
        }

        foreach (ApprovalRuleSettings rule in approval.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Tool) && string.IsNullOrWhiteSpace(rule.Category))
            {
                result.Errors.Add("approval.rules 中的规则必须设置 tool 或 category。");
            }

            if (rule.Decision is not ("allow" or "deny"))
            {
                result.Errors.Add($"approval.rules.decision 非法：'{rule.Decision}'（可选 allow / deny）。");
            }
        }
    }

    private static void ValidateTools(ToolsSettings tools, ConfigValidationResult result)
    {
        if (tools.Shell.TimeoutSeconds is < 1 or > 3600)
        {
            result.Errors.Add("tools.shell.timeoutSeconds 必须在 1-3600 之间。");
        }

        if (tools.Http.TimeoutSeconds is < 1 or > 300)
        {
            result.Errors.Add("tools.http.timeoutSeconds 必须在 1-300 之间。");
        }

        if (tools.Http.MaxChars < 100)
        {
            result.Errors.Add("tools.http.maxChars 必须 >= 100。");
        }

        if (tools.File.MaxReadBytes < 1024)
        {
            result.Errors.Add("tools.file.maxReadBytes 必须 >= 1024。");
        }

        SandboxSettings sandbox = tools.Sandbox;
        if (sandbox.Implementation.Trim().ToLowerInvariant() is not ("process" or "custom"))
        {
            result.Errors.Add($"tools.sandbox.implementation 非法：'{sandbox.Implementation}'（可选 process / custom）。");
        }
        else if (string.Equals(sandbox.Implementation, "custom", StringComparison.OrdinalIgnoreCase) &&
                 (string.IsNullOrWhiteSpace(sandbox.CustomProvider) ||
                  !AgentHarness.Core.Tools.ToolSandboxRegistry.IsRegistered(sandbox.CustomProvider)))
        {
            result.Errors.Add(
                $"tools.sandbox.customProvider 未注册：'{sandbox.CustomProvider}'（可用实现：{string.Join(" / ", AgentHarness.Core.Tools.ToolSandboxRegistry.Names)}）。");
        }

        if (sandbox.MaxStdoutChars is < 1024 or > 10_000_000)
        {
            result.Errors.Add("tools.sandbox.maxStdoutChars 需在 1024-10000000 之间。");
        }

        if (sandbox.MaxStderrChars is < 1024 or > 10_000_000)
        {
            result.Errors.Add("tools.sandbox.maxStderrChars 需在 1024-10000000 之间。");
        }

        if (sandbox.DefaultTimeoutSeconds is < 1 or > 3600)
        {
            result.Errors.Add("tools.sandbox.defaultTimeoutSeconds 需在 1-3600 之间。");
        }

        if (sandbox.MaxTimeoutSeconds is < 1 or > 3600)
        {
            result.Errors.Add("tools.sandbox.maxTimeoutSeconds 需在 1-3600 之间。");
        }
        else if (sandbox.MaxTimeoutSeconds < sandbox.DefaultTimeoutSeconds)
        {
            result.Errors.Add("tools.sandbox.maxTimeoutSeconds 不能小于 defaultTimeoutSeconds。");
        }

        if (!string.IsNullOrWhiteSpace(sandbox.WorkspaceRoot) && !Directory.Exists(sandbox.WorkspaceRoot))
        {
            result.Errors.Add($"tools.sandbox.workspaceRoot 不存在或不可访问：'{sandbox.WorkspaceRoot}'。");
        }
    }

    private static void ValidateSkills(HarnessConfig config, ConfigValidationResult result)
    {
        SkillsSettings skills = config.Skills;
        foreach (InlineSkillSettings inline in skills.Inline)
        {
            if (string.IsNullOrWhiteSpace(inline.Name))
            {
                result.Errors.Add("skills.inline 中存在空的 name。");
            }

            if (string.IsNullOrWhiteSpace(inline.Body))
            {
                result.Errors.Add($"skills.inline.{inline.Name}.body 不能为空。");
            }
        }

        foreach (SkillSourceSettings source in skills.Sources)
        {
            if (!SkillSourceRegistry.TryGet(source.Type, out _))
            {
                string available = string.Join(" / ", SkillSourceRegistry.List().Select(item => item.Type));
                result.Errors.Add($"skills.sources.type 非法：'{source.Type}'（可用：{available}；插件可注册更多）。");
                continue;
            }

            if (string.Equals(source.Type, "mcp", StringComparison.OrdinalIgnoreCase))
            {
                string server = source.Options.TryGetValue("server", out string? configured) && !string.IsNullOrWhiteSpace(configured)
                    ? configured.Trim()
                    : (source.Path ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(server))
                {
                    result.Errors.Add("skills.sources（type=mcp）必须设置 options.server（或 path）。");
                }
                else if (!config.McpServers.Any(item => string.Equals(item.Name, server, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Warnings.Add($"skills.sources 引用的 MCP 服务器 '{server}' 未在 mcpServers 中定义，相关技能会被跳过。");
                }
            }
        }

        if (skills.ScriptTimeoutSeconds is < 1 or > 3600)
        {
            result.Errors.Add("skills.scriptTimeoutSeconds 必须在 1-3600 之间。");
        }
    }

    private static void ValidateMultimodal(MultimodalSettings multimodal, ConfigValidationResult result)
    {
        if (multimodal.MaxImagesPerMessage < 1 || multimodal.MaxImagesPerMessage > 16)
        {
            result.Errors.Add("multimodal.maxImagesPerMessage 需在 1-16 之间。");
        }

        if (multimodal.MaxImageBytes < 16 * 1024 || multimodal.MaxImageBytes > 32L * 1024 * 1024)
        {
            result.Errors.Add("multimodal.maxImageBytes 需在 16KB-32MB 之间。");
        }

        if (multimodal.MaxTotalImageBytes < multimodal.MaxImageBytes)
        {
            result.Errors.Add("multimodal.maxTotalImageBytes 不能小于 maxImageBytes。");
        }

        if (multimodal.MaxUrlLength < 1024)
        {
            result.Errors.Add("multimodal.maxUrlLength 至少 1024。");
        }

        if (multimodal.AllowedMimeTypes.Count == 0)
        {
            result.Errors.Add("multimodal.allowedMimeTypes 不能为空（多模态开启时至少允许一种图片类型）。");
        }

        foreach (string mime in multimodal.AllowedMimeTypes)
        {
            if (string.IsNullOrWhiteSpace(mime) || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"multimodal.allowedMimeTypes 含非法值：'{mime}'（需以 image/ 开头）。");
            }
        }
    }

    private static void ValidateMcp(List<McpServerConfig> servers, string repoRoot, ConfigValidationResult result)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (McpServerConfig server in servers)
        {
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                result.Errors.Add("mcpServers 中存在空名称。");
                continue;
            }

            if (!names.Add(server.Name))
            {
                result.Errors.Add($"mcpServers 名称重复：'{server.Name}'。");
            }

            if (!server.Enabled)
            {
                continue;
            }

            if (!McpTransportRegistry.TryGet(server.Transport, out _))
            {
                string available = string.Join(" / ", McpTransportRegistry.List().Select(item => item.Name));
                result.Errors.Add($"mcpServers.{server.Name}.transport 非法：'{server.Transport}'（可用：{available}；插件可注册更多）。");
            }
            else if (string.Equals(server.Transport, "http", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(server.Url, UriKind.Absolute, out Uri? uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    result.Errors.Add($"mcpServers.{server.Name}.url 必须是 http/https 绝对地址。");
                }
            }
            else if (string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(server.Command))
                {
                    result.Errors.Add($"mcpServers.{server.Name}.command 不能为空。");
                }
                else
                {
                    try
                    {
                        server.ValidateForConnect();
                    }
                    catch (InvalidOperationException ex)
                    {
                        result.Errors.Add($"mcpServers.{server.Name}：{ex.Message}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(server.Cwd))
                {
                    string full;
                    try
                    {
                        full = Path.GetFullPath(server.Cwd);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        result.Errors.Add($"mcpServers.{server.Name}.cwd 不是合法路径：{server.Cwd}");
                        full = string.Empty;
                    }

                    if (full.Length > 0 && !Directory.Exists(full))
                    {
                        result.Errors.Add($"mcpServers.{server.Name}.cwd 不存在：{server.Cwd}");
                    }
                    else if (full.Length > 0 && !IsWithin(repoRoot, full))
                    {
                        result.Errors.Add($"mcpServers.{server.Name}.cwd 必须位于仓库根目录内：{server.Cwd}");
                    }
                }
            }

            if (server.TimeoutSeconds is < 1 or > 3600)
            {
                result.Errors.Add($"mcpServers.{server.Name}.timeoutSeconds 必须在 1-3600 之间。");
            }

            if (server.MaxReconnectAttempts is < 0 or > 50)
            {
                result.Errors.Add($"mcpServers.{server.Name}.maxReconnectAttempts 必须在 0-50 之间。");
            }

            if (server.ReconnectBaseDelayMs is < 200 or > 60000 ||
                server.ReconnectMaxDelayMs is < 200 or > 300000 ||
                server.ReconnectBaseDelayMs > server.ReconnectMaxDelayMs)
            {
                result.Errors.Add(
                    $"mcpServers.{server.Name} 的重连等待需满足 200 <= base <= max <= 300000（当前 {server.ReconnectBaseDelayMs}/{server.ReconnectMaxDelayMs}）。");
            }

            if (server.MaxOutputChars is < 1000 or > 10_000_000)
            {
                result.Errors.Add($"mcpServers.{server.Name}.maxOutputChars 必须在 1000-10000000 之间。");
            }
        }
    }

    private static bool IsWithin(string root, string path)
    {
        string normalizedRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string normalized = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalized.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownMode(string mode)
        => mode.Equals("execute", StringComparison.OrdinalIgnoreCase) ||
           mode.Equals("plan", StringComparison.OrdinalIgnoreCase) ||
           mode.Equals("readonly", StringComparison.OrdinalIgnoreCase);
}

/// <summary>定位仓库根目录（向上查找解决方案文件）。</summary>
public static class RepoLayout
{
    public static string FindRepoRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            if (File.Exists(Path.Combine(directory, "AgentHarness.sln")) ||
                Directory.Exists(Path.Combine(directory, "src")) && Directory.Exists(Path.Combine(directory, "mcp-servers")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory.TrimEnd(Path.DirectorySeparatorChar));
        }

        return Directory.GetCurrentDirectory();
    }
}
