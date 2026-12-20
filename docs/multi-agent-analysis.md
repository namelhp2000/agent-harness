# 多智能体全链路分析（开源代码级 + 本系统现状）

> 阶段：第一阶段（分析，不写业务代码）
> 基线：AgentHarness `6eaef74991130df58ab9338a70fa1932eb93f375`（main）
> 分析对象与抓取版本：
>
> | 项目 | 版本（HEAD） | 语言/技术栈 | 本地路径（仅分析用，不入库） |
> | --- | --- | --- | --- |
> | microsoft/agent-framework | `4374a948c3248d01a9a6632a09f44e24dafea583` | .NET + Workflows | `/workspace/oss/agent-framework` |
> | NousResearch/hermes-agent | `1a58f0916756f0d91688f363e3fba24e8f45ae8e` | Python | `/workspace/oss/hermes-agent` |
> | deepseek-ai/deepseek-harness | `9e7a0955611d0ce6ad198b8b750cbb90ee1d120b` | TypeScript（Cordis 插件化） | `/workspace/oss/deepseek-harness` |
>
> 说明：本文所有结论都来自源码阅读，引用格式为 `相对仓库根路径:行号`。README 只用于定位，不作为论据。

---

## 0. 结论先行（设计输入）

1. **三套开源实现没有一套把“多智能体”做成独立于主运行时之外的第二套 Agent 系统。**
   - agent-framework 把 Agent 绑定成 Workflow 的 Executor，复用同一套 Agent/Session/消息协议（`dotnet/src/Microsoft.Agents.AI.Workflows/AIAgentBinding.cs`、`AIAgentHostOptions.cs:35-66`）。
   - hermes-agent 的 `delegate_task` 直接构造子 `AIAgent`，继承父级的 provider/模型/toolset/审批策略，只是换一份新对话（`agent/subagents/spawn.py:1-12`、`agent/subagents/child-agent.ts` 同构思想在 `deepseek-harness/packages/subagent/subagent/src/child-agent.ts`）。
   - deepseek-harness 的 Team 建立在既有 subagent 树与 Session 日志之上，任务板只是根 Session 的**投影**（`packages/team/agent-team/src/index.ts:45-88`、`projection.ts:201-214`）。

   → 本系统必须复用 `WebHostState.AgentRuntimeEntry` + `SessionManager` + `ToolInvoker` + `ApprovalBroker` + `ISessionEventStore`，团队编排只做“调度与聚合”，不再造一套 Agent 循环。

2. **三种拓扑的最小公共抽象是“成员 + 任务 + 交接/消息 + 预算 + 终止条件”。**
   - 顺序/并行：agent-framework 用 Executor 边与 fan-out/fan-in（`ConcurrentWorkflowBuilder.cs:80-92`）。
   - 监督者：Magentic 用“任务账本 + 进度账本 + 重规划”（`MagenticProgressLedger.cs:17-30`、`Specialized/Magentic/MagenticOrchestrator.cs:276-330`）。
   - 交接：Handoff 用工具调用 `handoff_to_<agent>` 表达控制权转移，并有循环/自动轮次上限（`HandoffWorkflowBuilder.cs:40-67`、`Specialized/HandoffState.cs:5-10`）。
   - 群聊/辩论：共享历史 + 选择下一位发言者 + 最大轮次（`GroupChatManager.cs:45-95`）。
   - 任务分解与黑板：hermes 的 Kanban Swarm（规划根 + 并行 worker + verifier + synthesizer，黑板是根任务的结构化评论）与 decompose（LLM 产出 DAG，parents 表示依赖）（`hermes_cli/kanban_swarm.py:1-40`、`hermes_cli/kanban_decompose.py:33-75`）。
   - 共享任务板：deepseek 用 revision + CAS + 依赖图校验 + 写入范围告警（`task-board.ts:118-233`、`task-graph.ts:26-69`、`task-view.ts:12-60`）。

3. **上下文隔离的默认值必须“只给任务简报 + 显式产物”，共享必须显式。**
   - hermes 子智能体是 fresh conversation，父会话只看到委派调用与摘要（`agent/subagents/spawn.py:1-12`）。
   - deepseek 支持 `fresh | fork`，fork 通过持久化 parent 日志偏移恢复，而不是把父会话对象直接塞给子级（`packages/subagent/subagent/src/manager.ts:387-416`、`child-agent.ts:92-102`）。
   - agent-framework 的顺序编排可选择“只传上一位输出”（`SequentialWorkflowBuilder.cs:44-60`）。
   - 本系统现有 background agent 已经是“独立子会话 + prompt 自包含”（`BackgroundAgents.cs:1083-1090`），可直接沿用并显式化产物传递。

4. **生命周期与恢复的关键不是“重启后继续跑”，而是“可判定地恢复或明确失败”。**
   - hermes 用 `resumable_subagents` 持久化 + `auto_resume` 分类重试；无法恢复时给 `unknown/stopped/superseded` 明确状态（`agent/subagents/resumable.py:1-15`、`agent/subagents/auto_resume.py:57-118`、`background.py:270-365`）。
   - deepseek 对 Team 任务使用“先 append 后 flush，flush 未确认则要求读取后再重试”的持久化语义（`journal.ts:57-75`）。
   - agent-framework 用 CheckpointManager 做超步检查点（`CheckpointManager.cs:50-95`、`MagenticOrchestrator.cs:385-412`）。
   - 本系统已有租约 + 心跳 + “过期回收为 interrupted，绝不重复执行”（`BackgroundAgents.cs:807-846`、`BackgroundTaskRepository.cs:146-171`），这是恢复语义的正确基础。

5. **安全边界必须“子级永不多于父级”，并在执行点强制。**
   - hermes 计算子 toolset 时与父级取交集，并硬编码子级禁用工具（`agent/subagents/toolsets.py:14-23`、`85-157`）；子 agent 默认自动拒绝危险命令（`agent/subagents/config.py:31-45`）。
   - deepseek 子级继承权限预设与审批，但 `maxDepth` 在 provider 能力不足时“挂载即失败”，不做静默降级（`packages/subagent/tool-subagent/src/index.ts:164-175`）。
   - 本系统的工具管道已在执行点做审批/策略（`ToolInvoker.cs:38-60`、`116-125`），团队层只需把“成员声明 ∩ 父级权限”注入到每个子运行的 `AgentRunOptions`，不能只在前端隐藏。

6. **可观测性应统一为“运行树 + 逐 Agent 事件流”，而不是只发一张汇总卡片。**
   - deepseek 把 Team 状态作为 Session 投影下发给客户端（`types.ts:96-107`、`projection.ts:201-214`）。
   - hermes 为每个子任务保留 live log 与进度事件（`agent/subagents/live_log.py:1-15`、`progress.py:321-432`）。
   - 本系统已有稳定的 SSE 事件契约（`ApprovalBroker.cs:324-519`），团队运行应在其上增加 `team_*`/`run_*`/`handoff` 命名空间，旧事件保持不变。

---

## 1. microsoft/agent-framework：把多智能体建模为工作流

### 1.1 总体结构

- Agent 通过 `BindAsExecutor` 成为工作流执行器；`AIAgentHostOptions` 决定消息如何转发、其他 Agent 的消息是否改写成 user 角色（`dotnet/src/Microsoft.Agents.AI.Workflows/AIAgentHostOptions.cs:35-66`）。
- 所有编排 Builder 继承 `OrchestrationBuilderBase`，共享名称/输出标记语义（`OrchestrationBuilderBase.cs:14-80`）。
- 工作流执行是超步（super-step）模型，事件包括 `SuperStepStartedEvent`/`SuperStepCompletedEvent`（`SuperStepStartedEvent.cs`、`SuperStepCompletedEvent.cs`），并带执行状态 `RunStatus`（`RunStatus.cs`）。
- 可选检查点：`CheckpointManager` 默认内存，可切 JSON/文件存储（`CheckpointManager.cs:23-70`、`Checkpointing/FileSystemJsonCheckpointStore.cs`）。

### 1.2 编排拓扑

| 拓扑 | 实现 | 关键语义 | 限制/取舍 |
| --- | --- | --- | --- |
| 顺序 | `SequentialWorkflowBuilder` | 前一个 Agent 输出作为后一个输入；默认累积整段对话，可切“只传上一位输出”（`:44-60`） | 线性、无分支；失败即中断（除非外层重试） |
| 并行 | `ConcurrentWorkflowBuilder` | `AddFanOutEdge` 广播，每 Agent 累积，`ConcurrentEndExecutor` 归并；可自定义 aggregator（`:50-92`） | 全量广播，无预算感知；结果归并是消息级 |
| 群聊 | `GroupChatWorkflowBuilder` + `GroupChatManager` | Host 持有规范对话并向所有参与者广播；Manager 选择下一位、过滤广播、判定终止；默认最大 40 轮（`GroupChatManager.cs:45-95`） | 共享历史容易膨胀；选择策略依赖实现 |
| 交接 | `HandoffWorkflowBuilder` | 每个可交接目标暴露 `handoff_to_<id>` 工具；`HandoffState` 携带 `RequestedHandoffTargetAgentId`；支持 return-to-previous、自治续跑与轮次上限（`:47-67`、`Specialized/HandoffState.cs:5-10`、`Specialized/HandoffAgentExecutor.cs:40-43`） | 工具调用即控制权转移，需要过滤工具消息避免污染上下文（`HandoffToolCallFilteringBehavior.cs:8-30`） |
| 监督者 | `MagenticWorkflowBuilder` + `MagenticOrchestrator` | Manager 生成任务账本，每轮进度账本判断 satisfied/in-loop/progress，必要时 reset+replan；有 round/reset/stall 上限（`MagenticWorkflowBuilder.cs:31-84`、`MagenticProgressLedger.cs:17-30`、`MagenticOrchestrator.cs:276-330`） | LLM 管理者的成本与不稳定性；需要计划审批（默认 `RequirePlanSignoff=true`） |

### 1.3 上下文隔离与共享

- 每个 Agent 仍是独立 `AIAgent` 会话；Host 通过 `ReassignOtherAgentsAsUsers` 把其他 Agent 的回复改写为 user 消息，使各自会话可读（`AIAgentHostOptions.cs:44-50`、`GroupChatWorkflowBuilder.cs:45-50`）。
- `ForwardIncomingMessages` 控制是否把入站消息先转发给 Agent（`AIAgentHostOptions.cs:52-66`）；顺序编排用它实现“只传上一位输出”。
- 群聊的 `UpdateHistoryAsync` 允许 Manager 裁剪广播内容，规范对话仍保留在 Host（`GroupChatManager.cs:60-85`）。
- 交接时 `HandoffToolCallFilteringBehavior` 可过滤 handoff 工具调用或所有工具内容，避免下一跳看到内部工具细节（`HandoffToolCallFilteringBehavior.cs:8-30`）。

### 1.4 任务分解与结果聚合

- 分解主要发生在 Magentic：任务账本（task ledger）+ 进度账本（progress ledger），用 LLM 选择下一位发言者并给出指令（`MagenticProgressLedger.cs:17-40`）。
- 聚合：并行编排用 aggregator 把每个 Agent 的消息列表归并（`ConcurrentWorkflowBuilder.cs:50-92`）；顺序编排用终态 aggregator。
- 没有“部分失败”一等语义：异常进入 `ExecutorFailedEvent`，工作流整体失败；需要外层恢复/检查点。

### 1.5 子智能体生命周期

- Agent 作为 Executor 由运行时创建/释放；`StatefulExecutor` 管理每个 Executor 的持久状态（`StatefulExecutor.cs`）。
- 取消通过 `CancellationToken` 贯穿 `TakeTurnAsync`；没有独立的“子运行”数据库表，生命周期由工作流运行对象持有。
- 群聊/交接有轮次上限，避免无限对话（`GroupChatManager.cs:45-50`、`HandoffWorkflowBuilder.cs:63-67`）。

### 1.6 取消/超时/预算

- 取消：标准 `CancellationToken`。
- 超时：没有统一的墙钟预算；由调用方令牌控制。
- 预算：Magentic 的 round/reset/stall；群聊最大轮次；交接自治轮次上限（默认 50，`Specialized/HandoffAgentExecutor.cs:40-43`）。

### 1.7 持久化与恢复

- `CheckpointManager` + `ICheckpointStore`；`ICheckpointingHandle` 允许运行中提交检查点（`Checkpointing/ICheckpointingHandle.cs`、`CheckpointManager.cs:50-95`）。
- 每个有状态 Executor 通过 `OnCheckpointingAsync/OnCheckpointRestoredAsync` 持久化自己的状态（`MagenticOrchestrator.cs:385-412`）。
- 恢复以“会话 + 检查点”为单位，不保证外部副作用幂等；需要工具层自己保证。

### 1.8 事件与可观测性

- 工作流级事件：`WorkflowStarted/Completed/Error`、`SessionStarted/Completed/Error`（`Observability/EventNames.cs:7-15`）。
- 执行级事件：`ExecutorInvokedEvent`、`ExecutorCompletedEvent`、`ExecutorFailedEvent`、`SuperStepStarted/Completed`、`RequestInfoEvent`。
- 支持 OpenTelemetry（`OpenTelemetryWorkflowBuilderExtensions.cs`、`Observability/WorkflowTelemetryContext.cs`）。

### 1.9 权限与工具边界

- 工具审批通过 `AIAgentHostOptions.InterceptUserInputRequests` 把审批请求提升为工作流消息（`AIAgentHostOptions.cs:15-22`）。
- Handoff 只向 Agent 暴露其可交接目标的工具（`HandoffWorkflowBuilder.cs:229-265`）。
- 没有“子级权限不得超过父级”的显式模型；权限继承依赖 Agent 自身配置。

### 1.10 对本系统的可借鉴点

- **正**：把“编排”做成独立于 Agent 循环的调度层；成员仍是普通 Agent；拓扑 Builder 可插拔；事件/检查点分离。
- **正**：handoff 用工具调用表达，天然可审计；需要过滤 handoff 工具消息。
- **负**：全量共享历史与消息级聚合不适合本系统的 token 预算与结构化结果需求。
- **负**：没有部分失败与多实例租约语义，不能直接照搬到 Web 多实例。

---

## 2. NousResearch/hermes-agent：以 `delegate_task` 为核心的子智能体体系

### 2.1 总体结构

- 入口：`agent/subagents/spawn.py`。父 Agent 调 `delegate_task`，构造子 `AIAgent`，子级有独立 `task_id`、独立对话、父级 toolsets 减禁用项、聚焦系统提示（`spawn.py:1-12`）。
- 子运行拆分为多个模块：`child_run.py`（运行与结果）、`background.py`（异步生命周期/恢复）、`resumable.py`（持久化）、`auto_resume.py`（自动续跑）、`registry.py`（活动子级注册/控制）、`results.py`（结果聚合/预算）、`progress.py`（事件与展示）、`live_log.py`（逐子级日志）、`config.py`（限制与策略）、`toolsets.py`（权限边界）。
- 还有上层编排：Kanban Swarm / Decompose，把任务图写进既有 Kanban 内核（`hermes_cli/kanban_swarm.py:1-13`、`kanban_decompose.py:1-13`）。

### 2.2 编排方式

- 原生 `delegate_task` 支持单任务与 batch（并行）；批量结果统一收敛（`spawn.py:24-60` 的导入面、`batch.py:1-40`）。
- 父子角色：`leaf | orchestrator`；orchestrator 才能继续委派，且受 `max_spawn_depth` 约束（`toolsets.py:134-157`、`config.py:197-214`）。
- Kanban Swarm 是“任务图拓扑”：规划根立即完成、并行 worker、verifier 等全部 worker、synthesizer 等 verifier；黑板是根任务的结构化评论（`kanban_swarm.py:1-13`、`24`）。
- Decompose 用 LLM 生成 DAG：`parents` 是同一列表的下标，无 parents 的任务并行；建议 2-6 个任务；assignee 从 profile 名册按描述匹配（`kanban_decompose.py:33-75`）。

### 2.3 上下文隔离与共享

- 子级 fresh conversation；父级只看到委派调用与摘要，不看到子级中间工具调用/推理（`spawn.py:1-12`）。
- `delegation_context.py` 用 `ContextVar` 标记“这是委派子上下文”，并隔离当前 session id 与 delegation id；压缩导致 session id 轮换时 delegation id 保持不变（`agent/delegation_context.py:22-53`）。
- 工作目录默认共享；可选 `worktree_isolation` 给每个子级独立 git worktree，避免并行写冲突（`config.py:162-167`、`subagents/worktree.py`）。
- 子级禁用 `delegate_task/clarify/memory/send_message/cronjob_manage/desktop_project`（非 orchestrator），避免递归、越权交互与共享记忆写入（`toolsets.py:14-23`）。

### 2.4 任务分解与结果聚合

- 分解：LLM 生成任务图（Kanban decompose），或调用方显式给任务列表。
- 聚合：`results.py` 的 `_apply_summary_budget` 按父上下文大小给每个摘要分配字符预算，再截断/落盘（`results.py:244-335`）；`_build_result_entry` 生成结构化结果条目（`child_run.py:753-873`）。
- 支持输出 schema 校验（`child_run.py:639-695`、`subagents/output_schema.py`）。
- 部分失败：每个子任务独立状态；失败条目带 `status/error/duration/tool_trace`，父级仍可汇总（`child_run.py:127-150`、`753-873`）。

### 2.5 子智能体生命周期

- 注册表维护 active/recent 子级；支持暂停新派生、中断、steer（向子级发消息）、列出活动子级（`registry.py:60-107`、`145-240`）。
- 子级运行有 heartbeat：活动指纹变化即续期，冻结则中断（`child_run.py:343-443`）。
- 默认无墙钟超时，只有“无进展”检测；`child_timeout_seconds` 显式开启（`config.py:26-29`、`185-195`）。
- 并发上限默认 10；达到上限时异步派发**直接拒绝**而不是排队，防止模型无界堆积（`config.py:19-24`、`168-178`）。
- 后台任务在共享完成队列上收敛，崩溃恢复走 durable ledger（`background.py:1-12`、`270-365`、`worker_ledger.py:1-103`）。

### 2.6 取消/超时/预算

- 取消：`interrupt_subagent` 向子级发停止信号，注册表保留“stopping/resumable”状态（`registry.py:145-165`、`79-107`）。
- 超时：heartbeat staleness + 可选 inactivity timeout；超时后给 grace window 解绑（`child_run.py:264-325`、`560-590`）。
- 预算：每个 Agent 独立 `IterationBudget`（`agent/iteration_budget.py:26-67`）；父与子预算独立，总迭代可超过父上限。
- 结果预算：按父上下文 token 动态分配摘要字符预算（`results.py:244-335`）。

### 2.7 持久化与恢复

- `resumable_subagents` 一行一个 subagent，记录 `record_start/checkpoint/record_stop`；`pinned` 标记 worktree 保留（`resumable.py:1-15`）。
- 自动续跑按失败原因分类：`AUTO_AT / AUTO_ON_BOOT / ON_FIX / REPAIR_THEN_CONTINUE / HANDOFF`（`resumable.py:30-40`），并有 TTL 与最大保留数（`:44-52`）。
- 恢复不是“假装继续”：无法恢复时明确 `unknown/stopped/superseded`，并在重启提示中报告（`auto_resume.py:57-118`、`background.py:293-365`）。

### 2.8 事件与可观测性

- 逐子级 live log 预创建、可 tail，7 天保留，逐行截断并做凭据脱敏（`live_log.py:1-30`）。
- 进度事件归一化为 `DelegateEvent`，父控制台按批次前缀输出，并支持 tree 行（`progress.py:98-130`、`321-432`）。
- 成本回滚：子级成本汇总到父级（`results.py:415-432`）。

### 2.9 权限与工具边界

- **子级 toolsets = 请求 ∩ 父级可展开集合**；显式把 blocked tools 二次剥离；orchestrator 才重新加回 delegation（`toolsets.py:85-157`）。
- 子级审批：worker 线程不继承 CLI 的交互审批，默认自动拒绝危险命令；`subagent_auto_approve` 才能放行，并写 warning 审计（`config.py:31-45`）。
- 路由（route）只能从父级已持有的 provider/profile 中选，且 cap 若无任何工具则直接拒绝（`routes.py:1-10`、`toolsets.py:159-176`）。

### 2.10 对本系统的可借鉴点

- **正**：子级独立会话 + 父级只读摘要；结果 schema 校验；按父上下文分配摘要预算。
- **正**：并发上限“拒绝而非排队”；heartbeat 检测冻结；恢复失败要有明确终态。
- **正**：toolset 取交集 + 子级禁用工具，是“权限不得放大”的强实现。
- **负**：模块极多、隐式约定多；不能照抄其 10k 行实现，应抽取状态机与预算模型。

---

## 3. deepseek-ai/deepseek-harness：Team = 根 Session 上的共享任务板

### 3.1 总体结构

- `packages/team/agent-team`：Team 服务、任务板、日志事务、投影、任务图校验。
- `packages/team/tool-agent-team`：把任务板暴露为 4 个模型工具 + 团队协作提示。
- 依赖既有 `packages/subagent`（子 Agent 生命周期）与 `dsh-session`（只追加日志/投影）。

### 3.2 编排方式

- 没有独立“编排器进程”：Team Lead 是根 Agent，成员是子 Agent；协作通过共享任务板 + 点对点消息完成（`types.ts:177-188`）。
- 任务状态机：`pending → in_progress → completed`，删除是 tombstone；每次变更 `revision+1`（`types.ts:61-75`、`task-board.ts:141-232`）。
- 动作集合：`claim/release/edit/set_dependencies/complete/reopen/reassign/delete`；权限：owner 或 Lead 才能改，只有 Lead 能 reassign（`task-board.ts:136-221`）。
- 任务图：禁止自依赖、重复依赖、缺失依赖、环；每次候选变更后全图校验（`task-graph.ts:26-69`）。
- 写入范围：advisory，不是锁；只产生重叠告警（`task-view.ts:12-60`）。

### 3.3 上下文隔离与共享

- Team 模式是根 Session 的事件 `team/mode`；Team 状态由根 Session 日志投影（`types.ts:177`、`projection.ts:55-82`）。
- 子 Agent 是 `dsh-subagent` 的 continuable children；Team 服务不再维护自己的成员表（`types.ts:26-40`、`index.ts:62-69`）。
- Team 消息：历史 mailbox 事件 `team/message/queued/delivered`，新实现改用子 Agent inbox（`types.ts:183-188`、`index.ts:34-35`）。
- Team 工具只为“根及其后代且 Team 模式开启”的 Agent 注册；模式关闭即移除（`tool-agent-team/src/index.ts:92-135`）。

### 3.4 任务分解与结果聚合

- 任务分解由 Lead 通过 `team_task_create` 完成；没有内置自动分解器。
- 依赖就绪：`taskReady` 仅在所有 blocker completed 时为 true；就绪不会自动启动 owner（`task-view.ts:20-24`、`tool-agent-team/src/index.ts:27-34`）。
- 结果聚合：任务描述/完成状态即共享状态；没有结构化结果条目，结果靠消息与工作区文件。

### 3.5 子智能体生命周期

- 由 `SubagentManager` 负责：启动、冷恢复、消息投递、执行生命周期（`packages/subagent/subagent/src/manager.ts:1-10`、`145-330`）。
- 容量：`ActivationPool` 在重建前预留槽位，超限抛 `ACTIVATION_LIMIT_REACHED`（`activation.ts:14-38`）。
- 深度：`resolveChildDepth` 用父级持久化深度 +1，超过 `maxDepth` 抛 `DEPTH_EXCEEDED`（`child-agent.ts:26-65`）。
- 取消/排空：`drainDescendants` 中止挂起启动并释放整棵子树（`manager.ts:258-320`）。

### 3.6 取消/超时/预算

- 取消：`AbortSignal` 贯穿创建、消息、任务变更；每个 Team 操作在 append 前检查 `signal`（`task-board.ts:56-60`、`118-124`）。
- 超时：由宿主/提供方控制，Team 层无墙钟预算。
- 预算：`maxTasks`（默认 256）限制非删除任务数（`index.ts:32-52`、`task-board.ts:60-63`）；没有 token/成员/并发预算。

### 3.7 持久化与恢复

- 只追加 Session 日志；任务事件 `team/task` 带 `version:2/teamId/task`（`types.ts:181`）。
- `TeamJournal.transact` 按 Lead Session 串行化读-检查-追加（`journal.ts:39-55`）。
- append 后 flush 失败 → `TEAM_TASK_PERSISTENCE_UNCONFIRMED`，要求先读取再重试，避免“以为失败其实已写入”（`journal.ts:57-75`）。
- 投影失败保留最后一次有效状态并带 `failure`（`projection.ts:104-121`、`175-199`）。

### 3.8 事件与可观测性

- `TeamProjection` 下发 `enabled/tasks/failure`（`types.ts:96-107`、`projection.ts:201-214`）。
- 每个任务有 `revision` 与 `ready/writeScopeWarnings`，客户端可做增量刷新。
- 任务变更不产生“唤醒/消息/启动”副作用，避免隐式调度（`tool-agent-team/src/index.ts:27-34`）。

### 3.9 权限与工具边界

- Team 模式只能由根 Session 切换，后代调用报 `TEAM_LEAD_REQUIRED`（`index.ts:111-118`）。
- 任务变更授权在服务端按“Lead / owner”判定，模型不能靠提示词绕过（`task-board.ts:136-140`）。
- 工具注册按 Agent 模式动态增删；模式读取失败且是 `UNAUTHORIZED` 时按关闭处理（`tool-agent-team/src/index.ts:107-129`）。
- 子级权限继承自 `dsh-subagent` 的权限预设；Team 层不放大。

### 3.10 对本系统的可借鉴点

- **正**：共享任务板用 revision/CAS + DAG 校验 + 明确授权，适合“监督者 + 任务分解”。
- **正**：Team 状态作为根运行的事件/投影，不引入第二套持久化。
- **正**：持久化未确认要有独立错误码，不能静默成功。
- **负**：没有 token/墙钟/成员数预算，也没有结构化产物与部分失败语义；本系统需要补齐。

---

## 4. 本系统现状（AgentHarness）关键链路

### 4.1 Agent 运行时与配置绑定

- `WebHostState.AgentRuntimeEntry` 持有 `ResolvedProfile / IChatClient / HarnessRuntime / Fingerprint`（`src/AgentHarness.Web/WebHostState.cs:29-69`）。
- `GetEntry/HasEntry` 是运行入口；未知档案可回退默认（`WebHostState.cs:744-758`），但 `/api/chat` 会先校验 `HasEntry` 拒绝静默回退（`src/AgentHarness.Web/Program.cs:895-902`）。
- 配置热重载重建运行时；运行中会话/后台任务会让配置挂起（`WebHostState.cs:525-660`、`680-742`）。
- 智能体档案已有工具/技能/MCP 白名单 JSON（`src/AgentHarness.Data/Entities.cs:84-94`），运行时按档案裁剪。

### 4.2 会话与事件溯源

- `SessionEntry`：`Gate` 串行整轮运行，`StateGate` 短临界区，`BeginRun/EndRun/CancelRun` 管理取消（`src/AgentHarness.Web/SessionManager.cs:12-150`）。
- `GetOrCreateAsync` 可从存储加载或新建会话（`SessionManager.cs:227-242`）；`SaveAsync` 落 payload + 事件（`:303-318`）。
- 事件类型与回放：`SessionEventTypes`（`src/AgentHarness.Core/Sessions/SessionEvents.cs:19-51`）、`SessionEventProjector`（`:179-303`）；事件表追加式、序号单调、幂等键（`:93-133`）。
- 事件存储 `SqlSugarSessionEventStore`（`src/AgentHarness.Data/SqlSugarSessionEventStore.cs`）。

### 4.3 工具管道与审批

- `ToolInvoker` 固定管道：校验 → 策略 → 审批 → 快照/hook → 沙箱 → 执行 → 投影（`src/AgentHarness.Core/Tools/ToolInvoker.cs:38-60`、`116-125`）。
- 审批由 `IToolApprovalPolicy` 注入到 `AgentRunOptions.ApprovalPolicy`（`Program.cs:1028-1045`、`BackgroundAgents.cs:736-746`）。
- `ApprovalBroker` 同时负责审批规则、超时与 SSE 审批卡片（`src/AgentHarness.Web/ApprovalBroker.cs`）。
- 后台子代理已有“派生工具 + 状态/结果/取消工具”的 Provider（`BackgroundAgents.cs:1033-1184`）。

### 4.4 后台子智能体（现有“多智能体”雏形）

- 选项：并发、超时、每会话任务数、保留数、最大深度、审批模式、允许档案（`BackgroundAgents.cs:42-72`）。
- 派生：prompt 1-20000 字符、深度检查、允许档案检查、每会话活跃上限、先落 queued（`:336-414`）。
- 执行：独立子会话、独立 `AgentRunOptions`、事件只回警告（`:693-804`）。
- 租约：条件 UPDATE 认领、心跳续租、失效即停止（`:417-451`、`807-846`；`BackgroundTaskRepository.cs:63-124`）。
- 取消传播：父运行取消 → `CancelByParentAsync` 取消该会话所有未结束后台任务（`BackgroundAgents.cs:636-671`；`Program.cs:1113-1133`）。
- 恢复：启动回收过期租约标记 `interrupted`，不重复执行（`BackgroundAgents.cs:284-303`、`BackgroundTaskRepository.cs:142-171`）。
- 结果：截断到 `MaxResultChars`（`BackgroundAgents.cs:773`、`956-963`）。

### 4.5 SSE 契约

- 事件映射稳定：`run_start/model_request/delta/tool_start/tool_end/approval_required/approval_decided/user_input_*/compaction/run_complete`（`ApprovalBroker.cs:324-519`）。
- 写出器 5 秒心跳、批量 flush、断流回调（`ApprovalBroker.cs:523-598`）。
- `/api/chat` 用会话 Gate + 跨实例租约，先占闸门再读会话（`Program.cs:796-813`、`928-995`）。

### 4.6 RBAC 与菜单

- 默认拒绝：未登记权限码的 `/api` 直接 403（`src/AgentHarness.Web/RbacMiddleware.cs:86-117`）。
- 配置接口按方法/路径映射权限码，例如 agents（`RbacMiddleware.cs:220-255`）、tools（`:289-309`）、mcp（`:311-347`）、skills（`:349-387`）。
- 菜单即权限：`CoreMenuSeed` 定义目录/页面/按钮（`src/AgentHarness.Hosting/Seed/Seeds/CoreSeeds.cs:18-120`），`MenuCatalog` 装配（`src/AgentHarness.Hosting/Security/MenuCatalog.cs:56-130`）。
- 内置角色 admin/operator/viewer 的权限集合在 `CoreRoleSeed`（`CoreSeeds.cs:234-380`）。

### 4.7 数据与迁移

- `HarnessDatabase.SchemaVersion = 24`（`src/AgentHarness.Data/HarnessDatabase.cs:27`）。
- 启动 `CodeFirst.InitTables(...)` 注册全部实体（`:159-194`），并做按版本回填（`:199-240`）。
- 现有后台任务表 `ah_background_tasks` 含租约/心跳/Attempt（`src/AgentHarness.Data/Entities.cs:450-510`）。

### 4.8 前端

- 路由完全由后端菜单树生成（`frontend/src/router.ts:1-45`），页面组件按 `currentPage.component` 分发（`frontend/src/App.vue:2608-2627`）。
- 配置中心风格、分页、权限按钮、主题变量分别在 `ConfigCenter.vue`、`ListPager.vue`、`PermissionButton.vue`、`styles.css`。
- SSE 由 `fetch('/api/chat')` + reader 解析（`App.vue:1930-1990`）。

---

## 5. 对照矩阵：可复用 / 冲突 / 差距 / 取舍

| 维度 | 本系统现状 | 开源最佳实践 | 判定 |
| --- | --- | --- | --- |
| Agent 运行时 | `AgentRuntimeEntry` + `HarnessRuntime.Agent` | 三套都复用主 Agent | **复用**；团队不新建 Agent 循环 |
| 上下文隔离 | 后台子代理独立会话 + 自包含 prompt | hermes fresh/fork；agent-framework 只传上一位 | **复用并显式化**：默认 fresh，仅传简报+产物引用 |
| 共享状态 | 会话 payload + 事件表 | deepseek 根 Session 投影；hermes 黑板 | **复用事件/投影**；团队任务与运行树落库，运行事件也写会话事件 |
| 编排拓扑 | 仅后台单层派生 | 顺序/并行/监督/交接/群聊 | **新增可插拔策略**；先 sequential/parallel/supervisor+handoff，预留 group_chat/debate |
| 任务分解 | 无 | Magentic 账本；hermes DAG | **新增任务/依赖模型**，但 MVP 由团队定义与监督者动态生成，不内置 LLM 分解器 |
| 结果聚合 | 单个结果字符串 | schema + 部分失败 + 预算 | **新增结构化 `AgentRunResult` + 聚合结果 + 部分失败** |
| 生命周期 | Gate/取消/租约/心跳 | 租约、drain、resume | **复用租约**；新增 TeamRun 状态机与取消树 |
| 预算 | 并发/超时/深度/结果字符 | 迭代/token/墙钟/成员数 | **新增团队预算**：深度、成员数、并发、token、墙钟；子运行继承并收敛 |
| 持久化/恢复 | 后台任务租约回收 interrupted | 检查点/可恢复/未知态 | **复用“回收为 interrupted”**；TeamRun 明确 `interrupted/failed`，不假装续跑 |
| 可观测性 | 稳定 SSE + 事件表 | 运行树、逐 Agent 流、live log | **新增 `team_*`/`handoff`/`agent_run_*` 事件**，旧事件不变 |
| 权限 | 档案工具/MCP/技能白名单 + 审批 | 子级 ≤ 父级 + 默认拒绝 | **新增团队级工具/技能/MCP 声明，计算交集注入子运行**；审批仍走 `ApprovalBroker` |
| RBAC | 默认拒绝 + 菜单即权限 | — | **沿用**：新增 `teams.*` 权限码与菜单页面 |
| 多实例 | 会话租约 + 后台任务租约 | deepseek 日志串行；hermes ledger | **TeamRun 租约**；认领者执行，非认领者只读 |

### 5.1 主要冲突点与取舍

1. **“共享历史” vs “上下文隔离”**
   - 开源群聊/顺序默认共享历史；本系统 token 预算敏感、且有压缩/事件回放。
   - 取舍：默认隔离；需要共享时只共享“任务简报 + 显式产物摘要”，不共享父会话全文。群聊扩展点保留“共享黑板”，而不是共享完整消息历史。

2. **“Team 作为独立实体” vs “Team 作为会话投影”**
   - deepseek 把 Team 绑在根 Session 上，简单但难以跨会话复用团队定义、难做 CRUD/审计。
   - 取舍：本系统采用**持久化 Team 定义 + TeamRun 运行实例**；运行事件仍写会话事件表，保持可回放。Team 是配置实体，TeamRun 是运行实体。

3. **“LLM 监督者自由规划” vs “可验证的确定性”**
   - Magentic 的 LLM 管理者很强但不可预测、成本高。
   - 取舍：监督者只做“选择下一位成员 + 生成简报”，成员与拓扑由团队定义约束；所有选择写 `handoff` 事件，可审计、可重放；失败可回退到顺序策略。

4. **“重启后继续” vs “至多一次副作用”**
   - 开源检查点可恢复工作流，但外部副作用未必幂等。
   - 取舍：本系统沿用后台任务的“租约过期 → interrupted”，不自动重放工具副作用；TeamRun 恢复只恢复“未开始的子任务”，已开始的一律标记 interrupted 并由用户显式重试。

5. **“群聊/辩论”**
   - 本轮不实现完整群聊，但抽象上保留：`ITeamStrategy` + `TeamMessage` + `MaxRounds`；后续可加 `group_chat`/`debate` 策略而不改运行模型。

---

## 6. 设计约束（进入第二阶段）

1. 团队定义必须引用现有 `AgentProfile`，不复制 Agent 配置；成员只声明角色、顺序/权重、工具/技能/MCP 覆盖（只能收窄）。
2. 每个子运行独立 `AgentSession`，默认只接收 `TaskBrief`（目标、约束、输入产物引用、期望输出 schema）。
3. 运行树：`TeamRun → AgentRun → Handoff/Message → Artifact`；每个节点有稳定 ID、状态、时间、预算用量、错误码。
4. 取消是树形传播；父取消/超时/预算耗尽必须传播到所有子运行，并写终止原因。
5. 事件契约新增命名空间，不复用/不改名旧事件；SSE 按 `runId` 过滤，支持逐 Agent 流。
6. 所有委派/交接/工具审批写审计；RBAC 默认拒绝；跨团队访问拒绝。
7. 旧库可升级：新增表 + schema 版本 + 幂等回填；不修改旧表语义。
8. 构建 0 警告 0 错误；单测覆盖状态机、预算、环检测、权限交集、部分失败聚合。

---

## 7. 分析结论的落地对照（实现后回填）

| 开源结论 | 本系统落地 | 证据 |
| --- | --- | --- |
| 工作流/团队需要显式拓扑与预算（agent-framework） | `TeamDefinition` + 三种策略 + MaxMembers/Concurrency/Depth/Tokens/WallClock/Handoffs | `TeamModels.cs`、`TeamValidation.cs` |
| 子智能体独立上下文，只回传结构化结果（hermes-agent） | 每成员独立 `AgentSession`，只注入 `BuildBrief`（目标+显式输入+前序结果摘要） | `TeamMemberAgentExecutor.cs`、`TeamOrchestrator.BuildBrief` |
| 共享任务板能减少结果丢失，但不能共享完整历史（deepseek-harness） | TeamRun→AgentRun→Handoff→Artifact 落库；不共享父会话全文 | `TeamEntities.cs`、`TeamRunRepository.cs` |
| 取消/超时/预算必须树形传播 | `TeamRunControl` CTS 树 + 墙钟/token/交接记账 + 暂停只阻止新成员 | `TeamBudget.cs`、五轮报告 R3 |
| 恢复必须明确“至多一次副作用” | 租约 + 心跳 + 周期回收；已开始子运行 `interrupted`，不重放 | `TeamRunManager.ReaperLoopAsync`、R3 进程级 |
| 事件与可观测性是核心 | 里程碑事件落库、SSE 带 `id` 可续传、逐 Agent delta、工具/审批/交接事件 | `TeamApi.StreamEventsAsync`、R1 事件契约 |
| 权限与工具边界不能放大 | 成员工具/技能/MCP 只能声明为 Agent 能力的子集；执行期再次拒绝 | `TeamValidation.ValidateCapabilities`、`TeamToolBoundaryPolicy`、R4 |
| 群聊/辩论可作为策略扩展 | `ITeamStrategy` + `TeamStrategyRegistry` 预留，未实现 | `TeamOrchestrator.cs`、设计文档第 13 节 |

验证与限制详见 `docs/multi-agent-five-round-report.md`；设计偏差与取舍详见 `docs/multi-agent-design.md` 第 12-13 节。
