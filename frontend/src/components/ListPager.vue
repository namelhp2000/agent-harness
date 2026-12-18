<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'

const props = withDefaults(defineProps<{
  page: number
  pageSize: number
  total: number
  pageSizes?: number[]
  disabled?: boolean
  compact?: boolean
}>(), {
  pageSizes: () => [10, 20, 50, 100],
  disabled: false,
  compact: false,
})

const emit = defineEmits<{
  'update:page': [number]
  'update:pageSize': [number]
  change: []
}>()

const pager = ref<{ $el?: HTMLElement } | null>(null)
const viewport = ref(typeof window === 'undefined' ? 1280 : window.innerWidth)
const narrow = computed(() => viewport.value <= 720)
const pageSizes = computed(() => props.pageSizes)
const pagerCount = computed(() => (narrow.value ? 3 : 7))
const layout = computed(() => ((narrow.value || props.compact)
  ? 'total, prev, pager, next'
  : 'total, sizes, prev, pager, next, jumper'))

const changePage = (value: number) => {
  emit('update:page', value)
  emit('change')
}

const changeSize = (value: number) => {
  emit('update:pageSize', value)
  emit('update:page', 1)
  emit('change')
}

/** Element Plus 的当前页不一定带 aria-current，这里补齐无障碍语义。 */
function syncAria() {
  void nextTick(() => {
    const root = pager.value?.$el
    if (!root) return
    root.querySelectorAll('.el-pager li').forEach((item) => item.removeAttribute('aria-current'))
    const active = root.querySelector('.el-pager li.is-active')
    if (active) {
      active.setAttribute('aria-current', 'page')
      active.setAttribute('role', 'link')
    }
    root.setAttribute('role', 'navigation')
    root.setAttribute('aria-label', '列表分页')
  })
}

function onResize() {
  viewport.value = window.innerWidth
}

onMounted(() => {
  window.addEventListener('resize', onResize)
  syncAria()
})
onUnmounted(() => window.removeEventListener('resize', onResize))
watch(() => [props.page, props.pageSize, props.total, narrow.value], syncAria)
</script>

<template>
  <div v-if="total > 0" class="list-pager">
    <el-pagination
      ref="pager"
      :current-page="page"
      :page-size="pageSize"
      :total="total"
      :page-sizes="pageSizes"
      :pager-count="pagerCount"
      :layout="layout"
      :disabled="disabled"
      background
      small
      @current-change="changePage"
      @size-change="changeSize"
    />
  </div>
</template>
