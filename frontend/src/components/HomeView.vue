<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import {
  ChatDotRound, Coin, Connection, Cpu, Document, MagicStick, Monitor, Plus, Refresh, Setting, Tools, User,
} from '@element-plus/icons-vue'
import { api, ApiError } from '../api'
import { auth, can } from '../auth'
import type { AdminDatabase, Meta, NotificationItem, SessionSummary } from '../types'

const emit = defineEmits<{
  (e: 'navigate', path: string): void
  (e: 'continue-session', id: string): void
  (e: 'open-notifications'): void
}>()

const health = ref<Record<string, any> | null>(null)
const meta = ref<Meta | null>(null)
const database = ref<AdminDatabase | null>(null)
const sessions = ref<SessionSummary[]>([])
const alerts = ref<NotificationItem[]>([])

const loading = ref(true)
const errors = ref<Record<string, string>>({})
const metaForbidden = ref(false)
const dbForbidden = ref(false)

const levelMeta: Record<string, { text: string; type: 'info' | 'success' | 'warning' | 'danger' }> = {
  info: { text: '提示', type: 'info' },
  warning: { text: '警告', type: 'warning' },
  error: { text: '错误', type: 'danger' },
}

const greeting = computed(() => {
  const hour = new Date().getHours()
  if (hour < 6) return '凌晨好'
  if (hour < 12) return '上午好'
  if (hour < 18) return '下午好'
  return '晚上好'
})

const greetingName = computed(() => auth.user?.displayName || auth.user?.username || '访客')
const roleText = computed(() => auth.user?.roles?.join(' / ') || '无角色')

const serviceOk = computed(() => health.value?.status === 'ok')
const isMock = computed(() => Boolean(meta.value?.isMock ?? health.value?.mock))
const providerText = computed(() => {
  const provider = meta.value?.provider || health.value?.provider
  const model = meta.value?.model || health.value?.model
  return provider ? `${provider} / ${model || '—'}` : '—'
})
const databaseText = computed(() => {
  const db = health.value?.database as { provider?: string; schemaVersion?: number } | undefined
  if (!db?.provider) return health.value ? '未启用' : '—'
  return `${db.provider} · v${db.schemaVersion ?? '—'}`
})
const databaseDetail = computed(() => database.value
  ? `${database.value.tables?.length || 0} 张表 · ${database.value.provider}`
  : (dbForbidden.value ? '无诊断权限' : ''))

const statusCards = computed(() => [
  {
    key: 'service',
    label: '服务',
    value: serviceOk.value ? '运行中' : (health.value ? '异常' : '—'),
    detail: health.value ? `启动 ${Math.round((health.value.startupMs as number) || 0)} ms` : '加载中',
    icon: Monitor,
    tone: serviceOk.value ? 'ok' : 'warn',
  },
  {
    key: 'database',
    label: '数据库',
    value: databaseText.value,
    detail: databaseDetail.value,
    icon: Coin,
    tone: health.value?.database ? 'ok' : 'muted',
  },
  {
    key: 'model',
    label: '模型',
    value: providerText.value,
    detail: isMock.value ? '离线 Mock（未配置真实密钥）' : '已连接',
    icon: Cpu,
    tone: isMock.value ? 'warn' : 'ok',
  },
  {
    key: 'agents',
    label: '智能体',
    value: meta.value ? String(meta.value.agents?.length || 0) : '—',
    detail: metaForbidden.value ? '无配置权限' : '可用档案',
    icon: User,
    tone: meta.value ? 'ok' : 'muted',
  },
  {
    key: 'tools',
    label: '工具',
    value: meta.value ? String(meta.value.tools?.length || 0) : '—',
    detail: metaForbidden.value ? '无配置权限' : '当前档案可见',
    icon: Tools,
    tone: meta.value ? 'ok' : 'muted',
  },
  {
    key: 'mcp',
    label: 'MCP',
    value: meta.value ? String(meta.value.mcp?.length || 0) : '—',
    detail: metaForbidden.value ? '无配置权限' : '已连接服务器',
    icon: Connection,
    tone: meta.value ? 'ok' : 'muted',
  },
  {
    key: 'skills',
    label: '技能',
    value: meta.value ? String(meta.value.skills?.length || 0) : '—',
    detail: metaForbidden.value ? '无配置权限' : '当前档案可见',
    icon: MagicStick,
    tone: meta.value ? 'ok' : 'muted',
  },
])

const quickEntries = computed(() => [
  {
    key: 'chat',
    title: '新建对话',
    desc: '与当前智能体开始一次运行',
    icon: ChatDotRound,
    path: '/chat',
    visible: can('chat.use'),
  },
  {
    key: 'agents',
    title: '智能体配置',
    desc: '模型、指令与能力范围',
    icon: Cpu,
    path: '/config/agents',
    visible: can('agents.view'),
  },
  {
    key: 'skills',
    title: '技能',
    desc: '技能库、来源与文件浏览',
    icon: MagicStick,
    path: '/config/skills',
    visible: can('skills.view'),
  },
  {
    key: 'logs',
    title: '日志',
    desc: '异常、操作与登录日志',
    icon: Document,
    path: '/system/logs',
    visible: can('logs.view'),
  },
  {
    key: 'maintenance',
    title: '系统维护',
    desc: '数据库诊断与配置重载',
    icon: Setting,
    path: '/system/maintenance',
    visible: can('system.database'),
  },
].filter((item) => item.visible))

const recentSessions = computed(() => sessions.value.slice(0, 5))
const recentAlerts = computed(() => alerts.value.slice(0, 4))

function timeText(value?: string | null) {
  if (!value) return ''
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return ''
  const diff = Date.now() - date.getTime()
  if (diff < 60_000) return '刚刚'
  if (diff < 3_600_000) return `${Math.floor(diff / 60_000)} 分钟前`
  if (diff < 86_400_000) return `${Math.floor(diff / 3_600_000)} 小时前`
  return date.toLocaleDateString('zh-CN', { month: '2-digit', day: '2-digit' })
}

function errorText(error: unknown) {
  return error instanceof Error ? error.message : String(error)
}

async function loadHealth() {
  try {
    health.value = await api.health()
    delete errors.value.health
  } catch (error) {
    errors.value.health = errorText(error)
  }
}

async function loadMeta() {
  try {
    meta.value = await api.meta()
    metaForbidden.value = false
    delete errors.value.meta
  } catch (error) {
    if (error instanceof ApiError && error.status === 403) {
      metaForbidden.value = true
      meta.value = null
      delete errors.value.meta
    } else {
      errors.value.meta = errorText(error)
    }
  }
}

async function loadDatabase() {
  if (!can('system.database')) {
    dbForbidden.value = true
    return
  }

  try {
    database.value = await api.adminDatabase()
    dbForbidden.value = false
    delete errors.value.database
  } catch (error) {
    if (error instanceof ApiError && error.status === 403) {
      dbForbidden.value = true
      delete errors.value.database
    } else {
      errors.value.database = errorText(error)
    }
  }
}

async function loadSessions() {
  if (!can('chat.use')) return
  try {
    sessions.value = await api.sessions()
    delete errors.value.sessions
  } catch (error) {
    errors.value.sessions = errorText(error)
  }
}

async function loadAlerts() {
  try {
    const page = await api.notifications({ type: 'alert', pageSize: 5 })
    alerts.value = page.items || []
    delete errors.value.alerts
  } catch (error) {
    errors.value.alerts = errorText(error)
  }
}

async function loadAll() {
  loading.value = true
  await Promise.allSettled([loadHealth(), loadMeta(), loadDatabase(), loadSessions(), loadAlerts()])
  loading.value = false
}

function openLink(link?: string | null) {
  if (!link) return
  if (link.startsWith('http://') || link.startsWith('https://')) {
    window.open(link, '_blank', 'noopener')
    return
  }
  if (link.startsWith('/')) emit('navigate', link)
}

onMounted(loadAll)
</script>

<template>
  <section class="workbench">
    <div class="home-hero">
      <div class="hero-text">
        <div class="hero-eyebrow">工作台</div>
        <h1>{{ greeting }}，{{ greetingName }}</h1>
        <p>
          当前角色 <b>{{ roleText }}</b>
          <template v-if="isMock"> · 模型运行在离线 Mock</template>
        </p>
      </div>
      <div class="hero-actions">
        <el-button :icon="Refresh" :loading="loading" @click="loadAll">刷新</el-button>
        <el-button v-if="can('chat.use')" type="primary" :icon="Plus" @click="emit('navigate', '/chat')">
          新建对话
        </el-button>
      </div>
    </div>

    <div class="home-section">
      <div class="section-head">
        <div>
          <h2>状态</h2>
          <p>数据来自 /api/health、/api/meta 与数据库诊断，按权限展示。</p>
        </div>
        <el-button v-if="errors.health" text type="primary" @click="loadHealth">重试</el-button>
      </div>
      <el-alert
        v-if="errors.health" type="error" :closable="false" show-icon
        :title="`状态加载失败：${errors.health}`"
      />
      <div v-if="loading && !health" class="status-grid">
        <div v-for="index in 7" :key="index" class="status-card skeleton-card">
          <el-skeleton :rows="2" animated />
        </div>
      </div>
      <div v-else class="status-grid">
        <div v-for="card in statusCards" :key="card.key" class="status-card" :class="`tone-${card.tone}`">
          <div class="status-icon"><el-icon><component :is="card.icon" /></el-icon></div>
          <div class="status-body">
            <div class="status-label">{{ card.label }}</div>
            <div class="status-value" :title="card.value">{{ card.value }}</div>
            <div class="status-detail">{{ card.detail }}</div>
          </div>
        </div>
      </div>
    </div>

    <div class="home-section">
      <div class="section-head">
        <div>
          <h2>快捷入口</h2>
          <p>仅显示当前账号有权限的入口。</p>
        </div>
      </div>
      <div v-if="quickEntries.length" class="quick-grid">
        <button v-for="entry in quickEntries" :key="entry.key" class="quick-card" @click="emit('navigate', entry.path)">
          <span class="quick-icon"><el-icon><component :is="entry.icon" /></el-icon></span>
          <span class="quick-text">
            <b>{{ entry.title }}</b>
            <small>{{ entry.desc }}</small>
          </span>
        </button>
      </div>
      <el-empty v-else description="当前账号没有可用的快捷入口" :image-size="72" />
    </div>

    <div class="home-columns">
      <div class="home-section">
        <div class="section-head">
          <div>
            <h2>最近会话</h2>
            <p>继续上次的对话。</p>
          </div>
          <el-button v-if="errors.sessions" text type="primary" @click="loadSessions">重试</el-button>
          <el-button v-else-if="can('chat.use')" text type="primary" @click="emit('navigate', '/chat')">全部</el-button>
        </div>
        <div v-if="!can('chat.use')" class="section-empty">当前账号没有对话权限。</div>
        <el-alert
          v-else-if="errors.sessions" type="error" :closable="false" show-icon
          :title="`会话加载失败：${errors.sessions}`"
        />
        <div v-else-if="loading && !recentSessions.length" class="list-skeleton">
          <el-skeleton :rows="4" animated />
        </div>
        <div v-else-if="recentSessions.length" class="activity-list">
          <button
            v-for="item in recentSessions" :key="item.sessionId" class="activity-row"
            @click="emit('continue-session', item.sessionId)"
          >
            <span class="activity-main">
              <b>{{ item.title || '未命名会话' }}</b>
              <small>{{ item.messageCount }} 条 · {{ item.tokenEstimate }} tok</small>
            </span>
            <span class="activity-time">{{ timeText(item.updatedAt) }}</span>
          </button>
        </div>
        <el-empty v-else description="还没有历史会话，从新建对话开始" :image-size="64" />
      </div>

      <div class="home-section">
        <div class="section-head">
          <div>
            <h2>最近告警</h2>
            <p>来自真实运行时事件，同类告警已合并。</p>
          </div>
          <el-button v-if="errors.alerts" text type="primary" @click="loadAlerts">重试</el-button>
          <el-button v-else text type="primary" @click="emit('open-notifications')">全部通知</el-button>
        </div>
        <el-alert
          v-if="errors.alerts" type="error" :closable="false" show-icon
          :title="`告警加载失败：${errors.alerts}`"
        />
        <div v-else-if="loading && !recentAlerts.length" class="list-skeleton">
          <el-skeleton :rows="3" animated />
        </div>
        <div v-else-if="recentAlerts.length" class="activity-list">
          <button
            v-for="item in recentAlerts" :key="item.id" class="activity-row alert-row"
            :class="{ unread: !item.read }" @click="openLink(item.link)"
          >
            <span class="activity-main">
              <b><el-tag size="small" :type="levelMeta[item.level]?.type || 'info'">{{ levelMeta[item.level]?.text || item.level }}</el-tag> {{ item.title }}</b>
              <small>{{ item.body }}</small>
            </span>
            <span class="activity-time">{{ timeText(item.lastOccurredAt || item.publishAt) }}</span>
          </button>
        </div>
        <el-empty v-else description="暂无系统告警" :image-size="64" />
      </div>
    </div>
  </section>
</template>

<style scoped>
.workbench {
  display: grid;
  gap: 18px;
  padding: 20px 22px 40px;
  max-width: 1280px;
  width: 100%;
  margin: 0 auto;
  min-width: 0;
}
.home-hero {
  display: flex;
  gap: 18px;
  align-items: flex-end;
  justify-content: space-between;
  padding: 22px 24px;
  border-radius: 18px;
  border: 1px solid var(--line, rgba(148, 163, 184, 0.18));
  background:
    radial-gradient(600px 220px at 8% 0%, rgba(109, 124, 255, 0.22), transparent 70%),
    var(--panel, #121831);
}
.hero-eyebrow { font-size: 11px; letter-spacing: 0.16em; color: var(--muted, #94a3b8); text-transform: uppercase; }
.hero-text h1 { margin: 6px 0 4px; font-size: 26px; line-height: 1.2; }
.hero-text p { margin: 0; color: var(--muted, #94a3b8); font-size: 13px; }
.hero-actions { display: flex; gap: 8px; flex-shrink: 0; }
.home-section {
  border: 1px solid var(--line, rgba(148, 163, 184, 0.18));
  background: var(--panel, #121831);
  border-radius: 16px;
  padding: 18px;
  min-width: 0;
}
.section-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 12px; margin-bottom: 12px; }
.section-head h2 { margin: 0; font-size: 15px; }
.section-head p { margin: 4px 0 0; font-size: 12px; color: var(--muted, #94a3b8); }
.status-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 10px; }
.status-card {
  display: flex; gap: 10px; align-items: flex-start;
  padding: 12px; border-radius: 12px;
  background: rgba(148, 163, 184, 0.06);
  border: 1px solid rgba(148, 163, 184, 0.12);
  min-width: 0;
}
.status-icon { width: 30px; height: 30px; border-radius: 9px; display: grid; place-items: center; background: rgba(109, 124, 255, 0.16); color: var(--accent-text); flex-shrink: 0; }
.status-body { min-width: 0; }
.status-label { font-size: 11px; color: var(--muted, #94a3b8); }
.status-value { font-size: 14px; font-weight: 600; margin: 2px 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.status-detail { font-size: 11px; color: var(--muted, #94a3b8); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.tone-warn .status-icon { background: rgba(251, 191, 36, 0.16); color: var(--warn); }
.tone-muted .status-icon { background: rgba(148, 163, 184, 0.12); color: var(--muted); }
.skeleton-card { min-height: 74px; display: block; }
.quick-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(190px, 1fr)); gap: 10px; }
.quick-card {
  display: flex; align-items: center; gap: 12px; text-align: left;
  padding: 14px; border-radius: 12px; cursor: pointer;
  background: rgba(148, 163, 184, 0.06);
  border: 1px solid rgba(148, 163, 184, 0.12);
  color: inherit; font: inherit;
  transition: border-color 0.15s, transform 0.15s;
}
.quick-card:hover { border-color: rgba(109, 124, 255, 0.55); transform: translateY(-1px); }
.quick-icon { width: 36px; height: 36px; border-radius: 10px; display: grid; place-items: center; background: rgba(34, 211, 238, 0.12); color: var(--accent-2); flex-shrink: 0; }
.quick-text { display: grid; gap: 2px; min-width: 0; }
.quick-text b { font-size: 13px; }
.quick-text small { font-size: 11px; color: var(--muted, #94a3b8); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.home-columns { display: grid; grid-template-columns: minmax(0, 1.35fr) minmax(0, 1fr); gap: 18px; }
.activity-list { display: grid; gap: 4px; }
.activity-row {
  display: flex; gap: 12px; align-items: center; justify-content: space-between;
  width: 100%; padding: 10px 8px; border-radius: 9px;
  border: 0; background: transparent; color: inherit; font: inherit;
  text-align: left; cursor: pointer;
}
.activity-row:hover { background: rgba(109, 124, 255, 0.1); }
.activity-main { display: grid; gap: 3px; min-width: 0; }
.activity-main b { font-size: 13px; font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.activity-main small { font-size: 11px; color: var(--muted, #94a3b8); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 520px; }
.activity-time { font-size: 11px; color: var(--muted, #94a3b8); flex-shrink: 0; }
.alert-row.unread b { color: var(--warn); }
.section-empty { font-size: 12px; color: var(--muted, #94a3b8); padding: 8px 2px; }
.list-skeleton { padding: 6px 2px; }
@media (max-width: 900px) {
  .home-columns { grid-template-columns: minmax(0, 1fr); }
}
@media (max-width: 720px) {
  .workbench { padding: 12px 12px 28px; gap: 12px; }
  .home-hero { flex-direction: column; align-items: flex-start; padding: 18px; }
  .hero-text h1 { font-size: 21px; }
  .hero-actions { width: 100%; }
  .hero-actions :deep(.el-button) { flex: 1; }
  .status-grid { grid-template-columns: repeat(auto-fit, minmax(132px, 1fr)); }
  .quick-grid { grid-template-columns: minmax(0, 1fr); }
  .activity-main small { max-width: 100%; }
}
</style>
