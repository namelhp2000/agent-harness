# 对话 Markdown「标记」专项：流式半成品与特殊内容

用户反馈：智能体对话里的标记（markup）显示有问题——截图圈出了代码块顶部的语言标签/动作区，
以及正文里半截标记的表现。结合两张截图与代码定位，问题分两类：

1. **流式半成品标记原样露出**：模型按 token 输出，`**重点`、`` `code ``、`[标题](`、表格半行
   在中间态会被 markdown-it 按字面渲染，屏幕上出现裸 `**`、裸反引号，未闭合围栏还可能把后面的
   正文吞进代码块。
2. **代码块语言标签显示的是 hljs 语言 id**：` ```html ` 被解析成 `xml`，标签显示 “xml”，
   与作者写的 `html`、与截图里的 `html` 都不一致。

> 截图里代码块右侧标出的「下载」位，本轮已补上（规则见第 3 节）；「运行」仍不在本仓库，
> 本仓库代码块动作为「下载 / 复制」，运行需要沙箱执行环境，未实现。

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

## 3. 代码块下载：何时出现、下载成什么文件

### 3.1 开源对照（依据）

参考的 harness 都把代码块动作按「这块内容是不是一个可交付产物」分级，而不是每块堆按钮：

| 项目 | 代码块动作 | 判定 |
| --- | --- | --- |
| hermes-agent（`streamingMarkdown` / artifact 面板） | 复制常驻；下载/预览只在识别为产物（HTML/SVG/代码文件）时出现 | 有语言/文件名、内容完整 |
| deepseek-harness（`AssistantMarkdown` 代码块头） | 复制常驻；下载按语言给扩展名，未知语言只给复制 | 语言 → 扩展名映射 |
| 常见的 VS Code / GitHub 代码块 | 复制常驻；下载不提供或仅对原始文件提供 | 有真实文件来源 |

据此本仓库规则（实现在 `frontend/src/markdown.ts` 的 `fence` 规则）：

1. 「复制」永远在（与原行为一致）；
2. 「下载」只在**能作为文件带走**时出现：
   - 内容非空（纯空白不给）；
   - 语言能映射到扩展名（`html/css/js/ts/json/py/md/txt/sh/sql/yaml…`），或 info 里显式写了文件名；
3. `diff` / `patch` 与**未知语言**（纯日志、命令输出、`weirdlang`）只给复制，不硬塞下载；
4. **流式未完成不给**：末尾围栏还没闭合的那个块不渲染下载按钮，避免下到半截文件；
   同一条消息里已经闭合的块照常可下载；消息结束后（`streaming=false`）最后一块按静态重渲染，
   即使模型漏写闭合围栏也视为完成，可下载。

### 3.2 文件名规则

优先级：info 里的文件名 → 语言默认扩展名 → 不下载。

| 写法 | 结果 |
| --- | --- |
| ` ```html title=tetris.html ` | `tetris.html` |
| ` ```html filename=index.html ` / `name=` / `file=` | 同上（支持引号） |
| ` ```html:index.html ` | `index.html` |
| ` ```html tetris.html ` | `tetris.html` |
| ` ```html `（无文件名） | `snippet.html` |
| ` ```python ` | `snippet.py` |
| ` ```weirdlang ` | 不下载 |
| ` ```txt title=../../etc/passwd ` | `etc-passwd.txt`（`/` `\` `<>:"\|?*` 与控制字符→`-`，去首尾点/短横） |
| 超长文件名 | 截断到 80 字符，保留扩展名 |
| `标题-🚀.html` | 原样保留（中文/emoji 是合法文件名） |

下载走前端 `Blob` + `URL.createObjectURL`，内容取自与「复制」同一份 `data-copy`（逐字节一致，
UTF-8 无 BOM），1s 后 `revokeObjectURL`；不读服务器路径、不经过后端接口。按钮是真正的
`<button type="button">`，`aria-label="下载 <文件名>"`，可 Tab 聚焦，`focus-visible` 有描边，
点击后按钮短暂显示「已下载」。

### 3.3 布局

`.code-head` 为「语言标签 + 动作区」两栏：语言标签 `min-width:0` 省略号，动作区
`flex-shrink:0` 不换行。同时修掉一个既有窄屏问题：`.msg-body` 缺 `min-width:0`、
`.bubble` 是 `inline-block`，表格的 420px `min-width` 会把气泡撑出视口（320/390 下复制/下载
被裁到屏幕外）。补 `.msg-body{min-width:0}` + `.bubble{max-width:100%}` 后，气泡封顶，
宽表格在 `.table-wrap` 内横向滚动，头部按钮完整可见。

## 4. 三轮测试

### 4.1 标记与流式专项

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

### 4.2 下载专项（新增）

脚本：`python3 scripts/code_download_rounds.py`（后端 5170 + 模型桩 5190，临时 SQLite，
Playwright 真实 download 事件落盘比对），**123/123**：

| 轮次 | 覆盖 | 结果 |
| --- | --- | --- |
| R1 显示条件 | 有/无文件名、`title=`/`lang:file`/空格写法、未知语言、无语言、空内容、diff/patch、路径穿越、非法字符、超长名、CJK+emoji、流式中未闭合/已闭合、完成后漏闭合、aria-label、按钮类型 | 57/57 |
| R2 下载正确性 | 建议文件名、Blob MIME/size、UTF-8 中文与 emoji 逐字节一致、无 BOM、90KB 大内容逐字节一致、`revokeObjectURL`、轻提示 | 41/41 |
| R3 回归 | 复制内容一致、高亮、表格、页签 keep-alive、刷新后从会话列表回放仍可下载、亮/暗、320/390 无溢出且按钮在视口内、控制台 0 错误 | 21/21 |

关键断言（R2）：

- 下载内容 `===` 代码块原文的 UTF-8 字节（含中文/emoji，无 BOM），90KB 大块同样逐字节一致；
- `Blob.type` 按扩展名（`text/html;charset=utf-8`、`application/json;charset=utf-8`…）；
- `URL.createObjectURL` 产生的 URL 在 1s 后出现在 `revokeObjectURL` 调用里；
- 路径穿越文件名落地为 `etc-passwd.txt`，不会越出下载目录。

构建与回归：`vue-tsc -b && vite build`；`dotnet build -warnaserror`（前端构建后需重新
`dotnet build`，运行目录 `bin/Debug/net11.0/wwwroot` 是构建时拷贝的）；`dotnet test`；
`scripts/chat_stream_rounds.py` 37/37（对话长稳/中断/大输出未回归）。

## 5. 截图

- 标记与流式最终态：`docs/screenshots/markdown-stream-final.png`
- 标记 390 窄屏：`docs/screenshots/markdown-390.png`
- 下载完成后（下载/复制并排）：`docs/screenshots/download-final.png`
- 流式中最后一块只有复制：`docs/screenshots/download-streaming.png`
- 暗色：`docs/screenshots/download-dark.png`；390/320：`download-390.png`、`download-320.png`

## 6. 限制与未验证项

- 裸 HTML 不渲染（`html:false`）：`<mark>`、`<details>` 等只显示为文本，这是安全上的明确降级；
  若产品需要受控 HTML，需要单独做白名单 sanitize，不能直接放开。
- LaTeX 不求值：`$x^2$` 原样显示，未引入公式渲染依赖。
- 单行内嵌套未闭合（如 `**a `code b`）只按最外层计数补齐，极端嵌套可能出现一次中间态抖动。
- 「运行」未实现：需要服务端沙箱执行与产物回收，不在本轮范围；代码块只有「下载 / 复制」。
- 单条消息超过 12 万字渲染上限时，下载取的是已渲染前缀（与「复制」同一份内容），不是全文；
  超大产物需要走服务端导出。
- 未知语言即使内容是有效脚本也只给复制（不猜扩展名）；需要下载时请在 info 里写文件名。
- `diff`/`patch` 不给下载是产品取舍；若后续需要补丁文件，可单独放开 `patch` 扩展名。
- 文件名不做 Windows 保留名（CON/NUL 等）规避，仅做字符清洗与长度限制。
