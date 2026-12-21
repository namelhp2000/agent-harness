<script setup lang="ts">
import { computed, ref } from 'vue'
import { ArrowDown, ArrowRight } from '@element-plus/icons-vue'
import type { TimelineItem } from '../types'
import MarkdownView from './MarkdownView.vue'

const props = defineProps<{
  item: TimelineItem
  /** agent.showReasoning：关闭时不渲染思考区。 */
  showReasoning: boolean
  /** 本轮仍在流式输出的最后一条消息：思考区自动展开。 */
  live: boolean
  /** 是否允许「编辑重发」（历史回放的用户消息、且当前没有运行）。 */
  canRetry?: boolean
}>()

const emit = defineEmits<{
  (e: 'toggle-reasoning'): void
  (e: 'retry'): void
}>()

const isUser = computed(() => props.item.type === 'user')
const reasoningOpen = computed(() => Boolean(props.item.reasoning) && !props.item.reasoningCollapsed)
const reasoningLabel = computed(() => (props.live && !props.item.text ? '思考中…' : '思考过程'))
const copied = ref(false)

/** 整条消息复制：代码块另有独立复制按钮，这里覆盖正文整体取用。 */
async function copyMessage() {
  const text = props.item.text || ''
  if (!text) return
  let ok = false
  try {
    await navigator.clipboard.writeText(text)
    ok = true
  } catch {
    try {
      const area = document.createElement('textarea')
      area.value = text
      area.style.position = 'fixed'
      area.style.opacity = '0'
      document.body.appendChild(area)
      area.select()
      ok = document.execCommand('copy')
      document.body.removeChild(area)
    } catch {
      ok = false
    }
  }
  copied.value = ok
  window.setTimeout(() => { copied.value = false }, 1600)
}

function formatBytes(bytes?: number | null) {
  if (!bytes) return ''
  if (bytes < 1024) return `${bytes} B`
  return bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)}MB` : `${Math.round(bytes / 1024)}KB`
}
</script>

<template>
  <div class="msg" :class="isUser ? 'user' : 'assistant'">
    <div class="msg-avatar" aria-hidden="true">{{ isUser ? '你' : 'AI' }}</div>
    <div class="msg-body">
      <div
        v-if="!isUser && item.reasoning && showReasoning"
        class="reasoning" :class="{ open: reasoningOpen, live }"
      >
        <button
          class="reasoning-head" type="button" :aria-expanded="reasoningOpen"
          :title="reasoningOpen ? '收起思考过程' : '展开思考过程'"
          @click="emit('toggle-reasoning')"
        >
          <span v-if="live" class="reasoning-dot" aria-hidden="true" />
          <span>{{ reasoningLabel }}</span>
          <span class="reasoning-meta">{{ item.reasoning.length }} 字</span>
          <el-icon class="reasoning-chevron"><component :is="reasoningOpen ? ArrowDown : ArrowRight" /></el-icon>
        </button>
        <div v-show="reasoningOpen" class="reasoning-body">{{ item.reasoning }}</div>
      </div>
      <div v-if="item.images && item.images.length" class="msg-images">
        <el-image
          v-for="(image, index) in item.images" :key="`${item.id}-img-${index}`"
          class="msg-image" :src="image.url" fit="cover"
          :title="`${image.name || '图片'} ${image.mediaType || ''} ${formatBytes(image.sizeBytes)}`"
          :preview-src-list="item.images.map((entry) => entry.url)"
          :initial-index="index" preview-teleported hide-on-click-modal
        />
      </div>
      <div v-if="item.text" class="bubble">
        <MarkdownView :text="item.text" :collapsible="true" :streaming="live" />
      </div>
      <div v-if="item.text" class="msg-actions">
        <button type="button" class="msg-action" :aria-label="copied ? '已复制消息' : '复制消息'" @click="copyMessage">
          {{ copied ? '已复制' : '复制' }}
        </button>
        <button
          v-if="isUser && canRetry" type="button" class="msg-action msg-retry"
          aria-label="编辑重发：截断这条消息之后的历史并重新发送（原历史保存为分支）" @click="emit('retry')"
        >编辑重发</button>
      </div>
    </div>
  </div>
</template>
