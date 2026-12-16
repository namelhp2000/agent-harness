import { reactive } from 'vue'
import { api } from './api'
import { clearToken, getToken, setRefreshToken, setSessionId, setToken } from './token'
import type { AuthMe, AuthSession, AuthUser, MenuNode } from './types'

interface AuthState {
  token: string
  user: AuthUser | null
  permissions: string[]
  menus: string[]
  menuTree: MenuNode[]
  dataScope: 'all' | 'self'
  mustChangePassword: boolean
  ready: boolean
}

export const auth = reactive<AuthState>({
  token: getToken(),
  user: null,
  permissions: [],
  menus: [],
  menuTree: [],
  dataScope: 'self',
  mustChangePassword: false,
  ready: false,
})

type SessionPayload = {
  user: AuthUser
  permissions?: string[]
  menus?: string[]
  menuTree?: MenuNode[]
  dataScope?: 'all' | 'self'
  mustChangePassword?: boolean
}

function apply(payload: SessionPayload) {
  auth.user = payload.user
  auth.permissions = payload.permissions || payload.user.permissions || []
  auth.menus = payload.menus || payload.user.menus || []
  auth.menuTree = payload.menuTree || payload.user.menuTree || []
  auth.dataScope = payload.dataScope || payload.user.dataScope || 'self'
  auth.mustChangePassword = payload.mustChangePassword ?? payload.user.mustChangePassword
}

function reset() {
  clearToken()
  auth.token = ''
  auth.user = null
  auth.permissions = []
  auth.menus = []
  auth.menuTree = []
  auth.dataScope = 'self'
  auth.mustChangePassword = false
}

/** 按钮/页面级权限判断：权限码来自后端下发的菜单树，前后端共用同一套码。 */
export function can(code?: string): boolean {
  if (!code) return true
  return auth.permissions.includes(code)
}

export function canAny(...codes: string[]): boolean {
  return codes.some((code) => auth.permissions.includes(code))
}

/** 当前用户可见的页面节点（用于动态路由与侧边栏）。 */
export function pageNodes(): MenuNode[] {
  const pages: MenuNode[] = []
  const walk = (nodes: MenuNode[]) => {
    for (const node of nodes) {
      if (node.type === 'page') pages.push(node)
      else if (node.type === 'directory') walk(node.children || [])
    }
  }
  walk(auth.menuTree)
  return pages.sort((a, b) => a.sort - b.sort)
}

export async function bootstrap() {
  if (!auth.token) {
    auth.ready = true
    return
  }
  try {
    const me: AuthMe = await api.me()
    auth.token = getToken()
    if (me.sessionId) setSessionId(me.sessionId)
    apply({ ...me, mustChangePassword: me.user.mustChangePassword })
  } catch {
    reset()
  } finally {
    auth.ready = true
  }
}

function keepSession(session: AuthSession) {
  setToken(session.token)
  if (session.refreshToken) setRefreshToken(session.refreshToken)
  auth.token = session.token
  apply(session)
}

export async function login(username: string, password: string): Promise<AuthSession> {
  const session = await api.login(username, password)
  keepSession(session)
  return session
}

export async function changePassword(currentPassword: string, newPassword: string): Promise<AuthSession> {
  const session = await api.changePassword(currentPassword, newPassword)
  keepSession(session)
  return session
}

export async function logout() {
  try {
    await api.logout()
  } catch {
    // 令牌已失效时也要清理本地状态。
  }
  reset()
}

/** 登出全部设备：撤销所有登录会话；当前页面随即回到登录态。 */
export async function logoutAll(): Promise<number> {
  try {
    const result = await api.logoutAll()
    return result.revoked
  } finally {
    reset()
  }
}

export async function refreshMe() {
  try {
    const me = await api.me()
    if (me.sessionId) setSessionId(me.sessionId)
    apply({ ...me, mustChangePassword: me.user.mustChangePassword })
  } catch {
    reset()
  }
}

window.addEventListener('harness:unauthorized', () => {
  reset()
})

// api.ts 自动刷新成功后广播新令牌：同步状态并刷新用户信息（权限可能已变化）。
window.addEventListener('harness:token', (event) => {
  const detail = (event as CustomEvent).detail as AuthSession | undefined
  if (!detail?.token) return
  auth.token = detail.token
  if (detail.user) apply(detail)
})
