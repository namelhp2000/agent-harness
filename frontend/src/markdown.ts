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

/** 代码块：语言标签 + 复制按钮 + 高亮；复制内容放在 data-code 里由组件委托处理。 */
md.renderer.rules.fence = (tokens, idx) => {
  const token = tokens[idx]
  const raw = token.content || ''
  const language = resolveLanguage(token.info || '')
  let highlighted: string
  if (language) {
    try {
      highlighted = hljs.highlight(raw, { language, ignoreIllegals: true }).value
    } catch {
      highlighted = md.utils.escapeHtml(raw)
    }
  } else {
    highlighted = md.utils.escapeHtml(raw)
  }
  const label = language || (token.info || '').trim() || 'text'
  const encoded = encodeURIComponent(raw)
  return `<div class="code-block">`
    + `<div class="code-head"><span class="code-lang">${md.utils.escapeHtml(label)}</span>`
    + `<button type="button" class="code-copy" data-copy="${encoded}">复制</button></div>`
    + `<pre class="hljs"><code>${highlighted}</code></pre></div>`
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
