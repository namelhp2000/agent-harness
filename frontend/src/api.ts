import type {
  AdminAgent, AdminDatabase, AdminMcp, AdminModel, AdminModelProvider, AdminPlugins, AdminRole, AdminSkill, AdminTool,
  AdminUser, AgentProfile, AgentSkillBinding, AuthAuditEntry, AuthLoginSession, AuthMe, AuthSession, BackgroundTask,
  AdminSandbox,
  MenuCatalogResponse,
  MenuNode, Meta, MutationResult, MyApprovalRule, McpTestResult, McpImportPreview, ModelTestResult, NotificationItem, NotificationPage, AnnouncementInput, PermissionDef, RolePreview,
  SessionDetail, SessionSummary, SessionBranch, SkillBindingMigration,
  SkillCatalogItem, SlashCommand,
  SkillConflict, SkillDetail, SkillFileContent, SkillIntegrationSource, SkillPreviewResult, SkillTreeNode,
  LogPage, ErrorLogEntry, OperationLogEntry, LogCenterStats,
  AdminDictItemPage, AdminDictTypePage, AdminParameter, AdminParameterPage, DictBundle, DictTreeNode, DictTypeView,
  UserInputAnswer,
  TeamDto, TeamRunDetail, TeamRunSummary,
} from './types'
import { clearToken, getRefreshToken, getToken, setRefreshToken, setToken } from './token'

export class ApiError extends Error {
  status: number
  fields?: string[]
  code?: string

  constructor(message: string, status: number, fields?: string[], code?: string) {
    super(message)
    this.status = status
    this.fields = fields
    this.code = code
  }
}

// 访问令牌过期时只允许一个刷新请求在飞，其余请求等待同一个 Promise 后重试。
let refreshing: Promise<boolean> | null = null

/** 用刷新令牌换新的访问令牌；并发调用共享同一个 Promise。SSE 请求也复用此函数。 */
export async function refreshAccessToken(): Promise<boolean> {
  if (refreshing) return refreshing
  const refreshToken = getRefreshToken()
  if (!refreshToken) return false

  refreshing = (async () => {
    try {
      const response = await fetch('/api/auth/refresh', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ refreshToken }),
      })
      if (!response.ok) return false
      const data = await response.json()
      if (!data?.token) return false
      setToken(data.token)
      if (data.refreshToken) setRefreshToken(data.refreshToken)
      window.dispatchEvent(new CustomEvent('harness:token', { detail: data }))
      return true
    } catch {
      return false
    } finally {
      refreshing = null
    }
  })()

  return refreshing
}

async function request<T>(path: string, init?: RequestInit, allowRefresh = true): Promise<T> {
  const token = getToken()
  const response = await fetch(path, {
    ...init,
    headers: {
      ...(typeof init?.body === 'string' ? { 'Content-Type': 'application/json' } : {}),
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers || {}),
    },
  })

  if (!response.ok) {
    let message = `请求失败（HTTP ${response.status}）`
    let fields: string[] | undefined
    let code: string | undefined
    try {
      const data = await response.json()
      message = data.error || data.message || message
      fields = data.fields
      code = data.code
    } catch {
      // 非 JSON 错误体保持默认消息。
    }

    const refreshable = response.status === 401 &&
      allowRefresh &&
      !path.startsWith('/api/auth/login') &&
      !path.startsWith('/api/auth/refresh')
    if (refreshable && (await refreshAccessToken())) {
      // 刷新成功：用新令牌重放一次原请求；再次失败则按未授权处理。
      return request<T>(path, init, false)
    }

    if (response.status === 401 && !path.startsWith('/api/auth/login') && !path.startsWith('/api/auth/refresh')) {
      clearToken()
      window.dispatchEvent(new CustomEvent('harness:unauthorized'))
    }
    throw new ApiError(message, response.status, fields, code)
  }

  if (response.status === 204) return undefined as T
  const text = await response.text()
  return (text ? JSON.parse(text) : undefined) as T
}

const json = (body: unknown): RequestInit => ({ method: 'POST', body: JSON.stringify(body) })
const put = (body: unknown): RequestInit => ({ method: 'PUT', body: JSON.stringify(body) })

/** 下载类接口：带令牌请求二进制并解析 Content-Disposition 文件名，401 时复用刷新逻辑。 */
async function download(
  path: string,
  fallbackName: string,
  allowRefresh = true,
): Promise<{ blob: Blob; filename: string }> {
  const token = getToken()
  const response = await fetch(path, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })

  if (!response.ok) {
    let message = `请求失败（HTTP ${response.status}）`
    try {
      const data = await response.json()
      message = data.error || data.message || message
    } catch {
      // 非 JSON 错误体保持默认消息。
    }

    if (response.status === 401 && allowRefresh && (await refreshAccessToken())) {
      return download(path, fallbackName, false)
    }

    throw new ApiError(message, response.status)
  }

  const disposition = response.headers.get('Content-Disposition') || ''
  const match = /filename\*=UTF-8''([^;]+)|filename="?([^";]+)"?/i.exec(disposition)
  const resolved = match ? decodeURIComponent(match[1] || match[2] || '') : ''
  return { blob: await response.blob(), filename: resolved || fallbackName }
}

export interface LogQueryParams {
  from?: string
  to?: string
  level?: string
  userId?: string
  module?: string
  action?: string
  result?: string
  traceId?: string
  keyword?: string
  page?: number
  pageSize?: number
}

function logQuery(params?: LogQueryParams & { kind?: string }): string {
  if (!params) return ''
  const query = new URLSearchParams()
  Object.entries(params).forEach(([key, value]) => {
    if (value !== undefined && value !== null && `${value}` !== '') query.set(key, String(value))
  })
  return query.toString() ? `?${query.toString()}` : ''
}

/** 导出走二进制下载：沿用令牌与刷新逻辑，避免把 CSV 拼进 JSON 响应。 */
async function requestBlob(path: string, allowRefresh = true): Promise<Blob> {
  const token = getToken()
  const response = await fetch(path, {
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  })
  if (response.status === 401 && allowRefresh && (await refreshAccessToken())) {
    return requestBlob(path, false)
  }
  if (!response.ok) {
    throw new ApiError(`导出失败（HTTP ${response.status}）`, response.status)
  }
  return response.blob()
}

export interface MultiInstanceSnapshot {
  enabled: boolean
  provider?: string
  sqlite?: boolean
  instance?: { id: string; processId: number; startedAt?: string; configVersion: number }
  instances?: Array<{
    id: string
    processId: number
    machine?: string
    status: string
    lastSeenAt: string
    alive: boolean
  }>
  backgroundTasks?: { byStatus: Record<string, number>; expiredLeases: number; attempts: number }
  integrity?: {
    duplicateSessionSeq: number
    duplicateNotificationDedup: number
    idempotencyKeys: number
    configVersion: number
  }
  counters?: Record<string, number>
}

export interface ListQuery {
  page?: number
  pageSize?: number
  keyword?: string
}

function listQuery(params?: ListQuery): string {
  if (!params) return ''
  const query = new URLSearchParams()
  if (params.page) query.set('page', String(params.page))
  if (params.pageSize) query.set('pageSize', String(params.pageSize))
  if (params.keyword?.trim()) query.set('keyword', params.keyword.trim())
  return query.toString() ? `?${query.toString()}` : ''
}

export const api = {
  login: (username: string, password: string) =>
    request<AuthSession>('/api/auth/login', json({ username, password })),
  refresh: (refreshToken: string) =>
    request<AuthSession>('/api/auth/refresh', json({ refreshToken }), false),
  me: () => request<AuthMe>('/api/auth/me'),
  logout: () => request<{ ok: boolean }>('/api/auth/logout', { method: 'POST' }),
  authSessions: () => request<{ sessions: AuthLoginSession[] }>('/api/auth/sessions'),
  logoutAll: () => request<{ revoked: number }>('/api/auth/sessions', { method: 'DELETE' }),
  revokeAuthSession: (id: string) =>
    request<{ revoked: boolean }>(`/api/auth/sessions/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  changePassword: (currentPassword: string, newPassword: string) =>
    request<AuthSession>('/api/auth/change-password', json({ currentPassword, newPassword })),
  adminUsers: (params?: ListQuery) =>
    request<{ users: AdminUser[]; total?: number; page?: number; pageSize?: number }>(`/api/admin/users${listQuery(params)}`),
  createUser: (body: unknown) => request<{ user: AdminUser; temporaryPassword?: string }>('/api/admin/users', json(body)),
  updateUser: (id: string, body: unknown) =>
    request<{ user: AdminUser }>(`/api/admin/users/${encodeURIComponent(id)}`, put(body)),
  resetUserPassword: (id: string, newPassword?: string) =>
    request<{ user: AdminUser; temporaryPassword?: string }>(
      `/api/admin/users/${encodeURIComponent(id)}/reset-password`, json({ newPassword: newPassword || null })),
  toggleUser: (id: string, enabled: boolean) =>
    request<{ user: AdminUser }>(`/api/admin/users/${encodeURIComponent(id)}/toggle`, json({ enabled })),
  adminRoles: (params?: ListQuery) =>
    request<{ roles: AdminRole[]; builtin: string[]; total?: number; page?: number; pageSize?: number }>(
      `/api/admin/roles${listQuery(params)}`),
  adminPermissions: () => request<{ permissions: PermissionDef[] }>('/api/admin/permissions'),
  adminMenus: (params?: ListQuery) => request<MenuCatalogResponse>(`/api/admin/menus${listQuery(params)}`),
  createRole: (body: unknown) => request<{ id: string }>('/api/admin/roles', json(body)),
  updateRole: (id: string, body: unknown) => request<{ id: string }>(`/api/admin/roles/${encodeURIComponent(id)}`, put(body)),
  deleteRole: (id: string) => request<{ deleted: boolean }>(`/api/admin/roles/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  copyRole: (id: string, body: { name: string; displayName?: string }) =>
    request<{ id: string }>(`/api/admin/roles/${encodeURIComponent(id)}/copy`, json(body)),
  previewRole: (id: string) =>
    request<{ role: RolePreview }>(`/api/admin/roles/${encodeURIComponent(id)}/preview`),
  toggleRole: (id: string, enabled: boolean) =>
    request<{ enabled: boolean }>(`/api/admin/roles/${encodeURIComponent(id)}/toggle`, json({ enabled })),

  createMenu: (body: unknown) => request<{ menu: PermissionDef }>('/api/admin/menus', json(body)),
  updateMenu: (code: string, body: unknown) =>
    request<{ menu: PermissionDef }>(`/api/admin/menus/${encodeURIComponent(code)}`, put(body)),
  deleteMenu: (code: string) =>
    request<{ deleted: boolean }>(`/api/admin/menus/${encodeURIComponent(code)}`, { method: 'DELETE' }),

  userEffective: (id: string) =>
    request<{ user: AdminUser; permissions: string[]; menus: string[]; menuTree: MenuNode[] }>(
      `/api/admin/users/${encodeURIComponent(id)}/effective`),
  userGrants: (id: string) =>
    request<{ allow: string[]; deny: string[] }>(`/api/admin/users/${encodeURIComponent(id)}/grants`),
  updateUserGrants: (id: string, allow: string[], deny: string[]) =>
    request<{ allow: string[]; deny: string[] }>(
      `/api/admin/users/${encodeURIComponent(id)}/grants`, put({ allow, deny })),

  health: () => request<Record<string, unknown>>('/api/health'),

  notifications: (params?: { type?: string; unread?: boolean; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.type) query.set('type', params.type)
    if (params?.unread) query.set('unread', 'true')
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<NotificationPage>(`/api/notifications${suffix}`)
  },
  notificationUnread: () => request<{ unread: number }>('/api/notifications/unread-count'),
  markNotificationRead: (id: number) =>
    request<{ read: boolean }>(`/api/notifications/${id}/read`, { method: 'POST' }),
  markAllNotificationsRead: () =>
    request<{ marked: number }>('/api/notifications/read-all', { method: 'POST' }),
  adminNotifications: (params?: { status?: string; keyword?: string; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.status) query.set('status', params.status)
    if (params?.keyword) query.set('keyword', params.keyword)
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<NotificationPage>(`/api/admin/notifications${suffix}`)
  },
  createAnnouncement: (body: AnnouncementInput) =>
    request<{ notification: NotificationItem }>('/api/admin/notifications', json(body)),
  updateAnnouncement: (id: number, body: AnnouncementInput) =>
    request<{ notification: NotificationItem }>(`/api/admin/notifications/${id}`, put(body)),
  publishAnnouncement: (id: number) =>
    request<{ notification: NotificationItem }>(`/api/admin/notifications/${id}/publish`, { method: 'POST' }),
  unpublishAnnouncement: (id: number) =>
    request<{ notification: NotificationItem }>(`/api/admin/notifications/${id}/unpublish`, { method: 'POST' }),
  deleteAnnouncement: (id: number) =>
    request<{ deleted: boolean }>(`/api/admin/notifications/${id}`, { method: 'DELETE' }),

  agents: () => request<{ defaultAgent: string; agents: AgentProfile[] }>('/api/agents'),
  meta: (agent?: string) => request<Meta>(`/api/meta${agent ? `?agent=${encodeURIComponent(agent)}` : ''}`),
  config: (agent?: string) => request<Record<string, unknown>>(`/api/config${agent ? `?agent=${encodeURIComponent(agent)}` : ''}`),
  approvalMode: (mode: string) => request<{ mode: string }>('/api/approval-mode', json({ mode })),
  approvals: () => request<unknown[]>('/api/approvals'),
  commands: () => request<{ enabled: boolean; items: SlashCommand[] }>('/api/commands'),
  hooks: () => request<{ enabled: boolean; count: number; events: string[] }>('/api/hooks'),
  decideApproval: (callId: string, approved: boolean, scope: 'once' | 'always') =>
    request(`/api/approvals/${encodeURIComponent(callId)}`, json({ approved, scope })),

  sessions: () => request<SessionSummary[]>('/api/sessions'),
  createSession: () => request<SessionDetail>('/api/sessions', { method: 'POST' }),
  session: (id: string) => request<SessionDetail>(`/api/sessions/${encodeURIComponent(id)}`),
  renameSession: (id: string, title: string) =>
    request<SessionDetail>(`/api/sessions/${encodeURIComponent(id)}`, { method: 'PATCH', body: JSON.stringify({ title }) }),
  deleteSession: (id: string) => request<{ deleted: boolean }>(`/api/sessions/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  rollbackSession: (id: string, checkpointId?: string) =>
    request<SessionDetail>(`/api/sessions/${encodeURIComponent(id)}/rollback`, json({ checkpointId: checkpointId || null })),
  /** 消息级重放：把历史截断到指定用户消息之前（含该消息），随后由前端重发。 */
  rewindSession: (id: string, historyIndex: number) =>
    request<SessionDetail>(`/api/sessions/${encodeURIComponent(id)}/rewind`, json({ historyIndex })),
  /** 分支列表（编辑重发/切换后生成的历史快照）。 */
  sessionBranches: (id: string) =>
    request<{ branches: SessionBranch[] }>(`/api/sessions/${encodeURIComponent(id)}/branches`),
  /** 切换分支：先把当前历史存为分支，再恢复目标分支。 */
  switchBranch: (id: string, branchId: string) =>
    request<{ switchedTo?: string; session: SessionDetail }>(
      `/api/sessions/${encodeURIComponent(id)}/branches/${encodeURIComponent(branchId)}/switch`, { method: 'POST' }),
  sessionCheckpoints: (id: string) =>
    request<{ sessionId: string; checkpoints: { id: string; at: string; messageCount: number; reason: string }[] }>(
      `/api/sessions/${encodeURIComponent(id)}/checkpoints`),
  inject: (id: string, message: string) =>
    request<{ queued: boolean }>(`/api/sessions/${encodeURIComponent(id)}/inject`, json({ message })),
  cancelSession: (id: string) =>
    request<{ cancelled: boolean; sessionId: string }>(`/api/sessions/${encodeURIComponent(id)}/cancel`, { method: 'POST' }),
  answerElicitation: (
    sessionId: string,
    elicitationId: string,
    body: {
      answer?: string
      selected?: string[]
      dismissed?: boolean
      /** 是否选择了「其他」 */
      otherSelected?: boolean
      /** 「其他」里填写的内容 */
      otherText?: string
      /** 多题逐题答案（新契约）；单题时后端也接受上面的兼容字段。 */
      answers?: UserInputAnswer[]
    },
  ) => request<{ accepted: boolean; live: boolean; dismissed?: boolean; resume?: boolean; sessionId?: string }>(
    `/api/sessions/${encodeURIComponent(sessionId)}/elicitations/${encodeURIComponent(elicitationId)}`, json(body)),
  dismissElicitation: (sessionId: string, elicitationId: string) =>
    request<{ dismissed: boolean; live: boolean }>(
      `/api/sessions/${encodeURIComponent(sessionId)}/elicitations/${encodeURIComponent(elicitationId)}/dismiss`,
      { method: 'POST' }),

  backgroundTasks: (sessionId?: string) =>
    request<{ enabled: boolean; tasks: BackgroundTask[]; maxConcurrent?: number; timeoutSeconds?: number }>(
      `/api/background-tasks${sessionId ? `?session=${encodeURIComponent(sessionId)}` : ''}`),
  backgroundTask: (id: string) =>
    request<BackgroundTask>(`/api/background-tasks/${encodeURIComponent(id)}`),
  cancelBackgroundTask: (id: string) =>
    request<{ cancelled: boolean; task?: BackgroundTask | null }>(
      `/api/background-tasks/${encodeURIComponent(id)}/cancel`, { method: 'POST' }),
  configPending: () =>
    request<{
      pending: boolean
      reload?: { message: string; requestedAt: string; waitingRuns: number; configVersion: number } | null
    }>('/api/admin/config/pending'),
  myApprovalRules: () =>
    request<{ rules: MyApprovalRule[]; count: number }>('/api/approval-rules/mine'),
  revokeMyApprovalRule: (id: number) =>
    request<{ removed: boolean; id: number }>(
      `/api/approval-rules/mine/${id}`, { method: 'DELETE' }),
  retryBackgroundTask: (id: string) =>
    request<{ retried: boolean; task?: BackgroundTask | null; message?: string }>(
      `/api/background-tasks/${encodeURIComponent(id)}/retry`, { method: 'POST' }),

  adminAgents: () => request<{
    enabled: boolean
    defaultAgent: string
    agents: AdminAgent[]
    runtime?: { applied: boolean; at?: string; error?: string | null; agentCount?: number; toolCount?: number } | null
    runtimeAgents?: string[]
  }>('/api/admin/agents'),
  agentEffective: (id: string) => request<any>(`/api/admin/agents/${encodeURIComponent(id)}/effective`),
  createAgent: (body: unknown) => request<MutationResult>('/api/admin/agents', json(body)),
  updateAgent: (id: string, body: unknown) => request<MutationResult>(`/api/admin/agents/${encodeURIComponent(id)}`, put(body)),
  duplicateAgent: (id: string, body: unknown) =>
    request<MutationResult>(`/api/admin/agents/${encodeURIComponent(id)}/duplicate`, json(body)),
  deleteAgent: (id: string) => request<MutationResult>(`/api/admin/agents/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  setDefaultAgent: (id: string) => request<MutationResult>(`/api/admin/agents/${encodeURIComponent(id)}/default`, { method: 'POST' }),
  toggleAgent: (id: string, enabled: boolean) =>
    request<MutationResult>(`/api/admin/agents/${encodeURIComponent(id)}/toggle`, json({ enabled })),

  adminTools: () => request<{ enabled: boolean; modules: string[]; tools: AdminTool[] }>('/api/admin/tools'),  createTool: (body: unknown) => request<MutationResult>('/api/admin/tools', json(body)),
  updateTool: (name: string, body: unknown) => request<MutationResult>(`/api/admin/tools/${encodeURIComponent(name)}`, put(body)),
  deleteTool: (name: string) => request<MutationResult>(`/api/admin/tools/${encodeURIComponent(name)}`, { method: 'DELETE' }),
  toggleTool: (name: string, enabled: boolean) =>
    request<MutationResult>(`/api/admin/tools/${encodeURIComponent(name)}/toggle`, json({ enabled })),

  adminMcps: () => request<{ enabled: boolean; running: string[]; npxAvailable?: boolean; npxPath?: string | null; servers: AdminMcp[] }>('/api/admin/mcp-servers'),
  createMcp: (body: unknown) => request<MutationResult>('/api/admin/mcp-servers', json(body)),
  updateMcp: (name: string, body: unknown) => request<MutationResult>(`/api/admin/mcp-servers/${encodeURIComponent(name)}`, put(body)),
  deleteMcp: (name: string) => request<MutationResult>(`/api/admin/mcp-servers/${encodeURIComponent(name)}`, { method: 'DELETE' }),
  toggleMcp: (name: string, enabled: boolean) =>
    request<MutationResult>(`/api/admin/mcp-servers/${encodeURIComponent(name)}/toggle`, json({ enabled })),
  testMcp: (name: string) =>
    request<McpTestResult>(`/api/admin/mcp-servers/${encodeURIComponent(name)}/debug`, { method: 'POST' }),
  testMcpDraft: (body: unknown) =>
    request<McpTestResult>('/api/admin/mcp-servers/test', json(body)),
  previewMcpImport: (body: unknown) =>
    request<McpImportPreview>('/api/admin/mcp-servers/import/preview', json(body)),
  importMcp: (body: unknown) =>
    request<MutationResult>('/api/admin/mcp-servers/import', json(body)),

  adminSkills: () => request<{
    enabled: boolean
    skills: AdminSkill[]
    catalog?: SkillCatalogItem[]
    conflicts?: SkillConflict[]
    builtinVisibleToAgents?: boolean
    scanPaths?: string[]
    scannedAt?: string | null
    integrations?: SkillIntegrationSource[]
    bindings?: AgentSkillBinding[]
    migration?: SkillBindingMigration | null
  }>('/api/admin/skills'),
  createSkill: (body: unknown) => request<MutationResult>('/api/admin/skills', json(body)),
  updateSkill: (name: string, body: unknown) => request<MutationResult>(`/api/admin/skills/${encodeURIComponent(name)}`, put(body)),
  deleteSkill: (name: string) => request<MutationResult>(`/api/admin/skills/${encodeURIComponent(name)}`, { method: 'DELETE' }),
  exportSkill: (name: string) =>
    download(`/api/admin/skills/${encodeURIComponent(name)}/export`, `${name}.zip`),
  toggleSkill: (name: string, enabled: boolean) =>
    request<MutationResult>(`/api/admin/skills/toggle/${encodeURIComponent(name)}`, json({ enabled })),
  saveSkillBinding: (agentId: string, body: { mode: string; names: string[]; enableScripts?: boolean | null }) =>
    request<MutationResult>(`/api/admin/skills/bindings/${encodeURIComponent(agentId)}`, put(body)),

  importSkillZip: (file: File) => {
    const form = new FormData()
    form.append('file', file)
    return request<MutationResult>('/api/admin/skills/import/zip', { method: 'POST', body: form })
  },
  importSkillGit: (url: string, path?: string) =>
    request<MutationResult>('/api/admin/skills/import/git', json({ url, path: path || null })),
  previewSkillZip: (file: File) => {
    const form = new FormData()
    form.append('file', file)
    return request<SkillPreviewResult>('/api/admin/skills/preview/zip', { method: 'POST', body: form })
  },
  previewSkill: (body: { kind: 'directory' | 'inline'; path?: string; name?: string; description?: string; body?: string }) =>
    request<SkillPreviewResult>('/api/admin/skills/preview', json(body)),

  adminModels: () => request<{ enabled: boolean; providers: AdminModelProvider[]; models: AdminModel[] }>('/api/admin/models'),
  createModel: (body: unknown) => request<MutationResult>('/api/admin/models', json(body)),
  updateModel: (name: string, body: unknown) => request<MutationResult>(`/api/admin/models/${encodeURIComponent(name)}`, put(body)),
  deleteModel: (name: string) => request<MutationResult>(`/api/admin/models/${encodeURIComponent(name)}`, { method: 'DELETE' }),
  setDefaultModel: (name: string) => request<MutationResult>(`/api/admin/models/${encodeURIComponent(name)}/default`, { method: 'POST' }),
  toggleModel: (name: string, enabled: boolean) =>
    request<MutationResult>(`/api/admin/models/${encodeURIComponent(name)}/toggle`, json({ enabled })),
  testModelDraft: (body: unknown) => request<ModelTestResult>('/api/admin/models/test', json(body)),
  testModel: (name: string) =>
    request<ModelTestResult>(`/api/admin/models/${encodeURIComponent(name)}/test`, { method: 'POST' }),
  adminPlugins: () => request<AdminPlugins>('/api/admin/plugins'),

  skillDetail: (name: string, agent?: string) =>
    request<SkillDetail>(`/api/skills/${encodeURIComponent(name)}${agent ? `?agent=${encodeURIComponent(agent)}` : ''}`),
  skillTree: (name: string, agent?: string) =>
    request<SkillTreeNode>(`/api/skills/${encodeURIComponent(name)}/tree${agent ? `?agent=${encodeURIComponent(agent)}` : ''}`),
  skillFile: (name: string, path: string, agent?: string) =>
    request<SkillFileContent>(
      `/api/skills/${encodeURIComponent(name)}/file?path=${encodeURIComponent(path)}${agent ? `&agent=${encodeURIComponent(agent)}` : ''}`,
    ),

  // ---------------- 字典与系统参数 ----------------
  dicts: () => request<DictBundle>('/api/dicts'),
  dict: (code: string) =>
    request<{ dict: DictTypeView; tree: DictTreeNode[] }>(`/api/dicts/${encodeURIComponent(code)}`),
  publicParams: () => request<{ version: number; items: { key: string; group: string; name: string; value?: string | null; valueType: string; description?: string | null }[] }>(
    '/api/system/params'),

  adminDictTypes: (params?: { keyword?: string; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.keyword?.trim()) query.set('keyword', params.keyword.trim())
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<AdminDictTypePage>(`/api/admin/dicts/types${suffix}`)
  },
  createDictType: (body: unknown) =>
    request<{ created: boolean; code: string }>('/api/admin/dicts/types', json(body)),
  updateDictType: (code: string, body: unknown) =>
    request<{ updated: boolean; code: string }>(`/api/admin/dicts/types/${encodeURIComponent(code)}`, put(body)),
  deleteDictType: (code: string) =>
    request<{ deleted: boolean; code: string; items: number }>(
      `/api/admin/dicts/types/${encodeURIComponent(code)}`, { method: 'DELETE' }),
  toggleDictType: (code: string, enabled: boolean) =>
    request<{ code: string; enabled: boolean }>(
      `/api/admin/dicts/types/${encodeURIComponent(code)}/toggle`, json({ enabled })),

  adminDictItems: (params?: { typeCode?: string; keyword?: string; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.typeCode) query.set('typeCode', params.typeCode)
    if (params?.keyword?.trim()) query.set('keyword', params.keyword.trim())
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<AdminDictItemPage>(`/api/admin/dicts/items${suffix}`)
  },
  createDictItem: (body: unknown) =>
    request<{ created: boolean; item: unknown }>('/api/admin/dicts/items', json(body)),
  updateDictItem: (id: number, body: unknown) =>
    request<{ updated: boolean; item: unknown }>(`/api/admin/dicts/items/${id}`, put(body)),
  deleteDictItem: (id: number) =>
    request<{ deleted: boolean; id: number }>(`/api/admin/dicts/items/${id}`, { method: 'DELETE' }),
  toggleDictItem: (id: number, enabled: boolean) =>
    request<{ id: number; enabled: boolean }>(`/api/admin/dicts/items/${id}/toggle`, json({ enabled })),

  adminParams: (params?: { group?: string; keyword?: string; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.group) query.set('group', params.group)
    if (params?.keyword?.trim()) query.set('keyword', params.keyword.trim())
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<AdminParameterPage>(`/api/admin/sys-params${suffix}`)
  },
  createParam: (body: unknown) =>
    request<{ created: boolean; param: AdminParameter }>('/api/admin/sys-params', json(body)),
  updateParam: (key: string, body: unknown) =>
    request<{ updated: boolean; param: AdminParameter }>(
      `/api/admin/sys-params/${encodeURIComponent(key)}`, put(body)),
  deleteParam: (key: string) =>
    request<{ deleted: boolean; key: string }>(
      `/api/admin/sys-params/${encodeURIComponent(key)}`, { method: 'DELETE' }),

  adminDatabase: () => request<AdminDatabase>('/api/admin/database'),
  adminMultiInstance: () => request<MultiInstanceSnapshot>('/api/admin/multi-instance'),
  sandbox: () => request<AdminSandbox>('/api/admin/sandbox'),
  updateSandbox: (body: unknown) => request<any>('/api/admin/sandbox', put(body)),
  resetSandbox: () => request<any>('/api/admin/sandbox/reset', { method: 'POST' }),
  sessionEvents: (sessionId: string, params?: { afterSeq?: number; limit?: number }) => {
    const query = new URLSearchParams()
    if (params?.afterSeq !== undefined) query.set('afterSeq', String(params.afterSeq))
    if (params?.limit) query.set('limit', String(params.limit))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<any>(`/api/admin/session-events/${encodeURIComponent(sessionId)}${suffix}`)
  },
  migrateSessionEvents: () => request<any>('/api/admin/session-events/migrate', { method: 'POST' }),
  adminAudit: (params?: { category?: string; userId?: string; action?: string; limit?: number }) => {
    const query = new URLSearchParams()
    if (params?.category) query.set('category', params.category)
    if (params?.userId) query.set('userId', params.userId)
    if (params?.action) query.set('action', params.action)
    if (params?.limit) query.set('limit', String(params.limit))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<{ entries: AuthAuditEntry[] }>(`/api/admin/audit${suffix}`)
  },
  probeTransaction: () =>
    request<{ rolledBack: boolean; committed: boolean }>('/api/admin/database/transaction-probe', { method: 'POST' }),
  seedStatus: () => request<any>('/api/admin/seed'),
  reseed: (mode: 'missing-only' | 'force' = 'missing-only', confirm = true, confirmText?: string) =>
    request<any>('/api/admin/seed/run', json({ mode, confirm, confirmText })),
  reload: () => request<MutationResult>('/api/admin/reload', json({})),

  logErrors: (params?: LogQueryParams) =>
    request<LogPage<ErrorLogEntry>>(`/api/admin/logs/errors${logQuery(params)}`),
  logOperations: (params?: LogQueryParams) =>
    request<LogPage<OperationLogEntry>>(`/api/admin/logs/operations${logQuery(params)}`),
  logLogin: (params?: LogQueryParams) =>
    request<LogPage<AuthAuditEntry>>(`/api/admin/logs/login${logQuery(params)}`),
  logStats: () => request<LogCenterStats>('/api/admin/logs/stats'),
  exportLogs: (kind: 'error' | 'operation' | 'login', params?: LogQueryParams) =>
    requestBlob(`/api/admin/logs/export${logQuery({ ...params, kind })}`),
  cleanupLogs: (body: { kind?: string; days?: number; before?: string; confirm: boolean; confirmText: string }) =>
    request<{ deleted: number; detail: Record<string, number>; before: string; kind: string }>(
      '/api/admin/logs/cleanup', json(body)),
  probeLog: () => request<unknown>('/api/admin/logs/probe', { method: 'POST' }),

  teams: (params?: { q?: string; enabled?: boolean; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.q?.trim()) query.set('q', params.q.trim())
    if (params?.enabled !== undefined) query.set('enabled', String(params.enabled))
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<{ enabled: boolean; items: TeamDto[]; total: number; page?: number; pageSize?: number }>(`/api/teams${suffix}`)
  },
  team: (id: string) => request<TeamDto>(`/api/teams/${encodeURIComponent(id)}`),
  teamOptions: (id: string) => request<{
    agents: Array<{
      id: string; name: string; description?: string | null
      tools: Array<{ name: string; category: string }>; skills: string[]; mcpServers: string[]
    }>
  }>(`/api/teams/${encodeURIComponent(id)}/options`),
  createTeam: (body: unknown) => request<TeamDto>('/api/teams', json(body)),
  updateTeam: (id: string, body: unknown) =>
    request<TeamDto>(`/api/teams/${encodeURIComponent(id)}`, put(body)),
  deleteTeam: (id: string) =>
    request<{ deleted: boolean; id: string }>(`/api/teams/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  startTeamRun: (body: { teamId: string; goal: string; input?: string | null; sessionId?: string | null }) =>
    request<TeamRunSummary>('/api/team-runs', json(body)),
  teamRuns: (params?: { teamId?: string; status?: string; page?: number; pageSize?: number }) => {
    const query = new URLSearchParams()
    if (params?.teamId) query.set('teamId', params.teamId)
    if (params?.status) query.set('status', params.status)
    if (params?.page) query.set('page', String(params.page))
    if (params?.pageSize) query.set('pageSize', String(params.pageSize))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return request<{ enabled: boolean; items: TeamRunSummary[]; total: number; page?: number; pageSize?: number }>(`/api/team-runs${suffix}`)
  },
  teamRun: (id: string) => request<TeamRunDetail>(`/api/team-runs/${encodeURIComponent(id)}`),
  cancelTeamRun: (id: string) =>
    request<{ cancelled: boolean }>(`/api/team-runs/${encodeURIComponent(id)}/cancel`, { method: 'POST' }),
  pauseTeamRun: (id: string) =>
    request<{ paused: boolean }>(`/api/team-runs/${encodeURIComponent(id)}/pause`, { method: 'POST' }),
  resumeTeamRun: (id: string) =>
    request<{ resumed: boolean }>(`/api/team-runs/${encodeURIComponent(id)}/resume`, { method: 'POST' }),
  recoverTeamRun: (id: string) =>
    request<{ recovered: boolean }>(`/api/team-runs/${encodeURIComponent(id)}/recover`, { method: 'POST' }),
  teamArtifact: (runId: string, artifactId: string) =>
    request<{ id: string; content: string; name: string }>(
      `/api/team-runs/${encodeURIComponent(runId)}/artifacts/${encodeURIComponent(artifactId)}`),
}
