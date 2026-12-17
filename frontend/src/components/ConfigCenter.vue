<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { ElDialog, ElMessage, ElMessageBox } from 'element-plus'
import {
  Close, Cpu, Coin, Connection, Delete, Document, Edit, Files, FolderOpened, MagicStick,
  Plus, Refresh, Search, Setting, Star, Tools, Upload, View,
} from '@element-plus/icons-vue'
import { api, ApiError } from '../api'
import { can } from '../auth'
import type {
  AdminAgent, AdminDatabase, AdminMcp, AdminModel, AdminModelProvider, AdminPlugins,
  AdminSkill, AdminTool, MutationResult, SkillFileContent, SkillTreeNode,
} from '../types'
import PermissionButton from './PermissionButton.vue'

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
  { name: 'skills', label: '技能', hint: '目录来源、文件浏览与内联技能' },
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

async function openEffective(row: AdminAgent) {
  effectiveAgent.value = row.id
  effectiveData.value = null
  effectiveVisible.value = true
  effectiveLoading.value = true
  try {
    effectiveData.value = await api.agentEffective(row.id)
  } catch (error) {
    ElMessage.error(error instanceof ApiError ? error.message : '读取生效配置失败')
    effectiveVisible.value = false
  } finally {
    effectiveLoading.value = false
  }
}

const modelOptions = computed(() => Array.from(new Set([
  'default',
  ...models.value.map((item) => item.name),
  ...(props.models || []),
])))
const selectedModel = computed(() => models.value.find((item) => item.name === agentForm.model) || null)
const modelProviderOptions = computed(() => providers.value.map((item) => item.name))
const mcpOptions = computed(() => mcps.value.map((item) => item.name))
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
const filteredSkills = computed(() => filterList(skills.value, (row) => [row.name, row.kind, row.path, row.description, ...(row.resolvedSkills || [])]))

watch(() => [visible.value, props.inline] as const, ([open]) => {
  if (open) {
    keyword.value = ''
    void loadAll()
  }
})
onMounted(() => {
  if (props.inline) void loadAll()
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
      skillsInclude: '', skillsExclude: '', skillsAdditionalPaths: '', skillsEnableScripts: null, skillsMcpSources: '',
      mcpServers: [], enabled: true, isDefault: false,
    })
  }
  editorVisible.value = true
}

function openModel(row?: AdminModel) {
  clearErrors()
  editingId.value = row?.name || ''
  editorType.value = 'models'
  reset(modelForm)
  if (row) {
    Object.assign(modelForm, {
      ...row,
      extraHeadersText: JSON.stringify(row.extraHeaders || {}, null, 2),
    })
  } else {
    Object.assign(modelForm, {
      name: '', provider: providers.value[0]?.name || 'openai', model: '', baseUrl: '', apiVersion: '',
      timeoutSeconds: 180, maxRetries: 2, apiKeyEnv: '', extraHeadersText: '{}', description: '',
      enabled: true, isDefault: models.value.length === 0,
    })
    applyProviderDefault()
  }
  editorVisible.value = true
}

function applyProviderDefault() {
  const defaults: Record<string, string> = {
    openai: 'https://api.openai.com/v1',
    'openai-compatible': 'https://api.openai.com/v1',
    deepseek: 'https://api.deepseek.com/v1',
    ollama: 'http://localhost:11434/v1',
    mock: '',
    offline: '',
  }
  const keys: Record<string, string> = {
    openai: 'OPENAI_API_KEY',
    'openai-compatible': 'OPENAI_API_KEY',
    deepseek: 'DEEPSEEK_API_KEY',
    'azure-openai': 'AZURE_OPENAI_API_KEY',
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

function openSkill(row?: AdminSkill) {
  clearErrors()
  editingId.value = row?.name || ''
  editorType.value = 'skills'
  reset(skillForm)
  if (row) {
    Object.assign(skillForm, { ...row })
  } else {
    Object.assign(skillForm, { name: '', kind: 'inline', path: '', description: '', body: '', enabled: true })
  }
  editorVisible.value = true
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
  const label = { agents: '智能体', models: '模型档案', tools: '工具配置', mcp: 'MCP 服务器', skills: '技能' }[editorType.value]
  return `${isEditing.value ? '编辑' : '新增'}${label}`
}

function editorSubtitle() {
  return {
    agents: '配置模型、指令、运行上限与可用能力；保存后热更新运行时。',
    models: '厂商、模型名与 endpoint 独立配置；密钥只保存环境变量名。',
    tools: '内置模块控制全局工具行为；工具覆盖按名称启用或禁用。',
    mcp: 'stdio 启动本地进程，HTTP 连接 Streamable MCP 服务。',
    skills: '目录来源加载 SKILL.md；内联技能直接写入正文。',
  }[editorType.value]
}

function validateAgent(): boolean {
  clearErrors()
  if (!editingId.value && !/^[A-Za-z0-9_.*-]{1,64}$/.test(agentForm.id || '')) {
    errors.id = 'ID 只能包含字母、数字、下划线、点、星号与短横线（1-64）'
  }
  if (!String(agentForm.name || '').trim()) errors.name = '名称不能为空'
  if (!agentForm.model) errors.model = '请选择模型档案'
  if (!['execute', 'plan'].includes(agentForm.mode)) errors.mode = '模式只能是 execute 或 plan'
  checkNumber('maxIterations', agentForm.maxIterations, 1, 100, '最大迭代')
  checkNumber('maxToolCalls', agentForm.maxToolCalls, 1, 1000, '最大工具调用')
  checkNumber('maxToolResultChars', agentForm.maxToolResultChars, 1000, 10000000, '工具结果上限')
  checkNumber('toolTimeoutSeconds', agentForm.toolTimeoutSeconds, 1, 3600, '工具超时')
  checkNumber('compactionTokenBudget', agentForm.compactionTokenBudget, 1000, 2000000, '压缩预算')
  if (agentForm.temperature !== null && agentForm.temperature !== undefined &&
      (agentForm.temperature < 0 || agentForm.temperature > 2)) {
    errors.temperature = '温度需在 0 - 2 之间'
  }
  if (agentForm.isDefault && !agentForm.enabled) errors.enabled = '默认智能体必须保持启用'
  const mcpValue: string[] = agentForm.mcpServers || []
  if (mcpValue.includes('none') && mcpValue.length > 1) {
    errors.mcpServers = "none（不使用 MCP）必须单独选择"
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
  if (!['directory', 'inline'].includes(skillForm.kind)) errors.kind = '类型只能是 directory 或 inline'
  if (skillForm.kind === 'directory' && !String(skillForm.path || '').trim()) {
    errors.path = '目录来源需要填写相对路径'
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
      include: parseList(agentForm.skillsInclude),
      exclude: parseList(agentForm.skillsExclude),
      additionalPaths: parseList(agentForm.skillsAdditionalPaths),
      enableScripts: agentForm.skillsEnableScripts ?? null,
      mcpSources: parseList(agentForm.skillsMcpSources),
    },
    mcpServers: agentForm.mcpServers || [],
    enabled: agentForm.enabled,
    isDefault: agentForm.isDefault,
  }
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
    extraHeaders: parseObject(modelForm.extraHeadersText, '附加请求头'),
    description: modelForm.description || null,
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
    path: skillForm.kind === 'directory' ? skillForm.path || '' : null,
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
    ElMessage.error('请检查表单中标记的字段')
    return
  }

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
              <em>{{ { agents: agents.length, models: models.length, tools: tools.length, mcp: mcps.length, skills: skills.length }[item.name] }}</em>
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
            v-model="keyword" class="search-input" clearable :prefix-icon="Search"
            placeholder="搜索名称、模型或说明"
          />
          <el-button :icon="Refresh" :loading="loading" @click="loadAll">刷新</el-button>
          <PermissionButton
            v-if="tab === 'skills'" code="skills.import" :icon="Upload" @click="openImport"
          >
            导入技能
          </PermissionButton>
          <PermissionButton
            :code="`${tab}.create`" type="primary" :icon="Plus" :disabled="!enabled[tab]" @click="openCreate"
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
          v-loading="loading" element-loading-text="正在加载智能体…" :data="filteredAgents"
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
                工具 include {{ row.tools.include.length }} / exclude {{ row.tools.exclude.length }}
                <br />
                MCP {{ row.mcpServers.length || '全部' }} · 技能 {{ row.skills.include.length || '不限' }}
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
      </div>

      <div v-else-if="tab === 'models'">
        <el-table
          v-loading="loading" element-loading-text="正在加载模型档案…" :data="filteredModels"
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
              <span class="cell-code" style="margin-left: 6px">{{ row.model }}</span>
            </template>
          </el-table-column>
          <el-table-column label="Endpoint" min-width="220" show-overflow-tooltip>
            <template #default="{ row }">
              <code class="cell-code">{{ row.baseUrl || '厂商默认' }}</code>
            </template>
          </el-table-column>
          <el-table-column label="密钥来源" width="190">
            <template #default="{ row }">
              <el-tag size="small" :type="row.hasCredentials ? 'success' : 'warning'" effect="plain">
                {{ row.hasCredentials ? (row.keySource || '已配置') : '未检测到' }}
              </el-tag>
              <div class="cell-sub">{{ row.apiKeyEnv || 'provider 回退链' }}</div>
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
      </div>

      <div v-else-if="tab === 'tools'">
        <el-table
          v-loading="loading" element-loading-text="正在加载工具配置…" :data="filteredTools"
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
              <code class="cell-code">{{ JSON.stringify(row.settings) }}</code>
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
      </div>

      <div v-else-if="tab === 'mcp'">
        <el-table
          v-loading="loading" element-loading-text="正在加载 MCP 服务器…" :data="filteredMcps"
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
              <code class="cell-code">{{ row.transport === 'http' ? row.url : [row.command, ...(row.args || [])].join(' ') }}</code>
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
      </div>

      <div v-else>
        <el-table
          v-loading="loading" element-loading-text="正在加载技能配置…" :data="filteredSkills"
          row-key="name" size="small" class="config-table" max-height="460"
        >
          <el-table-column label="技能" min-width="170">
            <template #default="{ row }">
              <div class="cell-main">{{ row.name }}</div>
              <div class="cell-sub">
                <el-tag size="small" effect="plain">{{ row.kind === 'inline' ? '内联' : '目录' }}</el-tag>
                <span v-if="row.kind === 'directory'">{{ row.resolvedSkills.length }} 个已加载</span>
              </div>
            </template>
          </el-table-column>
          <el-table-column label="来源 / 正文" min-width="260">
            <template #default="{ row }">
              <code class="cell-code">{{ row.kind === 'directory' ? row.path : row.body }}</code>
            </template>
          </el-table-column>
          <el-table-column label="已加载技能" min-width="160">
            <template #default="{ row }">
              <el-tag v-for="name in row.resolvedSkills" :key="name" size="small" effect="plain" style="margin: 0 4px 4px 0">
                {{ name }}
              </el-tag>
              <span v-if="!row.resolvedSkills.length" class="cell-sub">—</span>
            </template>
          </el-table-column>
          <el-table-column label="启用" width="78" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled" :loading="switching.has(`skill:${row.name}`)"
                :disabled="!canToggle" @change="(v: any) => toggleSkill(row, Boolean(v))"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="230" fixed="right" align="right">
            <template #default="{ row }">
              <PermissionButton code="skills.browse" text type="primary" :icon="FolderOpened" @click="openBrowser(row)">浏览</PermissionButton>
              <PermissionButton code="skills.edit" text type="primary" :icon="Edit" @click="openSkill(row)">编辑</PermissionButton>
              <PermissionButton code="skills.delete" text type="danger" :icon="Delete" @click="remove('skills', row.name)">删除</PermissionButton>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <el-icon :size="30"><Files /></el-icon>
              <b>{{ emptyTitle('skills') }}</b>
              <span>{{ emptyDescription('skills') }}</span>
              <PermissionButton code="skills.create" v-if="!normalizedKeyword" type="primary" plain size="small" :icon="Plus" @click="openSkill()">新增技能</PermissionButton>
            </div>
          </template>
        </el-table>
      </div>

      <div class="config-footnote">
        共 {{ currentListCount }} 项配置
        <span v-if="keyword"> · 搜索“{{ keyword }}”</span>
        <span> · 保存配置会写入数据库并尝试热重载运行时</span>
      </div>
    </div>

    <el-drawer
      v-model="editorVisible" class="form-drawer" size="760px" :with-header="false"
      destroy-on-close append-to-body
    >
      <div class="drawer-shell">
        <div class="drawer-head">
          <div>
            <div class="drawer-eyebrow">{{ isEditing ? '编辑配置' : '新增配置' }} · {{ activeTab.label }}</div>
            <h2>{{ editorTitle() }}</h2>
            <p>{{ editorSubtitle() }}</p>
          </div>
          <el-button text circle :icon="Close" aria-label="关闭表单" @click="editorVisible = false" />
        </div>

        <div class="drawer-body">
          <el-form label-position="top" class="config-form" @submit.prevent>
            <template v-if="editorType === 'agents'">
              <el-alert
                type="info" :closable="false" show-icon
                title="继承规则"
                description="工具/技能列表留空表示继承全局；工具白名单非空时覆盖全局，黑名单与全局合并。数值项保存后成为档案覆盖值，可在“生效配置”中查看最终结果。"
              />
              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">01</span>
                  <div><h3>基本信息</h3><p>用于识别档案与选择模型。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="档案 ID" :error="errors.id">
                    <el-input v-model="agentForm.id" :disabled="isEditing" placeholder="例如 researcher" @input="clearError('id')" />
                    <p class="field-hint">仅创建时填写；用于 API、URL 与档案引用。</p>
                  </el-form-item>
                  <el-form-item label="显示名称" :error="errors.name">
                    <el-input v-model="agentForm.name" placeholder="例如 只读研究员" @input="clearError('name')" />
                  </el-form-item>
                  <el-form-item label="模型档案" :error="errors.model">
                    <el-select v-model="agentForm.model" style="width: 100%" @change="clearError('model')">
                      <el-option v-for="name in modelOptions" :key="name" :label="name === 'default' ? 'default（根模型）' : name" :value="name" />
                    </el-select>
                    <p v-if="selectedModel" class="field-hint">
                      {{ selectedModel.provider }} / {{ selectedModel.model }}
                      <span v-if="selectedModel.isDefault"> · 默认</span>
                      <br />
                      {{ selectedModel.baseUrl || '厂商默认 endpoint' }}
                    </p>
                    <p v-else class="field-hint">default 使用根模型；其他档案在「模型」页维护。</p>
                  </el-form-item>
                  <el-form-item label="运行模式" :error="errors.mode">
                    <el-select v-model="agentForm.mode" style="width: 100%">
                      <el-option label="execute · 可执行工具" value="execute" />
                      <el-option label="plan · 只读计划" value="plan" />
                    </el-select>
                  </el-form-item>
                  <el-form-item label="描述" class="full">
                    <el-input v-model="agentForm.description" type="textarea" :rows="2" placeholder="一句话说明档案用途" />
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>运行参数</h3><p>控制单轮迭代、工具调用与上下文预算。</p></div>
                </div>
                <div class="form-grid form-grid-3">
                  <el-form-item label="最大迭代" :error="errors.maxIterations">
                    <el-input-number v-model="agentForm.maxIterations" :min="1" :max="100" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="最大工具调用" :error="errors.maxToolCalls">
                    <el-input-number v-model="agentForm.maxToolCalls" :min="1" :max="1000" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="工具超时（秒）" :error="errors.toolTimeoutSeconds">
                    <el-input-number v-model="agentForm.toolTimeoutSeconds" :min="1" :max="3600" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="工具结果上限（字符）" :error="errors.maxToolResultChars">
                    <el-input-number v-model="agentForm.maxToolResultChars" :min="1000" :max="10000000" :step="1000" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="压缩预算（Token）" :error="errors.compactionTokenBudget">
                    <el-input-number v-model="agentForm.compactionTokenBudget" :min="1000" :max="2000000" :step="1000" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="温度" :error="errors.temperature">
                    <el-input-number v-model="agentForm.temperature" :min="0" :max="2" :step="0.1" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="最大输出 Token">
                    <el-input-number v-model="agentForm.maxOutputTokens" :min="1" :max="2000000" style="width: 100%" placeholder="不限制" />
                    <p class="field-hint">留空表示由模型默认决定。</p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">03</span>
                  <div><h3>指令与能力范围</h3><p>系统指令、工具/技能白名单与 MCP 选择。</p></div>
                </div>
                <el-form-item label="系统指令">
                  <el-input v-model="agentForm.instructions" type="textarea" :rows="4" placeholder="留空则继承默认智能体的指令" />
                  <p class="field-hint">作为该档案的系统提示词；支持普通文本。</p>
                </el-form-item>
                <div class="form-grid">
                  <el-form-item label="工具 include">
                    <el-input v-model="agentForm.toolsInclude" placeholder="read_file, now" />
                    <p class="field-hint">逗号分隔，支持 * 通配；留空表示不限制。</p>
                  </el-form-item>
                  <el-form-item label="工具 exclude">
                    <el-input v-model="agentForm.toolsExclude" placeholder="write_file, run_command" />
                  </el-form-item>
                  <el-form-item label="排除类别">
                    <el-input v-model="agentForm.toolsExcludeCategories" placeholder="shell, network" />
                  </el-form-item>
                  <el-form-item label="技能 include">
                    <el-input v-model="agentForm.skillsInclude" placeholder="workspace-*" />
                  </el-form-item>
                  <el-form-item label="技能 exclude">
                    <el-input v-model="agentForm.skillsExclude" placeholder="answer-format" />
                  </el-form-item>
                  <el-form-item label="额外技能目录">
                    <el-input v-model="agentForm.skillsAdditionalPaths" placeholder="skills/extra" />
                  </el-form-item>
                  <el-form-item label="MCP 技能源">
                    <el-input v-model="agentForm.skillsMcpSources" placeholder="demo, skills-server；留空继承全局，none 表示禁用" />
                    <p class="field-hint">限制该档案可用的 MCP 技能服务器；与 skills.sources 中 type=mcp 的来源配合使用。</p>
                  </el-form-item>
                  <el-form-item label="可用 MCP 服务器" class="full" :error="errors.mcpServers">
                    <el-select v-model="agentForm.mcpServers" multiple clearable style="width: 100%" placeholder="留空表示全部启用的服务器">
                      <el-option label="none · 不使用任何 MCP" value="none" />
                      <el-option v-for="name in mcpOptions" :key="name" :label="name" :value="name" />
                    </el-select>
                    <p class="field-hint">留空继承全局启用的服务器；选择 none 表示该智能体完全不加载 MCP，且需单独使用。</p>
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">04</span>
                  <div><h3>模块开关与状态</h3><p>关闭模块后对应提供器不会注入该档案。</p></div>
                </div>
                <div class="switch-grid">
                  <el-checkbox v-model="agentForm.enableAgentMode">计划/执行模式</el-checkbox>
                  <el-checkbox v-model="agentForm.enableTodo">待办</el-checkbox>
                  <el-checkbox v-model="agentForm.enableMemory">记忆</el-checkbox>
                  <el-checkbox v-model="agentForm.enableSkills">技能</el-checkbox>
                  <el-checkbox v-model="agentForm.enableCompaction">历史压缩</el-checkbox>
                </div>
                <div class="form-grid" style="margin-top: 14px">
                  <el-form-item label="启用状态" :error="errors.enabled">
                    <el-switch v-model="agentForm.enabled" :disabled="agentForm.isDefault" />
                    <p class="field-hint">
                      {{ agentForm.isDefault ? '默认智能体必须保持启用；如需停用请先切换默认档案。' : '禁用后该档案不会出现在选择器中。' }}
                    </p>
                  </el-form-item>
                </div>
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
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>连接与鉴权</h3><p>endpoint、超时与密钥引用；密钥值不会写入数据库。</p></div>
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
                  <el-form-item label="超时（秒）" :error="errors.timeoutSeconds">
                    <el-input-number v-model="modelForm.timeoutSeconds" :min="5" :max="3600" style="width: 100%" />
                  </el-form-item>
                  <el-form-item label="重试次数" :error="errors.maxRetries">
                    <el-input-number v-model="modelForm.maxRetries" :min="0" :max="10" style="width: 100%" />
                  </el-form-item>
                </div>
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
                  <div><h3>基本信息</h3><p>技能类型与展示信息。</p></div>
                </div>
                <div class="form-grid">
                  <el-form-item label="名称" :error="errors.name">
                    <el-input v-model="skillForm.name" :disabled="isEditing" placeholder="workspace-inspector" @input="clearError('name')" />
                  </el-form-item>
                  <el-form-item label="类型" :error="errors.kind">
                    <el-select v-model="skillForm.kind" style="width: 100%">
                      <el-option label="目录来源 · SKILL.md" value="directory" />
                      <el-option label="内联技能 · Markdown 正文" value="inline" />
                    </el-select>
                  </el-form-item>
                  <el-form-item label="描述" class="full">
                    <el-input v-model="skillForm.description" placeholder="一句话说明技能用途" />
                  </el-form-item>
                  <el-form-item label="启用状态">
                    <el-switch v-model="skillForm.enabled" />
                  </el-form-item>
                </div>
              </section>

              <section class="config-section">
                <div class="section-head">
                  <span class="section-index">02</span>
                  <div><h3>{{ skillForm.kind === 'directory' ? '目录来源' : '技能正文' }}</h3><p>{{ skillForm.kind === 'directory' ? '相对于仓库根的技能目录。' : '直接写入 Markdown，无需文件系统。' }}</p></div>
                </div>
                <el-form-item v-if="skillForm.kind === 'directory'" label="相对路径" :error="errors.path">
                  <el-input v-model="skillForm.path" placeholder="skills/workspace-inspector" @input="clearError('path')" />
                  <p class="field-hint">目录下需要 SKILL.md；保存时服务端会校验目录存在。</p>
                </el-form-item>
                <el-form-item v-else label="正文（Markdown）" :error="errors.body">
                  <el-input v-model="skillForm.body" type="textarea" :rows="12" class="code-input" placeholder="## 技能说明&#10;&#10;在这里描述技能的使用方式。" @input="clearError('body')" />
                </el-form-item>
              </section>
            </template>
          </el-form>
        </div>

        <div class="drawer-foot">
          <span class="foot-hint">保存后写入数据库，并尝试热重载运行时。</span>
          <div>
            <el-button @click="editorVisible = false">取消</el-button>
            <PermissionButton :code="editorSaveCode" type="primary" :loading="saving" @click="submit">保存配置</PermissionButton>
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
  </component>
</template>
