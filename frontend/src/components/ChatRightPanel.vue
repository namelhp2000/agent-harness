<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Close, Refresh, RefreshLeft } from '@element-plus/icons-vue'
import { api } from '../api'
import type { BackgroundTask, Meta, RunStats, SessionDetail, TimelineItem } from '../types'
import RunStatsCard from './RunStatsCard.vue'
import ToolCard from './ToolCard.vue'

interface ChatStats {
  iterations: number
  toolCalls: number
  durationMs: number
  input: number
  output: number
  contextTokens: number
  contextBudget: number
}

const props = defineProps<{
  tab: string
  meta: Meta | null
  session: SessionDetail | null
  timeline: TimelineItem[]
  stats: ChatStats
  running: boolean
  agentId: string
  backgroundTasks: BackgroundTask[]
  backgroundTasksError: string
  showRunStats: boolean
  showTokenUsage: boolean
}>()

const emit = defineEmits<{
  (e: 'update:tab', value: string): void
  (e: 'close'): void
  (e: 'rollback', checkpointId: string | null): void
  (e: 'refresh-tasks'): void
  (e: 'open-task', task: BackgroundTask): void
  (e: 'cancel-task', task: BackgroundTask): void
}>()

const toolItems = computed(() => props.timeline.filter((item) => item.type === 'tool'))
const recentRuns = computed<{ id: string; run: RunStats }[]>(() => props.timeline
  .filter((item) => item.type === 'run' && item.run)
  .slice(-5)
  .reverse()
  .map((item) => ({ id: item.id, run: item.run as RunStats })))
const runningTools = computed(() => toolItems.value.filter((item) => item.status === 'running').length)
const failedTools = computed(() => toolItems.value.filter((item) => item.status === 'error').length)
const deniedTools = computed(() => toolItems.value.filter((item) => item.status === 'denied').length)

const contextTokens = computed(() => props.stats.contextTokens || 0)
const contextBudget = computed(() => props.stats.contextBudget || 0)
const contextPercent = computed(() => (contextBudget.value > 0
  ? Math.min(100, Math.round((contextTokens.value / contextBudget.value) * 100))
  : 0))
const contextText = computed(() => {
  if (!contextTokens.value) return '暂无数据'
  return contextBudget.value > 0
    ? `${contextTokens.value} / ${contextBudget.value} tok`
    : `${contextTokens.value} tok`
})

const backgroundStatusText: Record<string, string> = {
  queued: '排队中',
  running: '运行中',
  completed: '已完成',
  failed: '失败',
  cancelled: '已取消',
  timedOut: '已超时',
}
const backgroundStatusType: Record<string, string> = {
  queued: 'info',
  running: 'warning',
  completed: 'success',
  failed: 'danger',
  cancelled: 'info',
  timedOut: 'danger',
}

interface Checkpoint {
  id: string
  at: string
  messageCount: number
  reason: string
}

const checkpoints = ref<Checkpoint[]>([])
const checkpointLoading = ref(false)
const checkpointError = ref('')

async function loadCheckpoints() {
  if (!props.session) {
    checkpoints.value = []
    return
  }
  checkpointLoading.value = true
  checkpointError.value = ''
  try {
    const result = await api.sessionCheckpoints(props.session.sessionId)
    checkpoints.value = result.checkpoints || []
  } catch (error) {
    checkpointError.value = error instanceof Error ? error.message : '检查点加载失败'
  } finally {
    checkpointLoading.value = false
  }
}

watch(() => props.session?.sessionId, () => { void loadCheckpoints() }, { immediate: true })
watch(() => props.tab, (tab) => {
  if (tab === 'session') void loadCheckpoints()
})

defineExpose({ refreshCheckpoints: loadCheckpoints })

function rollback(checkpointId: string | null) {
  if (props.running || !props.session) return
  emit('rollback', checkpointId)
}

function timeText(value?: string | null) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString()
}

</script>

<template>
  <aside class="right-panel" aria-label="运行面板">
    <div class="right-panel-head">
      <span class="right-panel-title">运行面板</span>
      <span class="right-panel-agent">{{ agentId }}</span>
      <button type="button" class="panel-close" title="关闭面板" aria-label="关闭面板" @click="emit('close')">
        <el-icon><Close /></el-icon>
      </button>
    </div>

    <el-tabs
      class="panel-tabs" :model-value="tab"
      @update:model-value="(value: string | number) => emit('update:tab', String(value))"
    >
      <el-tab-pane label="工具" name="tools">
        <div class="right-panel-body">
          <div class="panel-metrics">
            <div class="panel-metric"><b>{{ toolItems.length }}</b><span>调用</span></div>
            <div class="panel-metric"><b>{{ runningTools }}</b><span>运行中</span></div>
            <div class="panel-metric"><b :class="{ danger: failedTools }">{{ failedTools }}</b><span>失败</span></div>
            <div class="panel-metric"><b :class="{ warning: deniedTools }">{{ deniedTools }}</b><span>拒绝</span></div>
          </div>
          <div v-if="!toolItems.length" class="panel-empty">
            本轮还没有工具调用。工具开始执行后，参数、结果与耗时都会出现在这里。
          </div>
          <template v-else>
            <div class="panel-section-title">调用记录 <span>最新在前</span></div>
            <ToolCard
              v-for="item in [...toolItems].reverse()" :key="`panel-${item.id}`" :item="item"
              :default-open="false"
            />
          </template>
        </div>
      </el-tab-pane>

      <el-tab-pane label="技能/MCP" name="capabilities">
        <div class="right-panel-body">
          <div v-if="!meta" class="panel-empty">能力信息尚未加载。</div>
          <template v-else>
            <div class="panel-metrics">
              <div class="panel-metric"><b>{{ meta.tools.length }}</b><span>工具</span></div>
              <div class="panel-metric"><b>{{ meta.skills.length }}</b><span>技能</span></div>
              <div class="panel-metric"><b>{{ meta.mcp.length }}</b><span>MCP</span></div>
              <div class="panel-metric"><b>{{ meta.projectRules?.length || 0 }}</b><span>规则</span></div>
            </div>

            <div class="panel-section-title">技能 <span>{{ meta.skills.length }}</span></div>
            <div v-if="!meta.skills.length" class="panel-empty compact">当前档案没有可见技能。</div>
            <div v-for="skill in meta.skills" :key="skill.name" class="panel-row">
              <span class="panel-row-main" :title="skill.description">{{ skill.name }}</span>
              <span class="panel-row-sub">{{ skill.sourceType }}</span>
            </div>

            <div class="panel-section-title">MCP 服务 <span>{{ meta.mcp.length }}</span></div>
            <div v-if="!meta.mcp.length" class="panel-empty compact">未接入 MCP 服务。</div>
            <div v-for="server in meta.mcp" :key="server.name" class="panel-block">
              <div class="panel-block-head">
                <b>{{ server.name }}</b>
                <span>{{ server.tools.length }} 工具</span>
              </div>
              <div class="panel-chips">
                <span v-for="tool in server.tools" :key="tool.name" class="chip">{{ tool.name }}</span>
              </div>
              <div class="panel-row-sub">
                资源 {{ server.resources.length }} · 提示词 {{ server.prompts.length }}
                <template v-if="server.protocol"> · {{ server.protocol }}</template>
              </div>
            </div>

            <div class="panel-section-title">项目规则 <span>{{ meta.projectRules?.length || 0 }}</span></div>
            <div v-if="!meta.projectRules?.length" class="panel-empty compact">未发现 AGENTS.md / CLAUDE.md / .harness/rules。</div>
            <div v-for="rule in meta.projectRules || []" :key="rule.path" class="panel-row">
              <span class="panel-row-main" :title="rule.path">{{ rule.path }}</span>
              <span class="panel-row-sub">{{ rule.chars }} 字符</span>
            </div>

            <div class="panel-section-title">仓库地图</div>
            <div v-if="!meta.repoMap" class="panel-empty compact">仓库地图未启用。</div>
            <div v-else class="panel-kv">
              <div class="panel-kv-row"><span>文件 / 目录</span><b>{{ meta.repoMap.files }} / {{ meta.repoMap.directories }}</b></div>
              <div class="panel-kv-row"><span>摘要大小</span><b>{{ meta.repoMap.chars }} 字符</b></div>
              <div class="panel-kv-row"><span>语言</span><b>{{ meta.repoMap.languages.join('、') || '—' }}</b></div>
              <div class="panel-kv-row"><span>生成时间</span><b>{{ timeText(meta.repoMap.builtAt) }}</b></div>
            </div>

            <div class="panel-section-title">Hooks</div>
            <div class="panel-kv">
              <div class="panel-kv-row">
                <span>状态</span>
                <b :class="meta.hooks?.enabled ? 'ok' : 'muted'">{{ meta.hooks?.enabled ? '已启用' : '未启用' }}</b>
              </div>
              <div v-if="meta.hooks?.enabled" class="panel-kv-row"><span>数量</span><b>{{ meta.hooks.count }}</b></div>
              <div v-if="meta.hooks?.events?.length" class="panel-kv-row">
                <span>事件</span><b>{{ meta.hooks.events.join('、') }}</b>
              </div>
            </div>
          </template>
        </div>
      </el-tab-pane>

      <el-tab-pane label="运行统计" name="stats">
        <div class="right-panel-body">
          <div class="panel-section-title">上下文占用</div>
          <div class="panel-kv">
            <div class="panel-kv-row"><span>估算 / 预算</span><b>{{ contextText }}</b></div>
            <div class="panel-kv-row"><span>本轮迭代</span><b>{{ stats.iterations }}</b></div>
            <div class="panel-kv-row"><span>工具调用</span><b>{{ stats.toolCalls }}</b></div>
            <div v-if="showTokenUsage" class="panel-kv-row">
              <span>token（入/出）</span><b>{{ stats.input }} / {{ stats.output }}</b>
            </div>
            <div class="panel-kv-row"><span>最近耗时</span><b>{{ stats.durationMs }} ms</b></div>
          </div>
          <el-progress
            v-if="contextBudget > 0" class="panel-progress" :percentage="contextPercent"
            :stroke-width="6" :show-text="false"
            :status="contextPercent >= 90 ? 'exception' : undefined"
          />
          <div v-if="contextBudget > 0" class="panel-progress-hint">
            已使用 {{ contextPercent }}%，接近预算时后端会压缩历史。
          </div>

          <template v-if="showRunStats">
            <div class="panel-section-title">最近运行 <span>{{ recentRuns.length }}</span></div>
            <div v-if="!recentRuns.length" class="panel-empty">
              还没有完成的运行记录。本轮结束后，迭代、工具、耗时与上下文用量会汇总在这里。
            </div>
            <RunStatsCard
              v-for="item in recentRuns" :key="`panel-run-${item.id}`" :run="item.run"
              :show-tokens="showTokenUsage"
            />
          </template>
        </div>
      </el-tab-pane>

      <el-tab-pane label="会话信息" name="session">
        <div class="right-panel-body">
          <div v-if="!session" class="panel-empty">尚未选择会话。发送消息会自动创建新会话。</div>
          <template v-else>
            <div class="panel-section-title">会话信息</div>
            <div class="panel-kv">
              <div class="panel-kv-row"><span>标题</span><b class="panel-wrap">{{ session.title }}</b></div>
              <div class="panel-kv-row"><span>会话 ID</span><b class="panel-code">{{ session.sessionId }}</b></div>
              <div class="panel-kv-row"><span>消息数</span><b>{{ session.messageCount }}</b></div>
              <div class="panel-kv-row">
                <span>上下文估算</span><b>{{ session.tokenEstimate }} tok</b>
              </div>
              <div class="panel-kv-row"><span>创建时间</span><b>{{ timeText(session.createdAt) }}</b></div>
              <div class="panel-kv-row"><span>更新时间</span><b>{{ timeText(session.updatedAt) }}</b></div>
            </div>

            <div class="panel-section-title">检查点与文件回退</div>
            <div class="panel-actions">
              <el-button
                size="small" type="warning" plain :icon="RefreshLeft"
                :disabled="running || !session" @click="rollback(null)"
              >回退到最近检查点</el-button>
              <el-button size="small" text :icon="Refresh" :loading="checkpointLoading" @click="loadCheckpoints">
                刷新
              </el-button>
            </div>
            <div v-if="checkpointError" class="panel-error">{{ checkpointError }}</div>
            <div v-else-if="!checkpointLoading && !checkpoints.length" class="panel-empty compact">
              暂无检查点。每轮运行结束后会自动创建，可回退会话与工具改动过的文件。
            </div>
            <div v-for="checkpoint in checkpoints" :key="checkpoint.id" class="panel-checkpoint">
              <div class="panel-checkpoint-head">
                <span>{{ timeText(checkpoint.at) }}</span>
                <el-button
                  size="small" text type="primary" :disabled="running"
                  @click="rollback(checkpoint.id)"
                >回退到此</el-button>
              </div>
              <div class="panel-row-sub">
                {{ checkpoint.reason }} · {{ checkpoint.messageCount }} 条消息
              </div>
            </div>

            <template v-if="session.rollback">
              <div class="panel-section-title">上次回退结果</div>
              <div class="panel-kv">
                <div class="panel-kv-row"><span>恢复文件</span><b class="ok">{{ session.rollback.restored }}</b></div>
                <div class="panel-kv-row"><span>跳过文件</span><b :class="{ warning: session.rollback.skipped }">{{ session.rollback.skipped }}</b></div>
              </div>
              <div v-for="item in session.rollback.items" :key="item.path" class="panel-file">
                <span class="panel-file-path" :title="item.path">{{ item.path }}</span>
                <span :class="item.restored ? 'ok' : 'warning'">
                  {{ item.restored ? '已恢复' : (item.reason || '已跳过') }}
                </span>
              </div>
            </template>

            <div class="panel-section-title">后台任务 <span>{{ backgroundTasks.length }}</span></div>
            <div class="panel-actions">
              <el-button size="small" text :icon="Refresh" @click="emit('refresh-tasks')">刷新</el-button>
            </div>
            <div v-if="backgroundTasksError" class="panel-empty compact">{{ backgroundTasksError }}</div>
            <div v-else-if="!backgroundTasks.length" class="panel-empty compact">暂无后台任务。</div>
            <div
              v-for="task in backgroundTasks" :key="task.id" class="panel-task"
              @click="emit('open-task', task)"
            >
              <span class="panel-task-title" :title="task.prompt">{{ task.title }}</span>
              <el-tag size="small" :type="backgroundStatusType[task.status] || 'info'">
                {{ backgroundStatusText[task.status] || task.status }}
              </el-tag>
              <el-button
                v-if="task.status === 'queued' || task.status === 'running'"
                text size="small" type="danger" @click.stop="emit('cancel-task', task)"
              >取消</el-button>
            </div>
          </template>
        </div>
      </el-tab-pane>
    </el-tabs>
  </aside>
</template>
