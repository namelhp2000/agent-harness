import {
  Bell, ChatDotRound, Coin, Collection, Connection, Cpu, DataAnalysis, Document, Folder, Grid, Histogram,
  House, Lock, MagicStick, Menu, Message, Monitor, Odometer, SetUp, Setting, Share, Tickets, Tools, User,
  UserFilled, Warning,
} from '@element-plus/icons-vue'

/**
 * 全站图标目录（单一来源）：
 * - 后端菜单只下发图标名，前端在这里解析为组件，侧边栏、页签、菜单表格与图标选择器共用同一份目录；
 * - label 是给人看的中文别名，只在管理端选择器与提示里使用，不参与路由；
 * - 未登记的图标名统一回退到 Setting，保证导航与页签不会出现空图标（管理端会另行提示）。
 */
export interface IconOption {
  name: string
  label: string
  component: unknown
}

export const iconCatalog: IconOption[] = [
  { name: 'Grid', label: '工作台', component: Grid },
  { name: 'ChatDotRound', label: '对话', component: ChatDotRound },
  { name: 'Share', label: '多智能体', component: Share },
  { name: 'Connection', label: '连接', component: Connection },
  { name: 'Setting', label: '设置', component: Setting },
  { name: 'Cpu', label: '处理器', component: Cpu },
  { name: 'Coin', label: '模型', component: Coin },
  { name: 'Tools', label: '工具', component: Tools },
  { name: 'MagicStick', label: '技能', component: MagicStick },
  { name: 'Collection', label: '集合', component: Collection },
  { name: 'SetUp', label: '参数', component: SetUp },
  { name: 'User', label: '用户', component: User },
  { name: 'UserFilled', label: '角色', component: UserFilled },
  { name: 'Monitor', label: '监控', component: Monitor },
  { name: 'Menu', label: '菜单', component: Menu },
  { name: 'Document', label: '文档', component: Document },
  { name: 'Bell', label: '通知', component: Bell },
  { name: 'Folder', label: '目录', component: Folder },
  { name: 'DataAnalysis', label: '分析', component: DataAnalysis },
  { name: 'Histogram', label: '图表', component: Histogram },
  { name: 'House', label: '首页', component: House },
  { name: 'Odometer', label: '仪表盘', component: Odometer },
  { name: 'Lock', label: '安全', component: Lock },
  { name: 'Message', label: '消息', component: Message },
  { name: 'Tickets', label: '工单', component: Tickets },
  { name: 'Warning', label: '告警', component: Warning },
]

const iconMap: Record<string, IconOption> = Object.fromEntries(
  iconCatalog.map((item) => [item.name, item]),
)

/** 是否登记在目录中：管理端用来提示“拼错的图标名会回退成 Setting”。 */
export function isKnownIcon(name?: string | null): boolean {
  return Boolean(name && iconMap[name])
}

/** 图标中文别名；未登记时返回图标名本身（可为空串）。 */
export function iconLabelOf(name?: string | null): string {
  if (!name) return ''
  return iconMap[name]?.label || name
}

export function iconOf(name?: string | null) {
  return iconMap[name || '']?.component || Setting
}
