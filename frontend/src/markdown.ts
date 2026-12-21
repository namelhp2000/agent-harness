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

/** 代码高亮指标：用于验证“离屏代码块不 tokenize、进入视口才高亮”。 */
export const highlightMetrics = { blocks: 0, highlighted: 0 }
if (typeof globalThis !== 'undefined') {
  (globalThis as unknown as { __ahHighlight?: typeof highlightMetrics }).__ahHighlight = highlightMetrics
}

/**
 * 代码块：语言标签 + 复制按钮；高亮延迟到进入视口（IntersectionObserver 调用
 * highlightCodeElement），长历史里离屏的大代码块不再在首屏做 tokenize。
 * 复制内容放在 data-copy 里，保持原文，不受高亮影响。
 */
md.renderer.rules.fence = (tokens, idx) => {
  const token = tokens[idx]
  const raw = token.content || ''
  const language = resolveLanguage(token.info || '')
  // 标签优先显示作者写的语言名（html/js/ts 等），解析后的 hljs 名只用于高亮。
  // 否则 ```html 会显示成 “xml”，与代码内容/常见习惯不一致。
  const label = (token.info || '').trim().toLowerCase() || language || 'text'
  const encoded = encodeURIComponent(raw)
  const escaped = md.utils.escapeHtml(raw)
  const pending = language && raw.length > 0 ? ' data-highlight-pending="1"' : ''
  if (language && raw.length > 0) highlightMetrics.blocks += 1
  return `<div class="code-block">`
    + `<div class="code-head"><span class="code-lang">${md.utils.escapeHtml(label)}</span>`
    + `<button type="button" class="code-copy" data-copy="${encoded}">复制</button></div>`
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

/** 渲染 Markdown；解析失败时退回纯文本，避免整条消息消失。 */
export function renderMarkdown(text: string): string {
  if (!text) return ''
  try {
    return md.render(text)
  } catch {
    return `<p>${md.utils.escapeHtml(text)}</p>`
  }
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
    return renderMarkdown(streaming ? stabilizeStreamingMarkdown(text) : text)
  }

  // 首次切分：把已稳定前缀一次性渲染并缓存；之后只在边界前移时追加新稳定段。
  if (state.boundary > state.prefixLength) {
    const chunk = text.slice(state.prefixLength, state.boundary)
    state.prefixHtml = state.prefixLength === 0 && firstRender
      ? renderMarkdown(chunk)
      : state.prefixHtml + renderMarkdown(chunk)
    state.prefixLength = state.boundary
  }

  const tail = text.slice(state.prefixLength)
  if (tail !== state.tailText || state.tailStreaming !== streaming) {
    state.tailHtml = renderMarkdown(streaming ? stabilizeStreamingMarkdown(tail) : tail)
    state.tailText = tail
    state.tailStreaming = streaming
    markdownMetrics.incremental += 1
  } else {
    markdownMetrics.tailReuse += 1
  }
  return state.prefixHtml + state.tailHtml
}
