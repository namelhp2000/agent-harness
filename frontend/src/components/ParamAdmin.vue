<script setup lang="ts">
import { onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Delete, Edit, Plus, Refresh, Search, View } from '@element-plus/icons-vue'
import { api, ApiError } from '../api'
import type { AdminParameter } from '../types'
import PermissionButton from './PermissionButton.vue'
import ListPager from './ListPager.vue'

defineProps<{ modelValue?: boolean; inline?: boolean }>()

const loading = ref(false)
const keyword = ref('')
const group = ref('')
const groups = ref<string[]>([])
const valueTypes = ref<string[]>(['string', 'number', 'bool', 'json', 'secret'])
const items = ref<AdminParameter[]>([])
const page = ref(1)
const pageSize = ref(20)
const total = ref(0)
const cacheInfo = ref<{ version: number; loadedAt?: string | null; count: number } | null>(null)

const editorVisible = ref(false)
const editing = ref<AdminParameter | null>(null)
const saving = ref(false)
const form = reactive({
  key: '', group: 'general', name: '', valueType: 'string', paramValue: '',
  description: '', isPublic: false, isEditable: true,
})

const previewVisible = ref(false)
const preview = ref<AdminParameter | null>(null)

onMounted(() => { void load() })

let timer: number | undefined
watch(keyword, () => {
  window.clearTimeout(timer)
  timer = window.setTimeout(() => { page.value = 1; void load() }, 300)
})
watch(group, () => { page.value = 1; void load() })

async function load() {
  loading.value = true
  try {
    const result = await api.adminParams({
      group: group.value || undefined,
      keyword: keyword.value || undefined,
      page: page.value,
      pageSize: pageSize.value,
    })
    items.value = result.items
    total.value = result.total
    groups.value = result.groups || []
    if (result.valueTypes?.length) valueTypes.value = result.valueTypes
    cacheInfo.value = result.cache || null
  } catch (error) {
    fail(error)
  } finally {
    loading.value = false
  }
}

function openCreate() {
  editing.value = null
  Object.assign(form, {
    key: '', group: group.value || 'general', name: '', valueType: 'string', paramValue: '',
    description: '', isPublic: false, isEditable: true,
  })
  editorVisible.value = true
}

function openEdit(row: AdminParameter) {
  editing.value = row
  Object.assign(form, {
    key: row.key, group: row.group, name: row.name, valueType: row.valueType, paramValue: '',
    description: row.description || '', isPublic: row.isPublic, isEditable: row.isEditable,
  })
  editorVisible.value = true
}

async function save() {
  if (!form.name.trim()) {
    ElMessage.warning('请填写参数名称')
    return
  }
  if (editing.value && !editing.value.isEditable) {
    ElMessage.warning('该参数已设为只读，请先关闭“允许运行时修改”再保存')
    return
  }
  if (!editing.value && !/^[A-Za-z0-9._-]{1,128}$/.test(form.key.trim())) {
    ElMessage.warning('参数键只能包含字母、数字、点、短横线与下划线')
    return
  }
  if (!editing.value && form.valueType === 'secret' && !form.paramValue) {
    ElMessage.warning('敏感参数必须提供初始值')
    return
  }
  saving.value = true
  const payload = {
    key: form.key.trim(),
    group: form.group,
    name: form.name,
    valueType: form.valueType,
    paramValue: form.paramValue,
    description: form.description,
    isPublic: form.isPublic,
    isEditable: form.isEditable,
  }
  try {
    if (editing.value) {
      await api.updateParam(editing.value.key, payload)
      ElMessage.success('参数已保存，修改即时生效')
    } else {
      await api.createParam(payload)
      ElMessage.success('参数已创建')
    }
    editorVisible.value = false
    await load()
  } catch (error) {
    fail(error)
  } finally {
    saving.value = false
  }
}

async function remove(row: AdminParameter) {
  try {
    await ElMessageBox.confirm(
      `确认删除参数「${row.name}」(${row.key})？读取该参数的代码会回退到默认值。`,
      '删除参数',
      { type: 'warning' },
    )
    await api.deleteParam(row.key)
    ElMessage.success('参数已删除')
    await load()
  } catch (error) {
    if (error !== 'cancel') fail(error)
  }
}

function openPreview(row: AdminParameter) {
  preview.value = row
  previewVisible.value = true
}

function typeText(type: string): string {
  return ({ string: '字符串', number: '数字', bool: '布尔', json: 'JSON', secret: '敏感值' } as Record<string, string>)[type] || type
}

function fail(error: unknown) {
  ElMessage.error(error instanceof ApiError || error instanceof Error ? error.message : String(error))
}
</script>

<template>
  <section class="page-panel param-admin">
    <div class="inline-page-head">
      <h2>系统参数</h2>
      <p>
        参数存放在 <code>ah_sys_params</code>：支持分组、值类型（string / number / bool / json / secret）、前端可读与运行时可编辑。
        敏感值使用 AES-GCM 加密落库、接口只返回掩码；修改后缓存立即失效，消费方下一次读取即生效。
      </p>
    </div>

    <div class="admin-toolbar">
      <div>
        <b>参数列表</b>
        <span class="admin-sub">
          {{ total }} 项
          <template v-if="cacheInfo"> · 缓存 v{{ cacheInfo.version }} / {{ cacheInfo.count }} 项</template>
        </span>
      </div>
      <div class="toolbar-actions">
        <el-select v-model="group" size="small" clearable placeholder="全部分组" style="width: 140px">
          <el-option v-for="item in groups" :key="item" :label="item" :value="item" />
        </el-select>
        <el-input
          v-model="keyword" size="small" clearable :prefix-icon="Search"
          placeholder="搜索键 / 名称 / 说明" style="width: 220px"
        />
        <el-button size="small" :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
        <PermissionButton code="params.create" size="small" type="primary" :icon="Plus" @click="openCreate">
          新增参数
        </PermissionButton>
      </div>
    </div>

    <el-table v-loading="loading" :data="items" size="small" row-key="key" max-height="520">
      <el-table-column label="参数" min-width="240">
        <template #default="{ row }">
          <div class="cell-main">
            {{ row.name }}
            <el-tag v-if="row.isSystem" size="small" type="info" effect="plain">内置</el-tag>
            <el-tag v-if="row.isSecret" size="small" type="danger" effect="plain">敏感</el-tag>
            <el-tag v-if="row.isPublic" size="small" type="success" effect="plain">前端可读</el-tag>
          </div>
          <div class="cell-sub"><code>{{ row.key }}</code> · {{ row.group }}</div>
        </template>
      </el-table-column>
      <el-table-column label="值" min-width="210">
        <template #default="{ row }">
          <span v-if="row.isSecret" class="secret-value">
            <code>{{ row.value || '（未设置）' }}</code>
            <el-tag v-if="row.encrypted" size="small" type="warning" effect="plain">AES-GCM</el-tag>
          </span>
          <code v-else class="param-value">{{ row.value || '—' }}</code>
          <div class="cell-sub">{{ typeText(row.valueType) }} · {{ row.isEditable ? '可修改' : '只读' }}</div>
        </template>
      </el-table-column>
      <el-table-column label="说明" min-width="220" show-overflow-tooltip>
        <template #default="{ row }"><span class="cell-sub">{{ row.description || '—' }}</span></template>
      </el-table-column>
      <el-table-column label="更新" width="150">
        <template #default="{ row }">
          <div class="cell-sub">{{ row.updatedBy || '—' }}</div>
          <div class="cell-sub">{{ row.updatedAt?.replace('T', ' ').slice(0, 19) }}</div>
        </template>
      </el-table-column>
      <el-table-column label="操作" width="190" fixed="right" align="right">
        <template #default="{ row }">
          <el-button text size="small" :icon="View" @click="openPreview(row)">预览</el-button>
          <PermissionButton code="params.edit" text size="small" type="primary" :icon="Edit" @click="openEdit(row)">编辑</PermissionButton>
          <PermissionButton
            v-if="!row.isSystem" code="params.delete" text size="small" type="danger" :icon="Delete"
            @click="remove(row)"
          >删除</PermissionButton>
        </template>
      </el-table-column>
      <template #empty>
        <div class="config-empty">
          <b>没有匹配的系统参数</b>
          <span>可新增参数，或清空分组与搜索条件。</span>
        </div>
      </template>
    </el-table>
    <ListPager
      v-model:page="page" v-model:page-size="pageSize" :total="total"
      :disabled="loading" :page-sizes="[10, 20, 50, 100]" @change="load"
    />

    <el-dialog
      v-model="editorVisible" :title="editing ? `编辑参数 · ${editing.key}` : '新增系统参数'"
      width="580px" append-to-body
    >
      <el-form label-width="110px">
        <el-form-item label="参数键" required>
          <el-input v-model="form.key" :disabled="Boolean(editing)" placeholder="如 notifications.pageSize.default" />
        </el-form-item>
        <el-form-item label="分组">
          <el-input v-model="form.group" maxlength="64" placeholder="general" />
        </el-form-item>
        <el-form-item label="名称" required><el-input v-model="form.name" maxlength="128" /></el-form-item>
        <el-form-item label="值类型">
          <el-select v-model="form.valueType" style="width: 100%">
            <el-option v-for="item in valueTypes" :key="item" :label="`${item}（${typeText(item)}）`" :value="item" />
          </el-select>
        </el-form-item>
        <el-form-item :label="form.valueType === 'secret' ? '参数值' : '参数值'">
          <el-input
            v-model="form.paramValue" :type="form.valueType === 'secret' ? 'password' : 'text'" show-password
            :placeholder="editing?.isSecret ? '留空表示保留原密文（不回显）' : 'number/bool/json 会按类型校验'"
          />
          <span v-if="form.valueType === 'secret'" class="admin-sub">加密后落库，读取接口只返回 ******</span>
          <span v-if="form.key.trim() === 'agent.runTimeoutSeconds'" class="admin-sub">
            单轮运行墙钟预算：0 表示不限制，其余填 60-86400 秒（默认 3600）。保存后下一次运行即生效（无需重启），不影响 SSE 心跳与反问/审批等待
          </span>
        </el-form-item>
        <el-form-item label="说明">
          <el-input v-model="form.description" type="textarea" :rows="2" maxlength="512" show-word-limit />
        </el-form-item>
        <el-form-item label="前端可读">
          <el-switch v-model="form.isPublic" />
          <span class="admin-sub">开启后登录用户可通过 /api/system/params 读取（secret 永不返回明文）</span>
        </el-form-item>
        <el-form-item label="允许修改">
          <el-switch v-model="form.isEditable" />
          <span class="admin-sub">关闭后管理接口拒绝修改该参数</span>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editorVisible = false">取消</el-button>
        <el-button type="primary" :loading="saving" @click="save">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog v-model="previewVisible" title="参数预览" width="520px" append-to-body>
      <el-descriptions v-if="preview" :column="1" border size="small">
        <el-descriptions-item label="参数键"><code>{{ preview.key }}</code></el-descriptions-item>
        <el-descriptions-item label="名称">{{ preview.name }}</el-descriptions-item>
        <el-descriptions-item label="分组">{{ preview.group }}</el-descriptions-item>
        <el-descriptions-item label="值类型">{{ typeText(preview.valueType) }}</el-descriptions-item>
        <el-descriptions-item label="值">
          <code>{{ preview.value || '（空）' }}</code>
          <el-tag v-if="preview.isSecret" size="small" type="danger" effect="plain" style="margin-left: 6px">已脱敏</el-tag>
        </el-descriptions-item>
        <el-descriptions-item label="前端可读">{{ preview.isPublic ? '是' : '否' }}</el-descriptions-item>
        <el-descriptions-item label="允许修改">{{ preview.isEditable ? '是' : '否' }}</el-descriptions-item>
        <el-descriptions-item label="说明">{{ preview.description || '—' }}</el-descriptions-item>
        <el-descriptions-item label="最后更新">
          {{ preview.updatedBy || '—' }} · {{ preview.updatedAt?.replace('T', ' ').slice(0, 19) }}
        </el-descriptions-item>
      </el-descriptions>
    </el-dialog>
  </section>
</template>

<style scoped>
.cell-main { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; font-weight: 500; }
.cell-sub { font-size: 12px; color: var(--muted); }
.param-value { font-family: var(--mono); font-size: 12px; word-break: break-all; }
.secret-value { display: inline-flex; align-items: center; gap: 6px; }
</style>
