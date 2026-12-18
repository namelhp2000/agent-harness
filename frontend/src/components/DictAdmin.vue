<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Collection, Delete, Edit, Plus, Refresh, Search, View } from '@element-plus/icons-vue'
import { api, ApiError } from '../api'
import { can } from '../auth'
import { reloadDicts } from '../dicts'
import type { AdminDictType, DictItemView, DictTreeNode } from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'

defineProps<{ modelValue?: boolean; inline?: boolean }>()

const typeLoading = ref(false)
const itemLoading = ref(false)
const typeKeyword = ref('')
const types = ref<AdminDictType[]>([])
const typePage = ref(1)
const typePageSize = ref(20)
const typeTotal = ref(0)
const selectedCode = ref('')
const selectedType = computed(() => types.value.find((item) => item.code === selectedCode.value) || null)

const itemKeyword = ref('')
const items = ref<DictItemView[]>([])
const itemPage = ref(1)
const itemPageSize = ref(20)
const itemTotal = ref(0)
const allItems = ref<DictItemView[]>([])
const cacheInfo = ref<{ version: number; loadedAt?: string | null; types: number; items: number } | null>(null)

const typeEditorVisible = ref(false)
const typeEditing = ref<AdminDictType | null>(null)
const typeSaving = ref(false)
const typeForm = reactive({
  code: '', name: '', description: '', isTree: false, sort: 0, enabled: true,
})

const itemEditorVisible = ref(false)
const itemEditing = ref<DictItemView | null>(null)
const itemSaving = ref(false)
const itemForm = reactive({
  value: '', label: '', parentValue: '', tagColor: '', sort: 0, enabled: true, remark: '',
})

const previewVisible = ref(false)
const previewLoading = ref(false)
const previewTree = ref<DictTreeNode[]>([])

const parentOptions = computed(() => allItems.value.filter((item) =>
  item.value !== itemEditing.value?.value &&
  item.typeCode === selectedCode.value &&
  !(item.path || '').split('/').includes(itemEditing.value?.value || '\u0000')))

onMounted(() => { void loadTypes() })

let typeTimer: number | undefined
let itemTimer: number | undefined
watch(typeKeyword, () => {
  window.clearTimeout(typeTimer)
  typeTimer = window.setTimeout(() => { typePage.value = 1; void loadTypes() }, 300)
})
watch(itemKeyword, () => {
  window.clearTimeout(itemTimer)
  itemTimer = window.setTimeout(() => { itemPage.value = 1; void loadItems() }, 300)
})

async function loadTypes() {
  typeLoading.value = true
  try {
    const result = await api.adminDictTypes({
      keyword: typeKeyword.value, page: typePage.value, pageSize: typePageSize.value,
    })
    types.value = result.types
    typeTotal.value = result.total
    cacheInfo.value = result.cache || null
    if (!selectedCode.value && result.types.length) selectType(result.types[0])
  } catch (error) {
    fail(error)
  } finally {
    typeLoading.value = false
  }
}

async function loadItems() {
  if (!selectedCode.value) {
    items.value = []
    itemTotal.value = 0
    return
  }
  itemLoading.value = true
  try {
    const result = await api.adminDictItems({
      typeCode: selectedCode.value,
      keyword: itemKeyword.value,
      page: itemPage.value,
      pageSize: itemPageSize.value,
    })
    items.value = result.items
    itemTotal.value = result.total
  } catch (error) {
    fail(error)
  } finally {
    itemLoading.value = false
  }
}

async function loadAllItems() {
  if (!selectedCode.value) {
    allItems.value = []
    return
  }
  try {
    const result = await api.adminDictItems({ typeCode: selectedCode.value, page: 1, pageSize: 100 })
    allItems.value = result.items
  } catch {
    allItems.value = []
  }
}

function selectType(row: AdminDictType) {
  if (selectedCode.value === row.code) return
  selectedCode.value = row.code
  itemKeyword.value = ''
  itemPage.value = 1
  void loadItems()
  void loadAllItems()
}

function changeTypePage() { void loadTypes() }
function changeItemPage() { void loadItems() }

function openTypeCreate() {
  typeEditing.value = null
  Object.assign(typeForm, { code: '', name: '', description: '', isTree: false, sort: 0, enabled: true })
  typeEditorVisible.value = true
}

function openTypeEdit(row: AdminDictType) {
  typeEditing.value = row
  Object.assign(typeForm, {
    code: row.code, name: row.name, description: row.description || '',
    isTree: row.isTree, sort: row.sort, enabled: row.enabled,
  })
  typeEditorVisible.value = true
}

async function saveType() {
  if (!typeForm.name.trim()) {
    ElMessage.warning('请填写字典名称')
    return
  }
  if (!typeEditing.value && !/^[a-z][a-z0-9._-]{1,63}$/.test(typeForm.code.trim())) {
    ElMessage.warning('字典编码需以小写字母开头，仅含小写字母、数字、点、短横线与下划线')
    return
  }
  typeSaving.value = true
  try {
    if (typeEditing.value) {
      await api.updateDictType(typeEditing.value.code, {
        name: typeForm.name, description: typeForm.description,
        isTree: typeForm.isTree, sort: typeForm.sort, enabled: typeForm.enabled,
      })
      ElMessage.success('字典类型已保存')
    } else {
      await api.createDictType({
        code: typeForm.code.trim(), name: typeForm.name, description: typeForm.description,
        isTree: typeForm.isTree, sort: typeForm.sort, enabled: typeForm.enabled,
      })
      selectedCode.value = typeForm.code.trim()
      ElMessage.success('字典类型已创建')
    }
    typeEditorVisible.value = false
    await reloadDicts()
    await loadTypes()
    await loadItems()
    await loadAllItems()
  } catch (error) {
    fail(error)
  } finally {
    typeSaving.value = false
  }
}

async function toggleType(row: AdminDictType, enabled: boolean) {
  try {
    await api.toggleDictType(row.code, enabled)
    row.enabled = enabled
    await reloadDicts()
    refreshCache()
  } catch (error) {
    fail(error)
    await loadTypes()
  }
}

async function removeType(row: AdminDictType) {
  try {
    await ElMessageBox.confirm(
      `确认删除字典「${row.name}」(${row.code})？其下的 ${row.itemCount} 个字典项会一并删除，且不可恢复。`,
      '删除字典',
      { type: 'warning', confirmButtonText: '删除' },
    )
    await api.deleteDictType(row.code)
    ElMessage.success('字典类型已删除')
    if (selectedCode.value === row.code) selectedCode.value = ''
    await reloadDicts()
    await loadTypes()
  } catch (error) {
    if (error !== 'cancel') fail(error)
  }
}

function openItemCreate() {
  if (!selectedCode.value) {
    ElMessage.warning('请先选择字典类型')
    return
  }
  itemEditing.value = null
  Object.assign(itemForm, {
    value: '', label: '', parentValue: '', tagColor: '', sort: 0, enabled: true, remark: '',
  })
  itemEditorVisible.value = true
}

function openItemEdit(row: DictItemView) {
  itemEditing.value = row
  Object.assign(itemForm, {
    value: row.value, label: row.label, parentValue: row.parentValue || '',
    tagColor: row.tagColor || '', sort: row.sort, enabled: row.enabled !== false, remark: row.remark || '',
  })
  itemEditorVisible.value = true
}

async function saveItem() {
  if (!itemForm.value.trim() || !itemForm.label.trim()) {
    ElMessage.warning('请填写字典值与标签')
    return
  }
  itemSaving.value = true
  const payload = {
    typeCode: selectedCode.value,
    value: itemForm.value.trim(),
    label: itemForm.label.trim(),
    parentValue: itemForm.parentValue || '',
    tagColor: itemForm.tagColor || '',
    sort: itemForm.sort,
    enabled: itemForm.enabled,
    remark: itemForm.remark,
  }
  try {
    if (itemEditing.value?.id) {
      await api.updateDictItem(itemEditing.value.id, payload)
      ElMessage.success('字典项已保存')
    } else {
      await api.createDictItem(payload)
      ElMessage.success('字典项已创建')
    }
    itemEditorVisible.value = false
    await reloadDicts()
    await loadItems()
    await loadAllItems()
    await loadTypes()
  } catch (error) {
    fail(error)
  } finally {
    itemSaving.value = false
  }
}

async function toggleItem(row: DictItemView, enabled: boolean) {
  if (!row.id) return
  try {
    await api.toggleDictItem(row.id, enabled)
    row.enabled = enabled
    await reloadDicts()
    refreshCache()
  } catch (error) {
    fail(error)
    await loadItems()
  }
}

async function removeItem(row: DictItemView) {
  if (!row.id) return
  try {
    await ElMessageBox.confirm(`确认删除字典项「${row.label}」(${row.value})？`, '删除字典项', { type: 'warning' })
    await api.deleteDictItem(row.id)
    ElMessage.success('字典项已删除')
    await reloadDicts()
    await loadItems()
    await loadAllItems()
    await loadTypes()
  } catch (error) {
    if (error !== 'cancel') fail(error)
  }
}

async function openPreview() {
  if (!selectedCode.value) {
    ElMessage.warning('请先选择字典类型')
    return
  }
  previewVisible.value = true
  previewLoading.value = true
  try {
    const result = await api.dict(selectedCode.value)
    previewTree.value = result.tree || []
  } catch (error) {
    previewTree.value = []
    fail(error)
  } finally {
    previewLoading.value = false
  }
}

function refreshCache() {
  void api.adminDictTypes({ page: typePage.value, pageSize: typePageSize.value, keyword: typeKeyword.value })
    .then((result) => { cacheInfo.value = result.cache || null })
    .catch(() => {})
}

function fail(error: unknown) {
  ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
}
</script>

<template>
  <section class="page-panel dict-admin">
    <div class="inline-page-head">
      <h2>字典管理</h2>
      <p>
        字典类型与字典项存放在 <code>ah_dict_types</code> / <code>ah_dict_items</code>；支持树形层级、标签色、启停与内置标记。
        登录用户读取 <code>/api/dicts</code>，管理写入保存后缓存立即失效。
      </p>
    </div>

    <div class="admin-toolbar">
      <div>
        <b>字典类型</b>
        <span class="admin-sub">
          {{ typeTotal }} 个类型
          <template v-if="cacheInfo"> · 缓存 v{{ cacheInfo.version }}（{{ cacheInfo.types }} 类型 / {{ cacheInfo.items }} 项）</template>
        </span>
      </div>
      <div class="toolbar-actions">
        <el-input
          v-model="typeKeyword" size="small" clearable :prefix-icon="Search"
          placeholder="搜索编码 / 名称" style="width: 220px"
        />
        <el-button size="small" :icon="Refresh" :loading="typeLoading" @click="loadTypes">刷新</el-button>
        <PermissionButton code="dicts.create" size="small" type="primary" :icon="Plus" @click="openTypeCreate">
          新增类型
        </PermissionButton>
      </div>
    </div>

    <div class="dict-layout">
      <el-table
        v-loading="typeLoading" :data="types" size="small" row-key="code"
        highlight-current-row max-height="360" @row-click="selectType"
      >
        <el-table-column label="类型" min-width="200">
          <template #default="{ row }">
            <div class="cell-main">
              {{ row.name }}
              <el-tag v-if="row.isTree" size="small" type="warning" effect="plain">树</el-tag>
              <el-tag v-if="row.isSystem" size="small" type="info" effect="plain">内置</el-tag>
            </div>
            <div class="cell-sub"><code>{{ row.code }}</code> · {{ row.itemCount }} 项</div>
          </template>
        </el-table-column>
        <el-table-column label="启用" width="66" align="center">
          <template #default="{ row }">
            <el-switch
              :model-value="row.enabled" size="small" :disabled="!can('dicts.toggle')"
              @click.stop @change="(value: any) => toggleType(row, Boolean(value))"
            />
          </template>
        </el-table-column>
        <el-table-column label="操作" width="130" align="right">
          <template #default="{ row }">
            <PermissionButton code="dicts.edit" text size="small" :icon="Edit" @click.stop="openTypeEdit(row)">编辑</PermissionButton>
            <PermissionButton
              v-if="!row.isSystem" code="dicts.delete" text size="small" type="danger" :icon="Delete"
              @click.stop="removeType(row)"
            >删除</PermissionButton>
          </template>
        </el-table-column>
        <template #empty>
          <div class="config-empty">
            <el-icon :size="30"><Collection /></el-icon>
            <b>没有匹配的字典类型</b>
            <span>可新增类型，或清空搜索条件。</span>
          </div>
        </template>
      </el-table>

      <div class="dict-items">
        <div class="admin-toolbar">
          <div>
            <b>{{ selectedType ? selectedType.name : '字典项' }}</b>
            <span class="admin-sub">
              {{ selectedType ? selectedType.code : '先选择左侧类型' }}
              <template v-if="selectedType?.isTree"> · 树形（父级 / 层级 / 路径）</template>
            </span>
          </div>
          <div class="toolbar-actions">
            <el-input
              v-model="itemKeyword" size="small" clearable :prefix-icon="Search"
              :disabled="!selectedCode" placeholder="搜索值 / 标签" style="width: 180px"
            />
            <el-button size="small" :icon="View" :disabled="!selectedCode" @click="openPreview">树形预览</el-button>
            <PermissionButton
              code="dicts.create" size="small" type="primary" :icon="Plus" :disabled="!selectedCode" @click="openItemCreate"
            >新增字典项</PermissionButton>
          </div>
        </div>

        <el-table v-loading="itemLoading" :data="items" size="small" row-key="id" max-height="420">
          <el-table-column label="值 / 标签" min-width="200">
            <template #default="{ row }">
              <div class="cell-main">
                <code>{{ row.value }}</code>
                <el-tag v-if="row.isSystem" size="small" type="info" effect="plain">内置</el-tag>
              </div>
              <div class="cell-sub">{{ row.label }}</div>
            </template>
          </el-table-column>
          <el-table-column label="层级 / 路径" min-width="170">
            <template #default="{ row }">
              <span class="cell-sub">L{{ row.level }} · {{ row.path || row.value }}</span>
            </template>
          </el-table-column>
          <el-table-column label="标签色" width="100" align="center">
            <template #default="{ row }">
              <span v-if="row.tagColor" class="dict-color">
                <i :style="{ backgroundColor: row.tagColor }" />{{ row.tagColor }}
              </span>
              <span v-else class="cell-sub">—</span>
            </template>
          </el-table-column>
          <el-table-column label="排序" width="70" prop="sort" align="center" />
          <el-table-column label="启用" width="66" align="center">
            <template #default="{ row }">
              <el-switch
                :model-value="row.enabled" size="small" :disabled="!can('dicts.toggle')"
                @change="(value: any) => toggleItem(row, Boolean(value))"
              />
            </template>
          </el-table-column>
          <el-table-column label="操作" width="130" fixed="right" align="right">
            <template #default="{ row }">
              <PermissionButton code="dicts.edit" text size="small" :icon="Edit" @click="openItemEdit(row)">编辑</PermissionButton>
              <PermissionButton
                v-if="!row.isSystem" code="dicts.delete" text size="small" type="danger" :icon="Delete"
                @click="removeItem(row)"
              >删除</PermissionButton>
            </template>
          </el-table-column>
          <template #empty>
            <div class="config-empty">
              <b>{{ selectedCode ? '该字典还没有字典项' : '请选择左侧字典类型' }}</b>
              <span v-if="selectedCode">新增字典项后，前端标签与树形预览即可看到。</span>
            </div>
          </template>
        </el-table>
        <ListPager
          v-model:page="itemPage" v-model:page-size="itemPageSize" :total="itemTotal"
          :disabled="itemLoading" :page-sizes="[10, 20, 50, 100]" @change="changeItemPage"
        />
      </div>
    </div>

    <ListPager
      v-model:page="typePage" v-model:page-size="typePageSize" :total="typeTotal"
      :disabled="typeLoading" :page-sizes="[10, 20, 50, 100]" @change="changeTypePage"
    />

    <el-dialog
      v-model="typeEditorVisible" :title="typeEditing ? `编辑字典类型 · ${typeEditing.code}` : '新增字典类型'"
      width="560px" append-to-body
    >
      <el-form label-width="96px">
        <el-form-item label="编码" required>
          <el-input
            v-model="typeForm.code" :disabled="Boolean(typeEditing)"
            placeholder="小写字母开头，如 order.status"
          />
        </el-form-item>
        <el-form-item label="名称" required><el-input v-model="typeForm.name" maxlength="128" /></el-form-item>
        <el-form-item label="说明">
          <el-input v-model="typeForm.description" type="textarea" :rows="2" maxlength="512" show-word-limit />
        </el-form-item>
        <el-form-item label="树形">
          <el-switch v-model="typeForm.isTree" />
          <span class="admin-sub">开启后字典项可设置父级、层级与路径</span>
        </el-form-item>
        <el-form-item label="排序">
          <el-input-number v-model="typeForm.sort" :min="0" :max="100000" controls-position="right" />
        </el-form-item>
        <el-form-item label="启用">
          <el-switch v-model="typeForm.enabled" />
          <span class="admin-sub">禁用后登录用户接口不再下发该字典</span>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="typeEditorVisible = false">取消</el-button>
        <el-button type="primary" :loading="typeSaving" @click="saveType">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="itemEditorVisible"
      :title="itemEditing ? `编辑字典项 · ${itemEditing.value}` : `新增字典项 · ${selectedType?.name || ''}`"
      width="560px" append-to-body
    >
      <el-form label-width="96px">
        <el-form-item label="字典值" required>
          <el-input v-model="itemForm.value" :disabled="Boolean(itemEditing)" maxlength="128" placeholder="如 published" />
        </el-form-item>
        <el-form-item label="标签" required><el-input v-model="itemForm.label" maxlength="128" /></el-form-item>
        <el-form-item v-if="selectedType?.isTree" label="父级">
          <el-select v-model="itemForm.parentValue" clearable style="width: 100%" placeholder="留空表示根节点">
            <el-option
              v-for="item in parentOptions" :key="item.value"
              :label="`${item.label} (${item.value}) L${item.level}`" :value="item.value"
            />
          </el-select>
        </el-form-item>
        <el-form-item label="标签色">
          <el-input v-model="itemForm.tagColor" maxlength="32" placeholder="#409eff（留空使用主题色）">
            <template #append>
              <input v-model="itemForm.tagColor" type="color" class="dict-color-input" aria-label="选择标签色" />
            </template>
          </el-input>
        </el-form-item>
        <el-form-item label="排序">
          <el-input-number v-model="itemForm.sort" :min="0" :max="100000" controls-position="right" />
        </el-form-item>
        <el-form-item label="启用"><el-switch v-model="itemForm.enabled" /></el-form-item>
        <el-form-item label="备注">
          <el-input v-model="itemForm.remark" type="textarea" :rows="2" maxlength="512" show-word-limit />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="itemEditorVisible = false">取消</el-button>
        <el-button type="primary" :loading="itemSaving" @click="saveItem">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="previewVisible" :title="`树形预览 · ${selectedType?.name || ''}`" width="520px" append-to-body>
      <div v-loading="previewLoading" class="dict-preview">
        <el-tree
          v-if="previewTree.length" :data="previewTree" node-key="value"
          :props="{ label: 'label', children: 'children' }" default-expand-all
        >
          <template #default="{ data }">
            <span class="dict-preview-node">
              <span>{{ data.label }}</span>
              <code>{{ data.value }}</code>
              <i v-if="data.tagColor" :style="{ backgroundColor: data.tagColor }" />
            </span>
          </template>
        </el-tree>
        <el-empty v-else description="没有启用的字典项（或该类型不是树形）" :image-size="72" />
      </div>
    </el-dialog>
  </section>
</template>

<style scoped>
.dict-layout { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1.2fr); gap: 16px; margin-bottom: 12px; }
.dict-items { min-width: 0; }
.dict-color { display: inline-flex; align-items: center; gap: 5px; font-size: 11px; color: var(--muted); }
.dict-color i, .dict-preview-node i { width: 10px; height: 10px; border-radius: 50%; display: inline-block; }
.dict-color-input { width: 28px; height: 24px; border: 0; padding: 0; background: transparent; }
.dict-preview { min-height: 120px; }
.dict-preview-node { display: inline-flex; align-items: center; gap: 8px; }
.dict-preview-node code { font-family: var(--mono); font-size: 11px; color: var(--muted); }
.cell-main { display: flex; align-items: center; gap: 6px; font-weight: 500; }
.cell-sub { font-size: 12px; color: var(--muted); }
@media (max-width: 1100px) {
  .dict-layout { grid-template-columns: minmax(0, 1fr); }
}
</style>
