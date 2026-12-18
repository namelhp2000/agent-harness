<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, watch } from 'vue'
import { ElDialog, ElMessage, ElMessageBox } from 'element-plus'
import { api, ApiError } from '../api'
import { refreshMe } from '../auth'
import type { AdminRole, AdminUser, MenuNode } from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'

const props = defineProps<{ modelValue: boolean; inline?: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [boolean]; changed: [] }>()

const dialogProps = computed(() => (props.inline ? {} : {
  modelValue: props.modelValue,
  'onUpdate:modelValue': (value: boolean) => emit('update:modelValue', value),
  title: '用户管理',
  width: 'min(1000px, 94vw)',
  appendToBody: true,
}))

const users = ref<AdminUser[]>([])
const roles = ref<AdminRole[]>([])
const loading = ref(false)
const page = ref(1)
const pageSize = ref(20)
const total = ref(0)
const keyword = ref('')
let loadSeq = 0
const createVisible = ref(false)
const editVisible = ref(false)
const resetVisible = ref(false)
const editing = ref<AdminUser | null>(null)
const createForm = reactive({ username: '', displayName: '', password: '', roleIds: [] as string[], mustChangePassword: true })
const editForm = reactive({ displayName: '', enabled: true, roleIds: [] as string[] })
const resetForm = reactive({ newPassword: '' })

const effectiveVisible = ref(false)
const effectiveLoading = ref(false)
const effective = ref<{ permissions: string[]; menuTree: MenuNode[] } | null>(null)
const effectiveUser = ref<AdminUser | null>(null)
const grantsVisible = ref(false)
const grantsLoading = ref(false)
const grantsSaving = ref(false)
const grantUser = ref<AdminUser | null>(null)
const menuTree = ref<MenuNode[]>([])
const allowTreeRef = ref<any>(null)
const denyTreeRef = ref<any>(null)
const treeProps = { label: 'name', children: 'children' }

watch(() => [props.modelValue, props.inline] as const, ([visible, inline]) => { if (visible || inline) void load() })
onMounted(() => { if (props.modelValue || props.inline) void load() })

async function load() {
  const seq = ++loadSeq
  loading.value = true
  try {
    const [userResult, roleResult] = await Promise.all([
      api.adminUsers({ page: page.value, pageSize: pageSize.value, keyword: keyword.value }),
      api.adminRoles(),
    ])
    if (seq !== loadSeq) return
    users.value = userResult.users
    total.value = userResult.total ?? userResult.users.length
    roles.value = roleResult.roles
    const pages = Math.max(1, Math.ceil(total.value / pageSize.value))
    if (users.value.length === 0 && total.value > 0 && page.value > pages) {
      page.value = pages
      await load()
    }
  } catch (error) {
    if (seq === loadSeq) fail(error)
  } finally {
    if (seq === loadSeq) loading.value = false
  }
}

function search() {
  page.value = 1
  void load()
}

function roleNames(user: AdminUser) {
  return user.roleIds.map((id) => roles.value.find((role) => role.id === id)?.displayName || id).join('、') || '—'
}

function openCreate() {
  createForm.username = ''
  createForm.displayName = ''
  createForm.password = ''
  createForm.roleIds = roles.value.filter((role) => role.name === 'viewer').map((role) => role.id)
  createForm.mustChangePassword = true
  createVisible.value = true
}

async function submitCreate() {
  try {
    const result = await api.createUser({ ...createForm, password: createForm.password || null })
    createVisible.value = false
    if (result.temporaryPassword) {
      await ElMessageBox.alert(`临时密码：${result.temporaryPassword}`, '用户已创建', { confirmButtonText: '我已记录' })
    } else {
      ElMessage.success('用户已创建')
    }
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  }
}

function openEdit(user: AdminUser) {
  editing.value = user
  editForm.displayName = user.displayName
  editForm.enabled = user.enabled
  editForm.roleIds = [...user.roleIds]
  editVisible.value = true
}

async function submitEdit() {
  if (!editing.value) return
  try {
    await api.updateUser(editing.value.id, editForm)
    editVisible.value = false
    ElMessage.success('用户已更新')
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  }
}

function openReset(user: AdminUser) {
  editing.value = user
  resetForm.newPassword = ''
  resetVisible.value = true
}

async function submitReset() {
  if (!editing.value) return
  try {
    const result = await api.resetUserPassword(editing.value.id, resetForm.newPassword || undefined)
    resetVisible.value = false
    await ElMessageBox.alert(`新临时密码：${result.temporaryPassword}`, '密码已重置', { confirmButtonText: '我已记录' })
    await load()
  } catch (error) {
    fail(error)
  }
}

async function toggleEnabled(user: AdminUser) {
  try {
    await api.toggleUser(user.id, !user.enabled)
    ElMessage.success(user.enabled ? '已禁用' : '已启用')
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  }
}

/** 有效权限：角色合并 + 用户级 allow/deny 之后真正生效的菜单与按钮。 */
async function showEffective(user: AdminUser) {
  effectiveVisible.value = true
  effectiveLoading.value = true
  effectiveUser.value = user
  effective.value = null
  try {
    const result = await api.userEffective(user.id)
    effective.value = { permissions: result.permissions, menuTree: result.menuTree }
  } catch (error) {
    fail(error)
    effectiveVisible.value = false
  } finally {
    effectiveLoading.value = false
  }
}

async function openGrants(user: AdminUser) {
  grantUser.value = user
  grantsVisible.value = true
  grantsLoading.value = true
  try {
    const [menus, grants] = await Promise.all([api.adminMenus(), api.userGrants(user.id)])
    menuTree.value = menus.tree
    await nextTick()
    allowTreeRef.value?.setCheckedKeys(grants.allow)
    denyTreeRef.value?.setCheckedKeys(grants.deny)
  } catch (error) {
    fail(error)
    grantsVisible.value = false
  } finally {
    grantsLoading.value = false
  }
}

async function saveGrants() {
  if (!grantUser.value) return
  const allow: string[] = allowTreeRef.value?.getCheckedKeys() || []
  const deny: string[] = denyTreeRef.value?.getCheckedKeys() || []
  grantsSaving.value = true
  try {
    await api.updateUserGrants(grantUser.value.id, allow, deny)
    ElMessage.success('用户级授权已保存')
    grantsVisible.value = false
    await refreshMe()
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  } finally {
    grantsSaving.value = false
  }
}

function fail(error: unknown) {
  ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
}
</script>

<template>
  <component :is="inline ? 'section' : ElDialog" v-bind="dialogProps" :class="inline ? 'page-panel' : ''">
    <div v-if="inline" class="inline-page-head">
      <h2>用户管理</h2>
      <p>本地账号使用 PBKDF2 加盐哈希；重置密码后会强制下次登录改密。</p>
    </div>

    <div class="admin-toolbar">
      <div>
        <b>本地账号</b>
        <span class="admin-sub">密码使用 PBKDF2 加盐哈希；重置后强制下次登录改密。</span>
      </div>
      <div class="toolbar-actions">
        <el-input
          v-model="keyword" size="small" clearable placeholder="搜索用户名 / 显示名"
          style="width: 220px" @keyup.enter="search" @clear="search"
        />
        <el-button size="small" @click="search">查询</el-button>
        <PermissionButton code="users.create" type="primary" @click="openCreate">新建用户</PermissionButton>
      </div>
    </div>

    <el-table v-loading="loading" :data="users" size="small" height="480">
      <el-table-column prop="username" label="用户名" width="130" />
      <el-table-column prop="displayName" label="显示名" width="130" />
      <el-table-column label="角色" min-width="170">
        <template #default="{ row }">{{ roleNames(row) }}</template>
      </el-table-column>
      <el-table-column label="状态" width="170">
        <template #default="{ row }">
          <el-tag size="small" :type="row.enabled ? 'success' : 'info'">{{ row.enabled ? '启用' : '禁用' }}</el-tag>
          <el-tag v-if="row.mustChangePassword" size="small" type="warning" style="margin-left: 4px">待改密</el-tag>
          <el-tag v-if="row.lockedOut" size="small" type="danger" style="margin-left: 4px">锁定</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="数据范围" width="90">
        <template #default="{ row }">{{ row.dataScope === 'self' ? '仅本人' : '全部' }}</template>
      </el-table-column>
      <el-table-column label="最近登录" width="160">
        <template #default="{ row }">{{ row.lastLoginAt ? new Date(row.lastLoginAt).toLocaleString() : '—' }}</template>
      </el-table-column>
      <el-table-column label="操作" width="400" fixed="right">
        <template #default="{ row }">
          <PermissionButton code="users.view" text type="primary" @click="showEffective(row)">有效权限</PermissionButton>
          <PermissionButton code="users.grant" text type="primary" @click="openGrants(row)">直接授权</PermissionButton>
          <PermissionButton code="users.edit" text type="primary" @click="openEdit(row)">编辑</PermissionButton>
          <PermissionButton code="users.reset" text @click="openReset(row)">重置密码</PermissionButton>
          <PermissionButton code="users.toggle" text :type="row.enabled ? 'danger' : 'success'" @click="toggleEnabled(row)">
            {{ row.enabled ? '禁用' : '启用' }}
          </PermissionButton>
        </template>
      </el-table-column>
    </el-table>
    <ListPager
      v-model:page="page" v-model:page-size="pageSize" :total="total"
      :page-sizes="[10, 20, 50, 100]" :disabled="loading" @change="load"
    />

    <el-dialog v-model="createVisible" title="新建用户" width="440px" append-to-body>
      <el-form label-width="90px">
        <el-form-item label="用户名" required><el-input v-model="createForm.username" placeholder="3-32 位字母/数字/_.-" /></el-form-item>
        <el-form-item label="显示名"><el-input v-model="createForm.displayName" /></el-form-item>
        <el-form-item label="初始密码"><el-input v-model="createForm.password" type="password" show-password placeholder="留空自动生成" /></el-form-item>
        <el-form-item label="角色">
          <el-select v-model="createForm.roleIds" multiple style="width: 100%">
            <el-option
              v-for="role in roles" :key="role.id"
              :label="`${role.displayName}${role.enabled ? '' : '（已禁用）'}`" :value="role.id"
            />
          </el-select>
        </el-form-item>
        <el-form-item label="首次改密"><el-switch v-model="createForm.mustChangePassword" /></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="createVisible = false">取消</el-button>
        <PermissionButton code="users.create" type="primary" @click="submitCreate">创建</PermissionButton>
      </template>
    </el-dialog>

    <el-dialog v-model="editVisible" title="编辑用户" width="440px" append-to-body>
      <el-form label-width="90px">
        <el-form-item label="用户名"><el-input :model-value="editing?.username" disabled /></el-form-item>
        <el-form-item label="显示名"><el-input v-model="editForm.displayName" /></el-form-item>
        <el-form-item label="启用"><el-switch v-model="editForm.enabled" /></el-form-item>
        <el-form-item label="角色">
          <el-select v-model="editForm.roleIds" multiple style="width: 100%">
            <el-option
              v-for="role in roles" :key="role.id"
              :label="`${role.displayName}${role.enabled ? '' : '（已禁用）'}`" :value="role.id"
            />
          </el-select>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editVisible = false">取消</el-button>
        <PermissionButton code="users.edit" type="primary" @click="submitEdit">保存</PermissionButton>
      </template>
    </el-dialog>

    <el-dialog v-model="resetVisible" title="重置密码" width="420px" append-to-body>
      <p class="admin-sub">留空将自动生成临时密码；重置后旧令牌立即失效，用户下次登录必须改密。</p>
      <el-input v-model="resetForm.newPassword" type="password" show-password placeholder="新密码（留空自动生成）" />
      <template #footer>
        <el-button @click="resetVisible = false">取消</el-button>
        <PermissionButton code="users.reset" type="primary" @click="submitReset">重置</PermissionButton>
      </template>
    </el-dialog>

    <el-dialog v-model="effectiveVisible" title="有效权限（角色合并后）" width="640px" append-to-body>
      <div v-loading="effectiveLoading">
        <template v-if="effective">
          <div class="grant-head">
            <b>{{ effectiveUser?.displayName || effectiveUser?.username }}</b>
            <el-tag size="small" type="success">{{ effective.permissions.length }} 个权限码</el-tag>
            <el-tag size="small" type="info" effect="plain">
              数据范围：{{ effectiveUser?.dataScope === 'self' ? '仅本人会话' : '全部会话' }}
            </el-tag>
            <span class="admin-sub">= 启用角色（含继承）的菜单 − 用户级 deny ＋ 用户级 allow（deny 优先）</span>
          </div>
          <div class="grant-tree">
            <el-tree :data="effective.menuTree" :props="treeProps" node-key="code" default-expand-all>
              <template #default="{ data }">
                <span class="grant-node">
                  <el-tag size="small" :type="data.type === 'button' ? 'info' : data.type === 'page' ? 'success' : 'warning'" effect="plain">
                    {{ data.type === 'button' ? '按钮' : data.type === 'page' ? '页面' : '目录' }}
                  </el-tag>
                  <span>{{ data.name }}</span>
                  <code>{{ data.code }}</code>
                </span>
              </template>
            </el-tree>
            <div v-if="!effective.menuTree.length" class="admin-sub">该用户当前没有任何有效菜单。</div>
          </div>
        </template>
      </div>
      <template #footer><el-button @click="effectiveVisible = false">关闭</el-button></template>
    </el-dialog>

    <el-dialog v-model="grantsVisible" title="用户级直接授权" width="820px" append-to-body>
      <p class="admin-sub" style="margin: 0 0 10px">
        优先级 <b>deny &gt; allow &gt; 角色</b>：allow 追加角色之外的权限（自动补齐祖先目录/页面），
        deny 排除权限（对页面/目录会连同子孙一起失效）。两者都只对当前用户生效。
      </p>
      <div v-loading="grantsLoading" class="grant-grid">
        <div class="grant-col">
          <div class="grant-title">allow · 追加授权</div>
          <div class="grant-tree">
            <el-tree
              ref="allowTreeRef" :data="menuTree" :props="treeProps" node-key="code"
              show-checkbox check-strictly default-expand-all
            >
              <template #default="{ data }">
                <span class="grant-node">
                  <span>{{ data.name }}</span>
                  <code>{{ data.code }}</code>
                </span>
              </template>
            </el-tree>
          </div>
        </div>
        <div class="grant-col">
          <div class="grant-title">deny · 排除授权</div>
          <div class="grant-tree">
            <el-tree
              ref="denyTreeRef" :data="menuTree" :props="treeProps" node-key="code"
              show-checkbox check-strictly default-expand-all
            >
              <template #default="{ data }">
                <span class="grant-node">
                  <span>{{ data.name }}</span>
                  <code>{{ data.code }}</code>
                </span>
              </template>
            </el-tree>
          </div>
        </div>
      </div>
      <template #footer>
        <el-button @click="grantsVisible = false">取消</el-button>
        <PermissionButton code="users.grant" type="primary" :loading="grantsSaving" @click="saveGrants">
          保存授权
        </PermissionButton>
      </template>
      <div v-if="grantUser" class="admin-sub" style="margin-top: 6px">
        当前用户：{{ grantUser.username }}；保存后其有效权限立即按合并规则重算。
      </div>
    </el-dialog>
  </component>
</template>

<style scoped>
.admin-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 12px; }
.admin-sub { margin-left: 8px; font-size: 12px; color: var(--muted); }
.grant-head { display: flex; align-items: center; gap: 10px; margin-bottom: 10px; flex-wrap: wrap; }
.grant-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
.grant-title { font-size: 12px; font-weight: 600; color: var(--muted); margin-bottom: 6px; }
.grant-tree {
  max-height: 360px; overflow: auto; padding: 8px;
  border: 1px solid var(--line); border-radius: 10px; background: var(--surface-translucent);
}
.grant-node { display: inline-flex; align-items: center; gap: 8px; font-size: 12.5px; }
.grant-node code { font-family: var(--mono); font-size: 10px; color: var(--muted); }
</style>
