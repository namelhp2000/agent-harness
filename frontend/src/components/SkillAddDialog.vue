<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { EditPen, FolderOpened, UploadFilled } from '@element-plus/icons-vue'
import { api } from '../api'
import type { AdminAgent, AgentSkillBinding, SkillCatalogItem, SkillPreviewResult } from '../types'

const props = defineProps<{
  modelValue: boolean
  agents: AdminAgent[]
  bindings: AgentSkillBinding[]
  catalog: SkillCatalogItem[]
  scanPaths: string[]
  initialSource?: Source
}>()

const emit = defineEmits<{
  'update:modelValue': [boolean]
  changed: []
  git: []
}>()

type Step = 'source' | 'form' | 'preview' | 'done'
type Source = 'zip' | 'directory' | 'inline'

const visible = computed({
  get: () => props.modelValue,
  set: (value: boolean) => emit('update:modelValue', value),
})

const step = ref<Step>('source')
const source = ref<Source>('zip')
const previewing = ref(false)
const importing = ref(false)
const preview = ref<SkillPreviewResult | null>(null)
const file = ref<File | null>(null)
const fileInput = ref<HTMLInputElement | null>(null)
const fileName = ref('')
const dragOver = ref(false)

const form = reactive({
  path: '',
  name: '',
  nameAuto: true,
  description: '',
  body: defaultBody(),
})

const selectedAgents = ref<string[]>([])
const done = ref<{
  names: string[]
  skipped: string[]
  conflicts: string[]
  warnings: string[]
  message: string
  bindings: { agent: string; ok: boolean; message: string }[]
} | null>(null)

const sources = [
  {
    key: 'zip' as const,
    title: '上传 zip 包',
    icon: UploadFilled,
    summary: '适合从 GitHub / 开源仓库下载的技能包',
    example: '技能包内每个技能目录包含 SKILL.md，可附带 scripts/ 与资源文件。',
  },
  {
    key: 'directory' as const,
    title: '接入目录来源',
    icon: FolderOpened,
    summary: '扫描磁盘目录，持续发现新增或更新的技能',
    example: '例如 skills/community；递归扫描 <技能名>/SKILL.md，不复制文件。',
  },
  {
    key: 'inline' as const,
    title: '内联编写 SKILL.md',
    icon: EditPen,
    summary: '不落磁盘，直接在配置中维护轻量技能',
    example: '适合团队约定、短流程说明；脚本与资源仍需目录或 zip 来源。',
  },
]

const sourceTitle = computed(() => sources.find((item) => item.key === source.value)?.title || '添加技能')
const canPreview = computed(() => {
  if (source.value === 'zip') return Boolean(file.value)
  if (source.value === 'directory') return Boolean(form.path.trim())
  return Boolean(form.name.trim() && form.body.trim())
})

watch(() => props.modelValue, (open) => {
  if (open) reset()
})

watch(() => form.path, (path) => {
  if (!form.nameAuto) return
  const name = (path || '').replace(/\\/g, '/').replace(/\/+$/, '').split('/').filter(Boolean).pop() || ''
  form.name = name
})

function defaultBody() {
  return `# 技能标题

## 何时使用

说明触发场景、输入与输出。

## 步骤

1. 第一步
2. 第二步

## 注意事项

- 不要编造未提供的信息
`
}

function reset() {
  step.value = 'source'
  source.value = props.initialSource || 'zip'
  preview.value = null
  file.value = null
  fileName.value = ''
  dragOver.value = false
  form.path = props.scanPaths[0] || 'skills'
  form.name = ''
  form.nameAuto = true
  form.description = ''
  form.body = defaultBody()
  selectedAgents.value = []
  done.value = null
  importing.value = false
  previewing.value = false
}

function choose(next: Source) {
  source.value = next
  preview.value = null
  step.value = 'form'
}

function onFileChange(uploadFile: any) {
  const raw: File | undefined = uploadFile?.raw
  if (!raw) return
  if (!raw.name.toLowerCase().endsWith('.zip')) {
    ElMessage.warning('请选择 .zip 技能包')
    return
  }
  if (raw.size > 200 * 1024 * 1024) {
    ElMessage.error('zip 包不能超过 200 MB')
    return
  }
  file.value = raw
  fileName.value = raw.name
}

function onDrop(event: DragEvent) {
  dragOver.value = false
  const dropped = event.dataTransfer?.files?.[0]
  if (dropped) onFileChange({ raw: dropped })
}

function clearFile() {
  file.value = null
  fileName.value = ''
}

function formatBytes(bytes: number) {
  if (!bytes) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`
}

async function runPreview() {
  if (!canPreview.value) {
    ElMessage.warning(source.value === 'zip' ? '请先选择 zip 文件' : '请先填写必填内容')
    return
  }

  previewing.value = true
  preview.value = null
  try {
    if (source.value === 'zip') {
      preview.value = await api.previewSkillZip(file.value as File)
    } else if (source.value === 'directory') {
      preview.value = await api.previewSkill({ kind: 'directory', path: form.path.trim() })
    } else {
      preview.value = await api.previewSkill({
        kind: 'inline', name: form.name.trim(), description: form.description.trim(), body: form.body,
      })
    }

    if (source.value === 'directory') {
      const first = preview.value.skills[0]
      if (first && !form.name.trim()) form.name = first.name
      form.nameAuto = false
    }

    step.value = 'preview'
    if (!preview.value.ok) ElMessage.warning('校验未通过，请按提示修正后重新预览')
  } catch (error: any) {
    ElMessage.error(error?.response?.data?.error || error?.message || '预览失败')
  } finally {
    previewing.value = false
  }
}

async function applyBindings(names: string[]) {
  const results: { agent: string; ok: boolean; message: string }[] = []
  for (const agentId of selectedAgents.value) {
    const agent = props.agents.find((item) => item.id === agentId)
    const binding = props.bindings.find((item) => item.agentId === agentId)
    if (binding?.mode === 'all' || binding?.mode === 'inherit') {
      results.push({ agent: agent?.name || agentId, ok: true, message: '该档案已可见全部技能，无需改动' })
      continue
    }

    const existing = binding?.mode === 'selected' ? binding.names : []
    const merged = Array.from(new Set([...existing, ...names].map((name) => name.trim()).filter(Boolean)))
    try {
      await api.saveSkillBinding(agentId, {
        mode: 'selected',
        names: merged,
        enableScripts: binding?.enableScripts ?? undefined,
      })
      results.push({ agent: agent?.name || agentId, ok: true, message: `已加入 ${names.length} 个技能` })
    } catch (error: any) {
      results.push({
        agent: agent?.name || agentId,
        ok: false,
        message: error?.response?.data?.error || error?.message || '绑定失败',
      })
    }
  }

  return results
}

async function confirmImport() {
  const current = preview.value
  if (!current?.ok || importing.value) return
  importing.value = true
  const names = current.skills.map((item) => item.name)
  try {
    let message = ''
    let imported = names
    let skipped: string[] = []
    let conflicts: string[] = current.conflicts
    let filteredAgents: string[] = []

    if (source.value === 'zip') {
      const result = await api.importSkillZip(file.value as File)
      const entity = (result.entity || {}) as {
        imported?: string[]; skipped?: string[]; conflicts?: string[]
        filteredAgents?: string[]; verified?: boolean; applied?: boolean
      }
      imported = entity.imported || names
      skipped = entity.skipped || []
      conflicts = entity.conflicts || conflicts
      filteredAgents = entity.filteredAgents || []
      // 服务端 message 会把“绑定前”的过滤提示一并带出，绑定成功后该提示已过期，这里自行生成。
      message = entity.applied === false || entity.verified === false
        ? (result.message || '导入完成，但运行时未生效')
        : `已导入 ${imported.length} 个技能，运行时已加载`
    } else if (source.value === 'directory') {
      const result = await api.createSkill({
        name: form.name.trim(),
        kind: 'directory',
        path: form.path.trim(),
        description: form.description.trim(),
        enabled: true,
      })
      message = result.message || `已接入目录来源 ${form.name}`
      imported = current.skills.map((item) => item.name)
    } else {
      const result = await api.createSkill({
        name: form.name.trim(),
        kind: 'inline',
        description: form.description.trim(),
        body: form.body,
        enabled: true,
      })
      message = result.message || `已创建内联技能 ${form.name}`
      imported = [form.name.trim()]
    }

    const bindings = await applyBindings(imported)
    // 绑定成功的智能体不再提示“过滤规则未包含”，避免成功页出现自相矛盾的警告。
    const bound = new Set(bindings.filter((item) => item.ok).map((item) => item.agent))
    const warnings = filteredAgents.filter(
      (entry) => !Array.from(bound).some((agent) => entry.startsWith(`${agent}(`)),
    )
    done.value = { names: imported, skipped, conflicts, warnings, message, bindings }
    step.value = 'done'
    emit('changed')
    ElMessage.success(message)
  } catch (error: any) {
    ElMessage.error(error?.response?.data?.error || error?.message || '导入失败')
  } finally {
    importing.value = false
  }
}

function close() {
  visible.value = false
}

function addAnother() {
  reset()
}

function goBindings() {
  close()
  location.hash = '#/config/agents'
}

function openGit() {
  emit('git')
}
</script>

<template>
  <el-dialog
    v-model="visible" class="skill-add-dialog" width="min(780px, 94vw)"
    :title="step === 'done' ? '添加技能' : `添加技能 · ${step === 'source' ? '选择来源' : sourceTitle}`"
    append-to-body destroy-on-close
  >
    <div class="skill-add-body">
      <div class="step-bar">
        <span :class="{ active: step === 'source', done: step !== 'source' }">1 选择来源</span>
        <i />
        <span :class="{ active: step === 'form', done: step === 'preview' || step === 'done' }">2 填写与预览</span>
        <i />
        <span :class="{ active: step === 'preview', done: step === 'done' }">3 确认导入</span>
      </div>

      <template v-if="step === 'source'">
        <p class="step-hint">选择一种来源。所有来源都会先解析与校验，确认后才会写入配置或磁盘。</p>
        <div class="source-cards">
          <button
            v-for="item in sources" :key="item.key" type="button"
            class="source-card" :class="{ active: source === item.key }"
            @click="choose(item.key)"
          >
            <el-icon :size="26"><component :is="item.icon" /></el-icon>
            <b>{{ item.title }}</b>
            <span>{{ item.summary }}</span>
            <code>{{ item.example }}</code>
          </button>
        </div>
        <div class="source-foot">
          <span class="cell-sub">已有 Git 仓库技能？</span>
          <el-button text type="primary" size="small" @click="openGit">从 Git 仓库导入</el-button>
        </div>
      </template>

      <template v-else-if="step === 'form'">
        <div v-if="source === 'zip'" class="form-panel">
          <el-alert type="info" :closable="false" show-icon title="zip 包结构示例">
            <pre class="code-sample">my-skill/
  SKILL.md
  scripts/search.py
  references/notes.md</pre>
          </el-alert>
          <div
            class="drop-zone" :class="{ over: dragOver, filled: !!file }"
            @dragover.prevent="dragOver = true" @dragleave="dragOver = false" @drop.prevent="onDrop"
            @click="fileInput?.click()"
          >
            <el-icon :size="30"><UploadFilled /></el-icon>
            <b>{{ fileName || '拖拽 zip 到此处，或点击选择' }}</b>
            <span v-if="file">{{ formatBytes(file.size) }} · 选择后会先在临时目录解压校验</span>
            <span v-else>仅支持 .zip；最大 200 MB；SKILL.md 需位于技能目录内</span>
          </div>
          <input ref="fileInput" type="file" accept=".zip" hidden @change="onFileChange({ raw: ($event.target as HTMLInputElement).files?.[0] })">
          <el-button v-if="file" text type="danger" size="small" @click.stop="clearFile">移除文件</el-button>
        </div>

        <el-form v-else-if="source === 'directory'" label-position="top" class="form-panel">
          <el-alert type="info" :closable="false" show-icon title="目录来源说明">
            只登记扫描路径，不复制文件；新增/修改技能后刷新即可发现。路径相对仓库根目录或使用绝对路径。
          </el-alert>
          <el-form-item label="目录路径" required>
            <el-input v-model="form.path" placeholder="skills/community 或 /opt/skills">
              <template #prepend>PATH</template>
            </el-input>
            <div class="field-hint">例如 <code>skills/community</code>；递归扫描 <code>&lt;技能名&gt;/SKILL.md</code>。</div>
          </el-form-item>
          <el-form-item label="来源名称" required>
            <el-input v-model="form.name" placeholder="community" @input="form.nameAuto = false" />
            <div class="field-hint">用于列表中的来源行，默认取目录最后一段。</div>
          </el-form-item>
          <el-form-item label="描述（可选）">
            <el-input v-model="form.description" type="textarea" :rows="2" maxlength="300" show-word-limit />
          </el-form-item>
        </el-form>

        <el-form v-else label-position="top" class="form-panel">
          <el-alert type="info" :closable="false" show-icon title="内联技能说明">
            正文只写 Markdown，名称与描述在下方单独填写；内联技能不支持 scripts/，需要脚本请用 zip 或目录来源。
          </el-alert>
          <div class="inline-grid">
            <el-form-item label="技能名称" required>
              <el-input v-model="form.name" placeholder="team-convention" maxlength="128" />
            </el-form-item>
            <el-form-item label="一句话描述" required>
              <el-input v-model="form.description" placeholder="团队代码评审约定与检查清单" maxlength="200" />
            </el-form-item>
          </div>
          <el-form-item label="SKILL.md 正文" required>
            <el-input v-model="form.body" type="textarea" :rows="10" class="body-editor" />
            <div class="field-hint">示例已填充；写清“何时使用 / 步骤 / 注意事项”，模型会按需加载。</div>
          </el-form-item>
        </el-form>
      </template>

      <template v-else-if="step === 'preview'">
        <el-alert
          v-if="preview && !preview.ok" type="error" :closable="false" show-icon
          title="校验未通过，尚未写入任何内容"
        >
          <ul class="issue-list">
            <li v-for="error in preview.errors" :key="error">{{ error }}</li>
          </ul>
        </el-alert>
        <el-alert
          v-else-if="preview" type="success" :closable="false" show-icon
          :title="`校验通过：${preview.skills.length} 个技能，${preview.totalFiles} 个文件 · ${formatBytes(preview.totalBytes)}`"
        />

        <el-alert
          v-if="preview?.conflicts.length" type="warning" :closable="false" show-icon
          :title="`同名冲突 ${preview.conflicts.length} 个：${preview.conflicts.join('、')}`"
        >
          预览阶段不会覆盖；请重命名技能或先删除同名项。
        </el-alert>

        <div v-if="preview?.skills.length" class="preview-grid">
          <div v-for="item in preview.skills" :key="item.name" class="preview-card" :class="{ conflict: item.conflict }">
            <div class="preview-head">
              <b>{{ item.name }}</b>
              <el-tag v-if="item.version" size="small" effect="plain">v{{ item.version }}</el-tag>
              <el-tag v-if="item.conflict" size="small" type="warning" effect="plain">同名</el-tag>
            </div>
            <p>{{ item.description || '（无描述）' }}</p>
            <div class="preview-meta">
              <span>{{ item.directory }}</span>
              <span>{{ item.fileCount }} 文件 · {{ formatBytes(item.totalBytes) }}</span>
            </div>
            <div v-if="item.scripts.length" class="preview-tags">
              <span class="cell-sub">脚本</span>
              <el-tag v-for="script in item.scripts.slice(0, 6)" :key="script" size="small" effect="plain">{{ script }}</el-tag>
              <span v-if="item.scripts.length > 6" class="cell-sub">+{{ item.scripts.length - 6 }}</span>
            </div>
            <div class="preview-tags">
              <span class="cell-sub">资源 {{ item.resources.length }}</span>
              <el-tag v-for="resource in item.resources.slice(0, 4)" :key="resource" size="small" type="info" effect="plain">
                {{ resource }}
              </el-tag>
            </div>
            <div v-for="warning in item.warnings" :key="warning" class="preview-warning">{{ warning }}</div>
          </div>
        </div>

        <div v-if="preview?.importRoot" class="import-root">
          导入位置：<code>{{ preview.importRoot }}</code>
        </div>

        <div class="bind-box">
          <div class="bind-head">
            <b>立即绑定到智能体（可选）</b>
            <span class="cell-sub">只影响选中的档案；已设为“全部技能”的档案无需重复绑定。</span>
          </div>
          <el-select
            v-model="selectedAgents" multiple filterable collapse-tags collapse-tags-tooltip
            placeholder="不绑定，稍后在智能体绑定页配置" style="width: 100%"
          >
            <el-option v-for="agent in agents" :key="agent.id" :label="agent.name" :value="agent.id" />
          </el-select>
        </div>
      </template>

      <template v-else-if="step === 'done' && done">
        <el-result icon="success" title="添加完成">
          <template #sub-title>
            <span>{{ done.message }}</span>
          </template>
        </el-result>
        <el-alert
          v-if="done.warnings.length" type="warning" :closable="false" show-icon
          title="部分智能体尚未启用这些技能"
        >
          <ul class="issue-list">
            <li v-for="warning in done.warnings" :key="warning">
              {{ warning }} 的技能过滤规则未包含新技能，可在「智能体」页把它加入 include。
            </li>
          </ul>
        </el-alert>
        <div class="done-list">
          <b>技能（{{ done.names.length }}）</b>
          <div class="preview-tags">
            <el-tag v-for="name in done.names" :key="name" size="small" effect="plain">{{ name }}</el-tag>
          </div>
          <p v-if="done.skipped.length" class="cell-sub">跳过：{{ done.skipped.join('；') }}</p>
          <p v-if="done.conflicts.length" class="preview-warning">冲突：{{ done.conflicts.join('、') }}</p>
        </div>
        <div v-if="done.bindings.length" class="done-bindings">
          <b>智能体绑定</b>
          <div v-for="item in done.bindings" :key="item.agent" class="binding-row">
            <el-tag size="small" :type="item.ok ? 'success' : 'danger'" effect="plain">{{ item.agent }}</el-tag>
            <span class="cell-sub">{{ item.message }}</span>
          </div>
        </div>
        <div class="next-actions">
          <span class="cell-sub">下一步：在对话中让模型加载技能，或到智能体页调整绑定。</span>
          <el-button size="small" @click="goBindings">配置智能体绑定</el-button>
          <el-button size="small" @click="addAnother">再添加一个</el-button>
        </div>
      </template>
    </div>

    <template #footer>
      <template v-if="step === 'source'">
        <el-button @click="close">取消</el-button>
      </template>
      <template v-else-if="step === 'form'">
        <el-button @click="step = 'source'">上一步</el-button>
        <el-button type="primary" :loading="previewing" :disabled="!canPreview" @click="runPreview">预览并校验</el-button>
      </template>
      <template v-else-if="step === 'preview'">
        <el-button @click="step = 'form'">返回修改</el-button>
        <el-button type="primary" :loading="importing" :disabled="!preview?.ok" @click="confirmImport">
          确认导入
        </el-button>
      </template>
      <template v-else>
        <el-button @click="close">完成</el-button>
      </template>
    </template>
  </el-dialog>
</template>

<style scoped>
.skill-add-body { display: flex; flex-direction: column; gap: 14px; }
.step-bar { display: flex; align-items: center; gap: 10px; font-size: 12px; color: var(--muted); }
.step-bar span { padding: 3px 9px; border-radius: 999px; background: var(--panel-soft); }
.step-bar span.active { color: var(--accent-text); background: rgba(109, 124, 255, .13); font-weight: 600; }
.step-bar span.done { color: var(--ok); }
.step-bar i { flex: 1; height: 1px; background: var(--line); }
.step-hint { margin: 0; font-size: 12.5px; color: var(--muted); line-height: 1.7; }
.source-cards { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 12px; }
.source-card {
  display: flex; flex-direction: column; align-items: flex-start; gap: 7px; text-align: left;
  padding: 15px; border: 1px solid var(--line); border-radius: 12px; background: var(--panel);
  color: var(--text); cursor: pointer; transition: border-color .15s, transform .15s;
}
.source-card:hover, .source-card.active { border-color: var(--accent); transform: translateY(-1px); }
.source-card b { font-size: 13.5px; }
.source-card span { font-size: 12px; color: var(--muted); line-height: 1.6; }
.source-card code {
  font-size: 11px; color: var(--muted); background: var(--panel-soft); border-radius: 7px;
  padding: 7px 8px; width: 100%; line-height: 1.55; word-break: break-word;
}
.source-foot { display: flex; align-items: center; gap: 4px; font-size: 12px; }
.form-panel { display: flex; flex-direction: column; gap: 12px; }
.drop-zone {
  display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 6px;
  min-height: 158px; padding: 20px; border: 1.5px dashed var(--line); border-radius: 12px;
  background: var(--panel-soft); cursor: pointer; text-align: center;
}
.drop-zone.over, .drop-zone:hover { border-color: var(--accent); }
.drop-zone.filled { border-style: solid; }
.drop-zone b { font-size: 13px; }
.drop-zone span { font-size: 12px; color: var(--muted); }
.code-sample {
  margin: 6px 0 0; font-family: var(--mono); font-size: 12px; line-height: 1.6;
  white-space: pre-wrap; color: var(--muted);
}
.inline-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
.body-editor :deep(textarea) { font-family: var(--mono); font-size: 12.5px; line-height: 1.7; }
.issue-list { margin: 6px 0 0; padding-left: 18px; line-height: 1.7; }
.preview-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 12px; }
.preview-card { border: 1px solid var(--line); border-radius: 12px; padding: 13px; background: var(--panel); }
.preview-card.conflict { border-color: var(--warn); }
.preview-head { display: flex; align-items: center; gap: 7px; }
.preview-head b { font-family: var(--mono); font-size: 13px; }
.preview-card p { margin: 7px 0; font-size: 12.5px; color: var(--muted); line-height: 1.65; }
.preview-meta { display: flex; justify-content: space-between; gap: 8px; font-size: 11px; color: var(--muted); }
.preview-meta span:first-child { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.preview-tags { display: flex; flex-wrap: wrap; align-items: center; gap: 5px; margin-top: 8px; }
.preview-warning { margin-top: 7px; font-size: 11.5px; color: var(--warn); line-height: 1.6; }
.import-root { font-size: 12px; color: var(--muted); }
.bind-box { border: 1px solid var(--line); border-radius: 12px; padding: 12px; display: flex; flex-direction: column; gap: 8px; }
.bind-head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 8px; }
.done-list, .done-bindings { border: 1px solid var(--line); border-radius: 12px; padding: 12px; }
.done-list b, .done-bindings b { font-size: 12.5px; }
.binding-row { display: flex; align-items: center; gap: 8px; margin-top: 6px; }
.next-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.next-actions .cell-sub { flex: 1; min-width: 180px; }
@media (max-width: 680px) {
  .source-cards { grid-template-columns: 1fr; }
  .inline-grid { grid-template-columns: 1fr; }
  .step-bar { font-size: 11px; gap: 5px; }
  .step-bar span { padding: 2px 6px; }
}
</style>
