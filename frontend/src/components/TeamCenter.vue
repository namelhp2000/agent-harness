<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api, ApiError } from '../api'
import { can } from '../auth'
import { getToken } from '../token'
import type {
  TeamDto, TeamMemberDto, TeamRunDetail, TeamRunSummary,
} from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'

type MemberRole = 'lead' | 'worker' | 'supervisor' | 'reviewer'
type Strategy = 'sequential' | 'parallel' | 'supervisor' | 'groupchat' | 'debate'

interface AgentOption {
  id: string
  name: string
  description?: string | null
  tools: Array<{ name: string; category: string }>
  skills: string[]
  mcpServers: string[]
}

interface DraftMember {
  memberId: string
  agentId: string
  teamId: string | null
  name: string
  role: MemberRole
  sortOrder: number
  weight: number
  enabled: boolean
  toolAllow: string[] | null
  skillAllow: string[] | null
  mcpAllow: string[] | null
  instructions: string | null
}

interface TeamDraft {
  id: string
  name: string
  description: string
  strategy: Strategy
  failurePolicy: 'fail_fast' | 'continue'
  maxMembers: number
  maxConcurrency: number
  maxDepth: number
  maxTokens: number
  maxWallClockSeconds: number
  maxHandoffs: number
  maxRounds: number
  maxRetries: number
  supervisorMemberId: string | null
  enabled: boolean
  version: number
  members: DraftMember[]
}

const tab = ref<'teams' | 'runs'>('teams')
const viewport = ref(typeof window === 'undefined' ? 1280 : window.innerWidth)
const isNarrow = computed(() => viewport.value <= 720)
const teams = ref<TeamDto[]>([])
const teamTotal = ref(0)
const teamPage = ref(1)
const teamPageSize = ref(20)
const teamLoading = ref(false)
const teamKeyword = ref('')
const agents = ref<AgentOption[]>([])
const agentMap = computed(() => Object.fromEntries(agents.value.map(agent => [agent.id, agent])))

const runs = ref<TeamRunSummary[]>([])
const runTotal = ref(0)
const runPage = ref(1)
const runPageSize = ref(20)
const runLoading = ref(false)
const runStatus = ref('')
const runTeam = ref('')

const formVisible = ref(false)
const formSaving = ref(false)
const isEdit = ref(false)
const form = reactive<TeamDraft>(blankTeam())
const formErrors = ref<string[]>([])

const scopeVisible = ref(false)
const scopeMember = ref<DraftMember | null>(null)
const scopeTools = ref<string[]>([])
const scopeSkills = ref<string[]>([])
const scopeMcp = ref<string[]>([])

const runVisible = ref(false)
const runStarting = ref(false)
const runTarget = ref<TeamDto | null>(null)
const runGoal = ref('')
const runInput = ref('')

const monitorVisible = ref(false)
const monitorLoading = ref(false)
const detail = ref<TeamRunDetail | null>(null)
const activeRunId = ref('')
const selectedAgentId = ref('')
const liveOutputs = reactive<Record<string, string>>({})
interface TeamQuestion {
  id: string
  question: string
  type?: string
  options?: Array<{ value: string; label: string }>
}

interface TeamTimelineItem {
  type: string
  at: string
  title: string
  detail?: string
  // 交接：同一 handoffId 会在 pending/accepted/completed 多次上报，按 ID 原地更新。
  handoffId?: string
  // 审批卡片
  callId?: string
  // 反问卡片
  sessionId?: string
  elicitationId?: string
  questions?: TeamQuestion[]
  answers?: Record<string, string | string[]>
  resolved?: boolean
}

const timeline = ref<TeamTimelineItem[]>([])
const handoffIndex: Record<string, number> = {}
const lastSeq = ref(0)
let streamAbort: AbortController | null = null
let pollTimer: number | null = null
let streamStopped = false

const editingTitle = computed(() => (isEdit.value ? `编辑团队 · ${form.id}` : '新建团队'))
const canCreate = computed(() => can('teams.create'))
const canEdit = computed(() => can('teams.edit'))
const canDelete = computed(() => can('teams.delete'))
const canRun = computed(() => can('teams.run'))
const canApprove = computed(() => can('chat.approve'))
const canCancel = computed(() => can('teams.cancel'))

const activeAgents = computed(() => detail.value?.agents ?? [])
const treeRows = computed(() => buildTree(activeAgents.value))
const selectedAgent = computed(() => activeAgents.value.find(item => item.id === selectedAgentId.value) || null)
const selectedOutput = computed(() => {
  const agent = selectedAgent.value
  if (!agent) return ''
  return liveOutputs[agent.id] || agent.outputText || ''
})
const tokenPercent = computed(() => {
  const used = detail.value?.usage.totalTokens ?? 0
  const max = detail.value?.budget?.maxTokens ?? 0
  if (!max) return 0
  return Math.min(100, Math.round((used / max) * 100))
})
const scopeToolsSource = computed(() => (scopeMember.value ? agentMap.value[scopeMember.value.agentId]?.tools ?? [] : []))
const scopeSkillsSource = computed(() => (scopeMember.value ? agentMap.value[scopeMember.value.agentId]?.skills ?? [] : []))
const scopeMcpSource = computed(() => (scopeMember.value ? agentMap.value[scopeMember.value.agentId]?.mcpServers ?? [] : []))
const nestedTeamOptions = computed(() => teams.value.filter(team => team.id !== form.id))

onMounted(async () => {
  window.addEventListener('resize', onResize)
  await loadAgents()
  await loadTeams()
  await loadRuns()
})
onBeforeUnmount(() => {
  window.removeEventListener('resize', onResize)
  closeStream()
  stopPolling()
})

function onResize() {
  viewport.value = window.innerWidth
}

function blankTeam(): TeamDraft {
  return {
    id: '', name: '', description: '', strategy: 'sequential', failurePolicy: 'fail_fast',
    maxMembers: 12, maxConcurrency: 3, maxDepth: 1, maxTokens: 100000,
    maxWallClockSeconds: 900, maxHandoffs: 12, maxRounds: 3, maxRetries: 0,
    supervisorMemberId: null, enabled: true, version: 0, members: [],
  }
}

function blankMember(index: number): DraftMember {
  return {
    memberId: `member-${index + 1}`, agentId: '', teamId: null, name: '', role: 'worker',
    sortOrder: index * 10, weight: 1, enabled: true,
    toolAllow: null, skillAllow: null, mcpAllow: null, instructions: null,
  }
}

async function loadAgents() {
  try {
    const result = await api.teamOptions('options')
    agents.value = result.agents
  } catch (error) {
    ElMessage.error(readError(error))
  }
}

async function loadTeams() {
  teamLoading.value = true
  try {
    const result = await api.teams({ q: teamKeyword.value, page: teamPage.value, pageSize: teamPageSize.value })
    teams.value = result.items
    teamTotal.value = result.total
  } catch (error) {
    ElMessage.error(readError(error))
  } finally {
    teamLoading.value = false
  }
}

async function loadRuns() {
  runLoading.value = true
  try {
    const result = await api.teamRuns({
      teamId: runTeam.value || undefined,
      status: runStatus.value || undefined,
      page: runPage.value,
      pageSize: runPageSize.value,
    })
    runs.value = result.items
    runTotal.value = result.total
  } catch (error) {
    ElMessage.error(readError(error))
  } finally {
    runLoading.value = false
  }
}

function searchTeams() {
  teamPage.value = 1
  void loadTeams()
}

function filterRuns() {
  runPage.value = 1
  void loadRuns()
}

function openCreate() {
  isEdit.value = false
  Object.assign(form, blankTeam())
  form.members = [blankMember(0)]
  formErrors.value = []
  formVisible.value = true
}

function openEdit(team: TeamDto) {
  isEdit.value = true
  Object.assign(form, {
    id: team.id,
    name: team.name,
    description: team.description || '',
    strategy: team.strategy as Strategy,
    failurePolicy: team.failurePolicy as 'fail_fast' | 'continue',
    maxMembers: team.maxMembers,
    maxConcurrency: team.maxConcurrency,
    maxDepth: team.maxDepth,
    maxTokens: team.maxTokens,
    maxWallClockSeconds: team.maxWallClockSeconds,
    maxHandoffs: team.maxHandoffs,
    maxRounds: team.maxRounds ?? 3,
    maxRetries: team.maxRetries,
    supervisorMemberId: team.supervisorMemberId || null,
    enabled: team.enabled,
    version: team.version,
    members: team.members.map(toDraftMember),
  })
  formErrors.value = []
  formVisible.value = true
}

function toDraftMember(member: TeamMemberDto): DraftMember {
  return {
    memberId: member.memberId,
    agentId: member.agentId,
    teamId: member.teamId || null,
    name: member.name,
    role: member.role as MemberRole,
    sortOrder: member.sortOrder,
    weight: member.weight,
    enabled: member.enabled,
    toolAllow: member.toolAllow ? [...member.toolAllow] : null,
    skillAllow: member.skillAllow ? [...member.skillAllow] : null,
    mcpAllow: member.mcpAllow ? [...member.mcpAllow] : null,
    instructions: member.instructions || null,
  }
}

function addMember() {
  form.members.push(blankMember(form.members.length))
}

function removeMember(index: number) {
  form.members.splice(index, 1)
}

function onAgentChanged(member: DraftMember) {
  member.teamId = null
  const agent = agentMap.value[member.agentId]
  if (agent && !member.name) member.name = agent.name
  member.toolAllow = null
  member.skillAllow = null
  member.mcpAllow = null
}

function onNestedTeamChanged(member: DraftMember) {
  if (!member.teamId) return
  member.agentId = ''
  const team = teams.value.find(item => item.id === member.teamId)
  if (team && !member.name) member.name = team.name
  member.toolAllow = null
  member.skillAllow = null
  member.mcpAllow = null
}

function openScope(member: DraftMember) {
  scopeMember.value = member
  scopeTools.value = member.toolAllow ? [...member.toolAllow] : []
  scopeSkills.value = member.skillAllow ? [...member.skillAllow] : []
  scopeMcp.value = member.mcpAllow ? [...member.mcpAllow] : []
  scopeVisible.value = true
}

function saveScope() {
  if (!scopeMember.value) return
  scopeMember.value.toolAllow = scopeTools.value.length ? [...scopeTools.value] : null
  scopeMember.value.skillAllow = scopeSkills.value.length ? [...scopeSkills.value] : null
  scopeMember.value.mcpAllow = scopeMcp.value.length ? [...scopeMcp.value] : null
  scopeVisible.value = false
}

function resetScope() {
  scopeTools.value = []
  scopeSkills.value = []
  scopeMcp.value = []
}

async function submitTeam() {
  formErrors.value = []
  if (!form.id.trim()) formErrors.value.push('团队 ID 不能为空。')
  if (!form.name.trim()) formErrors.value.push('团队名称不能为空。')
  if (!form.members.length) formErrors.value.push('至少需要一个成员。')
  for (const member of form.members) {
    if (!member.agentId && !member.teamId) {
      formErrors.value.push(`成员 ${member.memberId || '(未命名)'} 必须选择 Agent 或嵌套团队。`)
    }
    if (member.agentId && member.teamId) {
      formErrors.value.push(`成员 ${member.memberId} 不能同时引用 Agent 与嵌套团队。`)
    }
  }
  if ((form.strategy === 'groupchat' || form.strategy === 'debate') &&
      form.members.filter(member => member.enabled && member.role !== 'supervisor').length < 2) {
    formErrors.value.push('群聊/辩论至少需要两个启用的非监督者成员。')
  }
  if (form.strategy === 'supervisor' && !form.supervisorMemberId) {
    const candidate = form.members.find(member => member.role === 'supervisor') || form.members[0]
    form.supervisorMemberId = candidate?.memberId || null
  }
  if (formErrors.value.length) return

  const payload = {
    id: form.id.trim(),
    name: form.name.trim(),
    description: form.description.trim() || null,
    strategy: form.strategy,
    failurePolicy: form.failurePolicy,
    maxMembers: form.maxMembers,
    maxConcurrency: form.maxConcurrency,
    maxDepth: form.maxDepth,
    maxTokens: form.maxTokens,
    maxWallClockSeconds: form.maxWallClockSeconds,
    maxHandoffs: form.maxHandoffs,
    maxRounds: form.maxRounds,
    maxRetries: form.maxRetries,
    supervisorMemberId: form.supervisorMemberId,
    enabled: form.enabled,
    version: form.version,
    members: form.members.map(member => ({
      memberId: member.memberId.trim(),
      agentId: member.agentId,
      teamId: member.teamId,
      name: member.name.trim(),
      role: member.role,
      sortOrder: member.sortOrder,
      weight: member.weight,
      enabled: member.enabled,
      toolAllow: member.toolAllow,
      skillAllow: member.skillAllow,
      mcpAllow: member.mcpAllow,
      instructions: member.instructions,
    })),
  }

  formSaving.value = true
  try {
    if (isEdit.value) await api.updateTeam(form.id, payload)
    else await api.createTeam(payload)
    ElMessage.success(isEdit.value ? '团队已更新' : '团队已创建')
    formVisible.value = false
    await loadTeams()
  } catch (error) {
    if (error instanceof ApiError && error.fields?.length) formErrors.value = error.fields
    else ElMessage.error(readError(error))
  } finally {
    formSaving.value = false
  }
}

async function removeTeam(team: TeamDto) {
  try {
    await ElMessageBox.confirm(`删除团队「${team.name}」？运行历史会保留。`, '删除确认', {
      type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消',
    })
    await api.deleteTeam(team.id)
    ElMessage.success('团队已删除')
    await loadTeams()
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(readError(error))
  }
}

function openRun(team: TeamDto) {
  runTarget.value = team
  runGoal.value = ''
  runInput.value = ''
  runVisible.value = true
}

async function submitRun() {
  if (!runTarget.value) return
  if (runGoal.value.trim().length < 2) {
    ElMessage.warning('请输入至少 2 个字符的团队目标')
    return
  }
  runStarting.value = true
  try {
    const run = await api.startTeamRun({
      teamId: runTarget.value.id,
      goal: runGoal.value.trim(),
      input: runInput.value.trim() || null,
    })
    runVisible.value = false
    tab.value = 'runs'
    await loadRuns()
    await openMonitor(run)
  } catch (error) {
    ElMessage.error(readError(error))
  } finally {
    runStarting.value = false
  }
}

async function refreshDetail() {
  if (!activeRunId.value) return
  try {
    const result = await api.teamRun(activeRunId.value)
    detail.value = result
    for (const agent of result.agents) {
      if (!liveOutputs[agent.id] && agent.outputText) liveOutputs[agent.id] = agent.outputText
    }
    if (!selectedAgentId.value && result.agents.length) selectedAgentId.value = result.agents[0].id
    if (isTerminal(result.run.status)) {
      closeStream()
      stopPolling()
    }
  } catch (error) {
    if (monitorVisible.value) ElMessage.error(readError(error))
  }
}

async function openMonitor(run: TeamRunSummary) {
  activeRunId.value = run.id
  monitorVisible.value = true
  monitorLoading.value = true
  detail.value = null
  selectedAgentId.value = ''
  timeline.value = []
  lastSeq.value = 0
  streamStopped = false
  for (const key of Object.keys(liveOutputs)) delete liveOutputs[key]
  try {
    await refreshDetail()
    await nextTick()
    // 已完成的历史运行也要回放事件时间线：refreshDetail 的终态收尾不应阻止首次订阅。
    streamStopped = false
    void connectStream()
    startPolling()
  } finally {
    monitorLoading.value = false
  }
}

function startPolling() {
  stopPolling()
  pollTimer = window.setInterval(() => { void refreshDetail() }, 2500)
}

function stopPolling() {
  if (pollTimer !== null) {
    window.clearInterval(pollTimer)
    pollTimer = null
  }
}

function closeStream() {
  streamStopped = true
  streamAbort?.abort()
  streamAbort = null
}

async function connectStream() {
  if (!activeRunId.value || streamStopped) return
  const controller = new AbortController()
  streamAbort = controller
  try {
    const response = await fetch(
      `/api/team-runs/${encodeURIComponent(activeRunId.value)}/events?afterSeq=${lastSeq.value}`,
      { headers: { Authorization: `Bearer ${getToken()}` }, signal: controller.signal },
    )
    if (!response.ok || !response.body) return
    const reader = response.body.getReader()
    const decoder = new TextDecoder()
    let buffer = ''
    while (true) {
      const { value, done } = await reader.read()
      if (done) break
      buffer += decoder.decode(value, { stream: true })
      let boundary = buffer.indexOf('\n\n')
      while (boundary >= 0) {
        const block = buffer.slice(0, boundary)
        buffer = buffer.slice(boundary + 2)
        handleBlock(block)
        boundary = buffer.indexOf('\n\n')
      }
    }
  } catch (error) {
    if ((error as Error)?.name === 'AbortError') return
  }
  if (!streamStopped) {
    window.setTimeout(() => { void connectStream() }, 1200)
  }
}

function handleBlock(block: string) {
  let event = 'message'
  let id = 0
  const dataLines: string[] = []
  for (const line of block.split('\n')) {
    if (line.startsWith(':')) continue
    if (line.startsWith('event:')) event = line.slice(6).trim()
    else if (line.startsWith('id:')) id = Number(line.slice(3).trim()) || 0
    else if (line.startsWith('data:')) dataLines.push(line.slice(5).trim())
  }
  if (!dataLines.length) return
  if (id > lastSeq.value) lastSeq.value = id
  let data: any = {}
  try { data = JSON.parse(dataLines.join('\n')) } catch { return }
  handleEvent(event, data)
}

function handleEvent(event: string, data: any) {
  const at = new Date().toISOString()
  switch (event) {
    case 'team_agent_start':
      timeline.value.push({ type: 'start', at, title: `${data.memberId} 开始执行`, detail: data.briefPreview })
      void refreshDetail()
      break
    case 'team_agent_delta':
      if (data.agentRunId) liveOutputs[data.agentRunId] = (liveOutputs[data.agentRunId] || '') + (data.text || '')
      break
    case 'tool_start':
      timeline.value.push({ type: 'tool', at, title: `${data.memberId} 调用工具 ${data.name}`, detail: data.argumentsPreview })
      break
    case 'tool_end':
      timeline.value.push({
        type: data.isError ? 'error' : 'tool', at,
        title: `${data.memberId} 工具 ${data.name} ${data.status}`,
        detail: data.errorCode || data.preview,
      })
      break
    case 'handoff':
      upsertHandoff(data, at)
      void refreshDetail()
      break
    case 'task_complete':
      timeline.value.push({ type: 'complete', at, title: `${data.memberId} ${data.status}`, detail: data.error || data.textPreview })
      void refreshDetail()
      break
    case 'approval_required':
      timeline.value.push({ type: 'approval', at, title: `${data.memberId} 等待审批：${data.name}`, detail: data.argumentsPreview, callId: data.callId })
      break
    case 'approval_decided': {
      const target = [...timeline.value].reverse().find(item => item.type === 'approval' && item.callId === data.callId)
      if (target) {
        target.resolved = true
        target.detail = `${data.approved ? '已批准' : '已拒绝'} · ${target.detail || ''}`
      }
      break
    }
    case 'user_input_required':
      timeline.value.push({
        type: 'ask', at,
        title: `${data.memberId} 需要补充信息${data.title ? `：${data.title}` : ''}`,
        detail: data.question || (data.questions || []).map((q: TeamQuestion) => q.question).join('；'),
        sessionId: data.sessionId,
        elicitationId: data.id,
        questions: data.questions || [],
        answers: {},
      })
      break
    case 'user_input_resolved': {
      const target = [...timeline.value].reverse().find(item => item.type === 'ask' && item.elicitationId === data.id)
      if (target) {
        target.resolved = true
        target.detail = `已回答：${data.answer || ''}`
      }
      break
    }
    case 'user_input_cancelled': {
      const target = [...timeline.value].reverse().find(item => item.type === 'ask' && item.elicitationId === data.id)
      if (target) {
        target.resolved = true
        target.detail = `问题已取消：${data.reason || ''}`
      }
      break
    }
    case 'team_budget_warning':
    case 'warning':
      timeline.value.push({ type: 'warn', at, title: data.message || `预算提示：${data.kind}`, detail: `${data.used ?? ''}/${data.limit ?? ''}` })
      break
    case 'error':
      timeline.value.push({ type: 'error', at, title: data.message || '运行错误', detail: data.code })
      break
    case 'team_run_paused':
      timeline.value.push({ type: 'warn', at, title: '运行已暂停' })
      void refreshDetail()
      break
    case 'team_run_resumed':
      timeline.value.push({ type: 'start', at, title: '运行已恢复' })
      void refreshDetail()
      break
    case 'team_run_recovered':
      timeline.value.push({ type: 'start', at, title: '从检查点恢复运行', detail: '已完成的成员不会重复执行' })
      void refreshDetail()
      break
    case 'team_checkpoint':
      timeline.value.push({
        type: 'checkpoint', at,
        title: `检查点 · 轮次 ${(data.round ?? 0) + 1}${data.roundStep ? ` / 步骤 ${data.roundStep}` : ''}`,
        detail: `${data.members ?? 0} 个成员结果`,
      })
      break
    case 'team_repeat_detected':
      timeline.value.push({
        type: 'warn', at,
        title: `${data.memberId} 重复发言（连续 ${data.streak ?? 1} 次）`,
        detail: '编排器会熔断重复内容，避免无界循环',
      })
      break
    case 'team_round_budget':
      timeline.value.push({
        type: 'warn', at,
        title: `第 ${(data.round ?? 0) + 1} 轮预算不足：${data.reason ?? 'tokens'}`,
        detail: `${data.used ?? ''}/${data.limit ?? ''}`,
      })
      break
    case 'team_descendants_superseded':
      timeline.value.push({
        type: 'warn', at,
        title: `父运行恢复：已终止 ${data.count ?? 0} 个旧嵌套子运行`,
        detail: '避免子团队被重复执行',
      })
      void refreshDetail()
      break
    case 'team_run_recover_rejected':
      timeline.value.push({
        type: 'error', at,
        title: `恢复被拒绝：${data.reason ?? ''}`,
        detail: data.status || data.leaseUntil || '',
      })
      break
    case 'team_checkpoint_fingerprint_missing':
      timeline.value.push({ type: 'checkpoint', at, title: '旧版检查点无配置指纹', detail: data.note })
      break
    case 'team_agent_retry':
      timeline.value.push({ type: 'warn', at, title: `${data.memberId} 第 ${data.attempt} 次重试`, detail: data.error })
      break
    case 'team_message':
      timeline.value.push({ type: 'message', at, title: `${data.memberId} 第 ${(data.round ?? 0) + 1} 轮发言`, detail: data.textPreview })
      break
    case 'team_message_invalid':
      timeline.value.push({ type: 'warn', at, title: `${data.memberId} 无效发言`, detail: data.error })
      break
    case 'team_nested_start':
      timeline.value.push({ type: 'start', at, title: `${data.memberId} 启动嵌套团队 ${data.childTeamId}`, detail: `深度 ${data.depth}` })
      break
    case 'team_nested_complete':
      timeline.value.push({ type: 'complete', at, title: `${data.memberId} 嵌套团队 ${data.status}`, detail: data.childRunId })
      break
    case 'run_complete':
      timeline.value.push({ type: 'complete', at, title: `运行 ${data.status}`, detail: data.error })
      void refreshDetail()
      closeStream()
      stopPolling()
      void loadRuns()
      break
    default:
      break
  }
}

async function pauseRun() {
  if (!activeRunId.value) return
  try {
    await api.pauseTeamRun(activeRunId.value)
    ElMessage.success('已暂停调度（运行中的子智能体会自然结束）')
    await refreshDetail()
  } catch (error) { ElMessage.error(readError(error)) }
}

async function resumeRun() {
  if (!activeRunId.value) return
  try {
    await api.resumeTeamRun(activeRunId.value)
    ElMessage.success('已恢复')
    await refreshDetail()
  } catch (error) { ElMessage.error(readError(error)) }
}

/** 交接会按 pending/accepted/completed 多次上报，同一 handoffId 原地更新，避免时间线重复。 */
function upsertHandoff(data: any, at: string) {  const title = `${data.fromMemberId} → ${data.toMemberId}`
  const detail = `${handoffStatusText(data.status || 'pending')}${data.reason ? ` · ${data.reason}` : ''}`
  const existing = handoffIndex[data.handoffId]
  if (existing !== undefined && timeline.value[existing]) {
    timeline.value[existing].title = title
    timeline.value[existing].detail = detail
    return
  }
  timeline.value.push({ type: 'handoff', at, title, detail, handoffId: data.handoffId })
  handoffIndex[data.handoffId] = timeline.value.length - 1
}

async function decideApprovalItem(item: TeamTimelineItem, approved: boolean) {
  if (!item.callId || item.resolved) return
  try {
    await api.decideApproval(item.callId, approved, 'once')
    item.resolved = true
    item.detail = `${approved ? '已批准' : '已拒绝'} · ${item.detail || ''}`
    ElMessage.success(approved ? '已批准该工具调用' : '已拒绝该工具调用')
  } catch (error) { ElMessage.error(readError(error)) }
}

/** 团队内反问：按题目把选项/文本组装成 answers 契约，走会话反问接口唤醒成员。 */
function setAnswer(item: TeamTimelineItem, questionId: string, value: string | string[]) {
  if (!item.answers) item.answers = {}
  item.answers[questionId] = value
}

async function answerQuestion(item: TeamTimelineItem) {
  if (!item.sessionId || !item.elicitationId || item.resolved) return
  const questions = item.questions || []
  const answers = questions.map(question => {
    const value = item.answers?.[question.id]
    if (Array.isArray(value)) {
      return { questionId: question.id, answer: '', selected: value }
    }
    const text = (value || '').trim()
    return { questionId: question.id, answer: question.options?.length ? '' : text, selected: question.options?.length && text ? [text] : [] }
  })
  if (!answers.length) {
    ElMessage.warning('没有可回答的问题')
    return
  }
  try {
    await api.answerElicitation(item.sessionId, item.elicitationId, {
      answers,
      answer: '',
      selected: [],
      dismissed: false,
    })
    item.resolved = true
    item.detail = '已回答，成员继续执行'
    ElMessage.success('已提交回答')
  } catch (error) { ElMessage.error(readError(error)) }
}

async function dismissQuestion(item: TeamTimelineItem) {
  if (!item.sessionId || !item.elicitationId || item.resolved) return
  try {
    await api.dismissElicitation(item.sessionId, item.elicitationId)
    item.resolved = true
    item.detail = '已跳过该问题（成员按默认继续）'
  } catch (error) { ElMessage.error(readError(error)) }
}

async function recoverRun() {
  if (!activeRunId.value) return
  try {
    await api.recoverTeamRun(activeRunId.value)
    ElMessage.success('已从检查点恢复，已完成成员不会重跑')
    await refreshDetail()
    await loadRuns()
  } catch (error) { ElMessage.error(readError(error)) }
}

async function cancelRun(run?: TeamRunSummary) {
  const id = run?.id || activeRunId.value
  if (!id) return
  try {
    await ElMessageBox.confirm('取消会向所有子运行传播，且不可恢复。', '取消运行', {
      type: 'warning', confirmButtonText: '取消运行', cancelButtonText: '返回',
    })
    await api.cancelTeamRun(id)
    ElMessage.success('已取消')
    await loadRuns()
    if (id === activeRunId.value) await refreshDetail()
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(readError(error))
  }
}

function buildTree(agents: TeamRunDetail['agents']) {
  const children = new Map<string, TeamRunDetail['agents']>()
  const roots: TeamRunDetail['agents'] = []
  for (const agent of agents) {
    const parent = agent.parentAgentRunId || ''
    if (!parent) roots.push(agent)
    else {
      const list = children.get(parent) || []
      list.push(agent)
      children.set(parent, list)
    }
  }
  const rows: Array<{ agent: TeamRunDetail['agents'][number]; depth: number }> = []
  const walk = (agent: TeamRunDetail['agents'][number], depth: number) => {
    rows.push({ agent, depth })
    for (const child of children.get(agent.id) || []) walk(child, depth + 1)
  }
  roots.sort(byTime).forEach(agent => walk(agent, 0))
  for (const agent of agents) {
    if (!rows.some(row => row.agent.id === agent.id)) rows.push({ agent, depth: 0 })
  }
  return rows
}

function byTime(a: TeamRunDetail['agents'][number], b: TeamRunDetail['agents'][number]) {
  return new Date(a.createdAt).getTime() - new Date(b.createdAt).getTime()
}

function isTerminal(status: string) {
  return ['completed', 'partial', 'failed', 'cancelled', 'timedout', 'budget_exhausted', 'interrupted'].includes(status)
}

function statusType(status: string) {
  if (status === 'completed') return 'success'
  if (status === 'partial' || status === 'paused') return 'warning'
  if (status === 'running' || status === 'queued') return 'primary'
  if (status === 'cancelled' || status === 'interrupted') return 'info'
  return 'danger'
}

function statusText(status: string) {
  const map: Record<string, string> = {
    queued: '排队', running: '运行中', paused: '已暂停', completed: '完成', partial: '部分成功',
    failed: '失败', cancelled: '已取消', timedout: '超时', budget_exhausted: '预算耗尽', interrupted: '已中断',
    pending: '等待', skipped: '跳过',
  }
  return map[status] || status
}

function strategyText(strategy: string) {
  return {
    sequential: '顺序', parallel: '并行', supervisor: '监督者',
    groupchat: '群聊', debate: '辩论',
  }[strategy] || strategy
}

function handoffStatusText(status: string) {
  return { pending: '待接受', accepted: '已接受', completed: '已完成', rejected: '已拒绝' }[status] || status
}

function handoffStatusType(status: string) {
  if (status === 'completed') return 'success'
  if (status === 'pending') return 'info'
  if (status === 'accepted') return 'primary'
  if (status === 'rejected') return 'danger'
  return 'info'
}

function roleText(role: string) {
  return { lead: '负责人', worker: '成员', supervisor: '监督者', reviewer: '复核' }[role] || role
}

function formatTime(value?: string | null) {
  if (!value) return '—'
  return new Date(value).toLocaleString('zh-CN', { hour12: false })
}

function formatDuration(ms: number) {
  if (!ms) return '—'
  if (ms < 1000) return `${ms}ms`
  const seconds = Math.round(ms / 1000)
  if (seconds < 60) return `${seconds}s`
  return `${Math.floor(seconds / 60)}m${seconds % 60}s`
}

function progressText(run: TeamRunSummary) {
  return `${run.completedCount}/${run.agentCount || '—'}`
}

function readError(error: unknown) {
  if (error instanceof ApiError) return error.fields?.length ? error.fields.join('；') : error.message
  if (error instanceof Error) return error.message
  return String(error)
}
</script>

<template>
  <section class="page-panel team-page">
    <div class="inline-page-head">
      <h2>多智能体</h2>
      <p>团队定义复用现有 Agent 档案；每个成员独立会话、独立预算，默认只接收任务简报与显式产物。</p>
    </div>

    <el-tabs v-model="tab" class="team-tabs">
      <el-tab-pane label="团队" name="teams">
        <div class="admin-toolbar">
          <div>
            <b>团队定义</b>
            <span class="admin-sub">顺序 / 并行 / 监督者交接 / 群聊 / 辩论；预算与失败策略在启动时快照。</span>
          </div>
          <div class="toolbar-actions">
            <el-input
              v-model="teamKeyword" size="small" clearable placeholder="搜索团队 ID / 名称"
              style="width: 220px" aria-label="搜索团队" @keyup.enter="searchTeams" @clear="searchTeams"
            />
            <el-button size="small" @click="searchTeams">查询</el-button>
            <PermissionButton v-if="canCreate" code="teams.create" type="primary" @click="openCreate">新建团队</PermissionButton>
          </div>
        </div>

        <div v-if="isNarrow" class="mobile-list">
          <article
            v-for="team in teams" :key="team.id" class="mobile-card" tabindex="0"
            role="group" :aria-label="`团队 ${team.name}`"
            @keydown.enter="canEdit && openEdit(team)"
          >
            <div class="mobile-card-head">
              <b>{{ team.name }}</b>
              <el-tag size="small" :type="team.strategy === 'supervisor' ? 'warning' : team.strategy === 'parallel' ? 'success' : 'info'">
                {{ strategyText(team.strategy) }}
              </el-tag>
            </div>
            <div class="muted mono">{{ team.id }}</div>
            <div class="mobile-meta">
              <span>成员 {{ team.memberCount }}</span>
              <span>并发 {{ team.maxConcurrency }}</span>
              <span>token {{ team.maxTokens }}</span>
              <span>{{ team.maxWallClockSeconds }}s</span>
            </div>
            <div class="mobile-meta">
              <span>最近运行：</span>
              <el-tag v-if="team.lastRun" size="small" :type="statusType(team.lastRun.status)">
                {{ statusText(team.lastRun.status) }}
              </el-tag>
              <span v-else class="muted">—</span>
              <el-tag v-if="!team.enabled" size="small" type="warning">停用</el-tag>
            </div>
            <div class="mobile-actions">
              <el-button v-if="canRun && team.enabled" size="small" type="primary" @click="openRun(team)">运行</el-button>
              <el-button v-if="canEdit" size="small" @click="openEdit(team)">编辑</el-button>
              <el-button v-if="canDelete && !team.isSystem" size="small" type="danger" plain @click="removeTeam(team)">删除</el-button>
            </div>
          </article>
          <div v-if="!teams.length && !teamLoading" class="muted empty-hint">暂无团队</div>
        </div>
        <el-table v-else v-loading="teamLoading" :data="teams" size="small" class="team-table" row-key="id">
          <el-table-column prop="name" label="团队" min-width="180">
            <template #default="{ row }">
              <div class="team-name">
                <b>{{ row.name }}</b>
                <el-tag v-if="row.isSystem" size="small" type="info">内置</el-tag>
                <el-tag v-if="!row.enabled" size="small" type="warning">停用</el-tag>
              </div>
              <div class="muted mono">{{ row.id }}</div>
            </template>
          </el-table-column>
          <el-table-column label="策略" width="110">
            <template #default="{ row }">
              <el-tag size="small" :type="row.strategy === 'supervisor' ? 'warning' : row.strategy === 'parallel' ? 'success' : 'info'">
                {{ strategyText(row.strategy) }}
              </el-tag>
            </template>
          </el-table-column>
          <el-table-column label="成员" width="80">
            <template #default="{ row }">{{ row.memberCount }}</template>
          </el-table-column>
          <el-table-column label="预算" min-width="170">
            <template #default="{ row }">
              <span class="muted">
                并发 {{ row.maxConcurrency }} · token {{ row.maxTokens }} · {{ row.maxWallClockSeconds }}s
              </span>
            </template>
          </el-table-column>
          <el-table-column label="最近运行" width="110">
            <template #default="{ row }">
              <el-tag v-if="row.lastRun" size="small" :type="statusType(row.lastRun.status)">
                {{ statusText(row.lastRun.status) }}
              </el-tag>
              <span v-else class="muted">—</span>
            </template>
          </el-table-column>
          <el-table-column label="操作" width="230" fixed="right">
            <template #default="{ row }">
              <el-button v-if="canRun && row.enabled" link type="primary" size="small" @click="openRun(row)">运行</el-button>
              <el-button v-if="canEdit" link size="small" @click="openEdit(row)">编辑</el-button>
              <el-button v-if="canDelete && !row.isSystem" link type="danger" size="small" @click="removeTeam(row)">删除</el-button>
            </template>
          </el-table-column>
        </el-table>
        <ListPager
          v-model:page="teamPage" v-model:page-size="teamPageSize" :total="teamTotal"
          @change="loadTeams"
        />
      </el-tab-pane>

      <el-tab-pane label="运行" name="runs">
        <div class="admin-toolbar">
          <div>
            <b>运行监控</b>
            <span class="admin-sub">运行树、时间线、逐 Agent 输出；取消会向全部子运行传播。</span>
          </div>
          <div class="toolbar-actions">
            <el-select v-model="runStatus" size="small" clearable placeholder="全部状态" style="width: 130px" @change="filterRuns">
              <el-option label="排队" value="queued" />
              <el-option label="运行中" value="running" />
              <el-option label="已暂停" value="paused" />
              <el-option label="完成" value="completed" />
              <el-option label="部分成功" value="partial" />
              <el-option label="失败" value="failed" />
              <el-option label="已取消" value="cancelled" />
              <el-option label="预算耗尽" value="budget_exhausted" />
              <el-option label="已中断" value="interrupted" />
            </el-select>
            <el-select v-model="runTeam" size="small" clearable placeholder="全部团队" style="width: 160px" @change="filterRuns">
              <el-option v-for="team in teams" :key="team.id" :label="team.name" :value="team.id" />
            </el-select>
            <el-button size="small" @click="loadRuns">刷新</el-button>
          </div>
        </div>

        <div v-if="isNarrow" class="mobile-list">
          <article
            v-for="run in runs" :key="run.id" class="mobile-card" tabindex="0"
            role="group" :aria-label="`运行 ${run.teamName}`"
            @keydown.enter="openMonitor(run)"
          >
            <div class="mobile-card-head">
              <b>{{ run.teamName }}</b>
              <el-tag size="small" :type="statusType(run.status)">{{ statusText(run.status) }}</el-tag>
            </div>
            <div class="goal-line">{{ run.goal }}</div>
            <div class="muted mono">{{ run.id }}</div>
            <div class="mobile-meta">
              <span>进度 {{ progressText(run) }}</span>
              <span>token {{ run.inputTokens + run.outputTokens }}</span>
              <span>耗时 {{ formatDuration(run.durationMs) }}</span>
            </div>
            <div class="mobile-meta">
              <span>发起人 {{ run.createdBy || '—' }}</span>
              <span>{{ formatTime(run.createdAt) }}</span>
            </div>
            <div class="mobile-actions">
              <el-button size="small" type="primary" @click="openMonitor(run)">监控</el-button>
              <el-button v-if="canCancel && !isTerminal(run.status)" size="small" type="danger" plain @click="cancelRun(run)">取消</el-button>
            </div>
          </article>
          <div v-if="!runs.length && !runLoading" class="muted empty-hint">暂无运行</div>
        </div>
        <el-table v-else v-loading="runLoading" :data="runs" size="small" class="team-table" row-key="id">
          <el-table-column label="运行" min-width="220">
            <template #default="{ row }">
              <div class="team-name">
                <el-tag size="small" :type="statusType(row.status)">{{ statusText(row.status) }}</el-tag>
                <b>{{ row.teamName }}</b>
              </div>
              <div class="muted goal-line">{{ row.goal }}</div>
              <div class="muted mono">{{ row.id }}</div>
            </template>
          </el-table-column>
          <el-table-column label="进度" width="90">
            <template #default="{ row }">{{ progressText(row) }}</template>
          </el-table-column>
          <el-table-column label="token" width="100">
            <template #default="{ row }">{{ row.inputTokens + row.outputTokens }}</template>
          </el-table-column>
          <el-table-column label="耗时" width="90">
            <template #default="{ row }">{{ formatDuration(row.durationMs) }}</template>
          </el-table-column>
          <el-table-column label="发起人" width="110">
            <template #default="{ row }">{{ row.createdBy || '—' }}</template>
          </el-table-column>
          <el-table-column label="创建时间" width="160">
            <template #default="{ row }">{{ formatTime(row.createdAt) }}</template>
          </el-table-column>
          <el-table-column label="操作" width="170" fixed="right">
            <template #default="{ row }">
              <el-button link type="primary" size="small" @click="openMonitor(row)">监控</el-button>
              <el-button v-if="canCancel && !isTerminal(row.status)" link type="danger" size="small" @click="cancelRun(row)">取消</el-button>
            </template>
          </el-table-column>
        </el-table>
        <ListPager
          v-model:page="runPage" v-model:page-size="runPageSize" :total="runTotal"
          @change="loadRuns"
        />
      </el-tab-pane>
    </el-tabs>

    <el-dialog v-model="formVisible" :title="editingTitle" width="min(1080px, 96vw)" append-to-body destroy-on-close>
      <div v-if="formErrors.length" class="form-errors" role="alert">
        <div v-for="error in formErrors" :key="error">· {{ error }}</div>
      </div>
      <el-form label-position="top" class="team-form">
        <div class="form-grid">
          <el-form-item label="团队 ID" required>
            <el-input v-model="form.id" :disabled="isEdit" maxlength="64" placeholder="如 research-team" />
          </el-form-item>
          <el-form-item label="名称" required>
            <el-input v-model="form.name" maxlength="128" />
          </el-form-item>
          <el-form-item label="策略">
            <el-select v-model="form.strategy" style="width: 100%">
              <el-option label="顺序 pipeline" value="sequential" />
              <el-option label="并行 fan-out/fan-in" value="parallel" />
              <el-option label="监督者 + 交接" value="supervisor" />
              <el-option label="群聊（有界轮次）" value="groupchat" />
              <el-option label="辩论（正反 + 评审）" value="debate" />
            </el-select>
          </el-form-item>
          <el-form-item label="失败策略">
            <el-select v-model="form.failurePolicy" style="width: 100%">
              <el-option label="快速失败" value="fail_fast" />
              <el-option label="继续（允许部分成功）" value="continue" />
            </el-select>
          </el-form-item>
        </div>

        <el-form-item label="描述">
          <el-input v-model="form.description" type="textarea" :rows="2" maxlength="512" />
        </el-form-item>

        <div class="budget-grid">
          <el-form-item label="最大成员数"><el-input-number v-model="form.maxMembers" :min="1" :max="50" /></el-form-item>
          <el-form-item label="并发上限"><el-input-number v-model="form.maxConcurrency" :min="1" :max="16" /></el-form-item>
          <el-form-item label="最大深度"><el-input-number v-model="form.maxDepth" :min="0" :max="4" /></el-form-item>
          <el-form-item label="token 预算"><el-input-number v-model="form.maxTokens" :min="0" :step="1000" /></el-form-item>
          <el-form-item label="墙钟（秒）"><el-input-number v-model="form.maxWallClockSeconds" :min="0" :step="30" /></el-form-item>
          <el-form-item label="移交上限"><el-input-number v-model="form.maxHandoffs" :min="0" /></el-form-item>
          <el-form-item v-if="form.strategy === 'groupchat' || form.strategy === 'debate'" label="最大轮次">
            <el-input-number v-model="form.maxRounds" :min="1" :max="20" />
          </el-form-item>
          <el-form-item label="失败重试"><el-input-number v-model="form.maxRetries" :min="0" :max="3" /></el-form-item>
          <el-form-item v-if="form.strategy === 'supervisor'" label="监督者成员">
            <el-select v-model="form.supervisorMemberId" clearable style="width: 100%" placeholder="自动（role=supervisor）">
              <el-option v-for="member in form.members" :key="member.memberId" :label="`${member.name || member.memberId} (${member.memberId})`" :value="member.memberId" />
            </el-select>
          </el-form-item>
        </div>

        <div class="members-head">
          <b>成员</b>
          <span class="muted">成员只能收窄 Agent 工具/技能/MCP；留空表示继承档案。引用的嵌套团队受 MaxDepth 与环检测约束。</span>
          <el-button size="small" @click="addMember">添加成员</el-button>
        </div>
        <div class="member-list">
          <div v-for="(member, index) in form.members" :key="index" class="member-card">
            <div class="member-grid">
              <el-form-item label="成员 ID">
                <el-input v-model="member.memberId" maxlength="64" />
              </el-form-item>
              <el-form-item label="嵌套团队">
                <el-select v-model="member.teamId" filterable clearable style="width: 100%" placeholder="引用另一个团队" @change="onNestedTeamChanged(member)">
                  <el-option v-for="team in nestedTeamOptions" :key="team.id" :label="`${team.name} (${team.id})`" :value="team.id" />
                </el-select>
              </el-form-item>
              <el-form-item label="Agent">
                <el-select v-model="member.agentId" filterable clearable style="width: 100%" :disabled="!!member.teamId" @change="onAgentChanged(member)">
                  <el-option v-for="agent in agents" :key="agent.id" :label="`${agent.name} (${agent.id})`" :value="agent.id" />
                </el-select>
              </el-form-item>
              <el-form-item label="显示名">
                <el-input v-model="member.name" maxlength="128" />
              </el-form-item>
              <el-form-item label="角色">
                <el-select v-model="member.role" style="width: 100%">
                  <el-option label="负责人" value="lead" />
                  <el-option label="成员" value="worker" />
                  <el-option label="监督者" value="supervisor" />
                  <el-option label="复核" value="reviewer" />
                </el-select>
              </el-form-item>
              <el-form-item label="顺序">
                <el-input-number v-model="member.sortOrder" :min="0" />
              </el-form-item>
              <el-form-item label="权重">
                <el-input-number v-model="member.weight" :min="1" :max="100" />
              </el-form-item>
              <el-form-item label="启用">
                <el-switch v-model="member.enabled" />
              </el-form-item>
            </div>
            <el-form-item label="附加指令">
              <el-input v-model="member.instructions" type="textarea" :rows="2" placeholder="只写该成员需要知道的角色约束；不会共享父会话历史。" />
            </el-form-item>
            <div class="member-actions">
              <el-button size="small" :disabled="!!member.teamId" @click="openScope(member)">能力收窄</el-button>
              <el-button size="small" type="danger" plain :disabled="form.members.length <= 1" @click="removeMember(index)">移除</el-button>
            </div>
          </div>
        </div>
        <el-form-item label="启用团队">
          <el-switch v-model="form.enabled" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="formVisible = false">取消</el-button>
        <el-button type="primary" :loading="formSaving" @click="submitTeam">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="scopeVisible" title="能力收窄" width="min(680px, 94vw)" append-to-body>
      <template v-if="scopeMember">
        <p class="muted">留空 = 继承 Agent「{{ scopeMember.agentId }}」的完整有效能力；选择后只保留选中项。</p>
        <el-form label-position="top">
          <el-form-item label="工具">
            <el-select v-model="scopeTools" multiple filterable clearable style="width: 100%" placeholder="继承全部工具">
              <el-option v-for="tool in scopeToolsSource" :key="tool.name" :label="`${tool.name} · ${tool.category}`" :value="tool.name" />
            </el-select>
          </el-form-item>
          <el-form-item label="技能">
            <el-select v-model="scopeSkills" multiple filterable clearable style="width: 100%" placeholder="继承全部技能">
              <el-option v-for="skill in scopeSkillsSource" :key="skill" :label="skill" :value="skill" />
            </el-select>
          </el-form-item>
          <el-form-item label="MCP 服务器">
            <el-select v-model="scopeMcp" multiple filterable clearable style="width: 100%" placeholder="继承全部 MCP 服务器">
              <el-option v-for="server in scopeMcpSource" :key="server" :label="server" :value="server" />
            </el-select>
          </el-form-item>
        </el-form>
      </template>
      <template #footer>
        <el-button @click="resetScope">全部继承</el-button>
        <el-button @click="scopeVisible = false">取消</el-button>
        <el-button type="primary" @click="saveScope">应用</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="runVisible" title="启动团队运行" width="min(640px, 94vw)" append-to-body>
      <el-form label-position="top">
        <el-form-item label="团队">
          <el-input :model-value="runTarget?.name" disabled />
        </el-form-item>
        <el-form-item label="团队目标" required>
          <el-input v-model="runGoal" type="textarea" :rows="3" maxlength="20000" show-word-limit placeholder="描述要完成的目标；子智能体只会看到与各自任务相关的简报。" />
        </el-form-item>
        <el-form-item label="显式输入（可选）">
          <el-input v-model="runInput" type="textarea" :rows="4" placeholder="JSON / 文本；这是唯一会传给成员的共享上下文。" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="runVisible = false">取消</el-button>
        <el-button type="primary" :loading="runStarting" @click="submitRun">启动</el-button>
      </template>
    </el-dialog>

    <el-drawer v-model="monitorVisible" size="min(1100px, 96vw)" title="运行监控" destroy-on-close>
      <div v-loading="monitorLoading" class="monitor">
        <template v-if="detail">
          <div class="monitor-head">
            <div>
              <div class="team-name">
                <el-tag size="small" :type="statusType(detail.run.status)">{{ statusText(detail.run.status) }}</el-tag>
                <b>{{ detail.run.teamName }}</b>
                <span class="muted mono">{{ detail.run.id }}</span>
              </div>
              <p class="goal-line">{{ detail.run.goal }}</p>
              <p v-if="detail.run.error" class="error-line">{{ detail.run.error }}</p>
            </div>
            <div class="monitor-actions">
              <el-button
                v-if="canRun && detail.run.status === 'running'"
                size="small" aria-label="暂停运行" @click="pauseRun"
              >暂停</el-button>
              <el-button
                v-if="canRun && detail.run.status === 'paused'"
                size="small" type="primary" aria-label="恢复运行" @click="resumeRun"
              >恢复</el-button>
              <el-button
                v-if="canRun && detail.run.status === 'interrupted' && detail.hasCheckpoint"
                size="small" type="warning" aria-label="从检查点恢复" @click="recoverRun"
              >从检查点恢复</el-button>
              <el-button
                v-if="canCancel && !isTerminal(detail.run.status)"
                size="small" type="danger" plain aria-label="取消运行" @click="cancelRun()"
              >取消</el-button>
            </div>
          </div>

          <div class="budget-bar">
            <div class="budget-labels">
              <span>token 预算</span>
              <span>{{ detail.usage.totalTokens }} / {{ detail.budget?.maxTokens || '不限' }}</span>
            </div>
            <el-progress :percentage="tokenPercent" :status="tokenPercent >= 100 ? 'exception' : undefined" :show-text="false" />
            <div class="budget-labels muted">
              <span>墙钟 {{ formatDuration(detail.usage.wallClockMs) }} · 交接 {{ detail.usage.handoffs }} / {{ detail.budget?.maxHandoffs || '不限' }}<template v-if="detail.budget?.maxRounds"> · 轮次上限 {{ detail.budget.maxRounds }}</template></span>
              <span>成员 {{ detail.usage.agentRuns }} · 完成 {{ detail.agents.filter(a => a.status === 'completed').length }}</span>
            </div>
          </div>

          <div class="monitor-grid">
            <div class="tree-panel">
              <div class="panel-title">运行树</div>
              <button
                v-for="row in treeRows" :key="row.agent.id"
                class="tree-row" :class="{ active: selectedAgentId === row.agent.id }"
                :style="{ paddingLeft: `${12 + row.depth * 16}px` }"
                type="button" @click="selectedAgentId = row.agent.id"
              >
                <el-tag size="small" :type="statusType(row.agent.status)">{{ statusText(row.agent.status) }}</el-tag>
                <span class="tree-name">{{ row.agent.memberId }}</span>
                <span class="muted mono tree-agent">{{ row.agent.agentId }}</span>
              </button>
              <div v-if="!treeRows.length" class="muted empty-hint">等待子智能体启动…</div>

              <div class="panel-title handoff-title">交接</div>
              <div v-for="handoff in detail.handoffs" :key="handoff.id" class="handoff-row">
                <span class="mono">
                  {{ handoff.fromMemberId }} → {{ handoff.toMemberId }}
                  <el-tag size="small" :type="handoffStatusType(handoff.status)">{{ handoffStatusText(handoff.status) }}</el-tag>
                  <span v-if="handoff.payloadJson" class="muted">含上下文包</span>
                </span>
                <span class="muted">{{ handoff.reason }}</span>
              </div>
              <div v-if="!detail.handoffs.length" class="muted empty-hint">暂无交接</div>
            </div>

            <div class="output-panel">
              <div class="panel-title">
                逐 Agent 输出
                <span v-if="selectedAgent" class="muted">{{ selectedAgent.memberId }} · {{ roleText(selectedAgent.role) }}</span>
              </div>
              <div class="output-meta muted">
                <span>会话 {{ selectedAgent?.childSessionId || '—' }}</span>
                <span>token {{ (selectedAgent?.inputTokens || 0) + (selectedAgent?.outputTokens || 0) }}</span>
                <span>耗时 {{ formatDuration(selectedAgent?.durationMs || 0) }}</span>
              </div>
              <pre class="agent-output">{{ selectedOutput || '（暂无输出，运行中会实时追加）' }}</pre>
              <div v-if="selectedAgent?.error" class="error-line">{{ selectedAgent.error }}</div>

              <div class="panel-title timeline-title">时间线</div>
              <div class="timeline">
                <div v-for="(item, index) in timeline.slice(-120)" :key="index" class="timeline-item" :class="item.type">
                  <span class="timeline-dot" />
                  <div class="timeline-body">
                    <div class="timeline-title">{{ item.title }}</div>
                    <div v-if="item.detail" class="muted timeline-detail">{{ item.detail }}</div>
                    <div v-if="item.type === 'approval' && !item.resolved" class="timeline-actions">
                      <el-button size="small" type="primary" :disabled="!canApprove" @click="decideApprovalItem(item, true)">批准</el-button>
                      <el-button size="small" :disabled="!canApprove" @click="decideApprovalItem(item, false)">拒绝</el-button>
                    </div>
                    <div v-if="item.type === 'ask' && !item.resolved" class="ask-form">
                      <div v-for="question in item.questions" :key="question.id" class="ask-row">
                        <div class="ask-label">{{ question.question }}</div>
                        <el-select
                          v-if="question.options && question.options.length"
                          :model-value="item.answers?.[question.id]"
                          size="small" :multiple="question.type === 'multi'" placeholder="请选择"
                          @update:model-value="(value: any) => setAnswer(item, question.id, value)"
                        >
                          <el-option v-for="option in question.options" :key="option.value" :label="option.label" :value="option.value" />
                        </el-select>
                        <el-input
                          v-else
                          :model-value="String(item.answers?.[question.id] ?? '')"
                          size="small" placeholder="请输入回答"
                          @update:model-value="(value: any) => setAnswer(item, question.id, value)"
                        />
                      </div>
                      <div class="timeline-actions">
                        <el-button size="small" type="primary" @click="answerQuestion(item)">提交回答</el-button>
                        <el-button size="small" @click="dismissQuestion(item)">跳过</el-button>
                      </div>
                    </div>
                  </div>
                </div>
                <div v-if="!timeline.length" class="muted empty-hint">事件会在开始后出现。</div>
              </div>
            </div>
          </div>
        </template>
        <div v-else class="muted empty-hint">加载中…</div>
      </div>
    </el-drawer>
  </section>
</template>

<style scoped>
.team-page { display: flex; flex-direction: column; gap: 12px; }
.team-tabs { min-width: 0; }
.admin-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 12px; flex-wrap: wrap; }
.admin-sub { margin-left: 8px; font-size: 12px; color: var(--muted); }
.toolbar-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.team-name { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.mono { font-family: var(--mono); font-size: 11px; }
.muted { color: var(--muted); }
.goal-line { margin: 4px 0 0; font-size: 12px; color: var(--text-soft); overflow: hidden; text-overflow: ellipsis; display: -webkit-box; -webkit-line-clamp: 2; -webkit-box-orient: vertical; }
.error-line { color: var(--danger, #dc2626); font-size: 12px; margin-top: 4px; }
.form-errors { border: 1px solid rgba(220, 38, 38, .35); background: rgba(220, 38, 38, .08); color: var(--danger, #dc2626); border-radius: 10px; padding: 8px 12px; margin-bottom: 12px; font-size: 12.5px; }
.form-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; }
.budget-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; }
.members-head { display: flex; align-items: center; gap: 10px; margin: 10px 0; flex-wrap: wrap; }
.members-head .muted { font-size: 12px; }
.member-list { display: flex; flex-direction: column; gap: 12px; max-height: 46vh; overflow: auto; padding-right: 4px; }
.member-card { border: 1px solid var(--line); border-radius: 12px; padding: 12px; background: var(--surface-translucent); }
.member-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; }
.member-actions { display: flex; gap: 8px; justify-content: flex-end; }
.monitor { display: flex; flex-direction: column; gap: 14px; }
.monitor-head { display: flex; justify-content: space-between; gap: 12px; align-items: flex-start; flex-wrap: wrap; }
.monitor-actions { display: flex; gap: 8px; }
.budget-bar { border: 1px solid var(--line); border-radius: 12px; padding: 10px 12px; background: var(--surface-translucent); }
.budget-labels { display: flex; justify-content: space-between; gap: 10px; font-size: 12px; margin-bottom: 6px; flex-wrap: wrap; }
.monitor-grid { display: grid; grid-template-columns: 280px minmax(0, 1fr); gap: 14px; min-height: 360px; }
.tree-panel, .output-panel { border: 1px solid var(--line); border-radius: 12px; padding: 12px; background: var(--surface-translucent); min-width: 0; }
.panel-title { font-size: 12px; font-weight: 700; color: var(--text-soft); margin-bottom: 8px; display: flex; justify-content: space-between; gap: 8px; flex-wrap: wrap; }
.tree-row { width: 100%; display: flex; align-items: center; gap: 8px; border: 0; background: transparent; color: var(--text); padding: 7px 10px; border-radius: 8px; cursor: pointer; text-align: left; }
.tree-row:hover, .tree-row:focus-visible { background: var(--surface-strong, rgba(91, 103, 245, .12)); outline: none; }
.tree-row.active { background: var(--surface-strong, rgba(91, 103, 245, .18)); }
.tree-name { font-size: 12.5px; font-weight: 600; }
.tree-agent { margin-left: auto; }
.handoff-title, .timeline-title { margin-top: 16px; }
.handoff-row { display: flex; flex-direction: column; gap: 2px; font-size: 12px; padding: 6px 8px; border-left: 2px solid var(--accent); margin-bottom: 6px; }
.output-meta { display: flex; gap: 14px; font-size: 11.5px; margin-bottom: 8px; flex-wrap: wrap; }
.agent-output { margin: 0; background: var(--surface-strong, rgba(15, 23, 42, .06)); border-radius: 10px; padding: 12px; max-height: 260px; overflow: auto; font-size: 12px; line-height: 1.6; white-space: pre-wrap; word-break: break-word; }
.timeline { display: flex; flex-direction: column; gap: 8px; max-height: 240px; overflow: auto; }
.timeline-item { display: grid; grid-template-columns: 10px minmax(0, 1fr); gap: 8px; align-items: start; }
.timeline-dot { width: 8px; height: 8px; border-radius: 50%; margin-top: 6px; background: var(--accent); }
.timeline-item.error .timeline-dot { background: var(--danger, #dc2626); }
.timeline-item.warn .timeline-dot { background: #d97706; }
.timeline-item.complete .timeline-dot { background: #16a34a; }
.timeline-item.handoff .timeline-dot { background: #7c3aed; }
.timeline-title { font-size: 12px; }
.timeline-detail { font-size: 11.5px; word-break: break-word; }
.timeline-body { min-width: 0; display: flex; flex-direction: column; gap: 4px; }
.timeline-actions { display: flex; gap: 6px; flex-wrap: wrap; margin-top: 2px; }
.ask-form { display: flex; flex-direction: column; gap: 6px; border: 1px solid var(--line); border-radius: 8px; padding: 8px; margin-top: 4px; }
.ask-row { display: flex; flex-direction: column; gap: 4px; }
.ask-label { font-size: 12px; color: var(--text-soft); }
.empty-hint { font-size: 12px; padding: 8px; }
.mobile-list { display: flex; flex-direction: column; gap: 10px; }
.mobile-card {
  border: 1px solid var(--line); border-radius: 12px; padding: 12px;
  background: var(--surface-translucent); display: flex; flex-direction: column; gap: 6px;
}
.mobile-card:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
.mobile-card-head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.mobile-meta { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; font-size: 11.5px; color: var(--muted); }
.mobile-actions { display: flex; gap: 8px; flex-wrap: wrap; padding-top: 4px; }
.mobile-actions .el-button { margin-left: 0; }

@media (max-width: 1100px) {
  .form-grid, .budget-grid, .member-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .monitor-grid { grid-template-columns: minmax(0, 1fr); }
  .tree-panel { max-height: 280px; overflow: auto; }
}
@media (max-width: 560px) {
  .form-grid, .budget-grid, .member-grid { grid-template-columns: minmax(0, 1fr); }
  .admin-toolbar { align-items: flex-start; }
  .toolbar-actions { width: 100%; }
  .toolbar-actions .el-input, .toolbar-actions .el-select { width: 100% !important; }
  .monitor-actions { width: 100%; }
  .team-table :deep(.el-table__cell) { font-size: 12px; }
}
</style>
