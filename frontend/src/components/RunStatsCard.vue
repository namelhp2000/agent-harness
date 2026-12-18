<script setup lang="ts">
import { computed, ref } from 'vue'
import { ArrowDown, ArrowRight, CircleCheckFilled, CircleCloseFilled, Clock, WarningFilled } from '@element-plus/icons-vue'
import type { RunStats } from '../types'

const props = withDefaults(defineProps<{
  run: RunStats
  /** 是否展示 token 用量（web.chat.showTokenUsage）。 */
  showTokens?: boolean
  /** 流式运行中的实时卡片。 */
  live?: boolean
}>(), {
  showTokens: true,
  live: false,
})

const open = ref(false)
const status = computed(() => props.run.status || 'ok')
const statusText = computed(() => ({
  ok: props.live ? '运行中' : '已完成',
  error: '运行失败',
  cancelled: '已取消',
  denied: '被拒绝',
}[status.value] || status.value))
const durationText = computed(() => formatDuration(props.run.durationMs))
const hasTokens = computed(() => Boolean(props.run.inputTokens || props.run.outputTokens))
/** 上下文占用：结束时会话历史估算 token / 压缩预算。 */
const contextText = computed(() => {
  const tokens = props.run.contextTokens || 0
  const budget = props.run.contextBudget || 0
  if (!tokens) return ''
  return budget > 0 ? `${tokens}/${budget}（${Math.min(100, Math.round((tokens / budget) * 100))}%）` : String(tokens)
})
const timeText = computed(() => {
  if (!props.run.at) return ''
  const date = new Date(props.run.at)
  return Number.isNaN(date.getTime()) ? '' : date.toLocaleString()
})

function formatDuration(ms: number) {
  if (!ms) return '0 ms'
  return ms >= 1000 ? `${(ms / 1000).toFixed(2)} s` : `${Math.round(ms)} ms`
}
</script>

<template>
  <div class="run-card" :class="[status, { live: live }]">
    <button type="button" class="run-head" @click="open = !open">
      <el-icon v-if="status === 'ok'" color="var(--ok)"><CircleCheckFilled /></el-icon>
      <el-icon v-else-if="status === 'error'" color="var(--danger)"><CircleCloseFilled /></el-icon>
      <el-icon v-else-if="status === 'cancelled'" color="var(--muted)"><WarningFilled /></el-icon>
      <el-icon v-else color="var(--warn)"><WarningFilled /></el-icon>
      <span class="run-title">本轮运行</span>
      <span class="run-metrics">
        <span>迭代 {{ run.iterations }}</span>
        <span>工具 {{ run.toolCalls }}</span>
        <span><el-icon><Clock /></el-icon>{{ durationText }}</span>
        <span v-if="showTokens && hasTokens">token {{ run.inputTokens }}/{{ run.outputTokens }}</span>
        <span v-if="contextText" :title="'会话上下文估算 / 压缩预算'">上下文 {{ contextText }}</span>
      </span>
      <span class="run-status">{{ statusText }}</span>
      <el-icon><ArrowDown v-if="!open" /><ArrowRight v-else /></el-icon>
    </button>
    <div v-if="open" class="run-body">
      <div class="run-kv"><span>状态</span><b>{{ statusText }}</b></div>
      <div class="run-kv"><span>迭代次数</span><b>{{ run.iterations }}</b></div>
      <div class="run-kv"><span>工具调用</span><b>{{ run.toolCalls }}</b></div>
      <div class="run-kv"><span>耗时</span><b>{{ durationText }}</b></div>
      <div v-if="showTokens && hasTokens" class="run-kv">
        <span>token（入/出）</span><b>{{ run.inputTokens }} / {{ run.outputTokens }}</b>
      </div>
      <div v-if="contextText" class="run-kv"><span>上下文占用</span><b>{{ contextText }}</b></div>
      <div v-if="timeText" class="run-kv"><span>结束时间</span><b>{{ timeText }}</b></div>
      <div v-if="run.error" class="run-error">{{ run.error }}</div>
    </div>
  </div>
</template>
