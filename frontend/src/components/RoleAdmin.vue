<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, watch } from 'vue'
import { ElDialog, ElMessage, ElMessageBox } from 'element-plus'
import { api, ApiError } from '../api'
import { can, refreshMe } from '../auth'
import type { AdminRole, MenuNode, PermissionDef, RolePreview } from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'

const props = defineProps<{ modelValue: boolean; inline?: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [boolean]; changed: [] }>()

const dialogProps = computed(() => (props.inline ? {} : {
  modelValue: props.modelValue,
  'onUpdate:modelValue': (value: boolean) => emit('update:modelValue', value),
  title: '角色与权限',
  width: 'min(1040px, 95vw)',
  appendToBody: true,
}))

const roles = ref<AdminRole[]>([])
const allRoles = ref<AdminRole[]>([])
const page = ref(1)
const pageSize = ref(20)
const total = ref(0)
const keyword = ref('')
let loadSeq = 0
const menuTree = ref<MenuNode[]>([])
const flat = ref<PermissionDef[]>([])
const counts = ref({ directory: 0, page: 0, button: 0 })
const loading = ref(false)
const editorVisible = ref(false)
const editing = ref<AdminRole | null>(null)
const saving = ref(false)
const form = reactive({
  name: '',
  displayName: '',
  description: '',
  codes: [] as string[],
  parentRoleIds: [] as string[],
  dataScope: 'all' as 'all' | 'self',
})
const treeRef = ref<any>(null)
const filterText = ref('')
const previewVisible = ref(false)
const preview = ref<RolePreview | null>(null)
const previewLoading = ref(false)
const treeProps = { label: 'name', children: 'children' }

const typeOf = computed(() => new Map(flat.value.map((item) => [item.code, item.type])))
const nameOf = computed(() => new Map(flat.value.map((item) => [item.code, item.name])))

const leafCodes = computed(() => {
  const result: string[] = []
  const walk = (nodes: MenuNode[]) => {
    for (const node of nodes) {
      if (node.type === 'button' || !node.children?.length) result.push(node.code)
      else walk(node.children)
    }
  }
  walk(menuTree.value)
  return result
})
const allCodes = computed(() => flat.value.map((item) => item.code))
const leafSet = computed(() => new Set(leafCodes.value))

const checkedCount = computed(() => form.codes.filter((code) => leafSet.value.has(code)).length)
const totalLeaf = computed(() => leafCodes.value.length)

watch(() => props.modelValue, (visible) => { if (visible) void load() })
onMounted(() => { if (props.inline) void load() })
watch(filterText, (value) => treeRef.value?.filter(value))

async function load() {
  const seq = ++loadSeq
  loading.value = true
  try {
    const [roleResult, allRoleResult, menuResult] = await Promise.all([
      api.adminRoles({ page: page.value, pageSize: pageSize.value, keyword: keyword.value }),
      api.adminRoles(),
      api.adminMenus(),
    ])
    if (seq !== loadSeq) return
    roles.value = roleResult.roles
    allRoles.value = allRoleResult.roles
    total.value = roleResult.total ?? roleResult.roles.length
    menuTree.value = menuResult.tree
    flat.value = menuResult.flat
    counts.value = menuResult.counts
    const pages = Math.max(1, Math.ceil(total.value / pageSize.value))
    if (roles.value.length === 0 && total.value > 0 && page.value > pages) {
      page.value = pages
      await load()
    }
  } catch (error) {
    if (seq === loadSeq) fail(error)
  } finally {
    if (seq === loadSeq) loading.value = false
  }
}

/** 翻页/切每页条数只重取当前页角色，父角色选项与菜单树沿用已加载数据。 */
async function loadPage() {
  const seq = ++loadSeq
  loading.value = true
  try {
    const roleResult = await api.adminRoles({ page: page.value, pageSize: pageSize.value, keyword: keyword.value })
    if (seq !== loadSeq) return
    roles.value = roleResult.roles
    total.value = roleResult.total ?? roleResult.roles.length
    const pages = Math.max(1, Math.ceil(total.value / pageSize.value))
    if (roles.value.length === 0 && total.value > 0 && page.value > pages) {
      page.value = pages
      await loadPage()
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

function countOf(role: AdminRole, type: 'page' | 'button') {
  return role.menuCodes.filter((code) => typeOf.value.get(code) === type).length
}

async function openCreate() {
  editing.value = null
  form.name = ''
  form.displayName = ''
  form.description = ''
  form.codes = ['chat', 'chat.use']
  form.parentRoleIds = []
  form.dataScope = 'all'
  filterText.value = ''
  editorVisible.value = true
  await nextTick()
  applyChecked(form.codes)
}

async function openEdit(role: AdminRole) {
  editing.value = role
  form.name = role.name
  form.displayName = role.displayName
  form.description = role.description || ''
  form.codes = [...role.menuCodes]
  form.parentRoleIds = [...(role.parentRoleIds || [])]
  form.dataScope = role.dataScope || 'all'
  filterText.value = ''
  editorVisible.value = true
  await nextTick()
  applyChecked(role.menuCodes)
}

/** 只把叶子节点交给 el-tree，父级由父子联动自动推导出“全选/半选”，避免误勾全部子按钮。 */
function applyChecked(codes: string[]) {
  const leaves = codes.filter((code) => leafSet.value.has(code))
  treeRef.value?.setCheckedKeys(leaves)
  form.codes = leaves
}

function syncFromTree() {
  if (editing.value?.isBuiltin) {
    applyChecked(editing.value.menuCodes)
    return form.codes
  }

  const checked: string[] = treeRef.value?.getCheckedKeys() || []
  const half: string[] = treeRef.value?.getHalfCheckedKeys() || []
  form.codes = [...new Set([...checked, ...half])]
  return form.codes
}

function selectAll() {
  if (editing.value?.isBuiltin) return
  treeRef.value?.setCheckedKeys(leafCodes.value)
  form.codes = [...leafCodes.value]
}

function clearAll() {
  if (editing.value?.isBuiltin) return
  treeRef.value?.setCheckedKeys([])
  form.codes = []
}

function expandAll(expand: boolean) {
  const store = treeRef.value?.store
  if (!store) return
  Object.values(store.nodesMap || {}).forEach((node: any) => { node.expanded = expand })
}

function filterNode(value: string, data: MenuNode) {
  if (!value) return true
  return `${data.name} ${data.code}`.toLowerCase().includes(value.toLowerCase())
}

async function submit() {
  const codes = editing.value?.isBuiltin ? null : syncFromTree()
  const parentRoleIds = editing.value?.isBuiltin ? undefined : [...form.parentRoleIds]
  saving.value = true
  try {
    if (editing.value) {
      await api.updateRole(editing.value.id, {
        displayName: form.displayName,
        description: form.description,
        menuCodes: codes,
        parentRoleIds,
        dataScope: form.dataScope,
      })
    } else {
      await api.createRole({
        name: form.name,
        displayName: form.displayName,
        description: form.description,
        menuCodes: codes,
        parentRoleIds,
        dataScope: form.dataScope,
      })
    }
    editorVisible.value = false
    ElMessage.success(editing.value ? '角色已更新' : '角色已创建')
    await refreshMe()
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  } finally {
    saving.value = false
  }
}

async function copyRole(role: AdminRole) {
  let name = ''
  try {
    const result = await ElMessageBox.prompt('新角色标识（小写字母/数字/_-）', `复制角色「${role.displayName}」`, {
      inputValue: `${role.name}_copy`,
      inputValidator: (value) => (/^[a-z0-9_-]{2,32}$/.test(value || '') ? true : '需为 2-32 位小写字母、数字、下划线或短横线'),
    })
    name = result.value.trim()
  } catch {
    return
  }
  try {
    await api.copyRole(role.id, { name, displayName: `${role.displayName} 副本` })
    ElMessage.success('角色已复制')
    await refreshMe()
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  }
}

async function showPreview(role: AdminRole) {
  previewVisible.value = true
  previewLoading.value = true
  preview.value = null
  try {
    const result = await api.previewRole(role.id)
    preview.value = result.role
  } catch (error) {
    fail(error)
    previewVisible.value = false
  } finally {
    previewLoading.value = false
  }
}

async function remove(role: AdminRole) {
  try {
    await ElMessageBox.confirm(`确认删除角色「${role.displayName}」？`, '删除角色', { type: 'warning' })
    await api.deleteRole(role.id)
    ElMessage.success('角色已删除')
    await refreshMe()
    emit('changed')
    await load()
  } catch (error) {
    if (error !== 'cancel') fail(error)
  }
}

/** 启用/禁用角色：禁用后该角色的菜单与按钮授权立即失效，用户下一次请求就会失去权限。 */
async function toggleRole(role: AdminRole) {
  try {
    await api.toggleRole(role.id, !role.enabled)
    ElMessage.success(role.enabled ? '角色已禁用' : '角色已启用')
    await refreshMe()
    emit('changed')
    await load()
  } catch (error) {
    fail(error)
  }
}

function grantedPages(codes: string[]) {
  return codes.filter((code) => typeOf.value.get(code) === 'page').map((code) => nameOf.value.get(code) || code)
}

const parentOptions = computed(() => allRoles.value.filter((role) => role.id !== editing.value?.id))

function roleName(id: string) {
  return allRoles.value.find((role) => role.id === id)?.displayName || id
}

function parentNames(role: AdminRole) {
  return (role.parentRoleIds || []).map(roleName).join('、') || '—'
}

function scopeName(role: AdminRole) {
  return role.dataScope === 'self' ? '仅本人' : '全部'
}

function fail(error: unknown) {
  ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
}
</script>

<template>
  <component :is="inline ? 'section' : ElDialog" v-bind="dialogProps" :class="inline ? 'page-panel' : ''">
    <div v-if="inline" class="inline-page-head">
      <h2>角色与权限</h2>
      <p>菜单树包含目录、页面与按钮三级；勾选父级自动联动子级，半选状态会一并保存。</p>
    </div>

    <div class="admin-toolbar">
      <div>
        <b>角色列表</b>
        <span class="admin-sub">
          菜单/按钮 {{ counts.page }} 页 · {{ counts.button }} 个操作码；内置角色权限由系统维护。
        </span>
      </div>
      <div class="toolbar-actions">
        <el-input
          v-model="keyword" size="small" clearable placeholder="搜索标识 / 名称 / 说明"
          style="width: 220px" @keyup.enter="search" @clear="search"
        />
        <el-button size="small" @click="search">查询</el-button>
        <PermissionButton code="roles.create" type="primary" @click="openCreate">新建角色</PermissionButton>
      </div>
    </div>

    <el-table v-loading="loading" :data="roles" size="small" height="440">
      <el-table-column prop="name" label="标识" width="140" />
      <el-table-column prop="displayName" label="名称" width="150" />
      <el-table-column prop="description" label="说明" min-width="200" show-overflow-tooltip />
      <el-table-column label="类型" width="90">
        <template #default="{ row }">
          <el-tag size="small" :type="row.isBuiltin ? 'warning' : 'success'">{{ row.isBuiltin ? '内置' : '自定义' }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="状态" width="90">
        <template #default="{ row }">
          <el-switch
            :model-value="row.enabled" size="small"
            :disabled="row.name === 'admin' || !can('roles.toggle')"
            @change="toggleRole(row)"
          />
        </template>
      </el-table-column>
      <el-table-column label="用户" width="70" prop="userCount" />
      <el-table-column label="数据范围" width="90">
        <template #default="{ row }">{{ scopeName(row) }}</template>
      </el-table-column>
      <el-table-column label="页面/按钮" width="100">
        <template #default="{ row }">{{ countOf(row, 'page') }} / {{ countOf(row, 'button') }}</template>
      </el-table-column>
      <el-table-column label="继承" min-width="130" show-overflow-tooltip>
        <template #default="{ row }">{{ parentNames(row) }}</template>
      </el-table-column>
      <el-table-column label="操作" width="240" fixed="right" align="right">
        <template #default="{ row }">
          <PermissionButton code="roles.view" text type="primary" @click="showPreview(row)">预览</PermissionButton>
          <PermissionButton code="roles.edit" text type="primary" @click="openEdit(row)">编辑</PermissionButton>
          <PermissionButton code="roles.copy" text @click="copyRole(row)">复制</PermissionButton>
          <PermissionButton v-if="!row.isBuiltin" code="roles.delete" text type="danger" @click="remove(row)">删除</PermissionButton>
        </template>
      </el-table-column>
    </el-table>
    <ListPager
      v-model:page="page" v-model:page-size="pageSize" :total="total"
      :page-sizes="[10, 20, 50, 100]" :disabled="loading" @change="loadPage"
    />

    <el-dialog v-model="editorVisible" :title="editing ? `编辑角色 · ${editing.displayName}` : '新建角色'" width="720px" append-to-body>
      <el-form label-width="90px">
        <el-form-item label="角色标识" required>
          <el-input v-model="form.name" :disabled="Boolean(editing)" placeholder="小写字母/数字/_-（2-32 位）" />
        </el-form-item>
        <el-form-item label="显示名称"><el-input v-model="form.displayName" /></el-form-item>
        <el-form-item label="说明"><el-input v-model="form.description" type="textarea" :rows="2" /></el-form-item>
        <el-form-item label="继承角色">
          <el-select
            v-model="form.parentRoleIds" multiple filterable style="width: 100%"
            :disabled="editing?.isBuiltin" placeholder="可多选；递归合并启用父角色的菜单与按钮"
          >
            <el-option
              v-for="role in parentOptions" :key="role.id"
              :label="`${role.displayName} (${role.name})`" :value="role.id"
            />
          </el-select>
          <div class="admin-sub" style="margin-left: 0">
            继承只读父角色的授权；禁用父角色后其授权与父链一并失效，且禁止形成环。
          </div>
        </el-form-item>
        <el-form-item label="数据范围">
          <el-select v-model="form.dataScope" style="width: 220px">
            <el-option label="全部会话（all）" value="all" />
            <el-option label="仅本人会话（self）" value="self" />
          </el-select>
          <span class="admin-sub">多个角色取最大范围；内置 admin 固定为 all。</span>
        </el-form-item>
        <el-form-item label="菜单权限">
          <div class="perm-toolbar">
            <el-input v-model="filterText" size="small" clearable placeholder="过滤菜单/按钮" style="width: 190px" />
            <el-button size="small" @click="selectAll">全选</el-button>
            <el-button size="small" @click="clearAll">清空</el-button>
            <el-button size="small" @click="expandAll(true)">展开</el-button>
            <el-button size="small" @click="expandAll(false)">折叠</el-button>
            <span class="perm-count">已选 {{ checkedCount }} / {{ totalLeaf }}</span>
          </div>
          <el-alert
            v-if="editing?.isBuiltin" type="info" :closable="false" show-icon
            title="内置角色权限由系统维护，可修改显示名与说明；如需自定义权限请复制为新角色。"
            class="config-alert"
          />
          <div class="perm-tree">
            <el-tree
              ref="treeRef"
              :data="menuTree"
              :props="treeProps"
              node-key="code"
              show-checkbox
              default-expand-all
              :filter-node-method="filterNode"
              @check="syncFromTree"
            >
              <template #default="{ data }">
                <span class="perm-node">
                  <el-tag size="small" :type="data.type === 'button' ? 'info' : data.type === 'page' ? 'success' : 'warning'" effect="plain">
                    {{ data.type === 'button' ? '按钮' : data.type === 'page' ? '页面' : '目录' }}
                  </el-tag>
                  <el-tag v-if="data.enabled === false" size="small" type="danger" effect="plain">禁用</el-tag>
                  <el-tag v-else-if="data.visible === false" size="small" type="info" effect="plain">隐藏</el-tag>
                  <span>{{ data.name }}</span>
                  <code class="perm-code">{{ data.code }}</code>
                </span>
              </template>
            </el-tree>
          </div>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editorVisible = false">取消</el-button>
        <PermissionButton :code="editing ? 'roles.edit' : 'roles.create'" type="primary" :loading="saving" @click="submit">
          保存
        </PermissionButton>
      </template>
    </el-dialog>

    <el-dialog v-model="previewVisible" title="权限预览" width="640px" append-to-body>
      <div v-loading="previewLoading">
        <template v-if="preview">
          <div class="preview-head">
            <b>{{ preview.displayName }}</b>
            <code>{{ preview.name }}</code>
            <el-tag size="small" type="success">{{ preview.pageCount }} 个页面</el-tag>
            <el-tag size="small" type="info">{{ preview.buttonCount }} 个按钮</el-tag>
            <el-tag size="small" :type="preview.enabled ? 'success' : 'danger'" effect="plain">
              {{ preview.enabled ? '角色启用' : '角色禁用' }}
            </el-tag>
          </div>
          <el-descriptions :column="1" border size="small">
            <el-descriptions-item label="数据范围">
              {{ preview.dataScope === 'self' ? '仅本人会话' : '全部会话' }}
            </el-descriptions-item>
            <el-descriptions-item label="继承角色">
              {{ (preview.parentRoleIds || []).map(roleName).join('、') || '—' }}
            </el-descriptions-item>
            <el-descriptions-item label="授权来源">
              直接 {{ (preview.directCodes || []).length }} 项 · 合并后 {{ preview.codes.length }} 项
            </el-descriptions-item>
            <el-descriptions-item label="可见页面">
              {{ grantedPages(preview.codes).join('、') || '—' }}
            </el-descriptions-item>
            <el-descriptions-item label="授权码">
              <div class="cap-tags">
                <span v-for="code in preview.codes" :key="code" class="chip">
                  {{ nameOf.get(code) || code }}
                </span>
              </div>
            </el-descriptions-item>
          </el-descriptions>
        </template>
      </div>
      <template #footer><el-button @click="previewVisible = false">关闭</el-button></template>
    </el-dialog>
  </component>
</template>

<style scoped>
.admin-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 12px; flex-wrap: wrap; }
.admin-sub { margin-left: 8px; font-size: 12px; color: var(--muted); }
.perm-toolbar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-bottom: 8px; }
.perm-count { font-size: 12px; color: var(--muted); }
.perm-tree {
  width: 100%; max-height: 340px; overflow: auto; padding: 8px;
  border: 1px solid var(--line); border-radius: 10px; background: var(--surface-translucent);
}
.perm-node { display: inline-flex; align-items: center; gap: 8px; font-size: 12.5px; }
.perm-code { font-family: var(--mono); font-size: 10px; color: var(--muted); }
.preview-head { display: flex; align-items: center; gap: 10px; margin-bottom: 12px; flex-wrap: wrap; }
.preview-head code { font-family: var(--mono); color: var(--muted); font-size: 12px; }
</style>
