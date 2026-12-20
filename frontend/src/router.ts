import { auth } from './auth'
import type { MenuNode } from './types'

/**
 * 轻量 Hash 路由：路由表完全由后端下发的菜单树生成（vue-element-admin 的 asyncRoutes 思想，
 * 这里不引入 vue-router，保持零额外依赖）。没有授权的路径不会出现在表中，守卫直接拒绝。
 */
export interface RouteRecord {
  path: string
  page: MenuNode
  group: MenuNode | null
}

export interface HashLocation {
  /** 去掉 query 与尾部斜杠的路径，用于匹配路由/页签 key。 */
  path: string
  /** 原始查询串（含 `?`），没有时为空串。 */
  query: string
  /** path + query，用于写回地址栏与页签恢复。 */
  full: string
}

export function buildRoutes(): RouteRecord[] {
  const records: RouteRecord[] = []
  const walk = (nodes: MenuNode[], group: MenuNode | null) => {
    for (const node of nodes) {
      if (node.type === 'page' && node.route) {
        records.push({ path: node.route, page: node, group })
      } else if (node.type === 'directory') {
        walk(node.children || [], node)
      }
    }
  }
  walk(auth.menuTree, null)
  return records.sort((a, b) => a.page.sort - b.page.sort)
}

/**
 * 解析地址栏 hash：`#/config/models?keyword=x` → `{ path: '/config/models', query: '?keyword=x' }`。
 * 页签按 path 去重，query 变化只更新当前页签的 path，不新开页签。
 */
export function parseHash(hash: string): HashLocation {
  const raw = (hash || '').replace(/^#/, '')
  if (!raw || raw === '/') return { path: '', query: '', full: '' }
  const index = raw.indexOf('?')
  const pathPart = index >= 0 ? raw.slice(0, index) : raw
  const query = index >= 0 ? raw.slice(index) : ''
  const normalized = pathPart.startsWith('/') ? pathPart.replace(/\/+$/, '') : `/${pathPart}`.replace(/\/+$/, '')
  return { path: normalized, query, full: `${normalized}${query}` }
}

export function normalizeHash(hash: string): string {
  return parseHash(hash).path
}

export function resolveRoute(hash: string): RouteRecord | null {
  const path = normalizeHash(hash)
  const routes = buildRoutes()
  return routes.find((item) => item.path === path) || null
}

/** 登录后的默认落地页：菜单树中排序最靠前的页面（admin 为工作台，只读账号可能是配置页）。 */
export function firstRoute(): RouteRecord | null {
  return buildRoutes()[0] ?? null
}
