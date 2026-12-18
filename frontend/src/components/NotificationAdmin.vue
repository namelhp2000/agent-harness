<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api } from '../api'
import { can } from '../auth'
import type { AdminRole, AdminUser, AnnouncementInput, NotificationItem } from '../types'
import ListPager from './ListPager.vue'
import DictTag from './DictTag.vue'

const props = defineProps<{ modelValue: boolean; inline?: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [boolean] }>()

const items = ref<NotificationItem[]>([])
const roles = ref<AdminRole[]>([])
const users = ref<AdminUser[]>([])
const loading = ref(false)
const error = ref('')
const statusFilter = ref('')
const keyword = ref('')
const page = ref(1)
const pageSize = ref(20)
const total = ref(0)
let loadSeq = 0

const dialogVisible = ref(false)
const saving = ref(false)
const editing = ref<NotificationItem | null>(null)
const formError = ref('')
const form = reactive({
  title: '',
  body: '',
  level: 'info' as 'info' | 'warning' | 'error',
  link: '',
  targetScope: 'all' as 'all' | 'role' | 'user',
  targetIds: [] as string[],
  status: 'draft' as 'draft' | 'published',
  publishAt: '',
  expiresAt: '',
  enabled: true,
})

const levelMeta: Record<string, { text: string; type: 'info' | 'success' | 'warning' | 'danger' }> = {
  info: { text: '提示', type: 'info' },
  warning: { text: '警告', type: 'warning' },
  error: { text: '错误', type: 'danger' },
}

const statusMeta: Record<string, { text: string; type: 'info' | 'success' | 'warning' }> = {
  draft: { text: '草稿', type: 'info' },
  published: { text: '已发布', type: 'success' },
}

const targetOptions = computed(() => form.targetScope === 'role'
  ? roles.value.map((role) => ({ value: role.id, label: `${role.displayName}（${role.name}）` }))
  : users.value.map((user) => ({ value: user.id, label: `${user.displayName || user.username}（${user.username}）` })))

watch(() => [props.modelValue, props.inline] as const, ([visible, inline]) => {
  if (visible || inline) void load()
})
onMounted(() => { if (props.modelValue || props.inline) void load() })

async function load() {
  const seq = ++loadSeq
  loading.value = true
  error.value = ''
  try {
    const result = await api.adminNotifications({
      status: statusFilter.value || undefined,
      keyword: keyword.value.trim() || undefined,
      page: page.value,
      pageSize: pageSize.value,
    })
    if (seq !== loadSeq) return
    items.value = result.items || []
    total.value = result.total || 0
    const pages = Math.max(1, Math.ceil(total.value / pageSize.value))
    if (items.value.length === 0 && total.value > 0 && page.value > pages) {
      page.value = pages
      await load()
    }
  } catch (caught) {
    if (seq === loadSeq) error.value = caught instanceof Error ? caught.message : String(caught)
  } finally {
    if (seq === loadSeq) loading.value = false
  }
}

async function loadTargets() {
  if (can('roles.view')) {
    try {
      roles.value = (await api.adminRoles()).roles
    } catch {
      roles.value = []
    }
  }
  if (can('users.view')) {
    try {
      users.value = (await api.adminUsers()).users
    } catch {
      users.value = []
    }
  }
}

function resetForm() {
  form.title = ''
  form.body = ''
  form.level = 'info'
  form.link = ''
  form.targetScope = 'all'
  form.targetIds = []
  form.status = 'draft'
  form.publishAt = ''
  form.expiresAt = ''
  form.enabled = true
  formError.value = ''
}

async function openCreate() {
  editing.value = null
  resetForm()
  form.status = 'published'
  dialogVisible.value = true
  await loadTargets()
}

async function openEdit(item: NotificationItem) {
  editing.value = item
  resetForm()
  form.title = item.title
  form.body = item.body
  form.level = item.level
  form.link = item.link || ''
  form.targetScope = item.targetScope
  form.targetIds = (item.targetValue || '').split(',').map((value) => value.trim()).filter(Boolean)
  form.status = item.status
  form.publishAt = toLocalInput(item.publishAt)
  form.expiresAt = toLocalInput(item.expiresAt || '')
  form.enabled = item.enabled
  dialogVisible.value = true
  await loadTargets()
}

function toLocalInput(value?: string | null) {
  if (!value) return ''
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return ''
  const pad = (num: number) => String(num).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`
}

function toIso(value: string) {
  if (!value) return null
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? null : date.toISOString()
}

function validate() {
  if (!form.title.trim()) return '请填写标题。'
  if (!form.body.trim()) return '请填写正文。'
  if (form.targetScope !== 'all' && !form.targetIds.length) return '请选择目标角色或用户。'
  if (form.expiresAt && form.publishAt && new Date(form.expiresAt) <= new Date(form.publishAt)) {
    return '过期时间必须晚于发布时间。'
  }
  const link = form.link.trim()
  if (link && !link.startsWith('/') && !/^https?:\/\//i.test(link)) {
    return '关联链接只允许站内路径（/ 开头）或 http(s) 地址。'
  }
  return ''
}

async function submit() {
  formError.value = validate()
  if (formError.value) return
  const payload: AnnouncementInput = {
    title: form.title.trim(),
    body: form.body.trim(),
    level: form.level,
    link: form.link.trim() || null,
    targetScope: form.targetScope,
    targetValue: form.targetScope === 'all' ? null : form.targetIds.join(','),
    status: form.status,
    publishAt: toIso(form.publishAt),
    expiresAt: toIso(form.expiresAt),
    enabled: form.enabled,
  }
  saving.value = true
  try {
    if (editing.value) {
      await api.updateAnnouncement(editing.value.id, payload)
      ElMessage.success('公告已更新')
    } else {
      await api.createAnnouncement(payload)
      ElMessage.success(payload.status === 'published' ? '公告已发布' : '草稿已保存')
    }
    dialogVisible.value = false
    await load()
  } catch (caught) {
    formError.value = caught instanceof Error ? caught.message : String(caught)
  } finally {
    saving.value = false
  }
}

async function publish(item: NotificationItem) {
  try {
    await api.publishAnnouncement(item.id)
    ElMessage.success('公告已发布')
    await load()
  } catch (caught) {
    ElMessage.error(caught instanceof Error ? caught.message : String(caught))
  }
}

async function unpublish(item: NotificationItem) {
  try {
    await api.unpublishAnnouncement(item.id)
    ElMessage.success('公告已下架为草稿')
    await load()
  } catch (caught) {
    ElMessage.error(caught instanceof Error ? caught.message : String(caught))
  }
}

async function remove(item: NotificationItem) {
  try {
    await ElMessageBox.confirm(`确定删除公告「${item.title}」？已读记录会一并清理。`, '删除公告', { type: 'warning' })
    await api.deleteAnnouncement(item.id)
    ElMessage.success('公告已删除')
    if (items.value.length === 1 && page.value > 1) page.value -= 1
    await load()
  } catch (caught) {
    if (caught !== 'cancel') ElMessage.error(caught instanceof Error ? caught.message : String(caught))
  }
}

function targetText(item: NotificationItem) {
  if (item.targetScope === 'all') return '全员'
  const ids = (item.targetValue || '').split(',').filter(Boolean)
  const names = item.targetScope === 'role'
    ? ids.map((id) => roles.value.find((role) => role.id === id)?.displayName || id)
    : ids.map((id) => {
        const user = users.value.find((row) => row.id === id)
        return user ? (user.displayName || user.username) : id
      })
  return `${item.targetScope === 'role' ? '角色' : '用户'}：${names.join('、')}`
}

function timeText(value?: string | null) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString('zh-CN')
}

function search() {
  page.value = 1
  void load()
}
</script>

<template>
  <section class="notice-admin">
    <div class="admin-head">
      <div>
        <h2>公告管理</h2>
        <p>发布站内公告，支持草稿、定时发布、过期时间与全员/角色/用户范围。</p>
      </div>
      <div class="admin-actions">
        <el-input v-model="keyword" size="small" clearable placeholder="搜索标题或正文" style="width: 200px" @keyup.enter="search" />
        <el-select v-model="statusFilter" size="small" clearable placeholder="全部状态" style="width: 120px" @change="search">
          <el-option label="草稿" value="draft" />
          <el-option label="已发布" value="published" />
        </el-select>
        <el-button size="small" :disabled="!can('notices.create')" type="primary" @click="openCreate">发布公告</el-button>
      </div>
    </div>

    <el-alert
      v-if="error" type="error" show-icon :closable="false" :title="`加载失败：${error}`"
      class="admin-error"
    >
      <el-button size="small" @click="load">重试</el-button>
    </el-alert>

    <el-table v-loading="loading" :data="items" size="small" empty-text="暂无公告" row-key="id">
      <el-table-column prop="title" label="标题" min-width="200">
        <template #default="{ row }">
          <div class="title-cell">
            <DictTag
              code="notification.level" :value="row.level"
              :fallback="levelMeta[row.level]?.text" :type="levelMeta[row.level]?.type || 'info'"
            />
            <b>{{ row.title }}</b>
          </div>
        </template>
      </el-table-column>
      <el-table-column label="状态" width="90">
        <template #default="{ row }">
          <DictTag
            code="notice.status" :value="row.status"
            :fallback="statusMeta[row.status]?.text" :type="statusMeta[row.status]?.type || 'info'"
          />
        </template>
      </el-table-column>
      <el-table-column label="目标范围" min-width="150">
        <template #default="{ row }">{{ targetText(row) }}</template>
      </el-table-column>
      <el-table-column label="发布时间" width="165">
        <template #default="{ row }">{{ timeText(row.publishAt) }}</template>
      </el-table-column>
      <el-table-column label="过期时间" width="165">
        <template #default="{ row }">{{ timeText(row.expiresAt) }}</template>
      </el-table-column>
      <el-table-column label="启用" width="70">
        <template #default="{ row }">
          <el-tag size="small" :type="row.enabled ? 'success' : 'info'">{{ row.enabled ? '是' : '否' }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="操作" width="210" fixed="right">
        <template #default="{ row }">
          <el-button text size="small" :disabled="!can('notices.edit')" @click="openEdit(row)">编辑</el-button>
          <el-button
            v-if="row.status === 'draft'" text size="small" type="success"
            :disabled="!can('notices.edit')" @click="publish(row)"
          >发布</el-button>
          <el-button
            v-else text size="small" :disabled="!can('notices.edit')" @click="unpublish(row)"
          >下架</el-button>
          <el-button text size="small" type="danger" :disabled="!can('notices.delete')" @click="remove(row)">删除</el-button>
        </template>
      </el-table-column>
    </el-table>

    <ListPager
      v-model:page="page" v-model:page-size="pageSize" :total="total"
      :page-sizes="[10, 20, 50]" :disabled="loading" @change="load"
    />

    <el-dialog
      v-model="dialogVisible" :title="editing ? '编辑公告' : '发布公告'"
      width="min(680px, 94vw)" append-to-body destroy-on-close
    >
      <div class="notice-form">
        <label class="form-row">
          <span>标题</span>
          <el-input v-model="form.title" maxlength="200" show-word-limit placeholder="例如：系统维护窗口通知" />
        </label>
        <label class="form-row">
          <span>正文</span>
          <el-input
            v-model="form.body" type="textarea" :autosize="{ minRows: 4, maxRows: 10 }"
            maxlength="8000" show-word-limit placeholder="纯文本展示，不会渲染 HTML"
          />
        </label>
        <div class="form-grid">
          <label class="form-row">
            <span>级别</span>
            <el-select v-model="form.level">
              <el-option label="提示" value="info" />
              <el-option label="警告" value="warning" />
              <el-option label="错误" value="error" />
            </el-select>
          </label>
          <label class="form-row">
            <span>状态</span>
            <el-select v-model="form.status">
              <el-option label="草稿" value="draft" />
              <el-option label="已发布" value="published" />
            </el-select>
          </label>
        </div>
        <div class="form-grid">
          <label class="form-row">
            <span>目标范围</span>
            <el-select v-model="form.targetScope" @change="form.targetIds = []">
              <el-option label="全员" value="all" />
              <el-option label="按角色" value="role" />
              <el-option label="按用户" value="user" />
            </el-select>
          </label>
          <label v-if="form.targetScope !== 'all'" class="form-row">
            <span>{{ form.targetScope === 'role' ? '目标角色' : '目标用户' }}</span>
            <el-select v-model="form.targetIds" multiple filterable collapse-tags>
              <el-option v-for="option in targetOptions" :key="option.value" :label="option.label" :value="option.value" />
            </el-select>
          </label>
        </div>
        <label class="form-row">
          <span>关联链接（可选）</span>
          <el-input v-model="form.link" placeholder="/chat 或 https://example.com" />
        </label>
        <div class="form-grid">
          <label class="form-row">
            <span>发布时间</span>
            <el-input v-model="form.publishAt" type="datetime-local" />
          </label>
          <label class="form-row">
            <span>过期时间（可选）</span>
            <el-input v-model="form.expiresAt" type="datetime-local" />
          </label>
        </div>
        <label class="form-row inline-row">
          <span>启用</span>
          <el-switch v-model="form.enabled" />
          <small>关闭后对所有用户隐藏，可在列表中重新启用。</small>
        </label>
        <el-alert v-if="formError" type="error" :closable="false" show-icon :title="formError" />
      </div>
      <template #footer>
        <el-button @click="dialogVisible = false">取消</el-button>
        <el-button type="primary" :loading="saving" @click="submit">保存</el-button>
      </template>
    </el-dialog>
  </section>
</template>

<style scoped>
.notice-admin { padding: 18px 20px 32px; display: grid; gap: 12px; min-width: 0; }
.admin-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
.admin-head h2 { margin: 0; font-size: 16px; }
.admin-head p { margin: 4px 0 0; font-size: 12px; color: var(--muted, #94a3b8); }
.admin-actions { display: flex; gap: 8px; flex-wrap: wrap; }
.admin-error :deep(.el-alert__content) { display: grid; gap: 8px; }
.title-cell { display: flex; align-items: center; gap: 8px; min-width: 0; }
.title-cell b { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.admin-pager { display: flex; justify-content: flex-end; }
.notice-form { display: grid; gap: 12px; }
.form-row { display: grid; gap: 6px; font-size: 12px; color: var(--muted, #94a3b8); }
.form-row > span { font-weight: 600; color: var(--text, #e2e8f0); }
.form-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; }
.inline-row { grid-template-columns: auto auto 1fr; align-items: center; gap: 10px; }
.inline-row small { font-size: 11px; color: var(--muted, #64748b); }
@media (max-width: 720px) {
  .notice-admin { padding: 12px; }
  .admin-actions { width: 100%; }
  .admin-actions :deep(.el-input), .admin-actions :deep(.el-select) { flex: 1; width: auto !important; }
}
</style>
