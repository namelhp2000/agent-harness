# Harness 对照分析：hermes-agent / deepseek-harness → 本系统演进

> 本文是本轮「开源解析 → 本系统审计 → 分层落地」的基线文档，对应起点 HEAD `fbe8eaf`。
> 结论只引用真实代码与文档位置；无法验证的内容单独标注为「推断」。

## 0. 范围与方法

| 项 | 内容 |
| --- | --- |
| 分析对象 A | `https://github.com/NousResearch/hermes-agent`（Python，Nous Research） |
| 分析对象 B | `https://github.com/deepseek-ai/deepseek-harness`（TypeScript monorepo，DeepSeek AI，`dsh`） |
| 克隆方式 | `git clone --depth 1` 到 `/workspace/oss/{hermes-agent,deepseek-harness}`，只读分析，未修改上游文件 |
| 重点路径 A | `agent/`（turn 阶段拆分）、`approval/`、`tools/`、`gateway/`、`tests/agent/` |
| 重点路径 B | `packages/core/{tools,agent-loop,session}/`、`docs/architecture.md`、`docs/tool-execution-pipeline.md`、`.agents/notes/archived/architecture/`、`packages/**/tests/` |
| 本地仓库 | `src/AgentHarness.{Abstractions,Core,Hosting,Web,Cli}`、`tests/AgentHarness.Core.Tests` |
| 未验证 | 两边都需要真实模型密钥与平台凭据，本文不做运行期行为验证，只做代码/文档级解析 |

规模参考：hermes-agent 约 3.2 万文件（含文档与桌面端），`agent/` 内 40 个 `turn_*.py` 阶段文件；deepseek-harness 约 2.6 万文件，`packages/` 下按 `core / llm / session / storage / client`
分组，测试文件约 2900 个。

---

## 1. 两边架构速写

### 1.1 hermes-agent：单核 + 阶段拆分 + 强不变量

- **入口与循环**：`run_agent.py` 是门面，`AIAgent` 由 mixin 组装；一轮对话是
  `agent/conversation_loop.py::run_conversation`，循环体被拆成 `agent/turn_*.py` 的 40 个阶段
  （`turn_preflight` → `turn_request_assembly` → `turn_api_call` → `turn_response_intake` →
  `turn_tool_round` → `turn_context_compaction` → `turn_finalizer`），见 `agent/AGENTS.md` 第 21-46 行。
- **预算**：`agent/iteration_budget.py` 的 `IterationBudget` 线程安全计数（第 26-38 行），
  `execute_code`（程序化工具调用）可通过 `refund()` 退还迭代，不占预算；另有 `run_budget_seconds`
  墙钟预算与 80% 时的 wrap-up 提示（`agent/conversation_loop.py` 第 139-172 行）。
- **工具轮次**：`agent/turn_tool_round.py` 把「校验 → 去重/限流 → 补齐 call id → 持久化 →
  执行 → 事后压缩」固定成顺序；关键不变量是 **persist-before-execute**（第 64-67、143-169 行）：
  工具产生副作用前先把带 `tool_calls` 的助手消息写入会话库，写失败就以
  `session_persistence_failed` 结束本轮，而不是仅凭内存状态执行工具。
- **审批**：`approval/gate.py` 是中心闸门（模块 docstring 第 1-11 行），持有会话级批准状态、
  yolo、denial 熔断；`approval/prompt.py` 处理 CLI 提示与超时；`gateway/run_inbound.py`
  第 503-520 行展示「审批挂起时释放 turn，让另一条命令先走」的中断/恢复语义。
- **上下文压缩**：双层阈值（网关 85% 卫生线 + `ContextCompressor` 默认 50%），
  算法是「先剪旧工具结果（不调模型）→ 选边界 → 用 auxiliary 模型生成结构化摘要」，
  且压缩是**唯一允许打破 prompt cache 的操作**（`agent/AGENTS.md` 第 55-92 行）。
- **消息流不变量**：严格角色交替、系统提示词字节稳定、运行中注入只能走 user 消息或 tool 结果
  （`agent/AGENTS.md` 第 55-75 行）。这类「写进 AGENTS.md 并被测试守护」的不变量，是它最大的可维护性资产。
- **子智能体**：`agent/subagents/spawn.py::_run_single_child`（第 414 行）保存/恢复进程级
  `_last_resolved_tool_names`，说明其工具表是全局可变状态——是一个已知的耦合点。
- **测试**：`tests/` 约 1 万个 Python 文件，`tests/agent/` 专门测循环阶段；
  明确要求「断言消息形状不变量，而不是快照 prompt 文本」。

### 1.2 deepseek-harness：微内核 + 全插件 + 事件瀑布

- **一切皆插件**：基于 Cordis，`docs/architecture.md` 第 7-12 行说明「没有特权 core」，
  模型适配器、工具注册表、会话日志、agent loop 本身都是可替换插件；注册是 `ctx.effect()`
  效果，卸载即回滚。
- **能力缝（capability seam）**：Service Definition / Provider / Consumer 三角，
  `docs/architecture.md` 第 136-143 行；新增能力的落点表在第 144-170 行（加工具 → `ctx.tools`，
  加权限 → `fs/*` 事件，加沙箱 → `ctx.sandbox`）。
- **turn / step 语义**：`docs/architecture.md` 第 79-122 行给出完整时序：
  `turn/start → agent/pre-step → step/start → agent/request → llm/stream →
  tool/call* → tools/pre-execute → tools/execute → tools/post-execute → tool/result* → step/end →
  agent/turn-stopping → turn/end`；瀑布监听器必须 `next()` 才能委派。
- **工具管道**：`docs/tool-execution-pipeline.md` 第 6-30 行 + 第 64 行说明：
  `ctx.tools.execute()` 拥有批次解析、调度、取消与 call/result 记录；
  `tools/pre-execute` 依次跑 hooks / permission / sandbox；`ctx.approval` 只做一次性询问，
  拒绝、取消或不可用都归为 deny；denied 也要走 `projectContent → finalizeContent →
  tools/result`，即**每次调用一定有且只有一个模型可见结果**。
- **结构化错误**：`packages/core/tools/src/contracts.ts` 第 445-495 行定义
  `ToolExecutionSuccess | ToolExecutionFailure`（`error: ToolFailure` 带 `name/code`）与
  `PreToolDecision`（allow/deny/cancel/ask）、`PostToolDecision`（accept/block）；
  决策记录见 `.agents/notes/archived/architecture/2026-06-11-structured-error-taxonomy.md`：
  错误码端到端可路由，但**模型可见文本不变**。
- **参数校验**：同名笔记 `2026-06-11-runtime-arg-validation.md`：`defineTool` 在定义时快照
  schema，执行前 `validateArgs`，违规抛 `ToolArgsError(INVALID_ARGS)` 作为可纠正的错误结果。
- **取消语义**：`packages/core/tools/src/pipeline.ts` 第 359-376 行：取消结果按「工具体是否已开始」
  区分 `ABORTED` / `ABORTED_BEFORE_DISPATCH`，且注释明确 **“Cancellation never abandons the body:
  a started promise reaches quiescence before its outcome becomes ABORTED”**。
- **会话日志**：`docs/architecture.md` 第 124-132 行：「Model-visible means logged」——
  模型看到的一切必须能从 append-only 日志重建；`deriveMessages()` 从日志投影历史。
- **测试**：`vitest.{config,e2e,snapshot,web}` 多档；`snapshots/` 做无密钥录制会话回放
  （`pnpm run test:snapshot`），`docs/testing.md` 规定「每个非平凡的可感知变更都要更新一个
  keyless 录制快照」。

---

## 2. 能力矩阵（对照本系统改造前）

图例：✓ 完整 / ◐ 部分 / ✗ 缺失

| 维度 | hermes-agent | deepseek-harness | 本系统（`fbe8eaf`） | 本轮处理 |
| --- | --- | --- | --- | --- |
| 主循环 | ✓ 阶段化 `turn_*.py`，同步 | ✓ 微内核 driver，turn/step 显式事件 | ✓ `ChatClientAgent` 单文件双循环（Run / Streaming） | 保持结构，补预算与事件 |
| 迭代预算 | ✓ `IterationBudget` + 墙钟预算 + wrap-up | ✓ 请求/重试由 loop 拥有 | ◐ `MaxIterations` / `MaxToolCalls`，无墙钟预算 | **已补** `MaxRunDuration` |
| 工具结果契约 | ◐ 文本 + 结构化退出原因 | ✓ 判别式 `ToolExecutionResult` + `error.code` | ◐ `FunctionResultContent(IsError)` + 中文文本前缀 | **已补** `ToolCallStatus` + `ToolErrorCodes` |
| 参数校验 | ◐ 工具内自校验 | ✓ 定义期 schema 快照 + 运行期 `validateArgs` | ◐ 反射绑定抛 `ArgumentException`，归入「执行失败」 | **已补** `InvalidArguments` 分类 |
| 审批 | ✓ 中心 gate + 熔断 + 网关中断 | ✓ `ctx.approval` + 单调 guard + allow/deny/cancel/ask | ✓ `ApprovalBroker` + 规则 + 模式 + 会话记忆 | 统一拒绝卡片 |
| 取消传播 | ◐ 同步 interrupt 标志 | ✓ 取消后等待工具体静默（quiescence） | ◐ 并行批次 `Task.WhenAll` 直接抛，未等在途任务 | **已补** 结算后抛出 |
| 上下文预算 | ✓ 双层阈值 + 剪结果优先 + 摘要 | ✓ 压缩后重建 system head | ✓ 运行中预算 + 4 策略 + 窗口钳制 | **已补** 明细/原因/统一估算 |
| 记忆/检查点 | ✓ 每步持久化 + 会话搜索（FTS5） | ✓ append-only 日志 + 代际迁移 | ✓ 每步检查点 + 历史/文件级回退 | 保持 |
| 子智能体 | ✓ 子进程/独立会话 + 深度限制 | ✓ `ctx.agents` + 取消/所有权契约 | ✓ `BackgroundAgentManager`（并发/超时/深度/取消） | 保持 |
| MCP / 技能 | ✓ 插件 + agentskills.io | ✓ 插件目录 | ✓ stdio/HTTP + 四类技能来源 + 四态绑定 | 保持 |
| 事件流 | ✓ 多平台网关 + 中断重定向 | ✓ 三类事件域 + 会话事件持久化 | ✓ `AgentEvent` + SSE（有界通道） | **已补** 状态/错误码/预算明细 |
| 可观测性 | ◐ 平台级指标 | ✓ 事件矩阵 + 遥测插件 | ✓ OTLP + JSONL + Activity | **已补** 工具状态计数 |
| 测试接缝 | ◐ 阶段级单测 + 真实导入 E2E | ✓ 单测/快照/E2E/性能/压力分层 | ◐ 仅 CLI `--self-test`（115 项） | **已补** xunit 契约测试项目 |

---

## 3. 本系统现状与差距

### 3.1 现状结构

```text
Web (Program.cs / SessionManager / ApprovalBroker+SseEventSink / ChatRunRecorder)
   └─ HarnessAgentFactory ── ChatClientAgent（循环、压缩、检查点、elicitation）
                              └─ ToolInvoker（查找/审批/超时/截断/快照/hook）
                              └─ AIContextProvider（项目规则/仓库地图/todo/mode/memory/skills/bg）
Core: Skills（来源→绑定→工具）、Mcp（stdio/HTTP/连接池）、Hooks、Commands、Diagnostics
Abstractions: AIAgent / AgentEvent / ChatMessage / AITool / ApprovalRules
```

### 3.2 差距（按「可扩展 / 可维护 / 质量」归因）

| # | 差距 | 具体表现 | 影响面 | 处理 |
| --- | --- | --- | --- | --- |
| G1 | 工具结果靠文本约定 | 6 处错误分支各自拼中文前缀，SSE/统计/审计只能 `StartsWith("错误：")` 判断 | 可维护性、可扩展（新增消费者要解析文案） | 已统一为 `Status + ErrorCode`，文本保持不变 |
| G2 | 拒绝没有完整事件 | 审批拒绝不发 `tool_start/tool_end`，由 SSE 与 `ChatRunRecorder` 各自合成「denied 卡片」 | 可维护性（同一事实两处实现，容易漂移） | 已统一为 invoker 发卡片，两处合成逻辑删除 |
| G3 | 取消不等待在途工具 | 并行批次 `Task.WhenAll` 直接抛 `OCE`，其余任务仍可能在后台写事件/会话 | 质量（取消后的状态不确定） | 已补「先结算再抛出」，与 dsh 的 quiescence 语义对齐 |
| G4 | 无运行级墙钟预算 | 只有迭代数与工具次数上限；单轮可被多次慢调用拖长 | 质量/可用性 | 已补 `MaxRunDuration`（协作式，默认 600s，可配 0 关闭） |
| G5 | 估算口径分散 | 历史 `chars/3`，指令 `chars/3`，工具 `chars/4`；中文被低估约 2 倍 | 质量（压缩触发偏晚） | 已统一 `TokenEstimator`（ASCII 4、CJK 1.5，含消息开销） |
| G6 | 预算不可解释 | `run_complete` 只给总占用；`model_request` 只有条数 | 可观测性 | 已补消息/指令/工具三段明细 + 压缩前后 token 与原因 |
| G7 | 测试接缝单一 | 所有断言挤在 CLI 自测；Core 无法被独立单测 | 可维护性 | 已新增 `tests/AgentHarness.Core.Tests`（契约 + 管道 + 沙箱） |
| G8 | 进程执行无统一边界 | `run_command` 手工拼 `bash -lc "…"` 引号，技能脚本另写一套 `Process.Start`；子进程继承全部环境变量 | 安全、可维护 | 已抽 `IToolSandbox` + 默认 `ProcessToolSandbox`，两条链路共用 |

### 3.3 语义级缺陷（本轮顺带修复）

- `SummarizingCompactionStrategy` 的目标值 `Math.Max(1000, budget/2)` 在
  `budget < 2000` 时**高于预算本身**，压缩后仍超预算，下一轮立刻再压。
  已改为 `Math.Max(200, budget/2)`（`src/AgentHarness.Core/Agent/Compaction.cs`）。
- 该缺陷由本轮统一估算器暴露：英文文本估算变小后，自测「摘要压缩」用例的剩余条数不再达标。

---

## 4. 演进方向（含取舍）

### 方案 A：契约先行（本轮采用）

统一「工具执行结果 + 事件载荷 + 预算明细 + 测试接缝」，不动循环骨架。

- 收益：一次改动让 SSE、运行统计、审计、OTel、测试共享同一份语义；风险最低。
- 代价：`ToolInvoker` 仍是「一个方法管所有阶段」，新增阶段（如沙箱）仍需改它。
- 适用：当前阶段——先把事实定义清楚，再谈结构。

### 方案 B：工具管道化 + 可插拔沙箱（已落地，2026-12-19）

参照 dsh 的 `tools/pre-execute → execute → post-execute` 瀑布与 hermes 的阶段拆分，
`ToolInvoker` 现在只做编排，执行链拆成 7 个有序 `IToolMiddleware`：

`validation(100) → policy(200) → approval(300) → snapshot(400) → sandbox(450) → execution(500) → projection(600)`

- 落地内容：
  - 统一事件发射器 `ToolCallEmitter`：短路与执行路径都保证 start/end 成对；
  - `IToolSandbox` + 默认 `ProcessToolSandbox`：工作目录/符号链接约束、环境变量白名单、
    参数数组直传（禁止 shell 拼接）、超时杀进程树、输出上限；
    `run_command` 与 `run_skill_script` 改为同一契约的消费者；
  - 新增稳定错误码 `SANDBOX_VIOLATION`、`SANDBOX_UNAVAILABLE`，SSE `tool_end.errorCode` 同步；
  - `runTimeoutSeconds` 默认 `3600`（1 小时，可用系统参数 `agent.runTimeoutSeconds` 热覆盖），协作式收尾（不中断在途工具），反问/审批等待不计入预算。
- 收益：新增横切能力（限速、计费、脱敏）不再改主流程；中间件可替换、可单测；
  进程执行有统一安全边界，且边界可随部署环境替换。
- 代价/风险：中间件顺序成为契约（已由顺序单测守护）；默认沙箱只是进程级约束，
  不是容器/OS 隔离，不能阻止被批准命令访问网络或读取运行用户可读文件。
- 后续触发条件：需要强隔离（多租户、不可信技能包）时实现容器沙箱；
  需要按租户限速/计费时新增中间件，而不是继续堆在 `ToolInvoker`。

### 方案 C：事件溯源会话（已落地，2026-12-19）

参照 dsh「model-visible means logged」：会话历史由 append-only 事件推导，
压缩/回退/分叉都从日志重放。

- 收益：重启恢复、审计、分叉、回放天然一致；`SessionHistoryRepair` 这类补丁可以消失。
- 代价：需要会话格式版本与迁移链、写入协调器；与现有 `ChatHistory` 快照存储并存期较长。
- 本轮落地：`ah_session_events` + `ah_session_snapshots`（schema v20）、增量消息事件、
  工具/审批/压缩/检查点/回退事件、快照 + 事件回放、幂等迁移、管理端沙箱配置；
  保持 `/api/sessions*`、SSE 与会话列表契约不变。详见 §8。

**推荐路线**：A（已落地）→ B（已落地）→ C（已落地：会话事件与沙箱配置）。
不做整体重写，保持 `AIAgent` / `AgentEvent` / `ChatMessage` / `SessionEntry` 现有契约与数据兼容。

---

## 5. 本轮落地清单（与代码对应）

| 改动 | 位置 | 可扩展收益 | 可维护收益 |
| --- | --- | --- | --- |
| 工具状态与错误码 | `Abstractions/Tools/ToolExecutionContract.cs` | 新消费者按枚举/错误码分支，不再解析中文 | 错误语义单点定义 |
| 统一失败收尾 | `Core/Tools/ToolInvoker.cs`（`Reject` / `Fail`） | 新增拒绝原因只需加状态 | 6 处重复的事件 emit 合并为 2 个方法 |
| 事件契约扩展 | `Abstractions/Agent/AgentEvents.cs` | SSE/OTel/统计可直接取字段 | 事件是唯一事实来源 |
| 并行批次结算 | `Core/Agent/ChatClientAgent.cs`（`InvokeBatchAsync`） | 可安全提高并行度 | 取消后状态确定 |
| 运行时间预算 | `ChatClientAgentOptions.MaxRunDuration`、`AgentRunOptions.MaxDuration`、`config.agents.runTimeoutSeconds` | 宿主可按档案配置 | 默认 0，不改变现有行为 |
| 统一 token 估算 | `Abstractions/Text/TokenEstimator.cs` + `ChatMessage.EstimateTokenCount` | 新模型/新语言只需改一处 | 压缩与预算同口径 |
| 预算可观测 | `ModelRequestEvent` 明细、`CompactionEvent` 原因、`RunCompletedEvent` 状态计数 | 前端/审计可解释「为什么压缩」 | 排障不靠猜 |
| SSE 无状态映射 | `Web/ApprovalBroker.cs`（`SseEventSink`）、`Web/ChatRunRecorder.cs` | 新事件只需加一个 `case` | 删除两处「合成卡片」逻辑 |
| 契约测试 | `tests/AgentHarness.Core.Tests`（14 项） | 新增状态/预算路径时可快速加断言 | Core 第一次拥有独立测试项目 |

兼容性说明：

- `ToolCallCompletedEvent` 的原位置参数未变，只新增 `init` 属性；旧消费者不受影响。
- `FunctionResultContent` 与模型可见文本未改，历史与模型请求保持兼容。
- SSE `tool_end` 新增 `status/errorCode/attempts/truncated/resultChars` 字段，前端按需读取；
  `denied` 字段语义不变。
- `config.agents.runTimeoutSeconds` 默认值由 0（不限制）改为 600，当前默认 3600（1 小时），仍可配置；运行期可用系统参数 `agent.runTimeoutSeconds`（0 或 60-86400 秒）热覆盖，既有配置校验不受影响。
- token 估算变化会让压缩在相同配置下更早触发（中文场景），属于预期修正。

---

## 6. 待确认问题（建议提问方向）

1. **运行预算默认值**：保持 0（不限制），还是给生产档案一个默认（例如 600s）？
   影响：无人值守场景的兜底能力 vs. 长任务被截断的体验。
2. **并行度**：是否把 `maxParallelToolCalls` 默认从 1 提到 2-4？
   本轮已保证取消后会结算，但并行会让「文件读 + 技能脚本」等组合的时序更难预测。
3. **错误码是否对外稳定**：`ToolErrorCodes` 是否纳入对外 API 契约（写入 `docs/api`）？
   影响：前端/第三方按错误码做分支后，重命名即破坏兼容。
4. **是否推进方案 B**：现在就把 `ToolInvoker` 中间件化，还是等沙箱落地时一起做？
5. **是否要 dsh 式快照回放**：`evals/smoke.json` 目前只有冒烟用例，
   是否投入建立「录制会话 → 回放」测试层（无密钥回归）？

---

## 7. 参考位置索引

hermes-agent：

- `agent/AGENTS.md`（循环形状、消息不变量、压缩策略）
- `agent/conversation_loop.py`（`run_conversation`、run budget wrap-up）
- `agent/iteration_budget.py`（`IterationBudget.consume/refund`）
- `agent/turn_tool_round.py`（persist-before-execute、校验/去重、guardrail halt）
- `approval/gate.py`（审批闸门与会话状态）
- `agent/subagents/spawn.py`（`_run_single_child`）

deepseek-harness：

- `docs/architecture.md`（插件/能力缝/turn flow/会话日志）
- `docs/tool-execution-pipeline.md`（工具管道与结果契约）
- `packages/core/tools/src/contracts.ts`（`ToolExecutionResult`、`PreToolDecision`、`PostToolDecision`）
- `packages/core/tools/src/pipeline.ts`（取消语义与结果归一化）
- `.agents/notes/archived/architecture/2026-06-11-structured-error-taxonomy.md`
- `.agents/notes/archived/architecture/2026-06-11-runtime-arg-validation.md`

## 8. 方案 C 落地记录：事件溯源会话 + 管理端沙箱配置（2026-12-19）

### 8.1 事件契约

追加表 `ah_session_events`（`SessionId, Seq, Type, PayloadJson, IdempotencyKey, Actor, CreatedAt`），
快照表 `ah_session_snapshots`（`SessionId, Seq, MessageCount, Reason, PayloadJson, CreatedAt`），
schema v20。`Seq` 单会话单调、`(SessionId, Seq)` 唯一；期望序号不一致返回冲突。

| 事件 | 载荷要点 | 用途 |
| --- | --- | --- |
| `user_message` / `assistant_message` | `{ message: 会话消息结构 }` | 历史重建 |
| `snapshot` | 完整会话 payload | 迁移初始事件/状态基线 |
| `tool_call` / `tool_result` | callId、工具名、类别、status、errorCode、耗时、截断 | 审计与回放观察 |
| `approval` | callId/工具名、requested/approved/denied | 审批审计 |
| `compaction` / `history_replaced` | 前后条数、原因、token | 压缩与整体替换审计 |
| `checkpoint` / `restore` | checkpointId、原因、条数、文件数 | 回退链路 |
| `run_completed` | 迭代、工具数、耗时、预算、timedOut | 运行统计 |
| `session_created` / `session_migrated` | 生命周期 | 迁移标记 |

回放：最近快照（`Seq`）+ 其后事件；损坏/未知事件跳过并告警，最多 20 条。
读取仍优先投影 `ah_sessions.PayloadJson`，投影缺失/损坏才回放，保证旧接口零改动。

### 8.2 迁移方案（幂等）

1. 启动时 `SessionEventMigration` 扫描 `ah_sessions`；
2. 已有事件 → 跳过；
3. 无事件且 payload 可解析 → 写 `snapshot` 事件（`migrate:{id}:snapshot`）+ 同序号快照；
4. 损坏 payload → 记失败与告警，不阻塞其他会话；
5. 可重复执行：事件总数不变（脚本断言），也可由 `POST /api/admin/session-events/migrate` 手动重跑。

### 8.3 并发与一致性

同会话写入由 `SessionEntry.EventGate` 串行化，`(SessionId, Seq)` 唯一索引兜底；
冲突时按 `ActualSeq` 重同步并重试一次；消息事件带 `msg:{index}:{hash}` 幂等键；
历史收缩/回退追加 `history_replaced` 并立即写快照。

### 8.4 管理端沙箱配置

`tools.sandbox`（`ah_meta` 覆盖 appsettings）+ `GET/PUT /api/admin/sandbox`：
实现（process/custom）、工作区根目录、环境变量白名单、stdout/stderr 上限、默认/最大超时；
保存前校验路径与限额，危险项要求 `confirm=true` + `confirmText=SANDBOX`，
保存后热重载，失败回滚数据库旧值并再次热重载；操作日志由请求中间件记录。
插件通过 `HarnessPluginContext.RegisterToolSandbox` 注册自定义实现。

### 8.5 验证结果

- 构建 0 警告 / 0 错误；单测 36/36；离线自测 115/115；执行契约回归 57/57；
- 方案 C 在线六轮 66/66（3 功能轮 + 并发/损坏/超大 3 边界轮）；
- 重启后同会话投影 6 条 = 回放 6 条；迁移二次执行 0 迁移、0 失败；
- 截图：`screenshots/plan-c-sandbox-config.png`、`screenshots/plan-c-sandbox-saved.png`。

### 8.6 与开源对照的结论

本方案对齐 dsh 的「会话日志即可回放」与 hermes 的「持久化检查点」思路，但刻意保留投影：
旧消费方、旧数据与文件/内存存储无需迁移即可继续工作；事件日志是恢复与审计的兜底，
而不是唯一读路径。强隔离（容器沙箱）与会话分叉仍不作为本轮目标。
