<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox, ElDialog } from 'element-plus'
import { api, ApiError } from '../api'
import { can } from '../auth'
import type { AdminDatabase, AdminPlugins, AdminSandbox, AuthAuditEntry } from '../types'
import type { MultiInstanceSnapshot } from '../api'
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
const sandbox = ref<AdminSandbox | null>(null)
const multiInstance = ref<MultiInstanceSnapshot | null>(null)
const sandboxForm = reactive({
  implementation: 'process',
  customProvider: '',
  workspaceRoot: '',
  environmentWhitelist: '',
  maxStdoutChars: 200000,
  maxStderrChars: 200000,
  defaultTimeoutSeconds: 60,
  maxTimeoutSeconds: 600,
})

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
    const [db, plugin, seedStatus, sandboxStatus, multi] = await Promise.allSettled([
      api.adminDatabase(), api.adminPlugins(), api.seedStatus(), api.sandbox(), api.adminMultiInstance(),
    ])
    database.value = db.status === 'fulfilled' ? db.value : null
    plugins.value = plugin.status === 'fulfilled' ? plugin.value : null
    seed.value = seedStatus.status === 'fulfilled' ? seedStatus.value : null
    sandbox.value = sandboxStatus.status === 'fulfilled' ? sandboxStatus.value : null
    multiInstance.value = multi.status === 'fulfilled' ? multi.value : null
    if (sandbox.value) fillSandboxForm(sandbox.value)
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
function fillSandboxForm(value: AdminSandbox) {
  sandboxForm.implementation = value.config.implementation
  sandboxForm.customProvider = value.config.customProvider
  sandboxForm.workspaceRoot = value.config.workspaceRoot
  sandboxForm.environmentWhitelist = value.config.environmentWhitelist.join('\n')
  sandboxForm.maxStdoutChars = value.config.maxStdoutChars
  sandboxForm.maxStderrChars = value.config.maxStderrChars
  sandboxForm.defaultTimeoutSeconds = value.config.defaultTimeoutSeconds
  sandboxForm.maxTimeoutSeconds = value.config.maxTimeoutSeconds
}

async function saveSandbox(confirmText?: string) {
  acting.value = 'sandbox'
  try {
    const result = await api.updateSandbox({
      implementation: sandboxForm.implementation,
      customProvider: sandboxForm.customProvider,
      workspaceRoot: sandboxForm.workspaceRoot,
      environmentWhitelist: sandboxForm.environmentWhitelist
        .split(/[\n,]/)
        .map((item) => item.trim())
        .filter((item) => item.length > 0),
      maxStdoutChars: sandboxForm.maxStdoutChars,
      maxStderrChars: sandboxForm.maxStderrChars,
      defaultTimeoutSeconds: sandboxForm.defaultTimeoutSeconds,
      maxTimeoutSeconds: sandboxForm.maxTimeoutSeconds,
      confirm: Boolean(confirmText),
      confirmText: confirmText || null,
    })
    ElMessage.success(result.message || '沙箱配置已保存并热生效')
    await load()
  } catch (error) {
    if (error instanceof ApiError && (error.code === 'confirm_required' || error.code === 'confirm_text_required')) {
      try {
        const { value } = await ElMessageBox.prompt(
          '该沙箱配置属于危险变更（仓库外根目录 / 敏感环境变量 / 超大限额 / 自定义实现）。请输入 SANDBOX 确认。',
          '危险配置二次确认',
          { inputPattern: /^SANDBOX$/i, inputErrorMessage: '请输入 SANDBOX' },
        )
        if (value) await saveSandbox(value)
      } catch {
        // 用户取消确认：保持原配置。
      }
    } else {
      ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
    }
  } finally {
    acting.value = ''
  }
}

async function resetSandbox() {
  try {
    await ElMessageBox.confirm('恢复为 appsettings 中的沙箱默认值（删除数据库覆盖），是否继续？', '恢复默认沙箱', {
      type: 'warning',
    })
    acting.value = 'sandbox-reset'
    const result = await api.resetSandbox()
    ElMessage.success(result.applied === false ? '已恢复默认，但运行期应用失败' : '沙箱配置已恢复默认')
    await load()
  } catch (error) {
    if (error !== 'cancel' && error !== 'close') {
      ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
    }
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

    <template v-if="multiInstance?.enabled">
      <div class="admin-toolbar" style="margin-top: 14px">
        <div>
          <b>多实例写入</b>
          <span class="admin-sub">
            实例心跳、后台任务租约、事件序号冲突与写治理指标（当前实例 {{ multiInstance.instance?.id }}）。
          </span>
        </div>
      </div>
      <el-descriptions :column="3" border size="small">
        <el-descriptions-item label="数据库">{{ multiInstance.provider }}{{ multiInstance.sqlite ? '（单写者）' : '' }}</el-descriptions-item>
        <el-descriptions-item label="活跃实例">{{ multiInstance.instances?.filter(i => i.alive).length ?? 0 }} / {{ multiInstance.instances?.length ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="配置版本">v{{ multiInstance.integrity?.configVersion }}</el-descriptions-item>
        <el-descriptions-item label="重复事件序号">
          <el-tag :type="multiInstance.integrity?.duplicateSessionSeq ? 'danger' : 'success'" size="small">
            {{ multiInstance.integrity?.duplicateSessionSeq ?? 0 }}
          </el-tag>
        </el-descriptions-item>
        <el-descriptions-item label="重复告警键">{{ multiInstance.integrity?.duplicateNotificationDedup ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="过期租约">{{ multiInstance.backgroundTasks?.expiredLeases ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="后台任务">{{ Object.entries(multiInstance.backgroundTasks?.byStatus || {}).map(([k, v]) => `${k}:${v}`).join('  ') || '—' }}</el-descriptions-item>
        <el-descriptions-item label="配置冲突">{{ multiInstance.counters?.['config.version.conflict'] ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="事件序号冲突">{{ multiInstance.counters?.['session.seq.conflict'] ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="DB 重试">{{ multiInstance.counters?.['db.retry'] ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="锁等待">{{ multiInstance.counters?.['db.lock.wait'] ?? 0 }}</el-descriptions-item>
        <el-descriptions-item label="租约回收">{{ multiInstance.counters?.['background.lease.reclaim'] ?? 0 }}</el-descriptions-item>
      </el-descriptions>
    </template>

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

    <div class="admin-toolbar" style="margin-top: 14px">
      <div>
        <b>工具沙箱</b>
        <span class="admin-sub">
          进程级受控实现或插件注册的自定义实现；保存前校验路径与限额，保存后热生效并记录操作日志。
        </span>
      </div>
      <div class="toolbar-actions">
        <el-tag size="small" effect="plain" :type="sandbox?.source === 'database' ? 'warning' : 'info'">
          {{ sandbox?.source === 'database' ? '数据库覆盖' : 'appsettings 默认' }}
        </el-tag>
        <PermissionButton code="tools.edit" type="primary" :loading="acting === 'sandbox'" @click="saveSandbox()">
          保存沙箱配置
        </PermissionButton>
        <PermissionButton code="tools.edit" plain :loading="acting === 'sandbox-reset'" @click="resetSandbox">
          恢复默认
        </PermissionButton>
      </div>
    </div>

    <el-alert
      v-if="sandbox?.config.dangerous"
      type="warning"
      :closable="false"
      show-icon
      title="当前配置属于危险变更：保存时需要二次确认（confirmText=SANDBOX）。"
      class="config-alert"
    />

    <el-form v-if="sandbox" label-width="150px" size="small" class="sandbox-form">
      <el-form-item label="沙箱实现">
        <el-select v-model="sandboxForm.implementation" :disabled="!can('tools.edit')" style="width: 220px">
          <el-option
            v-for="name in sandbox.config.availableImplementations"
            :key="name"
            :label="name === 'process' ? 'process（进程级受控）' : name + '（自定义）'"
            :value="name"
          />
        </el-select>
        <span class="admin-sub">默认 process；自定义实现需插件注册后才会出现在这里。</span>
      </el-form-item>
      <el-form-item v-if="sandboxForm.implementation === 'custom'" label="自定义实现名">
        <el-input v-model="sandboxForm.customProvider" :disabled="!can('tools.edit')" style="width: 320px" />
      </el-form-item>
      <el-form-item label="工作区根目录">
        <el-input v-model="sandboxForm.workspaceRoot" :disabled="!can('tools.edit')" style="width: 420px" />
        <span class="admin-sub">仓库外路径属于危险配置，需要二次确认。</span>
      </el-form-item>
      <el-form-item label="环境变量白名单">
        <el-input
          v-model="sandboxForm.environmentWhitelist"
          type="textarea"
          :rows="3"
          :disabled="!can('tools.edit')"
          placeholder="每行一个变量名；留空使用内置白名单"
        />
      </el-form-item>
      <el-form-item label="stdout / stderr 上限">
        <el-input-number v-model="sandboxForm.maxStdoutChars" :min="1024" :max="10000000" :step="1024" :disabled="!can('tools.edit')" />
        <span class="admin-sub" style="margin: 0 8px">/</span>
        <el-input-number v-model="sandboxForm.maxStderrChars" :min="1024" :max="10000000" :step="1024" :disabled="!can('tools.edit')" />
        <span class="admin-sub">字符</span>
      </el-form-item>
      <el-form-item label="默认 / 最大超时">
        <el-input-number v-model="sandboxForm.defaultTimeoutSeconds" :min="1" :max="3600" :disabled="!can('tools.edit')" />
        <span class="admin-sub" style="margin: 0 8px">/</span>
        <el-input-number v-model="sandboxForm.maxTimeoutSeconds" :min="1" :max="3600" :disabled="!can('tools.edit')" />
        <span class="admin-sub">秒</span>
      </el-form-item>
    </el-form>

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
