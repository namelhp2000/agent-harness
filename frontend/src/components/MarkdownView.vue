<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { createMarkdownStreamState, downloadMimeType, highlightCodeElement, renderMarkdownIncremental } from '../markdown'

const props = withDefaults(defineProps<{
  text: string
  /** 是否允许长文本折叠（用户/助手正文都可开启）。 */
  collapsible?: boolean
  /** 折叠阈值：字符数超过该值才显示“展开全文”。 */
  threshold?: number
  /** 是否仍在流式输出：中间态会补齐未闭合标记，结束后按静态重渲染。 */
  streaming?: boolean
}>(), {
  collapsible: true,
  threshold: 1600,
  streaming: false,
})

const expanded = ref(false)
const root = ref<HTMLElement | null>(null)
// 每条消息一份增量渲染状态：流式追加时复用稳定前缀，只重解析尾部。
const streamState = createMarkdownStreamState()
/**
 * 单条消息渲染上限：超过后只渲染前缀。
 * 全文仍保留在状态里（「复制」取全量），避免 4MB 级别的大输出把 DOM/高亮拖到卡死。
 */
const RENDER_LIMIT = 120_000
const clipped = computed(() => (props.text || '').length > RENDER_LIMIT)
const renderText = computed(() => (clipped.value ? (props.text || '').slice(0, RENDER_LIMIT) : (props.text || '')))
const html = computed(() => renderMarkdownIncremental(streamState, renderText.value, props.streaming))
const foldable = computed(() => props.collapsible && !clipped.value && renderText.value.length > props.threshold)

// 离屏代码块不 tokenize：只观察待高亮的 pre，进入视口（含 200px 预取）后再调用 highlight.js。
let observer: IntersectionObserver | null = null
const observed = new WeakSet<Element>()

function scanCodeBlocks() {
  if (!root.value) return
  const blocks = root.value.querySelectorAll('pre[data-highlight-pending]')
  blocks.forEach((block) => {
    if (observer && !observed.has(block)) {
      observed.add(block)
      observer.observe(block)
    }
  })
}

function ensureObserver() {
  if (observer || typeof IntersectionObserver === 'undefined') return
  observer = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue
      const pre = entry.target as HTMLElement
      observer?.unobserve(pre)
      highlightCodeElement(pre)
    }
  }, { rootMargin: '200px 0px' })
}

watch(html, () => { void nextTick(scanCodeBlocks) })

onMounted(() => {
  ensureObserver()
  scanCodeBlocks()
})

onBeforeUnmount(() => {
  observer?.disconnect()
  observer = null
})

/** 代码块动作：事件委托，避免为每个代码块单独绑定。 */
async function onClick(event: MouseEvent) {
  const link = (event.target as HTMLElement | null)?.closest('[data-download]') as HTMLElement | null
  if (link) {
    downloadCodeBlock(link)
    return
  }
  const target = (event.target as HTMLElement | null)?.closest('[data-copy]') as HTMLElement | null
  if (!target) return
  const code = decodeURIComponent(target.dataset.copy || '')
  const ok = await copyText(code)
  const original = target.textContent || '复制'
  target.textContent = ok ? '已复制' : '复制失败'
  window.setTimeout(() => { target.textContent = original }, 1600)
}

/**
 * 下载代码块：内容取自同一份 data-copy（与复制逐字节一致），前端 Blob 生成，
 * 不经过服务器；下载后延迟释放 objectURL，避免部分浏览器拿到空文件。
 */
function downloadCodeBlock(button: HTMLElement): void {
  const block = button.closest('.code-block')
  const source = block?.querySelector('[data-copy]') as HTMLElement | null
  if (!block || !source) return
  const raw = decodeURIComponent(source.dataset.copy || '')
  const name = decodeURIComponent(button.dataset.name || '') || 'snippet.txt'
  const url = URL.createObjectURL(new Blob([raw], { type: downloadMimeType(name) }))
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = name
  anchor.rel = 'noopener'
  document.body.appendChild(anchor)
  anchor.click()
  anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  const original = button.textContent || '下载'
  button.textContent = '已下载'
  window.setTimeout(() => { button.textContent = original }, 1600)
}

async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text)
    return true
  } catch {
    // 非安全上下文/无剪贴板权限时退回 textarea。
    try {
      const area = document.createElement('textarea')
      area.value = text
      area.style.position = 'fixed'
      area.style.opacity = '0'
      document.body.appendChild(area)
      area.select()
      const ok = document.execCommand('copy')
      document.body.removeChild(area)
      return ok
    } catch {
      return false
    }
  }
}
</script>

<template>
  <div ref="root" class="markdown" :class="{ folded: foldable && !expanded }" @click="onClick">
    <p v-if="clipped" class="markdown-clip">
      内容过长，仅渲染前 {{ RENDER_LIMIT.toLocaleString() }} 字（共 {{ text.length.toLocaleString() }} 字）；
      「复制」仍可取全文。
    </p>
    <div class="markdown-body" v-html="html" />
    <button v-if="foldable" type="button" class="fold-toggle" @click.stop="expanded = !expanded">
      {{ expanded ? '收起' : `展开全文（${text.length} 字）` }}
    </button>
  </div>
</template>
