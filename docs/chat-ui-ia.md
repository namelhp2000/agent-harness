# 智能体对话页信息架构与内容展示分析

> 适用范围：Agent Harness Web 对话页（`frontend/src/App.vue`、`ToolCard.vue`、`/api/chat` SSE、`/api/sessions/{id}`）。
> 参考对象：LibreChat、Open WebUI、LobeChat、assistant-ui、Vercel AI SDK UI、OpenHands、Cline、DeepSeek 推理展示。
> 结论先行：现有链路的数据（流式正文、思考、工具调用、审批、图片、单轮统计）已足够支撑 P0；历史恢复缺少**工具耗时/类别**与**单轮运行统计**的持久化，本次补齐。引用/产物、重试、多轮运行对比属于 P1/P2，不堆叠无数据面板。

## 1. 对话页板块清单

| 板块 | 现有数据 | 开源参考做法 | 取舍（本项目） |
| --- | --- | --- | --- |
| 会话侧栏 | `/api/sessions`（id/title/messageCount/tokenEstimate/updatedAt） | ChatGPT/LibreChat 按今天/昨天/近 7 天/更早分组 + 搜索 + 行内重命名；Open WebUI 侧栏可折叠 | **P0**：分组 + 搜索 + 重命名（已有接口）+ 移动端抽屉；不引入置顶/归档（无字段） |
| 消息流 | 时间线（user/assistant/note/tool），文本增量 | assistant-ui 以 `Thread/Message/Part` 抽象；Vercel AI SDK UI 的 `useChat` 按 part 渲染 | **P0**：保持单一时间线数组，按 part 类型渲染 Markdown/图片/工具/统计；不引入虚拟滚动（消息量可控） |
| 运行状态 | `run_start`、`model_request`、`done/cancelled/error` | Cline/OpenHands 顶部状态条显示“思考中/调用工具/等待审批” | **P0**：头部状态胶囊 + 运行中迭代/工具计数；不做全局任务中心 |
| 工具/技能/MCP 调用记录 | `tool_start/tool_end`（name/category/args/result/durationMs/isError），历史缺 category/duration | Cline 用可折叠终端卡片；OpenHands 用事件流卡片；LibreChat 工具调用并入消息 part | **P0**：连续工具卡片按时间线分组，展示名称/类别/参数摘要/结果/耗时/状态，失败/取消/审批拒绝分色；技能/MCP 作为工具 category 呈现，不单列面板 |
| 思考过程 | `reasoning_delta` + 消息 `ReasoningContent`，已持久化 | DeepSeek 折叠"思考过程"；LobeChat 折叠 reasoning part；assistant-ui `Reasoning` 组件 | **P0**：已实现，本次统一折叠策略（历史默认收起、流式展开），长思考限高滚动 |
| 附件 | 图片 `images[]`（data URL/直链），消息持久化 | ChatGPT/LibreChat 缩略图 + 点击放大 + 待发送删除 | **P0**：已有；补历史恢复的附件名称/大小提示与移动端尺寸 |
| 运行统计 | `run_complete`（iterations/toolCalls/durationMs/usage）仅内存 | OpenHands 每轮展示 token/耗时；Vercel AI SDK 的 `usage` 附在 message 上 | **P0**：流式实时 + 历史恢复（新增 `web_runs` 持久化），可展开详情；token 展示受 `web.chat.showTokenUsage` 控制 |
| 错误与重试 | `error` 事件（message/hint）、`cancelled`、审批拒绝 | ChatGPT 错误气泡 + 重试按钮；assistant-ui 的 error part | **P0**：错误/取消/拒绝的视觉区分 + 保留已收到内容；**P1**：一键重试（需后端幂等/重放语义） |
| 引用/产物 | 无结构化字段（工具结果里可能有路径） | OpenHands 的 file/diff 卡片；Cline 的 diff 审批；LibreChat 的 citation part | **P2**：需新增 artifact/citation 类型与接口，当前只做只读展示，不伪造面板 |

## 2. 各板块的开源做法与取舍

### 2.1 会话侧栏

- **ChatGPT / LibreChat**：时间分组（Today / Yesterday / Previous 7 Days / Older），搜索框过滤标题，行内菜单重命名、删除、归档。
- **Open WebUI**：侧栏可折叠为窄条，移动端变为抽屉。
- **取舍**：后端只提供 `updatedAt`，分组在前端完成；不新增归档/置顶字段。重命名已有 `PATCH /api/sessions/{id}`，直接复用。移动端复用同一份列表，用 `el-drawer` 承载，避免双份状态。

### 2.2 消息流与 Markdown

- **assistant-ui**：把消息拆成 `TextPart / ReasoningPart / ToolCallPart / ImagePart`，每个 part 独立渲染与折叠，天然适配流式。
- **Vercel AI SDK UI**：`message.parts` 驱动渲染，`useChat` 负责增量合并。
- **LobeChat**：Markdown 渲染 + 代码块高亮 + 复制按钮 + 表格横向滚动，长消息折叠。
- **取舍**：现有时间线已是 part 的扁平化形式，不重构成嵌套结构；消息正文统一走 `MarkdownView`（markdown-it + highlight.js core，仅注册常用语言），代码块带语言标签与复制；表格包一层横向滚动容器；超长正文默认折叠（阈值 1600 字符，用户消息不折叠）。

### 2.3 工具调用时间线

- **Cline**：每次工具调用是一张可展开卡片，头部显示工具名、状态、耗时，展开是参数与结果；连续调用折叠成组。
- **OpenHands**：事件流按时间排列，失败事件红色、取消灰色。
- **取舍**：连续 `tool` 项合并为一组（组头显示数量/总耗时），组内每张卡片保留独立状态。状态枚举：`running / done / error / cancelled / denied`。审批拒绝由后端 `tool_end` 的 `denied=true` 标记；运行被停止时前端把仍在 `running` 的卡片标为 `cancelled`。参数在收起态显示摘要（前 80 字符），展开后格式化 JSON。

### 2.4 思考过程

- **DeepSeek**：正文上方“思考过程”折叠块，默认收起，流式时展开，显示字数。
- **assistant-ui / LobeChat**：reasoning 独立 part，可折叠，长内容限高。
- **取舍**：复用已有 `reasoning` 字段；历史恢复默认收起，实时流式默认展开；`agent.showReasoning=false` 时后端不下发、前端不渲染。

### 2.5 运行统计

- **OpenHands**：每轮结束展示迭代数、工具数、耗时、token。
- **Vercel AI SDK**：`usage` 挂在 assistant message 上，刷新后仍可见。
- **取舍**：流式期间由 `run_complete` 填充；结束后写入会话 `StateBag.web_runs`（锚点为当时的 `ChatHistory.Count`），历史恢复时按锚点插回时间线。展示受 `web.chat.showRunStats` 控制，无 usage 时不显示 token 行，不渲染空面板。

### 2.6 错误与重试

- **ChatGPT**：错误气泡 + “重试”按钮。
- **assistant-ui**：`error` part 与消息并列。
- **取舍**：P0 只做错误/取消/拒绝的视觉区分并保留已收内容（`error` 事件已带 `hint`）。一键重试需要确定“重放最后一条用户消息”的幂等语义，列为 **P1**。

### 2.7 引用与产物

- **OpenHands / Cline**：文件变更以 diff 卡片展示，可点击查看。
- **LibreChat**：citation part 展示来源链接。
- **取舍**：当前消息模型没有 artifact/citation 类型，工具结果只是文本。P0 不做假面板；P2 再新增 `artifact` part 与 `/api/artifacts` 读取接口。

## 3. 分级优化建议

### P0（本次落地）

1. Markdown、代码高亮 + 复制、表格、长文本折叠。
2. 工具卡片时间线分组，名称/类别/参数摘要/结果/耗时/状态，失败/取消/审批拒绝分色。
3. 单轮运行统计（迭代/工具/耗时/token/错误）可展开，流式与历史恢复一致。
4. 会话列表分组（今天/昨天/近 7 天/更早）、搜索、重命名；空状态与示例引导。
5. 滚动：自动跟随，但用户上滚后不打断；“回到底部”悬浮按钮 + 新消息提示。
6. 移动端：会话侧栏抽屉、气泡满宽、工具卡片去缩进、编辑器紧凑。
7. 历史恢复：思考、工具卡片（含耗时/类别/状态）、图片、附件、运行统计。
8. 配置开关：`web.chat.showTokenUsage`（默认 true）、`web.chat.showRunStats`（默认 true）、`web.chat.collapseToolDetails`（默认 true）。
9. 无数据不渲染：无 usage 不显示 token、无工具不显示分组、无运行记录不显示统计。

### P1（后续）

1. 一键重试 / 重新生成（需定义幂等与历史裁剪策略）。
2. 工具结果中的文件路径识别为“产物”并支持下载/预览。
3. 会话归档、置顶、跨会话搜索（需后端字段与接口）。
4. 运行记录列表（不只最近一轮），支持按轮次回放。
5. 工具调用失败后的“重试该工具”（需要后端支持单步重放）。

### P2（可选）

1. 引用/citation part 与来源面板。
2. 消息虚拟滚动（消息量 > 1000 时）。
3. diff 卡片与审批内联 diff。
4. 多智能体/后台任务在同一时间线内的层级展示。

## 4. 后端数据现状与缺口

| 数据 | 现状 | 缺口 / 本次处理 |
| --- | --- | --- |
| 正文/思考/图片 | `ChatMessage.Contents` 持久化 | 无缺口 |
| 工具名/参数/结果/是否错误 | `FunctionCallContent` / `FunctionResultContent` 持久化 | 缺耗时与类别 → 新增 `web_tool_meta`（callId → category/durationMs/status） |
| 工具状态（拒绝/取消） | 仅 SSE 实时 | 拒绝写入 `web_tool_meta.status=denied`；取消在运行结束时把未完成工具标为 cancelled |
| 单轮统计 | 仅 `run_complete` SSE | 新增 `web_runs`（锚点 + 迭代/工具/耗时/token/状态/错误），随会话持久化 |
| 会话分组/搜索 | `updatedAt` 已有 | 前端计算，无接口缺口 |
| 附件元数据 | `ImageContent` 已有 name/mediaType/sizeBytes | 无缺口 |
| 引用/产物 | 无 | P2，需要新消息 part 与读取接口 |
| 重试 | 无 | P1，需要后端幂等/重放约定 |

## 5. 接口与字段变更

- `SessionDetailDto` 不变；`TimelineItemDto` 新增可选 `Run`（`RunStatsDto`）与 `Status`、`DurationMs`、`Category`、`Denied`。
- 新增时间线类型 `run`：位于对应轮次末尾，前端渲染为可展开的运行统计卡片。
- `MetaDto` 新增 `ChatUi`（`showTokenUsage/showRunStats/collapseToolDetails`）。
- SSE：`tool_end` 新增 `denied` 与 `category`；其余事件保持兼容。
- 配置：`web.chat.*` 三个布尔项，缺省值保守（展示统计、折叠工具详情）。

## 6. 与 hermes-agent / deepseek-harness 的对话 UI 对比（2026-12-19）

参考实现（本地只读副本 `/workspace/oss-hermes-agent`、`/workspace/oss-deepseek-harness`）：

- **hermes-agent**：Web 端 `/chat` 不自研消息流，而是把真实 TUI 用 xterm.js + PTY 嵌进浏览器（`web/src/pages/ChatPage.tsx:2-17`、`L520-547`）。因此“消息流/工具卡”主要落在 TUI：流式聚合 `ui-tui/src/components/streamingAssistant.tsx:14-63`、增量 Markdown `ui-tui/src/components/streamingMarkdown.tsx:87-158`、工具调用合并 `ui-tui/src/lib/liveProgress.ts:45-80`、思考/工具折叠 `ui-tui/src/components/thinking.tsx:410-479`、审批键盘与选项 `ui-tui/src/components/prompts.tsx:84-117`、`L119-211`。Web 侧只有会话切换器与结构化推理（`web/src/components/ChatSessionList.tsx:98-179`、`L251-295`；`web/src/components/StructuredReasoning.tsx:8-58`；`web/src/lib/reasoning-markup.ts:17-43`）。
- **deepseek-harness**：纯组件化消息流。入口 `packages/client/ui-chat/src/client/chat/ChatView.tsx:65-86`、消息行 `MessageItem.tsx:193-220`、assistant 内容 `AssistantMarkdown.tsx:57-158`、流式 block 映射 `conversation-nodes/assistant.ts:77-157`；增量 Markdown 只重解析尾部 `packages/client/ui-primitives/src/client/markdown/incremental.ts:1-39`、代码块复制 `CodeBlock.tsx:131-243`、表格横向滚动 `MarkdownText.module.css:206-236`；工具行 `packages/client/ui-tool/src/client/tool/components/ToolRow.tsx:337-458` + 状态模型 `tool-call-model.ts:167-193`；审批状态机 `packages/client/ui-approval/src/client/ApprovalCard.tsx:18-64`；滚动跟随 `use-chat-scroll.ts:66-108`；模型重试 UI `MessageItem.tsx:74-159`。

逐项对照与取舍：

| 维度 | 本系统（改动前） | 开源做法 | 本次处理 |
| --- | --- | --- | --- |
| 消息流/流式 | SSE 增量拼接后整段重渲染 Markdown | hermes 只重解析未稳定尾部；ds 以 block 增量 | 不改协议（低风险）；保留整段渲染，长正文折叠 + 代码复制 |
| 思考展示 | 虚线框 + “字数/展开”三段信息，视觉偏重 | 两家都是轻量行/折叠块（`thinking.tsx:410-479`、`AssistantMarkdown.tsx:57-158`） | 轻量胶囊：运行点 + “思考过程 · N 字” + 箭头；运行中脉冲点 |
| 工具卡 | 组头只有“次数/耗时/成功数”，收起后看不出调了什么 | ds 行级 `preparing/running/ok/error/stopped` 且带 summary | 组头补工具名摘要（≤2 个全列，多了“等 N 个”），<100ms 不显示耗时 |
| 审批 | 弹窗四按钮；取消后可能残留 | ds `answered/waiting/composing` + 失败恢复；hermes 数字键/Enter/Esc | 终态清空队列；非运行中丢弃晚到审批 |
| 反问 | 多题、逐题校验、提交中/失败可重试、回答原位回插 | 与 ds 思路一致 | 保持；补终态清理 |
| 会话列表 | 分组 + 搜索 + 重命名 + 空态，标题单行截断 | hermes 只做切换/新建 | 标题两行截断 + 原文 tooltip |
| 输入区 | 图片、插话、斜杠命令、停止 | ds steering/停止同构 | 不变 |
| 滚动跟随 | 贴底才自动跟随，向上翻阅显示“回到底部” | ds `use-chat-scroll` 同策略 | 保持；按钮移到右下，避免压住正文表格 |
| 错误/重试 | 只有错误提示 | ds 有 retry 倒计时/状态 | 错误 note 增加“重试本轮”（重发上一条输入） |
| 可访问性 | 原生按钮；消息区不可聚焦 | ds `aria-busy`、`role=status` | 消息区 `region + tabindex`，工具组/回到底部 aria-label，`prefers-reduced-motion` |

结论：本系统缺的不是消息流协议，而是**信息层级与终态一致性**——思考条过重、工具组收起后无上下文、取消后挂起卡片残留、错误后无重试入口。本轮只做这些低风险项，不重写 SSE 与存储。

## 7. 本轮改动（2026-12-19）

1. **思考过程**（`ChatMessage.vue` + `styles.css`）：折叠态由虚线框改为轻量胶囊；去掉重复的“展开”文案，改用箭头 + `aria-expanded`；运行中显示脉冲点，`prefers-reduced-motion` 下停用动画；展开后在左侧细线内展示正文，限高滚动。
2. **工具组**（`ToolTimeline.vue`）：组头新增工具名摘要；总耗时 <100ms 不展示；补 `aria-label` 描述次数、工具名与展开状态。
3. **消息操作**（`ChatMessage.vue`）：新增整条消息“复制”（hover/聚焦可见，触屏常显），代码块复制保持原实现。
4. **会话列表**（`styles.css` + `App.vue`）：标题改两行截断并保留 `title` 原文，长标题不再一句话被截没。
5. **表格与长内容**（`styles.css`）：表格最小宽度 420px，窄屏在 `.table-wrap` 内横向滚动而不是压扁/裁切。
6. **回到底部**：由居中改为右下角，减少对正文表格/代码的遮挡，并补 `aria-label`。
7. **终态一致性**（`App.vue`）：`finishRun`、`send`/`resumeAfterElicitation` 的 `finally` 统一清理审批/反问队列；`stop()` 立即结束运行态；`approval_required` / `elicitation_required` 在非运行中直接丢弃，避免取消或断流后晚到事件让弹窗/卡片重现。
8. **错误重试**（`App.vue`）：记录上一条用户输入，错误 note 内提供“重试本轮”。
9. **可访问性**（`App.vue` + `styles.css`）：消息区 `role="region"` + `tabindex="0"` 支持键盘滚动与可见焦点；工具组、回到底部补 `aria-label`。
10. **构建顺序**（见 `architecture.md` 34.3）：Web 的 `WebRootPath = AppContext.BaseDirectory/wwwroot`，`npm run build` 后必须再 `dotnet build`，否则运行的是 bin 下的旧静态资源。

## 8. 验证（详见 `test-report.md` 第 77 节）

- 新增 `scripts/e2e_chat_ui.py --round 1|2|3`：真实 Chromium 渲染，覆盖发送/流式/思考/工具/审批/反问/附件/切换/滚动/取消（15 项）；超长消息/代码块复制/表格滚动/快速切换/暗色/390 窄屏（12 项）；历史回放/断流重试/spill/RBAC/主题/分页/通知（10 项）。
- 结果：15/15、12/12、10/10；harness 级 `scripts/e2e_harness_v3.py` 三轮各 3/3；`dotnet build` 0 警告 0 错误。
- 截图：`docs/screenshots/chat-ui-*.png`（审批、反问、主流程、思考、暗色、窄屏、重试、spill、通知）。

## 9. 限制

1. 未接真实模型（无凭据），思考/代码块/表格用本地 OpenAI 兼容 stub 验证；Mock 与 stub 的 token 统计不代表真实模型。
2. 未实现消息流增量渲染（仍整段重渲染 Markdown），超长会话的渲染成本高于 deepseek-harness 的增量方案。
3. 重试是“重发上一条输入”，不是从任意消息分支重放；需要后端幂等/分支语义才能做消息级 retry。
4. 会话标题两行截断在极窄屏（<360px）仍可能显示 3 行以上，属可接受的降级。
