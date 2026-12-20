using SqlSugar;

namespace AgentHarness.Data;

/// <summary>数据库连接选项（来自 appsettings 的 database 节点，可被环境变量覆盖）。</summary>
public sealed class DatabaseOptions
{
    /// <summary>是否启用数据库持久化；关闭时回退文件存储。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>sqlite | mysql | postgresql | sqlserver。</summary>
    public string Provider { get; set; } = "sqlite";

    /// <summary>连接串。SQLite 默认 Data Source=.harness/harness.db（相对仓库根）。</summary>
    public string ConnectionString { get; set; } = "Data Source=.harness/harness.db";

    /// <summary>启动时自动建库建表。</summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>首次启动时把 appsettings 中的智能体/工具/MCP/技能配置写入数据库。</summary>
    public bool SeedFromConfig { get; set; } = true;
}

/// <summary>配置表：智能体档案。所有运行期字段都显式存储，便于 UI 直接编辑。</summary>
[SugarTable("ah_agents", "智能体档案")]
[SugarIndex("ix_ah_agents_model", nameof(Model), OrderByType.Asc)]
[SugarIndex("ix_ah_agents_enabled_updated", nameof(Enabled), OrderByType.Asc, nameof(UpdatedAt), OrderByType.Desc)]
public sealed class AgentConfigEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "智能体标识（稳定主键）")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Name), Length = 128, DefaultValue = "''", ColumnDescription = "显示名称")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(Model), Length = 64, DefaultValue = "'default'", ColumnDescription = "引用的模型档案名")]
    public string Model { get; set; } = "default";

    [SugarColumn(ColumnName = nameof(Instructions), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "系统提示词/指令")]
    public string? Instructions { get; set; }

    [SugarColumn(ColumnName = nameof(Mode), Length = 32, DefaultValue = "'execute'", ColumnDescription = "运行模式：execute/plan")]
    public string Mode { get; set; } = "execute";

    [SugarColumn(ColumnName = nameof(MaxIterations), DefaultValue = "12", ColumnDescription = "最大迭代轮数")]
    public int MaxIterations { get; set; } = 12;

    [SugarColumn(ColumnName = nameof(MaxToolCalls), DefaultValue = "40", ColumnDescription = "单轮最大工具调用数")]
    public int MaxToolCalls { get; set; } = 40;

    [SugarColumn(ColumnName = nameof(MaxToolResultChars), DefaultValue = "32000", ColumnDescription = "工具结果最大字符数")]
    public int MaxToolResultChars { get; set; } = 32000;

    [SugarColumn(ColumnName = nameof(ToolTimeoutSeconds), DefaultValue = "120", ColumnDescription = "工具调用超时（秒）")]
    public int ToolTimeoutSeconds { get; set; } = 120;

    [SugarColumn(ColumnName = nameof(Temperature), IsNullable = true, DefaultValue = "0.3", ColumnDescription = "采样温度")]
    public double? Temperature { get; set; } = 0.3;

    [SugarColumn(ColumnName = nameof(MaxOutputTokens), IsNullable = true, ColumnDescription = "最大输出 token 数")]
    public int? MaxOutputTokens { get; set; }

    [SugarColumn(ColumnName = nameof(CompactionTokenBudget), DefaultValue = "48000", ColumnDescription = "上下文压缩 token 预算")]
    public int CompactionTokenBudget { get; set; } = 48000;

    [SugarColumn(ColumnName = nameof(EnableAgentMode), DefaultValue = "1", ColumnDescription = "是否启用 Agent 模式")]
    public bool EnableAgentMode { get; set; } = true;

    [SugarColumn(ColumnName = nameof(EnableTodo), DefaultValue = "1", ColumnDescription = "是否启用待办工具")]
    public bool EnableTodo { get; set; } = true;

    [SugarColumn(ColumnName = nameof(EnableMemory), DefaultValue = "1", ColumnDescription = "是否启用记忆")]
    public bool EnableMemory { get; set; } = true;

    [SugarColumn(ColumnName = nameof(EnableSkills), DefaultValue = "1", ColumnDescription = "是否启用技能")]
    public bool EnableSkills { get; set; } = true;

    [SugarColumn(ColumnName = nameof(EnableCompaction), DefaultValue = "1", ColumnDescription = "是否启用上下文压缩")]
    public bool EnableCompaction { get; set; } = true;

    /// <summary>工具选择 JSON：{ include, exclude, excludeCategories }。</summary>
    [SugarColumn(ColumnName = nameof(ToolsJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "工具选择 JSON")]
    public string? ToolsJson { get; set; }

    /// <summary>技能选择 JSON：{ include, exclude, additionalPaths, enableScripts }。</summary>
    [SugarColumn(ColumnName = nameof(SkillsJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "技能选择 JSON")]
    public string? SkillsJson { get; set; }

    /// <summary>可用的 MCP 服务器名称 JSON 数组；空数组表示全部启用服务器。</summary>
    [SugarColumn(ColumnName = nameof(McpServersJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "MCP 服务器白名单 JSON")]
    public string? McpServersJson { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(IsDefault), DefaultValue = "0", ColumnDescription = "是否默认智能体")]
    public bool IsDefault { get; set; }

    /// <summary>由种子基线创建：force 重置时会被还原，缺失模式下不会被覆盖。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置（force 重置会还原）")]
    public bool IsSystem { get; set; }

    /// <summary>种子来源：json（分层文件）或 code:完整类名；用于 force 时区分归属。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    /// <summary>乐观并发版本号：每次更新 +1，条件更新失败返回 409。</summary>
    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本号")]
    public int Version { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 工具配置表。
/// Kind=module 表示内置工具模块（file/shell/http/time/todo），SettingsJson 直接映射到 ToolsSettings；
/// Kind=tool 表示按工具名的启用/禁用覆盖（支持 * 通配）。
/// </summary>
[SugarTable("ah_tools", "工具配置")]
[SugarIndex("ix_ah_tools_kind", nameof(Kind), OrderByType.Asc)]
[SugarIndex("ix_ah_tools_category", nameof(Category), OrderByType.Asc)]
public sealed class ToolConfigEntity
{
    [SugarColumn(ColumnName = nameof(Name), Length = 128, IsPrimaryKey = true, ColumnDescription = "工具或模块名")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Kind), Length = 32, DefaultValue = "'module'", ColumnDescription = "module/tool")]
    public string Kind { get; set; } = "module";

    [SugarColumn(ColumnName = nameof(Category), Length = 32, DefaultValue = "'general'", ColumnDescription = "工具分类")]
    public string Category { get; set; } = "general";

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(SettingsJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "工具设置 JSON")]
    public string? SettingsJson { get; set; }

    /// <summary>系统内置工具：force 重置时还原，用户新增工具不受影响。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    /// <summary>种子来源：json（分层文件）或 code:完整类名；用于 force 时区分归属。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    /// <summary>乐观并发版本号：每次更新 +1，条件更新失败返回 409。</summary>
    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本号")]
    public int Version { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>MCP 服务器配置表。</summary>
[SugarTable("ah_mcp_servers", "MCP 服务器配置")]
[SugarIndex("ix_ah_mcp_servers_transport", nameof(Transport), OrderByType.Asc)]
[SugarIndex("ix_ah_mcp_servers_enabled", nameof(Enabled), OrderByType.Asc)]
public sealed class McpServerConfigEntity
{
    [SugarColumn(ColumnName = nameof(Name), Length = 64, IsPrimaryKey = true, ColumnDescription = "服务器名")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Transport), Length = 16, DefaultValue = "'stdio'", ColumnDescription = "传输方式：stdio/http")]
    public string Transport { get; set; } = "stdio";

    [SugarColumn(ColumnName = nameof(Command), Length = 256, IsNullable = true, ColumnDescription = "stdio 启动命令")]
    public string? Command { get; set; }

    [SugarColumn(ColumnName = nameof(ArgsJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "命令参数 JSON 数组")]
    public string? ArgsJson { get; set; }

    [SugarColumn(ColumnName = nameof(EnvJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "环境变量 JSON 对象")]
    public string? EnvJson { get; set; }

    [SugarColumn(ColumnName = nameof(Cwd), Length = 512, IsNullable = true, ColumnDescription = "stdio 工作目录")]
    public string? Cwd { get; set; }

    /// <summary>配置来源：manual（管理页）/ import（mcpServers 导入）/ seed（内置种子）/ config（配置文件）。</summary>
    [SugarColumn(ColumnName = nameof(Source), Length = 16, DefaultValue = "'manual'", ColumnDescription = "配置来源")]
    public string Source { get; set; } = "manual";

    /// <summary>说明/禁用原因：种子会写清 npx 依赖、需要哪些密钥等，管理页直接展示。</summary>
    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "说明/禁用原因")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(Url), Length = 512, IsNullable = true, ColumnDescription = "HTTP 端点")]
    public string? Url { get; set; }

    [SugarColumn(ColumnName = nameof(HeadersJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "HTTP 头 JSON 对象")]
    public string? HeadersJson { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(RequireApproval), DefaultValue = "0", ColumnDescription = "调用是否需要审批")]
    public bool RequireApproval { get; set; }

    [SugarColumn(ColumnName = nameof(Required), DefaultValue = "0", ColumnDescription = "是否必需（失败阻断启动）")]
    public bool Required { get; set; }

    [SugarColumn(ColumnName = nameof(TimeoutSeconds), DefaultValue = "60", ColumnDescription = "调用超时（秒）")]
    public int TimeoutSeconds { get; set; } = 60;

    [SugarColumn(ColumnName = nameof(ReconnectEnabled), DefaultValue = "1", ColumnDescription = "进程退出后自动重连")]
    public bool ReconnectEnabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(MaxReconnectAttempts), DefaultValue = "5", ColumnDescription = "最大重连次数")]
    public int MaxReconnectAttempts { get; set; } = 5;

    [SugarColumn(ColumnName = nameof(ReconnectBaseDelayMs), DefaultValue = "1000", ColumnDescription = "首次重连等待毫秒")]
    public int ReconnectBaseDelayMs { get; set; } = 1000;

    [SugarColumn(ColumnName = nameof(ReconnectMaxDelayMs), DefaultValue = "30000", ColumnDescription = "重连等待上限毫秒")]
    public int ReconnectMaxDelayMs { get; set; } = 30000;

    [SugarColumn(ColumnName = nameof(MaxOutputChars), DefaultValue = "100000", ColumnDescription = "工具输出最大字符数")]
    public int MaxOutputChars { get; set; } = 100000;

    [SugarColumn(ColumnName = nameof(ToolAllowJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "工具白名单 JSON")]
    public string? ToolAllowJson { get; set; }

    [SugarColumn(ColumnName = nameof(ToolDenyJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "工具黑名单 JSON")]
    public string? ToolDenyJson { get; set; }

    [SugarColumn(ColumnName = nameof(ExposeResourcesAsTools), DefaultValue = "0", ColumnDescription = "是否把资源暴露为工具")]
    public bool ExposeResourcesAsTools { get; set; }

    [SugarColumn(ColumnName = nameof(ExposePromptsAsTools), DefaultValue = "0", ColumnDescription = "是否把提示词暴露为工具")]
    public bool ExposePromptsAsTools { get; set; }

    /// <summary>系统内置 MCP 服务器：force 重置时还原，用户新增服务器不受影响。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    /// <summary>种子来源：json（分层文件）或 code:完整类名；用于 force 时区分归属。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    /// <summary>乐观并发版本号：每次更新 +1，条件更新失败返回 409。</summary>
    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本号")]
    public int Version { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 技能配置表。Kind=directory 表示技能目录来源（Path），Kind=inline 表示内联技能（Body）。
/// </summary>
[SugarTable("ah_skills", "技能配置")]
[SugarIndex("ix_ah_skills_kind", nameof(Kind), OrderByType.Asc)]
[SugarIndex("ix_ah_skills_enabled", nameof(Enabled), OrderByType.Asc)]
public sealed class SkillConfigEntity
{
    [SugarColumn(ColumnName = nameof(Name), Length = 128, IsPrimaryKey = true, ColumnDescription = "技能名")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Kind), Length = 16, DefaultValue = "'directory'", ColumnDescription = "directory/inline")]
    public string Kind { get; set; } = "directory";

    [SugarColumn(ColumnName = nameof(Path), Length = 512, IsNullable = true, ColumnDescription = "技能目录/文件路径")]
    public string? Path { get; set; }

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(Body), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "内联技能正文")]
    public string? Body { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    /// <summary>系统内置技能：force 重置时还原，用户新增技能不受影响。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    /// <summary>种子来源：json（分层文件）或 code:完整类名；用于 force 时区分归属。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    /// <summary>乐观并发版本号：每次更新 +1，条件更新失败返回 409。</summary>
    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本号")]
    public int Version { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 模型配置表：每个智能体可引用不同模型档案。
/// 密钥支持两种来源：档案内直接保存（<see cref="ApiKeyCipher"/>，AES-GCM 密文，接口只回显掩码）
/// 或引用环境变量（<see cref="ApiKeyEnv"/>，仅保存变量名）。运行时优先使用档案密钥。
/// </summary>
[SugarTable("ah_models", "模型档案")]
[SugarIndex("ix_ah_models_provider", nameof(Provider), OrderByType.Asc)]
[SugarIndex("ix_ah_models_enabled", nameof(Enabled), OrderByType.Asc)]
public sealed class ModelConfigEntity
{
    [SugarColumn(ColumnName = nameof(Name), Length = 64, IsPrimaryKey = true, ColumnDescription = "模型档案名")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Provider), Length = 32, DefaultValue = "'openai'", ColumnDescription = "提供方：openai/azure-openai/deepseek/ollama/mock")]
    public string Provider { get; set; } = "openai";

    [SugarColumn(ColumnName = nameof(Model), Length = 128, DefaultValue = "'gpt-4o-mini'", ColumnDescription = "模型名")]
    public string Model { get; set; } = "gpt-4o-mini";

    [SugarColumn(ColumnName = nameof(BaseUrl), Length = 512, IsNullable = true, ColumnDescription = "API 基地址")]
    public string? BaseUrl { get; set; }

    [SugarColumn(ColumnName = nameof(ApiVersion), Length = 32, IsNullable = true, ColumnDescription = "Azure API 版本")]
    public string? ApiVersion { get; set; }

    [SugarColumn(ColumnName = nameof(TimeoutSeconds), DefaultValue = "180", ColumnDescription = "请求超时（秒）")]
    public int TimeoutSeconds { get; set; } = 180;

    [SugarColumn(ColumnName = nameof(MaxRetries), DefaultValue = "2", ColumnDescription = "最大重试次数")]
    public int MaxRetries { get; set; } = 2;

    /// <summary>密钥所在环境变量名；为空表示使用 provider 内置回退链。</summary>
    [SugarColumn(ColumnName = nameof(ApiKeyEnv), Length = 128, IsNullable = true, ColumnDescription = "密钥环境变量名（不存密钥）")]
    public string? ApiKeyEnv { get; set; }

    /// <summary>
    /// 档案内保存的 API Key 密文（AES-GCM，格式 enc:v1:base64）。
    /// 为 null 表示未保存密钥，运行时回落到 <see cref="ApiKeyEnv"/> 与 provider 内置回退链；
    /// 明文永不落库，也不会通过管理接口返回。
    /// </summary>
    [SugarColumn(ColumnName = nameof(ApiKeyCipher), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "API Key 密文（AES-GCM，不存明文）")]
    public string? ApiKeyCipher { get; set; }

    [SugarColumn(ColumnName = nameof(ExtraHeadersJson), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "额外请求头 JSON")]
    public string? ExtraHeadersJson { get; set; }

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(IsDefault), DefaultValue = "0", ColumnDescription = "是否默认模型")]
    public bool IsDefault { get; set; }

    /// <summary>系统内置模型档案：force 重置时还原，用户新增模型不受影响。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    /// <summary>是否支持图片输入；null 表示按 provider 默认（mock=true，其它=false）。</summary>
    [SugarColumn(ColumnName = nameof(SupportsVision), IsNullable = true, ColumnDescription = "是否支持图片输入（null 表示按厂商默认）")]
    public bool? SupportsVision { get; set; }

    /// <summary>种子来源：json（分层文件）或 code:完整类名；用于 force 时区分归属。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    /// <summary>乐观并发版本号：每次更新 +1，条件更新失败返回 409。</summary>
    [SugarColumn(ColumnName = nameof(Version), DefaultValue = "0", ColumnDescription = "乐观并发版本号")]
    public int Version { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>会话表：PayloadJson 保存完整会话（历史 + 提供器状态），其余列用于列表与排序。</summary>
[SugarTable("ah_sessions", "会话")]
[SugarIndex("ix_ah_sessions_updated", nameof(UpdatedAt), OrderByType.Desc)]
[SugarIndex("ix_ah_sessions_owner_updated", nameof(OwnerUserId), OrderByType.Asc, nameof(UpdatedAt), OrderByType.Desc)]
public sealed class SessionEntity
{
    [SugarColumn(ColumnName = nameof(SessionId), Length = 64, IsPrimaryKey = true, ColumnDescription = "会话 ID")]
    public string SessionId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Title), Length = 200, DefaultValue = "''", ColumnDescription = "会话标题")]
    public string Title { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(MessageCount), DefaultValue = "0", ColumnDescription = "消息条数")]
    public int MessageCount { get; set; }

    [SugarColumn(ColumnName = nameof(TokenEstimate), ColumnDataType = "bigint", DefaultValue = "0", ColumnDescription = "估算 token 数")]
    public long TokenEstimate { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>会话所属用户；null 表示历史共享会话（升级前创建），仅数据范围 all 的账号可见。</summary>
    [SugarColumn(ColumnName = nameof(OwnerUserId), Length = 64, IsNullable = true, ColumnDescription = "所属用户 ID；NULL 为历史共享会话")]
    public string? OwnerUserId { get; set; }

    /// <summary>
    /// 内部会话：团队成员的子会话。数据照常保留（团队详情可跳转），但不进入普通会话列表，
    /// 避免一次团队运行把侧栏刷出多条“团队任务简报”会话。
    /// </summary>
    [SugarColumn(ColumnName = nameof(IsInternal), DefaultValue = "0", ColumnDescription = "内部会话（团队子会话），列表默认隐藏")]
    public bool IsInternal { get; set; }

    [SugarColumn(ColumnName = nameof(PayloadJson), ColumnDataType = "TEXT", ColumnDescription = "完整会话 JSON")]
    public string PayloadJson { get; set; } = "{}";
}

/// <summary>审批规则表（“总是允许/总是拒绝”）。</summary>
[SugarTable("ah_approval_rules", "审批规则")]
[SugarIndex("ix_ah_approval_rules_tool", nameof(ToolPattern), OrderByType.Asc)]
[SugarIndex("ix_ah_approval_rules_category", nameof(Category), OrderByType.Asc)]
public sealed class ApprovalRuleEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(ToolPattern), Length = 128, IsNullable = true, ColumnDescription = "工具名匹配模式（支持 *）")]
    public string? ToolPattern { get; set; }

    [SugarColumn(ColumnName = nameof(Category), Length = 32, IsNullable = true, ColumnDescription = "工具分类")]
    public string? Category { get; set; }

    [SugarColumn(ColumnName = nameof(Decision), Length = 16, DefaultValue = "'allow'", ColumnDescription = "allow/deny")]
    public string Decision { get; set; } = "allow";

    /// <summary>作用域：global / agent / session；旧数据升级时回填为 global。</summary>
    [SugarColumn(ColumnName = nameof(ScopeKind), Length = 16, DefaultValue = "'global'", IsNullable = true, ColumnDescription = "作用域：global/agent/session")]
    public string? ScopeKind { get; set; }

    /// <summary>作用域标识：agentId 或 sessionId；global 时为空。</summary>
    [SugarColumn(ColumnName = nameof(ScopeId), Length = 64, IsNullable = true, ColumnDescription = "作用域标识：agentId/sessionId")]
    public string? ScopeId { get; set; }

    /// <summary>规则过期时间（UTC）；为空表示不过期（仅管理员显式配置）。</summary>
    [SugarColumn(ColumnName = nameof(ExpiresAt), IsNullable = true, ColumnDescription = "过期时间（UTC）")]
    public DateTime? ExpiresAt { get; set; }

    /// <summary>创建人用户名，便于审计与撤销。</summary>
    [SugarColumn(ColumnName = nameof(CreatedBy), Length = 64, IsNullable = true, ColumnDescription = "创建人")]
    public string? CreatedBy { get; set; }

    /// <summary>系统内置审批规则：force 重置时还原，用户新增规则不受影响。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    /// <summary>种子来源：code:完整类名；force 只重置/删除同一来源的系统规则。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：code:类名")]
    public string? SeedSource { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC，应用写入）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>后台子智能体任务：状态落库，进程重启后仍可查询；运行中的任务在启动时标记为 interrupted。</summary>
[SugarTable("ah_background_tasks", "后台子智能体任务")]
public sealed class BackgroundTaskEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "任务 ID（bg-0001）")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Title), Length = 200, ColumnDescription = "任务标题")]
    public string Title { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Prompt), ColumnDataType = "TEXT", ColumnDescription = "任务提示词")]
    public string Prompt { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(AgentId), Length = 64, IsNullable = true, ColumnDescription = "智能体档案 ID")]
    public string? AgentId { get; set; }

    [SugarColumn(ColumnName = nameof(OwnerSessionId), Length = 64, IsNullable = true, ColumnDescription = "父会话 ID")]
    public string? OwnerSessionId { get; set; }

    [SugarColumn(ColumnName = nameof(Status), Length = 24, ColumnDescription = "queued/running/completed/failed/cancelled/timedout/interrupted")]
    public string Status { get; set; } = "queued";

    [SugarColumn(ColumnName = nameof(ChildSessionId), Length = 64, IsNullable = true, ColumnDescription = "子会话 ID")]
    public string? ChildSessionId { get; set; }

    [SugarColumn(ColumnName = nameof(Result), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "任务结果")]
    public string? Result { get; set; }

    [SugarColumn(ColumnName = nameof(Error), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "错误信息")]
    public string? Error { get; set; }

    [SugarColumn(ColumnName = nameof(Depth), ColumnDescription = "派生深度")]
    public int Depth { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(StartedAt), IsNullable = true, ColumnDescription = "开始时间（UTC）")]
    public DateTime? StartedAt { get; set; }

    [SugarColumn(ColumnName = nameof(CompletedAt), IsNullable = true, ColumnDescription = "完成时间（UTC）")]
    public DateTime? CompletedAt { get; set; }

    /// <summary>租约持有者实例 ID；空表示未认领。</summary>
    [SugarColumn(ColumnName = nameof(LeaseOwner), Length = 64, IsNullable = true, ColumnDescription = "租约持有者实例 ID")]
    public string? LeaseOwner { get; set; }

    /// <summary>租约到期时间（UTC）；到期后其他实例可回收。</summary>
    [SugarColumn(ColumnName = nameof(LeaseUntil), IsNullable = true, ColumnDescription = "租约到期时间（UTC）")]
    public DateTime? LeaseUntil { get; set; }

    [SugarColumn(ColumnName = nameof(HeartbeatAt), IsNullable = true, ColumnDescription = "最近心跳时间（UTC）")]
    public DateTime? HeartbeatAt { get; set; }

    /// <summary>认领次数：用于区分首次执行与租约过期回收。</summary>
    [SugarColumn(ColumnName = nameof(Attempt), DefaultValue = "0", ColumnDescription = "认领/执行次数")]
    public int Attempt { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 配置变更表：自增 Id 即全局单调版本号，供其他实例轮询热重载/缓存失效。
/// 相比 ah_meta 的读改写，自增主键在 SQLite/PostgreSQL 上都是原子分配，不会少记版本。
/// </summary>
[SugarTable("ah_config_changes", "配置变更表")]
[SugarIndex("ix_ah_config_changes_created", nameof(CreatedAt), OrderByType.Desc)]
[SugarIndex("ix_ah_config_changes_kind", nameof(Kind), OrderByType.Asc, nameof(Id), OrderByType.Desc)]
public sealed class ConfigChangeEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键（即版本号）")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(Kind), Length = 32, ColumnDescription = "变更类别：agent/model/tool/mcp/skill/dict/param/rbac/...")]
    public string Kind { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ResourceId), Length = 128, IsNullable = true, ColumnDescription = "资源标识")]
    public string? ResourceId { get; set; }

    [SugarColumn(ColumnName = nameof(Action), Length = 32, ColumnDescription = "动作：create/update/delete/toggle/...")]
    public string Action { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Actor), Length = 64, IsNullable = true, ColumnDescription = "操作人")]
    public string? Actor { get; set; }

    [SugarColumn(ColumnName = nameof(InstanceId), Length = 64, IsNullable = true, ColumnDescription = "写入实例")]
    public string? InstanceId { get; set; }

    [SugarColumn(ColumnName = nameof(Summary), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "变更摘要（不含密钥）")]
    public string? Summary { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>实例注册与心跳：用于诊断多实例存活与租约回收。</summary>
[SugarTable("ah_instances", "实例心跳")]
public sealed class InstanceEntity
{
    [SugarColumn(ColumnName = nameof(InstanceId), Length = 64, IsPrimaryKey = true, ColumnDescription = "实例 ID")]
    public string InstanceId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ProcessId), ColumnDescription = "进程 ID")]
    public int ProcessId { get; set; }

    [SugarColumn(ColumnName = nameof(Machine), Length = 128, IsNullable = true, ColumnDescription = "主机名")]
    public string? Machine { get; set; }

    [SugarColumn(ColumnName = nameof(Provider), Length = 32, IsNullable = true, ColumnDescription = "数据库类型")]
    public string? Provider { get; set; }

    [SugarColumn(ColumnName = nameof(StartedAt), ColumnDescription = "启动时间（UTC）")]
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(LastSeenAt), ColumnDescription = "最近心跳（UTC）")]
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(Status), Length = 16, DefaultValue = "'running'", ColumnDescription = "running/stopped")]
    public string Status { get; set; } = "running";
}

/// <summary>会话运行租约：保证同一会话同一时刻只有一个实例执行模型/工具链，避免 payload 后写覆盖。</summary>
[SugarTable("ah_session_leases", "会话运行租约")]
public sealed class SessionLeaseEntity
{
    [SugarColumn(ColumnName = nameof(SessionId), Length = 64, IsPrimaryKey = true, ColumnDescription = "会话 ID")]
    public string SessionId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Owner), Length = 64, ColumnDescription = "持有者实例 ID")]
    public string Owner { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(LeaseUntil), ColumnDescription = "租约到期时间（UTC）")]
    public DateTime LeaseUntil { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 写接口幂等键：同一用户 + 方法 + 路径 + Idempotency-Key 只执行一次。
/// InProgress 行带过期时间，进程崩溃后过期即可被重新占用。
/// </summary>
[SugarTable("ah_idempotency_keys", "写接口幂等键")]
[SugarIndex("ix_ah_idempotency_expires", nameof(ExpiresAt), OrderByType.Asc)]
public sealed class IdempotencyKeyEntity
{
    [SugarColumn(ColumnName = nameof(Key), Length = 128, IsPrimaryKey = true, ColumnDescription = "幂等键（含作用域哈希）")]
    public string Key { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Scope), Length = 64, ColumnDescription = "作用域：用户名/令牌哈希")]
    public string Scope { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Method), Length = 8, ColumnDescription = "HTTP 方法")]
    public string Method { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Path), Length = 256, ColumnDescription = "请求路径")]
    public string Path { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(RequestHash), Length = 64, ColumnDescription = "请求体哈希")]
    public string RequestHash { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(State), Length = 16, DefaultValue = "'in-progress'", ColumnDescription = "in-progress/completed")]
    public string State { get; set; } = "in-progress";

    [SugarColumn(ColumnName = nameof(StatusCode), IsNullable = true, ColumnDescription = "已完成响应状态码")]
    public int? StatusCode { get; set; }

    [SugarColumn(ColumnName = nameof(ContentType), Length = 128, IsNullable = true, ColumnDescription = "已完成响应 Content-Type")]
    public string? ContentType { get; set; }

    [SugarColumn(ColumnName = nameof(ResponseBody), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "已完成响应体（≤256KB）")]
    public string? ResponseBody { get; set; }

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(ExpiresAt), ColumnDescription = "过期时间（UTC）")]
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(10);
}

/// <summary>
/// 会话分支快照：编辑重发/切换分支时保存被截断的一段历史（整段会话 payload）。
/// 只保存快照，不改变会话主表；切换时把快照恢复为当前历史。
/// </summary>
[SugarTable("ah_session_branches", "会话分支快照")]
public sealed class SessionBranchEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "分支 ID（br-开头）")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(SessionId), Length = 64, ColumnDescription = "会话 ID")]
    public string SessionId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Label), Length = 120, ColumnDescription = "分支标签")]
    public string Label { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Anchor), ColumnDescription = "分支起点（历史下标）")]
    public int Anchor { get; set; }

    [SugarColumn(ColumnName = nameof(MessageCount), ColumnDescription = "分支包含的消息数")]
    public int MessageCount { get; set; }

    [SugarColumn(ColumnName = nameof(Payload), ColumnDataType = "TEXT", ColumnDescription = "会话 payload（AgentSessionSerializer JSON）")]
    public string Payload { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>元数据表：schema 版本与各类配置的 seed 标记。</summary>
[SugarTable("ah_meta", "元数据")]
public sealed class MetaEntity
{
    [SugarColumn(ColumnName = nameof(Key), Length = 128, IsPrimaryKey = true, ColumnDescription = "元数据键")]
    public string Key { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Value), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "元数据值")]
    public string? Value { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
