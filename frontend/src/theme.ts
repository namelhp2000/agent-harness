import { computed, ref, watch } from 'vue'

/** 主题三态：亮色 / 暗色 / 跟随系统。 */
export type ThemeMode = 'light' | 'dark' | 'system'

const STORAGE_KEY = 'ah.theme'
const media = typeof window === 'undefined' ? null : window.matchMedia('(prefers-color-scheme: dark)')
const systemDark = ref(media?.matches ?? true)

function readMode(): ThemeMode {
  try {
    const stored = localStorage.getItem(STORAGE_KEY)
    if (stored === 'light' || stored === 'dark' || stored === 'system') return stored
  } catch {
    // localStorage 不可用时按默认暗色处理。
  }
  return 'dark'
}

export const themeMode = ref<ThemeMode>(readMode())
export const resolvedTheme = computed<'light' | 'dark'>(() => {
  if (themeMode.value === 'system') return systemDark.value ? 'dark' : 'light'
  return themeMode.value
})

function applyTheme() {
  const root = document.documentElement
  const dark = resolvedTheme.value === 'dark'
  root.classList.toggle('dark', dark)
  root.dataset.theme = themeMode.value
  root.style.colorScheme = dark ? 'dark' : 'light'
}

export function setThemeMode(mode: ThemeMode) {
  themeMode.value = mode
  try {
    localStorage.setItem(STORAGE_KEY, mode)
  } catch {
    // 隐私模式下持久化失败不阻塞切换。
  }
}

watch([themeMode, resolvedTheme], applyTheme, { immediate: true })

media?.addEventListener('change', (event) => {
  systemDark.value = event.matches
})
