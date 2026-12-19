# AgentHarness 智能体全链路深度分析

- 仓库：`https://gitee.com/namelhp/agent-harness`（基线 `main@32a09da`）
- 技术栈：.NET 11 / ASP.NET Core Minimal API / Microsoft.Extensions.AI / SqlSugar(SQLite) / Vue 3 + TypeScript + Vite + Element Plus
- 分析日期：2026-12-19
- 运行模式：`HARNESS_MODEL_PROVIDER=mock`（离线 Mock 模型），审批 `readonly`，审批超时 8s，服务端口 5170
- 方法：静态走查（入口 → 中间件 → 领域服务 → 存储/子进程）＋ 真实启动前后端执行 46 项 E2E ＋ 针对高风险路径的定向探针
- 配套文档：[测试报告](agent-full-chain-test-report.md)、[优化日志](agent-optimization-log.md)、可复现脚本 `scripts/e2e_full_chain.py`

> 说明：本文行号基于基线 `32a09da` 及本次修复后的工作树。标注“修复后”的条目是本次闭环改动，详见优化日志。

---

## 1. 系统总览

### 1.1 进程与分层

```
浏览器 (Vue3 SPA)
  │  fetch + Bearer JWT + SSE(ReadableStream)
  ▼
ASP.NET Core (AgentHarness.Web/Program.cs)
  │  RbacMiddleware → 端点 → SessionManager / ApprovalBroker / ElicitationBroker
  ▼
AgentHarness.Core
  │  ChatClientAgent 主循环 / ToolInvoker 管道 / Skills / MCP / Compaction / BackgroundAgents
  ▼
Microsoft.Extensions.AI ChatClient（OpenAI 兼容 / Mock）
  │
  ├─ SQLite（SqlSugar）：用户、角色、会话、事件、审计、配置
  ├─ 文件系统：会话快照/检查点、技能目录、工作区
  └─ 子进程：stdio MCP、技能脚本、命令工具（默认关闭）
```

关键装配点：
- Web 端点与运行时状态：`src/AgentHarness.Web/Program.cs:529`（`/api/chat`）、`src/AgentHarness.Web/WebHostState.cs:297`（多档案运行时重建）。
- 智能体工厂：`src/AgentHarness.Core/Agent/HarnessAgentFactory.cs:267,335`（工具/技能/MCP/压缩/审批/事件 Sink 的组装）。
- 主循环：`src/AgentHarness.Core/Agent/ChatClientAgent.cs:217,301,672,851,990`。
- 工具管道：`src/AgentHarness.Core/Tools/ToolInvoker.cs:40,88,113`。

### 1.2 一次对话的端到端数据流

1. 前端 `send()`（`frontend/src/App.vue:830`）POST `/api/chat`，携带 `message/sessionId/agent/images`，`AbortController` 控制取消。
2. `RbacMiddleware` 校验 JWT、会话归属、权限码（`src/AgentHarness.Web/RbacMiddleware.cs:22`）。
3. `/api/chat` 做斜杠命令展开、图片校验、档案校验、会话 Gate 串行化（`Program.cs:529-643`）。
4. 组装 `SseEventSink`、`ChatRunRecorder`、`SessionEventSink`、`JournalSink`，启动 SSE 写出任务（`Program.cs:653-688`）。
5. `ChatClientAgent.RunStreamingAsync` 逐轮：准备上下文 → 预算检查/压缩 → 调模型 → 解析文本/思考/工具调用 → 执行工具 → 回填 → 继续或收尾（`ChatClientAgent.cs:301-426`）。
6. 工具调用依次经过 7 个中间件：校验 → 策略 → 审批 → 文件快照 → 沙箱 → 执行 → 结果投影（`ToolInvoker.cs:113-122`）。
7. 事件经 `SseEventSink.Map` 映射为 `run_start/model_request/delta/reasoning_delta/tool_start/approval_required/tool_end/compaction/run_complete/done`（`src/AgentHarness.Web/ApprovalBroker.cs:326-410`）。
8. 前端 `applyEvent` 增量渲染，`run_complete` 汇总运行统计（`frontend/src/App.vue:985-1100`）。
9. 每步检查点写会话快照与文件快照；运行结束保存历史、事件游标、运行统计（`SessionManager.cs:278`、`Program.cs:760-810`）。

### 1.3 模块依赖关系

| 模块 | 直接依赖 | 被依赖 |
|---|---|---|
| 对话主循环 | ChatClient、ToolInvoker、Compaction、Session、EventSink | Web `/api/chat`、后台子智能体 |
| SSE/事件 | AgentEvent、ChatRunRecorder、SessionEventSink | 前端、审计/日志 |
| 工具管道 | 审批、沙箱、文件快照、路径守卫 | 主循环、后台子智能体、技能脚本 |
| 技能 | 文件源、沙箱、检查点 | 工具管道、配置中心 |
| MCP | 传输层(stdio/HTTP)、工具加载器 | 工具管道、配置中心 |
| 会话 | SQLite 存储、事件投影、检查点 | 全模块 |
| 压缩 | Token 估算、ChatClient（摘要） | 主循环 |
| RBAC/审计 | 用户/角色、JWT、审计仓储 | 所有 HTTP 端点 |
| 前端 | REST + SSE | 浏览器 |

---

## 2. 模块逐项链路分析

## 2.1 智能体对话主循环与 SSE

**职责**：驱动“模型请求 → 工具调用 → 结果回填”的多轮循环，并把增量事件推给前端。

**输入**
- `ChatRequest`：`message`、`agent`、`sessionId`、`images`、`resumeElicitationId`（`Program.cs:529-552`）。
- 会话历史、系统指令、工具列表、运行限制（迭代/工具次数/超时）。

**输出**
- SSE 事件流；最终 `AgentResponse`；会话历史、运行统计、检查点。

**触发条件**：用户 POST `/api/chat`；或 `/api/chat` 携带 `resumeElicitationId` 续跑；后台子智能体走同一主循环。

**调用链与数据流**
1. 命令展开：`CommandCatalog.Expand`（`src/AgentHarness.Core/Commands/CommandCatalog.cs:64`）。
2. 会话 Gate：同一会话串行运行（`Program.cs:641`）。
3. `RunStreamingAsync`：
   - `PrepareAsync` 合并指令、注入 todo/记忆/技能上下文、修复历史配对（`ChatClientAgent.cs:428`；`SessionHistoryRepair.cs:17`）。
   - 每轮 `EnsureContextBudgetAsync`（`ChatClientAgent.cs:990`）。
   - 调 `IChatClient.GetResponseAsync`，流式产出文本/思考/工具调用。
   - 有工具调用则 `HandleToolCallsAsync`，否则 `CompleteRunAsync`（`ChatClientAgent.cs:672,851`）。
4. 事件通过 `CompositeEventSink` 扇出到 SSE/Recorder/事件表/日志。

**异常分支**
- 模型异常：`ChatClientAgent` 记录 `WarningEvent`/`ErrorEvent`，`run_complete` 标记 failed（`ChatClientAgent.cs:390-424`）。
- 取消：`OperationCanceledException` 向上抛，Web 层发 `cancelled`，`finally` 保存部分历史（`Program.cs:783-805`）。
- 工具异常：中间件转换为 `Failed/InvalidArguments/TimedOut`，不中断循环。
- SSE 客户端断开：修复后写出失败会调用 `CancelRun`，释放会话（`ApprovalBroker.cs:503-556`、`Program.cs:677-688`）。

**边界场景**
- 空消息/仅图片/非法档案/非法会话 ID：400（`Program.cs:601-616`）。
- 未知斜杠命令：按普通消息处理。
- 同一会话并发两条消息：第二条等待 Gate；首条取消后第二条继续。
- 慢客户端：SSE 通道有界（8192），`DropOldest` 可能丢增量（见风险 R5）。

**风险点**
- R5（中）：`SseEventSink` 使用有界 Channel + `DropOldest`，极慢客户端会丢 `delta`，但最终历史仍完整。
- R6（低）：断流检测依赖下一次写（心跳 5s），最坏约 5s 才释放会话；修复后已有显式取消接口。

**关键文件**：`Program.cs:529-820`、`ChatClientAgent.cs:217-426`、`ApprovalBroker.cs:282-556`、`frontend/src/App.vue:830-1100`。

---

## 2.2 思考过程（Reasoning）

**输入**：模型流式返回的 reasoning 内容（`TextReasoningContent`/`ReasoningDeltaEvent`）。
**输出**：`reasoning_delta` SSE；会话历史中的 reasoning 内容；前端可折叠“思考过程”卡片。

**链路**：`ChatClientAgent` 解析更新 → `ReasoningDeltaEvent` → `SseEventSink.Map`（`ApprovalBroker.cs:349-350`）→ 前端 `case 'reasoning_delta'`（`App.vue:1003`）。

**触发/边界**
- 档案 `showReasoning=false` 时后端不推送，但历史仍持久化（`ApprovalBroker.cs:349`）。
- Mock 模型仅在纯文本分支产生 reasoning；工具轮不一定有。

**异常**：reasoning 与正文共享模型流，模型异常时两者一起中断。

**风险**：R7（低）思考内容可能包含敏感信息；当前仅按档案开关控制，未做脱敏。

**关键文件**：`ChatClientAgent.cs:301-380`、`ApprovalBroker.cs:326-350`、`App.vue:985-1020`。

---

## 2.3 工具调用与审批

**输入**：模型返回的 `FunctionCallContent`（callId/name/arguments）。
**输出**：`tool_start`、`approval_required`、`approval_decided`、`tool_end`；工具结果回填模型。

**触发条件**
- 模型返回工具调用；
- 工具 `RequiresApproval=true` 且当前审批模式为 `readonly` 且无匹配规则（`ApprovalBroker.cs:134-150`）。

**调用链**
1. `HandleToolCallsAsync` 串行/并行执行工具（`ChatClientAgent.cs:672`）。
2. 管道顺序：Validation → Policy → Approval → Snapshot → Sandbox → Execution → Projection（`ToolInvoker.cs:113-122`）。
3. 审批中间件发 `ApprovalRequestedEvent`，调用 `ApprovalBroker.EvaluateAsync` 挂起等待（`ApprovalBroker.cs:168-260`）。
4. 前端弹窗；`POST /api/approvals/{callId}` 决策（`Program.cs:1075-1103`）。
5. 允许：继续执行；拒绝/超时：`ToolCallStatus.Denied`，结果文本回填模型。
6. `scope=always` 时写全局规则（数据库或规则文件，`Program.cs:1089-1094`）。

**异常分支**
- 超时：默认 300s（本次测试 8s），自动拒绝。
- 取消：运行令牌取消，`WaitAsync` 抛 OCE，`finally` 移除待审批（`ApprovalBroker.cs:217-260`）。
- 决策早于挂起：`_earlyDecisions` 兜底（`ApprovalBroker.cs:201-204`）。

**边界**
- 无 `callId`/超长 callId：400。
- 跨用户审批：403（`Program.cs:1083-1086`）。
- “总是允许”是全局持久化规则，会影响其他会话（R3）。

**风险**
- R3（中高）：“总是允许”粒度过粗、无过期时间，误点会长期放开某工具；建议按会话/时间窗收敛。
- R8（低）审批超时期间会话 Gate 被占用，长时间挂起会阻塞该会话的新消息。

**关键文件**：`Program.cs:1075-1103`、`ApprovalBroker.cs:50-270`、`ToolApprovalMiddleware.cs:12`、`ToolExecutionMiddleware.cs:14`。

---

## 2.4 内置工具 / 文件工具 / todo / ask_user / run_command

**统一入口**：`AITool` 注册（`src/AgentHarness.Abstractions/Tools/AITool.cs:16`），由 `HarnessAgentFactory` 绑定到档案。

| 工具组 | 关键实现 | 输入/输出 | 边界与风险 |
|---|---|---|---|
| 文件 | `FileTools`/`ProcessToolSandbox` | 路径、内容、oldString/newString | `WorkspacePathGuard` 防越界；大文件快照跳过；符号链接解析 |
| todo | `TodoTools`/`TodoProvider` | 待办项增删改查 | 会话级状态；注入上下文有字符上限 |
| ask_user | `ElicitationTools.cs:82-209` | questions/legacy question | 1-5 题、题型校验、超时/跳过、断流恢复 |
| run_command | `CommandTools`（默认关闭） | command/cwd/timeout | 需显式开启；OS 级沙箱依赖宿主 |
| 记忆 | `MemoryTools` | 读写记忆 | 按用户/会话范围；注入预算 |
| 网络 | `http_get` | URL | 白名单/超时/大小限制（配置） |

**ask_user 链路**：模型调用 → 定义校验 → `broker.Begin` 写 pending + 发事件 → 检查点 → `WaitAsync` → 用户回答 → 校验/合成文本 → 作为工具结果回填（`ElicitationTools.cs:118-209`）。
- 异常：取消时 `broker.Cancel(ticket)` 移除活等待槽但保留 pending，回答走 resume（修复后，`ElicitationTools.cs:202-208`）。
- 边界：题面为空、选项重复、多选 min/max、文本 min/max、其他项。
- 风险：R9（低）断流后 pending 仍在，下一条普通消息会被当作回答（预检路径），前端提示需更明确。

**关键文件**：`src/AgentHarness.Core/Tools/*.cs`、`ElicitationTools.cs`、`WorkspacePathGuard.cs`、`ProcessToolSandbox.cs`。

---

## 2.5 技能发现 / 加载 / 脚本执行

**输入**：技能目录（仓库 `skills/`、用户目录、档案附加路径）、技能名、资源路径、脚本名/参数。
**输出**：技能清单、技能正文/资源、脚本 stdout/stderr/exit_code。

**链路**
1. `AgentSkillsSource` 扫描 `SKILL.md`，解析 frontmatter/资源/脚本（`AgentSkillsSource.cs:91-450`）。
2. 系统工具 `list_skills/load_skill/read_skill_resource/run_skill_script` 渐进披露（`AgentSkillsProvider.cs:31-300`）。
3. `run_skill_script` 经审批 → `SkillScriptRunner.RunAsync`（`AgentSkillsProvider.cs:303-410`）。
4. 脚本在技能目录内执行；参数按空白切分，限制输出大小与超时。

**异常分支**
- 技能不存在/资源越界：可读错误。
- 脚本非零退出/超时/输出超限：`isError=true`，回填模型。
- 脚本目录在工作区外：修复后自动创建以技能目录为根的进程沙箱（`AgentSkillsProvider.cs:340-360`）。

**边界**
- 符号链接、超大资源、无 `SKILL.md` 的目录会被跳过。
- 脚本参数不支持引号转义（R10，低）。

**风险**
- R10（低）：参数以空白切分，含空格的参数需脚本自行处理。
- R11（中）：技能脚本拥有技能目录读写权限；第三方技能导入需信任边界与审计。

**关键文件**：`AgentSkillsProvider.cs:31-410`、`AgentSkillsSource.cs:91-450`、`AgentSkillsProvider.cs:340-360`（修复）。

---

## 2.6 MCP（stdio / HTTP）生命周期与工具发现

**输入**：MCP 服务器配置（command/args/env 或 URL/headers）、超时、允许/拒绝工具、是否暴露资源/提示。
**输出**：MCP 工具列表（暴露名 `server__tool`）、调用结果、连接状态/重连次数/最后错误。

**生命周期**
1. `McpClient.ConnectAsync` 创建传输并 `initialize`（`McpClient.cs:262-330`）。
2. `tools/list`、`resources/list`、`prompts/list` 发现能力（`McpClient.cs:335-500`）。
3. `McpToolLoader` 转为 `AITool`，注入工具管道（`McpToolLoader.cs:56-120`）。
4. 进程退出/管道关闭：标记断线，指数退避重连（`McpClient.cs:678-760`）。
5. 调用时 `EnsureConnectedAsync`；`CallToolAsync` 不在调用内重试，避免重复副作用（`McpClient.cs:366-400`）。

**传输**
- stdio：换行分隔 JSON-RPC，stderr 单独采集（`McpClient.cs:909-1500`）。
- Streamable HTTP：POST JSON-RPC，兼容 `application/json` 与 `text/event-stream`，维护 `Mcp-Session-Id`（`McpClient.cs:1509-1700`）。

**异常分支**
- 启动失败/缺环境变量：连接失败，`required=false` 时跳过，`required=true` 时影响启动。
- 请求超时：`TimeoutException`，待处理请求清理（`McpClient.cs:1000+`）。
- 重连失败：状态 `Failed`，记录 `LastError`。

**边界**
- HTTP 响应无 JSON-RPC：报错。
- SSE 多帧：取首个含 `result/error` 的帧。
- 工具名冲突：暴露名带服务器前缀。

**风险**
- R12（中）：HTTP MCP 的 URL/headers 可能含凭据，当前配置接口脱敏展示但需确保日志不落明文。
- R13（中）：第三方 MCP 行为不可控，工具描述/结果可能提示注入；建议默认 `requireApproval` + 允许列表。
- R14（低）：stdio stderr 大量输出可能造成管道背压，已有异步读取与截断。

**关键文件**：`McpClient.cs:209-500,572-760,891-1700`、`McpToolLoader.cs:54-330`、`AdminEndpoints.Mcp.cs:22-250`。

---

## 2.7 会话、事件溯源与快照回放

**输入**：`sessionId`、消息、工具事件、检查点请求。
**输出**：会话详情/时间线、检查点列表、回滚结果、重启后可恢复的历史与 pending 问题。

**链路**
1. `SessionManager.GetOrCreateAsync` 先从内存缓存取，未命中从 SQLite 载入（`SessionManager.cs:178-210`）。
2. 运行中每步 `SaveWithCheckpointAsync`：写会话快照 + 文件快照 + 事件表（`SessionManager.cs:278-378`）。
3. 事件投影 `SessionEventProjector.Rebuild` 可在快照缺失时重建历史（`SessionEvents.cs:169-260`）。
4. 重启后 `/api/sessions/{id}` 读取快照，pending 问题保留（`Program.cs:294-340`）。
5. 回滚：选最近一个消息数更少的检查点，恢复消息与文件，写 `Restore` 快照（`Program.cs:341-445`）。

**异常分支**
- 快照写失败：运行继续，检查点能力下降（警告）。
- 事件表与快照不一致：以快照为准，事件仅做增量/审计。
- 删除运行中的会话：409（`Gate.CurrentCount==0`）。

**边界**
- 空历史不落库（`SaveAsync` 早退），极端回滚到空会话可能不持久化（R15，低）。
- 文件快照超过 `MaxSnapshotBytes` 会跳过。
- 回滚不截断更新的检查点，可能形成分支（R16，中）。

**风险**
- R16（中）：回滚后旧检查点仍可再次回滚，产生“时间线分支”；建议回滚后清理后续检查点或标记分支。
- R15（低）：空历史/仅状态变更的保存早退。

**关键文件**：`SessionManager.cs:140-520`、`SessionEvents.cs:169-260`、`SqlSugarAgentSessionStore.cs:21-140`、`Program.cs:294-445`。

---

## 2.8 上下文压缩

**输入**：会话历史、Token 预算、最小保留条数、策略（sliding/summarize/pipeline）。
**输出**：压缩后的历史、`compaction` 事件（原因、前后 token、移除条数）。

**链路**
1. 每轮模型请求前 `EnsureContextBudgetAsync`；运行结束 `CompleteRunAsync` 再检查一次（`ChatClientAgent.cs:254,338,990`）。
2. `PipelineCompactionStrategy` 默认 `toolResults → sliding`（`Compaction.cs:45-105`）。
3. `RemoveOldest` 从最旧消息移除，并同步删除对应工具结果（`Compaction.cs:313-348`）。
4. 摘要策略调用模型生成摘要并插入系统消息（`Compaction.cs:229-307`）。

**异常分支**
- 摘要模型失败：插入“摘要生成失败”占位，不阻断运行。
- 达到 `minRetainedMessages` 仍超预算：停止压缩（可能仍超预算）。

**边界**
- 工具结果压缩阈值 2000 字符；
- 摘要最大 2000 字符；
- 极小预算（1000）下保留 6 条仍可能 7k+ token（本次实测）。

**风险**
- R17（中）：压缩可能移除最旧 user 消息而保留 assistant，历史以 assistant 开头，部分 Provider 可能不接受；建议按“轮”成对移除。
- R18（低）：`result.Result[..500]`/摘要截断可能切断代理对，极端情况下影响 JSON/渲染；建议复用安全截断。

**关键文件**：`Compaction.cs:45-378`、`ChatClientAgent.cs:990-1040`、`Program.cs:760-810`。

---

## 2.9 检查点与回滚

**输入**：运行步、工具前后文件快照、回滚请求（可指定 checkpointId）。
**输出**：检查点列表、回滚后的会话/文件状态。

**链路**
1. `ToolSnapshotMiddleware` 在写/编辑/删除前记录文件原内容，执行后记录新内容（`ToolSnapshotMiddleware.cs:12`）。
2. `FileChangeTracker` 汇总到检查点；`SaveWithCheckpointAsync` 写快照（`SessionManager.cs:278`）。
3. `/api/sessions/{id}/checkpoints` 列出；`/rollback` 恢复（`Program.cs:341`）。

**异常分支**
- 快照文件缺失/损坏：回滚报错或跳过该文件。
- 回滚时文件已被外部修改：按快照覆盖（需用户确认，当前 API 直接执行）。

**边界**
- 大文件/二进制跳过；
- 同一消息数合并文件集；
- 回滚不删除后续检查点（R16）。

**风险**：R16、R19（中，外部修改被覆盖）。

**关键文件**：`SessionManager.cs:278-460`、`ToolSnapshotMiddleware.cs`、`FileChangeTracker.cs`、`Program.cs:341-445`。

---

## 2.10 后台子智能体

**输入**：prompt、agent、title、父会话 owner。
**输出**：taskId、状态、结果、取消；`background_*` 工具与 `/api/background-tasks`。

**链路**
1. `BackgroundAgentManager.SpawnAsync` 校验每会话上限（默认 8）、创建 CTS、启动后台任务（`BackgroundAgents.cs:171-250`）。
2. `RunTaskAsync` 复用 `ChatClientAgent` 主循环，使用独立会话/事件 Sink。
3. 父智能体通过 `background_result` 等待/回读；`background_cancel` 取消。
4. Web `/api/background-tasks` 按 owner/session 隔离（`Program.cs:1161-1220`）。

**异常分支**
- 超上限：可读错误。
- 子任务异常/取消：状态 Failed/Cancelled，结果可回读。
- 服务重启：内存任务丢失（R20，中）。

**边界**：子任务继承父档案工具集（含 MCP/技能），需注意权限放大（R21，中）。

**风险**
- R20（中）：后台任务仅内存态，重启后不可恢复；长任务需持久化队列。
- R21（中）：子智能体继承工具权限，可能执行父未预期的副作用；建议按任务收敛工具/审批。

**关键文件**：`BackgroundAgents.cs:139-700`、`Program.cs:1161-1220`。

---

## 2.11 斜杠命令

**输入**：以 `/` 开头的消息。
**输出**：`command` SSE 事件 + 展开后的提示词。

**链路**：`CommandCatalog.Match` → `Expand` 模板替换 → 作为用户消息进入主循环（`CommandCatalog.cs:23-100`、`Program.cs:529-552`）。
**异常/边界**：未知命令按普通文本；空参数直接展开模板；参数不转义，仅作文本拼接（R22，低）。

**风险**：R22（低）命令参数含 `{{...}}` 等模板占位符时可能被二次替换；当前模板替换为单次 `Replace`。

**关键文件**：`CommandCatalog.cs:23-100`、`Program.cs:490-510`。

---

## 2.12 模型与智能体配置

**输入**：`appsettings.json`、数据库配置、环境变量 `HARNESS_CFG__*`、管理端 PUT。
**输出**：多档案运行时、模型客户端、工具/技能/MCP 绑定、审批模式。

**链路**
1. 启动：`HarnessConfig.Load` → 数据库覆盖 → 环境变量覆盖 → 校验（`HarnessConfig.cs:1570-2010`）。
2. `AgentProfileResolver` 合并基线与档案（`AgentProfileResolver.cs:130-200`）。
3. `HarnessAgentFactory` 构建工具/技能/MCP/压缩（`HarnessAgentFactory.cs:335-600`）。
4. 管理端更新后 `WebHostState` 重建运行时；进行中的运行使用旧快照。

**异常分支**
- 配置非法：启动失败并列出错误。
- 模型缺密钥：回退 Mock 并告警（本次环境）。
- 更新档案时进行中的运行：旧运行不受影响，新消息用新配置。

**边界**：`compactionTokenBudget>=1000`、`minRetainedMessages>=2`、端口范围等。
**风险**：R23（中）热更新与运行中会话的配置漂移；建议在 `run_start` 记录配置版本。

**关键文件**：`HarnessConfig.cs:1570-2010`、`AgentProfileResolver.cs:130-200`、`HarnessAgentFactory.cs:335-600`、`WebHostState.cs:297`。

---

## 2.13 RBAC 与审计

**输入**：JWT（`sub/name/sst/sid/jti`）、请求路径/方法、用户/角色/菜单。
**输出**：401/403/放行；审计记录（登录、用户/角色变更、配置变更等）。

**链路**
1. `RbacMiddleware` 解析 Bearer，校验会话与安全戳（`RbacMiddleware.cs:22-90`）。
2. 按路径映射权限码（如 `/api/admin/agents` → `admin.agents`），`dataScope=self` 限制会话访问（`RbacMiddleware.cs:250-420`）。
3. `AuthService.LoginAsync` 校验密码哈希、锁定、可选强制改密，签发 JWT（`AuthService.cs:220-317`）。
4. 审计写入数据库，管理端 `/api/admin/audit` 查询。

**异常分支**
- 无令牌/失效：401；权限不足：403；跨用户会话：403。
- 登录失败计数与锁定；锁定期间 401。
- 自动化令牌（配置时）绕过 RBAC（R24，需确保仅测试环境）。

**边界**
- `/api/health`、`/api/auth/login` 等白名单。
- 角色继承/用户级 allow/deny，deny 优先。

**风险**
- R24（中）：自动化/服务令牌若配置不当会绕过 RBAC；建议默认关闭并审计使用。
- R25（低）：审计未覆盖所有工具审批明细（仅运行事件/日志），取证需结合 journal。

**关键文件**：`RbacMiddleware.cs:22-420`、`AuthService.cs:121-400`、`Security/MenuCatalog.cs:381-440`、`AuthApi.*.cs`。

---

## 2.14 前端配置与对话渲染

**输入**：REST（agents/meta/sessions/approvals/config）与 SSE。
**输出**：对话时间线、工具卡片、审批弹窗、反问卡片、运行统计、窄屏布局。

**链路**
1. 登录后加载 `/api/meta`、会话列表、配置页。
2. `send()` 建立 fetch SSE，`applyEvent` 按事件更新 `timeline`（`App.vue:830-1100`）。
3. `approval_required` → 弹窗倒计时/四按钮；`user_input_required` → 问题卡片。
4. `stop()` 调用 `api.cancelSession` 后 abort（修复后，`App.vue:878`、`api.ts:308`）。
5. 刷新时 `/api/sessions/{id}` 重建时间线，pending 卡片恢复。

**异常/边界**
- 断流：保留已渲染内容，刷新可恢复。
- 窄屏（≤720px）：侧栏抽屉、消息占满宽度；实测 390px 无横向溢出（重新加载场景）。
- 审批超时：倒计时结束卡片消失，工具结果标记 Denied。
- SSE 解析按空行分帧，兼容 `\r\n`。

**风险**
- R26（低）桌面→窄屏动态 resize 且输入框聚焦时，浏览器可能保留横向滚动位置，出现视觉裁切；刷新/重新进入正常。
- R27（低）“停止”后 pending 问题仍在，下一条消息会被当作回答（与 2.4 R9 同源），建议 UI 明确提示。

**关键文件**：`frontend/src/App.vue:830-1100,1430-1460`、`frontend/src/api.ts:294-312`、`styles.css:1430-1460`。

---

## 3. 横切分析

### 3.1 并发与串行化
- 会话级 `Gate` 保证单会话单运行；取消接口与 Gate 释放顺序已修正（`SessionManager.cs:59-100`、`Program.cs:493-527`）。
- 审批/反问等待槽使用锁 + `TaskCompletionSource`，决策/回答先到不会丢（`ApprovalBroker.cs:194-260`、`ElicitationBroker.cs:120-210`）。
- 后台任务独立 CTS，父会话取消不自动取消子任务（设计选择，需注意）。

### 3.2 持久化与一致性
- 会话快照、文件快照、事件表三者最终一致；快照是恢复主路径，事件表用于审计/增量。
- 每步检查点带来写放大，但换取断点恢复；可用 `sessions.checkpointEachStep=false` 关闭。
- 回滚分支未截断（R16）。

### 3.3 安全边界
- 路径：`WorkspacePathGuard` + 沙箱根。
- 进程：stdio MCP/脚本子进程，输出/超时限制；无 OS 级容器隔离（本次未验证）。
- 认证：JWT + 会话表 + 安全戳；RBAC 路径映射 + dataScope。
- 注入：MCP/技能内容进入模型上下文，存在提示注入风险（R13）。

### 3.4 可观测性
- `TraceId` 响应头、journal JSONL、审计表、运行统计 StateBag。
- MCP 连接状态/重连次数、工具耗时/尝试次数可查。
- 建议补充：审批决策审计、压缩前后消息 ID、取消来源（用户/断流/停机）。

---

## 4. 风险清单与分级

| 编号 | 等级 | 风险 | 建议 |
|---|---|---|---|
| R1 | 高（残留） | 未接真实模型密钥，Mock 与真实 Provider 在流式/工具调用/推理格式上存在差异 | 在有密钥环境补跑同一 46 项 + 真实模型专项 |
| R2 | 高（残留） | 未验证第三方 MCP（npm/远程）与 OS 级沙箱 | 增加受控第三方 MCP 与容器沙箱测试 |
| R3 | 中高 | “总是允许”全局持久化、无过期 | 改为会话级/时间窗，UI 二次确认 |
| R4 | 中 | SSE 通道 DropOldest 丢增量 | 关键事件不丢弃或落库补偿 |
| R5 | 中 | 压缩可能 assistant 开头、达到下限仍超预算 | 按轮成对移除、硬上限告警 |
| R6 | 中 | 回滚不截断后续检查点，形成分支 | 回滚后标记/清理后续检查点 |
| R7 | 中 | 后台任务仅内存、子任务继承全部工具权限 | 持久化队列、按任务收敛工具 |
| R8 | 中 | MCP/技能提示注入与凭据日志 | 默认审批、允许列表、日志脱敏 |
| R9 | 低 | 断流后下一条消息被当作 pending 回答 | UI 明确“正在回答上一问题” |
| R10 | 低 | 技能脚本参数按空白切分 | 支持 JSON 数组/引号解析 |
| R11 | 低 | 截断可能切断代理对 | 统一安全截断 |
| R12 | 低 | 桌面→窄屏动态 resize 视觉裁切 | resize 时重置横向滚动 |
| R13 | 低 | 空历史保存早退 | 状态变更也落库 |
| R14 | 低 | 审计未覆盖审批明细 | 增加审批审计事件 |

> 本次修复已关闭：技能脚本沙箱误拒、SSE 心跳写循环异常、断流不取消/无取消接口、反问等待槽泄漏。详见优化日志。
>
> 第二轮复核已关闭 R3/R5/R6/R7/R9（审批作用域、压缩目标、回滚截断、后台持久化、pending 归属），证据与残留说明见第 5 节。

---

## 5. 第二轮优化复核（五项残留风险）

| 项 | 判定 | 关键实现 | 运行证据 |
|---|---|---|---|
| 1. 审批“总是允许”过粗 | **已优化** | `ApprovalScopes` + 作用域/过期/创建人字段（`ApprovalRules.cs:4`、`:24`、`:41`）；`ShouldPrompt/EvaluateAsync` 按 会话/智能体 匹配（`ApprovalBroker.cs:142`、`:175`）；默认会话 24h，global 需 `approval.rules`（`Program.cs:1109`）；规则查看/新建/撤销均鉴权并审计（`Program.cs:1179`、`:1206`、`:1263`）；删除进程内“会话总是允许”集合，撤销后立即恢复弹窗（`ApprovalBroker.cs:245`） | C02–C13：session 规则不跨会话、agent 规则跨会话、撤销后重弹、global 403、审计 create/revoke |
| 2. 压缩下限可能超预算 | **已优化（目标）** | 摘要目标改为 `budget<=2?budget:Max(1,Min(budget/2,budget-1))`（`Compaction.cs:271`）；`RemoveOldest` 增加移除上限守卫（`Compaction.cs:342`）；压缩事件新增 `targetTokens` 便于直接验证（`AgentEvents.cs:151`） | 单测 6 组小预算（200–1999）`target<=budget`；C14 预算 1000 时 12 轮全部收尾、`targetTokens=1000`、实际有缩减 |
| 3. 回滚不截断后续检查点 | **已优化** | `ISessionEventStore.TruncateAfterAsync` 删除目标 Seq 之后的事件与快照（`SessionEvents.cs:126`、`SqlSugarSessionEventStore.cs:223`）；恢复前定位检查点 Seq、截断并移除后续检查点/文件、重置事件游标（`SessionManager.cs:464`–`:489`、`:523`） | C15：回滚到中间检查点后，对“未来”检查点回滚返回 404；C16：连续 6 次回滚历史单调缩短且最终删除工具新建文件 |
| 4. 后台子任务仅内存态 | **已优化** | `BackgroundTaskEntity` 落库（`Entities.cs:432`），schema v21 建表与旧审批规则回填（`HarnessDatabase.cs:176`、`:770`）；`BackgroundTaskRepository` upsert；管理器启动加载并把 `queued/running` 标记为 `interrupted`（`BackgroundAgents.cs:189`）；派生/运行/完成均持久化（`:224`、`:255`）；Web 启动接入（`WebHostState.cs:331`、`:334`） | D01–D03：重启后 3 个历史任务仍可见、完成结果保留；模拟崩溃的 running 任务变为 `interrupted` 且带错误说明 |
| 5. 断流 pending 被当回答 | **已优化** | 回答只接受 `/api/sessions/{id}/elicitations/{eid}`，并校验会话归属与问题 ID（`Program.cs:824`）；普通消息开头会作废旧问题并写 `dismissed` 审计，旧 ID 回答返回 409（`Program.cs:653`、`:1608`）；重复/跨会话回答 409 | C17：断流后普通消息正常回复，pending 清空，旧问题回答 409；C18：重复回答 `[200,409]`、跨会话 409 |

### 5.1 设计边界与残留

- **压缩**：`targetTokens` 保证不高于预算，但 `minRetainedMessages` 是硬下限；当保留下限自身超过预算时（Mock 回复很长，2 条约 1152 tokens > 1000），实际 token 仍会高于预算。这是“保留最近上下文”与“预算”的取舍，不再表现为目标大于预算或死循环。
- **审批**：`approval.rules` 管理接口统一要求权限，普通用户通过审批卡片写入的会话规则默认 24h 过期；目前没有面向普通用户的“我的规则”自助撤销页，需要管理员撤销（或等待过期）。旧的数据库/文件规则在 v21 回填为 global，仍属永久规则，需管理员显式撤销。
- **后台任务**：优雅停机时运行中任务记为 `cancelled`；只有进程异常退出（行仍为 `running`）才在下次启动标记 `interrupted`。
- **反问**：普通消息会作废旧 pending，这是产品选择（用户已转向新问题），旧问题不能被“迟到回答”误用。

---

## 6. 结论

- 14 个核心模块的入口、调用链、数据流、异常分支与边界已逐项梳理；关键路径均有文件与行号定位。
- 系统整体采用“会话 Gate 串行 + 工具管道 + 事件扇出 + 快照/事件双持久化”的架构，扩展点清晰，默认安全边界（路径、审批、RBAC）完整。
- 第一轮发现的 4 类真实缺陷均已修复；第二轮关闭 R3/R5/R6/R7/R9 五项残留风险；第三轮全量回归 77/77、单元测试 46/46。
- 剩余风险集中在真实模型/第三方 MCP/OS 沙箱等未验证项，以及“保留条数下限导致实际 token 高于预算”的既有设计取舍。
