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

export function normalizeHash(hash: string): string {
  const value = (hash || '').replace(/^#/, '')
  if (!value || value === '/') return ''
  return value.startsWith('/') ? value.replace(/\/+$/, '') : `/${value}`
}

export function resolveRoute(hash: string): RouteRecord | null {
  const path = normalizeHash(hash)
  const routes = buildRoutes()
  const matched = routes.find((item) => item.path === path)
  if (matched) return matched
  return null
}

/** 登录后的默认落地页：菜单树中排序最靠前的页面（admin 为对话，只读账号可能是配置页）。 */
export function firstRoute(): RouteRecord | null {
  return buildRoutes()[0] ?? null
}

/** 配置页签路由（/config/agents → agents），用于把页签纳入菜单权限。 */
export function configTabOf(page: MenuNode | null): string {
  if (!page || page.component !== 'config') return ''
  return page.route?.split('/').filter(Boolean).pop() || ''
}
