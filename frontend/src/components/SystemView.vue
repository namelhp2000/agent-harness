<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox, ElDialog } from 'element-plus'
import { api, ApiError } from '../api'
import { can } from '../auth'
import type { AdminDatabase, AdminPlugins, AuthAuditEntry } from '../types'
import PermissionButton from './PermissionButton.vue'

const props = defineProps<{ modelValue: boolean; inline?: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [boolean] }>()

const loading = ref(false)
const acting = ref('')
const database = ref<AdminDatabase | null>(null)
const plugins = ref<AdminPlugins | null>(null)
const lastResult = ref('')
const auditEntries = ref<AuthAuditEntry[]>([])
const auditLoading = ref(false)
const auditCategory = ref('')
const auditAction = ref('')
const seed = ref<SeedStatus | null>(null)

interface SeedCategory {
  name: string
  inserted: number
  updated: number
  skipped: number
  deleted: number
  markedSystem: number
}
interface SeedReport {
  mode: string
  executed: boolean
  skippedReason?: string
  completedAt?: string
  durationMs: number
  inserted: number
  updated: number
  skipped: number
  deleted: number
  markedSystem: number
  categories: SeedCategory[]
}
interface SeedStatus {
  enabled: boolean
  mode: string
  lastRun: SeedReport | null
}

const dialogProps = computed(() => (props.inline ? {} : {
  modelValue: props.modelValue,
  'onUpdate:modelValue': (value: boolean) => emit('update:modelValue', value),
  title: '系统维护',
  width: 'min(900px, 94vw)',
  appendToBody: true,
}))

watch(() => props.modelValue, (visible) => { if (visible) void load() })
onMounted(() => { if (props.inline) void load() })

async function load() {
  loading.value = true
  try {
    const [db, plugin, seedStatus] = await Promise.allSettled([api.adminDatabase(), api.adminPlugins(), api.seedStatus()])
    database.value = db.status === 'fulfilled' ? db.value : null
    plugins.value = plugin.status === 'fulfilled' ? plugin.value : null
    seed.value = seedStatus.status === 'fulfilled' ? seedStatus.value : null
    if (can('system.audit')) await loadAudit()
  } finally {
    loading.value = false
  }
}

async function loadAudit() {
  auditLoading.value = true
  try {
    const result = await api.adminAudit({
      category: auditCategory.value || undefined,
      action: auditAction.value || undefined,
      limit: 200,
    })
    auditEntries.value = result.entries
  } catch (error) {
    ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
  } finally {
    auditLoading.value = false
  }
}

async function runSeed(mode: 'missing-only' | 'force') {
  try {
    if (mode === 'force') {
      const { value } = await ElMessageBox.prompt(
        '强制重置会把系统内置菜单/角色/模型/智能体/工具/MCP/技能/审批规则恢复为基线；' +
        '用户新增项会保留，但内置项的修改会丢失。请输入 RESEED 确认。',
        '强制重置种子',
        { inputPattern: /^RESEED$/i, inputErrorMessage: '请输入 RESEED' },
      )
      if (!value) return
    } else {
      await ElMessageBox.confirm(
        '只补齐缺失的系统内置数据，不会覆盖已有修改。是否继续？',
        '补齐种子',
        { type: 'info' },
      )
    }

    acting.value = mode === 'force' ? 'seed-force' : 'seed'
    const result = await api.reseed(mode, true, mode === 'force' ? 'RESEED' : undefined)
    const report = result.entity as SeedReport | undefined
    lastResult.value = report
      ? `${result.message}；新增 ${report.inserted}，更新 ${report.updated}，跳过 ${report.skipped}，删除 ${report.deleted}`
      : result.message || '种子已执行'
    ElMessage.success(lastResult.value)
    await load()
  } catch (error) {
    if (error !== 'cancel') {
      ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
    }
  } finally {
    acting.value = ''
  }
}

async function run(action: 'probe' | 'reload') {
  acting.value = action
  try {
    if (action === 'probe') {
      const result = await api.probeTransaction()
      lastResult.value = `事务自检：回滚生效=${result.rolledBack}，提交生效=${result.committed}`
      ElMessage.success('事务自检完成')
    } else {
      const result = await api.reload()
      lastResult.value = result.message || '配置已重新加载'
      ElMessage.success(lastResult.value)
    }
    await load()
  } catch (error) {
    ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
  } finally {
    acting.value = ''
  }
}
</script>

<template>
  <component :is="inline ? 'section' : ElDialog" v-bind="dialogProps" class="page-panel">
    <div v-if="inline" class="inline-page-head">
      <h2>系统维护</h2>
      <p>数据库诊断、事务自检、重载配置与重新导入；每个操作都需要独立的按钮权限。</p>
    </div>

    <div class="admin-toolbar">
      <div>
        <b>运行时与数据库</b>
        <span class="admin-sub">维护操作会重建运行时（工具、技能、MCP 与模型）。</span>
      </div>
      <div class="toolbar-actions">
        <el-button :loading="loading" @click="load">刷新</el-button>
        <PermissionButton code="system.database.probe" :loading="acting === 'probe'" @click="run('probe')">事务自检</PermissionButton>
        <PermissionButton code="system.reseed" :loading="acting === 'seed'" @click="runSeed('missing-only')">补齐种子</PermissionButton>
        <PermissionButton code="system.reseed" type="danger" plain :loading="acting === 'seed-force'" @click="runSeed('force')">强制重置种子</PermissionButton>
        <PermissionButton code="system.reload" type="primary" :loading="acting === 'reload'" @click="run('reload')">重载配置</PermissionButton>
      </div>
    </div>

    <el-alert v-if="lastResult" :title="lastResult" type="success" :closable="false" show-icon class="config-alert" />

    <el-descriptions v-if="database?.enabled" :column="2" border size="small">
      <el-descriptions-item label="数据库类型">{{ database.provider }}</el-descriptions-item>
      <el-descriptions-item label="schema 版本">v{{ database.schemaVersion }}</el-descriptions-item>
      <el-descriptions-item label="连接">{{ database.connection }}</el-descriptions-item>
      <el-descriptions-item label="文件">{{ database.path || '—' }}</el-descriptions-item>
    </el-descriptions>
    <el-alert v-else type="warning" :closable="false" show-icon title="数据库未启用，维护操作不可用。" class="config-alert" />

    <template v-if="seed">
      <div class="admin-toolbar" style="margin-top: 14px">
        <div>
          <b>种子数据</b>
          <span class="admin-sub">
            {{ seed.enabled ? `自动种子已启用（${seed.mode}）` : '自动种子已禁用' }}；
            missing-only 只补缺失，force 重置系统内置项并保留用户新增项。
          </span>
        </div>
      </div>
      <el-descriptions v-if="seed.lastRun" :column="4" border size="small">
        <el-descriptions-item label="模式">{{ seed.lastRun.mode }}</el-descriptions-item>
        <el-descriptions-item label="新增">{{ seed.lastRun.inserted }}</el-descriptions-item>
        <el-descriptions-item label="更新">{{ seed.lastRun.updated }}</el-descriptions-item>
        <el-descriptions-item label="跳过">{{ seed.lastRun.skipped }}</el-descriptions-item>
        <el-descriptions-item label="删除">{{ seed.lastRun.deleted }}</el-descriptions-item>
        <el-descriptions-item label="标记内置">{{ seed.lastRun.markedSystem }}</el-descriptions-item>
        <el-descriptions-item label="耗时">{{ seed.lastRun.durationMs }} ms</el-descriptions-item>
        <el-descriptions-item label="完成时间">{{ seed.lastRun.completedAt || '—' }}</el-descriptions-item>
      </el-descriptions>
      <el-table v-if="seed.lastRun?.categories?.length" :data="seed.lastRun.categories" size="small" class="config-table" style="margin-top: 12px">
        <el-table-column prop="name" label="类别" min-width="140" />
        <el-table-column prop="inserted" label="新增" width="90" align="right" />
        <el-table-column prop="updated" label="更新" width="90" align="right" />
        <el-table-column prop="skipped" label="跳过" width="90" align="right" />
        <el-table-column prop="deleted" label="删除" width="90" align="right" />
        <el-table-column prop="markedSystem" label="标记内置" width="110" align="right" />
      </el-table>
      <el-alert v-else type="info" :closable="false" show-icon title="尚无种子执行记录；启动或点击“补齐种子”后会生成。" class="config-alert" />
    </template>

    <el-table v-if="database?.enabled" :data="database.tables" size="small" class="config-table" style="margin-top: 12px">
      <el-table-column prop="table" label="表" min-width="180" />
      <el-table-column prop="entity" label="用途" min-width="140" />
      <el-table-column prop="count" label="行数" width="100" align="right" />
    </el-table>

    <div v-if="plugins" class="system-plugins">
      <div class="permission-title">扩展点</div>
      <div class="cap-tags">
        <span class="chip">插件 {{ plugins.plugins.length }}</span>
        <span class="chip">模型厂商 {{ plugins.modelProviders.length }}</span>
        <span class="chip">工具插件 {{ plugins.toolPlugins.length }}</span>
        <span class="chip">MCP 传输 {{ plugins.mcpTransports.length }}</span>
        <span class="chip">技能来源 {{ plugins.skillSources.length }}</span>
      </div>
    </div>

    <template v-if="can('system.audit')">
      <div class="permission-title">安全审计</div>
      <div class="audit-toolbar">
        <el-select v-model="auditCategory" size="small" clearable placeholder="全部类别" style="width: 130px">
          <el-option label="认证事件" value="auth" />
          <el-option label="权限变更" value="permission" />
        </el-select>
        <el-input v-model="auditAction" size="small" clearable placeholder="动作过滤，如 login / role" style="width: 220px" />
        <el-button size="small" :loading="auditLoading" @click="loadAudit">查询</el-button>
        <span class="admin-sub">登录、锁定、登出、刷新、改密与角色/菜单/授权变更都会留痕。</span>
      </div>
      <el-table v-loading="auditLoading" :data="auditEntries" size="small" max-height="360">
        <el-table-column label="时间" width="165">
          <template #default="{ row }">{{ new Date(row.at).toLocaleString() }}</template>
        </el-table-column>
        <el-table-column label="类别" width="90">
          <template #default="{ row }">
            <el-tag size="small" :type="row.category === 'auth' ? 'success' : 'warning'" effect="plain">
              {{ row.category === 'auth' ? '认证' : '权限' }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column prop="action" label="动作" width="150" />
        <el-table-column label="结果" width="80">
          <template #default="{ row }">
            <el-tag size="small" :type="row.success ? 'success' : 'danger'">{{ row.success ? '成功' : '失败' }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column label="用户" width="120">
          <template #default="{ row }">{{ row.username || '—' }}</template>
        </el-table-column>
        <el-table-column label="操作者" width="120">
          <template #default="{ row }">{{ row.actorName || '—' }}</template>
        </el-table-column>
        <el-table-column prop="detail" label="详情" min-width="220" show-overflow-tooltip />
        <el-table-column label="来源" width="120">
          <template #default="{ row }">{{ row.ip || '—' }}</template>
        </el-table-column>
      </el-table>
    </template>
  </component>
</template>

<style scoped>
.admin-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 12px; flex-wrap: wrap; }
.admin-sub { margin-left: 8px; font-size: 12px; color: var(--muted); }
.toolbar-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.permission-title { font-size: 12px; font-weight: 600; color: var(--muted); margin: 16px 0 6px; }
.system-plugins { margin-top: 8px; }
.audit-toolbar { display: flex; align-items: center; gap: 8px; margin-bottom: 8px; flex-wrap: wrap; }
</style>
