# 对话 Markdown「标记」专项：流式半成品与特殊内容

用户反馈：智能体对话里的标记（markup）显示有问题——截图圈出了代码块顶部的语言标签/动作区，
以及正文里半截标记的表现。结合两张截图与代码定位，问题分两类：

1. **流式半成品标记原样露出**：模型按 token 输出，`**重点`、`` `code ``、`[标题](`、表格半行
   在中间态会被 markdown-it 按字面渲染，屏幕上出现裸 `**`、裸反引号，未闭合围栏还可能把后面的
   正文吞进代码块。
2. **代码块语言标签显示的是 hljs 语言 id**：` ```html ` 被解析成 `xml`，标签显示 “xml”，
   与作者写的 `html`、与截图里的 `html` 都不一致。

> 截图里代码块右侧的 “下载 / 运行” 按钮不在本仓库（本仓库代码块只有「复制」，见
> `markdown.ts` 的 fence 渲染规则）；本轮按本仓库实际 UI 修复标记渲染，若需要新增下载/运行入口需另立需求。

## 1. 现状与根因

| 环节 | 现状 | 问题 |
| --- | --- | --- |
| 解析器 | `markdown-it`，`html:false`、`linkify:true`、`breaks:true` | 裸 HTML 一律转义（安全），但半成品行内标记会按字面输出 |
| 流式渲染 | `renderMarkdownIncremental`：稳定前缀缓存 + 未稳定尾部重渲染 | 尾部是“半句话”，没有补齐闭合符 |
| 完成态 | 同一个函数，`streaming` 概念不存在 | 无法区分“还在写”和“写完了”，中间态与最终态共用一套渲染 |
| 代码块 | `fence` 规则输出 `<div.code-block><div.code-head>语言 + 复制</div><pre>` | 标签用了 `resolveLanguage()` 的结果，`html→xml` |
| 安全 | `html:false` + `link_open` 强制 `target=_blank rel=noopener` | 保持不动 |

## 2. 改动

### 2.1 流式中间态补齐（`markdown.ts`）

新增 `stabilizeStreamingMarkdown(text)`，只处理**最后一行/最后一块**：

- 末尾处于未闭合围栏中 → 补一个闭合围栏，代码块不会把后续正文吞进去；
- 最后一行反引号个数为奇数 → 补一个反引号；
- `**` 个数为奇数 → 补 `**`；
- `[` 多于 `]` → 补 `](`；`](` 未闭合 → 补 `)`；
- 以 `|` 开头的表格行没有结尾竖线 → 补 `|`。

它**只在 `streaming=true` 时调用**：消息结束后 `streaming=false` 会强制重渲染尾部
（`state.tailStreaming` 参与缓存判断），因此最终 HTML 与整段静态渲染逐字节一致。

### 2.2 把「是否流式」接到渲染层

- `MarkdownView.vue` 新增 `streaming` prop，传给 `renderMarkdownIncremental`；
- `ChatMessage.vue` 用已有的 `live`（本轮最后一条仍在输出的消息）驱动它。

### 2.3 代码块语言标签

`label` 改为优先取作者写的 info 串（`html` / `js` / `ts`），hljs 解析结果只用于高亮，
` ```html ` 现在显示 `html`，与内容一致。

### 2.4 保持不变

XSS 转义（`<mark>`、`<script>` 只显示为文本）、表格横向滚动、代码块复制、离屏高亮、
12 万字渲染上限、长文本折叠、页签 keep-alive 全部未改。

## 3. 三轮测试

脚本：`python3 scripts/markdown_stream_rounds.py`（后端 5170 + 模型桩 5190，临时 SQLite）。

| 轮次 | 覆盖 | 结果 |
| --- | --- | --- |
| R1 | 完成态：粗体/行内代码/html 代码块语言标签/表格/链接/`<mark>`/`<script>`/emoji/长 URL/LaTeX | 12/12 |
| R2 | 流式边界：逐字、3 字切片、长文本增量切分（>1800）；中间态无裸标记、结束态与静态逐字节一致 | 22/22 |
| R3 | 真机：模型按 3 字切片流式送出特殊内容，最终 DOM、页签切换、390 窄屏、控制台 0 错误 | 13/13 |

关键断言：

- 中间态：`**` / 反引号 / `](` 不出现；未闭合围栏在中间态已经是 `.code-block`；
- 结束态：`renderIncremental(text, streaming=false) === renderMarkdown(text)`（逐字节相等）；
- 安全：`<mark>`、`<script>` 只以文本出现，DOM 里没有对应标签；
- 真机：`.code-lang` 文本为 `html`、`.code-copy` 恰好 1 个、表格与 `strong` 正常、emoji 保留。

构建与回归：`vue-tsc -b && vite build`；`dotnet build -warnaserror`；`dotnet test`；
`scripts/chat_stream_rounds.py` 37/37（对话长稳/中断/大输出未回归）。

## 4. 截图

- 真机最终态：`docs/screenshots/markdown-stream-final.png`
- 390 窄屏：`docs/screenshots/markdown-390.png`

## 5. 限制与未验证项

- 裸 HTML 不渲染（`html:false`）：`<mark>`、`<details>` 等只显示为文本，这是安全上的明确降级；
  若产品需要受控 HTML，需要单独做白名单 sanitize，不能直接放开。
- LaTeX 不求值：`$x^2$` 原样显示，未引入公式渲染依赖。
- 单行内嵌套未闭合（如 `**a `code b`）只按最外层计数补齐，极端嵌套可能出现一次中间态抖动。
- `下载 / 运行` 按钮不在本仓库代码块实现中，未实现、未测试。
- 截图里代码块动作区在窄屏下的换行位置由现有 CSS 决定，本轮未改动该布局。
