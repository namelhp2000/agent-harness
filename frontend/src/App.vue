<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowDown, Bell, ChatDotRound, Clock, Close, Connection, Delete, Edit, Expand, Fold, Grid, MagicStick, Menu,
  Plus, QuestionFilled, Refresh, Search, User, Warning,
} from '@element-plus/icons-vue'
import { api, ApiError, refreshAccessToken } from './api'
import { ensureDicts } from './dicts'
import { auth, can, canAny, logout } from './auth'
import { iconOf } from './icons'
import { buildRoutes, firstRoute, parseHash, resolveRoute, type RouteRecord } from './router'
import {
  clearTabs, loadTabs, moveTabTo, neighborKey, normalizeTabs, saveTabs, stepTab, tabOfRoute, type TabItem,
} from './tabs'
import { getToken } from './token'
import type {
  AgentProfile, ApprovalRequest, BackgroundTask, ChatImage, ElicitationOption, ElicitationPrompt, ElicitationQuestion,
  ElicitationType, MenuNode, Meta, RunStats, SessionDetail, SessionSummary, SlashCommand, TimelineGroup, TimelineItem,
  UserInputAnswer,
} from './types'
import ChatMessage from './components/ChatMessage.vue'
import ChatComposer from './components/ChatComposer.vue'
import ToolTimeline from './components/ToolTimeline.vue'
import VirtualTimeline from './components/VirtualTimeline.vue'
import ChatRightPanel from './components/ChatRightPanel.vue'
import NotificationDrawer from './components/NotificationDrawer.vue'
import ThemeToggle from './components/ThemeToggle.vue'
import TabBar from './components/TabBar.vue'
import PageHost from './components/PageHost.vue'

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
/** 浏览器式页签：顺序即显示顺序，固定页签始终在前。 */
const tabs = ref<TabItem[]>([])
const activeKey = ref('')
/** 已挂载过的页签（懒挂载）：只渲染访问过的页面，未打开的页面不发请求。 */
const mountedKeys = ref<string[]>([])
/** 刷新计数：变化时页面宿主任命新 key，实现“刷新当前页签”。 */
const tabEpochs = ref<Record<string, number>>({})
const pageAreaRef = ref<HTMLElement | null>(null)
/** 每个页签的纵向滚动位置（共用一个 page-area 滚动容器）。 */
const tabScroll = new Map<string, number>()
/** 页签栏隐藏断点（单页模式）；与导航抽屉的 720px 断点解耦。 */
const TAB_BAR_MIN_WIDTH = 768
const tabsHidden = ref(typeof window !== 'undefined' && window.innerWidth < TAB_BAR_MIN_WIDTH)
const approvalQueue = ref<ApprovalRequest[]>([])
const elicitationQueue = ref<ElicitationPrompt[]>([])

/** 单题草稿：选中的选项、自由文本、「其他」状态与逐题错误。 */
interface ElicitDraft {
  selected: string[]
  answer: string
  other: boolean
  otherText: string
  error: string
}
const elicitDrafts = ref<Record<string, ElicitDraft>>({})
const elicitationSubmitting = ref(false)
const elicitationError = ref('')
const elicitCard = ref<HTMLElement | null>(null)
const elicitTick = ref(Date.now())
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
const MENU_COLLAPSE_KEY = 'ah.menu.collapsed'
const menuCollapsed = ref(typeof window !== 'undefined' && window.localStorage.getItem(MENU_COLLAPSE_KEY) === '1')
const menuDrawerOpen = ref(false)
const viewportWidth = ref(typeof window === 'undefined' ? 1280 : window.innerWidth)
const flyoutCode = ref('')
const flyoutStyle = ref<Record<string, string>>({})
let flyoutAnchor: HTMLElement | null = null
let flyoutCloseTimer: number | null = null
const rightPanelOpen = ref(false)
const rightPanelTab = ref('tools')
const panelRef = ref<{ refreshCheckpoints: () => void } | null>(null)
const sessionLoading = ref(false)
const online = ref(typeof navigator === 'undefined' ? true : navigator.onLine)
const showJump = ref(false)
const pendingNewCount = ref(0)
const notificationOpen = ref(false)
const unreadCount = ref(0)
let backgroundTimer: number | null = null
let elicitTimer: number | null = null
let unreadTimer: number | null = null

let assistantDraft: string | null = null
/** 最近一次用户输入：断流/失败时用于“重试本轮”，避免用户重新输入。 */
const retryText = ref('')
let abortController: AbortController | null = null
let sequence = 0
let runStartedAt = 0
let liveRunId: string | null = null
/** 本轮是否已经收到终态事件；SSE 被中断时用于补齐终态，避免工具卡永远停在“运行中”。 */
let runSettled = false
/** 最近一次 SSE 事件时间；用于空闲超时检测（45s 无任何事件视为断流）。 */
let lastStreamEventAt = 0
let streamTimedOut = false
const nowId = (prefix: string) => `${prefix}-${Date.now()}-${sequence++}`

/** 审批卡片：本轮运行中才展示，避免取消/断流后残留的审批请求继续弹窗。 */
const activeApproval = computed(() => (running.value ? approvalQueue.value[0] : undefined))
/** 反问卡片：一次只展示一个，按到达顺序排队。 */
const activeElicitation = computed(() => elicitationQueue.value[0])
/** 当前卡片的题目列表（1-5 题）。 */
const activeQuestions = computed<ElicitationQuestion[]>(() => activeElicitation.value?.questions || [])
/** 剩余秒数：以服务端创建时间为准，刷新后不会重置倒计时（超时仍由后端判定）。 */
const elicitationRemaining = computed(() => {
  const prompt = activeElicitation.value
  if (!prompt) return 0
  const elapsed = Math.floor((elicitTick.value - prompt.receivedAt) / 1000)
  return Math.min(prompt.timeoutSeconds, Math.max(0, prompt.timeoutSeconds - elapsed))
})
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
  approvalKeyboardShortcuts: true,
  streamIdleTimeoutSeconds: 45,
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

/**
 * 长历史使用变高虚拟列表（VirtualTimeline）：只渲染视口附近的消息组，
 * 测量高度后做前缀和定位，2000+ 条仍保持常量级 DOM。
 */
const virtualRef = ref<{
  scrollToBottom: () => Promise<void>
  scrollToIndex: (index: number) => Promise<void>
  scrollToKey: (id: string) => void
} | null>(null)

/** 会话内查找：只在已加载的时间线里按纯文本匹配，定位到消息组。 */
const findOpen = ref(false)
const findText = ref('')
const findCursor = ref(-1)
const findMatches = computed<TimelineGroup[]>(() => {
  const keyword = findText.value.trim().toLowerCase()
  if (!keyword) return []
  return timelineGroups.value.filter((group) => {
    if (group.kind === 'tools') {
      return (group.items || []).some((item) =>
        `${item.name || ''} ${item.arguments || ''} ${item.result || ''}`.toLowerCase().includes(keyword))
    }
    const item = group.item
    return Boolean(item && `${item.text || ''} ${item.reasoning || ''} ${item.name || ''}`
      .toLowerCase().includes(keyword))
  })
})

/** 分支：编辑重发/切换前的历史快照，切回时恢复消息与工具卡。 */
const branches = computed(() => session.value?.branches || [])
const branchBusy = ref(false)
const selectedBranchId = ref('')

/** 审批键盘：数字键只选中，Enter 二次确认，Esc 取消；默认不选中，避免 Enter 误放行。 */
const approvalKeyIndex = ref(-1)
const approvalArmed = ref(false)
const approvalHint = ref('')
let approvalArmTimer: number | null = null
const approvalOptions = [
  { label: '拒绝', approved: false, always: false },
  { label: '本会话总是拒绝', approved: false, always: true },
  { label: '本会话总是允许', approved: true, always: true },
  { label: '允许', approved: true, always: false },
]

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

/** 读屏播报：只在运行状态变化时更新，避免每个分片都触发一次朗读。 */
const liveAnnouncement = computed(() => {
  if (activeApproval.value) return '有工具调用等待审批'
  if (activeElicitation.value) return '需要你补充信息'
  if (running.value) return `正在生成回复，已调用工具 ${stats.value.toolCalls} 次`
  return timeline.value.length ? '本轮运行已完成' : ''
})

const agentName = computed(() => meta.value?.agentName || currentAgent.value)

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

/** 视口断点：>1024 桌面，721–1024 平板自动折叠，≤720 抽屉导航。 */
const isMobileViewport = computed(() => viewportWidth.value <= 720)
const isTabletViewport = computed(() => viewportWidth.value > 720 && viewportWidth.value <= 1024)
/** 平板强制折叠；桌面沿用用户持久化偏好；手机抽屉始终展示完整名称。 */
const railCollapsed = computed(() => !isMobileViewport.value && (isTabletViewport.value || menuCollapsed.value))
const flyoutGroup = computed(() => navGroups.value.find((group) => group.node.code === flyoutCode.value) || null)
const menuToggleTitle = computed(() => {
  if (isMobileViewport.value) return menuDrawerOpen.value ? '关闭导航' : '打开导航'
  return railCollapsed.value ? '展开导航' : '折叠导航'
})

function groupActive(group: { node: MenuNode; pages: MenuNode[] }) {
  return group.node.code === currentPage.value?.code || group.pages.some((page) => page.code === currentPage.value?.code)
}

function persistMenuCollapsed() {
  try {
    window.localStorage.setItem(MENU_COLLAPSE_KEY, menuCollapsed.value ? '1' : '0')
  } catch {
    // 隐私模式等场景忽略持久化失败，折叠状态仍在当前会话生效。
  }
}

function toggleMenu() {
  if (isMobileViewport.value) {
    menuDrawerOpen.value = !menuDrawerOpen.value
    if (menuDrawerOpen.value) sidebarOpen.value = false
    closeMenuFlyout()
    return
  }
  if (isTabletViewport.value) return
  menuCollapsed.value = !menuCollapsed.value
  persistMenuCollapsed()
  closeMenuFlyout()
}

function closeMenuDrawer() {
  menuDrawerOpen.value = false
}

/** 子菜单浮层用 fixed 定位 + Teleport 到 body，避免被滚动容器裁剪。 */
function positionMenuFlyout() {
  if (!flyoutAnchor || !flyoutCode.value) return
  const rect = flyoutAnchor.getBoundingClientRect()
  const railRect = document.querySelector('.menu-rail')?.getBoundingClientRect()
  const itemCount = flyoutGroup.value?.pages.length || 0
  const estimatedHeight = Math.min(360, 50 + itemCount * 36)
  const top = Math.max(8, Math.min(rect.top, window.innerHeight - estimatedHeight - 12))
  const left = (railRect?.right ?? rect.right) + 8
  flyoutStyle.value = { top: `${Math.round(top)}px`, left: `${Math.round(left)}px` }
}

function openMenuFlyout(group: { node: MenuNode; pages: MenuNode[] }, event?: Event) {
  if (!railCollapsed.value || group.node.type !== 'directory') return
  if (event?.currentTarget instanceof HTMLElement) flyoutAnchor = event.currentTarget
  flyoutCode.value = group.node.code
  cancelFlyoutClose()
  positionMenuFlyout()
}

function toggleMenuFlyout(group: { node: MenuNode; pages: MenuNode[] }, event: Event) {
  if (flyoutCode.value === group.node.code) {
    closeMenuFlyout()
    return
  }
  openMenuFlyout(group, event)
}

function closeMenuFlyout() {
  flyoutCode.value = ''
  flyoutAnchor = null
  cancelFlyoutClose()
}

function cancelFlyoutClose() {
  if (flyoutCloseTimer !== null) {
    window.clearTimeout(flyoutCloseTimer)
    flyoutCloseTimer = null
  }
}

function scheduleFlyoutClose() {
  cancelFlyoutClose()
  flyoutCloseTimer = window.setTimeout(() => closeMenuFlyout(), 160)
}

function onMenuScroll() {
  if (flyoutCode.value) positionMenuFlyout()
}

function onDocumentPointerDown(event: PointerEvent) {
  if (!flyoutCode.value) return
  const target = event.target as Element | null
  if (target?.closest('.rail-flyout') || target?.closest('.rail-directory')) return
  closeMenuFlyout()
}

function onViewportResize() {
  viewportWidth.value = window.innerWidth
  tabsHidden.value = window.innerWidth < TAB_BAR_MIN_WIDTH
  if (!isMobileViewport.value) menuDrawerOpen.value = false
  if (!railCollapsed.value) closeMenuFlyout()
  else if (flyoutCode.value) positionMenuFlyout()
}

const routes = computed(() => buildRoutes())
const activeTab = computed(() => tabs.value.find((tab) => tab.key === activeKey.value) || null)
/** 当前激活页签的稳定路由标识（不含 query）。 */
const routePath = computed(() => activeTab.value?.key || '')
const currentRoute = computed(() => routes.value.find((item) => item.path === routePath.value) || null)
const currentPage = computed(() => currentRoute.value?.page || null)
const isChatPage = computed(() => currentPage.value
  ? currentPage.value.component === 'chat'
  : routes.value.length > 0)

/** 页面宿主需要的已挂载页签（排除对话页，对话页内联在 App 中常驻）。 */
const hostTabs = computed(() => tabs.value.filter((tab) => mountedKeys.value.includes(tab.key)))

// 菜单/角色/用户授权变化后，后端下发的菜单树会更新；这里先丢弃无权限页签，
// 再重新跑一次路由守卫，让侧边栏、路由表与当前页面立即按新权限生效（无权限页面自动回退）。
watch(() => auth.menuTree, () => {
  if (!auth.token) return
  pruneTabs()
  syncTabMeta()
  applyRoute()
})

// 手机抽屉在路由变化（含浏览器前进/后退）后自动关闭。
watch(routePath, () => {
  if (isMobileViewport.value) menuDrawerOpen.value = false
  closeMenuFlyout()
})

// 页签切换：懒挂载 + 恢复各自滚动位置；对话页是常驻 DOM，滚动位置天然保留。
watch(activeKey, async (next, previous) => {
  if (next && !mountedKeys.value.includes(next)) mountedKeys.value = [...mountedKeys.value, next]
  const element = pageAreaRef.value
  if (element) {
    if (previous) tabScroll.set(previous, element.scrollTop)
    await nextTick()
    element.scrollTop = tabScroll.get(next) || 0
  }
  // 对话页从隐藏恢复时，若原本跟随底部则重新贴底（隐藏期间 clientHeight 为 0）。
  if (next === '/chat' && autoScroll.value) {
    await nextTick()
    await virtualRef.value?.scrollToBottom()
  }
})

// 页签状态持久化：按用户隔离，登录后恢复、显式退出时清除。
watch([tabs, activeKey], () => {
  if (!auth.token) return
  if (!auth.ready) return
  saveTabs(userTag(), { tabs: tabs.value, activeKey: activeKey.value })
}, { deep: true })

function userTag() {
  return auth.user?.username || 'anonymous'
}

/** 恢复上次的页签；权限过滤在 restoreTabs 内完成，无权限的页签直接丢弃。 */
function restoreTabState() {
  const state = loadTabs(userTag(), routes.value)
  tabs.value = state.tabs
  activeKey.value = state.activeKey
  mountedKeys.value = state.activeKey && state.activeKey !== '/chat' ? [state.activeKey] : ['/chat']
}

/** 权限变化后丢弃不可访问的页签；当前页签被丢弃时回退到可用页。 */
function pruneTabs() {
  const allowed = new Set(routes.value.map((route) => route.path))
  const next = tabs.value.filter((tab) => allowed.has(tab.key))
  if (next.length === tabs.value.length) return
  const activeRemoved = !allowed.has(activeKey.value)
  tabs.value = next
  mountedKeys.value = mountedKeys.value.filter((key) => allowed.has(key))
  if (activeRemoved) activeKey.value = next[0]?.key || ''
}

/**
 * 菜单被改名或换图标后，已打开页签的标题/图标同步为最新菜单定义，
 * 避免页签停留在打开时的旧图标（权限过滤仍由 pruneTabs 负责）。
 */
function syncTabMeta() {
  const byPath = new Map(routes.value.map((route) => [route.path, route]))
  let changed = false
  const next = tabs.value.map((tab) => {
    const route = byPath.get(tab.key)
    if (!route) return tab
    const title = route.page.name
    const icon = route.page.icon || ''
    if (title === tab.title && icon === tab.icon) return tab
    changed = true
    return { ...tab, title, icon }
  })
  if (changed) tabs.value = next
}

/**
 * 刷新/关标签页（非 bfcache）时中断在飞的对话流。
 * 浏览器本来也会断，但显式 abort 能让请求立即结束：代理侧不会在响应已关闭后继续向后端转发，
 * 后端也能马上收到 RequestAborted 取消本轮 Agent（避免白跑一轮模型调用）。
 */
function onPageHide(event: PageTransitionEvent) {
  if (event.persisted) return
  abortController?.abort()
}

onMounted(async () => {
  viewportWidth.value = window.innerWidth
  tabsHidden.value = window.innerWidth < TAB_BAR_MIN_WIDTH
  window.addEventListener('pagehide', onPageHide)
  window.addEventListener('hashchange', applyRoute)
  window.addEventListener('online', onOnline)
  window.addEventListener('offline', onOffline)
  window.addEventListener('keydown', onGlobalKeydown)
  window.addEventListener('focus', onWindowFocus)
  window.addEventListener('resize', onViewportResize)
  window.addEventListener('scroll', onMenuScroll, true)
  document.addEventListener('pointerdown', onDocumentPointerDown)
  // 1024/1280 等较窄桌面默认收起会话栏，让正文保持接近 760-880px 的阅读宽度。
  sidebarCollapsed.value = window.innerWidth < 1100
  restoreTabState()
  applyRoute()
  void refreshUnread()
  // 字典：登录后拉取一次启用中的类型/项，状态标签与树形选择复用同一份数据。
  void ensureDicts()
  unreadTimer = window.setInterval(refreshUnread, 30000)
  if (can('chat.use')) {
    await Promise.all([loadAgents(), refreshSessions()])
    await loadMeta()
    await refreshBackgroundTasks()
    backgroundTimer = window.setInterval(refreshBackgroundTasks, 4000)
    elicitTimer = window.setInterval(() => { elicitTick.value = Date.now() }, 1000)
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
  window.removeEventListener('pagehide', onPageHide)
  window.removeEventListener('hashchange', applyRoute)
  window.removeEventListener('online', onOnline)
  window.removeEventListener('offline', onOffline)
  window.removeEventListener('keydown', onGlobalKeydown)
  window.removeEventListener('focus', onWindowFocus)
  window.removeEventListener('resize', onViewportResize)
  window.removeEventListener('scroll', onMenuScroll, true)
  document.removeEventListener('pointerdown', onDocumentPointerDown)
  if (flyoutCloseTimer !== null) window.clearTimeout(flyoutCloseTimer)
  if (backgroundTimer !== null) window.clearInterval(backgroundTimer)
  if (elicitTimer !== null) window.clearInterval(elicitTimer)
  if (unreadTimer !== null) window.clearInterval(unreadTimer)
})

function onOnline() {
  online.value = true
  ElMessage.success('网络已恢复')
}

function onWindowFocus() {
  void refreshUnread()
}

/** 未读计数：页面 focus 与 30 秒轮询刷新，不引入 WebSocket。 */
async function refreshUnread() {
  if (!auth.token) return
  try {
    const result = await api.notificationUnread()
    unreadCount.value = result.unread || 0
  } catch {
    // 计数失败不打扰用户，页面内通知抽屉会给出具体错误。
  }
}

function openNotifications() {
  notificationOpen.value = true
}

/** 首页最近会话：先切到对话页，再恢复该会话。 */
function continueSessionFromHome(id: string) {
  if (location.hash === '#/chat') {
    void openSession(id)
    return
  }

  location.hash = '#/chat'
  window.setTimeout(() => { void openSession(id) }, 0)
}

function onOffline() {
  online.value = false
  ElMessage.warning('网络已断开，流式输出可能中断')
}

/** Esc 优先关闭覆盖层（审批弹窗打开时由审批键盘处理）。 */
function onGlobalKeydown(event: KeyboardEvent) {
  if (handleApprovalKey(event)) return
  if (event.key !== 'Escape' || activeApproval.value) return
  if (flyoutCode.value) {
    closeMenuFlyout()
    return
  }
  if (menuDrawerOpen.value) {
    menuDrawerOpen.value = false
    return
  }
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

/**
 * Hash 路由守卫：路由表来自后端菜单树，未授权的路径不在表中。
 * 命中路由时确保页签存在并激活；同一路径重复点击只激活、不新开页签。
 */
function applyRoute() {
  // 登出后组件已卸载，残留的 hashchange 监听不应再改写地址或弹权限提示。
  if (!auth.token) return

  const parsed = parseHash(location.hash)
  const matched = resolveRoute(location.hash)
  if (!matched) {
    // 无效/无权限地址：优先回到当前页签，其次第一个页签，最后菜单里的第一个页面。
    const fallbackTab = activeTab.value || tabs.value[0] || null
    if (fallbackTab) {
      if (location.hash && location.hash !== '#/' && location.hash !== '#') {
        ElMessage.warning('当前账号没有访问该页面的权限')
      }
      if (location.hash !== `#${fallbackTab.path}`) location.hash = `#${fallbackTab.path}`
      else activateKey(fallbackTab.key)
      return
    }
    const fallback = firstRoute()
    if (!fallback) return
    if (location.hash && location.hash !== '#/' && location.hash !== '#') {
      ElMessage.warning('当前账号没有访问该页面的权限')
    }
    location.hash = `#${fallback.path}`
    return
  }

  ensureTab(matched, parsed.full || matched.path)
  activateKey(matched.path)
}

/** 页签点击：写回地址栏，保持深链、刷新与前进/后退和页签一致。 */
function activateTab(key: string) {
  const tab = tabs.value.find((item) => item.key === key)
  if (!tab) return
  if (location.hash === `#${tab.path}`) applyRoute()
  else location.hash = `#${tab.path}`
}

/** 激活页签并保证其已挂载；query 变化只更新 path，不新开页签。 */
function activateKey(key: string) {
  if (!mountedKeys.value.includes(key)) mountedKeys.value = [...mountedKeys.value, key]
  if (activeKey.value !== key) activeKey.value = key
}

/** 新页签插在当前页签右侧（固定页签之后），与浏览器习惯一致。 */
function ensureTab(route: RouteRecord, fullPath: string) {
  const existing = tabs.value.find((tab) => tab.key === route.path)
  if (existing) {
    if (fullPath && existing.path !== fullPath) existing.path = fullPath
    return
  }
  const tab = tabOfRoute(route, fullPath)
  const pinnedCount = tabs.value.filter((item) => item.pinned).length
  const activeIndex = tabs.value.findIndex((item) => item.key === activeKey.value)
  const insertAt = activeIndex >= 0 ? Math.max(activeIndex + 1, pinnedCount) : tabs.value.length
  tabs.value.splice(insertAt, 0, tab)
}

function navigate(path: string) {
  // 移动端抽屉导航：选中后立即关闭，避免遮住目标页面。
  menuDrawerOpen.value = false
  closeMenuFlyout()
  if (location.hash === `#${path}`) applyRoute()
  else location.hash = `#${path}`
}

/** 关闭一批页签（跳过固定页签）；当前页签被关闭时按“左侧优先，其次右侧，最后首页”落点。 */
function closeTabs(keys: string[]) {
  const set = new Set(keys.filter((key) => {
    const tab = tabs.value.find((item) => item.key === key)
    return Boolean(tab && !tab.pinned)
  }))
  if (!set.size) return

  const previous = tabs.value
  const activeIndex = previous.findIndex((tab) => tab.key === activeKey.value)
  const remaining = previous.filter((tab) => !set.has(tab.key))
  tabs.value = remaining
  mountedKeys.value = mountedKeys.value.filter((key) => !set.has(key))
  const epochs = { ...tabEpochs.value }
  for (const key of set) {
    delete epochs[key]
    tabScroll.delete(key)
  }
  tabEpochs.value = epochs

  if (!remaining.length) {
    const fallback = firstRoute()
    if (fallback) location.hash = `#${fallback.path}`
    else activeKey.value = ''
    return
  }
  if (!set.has(activeKey.value)) return

  let target: TabItem | null = null
  for (let index = activeIndex - 1; index >= 0; index -= 1) {
    if (!set.has(previous[index].key)) { target = previous[index]; break }
  }
  if (!target) {
    for (let index = activeIndex + 1; index < previous.length; index += 1) {
      if (!set.has(previous[index].key)) { target = previous[index]; break }
    }
  }
  target = target || remaining[0]
  activeKey.value = target.key
  if (location.hash !== `#${target.path}`) location.hash = `#${target.path}`
}

function closeTab(key: string) {
  const tab = tabs.value.find((item) => item.key === key)
  if (!tab) return
  if (tab.pinned) {
    ElMessage.info('已固定的页签不能关闭，请先在右键菜单取消固定')
    return
  }
  closeTabs([key])
}

function closeSide(key: string, side: 'left' | 'right') {
  const index = tabs.value.findIndex((tab) => tab.key === key)
  if (index < 0) return
  const keys = tabs.value
    .filter((tab, position) => !tab.pinned && (side === 'left' ? position < index : position > index))
    .map((tab) => tab.key)
  closeTabs(keys)
}

function closeOthers(key: string) {
  closeTabs(tabs.value.filter((tab) => tab.key !== key && !tab.pinned).map((tab) => tab.key))
}

function closeAllTabs() {
  closeTabs(tabs.value.filter((tab) => !tab.pinned).map((tab) => tab.key))
}

function togglePin(key: string, pinned: boolean) {
  const tab = tabs.value.find((item) => item.key === key)
  if (!tab || tab.pinned === pinned) return
  tab.pinned = pinned
  tabs.value = normalizeTabs(tabs.value)
  ElMessage.success(pinned ? `已固定「${tab.title}」` : `已取消固定「${tab.title}」`)
}

function moveTab(fromKey: string, toKey: string, before: boolean) {
  const next = moveTabTo(tabs.value, fromKey, toKey, before)
  if (next !== tabs.value) tabs.value = next
}

function stepTabOrder(key: string, delta: number) {
  const next = stepTab(tabs.value, key, delta)
  if (next !== tabs.value) tabs.value = next
}

/** 刷新当前页签：普通页面重建组件；对话页保留 SSE，只刷新元数据与当前会话。 */
function refreshTab(key: string) {
  const tab = tabs.value.find((item) => item.key === key)
  if (!tab) return
  if (tab.key === '/chat') {
    if (running.value) {
      ElMessage.warning('对话运行中，暂不刷新页签')
      return
    }
    void loadMeta()
    void refreshSessions()
    if (session.value) void openSession(session.value.sessionId)
    ElMessage.success('对话页签已刷新')
    return
  }
  tabEpochs.value = { ...tabEpochs.value, [key]: (tabEpochs.value[key] || 0) + 1 }
  ElMessage.success(`已刷新「${tab.title}」`)
}

async function onUserCommand(command: string) {
  if (command === 'profile') {
    navigate('/profile')
  } else if (command === 'logout') {
    menuDrawerOpen.value = false
    closeMenuFlyout()
    sidebarOpen.value = false
    // 显式退出：清除当前用户的页签记忆，避免换账号后串用。
    // 先记录用户名（logout 会重置 auth.user），退出完成后再删除存储，避免保存监听把空状态写回。
    const tag = userTag()
    tabs.value = []
    activeKey.value = ''
    mountedKeys.value = []
    tabScroll.clear()
    await logout()
    clearTabs(tag)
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
    elicitationQueue.value = []
    elicitDrafts.value = {}
    elicitationError.value = ''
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
    selectedBranchId.value = ''
    closeFind()
    liveRunId = null
    // 切换会话时先清空上一会话的问题卡片，避免把 A 会话的卡片显示在 B 会话上。
    elicitationQueue.value = []
    restoreElicitation(detail)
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
    index: item.index == null ? undefined : Number(item.index),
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
    elicitationQueue.value = []
    elicitDrafts.value = {}
    elicitationError.value = ''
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
  if (message) retryText.value = message
  timeline.value.push({ id: nowId('user'), type: 'user', text: message, images: images.length ? images : undefined })
  assistantDraft = null
  liveRunId = null
  runSettled = false
  runStartedAt = Date.now()
  running.value = true
  autoScroll.value = true
  stats.value = { iterations: 0, toolCalls: 0, durationMs: 0, input: 0, output: 0, contextTokens: 0, contextBudget: 0 }
  abortController = new AbortController()
  streamTimedOut = false
  lastStreamEventAt = Date.now()
  // 空闲超时：代理/网络断流后 fetch 流可能永久悬挂，超过配置秒数无任何数据即中止并进入终态核对。
  // 服务端每 5s 会发 `: ping` 心跳（见 SseWriter），只要连接健康就一定会有字节到达；
  // 等待用户审批/回答期间不计空闲，避免“用户思考超过 45s”被误判为断流并取消本轮。
  const idleSeconds = Math.max(2, chatUi.value.streamIdleTimeoutSeconds || 45)
  const waitingForUser = () => approvalQueue.value.length > 0 || elicitationQueue.value.length > 0
  const idleTimer = window.setInterval(() => {
    if (waitingForUser()) {
      lastStreamEventAt = Date.now()
      return
    }
    if (Date.now() - lastStreamEventAt > idleSeconds * 1000) {
      streamTimedOut = true
      abortController?.abort()
    }
  }, 1000)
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
      true,
      () => {
        lastStreamEventAt = Date.now()
      },
    )
  } catch (error) {
    if ((error as Error)?.name !== 'AbortError') {
      fail(error)
      addNote(String((error as Error)?.message || error), 'error')
      finishRun('error', String((error as Error)?.message || error))
    } else if (streamTimedOut) {
      addNote(`连接 ${Math.max(2, chatUi.value.streamIdleTimeoutSeconds || 45)} 秒无任何数据（含心跳），已断开并核对服务端终态。`, 'warning')
    }
  } finally {
    window.clearInterval(idleTimer)
    running.value = false
    abortController = null
    assistantDraft = null
    // 流已结束：晚到的挂起事件（取消/断流竞争）不再展示。
    clearPendingInteractions()
    // SSE 被中断（没有 run_complete/error/cancelled）：按 0.5/1/2s 退避核对服务端终态，
    // 服务端已结束时直接同步结果；仍无终态才补“连接中断”提示。
    if (!runSettled) {
      const reconciled = await reconcileRunAfterDisconnect()
      if (!reconciled) {
        markRunningToolsCancelled()
        addNote('连接中断，本轮已中止（可重试）。', 'error')
        finishRun('error', '连接中断')
      }
    }
    await refreshSessions()
    await refreshBackgroundTasks()
    void panelRef.value?.refreshCheckpoints()
  }
}

/**
 * 断流后的退避核对：GET 会话详情，若服务端已写入本轮运行统计（run 终态），
 * 直接用服务端时间线替换本地，避免“界面显示失败/运行中，服务端其实已完成”。
 */
async function reconcileRunAfterDisconnect(): Promise<boolean> {
  const id = session.value?.sessionId
  if (!id) return false
  for (const delay of [0, 500, 1000, 2000]) {
    if (delay) await new Promise((resolve) => window.setTimeout(resolve, delay))
    try {
      const detail = await api.session(id)
      const lastRun = [...detail.items].reverse().find((item) => item.type === 'run')?.run
      if (!lastRun) continue
      session.value = detail
      timeline.value = detail.items.map(mapTimeline)
      liveRunId = null
      runSettled = true
      clearPendingInteractions()
      addNote(disconnectSummary(lastRun), lastRun.status === 'ok' ? 'info' : 'warning')
      return true
    } catch {
      // 网络仍未恢复：继续退避，最终由调用方补断流终态。
    }
  }
  return false
}

/** 断流后按服务端终态给出可执行的说明，避免只显示 status 代码。 */
function disconnectSummary(run: RunStats): string {
  if (run.status === 'ok') {
    return '连接中断，但本轮已在服务端完成，已同步结果。'
  }
  if (run.status === 'cancelled') {
    return run.terminationReason === 'disconnect'
      ? '连接中断，服务端已按断流取消本轮（未产生新输出）；可点击“重试”重新发起。'
      : '本轮已在服务端取消，已同步状态；可点击“重试”重新发起。'
  }
  if (run.status === 'error') {
    return `连接中断，本轮在服务端失败：${run.error || '未知错误'}`
  }
  return `连接中断，本轮已在服务端结束（${run.status}），已同步状态。`
}

/** 断流/失败后的显式重试：用上一条用户输入重新发起同一会话的一轮运行。 */
function retryLast() {
  if (running.value || !retryText.value) return
  input.value = retryText.value
  void send()
}

// ---------------- 会话内查找 ----------------

function toggleFind() {
  findOpen.value = !findOpen.value
  if (findOpen.value) {
    findCursor.value = 0
    void nextTick(() => document.querySelector<HTMLInputElement>('.find-input')?.focus())
  } else {
    findText.value = ''
  }
}

function closeFind() {
  findOpen.value = false
  findText.value = ''
  findCursor.value = 0
}

/** 循环定位下一条匹配；命中后把消息组滚动到视口顶部。 */
function findNext() {
  if (!findMatches.value.length) return
  findCursor.value = findCursor.value < 0 || findCursor.value >= findMatches.value.length - 1
    ? 0
    : findCursor.value + 1
  const target = findMatches.value[findCursor.value]
  virtualRef.value?.scrollToKey(target.id)
}

watch(findText, () => {
  findCursor.value = -1
  if (findMatches.value.length) findNext()
})

// ---------------- 会话分支 ----------------

/** 切换分支：服务端先保存当前历史，再恢复目标快照；工具卡与运行统计随分支重建。 */
async function switchBranch(branchId: string) {
  if (!session.value || !branchId || running.value) return
  branchBusy.value = true
  try {
    const result = await api.switchBranch(session.value.sessionId, branchId)
    session.value = result.session
    timeline.value = result.session.items.map(mapTimeline)
    liveRunId = null
    clearPendingInteractions()
    selectedBranchId.value = ''
    await refreshSessions()
    await scrollToBottom()
    ElMessage.success(result.switchedTo ? `已切换分支：${result.switchedTo}` : '已切换分支')
  } catch (error) {
    fail(error)
  } finally {
    branchBusy.value = false
  }
}

// ---------------- 审批键盘 ----------------

function resetApprovalKeyboard() {
  approvalKeyIndex.value = -1
  approvalArmed.value = false
  approvalHint.value = ''
  if (approvalArmTimer !== null) {
    window.clearTimeout(approvalArmTimer)
    approvalArmTimer = null
  }
}

function approvalOptionLabel(index: number): string {
  return approvalOptions[index]?.label || ''
}

/**
 * 审批键盘安全操作：
 * - 数字键 1-4 只“选中”，不执行；
 * - Enter 第一次进入二次确认，3 秒内再次 Enter 才执行；
 * - Esc 先撤销二次确认；未确认时按“拒绝”处理（失败安全）；
 * - 输入框/文本域/富文本聚焦、IME 组合、带修饰键时不响应。
 */
function handleApprovalKey(event: KeyboardEvent): boolean {
  const approval = activeApproval.value
  if (!approval || chatUi.value.approvalKeyboardShortcuts === false) return false
  // 无审批权限时不响应快捷键：按钮本身已禁用，键盘也不能绕过。
  if (!can('chat.approve')) return false
  if (event.isComposing || event.keyCode === 229) return false
  if (event.ctrlKey || event.metaKey || event.altKey) return false
  const target = event.target as HTMLElement | null
  if (target && (target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement ||
    target instanceof HTMLSelectElement || target.isContentEditable)) {
    return false
  }

  if (event.key >= '1' && event.key <= '4') {
    event.preventDefault()
    approvalKeyIndex.value = Number(event.key) - 1
    approvalArmed.value = false
    approvalHint.value = `已选中「${approvalOptionLabel(approvalKeyIndex.value)}」，按 Enter 确认`
    return true
  }

  if (event.key === 'Enter') {
    event.preventDefault()
    if (!can('chat.approve')) {
      approvalHint.value = '当前账号没有审批权限'
      return true
    }
    if (approvalKeyIndex.value < 0) {
      approvalHint.value = '先按 1-4 选择操作，再按 Enter'
      return true
    }
    if (!approvalArmed.value) {
      approvalArmed.value = true
      approvalHint.value = `再次按 Enter 确认「${approvalOptionLabel(approvalKeyIndex.value)}」`
      if (approvalArmTimer !== null) window.clearTimeout(approvalArmTimer)
      approvalArmTimer = window.setTimeout(() => {
        approvalArmed.value = false
        approvalHint.value = ''
        approvalArmTimer = null
      }, 3000)
      return true
    }
    void commitApprovalKey()
    return true
  }

  if (event.key === 'Escape') {
    event.preventDefault()
    if (approvalArmed.value) {
      approvalArmed.value = false
      approvalHint.value = '已撤销确认'
      if (approvalArmTimer !== null) {
        window.clearTimeout(approvalArmTimer)
        approvalArmTimer = null
      }
      return true
    }
    // 未确认时按拒绝处理：Esc 永远不会放行工具。
    approvalHint.value = '已按 Esc 取消（拒绝本次）'
    void decideApproval(false, false)
    return true
  }

  return false
}

async function commitApprovalKey() {
  const option = approvalOptions[approvalKeyIndex.value]
  if (!option) return
  await decideApproval(option.approved, option.always)
}

/**
 * 消息级重放：把历史截断到该用户消息之前（含该消息），再重发这条消息。
 * 只对历史回放的消息可用（实时消息没有服务端历史下标）。
 */
async function retryFromMessage(item: TimelineItem) {
  if (running.value || !session.value || item.index == null || !item.text) return
  try {
    await ElMessageBox.confirm(
      '将把历史截断到这条消息并重新发送；截断前的完整历史会保存为分支，可在分支条切回。工作区文件不回退。是否继续？',
      '编辑重发',
      { type: 'warning', confirmButtonText: '重发', cancelButtonText: '取消' },
    )
  } catch {
    return
  }
  try {
    const detail = await api.rewindSession(session.value.sessionId, item.index)
    session.value = detail
    timeline.value = detail.items.map(mapTimeline)
    liveRunId = null
    clearPendingInteractions()
    await refreshSessions()
    input.value = item.text
    await send()
  } catch (error) {
    fail(error)
  }
}

function stop() {
  // 先显式通知服务端取消（不依赖 TCP 断开检测），再中止本地流；两步都是幂等的。
  const sid = session.value?.sessionId
  if (sid) void api.cancelSession(sid).catch(() => undefined)
  abortController?.abort()
  markRunningToolsCancelled()
  finishRun('cancelled')
  // 立即结束运行态：晚到的挂起事件按“非运行中”丢弃。
  running.value = false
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

/** 本轮终态：清空挂起的审批与反问，避免取消/失败后弹窗或卡片滞留。 */
function clearPendingInteractions() {
  if (approvalQueue.value.length) approvalQueue.value = []
  if (elicitationQueue.value.length) elicitationQueue.value = []
  elicitDrafts.value = {}
  elicitationError.value = ''
  elicitationSubmitting.value = false
  resetApprovalKeyboard()
}

/** 汇总本轮统计并写入时间线；同一轮重复调用（run_complete/error）会更新同一张卡片。 */
function finishRun(status: string, error?: string) {
  // 本轮已有终态：SSE 收尾时不再重复补断流提示。
  runSettled = true
  // 本轮结束：清掉挂起的审批/反问，避免取消或失败后弹窗残留。
  clearPendingInteractions()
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

async function retryBackgroundTask(task: BackgroundTask) {
  try {
    await api.retryBackgroundTask(task.id)
    ElMessage.success('任务已重新入队')
    await refreshBackgroundTasks()
  } catch (error) {
    fail(error)
  }
}

function canRetryBackgroundTask(task: BackgroundTask) {
  return ['interrupted', 'failed', 'timedOut', 'timedout', 'cancelled'].includes(task.status)
}

function handleEvent(event: string, data: Record<string, any>) {
  lastStreamEventAt = Date.now()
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
        item.truncated = Boolean(data.truncated)
        item.resultChars = data.resultChars == null ? undefined : Number(data.resultChars)
        item.keptChars = data.keptChars == null ? undefined : Number(data.keptChars)
        item.truncationReason = data.truncationReason || undefined
        item.spillId = data.spillId || undefined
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
          truncated: Boolean(data.truncated),
          resultChars: data.resultChars == null ? undefined : Number(data.resultChars),
          keptChars: data.keptChars == null ? undefined : Number(data.keptChars),
          truncationReason: data.truncationReason || undefined,
          spillId: data.spillId || undefined,
        })
      }
      scheduleScroll()
      break
    }
    case 'approval_required':
      // 已停止/已结束的轮次不再接收挂起审批，避免取消后弹窗重现。
      if (!running.value) break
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
    case 'user_input_required':
    case 'elicitation_required':
      // 取消/断流后晚到的挂起问题不再展示（刷新恢复走 restoreElicitation）。
      if (!running.value) break
      pushElicitation(normalizeElicitationPrompt(data))
      break
    case 'user_input_resolved':
    case 'elicitation_answered':
      removeElicitation(String(data.id || ''))
      // 回答立即回显为用户气泡；工具路径的回答不在历史消息里，刷新后由会话时间线补回。
      timeline.value.push({ id: nowId('user'), type: 'user', text: String(data.answer || '') })
      scheduleScroll()
      break
    case 'user_input_cancelled':
    case 'elicitation_cancelled':
      removeElicitation(String(data.id || ''))
      addNote(
        data.reason === 'timeout' ? '澄清等待超时，本轮已结束。' : '已跳过本次澄清。',
        'warning',
      )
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
  resetApprovalKeyboard()
  try {
    await api.decideApproval(approval.callId, approved, always ? 'always' : 'once')
    approvalQueue.value = approvalQueue.value.filter((item) => item.callId !== approval.callId)
    ElMessage.success(approved ? '已允许工具调用' : '已拒绝工具调用')
  } catch (error) {
    fail(error)
  }
}

/** 审批卡片切换（队列前进）时清空键盘选中态，避免把上一条的选择带到下一条。 */
watch(() => activeApproval.value?.callId, () => resetApprovalKeyboard())

// ---------------- 反问 / 澄清（Elicitation） ----------------

/** 入队一个问题卡片；同 id 不重复入队（SSE 重连/刷新可能与历史恢复重叠）。 */
function pushElicitation(prompt: ElicitationPrompt) {
  if (!prompt.id || elicitationQueue.value.some((item) => item.id === prompt.id)) return
  elicitationQueue.value.push(prompt)
  elicitTick.value = Date.now()
  if (elicitationQueue.value.length === 1) applyPromptDefaults()
  scheduleScroll()
}

function removeElicitation(id: string) {
  const wasActive = activeElicitation.value?.id === id
  elicitationQueue.value = elicitationQueue.value.filter((item) => item.id !== id)
  if (wasActive) applyPromptDefaults()
}

/** 取某题的草稿；首次访问时创建，保证多题之间互不串状态。 */
function draftFor(id: string): ElicitDraft {
  if (!elicitDrafts.value[id]) {
    elicitDrafts.value[id] = { selected: [], answer: '', other: false, otherText: '', error: '' }
  }
  return elicitDrafts.value[id]
}

/** 切换卡片时重建草稿：默认值只作用于当前卡片，错误态与「其他」不跨卡片残留。 */
function applyPromptDefaults() {
  const prompt = activeElicitation.value
  elicitDrafts.value = {}
  elicitationError.value = ''
  if (prompt) {
    for (const question of prompt.questions) {
      const draft = draftFor(question.id)
      const value = (question.defaultValue || '').trim()
      if (!value) continue
      if (question.type === 'text') {
        draft.answer = value
      } else if (question.type === 'confirm') {
        if (value === 'yes' || value === 'no') draft.selected = [value]
      } else if (question.options.some((option) => option.value === value)) {
        draft.selected = [value]
      }
    }
  }
  nextTick(() => focusFirstControl())
}

function focusFirstControl() {
  elicitCard.value?.querySelector<HTMLElement>('.elicit-option, .elicit-text input, .elicit-text textarea')?.focus()
}

/** 服务端字段收敛：旧单题载荷会被合成一道题，新载荷直接按 questions 渲染。 */
function normalizeQuestion(raw: Record<string, any>, index: number): ElicitationQuestion | null {
  if (!raw || typeof raw !== 'object') return null
  const options: ElicitationOption[] = Array.isArray(raw.options)
    ? raw.options
        .filter((option: any) => option && String(option.value ?? '').length > 0)
        .map((option: any) => ({
          value: String(option.value),
          label: option.label ? String(option.label) : undefined,
          description: option.description ? String(option.description) : undefined,
        }))
    : []
  const declared = String(raw.type || '')
  const type: ElicitationType = ['single', 'multi', 'text', 'confirm'].includes(declared)
    ? declared as ElicitationType
    : (options.length ? (raw.multiple === true ? 'multi' : 'single') : 'text')
  const question = String(raw.question || '').trim()
  if (!question) return null
  return {
    id: String(raw.id || `q${index + 1}`),
    question,
    type,
    options,
    required: raw.required !== false,
    defaultValue: raw.defaultValue == null ? null : String(raw.defaultValue),
    placeholder: raw.placeholder == null ? null : String(raw.placeholder),
    minSelections: Number(raw.minSelections || 0),
    maxSelections: raw.maxSelections == null ? null : Number(raw.maxSelections),
    minLength: raw.minLength == null ? null : Number(raw.minLength),
    maxLength: raw.maxLength == null ? null : Number(raw.maxLength),
    // 自由回答是一等能力：单选/多选始终展示「其他/自定义回答」，不再依赖模型显式声明。
    allowOther: (type === 'single' || type === 'multi') && options.length > 0,
    otherLabel: raw.otherLabel ? String(raw.otherLabel) : '其他',
    // 选择题用独立的「其他」输入框，不再叠加“补充说明”，避免两个输入框让用户困惑。
    allowFreeText: type === 'text' || type === 'confirm',
  }
}

/** 契约里的可选字段做一次收敛，避免后端字段缺失时前端出现 undefined 展示。 */
function normalizeElicitationPrompt(raw: Record<string, any>): ElicitationPrompt {
  const timeoutSeconds = Math.min(3600, Math.max(5, Number(raw.timeoutSeconds) || 300))
  const createdAt = raw.createdAt ? Date.parse(String(raw.createdAt)) : NaN
  let questions: ElicitationQuestion[] = Array.isArray(raw.questions)
    ? raw.questions.map((item: Record<string, any>, index: number) => normalizeQuestion(item, index)).filter(Boolean) as ElicitationQuestion[]
    : []
  if (!questions.length) {
    const legacy = normalizeQuestion({
      id: 'q1',
      question: raw.question,
      type: raw.type || (raw.multiple === true ? 'multi' : (Array.isArray(raw.options) && raw.options.length ? 'single' : 'text')),
      options: raw.options,
      required: raw.required,
      defaultValue: raw.defaultValue,
      placeholder: raw.placeholder,
      minSelections: raw.minSelections,
      maxSelections: raw.maxSelections,
      minLength: raw.minLength,
      maxLength: raw.maxLength,
      allowOther: raw.allowOther,
      otherLabel: raw.otherLabel,
      allowFreeText: raw.allowFreeText,
    }, 0)
    if (legacy) questions = [legacy]
  }
  return {
    id: String(raw.id || ''),
    title: raw.title == null ? null : String(raw.title),
    source: String(raw.source || 'preflight'),
    questions,
    timeoutSeconds,
    reason: raw.reason == null ? null : String(raw.reason),
    callId: raw.callId == null ? null : String(raw.callId),
    receivedAt: Number.isFinite(createdAt) ? createdAt : Date.now(),
  }
}

/** 从会话详情恢复未回答的问题（刷新、断流后重开）。 */
function restoreElicitation(detail: SessionDetail) {
  const pending = detail.pendingElicitation
  if (!pending) return
  pushElicitation(normalizeElicitationPrompt(pending as unknown as Record<string, any>))
}

/** 自定义回答长度上限，与服务端 ElicitationValidation.MaxOtherLength 保持一致。 */
const MAX_OTHER_LENGTH = 1000

/** 回车提交：中文 IME 组合输入期间不提交，避免拼音上屏时误触。 */
function submitElicitOnEnter(event: KeyboardEvent) {
  if (event.isComposing || event.keyCode === 229) return
  void submitElicitation()
}

/** 单题前端预校验：与服务端同一套规则，减少一次往返；绕过时服务端仍会拒绝。 */
function validateQuestion(question: ElicitationQuestion, draft: ElicitDraft): string {
  const text = draft.answer.trim()
  const otherText = draft.otherText.trim()
  // 自定义回答与选项一样是有效答案，不再要求“必须命中预设 value”。
  const hasCustom = otherText.length > 0
  // 单选题：自定义回答优先于选项，二者同时存在也只算一个有效答案。
  const count = question.type === 'single'
    ? (draft.selected.length || hasCustom ? 1 : 0)
    : draft.selected.length + (hasCustom ? 1 : 0)

  if (otherText.length > MAX_OTHER_LENGTH) {
    return `「${question.otherLabel || '其他'}」内容最多 ${MAX_OTHER_LENGTH} 个字符（当前 ${otherText.length}）。`
  }

  if (question.type === 'confirm') {
    if (!draft.selected.length) {
      return question.required ? '请选择「确认」或「取消」。' : ''
    }
    if (text.length > 4000) return '补充说明最多 4000 个字符。'
    return ''
  }

  if (question.type === 'text') {
    if (!text) return question.required ? '请填写回答。' : ''
    if (question.minLength && text.length < question.minLength) {
      return `回答至少需要 ${question.minLength} 个字符（当前 ${text.length}）。`
    }
    if (question.maxLength && text.length > question.maxLength) {
      return `回答最多 ${question.maxLength} 个字符（当前 ${text.length}）。`
    }
    return ''
  }

  if (!text && count === 0) {
    return question.required ? '请选择选项，或填写「其他/自定义回答」。' : ''
  }

  if (question.type === 'single' && count > 1) {
    return '该问题只允许选择一个选项。'
  }

  if (question.maxSelections && count > question.maxSelections) {
    return `最多选择 ${question.maxSelections} 项（当前 ${count} 项）。`
  }

  if (count > 0 && question.minSelections > 0 && count < question.minSelections) {
    return `至少选择 ${question.minSelections} 项（当前 ${count} 项）。`
  }

  if (text.length > 4000) return '回答过长，最多 4000 个字符。'

  if (text && question.minLength && text.length < question.minLength) {
    return `回答至少需要 ${question.minLength} 个字符（当前 ${text.length}）。`
  }

  if (text && question.maxLength && text.length > question.maxLength) {
    return `回答最多 ${question.maxLength} 个字符（当前 ${text.length}）。`
  }

  return ''
}

/** 逐题校验并写入错误态；全部通过才允许提交。 */
function validateElicitation(): boolean {
  const prompt = activeElicitation.value
  if (!prompt) return false
  let firstError = ''
  for (const question of prompt.questions) {
    const draft = draftFor(question.id)
    draft.error = validateQuestion(question, draft)
    if (draft.error && !firstError) firstError = draft.error
  }
  elicitationError.value = firstError
  return !firstError
}

/** 选项切换：单选题互斥，多选题累计并检查上限；逐题草稿互不影响。 */
function toggleOption(question: ElicitationQuestion, option: ElicitationOption) {
  if (elicitationSubmitting.value) return
  const draft = draftFor(question.id)
  const index = draft.selected.indexOf(option.value)
  draft.error = ''
  elicitationError.value = ''

  if (question.type === 'single') {
    // 再点一次取消；选普通选项会取消「其他」的选中，但已填内容保留在输入框里。
    draft.selected = index >= 0 ? [] : [option.value]
    if (index < 0) draft.other = false
    return
  }

  if (index >= 0) {
    draft.selected.splice(index, 1)
    return
  }

  const count = draft.selected.length + (draft.other ? 1 : 0)
  if (question.maxSelections && count >= question.maxSelections) {
    draft.error = `最多选择 ${question.maxSelections} 项。`
    return
  }

  draft.selected.push(option.value)
}

/** 选中 / 取消「其他」；切换其它选项时输入内容不会丢。 */
function toggleOther(question: ElicitationQuestion) {
  if (!question.allowOther || elicitationSubmitting.value) return
  const draft = draftFor(question.id)
  if (draft.other) {
    draft.other = false
    draft.error = ''
    return
  }

  if (question.type === 'single') {
    draft.selected = []
  } else if (question.maxSelections && draft.selected.length >= question.maxSelections) {
    draft.error = `最多选择 ${question.maxSelections} 项。`
    return
  }

  draft.other = true
  draft.error = ''
  elicitationError.value = ''
}

/** 确认题：yes/no 两个固定值。 */
function selectConfirm(question: ElicitationQuestion, value: 'yes' | 'no') {
  if (elicitationSubmitting.value) return
  const draft = draftFor(question.id)
  draft.selected = [value]
  draft.error = ''
  elicitationError.value = ''
}

function isSelected(question: ElicitationQuestion, value: string) {
  return draftFor(question.id).selected.includes(value)
}

/** 提交回答：逐题 Answer/Selected/Other 分开上传，服务端负责校验、组合与写回。 */
async function submitElicitation() {
  const prompt = activeElicitation.value
  const current = session.value
  if (!prompt || !current || elicitationSubmitting.value) return
  if (!validateElicitation()) {
    nextTick(() => elicitCard.value?.querySelector<HTMLElement>('.elicit-q-error')?.scrollIntoView({ block: 'nearest' }))
    return
  }

  const answers: UserInputAnswer[] = prompt.questions.map((question) => {
    const draft = draftFor(question.id)
    return {
      questionId: question.id,
      answer: draft.answer.trim(),
      // 单选题填了自定义内容时不再上传选项，避免“既选又填”被服务端判成多选。
      selected: question.type === 'single' && draft.otherText.trim() ? [] : [...draft.selected],
      // 只要填了自定义内容就视为选择了「其他」，服务端据此组合自然语言答案。
      otherSelected: draft.other || draft.otherText.trim().length > 0,
      otherText: draft.otherText.trim(),
    }
  })

  elicitationSubmitting.value = true
  elicitationError.value = ''
  try {
    // 摘要必须在移除卡片前生成：移除会清空当前草稿并为下一张卡片重建。
    const localSummary = describeElicitationAnswer(prompt)
    const result = await api.answerElicitation(current.sessionId, prompt.id, { answers })
    removeElicitation(prompt.id)

    // 有活等待者时，运行会继续并通过 user_input_resolved 事件回流；
    // 无活等待者（刷新/断流）时不会再有事件，这里本地补气泡并续跑。
    if (!result.live) {
      timeline.value.push({ id: nowId('user'), type: 'user', text: localSummary })
      scheduleScroll()

      if (result.resume) {
        await resumeAfterElicitation(prompt.id)
      }
    }
  } catch (error) {
    const message = String((error as Error)?.message || error)
    if (message.includes('已回答') || message.includes('已跳过') || message.includes('已超时') ||
        message.includes('已失效')) {
      // 多端/重复提交：卡片已是陈旧状态，移除并提示，避免继续阻塞对话。
      removeElicitation(prompt.id)
      addNote(message, 'warning')
    } else {
      elicitationError.value = message
      fail(error)
    }
  } finally {
    elicitationSubmitting.value = false
  }
}

/** 本地回显摘要：多题按题号分行，结构性回答按「已选 / 其他 / 补充」分行。 */
function describeElicitationAnswer(prompt: ElicitationPrompt) {
  const lines = prompt.questions.map((question, index) => {
    const draft = draftFor(question.id)
    const parts: string[] = []
    if (question.type === 'confirm') {
      parts.push(draft.selected[0] === 'no' ? '否' : draft.selected[0] === 'yes' ? '是' : '（未回答）')
      if (draft.answer.trim()) parts.push(`说明：${draft.answer.trim()}`)
    } else if (question.type === 'text') {
      parts.push(draft.answer.trim() || '（未填写）')
    } else {
      if (draft.selected.length) {
        parts.push(`已选：${draft.selected.map((value) =>
          question.options.find((option) => option.value === value)?.label || value).join('、')}`)
      }
      if (draft.otherText.trim()) parts.push(`${question.otherLabel || '其他'}：${draft.otherText.trim()}`)
      if (draft.answer.trim()) parts.push(`补充：${draft.answer.trim()}`)
      if (!parts.length) parts.push('（未填写）')
    }
    const prefix = prompt.questions.length > 1 ? `${index + 1}. ${question.question}\n` : ''
    return prefix + parts.join('\n')
  })
  return lines.join('\n\n')
}

async function dismissElicitation() {
  const prompt = activeElicitation.value
  const current = session.value
  if (!prompt || !current || elicitationSubmitting.value) return

  elicitationSubmitting.value = true
  elicitationError.value = ''
  try {
    const result = await api.dismissElicitation(current.sessionId, prompt.id)
    removeElicitation(prompt.id)
    if (!result.live) addNote('已跳过本次澄清。', 'warning')
  } catch (error) {
    const message = String((error as Error)?.message || error)
    if (message.includes('已回答') || message.includes('已跳过') || message.includes('已超时')) {
      removeElicitation(prompt.id)
      addNote(message, 'warning')
    } else {
      elicitationError.value = message
      fail(error)
    }
  } finally {
    elicitationSubmitting.value = false
  }
}

/** 断流续跑：历史里已含问题与回答，这里用空输入继续同一会话。 */
async function resumeAfterElicitation(elicitationId: string) {
  const current = session.value
  if (!current) return

  running.value = true
  assistantDraft = null
  liveRunId = null
  runSettled = false
  runStartedAt = Date.now()
  stats.value = { iterations: 0, toolCalls: 0, durationMs: 0, input: 0, output: 0, contextTokens: 0, contextBudget: 0 }
  abortController = new AbortController()

  try {
    await streamChat(
      {
        sessionId: current.sessionId,
        message: '',
        agent: currentAgent.value,
        resumeElicitationId: elicitationId,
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
    // 流已结束：晚到的挂起事件（取消/断流竞争）不再展示。
    clearPendingInteractions()
    if (!runSettled) {
      markRunningToolsCancelled()
      addNote('连接中断，本轮已中止（可重试）。', 'error')
      finishRun('error', '连接中断')
    }
    await refreshSessions()
    await refreshBackgroundTasks()
  }
}

async function streamChat(
  payload: Record<string, unknown>,
  onEvent: (event: string, data: Record<string, any>) => void,
  signal: AbortSignal,
  allowRefresh = true,
  onActivity?: () => void,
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
    return streamChat(payload, onEvent, signal, false, onActivity)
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

  try {
    while (true) {
      const { done, value } = await reader.read()
      // 任何字节（含 `: ping` 心跳注释）都证明连接仍然健康，重置空闲计时。
      if (value && value.length) onActivity?.()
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
  } finally {
    // 正常结束/中止/异常都释放读锁，避免 body 与底层连接被悬挂持有。
    try {
      reader.releaseLock()
    } catch {
      // 已释放或流已关闭：无需处理。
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
  await virtualRef.value?.scrollToBottom()
  const element = chatScroll.value
  if (element && !virtualRef.value) element.scrollTop = element.scrollHeight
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
      <el-button
        v-if="!isTabletViewport"
        class="menu-toggle" size="small"
        :icon="isMobileViewport ? Menu : (railCollapsed ? Expand : Fold)"
        :title="menuToggleTitle" :aria-label="menuToggleTitle"
        :aria-expanded="isMobileViewport ? menuDrawerOpen : !railCollapsed"
        aria-controls="main-navigation"
        @click="toggleMenu"
      />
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
        <ThemeToggle />
        <el-badge :value="unreadCount" :hidden="!unreadCount" :max="99" class="notice-bell">
          <el-button
            size="small" :icon="Bell" title="通知" aria-label="打开通知"
            :aria-expanded="notificationOpen" @click="openNotifications"
          />
        </el-badge>
        <el-dropdown trigger="click" @command="onUserCommand">
          <el-button
            size="small" :icon="User"
            :aria-label="`账号菜单：${auth.user?.displayName || auth.user?.username || '账号'}`"
          ><span class="user-name-label">{{ auth.user?.displayName || auth.user?.username || '账号' }}</span></el-button>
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
      <div v-if="isChatPage && sidebarOpen" class="sidebar-backdrop" @click="sidebarOpen = false" />
      <div
        v-if="isMobileViewport && menuDrawerOpen" class="menu-backdrop"
        @click="closeMenuDrawer"
      />
      <aside
        id="main-navigation" class="menu-rail"
        :class="{ collapsed: railCollapsed, 'mobile-open': isMobileViewport && menuDrawerOpen }"
        aria-label="主导航"
      >
        <div class="rail-head">
          <div v-if="!railCollapsed" class="rail-caption">导航</div>
          <button
            v-if="isMobileViewport" class="rail-close" type="button"
            title="关闭导航" aria-label="关闭导航" @click="closeMenuDrawer"
          >
            <el-icon><Close /></el-icon>
          </button>
        </div>
        <template v-for="group in navGroups" :key="group.node.code">
          <button
            v-if="group.node.type === 'page'"
            class="rail-item" :class="{ active: currentPage?.code === group.node.code }"
            :title="group.node.name" :aria-label="group.node.name"
            @click="navigate(group.node.route || '/')"
          >
            <el-icon><component :is="iconOf(group.node.icon)" /></el-icon>
            <span v-if="!railCollapsed" class="rail-label">{{ group.node.name }}</span>
          </button>
          <div v-else class="rail-group" :class="{ active: groupActive(group) }">
            <button
              v-if="railCollapsed"
              class="rail-group-title rail-directory" type="button"
              :class="{ active: groupActive(group) }"
              :title="group.node.name" :aria-label="group.node.name"
              :aria-haspopup="true" :aria-expanded="flyoutCode === group.node.code"
              @mouseenter="openMenuFlyout(group, $event)"
              @mouseleave="scheduleFlyoutClose"
              @click="openMenuFlyout(group, $event)"
              @keydown.enter.prevent="toggleMenuFlyout(group, $event)"
              @keydown.space.prevent="toggleMenuFlyout(group, $event)"
              @keydown.esc.stop="closeMenuFlyout"
            >
              <el-icon><component :is="iconOf(group.node.icon)" /></el-icon>
            </button>
            <div v-else class="rail-group-title">
              <el-icon><component :is="iconOf(group.node.icon)" /></el-icon>
              <span class="rail-label">{{ group.node.name }}</span>
            </div>
            <div v-if="!railCollapsed" class="rail-children">
              <button
                v-for="page in group.pages" :key="page.code"
                class="rail-item rail-child" :class="{ active: currentPage?.code === page.code }"
                :title="page.description || page.name" :aria-label="page.name"
                @click="navigate(page.route || '/')"
              >
                <el-icon><component :is="iconOf(page.icon)" /></el-icon>
                <span class="rail-label">{{ page.name }}</span>
              </button>
            </div>
          </div>
        </template>
        <div v-if="!navGroups.length" class="rail-empty" title="没有可访问的菜单">
          <el-icon><Warning /></el-icon>
          <span v-if="!railCollapsed">没有可访问的菜单</span>
        </div>
        <div class="rail-foot">
          <div v-if="railCollapsed" class="rail-avatar" :title="auth.user?.displayName || auth.user?.username || '账号'">
            {{ (auth.user?.displayName || auth.user?.username || '?').slice(0, 1) }}
          </div>
          <template v-else>
            <div class="rail-user">{{ auth.user?.displayName || auth.user?.username }}</div>
            <div class="rail-roles">{{ auth.user?.roles.join(' / ') || '无角色' }}</div>
          </template>
        </div>
      </aside>

      <Teleport to="body">
        <div
          v-if="railCollapsed && flyoutGroup" class="rail-flyout" :style="flyoutStyle"
          role="menu" :aria-label="flyoutGroup.node.name"
          @mouseenter="cancelFlyoutClose" @mouseleave="scheduleFlyoutClose"
        >
          <div class="rail-flyout-title">{{ flyoutGroup.node.name }}</div>
          <button
            v-for="page in flyoutGroup.pages" :key="page.code"
            class="rail-flyout-item" :class="{ active: currentPage?.code === page.code }"
            type="button" role="menuitem"
            :title="page.description || page.name" :aria-label="page.name"
            @click="navigate(page.route || '/')"
          >
            <el-icon><component :is="iconOf(page.icon)" /></el-icon>
            <span>{{ page.name }}</span>
            <span v-if="currentPage?.code === page.code" class="rail-flyout-current">当前</span>
          </button>
        </div>
      </Teleport>

      <div class="content-shell">
        <TabBar
          v-if="!tabsHidden"
          :tabs="tabs" :active-key="activeKey"
          @activate="activateTab"
          @close="closeTab"
          @close-side="closeSide"
          @close-others="closeOthers"
          @close-all="closeAllTabs"
          @pin="togglePin"
          @refresh="refreshTab"
          @move="moveTab"
          @step="stepTabOrder"
        />

        <div class="content-body">
          <aside v-show="isChatPage" class="sidebar" :class="{ open: sidebarOpen, collapsed: sidebarCollapsed }">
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
                  <div class="session-title" :title="item.title">{{ item.title }}</div>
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

          <main v-show="isChatPage" class="chat-panel">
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
              <button
                v-if="timeline.length" type="button" class="chat-head-find"
                :aria-expanded="findOpen" aria-label="在当前对话中查找"
                @click="toggleFind"
              ><el-icon><Search /></el-icon></button>
            </div>

            <div
              ref="chatScroll" class="chat-scroll" role="region" aria-label="对话消息流"
              tabindex="0" :aria-busy="running" @scroll="onScroll"
            >
              <p class="sr-only" role="status" aria-live="polite">{{ liveAnnouncement }}</p>
              <div class="chat-column">
                <div v-if="findOpen" class="find-bar" role="search">
                  <el-icon><Search /></el-icon>
                  <input
                    v-model="findText" class="find-input" placeholder="在当前对话中查找…"
                    aria-label="查找内容" @keydown.enter.prevent="findNext" @keydown.esc.prevent="closeFind"
                  />
                  <span class="find-count" role="status" aria-live="polite">
                    {{ findText.trim() ? (findMatches.length ? `${Math.max(findCursor, 0) + 1}/${findMatches.length}` : '无匹配') : '' }}
                  </span>
                  <button type="button" class="find-btn" :disabled="!findMatches.length" @click="findNext">下一条</button>
                  <button type="button" class="find-btn" @click="closeFind">关闭</button>
                </div>
                <div v-if="!timeline.length" class="empty-state">
                  <el-icon :size="42" color="var(--accent)"><MagicStick /></el-icon>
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

                <div v-if="branches.length" class="branch-bar" role="group" aria-label="会话分支">
                  <el-icon><Connection /></el-icon>
                  <span class="branch-title">分支</span>
                  <span class="branch-count">{{ branches.length }} 个历史快照</span>
                  <el-select
                    v-model="selectedBranchId" size="small" class="branch-select"
                    placeholder="切换到分支" :disabled="running || branchBusy"
                    @change="(value: string) => switchBranch(value)"
                  >
                    <el-option
                      v-for="branch in branches" :key="branch.id"
                      :label="`${branch.label} · ${branch.messageCount} 条`" :value="branch.id"
                    />
                  </el-select>
                  <span v-if="branchBusy" class="branch-busy">切换中…</span>
                </div>

                <VirtualTimeline
                  ref="virtualRef" :items="timelineGroups" :scroll-element="chatScroll"
                  :reset-key="session?.sessionId || ''"
                >
                  <template #default="{ item: group }">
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
                        :can-retry="!running && group.item.type === 'user' && group.item.index != null"
                        @toggle-reasoning="toggleReasoning(group.item)"
                        @retry="retryFromMessage(group.item)"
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
                        <button
                          v-if="group.item.noteKind === 'error' && retryText && !running"
                          type="button" class="note-retry" @click="retryLast"
                        >重试本轮</button>
                      </div>
                    </template>
                  </template>
                </VirtualTimeline>

              <!-- 反问 / 澄清卡片：位于时间线之后、输入框之前，保持“问题就地回答”的位置 -->
              <div
                v-if="activeElicitation" ref="elicitCard" class="elicit-card" role="group"
                :aria-label="activeElicitation.title || '需要你补充信息'"
              >
                <div class="elicit-head">
                  <el-icon color="var(--accent)"><QuestionFilled /></el-icon>
                  <b>{{ activeElicitation.title || '需要你补充信息' }}</b>
                  <el-tag size="small" :type="activeElicitation.source === 'tool' ? 'warning' : 'info'">
                    {{ activeElicitation.source === 'tool' ? '模型提问' : '规则判定' }}
                  </el-tag>
                  <span class="elicit-timer" role="timer" aria-live="off">
                    {{ elicitationRemaining }}s 内未回答将结束本轮
                  </span>
                </div>

                <div v-for="(question, qi) in activeQuestions" :key="question.id" class="elicit-q">
                  <p :id="`elicit-q-${question.id}`" class="elicit-question">
                    <span v-if="activeQuestions.length > 1" class="elicit-q-index">{{ qi + 1 }}.</span>
                    {{ question.question }}
                    <span v-if="question.required" class="elicit-required" aria-hidden="true">*</span>
                  </p>

                  <div
                    v-if="question.type === 'confirm'"
                    class="elicit-options" role="radiogroup" :aria-label="question.question"
                  >
                    <button
                      type="button" class="elicit-option"
                      :class="{ 'is-selected': isSelected(question, 'yes') }"
                      role="radio" :aria-checked="isSelected(question, 'yes')"
                      :disabled="elicitationSubmitting"
                      @click="selectConfirm(question, 'yes')"
                    >
                      <span class="elicit-option-mark" aria-hidden="true">{{ isSelected(question, 'yes') ? '✓' : '' }}</span>
                      <span class="elicit-option-body"><span class="elicit-option-label">确认</span></span>
                    </button>
                    <button
                      type="button" class="elicit-option"
                      :class="{ 'is-selected': isSelected(question, 'no') }"
                      role="radio" :aria-checked="isSelected(question, 'no')"
                      :disabled="elicitationSubmitting"
                      @click="selectConfirm(question, 'no')"
                    >
                      <span class="elicit-option-mark" aria-hidden="true">{{ isSelected(question, 'no') ? '✓' : '' }}</span>
                      <span class="elicit-option-body"><span class="elicit-option-label">取消</span></span>
                    </button>
                    <el-input
                      v-if="question.type === 'confirm'"
                      v-model="draftFor(question.id).answer"
                      class="elicit-text elicit-confirm-note"
                      type="textarea" :autosize="{ minRows: 1, maxRows: 3 }" resize="none"
                      maxlength="4000"
                      :placeholder="question.placeholder || '补充说明（可选）'"
                      :aria-label="'补充说明：' + question.question"
                      :disabled="elicitationSubmitting"
                      @keydown.enter.exact.prevent="submitElicitOnEnter"
                    />
                  </div>

                  <el-input
                    v-else-if="question.type === 'text'"
                    v-model="draftFor(question.id).answer"
                    class="elicit-text"
                    type="textarea" :autosize="{ minRows: 1, maxRows: 6 }" resize="none"
                    :maxlength="question.maxLength || 4000"
                    :show-word-limit="Boolean(question.maxLength)"
                    :placeholder="question.placeholder || '请输入回答'"
                    :aria-label="question.question"
                    :disabled="elicitationSubmitting"
                    @keydown.enter.exact.prevent="submitElicitOnEnter"
                  />

                  <template v-else>
                    <div
                      class="elicit-options"
                      :role="question.type === 'multi' ? 'group' : 'radiogroup'"
                      :aria-label="question.type === 'multi' ? '可多选' : '单选'"
                    >
                      <button
                        v-for="option in question.options" :key="option.value"
                        type="button" class="elicit-option"
                        :class="{ 'is-selected': isSelected(question, option.value) }"
                        :role="question.type === 'multi' ? 'checkbox' : 'radio'"
                        :aria-checked="isSelected(question, option.value)"
                        :disabled="elicitationSubmitting"
                        @click="toggleOption(question, option)"
                      >
                        <span class="elicit-option-mark" aria-hidden="true">
                          {{ isSelected(question, option.value) ? '✓' : '' }}
                        </span>
                        <span class="elicit-option-body">
                          <span class="elicit-option-label">{{ option.label || option.value }}</span>
                          <span v-if="option.description" class="elicit-option-desc">{{ option.description }}</span>
                        </span>
                      </button>
                    </div>

                    <el-input
                      v-if="question.allowOther"
                      v-model="draftFor(question.id).otherText"
                      class="elicit-other-input"
                      :maxlength="MAX_OTHER_LENGTH" show-word-limit
                      :placeholder="`${question.otherLabel || '其他'} / 自定义回答（可直接填写，不选预设项也可以）`"
                      :aria-label="`${question.otherLabel || '其他'} / 自定义回答：${question.question}`"
                      :disabled="elicitationSubmitting"
                      @keydown.enter.exact.prevent="submitElicitOnEnter"
                    />

                    <p v-if="question.type === 'multi'" class="elicit-hint">
                      已选 {{ draftFor(question.id).selected.length + (draftFor(question.id).otherText.trim() ? 1 : 0) }} 项
                      <template v-if="question.maxSelections"> · 最多 {{ question.maxSelections }} 项</template>
                    </p>

                  </template>

                  <p v-if="draftFor(question.id).error" class="elicit-error elicit-q-error" role="alert">
                    {{ draftFor(question.id).error }}
                  </p>
                </div>

                <p v-if="elicitationError" class="elicit-error" role="alert">{{ elicitationError }}</p>
                <div class="elicit-actions">
                  <el-button
                    type="primary" :loading="elicitationSubmitting"
                    :disabled="elicitationSubmitting || !can('chat.use')"
                    @click="submitElicitation()"
                  >
                    提交回答
                  </el-button>
                  <el-button :disabled="elicitationSubmitting" @click="dismissElicitation()">跳过</el-button>
                  <span v-if="elicitationQueue.length > 1" class="elicit-timer">
                    还有 {{ elicitationQueue.length - 1 }} 个问题排队
                  </span>
                </div>
              </div>
              </div>
            </div>

            <button v-if="showJump" type="button" class="jump-bottom" aria-label="回到底部查看最新内容" @click="scrollToBottom">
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
            v-show="isChatPage && rightPanelOpen" ref="panelRef"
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

          <section v-show="!isChatPage" ref="pageAreaRef" class="page-area">
            <PageHost
              :tabs="hostTabs" :active-key="activeKey" :models="models" :epochs="tabEpochs"
              @navigate="navigate"
              @continue-session="continueSessionFromHome"
              @open-notifications="openNotifications"
              @changed="handleConfigChanged"
              @users-changed="refreshSessions"
            />
          </section>
        </div>
      </div>
    </div>

    <NotificationDrawer
      v-model="notificationOpen"
      @changed="(value: number) => unreadCount = value"
      @navigate="navigate"
    />

    <el-dialog
      :model-value="Boolean(activeApproval)" width="min(620px, 92vw)"
      :show-close="false" :close-on-click-modal="false" :close-on-press-escape="false"
      title="工具调用需要审批"
    >
      <template v-if="activeApproval">
        <div style="display: flex; gap: 8px; align-items: center; margin-bottom: 10px">
          <el-icon color="var(--warn)"><Warning /></el-icon>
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
        <div v-if="chatUi.approvalKeyboardShortcuts !== false" class="approval-key-hint" role="status" aria-live="polite">
          {{ approvalHint || '数字键 1-4 选择，Enter 二次确认，Esc 取消（按拒绝处理）' }}
        </div>
        <div class="approval-actions">
          <el-button
            :class="{ 'is-key-selected': approvalKeyIndex === 0, 'is-armed': approvalArmed && approvalKeyIndex === 0 }"
            :disabled="!can('chat.approve')" @click="decideApproval(false, false)"
          ><span class="approval-key">1</span>拒绝</el-button>
          <el-button
            :class="{ 'is-key-selected': approvalKeyIndex === 1, 'is-armed': approvalArmed && approvalKeyIndex === 1 }"
            :disabled="!can('chat.approve')" @click="decideApproval(false, true)"
          ><span class="approval-key">2</span>本会话总是拒绝</el-button>
          <el-button
            :class="{ 'is-key-selected': approvalKeyIndex === 2, 'is-armed': approvalArmed && approvalKeyIndex === 2 }"
            :disabled="!can('chat.approve')" @click="decideApproval(true, true)"
          ><span class="approval-key">3</span>本会话总是允许</el-button>
          <el-button
            type="primary"
            :class="{ 'is-key-selected': approvalKeyIndex === 3, 'is-armed': approvalArmed && approvalKeyIndex === 3 }"
            :disabled="!can('chat.approve')" @click="decideApproval(true, false)"
          ><span class="approval-key">4</span>允许</el-button>
        </div>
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
        <el-button
          v-if="backgroundTaskDetail && canRetryBackgroundTask(backgroundTaskDetail)"
          type="warning" plain @click="retryBackgroundTask(backgroundTaskDetail)"
        >重试任务</el-button>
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
.notice-bell { display: inline-flex; }
.notice-bell :deep(.el-badge__content) { font-size: 10px; }
/* 斜杠命令与输入区样式在 styles.css 全局维护（组件内 DOM 需要全局作用域）。 */
</style>
