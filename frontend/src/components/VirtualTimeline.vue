<script setup lang="ts" generic="T extends { id: string }">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'

/**
 * 变高虚拟列表：只渲染视口附近的条目，用估算高度 + 实测高度做前缀和定位。
 * - 未测量的条目用 estimate 占位，进入 overscan 后由 ResizeObserver 实测并修正；
 * - 上方条目高度变化时补偿 scrollTop，阅读位置不跳；
 * - 原本贴底时，高度修正后继续保持贴底（流式追加不脱底）。
 *
 * 消息组由调用方通过默认插槽渲染，本组件不关心内容结构。
 */
const props = withDefaults(defineProps<{
  items: T[]
  estimate?: number
  overscan?: number
  scrollElement?: HTMLElement | null
  /** 会话/视图标识：变化时丢弃高度缓存，避免不同会话的 `history-N` 键互相污染。 */
  resetKey?: string
}>(), {
  estimate: 120,
  overscan: 600,
})

defineSlots<{ default?: (props: { item: T; index: number }) => unknown }>()

const emit = defineEmits<{ (event: 'rendered', start: number, end: number): void }>()

const root = ref<HTMLElement | null>(null)
const scrollTop = ref(0)
const viewportHeight = ref(600)
const heights = ref<Record<string, number>>({})
const rowElements = new Map<number, HTMLElement>()
let resizeObserver: ResizeObserver | null = null
let scrollTarget: HTMLElement | null = null
let frame = 0
/**
 * 是否跟随底部：只有用户本来就在底部时才在高度修正后继续贴底。
 * 用户主动上翻后必须保持当前位置，否则高度测量回调会把视口拉回底部。
 */
let stickBottom = true

/** 前缀和：offsets[i] 是第 i 条的顶部位置；长度始终为 items.length + 1。 */
const offsets = computed<number[]>(() => {
  const result = new Array<number>(props.items.length + 1)
  result[0] = 0
  for (let index = 0; index < props.items.length; index += 1) {
    const key = props.items[index].id
    result[index + 1] = result[index] + (heights.value[key] || props.estimate)
  }
  return result
})

const totalHeight = computed(() => offsets.value[props.items.length] || 0)

/** 找到最后一个 offsets[i] <= value 的 i（即当前滚动位置对应的条目）。 */
function locate(value: number): number {
  const table = offsets.value
  let low = 0
  let high = props.items.length
  while (low < high) {
    const middle = Math.floor((low + high + 1) / 2)
    if (table[middle] <= value) low = middle
    else high = middle - 1
  }
  return Math.min(low, Math.max(0, props.items.length - 1))
}

const startIndex = computed(() => {
  if (!props.items.length) return 0
  return locate(Math.max(0, scrollTop.value - props.overscan))
})

const endIndex = computed(() => {
  if (!props.items.length) return 0
  return Math.min(props.items.length, locate(scrollTop.value + viewportHeight.value + props.overscan) + 1)
})

const rows = computed(() => props.items
  .slice(startIndex.value, endIndex.value)
  .map((item, offset) => ({ item, index: startIndex.value + offset })))

const topHeight = computed(() => offsets.value[startIndex.value] || 0)
const bottomHeight = computed(() => Math.max(0, totalHeight.value - (offsets.value[endIndex.value] || 0)))

function isAtBottom(): boolean {
  if (!scrollTarget) return true
  return scrollTarget.scrollHeight - scrollTarget.scrollTop - scrollTarget.clientHeight < 80
}

function syncViewport() {
  if (!scrollTarget) return
  scrollTop.value = scrollTarget.scrollTop
  viewportHeight.value = scrollTarget.clientHeight || 600
}

function onScroll() {
  if (frame) return
  frame = requestAnimationFrame(() => {
    frame = 0
    syncViewport()
    stickBottom = isAtBottom()
  })
}

/** 记录实测高度；上方条目变高/变矮时补偿滚动位置，贴底由 totalHeight 监听统一处理。 */
function measure(index: number, height: number) {
  const item = props.items[index]
  if (!item || height <= 0) return
  const previous = heights.value[item.id]
  if (previous === height) return
  heights.value = { ...heights.value, [item.id]: height }
  if (!scrollTarget || !previous) return
  if (index < startIndex.value) {
    // 视口上方条目高度变化：补偿滚动位置，视觉锚点不动。
    scrollTarget.scrollTop += height - previous
  }
}

function setRow(index: number, element: Element | null) {
  const previous = rowElements.get(index)
  if (previous && previous !== element) {
    resizeObserver?.unobserve(previous)
    rowElements.delete(index)
  }
  if (!(element instanceof HTMLElement)) return
  rowElements.set(index, element)
  element.dataset.vindex = String(index)
  resizeObserver?.observe(element)
  measure(index, element.offsetHeight)
}

function disconnectRows() {
  for (const element of rowElements.values()) resizeObserver?.unobserve(element)
  rowElements.clear()
}

function measureAll() {
  for (const [index, element] of rowElements) {
    if (index < props.items.length) measure(index, element.offsetHeight)
  }
}

watch(totalHeight, async () => {
  // 只有用户本来就在底部（流式追加/首次加载）时才在高度修正后继续贴底。
  if (!stickBottom || !scrollTarget) return
  await nextTick()
  if (stickBottom && scrollTarget) scrollTarget.scrollTop = scrollTarget.scrollHeight
})

watch(rows, async () => {
  emit('rendered', startIndex.value, endIndex.value)
  await nextTick()
  measureAll()
})

watch(() => props.resetKey, async () => {
  heights.value = {}
  scrollTop.value = 0
  await nextTick()
  measureAll()
})

watch(() => props.items.length, async (length, previous) => {
  // 切换会话（列表整体变短）时丢弃旧高度缓存，避免不同会话的高度互相污染。
  if (length < previous) heights.value = {}
  await nextTick()
  measureAll()
})

watch(() => props.scrollElement, (element) => {
  if (scrollTarget === element) return
  scrollTarget?.removeEventListener('scroll', onScroll)
  scrollTarget = element || null
  stickBottom = true
  if (scrollTarget) {
    scrollTarget.addEventListener('scroll', onScroll, { passive: true })
    syncViewport()
    void nextTick(() => { if (scrollTarget) scrollTarget.scrollTop = scrollTarget.scrollHeight })
  }
}, { immediate: true })

onMounted(() => {
  if (typeof ResizeObserver !== 'undefined') {
    resizeObserver = new ResizeObserver((entries) => {
      for (const entry of entries) {
        const element = entry.target as HTMLElement
        const index = Number(element.dataset.vindex)
        if (Number.isInteger(index)) measure(index, element.offsetHeight)
      }
    })
    for (const [index, element] of rowElements) {
      resizeObserver.observe(element)
      measure(index, element.offsetHeight)
    }
  }
  syncViewport()
})

onBeforeUnmount(() => {
  scrollTarget?.removeEventListener('scroll', onScroll)
  if (frame) cancelAnimationFrame(frame)
  disconnectRows()
  resizeObserver?.disconnect()
  resizeObserver = null
})

/** 回到底部（供父组件在发送/切换会话后调用）。 */
async function scrollToBottom() {
  stickBottom = true
  await nextTick()
  if (scrollTarget) scrollTarget.scrollTop = scrollTarget.scrollHeight
  syncViewport()
  await nextTick()
  measureAll()
  if (scrollTarget) scrollTarget.scrollTop = scrollTarget.scrollHeight
}

/** 定位到指定条目（会话内查找用）。 */
async function scrollToIndex(index: number) {
  if (index < 0 || index >= props.items.length) return
  stickBottom = false
  await nextTick()
  if (scrollTarget) {
    scrollTarget.scrollTop = offsets.value[index]
    syncViewport()
  }
  await nextTick()
  measureAll()
}

function scrollToKey(id: string) {
  const index = props.items.findIndex((item) => item.id === id)
  if (index >= 0) void scrollToIndex(index)
}

defineExpose({ scrollToBottom, scrollToIndex, scrollToKey, totalHeight })
</script>

<template>
  <div ref="root" class="vlist" :data-total="items.length">
    <div class="vlist-spacer" :style="{ height: `${topHeight}px` }" aria-hidden="true" />
    <div
      v-for="row in rows" :key="row.item.id" class="vlist-row"
      :ref="(element) => setRow(row.index, element as Element | null)"
    >
      <slot :item="row.item" :index="row.index" />
    </div>
    <div class="vlist-spacer" :style="{ height: `${bottomHeight}px` }" aria-hidden="true" />
  </div>
</template>
