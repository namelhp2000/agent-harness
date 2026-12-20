<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ArrowDown, Close, Paperclip, Refresh } from '@element-plus/icons-vue'
import { iconOf } from '../icons'
import type { TabItem } from '../tabs'

/**
 * 浏览器式页签栏：
 * - 拖拽排序（固定页签固定在左侧，不能与普通页签交叉）；
 * - 右键菜单：刷新/固定/关闭/关闭左侧/右侧/其他/全部；
 * - 中键关闭、双击刷新、横向滚轮、键盘切换与 Alt+←/→ 排序。
 * 只负责交互与展示，页签状态由 App 统一持有并持久化。
 */
const props = defineProps<{ tabs: TabItem[]; activeKey: string }>()

const emit = defineEmits<{
  (event: 'activate', key: string): void
  (event: 'close', key: string): void
  (event: 'close-side', key: string, side: 'left' | 'right'): void
  (event: 'close-others', key: string): void
  (event: 'close-all'): void
  (event: 'pin', key: string, pinned: boolean): void
  (event: 'refresh', key: string): void
  (event: 'move', fromKey: string, toKey: string, before: boolean): void
  (event: 'step', key: string, delta: number): void
}>()

const scroller = ref<HTMLElement | null>(null)
const menuEl = ref<HTMLElement | null>(null)
const tabRefs = new Map<string, HTMLElement>()
const menu = ref({ open: false, x: 0, y: 0, key: '' })
const dragKey = ref('')
const dropTarget = ref<{ key: string; before: boolean } | null>(null)

const activeTab = computed(() => props.tabs.find((tab) => tab.key === props.activeKey) || null)
const menuTab = computed(() => props.tabs.find((tab) => tab.key === menu.value.key) || null)

function closableLeft(key: string) {
  const index = props.tabs.findIndex((tab) => tab.key === key)
  return props.tabs.slice(0, Math.max(0, index)).some((tab) => !tab.pinned)
}

function closableRight(key: string) {
  const index = props.tabs.findIndex((tab) => tab.key === key)
  return props.tabs.slice(index + 1).some((tab) => !tab.pinned)
}

function othersClosable(key: string) {
  return props.tabs.some((tab) => tab.key !== key && !tab.pinned)
}

function setTabRef(key: string, element: Element | null) {
  if (element instanceof HTMLElement) tabRefs.set(key, element)
  else tabRefs.delete(key)
}

function focusTab(key: string) {
  void nextTick(() => tabRefs.get(key)?.focus())
}

function onWheel(event: WheelEvent) {
  const element = scroller.value
  if (!element || element.scrollWidth <= element.clientWidth) return
  if (Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return
  element.scrollLeft += event.deltaY
  event.preventDefault()
}

/** 页签激活后滚到可见区域（不改动页面纵向滚动）。 */
watch(() => props.activeKey, (key) => {
  void nextTick(() => {
    const element = tabRefs.get(key)
    if (element) element.scrollIntoView({ block: 'nearest', inline: 'nearest' })
  })
})

function activate(key: string) {
  emit('activate', key)
}

function onKeydown(event: KeyboardEvent, tab: TabItem) {
  const index = props.tabs.findIndex((item) => item.key === tab.key)
  if (event.altKey && (event.key === 'ArrowLeft' || event.key === 'ArrowRight')) {
    event.preventDefault()
    emit('step', tab.key, event.key === 'ArrowLeft' ? -1 : 1)
    focusTab(tab.key)
    return
  }
  if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
    event.preventDefault()
    const delta = event.key === 'ArrowRight' ? 1 : -1
    const next = props.tabs[(index + delta + props.tabs.length) % props.tabs.length]
    if (next) {
      emit('activate', next.key)
      focusTab(next.key)
    }
    return
  }
  if (event.key === 'Home' || event.key === 'End') {
    event.preventDefault()
    const next = event.key === 'Home' ? props.tabs[0] : props.tabs[props.tabs.length - 1]
    if (next) {
      emit('activate', next.key)
      focusTab(next.key)
    }
    return
  }
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    activate(tab.key)
    return
  }
  if (event.key === 'Delete') {
    event.preventDefault()
    if (!tab.pinned) emit('close', tab.key)
    return
  }
  if (event.key === 'ContextMenu' || (event.shiftKey && event.key === 'F10')) {
    event.preventDefault()
    const rect = (event.currentTarget as HTMLElement).getBoundingClientRect()
    openMenuAt(rect.left, rect.bottom + 4, tab.key)
  }
}

function openMenu(event: MouseEvent, tab: TabItem) {
  openMenuAt(event.clientX, event.clientY, tab.key)
}

function openMenuAt(x: number, y: number, key: string) {
  menu.value = { open: true, x, y, key }
  void nextTick(() => {
    const element = menuEl.value
    const width = element?.offsetWidth || 168
    const height = element?.offsetHeight || 240
    menu.value = {
      open: true,
      key,
      x: Math.max(8, Math.min(x, window.innerWidth - width - 8)),
      y: Math.max(8, Math.min(y, window.innerHeight - height - 8)),
    }
    element?.querySelector<HTMLElement>('button:not(:disabled)')?.focus()
  })
}

function closeMenu() {
  menu.value = { ...menu.value, open: false }
}

function runAction(action: 'refresh' | 'pin' | 'close' | 'close-left' | 'close-right' | 'close-others' | 'close-all') {
  const tab = menuTab.value
  closeMenu()
  if (!tab && action !== 'close-all') return
  if (action === 'refresh' && tab) emit('refresh', tab.key)
  else if (action === 'pin' && tab) emit('pin', tab.key, !tab.pinned)
  else if (action === 'close' && tab) emit('close', tab.key)
  else if (action === 'close-left' && tab) emit('close-side', tab.key, 'left')
  else if (action === 'close-right' && tab) emit('close-side', tab.key, 'right')
  else if (action === 'close-others' && tab) emit('close-others', tab.key)
  else if (action === 'close-all') emit('close-all')
}

function openActionsMenu() {
  const tab = activeTab.value
  if (!tab) return
  const button = document.querySelector<HTMLElement>('.tabbar-actions-toggle')
  const rect = button?.getBoundingClientRect()
  openMenuAt(rect ? rect.right - 168 : window.innerWidth - 176, (rect?.bottom || 40) + 4, tab.key)
}

function onDragStart(event: DragEvent, tab: TabItem) {
  dragKey.value = tab.key
  dropTarget.value = null
  event.dataTransfer?.setData('text/plain', tab.key)
  if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move'
}

function onDragOver(event: DragEvent, tab: TabItem) {
  const from = dragKey.value
  if (!from || from === tab.key) return
  const rect = (event.currentTarget as HTMLElement).getBoundingClientRect()
  dropTarget.value = { key: tab.key, before: event.clientX < rect.left + rect.width / 2 }
}

function onDrop(event: DragEvent, tab: TabItem) {
  event.preventDefault()
  const from = dragKey.value
  const target = dropTarget.value
  if (from && target && from !== tab.key) emit('move', from, target.key, target.before)
  resetDrag()
}

function resetDrag() {
  dragKey.value = ''
  dropTarget.value = null
}

function onDocPointerDown(event: PointerEvent) {
  if (!menu.value.open) return
  const target = event.target as Element | null
  if (target?.closest('.tab-context') || target?.closest('.tabbar-actions-toggle')) return
  closeMenu()
}

function onDocKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape' && menu.value.open) {
    closeMenu()
    if (activeTab.value) focusTab(activeTab.value.key)
  }
}

function onWindowChange() {
  if (menu.value.open) closeMenu()
}

onMounted(() => {
  document.addEventListener('pointerdown', onDocPointerDown)
  document.addEventListener('keydown', onDocKeydown)
  window.addEventListener('resize', onWindowChange)
  window.addEventListener('scroll', onWindowChange, true)
  scroller.value?.addEventListener('wheel', onWheel, { passive: false })
})

onBeforeUnmount(() => {
  document.removeEventListener('pointerdown', onDocPointerDown)
  document.removeEventListener('keydown', onDocKeydown)
  window.removeEventListener('resize', onWindowChange)
  window.removeEventListener('scroll', onWindowChange, true)
  scroller.value?.removeEventListener('wheel', onWheel)
})
</script>

<template>
  <div class="tabbar" aria-label="页面页签">
    <div ref="scroller" class="tabbar-scroll" role="tablist" aria-label="已打开的页面">
      <div
        v-for="tab in tabs" :key="tab.key"
        :ref="(element) => setTabRef(tab.key, element as Element | null)"
        class="tab"
        :class="{
          active: tab.key === activeKey,
          pinned: tab.pinned,
          dragging: dragKey === tab.key,
          'drop-before': dropTarget?.key === tab.key && dropTarget?.before,
          'drop-after': dropTarget?.key === tab.key && !dropTarget?.before,
        }"
        role="tab"
        :aria-selected="tab.key === activeKey"
        :tabindex="tab.key === activeKey ? 0 : -1"
        :title="`${tab.title}${tab.pinned ? '（已固定）' : ''}｜单击切换，双击刷新，中键关闭，右键更多操作`"
        draggable="true"
        @click="activate(tab.key)"
        @dblclick="emit('refresh', tab.key)"
        @auxclick.middle.prevent="!tab.pinned && emit('close', tab.key)"
        @mousedown.middle.prevent
        @keydown="onKeydown($event, tab)"
        @contextmenu.prevent.stop="openMenu($event, tab)"
        @dragstart="onDragStart($event, tab)"
        @dragover.prevent="onDragOver($event, tab)"
        @drop.prevent="onDrop($event, tab)"
        @dragend="resetDrag"
      >
        <el-icon class="tab-icon"><component :is="iconOf(tab.icon)" /></el-icon>
        <span class="tab-title">{{ tab.title }}</span>
        <el-icon v-if="tab.pinned" class="tab-pin" aria-label="已固定"><Paperclip /></el-icon>
        <button
          v-else-if="tab.closable" type="button" class="tab-close"
          :aria-label="`关闭 ${tab.title}`" title="关闭页签"
          @click.stop="emit('close', tab.key)" @mousedown.stop
        >
          <el-icon><Close /></el-icon>
        </button>
      </div>
      <div v-if="!tabs.length" class="tabbar-empty">没有打开的页签</div>
    </div>
    <div class="tabbar-actions">
      <button
        type="button" class="tabbar-action" :disabled="!activeTab"
        title="刷新当前页签" aria-label="刷新当前页签" @click="activeTab && emit('refresh', activeTab.key)"
      >
        <el-icon><Refresh /></el-icon>
      </button>
      <button
        type="button" class="tabbar-action tabbar-actions-toggle" :disabled="!activeTab"
        title="页签操作" aria-label="页签操作" aria-haspopup="menu" :aria-expanded="menu.open"
        @click="openActionsMenu"
      >
        <el-icon><ArrowDown /></el-icon>
      </button>
    </div>

    <Teleport to="body">
      <div
        v-if="menu.open && menuTab" ref="menuEl" class="tab-context" role="menu"
        :style="{ left: `${menu.x}px`, top: `${menu.y}px` }" @contextmenu.prevent
      >
        <div class="tab-context-head">{{ menuTab.title }}</div>
        <button type="button" role="menuitem" @click="runAction('refresh')">刷新</button>
        <button type="button" role="menuitem" @click="runAction('pin')">
          {{ menuTab.pinned ? '取消固定' : '固定页签' }}
        </button>
        <div class="tab-context-sep" />
        <button type="button" role="menuitem" :disabled="menuTab.pinned" @click="runAction('close')">关闭</button>
        <button type="button" role="menuitem" :disabled="!closableLeft(menuTab.key)" @click="runAction('close-left')">
          关闭左侧
        </button>
        <button type="button" role="menuitem" :disabled="!closableRight(menuTab.key)" @click="runAction('close-right')">
          关闭右侧
        </button>
        <button type="button" role="menuitem" :disabled="!othersClosable(menuTab.key)" @click="runAction('close-others')">
          关闭其他
        </button>
        <div class="tab-context-sep" />
        <button type="button" role="menuitem" :disabled="!tabs.some((tab) => !tab.pinned)" @click="runAction('close-all')">
          全部关闭
        </button>
      </div>
    </Teleport>
  </div>
</template>
