export interface AgentProfile {
  id: string
  name: string
  description?: string | null
  model: string
  mode: string
  isDefault: boolean
}

export interface ToolInfo {
  name: string
  description: string
  category: string
  requiresApproval: boolean
  parameters?: unknown
  /** 系统工具（如技能工具）：由运行时自动注入，不受普通工具开关影响。 */
  isSystem?: boolean
}

export interface SkillInfo {
  name: string
  description: string
  directory: string
  resources: string[]
  scripts: string[]
  sourceType: string
  /** builtin | imported | external | inline | mcp | class */
  origin?: string
}

export interface BackgroundTask {
  id: string
  title: string
  prompt: string
  agentId?: string | null
  ownerSessionId?: string | null
  status: 'queued' | 'running' | 'completed' | 'failed' | 'cancelled' | 'timedOut' | string
  createdAt: string
  startedAt?: string | null
  completedAt?: string | null
  childSessionId?: string | null
  result?: string | null
  error?: string | null
  depth: number
  durationMs: number
}

export interface McpToolInfo {
  name: string
  description: string
  category: string
  requiresApproval: boolean
}

export interface McpServerInfo {
  name: string
  serverName?: string | null
  version?: string | null
  protocol?: string | null
  tools: McpToolInfo[]
  resources: { uri: string; name?: string | null; description?: string | null }[]
  prompts: { name: string; description?: string | null }[]
}

export interface MultimodalInfo {
  enabled: boolean
  maxImagesPerMessage: number
  maxImageBytes: number
  maxTotalImageBytes: number
  allowedMimeTypes: string[]
  allowRemoteUrls: boolean
  visionSupported: boolean
}

export interface ChatImage {
  url: string
  name?: string | null
  mediaType?: string | null
  sizeBytes?: number | null
}

export interface Meta {
  title: string
  provider: string
  model: string
  isMock: boolean
  workspace: string
  approvalMode: string
  approvalModes: string[]
  approvalTimeoutSeconds: number
  sessionsEnabled: boolean
  tools: ToolInfo[]
  skills: SkillInfo[]
  mcp: McpServerInfo[]
  agentId: string
  agentName: string
  agents: AgentProfile[]
  approvalRules: { tool?: string | null; category?: string | null; decision: string }[]
  messageInjectionEnabled: boolean
  showReasoning: boolean
  multimodal?: MultimodalInfo | null
  chatUi?: ChatUiInfo | null
  /** 已注入的项目规则文件（只含来源与长度） */
  projectRules?: { path: string; scope: string; chars: number }[] | null
  /** 仓库地图摘要（文件/目录/语言与生成时间） */
  repoMap?: {
    files: number
    directories: number
    truncated: boolean
    chars: number
    builtAt: string
    languages: string[]
    topDirectories: string[]
  } | null
  /** hooks 开关状态（不包含命令正文） */
  hooks?: { enabled: boolean; count: number; events: string[] } | null
  /** 反问 / 澄清开关 */
  elicitation?: { enabled: boolean; preflight: boolean; tool: boolean; timeoutSeconds: number } | null
}

/** 自定义斜杠命令（后端只做提示词展开，不执行外部命令）。 */
export interface SlashCommand {
  name: string
  description: string
  template: string
  allowArguments: boolean
}

/** 对话页展示开关（后端 web.chat 配置下发）。 */
export interface ChatUiInfo {
  showTokenUsage: boolean
  showRunStats: boolean
  collapseToolDetails: boolean
  /** 审批键盘快捷键开关（数字键高亮、Enter 二次确认、Esc 取消） */
  approvalKeyboardShortcuts?: boolean
  /** SSE 空闲超时（秒） */
  streamIdleTimeoutSeconds?: number
}

/** 单轮运行统计（流式实时 / 历史恢复）。 */
export interface RunStats {
  iterations: number
  toolCalls: number
  durationMs: number
  inputTokens: number
  outputTokens: number
  status: 'ok' | 'error' | 'cancelled' | string
  error?: string | null
  at?: string | null
  /** 运行结束时的会话上下文估算 token */
  contextTokens?: number
  /** 压缩预算（0 表示未配置） */
  contextBudget?: number
  /** 服务端终态原因：completed / user_cancel / disconnect / timeout 等 */
  terminationReason?: string | null
}

export interface SessionSummary {
  sessionId: string
  title: string
  messageCount: number
  tokenEstimate: number
  updatedAt: string
}

export interface TimelineItem {
  id: string
  type: 'user' | 'assistant' | 'tool' | 'system' | 'run'
  text?: string
  /** 模型思考过程（与正文分开渲染） */
  reasoning?: string
  /** 思考区是否折叠（历史恢复默认折叠，实时流式默认展开） */
  reasoningCollapsed?: boolean
  images?: ChatImage[]
  callId?: string
  name?: string
  category?: string
  arguments?: string
  result?: string
  isError?: boolean
  /** 结果是否被截断（结构化预览或 spill） */
  truncated?: boolean
  /** 截断前字符数 */
  resultChars?: number
  /** 截断后模型可见字符数 */
  keptChars?: number
  /** 截断原因：spill / result_limit / tool_capture / compaction */
  truncationReason?: string
  /** 落盘标识；存在时可用 read_tool_result 读取完整内容 */
  spillId?: string
  durationMs?: number
  status?: 'running' | 'done' | 'error' | 'cancelled' | 'denied'
  /** 是否因审批被拒绝而跳过执行 */
  denied?: boolean
  /** type=run 时的单轮运行统计 */
  run?: RunStats
  noteKind?: 'info' | 'warning' | 'error' | 'success'
  /** 用户消息在会话历史中的下标；仅历史回放时有值，用于「从此处重试」 */
  index?: number
}

/** 时间线分组：连续的工具调用合并为一组，其余按条渲染。 */
export interface TimelineGroup {
  id: string
  kind: 'single' | 'tools'
  item?: TimelineItem
  items?: TimelineItem[]
}

export interface SessionDetail {
  sessionId: string
  title: string
  createdAt: string
  updatedAt: string
  messageCount: number
  tokenEstimate: number
  /** 回退操作的文件级结果（仅回退接口返回）。 */
  rollback?: {
    restored: number
    skipped: number
    items: { path: string; restored: boolean; reason?: string | null }[]
  } | null
  items: {
    type: string
    text?: string | null
    reasoning?: string | null
    images?: ChatImage[] | null
    callId?: string | null
    name?: string | null
    category?: string | null
    arguments?: string | null
    result?: string | null
    isError?: boolean | null
    durationMs?: number | null
    status?: string | null
    denied?: boolean | null
    run?: RunStats | null
    /** 用户消息在会话历史中的下标（历史回放时下发，用于消息级重放） */
    index?: number | null
  }[]
  /** 刷新/重开后仍在等待回答的问题 */
  pendingElicitation?: {
    id: string
    title?: string | null
    question: string
    options?: ElicitationOption[]
    allowFreeText?: boolean
    timeoutSeconds: number
    source: string
    reason?: string | null
    createdAt: string
    /** 结构化问题列表（新契约）；旧数据没有该字段，前端会按旧字段合成一题。 */
    questions?: ElicitationQuestion[]
    callId?: string | null
    multiple?: boolean
    required?: boolean
    minSelections?: number
    maxSelections?: number | null
    minLength?: number | null
    maxLength?: number | null
    defaultValue?: string | null
    placeholder?: string | null
    /** 是否提供「其他」选项；选中后必须就地填写内容 */
    allowOther?: boolean
    /** 「其他」的展示名，缺省为「其他」 */
    otherLabel?: string | null
  } | null
  /** 可切换的历史分支（编辑重发/切换后产生） */
  branches?: SessionBranch[] | null
}

/** 会话分支：编辑重发或切换分支时保存的历史快照。 */
export interface SessionBranch {
  id: string
  label: string
  anchor: number
  messageCount: number
  createdAt: string
}

export interface ApprovalRequest {
  callId: string
  name: string
  category: string
  argumentsJson: string
  timeoutSeconds: number
  receivedAt: number
}

/** 反问 / 澄清：候选选项。 */
export interface ElicitationOption {
  value: string
  label?: string | null
  description?: string | null
}

/** 题型：单选 / 多选 / 文本 / 确认。 */
export type ElicitationType = 'single' | 'multi' | 'text' | 'confirm'

/** 一道结构化问题；字段与后端 ElicitationQuestion 一一对应。 */
export interface ElicitationQuestion {
  id: string
  question: string
  type: ElicitationType
  options: ElicitationOption[]
  required: boolean
  defaultValue?: string | null
  placeholder?: string | null
  minSelections: number
  maxSelections?: number | null
  minLength?: number | null
  maxLength?: number | null
  allowOther: boolean
  otherLabel?: string | null
  allowFreeText: boolean
}

/** 后端挂起的问题卡片（可包含 1-5 道题）。 */
export interface ElicitationPrompt {
  id: string
  title?: string | null
  source: string
  questions: ElicitationQuestion[]
  timeoutSeconds: number
  reason?: string | null
  callId?: string | null
  /** 服务端创建时间（毫秒）；刷新后据此还原真实剩余时间。 */
  receivedAt: number
}

/** 单题回答：按 questionId 对齐。 */
export interface UserInputAnswer {
  questionId: string
  answer?: string
  selected?: string[]
  otherSelected?: boolean
  otherText?: string
}

export interface AdminAgent {
  id: string
  name: string
  description?: string | null
  model: string
  instructions?: string | null
  mode: string
  maxIterations: number
  maxToolCalls: number
  maxToolResultChars: number
  toolTimeoutSeconds: number
  temperature?: number | null
  maxOutputTokens?: number | null
  compactionTokenBudget: number
  enableAgentMode: boolean
  enableTodo: boolean
  enableMemory: boolean
  enableSkills: boolean
  enableCompaction: boolean
  tools: { include: string[]; exclude: string[]; excludeCategories: string[] }
  skills: {
    include: string[]
    exclude: string[]
    additionalPaths: string[]
    enableScripts?: boolean | null
    mcpSources?: string[] | null
    /** inherit | all | selected | off；为空表示仍在使用旧 include/exclude 规则。 */
    mode?: string | null
    /** selected 模式下启用的技能名（显式清单）。 */
    names?: string[] | null
  }
  mcpServers: string[]
  enabled: boolean
  isDefault: boolean
  updatedAt: string
  /** 乐观并发版本号（保存时回传，冲突返回 409）。 */
  version?: number
}

export interface AdminTool {
  name: string
  kind: string
  category: string
  enabled: boolean
  description?: string | null
  settings: Record<string, unknown>
  builtInModule: boolean
  updatedAt: string
  /** 乐观并发版本号（保存时回传，冲突返回 409）。 */
  version?: number
}

export interface AdminMcp {
  name: string
  transport: string
  command?: string | null
  args: string[]
  env: Record<string, string>
  cwd?: string | null
  url?: string | null
  headers: Record<string, string>
  enabled: boolean
  requireApproval: boolean
  required: boolean
  timeoutSeconds: number
  reconnectEnabled?: boolean
  maxReconnectAttempts?: number
  reconnectBaseDelayMs?: number
  reconnectMaxDelayMs?: number
  maxOutputChars?: number
  toolAllow: string[]
  toolDeny: string[]
  exposeResourcesAsTools: boolean
  exposePromptsAsTools: boolean
  updatedAt: string
  isSystem?: boolean
  /** 乐观并发版本号（保存时回传，冲突返回 409）。 */
  version?: number
  source?: string
  /** 说明/禁用原因（npx 种子标记依赖与密钥要求） */
  description?: string | null
  /** connected | connecting | disconnected | error | stopped | needs_config */
  status?: string
  toolCount?: number
  /** 最近一次发现的可调用工具（连接/测试成功后缓存） */
  tools?: AdminMcpTool[]
  /** 缺少的环境变量名（配置里引用了但宿主未提供） */
  missingEnv?: string[]
  /** 工具清单的发现时间 */
  toolsFetchedAt?: string | null
  lastError?: string | null
  lastConnectedAt?: string | null
  reconnectAttempts?: number
}

/** MCP 服务器暴露给智能体的单个工具。 */
export interface AdminMcpTool {
  name: string
  exposedName: string
  description?: string | null
  /** 输入参数 schema（JSON 原文） */
  inputSchema?: string | null
}

export interface McpImportItem {
  name: string
  transport: string
  command?: string | null
  args: string[]
  env: Record<string, string>
  headers?: Record<string, string>
  cwd?: string | null
  url?: string | null
  timeoutSeconds: number
  enabled: boolean
  /** create | conflict | invalid */
  action: string
  errors: string[]
}

export interface McpImportPreview {
  ok: boolean
  total: number
  creatable: number
  conflicts: number
  invalid: number
  items: McpImportItem[]
  error?: string
}

export interface AdminSkill {
  name: string
  kind: string
  path?: string | null
  description?: string | null
  body?: string | null
  enabled: boolean
  resolvedSkills: string[]
  updatedAt: string
  isSystem?: boolean
  /** 乐观并发版本号（保存时回传，冲突返回 409）。 */
  version?: number
  /** 目录来源是否存在；null/不适用表示内联或 MCP 来源。 */
  pathExists?: boolean | null
  /** ok | missing | disabled | empty | invalid */
  status?: string
  issue?: string | null
}

/** 配置文件声明的只读接入来源（MCP / 类技能等）。 */
export interface SkillIntegrationSource {
  type: string
  target: string
  enabled: boolean
  skills: string[]
  /** ok | disabled | empty */
  status: string
  issue?: string | null
}

/** 全量已发现技能（不做档案过滤），用于按来源分组与冲突展示。 */
export interface SkillCatalogItem {
  name: string
  description: string
  /** builtin | imported | external | inline | mcp | class */
  origin: string
  sourceType: string
  path: string
  resources: string[]
  scripts: string[]
  /** 当前能看到该技能的智能体档案 ID。 */
  agents: string[]
  /** 按全局 include/exclude 与内置可见性规则，该技能是否默认对档案可见（用于初始化自定义绑定）。 */
  defaultVisible?: boolean
  /** frontmatter 中的 version / metadata.version；没有则为 null。 */
  version?: string | null
  /** SKILL.md 的磁盘更新时间；内联技能为 null。 */
  updatedAt?: string | null
}

/** 同名技能冲突：kept* 为实际生效版本，ignored* 为被覆盖版本。 */
export interface SkillConflict {
  name: string
  keptOrigin: string
  keptPath: string
  ignoredOrigin: string
  ignoredPath: string
}

/** 智能体的技能绑定（技能页“智能体绑定”视图）。 */
/** 导入前只读预览：单个技能。 */
export interface SkillPreviewItem {
  name: string
  description: string
  version?: string | null
  directory: string
  fileCount: number
  totalBytes: number
  scripts: string[]
  resources: string[]
  warnings: string[]
  conflict: boolean
}

/** 导入前只读预览结果；不落库。 */
export interface SkillPreviewResult {
  ok: boolean
  kind: string
  importRoot?: string | null
  skills: SkillPreviewItem[]
  conflicts: string[]
  errors: string[]
  totalFiles: number
  totalBytes: number
}

export interface AgentSkillBinding {
  agentId: string
  agentName: string
  agentEnabled: boolean
  enableSkills: boolean
  /** inherit | all | selected | off */
  mode: string
  names: string[]
  enableScripts?: boolean | null
  effectiveSkills: string[]
  /** 仍在用旧 include/exclude 规则，保存后才会转换为显式清单。 */
  legacy: boolean
}

/** 旧绑定迁移结果：有变更时页面需显式提示。 */
export interface SkillBindingMigration {
  applied: boolean
  converted: number
  warnings: string[]
}

export interface AdminModelProvider {
  name: string
  description: string
  requiresApiKey: boolean
  isOffline: boolean
  aliases: string[]
}

export interface AdminModel {
  name: string
  provider: string
  model: string
  baseUrl?: string | null
  apiVersion?: string | null
  timeoutSeconds: number
  maxRetries: number
  apiKeyEnv?: string | null
  extraHeaders: Record<string, string>
  description?: string | null
  enabled: boolean
  isDefault: boolean
  hasCredentials: boolean
  keySource?: string | null
  /** 是否在档案内保存了 API Key（仅密文；接口不回显明文）。 */
  hasApiKey?: boolean
  /** 已保存密钥的掩码展示，例如 sk-******abcd。 */
  apiKeyMasked?: string | null
  /** 是否支持图片输入；null 表示按厂商默认（mock 为 true，其它为 false）。 */
  supportsVision?: boolean | null
  updatedAt: string
  /** 乐观并发版本号（保存时回传，冲突返回 409）。 */
  version?: number
}

/** 模型连通性测试结果（/api/admin/models/test 与 /api/admin/models/{name}/test）。 */
export interface ModelTestResult {
  ok: boolean
  offline?: boolean
  provider?: string
  model?: string
  keySource?: string | null
  latencyMs?: number
  message?: string
  sample?: string
  error?: string
}

/** MCP 测试连接结果（POST /api/admin/mcp-servers/{name}/debug）。 */
export interface McpTestResult {
  ok: boolean
  server?: string
  transport?: string
  durationMs?: number
  toolCount?: number
  /** 工具清单：name/exposedName/description/inputSchema */
  tools?: AdminMcpTool[]
  /** 缺少的环境变量（缺配置时返回） */
  missingEnv?: string[]
  configured?: boolean
  serverName?: string | null
  serverVersion?: string | null
  protocolVersion?: string | null
  error?: string
}

/** 单个技能详情（/api/skills/{name}）。 */
export interface SkillDetail {
  name: string
  description: string
  directory: string
  body: string
  resources: string[]
  scripts: string[]
  sourceType: string
}

export interface SkillTreeNode {
  name: string
  path: string
  type: 'directory' | 'file'
  size: number
  truncated?: boolean
  children: SkillTreeNode[]
}

export interface SkillFileContent {
  path: string
  content: string
  size: number
  truncated: boolean
  isBinary: boolean
  language: string
}

export interface AdminPlugins {
  pluginLoadingEnabled: boolean
  plugins: { name: string; description: string; version?: string | null; assembly: string; type: string; error?: string | null }[]
  modelProviders: AdminModelProvider[]
  toolPlugins: string[]
  mcpTransports: string[]
  skillSources: string[]
}

export interface AdminDatabase {
  enabled: boolean
  provider: string
  connection: string
  isSqlite: boolean
  path?: string | null
  schemaVersion: number
  tables: { table: string; entity: string; count: number }[]
}

export interface SandboxConfigView {
  implementation: string
  customProvider: string
  workspaceRoot: string
  effectiveRoot: string
  environmentWhitelist: string[]
  maxStdoutChars: number
  maxStderrChars: number
  defaultTimeoutSeconds: number
  maxTimeoutSeconds: number
  availableImplementations: string[]
  dangerous: boolean
}

export interface AdminSandbox {
  enabled: boolean
  source: 'database' | 'appsettings'
  config: SandboxConfigView
  implementations: string[]
  defaults: Record<string, unknown>
}

export interface MutationResult {
  ok: boolean
  saved: boolean
  applied: boolean
  queued?: boolean
  message?: string | null
  entity?: unknown
}

export interface MyApprovalRule {
  tool?: string | null
  category?: string | null
  decision: string
  scope: string
  scopeId?: string | null
  expiresAt?: string | null
  createdBy?: string | null
  id: number
}

export interface AuthUser {
  id: string
  username: string
  displayName: string
  enabled: boolean
  mustChangePassword: boolean
  roleIds: string[]
  roles: string[]
  permissions: string[]
  menus: string[]
  menuTree: MenuNode[]
  lastLoginAt?: string | null
  dataScope?: 'all' | 'self'
  lockedOut?: boolean
  lockoutUntil?: string | null
  failedCount?: number
}

/** 后端下发的菜单节点：目录 / 页面 / 按钮三级。页面节点带 route/component，用于生成前端路由。 */
export interface MenuNode {
  code: string
  name: string
  type: 'directory' | 'page' | 'button'
  route?: string | null
  component?: string | null
  icon?: string | null
  sort: number
  parentCode?: string | null
  description: string
  children: MenuNode[]
  visible?: boolean
  enabled?: boolean
  isSystem?: boolean
}

export interface AuthSession {
  token: string
  refreshToken?: string
  expiresAt: string
  user: AuthUser
  permissions: string[]
  menus: string[]
  menuTree: MenuNode[]
  dataScope?: 'all' | 'self'
  mustChangePassword: boolean
}

export interface AuthMe {
  user: AuthUser
  permissions: string[]
  menus: string[]
  menuTree: MenuNode[]
  dataScope?: 'all' | 'self'
  sessionId?: string | null
  expiresAt?: string | null
  automation: boolean
}

export interface AdminUser extends AuthUser {}

export interface AdminRole {
  id: string
  name: string
  displayName: string
  description?: string | null
  isBuiltin: boolean
  enabled: boolean
  userCount: number
  menuCodes: string[]
  permissions: string[]
  dataScope?: 'all' | 'self'
  parentRoleIds?: string[]
  inheritedCodes?: string[]
}

export interface AuthLoginSession {
  id: string
  ip: string
  userAgent: string
  createdAt: string
  lastSeenAt: string
  expiresAt: string
  current: boolean
}

export interface AuthAuditEntry {
  id: number
  at: string
  category: string
  action: string
  success: boolean
  userId?: string | null
  username?: string | null
  actorId?: string | null
  actorName?: string | null
  targetType?: string | null
  targetId?: string | null
  detail?: string | null
  reason?: string | null
  ip?: string | null
  userAgent?: string | null
  traceId?: string | null
}

export interface LogPage<T> {
  items: T[]
  total: number
  page: number
  pageSize: number
  totalPages: number
}

export interface ErrorLogEntry {
  id: number
  at: string
  level: string
  traceId?: string | null
  exceptionType: string
  message: string
  stackTrace?: string | null
  method: string
  path: string
  queryString?: string | null
  parameters?: string | null
  statusCode: number
  durationMs: number
  userId?: string | null
  username?: string | null
  ip?: string | null
  userAgent?: string | null
}

export interface OperationLogEntry {
  id: number
  at: string
  level: string
  traceId?: string | null
  module: string
  action: string
  target?: string | null
  method: string
  path: string
  queryString?: string | null
  parameters?: string | null
  statusCode: number
  success: boolean
  durationMs: number
  userId?: string | null
  username?: string | null
  ip?: string | null
  userAgent?: string | null
  errorMessage?: string | null
}

export interface LogRuntimeStats {
  enabled: boolean
  minimumLevel: string
  queueCapacity: number
  batchSize: number
  retentionDays: number
  accepted: number
  written: number
  dropped: number
  failed: number
  queued: number
}

export interface LogStoreStats {
  errorCount: number
  operationCount: number
  loginCount: number
  errorOldest?: string | null
  operationOldest?: string | null
  loginOldest?: string | null
}

export interface LogCenterStats {
  enabled: boolean
  runtime: LogRuntimeStats
  store?: LogStoreStats | null
  config: {
    minimumLevel: string
    operationEnabled: boolean
    errorEnabled: boolean
    retentionDays: number
    queueCapacity: number
    batchSize: number
    exportMaxRows: number
    captureRequestBody: boolean
  }
}

export interface PermissionDef {
  code: string
  name: string
  type: 'directory' | 'page' | 'button'
  parentCode?: string | null
  route?: string | null
  component?: string | null
  icon?: string | null
  sort: number
  description: string
  visible: boolean
  enabled: boolean
  isSystem: boolean
  updatedAt?: string
}

export interface MenuCatalogResponse {
  tree: MenuNode[]
  flat: PermissionDef[]
  counts: { directory: number; page: number; button: number }
  total?: number
  page?: number
  pageSize?: number
  totalPages?: number
}

/** 站内通知（公告 / 告警）；正文按纯文本渲染。 */
export interface NotificationItem {
  id: number
  type: 'announcement' | 'alert'
  level: 'info' | 'warning' | 'error'
  title: string
  body: string
  source: string
  link?: string | null
  targetScope: 'all' | 'role' | 'user'
  targetValue?: string | null
  status: 'draft' | 'published'
  publishAt: string
  expiresAt?: string | null
  enabled: boolean
  dedupKey?: string | null
  createdBy?: string | null
  createdByName?: string | null
  createdAt: string
  updatedAt: string
  occurrences: number
  lastOccurredAt?: string | null
  read: boolean
}

export interface NotificationPage {
  items: NotificationItem[]
  page: number
  pageSize: number
  total: number
  unread?: number
}

/** 公告管理写入体；时间使用 ISO 8601，空值表示立即发布/永不过期。 */
export interface AnnouncementInput {
  title: string
  body: string
  level: 'info' | 'warning' | 'error'
  link?: string | null
  targetScope: 'all' | 'role' | 'user'
  targetValue?: string | null
  status: 'draft' | 'published'
  publishAt?: string | null
  expiresAt?: string | null
  enabled?: boolean
}

export interface RolePreview {
  id: string
  name: string
  displayName: string
  enabled: boolean
  codes: string[]
  pageCount: number
  buttonCount: number
  tree: MenuNode[]
  directCodes?: string[]
  parentRoleIds?: string[]
  dataScope?: 'all' | 'self'
}

/** 字典项（运行期查询接口）。 */
export interface DictItemView {
  id?: number
  typeCode: string
  value: string
  label: string
  parentValue?: string | null
  level: number
  path?: string | null
  sort: number
  tagColor?: string | null
  enabled?: boolean
  isSystem?: boolean
  remark?: string | null
  updatedAt?: string
}

/** 树形字典节点（/api/dicts/{code} 返回）。 */
export interface DictTreeNode {
  value: string
  label: string
  tagColor?: string | null
  sort: number
  children: DictTreeNode[]
}

export interface DictTypeView {
  code: string
  name: string
  description?: string | null
  isTree: boolean
  sort: number
  enabled?: boolean
  items: DictItemView[]
}

export interface DictBundle {
  version: number
  types: DictTypeView[]
}

/** 管理端字典类型（含启用状态与项数量）。 */
export interface AdminDictType {
  code: string
  name: string
  description?: string | null
  isTree: boolean
  sort: number
  enabled: boolean
  isSystem: boolean
  itemCount: number
  updatedAt?: string
}

export interface AdminDictTypePage {
  enabled: boolean
  types: AdminDictType[]
  total: number
  page: number
  pageSize: number
  cache?: { version: number; loadedAt?: string | null; types: number; items: number }
}

export interface AdminDictItemPage {
  enabled: boolean
  items: DictItemView[]
  total: number
  page: number
  pageSize: number
}

/** 前端可读的系统参数。 */
export interface PublicParameter {
  key: string
  group: string
  name: string
  value?: string | null
  valueType: 'string' | 'number' | 'bool' | 'json' | 'secret' | string
  description?: string | null
}

/** 管理端系统参数（secret 的 value 为掩码）。 */
export interface AdminParameter {
  key: string
  group: string
  name: string
  value?: string | null
  valueType: string
  description?: string | null
  isSystem: boolean
  isPublic: boolean
  isEditable: boolean
  isSecret: boolean
  hasValue: boolean
  encrypted: boolean
  updatedAt: string
  updatedBy?: string | null
}

export interface AdminParameterPage {
  enabled: boolean
  items: AdminParameter[]
  total: number
  page: number
  pageSize: number
  groups: string[]
  valueTypes: string[]
  cache?: { version: number; loadedAt?: string | null; count: number }
}

/** 多智能体团队（与后端 TeamDto 对齐）。 */
export interface TeamMemberDto {
  memberId: string
  agentId: string
  teamId?: string | null
  name: string
  role: 'lead' | 'worker' | 'supervisor' | 'reviewer'
  sortOrder: number
  weight: number
  enabled: boolean
  toolAllow?: string[] | null
  skillAllow?: string[] | null
  mcpAllow?: string[] | null
  instructions?: string | null
}

export interface TeamRunSummary {
  id: string
  teamId: string
  teamName: string
  strategy: string
  failurePolicy: string
  status: string
  goal: string
  error?: string | null
  summary?: string | null
  ownerUserId?: string | null
  createdBy?: string | null
  parentRunId?: string | null
  depth?: number
  resumeFromCheckpoint?: boolean
  agentCount: number
  completedCount: number
  failedCount: number
  handoffCount: number
  inputTokens: number
  outputTokens: number
  durationMs: number
  createdAt: string
  startedAt?: string | null
  completedAt?: string | null
}

export interface TeamDto {
  id: string
  name: string
  description?: string | null
  strategy: 'sequential' | 'parallel' | 'supervisor' | string
  failurePolicy: 'fail_fast' | 'continue' | string
  maxMembers: number
  maxConcurrency: number
  maxDepth: number
  maxTokens: number
  maxWallClockSeconds: number
  maxHandoffs: number
  maxRounds: number
  maxRetries: number
  supervisorMemberId?: string | null
  enabled: boolean
  isSystem: boolean
  version: number
  createdBy?: string | null
  createdAt: string
  updatedAt: string
  memberCount: number
  members: TeamMemberDto[]
  lastRun?: TeamRunSummary | null
}

export interface TeamAgentRunDto {
  id: string
  memberId: string
  agentId: string
  role: string
  status: string
  taskBrief?: string | null
  outputText?: string | null
  error?: string | null
  childSessionId?: string | null
  parentAgentRunId?: string | null
  handoffFromMemberId?: string | null
  attempt: number
  sortOrder: number
  inputTokens: number
  outputTokens: number
  durationMs: number
  createdAt: string
  startedAt?: string | null
  completedAt?: string | null
}

export interface TeamHandoffDto {
  id: string
  fromMemberId: string
  toMemberId: string
  reason?: string | null
  brief?: string | null
  payloadJson?: string | null
  status: string
  createdAt: string
}

export interface TeamArtifactDto {
  id: string
  agentRunId?: string | null
  memberId?: string | null
  name: string
  kind: string
  content: string
  sizeChars: number
  createdAt: string
}

export interface TeamRunDetail {
  run: TeamRunSummary
  budget?: { maxMembers: number; maxConcurrency: number; maxDepth: number; maxTokens: number; maxWallClockSeconds: number; maxHandoffs: number; maxRounds?: number; maxRetries: number } | null
  usage: { agentRuns: number; handoffs: number; inputTokens: number; outputTokens: number; wallClockMs: number; totalTokens: number }
  agents: TeamAgentRunDto[]
  handoffs: TeamHandoffDto[]
  artifacts: TeamArtifactDto[]
  result?: any
  hasCheckpoint?: boolean
}
