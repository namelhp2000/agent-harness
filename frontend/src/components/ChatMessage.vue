<script setup lang="ts">
import { computed } from 'vue'
import { ArrowDown, ArrowRight } from '@element-plus/icons-vue'
import type { TimelineItem } from '../types'
import MarkdownView from './MarkdownView.vue'

const props = defineProps<{
  item: TimelineItem
  /** agent.showReasoning：关闭时不渲染思考区。 */
  showReasoning: boolean
  /** 本轮仍在流式输出的最后一条消息：思考区自动展开。 */
  live: boolean
}>()

const emit = defineEmits<{ (e: 'toggle-reasoning'): void }>()

const isUser = computed(() => props.item.type === 'user')
const reasoningOpen = computed(() => Boolean(props.item.reasoning) && !props.item.reasoningCollapsed)
const reasoningLabel = computed(() => (props.live && !props.item.text ? '思考中…' : '思考过程'))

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
          @click="emit('toggle-reasoning')"
        >
          <el-icon><component :is="reasoningOpen ? ArrowDown : ArrowRight" /></el-icon>
          <span>{{ reasoningLabel }}</span>
          <span class="reasoning-meta">{{ item.reasoning.length }} 字</span>
          <span class="reasoning-toggle">{{ reasoningOpen ? '收起' : '展开' }}</span>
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
        <MarkdownView :text="item.text" :collapsible="true" />
      </div>
    </div>
  </div>
</template>
