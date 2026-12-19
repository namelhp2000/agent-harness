<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ArrowDown, ArrowRight, Tools } from '@element-plus/icons-vue'
import type { TimelineItem } from '../types'
import ToolCard from './ToolCard.vue'

const props = withDefaults(defineProps<{
  items: TimelineItem[]
  /** web.chat.collapseToolDetails=false：历史分组默认展开。 */
  defaultOpen?: boolean
}>(), {
  defaultOpen: false,
})

/**
 * 连续工具调用合并为一条时间线摘要：
 * - 历史分组默认收起，只保留次数/总耗时/成功失败；
 * - 运行中的分组自动展开，运行中的工具始终可见；
 * - 审批拒绝 / 失败的工具即使在收起态也直接展示，避免关键状态被折叠隐藏。
 */
const open = ref(props.defaultOpen)

const runningCount = computed(() => props.items.filter((item) => item.status === 'running').length)
const okCount = computed(() => props.items.filter((item) => item.status === 'done').length)
const failCount = computed(() => props.items.filter((item) => item.status === 'error').length)
const deniedCount = computed(() => props.items.filter((item) => item.status === 'denied').length)
const cancelledCount = computed(() => props.items.filter((item) => item.status === 'cancelled').length)
const totalDurationMs = computed(() => props.items.reduce((sum, item) => sum + (item.durationMs || 0), 0))
/** 亚百毫秒的耗时对用户没有信息量，收起态直接省略，减少头部噪音。 */
const showDuration = computed(() => totalDurationMs.value >= 100)
const durationText = computed(() => (totalDurationMs.value >= 1000
  ? `${(totalDurationMs.value / 1000).toFixed(2)} s`
  : `${Math.round(totalDurationMs.value)} ms`))

/** 收起态也要能看出"调了哪些工具"，避免只剩次数与成功数。 */
const nameSummary = computed(() => {
  const names: string[] = []
  for (const item of props.items) {
    const name = (item.name || '未知工具').trim()
    if (!names.includes(name)) names.push(name)
  }
  if (!names.length) return ''
  return names.length <= 2 ? names.join('、') : `${names.slice(0, 2).join('、')} 等 ${names.length} 个`
})

/** 收起态只显示“失败 1”看不出是哪个工具；把失败/拒绝的工具名直接带进组头。 */
const failSummary = computed(() => {
  const names = props.items
    .filter((item) => item.status === 'error' || item.status === 'denied')
    .map((item) => (item.name || '未知工具').trim())
  const unique = names.filter((name, index) => names.indexOf(name) === index)
  return unique.slice(0, 2).join('、') + (unique.length > 2 ? ` 等 ${unique.length} 个` : '')
})

const visibleItems = computed(() => {
  if (open.value) return props.items
  return props.items.filter((item) => item.status !== 'done' || item.denied)
})

watch(runningCount, (count, previous) => {
  if (count > 0) {
    open.value = true
  } else if ((previous ?? 0) > 0 && !props.defaultOpen) {
    // 本轮工具全部结束：回到默认收起，避免历史分组常驻占用正文。
    open.value = false
  }
}, { immediate: true })

const hintText = computed(() => (open.value ? '收起' : '展开'))

/** edit_file 的 unified diff：展开分组后直接看清改动，不再要求二次展开。 */
function isDiff(item: TimelineItem) {
  const text = item.result || ''
  return text.startsWith('--- a/') && text.includes('\n+++ b/')
}
</script>

<template>
  <div class="tool-group">
    <button
      type="button" class="tool-group-head" :aria-expanded="open"
      :aria-label="`工具调用 ${items.length} 次${nameSummary ? `：${nameSummary}` : ''}，${hintText}`"
      @click="open = !open"
    >
      <el-icon><Tools /></el-icon>
      <span class="tool-group-title">工具调用 · {{ items.length }} 次</span>
      <span v-if="nameSummary" class="tool-group-names">{{ nameSummary }}</span>
      <span v-if="showDuration" class="tool-group-duration">{{ durationText }}</span>
      <span v-if="okCount" class="tool-group-state ok">成功 {{ okCount }}</span>
      <span v-if="failCount" class="tool-group-state error">失败 {{ failCount }}</span>
      <span v-if="deniedCount" class="tool-group-state denied">拒绝 {{ deniedCount }}</span>
      <span v-if="cancelledCount" class="tool-group-state muted">取消 {{ cancelledCount }}</span>
      <span v-if="runningCount" class="tool-group-state running">运行中 {{ runningCount }}</span>
      <span v-if="failSummary && !open" class="tool-group-fail">{{ failSummary }}</span>
      <span class="top-spacer" />
      <span class="tool-group-hint">{{ hintText }}</span>
      <el-icon><component :is="open ? ArrowDown : ArrowRight" /></el-icon>
    </button>
    <div v-if="visibleItems.length" class="tool-group-body">
      <ToolCard
        v-for="tool in visibleItems" :key="tool.id" :item="tool"
        :default-open="defaultOpen || isDiff(tool)"
      />
    </div>
  </div>
</template>
