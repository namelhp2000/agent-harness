<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ChatDotRound, Coin, Connection, Cpu, DataAnalysis, Document, Folder, MagicStick,
  Menu, Monitor, Setting, Tools, User, UserFilled,
} from '@element-plus/icons-vue'
import { api, ApiError } from '../api'
import { refreshMe } from '../auth'
import type { MenuNode, PermissionDef } from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'

interface MenuRow extends PermissionDef {
  children: MenuRow[]
}

const flat = ref<PermissionDef[]>([])
const treeData = ref<MenuNode[]>([])
const counts = ref({ directory: 0, page: 0, button: 0 })
const loading = ref(false)
const page = ref(1)
const pageSize = ref(20)
const total = ref(0)
const keyword = ref('')
let loadSeq = 0
const editorVisible = ref(false)
const editing = ref<PermissionDef | null>(null)
const saving = ref(false)
const form = reactive({
  code: '',
  name: '',
  type: 'page' as 'directory' | 'page' | 'button',
  parentCode: '',
  route: '',
  component: '',
  icon: '',
  sort: 0,
  description: '',
  visible: true,
  enabled: true,
})

const components = ['home', 'chat', 'config', 'users', 'menus', 'roles', 'maintenance', 'logs', 'notices', 'profile']
const iconOptions = [
  'ChatDotRound', 'Setting', 'Cpu', 'Coin', 'Tools', 'Connection', 'MagicStick',
  'User', 'UserFilled', 'Monitor', 'Menu', 'DataAnalysis', 'Document', 'Folder',
]

const typeLabel: Record<string, string> = { directory: '目录', page: '页面', button: '按钮' }
const typeTag: Record<string, string> = { directory: 'warning', page: 'success', button: 'info' }
const iconMap: Record<string, unknown> = {
  ChatDotRound, Setting, Cpu, Coin, Tools, Connection, MagicStick, User, UserFilled, Monitor,
  Menu, DataAnalysis, Document, Folder,
}

function iconOf(row: PermissionDef) {
  return iconMap[row.icon || ''] || Setting
}

const rows = computed<MenuRow[]>(() => {
  const convert = (nodes: MenuNode[]): MenuRow[] => nodes.map((node) => ({
    ...(node as unknown as PermissionDef),
    children: convert(node.children || []),
  }))
  return convert(treeData.value)
})

const parentOptions = computed(() => {
  if (form.type === 'page') return flat.value.filter((item) => item.type === 'directory')
  if (form.type === 'button') return flat.value.filter((item) => item.type === 'page')
  return []
})

onMounted(() => { void load() })

async function load() {
  const seq = ++loadSeq
  loading.value = true
  try {
    const result = await api.adminMenus({ page: page.value, pageSize: pageSize.value, keyword: keyword.value })
    if (seq !== loadSeq) return
    flat.value = result.flat
    treeData.value = result.tree
    counts.value = result.counts
    total.value = result.total ?? result.tree.length
    const pages = Math.max(1, Math.ceil(total.value / pageSize.value))
    if (result.tree.length === 0 && total.value > 0 && page.value > pages) {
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

function resetForm(type: 'directory' | 'page' | 'button') {
  form.code = ''
  form.name = ''
  form.type = type
  form.parentCode = ''
  form.route = ''
  form.component = type === 'page' ? 'config' : ''
  form.icon = ''
  form.sort = 10
  form.description = ''
  form.visible = true
  form.enabled = true
}

async function openCreate(parent?: PermissionDef) {
  editing.value = null
  const type = parent?.type === 'page' ? 'button' : parent?.type === 'directory' ? 'page' : 'directory'
  resetForm(type)
  if (parent) {
    form.parentCode = parent.code
    form.sort = nextSort(parent.code)
  }
  editorVisible.value = true
}

function nextSort(parentCode: string) {
  const list = flat.value.filter((item) => (item.parentCode || '') === parentCode)
  return list.length ? Math.max(...list.map((item) => item.sort)) + 1 : 10
}

function openEdit(row: PermissionDef) {
  editing.value = row
  form.code = row.code
  form.name = row.name
  form.type = row.type
  form.parentCode = row.parentCode || ''
  form.route = row.route || ''
  form.component = row.component || ''
  form.icon = row.icon || ''
  form.sort = row.sort
  form.description = row.description || ''
  form.visible = row.visible
  form.enabled = row.enabled
  editorVisible.value = true
}

function onTypeChange() {
  form.parentCode = ''
  form.route = ''
  form.component = form.type === 'page' ? 'config' : ''
}

async function submit() {
  const payload = {
    code: editing.value ? null : form.code.trim(),
    name: form.name.trim(),
    type: form.type,
    parentCode: form.parentCode,
    route: form.type === 'page' ? form.route : '',
    component: form.type === 'page' ? form.component : '',
    icon: form.icon,
    sort: form.sort,
    description: form.description,
    visible: form.visible,
    enabled: form.enabled,
  }
  saving.value = true
  try {
    if (editing.value) await api.updateMenu(editing.value.code, payload)
    else await api.createMenu(payload)
    editorVisible.value = false
    ElMessage.success(editing.value ? '菜单已更新' : '菜单已创建')
    await refreshMe()
    await load()
  } catch (error) {
    fail(error)
  } finally {
    saving.value = false
  }
}

async function toggle(row: PermissionDef, field: 'visible' | 'enabled') {
  try {
    await api.updateMenu(row.code, { [field]: !row[field] })
    ElMessage.success(field === 'visible' ? (row.visible ? '已隐藏' : '已显示') : (row.enabled ? '已禁用' : '已启用'))
    await refreshMe()
    await load()
  } catch (error) {
    fail(error)
  }
}

/**
 * 同级排序：与相邻节点交换 sort 值。菜单树下发按 sort 排序，因此侧边栏与路由顺序会同步变化。
 */
async function move(row: PermissionDef, delta: number) {
  const list = flat.value
    .filter((item) => (item.parentCode || '') === (row.parentCode || ''))
    .sort((a, b) => a.sort - b.sort || a.code.localeCompare(b.code))
  const index = list.findIndex((item) => item.code === row.code)
  const target = list[index + delta]
  if (!target) return
  try {
    await api.updateMenu(row.code, { sort: target.sort })
    await api.updateMenu(target.code, { sort: row.sort })
    await refreshMe()
    await load()
  } catch (error) {
    fail(error)
  }
}

async function remove(row: PermissionDef) {
  try {
    await ElMessageBox.confirm(
      `确认删除「${row.name}」(${row.code})？系统节点、有子节点或被授权引用时会被保护。`,
      '删除菜单',
      { type: 'warning' },
    )
    await api.deleteMenu(row.code)
    ElMessage.success('菜单已删除')
    await refreshMe()
    await load()
  } catch (error) {
    if (error !== 'cancel') fail(error)
  }
}

function fail(error: unknown) {
  ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
}
</script>

<template>
  <section class="page-panel">
    <div class="inline-page-head">
      <h2>菜单管理</h2>
      <p>
        目录 / 页面 / 按钮三级菜单存放在 <code>ah_menus</code>，菜单即权限：页面码控制路由与侧边栏，
        按钮码控制操作；保存后前端路由、侧边栏与按钮权限立即按新菜单重建。
      </p>
    </div>

    <div class="admin-toolbar">
      <div>
        <b>菜单树</b>
        <span class="admin-sub">
          {{ counts.directory }} 个目录 · {{ counts.page }} 个页面 · {{ counts.button }} 个按钮；
          系统节点可禁用/隐藏但不可删除。
        </span>
      </div>
      <div class="toolbar-actions">
        <el-input
          v-model="keyword" size="small" clearable placeholder="搜索名称 / 权限码 / 路由"
          style="width: 220px" @keyup.enter="search" @clear="search"
        />
        <el-button size="small" @click="search">查询</el-button>
        <el-button size="small" :loading="loading" @click="load">刷新</el-button>
        <PermissionButton code="menus.create" type="primary" @click="openCreate()">新增根节点</PermissionButton>
      </div>
    </div>

    <el-table
      v-loading="loading" :data="rows" size="small" row-key="code"
      :tree-props="{ children: 'children' }" default-expand-all height="520"
    >
      <el-table-column label="名称" min-width="190">
        <template #default="{ row }">
          <span class="menu-name">
            <el-icon v-if="row.icon"><component :is="iconOf(row)" /></el-icon>
            <span>{{ row.name }}</span>
            <el-tag v-if="row.isSystem" size="small" type="info" effect="plain">系统</el-tag>
          </span>
        </template>
      </el-table-column>
      <el-table-column label="权限码" width="180">
        <template #default="{ row }"><code class="perm-code">{{ row.code }}</code></template>
      </el-table-column>
      <el-table-column label="类型" width="80">
        <template #default="{ row }">
          <el-tag size="small" :type="typeTag[row.type]">{{ typeLabel[row.type] }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="路由 / 组件" min-width="200">
        <template #default="{ row }">
          <template v-if="row.type === 'page'">
            <code class="perm-code">{{ row.route }}</code>
            <span class="admin-sub"> · {{ row.component }}</span>
          </template>
          <span v-else class="admin-sub">—</span>
        </template>
      </el-table-column>
      <el-table-column prop="sort" label="排序" width="70" align="right" />
      <el-table-column label="显示" width="70" align="center">
        <template #default="{ row }">
          <el-tag v-if="row.type === 'button'" size="small" type="info" effect="plain">—</el-tag>
          <el-switch
            v-else :model-value="row.visible" size="small"
            :disabled="row.type === 'button'" @change="toggle(row, 'visible')"
          />
        </template>
      </el-table-column>
      <el-table-column label="启用" width="70" align="center">
        <template #default="{ row }">
          <el-switch :model-value="row.enabled" size="small" @change="toggle(row, 'enabled')" />
        </template>
      </el-table-column>
      <el-table-column label="操作" width="300" fixed="right" align="right">
        <template #default="{ row }">
          <PermissionButton v-if="row.type !== 'button'" code="menus.create" text type="primary" @click="openCreate(row)">
            {{ row.type === 'page' ? '加按钮' : '加页面' }}
          </PermissionButton>
          <el-button text size="small" :disabled="!row.enabled" @click="move(row, -1)">上移</el-button>
          <el-button text size="small" :disabled="!row.enabled" @click="move(row, 1)">下移</el-button>
          <PermissionButton code="menus.edit" text type="primary" @click="openEdit(row)">编辑</PermissionButton>
          <PermissionButton code="menus.delete" text type="danger" @click="remove(row)">删除</PermissionButton>
        </template>
      </el-table-column>
    </el-table>
    <ListPager
      v-model:page="page" v-model:page-size="pageSize" :total="total"
      :page-sizes="[10, 20, 50, 100]" :disabled="loading" @change="load"
    />

    <el-dialog
      v-model="editorVisible" :title="editing ? `编辑菜单 · ${editing.name}` : '新增菜单'"
      width="620px" append-to-body
    >
      <el-form label-width="96px">
        <el-form-item label="权限码" required>
          <el-input v-model="form.code" :disabled="Boolean(editing)" placeholder="小写字母开头，可含 . _ -，如 report.daily" />
        </el-form-item>
        <el-form-item label="名称" required><el-input v-model="form.name" maxlength="128" /></el-form-item>
        <el-form-item label="类型">
          <el-radio-group v-model="form.type" :disabled="Boolean(editing)" @change="onTypeChange">
            <el-radio-button value="directory">目录</el-radio-button>
            <el-radio-button value="page">页面</el-radio-button>
            <el-radio-button value="button">按钮</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item v-if="form.type !== 'directory'" label="父节点" :required="form.type === 'button'">
          <el-select v-model="form.parentCode" clearable :placeholder="form.type === 'page' ? '留空表示根级页面' : '选择所属页面'" style="width: 100%">
            <el-option v-for="item in parentOptions" :key="item.code" :label="`${item.name} (${item.code})`" :value="item.code" />
          </el-select>
        </el-form-item>
        <template v-if="form.type === 'page'">
          <el-form-item label="路由" required>
            <el-input v-model="form.route" placeholder="/system/menus" />
          </el-form-item>
          <el-form-item label="组件" required>
            <el-select v-model="form.component" style="width: 100%">
              <el-option v-for="item in components" :key="item" :label="item" :value="item" />
            </el-select>
          </el-form-item>
        </template>
        <el-form-item label="图标">
          <el-input v-model="form.icon" placeholder="Element Plus 图标名，如 Setting">
            <template #append>
              <el-select v-model="form.icon" placeholder="选择" style="width: 130px" clearable>
                <el-option v-for="item in iconOptions" :key="item" :label="item" :value="item" />
              </el-select>
            </template>
          </el-input>
        </el-form-item>
        <el-form-item label="排序">
          <el-input-number v-model="form.sort" :min="0" :max="100000" controls-position="right" />
          <span class="admin-sub">同级按升序排列，可用列表中的上移/下移交换</span>
        </el-form-item>
        <el-form-item label="说明"><el-input v-model="form.description" type="textarea" :rows="2" /></el-form-item>
        <el-form-item label="显示">
          <el-switch v-model="form.visible" :disabled="form.type === 'button'" />
          <span class="admin-sub">隐藏后仍在路由与权限中，只是不出现在侧边栏</span>
        </el-form-item>
        <el-form-item label="启用">
          <el-switch v-model="form.enabled" />
          <span class="admin-sub">禁用后该节点及子孙立即从菜单、路由与权限中移除</span>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editorVisible = false">取消</el-button>
        <PermissionButton :code="editing ? 'menus.edit' : 'menus.create'" type="primary" :loading="saving" @click="submit">
          保存
        </PermissionButton>
      </template>
    </el-dialog>
  </section>
</template>

<style scoped>
.admin-toolbar { display: flex; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 12px; flex-wrap: wrap; }
.admin-sub { margin-left: 8px; font-size: 12px; color: var(--muted); }
.toolbar-actions { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.menu-name { display: inline-flex; align-items: center; gap: 6px; }
.perm-code { font-family: var(--mono); font-size: 11px; color: var(--muted); }
</style>
