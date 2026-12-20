import type { RouteRecord } from './router'

/**
 * 浏览器式页签模型。
 * - key 是稳定路由路径（不含 query），同一个路由重复点击只激活、不新开；
 * - path 保留完整地址（含 query），用于刷新/恢复与前进后退；
 * - 页签顺序由数组顺序表达，固定页签始终排在前面。
 */
export interface TabItem {
  key: string
  path: string
  title: string
  icon: string
  pinned: boolean
  closable: boolean
}

export interface TabsState {
  tabs: TabItem[]
  activeKey: string
}

const STORAGE_PREFIX = 'ah.tabs.'

/** 按用户隔离的存储键：换账号不会看到别人的页签。 */
export function storageKeyFor(user: string): string {
  return `${STORAGE_PREFIX}${user || 'anonymous'}`
}

export function tabOfRoute(route: RouteRecord, fullPath: string): TabItem {
  return {
    key: route.path,
    path: fullPath || route.path,
    title: route.page.name,
    icon: route.page.icon || '',
    pinned: false,
    closable: true,
  }
}

/** 固定页签始终在前，其余保持相对顺序。 */
export function normalizeTabs(tabs: TabItem[]): TabItem[] {
  const pinned = tabs.filter((tab) => tab.pinned)
  const rest = tabs.filter((tab) => !tab.pinned)
  return [...pinned, ...rest]
}

/**
 * 恢复页签：按当前权限过滤、按 key 去重、标题/图标以当前菜单为准；
 * 激活项不存在时回退到第一个可用页签。
 */
export function restoreTabs(raw: unknown, routes: RouteRecord[]): TabsState {
  const source = Array.isArray((raw as TabsState | null)?.tabs)
    ? (raw as TabsState).tabs
    : Array.isArray(raw) ? raw as TabItem[] : []
  const byPath = new Map(routes.map((route) => [route.path, route]))
  const seen = new Set<string>()
  const tabs: TabItem[] = []
  for (const item of source) {
    if (!item || typeof item !== 'object') continue
    const key = typeof item.key === 'string' ? item.key : ''
    const route = byPath.get(key)
    if (!route || seen.has(key)) continue
    seen.add(key)
    const path = typeof item.path === 'string' && item.path.startsWith(key) ? item.path : route.path
    tabs.push({
      key,
      path,
      title: route.page.name,
      icon: route.page.icon || '',
      pinned: Boolean(item.pinned),
      closable: true,
    })
  }
  const ordered = normalizeTabs(tabs)
  const rawActive = (raw as TabsState | null)?.activeKey
  const activeKey = ordered.some((tab) => tab.key === rawActive) ? String(rawActive) : (ordered[0]?.key || '')
  return { tabs: ordered, activeKey }
}

/** 拖拽排序：固定区与普通区不能交叉，返回新数组（不改原数组）。 */
export function moveTabTo(tabs: TabItem[], fromKey: string, toKey: string, before: boolean): TabItem[] {
  if (fromKey === toKey) return tabs
  const from = tabs.find((tab) => tab.key === fromKey)
  if (!from) return tabs
  const rest = tabs.filter((tab) => tab.key !== fromKey)
  const targetIndex = rest.findIndex((tab) => tab.key === toKey)
  if (targetIndex < 0) return tabs
  const pinnedCount = rest.filter((tab) => tab.pinned).length
  let insert = before ? targetIndex : targetIndex + 1
  insert = from.pinned ? Math.min(insert, pinnedCount) : Math.max(insert, pinnedCount)
  rest.splice(insert, 0, from)
  return rest
}

/** 键盘排序：在所属分组内左/右移动一格，越界时保持原顺序。 */
export function stepTab(tabs: TabItem[], key: string, delta: number): TabItem[] {
  const index = tabs.findIndex((tab) => tab.key === key)
  if (index < 0) return tabs
  const pinnedCount = tabs.filter((tab) => tab.pinned).length
  const moving = tabs[index]
  const target = index + delta
  const lower = moving.pinned ? 0 : pinnedCount
  const upper = moving.pinned ? pinnedCount - 1 : tabs.length - 1
  if (target < lower || target > upper) return tabs
  const next = [...tabs]
  next.splice(index, 1)
  next.splice(target, 0, moving)
  return next
}

/** 关闭当前页签后的落点：优先左侧，其次右侧；都没有时返回空串。 */
export function neighborKey(tabs: TabItem[], key: string): string {
  const index = tabs.findIndex((tab) => tab.key === key)
  if (index < 0) return ''
  return tabs[index - 1]?.key || tabs[index + 1]?.key || ''
}

export function loadTabs(user: string, routes: RouteRecord[]): TabsState {
  try {
    const raw = window.localStorage.getItem(storageKeyFor(user))
    return restoreTabs(raw ? JSON.parse(raw) : null, routes)
  } catch {
    return { tabs: [], activeKey: '' }
  }
}

export function saveTabs(user: string, state: TabsState): void {
  try {
    window.localStorage.setItem(storageKeyFor(user), JSON.stringify({
      tabs: state.tabs.map(({ key, path, title, icon, pinned, closable }) => ({ key, path, title, icon, pinned, closable })),
      activeKey: state.activeKey,
    }))
  } catch {
    // 隐私模式/配额不足时忽略：页签仍在当前会话生效。
  }
}

export function clearTabs(user: string): void {
  try {
    window.localStorage.removeItem(storageKeyFor(user))
  } catch {
    // ignore
  }
}
