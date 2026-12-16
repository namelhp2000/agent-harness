<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { api, ApiError, type LogQueryParams } from '../api'
import { can } from '../auth'
import type {
  AuthAuditEntry, ErrorLogEntry, LogCenterStats, LogPage, OperationLogEntry,
} from '../types'
import PermissionButton from './PermissionButton.vue'

defineProps<{ modelValue?: boolean; inline?: boolean }>()

type TabKey = 'errors' | 'operations' | 'login'
type LogRow = ErrorLogEntry | OperationLogEntry | AuthAuditEntry

const tabs: Array<{ key: TabKey; label: string }> = [
  { key: 'errors', label: '异常日志' },
  { key: 'operations', label: '操作日志' },
  { key: 'login', label: '登录日志' },
]

const moduleLabels: Record<string, string> = {
  agents: '智能体', models: '模型', tools: '工具', mcp: 'MCP', skills: '技能',
  users: '用户', roles: '角色', menus: '菜单', logs: '日志', database: '数据库',
  seed: '种子', reload: '配置', plugins: '插件', sessions: '会话', approval: '审批',
  'background-tasks': '后台任务', config: '配置', chat: '对话', api: '接口',
}

const actionLabels: Record<string, string> = {
  create: '新增', update: '修改', delete: '删除', toggle: '启停', default: '设默认',
  copy: '复制', reset: '重置密码', run: '执行', import: '导入', export: '导出',
  cleanup: '清理', probe: '链路自检', reload: '重载', decide: '审批', inject: '插话',
  cancel: '取消', query: '查询',
}

const loginActionLabels: Record<string, string> = {
  'login.success': '登录成功', 'login.failed': '登录失败', 'login.locked': '账号锁定',
  'login.disabled': '账号禁用', 'login.rate_limited': '登录限速',
  'refresh.success': '刷新令牌', 'refresh.failed': '刷新失败',
  logout: '退出登录', 'logout.all': '登出全部', 'session.revoke': '撤销会话',
  'password.change': '修改密码', 'password.reset': '重置密码',
}

const activeTab = ref<TabKey>('errors')
const loading = ref(false)
const exporting = ref(false)
const stats = ref<LogCenterStats | null>(null)
const rows = ref<LogRow[]>([])
const total = ref(0)
const page = ref(1)
const pageSize = ref(50)
const detailVisible = ref(false)
const detail = ref<LogRow | null>(null)
const detailKind = ref<TabKey>('errors')

const range = ref<string[]>([])
const filters = reactive({
  level: '', module: '', action: '', result: '', userId: '', traceId: '', keyword: '',
})

const cleanupVisible = ref(false)
const cleaning = ref(false)
const cleanup = reactive({ kind: 'all', days: 30, confirmText: '' })
const probeRunning = ref(false)

const canView = computed(() => can('logs.view'))
const canExport = computed(() => can('logs.export'))
const canClean = computed(() => can('logs.clean'))

const pageData = computed<LogPage<LogRow>>(() => ({
  items: rows.value as LogRow[],
  total: total.value,
  page: page.value,
  pageSize: pageSize.value,
  totalPages: Math.ceil(total.value / pageSize.value),
}))

function formatTime(value?: string | null): string {
  if (!value) return ''
  const normalized = /[zZ]$|[+-]\d{2}:\d{2}$/.test(value) ? value : `${value}Z`
  const date = new Date(normalized)
  if (Number.isNaN(date.getTime())) return value
  return date.toLocaleString('zh-CN', { hour12: false })
}

function queryParams(): LogQueryParams {
  const params: LogQueryParams = {
    page: page.value,
    pageSize: pageSize.value,
    level: filters.level || undefined,
    module: activeTab.value === 'operations' ? filters.module || undefined : undefined,
    action: filters.action || undefined,
    result: filters.result || undefined,
    userId: filters.userId || undefined,
    traceId: filters.traceId || undefined,
    keyword: filters.keyword || undefined,
  }
  if (range.value?.length === 2) {
    params.from = new Date(range.value[0]).toISOString()
    params.to = new Date(range.value[1]).toISOString()
  }
  return params
}

async function loadStats() {
  try {
    stats.value = await api.logStats()
  } catch {
    stats.value = null
  }
}

async function load() {
  if (!canView.value) return
  loading.value = true
  try {
    const params = queryParams()
    const result = activeTab.value === 'errors'
      ? await api.logErrors(params)
      : activeTab.value === 'operations'
        ? await api.logOperations(params)
        : await api.logLogin({ ...params, level: undefined, module: undefined })
    rows.value = result.items as LogRow[]
    total.value = result.total
    page.value = result.page
  } catch (error) {
    rows.value = []
    total.value = 0
    ElMessage.error(error instanceof ApiError ? error.message : '日志查询失败')
  } finally {
    loading.value = false
  }
}

function search() {
  page.value = 1
  void load()
}

function resetFilters() {
  range.value = []
  Object.assign(filters, { level: '', module: '', action: '', result: '', userId: '', traceId: '', keyword: '' })
  search()
}

function switchTab(tab: TabKey) {
  activeTab.value = tab
  page.value = 1
  rows.value = []
  void load()
}

function openDetail(row: LogRow, kind: TabKey) {
  detail.value = row
  detailKind.value = kind
  detailVisible.value = true
}

function moduleLabel(module: string): string {
  return moduleLabels[module] || module
}

function actionLabel(action: string): string {
  return actionLabels[action] || action
}

function loginActionLabel(action: string): string {
  return loginActionLabels[action] || action
}

async function copyTrace(traceId?: string | null) {
  if (!traceId) return
  try {
    await navigator.clipboard.writeText(traceId)
    ElMessage.success('TraceId 已复制')
  } catch {
    ElMessage.warning('浏览器不允许写剪贴板，请手动选择复制')
  }
}

async function exportCurrent() {
  exporting.value = true
  try {
    const kind = activeTab.value === 'errors' ? 'error' : activeTab.value === 'operations' ? 'operation' : 'login'
    const params = queryParams()
    delete params.page
    delete params.pageSize
    const blob = await api.exportLogs(kind, params)
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = `${kind}-logs-${new Date().toISOString().slice(0, 10)}.csv`
    document.body.appendChild(link)
    link.click()
    document.body.removeChild(link)
    URL.revokeObjectURL(url)
    ElMessage.success('导出已开始下载')
  } catch (error) {
    ElMessage.error(error instanceof ApiError ? error.message : '导出失败')
  } finally {
    exporting.value = false
  }
}

async function runCleanup() {
  if (cleanup.confirmText.trim().toUpperCase() !== 'CLEAN') {
    ElMessage.warning('请输入 CLEAN 确认清理')
    return
  }
  cleaning.value = true
  try {
    const result = await api.cleanupLogs({
      kind: cleanup.kind,
      days: cleanup.days,
      confirm: true,
      confirmText: cleanup.confirmText.trim(),
    })
    ElMessage.success(`已清理 ${result.deleted} 条日志`)
    cleanupVisible.value = false
    cleanup.confirmText = ''
    await Promise.all([loadStats(), load()])
  } catch (error) {
    ElMessage.error(error instanceof ApiError ? error.message : '清理失败')
  } finally {
    cleaning.value = false
  }
}

async function runProbe() {
  probeRunning.value = true
  try {
    await api.probeLog()
    ElMessage.warning('自检接口应返回 500；若浏览器收到 500 属于预期')
  } catch {
    ElMessage.success('已触发受控异常，请在异常日志中按时间查看 TraceId 与堆栈')
    await new Promise((resolve) => setTimeout(resolve, 600))
    activeTab.value = 'errors'
    page.value = 1
    await Promise.all([loadStats(), load()])
  } finally {
    probeRunning.value = false
  }
}

watch(activeTab, () => { filterResetForTab() })

function filterResetForTab() {
  filters.module = ''
  filters.level = ''
}

onMounted(() => {
  if (!canView.value) return
  void loadStats()
  void load()
})
</script>

<template>
  <div class="log-center" v-if="canView">
    <div class="log-header">
      <div>
        <div class="permission-title">日志中心</div>
        <div class="log-subtitle">
          异常 / 操作 / 登录日志统一检索；异步落库不阻塞业务，参数与堆栈在写入前已脱敏。
        </div>
      </div>
      <div class="log-actions">
        <PermissionButton code="logs.clean" size="small" :loading="probeRunning" @click="runProbe">链路自检</PermissionButton>
        <PermissionButton code="logs.clean" size="small" @click="cleanupVisible = true">清理日志</PermissionButton>
        <PermissionButton code="logs.export" size="small" type="primary" :loading="exporting" @click="exportCurrent">导出 CSV</PermissionButton>
      </div>
    </div>

    <div class="stat-grid" v-if="stats">
      <div class="stat-card">
        <div class="stat-value">{{ stats.store?.errorCount ?? 0 }}</div>
        <div class="stat-label">异常日志</div>
      </div>
      <div class="stat-card">
        <div class="stat-value">{{ stats.store?.operationCount ?? 0 }}</div>
        <div class="stat-label">操作日志</div>
      </div>
      <div class="stat-card">
        <div class="stat-value">{{ stats.store?.loginCount ?? 0 }}</div>
        <div class="stat-label">登录日志</div>
      </div>
      <div class="stat-card">
        <div class="stat-value">{{ stats.runtime.queued }}</div>
        <div class="stat-label">队列积压 / {{ stats.runtime.queueCapacity }}</div>
      </div>
      <div class="stat-card">
        <div class="stat-value">{{ stats.runtime.written }}</div>
        <div class="stat-label">已写入 · 丢弃 {{ stats.runtime.dropped }}</div>
      </div>
      <div class="stat-card">
        <div class="stat-value">{{ stats.config.retentionDays }} 天</div>
        <div class="stat-label">{{ stats.config.minimumLevel }} 起落库</div>
      </div>
    </div>

    <el-tabs :model-value="activeTab" @tab-change="switchTab">
      <el-tab-pane v-for="tab in tabs" :key="tab.key" :name="tab.key" :label="tab.label" />
    </el-tabs>

    <div class="log-toolbar">
      <el-date-picker
        v-model="range" type="datetimerange" size="small" unlink-panels
        range-separator="至" start-placeholder="开始时间" end-placeholder="结束时间"
        value-format="YYYY-MM-DDTHH:mm:ss" style="width: 340px"
      />
      <el-select v-model="filters.level" size="small" clearable placeholder="全部级别" style="width: 110px">
        <el-option label="debug" value="debug" />
        <el-option label="info" value="info" />
        <el-option label="warn" value="warn" />
        <el-option label="error" value="error" />
      </el-select>
      <el-select v-if="activeTab === 'operations'" v-model="filters.module" size="small" clearable filterable placeholder="全部模块" style="width: 120px">
        <el-option v-for="(label, key) in moduleLabels" :key="key" :label="`${label} (${key})`" :value="key" />
      </el-select>
      <el-input v-model="filters.action" size="small" clearable placeholder="动作，如 login / toggle" style="width: 180px" />
      <el-select v-model="filters.result" size="small" clearable placeholder="全部结果" style="width: 110px">
        <el-option label="成功" value="success" />
        <el-option label="失败" value="failure" />
      </el-select>
      <el-input v-model="filters.userId" size="small" clearable placeholder="用户 ID / 用户名" style="width: 160px" />
      <el-input v-model="filters.traceId" size="small" clearable placeholder="TraceId" style="width: 220px" />
      <el-input v-model="filters.keyword" size="small" clearable placeholder="关键字（消息/路径/参数）" style="width: 200px" />
      <el-button size="small" type="primary" :loading="loading" @click="search">查询</el-button>
      <el-button size="small" @click="resetFilters">重置</el-button>
    </div>

    <el-table v-loading="loading" :data="rows" size="small" max-height="480" class="config-table">
      <template v-if="activeTab === 'errors'">
        <el-table-column label="时间" width="170">
          <template #default="{ row }">{{ formatTime(row.at) }}</template>
        </el-table-column>
        <el-table-column prop="level" label="级别" width="80" />
        <el-table-column prop="exceptionType" label="异常类型" width="190" show-overflow-tooltip />
        <el-table-column prop="message" label="消息" min-width="240" show-overflow-tooltip />
        <el-table-column label="请求" min-width="200" show-overflow-tooltip>
          <template #default="{ row }">{{ row.method }} {{ row.path }}</template>
        </el-table-column>
        <el-table-column prop="statusCode" label="状态" width="70" />
        <el-table-column label="耗时" width="90"><template #default="{ row }">{{ row.durationMs }} ms</template></el-table-column>
        <el-table-column prop="username" label="用户" width="110" />
        <el-table-column label="TraceId" width="130">
          <template #default="{ row }">
            <el-button link type="primary" @click="copyTrace(row.traceId)">{{ (row.traceId || '').slice(0, 8) }}</el-button>
          </template>
        </el-table-column>
        <el-table-column label="详情" width="70" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" @click="openDetail(row, 'errors')">查看</el-button>
          </template>
        </el-table-column>
      </template>

      <template v-else-if="activeTab === 'operations'">
        <el-table-column label="时间" width="170">
          <template #default="{ row }">{{ formatTime(row.at) }}</template>
        </el-table-column>
        <el-table-column label="模块" width="120">
          <template #default="{ row }">{{ moduleLabel(row.module) }}</template>
        </el-table-column>
        <el-table-column label="动作" width="110">
          <template #default="{ row }">{{ actionLabel(row.action) }}</template>
        </el-table-column>
        <el-table-column prop="target" label="目标" width="160" show-overflow-tooltip />
        <el-table-column label="请求" min-width="200" show-overflow-tooltip>
          <template #default="{ row }">{{ row.method }} {{ row.path }}</template>
        </el-table-column>
        <el-table-column label="结果" width="90">
          <template #default="{ row }">
            <el-tag :type="row.success ? 'success' : 'danger'" size="small">{{ row.success ? '成功' : '失败' }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column prop="statusCode" label="状态" width="70" />
        <el-table-column label="耗时" width="90"><template #default="{ row }">{{ row.durationMs }} ms</template></el-table-column>
        <el-table-column prop="username" label="用户" width="110" />
        <el-table-column label="TraceId" width="120">
          <template #default="{ row }">
            <el-button link type="primary" @click="copyTrace(row.traceId)">{{ (row.traceId || '').slice(0, 8) }}</el-button>
          </template>
        </el-table-column>
        <el-table-column label="详情" width="70" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" @click="openDetail(row, 'operations')">查看</el-button>
          </template>
        </el-table-column>
      </template>

      <template v-else>
        <el-table-column label="时间" width="170">
          <template #default="{ row }">{{ formatTime(row.at) }}</template>
        </el-table-column>
        <el-table-column label="事件" width="140">
          <template #default="{ row }">{{ loginActionLabel(row.action) }}</template>
        </el-table-column>
        <el-table-column label="结果" width="80">
          <template #default="{ row }">
            <el-tag :type="row.success ? 'success' : 'danger'" size="small">{{ row.success ? '成功' : '失败' }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column prop="reason" label="失败原因" min-width="200" show-overflow-tooltip />
        <el-table-column prop="username" label="用户" width="120" />
        <el-table-column prop="actorName" label="操作者" width="110" />
        <el-table-column prop="ip" label="IP" width="130" />
        <el-table-column label="User-Agent" min-width="180" show-overflow-tooltip>
          <template #default="{ row }">{{ row.userAgent || '—' }}</template>
        </el-table-column>
        <el-table-column label="TraceId" width="120">
          <template #default="{ row }">
            <el-button link type="primary" @click="copyTrace(row.traceId)">{{ (row.traceId || '').slice(0, 8) }}</el-button>
          </template>
        </el-table-column>
        <el-table-column label="详情" width="70" fixed="right">
          <template #default="{ row }">
            <el-button link type="primary" @click="openDetail(row, 'login')">查看</el-button>
          </template>
        </el-table-column>
      </template>
    </el-table>

    <div class="log-pager">
      <el-pagination
        :current-page="pageData.page" :page-size="pageData.pageSize" :total="pageData.total"
        :page-sizes="[20, 50, 100, 200]" layout="total, sizes, prev, pager, next"
        @current-change="(value: number) => { page = value; load() }"
        @size-change="(value: number) => { pageSize = value; page = 1; load() }"
      />
    </div>

    <el-dialog v-model="detailVisible" title="日志详情" width="min(820px, 94vw)">
      <template v-if="detail">
        <el-descriptions :column="2" border size="small">
          <el-descriptions-item label="时间">{{ formatTime(detail.at) }}</el-descriptions-item>
          <el-descriptions-item label="TraceId">
            <el-button link type="primary" @click="copyTrace(detail.traceId)">{{ detail.traceId || '—' }}</el-button>
          </el-descriptions-item>
          <template v-if="detailKind === 'errors'">
            <el-descriptions-item label="级别">{{ (detail as ErrorLogEntry).level }}</el-descriptions-item>
            <el-descriptions-item label="状态码">{{ (detail as ErrorLogEntry).statusCode }}</el-descriptions-item>
            <el-descriptions-item label="异常类型" :span="2">{{ (detail as ErrorLogEntry).exceptionType }}</el-descriptions-item>
            <el-descriptions-item label="消息" :span="2">{{ (detail as ErrorLogEntry).message }}</el-descriptions-item>
            <el-descriptions-item label="请求" :span="2">
              {{ (detail as ErrorLogEntry).method }} {{ (detail as ErrorLogEntry).path }}
            </el-descriptions-item>
            <el-descriptions-item label="耗时">{{ (detail as ErrorLogEntry).durationMs }} ms</el-descriptions-item>
            <el-descriptions-item label="用户">{{ (detail as ErrorLogEntry).username || '—' }}</el-descriptions-item>
            <el-descriptions-item label="IP">{{ (detail as ErrorLogEntry).ip || '—' }}</el-descriptions-item>
            <el-descriptions-item label="User-Agent" :span="2">{{ (detail as ErrorLogEntry).userAgent || '—' }}</el-descriptions-item>
          </template>
          <template v-else-if="detailKind === 'operations'">
            <el-descriptions-item label="模块">{{ moduleLabel((detail as OperationLogEntry).module) }}</el-descriptions-item>
            <el-descriptions-item label="动作">{{ actionLabel((detail as OperationLogEntry).action) }}</el-descriptions-item>
            <el-descriptions-item label="目标">{{ (detail as OperationLogEntry).target || '—' }}</el-descriptions-item>
            <el-descriptions-item label="结果">
              {{ (detail as OperationLogEntry).success ? '成功' : '失败' }}（{{ (detail as OperationLogEntry).statusCode }}）
            </el-descriptions-item>
            <el-descriptions-item label="请求" :span="2">
              {{ (detail as OperationLogEntry).method }} {{ (detail as OperationLogEntry).path }}
            </el-descriptions-item>
            <el-descriptions-item label="耗时">{{ (detail as OperationLogEntry).durationMs }} ms</el-descriptions-item>
            <el-descriptions-item label="用户">{{ (detail as OperationLogEntry).username || '—' }}</el-descriptions-item>
            <el-descriptions-item label="IP">{{ (detail as OperationLogEntry).ip || '—' }}</el-descriptions-item>
            <el-descriptions-item label="User-Agent" :span="2">{{ (detail as OperationLogEntry).userAgent || '—' }}</el-descriptions-item>
            <el-descriptions-item v-if="(detail as OperationLogEntry).errorMessage" label="错误" :span="2">
              {{ (detail as OperationLogEntry).errorMessage }}
            </el-descriptions-item>
          </template>
          <template v-else>
            <el-descriptions-item label="事件">{{ loginActionLabel((detail as AuthAuditEntry).action) }}</el-descriptions-item>
            <el-descriptions-item label="结果">{{ (detail as AuthAuditEntry).success ? '成功' : '失败' }}</el-descriptions-item>
            <el-descriptions-item label="失败原因" :span="2">{{ (detail as AuthAuditEntry).reason || '—' }}</el-descriptions-item>
            <el-descriptions-item label="用户">{{ (detail as AuthAuditEntry).username || '—' }}</el-descriptions-item>
            <el-descriptions-item label="操作者">{{ (detail as AuthAuditEntry).actorName || '—' }}</el-descriptions-item>
            <el-descriptions-item label="IP">{{ (detail as AuthAuditEntry).ip || '—' }}</el-descriptions-item>
            <el-descriptions-item label="User-Agent" :span="2">{{ (detail as AuthAuditEntry).userAgent || '—' }}</el-descriptions-item>
          </template>
        </el-descriptions>
        <div v-if="detailKind !== 'login'" class="detail-block">
          <div class="detail-title">参数摘要（已脱敏）</div>
          <pre>{{ (detail as ErrorLogEntry | OperationLogEntry).parameters || '—' }}</pre>
        </div>
        <div v-if="detailKind === 'errors'" class="detail-block">
          <div class="detail-title">异常堆栈</div>
          <pre class="stack">{{ (detail as ErrorLogEntry).stackTrace || '—' }}</pre>
        </div>
      </template>
    </el-dialog>

    <el-dialog v-model="cleanupVisible" title="清理历史日志" width="min(520px, 92vw)">
      <el-alert type="warning" :closable="false" show-icon
        title="清理不可恢复，请确认保留期与范围；清理动作会写入操作日志。" />
      <el-form label-width="110px" style="margin-top: 12px">
        <el-form-item label="范围">
          <el-select v-model="cleanup.kind" style="width: 180px">
            <el-option label="全部日志" value="all" />
            <el-option label="异常日志" value="error" />
            <el-option label="操作日志" value="operation" />
            <el-option label="登录日志" value="login" />
          </el-select>
        </el-form-item>
        <el-form-item label="保留最近">
          <el-input-number v-model="cleanup.days" :min="1" :max="3650" />
          <span class="cleanup-hint">天（早于该时间的日志将被删除）</span>
        </el-form-item>
        <el-form-item label="确认输入">
          <el-input v-model="cleanup.confirmText" placeholder="输入 CLEAN 以确认" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="cleanupVisible = false">取消</el-button>
        <el-button type="danger" :loading="cleaning" @click="runCleanup">确认清理</el-button>
      </template>
    </el-dialog>
  </div>
  <el-empty v-else description="当前账号没有日志查看权限（logs.view）" />
</template>

<style scoped>
.log-center { display: flex; flex-direction: column; gap: 10px; }
.log-header { display: flex; align-items: flex-start; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
.log-subtitle { color: #94a3b8; font-size: 12px; margin-top: 2px; }
.log-actions { display: flex; gap: 8px; flex-wrap: wrap; }
.stat-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(140px, 1fr)); gap: 8px; }
.stat-card { border: 1px solid rgba(148, 163, 184, 0.18); border-radius: 8px; padding: 10px 12px; background: rgba(30, 41, 59, 0.35); }
.stat-value { font-size: 20px; font-weight: 600; }
.stat-label { color: #94a3b8; font-size: 12px; margin-top: 2px; }
.log-toolbar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.log-pager { display: flex; justify-content: flex-end; margin-top: 8px; }
.detail-block { margin-top: 12px; }
.detail-title { font-size: 12px; color: #94a3b8; margin-bottom: 4px; }
.detail-block pre { margin: 0; padding: 10px; border-radius: 6px; background: #0f172a; color: #cbd5e1; font-size: 12px; white-space: pre-wrap; word-break: break-all; max-height: 260px; overflow: auto; }
.detail-block pre.stack { max-height: 360px; }
.cleanup-hint { margin-left: 8px; color: #94a3b8; font-size: 12px; }
</style>
