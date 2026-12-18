<script setup lang="ts">
import { computed } from 'vue'
import { dictColor, dictLabel } from '../dicts'

/**
 * 状态类字段的字典标签：
 * - 文案优先取字典项（如 notification.level/warning → 警告）；
 * - 字典未加载或值未知时回退到 fallback，再退回原始值；
 * - tagColor 作为文字/边框色，避免破坏 Element Plus 的主题色语义。
 */
const props = withDefaults(defineProps<{
  code: string
  value?: string | null
  fallback?: string
  type?: 'primary' | 'success' | 'info' | 'warning' | 'danger'
  size?: 'large' | 'default' | 'small'
  effect?: 'dark' | 'light' | 'plain'
}>(), {
  value: '',
  fallback: '',
  type: 'info',
  size: 'small',
  effect: 'light',
})

const label = computed(() => dictLabel(props.code, props.value, props.fallback))
const color = computed(() => dictColor(props.code, props.value))
const style = computed(() => (color.value
  ? { color: color.value, borderColor: color.value, backgroundColor: 'transparent' }
  : undefined))
</script>

<template>
  <el-tag :type="props.type" :size="props.size" :effect="props.effect" :style="style">{{ label }}</el-tag>
</template>
