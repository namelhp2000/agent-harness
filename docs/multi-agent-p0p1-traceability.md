# 多智能体 P0/P1 缺口与实现追溯表（v3）

日期：2026-12-20  
分支：`feature/multi-agent`  
基线：`2416d43420fe2517b869973f4fcb18428cbd61a4`  
复核方式：逐项读代码 + 真实 HTTP/SSE + 双实例 + Playwright；不照抄旧报告。

## 0. 统计

| 类别 | 数量 | 说明 |
| --- | --- | --- |
| P0 已落实 | 3 | 群聊/辩论、嵌套团队、检查点恢复 |
| P1 已落实 | 3 | handoff 强化、跨实例里程碑事件、种子工具收窄 |
| P1 部分（明确取舍） | 2 | 类型化状态、可观测性指标导出 |
| P2 未实现（明确取舍） | 1 | 团队级 ACL |
| P0/P1 未落实 | 0 | 本轮复核未发现“文档说做了但代码/运行没接通”的 P0/P1 项 |

本轮复核发现并修复的映射缺口：

1. 群聊/辩论 `MaxRounds=0` 仍可保存（应 1-20）→ 校验收紧，API 400。
2. 取消与编排器收尾竞态：运行已取消但 cancel 返回 409 → 改为先原子写终态再取消令牌，返回 200。
3. 交接状态只落库/发事件，监控 UI 只显示 from→to → 增加状态标签与“含上下文包”标记。
4. 取消后日志误报“等待回收器写入 interrupted” → 已取消场景改为 info，不再误导。

## 1. P0/P1 逐项追溯

### P0-1 群聊 / 辩论

| 维度 | 内容 |
| --- | --- |
| 缺口 ID / 来源 | P0-1；`multi-agent-benchmark-v2.md` §1.5、§2；`multi-agent-design.md` §15.2 |
| 设计决策 | 有界轮次 1-20；群聊按 `SortOrder` 轮转；辩论前两成员交替、评审收尾；终止标记只匹配末行；连续 2 次无效发言熔断为 `partial`；每轮写检查点 |
| 数据模型/迁移 | `TeamDefinition.MaxRounds`（`TeamModels.cs:133`）、`TeamBudgetSnapshot.MaxRounds`（`:171-181`）、`AgentTeamEntity.MaxRounds`（`TeamEntities.cs:59`）；schema v26 由 CodeFirst 加列，旧行默认 3 |
| API/校验 | `TeamValidation.Validate` 校验 0-20，且群聊/辩论必须 1-20（`TeamValidation.cs:95-102`）；`TeamUpsertRequest.MaxRounds`、DTO 回显（`TeamContracts.cs:272/351`） |
| 运行时路径 | `GroupChatTeamStrategy`（`TeamOrchestrator.cs:1249`）、`DebateTeamStrategy`（`:1414`）；每轮 `RunMemberAsync` 受 token/墙钟/取消约束 |
| 事件/SSE | `team_run_start`（maxRounds/sides/judge）、`team_message`、`team_message_invalid`、`team_checkpoint`、`run_complete` |
| UI 入口 | 设计器策略下拉含群聊/辩论、`最大轮次`（`TeamCenter.vue:1002`）；监控时间线展示逐轮发言（`:595`） |
| 权限/审计 | `teams.run`；审计 run/cancel；发言不额外提权，仍走成员工具边界 |
| 种子 | 无群聊/辩论种子（不自动运行；避免演示时无界消耗） |
| 测试用例 | 单测 `GroupChat_TerminatesOnMarkerWithinBoundedRounds`、`GroupChat_StopsAfterTwoInvalidSpeeches`、`Debate_AlternatesSidesThenJudgeSummarizes`、`Validation_RequiresBoundedRoundsForGroupChatAndDebate`；HTTP R1.10/R4.m7-9、R2.01-11 |
| 证据 | 20 轮 groupchat/2 成员运行 completed，Agent 数 ≤4；辩论 `pro→con→judge` 全部落库；`MaxRounds=0/21` 返回 400，20 返回 201；截图 `multi-agent-v2-monitor-light.png` |
| 状态 | **已落实** |

### P0-2 嵌套团队

| 维度 | 内容 |
| --- | --- |
| 缺口 ID / 来源 | P0-2；矩阵 §1.1/§1.9/§2；设计 §15.3 |
| 设计决策 | 成员 `agentId` 与 `teamId` 二选一；定义期 DFS 检测团队环/自引用/重复委派/超深；运行期再校验 `MaxDepth`；子团队独立 TeamRun，父取消链、剩余 token 封顶、usage 回传 |
| 数据模型/迁移 | `TeamMemberDefinition.TeamId`（`TeamModels.cs:83`）、`AgentTeamMemberEntity.NestedTeamId`（`TeamEntities.cs:92-93`）、`TeamRunEntity.ParentRunId/Depth`（`:187-195`）；v26 CodeFirst 加列 |
| API/校验 | `TeamValidation.Validate` 二选一与深度；`ValidateNestedGraph`（`TeamValidation.cs:233`）；`ValidateBeforeRun(team, depth)`；`TeamApi.ValidateNestedAsync` 保存/启动前加载团队图 |
| 运行时路径 | `TeamMemberAgentExecutor.ExecuteNestedAsync`（`TeamMemberAgentExecutor.cs:46-80`）；`TeamRunManager.RunNestedAsync`（`TeamRunManager.cs:663`）；子运行独立租约与终态 |
| 事件/SSE | `team_nested_start`、`team_nested_complete`（带 `childRunId`）、子运行自己的 `team_run_*` |
| UI 入口 | 设计器成员“嵌套团队”选择（`TeamCenter.vue:1024`）；监控时间线嵌套开始/完成（`:601-605`） |
| 权限/审计 | 子运行继承 owner；`teams.run` 仍校验；父取消传播 |
| 种子 | 三套种子不使用嵌套（保持演示简单） |
| 测试用例 | 单测 `NestedGraph_DetectsCycleDuplicateAndDepth`；HTTP R1.12/13/14/15、R3.01-07、R2.m3-m10 |
| 证据 | 父子运行均 completed；子运行 `parentRunId`/`depth=1`/2 成员；团队环保存 400；`MaxDepth=0` 保存 400；子预算 `maxTokens=100`（父剩余）；父取消后子运行 `cancelled` |
| 状态 | **已落实** |

### P0-3 检查点与恢复

| 维度 | 内容 |
| --- | --- |
| 缺口 ID / 来源 | P0-3；矩阵 §1.9/§2；设计 §15.4 |
| 设计决策 | 成员结束写检查点；群聊/辩论每轮写；租约过期有检查点自动重新排队，无检查点保持 `interrupted`；损坏检查点明确 `failed`；已完成成员不重跑 |
| 数据模型/迁移 | `TeamCheckpointEntity` / `ah_team_run_checkpoints`（`TeamEntities.cs:390-391`）；`TeamRunEntity.ResumeFromCheckpoint`（`:190-191`）；schema v26 建表，旧库/新库均验证 |
| API/校验 | `POST /api/team-runs/{id}/recover`（`TeamApi.cs:449`）；仅 interrupted 可恢复，否则 409；`GET` 详情返回 `hasCheckpoint`（`TeamContracts.cs:496`） |
| 运行时路径 | `TeamExecutionContext.TryCheckpointAsync`（`TeamOrchestrator.cs:192`，成员结束 `:377`）；`RepositoryCheckpointSink`；`ExecuteClaimedAsync` 反序列化并传 `RestoredResults`（`TeamRunManager.cs:451-540`）；`ReclaimExpiredAsync` 分流（`TeamRunRepository.cs:129`） |
| 事件/SSE | `team_checkpoint`、`team_run_recovered`、`run_complete`；事件落库可回放 |
| UI 入口 | 监控“从检查点恢复”按钮（`TeamCenter.vue:1131-1133`）；时间线显示“从检查点恢复运行” |
| 权限/审计 | `teams.run`；recover 记 run 事件；不接受跨用户 |
| 种子 | 无专用种子；种子运行同样写检查点 |
| 测试用例 | 单测恢复/跳过已完成成员；HTTP R3.09-R3.21、R3.m1-m6、UI.16/17 |
| 证据 | SIGKILL 5170 后 5171 自动恢复，`fast` 成员 AgentRun 计数=1；无检查点运行保持 `interrupted` 且 recover 409；重复 recover 409；UI 点击恢复成功且入口消失 |
| 状态 | **已落实** |

### P1-4 handoff 协议强化

| 维度 | 内容 |
| --- | --- |
| 缺口 ID / 来源 | P1-4；矩阵 §1.7/§2；设计 §15.5 |
| 设计决策 | `Pending→Accepted→Completed/Rejected`；自交/监督者回流/重复目标/同对 >3 次/载荷 >16000 拒绝；brief >8000 截断并记事件；目标失败/取消置 Rejected |
| 数据模型/迁移 | `TeamHandoff` 增 `PayloadJson`；`ah_team_handoffs.PayloadJson` 由 CodeFirst 加列；`TeamHandoffStatus` 枚举 |
| API/校验 | 团队详情返回 `handoffs[].status/payloadJson`（`TeamContracts.cs:563-592`）；API 不做客户端状态写入，全部由编排器推进 |
| 运行时路径 | `RegisterHandoffAsync`（`TeamOrchestrator.cs:385-465`）、`AcceptHandoffAsync`（`:468`）、`CompleteHandoffAsync`（`:486`）；Supervisor 在 worker 结果后按 completed/rejected 收尾（`:1122-1145`） |
| 事件/SSE | `handoff` 事件带 `status`、`hasPayload`；错误码 `handoff_self`/`handoff_duplicate_target`/`handoff_loop`/`handoff_payload_too_large`/`team_handoff_truncated` |
| UI 入口 | 监控“交接”列表显示状态标签与“含上下文包”（`TeamCenter.vue:1169-1176`、`:720`） |
| 权限/审计 | 每次委派留痕；不绕过工具边界 |
| 种子 | `demo-supervisor` 覆盖正常交接 |
| 测试用例 | 单测 `Handoff_LoopIsRejectedByPairGuard`、`Handoff_PayloadAndBriefLimitsAreEnforced`；HTTP R4.05-R4.08、R4.m5/m6、UI.18 |
| 证据 | 监督者运行 completed，交接 2 次无自交；失败 worker 运行交接状态 `rejected`；超大 payload 拒绝、超长 brief 截断；UI 显示状态标签 |
| 状态 | **已落实** |

### P1-5 跨实例里程碑事件

| 维度 | 内容 |
| --- | --- |
| 缺口 ID / 来源 | P1-5；矩阵 §1.11/§2；设计 §15.6 |
| 设计决策 | 里程碑事件全部落库；SSE 先按 `afterSeq` 回放 DB 再接本实例 Hub；逐 token delta 明确不跨实例 |
| 数据模型/迁移 | `ah_team_run_events` 唯一 `(RunId, Seq)`；`TeamRunEventEntity` 显式 `[SugarTable]`（`TeamEntities.cs:381` 附近） |
| API/校验 | `GET /api/team-runs/{id}/events?afterSeq=`（`TeamApi.cs:529` 调用，`StreamEventsAsync:761`） |
| 运行时路径 | `PersistingTeamObserver` 落库 + Hub 广播；`AppendEventAsync` 唯一冲突重试（`TeamRunRepository.cs:333`） |
| 事件/SSE | 所有 `team_*`/`handoff`/`task_complete`；心跳 5s；终态退出 |
| UI 入口 | 时间线回放；刷新后仍可见 |
| 权限/审计 | SSE 与详情同一 `CanAccess`；viewer 只能本人运行 |
| 种子 | 不适用 |
| 测试用例 | HTTP R2.05-08、R4.13/14、R2.06；迁移 R1.m3 |
| 证据 | 5171 可回放 5170 运行事件；`afterSeq` 续传无重复；事件表在旧库/新库均存在；取消后事件仍可查 |
| 状态 | **已落实（delta 除外，见限制）** |

### P1-6 种子工具收窄

| 维度 | 内容 |
| --- | --- |
| 缺口 ID / 来源 | P1-6；矩阵 §1.14/§2；设计 §14.5、§15.8 |
| 设计决策 | 三套种子成员显式 `toolAllow` 5 个只读工具；旧库只补 `ToolAllowJson IS NULL`，不覆盖用户配置 |
| 数据模型/迁移 | `DemoTeamMemberSeed.ReadOnlyTools`（`TeamSeeds.cs:173`）；`Member()` 写入 ToolAllowJson（`:199`）；`DemoTeamSeedRepair`（`:96-128`）在启动种子后执行 |
| API/校验 | 保存/运行期 `ValidateCapabilities` 子集校验；执行期 `TeamToolBoundaryPolicy` |
| 运行时路径 | `TeamRuntimeFactory` 构建收窄运行时；种子成员实际执行 |
| 事件/SSE | 工具调用 `tool_start/tool_end`；越权在审批阶段拒绝 |
| UI 入口 | 成员能力收窄弹窗；种子团队列表 |
| 权限/审计 | 成员权限不超过 Agent 档案；审批仍生效 |
| 种子 | `demo-supervisor` / `demo-sequential` / `demo-parallel`，9 成员 |
| 测试用例 | `TeamSeedTests`；HTTP R1.05-R1.08、R1.m11-m15 |
| 证据 | 9 个种子成员 ToolAllowJson 均为 5 只读工具；用户自定义 `["now"]` 重启后保留；空值被补齐；demo-sequential 实跑 3 成员 completed，`tool_start` 无写工具 |
| 状态 | **已落实** |

## 2. 部分/未实现项（明确取舍，不计为落实）

| ID | 项 | 状态 | 原因与边界 | 证据 |
| --- | --- | --- | --- | --- |
| P1-PART-1 | 类型化状态 | 部分（设计取舍） | 有强类型运行/成员/交接枚举与结构化结果；无通用强类型消息总线，成员间共享走有界转录/产物 | 矩阵 §1.8；`TeamModels.cs` 枚举 |
| P1-PART-2 | 可观测性 | 部分（设计取舍） | SSE 时间线、运行树、逐 Agent 输出、预算、审计齐全；无 OpenTelemetry/Prometheus 指标导出 | 矩阵 §1.12；`TeamCenter.vue` |
| P2-1 | 团队级 ACL | 未实现（P2） | 复用 RBAC + owner/DataScope；无“某团队仅某些用户可运行” | 矩阵 §1.15；`TeamApi.CanAccess` |

## 3. 复核发现的映射缺口与修复

| 缺口 | 发现方式 | 修复 | 复验 |
| --- | --- | --- | --- |
| `MaxRounds=0` 可保存 | R4.m7 API 返回 201 | `TeamValidation` 对群聊/辩论要求 1-20（`TeamValidation.cs:95-102`） | 0/21 → 400，20 → 201；单测 150 通过 |
| cancel 竞态 409 | R2.m8 取消请求 409，但运行最终 cancelled | `TeamRunManager.CancelAsync` 先条件 UPDATE 终态，再取消令牌（`TeamRunManager.cs:236-244`） | R2.m8 200，R2.m9/10 父/子 cancelled |
| 交接状态 UI 不可见 | UI.18 首次失败，交接行只有 from→to | 交接行加状态标签与“含上下文包”（`TeamCenter.vue:1169-1176`） | UI.18 通过 |
| 取消后日志误报 interrupted | 5170 日志“等待回收器写入 interrupted” | 收尾写入失败时先读当前终态；已 cancelled 记 info（`TeamRunManager.cs:567-581`） | extras 复跑无该误导日志 |

## 4. 五轮复核数据

| 轮次 | 通过/总数 | 内容 |
| --- | --- | --- |
| R1 追溯/种子/迁移/权限 | 22 + 15 | 主套 22；补充 15（v24→v26 升级、重复启动、全新库、种子修复、种子实跑只读） |
| R2 群聊/辩论 + 嵌套 | 13 + 10 | 主套 13；补充 10（子运行、预算封顶、父取消传播） |
| R3 检查点/handoff/kill | 21 + 6 | 主套 21；补充 6（无检查点 interrupted、recover 409） |
| R4 边界/异常 | 17 + 9 | 主套 17；补充 9（handoff rejected、MaxRounds 边界） |
| R5 UI/旧功能/并发 | 9 + 20 | 主套 9；UI 20 |
| **合计** | **120 + 20** | 主套 82/82、补充 40/40、UI 20/20 |

说明：主套与补充脚本分开统计，避免把同一检查重复计数；UI 的 20 项含从检查点恢复与交接状态可见性。

## 5. 限制（不写成通过）

1. 真实 Ollama/厂商模型本轮仍不可用，真实模型调用 0；Mock/慢速桩单独统计。
2. 嵌套真实运行只验证一层；2-4 层仅定义期校验与单测（P0 架构审计阶段已补两层真实运行）。
3. 成员内部副作用不幂等；**已在 P0 架构审计阶段用 RoundStep 修复群聊半轮崩溃重放**（见 §6）。
4. 跨实例逐 token delta 不广播；里程碑与 `afterSeq` 可续传。
5. 无 OpenTelemetry/指标导出；无团队级 ACL（P0 架构审计阶段已补 `/api/team-runs/metrics` 聚合指标，仍未接 OpenTelemetry）。
6. 小时级长稳、跨机共享库、PostgreSQL/MySQL 未验证。

## 6. P0 架构审计复核（2026-12-20，`docs/multi-agent-p0-architecture-audit.md`）

审计结论：**P0 三项在修复后已落实**；修复前存在 7 类架构级缺口，本轮全部修复（子团队检查点续跑保留为限制）。

| 缺口 | 修复 | 复验 |
| --- | --- | --- |
| 群聊/辩论轮内检查点缺失，崩溃后重放整轮 | `TeamCheckpointState.RoundStep` + 每发言后落检查点（`TeamModels.cs:448`、`TeamOrchestrator.cs:1407-1460`） | 恢复后 `team_agent_start`/`team_message` 数量不变 |
| 终止只靠末行标记，重复内容可跑满轮次 | 规范化文本 + 连续重复熔断 + `team_repeat_detected`（`TeamOrchestrator.cs:1265-1277、1424-1440`） | mock 重复输出触发 `partial`，R2 通过 |
| 轮次预算未前置检查、预算截断仍报 completed | 轮次前 `CheckBudget` + `team_round_budget`；截断改报 `budget_exhausted`（`TeamOrchestrator.cs:1352-1374、1516-1530`） | 单测 `GroupChat_StopsAtRoundBudgetBoundary`；R2 预算快照/终态通过 |
| 发言顺序固定、恢复不幂等 | 按轮轮转 + `RoundStep` | 单测 `GroupChat_RotatesSpeakerOrderAcrossRounds` |
| 检查点与事件两次独立写 | `AppendCheckpointAndEventAsync` 单事务（`TeamRunRepository.cs:442-508`） | 事件数=检查点行数（R2） |
| 检查点无保留上限 | 每运行保留 24 条（`TeamRunManager.cs:22`、`TeamRunRepository.cs:510-537`） | 30 成员运行：事件 >24、行 ≤24 |
| 被引用团队可删除/停用、引用方不重校验 | `team_referenced` 保护 + `ValidateReferrersAsync`（`TeamApi.cs:179-190、243-253、667-724`） | 删除 409、停用 400、改图 400 `引用方` |
| 并行嵌套预算各自封顶导致超支 | 预留/释放（`TeamBudget.cs:145-180`、`TeamMemberAgentExecutor.cs:68-102`） | 父 200、两子预算合计 ≤200 |
| `MaxDepth` 可被每层声明绕过 | 深度上限沿链取小（`TeamRunManager.cs:756-762`） | 篡改被引用团队 MaxDepth=0 后运行明确失败 |
| 父恢复与旧子运行重复执行 | `InterruptDescendantsAsync` + `team_descendants_superseded`（`TeamRunRepository.cs:539-575`） | 子运行 interrupted、事件存在 |
| 恢复不校验配置 | `TeamFingerprint` + `config_fingerprint_mismatch`（`TeamModels.cs:480-520`、`TeamRunManager.cs:517-548`） | 篡改指纹 → failed |
| recover 不区分有效租约、拒绝不可观测 | `run_lease_active` 409 + 三类拒绝事件（`TeamApi.cs:521-556`） | R4 通过 |
| 无可观测指标 | `GET /api/team-runs/metrics`（`TeamApi.cs:359-393`） | 恢复/拒绝/预算/交接计数 |
| 子运行无法按父检索 | `parentRunId` 过滤（`TeamRunRepository.cs:29-51`） | R3 子运行可查 |

五轮数据：HTTP/SSE **84/84**、Playwright **14/14**、单测 **159/159**、构建 0 警告 0 错误。

保留限制：

1. 子团队检查点不随父恢复继续：父恢复先终止旧子运行，再重跑该嵌套成员（避免同一子团队并发执行两次）。
2. 跨实例逐 token delta 不在 P0 范围。
