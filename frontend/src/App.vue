<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowDown, ChatDotRound, Clock, Coin, Connection, Cpu, Delete, Edit, Grid, MagicStick, Menu,
  Monitor, Plus, Refresh, Search, Setting, Tools, User, UserFilled, Warning,
} from '@element-plus/icons-vue'
import { api, ApiError, refreshAccessToken } from './api'
import { auth, can, canAny, logout } from './auth'
import { buildRoutes, firstRoute, resolveRoute } from './router'
import { getToken } from './token'
import type {
  AgentProfile, ApprovalRequest, BackgroundTask, ChatImage, MenuNode, Meta, RunStats, SessionDetail, SessionSummary,
  SlashCommand, TimelineGroup, TimelineItem,
} from './types'
import ChatMessage from './components/ChatMessage.vue'
import ChatComposer from './components/ChatComposer.vue'
import ToolTimeline from './components/ToolTimeline.vue'
import ChatRightPanel from './components/ChatRightPanel.vue'
import ConfigCenter from './components/ConfigCenter.vue'
import UserAdmin from './components/UserAdmin.vue'
import RoleAdmin from './components/RoleAdmin.vue'
import MenuAdmin from './components/MenuAdmin.vue'
import ProfileView from './components/ProfileView.vue'
import SystemView from './components/SystemView.vue'
import LogCenterView from './components/LogCenterView.vue'

const agents = ref<AgentProfile[]>([])
const currentAgent = ref('default')
const meta = ref<Meta | null>(null)
const sessions = ref<SessionSummary[]>([])
const session = ref<SessionDetail | null>(null)
const timeline = ref<TimelineItem[]>([])
const input = ref('')
const injection = ref('')
const running = ref(false)
const models = ref<string[]>([])
const routePath = ref('')
const approvalQueue = ref<ApprovalRequest[]>([])
const stats = ref({ iterations: 0, toolCalls: 0, durationMs: 0, input: 0, output: 0, contextTokens: 0, contextBudget: 0 })
const chatScroll = ref<HTMLElement | null>(null)
const autoScroll = ref(true)
const backgroundTasks = ref<BackgroundTask[]>([])
const backgroundTasksError = ref('')
const backgroundTaskDetail = ref<BackgroundTask | null>(null)
const pendingImages = ref<ChatImage[]>([])
const commands = ref<SlashCommand[]>([])
const imageError = ref('')
const sessionSearch = ref('')
const sidebarOpen = ref(false)
const sidebarCollapsed = ref(false)
const rightPanelOpen = ref(false)
const rightPanelTab = ref('tools')
const panelRef = ref<{ refreshCheckpoints: () => void } | null>(null)
const sessionLoading = ref(false)
const online = ref(typeof navigator === 'undefined' ? true : navigator.onLine)
const showJump = ref(false)
const pendingNewCount = ref(0)
let backgroundTimer: number | null = null

let assistantDraft: string | null = null
let abortController: AbortController | null = null
let sequence = 0
let runStartedAt = 0
let liveRunId: string | null = null
const nowId = (prefix: string) => `${prefix}-${Date.now()}-${sequence++}`

const activeApproval = computed(() => approvalQueue.value[0])
const approvalArgs = computed(() => {
  if (!activeApproval.value) return ''
  try {
    return JSON.stringify(JSON.parse(activeApproval.value.argumentsJson || '{}'), null, 2)
  } catch {
    return activeApproval.value.argumentsJson
  }
})
const currentTitle = computed(() => session.value?.title || '新会话')
/** 多模态能力：后端下发限制，前端据此显示入口与提示。 */
const multimodal = computed(() => meta.value?.multimodal || null)
const imagesSupported = computed(() => Boolean(multimodal.value?.enabled && multimodal.value?.visionSupported))
/** 思考过程展示开关（agent.showReasoning，可按档案覆盖）；关闭时不渲染思考区。 */
const showReasoning = computed(() => meta.value?.showReasoning !== false)
/** 对话页展示开关（web.chat.*）；后端缺省时使用保守默认值。 */
const chatUi = computed(() => meta.value?.chatUi || {
  showTokenUsage: true,
  showRunStats: true,
  collapseToolDetails: true,
})
const canSend = computed(() => !running.value && Boolean(input.value.trim() || pendingImages.value.length))

/** 会话搜索（前端过滤，标题匹配即可，无需新增接口）。 */
const filteredSessions = computed(() => {
  const keyword = sessionSearch.value.trim().toLowerCase()
  return keyword
    ? sessions.value.filter((item) => item.title.toLowerCase().includes(keyword))
    : sessions.value
})

/** 会话按最近更新时间分组：今天 / 昨天 / 近 7 天 / 更早。 */
const sessionGroups = computed(() => {
  const startOfToday = new Date()
  startOfToday.setHours(0, 0, 0, 0)
  const startOfYesterday = new Date(startOfToday)
  startOfYesterday.setDate(startOfYesterday.getDate() - 1)
  const startOfWeek = new Date(startOfToday)
  startOfWeek.setDate(startOfWeek.getDate() - 6)
  const buckets = [
    { label: '今天', items: [] as SessionSummary[] },
    { label: '昨天', items: [] as SessionSummary[] },
    { label: '近 7 天', items: [] as SessionSummary[] },
    { label: '更早', items: [] as SessionSummary[] },
  ]
  for (const item of filteredSessions.value) {
    const at = new Date(item.updatedAt)
    const index = Number.isNaN(at.getTime()) || at >= startOfToday
      ? 0
      : at >= startOfYesterday
        ? 1
        : at >= startOfWeek ? 2 : 3
    buckets[index].items.push(item)
  }
  return buckets.filter((bucket) => bucket.items.length > 0)
})

/** 连续的工具调用合并为一组，避免长任务把消息流切得过碎。 */
const timelineGroups = computed<TimelineGroup[]>(() => {
  const groups: TimelineGroup[] = []
  for (const item of timeline.value) {
    if (item.type === 'tool') {
      const last = groups[groups.length - 1]
      if (last?.kind === 'tools' && last.items) {
        last.items.push(item)
      } else {
        groups.push({ id: `tools-${item.id}`, kind: 'tools', items: [item] })
      }
    } else {
      groups.push({ id: item.id, kind: 'single', item })
    }
  }
  return groups
})

function formatDurationMs(ms?: number) {
  if (!ms) return '0 ms'
  return ms >= 1000 ? `${(ms / 1000).toFixed(2)} s` : `${Math.round(ms)} ms`
}

function runStatusText(run: RunStats) {
  return ({ ok: '已完成', error: '失败', cancelled: '已取消' } as Record<string, string>)[run.status] || run.status
}

/** 最后一条消息且本轮仍在运行：思考区自动展开。 */
function isLiveItem(item: TimelineItem) {
  return running.value && timeline.value[timeline.value.length - 1]?.id === item.id
}

const agentName = computed(() => meta.value?.agentName || currentAgent.value)

const iconMap: Record<string, unknown> = {
  ChatDotRound, Setting, Cpu, Coin, Tools, Connection, MagicStick, User, UserFilled, Monitor, Menu,
}

/** 菜单树（目录/页面，按钮不进入导航），完全由后端下发；visible=false 只在侧边栏隐藏，路由仍然有效。 */
const navGroups = computed(() =>
  auth.menuTree
    .filter((node) => node.visible !== false && (node.type === 'directory' || node.type === 'page'))
    .map((node) => ({
      node,
      pages: node.type === 'directory'
        ? (node.children || []).filter((child) => child.type === 'page' && child.visible !== false)
        : [],
    }))
    .filter((group) => group.node.type === 'page' || group.pages.length > 0),
)

const routes = computed(() => buildRoutes())
const currentRoute = computed(() => routes.value.find((item) => item.path === routePath.value) || null)
const currentPage = computed(() => currentRoute.value?.page || null)
const configTab = computed(() => currentPage.value?.component === 'config'
  ? currentPage.value.route?.split('/').filter(Boolean).pop() || ''
  : '')
const isChatPage = computed(() => currentPage.value
  ? currentPage.value.component === 'chat'
  : routes.value.length > 0)

// 菜单/角色/用户授权变化后，后端下发的菜单树会更新；这里重新跑一次路由守卫，
// 让侧边栏、路由表与当前页面立即按新权限生效（无权限页面自动回退）。
watch(() => auth.menuTree, () => {
  if (auth.token) applyRoute()
})

onMounted(async () => {
  window.addEventListener('hashchange', applyRoute)
  window.addEventListener('online', onOnline)
  window.addEventListener('offline', onOffline)
  window.addEventListener('keydown', onGlobalKeydown)
  // 1024/1280 等较窄桌面默认收起会话栏，让正文保持接近 760-880px 的阅读宽度。
  sidebarCollapsed.value = window.innerWidth < 1100
  applyRoute()
  if (can('chat.use')) {
    await Promise.all([loadAgents(), refreshSessions()])
    await loadMeta()
    await refreshBackgroundTasks()
    backgroundTimer = window.setInterval(refreshBackgroundTasks, 4000)
  }
  if (canAny('agents.view', 'models.view', 'tools.view', 'mcp.view', 'skills.view')) {
    try {
      const snapshot = await api.config(currentAgent.value)
      const config = (snapshot.config || {}) as { models?: Record<string, unknown> }
      models.value = Object.keys(config.models || {})
    } catch {
      models.value = []
    }
  }
})

onUnmounted(() => {
  window.removeEventListener('hashchange', applyRoute)
  window.removeEventListener('online', onOnline)
  window.removeEventListener('offline', onOffline)
  window.removeEventListener('keydown', onGlobalKeydown)
  if (backgroundTimer !== null) window.clearInterval(backgroundTimer)
})

function onOnline() {
  online.value = true
  ElMessage.success('网络已恢复')
}

function onOffline() {
  online.value = false
  ElMessage.warning('网络已断开，流式输出可能中断')
}

/** Esc 优先关闭覆盖层（审批弹窗打开时不抢占）。 */
function onGlobalKeydown(event: KeyboardEvent) {
  if (event.key !== 'Escape' || activeApproval.value) return
  if (rightPanelOpen.value) {
    rightPanelOpen.value = false
    return
  }
  if (sidebarOpen.value) sidebarOpen.value = false
}

function toggleSidebar() {
  if (window.matchMedia('(max-width: 720px)').matches) sidebarOpen.value = !sidebarOpen.value
  else sidebarCollapsed.value = !sidebarCollapsed.value
}

function toggleRightPanel() {
  rightPanelOpen.value = !rightPanelOpen.value
}

function openPanel(tab: 'tools' | 'capabilities' | 'stats' | 'session') {
  rightPanelTab.value = tab
  rightPanelOpen.value = true
}

/** Hash 路由守卫：路由表来自后端菜单树，未授权的路径不在表中，直接回退到第一个可见页面。 */
function applyRoute() {
  // 登出后组件已卸载，残留的 hashchange 监听不应再改写地址或弹权限提示。
  if (!auth.token) return

  const matched = resolveRoute(location.hash)
  if (!matched) {
    const fallback = firstRoute()
    if (!fallback) {
      routePath.value = ''
      return
    }

    if (location.hash && location.hash !== '#/' && location.hash !== '#') {
      ElMessage.warning('当前账号没有访问该页面的权限')
    }
    location.hash = `#${fallback.path}`
    return
  }

  routePath.value = matched.path
}

function navigate(path: string) {
  if (location.hash === `#${path}`) applyRoute()
  else location.hash = `#${path}`
}

function iconOf(node: MenuNode) {
  return iconMap[node.icon || ''] || Setting
}

async function onUserCommand(command: string) {
  if (command === 'profile') {
    navigate('/profile')
  } else if (command === 'logout') {
    await logout()
    location.hash = '#/'
    ElMessage.success('已退出登录')
  }
}

async function loadAgents() {
  try {
    const result = await api.agents()
    agents.value = result.agents
    if (!result.agents.some((agent) => agent.id === currentAgent.value)) {
      currentAgent.value = result.defaultAgent || result.agents[0]?.id || 'default'
    }
  } catch (error) {
    fail(error)
  }
}

async function loadMeta() {
  try {
    meta.value = await api.meta(currentAgent.value)
    await loadCommands()
  } catch (error) {
    fail(error)
  }
}

async function loadCommands() {
  try {
    const result = await api.commands()
    commands.value = result.enabled ? result.items : []
  } catch {
    commands.value = []
  }
}

async function changeAgent() {
  await loadMeta()
  if (session.value) await openSession(session.value.sessionId)
}

async function changeApprovalMode(mode: string) {
  try {
    const result = await api.approvalMode(mode)
    if (meta.value) meta.value.approvalMode = result.mode
    ElMessage.success(`审批模式：${result.mode}`)
  } catch (error) {
    fail(error)
    await loadMeta()
  }
}

async function refreshSessions() {
  try {
    sessions.value = await api.sessions()
    // 首轮消息后后端会自动生成标题：同步到当前会话，避免头部仍显示“新会话”。
    if (session.value) {
      const current = sessions.value.find((item) => item.sessionId === session.value?.sessionId)
      if (current) {
        session.value.title = current.title
        session.value.messageCount = current.messageCount
        session.value.tokenEstimate = current.tokenEstimate
      }
    }
  } catch (error) {
    fail(error)
  }
}

async function newSession() {
  if (running.value) {
    ElMessage.warning('本轮运行中，请先停止')
    return
  }
  try {
    const detail = await api.createSession()
    session.value = detail
    timeline.value = []
    stats.value = { iterations: 0, toolCalls: 0, durationMs: 0, input: 0, output: 0, contextTokens: 0, contextBudget: 0 }
    sidebarOpen.value = false
    await refreshSessions()
  } catch (error) {
    fail(error)
  }
}

async function openSession(id: string) {
  if (running.value && id !== session.value?.sessionId) {
    ElMessage.warning('本轮运行中，暂不能切换会话')
    return
  }
  sessionLoading.value = true
  try {
    const detail = await api.session(id)
    session.value = detail
    timeline.value = detail.items.map(mapTimeline)
    liveRunId = null
    sidebarOpen.value = false
    await scrollToBottom()
    await refreshBackgroundTasks()
    void panelRef.value?.refreshCheckpoints()
  } catch (error) {
    fail(error)
  } finally {
    sessionLoading.value = false
  }
}

function mapTimeline(item: SessionDetail['items'][number], index: number): TimelineItem {
  const base: TimelineItem = { id: `history-${index}`, type: item.type as TimelineItem['type'] }
  if (item.type === 'run' && item.run) {
    return { ...base, type: 'run', run: item.run }
  }
  if (item.type === 'tool') {
    const status = (item.status as TimelineItem['status']) || (item.isError ? 'error' : 'done')
    return {
      ...base,
      callId: item.callId || undefined,
      name: item.name || undefined,
      category: item.category || undefined,
      arguments: item.arguments || undefined,
      result: item.result || undefined,
      isError: item.isError ?? undefined,
      durationMs: item.durationMs ?? undefined,
      status,
      denied: item.denied ?? undefined,
    }
  }
  return {
    ...base,
    text: item.text || '',
    reasoning: item.reasoning || undefined,
    // 历史恢复默认收起思考过程，避免刷屏；实时流式时展开。
    reasoningCollapsed: Boolean(item.reasoning),
    images: item.images && item.images.length ? item.images : undefined,
  }
}

async function renameSession(item: SessionSummary) {
  try {
    const result = await ElMessageBox.prompt('新的会话标题', '重命名会话', {
      inputValue: item.title,
      inputValidator: (value) => (value && value.trim().length <= 80 ? true : '标题长度需在 1-80 个字符之间'),
    })
    await api.renameSession(item.sessionId, result.value.trim())
    await refreshSessions()
    if (session.value?.sessionId === item.sessionId) {
      session.value.title = result.value.trim()
    }
  } catch (error) {
    if (error !== 'cancel') fail(error)
  }
}

/** 回退到指定（缺省为最近一个）检查点：撤销工具改动与会话历史。 */
async function rollbackSession(checkpointId: string | null = null) {
  const current = session.value
  if (!current) {
    ElMessage.warning('当前没有可回退的会话')
    return
  }
  if (running.value) return
  try {
    await ElMessageBox.confirm(
      (checkpointId
        ? '将把会话历史与提供器状态回退到选中的检查点，并还原该检查点之后被工具修改的文件。'
        : '将把会话历史与提供器状态回退到最近一个检查点，并还原本轮被工具修改的文件。') +
      '检测到工具执行后又被外部修改的文件会默认跳过，是否继续？',
      '回退会话',
      { type: 'warning', confirmButtonText: '回退', cancelButtonText: '取消' },
    )
  } catch {
    return
  }
  try {
    const detail = await api.rollbackSession(current.sessionId, checkpointId || undefined)
    session.value = detail
    timeline.value = detail.items.map(mapTimeline)
    liveRunId = null
    stats.value = { iterations: 0, toolCalls: 0, durationMs: 0, input: 0, output: 0, contextTokens: 0, contextBudget: 0 }
    await refreshSessions()
    void panelRef.value?.refreshCheckpoints()
    const files = detail.rollback
    if (files && (files.restored > 0 || files.skipped > 0)) {
      ElMessage.success(`已回退：恢复 ${files.restored} 个文件${files.skipped ? `，跳过 ${files.skipped} 个` : ''}`)
    } else {
      ElMessage.success('已回退到上一个检查点')
    }
  } catch (error) {
    fail(error)
  }
}

async function deleteSession(item: SessionSummary) {
  try {
    await ElMessageBox.confirm(`确定删除会话「${item.title}」？`, '删除会话', { type: 'warning' })
  } catch {
    return
  }
  try {
    await api.deleteSession(item.sessionId)
    if (session.value?.sessionId === item.sessionId) {
      session.value = null
      timeline.value = []
    }
    await refreshSessions()
    ElMessage.success('会话已删除')
  } catch (error) {
    fail(error)
  }
}

function ensureAssistantDraft(): TimelineItem {
  if (!assistantDraft) {
    const id = nowId('assistant')
    assistantDraft = id
    timeline.value.push({ id, type: 'assistant', text: '', reasoning: '', reasoningCollapsed: false })
  }
  const item = timeline.value.find((entry) => entry.id === assistantDraft)
  return item || timeline.value[timeline.value.length - 1]
}

function appendAssistant(text: string) {
  if (!text) return
  const item = ensureAssistantDraft()
  item.text = (item.text || '') + text
  scheduleScroll()
}

function appendReasoning(text: string) {
  if (!text) return
  const item = ensureAssistantDraft()
  item.reasoning = (item.reasoning || '') + text
  scheduleScroll()
}

function toggleReasoning(item: TimelineItem) {
  item.reasoningCollapsed = !item.reasoningCollapsed
}

function addNote(text: string, noteKind: TimelineItem['noteKind'] = 'info') {
  timeline.value.push({ id: nowId('note'), type: 'system', text, noteKind })
  scheduleScroll()
}

function formatBytes(bytes?: number | null) {
  if (!bytes) return ''
  return bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)}MB` : `${Math.round(bytes / 1024)}KB`
}

function pickImages() {
  if (!imagesSupported.value) {
    ElMessage.warning(multimodal.value?.enabled ? '当前模型不支持图片输入' : '多模态图片对话已关闭')
  }
}

async function addFiles(files: File[]) {
  const info = multimodal.value
  if (!info?.enabled) {
    imageError.value = '多模态图片对话已关闭（multimodal.enabled=false）'
    return
  }
  if (!info.visionSupported) {
    imageError.value = '当前模型不支持图片输入，请切换视觉模型或在 models.<name>.supportsVision=true'
    return
  }

  imageError.value = ''
  for (const file of files) {
    if (pendingImages.value.length >= info.maxImagesPerMessage) {
      imageError.value = `单条消息最多 ${info.maxImagesPerMessage} 张图片`
      break
    }
    if (!info.allowedMimeTypes.includes(file.type)) {
      imageError.value = `不支持的图片类型：${file.type || file.name}`
      continue
    }
    if (file.size > info.maxImageBytes) {
      imageError.value = `图片 ${file.name} 超过单张上限 ${formatBytes(info.maxImageBytes)}`
      continue
    }
    const used = pendingImages.value.reduce((sum, image) => sum + (image.sizeBytes || 0), 0)
    if (used + file.size > info.maxTotalImageBytes) {
      imageError.value = `图片总大小超过上限 ${formatBytes(info.maxTotalImageBytes)}`
      break
    }

    try {
      const url = await readAsDataUrl(file)
      pendingImages.value.push({ url, name: file.name, mediaType: file.type, sizeBytes: file.size })
    } catch {
      imageError.value = `读取图片失败：${file.name}`
    }
  }
}

function readAsDataUrl(file: File): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result || ''))
    reader.onerror = () => reject(reader.error || new Error('读取失败'))
    reader.readAsDataURL(file)
  })
}

function removeImage(index: number) {
  pendingImages.value.splice(index, 1)
  imageError.value = ''
}

async function send() {
  const message = input.value.trim()
  if (running.value) return
  if (!message && !pendingImages.value.length) return
  if (!session.value) await newSession()
  if (!session.value) return

  const images = pendingImages.value.slice()
  input.value = ''
  pendingImages.value = []
  imageError.value = ''
  timeline.value.push({ id: nowId('user'), type: 'user', text: message, images: images.length ? images : undefined })
  assistantDraft = null
  liveRunId = null
  runStartedAt = Date.now()
  running.value = true
  autoScroll.value = true
  stats.value = { iterations: 0, toolCalls: 0, durationMs: 0, input: 0, output: 0, contextTokens: 0, contextBudget: 0 }
  abortController = new AbortController()
  await scrollToBottom()

  try {
    await streamChat(
      {
        sessionId: session.value.sessionId,
        message,
        agent: currentAgent.value,
        images: images.map((image) => ({ url: image.url, mediaType: image.mediaType, name: image.name })),
      },
      handleEvent,
      abortController.signal,
    )
  } catch (error) {
    if ((error as Error)?.name !== 'AbortError') {
      fail(error)
      addNote(String((error as Error)?.message || error), 'error')
      finishRun('error', String((error as Error)?.message || error))
    }
  } finally {
    running.value = false
    abortController = null
    assistantDraft = null
    await refreshSessions()
    await refreshBackgroundTasks()
    void panelRef.value?.refreshCheckpoints()
  }
}

function stop() {
  abortController?.abort()
  markRunningToolsCancelled()
  finishRun('cancelled')
  addNote('已请求停止本轮运行。', 'warning')
}

/** 把仍在执行的工具卡片标记为已取消（运行被中断时不会再有 tool_end）。 */
function markRunningToolsCancelled() {
  for (const item of timeline.value) {
    if (item.type === 'tool' && item.status === 'running') {
      item.status = 'cancelled'
    }
  }
}

/** 汇总本轮统计并写入时间线；同一轮重复调用（run_complete/error）会更新同一张卡片。 */
function finishRun(status: string, error?: string) {
  // 本轮结束：思考过程回到一行细条，正文只保留结论。
  for (const entry of timeline.value) {
    if (entry.type === 'assistant' && entry.reasoning) entry.reasoningCollapsed = true
  }
  const toolCalls = stats.value.toolCalls || timeline.value.filter((item) => item.type === 'tool').length
  const durationMs = runStartedAt ? Date.now() - runStartedAt : 0
  const run: RunStats = {
    iterations: stats.value.iterations,
    toolCalls,
    durationMs,
    inputTokens: stats.value.input,
    outputTokens: stats.value.output,
    status,
    error: error || undefined,
    at: new Date().toISOString(),
    contextTokens: stats.value.contextTokens || 0,
    contextBudget: stats.value.contextBudget || 0,
  }
  if (liveRunId) {
    const existing = timeline.value.find((item) => item.id === liveRunId)
    if (existing) {
      existing.run = run
      return
    }
  }
  if (!run.iterations && !run.toolCalls && !durationMs) return
  const id = nowId('run')
  liveRunId = id
  timeline.value.push({ id, type: 'run', run })
  scheduleScroll()
}

async function inject() {
  const message = injection.value.trim()
  if (!message || !session.value) return
  try {
    await api.inject(session.value.sessionId, message)
    injection.value = ''
    ElMessage.success('插话已入队，将在下一次模型调用前生效')
  } catch (error) {
    fail(error)
  }
}

// ---------------- 后台任务（Background Agents） ----------------

const backgroundStatusText: Record<string, string> = {
  queued: '排队中',
  running: '运行中',
  completed: '已完成',
  failed: '失败',
  cancelled: '已取消',
  timedOut: '已超时',
}

const backgroundStatusType: Record<string, string> = {
  queued: 'info',
  running: 'warning',
  completed: 'success',
  failed: 'danger',
  cancelled: 'info',
  timedOut: 'danger',
}

async function refreshBackgroundTasks() {
  if (!can('chat.use')) return
  try {
    const result = await api.backgroundTasks(session.value?.sessionId)
    backgroundTasks.value = result.enabled ? result.tasks : []
    backgroundTasksError.value = result.enabled ? '' : '后台智能体未启用'
    if (backgroundTaskDetail.value) {
      const latest = result.tasks.find((task) => task.id === backgroundTaskDetail.value?.id)
      if (latest) backgroundTaskDetail.value = latest
    }
  } catch (error) {
    backgroundTasksError.value = error instanceof Error ? error.message : '后台任务加载失败'
  }
}

function openBackgroundTask(task: BackgroundTask) {
  backgroundTaskDetail.value = task
}

async function cancelBackgroundTask(task: BackgroundTask) {
  try {
    await api.cancelBackgroundTask(task.id)
    ElMessage.success('已请求取消后台任务')
    await refreshBackgroundTasks()
  } catch (error) {
    fail(error)
  }
}

function handleEvent(event: string, data: Record<string, any>) {
  switch (event) {
    case 'run_start':
      if (data.sessionId && session.value) session.value.sessionId = data.sessionId
      break
    case 'model_request':
      stats.value.iterations = Number(data.iteration || stats.value.iterations)
      break
    case 'delta':
      appendAssistant(String(data.text || ''))
      break
    case 'reasoning_delta':
      appendReasoning(String(data.text || ''))
      break
    case 'tool_start':
      assistantDraft = null
      timeline.value.push({
        id: nowId('tool'),
        type: 'tool',
        callId: data.callId,
        name: data.name,
        category: data.category,
        arguments: data.argumentsJson,
        status: 'running',
      })
      scheduleScroll()
      break
    case 'tool_end': {
      const denied = Boolean(data.denied)
      const status: TimelineItem['status'] = denied ? 'denied' : data.isError ? 'error' : 'done'
      const item = timeline.value.find((entry) => entry.type === 'tool' && entry.callId === data.callId)
      if (item) {
        item.result = data.result ?? data.preview ?? ''
        item.isError = Boolean(data.isError)
        item.status = status
        item.denied = denied
        item.category = data.category || item.category
        item.durationMs = data.durationMs
      } else {
        // 审批被拒绝时后端只发 tool_end（没有 tool_start），这里补一张结果卡片。
        timeline.value.push({
          id: nowId('tool'),
          type: 'tool',
          callId: data.callId,
          name: data.name,
          category: data.category,
          arguments: data.argumentsJson,
          result: data.result ?? data.preview ?? '',
          isError: Boolean(data.isError),
          status,
          denied,
          durationMs: data.durationMs,
        })
      }
      scheduleScroll()
      break
    }
    case 'approval_required':
      approvalQueue.value.push({
        callId: data.callId,
        name: data.name,
        category: data.category,
        argumentsJson: data.argumentsJson,
        timeoutSeconds: Number(data.timeoutSeconds || 300),
        receivedAt: Date.now(),
      })
      scheduleApprovalTimeout(data.callId, Number(data.timeoutSeconds || 300))
      break
    case 'approval_decided':
      addNote(`审批结果：${data.name} ${data.approved ? '已允许' : '已拒绝'}`, data.approved ? 'success' : 'warning')
      break
    case 'message_injected':
      addNote(`已注入${data.role === 'user' ? '用户' : ''}消息：${data.text}`, 'info')
      break
    case 'compaction':
      addNote(`上下文压缩：移除 ${data.removedMessages} 条，保留 ${data.remainingMessages} 条`, 'info')
      break
    case 'warning':
      addNote(String(data.message || '运行警告'), 'warning')
      break
    case 'error':
      addNote(String(data.message || '运行失败') + (data.hint ? `\n提示：${data.hint}` : ''), 'error')
      ElMessage.error(String(data.message || '运行失败'))
      finishRun('error', String(data.message || '运行失败'))
      break
    case 'run_complete':
      stats.value = {
        iterations: Number(data.iterations || 0),
        toolCalls: Number(data.toolCalls || 0),
        durationMs: Number(data.durationMs || 0),
        input: Number(data.usage?.input || 0),
        output: Number(data.usage?.output || 0),
        contextTokens: Number(data.contextTokens || 0),
        contextBudget: Number(data.contextBudget || 0),
      }
      finishRun('ok')
      break
    case 'done':
      if (data.sessionId && session.value) session.value.sessionId = data.sessionId
      break
    case 'cancelled':
      markRunningToolsCancelled()
      finishRun('cancelled')
      addNote(String(data.message || '本轮已取消'), 'warning')
      break
  }
}

function scheduleApprovalTimeout(callId: string, seconds: number) {
  window.setTimeout(() => {
    const index = approvalQueue.value.findIndex((item) => item.callId === callId)
    if (index >= 0) {
      approvalQueue.value.splice(index, 1)
      addNote('审批等待超时，已按拒绝处理。', 'warning')
    }
  }, Math.max(1, seconds) * 1000 + 1500)
}

async function decideApproval(approved: boolean, always: boolean) {
  const approval = activeApproval.value
  if (!approval) return
  try {
    await api.decideApproval(approval.callId, approved, always ? 'always' : 'once')
    approvalQueue.value = approvalQueue.value.filter((item) => item.callId !== approval.callId)
    ElMessage.success(approved ? '已允许工具调用' : '已拒绝工具调用')
  } catch (error) {
    fail(error)
  }
}

async function streamChat(
  payload: Record<string, unknown>,
  onEvent: (event: string, data: Record<string, any>) => void,
  signal: AbortSignal,
  allowRefresh = true,
) {
  const token = getToken()
  const response = await fetch('/api/chat', {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
    body: JSON.stringify(payload),
    signal,
  })

  // 访问令牌过期：先刷新再重放一次，避免长会话中直接报“未授权”。
  if (response.status === 401 && allowRefresh && !signal.aborted && (await refreshAccessToken())) {
    return streamChat(payload, onEvent, signal, false)
  }

  if (!response.ok) {
    let message = `请求失败（HTTP ${response.status}）`
    try {
      const data = await response.json()
      message = data.error || message
    } catch {
      // ignore
    }
    throw new ApiError(message, response.status)
  }
  if (!response.body) throw new Error('浏览器不支持流式响应')

  const reader = response.body.getReader()
  const decoder = new TextDecoder()
  let buffer = ''

  while (true) {
    const { done, value } = await reader.read()
    buffer += decoder.decode(value, { stream: !done }).replace(/\r\n/g, '\n')
    let index = buffer.indexOf('\n\n')
    while (index >= 0) {
      dispatch(buffer.slice(0, index), onEvent)
      buffer = buffer.slice(index + 2)
      index = buffer.indexOf('\n\n')
    }
    if (done) {
      if (buffer.trim()) dispatch(buffer, onEvent)
      break
    }
  }
}

function dispatch(block: string, onEvent: (event: string, data: Record<string, any>) => void) {
  let event = 'message'
  const dataLines: string[] = []
  for (const rawLine of block.split('\n')) {
    const line = rawLine.trimEnd()
    if (line.startsWith('event:')) event = line.slice(6).trim()
    else if (line.startsWith('data:')) dataLines.push(line.slice(5).trimStart())
  }
  if (!dataLines.length) return
  try {
    onEvent(event, JSON.parse(dataLines.join('\n')))
  } catch {
    // 心跳或非 JSON 数据忽略。
  }
}

function scheduleScroll() {
  if (autoScroll.value) {
    void scrollToBottom()
  } else {
    pendingNewCount.value = 1
    showJump.value = true
  }
}

async function scrollToBottom() {
  await nextTick()
  const element = chatScroll.value
  if (element) element.scrollTop = element.scrollHeight
  autoScroll.value = true
  showJump.value = false
  pendingNewCount.value = 0
}

function onScroll() {
  const element = chatScroll.value
  if (!element) return
  const nearBottom = element.scrollHeight - element.scrollTop - element.clientHeight < 80
  autoScroll.value = nearBottom
  showJump.value = !nearBottom
  if (nearBottom) pendingNewCount.value = 0
}

function quickPrompt(text: string) {
  input.value = text
  void send()
}

async function handleConfigChanged() {
  await loadAgents()
  await loadMeta()
  try {
    const snapshot = await api.config(currentAgent.value)
    const config = (snapshot.config || {}) as { models?: Record<string, unknown> }
    models.value = Object.keys(config.models || {})
  } catch {
    // ignore
  }
}

function fail(error: unknown) {
  if (error instanceof ApiError) {
    ElMessage.error(error.fields?.length ? error.fields.join('；') : error.message)
  } else if (error instanceof Error) {
    ElMessage.error(error.message)
  } else {
    ElMessage.error(String(error))
  }
}
</script>

<template>
  <div class="app-shell">
    <header class="topbar">
      <div class="brand">
        <div class="brand-mark">AH</div>
        <div>
          <div class="brand-title">Agent Harness</div>
          <div class="brand-sub">Console</div>
        </div>
      </div>

      <template v-if="isChatPage">
        <div class="top-controls">
          <el-select v-model="currentAgent" size="small" class="agent-select" @change="changeAgent">
            <el-option v-for="agent in agents" :key="agent.id" :label="agent.name" :value="agent.id" />
          </el-select>
          <el-select
            :model-value="meta?.approvalMode" size="small" class="mode-select"
            :disabled="!can('approval.mode')"
            @change="(value: string) => changeApprovalMode(value)"
          >
            <el-option v-for="mode in meta?.approvalModes || []" :key="mode" :label="`模式：${mode}`" :value="mode" />
          </el-select>
          <span v-if="meta" class="conn" :class="{ off: !online }">
            <i class="conn-dot" />
            <span>{{ online ? `${meta.provider} / ${meta.model}` : '连接已断开' }}</span>
            <em v-if="meta.isMock && online">Mock</em>
          </span>
        </div>
      </template>
      <nav v-else class="main-nav">
        <span class="route-chip">{{ currentPage?.name || '工作台' }}</span>
      </nav>

      <span class="top-spacer" />

      <div class="top-actions">
        <el-button
          v-if="isChatPage" size="small" :icon="Menu" class="session-toggle"
          :title="sidebarCollapsed ? '展开会话栏' : '收起会话栏'"
          :aria-label="sidebarCollapsed ? '展开会话栏' : '收起会话栏'"
          :aria-expanded="!sidebarCollapsed"
          @click="toggleSidebar"
        >
          <span class="session-toggle-text">会话</span>
        </el-button>
        <el-button
          v-if="isChatPage" size="small" :icon="Grid"
          :type="rightPanelOpen ? 'primary' : ''"
          :title="rightPanelOpen ? '关闭运行面板' : '打开运行面板'"
          :aria-label="rightPanelOpen ? '关闭运行面板' : '打开运行面板'"
          :aria-expanded="rightPanelOpen"
          @click="toggleRightPanel"
        >面板</el-button>
        <el-button
          v-if="isChatPage" size="small" class="top-new-session" :icon="Plus"
          :disabled="!can('chat.use')" title="新建会话" @click="newSession"
        />
        <el-dropdown trigger="click" @command="onUserCommand">
          <el-button size="small" :icon="User">{{ auth.user?.displayName || auth.user?.username || '账号' }}</el-button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item v-if="can('profile')" command="profile">个人中心</el-dropdown-item>
              <el-dropdown-item command="logout" :divided="can('profile')">退出登录</el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </div>
    </header>

    <div class="workspace">
      <div v-if="sidebarOpen" class="sidebar-backdrop" @click="sidebarOpen = false" />
      <aside class="menu-rail">
        <div class="rail-caption">导航</div>
        <template v-for="group in navGroups" :key="group.node.code">
          <button
            v-if="group.node.type === 'page'"
            class="rail-item" :class="{ active: currentPage?.code === group.node.code }"
            @click="navigate(group.node.route || '/')"
          >
            <el-icon><component :is="iconOf(group.node)" /></el-icon>
            <span>{{ group.node.name }}</span>
          </button>
          <div v-else class="rail-group">
            <div class="rail-group-title">
              <el-icon><component :is="iconOf(group.node)" /></el-icon>
              <span>{{ group.node.name }}</span>
            </div>
            <button
              v-for="page in group.pages" :key="page.code"
              class="rail-item rail-child" :class="{ active: currentPage?.code === page.code }"
              :title="page.description"
              @click="navigate(page.route || '/')"
            >
              <el-icon><component :is="iconOf(page)" /></el-icon>
              <span>{{ page.name }}</span>
            </button>
          </div>
        </template>
        <div v-if="!navGroups.length" class="rail-empty">没有可访问的菜单</div>
        <div class="rail-foot">
          <div class="rail-user">{{ auth.user?.displayName || auth.user?.username }}</div>
          <div class="rail-roles">{{ auth.user?.roles.join(' / ') || '无角色' }}</div>
        </div>
      </aside>

      <aside v-if="isChatPage" class="sidebar" :class="{ open: sidebarOpen, collapsed: sidebarCollapsed }">
        <div class="sidebar-head">
          <el-button style="flex: 1" type="primary" plain :icon="Plus" @click="newSession">新建会话</el-button>
          <el-button :icon="Refresh" circle title="刷新会话列表" @click="refreshSessions" />
        </div>
        <div class="session-search">
          <el-input
            v-model="sessionSearch" size="small" clearable placeholder="搜索会话标题"
            :prefix-icon="Search"
          />
        </div>
        <div class="session-list">
          <template v-for="group in sessionGroups" :key="group.label">
            <div class="session-group-title">{{ group.label }}<span>{{ group.items.length }}</span></div>
            <div
              v-for="item in group.items" :key="item.sessionId"
              class="session-item" :class="{ active: item.sessionId === session?.sessionId }"
              @click="openSession(item.sessionId)"
            >
              <div class="session-title">{{ item.title }}</div>
              <div class="session-meta">
                <span>
                  {{ item.messageCount }} 条
                  <template v-if="chatUi.showTokenUsage"> · {{ item.tokenEstimate }} tok</template>
                </span>
                <span v-if="can('chat.use')" class="session-actions" @click.stop>
                  <el-button text size="small" :icon="Edit" title="重命名" @click="renameSession(item)" />
                  <el-button text size="small" type="danger" :icon="Delete" title="删除" @click="deleteSession(item)" />
                </span>
              </div>
            </div>
          </template>
          <div v-if="!filteredSessions.length" class="session-empty">
            {{ sessions.length ? '没有匹配的会话' : '暂无历史会话' }}
          </div>
        </div>
        <div class="sidebar-foot-note">
          能力、运行统计与检查点在右侧面板
        </div>
      </aside>

      <main v-if="isChatPage" class="chat-panel">
        <div class="chat-head">
          <el-icon><ChatDotRound /></el-icon>
          <span class="chat-head-title">{{ currentTitle }}</span>
          <span v-if="session" class="chat-head-sub">{{ session.messageCount }} 条</span>
          <span v-if="sessionLoading" class="chat-head-loading">加载中…</span>
          <span class="top-spacer" />
          <span v-if="running" class="chat-head-live">
            <el-icon class="is-loading"><Clock /></el-icon>
            运行中 · 迭代 {{ stats.iterations }} · 工具 {{ stats.toolCalls }}
          </span>
          <span v-else-if="!online" class="chat-head-offline">连接已断开</span>
        </div>

        <div ref="chatScroll" class="chat-scroll" @scroll="onScroll">
          <div class="chat-column">
            <div v-if="!timeline.length" class="empty-state">
              <el-icon :size="42" color="#6d7cff"><MagicStick /></el-icon>
              <h2>开始一次智能体运行</h2>
              <p>
                当前档案 <b>{{ agentName }}</b>，
                可用工具 {{ meta?.tools.length || 0 }} 个、技能 {{ meta?.skills.length || 0 }} 个。
                输入问题后，思考过程、工具调用、审批与流式输出会实时展示在这里。
              </p>
              <div class="quick-prompts">
                <el-button size="small" @click="quickPrompt('请介绍你的能力与当前可用工具')">介绍能力</el-button>
                <el-button size="small" @click="quickPrompt('现在几点了？')">查看时间</el-button>
                <el-button size="small" @click="quickPrompt('列出工作目录的文件')">列目录</el-button>
                <el-button size="small" @click="quickPrompt('用表格对比三种排序算法的时间复杂度')">Markdown 表格</el-button>
              </div>
              <div class="empty-hints">
                <span>Enter 发送</span>
                <span>Shift + Enter 换行</span>
                <span v-if="imagesSupported">支持粘贴图片</span>
                <span>运行统计与检查点在右侧面板</span>
              </div>
            </div>

            <template v-for="group in timelineGroups" :key="group.id">
              <ToolTimeline
                v-if="group.kind === 'tools'"
                :items="group.items || []"
                :default-open="!chatUi.collapseToolDetails"
              />
              <template v-else-if="group.item">
                <ChatMessage
                  v-if="group.item.type === 'user' || group.item.type === 'assistant'"
                  :item="group.item" :show-reasoning="showReasoning"
                  :live="isLiveItem(group.item)"
                  @toggle-reasoning="toggleReasoning(group.item)"
                />
                <button
                  v-else-if="group.item.type === 'run' && group.item.run && chatUi.showRunStats"
                  type="button" class="run-footer" :class="group.item.run.status"
                  title="在右侧面板查看本轮运行统计"
                  @click="openPanel('stats')"
                >
                  <el-icon><Clock /></el-icon>
                  <span class="run-footer-title">本轮运行</span>
                  <span class="run-footer-meta">
                    迭代 {{ group.item.run.iterations }} · 工具 {{ group.item.run.toolCalls }} ·
                    {{ formatDurationMs(group.item.run.durationMs) }}
                  </span>
                  <span class="run-footer-status">{{ runStatusText(group.item.run) }}</span>
                  <span class="run-footer-link">详情</span>
                </button>
                <div v-else-if="group.item.type === 'system'" class="note" :class="group.item.noteKind">
                  {{ group.item.text }}
                </div>
              </template>
            </template>
          </div>
        </div>

        <button v-if="showJump" type="button" class="jump-bottom" @click="scrollToBottom">
          <el-icon><ArrowDown /></el-icon>
          回到底部
          <span v-if="pendingNewCount" class="jump-dot">新内容</span>
        </button>

        <ChatComposer
          v-model="input"
          v-model:injection="injection"
          :running="running"
          :can-use="can('chat.use')"
          :can-send="canSend"
          :images-supported="imagesSupported"
          :multimodal="multimodal"
          :pending-images="pendingImages"
          :image-error="imageError"
          :commands="commands"
          @send="send"
          @stop="stop"
          @inject="inject"
          @files="addFiles"
          @remove-image="removeImage"
          @image-unsupported="pickImages"
        />
      </main>

      <div v-if="isChatPage && rightPanelOpen" class="panel-backdrop" @click="rightPanelOpen = false" />
      <ChatRightPanel
        v-if="isChatPage" v-show="rightPanelOpen" ref="panelRef"
        :tab="rightPanelTab"
        :meta="meta"
        :session="session"
        :timeline="timeline"
        :stats="stats"
        :running="running"
        :agent-id="currentAgent"
        :background-tasks="backgroundTasks"
        :background-tasks-error="backgroundTasksError"
        :show-run-stats="chatUi.showRunStats"
        :show-token-usage="chatUi.showTokenUsage"
        @update:tab="(value: string) => rightPanelTab = value"
        @close="rightPanelOpen = false"
        @rollback="rollbackSession"
        @refresh-tasks="refreshBackgroundTasks"
        @open-task="openBackgroundTask"
        @cancel-task="cancelBackgroundTask"
      />

      <section v-if="!isChatPage" class="page-area">
        <ConfigCenter
          v-if="currentPage?.component === 'config'" inline :model-value="true" :tab="configTab"
          :models="models" @changed="handleConfigChanged"
        />
        <UserAdmin v-else-if="currentPage?.component === 'users'" inline :model-value="true" @changed="refreshSessions" />
        <MenuAdmin v-else-if="currentPage?.component === 'menus'" />
        <RoleAdmin v-else-if="currentPage?.component === 'roles'" inline :model-value="true" />
        <ProfileView v-else-if="currentPage?.component === 'profile'" inline :model-value="true" />
        <SystemView v-else-if="currentPage?.component === 'maintenance'" inline :model-value="true" />
        <LogCenterView v-else-if="currentPage?.component === 'logs'" inline :model-value="true" />
        <div v-else class="empty-page">
          <p>当前账号没有可访问的页面，请联系管理员分配角色。</p>
          <el-button @click="onUserCommand('logout')">退出登录</el-button>
        </div>
      </section>
    </div>

    <el-dialog
      :model-value="Boolean(activeApproval)" width="min(620px, 92vw)"
      :show-close="false" :close-on-click-modal="false" :close-on-press-escape="false"
      title="工具调用需要审批"
    >
      <template v-if="activeApproval">
        <div style="display: flex; gap: 8px; align-items: center; margin-bottom: 10px">
          <el-icon color="#fbbf24"><Warning /></el-icon>
          <b style="font-family: var(--mono)">{{ activeApproval.name }}</b>
          <el-tag size="small">{{ activeApproval.category }}</el-tag>
          <span class="approval-timer" style="margin-left: auto">
            {{ activeApproval.timeoutSeconds }}s 内未处理将自动拒绝
          </span>
        </div>
        <div v-if="approvalQueue.length > 1" class="approval-timer" style="margin-bottom: 8px">
          队列中还有 {{ approvalQueue.length - 1 }} 个待审批调用
        </div>
        <pre class="approval-args">{{ approvalArgs }}</pre>
      </template>
      <template #footer>
        <el-button :disabled="!can('chat.approve')" @click="decideApproval(false, false)">拒绝</el-button>
        <el-button :disabled="!can('chat.approve')" @click="decideApproval(false, true)">总是拒绝</el-button>
        <el-button :disabled="!can('chat.approve')" @click="decideApproval(true, true)">总是允许</el-button>
        <el-button type="primary" :disabled="!can('chat.approve')" @click="decideApproval(true, false)">允许</el-button>
      </template>
    </el-dialog>
    <el-dialog
      :model-value="Boolean(backgroundTaskDetail)" width="min(720px, 94vw)" title="后台任务"
      @close="backgroundTaskDetail = null"
    >
      <template v-if="backgroundTaskDetail">
        <div class="bg-detail-head">
          <b>{{ backgroundTaskDetail.title }}</b>
          <el-tag size="small" :type="backgroundStatusType[backgroundTaskDetail.status] || 'info'">
            {{ backgroundStatusText[backgroundTaskDetail.status] || backgroundTaskDetail.status }}
          </el-tag>
          <span class="approval-timer">
            {{ backgroundTaskDetail.agentId || 'default' }} · 深度 {{ backgroundTaskDetail.depth }}
            · {{ backgroundTaskDetail.durationMs || 0 }} ms
          </span>
        </div>
        <div class="bg-section-title">任务提示</div>
        <pre class="approval-args">{{ backgroundTaskDetail.prompt }}</pre>
        <template v-if="backgroundTaskDetail.error">
          <div class="bg-section-title">错误</div>
          <pre class="approval-args">{{ backgroundTaskDetail.error }}</pre>
        </template>
        <template v-if="backgroundTaskDetail.result">
          <div class="bg-section-title">结果</div>
          <pre class="approval-args">{{ backgroundTaskDetail.result }}</pre>
        </template>
      </template>
      <template #footer>
        <el-button
          v-if="backgroundTaskDetail && (backgroundTaskDetail.status === 'queued' || backgroundTaskDetail.status === 'running')"
          type="danger" plain @click="cancelBackgroundTask(backgroundTaskDetail)"
        >取消任务</el-button>
        <el-button type="primary" @click="backgroundTaskDetail = null">关闭</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<style scoped>
.bg-panel {
  margin-top: 10px;
  border-top: 1px solid rgba(148, 163, 184, 0.18);
  padding-top: 8px;
}
.bg-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  font-size: 12px;
  color: var(--muted);
  margin-bottom: 4px;
}
.bg-item {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 4px 6px;
  border-radius: 6px;
  cursor: pointer;
}
.bg-item:hover { background: rgba(109, 124, 255, 0.12); }
.bg-empty {
  font-size: 11px;
  color: var(--muted);
  padding: 4px 6px;
}
.bg-name {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 12px;
}
.bg-detail-head {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-bottom: 10px;
  flex-wrap: wrap;
}
.bg-section-title {
  font-size: 12px;
  color: var(--muted);
  margin: 10px 0 4px;
}
/* 斜杠命令与输入区样式在 styles.css 全局维护（组件内 DOM 需要全局作用域）。 */
</style>
