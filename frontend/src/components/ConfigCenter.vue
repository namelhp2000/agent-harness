<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { ElDialog, ElMessage, ElMessageBox } from 'element-plus'
import {
  Close, Cpu, Coin, Connection, Delete, Document, Edit, Files, FolderOpened, MagicStick,
  Plus, Refresh, Search, Setting, Star, Tools, Upload, View,
} from '@element-plus/icons-vue'
import { api, ApiError } from '../api'
import { can } from '../auth'
import type {
  AdminAgent, AdminDatabase, AdminMcp, AdminModel, AdminModelProvider, AdminPlugins,
  AdminSkill, AdminTool, AgentSkillBinding, MutationResult, ModelTestResult, SkillBindingMigration, SkillCatalogItem, SkillConflict,
  SkillDetail, SkillFileContent, SkillIntegrationSource, SkillTreeNode,
} from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'
import SkillAddDialog from './SkillAddDialog.vue'

const props = defineProps<{ modelValue: boolean; models: string[]; inline?: boolean; tab?: string }>()
const emit = defineEmits<{
  (e: 'update:modelValue', value: boolean): void
  (e: 'changed'): void
}>()

const visible = computed({
  get: () => props.modelValue,
  set: (value: boolean) => emit('update:modelValue', value),
})

const dialogProps = computed(() => (props.inline ? {} : {
  modelValue: props.modelValue,
  'onUpdate:modelValue': (value: boolean) => emit('update:modelValue', value),
  width: 'min(1180px, 96vw)',
  top: '4vh',
  showClose: false,
  destroyOnClose: true,
  class: 'config-center-dialog',
}))

type TabName = 'agents' | 'models' | 'tools' | 'mcp' | 'skills'
const tabs: { name: TabName; label: string; hint: string }[] = [
  { name: 'agents', label: '智能体', hint: '为每个智能体绑定模型、指令与能力范围' },
  { name: 'models', label: '模型', hint: '模型厂商、endpoint 与密钥环境变量' },
  { name: 'tools', label: '工具', hint: '内置模块参数与工具级开关' },
  { name: 'mcp', label: 'MCP', hint: 'stdio / HTTP 服务器连接' },
  { name: 'skills', label: '技能', hint: '技能库、来源扫描与智能体绑定' },
]

/** 每个页签对应一个页面权限码（后端菜单），无该码时页签不渲染、接口也会 403。 */
const visibleTabs = computed(() => tabs.filter((item) =>
  can(`config.${item.name}`) && can(`${item.name}.view`)))
const tab = ref<TabName>('agents')
const canCreate = computed(() => can(`${tab.value}.create`))
const canEdit = computed(() => can(`${tab.value}.edit`))
const canDelete = computed(() => can(`${tab.value}.delete`))
const canToggle = computed(() => can(`${tab.value}.toggle`))
const canDefault = computed(() => can(`${tab.value}.default`))
const canBrowse = computed(() => can('skills.browse'))
const canImport = computed(() => can('skills.import'))
const canManage = computed(() => canCreate.value || canEdit.value || canDelete.value || canToggle.value)
/** 智能体/模型/工具/MCP 使用通用工具栏；技能、字典、参数页签有各自的工具栏。 */
const isCrudTab = computed(() => !['skills'].includes(tab.value))
function tabCount(name: TabName): number | null {
  const counts: Record<string, number | null> = {
    agents: agents.value.length,
    models: models.value.length,
    tools: tools.value.length,
    mcp: mcps.value.length,
    skills: skills.value.length,
  }
  return counts[name] ?? null
}

watch(() => props.tab, (value) => {
  if (value && tabs.some((item) => item.name === value) && can(`config.${value}`) && can(`${value}.view`)) {
    tab.value = value as TabName
  }
}, { immediate: true })

watch(visibleTabs, (items) => {
  if (items.length && !items.some((item) => item.name === tab.value)) {
    tab.value = items[0].name
  }
}, { immediate: true })
const keyword = ref('')
const loading = ref(false)
const saving = ref(false)
const database = ref<AdminDatabase | null>(null)
const agents = ref<AdminAgent[]>([])
const models = ref<AdminModel[]>([])
const providers = ref<AdminModelProvider[]>([])
const plugins = ref<AdminPlugins | null>(null)
const tools = ref<AdminTool[]>([])
const modules = ref<string[]>([])
const mcps = ref<AdminMcp[]>([])
const skills = ref<AdminSkill[]>([])
/** 全量已发现技能（不过滤档案），用于来源分组与冲突展示。 */
const skillCatalog = ref<SkillCatalogItem[]>([])
const skillConflicts = ref<SkillConflict[]>([])
const skillScanPaths = ref<string[]>([])
/** 每个智能体当前启用的技能（技能页“智能体绑定”视图）。 */
const skillBindings = ref<AgentSkillBinding[]>([])
const skillAddVisible = ref(false)
const skillAddInitial = ref<'zip' | 'directory' | 'inline'>('zip')

function openAddSkill(source: 'zip' | 'directory' | 'inline' = 'zip') {
  skillAddInitial.value = source
  skillAddVisible.value = true
}
/** 旧绑定迁移报告：仅首次迁移时出现，需要显式提示。 */
const skillMigration = ref<SkillBindingMigration | null>(null)
/** 技能页视图：技能库（发现/浏览）与智能体绑定（谁能用）分开。 */
const skillView = ref<'library' | 'bindings'>('library')
/** 最近一次全量扫描时间（来源区展示，避免用户猜测“改动何时生效”）。 */
const skillScannedAt = ref<string | null>(null)
/** 配置文件声明的只读接入来源（MCP / 类技能）。 */
const skillIntegrations = ref<SkillIntegrationSource[]>([])
/** 扫描与接入设置默认收起，异常时由提示条引导展开。 */
const skillSettingsOpen = ref<string[]>([])
const skillSettingsRef = ref<HTMLElement | null>(null)
/** 新增目录来源时，名称是否仍跟随路径自动推导。 */
const skillNameAuto = ref(true)
const builtinVisibleToAgents = ref(true)
const enabled = ref<Record<TabName, boolean>>({ agents: true, models: true, tools: true, mcp: true, skills: true })
const switching = reactive(new Set<string>())

const editorType = ref<TabName>('agents')
const editorVisible = ref(false)
const editingId = ref('')
const errors = reactive<Record<string, string>>({})

const importVisible = ref(false)
const importMode = ref<'zip' | 'git'>('zip')
const importUrl = ref('')
const importPath = ref('')
const importFile = ref<File | null>(null)
const importFileName = ref('')
const importing = ref(false)
const importResult = ref<{
  imported: string[]
  skipped: string[]
  directory: string
  verified?: boolean
  conflicts?: string[]
  filteredAgents?: string[]
  scanPaths?: string[]
  applied?: boolean
} | null>(null)

/** 导入结果提示：未生效/部分智能体不可见时不能用绿色成功态。 */
const importAlertType = computed(() => {
  const result = importResult.value
  if (!result) return 'success'
  if (result.applied === false || result.verified === false) return 'error'
  if ((result.filteredAgents?.length || 0) > 0 || (result.conflicts?.length || 0) > 0) return 'warning'
  return 'success'
})

const agentForm = reactive<Record<string, any>>({})
const modelForm = reactive<Record<string, any>>({})
const toolForm = reactive<Record<string, any>>({})
const mcpForm = reactive<Record<string, any>>({})
const skillForm = reactive<Record<string, any>>({})

/** 模型连通性测试状态：草稿测试不写库，结果直接展示在抽屉内。 */
const testingModel = ref(false)
const modelTestResult = ref<ModelTestResult | null>(null)
/** 当前选中的厂商是否强制要求 API Key（来自 Provider 注册表）。 */
const modelKeyRequired = computed(
  () => providers.value.find(
    (item) => item.name === modelForm.provider || (item.aliases || []).includes(modelForm.provider),
  )?.requiresApiKey === true,
)

/* ---------------- skill browser ---------------- */
const browserVisible = ref(false)
const browserSkill = ref('')
const browserCandidates = ref<string[]>([])
const browserTree = ref<SkillTreeNode | null>(null)
const browserTreeLoading = ref(false)
const browserFilePath = ref('')
const browserFile = ref<SkillFileContent | null>(null)
const browserFileLoading = ref(false)

/* ---------------- effective config preview ---------------- */
const effectiveVisible = ref(false)
const effectiveLoading = ref(false)
const effectiveAgent = ref('')
const effectiveData = ref<any>(null)

async function openEffectiveById(id: string) {
  effectiveAgent.value = id
  effectiveData.value = null
  effectiveVisible.value = true
  effectiveLoading.value = true
  try {
    effectiveData.value = await api.agentEffective(id)
  } catch (error) {
    ElMessage.error(error instanceof ApiError ? error.message : '读取生效配置失败')
    effectiveVisible.value = false
  } finally {
    effectiveLoading.value = false
  }
}

function openEffective(row: AdminAgent) {
  void openEffectiveById(row.id)
}

const modelOptions = computed(() => Array.from(new Set([
  'default',
  ...models.value.map((item) => item.name),
  ...(props.models || []),
])))
const selectedModel = computed(() => models.value.find((item) => item.name === agentForm.model) || null)
/** 校验与后端一致：既接受厂商主名，也接受兼容别名（如 openai-compatible / custom）。 */
const modelProviderOptions = computed(() => providers.value.flatMap((item) => [item.name, ...(item.aliases || [])]))
const mcpOptions = computed(() => mcps.value.map((item) => item.name))

/* ---------------- 智能体表单：选择器与校验辅助 ---------------- */
/** 编辑时的原始快照，用于保存前差异摘要。 */
const agentOriginal = ref<AdminAgent | null>(null)
/** 已交互字段：校验只在动过的字段上提示，避免打开表单就满屏红。 */
const touched = reactive(new Set<string>())
const capabilityTab = ref<'tools' | 'skills' | 'mcp'>('tools')
const advancedOpen = ref<string[]>([])
const instructionsRef = ref<{ textarea?: HTMLTextAreaElement } | null>(null)
const diffVisible = ref(false)
const diffRows = ref<{ label: string; before: string; after: string }[]>([])
let pendingSave: (() => Promise<void>) | null = null
const isNarrow = ref(typeof window !== 'undefined' && window.innerWidth <= 720)

function syncViewport() {
  isNarrow.value = window.innerWidth <= 720
}

const instructionTemplates = [
  { name: '只读研究员', text: '你是只读研究员：只使用读取类工具，先给结论，再列证据与不确定点；不要修改任何文件。' },
  { name: '工具优先', text: '优先使用工具获取事实，不要凭记忆回答；工具失败时说明失败原因，并给出可执行的替代方案。' },
  { name: '简洁回答', text: '回答保持简洁：先给结论，再列关键要点；不要重复用户的问题。' },
  { name: '结构化输出', text: '按「结论 / 依据 / 风险 / 下一步」四段输出，每段不超过 5 条。' },
]

interface ChoiceOption { value: string; hint: string; group: string }

function groupChoices(options: ChoiceOption[]) {
  const groups = new Map<string, ChoiceOption[]>()
  options.forEach((option) => {
    const list = groups.get(option.group) || []
    list.push(option)
    groups.set(option.group, list)
  })
  return Array.from(groups, ([label, items]) => ({
    label,
    items: items.sort((a, b) => a.value.localeCompare(b.value)),
  }))
}

const toolChoiceGroups = computed(() => groupChoices(tools.value.map((tool) => ({
  value: tool.name,
  hint: tool.description || '',
  group: tool.category || '未分类',
}))))
const toolCategoryChoices = computed(() => Array.from(new Set(
  tools.value.map((tool) => tool.category).filter((value): value is string => Boolean(value)),
)).sort())
const skillChoiceGroups = computed(() => groupChoices(skillCatalog.value.map((skill) => ({
  value: skill.name,
  hint: [originLabel(skill.origin), skill.path, skillVisibleInForm(skill) ? '' : '当前档案过滤']
    .filter(Boolean).join(' · '),
  group: originLabel(skill.origin),
}))))
const mcpChoiceGroups = computed(() => groupChoices(mcps.value.map((server) => ({
  value: server.name,
  hint: server.transport === 'http' ? (server.url || 'http') : (server.command || 'stdio'),
  group: server.transport === 'http' ? 'HTTP 服务器' : 'stdio 服务器',
}))))

/** `none` 必须独占：多选里最后点的那个生效。 */
function normalizeNone(values: string[]): string[] {
  if (values.includes('none') && values.length > 1) {
    return values[values.length - 1] === 'none' ? ['none'] : values.filter((value) => value !== 'none')
  }
  return values
}

function listField(key: string) {
  return computed<string[]>({
    get: () => parseList(agentForm[key]),
    set: (value) => {
      agentForm[key] = normalizeNone(value).join(', ')
    },
  })
}

const toolIncludeValues = listField('toolsInclude')
const toolExcludeValues = listField('toolsExclude')
const categoryExcludeValues = listField('toolsExcludeCategories')
const skillIncludeValues = listField('skillsInclude')
/** selected 模式下的显式技能清单（绑定只表达启用哪些技能，不再支持通配）。 */
const skillNameValues = computed<string[]>({
  get: () => (Array.isArray(agentForm.skillsNames) ? agentForm.skillsNames : parseList(agentForm.skillsNames)),
  set: (values) => {
    agentForm.skillsNames = Array.from(new Set(values.filter(Boolean)))
  },
})
const skillExcludeValues = listField('skillsExclude')
const additionalPathValues = listField('skillsAdditionalPaths')
const mcpSourceValues = listField('skillsMcpSources')
const mcpServerValues = computed<string[]>({
  get: () => normalizeNone(agentForm.mcpServers || []),
  set: (value) => {
    agentForm.mcpServers = normalizeNone(value)
  },
})

/** 温度可空（null = 模型默认），滑块需要一个数值兜底。 */
const temperatureValue = computed<number>({
  get: () => (typeof agentForm.temperature === 'number' ? agentForm.temperature : 0),
  set: (value) => {
    agentForm.temperature = value
  },
})
const temperatureIsDefault = computed(() =>
  agentForm.temperature === null || agentForm.temperature === undefined)

/** 技能脚本开关是三态（继承 / 允许 / 禁用），用字符串值避免 clearable 写出空串。 */
const skillScriptsValue = computed<string>({
  get: () => agentForm.skillsEnableScripts === true
    ? 'true'
    : agentForm.skillsEnableScripts === false ? 'false' : 'inherit',
  set: (value) => {
    agentForm.skillsEnableScripts = value === 'inherit' ? null : value === 'true'
  },
})

/** 模型档案的视觉能力三态：自动（null）/ 支持 / 不支持。 */
const modelVisionValue = computed<string>({
  get: () => modelForm.supportsVision === true
    ? 'true'
    : modelForm.supportsVision === false ? 'false' : 'auto',
  set: (value) => {
    modelForm.supportsVision = value === 'auto' ? null : value === 'true'
  },
})

function scopeLabel(values: string[]): string {
  if (!values.length) return '继承全局'
  if (values.includes('none')) return '显式关闭'
  return `${values.length} 项`
}

/* ---------------- 技能来源分组与档案可见性预览 ---------------- */
const ORIGIN_LABELS: Record<string, string> = {
  builtin: '内置系统技能',
  imported: '导入技能',
  external: '外部来源技能',
  inline: '内联技能',
  mcp: 'MCP 技能',
  class: '类技能',
}

function originLabel(origin?: string | null): string {
  return ORIGIN_LABELS[(origin || '').toLowerCase()] || '外部来源技能'
}

function originTagType(origin?: string | null): 'success' | 'warning' | 'info' | 'danger' {
  switch ((origin || '').toLowerCase()) {
    case 'builtin': return 'info'
    case 'imported': return 'success'
    case 'inline': return 'warning'
    default: return 'info'
  }
}

/** 与后端 AgentSkillsSource.GlobMatch 保持一致的通配匹配（大小写不敏感）。 */
function globMatch(value: string, pattern: string): boolean {
  if (!pattern) return false
  if (pattern === '*') return true
  const parts = pattern.split('*')
  let index = 0
  for (let i = 0; i < parts.length; i += 1) {
    const part = parts[i]
    if (!part) continue
    const found = value.toLowerCase().indexOf(part.toLowerCase(), index)
    if (found < 0) return false
    if (i === 0 && !pattern.startsWith('*') && found !== 0) return false
    index = found + part.length
  }
  return pattern.endsWith('*') || index === value.length
}

/** 按当前表单的绑定模式与内置可见性规则，判断某技能是否会被该档案看到。 */
function skillVisibleInForm(skill: SkillCatalogItem): boolean {
  if (skillsMode.value === 'off') return false
  if (skillsMode.value === 'selected') {
    return skillNameValues.value.some((name) => name.toLowerCase() === skill.name.toLowerCase())
  }
  if (!builtinVisibleToAgents.value && (skill.origin || '').toLowerCase() === 'builtin') return false
  return true
}

const skillCatalogGroups = computed(() => {
  const groups = new Map<string, SkillCatalogItem[]>()
  filteredCatalog.value.forEach((skill) => {
    const key = originLabel(skill.origin)
    const items = groups.get(key) || []
    items.push(skill)
    groups.set(key, items)
  })
  return Array.from(groups, ([label, items]) => ({
    label,
    items: items.sort((a, b) => a.name.localeCompare(b.name)),
  })).sort((a, b) => a.label.localeCompare(b.label))
})

/* ---------------- 技能页：紧凑列表 + 详情 ---------------- */
const skillPageOrigin = ref<string[]>([])
const skillLoadError = ref('')
const skillDetailVisible = ref(false)
const skillDetailRow = ref<SkillCatalogItem | null>(null)
const skillDetailData = ref<SkillDetail | null>(null)
const skillDetailLoading = ref(false)
const skillDetailError = ref('')
const skillDetailFile = ref<SkillFileContent | null>(null)
const skillDetailFileLoading = ref(false)

const filteredCatalog = computed(() => {
  const keywordValue = normalizedKeyword.value
  const origins = skillPageOrigin.value
  const items = skillCatalog.value.filter((skill) => {
    const origin = (skill.origin || 'external').toLowerCase()
    if (origins.length && !origins.includes(origin)) return false
    if (!keywordValue) return true
    return [skill.name, skill.path, skill.description, originLabel(skill.origin)]
      .filter(Boolean).join(' ').toLowerCase().includes(keywordValue)
  })
  return items.sort((a, b) => {
    const orderA = ORIGIN_ORDER.indexOf((a.origin || 'external').toLowerCase())
    const orderB = ORIGIN_ORDER.indexOf((b.origin || 'external').toLowerCase())
    return orderA - orderB || a.name.localeCompare(b.name)
  })
})

function skillReferencedAgents(skill: SkillCatalogItem) {
  return agents.value.filter((agent) => skill.agents.includes(agent.id))
}

function skillFilteredAgents(skill: SkillCatalogItem) {
  return agents.value.filter((agent) => !skill.agents.includes(agent.id))
}

function openSkillDetail(row: SkillCatalogItem) {
  skillDetailRow.value = row
  skillDetailVisible.value = true
  skillDetailData.value = null
  skillDetailError.value = ''
  skillDetailFile.value = null
  void loadSkillDetail(row.name)
}

async function loadSkillDetail(name: string) {
  skillDetailLoading.value = true
  skillDetailError.value = ''
  try {
    skillDetailData.value = await api.skillDetail(name)
  } catch (error) {
    skillDetailError.value = error instanceof ApiError ? error.message : '读取技能详情失败'
  } finally {
    skillDetailLoading.value = false
  }
}

async function readSkillDetailFile(path: string) {
  const row = skillDetailRow.value
  if (!row) return
  skillDetailFileLoading.value = true
  try {
    skillDetailFile.value = await api.skillFile(row.name, path)
  } catch (error) {
    ElMessage.error(error instanceof ApiError ? error.message : '读取文件失败')
  } finally {
    skillDetailFileLoading.value = false
  }
}

async function browseFromDetail() {
  const row = skillDetailRow.value
  if (!row) return
  browserCandidates.value = [row.name]
  browserVisible.value = true
  browserTree.value = null
  browserFile.value = null
  browserFilePath.value = ''
  browserSkill.value = ''
  await selectBrowserSkill(row.name)
}

const skillDetailBody = computed(() =>
  skillDetailData.value?.body || skillDetailRow.value?.description || '')

const skillDetailConflict = computed(() =>
  skillDetailRow.value ? conflictFor(skillDetailRow.value.name) : undefined)

/* ---------------- 技能页：智能体绑定 ---------------- */
type BindingMode = 'inherit' | 'all' | 'selected' | 'off'

const bindingAgentId = ref('')
const bindingSearch = ref('')
const bindingDraftMode = ref<BindingMode>('all')
const bindingDraftNames = ref<string[]>([])
const bindingSaving = ref(false)

const bindingAgent = computed(() =>
  skillBindings.value.find((item) => item.agentId === bindingAgentId.value) || null)

watch(skillBindings, (items) => {
  if (!items.length) {
    bindingAgentId.value = ''
    return
  }
  if (!items.some((item) => item.agentId === bindingAgentId.value)) {
    selectBindingAgent(items[0].agentId)
  }
}, { immediate: true })

function selectBindingAgent(id: string) {
  bindingAgentId.value = id
  const target = skillBindings.value.find((item) => item.agentId === id)
  bindingDraftMode.value = (target?.mode as BindingMode) || 'all'
  bindingDraftNames.value = [...(target?.names || [])]
  bindingSearch.value = ''
}

const bindingCatalog = computed(() => {
  const keywordValue = bindingSearch.value.trim().toLowerCase()
  return skillCatalog.value
    .filter((skill) => !keywordValue ||
      [skill.name, skill.description, originLabel(skill.origin)].filter(Boolean).join(' ').toLowerCase().includes(keywordValue))
    .sort((a, b) => a.name.localeCompare(b.name))
})

function bindingNameEnabled(name: string) {
  return bindingDraftNames.value.some((item) => item.toLowerCase() === name.toLowerCase())
}

function toggleBindingName(name: string) {
  if (bindingNameEnabled(name)) {
    bindingDraftNames.value = bindingDraftNames.value.filter((item) => item.toLowerCase() !== name.toLowerCase())
  } else {
    bindingDraftNames.value = [...bindingDraftNames.value, name]
  }
  if (bindingDraftMode.value !== 'selected') bindingDraftMode.value = 'selected'
}

const bindingDirty = computed(() => {
  const target = bindingAgent.value
  if (!target) return false
  if (target.mode !== bindingDraftMode.value) return true
  const before = [...(target.names || [])].map((item) => item.toLowerCase()).sort()
  const after = [...bindingDraftNames.value].map((item) => item.toLowerCase()).sort()
  return JSON.stringify(before) !== JSON.stringify(after)
})

async function saveBinding() {
  const target = bindingAgent.value
  if (!target) return
  bindingSaving.value = true
  try {
    const result = await api.saveSkillBinding(target.agentId, {
      mode: bindingDraftMode.value,
      names: bindingDraftMode.value === 'selected' ? bindingDraftNames.value : [],
      enableScripts: target.enableScripts ?? null,
    })
    report(result, '技能绑定已更新')
  } catch (error) {
    fail(error)
  } finally {
    bindingSaving.value = false
  }
}

const bindingModeLabel = computed(() => ({
  inherit: '跟随全局',
  all: '全部可用',
  selected: '仅选择',
  off: '已关闭',
})[bindingDraftMode.value] || '未知')

function bindingModeText(mode?: string | null) {
  return ({
    inherit: '跟随全局',
    all: '全部可用',
    selected: '仅选择',
    off: '已关闭',
  } as Record<string, string>)[String(mode || '').toLowerCase()] || '旧规则'
}


const skillCatalogStats = computed(() => {
  const stats: Record<string, number> = {}
  skillCatalog.value.forEach((skill) => {
    const key = (skill.origin || 'external').toLowerCase()
    stats[key] = (stats[key] || 0) + 1
  })
  return stats
})

/** 按实际出现的来源生成统计标签，避免出现「内置 0」这类误导性计数。 */
const skillOriginStats = computed(() => ['builtin', 'imported', 'external', 'inline', 'mcp', 'class']
  .map((key) => ({ key, label: ORIGIN_LABELS[key], count: skillCatalogStats.value[key] || 0 }))
  .filter((item) => item.count > 0))

/* ---------------- 扫描与接入设置 ---------------- */

const directorySources = computed(() => skills.value.filter((row) => row.kind === 'directory'))
const mcpSources = computed(() => skills.value.filter((row) => row.kind === 'mcp'))
const inlineSources = computed(() => skills.value.filter((row) => row.kind === 'inline'))

/** 只提示需要处理的来源；用户主动停用的不算异常。 */
const skillSourceIssues = computed(() => skills.value
  .filter((row) => row.status && !['ok', 'disabled'].includes(row.status))
  .map((row) => ({
    name: row.name,
    message: `${sourceKindLabel(row.kind)}「${row.name}」：${row.issue || '状态异常'}`,
  })))

function sourceKindLabel(kind?: string) {
  return ({ directory: '目录来源', mcp: 'MCP 接入', inline: '内联技能' } as Record<string, string>)[kind || ''] || '来源'
}

function sourceStatusLabel(status?: string) {
  return ({
    ok: '有效', missing: '缺失', disabled: '已停用', empty: '未发现技能', invalid: '配置无效',
  } as Record<string, string>)[status || ''] || '未知'
}

function sourceStatusType(status?: string): 'success' | 'danger' | 'info' | 'warning' {
  if (status === 'ok') return 'success'
  if (status === 'missing' || status === 'invalid') return 'danger'
  if (status === 'disabled') return 'info'
  return 'warning'
}

const skillScannedLabel = computed(() => {
  if (!skillScannedAt.value) return '—'
  const date = new Date(skillScannedAt.value)
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString('zh-CN', { hour12: false })
})

/** 目录路径候选：默认目录、导入目录、当前扫描路径与已有来源。 */
const directoryPathOptions = computed(() => Array.from(new Set([
  'skills',
  'skills/imported',
  ...skillScanPaths.value,
  ...directorySources.value.map((row) => row.path || '').filter(Boolean),
])).sort())

function openSkillSettings() {
  skillSettingsOpen.value = ['sources']
  void nextTick(() => skillSettingsRef.value?.scrollIntoView({ block: 'start', behavior: 'smooth' }))
}

const skillVisibilityPreview = computed(() => {
  const total = skillCatalog.value.length
  const visible = skillCatalog.value.filter((skill) => skillVisibleInForm(skill)).length
  return { total, visible, filtered: total - visible }
})

/* ---------------- 技能绑定：全部可用 / 仅选择 / 关闭 ---------------- */
type SkillsMode = 'inherit' | 'all' | 'selected' | 'off'

const skillSearch = ref('')
const skillOriginFilter = ref<string[]>([])
const skillsMode = ref<SkillsMode>('inherit')
/** 离开「仅选择」时暂存草稿，切回时可恢复，避免误清空。 */
const skillDraftCache = ref<string[]>([])
const skillOriginalNames = ref<string[]>([])
/** 打开表单时该档案仍在用旧 include/exclude 规则，保存后会转换为显式清单。 */
const skillLegacyBinding = ref(false)

const ORIGIN_ORDER = ['builtin', 'imported', 'external', 'inline', 'mcp', 'class']

function modeFromSelection(skills: AdminAgent['skills'] | undefined): SkillsMode {
  const mode = String(skills?.mode || '').toLowerCase()
  if (mode === 'inherit' || mode === 'all' || mode === 'selected' || mode === 'off') {
    return mode
  }

  const include = skills?.include || []
  if (include.some((item) => item.toLowerCase() === 'none')) return 'off'
  if (include.length) return 'selected'
  return 'inherit'
}

/** 旧 include/exclude 按当前技能库展开为显式名称，仅用于表单回填预览。 */
function legacySelectionNames(skills: AdminAgent['skills'] | undefined): string[] {
  const include = skills?.include || []
  if (!include.length || include.some((item) => item.toLowerCase() === 'none')) return []
  const exclude = skills?.exclude || []
  return skillCatalog.value
    .filter((skill) => include.some((pattern) => globMatch(skill.name, pattern)))
    .filter((skill) => !exclude.some((pattern) => globMatch(skill.name, pattern)))
    .map((skill) => skill.name)
}

const skillsModeLabel = computed(() => ({
  inherit: '跟随全局',
  all: `全部可用 · ${skillVisibilityPreview.value.visible}`,
  selected: `仅选择 ${skillNameValues.value.length} 项`,
  off: '已关闭',
})[skillsMode.value])

function syncSkillsModeFromNames() {
  // 显式清单为空表示“一个都不启用”，保持 selected；不自动切模式，避免误改语义。
  if (skillsMode.value !== 'selected') skillsMode.value = 'selected'
}

const skillOriginOptions = computed(() => ORIGIN_ORDER.map((key) => ({
  value: key,
  label: ORIGIN_LABELS[key],
  count: skillCatalog.value.filter((skill) => (skill.origin || 'external').toLowerCase() === key).length,
})).filter((item) => item.count > 0))

/** 同名冲突索引：生效项与被覆盖项都标记出来。 */
const skillConflictMap = computed(() => {
  const map = new Map<string, SkillConflict>()
  skillConflicts.value.forEach((conflict) => {
    map.set(conflict.name.toLowerCase(), conflict)
  })
  return map
})

function conflictFor(name: string): SkillConflict | undefined {
  return skillConflictMap.value.get(name.toLowerCase())
}

/** 左栏条目相对当前绑定的状态：已选 / 可选。 */
function skillBindingState(name: string): 'bound' | 'pattern' | '' {
  return skillNameValues.value.some((item) => item.toLowerCase() === name.toLowerCase()) ? 'bound' : ''
}

const skillLibraryGroups = computed(() => {
  const keywordValue = skillSearch.value.trim().toLowerCase()
  const origins = skillOriginFilter.value
  const items = skillCatalog.value.filter((skill) => {
    const origin = (skill.origin || 'external').toLowerCase()
    if (origins.length && !origins.includes(origin)) return false
    if (!keywordValue) return true
    return [skill.name, skill.description, skill.path, originLabel(skill.origin)]
      .filter(Boolean).join(' ').toLowerCase().includes(keywordValue)
  })

  const groups = new Map<string, SkillCatalogItem[]>()
  items.forEach((skill) => {
    const key = (skill.origin || 'external').toLowerCase()
    const list = groups.get(key) || []
    list.push(skill)
    groups.set(key, list)
  })

  return ORIGIN_ORDER
    .filter((key) => groups.has(key))
    .map((key) => ({
      key,
      label: ORIGIN_LABELS[key],
      items: (groups.get(key) || []).sort((a, b) => a.name.localeCompare(b.name)),
    }))
})

const addableFilteredCount = computed(() =>
  skillLibraryGroups.value.reduce((total, group) =>
    total + group.items.filter((skill) => !skillBindingState(skill.name)).length, 0))

interface BoundSkillItem {
  value: string
  origin: string
  description: string
  path: string
  wildcard: boolean
  matched: number
}

const boundSkills = computed<BoundSkillItem[]>(() => skillNameValues.value.map((value) => {
  const exact = skillCatalog.value.find((skill) =>
    skill.name.toLowerCase() === value.toLowerCase())
  if (exact) {
    return {
      value,
      origin: exact.origin,
      description: exact.description,
      path: exact.path,
      wildcard: false,
      matched: 1,
    }
  }

  return {
    value,
    origin: 'unknown',
    description: '当前技能库中不存在该技能：可能来自未连接的 MCP 服务器，或技能已被删除。',
    path: '',
    wildcard: false,
    matched: 0,
  }
}))

const skillDirty = computed(() =>
  JSON.stringify([...skillNameValues.value].sort()) !==
  JSON.stringify([...skillOriginalNames.value].sort()) ||
  skillsMode.value !== modeFromSelection(agentOriginal.value?.skills))

function applyInclude(values: string[]) {
  skillNameValues.value = values
}

function addSkill(name: string) {
  const names = [...skillNameValues.value]
  if (names.some((item) => item.toLowerCase() === name.toLowerCase())) return
  names.push(name)
  applyInclude(names)
  syncSkillsModeFromNames()
}

function removeSkill(value: string) {
  applyInclude(skillNameValues.value.filter((item) => item !== value))
  if (skillsMode.value !== 'selected') skillsMode.value = 'selected'
}

function clearBoundSkills() {
  applyInclude([])
}

function addAllFiltered() {
  const names = [...skillNameValues.value]
  const known = new Set(names.map((item) => item.toLowerCase()))
  skillLibraryGroups.value.forEach((group) => {
    group.items.forEach((skill) => {
      if (skillBindingState(skill.name)) return
      if (known.has(skill.name.toLowerCase())) return
      known.add(skill.name.toLowerCase())
      names.push(skill.name)
    })
  })
  applyInclude(names)
  syncSkillsModeFromNames()
}

function undoSkills() {
  applyInclude([...skillOriginalNames.value])
  skillsMode.value = modeFromSelection(agentOriginal.value?.skills)
}

/** 关闭抽屉前提示未保存的技能改动。 */
function requestCloseEditor() {
  if (editorType.value === 'agents' && skillDirty.value) {
    ElMessageBox.confirm('技能绑定有未保存的修改，确定放弃？', '未保存的修改', {
      type: 'warning',
      confirmButtonText: '放弃修改',
      cancelButtonText: '继续编辑',
    }).then(() => {
      editorVisible.value = false
    }).catch(() => {})
    return
  }
  editorVisible.value = false
}

watch(skillsMode, (mode) => {
  if (mode === 'selected') {
    if (!skillNameValues.value.length && skillDraftCache.value.length) {
      applyInclude([...skillDraftCache.value])
    }
    return
  }

  if (skillNameValues.value.length) {
    skillDraftCache.value = [...skillNameValues.value]
  }
  applyInclude([])
})

function visionLabel(model: AdminModel): string {
  if (model.supportsVision === true) return '支持图片输入'
  if (model.supportsVision === false) return '不支持图片'
  return '按厂商默认（未声明）'
}

function visionClass(model: AdminModel): string {
  if (model.supportsVision === true) return 'ok'
  if (model.supportsVision === false) return 'warn'
  return 'muted'
}

/** 仅存在于运行期（未落库）的模型引用，仍允许选择，但提示「未在模型页维护」。 */
const orphanModelOptions = computed(() => modelOptions.value.filter((name) =>
  name !== 'default' && !models.value.some((model) => model.name === name)))

const activeTab = computed(() => tabs.find((item) => item.name === tab.value) || tabs[0])
const currentListCount = computed(() => ({
  agents: agents.value.length,
  models: models.value.length,
  tools: tools.value.length,
  mcp: mcps.value.length,
  skills: skills.value.length,
})[tab.value])
const isEditing = computed(() => Boolean(editingId.value))
/** 保存按钮的权限码随“新增/编辑”切换，与后端 POST/PUT 的校验保持一致。 */
const editorSaveCode = computed(() => `${editorType.value}.${editingId.value ? 'edit' : 'create'}`)
const normalizedKeyword = computed(() => keyword.value.trim().toLowerCase())
const filteredAgents = computed(() => filterList(agents.value, (row) => [row.id, row.name, row.model, row.mode]))
const filteredModels = computed(() => filterList(models.value, (row) => [row.name, row.provider, row.model, row.baseUrl, row.description]))
const filteredTools = computed(() => filterList(tools.value, (row) => [row.name, row.kind, row.category, row.description]))
const filteredMcps = computed(() => filterList(mcps.value, (row) => [row.name, row.transport, row.url, row.command, ...(row.args || [])]))

/** 配置类列表数据量小，保留前端分页，但统一使用 ListPager 视觉与交互。 */
type ConfigListKey = 'agents' | 'models' | 'tools' | 'mcp' | 'skills'
const configPage = reactive<Record<ConfigListKey, number>>({ agents: 1, models: 1, tools: 1, mcp: 1, skills: 1 })
const configPageSize = ref(10)
const pageSlice = <T,>(items: T[], key: ConfigListKey) => {
  const start = (configPage[key] - 1) * configPageSize.value
  return items.slice(start, start + configPageSize.value)
}
const pagedAgents = computed(() => pageSlice(filteredAgents.value, 'agents'))
const pagedModels = computed(() => pageSlice(filteredModels.value, 'models'))
const pagedTools = computed(() => pageSlice(filteredTools.value, 'tools'))
const pagedMcps = computed(() => pageSlice(filteredMcps.value, 'mcp'))
const pagedCatalog = computed(() => pageSlice(filteredCatalog.value, 'skills'))
const configTotal = (key: ConfigListKey) => ({
  agents: filteredAgents.value.length,
  models: filteredModels.value.length,
  tools: filteredTools.value.length,
  mcp: filteredMcps.value.length,
  skills: filteredCatalog.value.length,
}[key])

watch([keyword, tab, configPageSize], () => {
  for (const key of Object.keys(configPage) as ConfigListKey[]) configPage[key] = 1
})
watch(filteredAgents, () => { configPage.agents = 1 })
watch(filteredModels, () => { configPage.models = 1 })
watch(filteredTools, () => { configPage.tools = 1 })
watch(filteredMcps, () => { configPage.mcp = 1 })
watch(filteredCatalog, () => { configPage.skills = 1 })

watch(() => [visible.value, props.inline] as const, ([open]) => {
  if (open) {
    keyword.value = ''
    void loadAll()
  }
})
onMounted(() => {
  if (props.inline) void loadAll()
  window.addEventListener('resize', syncViewport)
})
onBeforeUnmount(() => {
  window.removeEventListener('resize', syncViewport)
})

function filterList<T>(items: T[], selector: (item: T) => unknown[]): T[] {
  const keywordValue = normalizedKeyword.value
  if (!keywordValue) return items
  return items.filter((item) => selector(item).filter(Boolean).join(' ').toLowerCase().includes(keywordValue))
}

async function loadAll() {
  loading.value = true
  try {
    const results = await Promise.allSettled([
      api.adminAgents(), api.adminModels(), api.adminTools(), api.adminMcps(), api.adminSkills(),
      can('system.database') ? api.adminDatabase() : Promise.reject(new Error('no-permission')),
      api.adminPlugins(),
    ])
    const [agentRes, modelRes, toolRes, mcpRes, skillRes, dbRes, pluginRes] = results
    if (agentRes.status === 'fulfilled') {
      agents.value = agentRes.value.agents
      enabled.value.agents = agentRes.value.enabled
    }
    if (modelRes.status === 'fulfilled') {
      models.value = modelRes.value.models
      providers.value = modelRes.value.providers
      enabled.value.models = modelRes.value.enabled
    }
    if (toolRes.status === 'fulfilled') {
      tools.value = toolRes.value.tools
      modules.value = toolRes.value.modules
      enabled.value.tools = toolRes.value.enabled
    }
    if (mcpRes.status === 'fulfilled') {
      mcps.value = mcpRes.value.servers
      enabled.value.mcp = mcpRes.value.enabled
    }
    if (skillRes.status === 'fulfilled') {
      skills.value = skillRes.value.skills
      enabled.value.skills = skillRes.value.enabled
      skillCatalog.value = skillRes.value.catalog || []
      skillConflicts.value = skillRes.value.conflicts || []
      skillScanPaths.value = skillRes.value.scanPaths || []
      skillScannedAt.value = skillRes.value.scannedAt || null
      skillIntegrations.value = skillRes.value.integrations || []
      skillBindings.value = skillRes.value.bindings || []
      skillMigration.value = skillRes.value.migration || null
      builtinVisibleToAgents.value = skillRes.value.builtinVisibleToAgents !== false
      skillLoadError.value = ''
    } else {
      skillLoadError.value = skillRes.reason instanceof ApiError
        ? skillRes.reason.message
        : '技能列表加载失败，请检查服务端日志后重试。'
    }
    plugins.value = pluginRes.status === 'fulfilled' ? pluginRes.value : null
    database.value = dbRes.status === 'fulfilled' ? dbRes.value : null
  } finally {
    loading.value = false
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

function report(result: MutationResult, fallback: string) {
  if (result.applied) ElMessage.success(result.message || fallback)
  else ElMessage.warning(result.message || '配置已保存，但运行期应用失败')
  emit('changed')
  loadAll()
}

function reset(target: Record<string, any>) {
  Object.keys(target).forEach((key) => delete target[key])
}

function clearErrors() {
  Object.keys(errors).forEach((key) => delete errors[key])
}

function clearError(key: string) {
  if (errors[key]) delete errors[key]
}

/** 标记字段已交互，并立刻重算校验结果（只影响已交互字段的提示）。 */
function touch(key: string) {
  touched.add(key)
  if (editorType.value === 'agents') validateAgent()
  else clearError(key)
}

/** 模板只展示已交互字段的错误，避免一打开表单就到处飘红。 */
function shownError(key: string): string | undefined {
  return touched.has(key) ? errors[key] : undefined
}

const agentErrorCount = computed(() => editorType.value === 'agents'
  ? Object.keys(errors).filter((key) => touched.has(key)).length
  : 0)

/** 保存被拦下时把焦点带到第一个错误字段。 */
function focusFirstError() {
  const keys = Object.keys(errors)
  if (!keys.length) return
  const first = keys.find((key) => touched.has(key)) || keys[0]
  keys.forEach((key) => touched.add(key))
  nextTick(() => {
    const target = document.querySelector<HTMLElement>(`[data-field="${first}"]`)
    target?.scrollIntoView({ behavior: 'smooth', block: 'center' })
    target?.querySelector<HTMLElement>('input, textarea, button')?.focus()
  })
}

function insertInstructionTemplate(name: string) {
  const template = instructionTemplates.find((item) => item.name === name)
  if (!template) return
  const current = String(agentForm.instructions || '')
  const textarea = instructionsRef.value?.textarea
  if (textarea && typeof textarea.selectionStart === 'number') {
    const start = textarea.selectionStart
    const end = textarea.selectionEnd
    agentForm.instructions = `${current.slice(0, start)}${template.text}${current.slice(end)}`
    nextTick(() => {
      textarea.focus()
      const caret = start + template.text.length
      textarea.selectionStart = caret
      textarea.selectionEnd = caret
    })
  } else {
    agentForm.instructions = current ? `${current}\n\n${template.text}` : template.text
  }
  clearError('instructions')
}


function parseList(text: string | null | undefined): string[] {
  return String(text || '')
    .split(/[,，\n]/)
    .map((value) => value.trim())
    .filter(Boolean)
}

function parseLines(text: string | null | undefined): string[] {
  return String(text || '')
    .split(/\r?\n/)
    .map((value) => value.trim())
    .filter(Boolean)
}

function parseObject(text: string | null | undefined, label: string): Record<string, unknown> {
  if (!text || !text.trim()) return {}
  let value: unknown
  try {
    value = JSON.parse(text)
  } catch {
    throw new Error(`${label} 必须是合法 JSON`)
  }
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    throw new Error(`${label} 必须是 JSON 对象`)
  }
  return value as Record<string, unknown>
}

function checkNumber(key: string, value: number | null | undefined, min: number, max: number, label: string) {
  if (value === null || value === undefined || Number.isNaN(value) || value < min || value > max) {
    errors[key] = `${label}需在 ${min} - ${max} 之间`
  }
}

/* ---------------- editors ---------------- */

function openAgent(row?: AdminAgent) {
  clearErrors()
  touched.clear()
  diffRows.value = []
  diffVisible.value = false
  pendingSave = null
  agentOriginal.value = row || null
  capabilityTab.value = 'tools'
  advancedOpen.value = []
  skillSearch.value = ''
  skillOriginFilter.value = []
  skillDraftCache.value = []
  const initialMode = modeFromSelection(row?.skills)
  const initialNames = row
    ? (Array.isArray(row.skills.names) && row.skills.names.length
      ? [...row.skills.names]
      : legacySelectionNames(row.skills))
    : []
  skillOriginalNames.value = initialNames
  skillsMode.value = initialMode
  skillLegacyBinding.value = Boolean(row && !row.skills.mode &&
    ((row.skills.include?.length || 0) > 0 || (row.skills.exclude?.length || 0) > 0))
  if (initialMode === 'selected') skillDraftCache.value = [...initialNames]
  editingId.value = row?.id || ''
  editorType.value = 'agents'
  reset(agentForm)
  if (row) {
    Object.assign(agentForm, {
      ...row,
      toolsInclude: row.tools.include.join(', '),
      toolsExclude: row.tools.exclude.join(', '),
      toolsExcludeCategories: row.tools.excludeCategories.join(', '),
      skillsInclude: row.skills.include.join(', '),
      skillsExclude: row.skills.exclude.join(', '),
      skillsNames: initialNames,
      skillsMode: initialMode,
      skillsAdditionalPaths: row.skills.additionalPaths.join(', '),
      skillsEnableScripts: row.skills.enableScripts ?? null,
      skillsMcpSources: (row.skills.mcpSources || []).join(', '),
      mcpServers: [...row.mcpServers],
    })
  } else {
    Object.assign(agentForm, {
      id: '', name: '', description: '', model: 'default', mode: 'execute', instructions: '',
      maxIterations: 12, maxToolCalls: 40, maxToolResultChars: 32000, toolTimeoutSeconds: 120,
      temperature: 0.3, maxOutputTokens: null, compactionTokenBudget: 48000,
      enableAgentMode: true, enableTodo: true, enableMemory: true, enableSkills: true, enableCompaction: true,
      toolsInclude: '', toolsExclude: '', toolsExcludeCategories: '',
      skillsInclude: '', skillsExclude: '', skillsNames: [], skillsMode: 'inherit',
      skillsAdditionalPaths: '', skillsEnableScripts: null, skillsMcpSources: '',
      mcpServers: [], enabled: true, isDefault: false,
    })
  }
  editorVisible.value = true
}

/** 表单变更即校验（提示仍按 touched 过滤），保存前不依赖一次集中校验。 */
watch(agentForm, () => {
  if (editorVisible.value && editorType.value === 'agents') validateAgent()
}, { deep: true })

function openModel(row?: AdminModel) {
  clearErrors()
  editingId.value = row?.name || ''
  editorType.value = 'models'
  reset(modelForm)
  modelTestResult.value = null
  if (row) {
    Object.assign(modelForm, {
      ...row,
      extraHeadersText: JSON.stringify(row.extraHeaders || {}, null, 2),
    })
  } else {
    Object.assign(modelForm, {
      name: '', provider: providers.value[0]?.name || 'openai', model: '', baseUrl: '', apiVersion: '',
      timeoutSeconds: 180, maxRetries: 2, apiKeyEnv: '', extraHeadersText: '{}', description: '',
      supportsVision: null,
      enabled: true, isDefault: models.value.length === 0,
    })
    applyProviderDefault()
  }
  modelForm.apiKey = ''
  modelForm.clearApiKey = false
  modelForm.hasApiKey = Boolean(row?.hasApiKey)
  modelForm.apiKeyMasked = row?.apiKeyMasked || ''
  editorVisible.value = true
}

/** 保存前测试连接：使用当前草稿（含新填写的 Key），不写数据库。 */
async function testModelConnection() {
  if (!validateModel()) {
    Object.keys(errors).forEach((key) => touched.add(key))
    focusFirstError()
    return
  }

  testingModel.value = true
  modelTestResult.value = null
  try {
    const result = await api.testModelDraft({
      ...modelPayload(),
      name: editingId.value || modelForm.name,
    })
    modelTestResult.value = result
    ElMessage.success(result.message || '连接成功')
  } catch (error) {
    const message = error instanceof ApiError ? error.message : String(error)
    modelTestResult.value = { ok: false, error: message }
    ElMessage.error(message)
  } finally {
    testingModel.value = false
  }
}

function applyProviderDefault() {
  const defaults: Record<string, string> = {
    openai: 'https://api.openai.com/v1',
    'openai-compatible': 'https://api.openai.com/v1',
    custom: 'https://api.openai.com/v1',
    deepseek: 'https://api.deepseek.com/v1',
    ollama: 'http://localhost:11434/v1',
    mock: '',
    offline: '',
  }
  const keys: Record<string, string> = {
    openai: 'OPENAI_API_KEY',
    'openai-compatible': 'OPENAI_API_KEY',
    custom: 'OPENAI_API_KEY',
    deepseek: 'DEEPSEEK_API_KEY',
    'azure-openai': 'AZURE_OPENAI_API_KEY',
    azure: 'AZURE_OPENAI_API_KEY',
  }
  modelForm.baseUrl = defaults[modelForm.provider] ?? ''
  if (!editingId.value || !modelForm.apiKeyEnv) {
    modelForm.apiKeyEnv = keys[modelForm.provider] ?? ''
  }
}

function openTool(row?: AdminTool) {
  clearErrors()
  editingId.value = row?.name || ''
  editorType.value = 'tools'
  reset(toolForm)
  if (row) {
    Object.assign(toolForm, { ...row, settingsText: JSON.stringify(row.settings || {}, null, 2) })
  } else {
    Object.assign(toolForm, { name: '', kind: 'tool', category: 'general', enabled: true, description: '', settingsText: '{}' })
  }
  editorVisible.value = true
}

function openMcp(row?: AdminMcp) {
  clearErrors()
  editingId.value = row?.name || ''
  editorType.value = 'mcp'
  reset(mcpForm)
  if (row) {
    Object.assign(mcpForm, {
      ...row,
      argsText: (row.args || []).join('\n'),
      envText: JSON.stringify(row.env || {}, null, 2),
      headersText: JSON.stringify(row.headers || {}, null, 2),
      toolAllowText: (row.toolAllow || []).join(', '),
      toolDenyText: (row.toolDeny || []).join(', '),
    })
  } else {
    Object.assign(mcpForm, {
      name: '', transport: 'stdio', command: '', argsText: '', envText: '{}', url: '', headersText: '{}',
      enabled: true, requireApproval: true, required: false, timeoutSeconds: 30,
      toolAllowText: '', toolDenyText: '', exposeResourcesAsTools: false, exposePromptsAsTools: false,
    })
  }
  editorVisible.value = true
}

function openSkill(row?: AdminSkill, kind: 'directory' | 'mcp' | 'inline' = 'directory') {
  clearErrors()
  editingId.value = row?.name || ''
  editorType.value = 'skills'
  reset(skillForm)
  skillNameAuto.value = !row
  if (row) {
    Object.assign(skillForm, { ...row })
  } else {
    Object.assign(skillForm, { name: '', kind, path: '', description: '', body: '', enabled: true })
  }
  editorVisible.value = true
}

/** 目录路径变化时给新来源推导名称；用户手动改过名称后不再覆盖。 */
function onDirectoryPathChange(path: string) {
  if (isEditing.value || !skillNameAuto.value) return
  const name = (path || '').replace(/\\/g, '/').replace(/\/+$/, '').split('/').filter(Boolean).pop() || ''
  skillForm.name = name
}

/** MCP 接入沿用服务器名，避免“来源名”和“技能名”混淆。 */
function onMcpSourceChange(server: string) {
  skillNameAuto.value = false
  skillForm.name = server
  if (!String(skillForm.description || '').trim()) {
    const target = mcps.value.find((item) => item.name === server)
    skillForm.description = target
      ? `从 MCP 服务器 ${server} 发现技能（${target.transport === 'http' ? target.url || 'HTTP' : target.command || 'stdio'}）`
      : `从 MCP 服务器 ${server} 发现技能`
  }
}

function openCreate() {
  if (tab.value === 'agents') openAgent()
  else if (tab.value === 'models') openModel()
  else if (tab.value === 'tools') openTool()
  else if (tab.value === 'mcp') openMcp()
  else openSkill()
}

/* ---------------- skill browser ---------------- */

async function openBrowser(row: AdminSkill) {
  clearErrors()
  browserCandidates.value = row.resolvedSkills?.length ? [...row.resolvedSkills] : (row.kind === 'inline' ? [row.name] : [])
  browserVisible.value = true
  browserTree.value = null
  browserFile.value = null
  browserFilePath.value = ''
  browserSkill.value = ''
  if (!browserCandidates.value.length) {
    ElMessage.warning('该来源还没有加载到技能，请确认目录下存在 SKILL.md 并已保存生效。')
    return
  }
  await selectBrowserSkill(browserCandidates.value[0])
}

async function selectBrowserSkill(name: string) {
  browserSkill.value = name
  browserTree.value = null
  browserFile.value = null
  browserFilePath.value = ''
  browserTreeLoading.value = true
  try {
    browserTree.value = await api.skillTree(name)
    const first = findDefaultFile(browserTree.value)
    if (first) await loadBrowserFile(first)
  } catch (error) {
    fail(error)
  } finally {
    browserTreeLoading.value = false
  }
}

function findDefaultFile(node: SkillTreeNode | null): string {
  if (!node) return ''
  const files: SkillTreeNode[] = []
  const walk = (current: SkillTreeNode) => {
    if (current.type === 'file') files.push(current)
    else current.children.forEach(walk)
  }
  walk(node)
  return (files.find((item) => item.name.toLowerCase() === 'skill.md') || files[0])?.path || ''
}

async function loadBrowserFile(path: string) {
  if (!path) return
  browserFilePath.value = path
  browserFileLoading.value = true
  try {
    browserFile.value = await api.skillFile(browserSkill.value, path)
  } catch (error) {
    browserFile.value = null
    fail(error)
  } finally {
    browserFileLoading.value = false
  }
}

function onBrowserNodeClick(node: SkillTreeNode) {
  if (node.type === 'file') loadBrowserFile(node.path)
}

function formatSize(size: number) {
  if (!size) return '0 B'
  if (size < 1024) return `${size} B`
  if (size < 1024 * 1024) return `${(size / 1024).toFixed(1)} KB`
  return `${(size / 1024 / 1024).toFixed(1)} MB`
}

function modelOf(name: string) {
  return models.value.find((item) => item.name === name) || null
}

/* ---------------- skill import ---------------- */

function openImport() {
  importMode.value = 'zip'
  importUrl.value = ''
  importPath.value = ''
  importFile.value = null
  importFileName.value = ''
  importResult.value = null
  importVisible.value = true
}

function onImportFile(file: any) {
  importFile.value = file?.raw ?? null
  importFileName.value = file?.name ?? ''
}

function onImportFileRemove() {
  importFile.value = null
  importFileName.value = ''
}

/** 跳转到智能体配置，便于把导入的技能加入 include。 */
function configureFilteredAgents() {
  importVisible.value = false
  location.hash = '#/config/agents'
}

async function submitImport() {  if (importMode.value === 'zip' && !importFile.value) {
    ElMessage.warning('请选择要导入的 zip 文件')
    return
  }

  if (importMode.value === 'git' && !/^https?:\/\/.+/.test(importUrl.value.trim())) {
    ElMessage.warning('请填写 http/https 开头的 Git 仓库地址')
    return
  }

  importing.value = true
  // 每次导入先清空上次结果，避免失败时仍显示旧的“已导入”提示。
  importResult.value = null
  try {
    const result = importMode.value === 'zip'
      ? await api.importSkillZip(importFile.value as File)
      : await api.importSkillGit(importUrl.value.trim(), importPath.value.trim())
    const entity = (result.entity || {}) as {
      imported?: string[]
      skipped?: string[]
      directory?: string
      verified?: boolean
      conflicts?: string[]
      filteredAgents?: string[]
      scanPaths?: string[]
    }
    const filteredAgents = entity.filteredAgents || []
    importResult.value = {
      imported: entity.imported || [],
      skipped: entity.skipped || [],
      directory: entity.directory || '',
      verified: entity.verified,
      conflicts: entity.conflicts || [],
      filteredAgents,
      scanPaths: entity.scanPaths || [],
      applied: result.applied,
    }
    if (!result.applied) ElMessage.warning(result.message || '技能已写入，但运行期应用失败')
    else if (filteredAgents.length) ElMessage.warning(result.message || '技能已导入，但部分智能体的过滤规则未包含它')
    else ElMessage.success(result.message || '技能已导入并生效')
    emit('changed')
    loadAll()
  } catch (error) {
    fail(error)
  } finally {
    importing.value = false
  }
}

function editorTitle() {
  if (editorType.value === 'skills') {
    const label = ({ directory: '目录来源', mcp: 'MCP 接入', inline: '内联技能' } as Record<string, string>)[skillForm.kind] || '技能来源'
    return `${isEditing.value ? '编辑' : '新增'}${label}`
  }
  const label = ({ agents: '智能体', models: '模型档案', tools: '工具配置', mcp: 'MCP 服务器' } as Record<string, string>)[editorType.value]
  return `${isEditing.value ? '编辑' : '新增'}${label}`
}

function editorSubtitle() {
  return {
    agents: '配置模型、指令、运行上限与可用能力；保存后热更新运行时。',
    models: '厂商、模型名与 endpoint 独立配置；密钥加密保存且只回显掩码。',
    tools: '内置模块控制全局工具行为；工具覆盖按名称启用或禁用。',
    mcp: 'stdio 启动本地进程，HTTP 连接 Streamable MCP 服务。',
    skills: '来源决定从哪里发现技能；智能体绑定只决定谁能用。',
  }[editorType.value]
}

function validateAgent(): boolean {
  clearErrors()
  if (!editingId.value && !/^[A-Za-z0-9_.*-]{1,64}$/.test(agentForm.id || '')) {
    errors.id = 'ID 只能包含字母、数字、下划线、点、星号与短横线（1-64）'
  }
  if (!String(agentForm.name || '').trim()) errors.name = '名称不能为空'
  if (!agentForm.model) errors.model = '请选择模型档案'
  else {
    const target = models.value.find((item) => item.name === agentForm.model)
    if (target && !target.enabled) errors.model = '该模型档案已禁用，无法被智能体引用'
    else if (!target && models.value.length > 0 && !modelOptions.value.includes(agentForm.model)) {
      errors.model = '模型档案不存在，请重新选择'
    }
  }
  if (String(agentForm.instructions || '').length > 8000) {
    errors.instructions = `系统指令最多 8000 字符，当前 ${String(agentForm.instructions || '').length}`
  }
  if (!['execute', 'plan'].includes(agentForm.mode)) errors.mode = '模式只能是 execute 或 plan'
  checkNumber('maxIterations', agentForm.maxIterations, 1, 100, '最大迭代')
  checkNumber('maxToolCalls', agentForm.maxToolCalls, 1, 1000, '最大工具调用')
  checkNumber('maxToolResultChars', agentForm.maxToolResultChars, 1000, 10000000, '工具结果上限')
  checkNumber('toolTimeoutSeconds', agentForm.toolTimeoutSeconds, 1, 3600, '工具超时')
  checkNumber('compactionTokenBudget', agentForm.compactionTokenBudget, 1000, 2000000, '压缩预算')
  if (agentForm.maxOutputTokens !== null && agentForm.maxOutputTokens !== undefined &&
      agentForm.maxOutputTokens !== '') {
    checkNumber('maxOutputTokens', agentForm.maxOutputTokens, 1, 2000000, '最大输出 Token')
  }
  if (agentForm.temperature !== null && agentForm.temperature !== undefined &&
      (agentForm.temperature < 0 || agentForm.temperature > 2)) {
    errors.temperature = '温度需在 0 - 2 之间'
  }
  if (agentForm.isDefault && !agentForm.enabled) errors.enabled = '默认智能体必须保持启用'
  const mcpValue: string[] = agentForm.mcpServers || []
  if (mcpValue.includes('none') && mcpValue.length > 1) {
    errors.mcpServers = "none（不使用 MCP）必须单独选择"
  }
  if (toolIncludeValues.value.includes('none') && toolIncludeValues.value.length > 1) {
    errors.toolsInclude = 'none（不使用任何工具）必须单独选择'
  }
  if (skillIncludeValues.value.includes('none') && skillIncludeValues.value.length > 1) {
    errors.skillsInclude = 'none（不使用任何技能）必须单独选择'
  }
  return Object.keys(errors).length === 0
}

function validateModel(): boolean {
  clearErrors()
  if (!editingId.value && !/^[A-Za-z0-9_-]{1,64}$/.test(modelForm.name || '')) {
    errors.name = '名称只能包含字母、数字、下划线与短横线（1-64）'
  }
  if (!modelProviderOptions.value.includes(modelForm.provider)) {
    errors.provider = '请选择已注册的模型厂商'
  }
  if (!String(modelForm.model || '').trim()) errors.model = '模型名不能为空'
  const offline = ['mock', 'offline'].includes(modelForm.provider)
  if (!offline) {
    if (!/^https?:\/\/.+/.test(String(modelForm.baseUrl || ''))) {
      errors.baseUrl = 'endpoint 需要 http/https 绝对地址'
    }
  }
  checkNumber('timeoutSeconds', modelForm.timeoutSeconds, 5, 3600, '超时时间')
  checkNumber('maxRetries', modelForm.maxRetries, 0, 10, '重试次数')
  if (modelForm.apiKeyEnv && !/^[A-Za-z_][A-Za-z0-9_]*$/.test(modelForm.apiKeyEnv)) {
    errors.apiKeyEnv = '请填写合法的环境变量名，例如 OPENAI_API_KEY'
  }
  // 密钥：新填值立即校验；留空表示保留已保存密钥；显式清除与填写互斥。
  const apiKey = String(modelForm.apiKey || '').trim()
  if (apiKey && modelForm.clearApiKey) {
    errors.apiKey = '不能同时填写新密钥与勾选「清除已保存密钥」'
  } else if (apiKey && (apiKey.length < 8 || apiKey.length > 512)) {
    errors.apiKey = '密钥长度需在 8-512 之间'
  } else if (apiKey && /\s/.test(apiKey)) {
    errors.apiKey = '密钥不能包含空白字符'
  } else if (!offline && modelKeyRequired.value && !editingId.value) {
    const hasSaved = Boolean(modelForm.hasApiKey) && !modelForm.clearApiKey
    if (!apiKey && !hasSaved && !modelForm.apiKeyEnv) {
      errors.apiKey = '该厂商需要 API Key：请填写密钥，或填写已设置的环境变量名'
    }
  }
  try {
    parseObject(modelForm.extraHeadersText, '附加请求头')
  } catch (error) {
    errors.extraHeaders = (error as Error).message
  }
  if (modelForm.isDefault && !modelForm.enabled) errors.enabled = '默认模型必须保持启用'
  return Object.keys(errors).length === 0
}

function validateTool(): boolean {
  clearErrors()
  if (!/^[A-Za-z0-9_.*-]{1,128}$/.test(toolForm.name || '')) {
    errors.name = '名称只能包含字母、数字、下划线、点、星号与短横线（1-128）'
  }
  if (toolForm.kind === 'module' && !modules.value.includes(toolForm.name)) {
    errors.name = `内置模块只能是：${modules.value.join(' / ')}`
  }
  let settings: Record<string, unknown> = {}
  try {
    settings = parseObject(toolForm.settingsText, '参数')
  } catch (error) {
    errors.settings = (error as Error).message
  }
  if (!errors.settings && toolForm.kind === 'module') {
    const has = (key: string) => Object.prototype.hasOwnProperty.call(settings, key)
    if (toolForm.name === 'file') {
      if (has('maxReadBytes')) checkNumber('settings', Number(settings.maxReadBytes), 1024, 1000000000, 'maxReadBytes')
      if (has('maxSearchResults')) checkNumber('settings', Number(settings.maxSearchResults), 1, 100000, 'maxSearchResults')
    } else if (toolForm.name === 'shell') {
      if (has('timeoutSeconds')) checkNumber('settings', Number(settings.timeoutSeconds), 1, 3600, 'timeoutSeconds')
      if (has('maxOutputChars')) checkNumber('settings', Number(settings.maxOutputChars), 1000, 10000000, 'maxOutputChars')
    } else if (toolForm.name === 'http') {
      if (has('maxChars')) checkNumber('settings', Number(settings.maxChars), 100, 1000000, 'maxChars')
      if (has('timeoutSeconds')) checkNumber('settings', Number(settings.timeoutSeconds), 1, 300, 'timeoutSeconds')
    }
  }
  return Object.keys(errors).length === 0
}

function validateMcp(): boolean {
  clearErrors()
  if (!/^[A-Za-z0-9_.*-]{1,64}$/.test(mcpForm.name || '')) {
    errors.name = '名称只能包含字母、数字、下划线、点、星号与短横线（1-64）'
  }
  if (!['stdio', 'http'].includes(mcpForm.transport)) errors.transport = '传输只能是 stdio 或 http'
  if (mcpForm.transport === 'stdio' && !String(mcpForm.command || '').trim()) {
    errors.command = 'stdio 传输需要填写命令'
  }
  if (mcpForm.transport === 'http' && !/^https?:\/\//.test(String(mcpForm.url || ''))) {
    errors.url = 'http 传输需要 http/https 绝对地址'
  }
  checkNumber('timeoutSeconds', mcpForm.timeoutSeconds, 1, 3600, '超时时间')
  try {
    parseObject(mcpForm.envText, '环境变量')
  } catch (error) {
    errors.env = (error as Error).message
  }
  try {
    parseObject(mcpForm.headersText, '请求头')
  } catch (error) {
    errors.headers = (error as Error).message
  }
  return Object.keys(errors).length === 0
}

function validateSkill(): boolean {
  clearErrors()
  if (!/^[A-Za-z0-9_.*-]{1,64}$/.test(skillForm.name || '')) {
    errors.name = '名称只能包含字母、数字、下划线、点、星号与短横线（1-64）'
  }
  if (!['directory', 'inline', 'mcp'].includes(skillForm.kind)) errors.kind = '类型只能是 directory、inline 或 mcp'
  if (skillForm.kind === 'directory' && !String(skillForm.path || '').trim()) {
    errors.path = '请选择或填写技能目录'
  }
  if (skillForm.kind === 'mcp') {
    if (!String(skillForm.path || '').trim()) errors.path = '请选择 MCP 服务器'
    else if (!mcps.value.some((item) => item.name === skillForm.path)) {
      errors.path = 'MCP 服务器不存在，请先在「MCP」页签创建'
    }
  }
  if (skillForm.kind === 'inline' && !String(skillForm.body || '').trim()) {
    errors.body = '内联技能需要填写正文'
  }
  return Object.keys(errors).length === 0
}

function agentPayload() {
  return {
    name: agentForm.name,
    description: agentForm.description || null,
    model: agentForm.model,
    instructions: agentForm.instructions || null,
    mode: agentForm.mode,
    maxIterations: agentForm.maxIterations,
    maxToolCalls: agentForm.maxToolCalls,
    maxToolResultChars: agentForm.maxToolResultChars,
    toolTimeoutSeconds: agentForm.toolTimeoutSeconds,
    temperature: agentForm.temperature === '' ? null : agentForm.temperature,
    maxOutputTokens: agentForm.maxOutputTokens === '' ? null : agentForm.maxOutputTokens,
    compactionTokenBudget: agentForm.compactionTokenBudget,
    enableAgentMode: agentForm.enableAgentMode,
    enableTodo: agentForm.enableTodo,
    enableMemory: agentForm.enableMemory,
    enableSkills: agentForm.enableSkills,
    enableCompaction: agentForm.enableCompaction,
    tools: {
      include: parseList(agentForm.toolsInclude),
      exclude: parseList(agentForm.toolsExclude),
      excludeCategories: parseList(agentForm.toolsExcludeCategories),
    },
    skills: {
      // 新绑定模型：mode + names；include/exclude 仅作兼容字段，保存时清空。
      mode: skillsMode.value,
      names: skillsMode.value === 'selected' ? [...skillNameValues.value] : [],
      include: [],
      exclude: [],
      additionalPaths: parseList(agentForm.skillsAdditionalPaths),
      enableScripts: agentForm.skillsEnableScripts ?? null,
      mcpSources: parseList(agentForm.skillsMcpSources),
    },
    mcpServers: agentForm.mcpServers || [],
    enabled: agentForm.enabled,
    isDefault: agentForm.isDefault,
  }
}

/** 保存前差异摘要：只比较关键字段，指令按字符数对比（正文 diff 留给“生效配置”页）。 */
function agentDiff(payload: Record<string, any>, row: AdminAgent) {
  const rows: { label: string; before: string; after: string }[] = []
  const fmt = (value: unknown): string => {
    if (value === null || value === undefined || value === '') return '（空）'
    if (Array.isArray(value)) return value.length ? value.join(', ') : '（空）'
    if (typeof value === 'boolean') return value ? '开' : '关'
    return String(value)
  }
  const add = (label: string, before: unknown, after: unknown) => {
    const previous = fmt(before)
    const next = fmt(after)
    if (previous !== next) rows.push({ label, before: previous, after: next })
  }
  const flags = (source: Record<string, any>) => [
    source.enableAgentMode ? '计划/执行' : '',
    source.enableTodo ? '待办' : '',
    source.enableMemory ? '记忆' : '',
    source.enableSkills ? '技能' : '',
    source.enableCompaction ? '压缩' : '',
  ].filter(Boolean).join(' · ')
  const describeSkills = (skills: Record<string, any>) => {
    const mode = String(skills?.mode || '').toLowerCase()
    const names = Array.isArray(skills?.names) ? skills.names : []
    if (mode === 'off') return '已关闭'
    if (mode === 'all') return '全部可用'
    if (mode === 'selected') return `仅选择 ${names.length} 项${names.length ? `：${names.join(', ')}` : ''}`
    if (mode === 'inherit') return '跟随全局'
    const include = skills?.include || []
    if (!include.length && !(skills?.exclude || []).length) return '跟随全局（旧规则）'
    if (include.length === 1 && include[0].toLowerCase() === 'none') return '已关闭（旧规则）'
    return `旧规则 ${include.length} 项（保存后转换为显式清单）`
  }

  add('名称', row.name, payload.name)
  add('模型档案', row.model, payload.model)
  add('运行模式', row.mode, payload.mode)
  add('描述', row.description, payload.description)
  add('系统指令', `${(row.instructions || '').length} 字符`, `${(payload.instructions || '').length} 字符`)
  add('工具白名单', row.tools.include, payload.tools.include)
  add('工具黑名单', row.tools.exclude, payload.tools.exclude)
  add('排除类别', row.tools.excludeCategories, payload.tools.excludeCategories)
  add('技能绑定', describeSkills(row.skills), describeSkills(payload.skills))
  add('额外技能目录', row.skills.additionalPaths, payload.skills.additionalPaths)
  add('技能脚本', row.skills.enableScripts, payload.skills.enableScripts)
  add('MCP 技能源', row.skills.mcpSources || [], payload.skills.mcpSources)
  add('MCP 服务器', row.mcpServers, payload.mcpServers)
  add('最大迭代', row.maxIterations, payload.maxIterations)
  add('最大工具调用', row.maxToolCalls, payload.maxToolCalls)
  add('工具结果上限', row.maxToolResultChars, payload.maxToolResultChars)
  add('工具超时（秒）', row.toolTimeoutSeconds, payload.toolTimeoutSeconds)
  add('压缩预算', row.compactionTokenBudget, payload.compactionTokenBudget)
  add('温度', row.temperature, payload.temperature)
  add('最大输出 Token', row.maxOutputTokens, payload.maxOutputTokens)
  add('模块开关', flags(row), flags(payload))
  add('启用状态', row.enabled, payload.enabled)
  add('默认档案', row.isDefault, payload.isDefault)
  return rows
}

function modelPayload() {
  return {
    name: modelForm.name,
    provider: modelForm.provider,
    model: modelForm.model,
    baseUrl: modelForm.baseUrl || '',
    apiVersion: modelForm.apiVersion || '',
    timeoutSeconds: modelForm.timeoutSeconds,
    maxRetries: modelForm.maxRetries,
    apiKeyEnv: modelForm.apiKeyEnv || '',
    apiKey: String(modelForm.apiKey || '').trim(),
    clearApiKey: Boolean(modelForm.clearApiKey),
    extraHeaders: parseObject(modelForm.extraHeadersText, '附加请求头'),
    description: modelForm.description || null,
    supportsVision: modelForm.supportsVision ?? null,
    enabled: modelForm.enabled,
    isDefault: modelForm.isDefault,
  }
}

function toolPayload() {
  return {
    name: toolForm.name,
    kind: toolForm.kind,
    category: toolForm.category,
    enabled: toolForm.enabled,
    description: toolForm.description || null,
    settings: parseObject(toolForm.settingsText, '参数'),
  }
}

function mcpPayload() {
  return {
    name: mcpForm.name,
    transport: mcpForm.transport,
    command: mcpForm.command || null,
    args: parseLines(mcpForm.argsText),
    env: parseObject(mcpForm.envText, '环境变量'),
    url: mcpForm.url || null,
    headers: parseObject(mcpForm.headersText, '请求头'),
    enabled: mcpForm.enabled,
    requireApproval: mcpForm.requireApproval,
    required: mcpForm.required,
    timeoutSeconds: mcpForm.timeoutSeconds,
    toolAllow: parseList(mcpForm.toolAllowText),
    toolDeny: parseList(mcpForm.toolDenyText),
    exposeResourcesAsTools: mcpForm.exposeResourcesAsTools,
    exposePromptsAsTools: mcpForm.exposePromptsAsTools,
  }
}

function skillPayload() {
  return {
    name: skillForm.name,
    kind: skillForm.kind,
    path: ['directory', 'mcp'].includes(skillForm.kind) ? skillForm.path || '' : null,
    description: skillForm.description || null,
    body: skillForm.kind === 'inline' ? skillForm.body || '' : null,
    enabled: skillForm.enabled,
  }
}

async function submit() {
  const valid = editorType.value === 'agents' ? validateAgent()
    : editorType.value === 'models' ? validateModel()
      : editorType.value === 'tools' ? validateTool()
        : editorType.value === 'mcp' ? validateMcp()
          : validateSkill()
  if (!valid) {
    Object.keys(errors).forEach((key) => touched.add(key))
    ElMessage.error(Object.keys(errors).length
      ? `还有 ${Object.keys(errors).length} 项需要修正，已定位到第一个错误字段`
      : '请检查表单中标记的字段')
    focusFirstError()
    return
  }

  if (editorType.value === 'agents' && editingId.value && agentOriginal.value) {
    const rows = agentDiff(agentPayload(), agentOriginal.value)
    if (!rows.length) {
      ElMessage.info('未检测到修改，无需保存')
      return
    }
    diffRows.value = rows
    pendingSave = performSave
    diffVisible.value = true
    return
  }

  await performSave()
}

async function confirmDiffSave() {
  diffVisible.value = false
  const save = pendingSave
  pendingSave = null
  if (save) await save()
}

async function performSave() {
  saving.value = true
  try {
    let result: MutationResult
    if (editorType.value === 'agents') {
      result = editingId.value
        ? await api.updateAgent(editingId.value, agentPayload())
        : await api.createAgent({ ...agentPayload(), id: agentForm.id })
    } else if (editorType.value === 'models') {
      result = editingId.value
        ? await api.updateModel(editingId.value, modelPayload())
        : await api.createModel(modelPayload())
    } else if (editorType.value === 'tools') {
      result = editingId.value
        ? await api.updateTool(editingId.value, toolPayload())
        : await api.createTool(toolPayload())
    } else if (editorType.value === 'mcp') {
      result = editingId.value
        ? await api.updateMcp(editingId.value, mcpPayload())
        : await api.createMcp(mcpPayload())
    } else {
      result = editingId.value
        ? await api.updateSkill(editingId.value, skillPayload())
        : await api.createSkill(skillPayload())
    }
    editorVisible.value = false
    report(result, '配置已保存')
  } catch (error) {
    fail(error)
  } finally {
    saving.value = false
  }
}

/* ---------------- list actions ---------------- */

function agentRowPayload(row: AdminAgent) {
  return {
    name: row.name, description: row.description, model: row.model, instructions: row.instructions,
    mode: row.mode, maxIterations: row.maxIterations, maxToolCalls: row.maxToolCalls,
    maxToolResultChars: row.maxToolResultChars, toolTimeoutSeconds: row.toolTimeoutSeconds,
    temperature: row.temperature, maxOutputTokens: row.maxOutputTokens,
    compactionTokenBudget: row.compactionTokenBudget, enableAgentMode: row.enableAgentMode,
    enableTodo: row.enableTodo, enableMemory: row.enableMemory, enableSkills: row.enableSkills,
    enableCompaction: row.enableCompaction,
    tools: { include: row.tools.include, exclude: row.tools.exclude, excludeCategories: row.tools.excludeCategories },
    skills: {
      include: row.skills.include, exclude: row.skills.exclude,
      additionalPaths: row.skills.additionalPaths, enableScripts: row.skills.enableScripts ?? null,
      mcpSources: row.skills.mcpSources || [],
    },
    mcpServers: row.mcpServers, enabled: row.enabled, isDefault: row.isDefault,
  }
}

function modelRowPayload(row: AdminModel, enabledValue = row.enabled) {
  return {
    name: row.name, provider: row.provider, model: row.model, baseUrl: row.baseUrl || '',
    apiVersion: row.apiVersion || '', timeoutSeconds: row.timeoutSeconds, maxRetries: row.maxRetries,
    apiKeyEnv: row.apiKeyEnv || '', extraHeaders: row.extraHeaders || {}, description: row.description,
    supportsVision: row.supportsVision ?? null,
    enabled: enabledValue, isDefault: row.isDefault,
  }
}

function toolRowPayload(row: AdminTool, enabledValue = row.enabled) {
  return {
    name: row.name, kind: row.kind, category: row.category, enabled: enabledValue,
    description: row.description, settings: row.settings,
  }
}

function mcpRowPayload(row: AdminMcp, enabledValue = row.enabled) {
  return {
    name: row.name, transport: row.transport, command: row.command, args: row.args, env: row.env,
    url: row.url, headers: row.headers, enabled: enabledValue, requireApproval: row.requireApproval,
    required: row.required, timeoutSeconds: row.timeoutSeconds, toolAllow: row.toolAllow,
    toolDeny: row.toolDeny, exposeResourcesAsTools: row.exposeResourcesAsTools,
    exposePromptsAsTools: row.exposePromptsAsTools,
  }
}

function skillRowPayload(row: AdminSkill, enabledValue = row.enabled) {
  return {
    name: row.name, kind: row.kind, path: row.path, description: row.description,
    body: row.body, enabled: enabledValue,
  }
}

async function toggleAgent(row: AdminAgent, value: boolean) {
  const key = `agent:${row.id}`
  switching.add(key)
  try {
    report(await api.toggleAgent(row.id, value), '智能体状态已更新')
  } catch (error) {
    fail(error)
    loadAll()
  } finally {
    switching.delete(key)
  }
}

async function toggleModel(row: AdminModel, value: boolean) {
  const key = `model:${row.name}`
  switching.add(key)
  try {
    report(await api.toggleModel(row.name, value), '模型状态已更新')
  } catch (error) {
    fail(error)
    loadAll()
  } finally {
    switching.delete(key)
  }
}

async function makeDefaultModel(row: AdminModel) {
  try {
    report(await api.setDefaultModel(row.name), '默认模型已更新')
  } catch (error) {
    fail(error)
  }
}

async function toggleTool(row: AdminTool, value: boolean) {
  const key = `tool:${row.name}`
  switching.add(key)
  try {
    report(await api.toggleTool(row.name, value), '工具状态已更新')
  } catch (error) {
    fail(error)
    loadAll()
  } finally {
    switching.delete(key)
  }
}

async function toggleMcp(row: AdminMcp, value: boolean) {
  const key = `mcp:${row.name}`
  switching.add(key)
  try {
    report(await api.toggleMcp(row.name, value), 'MCP 状态已更新')
  } catch (error) {
    fail(error)
    loadAll()
  } finally {
    switching.delete(key)
  }
}

async function toggleSkill(row: AdminSkill, value: boolean) {
  const key = `skill:${row.name}`
  switching.add(key)
  try {
    report(await api.toggleSkill(row.name, value), '技能状态已更新')
  } catch (error) {
    fail(error)
    loadAll()
  } finally {
    switching.delete(key)
  }
}

async function makeDefault(row: AdminAgent) {
  try {
    report(await api.setDefaultAgent(row.id), '默认智能体已更新')
  } catch (error) {
    fail(error)
  }
}

async function remove(kind: TabName, name: string) {
  try {
    await ElMessageBox.confirm(`确定删除「${name}」？该操作会写入数据库。`, '删除配置', {
      type: 'warning',
      confirmButtonText: '删除',
      cancelButtonText: '取消',
    })
  } catch {
    return
  }
  try {
    const result = kind === 'agents' ? await api.deleteAgent(name)
      : kind === 'models' ? await api.deleteModel(name)
        : kind === 'tools' ? await api.deleteTool(name)
          : kind === 'mcp' ? await api.deleteMcp(name)
            : await api.deleteSkill(name)
    report(result, '已删除')
  } catch (error) {
    fail(error)
  }
}

function emptyTitle(kind: TabName) {
  if (normalizedKeyword.value) return '没有匹配的配置'
  return {
    agents: '还没有智能体档案',
    models: '还没有模型档案',
    tools: '还没有工具配置',
    mcp: '还没有 MCP 服务器',
    skills: '还没有技能配置',
  }[kind]
}

function emptyDescription(kind: TabName) {
  if (normalizedKeyword.value) return '换个关键词试试，或清空搜索查看全部配置。'
  return {
    agents: '创建第一个智能体，设置模型、指令与可用能力。',
    models: '添加模型档案，为不同智能体绑定不同厂商与 endpoint。',
    tools: '内置模块会随 appsettings 自动初始化，也可以新增工具级开关。',
    mcp: '添加 stdio 或 HTTP MCP 服务器，把外部工具接入智能体。',
    skills: '添加技能目录或内联技能，让智能体按需加载领域知识。',
  }[kind]
}
</script>

<template>
  <component :is="inline ? 'section' : ElDialog" v-bind="dialogProps" :class="inline ? 'page-panel' : ''">
    <template #header>
      <div class="config-hero">
        <div class="hero-icon"><el-icon :size="20"><Setting /></el-icon></div>
        <div class="hero-text">
          <h2>配置中心</h2>
          <p>管理智能体、工具、MCP 与技能；保存后自动热更新运行时。</p>
        </div>
        <div class="hero-meta">
          <el-tag v-if="database" effect="plain" type="info" round>
            {{ database.provider }} · schema v{{ database.schemaVersion }} · {{ database.tables.reduce((sum, item) => sum + item.count, 0) }} 行
          </el-tag>
          <el-tag v-else effect="plain" type="info" round>数据库诊断不可见</el-tag>
          <el-button v-if="!inline" text circle :icon="Close" aria-label="关闭配置中心" @click="visible = false" />
        </div>
      </div>
    </template>

    <div class="config-body">
      <div v-if="inline" class="inline-page-head">
        <h2>配置中心 · {{ activeTab.label }}</h2>
        <p>页签由后端菜单下发，当前账号可见 {{ visibleTabs.length }} / {{ tabs.length }} 个页签。</p>
      </div>
      <el-tabs v-model="tab" class="config-tabs">
        <el-tab-pane v-for="item in visibleTabs" :key="item.name" :name="item.name">
          <template #label>
            <span class="tab-label">
              {{ item.label }}
              <em v-if="tabCount(item.name) !== null">{{ tabCount(item.name) }}</em>
            </span>
          </template>
        </el-tab-pane>
      </el-tabs>

      <div class="config-toolbar">
        <div class="toolbar-copy">
          <h3>{{ activeTab.label }}</h3>
          <p>{{ activeTab.hint }}</p>
        </div>
        <div class="toolbar-actions">
          <el-tag v-if="!canManage" size="small" type="info">只读权限：操作按钮已禁用</el-tag>
          <el-input
            v-if="isCrudTab"
            v-model="keyword" class="search-input" clearable :prefix-icon="Search"
            placeholder="搜索名称、模型或说明"
          />
          <el-button v-if="isCrudTab" :icon="Refresh" :loading="loading" @click="loadAll">刷新</el-button>
          <PermissionButton
            v-if="isCrudTab" :code="`${tab}.create`" type="primary" :icon="Plus" :disabled="!enabled[tab]" @click="openCreate"
          >
            新增{{ activeTab.label }}
          </PermissionButton>
        </div>
      </div>

      <el-alert
        v-if="!enabled[tab]" type="warning" :closable="false" show-icon
        title="数据库未启用，配置管理 API 只读；请先在 appsettings 中启用 database.enabled。"
        class="config-alert"
      />

      <div v-if="tab === 'agents'">
        <el-table
          v-loading="loading" element-loading-text="正在加载智能体…" :data="pagedAgents"
          row-key="id" size="small" class="config-table" max-height="460"
        >
          <el-table-column label="智能体" min-width="200">
            <template #default="{ row }">
              <div class="cell-main">{{ row.name }}</div>
              <div class="cell-sub">
                <code>{{ row.id }}</code>
                <el-tag v-if="row.isDefault" size="small" type="success" effect="light">默认</el-tag>
              </div>
            </template>
          </el-table-column>
          <el-table-column label="模型 / 模式" width="180">
            <template #default="{ row }">
              <el-tag size="small" effect="plain">{{ row.model }}</el-tag>
              <el-tag size="small" effect="plain" :type="row.mode === 'plan' ? 'warning' : 'info'" style="margin-left: 4px">
                {{ row.mode }}
              </el-tag>
              <div v-if="modelOf(row.model)" class="cell-sub">
                {{ modelOf(row.model)!.provider }} / {{ modelOf(row.model)!.model }}
              </div>
              <div v-else class="cell-sub">根配置 model</div>
            </template>
          </el-table-column>
          <el-table-column label="能力范围" min-width="190">
            <template #default="{ row }">
              <span class="cell-sub">
                工具 include {{ row.tools?.include?.length ?? 0 }} / exclude {{ row.tools?.exclude?.length ?? 0 }}
                <br />
                MCP {{ row.mcpServers?.length || '全部' }} · 技能 {{ row.skills?.include?.length || '不限' }}
              </span>
            </template>
          </el-table-column>
          <el-table-column label="启用" width="78" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled" :loading="switching.has(`agent:${row.id}`)"
                :disabled="row.isDefault || !canToggle" @change="(v: any) => toggleAgent(row, Boolean(v))"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="280" fixed="right" align="right">
            <template #default="{ row }">
              <PermissionButton code="agents.view" text :icon="View" @click="openEffective(row)">生效配置</PermissionButton>
              <PermissionButton code="agents.edit" text type="primary" :icon="Edit" @click="openAgent(row)">编辑</PermissionButton>
              <PermissionButton v-if="!row.isDefault" code="agents.default" text :icon="Star" @click="makeDefault(row)">默认</PermissionButton>
              <PermissionButton v-if="!row.isDefault" code="agents.delete" text type="danger" :icon="Delete" @click="remove('agents', row.id)">删除</PermissionButton>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <el-icon :size="30"><Files /></el-icon>
              <b>{{ emptyTitle('agents') }}</b>
              <span>{{ emptyDescription('agents') }}</span>
              <PermissionButton code="agents.create" v-if="!normalizedKeyword" type="primary" plain size="small" :icon="Plus" @click="openAgent()">新增智能体</PermissionButton>
            </div>
          </template>
        </el-table>
        <ListPager
          v-model:page="configPage.agents" v-model:page-size="configPageSize"
          :total="configTotal('agents')" :page-sizes="[10, 20, 50]"
        />
      </div>

      <div v-else-if="tab === 'models'">
        <el-table
          v-loading="loading" element-loading-text="正在加载模型档案…" :data="pagedModels"
          row-key="name" size="small" class="config-table" max-height="460"
        >
          <el-table-column label="模型档案" min-width="170">
            <template #default="{ row }">
              <div class="cell-main">{{ row.name }}</div>
              <div class="cell-sub">
                <el-tag size="small" effect="plain" :type="row.isDefault ? 'success' : 'info'">
                  {{ row.isDefault ? '默认' : '档案' }}
                </el-tag>
                <span>{{ row.enabled ? '启用' : '已禁用' }}</span>
              </div>
            </template>
          </el-table-column>
          <el-table-column label="厂商 / 模型" min-width="180">
            <template #default="{ row }">
              <el-tag size="small" effect="plain">{{ row.provider }}</el-tag>
              <span class="cell-code" style="margin-left: 6px" :title="row.model">{{ row.model }}</span>
            </template>
          </el-table-column>
          <el-table-column label="Endpoint" min-width="220" show-overflow-tooltip>
            <template #default="{ row }">
              <code class="cell-code" :title="row.baseUrl || '厂商默认'">{{ row.baseUrl || '厂商默认' }}</code>
            </template>
          </el-table-column>
          <el-table-column label="密钥" width="210">
            <template #default="{ row }">
              <el-tag v-if="row.hasApiKey" size="small" type="success" effect="plain">
                {{ row.apiKeyMasked || '已加密保存' }}
              </el-tag>
              <el-tag v-else size="small" :type="row.hasCredentials ? 'success' : 'warning'" effect="plain">
                {{ row.hasCredentials ? (row.keySource || '已配置') : '未检测到' }}
              </el-tag>
              <div class="cell-sub">
                {{ row.hasApiKey ? '档案密钥（AES-GCM 密文）' : (row.apiKeyEnv || 'provider 回退链') }}
              </div>
            </template>
          </el-table-column>
          <el-table-column label="启用" width="78" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled" :loading="switching.has(`model:${row.name}`)"
                :disabled="row.isDefault || !canToggle" @change="(v: any) => toggleModel(row, Boolean(v))"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="200" fixed="right" align="right">
            <template #default="{ row }">
              <PermissionButton code="models.edit" text type="primary" :icon="Edit" @click="openModel(row)">编辑</PermissionButton>
              <PermissionButton v-if="!row.isDefault" code="models.default" text :icon="Star" @click="makeDefaultModel(row)">默认</PermissionButton>
              <PermissionButton v-if="!row.isDefault" code="models.delete" text type="danger" :icon="Delete" @click="remove('models', row.name)">删除</PermissionButton>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <el-icon :size="30"><Cpu /></el-icon>
              <b>{{ emptyTitle('models') }}</b>
              <span>{{ emptyDescription('models') }}</span>
              <PermissionButton code="models.create" v-if="!normalizedKeyword" type="primary" plain size="small" :icon="Plus" @click="openModel()">新增模型档案</PermissionButton>
            </div>
          </template>
        </el-table>
        <ListPager
          v-model:page="configPage.models" v-model:page-size="configPageSize"
          :total="configTotal('models')" :page-sizes="[10, 20, 50]"
        />
      </div>

      <div v-else-if="tab === 'tools'">
        <el-alert type="info" :closable="false" show-icon class="tool-system-note">
          技能调用工具（list_skills / load_skill / read_skill_resource / run_skill_script）是系统工具，
          由运行时按技能绑定自动注入，不在此列表；脚本执行由「技能」页的全局与档案开关控制。
        </el-alert>
        <el-table
          v-loading="loading" element-loading-text="正在加载工具配置…" :data="pagedTools"
          row-key="name" size="small" class="config-table" max-height="460"
        >
          <el-table-column label="工具" min-width="190">
            <template #default="{ row }">
              <div class="cell-main"><code>{{ row.name }}</code></div>
              <div class="cell-sub">
                <el-tag size="small" effect="plain" :type="row.builtInModule ? 'success' : 'info'">
                  {{ row.builtInModule ? '内置模块' : '工具覆盖' }}
                </el-tag>
                <span>{{ row.category }}</span>
              </div>
            </template>
          </el-table-column>
          <el-table-column label="说明" min-width="230" show-overflow-tooltip>
            <template #default="{ row }">{{ row.description || '—' }}</template>
          </el-table-column>
          <el-table-column label="参数" min-width="200">
            <template #default="{ row }">
              <code class="cell-code" :title="JSON.stringify(row.settings)">{{ JSON.stringify(row.settings) }}</code>
            </template>
          </el-table-column>
          <el-table-column label="启用" width="78" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled" :loading="switching.has(`tool:${row.name}`)"
                :disabled="!canToggle" @change="(v: any) => toggleTool(row, Boolean(v))"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="160" fixed="right" align="right">
            <template #default="{ row }">
              <PermissionButton code="tools.edit" text type="primary" :icon="Edit" @click="openTool(row)">编辑</PermissionButton>
              <PermissionButton v-if="!row.builtInModule" code="tools.delete" text type="danger" :icon="Delete" @click="remove('tools', row.name)">删除</PermissionButton>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <el-icon :size="30"><Files /></el-icon>
              <b>{{ emptyTitle('tools') }}</b>
              <span>{{ emptyDescription('tools') }}</span>
              <PermissionButton code="tools.create" v-if="!normalizedKeyword" type="primary" plain size="small" :icon="Plus" @click="openTool()">新增工具配置</PermissionButton>
            </div>
          </template>
        </el-table>
        <ListPager
          v-model:page="configPage.tools" v-model:page-size="configPageSize"
          :total="configTotal('tools')" :page-sizes="[10, 20, 50]"
        />
      </div>

      <div v-else-if="tab === 'mcp'">
        <el-table
          v-loading="loading" element-loading-text="正在加载 MCP 服务器…" :data="pagedMcps"
          row-key="name" size="small" class="config-table" max-height="460"
        >
          <el-table-column label="服务器" min-width="180">
            <template #default="{ row }">
              <div class="cell-main">{{ row.name }}</div>
              <div class="cell-sub"><code>{{ row.transport }}</code></div>
            </template>
          </el-table-column>
          <el-table-column label="连接目标" min-width="250">
            <template #default="{ row }">
              <code class="cell-code" :title="row.transport === 'http' ? row.url || '' : [row.command, ...(row.args || [])].join(' ')">{{ row.transport === 'http' ? row.url : [row.command, ...(row.args || [])].join(' ') }}</code>
            </template>
          </el-table-column>
          <el-table-column label="审批 / 必需" width="130">
            <template #default="{ row }">
              <el-tag size="small" effect="plain" :type="row.requireApproval ? 'warning' : 'info'">
                {{ row.requireApproval ? '需审批' : '免审' }}
              </el-tag>
              <el-tag v-if="row.required" size="small" type="danger" effect="plain" style="margin-left: 4px">必需</el-tag>
            </template>
          </el-table-column>
          <el-table-column label="启用" width="78" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled" :loading="switching.has(`mcp:${row.name}`)"
                :disabled="!canToggle" @change="(v: any) => toggleMcp(row, Boolean(v))"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="160" fixed="right" align="right">
            <template #default="{ row }">
              <PermissionButton code="mcp.edit" text type="primary" :icon="Edit" @click="openMcp(row)">编辑</PermissionButton>
              <PermissionButton code="mcp.delete" text type="danger" :icon="Delete" @click="remove('mcp', row.name)">删除</PermissionButton>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <el-icon :size="30"><Files /></el-icon>
              <b>{{ emptyTitle('mcp') }}</b>
              <span>{{ emptyDescription('mcp') }}</span>
              <PermissionButton code="mcp.create" v-if="!normalizedKeyword" type="primary" plain size="small" :icon="Plus" @click="openMcp()">新增 MCP 服务器</PermissionButton>
            </div>
          </template>
        </el-table>
        <ListPager
          v-model:page="configPage.mcp" v-model:page-size="configPageSize"
          :total="configTotal('mcp')" :page-sizes="[10, 20, 50]"
        />
      </div>

      <div v-else class="skill-page">
        <div class="skill-toolbar">
          <div class="skill-stats">
            <b>{{ skillCatalog.length }}</b><span class="cell-sub">个技能</span>
            <el-tag
              v-for="item in skillOriginStats" :key="item.key" size="small"
              :type="originTagType(item.key)" effect="plain" class="skill-stat-tag"
              :class="{ active: skillPageOrigin.includes(item.key) }"
              @click="skillPageOrigin = skillPageOrigin.includes(item.key) ? skillPageOrigin.filter(k => k !== item.key) : [...skillPageOrigin, item.key]"
            >{{ item.label }} {{ item.count }}</el-tag>
            <el-tag v-if="skillConflicts.length" size="small" type="warning" effect="plain">
              冲突 {{ skillConflicts.length }}
            </el-tag>
            <span class="cell-sub">扫描 {{ skillScanPaths.length }} 个目录 · 最近扫描 {{ skillScannedLabel }}</span>
          </div>
          <div class="skill-tools">
            <el-radio-group v-model="skillView" size="small" class="skill-view-switch">
              <el-radio-button value="library">技能库</el-radio-button>
              <el-radio-button value="bindings">智能体绑定</el-radio-button>
            </el-radio-group>
            <template v-if="skillView === 'library'">
              <el-input
                v-model="keyword" class="search-input" clearable :prefix-icon="Search"
                placeholder="搜索技能名 / 描述 / 路径"
              />
              <el-select
                v-model="skillPageOrigin" multiple collapse-tags collapse-tags-tooltip
                placeholder="全部来源" style="width: 132px"
              >
                <el-option
                  v-for="item in skillOriginStats" :key="item.key"
                  :label="`${item.label} (${item.count})`" :value="item.key"
                />
              </el-select>
              <el-button :icon="Refresh" :loading="loading" @click="loadAll">刷新</el-button>
              <PermissionButton code="skills.create" type="primary" :icon="Plus" @click="openAddSkill()">添加技能</PermissionButton>
            </template>
            <el-button v-else :icon="Refresh" :loading="loading" @click="loadAll">刷新</el-button>
          </div>
        </div>

        <el-alert
          v-if="skillMigration && skillMigration.converted > 0"
          type="info" :closable="false" show-icon class="skill-migration-alert"
          :title="`已迁移 ${skillMigration.converted} 个智能体的旧技能绑定`"
        >
          <div class="skill-error-body">
            <span class="cell-ellipsis" :title="skillMigration.warnings.join('；')">
              旧 include/exclude 通配已按当前技能库展开为显式清单，之后新增技能不会自动纳入。
            </span>
          </div>
        </el-alert>

        <template v-if="skillView === 'library'">
        <el-alert
          v-if="skillLoadError" type="error" :closable="false" show-icon class="skill-load-error"
          title="技能列表加载失败"
        >
          <div class="skill-error-body">
            <span>{{ skillLoadError }}</span>
            <el-button size="small" text @click="loadAll">重试</el-button>
          </div>
        </el-alert>

        <el-alert
          v-if="skillSourceIssues.length" type="warning" :closable="false" show-icon class="skill-source-alert"
          :title="`${skillSourceIssues.length} 个来源需要处理`"
        >
          <div class="skill-error-body">
            <span class="cell-ellipsis" :title="skillSourceIssues[0].message">{{ skillSourceIssues[0].message }}</span>
            <el-button size="small" text @click="openSkillSettings">打开扫描与接入设置</el-button>
          </div>
        </el-alert>

        <div v-if="skillConflicts.length" class="skill-conflict-bar">
          <div class="skill-conflict-head">
            <b>同名冲突 {{ skillConflicts.length }}</b>
            <span class="cell-sub">按「内联 &gt; 导入 &gt; 外部 &gt; 内置 &gt; MCP &gt; 类」只保留一个生效版本</span>
          </div>
          <div
            v-for="conflict in skillConflicts.slice(0, 3)" :key="`${conflict.name}-${conflict.ignoredPath}`"
            class="skill-conflict-row"
          >
            <b>{{ conflict.name }}</b>
            <span>生效：{{ originLabel(conflict.keptOrigin) }} · <code>{{ conflict.keptPath }}</code></span>
            <span>被覆盖：{{ originLabel(conflict.ignoredOrigin) }} · <code>{{ conflict.ignoredPath }}</code></span>
          </div>
          <p v-if="skillConflicts.length > 3" class="field-hint">另有 {{ skillConflicts.length - 3 }} 个冲突，修改磁盘文件后重新加载即可消除。</p>
        </div>

        <el-table
          v-loading="loading" element-loading-text="正在扫描技能…" :data="pagedCatalog"
          row-key="name" size="small" class="config-table skill-table" max-height="420"
          @row-click="openSkillDetail"
        >
          <el-table-column label="技能" min-width="200">
            <template #default="{ row }">
              <div class="cell-main" :title="row.name">{{ row.name }}</div>
              <div class="cell-sub cell-ellipsis" :title="row.description || '（无描述）'">{{ row.description || '（无描述）' }}</div>
            </template>
          </el-table-column>
          <el-table-column label="来源" width="132">
            <template #default="{ row }">
              <el-tag size="small" :type="originTagType(row.origin)" effect="plain">{{ originLabel(row.origin) }}</el-tag>
            </template>
          </el-table-column>
          <el-table-column label="状态" width="176">
            <template #default="{ row }">
              <el-tag size="small" type="success" effect="plain">已加载</el-tag>
              <el-tag v-if="conflictFor(row.name)" size="small" type="warning" effect="plain">冲突</el-tag>
              <span v-if="!row.agents.length" class="skill-status-warn">无档案引用</span>
              <span v-else class="cell-sub">{{ row.agents.length }} 个档案</span>
            </template>
          </el-table-column>
          <el-table-column label="资源 / 脚本" width="104" align="center">
            <template #default="{ row }">
              <span class="cell-sub">{{ row.resources.length }} / {{ row.scripts.length }}</span>
            </template>
          </el-table-column>
          <el-table-column label="路径" min-width="180">
            <template #default="{ row }">
              <code class="cell-code cell-ellipsis" :title="row.path">{{ row.path }}</code>
            </template>
          </el-table-column>
          <el-table-column label="操作" width="96" align="right">
            <template #default="{ row }">
              <el-button text type="primary" size="small" @click.stop="openSkillDetail(row)">详情</el-button>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <el-icon :size="30"><Files /></el-icon>
              <b>{{ skillCatalog.length ? '没有匹配的技能' : '还没有扫描到技能' }}</b>
              <span v-if="skillCatalog.length">清空搜索或来源筛选后再试。</span>
              <span v-else-if="!skillScanPaths.length">还没有启用的目录来源。在下方「扫描与接入设置」中新增目录，或直接导入技能。</span>
              <span v-else>扫描目录：{{ skillScanPaths.join('、') }}。请确认每个技能目录下存在 <code>SKILL.md</code>，或直接导入 zip / Git 技能包。</span>
              <PermissionButton code="skills.create" v-if="!skillCatalog.length" type="primary" plain size="small" :icon="Plus" @click="openAddSkill()">添加技能</PermissionButton>
            </div>
          </template>
        </el-table>
        <ListPager
          v-model:page="configPage.skills" v-model:page-size="configPageSize"
          :total="configTotal('skills')" :page-sizes="[10, 20, 50]"
        />

        <div ref="skillSettingsRef" class="skill-settings">
          <el-collapse v-model="skillSettingsOpen">
            <el-collapse-item name="sources">
              <template #title>
                <div class="skill-settings-title">
                  <b>扫描与接入设置</b>
                  <span class="cell-sub">来源决定从哪里发现技能，智能体绑定决定谁能用</span>
                  <el-tag size="small" effect="plain">
                    {{ directorySources.length }} 目录 / {{ mcpSources.length }} MCP / {{ inlineSources.length }} 内联
                  </el-tag>
                  <el-tag v-if="skillSourceIssues.length" size="small" type="warning" effect="plain">
                    {{ skillSourceIssues.length }} 项待处理
                  </el-tag>
                </div>
              </template>

              <p class="skill-settings-note">
                这里只负责“发现技能”：目录来源按 <code>SKILL.md</code> 扫描，MCP 接入从服务器拉取技能，内联技能直接写在配置里。
                某个智能体能否使用某个技能，由「智能体 → 能力范围 → 技能」的 include/exclude 决定，与来源启停是两件事。
                导入的 zip / Git 技能会写入 <code>skills/imported</code>，复用目录来源，无需单独新增。
              </p>

              <section class="source-group">
                <div class="source-group-head">
                  <div>
                    <b>目录来源</b>
                    <span>递归扫描目录下的 <code>&lt;技能名&gt;/SKILL.md</code>，符合 agentskills.io 约定 · 最近扫描 {{ skillScannedLabel }}</span>
                  </div>
                  <PermissionButton code="skills.create" size="small" :icon="Plus" @click="openAddSkill('directory')">添加目录来源</PermissionButton>
                </div>
                <el-table :data="directorySources" row-key="name" size="small" class="config-table source-table" max-height="280">
                  <el-table-column label="名称" min-width="120">
                    <template #default="{ row }">
                      <div class="cell-main" :title="row.name">{{ row.name }}</div>
                      <div v-if="row.issue" class="cell-sub source-issue" :title="row.issue">{{ row.issue }}</div>
                    </template>
                  </el-table-column>
                  <el-table-column label="状态" width="96">
                    <template #default="{ row }">
                      <el-tag size="small" :type="sourceStatusType(row.status)" effect="plain">
                        {{ sourceStatusLabel(row.status) }}
                      </el-tag>
                    </template>
                  </el-table-column>
                  <el-table-column label="目录" min-width="160">
                    <template #default="{ row }">
                      <code class="cell-code cell-ellipsis" :title="row.path || ''">{{ row.path }}</code>
                    </template>
                  </el-table-column>
                  <el-table-column label="技能" width="56" align="center">
                    <template #default="{ row }">
                      <span class="cell-sub">{{ row.resolvedSkills.length }}</span>
                    </template>
                  </el-table-column>
                  <el-table-column label="启用" width="56" align="center">
                    <template #default="{ row }">
                      <el-switch
                        :model-value="row.enabled" :loading="switching.has(`skill:${row.name}`)"
                        :disabled="!canToggle" @change="(v: any) => toggleSkill(row, Boolean(v))"
                      />
                    </template>
                  </el-table-column>
                  <el-table-column label="操作" width="200" :fixed="isNarrow ? false : 'right'" align="right">
                    <template #default="{ row }">
                      <PermissionButton code="skills.browse" text type="primary" :icon="FolderOpened" @click="openBrowser(row)">浏览</PermissionButton>
                      <PermissionButton code="skills.edit" text type="primary" :icon="Edit" @click="openSkill(row)">编辑</PermissionButton>
                      <PermissionButton code="skills.delete" text type="danger" :icon="Delete" @click="remove('skills', row.name)">删除</PermissionButton>
                    </template>
                  </el-table-column>
                  <template #empty>
                    <div class="config-empty">
                      <el-icon :size="26"><FolderOpened /></el-icon>
                      <b>还没有目录来源</b>
                      <span>技能会落在 <code>skills/imported</code> 或磁盘目录中；新增目录来源后即可扫描。</span>
                      <PermissionButton code="skills.create" type="primary" plain size="small" :icon="Plus" @click="openAddSkill('directory')">添加目录来源</PermissionButton>
                    </div>
                  </template>
                </el-table>
              </section>

              <section class="source-group">
                <div class="source-group-head">
                  <div>
                    <b>MCP 接入</b>
                    <span>从 MCP 服务器发现技能：优先 <code>skills_list</code> 工具，回退 <code>skill://</code> 资源约定 · 最近扫描 {{ skillScannedLabel }}</span>
                  </div>
                  <PermissionButton code="skills.create" size="small" :icon="Plus" @click="openSkill(undefined, 'mcp')">接入 MCP 服务器</PermissionButton>
                </div>
                <el-table :data="mcpSources" row-key="name" size="small" class="config-table source-table" max-height="240">
                  <el-table-column label="服务器" min-width="140">
                    <template #default="{ row }">
                      <div class="cell-main" :title="row.name">{{ row.path || row.name }}</div>
                      <div v-if="row.issue" class="cell-sub source-issue" :title="row.issue">{{ row.issue }}</div>
                    </template>
                  </el-table-column>
                  <el-table-column label="状态" width="96">
                    <template #default="{ row }">
                      <el-tag size="small" :type="sourceStatusType(row.status)" effect="plain">
                        {{ sourceStatusLabel(row.status) }}
                      </el-tag>
                    </template>
                  </el-table-column>
                  <el-table-column label="已发现技能" min-width="180">
                    <template #default="{ row }">
                      <el-tag v-for="name in row.resolvedSkills" :key="name" size="small" effect="plain" style="margin: 0 4px 4px 0">
                        {{ name }}
                      </el-tag>
                      <span v-if="!row.resolvedSkills.length" class="cell-sub">—</span>
                    </template>
                  </el-table-column>
                  <el-table-column label="启用" width="56" align="center">
                    <template #default="{ row }">
                      <el-switch
                        :model-value="row.enabled" :loading="switching.has(`skill:${row.name}`)"
                        :disabled="!canToggle" @change="(v: any) => toggleSkill(row, Boolean(v))"
                      />
                    </template>
                  </el-table-column>
                  <el-table-column label="操作" width="150" :fixed="isNarrow ? false : 'right'" align="right">
                    <template #default="{ row }">
                      <PermissionButton code="skills.edit" text type="primary" :icon="Edit" @click="openSkill(row)">编辑</PermissionButton>
                      <PermissionButton code="skills.delete" text type="danger" :icon="Delete" @click="remove('skills', row.name)">删除</PermissionButton>
                    </template>
                  </el-table-column>
                  <template #empty>
                    <div class="config-empty">
                      <el-icon :size="26"><Connection /></el-icon>
                      <b>没有 MCP 技能接入</b>
                      <span>先在「MCP」页签配置服务器，再在这里选择服务器接入其技能。</span>
                      <PermissionButton code="skills.create" type="primary" plain size="small" :icon="Plus" @click="openSkill(undefined, 'mcp')">接入 MCP 服务器</PermissionButton>
                    </div>
                  </template>
                </el-table>
              </section>

              <section class="source-group">
                <div class="source-group-head">
                  <div>
                    <b>内联技能</b>
                    <span>正文直接写在配置里，不扫描目录；它们同样会出现在上方技能列表</span>
                  </div>
                  <PermissionButton code="skills.create" size="small" :icon="Plus" @click="openAddSkill('inline')">添加内联技能</PermissionButton>
                </div>
                <el-table :data="inlineSources" row-key="name" size="small" class="config-table source-table" max-height="220">
                  <el-table-column label="技能" min-width="180">
                    <template #default="{ row }">
                      <div class="cell-main" :title="row.name">{{ row.name }}</div>
                      <div class="cell-sub cell-ellipsis" :title="row.description || '（无描述）'">{{ row.description || '（无描述）' }}</div>
                    </template>
                  </el-table-column>
                  <el-table-column label="状态" width="96">
                    <template #default="{ row }">
                      <el-tag size="small" :type="sourceStatusType(row.status)" effect="plain">
                        {{ sourceStatusLabel(row.status) }}
                      </el-tag>
                    </template>
                  </el-table-column>
                  <el-table-column label="正文摘要" min-width="180">
                    <template #default="{ row }">
                      <span class="cell-sub cell-ellipsis" :title="row.body || ''">{{ (row.body || '').split('\n')[0] || '—' }}</span>
                    </template>
                  </el-table-column>
                  <el-table-column label="启用" width="56" align="center">
                    <template #default="{ row }">
                      <el-switch
                        :model-value="row.enabled" :loading="switching.has(`skill:${row.name}`)"
                        :disabled="!canToggle" @change="(v: any) => toggleSkill(row, Boolean(v))"
                      />
                    </template>
                  </el-table-column>
                  <el-table-column label="操作" width="150" :fixed="isNarrow ? false : 'right'" align="right">
                    <template #default="{ row }">
                      <PermissionButton code="skills.edit" text type="primary" :icon="Edit" @click="openSkill(row)">编辑</PermissionButton>
                      <PermissionButton code="skills.delete" text type="danger" :icon="Delete" @click="remove('skills', row.name)">删除</PermissionButton>
                    </template>
                  </el-table-column>
                  <template #empty>
                    <div class="config-empty">
                      <el-icon :size="26"><Document /></el-icon>
                      <b>没有内联技能</b>
                      <span>轻量能力可以直接写正文，无需维护磁盘目录。</span>
                      <PermissionButton code="skills.create" type="primary" plain size="small" :icon="Plus" @click="openAddSkill('inline')">添加内联技能</PermissionButton>
                    </div>
                  </template>
                </el-table>
              </section>

              <section v-if="skillIntegrations.length" class="source-group">
                <div class="source-group-head">
                  <div>
                    <b>配置文件接入（只读）</b>
                    <span>来自 appsettings 的 MCP / 类技能来源；启停与参数在配置文件中维护</span>
                  </div>
                </div>
                <el-table :data="skillIntegrations" size="small" class="config-table source-table" max-height="200">
                  <el-table-column label="类型" width="100">
                    <template #default="{ row }">
                      <el-tag size="small" effect="plain">{{ row.type === 'mcp' ? 'MCP' : row.type === 'class' ? '类技能' : row.type }}</el-tag>
                    </template>
                  </el-table-column>
                  <el-table-column label="目标" min-width="140">
                    <template #default="{ row }">
                      <code class="cell-code cell-ellipsis" :title="row.target || '—'">{{ row.target || '—' }}</code>
                    </template>
                  </el-table-column>
                  <el-table-column label="已发现技能" min-width="180">
                    <template #default="{ row }">
                      <el-tag v-for="name in row.skills" :key="name" size="small" effect="plain" style="margin: 0 4px 4px 0">
                        {{ name }}
                      </el-tag>
                      <span v-if="!row.skills.length" class="cell-sub">—</span>
                    </template>
                  </el-table-column>
                  <el-table-column label="状态" width="130">
                    <template #default="{ row }">
                      <el-tag size="small" :type="sourceStatusType(row.status)" effect="plain">
                        {{ sourceStatusLabel(row.status) }}
                      </el-tag>
                      <div v-if="row.issue" class="cell-sub source-issue" :title="row.issue">{{ row.issue }}</div>
                    </template>
                  </el-table-column>
                </el-table>
              </section>
            </el-collapse-item>
          </el-collapse>
        </div>
        </template>

        <template v-else>
          <div class="skill-binding-view">
            <div class="binding-agents">
              <div class="binding-agents-head">
                <b>智能体</b><span class="cell-sub">{{ skillBindings.length }} 个</span>
              </div>
              <button
                v-for="item in skillBindings" :key="item.agentId" type="button"
                class="binding-agent-item" :class="{ active: item.agentId === bindingAgentId }"
                @click="selectBindingAgent(item.agentId)"
              >
                <span class="binding-agent-name">{{ item.agentName }}</span>
                <span class="cell-sub">
                  {{ item.legacy ? '旧规则待迁移' : bindingModeText(item.mode) }} · {{ item.effectiveSkills.length }} 个技能
                </span>
              </button>
              <div v-if="!skillBindings.length" class="config-empty">
                <b>没有可绑定的智能体</b>
                <span>请先在「智能体」页签创建档案。</span>
              </div>
            </div>

            <div v-if="bindingAgent" class="binding-editor">
              <div class="binding-editor-head">
                <div>
                  <b>{{ bindingAgent.agentName }}</b>
                  <span class="cell-sub">这里只决定启用哪些技能；技能从哪发现由「扫描与接入设置」维护。</span>
                </div>
                <el-tag v-if="bindingAgent.legacy" type="warning" effect="plain">旧规则</el-tag>
                <el-tag v-if="!bindingAgent.enableSkills" type="info" effect="plain">模块已关闭</el-tag>
              </div>

              <el-alert
                v-if="bindingAgent.legacy" type="warning" :closable="false" show-icon class="skill-legacy-alert"
                title="该档案仍在使用旧 include/exclude 规则"
              >
                保存后会按当前技能库转换为显式清单；之后新增技能需要手动勾选。
              </el-alert>

              <el-radio-group v-model="bindingDraftMode" size="small">
                <el-radio-button value="inherit">跟随全局</el-radio-button>
                <el-radio-button value="all">全部可用</el-radio-button>
                <el-radio-button value="selected">仅选择</el-radio-button>
                <el-radio-button value="off">关闭</el-radio-button>
              </el-radio-group>
              <p class="field-hint">
                当前：{{ bindingModeLabel }}。技能调用工具由运行时自动注入，
                普通工具开关不会影响它；脚本执行由「技能脚本」开关控制。
              </p>

              <div v-if="bindingDraftMode === 'selected'" class="binding-skill-list">
                <el-input v-model="bindingSearch" size="small" clearable :prefix-icon="Search" placeholder="搜索技能名 / 描述 / 来源" />
                <div class="binding-skill-scroll">
                  <label v-for="skill in bindingCatalog" :key="skill.name" class="binding-skill-item">
                    <el-checkbox :model-value="bindingNameEnabled(skill.name)" @change="toggleBindingName(skill.name)" />
                    <span class="binding-skill-name">{{ skill.name }}</span>
                    <el-tag size="small" :type="originTagType(skill.origin)" effect="plain">{{ originLabel(skill.origin) }}</el-tag>
                    <em class="binding-skill-desc">{{ skill.description || '（无描述）' }}</em>
                  </label>
                  <div v-if="!bindingCatalog.length" class="transfer-empty">没有匹配的技能。</div>
                </div>
                <div class="field-hint">已选 {{ bindingDraftNames.length }} 项；列表为空表示不启用任何技能。</div>
              </div>
              <div v-else class="skills-mode-note">
                <b>{{ bindingModeLabel }}</b>
                <span v-if="bindingDraftMode === 'all'">启用技能库中全部可见技能，之后新增的技能自动可用。</span>
                <span v-else-if="bindingDraftMode === 'off'">该档案不加载任何技能，也不注入技能工具。</span>
                <span v-else>沿用默认智能体（全局基线）的技能绑定。</span>
              </div>

              <div class="binding-actions">
                <span class="cell-sub cell-ellipsis" :title="bindingAgent.effectiveSkills.join('、')">
                  当前生效：{{ bindingAgent.effectiveSkills.join('、') || '无' }}
                </span>
                <el-button type="primary" size="small" :disabled="!bindingDirty || !canEdit" :loading="bindingSaving" @click="saveBinding">
                  保存绑定
                </el-button>
              </div>
            </div>
          </div>
        </template>
      </div>

      <div class="config-footnote">
        共 {{ currentListCount }} 项配置
        <span v-if="keyword"> · 搜索“{{ keyword }}”</span>
        <span> · 保存配置会写入数据库并尝试热重载运行时</span>
      </div>
    </div>

    <el-drawer
      v-model="editorVisible" class="form-drawer" :size="isNarrow ? '100%' : '760px'" :with-header="false"
      destroy-on-close append-to-body
    >
      <div class="drawer-shell">
        <div class="drawer-head">
          <div>
            <div class="drawer-eyebrow">{{ isEditing ? '编辑配置' : '新增配置' }} · {{ activeTab.label }}</div>
            <h2>{{ editorTitle() }}</h2>
            <p>{{ editorSubtitle() }}</p>
          </div>
          <div class="drawer-head-actions">
            <el-button
              v-if="editorType === 'agents' && isEditing"
              size="small" text :icon="View"
              @click="openEffectiveById(editingId)"
            >预览生效配置</el-button>
            <el-button text circle :icon="Close" aria-label="关闭表单" @click="requestCloseEditor" />
          </div>
        </div>

        <div class="drawer-body">
          <el-form label-position="top" class="config-form" @submit.prevent>
            <template v-if="editorType === 'agents'">
              <el-alert type="info" :closable="false" show-icon title="继承与覆盖">
                <template #default>
                  <p class="alert-line">工具 / 技能 / MCP 留空 = 继承全局；选中具体项 = 只暴露这些；选 <code>none</code> = 显式关闭。</p>
                  <p class="alert-line">数值项填写后即覆盖档案默认值，可点右上角「预览生效配置」核对合并结果。</p>
                </template>
              </el-alert>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">01</span>
                  <div><h3>基本信息</h3><p>标识、展示名与用途说明。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="档案 ID" :error="shownError('id')" data-field="id">
                    <el-input v-model="agentForm.id" :disabled="isEditing" placeholder="例如 researcher" @input="touch('id')" />
                    <p class="field-hint">仅创建时填写；用于 API、URL 与档案引用。</p>
                  </el-form-item>
                  <el-form-item label="显示名称" :error="shownError('name')" data-field="name">
                    <el-input v-model="agentForm.name" placeholder="例如 只读研究员" @input="touch('name')" />
                  </el-form-item>
                  <el-form-item label="描述" class="full">
                    <el-input v-model="agentForm.description" type="textarea" :rows="2" :maxlength="512" show-word-limit placeholder="一句话说明档案用途" />
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>模型与模式</h3><p>模型档案决定厂商、endpoint 与视觉能力；模式决定能否执行工具。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="模型档案" :error="shownError('model')" data-field="model" class="full">
                    <el-select v-model="agentForm.model" filterable style="width: 100%" @change="touch('model')">
                      <el-option label="default · 跟随根模型" value="default" />
                      <el-option-group v-if="models.length" label="模型档案">
                        <el-option v-for="model in models" :key="model.name" :label="model.name" :value="model.name">
                          <div class="model-option">
                            <div class="model-option-main">
                              <span class="model-option-name">{{ model.name }}</span>
                              <el-tag v-if="model.isDefault" size="small" type="info" effect="plain">默认</el-tag>
                              <el-tag v-if="model.supportsVision === true" size="small" type="success" effect="plain">视觉</el-tag>
                              <el-tag v-else-if="model.supportsVision === false" size="small" effect="plain">无视觉</el-tag>
                              <el-tag v-if="!model.enabled" size="small" type="warning" effect="plain">已禁用</el-tag>
                            </div>
                            <div class="model-option-sub">
                              {{ model.provider }} · {{ model.model }} · {{ model.hasCredentials ? '密钥就绪' : '缺少密钥' }}
                            </div>
                          </div>
                        </el-option>
                      </el-option-group>
                      <el-option-group v-if="orphanModelOptions.length" label="仅运行期模型">
                        <el-option v-for="name in orphanModelOptions" :key="name" :label="name" :value="name" />
                      </el-option-group>
                    </el-select>
                  </el-form-item>
                  <div v-if="selectedModel" class="model-capability full">
                    <div class="cap-item"><span>厂商</span><b>{{ selectedModel.provider }}</b></div>
                    <div class="cap-item"><span>模型</span><b>{{ selectedModel.model }}</b></div>
                    <div class="cap-item"><span>视觉输入</span><b :class="visionClass(selectedModel)">{{ visionLabel(selectedModel) }}</b></div>
                    <div class="cap-item"><span>工具调用</span><b>{{ agentForm.mode === 'execute' ? '可用（受白名单约束）' : 'plan 模式只读' }}</b></div>
                    <div class="cap-item"><span>思考过程</span><b class="muted">跟随全局展示开关</b></div>
                    <div class="cap-item"><span>Endpoint</span><b>{{ selectedModel.baseUrl || '厂商默认' }}</b></div>
                  </div>
                  <p v-else class="field-hint full">default 使用根模型（appsettings 或模型页的默认档案）。</p>
                  <el-form-item label="运行模式" :error="shownError('mode')" data-field="mode" class="full">
                    <el-radio-group v-model="agentForm.mode" @change="touch('mode')">
                      <el-radio-button value="execute">execute · 可执行工具</el-radio-button>
                      <el-radio-button value="plan">plan · 只读计划</el-radio-button>
                    </el-radio-group>
                    <p class="field-hint">plan 模式只读：即使白名单包含写工具，运行时也不会执行。</p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">03</span>
                  <div><h3>系统指令</h3><p>该档案的系统提示词；留空继承默认智能体。</p></div>
                </div>
                <el-form-item :error="shownError('instructions')" data-field="instructions">
                  <template #label>
                    <div class="instruction-toolbar">
                      <span>指令正文</span>
                      <el-dropdown trigger="click" @command="insertInstructionTemplate">
                        <el-button size="small" text :icon="MagicStick">插入模板</el-button>
                        <template #dropdown>
                          <el-dropdown-menu>
                            <el-dropdown-item v-for="item in instructionTemplates" :key="item.name" :command="item.name">
                              {{ item.name }}
                            </el-dropdown-item>
                          </el-dropdown-menu>
                        </template>
                      </el-dropdown>
                    </div>
                  </template>
                  <el-input
                    ref="instructionsRef" v-model="agentForm.instructions" type="textarea" :rows="7"
                    maxlength="8000" show-word-limit class="instruction-input"
                    placeholder="例如：你是只读研究员，先给结论，再列证据与不确定点。"
                    @input="touch('instructions')"
                  />
                  <p class="field-hint">支持 Markdown；模板插入到光标处。留空表示沿用默认智能体的指令。</p>
                </el-form-item>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">04</span>
                  <div><h3>能力范围</h3><p>按对象分组选择；留空继承全局，选 none 显式关闭。</p></div>
                </div>
                <el-tabs v-model="capabilityTab" class="capability-tabs">
                  <el-tab-pane name="tools" :label="`工具 · ${scopeLabel(toolIncludeValues)}`">
                    <el-form-item label="工具白名单 include" :error="shownError('toolsInclude')" data-field="toolsInclude">
                      <el-select
                        v-model="toolIncludeValues" multiple filterable allow-create default-first-option
                        collapse-tags collapse-tags-tooltip :max-collapse-tags="6"
                        placeholder="留空 = 继承全局工具" style="width: 100%"
                      >
                        <el-option label="none · 显式关闭（不加载任何工具）" value="none" />
                        <el-option-group v-for="group in toolChoiceGroups" :key="group.label" :label="`${group.label}（${group.items.length}）`">
                          <el-option v-for="item in group.items" :key="item.value" :label="item.value" :value="item.value">
                            <div class="choice-option"><span>{{ item.value }}</span><em>{{ item.hint }}</em></div>
                          </el-option>
                        </el-option-group>
                      </el-select>
                      <div class="scope-actions">
                        <el-button size="small" @click="agentForm.toolsInclude = ''">留空继承全局</el-button>
                        <el-button size="small" @click="agentForm.toolsInclude = 'none'">显式关闭工具</el-button>
                        <span class="field-hint">支持直接输入 <code>workspace-*</code> 这类通配。</span>
                      </div>
                    </el-form-item>
                  </el-tab-pane>

                  <el-tab-pane name="skills" :label="`技能 · ${skillsModeLabel}`">
                    <div class="skills-binding" data-field="skillsNames" :class="{ 'has-error': shownError('skillsInclude') }">
                      <div class="skills-mode">
                        <el-radio-group v-model="skillsMode" size="small">
                          <el-radio-button value="inherit">跟随全局</el-radio-button>
                          <el-radio-button value="all">全部可用</el-radio-button>
                          <el-radio-button value="selected">仅选择</el-radio-button>
                          <el-radio-button value="off">关闭</el-radio-button>
                        </el-radio-group>
                        <span class="field-hint">
                          绑定只表达“启用哪些技能”；技能从哪发现由「技能 → 扫描与接入设置」决定。
                        </span>
                      </div>
                      <p v-if="shownError('skillsInclude')" class="skills-error">{{ shownError('skillsInclude') }}</p>

                      <el-alert
                        v-if="skillLegacyBinding" type="warning" :closable="false" show-icon class="skill-legacy-alert"
                        title="该档案仍在使用旧 include/exclude 规则"
                      >
                        已按当前技能库展开为显式清单；保存后规则固定为“勾选的技能”，新增技能需要手动勾选。
                      </el-alert>

                      <div v-if="skillsMode === 'inherit'" class="skills-mode-note">
                        <b>跟随全局</b>
                        <span>沿用默认智能体（全局基线）的技能绑定；当前技能库共 {{ skillCatalog.length }} 个。</span>
                        <el-button size="small" text @click="skillsMode = 'all'">改为全部可用</el-button>
                      </div>
                      <div v-else-if="skillsMode === 'all'" class="skills-mode-note">
                        <b>全部可用</b>
                        <span>启用当前技能库全部可见技能（{{ skillVisibilityPreview.visible }} 个）；之后新增的技能自动可用。</span>
                      </div>
                      <div v-else-if="skillsMode === 'off'" class="skills-mode-note warn">
                        <b>已关闭</b>
                        <span>该档案不加载任何技能，也不会注入技能工具；草稿会保留，切回“仅选择”即可恢复。</span>
                        <el-button size="small" text :disabled="!skillDraftCache.length" @click="skillsMode = 'selected'">恢复草稿</el-button>
                      </div>

                      <div v-else class="skill-transfer">
                        <div class="transfer-col">
                          <div class="transfer-head">
                            <div><b>全局技能库</b><span class="cell-sub">共 {{ skillCatalog.length }} 个</span></div>
                            <span class="cell-sub">双击添加</span>
                          </div>
                          <div class="transfer-tools">
                            <el-input
                              v-model="skillSearch" size="small" clearable :prefix-icon="Search"
                              placeholder="搜索技能名 / 描述 / 路径"
                            />
                            <el-select
                              v-model="skillOriginFilter" multiple collapse-tags collapse-tags-tooltip
                              size="small" placeholder="全部来源" style="width: 118px"
                            >
                              <el-option
                                v-for="option in skillOriginOptions" :key="option.value"
                                :label="`${option.label} (${option.count})`" :value="option.value"
                              />
                            </el-select>
                          </div>
                          <div class="transfer-list">
                            <div v-for="group in skillLibraryGroups" :key="group.key" class="transfer-group">
                              <div class="transfer-group-title">{{ group.label }} · {{ group.items.length }}</div>
                              <div
                                v-for="skill in group.items" :key="skill.name" class="transfer-item"
                                :class="{ bound: skillBindingState(skill.name) }"
                                @dblclick="skillBindingState(skill.name) || addSkill(skill.name)"
                              >
                                <div class="transfer-item-main">
                                  <b>{{ skill.name }}</b>
                                  <el-tag size="small" :type="originTagType(skill.origin)" effect="plain">{{ originLabel(skill.origin) }}</el-tag>
                                  <el-tag v-if="conflictFor(skill.name)" size="small" type="warning" effect="plain">冲突</el-tag>
                                  <el-tag v-if="conflictFor(skill.name)" size="small" effect="plain">已加载</el-tag>
                                </div>
                                <div class="transfer-item-desc">{{ skill.description || '（无描述）' }}</div>
                                <div class="transfer-item-foot">
                                  <code>{{ skill.path }}</code>
                                  <span v-if="skillBindingState(skill.name) === 'bound'" class="cell-sub">已绑定</span>
                                  <span v-else-if="skillBindingState(skill.name) === 'pattern'" class="cell-sub">由通配覆盖</span>
                                  <el-button v-else size="small" text @click.stop="addSkill(skill.name)">添加</el-button>
                                </div>
                              </div>
                            </div>
                            <div v-if="!skillLibraryGroups.length" class="transfer-empty">
                              没有匹配的技能，试试清空搜索或来源筛选。
                            </div>
                          </div>
                          <div class="transfer-foot">
                            <el-button size="small" text :disabled="!addableFilteredCount" @click="addAllFiltered">
                              添加当前结果（{{ addableFilteredCount }}）
                            </el-button>
                          </div>
                        </div>

                        <div class="transfer-col">
                          <div class="transfer-head">
                            <div><b>已启用技能</b><span class="cell-sub">{{ boundSkills.length }} 项</span></div>
                            <el-button size="small" text :disabled="!boundSkills.length" @click="clearBoundSkills">全部清空</el-button>
                          </div>
                          <p class="transfer-note">
                            勾选后按名称启用（集合语义，顺序不影响生效）；不再支持通配，新增技能需要手动勾选。
                          </p>
                          <div class="transfer-list">
                            <div v-for="item in boundSkills" :key="item.value" class="transfer-item bound-item">
                              <div class="transfer-item-main">
                                <b>{{ item.value }}</b>
                                <el-tag v-if="item.origin !== 'unknown'" size="small" :type="originTagType(item.origin)" effect="plain">{{ originLabel(item.origin) }}</el-tag>
                                <el-tag v-else size="small" type="danger" effect="plain">不在技能库</el-tag>
                                <el-tag v-if="conflictFor(item.value)" size="small" type="warning" effect="plain">冲突</el-tag>
                              </div>
                              <div class="transfer-item-desc">{{ item.description || '（无描述）' }}</div>
                              <div class="transfer-item-foot">
                                <code>{{ item.path }}</code>
                                <el-button size="small" text @click="removeSkill(item.value)">移除</el-button>
                              </div>
                            </div>
                            <div v-if="!boundSkills.length" class="transfer-empty">
                              当前没有勾选任何技能；如需启用请从左侧添加，或改选「全部可用」。
                            </div>
                          </div>
                          <div class="transfer-foot">
                            <span class="field-hint">清空列表 = “仅选择”但不启用任何技能。</span>
                            <el-button size="small" text :disabled="!skillDirty" @click="undoSkills">撤销未保存变更</el-button>
                          </div>
                        </div>
                      </div>

                      <div v-if="skillDirty" class="skills-dirty">
                        <span>技能绑定有未保存修改（保存后才会写入档案并热重载）</span>
                        <el-button size="small" text @click="undoSkills">撤销变更</el-button>
                      </div>

                      <p class="field-hint">
                        技能调用工具（list_skills / load_skill / read_skill_resource / run_skill_script）由运行时自动注入，
                        不在工具页单独开关；脚本能否执行由下方「技能脚本」与全局 skills.enableScripts 控制。
                      </p>
                    </div>
                  </el-tab-pane>

                  <el-tab-pane name="mcp" :label="`MCP · ${scopeLabel(mcpServerValues)}`">
                    <el-form-item label="可用 MCP 服务器" :error="shownError('mcpServers')" data-field="mcpServers">
                      <el-select
                        v-model="mcpServerValues" multiple filterable
                        collapse-tags collapse-tags-tooltip :max-collapse-tags="6"
                        placeholder="留空 = 继承全局启用的服务器" style="width: 100%"
                      >
                        <el-option label="none · 不使用任何 MCP" value="none" />
                        <el-option-group v-for="group in mcpChoiceGroups" :key="group.label" :label="group.label">
                          <el-option v-for="item in group.items" :key="item.value" :label="item.value" :value="item.value">
                            <div class="choice-option"><span>{{ item.value }}</span><em>{{ item.hint }}</em></div>
                          </el-option>
                        </el-option-group>
                      </el-select>
                      <div class="scope-actions">
                        <el-button size="small" @click="agentForm.mcpServers = []">留空继承全局</el-button>
                        <el-button size="small" @click="agentForm.mcpServers = ['none']">显式关闭 MCP</el-button>
                        <span class="field-hint">只列出已注册服务器；连接与审批在「MCP」页维护。</span>
                      </div>
                    </el-form-item>
                  </el-tab-pane>
                </el-tabs>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">05</span>
                  <div><h3>运行参数</h3><p>控制单轮迭代、工具调用与上下文预算；提示行给出允许范围。</p></div>
                </div>
                <div class="form-grid form-grid-3">
                  <el-form-item label="最大迭代" :error="shownError('maxIterations')" data-field="maxIterations">
                    <el-input-number v-model="agentForm.maxIterations" :min="1" :max="100" style="width: 100%" @change="touch('maxIterations')" />
                    <p class="field-hint">1 - 100 · 默认 12</p>
                  </el-form-item>
                  <el-form-item label="最大工具调用" :error="shownError('maxToolCalls')" data-field="maxToolCalls">
                    <el-input-number v-model="agentForm.maxToolCalls" :min="1" :max="1000" style="width: 100%" @change="touch('maxToolCalls')" />
                    <p class="field-hint">1 - 1000 · 默认 40</p>
                  </el-form-item>
                  <el-form-item label="工具超时（秒）" :error="shownError('toolTimeoutSeconds')" data-field="toolTimeoutSeconds">
                    <el-input-number v-model="agentForm.toolTimeoutSeconds" :min="1" :max="3600" style="width: 100%" @change="touch('toolTimeoutSeconds')" />
                    <p class="field-hint">1 - 3600 · 默认 120</p>
                  </el-form-item>
                  <el-form-item label="工具结果上限（字符）" :error="shownError('maxToolResultChars')" data-field="maxToolResultChars">
                    <el-input-number v-model="agentForm.maxToolResultChars" :min="1000" :max="10000000" :step="1000" style="width: 100%" @change="touch('maxToolResultChars')" />
                    <p class="field-hint">1000 - 10000000 · 默认 32000</p>
                  </el-form-item>
                  <el-form-item label="压缩预算（Token）" :error="shownError('compactionTokenBudget')" data-field="compactionTokenBudget">
                    <el-input-number v-model="agentForm.compactionTokenBudget" :min="1000" :max="2000000" :step="1000" style="width: 100%" @change="touch('compactionTokenBudget')" />
                    <p class="field-hint">1000 - 2000000 · 默认 48000</p>
                  </el-form-item>
                  <el-form-item label="最大输出 Token" :error="shownError('maxOutputTokens')" data-field="maxOutputTokens">
                    <el-input-number v-model="agentForm.maxOutputTokens" :min="1" :max="2000000" style="width: 100%" placeholder="不限制" @change="touch('maxOutputTokens')" />
                    <p class="field-hint">1 - 2000000 · 留空由模型默认决定</p>
                  </el-form-item>
                  <el-form-item label="温度" class="full" :error="shownError('temperature')" data-field="temperature">
                    <div class="temperature-row">
                      <el-slider v-model="temperatureValue" :min="0" :max="2" :step="0.1" show-input :show-input-controls="false" />
                      <el-button v-if="!temperatureIsDefault" size="small" text @click="agentForm.temperature = null">恢复默认</el-button>
                      <span v-else class="field-hint">当前使用模型默认温度</span>
                    </div>
                    <p class="field-hint">0 - 2 · 越高越发散；0 表示尽量确定。</p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">06</span>
                  <div><h3>模块开关</h3><p>关闭后对应提供器不会向该档案注入内容。</p></div>
                </div>
                <div class="switch-group">
                  <div class="switch-group-title">对话能力</div>
                  <div class="switch-grid">
                    <el-checkbox v-model="agentForm.enableAgentMode">计划/执行模式</el-checkbox>
                    <el-checkbox v-model="agentForm.enableTodo">待办</el-checkbox>
                    <el-checkbox v-model="agentForm.enableSkills">技能</el-checkbox>
                  </div>
                </div>
                <div class="switch-group">
                  <div class="switch-group-title">上下文管理</div>
                  <div class="switch-grid">
                    <el-checkbox v-model="agentForm.enableMemory">记忆</el-checkbox>
                    <el-checkbox v-model="agentForm.enableCompaction">历史压缩</el-checkbox>
                  </div>
                </div>
                <div class="form-grid">
                  <el-form-item label="启用状态" :error="shownError('enabled')" data-field="enabled">
                    <el-switch v-model="agentForm.enabled" :disabled="agentForm.isDefault" />
                    <p class="field-hint">
                      {{ agentForm.isDefault ? '默认智能体必须保持启用；如需停用请先切换默认档案。' : '禁用后该档案不会出现在选择器中。' }}
                    </p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">07</span>
                  <div><h3>高级选项</h3><p>排除规则、额外目录与脚本开关；日常配置通常不需要改。</p></div>
                </div>
                <el-collapse v-model="advancedOpen" class="advanced-collapse">
                  <el-collapse-item name="advanced" title="展开排除规则与额外来源">
                    <div class="form-grid">
                      <el-form-item label="工具黑名单 exclude">
                        <el-select
                          v-model="toolExcludeValues" multiple filterable allow-create default-first-option
                          collapse-tags collapse-tags-tooltip :max-collapse-tags="4"
                          placeholder="与全局黑名单合并" style="width: 100%"
                        >
                          <el-option-group v-for="group in toolChoiceGroups" :key="group.label" :label="group.label">
                            <el-option v-for="item in group.items" :key="item.value" :label="item.value" :value="item.value" />
                          </el-option-group>
                        </el-select>
                      </el-form-item>
                      <el-form-item label="排除类别">
                        <el-select
                          v-model="categoryExcludeValues" multiple filterable allow-create default-first-option
                          collapse-tags placeholder="选择工具类别" style="width: 100%"
                        >
                          <el-option v-for="category in toolCategoryChoices" :key="category" :label="category" :value="category" />
                        </el-select>
                      </el-form-item>
                      <el-form-item label="技能调用工具">
                        <p class="field-hint" style="margin: 0">
                          list_skills / load_skill / read_skill_resource / run_skill_script 是系统工具：
                          在技能绑定后由运行时自动注入，不进入工具清单，也不能被工具白名单/黑名单关闭。
                        </p>
                      </el-form-item>
                      <el-form-item label="额外技能目录">
                        <el-select
                          v-model="additionalPathValues" multiple filterable allow-create default-first-option
                          collapse-tags placeholder="输入相对路径后回车，例如 skills/extra" style="width: 100%"
                        >
                          <el-option v-for="skill in skills" :key="skill.path || skill.name" :label="skill.path || skill.name" :value="skill.path || skill.name" />
                        </el-select>
                        <p class="field-hint">相对工作区根目录；目录下需要有 SKILL.md。</p>
                      </el-form-item>
                      <el-form-item label="MCP 技能源">
                        <el-select
                          v-model="mcpSourceValues" multiple filterable allow-create default-first-option
                          collapse-tags placeholder="留空继承全局，none 关闭" style="width: 100%"
                        >
                          <el-option label="none · 不加载 MCP 技能" value="none" />
                          <el-option v-for="server in mcps" :key="server.name" :label="server.name" :value="server.name" />
                        </el-select>
                        <p class="field-hint">限制该档案可用的 MCP 技能服务器，需与 skills.sources 中 type=mcp 的来源配合。</p>
                      </el-form-item>
                      <el-form-item label="技能脚本">
                        <el-select v-model="skillScriptsValue" style="width: 100%">
                          <el-option label="继承全局" value="inherit" />
                          <el-option label="允许执行脚本" value="true" />
                          <el-option label="禁用脚本" value="false" />
                        </el-select>
                        <p class="field-hint">仅对技能附带的 scripts/ 生效。</p>
                      </el-form-item>
                    </div>
                  </el-collapse-item>
                </el-collapse>
              </section>
            </template>

            <template v-else-if="editorType === 'models'">
              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">01</span>
                  <div><h3>模型档案</h3><p>名称用于智能体引用；厂商来自 Provider 注册表。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="档案名称" :error="errors.name">
                    <el-input v-model="modelForm.name" :disabled="isEditing" placeholder="例如 deepseek-chat" @input="clearError('name')" />
                    <p class="field-hint">仅创建时填写；同一实例内不同智能体可引用不同档案。</p>
                  </el-form-item>
                  <el-form-item label="模型厂商" :error="errors.provider">
                    <el-select v-model="modelForm.provider" style="width: 100%" @change="applyProviderDefault">
                      <el-option
                        v-if="modelForm.provider && !providers.some(item => item.name === modelForm.provider)"
                        :label="`${modelForm.provider} · 兼容别名（当前档案）`" :value="modelForm.provider"
                      />
                      <el-option
                        v-for="provider in providers" :key="provider.name"
                        :label="`${provider.name} · ${provider.description}`" :value="provider.name"
                      />
                    </el-select>
                    <p class="field-hint">可通过插件注册自定义 Provider。</p>
                  </el-form-item>
                  <el-form-item label="模型名" :error="errors.model">
                    <el-input v-model="modelForm.model" placeholder="deepseek-chat / gpt-4o-mini / llama3.2" @input="clearError('model')" />
                  </el-form-item>
                  <el-form-item label="说明">
                    <el-input v-model="modelForm.description" placeholder="用途、限速或部署环境" />
                  </el-form-item>
                  <el-form-item label="图片输入能力">
                    <el-select v-model="modelVisionValue" style="width: 100%">
                      <el-option label="按厂商默认（mock 支持，其它不支持）" value="auto" />
                      <el-option label="支持图片输入" value="true" />
                      <el-option label="不支持图片输入" value="false" />
                    </el-select>
                    <p class="field-hint">智能体选择该档案时会展示对应徽标；也会影响 /api/chat 的多模态校验。</p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>连接与鉴权</h3><p>endpoint、超时与密钥；密钥加密保存且只回显掩码。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="Base URL / Endpoint" class="full" :error="errors.baseUrl">
                    <el-input v-model="modelForm.baseUrl" placeholder="https://api.deepseek.com/v1" @input="clearError('baseUrl')" />
                    <p class="field-hint">Mock / Ollama 可留空或使用本地地址；Azure 需填写资源 endpoint。</p>
                  </el-form-item>
                  <el-form-item label="API Version">
                    <el-input v-model="modelForm.apiVersion" placeholder="2024-10-21（Azure 使用）" />
                  </el-form-item>
                  <el-form-item label="密钥环境变量" :error="errors.apiKeyEnv">
                    <el-input v-model="modelForm.apiKeyEnv" placeholder="OPENAI_API_KEY" @input="clearError('apiKeyEnv')" />
                    <p class="field-hint">运行时读取该环境变量；留空使用 provider 内置回退链。</p>
                  </el-form-item>
                  <el-form-item label="API Key" :error="errors.apiKey" class="full">
                    <el-input
                      v-model="modelForm.apiKey" type="password" show-password
                      :placeholder="modelForm.hasApiKey
                        ? `已保存 ${modelForm.apiKeyMasked || '******'}，留空保持不变`
                        : (modelKeyRequired ? 'sk-...（该厂商必填）' : '本地模型可留空')"
                      @input="clearError('apiKey')"
                    />
                    <p class="field-hint">
                      直接填写的密钥以 AES-GCM 加密落库，列表与接口只返回掩码；编辑时留空表示保留原密钥。
                    </p>
                    <el-checkbox
                      v-if="modelForm.hasApiKey" v-model="modelForm.clearApiKey"
                      @change="clearError('apiKey')"
                    >
                      清除已保存的密钥
                    </el-checkbox>
                  </el-form-item>
                  <el-form-item label="超时（秒）" :error="errors.timeoutSeconds">
                    <el-input-number v-model="modelForm.timeoutSeconds" :min="5" :max="3600" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="重试次数" :error="errors.maxRetries">
                    <el-input-number v-model="modelForm.maxRetries" :min="0" :max="10" style="width: 100%" />
                  </el-form-item>
                </div>
                <div style="display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin: 0 0 12px">
                  <el-button :icon="Connection" :loading="testingModel" @click="testModelConnection">测试连接</el-button>
                  <span class="field-hint">使用当前表单值发起一次最小对话，不会写入数据库。</span>
                </div>
                <el-alert
                  v-if="modelTestResult"
                  :type="modelTestResult.ok ? 'success' : 'error'"
                  :closable="false" show-icon
                  :title="modelTestResult.ok ? (modelTestResult.message || '连接成功') : (modelTestResult.error || '连接失败')"
                  :description="modelTestResult.ok
                    ? `${modelTestResult.provider} / ${modelTestResult.model} · 延迟 ${modelTestResult.latencyMs}ms · 密钥来源 ${modelTestResult.keySource || '无'}`
                    : '请根据提示检查密钥、endpoint、网络或代理设置。'"
                  style="margin-bottom: 12px"
                />
                <el-form-item label="附加请求头（JSON）" :error="errors.extraHeaders">
                  <el-input v-model="modelForm.extraHeadersText" type="textarea" :rows="4" class="code-input" />
                  <p class="field-hint">例如自定义网关需要的 X-Org；不要在这里写密钥。</p>
                </el-form-item>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">03</span>
                  <div><h3>状态</h3><p>默认档案用于未显式引用模型的智能体。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="启用状态" :error="errors.enabled">
                    <el-switch v-model="modelForm.enabled" :disabled="modelForm.isDefault" />
                  </el-form-item>
                  <el-form-item label="设为默认">
                    <el-switch v-model="modelForm.isDefault" :disabled="modelForm.isDefault" />
                    <p class="field-hint">默认档案不能禁用；切换默认请使用列表中的「默认」按钮。</p>
                  </el-form-item>
                </div>
              </section>
            </template>

            <template v-else-if="editorType === 'tools'">
              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">01</span>
                  <div><h3>基本信息</h3><p>模块与工具覆盖的识别信息。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="名称" :error="errors.name">
                    <el-input v-model="toolForm.name" :disabled="isEditing" placeholder="file / shell / write_*" @input="clearError('name')" />
                    <p class="field-hint">内置模块名固定；工具覆盖支持 * 通配。</p>
                  </el-form-item>
                  <el-form-item label="类型">
                    <el-select v-model="toolForm.kind" style="width: 100%" :disabled="isEditing">
                      <el-option label="内置模块 · 全局行为" value="module" />
                      <el-option label="工具覆盖 · 启用/禁用" value="tool" />
                    </el-select>
                  </el-form-item>
                  <el-form-item v-if="toolForm.kind === 'module'" label="内置模块">
                    <el-select v-model="toolForm.name" style="width: 100%" :disabled="isEditing">
                      <el-option v-for="name in modules" :key="name" :label="name" :value="name" />
                    </el-select>
                  </el-form-item>
                  <el-form-item label="类别">
                    <el-input v-model="toolForm.category" placeholder="file / shell / http / custom" />
                  </el-form-item>
                  <el-form-item label="启用状态">
                    <el-switch v-model="toolForm.enabled" />
                  </el-form-item>
                  <el-form-item label="说明" class="full">
                    <el-input v-model="toolForm.description" type="textarea" :rows="2" placeholder="说明这个配置的用途" />
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>模块参数</h3><p>必须是 JSON 对象；不同内置模块支持不同字段。</p></div>
                </div>
                <el-form-item label="参数（JSON）" :error="errors.settings">
                  <el-input v-model="toolForm.settingsText" type="textarea" :rows="11" class="code-input" />
                  <p class="field-hint">
                    file: enableWrite / enableDelete / maxReadBytes / maxSearchResults；
                    shell: timeoutSeconds / maxOutputChars；
                    http: maxChars / timeoutSeconds；time: defaultTimezone。
                  </p>
                </el-form-item>
              </section>
            </template>

            <template v-else-if="editorType === 'mcp'">
              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">01</span>
                  <div><h3>基本信息</h3><p>服务器标识、传输方式与安全策略。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="名称" :error="errors.name">
                    <el-input v-model="mcpForm.name" :disabled="isEditing" placeholder="例如 demo" @input="clearError('name')" />
                  </el-form-item>
                  <el-form-item label="传输方式" :error="errors.transport">
                    <el-select v-model="mcpForm.transport" style="width: 100%">
                      <el-option label="stdio · 本地进程" value="stdio" />
                      <el-option label="http · Streamable HTTP" value="http" />
                    </el-select>
                  </el-form-item>
                  <el-form-item label="超时（秒）" :error="errors.timeoutSeconds">
                    <el-input-number v-model="mcpForm.timeoutSeconds" :min="1" :max="3600" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="状态">
                    <div class="inline-switches">
                      <el-switch v-model="mcpForm.enabled" active-text="启用" />
                      <el-switch v-model="mcpForm.requireApproval" active-text="需审批" />
                      <el-switch v-model="mcpForm.required" active-text="启动必需" />
                    </div>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>连接配置</h3><p>{{ mcpForm.transport === 'http' ? 'HTTP 端点与请求头。' : '本地命令、参数与环境变量。' }}</p></div>
                </div>
                <div v-if="mcpForm.transport === 'stdio'" class="form-grid">
                  <el-form-item label="命令" :error="errors.command">
                    <el-input v-model="mcpForm.command" placeholder="dotnet" @input="clearError('command')" />
                  </el-form-item>
                  <el-form-item label="参数（每行一个）" class="full">
                    <el-input v-model="mcpForm.argsText" type="textarea" :rows="4" class="code-input" placeholder="run&#10;--project&#10;mcp-servers/demo" />
                  </el-form-item>
                  <el-form-item label="环境变量（JSON）" class="full" :error="errors.env">
                    <el-input v-model="mcpForm.envText" type="textarea" :rows="4" class="code-input" />
                  </el-form-item>
                </div>
                <div v-else class="form-grid">
                  <el-form-item label="URL" class="full" :error="errors.url">
                    <el-input v-model="mcpForm.url" placeholder="http://localhost:5100/mcp" @input="clearError('url')" />
                  </el-form-item>
                  <el-form-item label="请求头（JSON）" class="full" :error="errors.headers">
                    <el-input v-model="mcpForm.headersText" type="textarea" :rows="4" class="code-input" />
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">03</span>
                  <div><h3>工具范围</h3><p>控制 MCP 工具暴露，以及资源/提示词是否工具化。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="工具白名单">
                    <el-input v-model="mcpForm.toolAllowText" placeholder="search, read_*" />
                  </el-form-item>
                  <el-form-item label="工具黑名单">
                    <el-input v-model="mcpForm.toolDenyText" placeholder="delete_*" />
                  </el-form-item>
                  <div class="switch-grid full">
                    <el-checkbox v-model="mcpForm.exposeResourcesAsTools">资源暴露为工具</el-checkbox>
                    <el-checkbox v-model="mcpForm.exposePromptsAsTools">提示词暴露为工具</el-checkbox>
                  </div>
                </div>
              </section>
            </template>

            <template v-else>
              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">01</span>
                  <div><h3>基本信息</h3><p>来源类型决定“从哪里发现技能”，与智能体绑定无关。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="类型" :error="errors.kind">
                    <el-select
                      v-model="skillForm.kind" style="width: 100%" :disabled="isEditing"
                      @change="clearError('kind'); clearError('path'); clearError('body')"
                    >
                      <el-option label="目录来源 · 扫描 SKILL.md" value="directory" />
                      <el-option label="MCP 接入 · 从服务器发现技能" value="mcp" />
                      <el-option label="内联技能 · 直接写正文" value="inline" />
                    </el-select>
                    <p v-if="isEditing" class="field-hint">类型创建后不可修改；需要更换请新建后删除旧来源。</p>
                  </el-form-item>
                  <el-form-item label="名称" :error="errors.name">
                    <el-input
                      v-model="skillForm.name" :disabled="isEditing || skillForm.kind === 'mcp'"
                      :placeholder="skillForm.kind === 'mcp' ? '选择服务器后自动填入' : '例如 workspace-inspector'"
                      @input="skillNameAuto = false; clearError('name')"
                    />
                    <p v-if="skillForm.kind === 'mcp'" class="field-hint">MCP 接入沿用服务器名称，避免与技能名混淆。</p>
                  </el-form-item>
                  <el-form-item label="描述" class="full">
                    <el-input v-model="skillForm.description" placeholder="一句话说明该来源/技能的用途" />
                  </el-form-item>
                  <el-form-item label="启用状态">
                    <el-switch v-model="skillForm.enabled" />
                    <p class="field-hint">停用后不参与扫描与加载；已绑定的智能体不会报错，只是看不到该来源的技能。</p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div>
                    <h3>{{ skillForm.kind === 'directory' ? '扫描目录' : skillForm.kind === 'mcp' ? 'MCP 服务器' : '技能正文' }}</h3>
                    <p>{{ skillForm.kind === 'directory'
                      ? '按 agentskills.io 约定扫描目录下的 <技能名>/SKILL.md。'
                      : skillForm.kind === 'mcp'
                        ? '从已配置的 MCP 服务器发现技能，需提供 skills_list 或 skill:// 资源。'
                        : '直接写入 Markdown，无需文件系统。' }}</p>
                  </div>
                </div>

                <el-form-item v-if="skillForm.kind === 'directory'" label="技能目录" :error="errors.path" class="full">
                  <el-select
                    v-model="skillForm.path" filterable allow-create default-first-option
                    style="width: 100%" placeholder="选择已有目录，或输入 skills/imported 这类相对路径"
                    @change="onDirectoryPathChange"
                  >
                    <el-option v-for="path in directoryPathOptions" :key="path" :label="path" :value="path" />
                  </el-select>
                  <p class="field-hint">相对路径以仓库根为基准；保存时服务端会校验目录是否存在。</p>
                </el-form-item>

                <el-form-item v-else-if="skillForm.kind === 'mcp'" label="MCP 服务器" :error="errors.path" class="full">
                  <el-select
                    v-model="skillForm.path" filterable style="width: 100%"
                    placeholder="选择「MCP」页签中已配置的服务器" @change="onMcpSourceChange"
                  >
                    <el-option v-for="server in mcps" :key="server.name" :label="server.name" :value="server.name">
                      <div class="choice-option">
                        <span>{{ server.name }}</span>
                        <em>
                          {{ server.transport === 'http' ? (server.url || 'HTTP') : (server.command || 'stdio') }}
                          {{ server.enabled ? '' : ' · 已停用' }}
                        </em>
                      </div>
                    </el-option>
                  </el-select>
                  <p class="field-hint">
                    只列出「MCP」页签中的服务器；没有合适的服务器时先到该页签新增。
                    选中的服务器需在智能体的 MCP 范围内，其技能才会进入该档案。
                  </p>
                </el-form-item>

                <el-form-item v-else label="正文（Markdown）" :error="errors.body" class="full">
                  <el-input v-model="skillForm.body" type="textarea" :rows="12" class="code-input" placeholder="## 技能说明&#10;&#10;在这里描述技能的使用方式。" @input="clearError('body')" />
                </el-form-item>
              </section>
            </template>
          </el-form>
        </div>

        <div class="drawer-foot">
          <span class="foot-hint">
            <template v-if="agentErrorCount">还有 {{ agentErrorCount }} 项需要修正 · </template>
            保存后写入数据库，并尝试热重载运行时。
          </span>
          <div>
            <el-button v-if="agentErrorCount" text type="danger" @click="focusFirstError">定位错误</el-button>
            <el-button @click="requestCloseEditor">取消</el-button>
            <PermissionButton :code="editorSaveCode" type="primary" :loading="saving" @click="submit">保存配置</PermissionButton>
          </div>
        </div>
      </div>
    </el-drawer>

    <el-drawer
      v-model="skillDetailVisible" class="skill-detail-drawer"
      :size="isNarrow ? '100%' : '600px'" :with-header="false" append-to-body destroy-on-close
    >
      <div v-if="skillDetailRow" class="drawer-shell">
        <div class="drawer-head">
          <div>
            <div class="drawer-eyebrow">技能详情 · {{ originLabel(skillDetailRow.origin) }}</div>
            <h2>{{ skillDetailRow.name }}</h2>
            <p class="cell-ellipsis">{{ skillDetailRow.description || '（无描述）' }}</p>
          </div>
          <div class="drawer-head-actions">
            <el-button size="small" text :icon="FolderOpened" @click="browseFromDetail">浏览文件</el-button>
            <el-button text circle :icon="Close" aria-label="关闭详情" @click="skillDetailVisible = false" />
          </div>
        </div>

        <div class="drawer-body">
          <div class="skill-detail-meta">
            <div><span>来源</span><b><el-tag size="small" :type="originTagType(skillDetailRow.origin)" effect="plain">{{ originLabel(skillDetailRow.origin) }}</el-tag></b></div>
            <div><span>资源 / 脚本</span><b>{{ skillDetailRow.resources.length }} / {{ skillDetailRow.scripts.length }}</b></div>
            <div><span>引用档案</span><b>{{ skillDetailRow.agents.length }} / {{ agents.length }}</b></div>
            <div class="skill-detail-path"><span>路径</span><code>{{ skillDetailRow.path }}</code></div>
          </div>

          <el-alert
            v-if="skillDetailConflict" type="warning" :closable="false" show-icon
            :title="`同名冲突：当前生效 ${originLabel(skillDetailConflict.keptOrigin)}`"
          >
            <div class="skill-conflict-row">
              <span>生效：<code>{{ skillDetailConflict.keptPath }}</code></span>
              <span>被覆盖：{{ originLabel(skillDetailConflict.ignoredOrigin) }} · <code>{{ skillDetailConflict.ignoredPath }}</code></span>
            </div>
          </el-alert>

          <section class="config-section">
            <div class="section-head">
              <span class="section-index">01</span>
              <div><h3>SKILL.md</h3><p>技能正文；运行时按需加载，不进入系统提示词。</p></div>
            </div>
            <div v-if="skillDetailLoading" class="skill-detail-loading">正在读取 SKILL.md…</div>
            <el-alert
              v-else-if="skillDetailError" type="error" :closable="false" show-icon
              title="读取 SKILL.md 失败"
            >
              <div class="skill-error-body">
                <span>{{ skillDetailError }}</span>
                <el-button size="small" text @click="loadSkillDetail(skillDetailRow.name)">重试</el-button>
              </div>
            </el-alert>
            <pre v-else class="skill-body">{{ skillDetailBody || '（SKILL.md 为空）' }}</pre>
          </section>

          <section class="config-section">
            <div class="section-head">
              <span class="section-index">02</span>
              <div><h3>资源与脚本</h3><p>点击文件名读取内容，便于确认渐进披露的附加材料。</p></div>
            </div>
            <div class="skill-file-list">
              <button
                v-for="path in skillDetailRow.resources" :key="`r-${path}`" type="button"
                class="skill-file-item" @click="readSkillDetailFile(path)"
              >
                <el-icon><Document /></el-icon><span>{{ path }}</span><em>资源</em>
              </button>
              <button
                v-for="path in skillDetailRow.scripts" :key="`s-${path}`" type="button"
                class="skill-file-item" @click="readSkillDetailFile(path)"
              >
                <el-icon><Cpu /></el-icon><span>{{ path }}</span><em>脚本</em>
              </button>
            </div>
            <p v-if="!skillDetailRow.resources.length && !skillDetailRow.scripts.length" class="field-hint">
              该技能没有附带资源或脚本，只有 SKILL.md。
            </p>
            <div v-if="skillDetailFileLoading" class="skill-detail-loading">正在读取文件…</div>
            <div v-else-if="skillDetailFile" class="skill-file-preview">
              <div class="skill-file-preview-head">
                <code>{{ skillDetailFile.path }}</code>
                <el-button text size="small" @click="skillDetailFile = null">关闭预览</el-button>
              </div>
              <pre>{{ skillDetailFile.content || '（空文件）' }}</pre>
            </div>
          </section>

          <section class="config-section">
            <div class="section-head">
              <span class="section-index">03</span>
              <div><h3>引用情况</h3><p>只读；绑定关系在「智能体 → 能力范围 → 技能」中维护。</p></div>
            </div>
            <div class="skill-ref">
              <div class="skill-ref-row">
                <span>可见档案</span>
                <div>
                  <el-tag v-for="agent in skillReferencedAgents(skillDetailRow)" :key="agent.id" size="small" effect="plain" style="margin: 0 4px 4px 0">
                    {{ agent.name }}
                  </el-tag>
                  <span v-if="!skillDetailRow.agents.length" class="cell-sub">没有档案可见（被 include/exclude 过滤）</span>
                </div>
              </div>
              <div class="skill-ref-row">
                <span>被过滤</span>
                <div>
                  <el-tag v-for="agent in skillFilteredAgents(skillDetailRow)" :key="agent.id" size="small" type="info" effect="plain" style="margin: 0 4px 4px 0">
                    {{ agent.name }}
                  </el-tag>
                  <span v-if="!skillFilteredAgents(skillDetailRow).length" class="cell-sub">所有档案都可见</span>
                </div>
              </div>
            </div>
          </section>
        </div>

        <div class="drawer-foot">
          <span class="foot-hint">技能文件在磁盘维护；此面板只读预览。</span>
          <div>
            <el-button @click="skillDetailVisible = false">关闭</el-button>
            <el-button type="primary" :icon="FolderOpened" @click="browseFromDetail">浏览文件</el-button>
          </div>
        </div>
      </div>
    </el-drawer>

    <el-dialog
      v-model="browserVisible" class="skill-browser-dialog" width="min(1000px, 96vw)" top="6vh"
      append-to-body destroy-on-close
    >
      <template #header>
        <div class="browser-head">
          <div>
            <div class="drawer-eyebrow">技能文件 · SKILL.md / references / scripts</div>
            <h3>{{ browserSkill || '技能浏览' }}</h3>
          </div>
          <el-select
            v-if="browserCandidates.length > 1" :model-value="browserSkill" size="small"
            style="width: 220px" @change="selectBrowserSkill"
          >
            <el-option v-for="name in browserCandidates" :key="name" :label="name" :value="name" />
          </el-select>
        </div>
      </template>

      <div class="skill-browser">
        <div v-loading="browserTreeLoading" class="browser-tree">
          <el-tree
            v-if="browserTree" :data="browserTree.children" node-key="path"
            :props="{ label: 'name', children: 'children' }"
            highlight-current default-expand-all @node-click="onBrowserNodeClick"
          >
            <template #default="{ data }">
              <span class="tree-node">
                <el-icon :size="14">
                  <FolderOpened v-if="data.type === 'directory'" />
                  <Document v-else />
                </el-icon>
                <span>{{ data.name }}</span>
                <em v-if="data.type === 'file'">{{ formatSize(data.size) }}</em>
              </span>
            </template>
          </el-tree>
          <el-empty v-else-if="!browserTreeLoading" description="没有可浏览的文件" :image-size="60" />
        </div>

        <div class="browser-preview">
          <div class="preview-head">
            <code>{{ browserFilePath || '选择左侧文件' }}</code>
            <span v-if="browserFile">
              {{ formatSize(browserFile.size) }} · {{ browserFile.language }}
              <el-tag v-if="browserFile.truncated" size="small" type="warning" effect="plain">已截断</el-tag>
              <el-tag v-if="browserFile.isBinary" size="small" type="info" effect="plain">二进制</el-tag>
            </span>
          </div>
          <div v-loading="browserFileLoading" class="preview-body">
            <pre v-if="browserFile && !browserFile.isBinary">{{ browserFile.content }}</pre>
            <el-empty v-else-if="browserFile" description="二进制文件不提供预览" :image-size="60" />
            <el-empty v-else description="选择文件查看内容" :image-size="60" />
          </div>
        </div>
      </div>

      <template #footer>
        <span class="foot-hint">文件读取限制在技能目录内，单文件预览上限 512 KB。</span>
        <el-button @click="browserVisible = false">关闭</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="diffVisible" class="diff-dialog" width="min(680px, 94vw)"
      title="确认保存 · 变更摘要" append-to-body destroy-on-close
    >
      <p class="diff-intro">以下字段将发生变化，确认后才会写入并热重载。</p>
      <el-table :data="diffRows" size="small" max-height="380" class="diff-table">
        <el-table-column prop="label" label="字段" width="150" />
        <el-table-column prop="before" label="当前">
          <template #default="{ row }"><span class="diff-before">{{ row.before }}</span></template>
        </el-table-column>
        <el-table-column prop="after" label="将改为">
          <template #default="{ row }"><span class="diff-after">{{ row.after }}</span></template>
        </el-table-column>
      </el-table>
      <template #footer>
        <span class="foot-hint">共 {{ diffRows.length }} 项改动</span>
        <div>
          <el-button @click="diffVisible = false">返回修改</el-button>
          <el-button type="primary" :loading="saving" @click="confirmDiffSave">确认保存</el-button>
        </div>
      </template>
    </el-dialog>

    <el-dialog
      v-model="effectiveVisible" class="effective-dialog" width="min(960px, 96vw)"
      :title="`最终生效配置 · ${effectiveAgent}`" destroy-on-close
    >
      <div v-loading="effectiveLoading" element-loading-text="正在解析继承链…">
        <template v-if="effectiveData">
          <el-descriptions :column="2" border size="small" class="effective-meta">
            <el-descriptions-item label="模型">
              {{ effectiveData.model.provider }} / {{ effectiveData.model.model }}
              <el-tag v-if="effectiveData.model.isMock" size="small" type="info">mock</el-tag>
            </el-descriptions-item>
            <el-descriptions-item label="模型档案">{{ effectiveData.model.profile }}</el-descriptions-item>
            <el-descriptions-item label="指令来源">{{ effectiveData.instructions.source }} · {{ effectiveData.instructions.length }} 字符</el-descriptions-item>
            <el-descriptions-item label="模式">{{ effectiveData.agent.mode }}</el-descriptions-item>
            <el-descriptions-item label="工具上限">{{ effectiveData.limits.maxToolCalls }}</el-descriptions-item>
            <el-descriptions-item label="工具超时">{{ effectiveData.limits.toolTimeoutSeconds }}s</el-descriptions-item>
            <el-descriptions-item label="并行度">{{ effectiveData.limits.maxParallelToolCalls }}</el-descriptions-item>
            <el-descriptions-item label="工具重试">{{ effectiveData.limits.toolMaxRetries }}</el-descriptions-item>
          </el-descriptions>

          <el-alert
            type="info" :closable="false" show-icon class="effective-hint"
            title="继承来源"
            description="profile 表示档案显式覆盖；global 表示继承全局；global+profile 表示两者合并。"
          />

          <el-table :data="effectiveData.sources" size="small" max-height="180" class="effective-table">
            <el-table-column prop="field" label="字段" min-width="180" />
            <el-table-column prop="source" label="来源" width="150" />
            <el-table-column label="继承" width="90">
              <template #default="{ row }">
                <el-tag size="small" :type="row.inherited ? 'info' : 'success'">{{ row.inherited ? '是' : '否' }}</el-tag>
              </template>
            </el-table-column>
          </el-table>

          <div class="effective-section-title">工具（{{ effectiveData.tools.count }}）</div>
          <el-table :data="effectiveData.tools.exposed" size="small" max-height="220" class="effective-table">
            <el-table-column prop="name" label="名称" min-width="150" />
            <el-table-column prop="category" label="类别" width="100" />
            <el-table-column label="审批" width="80">
              <template #default="{ row }">{{ row.requiresApproval ? '是' : '否' }}</template>
            </el-table-column>
            <el-table-column label="并行安全" width="90">
              <template #default="{ row }">{{ row.parallelSafe ? '是' : '否' }}</template>
            </el-table-column>
            <el-table-column prop="description" label="说明" min-width="240" show-overflow-tooltip />
          </el-table>

          <div class="effective-section-title">技能（{{ effectiveData.skills.count }}）</div>
          <el-table :data="effectiveData.skills.items" size="small" max-height="180" class="effective-table">
            <el-table-column prop="name" label="名称" min-width="150" />
            <el-table-column prop="source" label="来源" width="100" />
            <el-table-column prop="description" label="说明" min-width="300" show-overflow-tooltip />
          </el-table>

          <details class="effective-json-wrap">
            <summary>查看完整 JSON</summary>
            <pre class="effective-json">{{ JSON.stringify(effectiveData, null, 2) }}</pre>
          </details>
        </template>
      </div>
      <template #footer>
        <el-button @click="effectiveVisible = false">关闭</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="importVisible" class="import-dialog" width="min(600px, 94vw)"
      title="导入开源技能" append-to-body destroy-on-close
    >
      <div class="import-body">
        <el-radio-group v-model="importMode" class="import-mode">
          <el-radio-button value="zip">上传 zip 包</el-radio-button>
          <el-radio-button value="git">Git 仓库地址</el-radio-button>
        </el-radio-group>

        <div v-if="importMode === 'zip'">
          <el-upload
            drag :auto-upload="false" :limit="1" accept=".zip"
            :on-change="onImportFile" :on-remove="onImportFileRemove" :show-file-list="false"
          >
            <el-icon :size="34"><Upload /></el-icon>
            <div class="el-upload__text">
              {{ importFileName || '拖拽 zip 到此处，或点击选择' }}
            </div>
            <template #tip>
              <div class="el-upload__tip">支持 Agent Skills 目录格式：SKILL.md + scripts/ + 任意资源文件。</div>
            </template>
          </el-upload>
        </div>

        <el-form v-else label-position="top">
          <el-form-item label="Git 仓库地址">
            <el-input v-model="importUrl" placeholder="https://github.com/anthropics/skills" />
          </el-form-item>
          <el-form-item label="技能子目录（可选）">
            <el-input v-model="importPath" placeholder="skills/pdf；留空则导入仓库内全部技能" />
          </el-form-item>
          <p class="field-hint">使用浅克隆（depth=1），导入所有包含 SKILL.md 的目录；仅支持 http/https。</p>
        </el-form>

        <el-alert
          v-if="importResult" :type="importAlertType" :closable="false" show-icon class="import-result"
          :title="importResult.applied === false
            ? `已写入 ${importResult.imported.length} 个技能，但运行期应用失败`
            : importResult.verified === false
              ? `已写入 ${importResult.imported.length} 个技能，但未生效`
              : importResult.filteredAgents?.length
                ? `已导入 ${importResult.imported.length} 个技能，但部分智能体看不到`
                : `已导入 ${importResult.imported.length} 个技能并生效${importResult.directory ? ` · ${importResult.directory}` : ''}`"
        >
          <div class="import-list">
            <el-tag v-for="name in importResult.imported" :key="name" size="small" effect="plain">{{ name }}</el-tag>
            <span v-if="importResult.skipped.length" class="cell-sub">跳过：{{ importResult.skipped.join('；') }}</span>
          </div>
          <div v-if="importResult.filteredAgents?.length" class="import-warn">
            运行时已加载，但以下智能体的技能过滤规则未包含：{{ importResult.filteredAgents.join('、') }}。
            <br />
            处理方式：到「配置中心 → 智能体」选择对应智能体，在「技能 include」中加入
            {{ importResult.imported.join('、') }}；或切换到 default 等未过滤的档案后使用。
          </div>
          <div v-if="importResult.conflicts?.length" class="import-warn">
            同名冲突：{{ importResult.conflicts.join('；') }}
          </div>
          <div v-if="importResult.directory" class="import-hint">
            关闭后可在技能列表的目录行「已加载技能」中查看；文件位于 {{ importResult.directory }}。
          </div>
        </el-alert>
      </div>

      <template #footer>
        <el-button v-if="importResult?.filteredAgents?.length" @click="configureFilteredAgents">配置相关智能体</el-button>
        <el-button @click="importVisible = false">关闭</el-button>
        <PermissionButton code="skills.import" type="primary" :loading="importing" @click="submitImport">开始导入</PermissionButton>
      </template>
    </el-dialog>

    <SkillAddDialog
      v-model="skillAddVisible"
      :initial-source="skillAddInitial"
      :agents="agents"
      :bindings="skillBindings"
      :catalog="skillCatalog"
      :scan-paths="skillScanPaths"
      @changed="loadAll"
      @git="openImport"
    />
  </component>
</template>

<style scoped>
/* 字典/参数以页签形式嵌入配置中心：去掉子页面的外框与重复标题。 */
</style>
