<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Bell, Refresh, Warning } from '@element-plus/icons-vue'
import { ElMessage } from 'element-plus'
import { api } from '../api'
import type { NotificationItem } from '../types'
import ListPager from './ListPager.vue'
import DictTag from './DictTag.vue'

const props = defineProps<{ modelValue: boolean }>()
const emit = defineEmits<{
  (e: 'update:modelValue', value: boolean): void
  (e: 'changed', unread: number): void
  (e: 'navigate', path: string): void
}>()

const filter = ref<'all' | 'unread' | 'announcement' | 'alert'>('all')
const items = ref<NotificationItem[]>([])
const page = ref(1)
const pageSize = 20
const total = ref(0)
const unread = ref(0)
const loading = ref(false)
const error = ref('')

const levelMeta: Record<string, { text: string; type: 'info' | 'success' | 'warning' | 'danger' }> = {
  info: { text: '提示', type: 'info' },
  warning: { text: '警告', type: 'warning' },
  error: { text: '错误', type: 'danger' },
}

const emptyText = computed(() => filter.value === 'unread' ? '没有未读通知' : '暂无通知')

watch(() => props.modelValue, (open) => {
  if (open) {
    page.value = 1
    void load()
  }
})

watch(filter, () => {
  page.value = 1
  void load()
})

async function load() {
  loading.value = true
  error.value = ''
  try {
    const type = filter.value === 'announcement' || filter.value === 'alert' ? filter.value : undefined
    const result = await api.notifications({
      type,
      unread: filter.value === 'unread',
      page: page.value,
      pageSize,
    })
    items.value = result.items || []
    total.value = result.total || 0
    unread.value = result.unread || 0
    emit('changed', unread.value)
  } catch (caught) {
    error.value = caught instanceof Error ? caught.message : String(caught)
  } finally {
    loading.value = false
  }
}

async function refresh() {
  await load()
}

async function markRead(item: NotificationItem) {
  if (item.read) return
  try {
    await api.markNotificationRead(item.id)
    item.read = true
    unread.value = Math.max(0, unread.value - 1)
    emit('changed', unread.value)
    if (filter.value === 'unread') {
      items.value = items.value.filter((row) => row.id !== item.id)
      total.value = Math.max(0, total.value - 1)
    }
  } catch (caught) {
    ElMessage.error(caught instanceof Error ? caught.message : String(caught))
  }
}

async function markAll() {
  if (!unread.value) return
  try {
    const result = await api.markAllNotificationsRead()
    ElMessage.success(`已标记 ${result.marked} 条为已读`)
    await load()
  } catch (caught) {
    ElMessage.error(caught instanceof Error ? caught.message : String(caught))
  }
}

async function openItem(item: NotificationItem) {
  await markRead(item)
  const link = (item.link || '').trim()
  if (!link) return
  if (link.startsWith('http://') || link.startsWith('https://')) {
    window.open(link, '_blank', 'noopener')
    return
  }
  if (link.startsWith('/')) {
    emit('navigate', link)
    emit('update:modelValue', false)
  }
}

function timeText(value?: string | null) {
  if (!value) return ''
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return ''
  return date.toLocaleString('zh-CN', { month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' })
}
</script>

<template>
  <el-drawer
    :model-value="modelValue" size="min(400px, 100%)" direction="rtl"
    :with-header="false" class="notification-drawer" @update:model-value="emit('update:modelValue', $event)"
  >
    <div class="notice-panel">
      <div class="notice-head">
        <div class="notice-title">
          <el-icon><Bell /></el-icon>
          <b>通知</b>
          <el-tag v-if="unread" size="small" type="danger" round>{{ unread }} 未读</el-tag>
        </div>
        <div class="notice-head-actions">
          <el-button text size="small" :icon="Refresh" :loading="loading" @click="refresh">刷新</el-button>
          <el-button text size="small" :disabled="!unread" @click="markAll">全部已读</el-button>
        </div>
      </div>

      <el-radio-group v-model="filter" size="small" class="notice-filters">
        <el-radio-button value="all">全部</el-radio-button>
        <el-radio-button value="unread">未读</el-radio-button>
        <el-radio-button value="announcement">公告</el-radio-button>
        <el-radio-button value="alert">告警</el-radio-button>
      </el-radio-group>

      <div class="notice-body">
        <div v-if="loading && !items.length" class="notice-loading">
          <el-skeleton :rows="6" animated />
        </div>
        <el-alert
          v-else-if="error" type="error" show-icon :closable="false"
          :title="`加载失败：${error}`" class="notice-error"
        >
          <el-button size="small" @click="load">重试</el-button>
        </el-alert>
        <el-empty v-else-if="!items.length" :description="emptyText" :image-size="72" />
        <div v-else class="notice-list">
          <button
            v-for="item in items" :key="item.id" class="notice-item"
            :class="{ unread: !item.read }" @click="openItem(item)"
          >
            <div class="notice-item-head">
              <DictTag
                code="notification.level" :value="item.level"
                :fallback="levelMeta[item.level]?.text" :type="levelMeta[item.level]?.type || 'info'"
              />
              <DictTag
                code="notification.type" :value="item.type"
                :fallback="item.type === 'announcement' ? '公告' : '告警'" effect="plain"
              />
              <span class="notice-time">{{ timeText(item.lastOccurredAt || item.publishAt) }}</span>
              <span v-if="!item.read" class="notice-dot" aria-label="未读" />
            </div>
            <div class="notice-item-title">{{ item.title }}</div>
            <div class="notice-item-body">{{ item.body }}</div>
            <div class="notice-item-foot">
              <span>{{ item.source }}</span>
              <span v-if="item.occurrences > 1">累计 {{ item.occurrences }} 次</span>
              <span v-if="item.link" class="notice-link">查看详情 →</span>
            </div>
          </button>
        </div>
      </div>

      <ListPager
        v-model:page="page" :page-size="pageSize" :total="total"
        :page-sizes="[pageSize]" compact :disabled="loading" @change="load"
      />

      <div class="notice-foot">
        <el-icon><Warning /></el-icon>
        <span>公告与告警按目标范围与有效期过滤；告警为只读状态，普通用户不可删除。</span>
      </div>
    </div>
  </el-drawer>
</template>

<style scoped>
.notice-panel { display: flex; flex-direction: column; height: 100%; min-height: 0; }
.notice-head { display: flex; align-items: center; justify-content: space-between; gap: 10px; padding: 4px 2px 12px; }
.notice-title { display: flex; align-items: center; gap: 8px; }
.notice-title b { font-size: 15px; }
.notice-head-actions { display: flex; gap: 2px; }
.notice-filters { margin-bottom: 10px; }
.notice-filters :deep(.el-radio-button__inner) { padding: 5px 10px; }
.notice-body { flex: 1; overflow-y: auto; min-height: 0; padding-right: 2px; }
.notice-loading { padding-top: 8px; }
.notice-error :deep(.el-alert__content) { display: grid; gap: 8px; }
.notice-list { display: grid; gap: 8px; }
.notice-item {
  display: grid; gap: 6px; width: 100%; text-align: left;
  padding: 12px; border-radius: 11px; cursor: pointer;
  border: 1px solid rgba(148, 163, 184, 0.14);
  background: rgba(148, 163, 184, 0.05); color: inherit; font: inherit;
}
.notice-item:hover { border-color: rgba(109, 124, 255, 0.5); }
.notice-item.unread { background: rgba(109, 124, 255, 0.1); }
.notice-item-head { display: flex; align-items: center; gap: 6px; font-size: 11px; color: var(--muted, #94a3b8); }
.notice-time { margin-left: auto; }
.notice-dot { width: 7px; height: 7px; border-radius: 50%; background: #f87171; }
.notice-item-title { font-size: 13px; font-weight: 600; line-height: 1.4; }
.notice-item-body {
  font-size: 12px; color: var(--muted, #94a3b8); line-height: 1.55;
  display: -webkit-box; -webkit-line-clamp: 3; -webkit-box-orient: vertical; overflow: hidden;
  white-space: pre-wrap; word-break: break-word;
}
.notice-item-foot { display: flex; gap: 10px; font-size: 11px; color: var(--muted, #64748b); flex-wrap: wrap; }
.notice-link { color: var(--accent-text); }
.notice-pager { padding: 10px 0 2px; display: flex; justify-content: center; }
.notice-foot {
  display: flex; gap: 6px; align-items: flex-start;
  padding-top: 10px; margin-top: 6px; border-top: 1px solid rgba(148, 163, 184, 0.12);
  font-size: 11px; color: var(--muted, #64748b); line-height: 1.5;
}
@media (max-width: 520px) {
  .notice-head { align-items: flex-start; flex-direction: column; }
  .notice-head-actions { width: 100%; justify-content: space-between; }
}
</style>
