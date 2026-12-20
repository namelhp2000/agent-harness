<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { ElDialog, ElMessage, ElMessageBox } from 'element-plus'
import { ApiError, api } from '../api'
import { auth, changePassword, logoutAll } from '../auth'
import type { AuthLoginSession, MyApprovalRule } from '../types'

const props = defineProps<{ modelValue: boolean; inline?: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [boolean] }>()

const dialogProps = computed(() => (props.inline ? {} : {
  modelValue: props.modelValue,
  'onUpdate:modelValue': (value: boolean) => emit('update:modelValue', value),
  title: '个人中心',
  width: '620px',
  appendToBody: true,
}))

const form = reactive({ currentPassword: '', newPassword: '', confirmPassword: '' })
const loading = ref(false)
const sessions = ref<AuthLoginSession[]>([])
const sessionsLoading = ref(false)
const myRules = ref<MyApprovalRule[]>([])
const myRulesLoading = ref(false)

watch(() => props.modelValue, (visible) => { if (visible) void loadSessions() })
onMounted(() => { if (props.inline) void loadSessions() })

async function submit() {
  if (!form.currentPassword || !form.newPassword) {
    ElMessage.warning('请填写当前密码与新密码')
    return
  }
  if (form.newPassword !== form.confirmPassword) {
    ElMessage.warning('两次输入的新密码不一致')
    return
  }
  loading.value = true
  try {
    await changePassword(form.currentPassword, form.newPassword)
    form.currentPassword = ''
    form.newPassword = ''
    form.confirmPassword = ''
    ElMessage.success('密码已修改，其他设备上的旧令牌已失效')
    emit('update:modelValue', false)
    await loadSessions()
  } catch (error) {
    ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
  } finally {
    loading.value = false
  }
}

async function loadSessions() {
  if (!auth.token) return
  sessionsLoading.value = true
  try {
    const result = await api.authSessions()
    sessions.value = result.sessions
  } catch {
    sessions.value = []
  } finally {
    sessionsLoading.value = false
  }
  await loadMyRules()
}

async function loadMyRules() {
  if (!auth.token) return
  myRulesLoading.value = true
  try {
    const result = await api.myApprovalRules()
    myRules.value = result.rules
  } catch {
    myRules.value = []
  } finally {
    myRulesLoading.value = false
  }
}

async function revokeMyRule(rule: MyApprovalRule) {
  try {
    await ElMessageBox.confirm(
      '撤销后该规则立即失效，后续同类工具调用会重新弹出审批。',
      '撤销我的审批规则',
      { type: 'warning' })
    await api.revokeMyApprovalRule(rule.id)
    ElMessage.success('审批规则已撤销')
    await loadMyRules()
  } catch (error) {
    if (error !== 'cancel') {
      ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
    }
  }
}

async function revoke(session: AuthLoginSession) {
  try {
    await ElMessageBox.confirm('撤销后该设备的访问令牌与刷新令牌立即失效。', '撤销登录会话', { type: 'warning' })
    await api.revokeAuthSession(session.id)
    ElMessage.success('会话已撤销')
    await loadSessions()
  } catch (error) {
    if (error !== 'cancel') {
      ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
    }
  }
}

async function revokeAll() {
  try {
    await ElMessageBox.confirm('将撤销当前账号的全部登录会话，包括本机，需要重新登录。', '登出全部设备', { type: 'warning' })
    const revoked = await logoutAll()
    ElMessage.success(`已撤销 ${revoked} 个登录会话，请重新登录`)
  } catch (error) {
    if (error !== 'cancel') {
      ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
    }
  }
}
</script>

<template>
  <component :is="inline ? 'section' : ElDialog" v-bind="dialogProps" :class="inline ? 'page-panel' : ''">
    <div v-if="inline" class="inline-page-head">
      <h2>个人中心</h2>
      <p>查看账号资料、登录会话与角色；修改密码后其他设备上的会话立即失效。</p>
    </div>
    <div class="profile-grid">
      <span>用户名</span><b>{{ auth.user?.username }}</b>
      <span>显示名</span><b>{{ auth.user?.displayName }}</b>
      <span>角色</span><b>{{ auth.user?.roles.join('、') || '—' }}</b>
      <span>数据范围</span>
      <b>{{ auth.dataScope === 'all' ? '全部会话' : '仅本人会话' }}</b>
      <span>权限</span><b>{{ auth.permissions.length }} 项</b>
    </div>

    <el-divider content-position="left">登录会话</el-divider>
    <div class="session-toolbar">
      <span class="admin-sub">刷新令牌每次使用后轮换；撤销或登出全部后旧令牌立即失效。</span>
      <div>
        <el-button size="small" :loading="sessionsLoading" @click="loadSessions">刷新</el-button>
        <el-button size="small" type="danger" plain @click="revokeAll">登出全部设备</el-button>
      </div>
    </div>
    <el-table v-loading="sessionsLoading" :data="sessions" size="small" max-height="220">
      <el-table-column label="来源" width="150">
        <template #default="{ row }">
          <span>{{ row.ip || '本地' }}</span>
          <el-tag v-if="row.current" size="small" type="success" style="margin-left: 6px">本机</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="客户端" min-width="180" show-overflow-tooltip>
        <template #default="{ row }">{{ row.userAgent || '—' }}</template>
      </el-table-column>
      <el-table-column label="最近活跃" width="170">
        <template #default="{ row }">{{ new Date(row.lastSeenAt).toLocaleString() }}</template>
      </el-table-column>
      <el-table-column label="到期" width="170">
        <template #default="{ row }">{{ new Date(row.expiresAt).toLocaleString() }}</template>
      </el-table-column>
      <el-table-column label="操作" width="90" align="right">
        <template #default="{ row }">
          <el-button v-if="!row.current" text type="danger" size="small" @click="revoke(row)">撤销</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-divider content-position="left">我的审批规则</el-divider>
    <div class="session-toolbar">
      <span class="admin-sub">这里只显示你自己触发的会话/档案规则；全局规则需管理员在审批管理中撤销。</span>
      <el-button size="small" :loading="myRulesLoading" @click="loadMyRules">刷新</el-button>
    </div>
    <el-table v-loading="myRulesLoading" :data="myRules" size="small" max-height="200" empty-text="暂无自助审批规则">
      <el-table-column label="工具/分类" min-width="160">
        <template #default="{ row }">{{ row.tool || row.category || '—' }}</template>
      </el-table-column>
      <el-table-column label="决定" width="80">
        <template #default="{ row }">
          <el-tag size="small" :type="row.decision === 'allow' ? 'success' : 'danger'">
            {{ row.decision === 'allow' ? '允许' : '拒绝' }}
          </el-tag>
        </template>
      </el-table-column>
      <el-table-column label="作用域" width="150" show-overflow-tooltip>
        <template #default="{ row }">{{ row.scope }}<span v-if="row.scopeId"> · {{ row.scopeId }}</span></template>
      </el-table-column>
      <el-table-column label="过期" width="170">
        <template #default="{ row }">{{ row.expiresAt ? new Date(row.expiresAt).toLocaleString() : '永久' }}</template>
      </el-table-column>
      <el-table-column label="操作" width="80" align="right">
        <template #default="{ row }">
          <el-button v-if="row.scope !== 'global'" text type="danger" size="small" @click="revokeMyRule(row)">撤销</el-button>
        </template>
      </el-table-column>
    </el-table>

    <el-divider content-position="left">修改密码</el-divider>
    <el-form label-width="90px">
      <el-form-item label="当前密码"><el-input v-model="form.currentPassword" type="password" show-password /></el-form-item>
      <el-form-item label="新密码">
        <el-input v-model="form.newPassword" type="password" show-password placeholder="至少 8 位，含大小写字母与数字，且不复用最近 3 次密码" />
      </el-form-item>
      <el-form-item label="确认密码"><el-input v-model="form.confirmPassword" type="password" show-password /></el-form-item>
    </el-form>
    <div class="profile-actions">
      <el-button v-if="!inline" @click="emit('update:modelValue', false)">关闭</el-button>
      <el-button type="primary" :loading="loading" @click="submit">修改密码</el-button>
    </div>
  </component>
</template>

<style scoped>
.profile-grid { display: grid; grid-template-columns: 90px 1fr; gap: 8px 12px; font-size: 13px; max-width: 520px; }
.profile-grid span { color: var(--muted); }
.profile-actions { display: flex; justify-content: flex-end; gap: 8px; margin-top: 4px; }
.session-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 8px; margin-bottom: 8px; flex-wrap: wrap; }
.admin-sub { font-size: 12px; color: var(--muted); }
</style>
