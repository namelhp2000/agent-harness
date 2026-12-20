# 多智能体能力矩阵 v2（开源代码级对照）

> 基线：`feature/multi-agent`，本轮起点 `8e074f384fa1252424a94b3b38d11863cf1437d1`
> 对照对象与抓取版本（本地只读克隆，不入库）：
>
> | 项目 | HEAD | 本地路径 |
> | --- | --- | --- |
> | microsoft/agent-framework | `4374a948c3248d01a9a6632a09f44e24dafea583` | `/workspace/oss/agent-framework` |
> | NousResearch/hermes-agent | `1a58f0916756f0d91688f363e3fba24e8f45ae8e` | `/workspace/oss/hermes-agent` |
> | deepseek-ai/deepseek-harness | `9e7a0955611d0ce6ad198b8b750cbb90ee1d120b` | `/workspace/oss/deepseek-harness` |
>
> 引用格式为“仓库根相对路径:行号”。本矩阵只把源码作为论据，不把 README/文档当作实现证据。

---

## 0. 统计与结论

统计口径：16 个能力项，每项按“代码可执行 + 有测试/运行证据”判定。

| 状态 | 数量 | 说明 |
| --- | --- | --- |
| 已实现 | 13 | 有领域模型、运行路径、API/SSE 与测试或真实 HTTP 证据 |
| 部分实现 | 3 | 类型化状态、跨实例逐 token 事件、团队级 ACL；均有明确边界 |
| 缺失 | 0 | 本轮无“完全没做”的项 |
| 设计取舍 | 4 | 记录在 §3，不伪装成能力 |

本轮新增/强化的高价值能力：

1. **群聊 / 辩论**：有界轮次（1-20）、确定性发言者选择、终止标记、无效发言熔断、轮次检查点。
2. **嵌套团队**：成员可引用另一个 team，`MaxDepth` 在定义期与运行期双重生效，检测团队环/自引用/重复委派，子团队预算被父级剩余 token 封顶并回传用量。
3. **检查点与恢复**：成员边界落检查点；重启后从最近检查点继续；已完成成员不重复执行；无检查点或检查点损坏仍保持 `interrupted`/`failed` 的明确语义。
4. **handoff 强化**：结构化载荷、Pending/Accepted/Completed/Rejected 状态、自交/监督者回流/重复目标/环/载荷大小校验、简报截断。
5. **种子工具收窄**：三套内置团队显式 `toolAllow` 只读工具，避免小模型误触写工具卡审批。
6. **跨实例事件**：里程碑事件全部落库，SSE 以 `afterSeq` 从数据库补放，跨实例可续传；逐 token delta 明确只在本实例内存流转。

---

## 1. 逐项矩阵

### 1.1 团队 / 成员定义

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 用 `Executor` + 工作流 Builder 表达成员，`OrchestrationBuilderBase` 统一命名/输出标记（`dotnet/src/Microsoft.Agents.AI.Workflows/OrchestrationBuilderBase.cs:14-80`）；hermes 的成员是带 role/preset 的子 `AIAgent`（`agent/subagents/spawn.py:5-12`）；deepseek 的 Team 成员挂在根 Session 的 subagent 目录上（`packages/team/agent-team/src/index.ts:45-88`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | `TeamDefinition` / `TeamMemberDefinition`（`src/AgentHarness.Core/MultiAgent/TeamModels.cs:75-160`）；成员只引用 Agent 档案或嵌套团队；持久化 `AgentTeamEntity` / `AgentTeamMemberEntity`（`src/AgentHarness.Data/TeamEntities.cs`）。 |
| 风险 | 成员引用不存在的 Agent 只在保存/运行前校验；运行时 Agent 被禁用会导致该成员失败（已有明确错误）。 |
| 结论 | 复用现有 Agent 档案，不复制模型/密钥；新增 `TeamId` 后成员表达力与 deepseek subagent 目录等价。 |

### 1.2 顺序编排

| 维度 | 内容 |
| --- | --- |
| 开源机制 | `SequentialWorkflowBuilder` 默认累积对话，可切换“只传上一位输出”（`dotnet/src/Microsoft.Agents.AI.Workflows/SequentialWorkflowBuilder.cs:44-60`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | `SequentialTeamStrategy`（`TeamOrchestrator.cs`）；`BuildBrief` 只注入目标、显式输入、前序完成结果摘要（`TeamOrchestrator.cs:BuildBrief`）。 |
| 风险 | 前序结果摘要按 1200 字符截断，长文档需要走产物，而不是靠简报传递。 |
| 结论 | 与 agent-framework 的“只传上一位输出”等价，且默认隔离更强。 |

### 1.3 并行 fan-out / fan-in

| 维度 | 内容 |
| --- | --- |
| 开源机制 | `ConcurrentWorkflowBuilder` 用 `AddFanOutEdge` 广播，`ConcurrentEndExecutor` 归并（`ConcurrentWorkflowBuilder.cs:50-92`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | `ParallelTeamStrategy`：`SemaphoreSlim` 限制 `MaxConcurrency`，`fail_fast` 取消同批其余成员；结果按成员结构化聚合。 |
| 风险 | 并行成员共享同一个预算跟踪器；单个成员 token 无独立上限（团队级上限生效）。 |
| 结论 | 并发上限与取消语义明确；恢复时跳过已完成成员（本轮新增）。 |

### 1.4 监督者 + 交接

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 的 `MagenticOrchestrator` 用任务账本/进度账本与 round/reset/stall 上限（`Specialized/Magentic/MagenticTaskContext.cs:11-16`、`MagenticWorkflowBuilder.cs:52`）；Handoff 用 `handoff_to_<id>` 工具表达控制权转移并限制自治轮次（`HandoffWorkflowBuilder.cs:47-67`、`:307-359`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | `SupervisorTeamStrategy`：每轮监督者输出 JSON 决策；解析失败回退确定性选择；`MaxHandoffs` 硬上限；本轮新增 handoff 接受/拒绝与结构化载荷。 |
| 风险 | 监督者决策依赖模型 JSON 稳定性；已用回退 + `supervisor_decision_invalid` 事件兜底。 |
| 结论 | 比 agent-framework 的 handoff 工具更保守：不把控制权交给模型自由跳转，而由编排器校验目标。 |

### 1.5 群聊 / 辩论

| 维度 | 内容 |
| --- | --- |
| 开源机制 | `GroupChatManager` 维护规范历史、选择下一位发言者并判定终止（`GroupChatManager.cs:16-95`、`RoundRobinGroupChatManager.cs:55-63`、`Specialized/GroupChatHost.cs:56-80`）；Magentic 的 round 上限（`MagenticTaskContext.cs:11-16`）。 |
| 本系统状态 | 已实现（本轮新增） |
| 代码证据 | `GroupChatTeamStrategy`（`TeamOrchestrator.cs:1249`）与 `DebateTeamStrategy`（`TeamOrchestrator.cs:1414`）：`MaxRounds` 上下界 1-20；按 `SortOrder` 轮转；辩论固定两方交替 + 可选评审；终止标记 `[[FINAL]]` / `FINAL:` / “已达成共识” / “结论已明确”；连续两次无效发言熔断为 `partial`；每轮写检查点。 |
| 风险 | 共享转录按 6000 字符裁剪，早期发言会被丢弃；群聊不是“无限自治”，这是刻意取舍。 |
| 结论 | 满足“有界轮次、发言者选择、终止条件、预算与取消”，不做无界循环。 |

### 1.6 上下文隔离与共享

| 维度 | 内容 |
| --- | --- |
| 开源机制 | hermes 子智能体使用 fresh conversation（`agent/subagents/spawn.py:5-12`）；deepseek 支持 fresh/fork，fork 用父日志偏移恢复而非共享对象（`packages/subagent/subagent/src/manager.ts:75-102`、`packages/subagent/subagent/src/child-agent.ts:39-52`）；agent-framework 用 Host 改写其他 Agent 消息（`AIAgentHostOptions.cs:44-66`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | `TeamMemberAgentExecutor` 为每个成员创建独立 `SessionEntry`，只传 `Brief`（`src/AgentHarness.Web/TeamMemberAgentExecutor.cs`）；产物 `ah_team_artifacts` 显式引用（`TeamRunManager.SaveArtifactAsync`）。群聊/辩论共享的是有界转录，不是父会话全文。 |
| 风险 | 成员无法主动读取其他成员会话；需要共享时只能通过显式产物或转录。 |
| 结论 | 默认隔离、共享显式，方向与 hermes/deepseek 一致。 |

### 1.7 委派与 handoff 协议

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 暴露 `handoff_to_*` 工具并用 `HandoffState` 携带目标（`HandoffWorkflowBuilder.cs:47-67`、`:490`、`:607-617`）；hermes 用 `delegate_task` 工具继承父级 provider/toolset/审批（`agent/subagents/spawn.py:1-12`）；deepseek 的任务板用 revision + CAS 拒绝过期写入（`packages/team/agent-team/src/task-board.ts:114-131`）。 |
| 本系统状态 | 已实现（本轮强化） |
| 代码证据 | `RegisterHandoffAsync` / `AcceptHandoffAsync` / `CompleteHandoffAsync`（`TeamOrchestrator.cs:385-505`）：`Pending/Accepted/Completed/Rejected`；自交、监督者回流、重复目标、连续同对 >3 次、载荷 >16000 字符均拒绝；简报 >8000 字符截断并记事件；`handoff` 事件带 status/hasPayload。 |
| 风险 | 拒绝后由监督者回退到未使用成员；若全部用过则提前结束并给出回退摘要。 |
| 结论 | 比纯工具调用式 handoff 多了编排器侧校验，避免模型把任务交给自己或已交接成员。 |

### 1.8 类型化状态

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 以 `Executor` 泛型输入/输出 + `StatefulExecutor` 持久状态（`StatefulExecutor.cs`）；deepseek 任务状态是带 revision 的强类型快照（`packages/team/agent-team/src/types.ts:63-80`）。 |
| 本系统状态 | 部分实现（设计取舍） |
| 代码证据 | `TeamRunStatus` / `TeamAgentStatus` / `TeamHandoffStatus` 强类型枚举；`TeamRunResult` / `TeamAgentResult` 结构化 JSON；但没有 agent-framework 那种“成员间任意强类型消息 Schema”。 |
| 风险 | 成员间新增消息类型需要改 `TeamCheckpointState`/结果模型；当前用 JSON + 显式字段覆盖主要场景。 |
| 结论 | 保留强类型运行状态，不做通用类型化消息总线，避免过度设计。 |

### 1.9 检查点与恢复

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework `CheckpointManager` + `ICheckpointStore`，Executor 回调 `OnCheckpointingAsync/OnCheckpointRestoredAsync`（`CheckpointManager.cs:14-30`、`InProc/InProcessRunnerContext.cs:401-453`）；hermes `resumable_subagents` + `auto_resume` 对可恢复/放弃分类（`agent/subagents/resumable.py:1-11`、`auto_resume.py:1-20`）；deepseek journal 先 append 后 flush，未确认则要求读取后重试（`packages/team/agent-team/src/journal.ts:57-75`）。 |
| 本系统状态 | 已实现（本轮新增） |
| 代码证据 | `TeamCheckpointState` / `ITeamCheckpointSink`（`TeamModels.cs:433-465`）；成员结束即写检查点（`TeamOrchestrator.cs:148-215`）；`ah_team_run_checkpoints`（`TeamEntities.cs`）；租约过期时“有检查点→重新排队，无检查点→interrupted”（`TeamRunRepository.ReclaimExpiredAsync:129`）；`ExecuteClaimedAsync` 加载最近检查点（`TeamRunManager.cs:451-520`）；`POST /api/team-runs/{id}/recover`。 |
| 风险 | 成员内部的外部副作用不保证幂等；恢复以“成员边界”为单位，组内半轮群聊会从轮次起点重跑。检查点损坏时明确失败，不静默重放。 |
| 结论 | 与现有 `interrupted` 语义兼容：没有检查点仍然明确失败；有检查点才自动/手动续跑，已完成成员不重跑。 |

### 1.10 取消 / 超时 / 预算

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 取消依赖 `CancellationToken`，预算主要是 round/reset/stall 与自治轮次（`MagenticTaskContext.cs:11-16`、`HandoffWorkflowBuilder.cs:321`）；hermes 有 `delegation.auto_resume_deadline_minutes` 与 attempt 上限（`auto_resume.py:20-67`）；deepseek 在 provider 无法执行 `maxDepth` 时直接失败（`packages/subagent/tool-subagent/src/index.ts:164-175`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | `TeamBudgetTracker`：成员数/并发/深度启动前校验，token/墙钟/交接运行中单调消耗；`TeamRunControl` 取消树 + 暂停只阻止新成员；`RunMemberAsync` 用链接令牌 + 剩余墙钟。 |
| 风险 | 暂停不强制中断正在执行的成员，恢复后可能超出原墙钟（检查点保留原始 `StartedAt`，续跑仍按原始截止时间）。 |
| 结论 | 取消、超时、预算均有明确终态与事件，不存在无限等待。 |

### 1.11 持久化与事件

| 维度 | 内容 |
| --- | --- |
| 开源机制 | deepseek 把 Team 状态作为 Session 投影下发（`packages/team/agent-team/src/projection.ts:201-214`）；agent-framework 有 Workflow/Executor/SuperStep 事件与 OpenTelemetry（`Observability/EventNames.cs:7-15`）。 |
| 本系统状态 | 已实现（跨实例里程碑可续传；delta 本实例） |
| 代码证据 | `ah_team_run_events` 唯一 `(RunId, Seq)`；`AppendEventAsync` 分配序号并重试唯一冲突（`TeamRunRepository.cs:333-369`）；SSE `GET /api/team-runs/{id}/events?afterSeq=` 先回放数据库再接收本实例实时事件（`TeamApi.StreamEventsAsync:745+`）；`TeamRunHub` 注释明确 delta 只在本实例内存（`TeamRunHub.cs:9-12`）。 |
| 风险 | 逐 token delta 不跨实例；客户端切到另一实例时只能拿到已落库里程碑，这是明确限制。 |
| 结论 | 里程碑事件与 `afterSeq` 跨实例可续传；delta 保持内存级，避免高频写库。 |

### 1.12 可观测性

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 支持 OpenTelemetry 与工作流事件（`OpenTelemetryWorkflowBuilderExtensions.cs`、`Observability/WorkflowTelemetryContext.cs`）；hermes 有子任务 live log 与进度（`agent/subagents/live_log.py:1-15`、`progress.py:321-432`）。 |
| 本系统状态 | 部分实现（设计取舍） |
| 代码证据 | SSE 时间线（`team_agent_start`/`tool_*`/`approval_*`/`handoff`/`team_message`/`team_checkpoint`/`team_nested_*`/`run_complete`）；运行树、逐 Agent 输出、产物、预算条（`frontend/src/components/TeamCenter.vue`）；审计写 `config_change`。 |
| 风险 | 没有 OpenTelemetry/Prometheus 指标导出；跨运行聚合依赖数据库查询。 |
| 结论 | 满足“运行树 + 逐 Agent 事件流”；指标导出留作后续，不与本轮核心能力混淆。 |

### 1.13 人工介入 / 审批

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework 用 `InterceptUserInputRequests` 把审批提升为工作流消息（`AIAgentHostOptions.cs:15-22`）；hermes 子级默认自动拒绝危险命令（`agent/subagents/config.py:31-45`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | 复用 `ApprovalBroker`；`TeamToolBoundaryPolicy` 在审批阶段拒绝未声明工具（`TeamRuntimeFactory.cs:155-177`）；`approval_required`/`approval_decided` 进团队事件。 |
| 风险 | 审批仍由全局审批规则驱动；种子已收窄为只读，减少误触。 |
| 结论 | 子智能体不绕过审批，且权限只会比父级更窄。 |

### 1.14 权限与工具边界

| 维度 | 内容 |
| --- | --- |
| 开源机制 | hermes 子 toolset 与父级取交集并硬编码禁用（`agent/subagents/toolsets.py:39-121`）；deepseek 继承 preset/审批，`maxDepth` 能力不足直接失败（`packages/subagent/tool-subagent/src/index.ts:164-175`）。 |
| 本系统状态 | 已实现 |
| 代码证据 | 成员 `ToolAllow/SkillAllow/McpAllow` 只收窄（`TeamValidation.ValidateCapabilities:278`）；运行时 `ToolFilter` + `TeamToolBoundaryPolicy` 双重收窄（`TeamRuntimeFactory.cs:79-115`）；三套种子显式只读 `toolAllow`（`TeamSeeds.cs:ReadOnlyTools`）。 |
| 风险 | 未声明 `ToolAllow` 的成员继承档案全部有效能力；这是显式设计，不是漏洞。 |
| 结论 | 子级权限不超过父级/成员声明，与 hermes 的交集模型一致。 |

### 1.15 团队级 ACL

| 维度 | 内容 |
| --- | --- |
| 开源机制 | agent-framework/hermes 主要依赖宿主应用权限；deepseek 的 Team 任务板在 Session 作用域内（`packages/team/agent-team/src/index.ts:45-88`）。 |
| 本系统状态 | 部分实现（设计取舍） |
| 代码证据 | RBAC 权限 `teams.view/create/edit/delete/run/cancel`（`RbacMiddleware.cs:211-240`）；运行读取按 owner + `DataScope=all` 判定（`TeamApi.CanSeeAllRuns/CanAccess:624-640`）；viewer 只能看本人发起的运行（已确认保持现状）。 |
| 风险 | 没有“某个团队只允许某些用户运行”的团队级 ACL；同角色用户共享团队定义。 |
| 结论 | 复用系统 RBAC + owner 数据范围；团队级 ACL 留作后续，避免本轮引入新的授权模型。 |

### 1.16 前端监控

| 维度 | 内容 |
| --- | --- |
| 开源机制 | deepseek 把 Team 投影下发给客户端（`projection.ts:201-214`）；hermes 有 live log（`live_log.py:1-15`）。 |
| 本系统状态 | 已实现（本轮扩展） |
| 代码证据 | `TeamCenter.vue`：团队列表/设计器（新策略、嵌套团队、轮次、预算）、运行列表、监控抽屉（运行树/时间线/逐 Agent 输出/预算/暂停/恢复/取消/从检查点恢复）；事件新增 `team_message`/`team_checkpoint`/`team_nested_*`；亮暗与 320/390/1024/1440 在五轮 R5 验证。 |
| 风险 | 嵌套子运行的运行树通过独立 TeamRun 查看，未在主树内联展开（事件里有 `childRunId` 可跳转）。 |
| 结论 | 覆盖核心监控闭环；嵌套运行展示保留为后续 UX 增强。 |

---

## 2. P0/P1 缺口与实现映射

| 缺口 | 优先级 | 本轮处理 | 证据 |
| --- | --- | --- | --- |
| 群聊/辩论 | P0 | 实现有界轮次、确定性发言者、终止标记、无效熔断、轮次检查点 | `GroupChatTeamStrategy`、`DebateTeamStrategy` |
| 嵌套团队 | P0 | 成员 `TeamId`、`MaxDepth` 双阶段校验、环/重复委派检测、子预算封顶 | `TeamValidation.ValidateNestedGraph`、`TeamRunManager.RunNestedAsync` |
| 检查点恢复 | P0 | 成员边界检查点、最近检查点续跑、已完成成员跳过、`recover` API | `TeamCheckpointState`、`ReclaimExpiredAsync`、`RecoverAsync` |
| handoff 强化 | P1 | 结构化载荷、接受/拒绝、大小限制、自交/重复防护 | `RegisterHandoffAsync` / `AcceptHandoffAsync` |
| 跨实例事件 | P1 | 里程碑落库 + `afterSeq` 回放；delta 明确为本实例 | `StreamEventsAsync`、`TeamRunHub` |
| 种子工具收窄 | P1 | 三套种子显式只读 `toolAllow` | `TeamSeeds.ReadOnlyTools` |
| 团队 ACL | P2 | 未实现，保留 RBAC + owner 数据范围 | §1.15 |

---

## 3. 未实现 / 明确限制

1. **逐 token delta 不跨实例**：`team_agent_delta` / `team_agent_reasoning` 只在本实例内存总线；跨实例只能通过 `afterSeq` 拿到已落库里程碑。
2. **成员内部副作用不幂等**：检查点只保证“已完成成员不重跑”；成员执行中途写文件/发请求后崩溃，恢复可能重复该成员。
3. **群聊半轮重跑**：检查点按轮次落库；轮次中途崩溃会从该轮起点重跑，可能重复该轮已发言内容。
4. **团队级 ACL 缺失**：同角色用户共享团队定义；“谁能运行某个团队”仍由 `teams.run` + `DataScope` 决定。
5. **嵌套子运行未在主运行树内联展开**：通过 `team_nested_*` 事件携带 `childRunId`，需要单独查看子运行。
6. **无 OpenTelemetry/指标导出**：可观测性以事件 + 数据库查询为主。

---

## 4. 复现与证据

- 单测：`dotnet test tests/AgentHarness.Core.Tests`（150 通过，含群聊/辩论/恢复/嵌套图/handoff 边界）。
- 追溯复核：`docs/multi-agent-p0p1-traceability.md`（6 个 P0/P1 全部有代码与运行证据；2 个部分项、1 个 P2 明示取舍）。
- 构建：`dotnet build` 0 警告 0 错误；`npm run build` 通过。
- 五轮：`docs/multi-agent-five-round-report.md` §13（本轮五轮记录）。
- 真实模型：Ollama 在本轮环境不可用（无 `/tmp/ollama`、11434 无监听），真实模型轮次使用本地 OpenAI 兼容桩并单独标注；详见五轮报告。
