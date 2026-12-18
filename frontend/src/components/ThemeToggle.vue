<script setup lang="ts">
import { computed } from 'vue'
import { Check, Monitor, Moon, Sunny } from '@element-plus/icons-vue'
import { setThemeMode, resolvedTheme, themeMode, type ThemeMode } from '../theme'

const icon = computed(() => {
  if (themeMode.value === 'system') return Monitor
  return resolvedTheme.value === 'dark' ? Moon : Sunny
})

const label = computed(() => {
  if (themeMode.value === 'system') return '主题：跟随系统'
  return themeMode.value === 'dark' ? '主题：暗色' : '主题：亮色'
})

const options: Array<{ value: ThemeMode; text: string }> = [
  { value: 'light', text: '亮色' },
  { value: 'dark', text: '暗色' },
  { value: 'system', text: '跟随系统' },
]

function onCommand(command: string) {
  setThemeMode(command as ThemeMode)
}
</script>

<template>
  <el-dropdown trigger="click" @command="onCommand">
    <el-button size="small" :icon="icon" :title="label" :aria-label="label" />
    <template #dropdown>
      <el-dropdown-menu>
        <el-dropdown-item v-for="option in options" :key="option.value" :command="option.value">
          <span class="theme-option" :class="{ active: themeMode === option.value }">
            <el-icon class="theme-check"><Check v-if="themeMode === option.value" /></el-icon>
            <span>{{ option.text }}</span>
          </span>
        </el-dropdown-item>
      </el-dropdown-menu>
    </template>
  </el-dropdown>
</template>

<style scoped>
.theme-option { display: inline-flex; align-items: center; gap: 6px; min-width: 88px; }
.theme-check { width: 14px; color: var(--accent); }
.theme-option.active { color: var(--accent-text); font-weight: 600; }
</style>
