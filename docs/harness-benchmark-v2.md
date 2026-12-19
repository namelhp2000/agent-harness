# Harness 对照分析 v2：hermes-agent / deepseek-harness → 本系统第三轮优化

> 本文是 2026-12-19 第三轮「开源解析 → 本系统对照 → 低风险落地」的基线文档。
> 起点：本系统 `main@0d79c9d8e9e7b74927fa34a29c988ddc01bc9ff4`。
> 上游：`NousResearch/hermes-agent@d4ca4f0a353e71aecae62a8985e8aeb7bb3ca9c0`（2026-12-18）、
> `deepseek-ai/deepseek-harness@9e7a0955611d0ce6ad198b8b750cbb90ee1d120b`（0.3.0-rc.4，2026-12-17）。
> 只读分析，未修改上游文件。本文所有结论都附真实路径与行号；无法运行验证的部分标注「推断」。

## 0. 与 v1 的关系

[v1](harness-benchmark.md) 已完成三件事：工具执行契约（状态/错误码）、工具管道中间件化 + 进程沙箱、
会话事件溯源 + 快照回放。本轮不重复这些结论，只在 v1 的能力矩阵上补三类新差距：

1. **主循环韧性**：上下文溢出恢复、迭代上限后的收尾调用、运行预算的「80% 收尾提示」；
2. **压缩语义完整性**：跨轮摘要保留、轮次边界、工具调用/结果配对、强制压缩与安全截断；
3. **可观测与质量细节**：请求 attempt/grace 标记、压缩 forced 标记、运行级 overflow/compaction 计数、
   技能脚本参数解析、后台结果与事件预览的 UTF-16 安全截断。

---

## 1. hermes-agent 机制拆解（Python，同步单核）

### 1.1 主循环：阶段拆分 + 双重预算 + 一次 grace call

- 一轮对话入口 `run_conversation` 把循环体拆成 40 个 `turn_*.py` 阶段，
  主循环在 `agent/conversation_loop.py:1747-1803`：`begin_iteration → prepare_iteration →
  route_change_offload → assemble_api_request → run_preflight_gate → announce_api_call`，
  再按响应走 `run_tool_round` 或 `finish_text_response`。
- 迭代预算 `IterationBudget` 是线程安全 consume/refund 计数器
  （`agent/iteration_budget.py:26-64`）；`allows_another_model_call` 在预算耗尽后仍允许
  **一次 grace call**（第 60-64 行），让模型有机会收尾；`execute_code` 这类程序化调用可 `refund()`。
- 墙钟预算在 80% 时注入一次性 wrap-up 提示，且**只写当前 tool 结果尾部**，避免破坏已缓存的 prompt 前缀
  （`agent/conversation_loop.py:139-171`，`_maybe_inject_run_budget_wrapup`）。

**对本系统的启示**：本系统只有 `MaxIterations` 硬停与 100% 墙钟硬停；没有 grace call，
也没有 80% 的协作式收尾提示（`docs/harness-benchmark.md` §3 的 G4 只补了墙钟预算本身）。

### 1.2 工具轮：persist-before-execute 是硬不变量

`agent/turn_tool_round.py:88-169` 的固定顺序：

1. `validate_tool_calls`；
2. 展开本地工具批次、去重、限制 delegate 调用（第 100-113 行）；
3. 补齐 call id、修复 tool id；
4. **先写会话库再执行工具**（第 143-146 行 `_flush_messages_to_session_db`）；
5. 写库失败 → `session_persistence_failed` 并 `break`（第 158-169 行），
   **绝不从仅进程内状态执行有副作用的工具**；
6. 工具结果写库失败同样不向模型发送内存结果（第 194-204 行）。

**对本系统的启示**：本系统 `ChatClientAgent` 在助手消息带 `tool_calls` 后先 `CheckpointAsync`
（[ChatClientAgent.cs](../src/AgentHarness.Core/Agent/ChatClientAgent.cs#L300-L302)），但检查点失败只发
`WarningEvent` 后继续执行工具（同文件 `CheckpointAsync`，约 900 行）。语义是「best-effort」而不是
「persist-before-execute」。这是一个可配置的产品取舍，见 §5.3。

### 1.3 审批与中断：中心闸门 + 中断原因归属

- 审批中心闸门在 `approval/gate.py`：yolo/off 旁路（631-635 行）、智能审批 deny 与 denial breaker
  （1060-1089 行）、人类 grant 只接受合法选项且对 smart-denied 限单次（1136-1159 行）。
- 中断 `interrupt()`（`agent/interrupt_control.py:275-382`）区分 soft/hard、记录
  `_tool_interrupt_reason`（用户 Stop / 新消息 / 系统看门狗 / 关机），把信号传播到 tool workers
  （368 行）和**所有子智能体**（369-379 行），并用 generation claim 防止已恢复的 turn 被迟到的
  abort 误杀（286-292、336-343 行）。
- 重定向 `redirect()` 只取消当前 model request；工具执行中降级为 `steer()`，
  不直接杀工具（441-505 行）。

**对本系统的启示**：本系统有会话级 `CancelRun` 与取消令牌，但没有「取消来源」分类，
也不会把父运行取消传播到后台子任务（`docs/agent-full-chain-analysis.md` R20/R21 已登记）。

### 1.4 压缩：head/tail 保护 + 先剪工具结果 + 唯一允许的缓存破坏

- `ContextCompressor.compress`（`agent/context_compressor.py:4818-4931`）的算法是：
  **先剪旧 tool-result 正文（不调模型）→ 选边界 → 保护 head 与 token 预算内的 tail →
  生成结构化摘要 → 清理孤立的 tool 对**。docstring 明确 `force` 会清失败冷却并绕过可行性检查。
- `agent/AGENTS.md:55-92`：system prompt 在会话生命周期内**字节稳定**；唯一允许的上下文突变是压缩；
  运行中注入只能走 user 消息或 tool 结果。压缩还会做 lease/fence/snapshot 校验，
  避免压缩已变化的历史（`agent/conversation_compression.py:3916-3967`）。

**对本系统的启示**：本系统压缩策略已有目标钳制与工具结果优先，但 v1 的 R17/R18 仍在：
可能以 assistant 开头、跨轮摘要可能被当作旧消息移除、预览截断可能切断代理对。

### 1.5 子智能体、技能与 MCP

- 子智能体 `agent/subagents/spawn.py:415` `_run_single_child`，深度由
  `_delegate_depth` 与 `delegation.max_spawn_depth` 决定（251-275 行）；父中断会传播给子智能体
  （`interrupt_control.py:369-379`）。已知耦合：工具表是进程级全局，spawn 时保存/恢复
  `_last_resolved_tool_names`（`agent/AGENTS.md:73-75`）。
- 技能/MCP 走「窄核心 + 边缘能力」：新增能力优先 CLI+skill、服务门控工具或插件；
  每个模型工具都在每次请求中下发，因此新增核心工具门槛很高（`AGENTS.md` 根文件「What Hermes Is」）。
- 技能斜杠命令以 user 消息注入，子目录 `AGENTS.md` 提示追加到 tool 结果，且都做截断
  （`agent/AGENTS.md:58-63`）。

### 1.6 持久化

`persistence/AGENTS.md` 把「契约」与「SQLite 实现」分离：`persistence/core/` + 能力目录只放
Protocol/记录/错误分类；`persistence/sqlite/` 才 import 驱动；契约测试在
`tests/contracts/<area>/` 对 SQLite 与内存参考实现各跑一遍；schema 变更必须用上一版本库做
read-only/read-write 双开验证。这比本系统「一个 `IAgentSessionStore` + 三个实现」更严格，
但本系统已有 `IAgentSessionStore` 抽象与 SQLite/文件/内存三实现，差距主要在**共享契约测试**。

---

## 2. deepseek-harness 机制拆解（TypeScript，全插件 Cordis）

### 2.1 一切皆插件与能力缝

`docs/architecture.md:7-12`：没有特权 core，模型适配器、工具注册表、会话日志、agent loop
本身都是可替换插件；注册是 `ctx.effect()`，卸载即回滚。能力缝 = Service Definition /
Provider / Consumer 三角（`docs/architecture.md:136-143`），新能力落点表在 144-170 行。

### 2.2 turn / step 事件时序

`docs/architecture.md:79-122` 给出稳定时序：

```text
turn/start → agent/pre-step → step/start → agent/request → llm/stream
  → tool/call* → tools/pre-execute → tools/execute → tools/post-execute → tool/result*
  → step/end → agent/turn-stopping → turn/end
```

- `step` = 一次模型请求 + 它调用的工具；`turn` = 0..N 个 step（同文件 81 行）。
- 失败 step 必须补写缺失的 `tool/result`（120 行）。
- 请求/重试由 loop 拥有；重试保留同一份 assembly 与 ToolStep（112-116 行）。

### 2.3 工具管道与取消语义

- `packages/core/tools/src/pipeline.ts:305-348`：`prepare()` 先做调用方取消检查、`tools/pre-execute`
  瀑布、审批 ask、monotonic guards；拒绝也走 `post-result`，保证**每次调用都有且只有一个模型可见结果**。
- 取消按「工具体是否已开始」区分 `ABORTED` / `ABORTED_BEFORE_DISPATCH`
  （`pipeline.ts:358-366`）；注释明确 **“Cancellation never abandons the body: a started promise
  reaches quiescence before its outcome becomes ABORTED”**（369-377 行）。
- dispatch 阶段在调用方取消时把**成功结果**替换为 ABORTED，但工具自身错误保持原样
  （`pipeline.ts:421-450`）。
- 参数校验在定义期快照 schema、执行前 `validateArgs`（`packages/core/tools/src/schema.ts:475-585`）。
- 工具结果类型是判别式联合：`ToolExecutionResult`、`PreToolDecision`、`PostToolDecision`
  （`packages/core/tools/src/contracts.ts:369-485`）。

### 2.4 会话日志：model-visible means logged

- `docs/subsystems/session.md:5`：Session 是 append-only typed event log，
  LLM 历史由 `deriveMessages()` **推导**，不单独存储；回放是同一事件流的再推导。
- `docs/architecture.md:124-132`：模型看到的每个请求都必须能从日志重建；
  新增模型可见输入必须新增 session event；工具变更通过 tool history 提供声明。
- 持久化层做代际迁移：只新增 version-named successor，不移动/覆盖/删除已提交代；
  JSONL v0/v1... + zstd；打开旧库先 decode 再沿相邻迁移链升级
  （`docs/architecture.md:128`）。

### 2.5 压缩：阈值/保留比例、区域事务、溢出恢复

`packages/compaction/compaction-basic/README.md` 的关键机制：

- 触发阈值 `floor(min(W × 0.8, W − O − 65536))`，保留最近 16% 逐字内容；
  支持 per-model `modelPolicies`（64-80 行）。
- 压缩区域必须**保留 tool-call/result 配对**，且**排除初始 system 消息**（123 行）。
- 先跑可选 `tool-result-pruner`（无模型调用），再决定是否需要摘要（96-99 行）。
- 摘要请求**逐字节复用** system prompt、上次请求 tools 与被遮蔽区域消息，从而命中 provider 前缀缓存
  （110-118、223-227 行）。
- 区域事务：`compaction/start` → 生成摘要 → 再校验 → `compaction/summary` + replacement →
  `compaction/end`；摘要必须比被替换区域小（shrink 校验），否则失败（129-137 行）。
- 上下文溢出 `CONTEXT_WINDOW_EXCEEDED` 触发**最大平衡头部缩减 + 一次重试**（123 行；229-243 行限制）。

### 2.6 子智能体、技能/MCP、沙箱与 spill

- 子智能体统一激活 API：创建谱系、运行时所有权、通信属于 subagent tree；
  取消在 publication 前由 caller 持有，之后通过 `dispose()` 精确寻址（`docs/subsystems/subagent.md:3-8`、
  类型定义中的 `SubagentActivation`）。
- 沙箱是独立能力缝：`SandboxMode` 只管文件效果（read-only / workspace-write /
  danger-full-access），执行完整性用 `full` / `partial` 如实上报；Linux bwrap/Landlock、
  macOS Seatbelt、Windows ACL restricted token 都是 provider（`docs/subsystems/sandbox.md:7-20`）。
- spill 是独立能力缝：把调用方提供的全文持久化，返回模型可见 locator + 检索提示；
  工具结果策略决定 preview/spill，存储逐字保存（`docs/subsystems/spill.md:3-10`）。
  这是本系统「超长工具结果直接截断」最明显的差距。

---

## 3. 逐项对比（本系统 at `0d79c9d`）

图例：✓ 已有 / ◐ 部分 / ✗ 缺失。只列本轮新增或需要重新判定的维度。

| # | 维度 | hermes | dsh | 本系统 | 判定 | 证据 |
|---|---|---|---|---|---|---|
| 1 | 迭代上限后的收尾 | ✓ grace call | ✓ loop 拥有重试/收尾 | ✗ 硬停 | **缺失** | `ChatClientAgent.cs:235` 只有 `Iterations < MaxIterations` |
| 2 | 墙钟预算 80% 提示 | ✓ 写 tool 尾部 | ◐ 由 goal/turn-stopping 承担 | ✗ 只在 100% 停 | **缺失** | `IsRunBudgetExceeded` 只判断 `elapsed >= budget` |
| 3 | 模型侧上下文溢出恢复 | ✓ provider-proven overflow recovery | ✓ 最大平衡头缩减 + 重试 | ✗ 直接抛给宿主 | **本轮已补** | `TryRecoverFromContextOverflowAsync` |
| 4 | 压缩保留跨轮摘要 | ✓ head 保护 + summary | ✓ 摘要事件 + checkpoint | ◐ 旧摘要可能被当旧消息移除 | **本轮已补** | `Compaction.cs:357` |
| 5 | 压缩轮次边界 | ✓ 保护 head/tail | ✓ 保留 tool 配对、排除初始 system | ◐ 可能 assistant 开头 | **本轮已补** | `RemoveOldest` 的 `preserveTurnBoundary` |
| 6 | 压缩强制/收缩校验 | ✓ `force` 清冷却 | ✓ shrink 校验 | ◐ 只有预算触发 | **本轮已补** | `CompactionPreferences.Force` |
| 7 | 安全截断（代理对） | ◐ 多处 head+tail 截断 | ✓ 统一 bounds | ◐ 压缩/后台/事件预览仍有 `[..n]` | **本轮已补** | `TextTruncation` 复用 |
| 8 | 工具参数 schema | ◐ 工具内自校验 | ✓ 定义期快照 + 运行期校验 | ◐ 反射绑定抛 `ArgumentException` | 部分 | `AIFunctionFactory.InvokeCore` |
| 9 | persist-before-execute | ✓ 写库失败即中止 | ✓ tool/call 先落日志 | ◐ 检查点失败继续执行 | 部分（取舍） | `CheckpointAsync` |
| 10 | 取消原因分类 | ✓ user/steer/watchdog/shutdown | ✓ ABORTED / BEFORE_DISPATCH | ◐ 只有 `cancelled` | 部分 | `Program.cs:779-783` |
| 11 | 父取消传播到子任务 | ✓ | ✓ activation dispose | ✗ 不传播 | 缺失（取舍） | `BackgroundAgents.SpawnAsync` 只链 `_disposeCts` |
| 12 | 技能脚本参数 | ✓ CLI/skill 边界 | ✓ 工具参数校验 | ◐ 按空白切分 | **本轮已补** | `SkillScriptRunner.ParseArguments` |
| 13 | 超长工具结果 spill | ◐ 截断 | ✓ spill seam | ✗ 直接截断 | 缺失（本轮不做） | `ToolResultProjectionMiddleware` |
| 14 | 稳定 system head / prompt cache | ✓ 字节稳定 | ✓ 压缩后重建 head | ◐ 每次 run 重建 | 部分（取舍） | `PrepareAsync` 合并 provider 指令 |
| 15 | 存储契约测试 | ✓ 双后端契约 | ✓ 多后端 + 迁移链 | ◐ 单测覆盖局部 | 部分 | `tests/AgentHarness.Core.Tests` |
| 16 | 运行时可观测 | ✓ 预算/中断原因 | ✓ 事件矩阵 + telemetry | ◐ 缺 attempt/overflow/forced | **本轮已补** | `AgentEvents.cs` 新字段 |

### 3.1 本轮不重复的 v1 已落地项

工具状态机 + 错误码、7 段工具中间件、`IToolSandbox` 进程沙箱、事件溯源 `ah_session_events` +
快照回放、审批作用域规则、回滚截断、后台任务持久化、反问归属。以上仍以 v1 文档与代码为准。

---

## 4. 差距分级与优先级

### P0 必须（正确性/可用性，默认行为可验证）

| 差距 | 为什么必须 | 本轮处理 |
|---|---|---|
| 上下文溢出无恢复 | 真实模型在长会话/大工具结果下会直接返回 400，用户看到整轮失败；dsh/hermes 都有恢复路径 | **已实施**：识别稳定标记 → 先剪工具结果 → 强制压缩 → 只重试一次；无法识别/无法缩减时保留原异常 |
| 压缩后历史可能以 assistant/tool 开头 | 部分 Provider 直接拒绝；v1 R17 未闭环 | **已实施**：移除后强制回到 user 边界；工具调用/结果成对移除 |
| 跨轮摘要被当作旧消息移除 | 多轮压缩会遗忘更早目标，压缩越压越“失忆” | **已实施**：读取并并入摘要请求；失败时保留旧摘要 |
| 迭代上限硬停无收尾 | 模型在最后一次工具调用后直接断掉，用户拿不到结论 | **已实施**：唯一一次 grace call，且清空工具表 |

### P1 应该（质量/可维护性，低风险）

| 差距 | 处理 |
|---|---|
| 压缩/后台/事件预览的 `[..n]` 截断可能切断代理对 | **已实施**：统一 `TextTruncation` |
| 技能脚本参数不能传含空格/引号的参数 | **已实施**：JSON 数组 + shell 风格引号/转义 |
| 运行观测缺 attempt/grace/forced/overflow 计数 | **已实施**：事件字段与 SSE/会话事件同步 |
| 存储三实现缺共享契约测试 | 建议下一轮：把 `IAgentSessionStore` 的 save/load/list/delete/损坏 JSON 语义抽成契约测试，SQLite/File/InMemory 各跑一遍（对齐 hermes `tests/contracts`） |
| 取消来源未分类 | 建议下一轮：`RunCancelledEvent(reason=user|disconnect|shutdown|timeout|child)`，并写入会话事件 |

### P2 可选（需要产品取舍或较大投入）

| 差距 | 选项与影响 |
|---|---|
| 超长工具结果 spill | 选项 A：继续截断（零成本，丢信息）；选项 B：写工作区 `.harness/spill/` 并返回 locator（模型可用 `read_file` 取回，需清理/配额/脱敏）；选项 C：只在 MCP/命令工具启用 spill。建议先做 B 的最小实现并默认关闭 |
| 稳定 system head / prompt cache | 选项 A：保持现状（动态 todo/记忆/repo map 进 system，跨轮缓存易失效）；选项 B：会话创建时冻结 system，动态上下文改为 user 消息（对齐 hermes/dsh，但改变模型可见结构，需要 prompt 快照回归） |
| 后台子任务随父取消 | 选项 A：保持独立（长任务不被父断流误杀）；选项 B：`backgroundAgents.cancelWithParent=true` 默认关闭。建议 B |
| 强制 persist-before-execute | 选项 A：保持 best-effort（可用性优先）；选项 B：`sessions.failRunOnCheckpointError=true`，写库失败即中止工具执行（安全优先）。建议 B，默认关闭 |
| 容器/OS 级沙箱 | 默认进程沙箱只能防路径逃逸/环境泄漏/命令拼接；强隔离需容器、bubblewrap、Windows Job Object。保持 `IToolSandbox` 可替换即可，不在本轮做 |

---

## 5. 本轮落地清单（与代码对应）

| # | 改动 | 位置 | 类型 | 回归 |
|---|---|---|---|---|
| 1 | 上下文溢出识别 | `src/AgentHarness.Core/Agent/ContextOverflowDetector.cs` | 新增 | 英文/中文/内层异常/非溢出 |
| 2 | 非流式 + 流式恢复；流式只在零输出时重试 | `ChatClientAgent.cs:270-285`、`:400-430` | 韧性 | `HarnessV2Tests.OverflowRecovery_*` |
| 3 | 强制压缩（先剪工具结果，再按半预算移除） | `ChatClientAgent.cs:1198`；`Compaction.cs` `Force` | 压缩 | `ForceCompaction_*` |
| 4 | 压缩轮次边界 + 工具配对 + 旧摘要合并 + shrink 校验 | `Compaction.cs:240-344`、`:427-560` | 正确性 | `SlidingCompaction_*`、`SummarizeCompaction_*` |
| 5 | 迭代上限后唯一收尾调用（清空工具） | `ChatClientAgent.cs:1081`、`:236-247`、`:346-357` | 预算 | `GraceCall_*` |
| 6 | 技能参数 JSON/引号/转义解析 | `AgentSkillsProvider.cs:432` | 质量 | `SkillArguments_*` |
| 7 | 安全截断 | `Compaction.cs`、`BackgroundAgents.cs:552-559`、`SessionEventSink.cs:114` | 质量 | `ToolResultCompaction_DoesNotSplitSurrogatePair`、`BackgroundResult_*` |
| 8 | 观测字段 | `AgentEvents.cs`（Attempt/GraceCall/Forced/OverflowRecovered/Compactions）、`ApprovalBroker.cs`、`SessionEventSink.cs` | 可观测 | 事件/SSE 断言 |
| 9 | Force 目标同时受「当前 token / 2」约束 | `Compaction.cs:359` | 正确性 | 溢出恢复端到端 |
| 10 | `ContextWindowCompactionStrategy` 透传 `Force`（否则强制压缩被包装器吞掉） | `Compaction.cs:169` | 正确性 | `ContextWindowCompaction_PropagatesForceToInnerStrategy` |
| 11 | 服务端取消时 SSE 仍输出 `cancelled` 终态（写出只跟随客户端断开） | `Program.cs:706` | 可观测/取消语义 | 边界 B01 连续 3 次 |

### 5.1 明确不做

- 不重写 `AIAgent` / `AgentEvent` / `ChatMessage` / `SessionEntry` 契约；
- 不改数据库 schema（本轮没有新表/新列）；
- 不改前端交互（新 SSE 字段是追加，旧前端忽略）；
- 不做 spill、容器沙箱、system head 冻结、父取消传播（列入 §4 P2）。

---

## 6. 验证设计（三轮功能 + 三轮边界 + 再次比对）

### 6.1 三轮功能（每轮都必须全绿，失败修复后从该轮起点重跑）

| 轮次 | 覆盖 |
|---|---|
| F1 | 对话主循环、流式/非流式、grace call、运行预算 |
| F2 | 工具调用/审批/拒绝/超时、技能加载与脚本、MCP stdio/HTTP |
| F3 | 子智能体、事件恢复/重启回放、压缩（含强制/摘要保护）、沙箱 |

### 6.2 三轮边界（同轮内按顺序执行）

| 轮次 | 覆盖 |
|---|---|
| B1 | 并发会话/并行工具批次、取消与断流 |
| B2 | 事件重放、损坏事件、回滚后继续追加 |
| B3 | 超大输入/超大工具结果、配置边界（极小预算、0 预算、关闭压缩） |

### 6.3 再次比对验证（已完成）

同一组场景在优化前 `0d79c9d`（5171）与优化后 HEAD（5172）各跑一次，使用
`scripts/compare_harness_v2.py` + OpenAI 兼容 stub（`scripts/stub_model.py`）。
原始数据：[v2-before.json](validation/v2-before.json)、[v2-after.json](validation/v2-after.json)。

| 场景 | 优化前 | 优化后 | 结论 |
|---|---|---|---|
| 上下文溢出（长历史 + 模型返回 400 `context_length_exceeded`） | `run_start → warning → compaction(context_budget 11091→7814) → model_request → error`，模型请求 1 次，整轮失败 | `run_start → … → model_request → warning → compaction(context_overflow **forced** 7809→3433) → model_request(attempt=2) → delta → run_complete`，请求 2 次，成功 | 从「整轮失败」变为「压缩后恢复」 |
| 迭代上限 = 1（工具调用后） | 模型请求 1 次，无最终回答 | 模型请求 2 次，第二次 `graceCall=true`，最终回答 `GRACE_FINAL` | 不再出现「只有工具结果、没有结论」 |
| 压缩结构（只差一条长 user 就低于预算） | 移除 1 条，历史首条 = **assistant** | 移除 2 条，历史首条 = **user** | 修复 assistant 开头，满足轮次边界 |
| 小预算 12 轮（功能轮 C14） | 目标 1000，运行完成 | 目标 1000，运行完成，无抖动 | 无回归 |

界面证据：登录页 [v2-login.png](screenshots/v2-login.png)、对话与工具时间线
[v2-chat-tool.png](screenshots/v2-chat-tool.png)、智能体配置 [v2-agent-config.png](screenshots/v2-agent-config.png)。

### 6.4 最终验证结果

| 套件 | 结果 |
|---|---|
| 构建 `dotnet build AgentHarness.sln` | **0 警告 / 0 错误** |
| 单元测试 | **59/59** |
| 离线全链路 `--self-test` | **115/115** |
| 全链路 E2E `e2e_full_chain.py` | **46/46** |
| 功能轮 1/2/3 `e2e_optimization_rounds.py` | **14/14、10/10、28/28** |
| 边界轮 1/2/3 `e2e_boundary_rounds.py` | **3/3、3/3、3/3** |
| 取消终态稳定性（B01 连续 3 次） | **3/3** |

### 6.5 未验证/限制（不计入通过）

1. 真实模型密钥（OpenAI/DeepSeek）未在本次 CI 中使用；溢出恢复使用 OpenAI 兼容 stub 验证。
2. 第三方远程 MCP 未接入；仅验证仓库内置 stdio 与本地 HTTP MCP。
3. OS 级隔离（容器/bubblewrap/Job Object）未验证；默认仍是进程级沙箱。
4. 单条超大 user 消息导致溢出时，压缩无法再缩小（无可移除历史）；当前会明确返回原错误。
5. `MinRetainedMessages` 仍是硬下限，保留消息自身超预算时实际 token 会高于预算。

---

## 7. 复现命令

```bash
# 构建（要求 0 警告 0 错误）
dotnet build AgentHarness.sln -v q --nologo

# 单元/契约测试（本轮从 46 增至 59）
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj -v q --nologo

# 离线全链路自测（115 项）
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli --no-build -- --self-test

# 在线 Web（生产端口 5170）
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Web --no-build
python3 scripts/e2e_full_chain.py --base http://localhost:5170
python3 scripts/e2e_optimization_rounds.py --round 1
python3 scripts/e2e_optimization_rounds.py --round 2
python3 scripts/e2e_optimization_rounds.py --round 3
python3 scripts/e2e_boundary_rounds.py --round 1 --db /tmp/harness-e2e-v3.db
python3 scripts/e2e_boundary_rounds.py --round 2 --db /tmp/harness-e2e-v3.db
python3 scripts/e2e_boundary_rounds.py --round 3 --db /tmp/harness-e2e-v3.db

# 优化前/后同基准（需 stub 模型 + 两个 Web 实例）
python3 scripts/stub_model.py &
python3 scripts/compare_harness_v2.py --base http://localhost:5171 --label before
python3 scripts/compare_harness_v2.py --base http://localhost:5172 --label after
```

---

## 8. 需要产品确认的问题（建议提问方向）

1. **溢出恢复的默认行为**：识别到 `context_length_exceeded` 就自动压缩并重试一次，
   是否接受多一次模型调用与一次摘要调用？是否需要在 UI 上显式提示「已自动压缩」？
2. **grace call 的默认开关**：达到迭代上限后追加一次无工具收尾请求，是否所有档案默认开启？
   对成本敏感场景是否要按档案关闭？
3. **压缩摘要的合并策略**：跨轮摘要由摘要模型合并（现状，依赖模型遵循 prompt），
   还是系统强制字符串拼接旧摘要（更可靠但体积更大）？
4. **persist-before-execute**：检查点失败时，安全优先（中止本轮）还是可用性优先（继续执行）？
   是否提供 `sessions.failRunOnCheckpointError` 让部署方选择？
5. **spill 的边界**：超长工具结果是否允许落盘到工作区？是否需要 TTL、配额与敏感信息脱敏？
6. **后台任务所有权**：父会话取消/断流时，后台任务应继续（现状）还是随父取消？
7. **system head 稳定性**：是否接受把动态 todo/记忆/repo map 从 system 改为 user 消息，
   以换取跨轮 prompt cache 命中？
8. **沙箱强度**：生产是否需要容器/OS 级隔离？如果需要，目标平台与运维约束是什么？

---

## 9. 参考位置索引

### hermes-agent

- `agent/AGENTS.md:21-46`（阶段拆分）、`:55-75`（消息/缓存不变量）、`:77-92`（压缩）
- `agent/conversation_loop.py:139-171`（80% wrap-up）、`:1747-1803`（主循环）
- `agent/iteration_budget.py:26-64`（consume/refund/grace call）
- `agent/turn_tool_round.py:88-169`（校验/去重/persist-before-execute）、`:194-204`（结果写库失败）
- `approval/gate.py:631-635`、`:1060-1089`、`:1136-1159`
- `agent/interrupt_control.py:275-382`（中断原因/子智能体传播）、`:441-505`（redirect/steer）
- `agent/context_compressor.py:4818-4931`（head/tail、先剪工具结果）
- `agent/conversation_compression.py:3916-3967`（lease/fence/snapshot）
- `agent/subagents/spawn.py:251-275`、`:415`
- `persistence/AGENTS.md`（契约/实现分离、双后端契约测试、迁移双开验证）

### deepseek-harness

- `docs/architecture.md:7-12`（全插件）、`:79-122`（turn/step 时序）、`:124-132`（会话日志）
- `docs/tool-execution-pipeline.md:6-30`（管道与 denied 也有结果）
- `packages/core/tools/src/pipeline.ts:305-348`（prepare/deny/ask）、`:358-407`（quiescence）、`:421-450`（dispatch）
- `packages/core/tools/src/contracts.ts:369-485`（结果/决策类型）
- `packages/core/tools/src/schema.ts:475-585`（定义期 schema 快照/validateArgs）
- `docs/subsystems/session.md:5`（append-only/deriveMessages）
- `packages/compaction/compaction-basic/README.md:64-80`（阈值/保留）、`:96-99`（pruner）、`:110-118`（warm prefix）、`:123`（溢出恢复/配对）、`:129-137`（区域事务/shrink）
- `docs/subsystems/subagent.md:3-8`（activation/所有权/取消）
- `docs/subsystems/sandbox.md:7-20`（模式/执行完整性）
- `docs/subsystems/spill.md:3-10`（spill seam）

### 本系统（优化后）

- `src/AgentHarness.Core/Agent/ChatClientAgent.cs:235`（循环 + grace）、`:345`（流式）、`:1081`（grace 判定）、`:1090`（溢出恢复）、`:1198`（强制压缩）
- `src/AgentHarness.Core/Agent/Compaction.cs:240`（摘要策略）、`:357`（读旧摘要）、`:397`（剪工具结果）、`:427`（轮次边界）
- `src/AgentHarness.Core/Agent/ContextOverflowDetector.cs`
- `src/AgentHarness.Core/Skills/AgentSkillsProvider.cs:432`（参数解析）
- `src/AgentHarness.Abstractions/Agent/AgentEvents.cs`（Attempt/GraceCall/Forced/OverflowRecovered/Compactions）
- `src/AgentHarness.Web/ApprovalBroker.cs`、`SessionEventSink.cs`（SSE/事件字段）
- `tests/AgentHarness.Core.Tests/HarnessV2Tests.cs`（本轮 13 项回归）

## 10. 第四轮实施：五项运行期风险的闭环（2026-12-19，起点 HEAD `8d00f46`）

本轮只做上一轮结论中「高置信、低风险、可回滚」的五项，不做容器/OS 级隔离；
开源对照结论沿用第 2-8 节，这里只记录「机制 → 本系统落地」的映射与取舍。

| # | 差距（开源常见做法） | 本系统落地 | 兼容/回滚 |
| --- | --- | --- | --- |
| 1 | 工具执行前先把含 tool_calls 的助手消息持久化；落盘失败不产生副作用（deepseek-harness 的 checkpoint 前置、hermes-agent 的 tool-call 事务式落盘） | `ChatClientAgent.PersistBeforeToolExecutionAsync`：每批工具前用 `None` 令牌强制落盘；失败则不执行工具、补错误 tool 结果、发 `SessionPersistenceFailedEvent`，终态 `session_persistence_failed` | 新增 `AgentRunOptions.RequirePersistenceBeforeToolExecution`（默认 true），可灰度关闭 |
| 2 | 子智能体生命周期绑定父运行，父取消/断流时级联取消，避免孤儿任务（hermes-agent 的 subagent cancellation propagation） | `BackgroundAgentManager.CancelByParentAsync(owner, reason)`；任务落库 `cancelled` + `CancelReason=parent_cancel`；Web 取消收尾统一调用；`DisposeAsync` 标记 `server_shutdown` | 纯追加 API；未取消时行为不变 |
| 3 | 取消原因分类（user / timeout / disconnect / parent / shutdown）进入终态事件 | `RunTerminationReasons` 契约；`SessionEntry.CancelRun(reason)`、断流显式 `disconnect`、停机 `CancelAllRuns(server_shutdown)`；SSE 与 `run_completed` 追加 `reason/terminationReason/succeeded` | 旧字段（`cancelled` 事件名、`timedOut`、`iterations`）不变 |
| 4 | 超长工具结果 offload 到文件，模型看预览 + 引用（deepseek-harness 的 large tool output offloading） | `ToolResultSpillStore`：阈值触发、预览 + `spillId`、`read_tool_result` 分段读取、单条/总量/数量/过期上限、标识与路径双重校验 | 小结果原样；未启用或落盘失败退回原内存截断 |
| 5 | 稳定 system 前缀 + 动态上下文后置，配合 provider 前缀缓存 | `SystemPromptComposer` + `AIContextProvider.IsStableContext`；`SystemPromptEvent` 输出 `prefixHash/prefixChanged`；可选 `prompt_cache_key` | `systemPrompt.stableHead=false` 退回旧顺序 |

### 10.1 仍然保留的取舍（未做）

1. 容器 / OS 级隔离、网络命名空间与资源限额（需要基础设施配合，超出本轮范围）；
2. 模型侧原生 prompt cache 的命中率统计（只提供前缀哈希与是否变化，不解析 provider 计费字段）；
3. spill 内容的二次加密与跨会话隔离（当前按工作区目录约束，依赖宿主部署权限）；
4. 取消原因在「断流与主动停止同时发生」时的精确归因（当前显式原因优先）。

### 10.2 验证入口

- 单测：`dotnet test tests/AgentHarness.Core.Tests`（新增 `HarnessV3Tests` 13 项）；
- HTTP 功能/边界：`python3 scripts/e2e_harness_v3.py --round 1|2|3`；
- 回归：`e2e_full_chain.py`、`e2e_optimization_rounds.py --round 1|2|3`、
  `e2e_boundary_rounds.py --round 1|2|3`。
