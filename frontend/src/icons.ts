import {
  Bell, ChatDotRound, Coin, Collection, Connection, Cpu, Document, Grid, MagicStick, Menu, Monitor,
  SetUp, Setting, Share, Tools, User, UserFilled,
} from '@element-plus/icons-vue'

/**
 * 菜单图标映射：后端菜单只下发图标名，前端在这里解析为组件。
 * 未登记的图标统一回退到 Setting，保证导航与页签不会出现空图标。
 */
const iconMap: Record<string, unknown> = {
  ChatDotRound, Setting, Cpu, Coin, Tools, Connection, MagicStick, User, UserFilled, Monitor, Menu,
  Collection, SetUp, Grid, Share, Document, Bell,
}

export function iconOf(name?: string | null) {
  return iconMap[name || ''] || Setting
}
