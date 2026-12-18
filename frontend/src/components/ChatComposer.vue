<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Promotion, Picture, VideoPause } from '@element-plus/icons-vue'
import type { ChatImage, MultimodalInfo, SlashCommand } from '../types'

const props = defineProps<{
  modelValue: string
  injection: string
  running: boolean
  canUse: boolean
  canSend: boolean
  imagesSupported: boolean
  multimodal: MultimodalInfo | null
  pendingImages: ChatImage[]
  imageError: string
  commands: SlashCommand[]
}>()

const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void
  (e: 'update:injection', value: string): void
  (e: 'send'): void
  (e: 'stop'): void
  (e: 'inject'): void
  (e: 'files', files: File[]): void
  (e: 'remove-image', index: number): void
  (e: 'image-unsupported'): void
}>()

const filePicker = ref<HTMLInputElement | null>(null)
const commandIndex = ref(0)

/** 斜杠命令选择：仅在输入以 / 开头且尚未输入空格时展示。 */
const slashVisible = computed(() =>
  !props.running && props.commands.length > 0 && /^\/[^\s]*$/.test(props.modelValue))
const slashMatches = computed(() => {
  const token = props.modelValue.slice(1).toLowerCase()
  return props.commands.filter((item) => item.name.toLowerCase().startsWith(token)).slice(0, 6)
})
watch(slashMatches, () => { commandIndex.value = 0 })

function updateInput(value: string) {
  emit('update:modelValue', value)
}

function pickCommand(command: SlashCommand) {
  updateInput(`/${command.name} `)
  commandIndex.value = 0
}

function onEnter() {
  if (slashVisible.value && slashMatches.value.length > 0) {
    pickCommand(slashMatches.value[Math.min(commandIndex.value, slashMatches.value.length - 1)])
    return
  }
  emit('send')
}

function moveCommand(delta: number) {
  if (!slashVisible.value || slashMatches.value.length === 0) return
  const count = slashMatches.value.length
  commandIndex.value = (commandIndex.value + delta + count) % count
}

function onEscape() {
  if (slashVisible.value) updateInput('')
}

function pickImages() {
  if (!props.imagesSupported) {
    emit('image-unsupported')
    return
  }
  filePicker.value?.click()
}

function onFilesSelected(event: Event) {
  const target = event.target as HTMLInputElement
  const files = Array.from(target.files || [])
  target.value = ''
  if (files.length) emit('files', files)
}

/** 粘贴板中的图片（截图）直接进入待发送列表。 */
function onPaste(event: ClipboardEvent) {
  const files = Array.from(event.clipboardData?.items || [])
    .filter((item) => item.kind === 'file' && item.type.startsWith('image/'))
    .map((item) => item.getAsFile())
    .filter((file): file is File => Boolean(file))
  if (!files.length) return
  event.preventDefault()
  emit('files', files)
}

function removeImage(index: number) {
  emit('remove-image', index)
}

function formatBytes(bytes?: number | null) {
  if (!bytes) return ''
  if (bytes < 1024) return `${bytes} B`
  return bytes >= 1024 * 1024 ? `${(bytes / 1024 / 1024).toFixed(1)}MB` : `${Math.round(bytes / 1024)}KB`
}
</script>

<template>
  <div class="composer">
    <div class="composer-inner">
      <div v-if="running" class="inject-row">
        <el-icon color="var(--warn)"><Promotion /></el-icon>
        <el-input
          :model-value="injection" size="small" placeholder="运行中插话：将在下一次模型调用前注入"
          @update:model-value="(value: string) => emit('update:injection', value)"
          @keydown.enter.exact.prevent="emit('inject')"
        />
        <el-button size="small" :disabled="!injection.trim() || !canUse" @click="emit('inject')">插话</el-button>
      </div>

      <div v-if="pendingImages.length || imageError" class="image-strip">
        <div v-for="(image, index) in pendingImages" :key="`pending-${index}`" class="image-chip">
          <img :src="image.url" :alt="image.name || '待发送图片'" />
          <button type="button" class="image-remove" title="移除图片" @click="removeImage(index)">×</button>
          <span class="image-name">{{ image.name || '图片' }} {{ formatBytes(image.sizeBytes) }}</span>
        </div>
        <div v-if="imageError" class="image-error">{{ imageError }}</div>
      </div>

      <div class="composer-box" @paste="onPaste">
        <div v-if="slashVisible && slashMatches.length" class="command-menu">
          <button
            v-for="(command, index) in slashMatches" :key="command.name" type="button"
            :class="['command-item', { active: index === commandIndex }]"
            @mousedown.prevent="pickCommand(command)" @click="pickCommand(command)"
          >
            <span class="command-name">/{{ command.name }}</span>
            <span class="command-desc">{{ command.description }}</span>
          </button>
          <div class="command-hint">Enter 选择 · Esc 关闭 · 参数写在命令后</div>
        </div>

        <input
          ref="filePicker" class="file-picker" type="file" accept="image/png,image/jpeg,image/webp,image/gif"
          multiple @change="onFilesSelected"
        />
        <el-button
          class="image-button" :icon="Picture" :disabled="running || !canUse"
          :title="imagesSupported ? '添加图片（也支持直接粘贴）' : '当前模型不支持图片'"
          aria-label="添加图片"
          @click="pickImages"
        />
        <el-input
          :model-value="modelValue" type="textarea" :autosize="{ minRows: 2, maxRows: 6 }"
          resize="none"
          :placeholder="imagesSupported ? '输入消息，Enter 发送，Shift+Enter 换行；可直接粘贴图片' : '输入消息，Enter 发送，Shift+Enter 换行'"
          :disabled="running || !canUse"
          @update:model-value="updateInput"
          @keydown.enter.exact.prevent="onEnter"
          @keydown.up.prevent="moveCommand(-1)" @keydown.down.prevent="moveCommand(1)"
          @keydown.esc="onEscape"
        />
        <el-button
          v-if="!running" type="primary" size="large" :icon="Promotion"
          :disabled="!canSend || !canUse" @click="emit('send')"
        >发送</el-button>
        <el-button
          v-else type="danger" size="large" :icon="VideoPause" :disabled="!canUse"
          @click="emit('stop')"
        >停止</el-button>
      </div>

      <div class="composer-hint">
        <span>Enter 发送 · Shift+Enter 换行</span>
        <span v-if="commands.length" class="composer-hint-soft">输入 / 触发命令</span>
        <span v-if="running" class="composer-hint-live">本轮运行中，可插话或停止</span>
      </div>
    </div>
  </div>
</template>
