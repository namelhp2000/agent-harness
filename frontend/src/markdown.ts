import MarkdownIt from 'markdown-it'
import hljs from 'highlight.js/lib/core'
import javascript from 'highlight.js/lib/languages/javascript'
import typescript from 'highlight.js/lib/languages/typescript'
import json from 'highlight.js/lib/languages/json'
import bash from 'highlight.js/lib/languages/bash'
import python from 'highlight.js/lib/languages/python'
import csharp from 'highlight.js/lib/languages/csharp'
import sql from 'highlight.js/lib/languages/sql'
import xml from 'highlight.js/lib/languages/xml'
import css from 'highlight.js/lib/languages/css'
import yaml from 'highlight.js/lib/languages/yaml'
import go from 'highlight.js/lib/languages/go'
import java from 'highlight.js/lib/languages/java'
import markdown from 'highlight.js/lib/languages/markdown'
import diff from 'highlight.js/lib/languages/diff'
import plaintext from 'highlight.js/lib/languages/plaintext'

// 只注册常用语言，避免把整个 highlight.js 打进包里。
const languages: Record<string, Parameters<typeof hljs.registerLanguage>[1]> = {
  javascript, typescript, json, bash, python, csharp, sql, xml, css, yaml, go, java, markdown, diff, plaintext,
}
for (const [name, definition] of Object.entries(languages)) {
  hljs.registerLanguage(name, definition)
}

const aliasMap: Record<string, string> = {
  js: 'javascript',
  jsx: 'javascript',
  ts: 'typescript',
  tsx: 'typescript',
  sh: 'bash',
  shell: 'bash',
  zsh: 'bash',
  py: 'python',
  cs: 'csharp',
  yml: 'yaml',
  html: 'xml',
  vue: 'xml',
  text: 'plaintext',
  txt: 'plaintext',
}

const md = new MarkdownIt({
  html: false,
  linkify: true,
  breaks: true,
  typographer: false,
})

function resolveLanguage(raw: string): string {
  const name = (raw || '').trim().toLowerCase()
  if (!name) return ''
  const mapped = aliasMap[name] || name
  return hljs.getLanguage(mapped) ? mapped : ''
}

/**
 * 代码块「下载」规则（对照开源 harness 的代码块动作）：
 * - 只给「能作为文件带走」的块下载：内容非空，且语言能映射到扩展名，或 info 里写了文件名；
 * - `diff`/`patch` 以及未知语言（纯日志、命令输出）只保留「复制」，不硬塞下载；
 * - 流式输出中未闭合的最后一个围栏不提供下载，避免用户下到半截文件。
 */
const downloadExtensions: Record<string, string> = {
  html: 'html', htm: 'html', css: 'css', scss: 'scss', less: 'less', svg: 'svg',
  js: 'js', javascript: 'js', mjs: 'mjs', cjs: 'cjs', jsx: 'jsx',
  ts: 'ts', typescript: 'ts', tsx: 'tsx', vue: 'vue',
  json: 'json', jsonc: 'json', yaml: 'yaml', yml: 'yml', toml: 'toml', ini: 'ini',
  xml: 'xml', md: 'md', markdown: 'md', txt: 'txt', text: 'txt', plaintext: 'txt',
  py: 'py', python: 'py', cs: 'cs', csharp: 'cs', java: 'java', go: 'go',
  rs: 'rs', rust: 'rs', c: 'c', h: 'h', cpp: 'cpp', hpp: 'hpp', php: 'php',
  rb: 'rb', ruby: 'rb', kt: 'kt', kotlin: 'kt', swift: 'swift', scala: 'scala', dart: 'dart',
  sh: 'sh', bash: 'sh', shell: 'sh', zsh: 'sh', ps1: 'ps1', powershell: 'ps1',
  sql: 'sql', csv: 'csv', graphql: 'graphql', proto: 'proto', tex: 'tex', lua: 'lua', r: 'r',
}

/** 下载时给 Blob 的 MIME；未命中一律按 UTF-8 纯文本，避免浏览器猜成二进制。 */
const downloadMimeTypes: Record<string, string> = {
  html: 'text/html', htm: 'text/html', css: 'text/css', js: 'text/javascript', mjs: 'text/javascript',
  cjs: 'text/javascript', jsx: 'text/javascript', ts: 'text/typescript', tsx: 'text/typescript',
  json: 'application/json', jsonc: 'application/json', md: 'text/markdown', markdown: 'text/markdown',
  csv: 'text/csv', xml: 'application/xml', svg: 'image/svg+xml', yaml: 'text/yaml', yml: 'text/yaml',
  py: 'text/x-python', sh: 'text/x-shellscript', sql: 'application/sql', vue: 'text/plain',
}

/** 下载文件名长度上限（保留扩展名）。 */
const MAX_FILE_NAME = 80

/** info 串里的语言部分：`html title=x.html` / `html:x.html` 都取 `html`。 */
function infoLanguage(info: string): string {
  const head = (info.trim().split(/\s+/)[0] || '').toLowerCase()
  return head.split(':')[0]
}

/**
 * 文件名清洗：去掉路径分隔符与 Windows 保留字符/控制字符，压缩空白，去掉首尾点与短横；
 * 中文/emoji 原样保留（这些是合法文件名，不该被替换）。超长时截断主体、保留扩展名。
 */
export function sanitizeFileName(name: string, language = ''): string {
  const ext = downloadExtensions[language] || ''
  let value = (name || '').trim().replace(/^["'“”]+|["'“”]+$/g, '')
  value = value.replace(/[\u0000-\u001f\u007f<>:"/\\|?*]/g, '-')
  value = value.replace(/\s+/g, ' ').replace(/^[.\s_-]+|[.\s_-]+$/g, '')
  if (value && ext && !value.includes('.')) value = `${value}.${ext}`
  if (!value) value = ext ? `snippet.${ext}` : ''
  if (value.length > MAX_FILE_NAME) {
    const dot = value.lastIndexOf('.')
    const tail = dot > 0 && value.length - dot <= 12 ? value.slice(dot) : ''
    value = value.slice(0, MAX_FILE_NAME - tail.length) + tail
  }
  return value
}

/** 从 info 串提取作者写的文件名：`title=`/`filename=`/`name=`、`lang:file`、`lang file`。 */
function extractFileName(info: string, language: string): string {
  const text = info.trim()
  if (!text) return ''
  const kv = /(?:^|\s)(?:title|filename|file|name)\s*=\s*(?:"([^"]*)"|'([^']*)'|(\S+))/i.exec(text)
  const named = kv ? (kv[1] ?? kv[2] ?? kv[3] ?? '') : ''
  if (named) return sanitizeFileName(named, language)
  const head = text.split(/\s+/)[0] || ''
  const colon = head.indexOf(':') >= 0 ? head.slice(head.indexOf(':') + 1) : ''
  if (colon) return sanitizeFileName(colon, language)
  const rest = text.split(/\s+/).slice(1).join(' ').trim()
  if (rest && !rest.includes('=')) return sanitizeFileName(rest, language)
  return ''
}

/** 该代码块可下载时返回文件名，否则返回空串（只保留复制）。 */
function downloadFileName(info: string, language: string, raw: string): string {
  if (!raw.trim()) return ''
  const named = extractFileName(info, language)
  if (named) return named
  const ext = downloadExtensions[language] || ''
  return ext ? `snippet.${ext}` : ''
}

/** 按文件名里的扩展名给出 Blob MIME，文本类统一带 charset=utf-8。 */
export function downloadMimeType(name: string): string {
  const ext = (name.split('.').pop() || '').toLowerCase()
  const base = downloadMimeTypes[ext] || 'text/plain'
  return base.includes('charset') ? base : `${base};charset=utf-8`
}

/** 代码高亮指标：用于验证“离屏代码块不 tokenize、进入视口才高亮”。 */
export const highlightMetrics = { blocks: 0, highlighted: 0 }
if (typeof globalThis !== 'undefined') {
  (globalThis as unknown as { __ahHighlight?: typeof highlightMetrics }).__ahHighlight = highlightMetrics
}

/** 渲染期上下文：流式中间态下，末尾未闭合的围栏不给下载按钮。 */
interface MarkdownEnv {
  streaming?: boolean
  trailingOpenFence?: boolean
  lastFenceIndex?: number
}

/**
 * 代码块：语言标签 + 下载/复制动作；高亮延迟到进入视口（IntersectionObserver 调用
 * highlightCodeElement），长历史里离屏的大代码块不再在首屏做 tokenize。
 * 复制内容放在 data-copy 里，保持原文，不受高亮影响。
 * 下载只给 data-name（清洗后的文件名），内容复用同一份 data-copy，避免属性体积翻倍。
 */
md.renderer.rules.fence = (tokens, idx, _options, env) => {
  const token = tokens[idx]
  const raw = token.content || ''
  const info = token.info || ''
  // 作者写的语言名：`html` / `html title=x` / `html:x` 都取 `html`；没写语言则为空。
  const langKey = infoLanguage(info)
  const language = resolveLanguage(langKey || info.trim())
  // 标签优先显示作者写的语言名（html/js/ts 等），解析后的 hljs 名只用于高亮。
  // 否则 ```html 会显示成 “xml”，与代码内容/常见习惯不一致。
  const label = langKey || language || 'text'
  const encoded = encodeURIComponent(raw)
  const escaped = md.utils.escapeHtml(raw)
  const pending = language && raw.length > 0 ? ' data-highlight-pending="1"' : ''
  if (language && raw.length > 0) highlightMetrics.blocks += 1
  const context = env as MarkdownEnv | undefined
  // 流式时最后一个围栏可能还没闭合：此时内容不完整，不给下载。
  const unfinished = Boolean(context?.streaming && context.trailingOpenFence) && idx === context?.lastFenceIndex
  const fileName = unfinished ? '' : downloadFileName(info, langKey, raw)
  const download = fileName
    ? `<button type="button" class="code-download" data-download="1" data-name="${encodeURIComponent(fileName)}"`
      + ` aria-label="下载 ${md.utils.escapeHtml(fileName)}">下载</button>`
    : ''
  return `<div class="code-block">`
    + `<div class="code-head"><span class="code-lang">${md.utils.escapeHtml(label)}</span>`
    + `<span class="code-actions">${download}`
    + `<button type="button" class="code-copy" data-copy="${encoded}">复制</button></span></div>`
    + `<pre class="hljs" data-lang="${language}"${pending}><code>${escaped}</code></pre></div>`
}

/**
 * 高亮一个待处理代码块；已高亮/不支持的语言返回 false。
 * 失败时保留转义纯文本，不影响复制与阅读。
 */
export function highlightCodeElement(pre: HTMLElement): boolean {
  if (!pre.dataset.highlightPending) return false
  const language = pre.dataset.lang || ''
  const code = pre.querySelector('code')
  delete pre.dataset.highlightPending
  if (!code || !language) return false
  try {
    code.innerHTML = hljs.highlight(code.textContent || '', { language, ignoreIllegals: true }).value
    pre.dataset.highlighted = '1'
    highlightMetrics.highlighted += 1
    return true
  } catch {
    return false
  }
}

// 表格在窄屏可横向滚动，避免撑破气泡。
md.renderer.rules.table_open = () => '<div class="table-wrap"><table>\n'
md.renderer.rules.table_close = () => '</table></div>\n'

const defaultLinkOpen = md.renderer.rules.link_open
  || ((tokens, idx, options, _env, self) => self.renderToken(tokens, idx, options))
md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
  tokens[idx].attrSet('target', '_blank')
  tokens[idx].attrSet('rel', 'noopener noreferrer')
  return defaultLinkOpen(tokens, idx, options, env, self)
}

function renderMarkdownWith(text: string, streaming: boolean, trailingOpenFence: boolean): string {
  if (!text) return ''
  try {
    const env: MarkdownEnv = { streaming, trailingOpenFence }
    const tokens = md.parse(text, env)
    let lastFenceIndex = -1
    for (let i = 0; i < tokens.length; i += 1) {
      if (tokens[i].type === 'fence') lastFenceIndex = i
    }
    env.lastFenceIndex = lastFenceIndex
    return md.renderer.render(tokens, md.options, env)
  } catch {
    return `<p>${md.utils.escapeHtml(text)}</p>`
  }
}

/**
 * 渲染一段 Markdown；解析失败时退回纯文本，避免整条消息消失。
 * streaming=true 时把「末尾围栏是否未闭合」带进渲染上下文，未闭合的代码块不显示下载。
 */
export function renderMarkdown(text: string, streaming = false): string {
  return renderMarkdownWith(text, streaming, streaming && Boolean(openFenceAtEnd(text)))
}

// ---------------- 增量渲染 ----------------
// 流式正文每个分片都会触发一次渲染。整段重解析 + 高亮的成本随消息长度线性增长，
// 上万字的回复会明显掉帧。这里把正文切成「稳定前缀 + 未稳定尾部」：
// 只在确认安全的位置（空行且围栏已闭合、下一行不是列表/引用/表格/缩进续行）切分，
// 稳定前缀缓存成 HTML，每个分片只重解析尾部，渲染结果与整段渲染一致。

/** 低于该长度不做切分：整段渲染本来就很快，切分反而增加复杂度。 */
const SPLIT_MIN_LENGTH = 1800

const FENCE_OPEN = /^ {0,3}(`{3,}|~{3,})/

export interface MarkdownStreamState {
  text: string
  /** 已扫描到的位置（始终位于行首，尾部半行留到下一次扫描） */
  scanPos: number
  /** 当前打开的代码围栏标记（如 ```），未打开为 null */
  fence: string | null
  prevBlank: boolean
  /** 最近一个安全切分点（尾部起点） */
  boundary: number
  prefixHtml: string
  prefixLength: number
  tailText: string
  tailHtml: string
  /** 缓存尾部是否按“流式中间态”渲染（结束后需要按静态重渲染一次） */
  tailStreaming: boolean
  renders: number
}

export function createMarkdownStreamState(): MarkdownStreamState {
  return {
    text: '',
    scanPos: 0,
    fence: null,
    prevBlank: true,
    boundary: 0,
    prefixHtml: '',
    prefixLength: 0,
    tailText: '',
    tailHtml: '',
    tailStreaming: false,
    renders: 0,
  }
}

function resetState(state: MarkdownStreamState): void {
  state.text = ''
  state.scanPos = 0
  state.fence = null
  state.prevBlank = true
  state.boundary = 0
  state.prefixHtml = ''
  state.prefixLength = 0
  state.tailText = ''
  state.tailHtml = ''
  state.tailStreaming = false
  state.renders = 0
}

/**
 * 切分点后的一行必须能独立成块：列表项、引用、表格、缩进续行一旦被切开，
 * 编号会重排、表格会断列，所以这些行首一律不作为切分点。
 */
function isSafeStart(line: string): boolean {
  if (!line) return false
  const first = line[0]
  if (first === ' ' || first === '\t') return false
  if ('-*+>|'.includes(first)) return false
  if (/^\d{1,9}[.)]\s/.test(line)) return false
  return true
}

/** 推进行级扫描：只在完整行上更新围栏状态与切分点。 */
function advance(state: MarkdownStreamState, text: string): void {
  let pos = state.scanPos
  while (pos < text.length) {
    const newline = text.indexOf('\n', pos)
    if (newline < 0) break
    const lineStart = pos
    const line = text.slice(lineStart, newline)
    pos = newline + 1
    const marker = FENCE_OPEN.exec(line)?.[1] || ''
    if (state.fence) {
      if (marker && marker[0] === state.fence[0] && marker.length >= state.fence.length &&
          line.trim().length === marker.length) {
        state.fence = null
      }
    } else if (marker) {
      state.fence = marker
    } else if (state.prevBlank && isSafeStart(line)) {
      state.boundary = lineStart
    }
    state.prevBlank = line.trim().length === 0
  }
  state.scanPos = pos
}

/** 渲染指标：用于验证「增量渲染确实减少了整段重解析」，也便于排查掉帧。 */
export interface MarkdownMetrics {
  renders: number
  full: number
  incremental: number
  tailReuse: number
}

export const markdownMetrics: MarkdownMetrics = { renders: 0, full: 0, incremental: 0, tailReuse: 0 }
if (typeof globalThis !== 'undefined') {
  // 诊断入口：e2e 用它读取渲染次数，并对比「整段渲染 vs 增量渲染」的实际耗时。
  const diagnostics = globalThis as unknown as {
    __ahMarkdown?: MarkdownMetrics
    __ahMarkdownFullRender?: (text: string) => string
    __ahMarkdownIncrementalRender?: (state: MarkdownStreamState, text: string) => string
    __ahMarkdownNewState?: () => MarkdownStreamState
  }
  diagnostics.__ahMarkdown = markdownMetrics
  diagnostics.__ahMarkdownFullRender = renderMarkdown
  diagnostics.__ahMarkdownIncrementalRender = renderMarkdownIncremental
  diagnostics.__ahMarkdownNewState = createMarkdownStreamState
}

/** 扫描文本末尾是否停在未闭合的代码围栏里，返回该围栏标记（如 ```）或 null。 */
function openFenceAtEnd(text: string): string | null {
  let fence: string | null = null
  for (const line of text.split('\n')) {
    const marker = /^ {0,3}(`{3,}|~{3,})/.exec(line)?.[1] || ''
    if (!marker) continue
    if (fence) {
      if (marker[0] === fence[0] && marker.length >= fence.length && line.trim().length === marker.length) fence = null
    } else {
      fence = marker
    }
  }
  return fence
}

/**
 * 流式中间态稳定化：只补齐“最后一行/最后一块”里还没闭合的标记。
 *
 * 流式输出中 `**重点`、`` `code ``、`[标题](` 这类半成品会被原样吐出反引号/星号，
 * 甚至把后面的内容吞进代码块；这里按最小规则补上闭合符，让中间态也保持可读。
 * 只在 streaming=true 时调用，消息结束后按静态重渲染，最终结果与整段渲染完全一致。
 * 不处理裸 HTML 标签：`html:false` 会把它转义成可见文本，这本身就是明确的降级。
 */
export function stabilizeStreamingMarkdown(text: string): string {
  if (!text) return ''
  const fence = openFenceAtEnd(text)
  // 围栏未闭合：显式补一个闭合围栏，避免后续内容被一直当成代码
  if (fence) return `${text}\n${fence}`
  const index = text.lastIndexOf('\n')
  const head = text.slice(0, index + 1)
  let tail = text.slice(index + 1)
  if (!tail) return text
  // 行内代码：奇数个反引号
  if ((tail.match(/`/g) || []).length % 2 === 1) tail += '`'
  // 粗体：奇数个 **（单个 * 多为列表符号或强调，交给 markdown-it 原样处理）
  if ((tail.match(/\*\*/g) || []).length % 2 === 1) tail += '**'
  // 链接：补 [] 与 ()
  const opens = (tail.match(/\[/g) || []).length
  const closes = (tail.match(/\]/g) || []).length
  if (opens > closes) tail += ']()'
  else if (/\]\([^)]*$/.test(tail)) tail += ')'
  // 表格行：补上结尾竖线，半行单元格不会把整行挤成普通段落
  if (/^\s*\|/.test(tail) && !/\|\s*$/.test(tail)) tail += ' |'
  return head + tail
}

/**
 * 增量渲染一条流式消息：文本只追加时复用稳定前缀 HTML，仅重解析尾部。
 * 文本被替换（切换会话/编辑）时自动退回整段渲染。
 * streaming=true 时尾部按“流式中间态”补齐未闭合标记；结束后传 false 会重渲染一次，
 * 保证最终 HTML 与整段静态渲染一致。
 */
export function renderMarkdownIncremental(state: MarkdownStreamState, text: string, streaming = false): string {
  markdownMetrics.renders += 1
  if (!text) {
    resetState(state)
    return ''
  }
  if (!text.startsWith(state.text)) {
    resetState(state)
  }

  state.text = text
  const firstRender = state.renders === 0
  state.renders += 1
  advance(state, text)

  if (text.length < SPLIT_MIN_LENGTH || state.boundary === 0) {
    markdownMetrics.full += 1
    state.prefixHtml = ''
    state.prefixLength = 0
    state.tailText = ''
    state.tailHtml = ''
    state.tailStreaming = false
    // 稳定前缀按「已完成」渲染（边界一定在围栏外），下载按钮照常显示；
    // 尾部可能停在未闭合围栏里，只有这一段需要把 streaming/openFence 带下去。
    return renderMarkdownWith(streaming ? stabilizeStreamingMarkdown(text) : text,
      streaming, streaming && Boolean(openFenceAtEnd(text)))
  }

  // 首次切分：把已稳定前缀一次性渲染并缓存；之后只在边界前移时追加新稳定段。
  if (state.boundary > state.prefixLength) {
    const chunk = text.slice(state.prefixLength, state.boundary)
    state.prefixHtml = state.prefixLength === 0 && firstRender
      ? renderMarkdownWith(chunk, false, false)
      : state.prefixHtml + renderMarkdownWith(chunk, false, false)
    state.prefixLength = state.boundary
  }

  const tail = text.slice(state.prefixLength)
  if (tail !== state.tailText || state.tailStreaming !== streaming) {
    state.tailHtml = renderMarkdownWith(streaming ? stabilizeStreamingMarkdown(tail) : tail,
      streaming, streaming && Boolean(openFenceAtEnd(tail)))
    state.tailText = tail
    state.tailStreaming = streaming
    markdownMetrics.incremental += 1
  } else {
    markdownMetrics.tailReuse += 1
  }
  return state.prefixHtml + state.tailHtml
}
