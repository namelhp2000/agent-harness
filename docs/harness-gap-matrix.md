# Harness 能力差距矩阵（2026-12-17）

本文是本轮「全量审计 → 分批实现」的基线文档。审计对象是本仓库的智能体 harness
（`AgentHarness.Core` / `Hosting` / `Web`），对照两组参考实现：

- **框架层**：`microsoft/agent-framework` 的 Harness（上下文提供器、中间件管道、工具审批、
  压缩策略、循环/评估器、后台子智能体、技能、MCP、遥测、托管）。
- **AI 编程工具层**：Claude Code、Cline、OpenHands、Codex CLI、Aider / OpenCode。

只收录**能落到本系统架构**的能力；平台绑定类能力（云端托管、IDE 插件市场）不纳入。
优先级定义：

| 优先级 | 含义 | 判定标准 |
| --- | --- | --- |
| P0 | 正确性 / 安全 / 阻断 | 会产生不可恢复的坏状态、越权、或让会话/工具链直接失效 |
| P1 | 可用性与精度 | 影响日常使用效果与可观测性，但不会破坏数据与安全边界 |
| P2 | 增强 | 生态扩展、体验优化，缺失时可降级使用 |

结论统一按三档标注，避免把「配置正确」当成「已调用验证」：

| 档位 | 含义 |
| --- | --- |
| 配置态 | 配置/数据库中存在该绑定或开关 |
| 运行时态 | 装配后可观测（`/api/meta`、`/api/config`、自测断言） |
| 真实调用 | 对话/脚本中实际执行并回填结果 |

---

## 1. 本系统已有能力（审计基线：本轮实现前）

> 下表是审计起点；本轮新增/修复的 P0/P1 项见 §4 与 §5。

| 域 | 已有实现 | 结论档位 |
| --- | --- | --- |
| 上下文提供器 | `TodoProvider`、`FileMemoryProvider`、`AgentModeProvider`、`AgentSkillsProvider`、`BackgroundAgentsProvider` | 运行时态 + 真实调用 |
| 中间件 | `RetryingChatClient`、`LoggingChatClient`、`TelemetryChatClient`（重试→日志→遥测） | 运行时态 |
| 工具审批 | `ApprovalBroker` + 规则（tool/category/allow/deny）+ 模式（readonly/all/deny）+ `always/session` 记忆 | 真实调用 |
| 压缩 | `sliding` / `summarize` / `toolResults` / `pipeline` + `ContextWindowCompactionStrategy` | 运行时态 + 自测 |
| 循环/评估 | `LoopAgent`（最大尝试次数 + `successContains` + 重试提示） | 自测 |
| 后台子智能体 | `BackgroundAgentManager`（并发/超时/深度/审批、查询与取消） | 真实调用 |
| 技能 | 目录/MCP/类/内联四种来源，四态绑定（inherit/all/selected/off），4 个系统工具自动注入 | 真实调用 |
| MCP | stdio 与 Streamable HTTP、工具白/黑名单、资源与提示词、按档案隔离 | 真实调用 |
| 遥测 | `EventJournal`、OTLP 导出、`HarnessDiagnostics` Activity、SSE 事件流 | 运行时态 |
| 托管 | CLI + Web（会话持久化、SSE、审批、RBAC、配置热重载） | 真实调用 |
| 计划模式 | `plan` 下运行时拒绝所有 `RequiresApproval` 工具 | 真实调用 |
| 会话检查点 | 每个工具结果 / 助手消息后保存步骤快照；支持历史回退与文件级回退（见 §4） | 运行时态 |

---

## 2. 对照 microsoft/agent-framework Harness

| # | 能力 | 本系统现状 | 开源做法 | 差距 | 优先级 | 依赖 | 风险 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| A1 | 上下文提供器 | 5 个内置提供器，按档案模块开关装配 | `AIContextProvider` + `Invoking/Invoked` 生命周期，按会话状态注入 | **缺项目规则类提供器**：项目根 `AGENTS.md`/`CLAUDE.md` 不会被发现与注入 | P1 | 无 | 规则文件属不可信内容，需限长并保留来源标注 |
| A2 | 中间件管道 | 重试/日志/遥测三层，顺序固定 | builder 链式组装，可插拔 | 缺工具执行前后钩子（hooks）；已补，见 §4（默认关闭 + 超时 + 审计） | P2 | ToolInvoker | 钩子可执行任意命令，必须走审批与超时 |
| A3 | 工具审批 | 规则 + 模式 + 会话记忆 + 计划模式 | `ApprovalRequiredAIFunction` + 策略 | 基本对齐；缺**按档案的审批档位**（当前模式是进程级全局） | P1 | ApprovalBroker | 全局模式被单个用户切换会影响其他会话 |
| A4 | 压缩策略 | 4 种策略 + 窗口钳制；审计时仅在整轮结束时压缩（已修，见 §4） | 每次模型调用前按预算压缩 | **运行中不压缩**：单轮内大量工具输出可击穿上下文窗口，API 直接 400 | P0 | 无 | 压缩会改写历史，需保证工具调用/结果配对不被拆散 |
| A5 | 循环/评估器 | 一次运行内循环 + `LoopAgent` 文本条件重试 | 显式 evaluator 接口 | 评估条件只有「包含文本」，无结构化评分；够用 | P2 | 无 | — |
| A6 | 后台子智能体 | 并发/超时/深度/结果读取 | 派生、状态、结果、取消 | 已对齐 | — | — | — |
| A7 | 技能 | 来源→技能→绑定→运行时工具四层，渐进披露 | `AgentSkillsProvider` 注入 4 个工具 | 已对齐；技能工具为系统工具、技能为空不注入 | — | — | — |
| A8 | MCP | stdio/HTTP、白黑名单、资源/提示词、`mcpSources` | MCP 客户端 + 工具适配 | 已对齐；`/api/mcp` 调试接口不套档案过滤（已文档化） | — | — | — |
| A9 | 遥测 | Activity + OTLP + 事件日志 | OpenTelemetry 约定 | 有基线；缺 token/上下文占用在会话层的可视化 | P1 | 无 | — |
| A10 | 托管 | Web/CLI 双宿主共用装配 | `HarnessAgent` 托管包装 | 已对齐 | — | — | — |

---

## 3. 对照 AI 编程工具

| # | 能力 | 本系统现状 | 参考实现 | 差距 | 优先级 | 依赖 | 风险 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| B1 | 项目规则文件 | **无**：指令只来自配置/档案 | Claude Code `CLAUDE.md`（向上查找 + 子目录按需加载）、Codex `AGENTS.md`、Cline 规则目录 | 缺发现、分层、去重、来源展示与限长 | P1 | 工作区路径 | 需明确优先级：全局 < 工作区 < 子目录 |
| B2 | 编辑/补丁工具 | 只有 `write_file` 整文件覆盖 | Claude Code `Edit`（精确替换）、`apply_patch`（unified diff）、Aider 编辑格式 | 缺**精确替换**与 diff 预览，模型改一行要重写整文件，易丢内容 | P1 | 文件工具 | 多处匹配必须拒绝而不是猜；需保留编码 |
| B3 | 权限档位 | `plan`（禁止副作用）+ 审批模式（readonly/all/deny） | Claude Code 只读/计划/自动；Codex 审批档位 | 缺**只读档位**（只读语义应禁止一切副作用，而不是逐个弹窗） | P1 | `AgentModeProvider` | 语义与 plan 重叠，需要清晰文案 |
| B4 | 检查点与回退 | 审计时只做覆盖式持久化（已补，见 §4） | Claude Code checkpoint / Cline checkpoint、OpenHands 事件流回放 | 缺**历史版本与回退**，无法撤销一轮错误改动 | P1 | SessionManager | 快照需限数量，避免磁盘膨胀 |
| B5 | 上下文压缩与用量可视化 | SSE 只报每轮 token；无上下文占用 | Claude Code `/context`、Cline token 指示器 | 缺上下文预算/占用展示，用户不知道何时会被压缩 | P1 | 压缩事件 | — |
| B6 | hooks / 斜杠命令 | 无 | Claude Code hooks + slash commands、Cline 工作流 | 已补：自定义命令（模板展开）+ hooks（固定扩展点），见 §4 | P2 | commands / hooks | 命令模板注入需限长；hooks 必须显式开启 |
| B7 | 仓库地图 | 已补：轻量结构摘要 + TTL 缓存（见 §4） | Aider repo map、OpenCode | 无语法级符号图，仅目录/语言/关键文件摘要 | P2 | RepoMapProvider | 大仓库需靠 maxEntries/maxChars 限制 |
| B8 | OS 级沙箱 | 工作区路径约束 + 命令黑名单 + 审批 | Codex/OpenHands 容器沙箱 | 无进程级隔离 | P2（阻塞） | 宿主机容器能力 | 当前环境无可用容器运行时，属于外部条件阻塞 |
| B9 | 待办/子智能体 | 已具备 | Claude Code TodoWrite / Task | 已对齐 | — | — | — |
| B10 | 会话内消息注入 | 已具备（SSE `message_injected`） | Claude Code 运行中插话 | 已对齐 | — | — | — |

---

## 4. 本轮分批计划

### P0（正确性/安全/阻断）—— 已全部落地

| 编号 | 问题 | 影响 | 处理 | 状态 |
| --- | --- | --- | --- | --- |
| P0-1 | 工具调用超过 `maxToolCalls` 时，本批调用被整体丢弃，但携带 `FunctionCalls` 的助手消息已写入历史 | 下次请求 OpenAI 兼容接口会因「assistant tool_calls 后缺少 tool 消息」被 400 拒绝，会话**永久不可用** | 超限时为每个调用补一条错误结果；装配前用 `SessionHistoryRepair` 修复历史中的悬空调用 | 已实现（自测 2 条 + 在线回归） |
| P0-2 | 上下文压缩只在整轮结束触发 | 单轮内多次大结果可超过模型窗口，API 直接报错，本轮内容全部丢失 | 每次模型调用前按预算检查，超限即压缩并重建本轮消息；仍超限时只截断本次请求副本 | 已实现（自测 1 条 + `run_complete` 占用可观测） |

### P1（可用性与精度）—— 已全部落地

| 编号 | 能力 | 落地方式 | 状态 |
| --- | --- | --- | --- |
| P1-1 | 项目规则文件分层注入 | 新增 `ProjectRulesProvider`：向上查找 + 工作区根 + 子目录，按「上层 < 工作区 < 子目录」拼接，标注来源与截断；`/api/meta.projectRules` 可观测 | 已实现（自测 + 在线热刷新） |
| P1-2 | `edit_file` 精确替换 + diff | 唯一匹配替换 / `replaceAll` / `dryRun`，返回 unified diff；工具卡片高亮 diff；工具清单 24 → 25 | 已实现（自测 + 在线调用 + 浏览器 diff 卡片） |
| P1-3 | 检查点与回退 | `SessionManager` 保存步骤快照（内存 + `.harness/checkpoints`），新增 `GET /api/sessions/{id}/checkpoints`、`POST /api/sessions/{id}/rollback`，前端“回退”入口 | 已实现（在线 API + 浏览器） |
| P1-4 | 上下文用量可视化 | `run_complete` 增加 `contextTokens`/`contextBudget`，运行统计卡片显示占用比例 | 已实现（浏览器显示 113/48000） |
| P1-5 | 只读档位 | `AgentModeProvider` 增加 `readonly`：与 plan 一样拒绝副作用工具，保留“直接回答”语义 | 已实现（在线临时档案） |

### P2（增强）—— 已落地三项 + 一项阻塞

| 编号 | 能力 | 落地方式 | 状态 |
| --- | --- | --- | --- |
| P2-1 | 自定义斜杠命令 | `commands` 配置 + `GET /api/commands` + `/api/chat` 服务端展开 + 前端 `/` 选择；只展开提示词，不执行外部命令 | 已实现 |
| P2-2 | hooks | run_start / run_end / pre_tool / post_tool；默认关闭；超时、输出上限、ignore/abort 策略、审计日志 | 已实现 |
| P2-3 | 仓库地图 | `RepoMapProvider` 惰性扫描 + TTL 缓存 + 深度/条目/字符限制；`/api/meta.repoMap` 可观测 | 已实现 |
| P2-4 | 文件级回退 | 检查点记录写前/写后文件快照；回退同时恢复会话与文件；默认不覆盖外部修改；单文件大小与保留数量受限 | 已实现 |
| P2-5 | OS 沙箱 | **阻塞**：当前运行环境无容器/命名空间运行时；现有边界为工作区路径约束 + 命令黑名单 + 审批 | 阻塞（接口与接入点见 architecture §26.5） |

> 取舍：P2 全部保留在「显式配置」之后（hooks 默认关闭、命令只展开提示词、文件快照可整体关闭），
> 不引入模型可自行生成的执行入口。

---

## 5. 技能 / 工具 / MCP 链路审计结论

审计沿用 `docs/binding-matrix.md` 的 L1–L11 分层，并补查本轮关注点：

| 关注点 | 结论 | 证据 |
| --- | --- | --- |
| 技能可见性 | `inherit/all/selected/off` 四态生效；`selected` 只认名称；`off` 不加载来源 | 自测 + `/api/meta` + 对话 `toolNames` |
| 系统技能工具注入 | 4 个工具由 `AgentSkillsProvider` 注入并标 `IsSystem`，不进入用户工具清单，不受工具白/黑名单影响 | `/api/meta` `isSystem=true`，`ah_tools` 无技能行 |
| 三类共存 | 窄白名单 + 技能 + MCP 可共存；系统工具绕过白名单，MCP 工具按白名单 | 交叉档案用例 |
| 错误恢复 | 未知工具、审批拒绝、超时、异常均回填 `isError` 工具结果，模型可继续；**但超限批次不回填（P0-1）** | 用例复现 |
| 结果回填 | 按模型调用顺序回填，`CallId` 一一对应；截断保留提示 | SSE `tool_end` + 历史 |
| 上下文占用 | 每次运行结束压缩；**运行中不压缩（P0-2）**，且前端不可见 | 代码路径 |
| 绑定变更即时生效 | 管理端保存后重建档案运行时并清空 `/api/meta` 缓存；存在运行中会话时拒绝重载 | 临时档案热更新用例 |

### 本轮修复的真实缺陷

1. **P0-1 悬空工具调用**：`ChatClientAgent.HandleToolCallsAsync` 在 `ToolCallCount + calls.Count > MaxToolCalls`
   时直接 `return false`，助手消息（含 `FunctionCalls`）已进入历史，但没有对应的 tool 消息。
   复现：档案 `maxToolCalls=1`，模型一次返回 2 个调用 → 本轮结束 → 下一轮请求历史时被模型服务拒绝。
   **已修复**：超限批次逐个回填错误结果；`SessionHistoryRepair` 在装配前兜底修复（自测 `历史修复…`）。
2. **P0-2 运行中不压缩**：`CompleteRunAsync` 才压缩；一轮内连续读大文件可超过上下文窗口。
   **已修复**：`EnsureContextBudgetAsync` 每次模型调用前按预算压缩，必要时截断本次请求副本（自测 `运行中压缩…`）。

> 其余历史缺陷（对话工具清单不可观测、无效档案静默回退）已在上一轮修复，见 `docs/binding-matrix.md`。

---

## 6. 验证约定与结果

每个 P0/P1 项必须有可复现证据，按三档记录：

1. **离线自测**：`dotnet run --project src/AgentHarness.Cli -- --self-test` —— **83/83 通过**（P0/P1 4 条 + P2 4 条）。
2. **在线 API/SSE**：`matrix.py static|live|isolate|cross|mcp` —— **30/30 通过**；
   `gap_matrix.py` —— **16/16**；`p2_matrix.py` —— **12/12**（命令、hooks 默认关闭、仓库地图、文件回退与外部修改跳过）。
3. **浏览器/窄屏**：`browser_gap.py` 与 `browser_p2.py` —— **全部 PASS**（命令菜单与回填、hooks 状态提示、
   diff 卡片、上下文占用、文件回退提示、720px 无溢出、控制台无错误）。
4. **hooks 真实触发**：以临时配置开启 hooks 后，`run_start / pre_tool / post_tool / run_end` 均写入审计日志，
   `pre_tool` 失败策略 `ignore` 不影响工具执行；`abort` 在离线自测中验证会中止工具。

详细用例、失败复盘与限制见 [test-report.md](test-report.md) §50。

外部受限项（真实模型密钥、真实第三方 MCP、OS 沙箱）单独标注，不用配置态冒充已验证。

---

## 7. 阻塞项

| 项 | 原因 | 影响 | 建议 |
| --- | --- | --- | --- |
| 真实模型调用验证 | 环境无真实模型密钥 | 只能验证 Mock 与脚本化模型路径；真实模型的「看到工具但不调用」无法覆盖 | 在具备密钥的环境执行同一矩阵脚本 |
| 第三方 MCP 服务 | 只有仓库内 `demo` 与本地 HTTP 桩 | 真实 MCP 生态的兼容性未验证 | 接入 1–2 个公开 MCP 服务器做兼容回归 |
| OS 级沙箱 | 无容器运行时 | `run_command` 仅有路径约束 + 黑名单 + 审批 | 在容器环境启用后把 `run_command` 默认关闭策略改为沙箱内放开 |
