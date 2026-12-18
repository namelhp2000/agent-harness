import { computed, reactive } from 'vue'
import { api } from './api'
import type { DictItemView, DictTypeView } from './types'

/**
 * 字典前端存储：登录后一次性拉取启用中的字典（/api/dicts），
 * 管理端变更后调用 reloadDicts() 让标签立即刷新。
 * 拉取失败时保持为空，dictLabel() 会回退到调用方传入的静态文案，页面不受影响。
 */
interface DictState {
  types: Record<string, DictTypeView>
  version: number
  loaded: boolean
  enabled: boolean
  error: string
}

export const dictState = reactive<DictState>({
  types: {},
  version: 0,
  loaded: false,
  enabled: true,
  error: '',
})

let inflight: Promise<void> | null = null

export async function ensureDicts(force = false): Promise<void> {
  if (dictState.loaded && !force) return
  if (inflight) return inflight
  inflight = (async () => {
    try {
      const bundle = await api.dicts()
      const next: Record<string, DictTypeView> = {}
      ;(bundle.types || []).forEach((type) => { next[type.code] = type })
      dictState.types = next
      dictState.version = bundle.version || 0
      dictState.loaded = true
      dictState.error = ''
    } catch (error) {
      dictState.error = error instanceof Error ? error.message : String(error)
    }

    // 参数化开关：关闭后前端标签回退到内置文案，方便灰度与排障。
    try {
      const params = await api.publicParams()
      const flag = (params.items || []).find((item) => item.key === 'features.dicts.enabled')
      if (flag) dictState.enabled = String(flag.value).toLowerCase() !== 'false'
    } catch {
      dictState.enabled = true
    }
  })().finally(() => { inflight = null })
  return inflight
}

/** 重新拉取字典（字典管理保存后调用）。 */
export async function reloadDicts(): Promise<void> {
  dictState.loaded = false
  await ensureDicts(true)
}

export function resetDicts() {
  dictState.types = {}
  dictState.version = 0
  dictState.loaded = false
  dictState.enabled = true
  dictState.error = ''
}

export const dictVersion = computed(() => dictState.version)

export function dictItems(code: string, fallback: DictItemView[] = []): DictItemView[] {
  if (!dictState.enabled) return fallback
  const type = dictState.types[code]
  return type?.items?.length ? type.items : fallback
}

export function dictItem(code: string, value?: string | null): DictItemView | undefined {
  if (!value || !dictState.enabled) return undefined
  return dictState.types[code]?.items?.find((item) =>
    item.value.toLowerCase() === value.toLowerCase())
}

/** 字典标签：未知类型/值或功能关闭时回退到 fallback，再退回原始值。 */
export function dictLabel(code: string, value?: string | null, fallback?: string): string {
  if (!value) return fallback || ''
  return dictItem(code, value)?.label || fallback || value
}

export function dictColor(code: string, value?: string | null): string {
  return dictItem(code, value)?.tagColor || ''
}
