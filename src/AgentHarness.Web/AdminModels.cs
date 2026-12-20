using System.Text.Json;

namespace AgentHarness.Web;

public sealed record AdminToolSelectionDto(
    IReadOnlyList<string> Include,
    IReadOnlyList<string> Exclude,
    IReadOnlyList<string> ExcludeCategories);

public sealed record AdminSkillSelectionDto(
    IReadOnlyList<string> Include,
    IReadOnlyList<string> Exclude,
    IReadOnlyList<string> AdditionalPaths,
    bool? EnableScripts,
    IReadOnlyList<string>? McpSources = null,
    string? Mode = null,
    IReadOnlyList<string>? Names = null);

public sealed record AdminAgentDto(
    string Id,
    string Name,
    string? Description,
    string Model,
    string? Instructions,
    string Mode,
    int MaxIterations,
    int MaxToolCalls,
    int MaxToolResultChars,
    int ToolTimeoutSeconds,
    double? Temperature,
    int? MaxOutputTokens,
    int CompactionTokenBudget,
    bool EnableAgentMode,
    bool EnableTodo,
    bool EnableMemory,
    bool EnableSkills,
    bool EnableCompaction,
    AdminToolSelectionDto Tools,
    AdminSkillSelectionDto Skills,
    IReadOnlyList<string> McpServers,
    bool Enabled,
    bool IsDefault,
    DateTime UpdatedAt,
    bool IsSystem = false,
    int Version = 0);

public sealed record AgentUpsertRequest(
    string? Id,
    string? Name,
    string? Description,
    string? Model,
    string? Instructions,
    string? Mode,
    int? MaxIterations,
    int? MaxToolCalls,
    int? MaxToolResultChars,
    int? ToolTimeoutSeconds,
    double? Temperature,
    int? MaxOutputTokens,
    int? CompactionTokenBudget,
    bool? EnableAgentMode,
    bool? EnableTodo,
    bool? EnableMemory,
    bool? EnableSkills,
    bool? EnableCompaction,
    AdminToolSelectionDto? Tools,
    AdminSkillSelectionDto? Skills,
    List<string>? McpServers,
    bool? Enabled,
    bool? IsDefault,
    int? Version = null);

/// <summary>
/// 复制智能体：新标识必填（不合法或冲突时拒绝），名称缺省为「原名称 副本」。
/// 只复制绑定与运行参数，不复制任何密钥（档案本身只引用模型名，密钥存于模型档案/环境变量）。
/// </summary>
public sealed record AgentDuplicateRequest(string? Id, string? Name);

public sealed record AdminToolDto(
    string Name,
    string Kind,
    string Category,
    bool Enabled,
    string? Description,
    JsonElement Settings,
    bool BuiltInModule,
    DateTime UpdatedAt,
    bool IsSystem = false,
    int Version = 0);

public sealed record ToolUpsertRequest(
    string? Name,
    string? Kind,
    string? Category,
    bool? Enabled,
    string? Description,
    JsonElement? Settings,
    int? Version = null);

/// <summary>管理页展示的 MCP 工具：远端名、智能体暴露名、说明与输入参数 schema（JSON 原文）。</summary>
public sealed record AdminMcpToolDto(
    string Name,
    string ExposedName,
    string? Description,
    string? InputSchema);

public sealed record AdminMcpServerDto(
    string Name,
    string Transport,
    string? Command,
    IReadOnlyList<string> Args,
    Dictionary<string, string> Env,
    string? Url,
    Dictionary<string, string> Headers,
    bool Enabled,
    bool RequireApproval,
    bool Required,
    int TimeoutSeconds,
    IReadOnlyList<string> ToolAllow,
    IReadOnlyList<string> ToolDeny,
    bool ExposeResourcesAsTools,
    bool ExposePromptsAsTools,
    DateTime UpdatedAt,
    bool IsSystem = false,
    string? Cwd = null,
    string Source = "manual",
    bool ReconnectEnabled = true,
    int MaxReconnectAttempts = 5,
    int ReconnectBaseDelayMs = 1000,
    int ReconnectMaxDelayMs = 30000,
    int MaxOutputChars = 100000,
    string Status = "stopped",
    int ToolCount = 0,
    string? LastError = null,
    DateTimeOffset? LastConnectedAt = null,
    int ReconnectAttempts = 0,
    string? Description = null,
    IReadOnlyList<string>? MissingEnv = null,
    IReadOnlyList<AdminMcpToolDto>? Tools = null,
    DateTimeOffset? ToolsFetchedAt = null,
    int Version = 0);

public sealed record McpServerUpsertRequest(
    string? Name,
    string? Transport,
    string? Command,
    List<string>? Args,
    Dictionary<string, string>? Env,
    string? Url,
    Dictionary<string, string>? Headers,
    bool? Enabled,
    bool? RequireApproval,
    bool? Required,
    int? TimeoutSeconds,
    List<string>? ToolAllow,
    List<string>? ToolDeny,
    bool? ExposeResourcesAsTools,
    bool? ExposePromptsAsTools,
    string? Cwd = null,
    bool? ReconnectEnabled = null,
    int? MaxReconnectAttempts = null,
    int? ReconnectBaseDelayMs = null,
    int? ReconnectMaxDelayMs = null,
    int? MaxOutputChars = null,
    string? Description = null,
    int? Version = null);

/// <summary>mcpServers JSON 导入（Claude Desktop / Cursor / Continue 兼容格式）。</summary>
public sealed record McpImportRequest(string? Json, string? Mode = "skip");

public sealed record McpImportPreviewItem(
    string Name,
    string Transport,
    string? Command,
    IReadOnlyList<string> Args,
    Dictionary<string, string> Env,
    string? Cwd,
    string? Url,
    int TimeoutSeconds,
    bool Enabled,
    string Action,
    IReadOnlyList<string> Errors,
    Dictionary<string, string>? Headers = null);

public sealed record McpImportPreview(
    bool Ok,
    int Total,
    int Creatable,
    int Conflicts,
    int Invalid,
    IReadOnlyList<McpImportPreviewItem> Items,
    string? Error = null);

public sealed record AdminSkillDto(
    string Name,
    string Kind,
    string? Path,
    string? Description,
    string? Body,
    bool Enabled,
    IReadOnlyList<string> ResolvedSkills,
    DateTime UpdatedAt,
    bool IsSystem = false,
    bool? PathExists = null,
    string Status = "ok",
    string? Issue = null,
    int Version = 0);

/// <summary>
/// 配置文件（appsettings）声明的接入来源：MCP / 类技能等。只读，启停与增删仍在配置文件维护。
/// </summary>
public sealed record AdminSkillIntegrationDto(
    string Type,
    string Target,
    bool Enabled,
    IReadOnlyList<string> Skills,
    string Status,
    string? Issue = null);

/// <summary>全量已发现技能（不做档案过滤），用于配置页按来源分组与冲突展示。</summary>
public sealed record SkillCatalogDto(
    string Name,
    string Description,
    string Origin,
    string SourceType,
    string Path,
    IReadOnlyList<string> Resources,
    IReadOnlyList<string> Scripts,
    IReadOnlyList<string> Agents,
    bool DefaultVisible = true,
    string? Version = null,
    DateTime? UpdatedAt = null);

/// <summary>同名技能冲突：Kept* 为实际生效版本，Ignored* 为被覆盖版本。</summary>
public sealed record SkillConflictDto(
    string Name,
    string KeptOrigin,
    string KeptPath,
    string IgnoredOrigin,
    string IgnoredPath);

public sealed record SkillUpsertRequest(
    string? Name,
    string? Kind,
    string? Path,
    string? Description,
    string? Body,
    bool? Enabled,
    int? Version = null);

/// <summary>只读预览请求：zip 走 multipart，目录/内联走该 JSON 结构。</summary>
public sealed record SkillPreviewRequest(
    string? Kind,
    string? Path,
    string? Name,
    string? Description,
    string? Body);

/// <summary>技能页的绑定更新：只表达启用哪些技能，不影响来源与工具清单。</summary>
public sealed record SkillBindingRequest(
    string? Mode,
    IReadOnlyList<string>? Names,
    bool? EnableScripts);

/// <summary>技能绑定的当前状态（按智能体档案）。</summary>
public sealed record AgentSkillBindingDto(
    string AgentId,
    string AgentName,
    bool AgentEnabled,
    bool EnableSkills,
    string Mode,
    IReadOnlyList<string> Names,
    bool? EnableScripts,
    IReadOnlyList<string> EffectiveSkills,
    bool Legacy = false);

/// <summary>旧绑定迁移结果：有变化时前端需要显式提示。</summary>
public sealed record SkillBindingMigrationDto(
    bool Applied,
    int Converted,
    IReadOnlyList<string> Warnings);

/// <summary>模型档案（密钥只暴露环境变量名与是否已解析，不返回密钥值）。</summary>
public sealed record AdminModelDto(
    string Name,
    string Provider,
    string Model,
    string? BaseUrl,
    string? ApiVersion,
    int TimeoutSeconds,
    int MaxRetries,
    string? ApiKeyEnv,
    Dictionary<string, string> ExtraHeaders,
    string? Description,
    bool Enabled,
    bool IsDefault,
    bool HasCredentials,
    string? KeySource,
    DateTime UpdatedAt,
    bool IsSystem = false,
    bool? SupportsVision = null,
    bool HasApiKey = false,
    string? ApiKeyMasked = null,
    int Version = 0);

public sealed record ModelUpsertRequest(
    string? Name,
    string? Provider,
    string? Model,
    string? BaseUrl,
    string? ApiVersion,
    int? TimeoutSeconds,
    int? MaxRetries,
    string? ApiKeyEnv,
    Dictionary<string, string>? ExtraHeaders,
    string? Description,
    bool? Enabled,
    bool? IsDefault,
    bool? SupportsVision = null,
    string? ApiKey = null,
    bool? ClearApiKey = null,
    int? Version = null);

public sealed record AdminModelProviderDto(
    string Name,
    string Description,
    bool RequiresApiKey,
    bool IsOffline,
    IReadOnlyList<string> Aliases);

public sealed record AdminPluginDto(
    string Name,
    string Description,
    string? Version,
    string Assembly,
    string Type,
    string? Error);

/// <summary>插件生态总览：4 类扩展点的注册与发现结果。</summary>
public sealed record AdminPluginOverviewDto(
    bool PluginLoadingEnabled,
    IReadOnlyList<AdminPluginDto> Plugins,
    IReadOnlyList<AdminModelProviderDto> ModelProviders,
    IReadOnlyList<string> ToolPlugins,
    IReadOnlyList<string> McpTransports,
    IReadOnlyList<string> SkillSources);

/// <summary>从 Git 仓库导入技能：url 必填，path 可选（仓库内技能子目录）。</summary>
public sealed record SkillGitImportRequest(string? Url, string? Path);

public sealed record AdminMutationResult(
    bool Ok,
    bool Saved,
    bool Applied,
    string? Message,
    object? Entity,
    bool Queued = false);

/// <summary>重新种子请求：confirm 必须为 true；force 还需要 confirmText=RESEED。</summary>
public sealed record SeedRunRequest(string? Mode, bool? Confirm, string? ConfirmText, string? Profile);

public sealed record AdminReloadRequest(bool? Seeds, bool? ValidateOnly, bool? Force = null);
