<script setup lang="ts">
import { computed, ref } from 'vue'
import { ArrowDown, ArrowUp, Loading, SuccessFilled, CircleCloseFilled } from '@element-plus/icons-vue'
import type { TimelineItem } from '../types'

const props = defineProps<{ item: TimelineItem }>()
const open = ref(false)

const prettyArgs = computed(() => {
  if (!props.item.arguments) return '（无参数）'
  try {
    return JSON.stringify(JSON.parse(props.item.arguments), null, 2)
  } catch {
    return props.item.arguments
  }
})

const hasResult = computed(() => props.item.result !== undefined && props.item.result !== null)
const statusText = computed(() => {
  if (props.item.status === 'running') return '执行中'
  if (props.item.isError) return '失败'
  return props.item.durationMs != null ? `${props.item.durationMs} ms` : '完成'
})
</script>

<template>
  <div class="tool-card" :class="{ error: item.isError }">
    <div class="tool-head" @click="open = !open" style="cursor: pointer">
      <el-icon v-if="item.status === 'running'" class="is-loading" color="#fbbf24"><Loading /></el-icon>
      <el-icon v-else-if="item.isError" color="#fb7185"><CircleCloseFilled /></el-icon>
      <el-icon v-else color="#34d399"><SuccessFilled /></el-icon>
      <span class="tool-name">{{ item.name || item.callId }}</span>
      <span v-if="item.category" class="tool-cat">{{ item.category }}</span>
      <span class="tool-status">{{ statusText }}</span>
      <el-icon><ArrowDown v-if="!open" /><ArrowUp v-else /></el-icon>
    </div>
    <template v-if="open">
      <div class="tool-section-label">参数</div>
      <pre>{{ prettyArgs }}</pre>
      <template v-if="hasResult">
        <div class="tool-section-label">结果</div>
        <pre :style="item.isError ? 'color:#fda4af' : ''">{{ item.result }}</pre>
      </template>
    </template>
  </div>
</template>
