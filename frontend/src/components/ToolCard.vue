<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  ArrowDown, ArrowRight, CircleCheckFilled, CircleCloseFilled, Loading, WarningFilled,
} from '@element-plus/icons-vue'
import type { TimelineItem } from '../types'

const props = withDefaults(defineProps<{
  item: TimelineItem
  /** 是否默认展开参数与结果（web.chat.collapseToolDetails=false 时展开）。 */
  defaultOpen?: boolean
}>(), {
  defaultOpen: false,
})

const open = ref(props.defaultOpen)

const status = computed(() => {
  if (props.item.denied || props.item.status === 'denied') return 'denied'
  if (props.item.status === 'running') return 'running'
  if (props.item.status === 'cancelled') return 'cancelled'
  if (props.item.isError || props.item.status === 'error') return 'error'
  return 'done'
})

const prettyArgs = computed(() => {
  if (!props.item.arguments) return '（无参数）'
  try {
    return JSON.stringify(JSON.parse(props.item.arguments), null, 2)
  } catch {
    return props.item.arguments
  }
})

/** 收起态的参数摘要：只显示键值概要，避免卡片头部被长参数撑开。 */
const argsSummary = computed(() => {
  const raw = (props.item.arguments || '').trim()
  if (!raw) return ''
  try {
    const parsed = JSON.parse(raw)
    if (parsed && typeof parsed === 'object') {
      const text = Object.entries(parsed)
        .map(([key, value]) => {
          const rendered = typeof value === 'string' ? value : JSON.stringify(value)
          return `${key}=${rendered}`
        })
        .join(', ')
      return truncate(text)
    }
  } catch {
    // 非法 JSON 直接按原文截断。
  }
  return truncate(raw)
})

/** 工具分类的中文标签：避免把 general/generic/unknown 等内部值直接暴露给用户。 */
const CATEGORY_LABELS: Record<string, string> = {
  general: '通用',
  generic: '通用',
  file: '文件',
  shell: '命令',
  http: '网络',
  todo: '待办',
  mcp: 'MCP',
  memory: '记忆',
  skill: '技能',
  elicitation: '反问',
  unknown: '未知',
}

const missingName = computed(() => !(props.item.name || '').trim())
const displayName = computed(() => (missingName.value ? '未知工具' : props.item.name!.trim()))
const categoryText = computed(() => {
  if (missingName.value) return '缺少工具名'
  const key = (props.item.category || '').trim()
  return CATEGORY_LABELS[key] || key
})
const unknownToolHint = computed(() => status.value === 'error' && !missingName.value && props.item.category === 'unknown')

const statusText = computed(() => ({
  running: '执行中',
  done: props.item.durationMs != null ? formatDuration(props.item.durationMs) : '完成',
  error: props.item.durationMs != null ? `失败 · ${formatDuration(props.item.durationMs)}` : '失败',
  cancelled: '已取消',
  denied: '审批拒绝',
}[status.value]))

const hasResult = computed(() => props.item.result !== undefined && props.item.result !== null)

/** edit_file 返回 unified diff：按行着色渲染，便于确认改动位置。 */
const diffLines = computed(() => {
  const text = props.item.result || ''
  if (!text.startsWith('--- a/') || !text.includes('\n+++ b/')) return null
  return text.split('\n').slice(0, 400).map((line) => ({
    text: line,
    kind: line.startsWith('+++') || line.startsWith('---')
      ? 'meta'
      : line.startsWith('@@')
        ? 'hunk'
        : line.startsWith('+')
          ? 'add'
          : line.startsWith('-')
            ? 'del'
            : 'ctx',
  }))
})

function truncate(text: string, max = 88) {
  return text.length <= max ? text : `${text.slice(0, max)}…`
}

/** 工具结束返回 diff 时自动展开，避免精确改动被折叠隐藏。 */
watch(() => props.item.result, () => {
  if (diffLines.value) open.value = true
})

function formatDuration(ms: number) {
  return ms >= 1000 ? `${(ms / 1000).toFixed(2)} s` : `${Math.round(ms)} ms`
}

async function copyResult() {
  const text = props.item.result || ''
  try {
    await navigator.clipboard.writeText(text)
  } catch {
    const area = document.createElement('textarea')
    area.value = text
    document.body.appendChild(area)
    area.select()
    document.execCommand('copy')
    document.body.removeChild(area)
  }
}
</script>

<template>
  <div class="tool-card" :class="[status]">
    <button type="button" class="tool-head" @click="open = !open">
      <el-icon v-if="status === 'running'" class="is-loading" color="var(--warn)"><Loading /></el-icon>
      <el-icon v-else-if="status === 'error'" color="var(--danger)"><CircleCloseFilled /></el-icon>
      <el-icon v-else-if="status === 'denied'" color="var(--warn)"><WarningFilled /></el-icon>
      <el-icon v-else-if="status === 'cancelled'" color="var(--muted)"><WarningFilled /></el-icon>
      <el-icon v-else color="var(--ok)"><CircleCheckFilled /></el-icon>
      <span class="tool-name" :class="{ 'is-missing': missingName }" :title="item.callId">{{ displayName }}</span>
      <span v-if="item.category || missingName" class="tool-cat" :class="{ 'is-unknown': missingName || item.category === 'unknown' }">{{ categoryText }}</span>
      <span v-if="item.truncated" class="tool-trunc" title="结果已按结构化预览截断">已截断</span>
      <span v-if="item.spillId" class="tool-spill" :title="`完整内容已落盘：${item.spillId}`">可读取</span>
      <span v-if="argsSummary" class="tool-args-summary" :title="item.arguments">{{ argsSummary }}</span>
      <span class="tool-status">{{ statusText }}</span>
      <el-icon><ArrowDown v-if="!open" /><ArrowRight v-else /></el-icon>
    </button>
    <div v-if="status === 'denied'" class="tool-denied-hint">审批被拒绝，工具未执行。</div>
    <div v-if="missingName" class="tool-name-hint">
      模型未返回工具名（流式 tool_calls 可能丢失 function.name），本次调用未执行。请重试，或检查模型服务的工具调用格式。
    </div>
    <div v-else-if="unknownToolHint" class="tool-name-hint">
      模型请求了不在当前工具表中的工具，本次调用未执行。请让模型改用有效工具名重试。
    </div>
    <template v-if="open">
      <div class="tool-section-label">参数</div>
      <pre>{{ prettyArgs }}</pre>
      <template v-if="hasResult">
        <div class="tool-section-label">
          结果
          <button type="button" class="tool-copy" @click.stop="copyResult">复制</button>
        </div>
        <div v-if="item.truncated" class="tool-trunc-hint">
          结果已按结构化预览截断：原始 {{ item.resultChars ?? '?' }} 字符，保留 {{ item.keptChars ?? '?' }} 字符。
          <template v-if="item.spillId">
            完整内容已落盘 <code>{{ item.spillId }}</code>，可用 <code>read_tool_result</code> 读取。
          </template>
        </div>
        <pre v-if="diffLines" class="tool-diff"><span
          v-for="(line, index) in diffLines" :key="index" :class="line.kind"
        >{{ line.text }}</span></pre>
        <pre v-else :class="{ 'is-error': status === 'error' }">{{ item.result }}</pre>
      </template>
    </template>
  </div>
</template>

<style scoped>
/* 截断/可读取标记：温和提示，不抢状态与工具名的视觉层级。 */
.tool-trunc,
.tool-spill {
  flex: 0 0 auto;
  padding: 0 6px;
  border-radius: 999px;
  border: 1px solid var(--border);
  color: var(--muted);
  font-size: 11px;
  line-height: 18px;
}

.tool-spill {
  color: var(--accent);
  border-color: color-mix(in srgb, var(--accent) 35%, transparent);
}

.tool-trunc-hint {
  margin: 0 0 8px;
  padding: 6px 8px;
  border-radius: 6px;
  background: color-mix(in srgb, var(--accent) 6%, transparent);
  color: var(--muted);
  font-size: 12px;
  line-height: 1.6;
}

.tool-trunc-hint code {
  color: var(--accent);
  font-size: 11px;
}

/* edit_file 的 unified diff 预览：新增/删除/块头分别着色。 */
.tool-diff span {
  display: block;
}

.tool-diff .add {
  color: var(--ok);
}

.tool-diff .del {
  color: var(--danger);
}

.tool-diff .hunk {
  color: var(--accent);
}

.tool-diff .meta {
  color: var(--muted);
}
</style>
