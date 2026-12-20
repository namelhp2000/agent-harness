# 多智能体设计（AgentHarness · feature/multi-agent）

> 阶段：第二阶段设计基线
> 依赖分析：[multi-agent-analysis.md](multi-agent-analysis.md)
> 原则：**复用现有 Agent 运行时与会话/事件/工具/审批链路，只新增“团队定义 + 编排 + 运行树”三件事。**

---

## 1. 目标与非目标

### 1.1 目标

1. 团队定义可 CRUD：成员引用现有 Agent Profile，声明角色、顺序/权重、工具/技能/MCP 收窄范围。
2. 三种可插拔编排：`sequential`、`parallel`、`supervisor + handoff`；预留 `group_chat/debate` 扩展点。
3. 运行模型：`TeamRun → AgentRun → Handoff/Artifact`，每个子运行独立会话、默认只拿任务简报与显式产物。
4. 生命周期：启动、暂停、恢复、取消；取消树形传播；超时/预算/重试；重启后明确恢复或失败。
5. 安全：子运行权限 ≤ 团队成员声明 ≤ Agent Profile；审批继续生效；委派与交接全量审计。
6. API/SSE：团队 CRUD、运行启动/停止/查询/运行树、逐 Agent 流式输出、handoff/tool/approval/task_complete/run_complete；旧事件零破坏。
7. 前端：团队列表、成员与策略配置、运行监控（树/时间线/逐 Agent 输出/取消/历史）；沿用配置中心风格与主题/响应式/键盘可达。
8. 迁移兼容：新增表 + schema 版本升级；旧库可升级；旧单智能体对话、后台子代理、工具/技能/MCP、通知、分页、主题不受影响。

### 1.2 非目标（本轮明确不做）

- 不做跨进程共享内存消息总线；跨实例以数据库事件表为准。
- 不做 LLM 自动任务分解器（hermes decompose 式）；MVP 的任务拆解由团队定义与监督者简报完成。
- 不做完整群聊/辩论实现，只保留策略接口与事件/消息模型。
- 不做子运行“从中断点继续执行工具”；恢复语义为“未开始的子任务可继续，已开始的标记 interrupted 并明确失败/需重试”。

---

## 2. 目标架构

```
┌────────────────────────────────────────────────────────────────────┐
│ Web 层                                                             │
│  TeamApi (CRUD / run start / cancel / pause / resume / tree / SSE) │
│  TeamRunManager  运行调度、租约、恢复、事件持久化、SSE Hub          │
│  TeamRuntimeFactory  按成员构建收窄运行时（ToolFilter/SkillNames）  │
├────────────────────────────────────────────────────────────────────┤
│ Core 层（可单测，不依赖 Web/DB）                                    │
│  TeamOrchestrator  预算/取消/失败策略/结果聚合                       │
│  ITeamStrategy: Sequential / Parallel / Supervisor(+Handoff)        │
│  ITeamAgentExecutor  由宿主注入：跑一个成员，返回结构化结果          │
├────────────────────────────────────────────────────────────────────┤
│ 复用现有运行时                                                      │
│  WebHostState.AgentRuntimeEntry / HarnessRuntime.Agent              │
│  SessionManager（独立子会话 + Gate + 事件）                          │
│  ToolInvoker（策略/审批/沙箱/结果投影）                              │
│  ApprovalBroker / SseEventSink / ISessionEventStore                  │
├────────────────────────────────────────────────────────────────────┤
│ 数据层（SqlSugar）                                                  │
│  ah_agent_teams / ah_agent_team_members                             │
│  ah_team_runs / ah_team_agent_runs / ah_team_handoffs               │
│  ah_team_artifacts / ah_team_run_events                             │
└────────────────────────────────────────────────────────────────────┘
```

### 2.1 为什么不是“另一套 Agent 运行时”

- Agent 循环、工具管道、审批、压缩、事件已经在 `ChatClientAgent`/`ToolInvoker` 中实现；团队层只决定“谁在什么上下文里跑、结果如何汇总”。
- 子运行仍是 `AIAgent.RunAsync` + `AgentSession`，因此续跑、取消、审批、工具审计、压缩全部继承。
- 团队层新增的是**调度状态机**与**运行树持久化**，不是 Agent 能力复制。

### 2.2 运行主链路

```
POST /api/team-runs
  → 校验团队/预算/权限
  → 落 TeamRun(queued)
  → TeamRunManager 认领（条件 UPDATE + 租约）
  → TeamOrchestrator.RunAsync
      → 逐成员：TeamRuntimeFactory 构建收窄运行时
      → SessionManager.GetOrCreateAsync(新会话)
      → AIAgent.RunAsync(简报, 子会话, RunOptions)
      → 事件映射：team_agent_delta/tool_start/tool_end/approval_*
      → 结构化结果 + 产物
      → handoff（supervisor）
  → 聚合 TeamRunResult，落 result/usage/status
  → SSE: run_complete；事件表可回放
```

---

## 3. 数据模型

> 表名前缀沿用 `ah_`；所有新表通过 `HarnessDatabase.SchemaVersion` 升级与 `CodeFirst.InitTables` 创建，不改旧表语义。

### 3.1 `ah_agent_teams`（团队定义）

| 列 | 类型 | 说明 |
| --- | --- | --- |
| Id | string(64) PK | 团队标识（`[A-Za-z0-9_-]{1,64}`） |
| Name | string(128) | 显示名 |
| Description | string(512) | 描述 |
| Strategy | string(24) | `sequential` / `parallel` / `supervisor` |
| FailurePolicy | string(24) | `fail_fast` / `continue` |
| MaxMembers | int | 成员上限（默认 12，范围 1-50） |
| MaxConcurrency | int | 并行上限（默认 3，范围 1-16） |
| MaxDepth | int | 嵌套上限（默认 1；本轮运行深度固定 0） |
| MaxTokens | int | 团队 token 预算（默认 100000，0 表示不限） |
| MaxWallClockSeconds | int | 墙钟预算（默认 900，0 表示不限） |
| MaxHandoffs | int | 监督者交接上限（默认 12） |
| MaxRetries | int | 单成员失败重试次数（默认 0，范围 0-3） |
| SupervisorMemberId | string(64) nullable | 监督者成员（为空则按 Role=supervisor 或首个成员） |
| Enabled | bool | 是否可运行 |
| IsSystem | bool | 系统内置（种子） |
| SeedSource | string(192) nullable | 种子来源 |
| Version | int | 乐观并发版本 |
| CreatedBy | string(64) | 创建人 |
| CreatedAt / UpdatedAt | datetime | UTC |

### 3.2 `ah_agent_team_members`（成员）

| 列 | 类型 | 说明 |
| --- | --- | --- |
| Id | long identity PK | 自增 |
| TeamId | string(64) | 团队 |
| MemberId | string(64) | 团队内稳定标识（唯一：TeamId+MemberId） |
| AgentId | string(64) | 引用 `ah_agents.Id` |
| Name | string(128) | 成员显示名 |
| Role | string(24) | `lead` / `worker` / `supervisor` / `reviewer` |
| SortOrder | int | 顺序编排顺序 |
| Weight | int | 并行权重（MVP 仅展示/排序，不改变并发语义） |
| Enabled | bool | 是否参与运行 |
| ToolAllowJson | TEXT nullable | 工具白名单（null=继承档案） |
| SkillAllowJson | TEXT nullable | 技能白名单（null=继承档案） |
| McpAllowJson | TEXT nullable | MCP 服务器白名单（null=继承档案） |
| Instructions | TEXT nullable | 成员附加指令（追加到系统提示） |
| CreatedAt / UpdatedAt | datetime | UTC |

### 3.3 `ah_team_runs`（团队运行）

| 列 | 类型 | 说明 |
| --- | --- | --- |
| Id | string(64) PK | `tr-<时间戳>-<随机>` |
| TeamId / TeamName | string(64/128) | 团队快照（运行不受后续编辑影响） |
| Strategy / FailurePolicy | string(24) | 运行快照 |
| Status | string(24) | 状态机见 §4 |
| Goal | TEXT | 用户目标 |
| InputJson | TEXT nullable | 结构化输入（产物引用、参数） |
| ResultJson | TEXT nullable | 聚合结果（结构化） |
| Error | TEXT nullable | 失败原因 |
| BudgetJson | TEXT | 预算快照 |
| UsageJson | TEXT | 实际用量（agents/handoffs/tokens/wallclock） |
| OwnerUserId | string(64) nullable | 发起用户（数据范围） |
| OwnerSessionId | string(64) nullable | 父会话（取消传播/事件镜像） |
| ParentAgentId | string(64) nullable | 父 Agent（权限交集） |
| Depth | int | 运行深度（本轮 0） |
| LeaseOwner / LeaseUntil / HeartbeatAt | | 多实例租约 |
| Attempt | int | 认领次数 |
| CancelReason | string(32) nullable | `user_cancel/parent_cancel/timeout/budget/server_shutdown` |
| CreatedBy | string(64) | 发起人 |
| CreatedAt / StartedAt / CompletedAt | datetime | UTC |
| Version | int | 乐观并发 |

### 3.4 `ah_team_agent_runs`（子运行）

| 列 | 类型 | 说明 |
| --- | --- | --- |
| Id | string(64) PK | `ar-<runSuffix>-<n>` |
| RunId | string(64) | 所属 TeamRun |
| MemberId / AgentId / Role | string | 成员快照 |
| Status | string(24) | 子运行状态机 |
| TaskBrief | TEXT | 实际下发的简报（可审计） |
| InputJson | TEXT nullable | 显式产物/输入引用 |
| OutputText | TEXT nullable | 最终文本（截断存储） |
| Error | TEXT nullable | 错误 |
| ChildSessionId | string(64) nullable | 独立子会话 |
| ParentAgentRunId | string(64) nullable | 监督者/上一位 |
| HandoffFromMemberId | string(64) nullable | 交接来源 |
| Depth | int | 子运行深度 |
| Attempt | int | 重试次数 |
| SortOrder | int | 展示顺序 |
| InputTokens / OutputTokens | int | 用量 |
| DurationMs | bigint | 耗时 |
| CreatedAt / StartedAt / CompletedAt | datetime | UTC |

### 3.5 `ah_team_handoffs`（交接）

`Id, RunId, FromMemberId, ToMemberId, Reason, Brief, Status(pending/accepted/completed/rejected), CreatedAt, CompletedAt`。

### 3.6 `ah_team_artifacts`（产物）

`Id, RunId, AgentRunId, MemberId, Name, Kind(text/json/file), Content, ContentHash, SizeChars, CreatedAt`。
- 默认只保存文本/JSON；文件产物保存路径引用与摘要，不复制大文件。
- 子运行只接收显式 `artifactId` 列表；跨运行访问需 RBAC + 归属校验。

### 3.7 `ah_team_run_events`（团队事件）

`Id(long identity), RunId, Seq(long), Type(string40), PayloadJson(TEXT), At`，唯一索引 `(RunId, Seq)`。
- 只持久化里程碑事件（start/tool/handoff/task_complete/complete/error）；`team_agent_delta` 只走实时 SSE，不落库，避免事件表膨胀。
- `Seq` 由单实例 owner 递增；跨实例读取按 `(RunId, Seq)` 排序。

### 3.8 索引

- `ah_agent_team_members (TeamId, MemberId)` 唯一；`(TeamId, SortOrder)`。
- `ah_team_runs (TeamId, CreatedAt desc)`、`(Status, CreatedAt)`、`(OwnerUserId, CreatedAt desc)`。
- `ah_team_agent_runs (RunId, SortOrder)`。
- `ah_team_run_events (RunId, Seq)` 唯一。
- `ah_team_handoffs (RunId, CreatedAt)`。

---

## 4. 状态机

### 4.1 TeamRun

```
                 ┌──────────── cancel ────────────┐
                 ▼                                │
 queued ──claim──> running ──pause──> paused ──resume──> running
   │                 │  │                │
   │                 │  └──cancel────────┼──> cancelled
   │                 ├──all ok──────────> completed
   │                 ├──some failed─────> partial
   │                 ├──all failed──────> failed
   │                 ├──deadline───────> timedout
   │                 ├──budget─────────> budget_exhausted
   │                 └──lease lost─────> interrupted
   └──shutdown/lease expire────────────> interrupted
```

规则：
- 终态：`completed/partial/failed/cancelled/timedout/budget_exhausted/interrupted`，不可再迁移（重试=新建 run）。
- `pause` 只允许 `running`；只阻止“启动新的 AgentRun”，运行中的子运行允许自然结束。
- `resume` 只允许 `paused`；继续未开始的成员。
- `cancel` 允许 `queued/running/paused`；设置 `CancelReason` 并取消 CTS 树。
- `interrupted` 只能由租约回收/进程关闭产生，绝不自动重放已开始的工具副作用。

### 4.2 AgentRun

```
pending ──start──> running ──ok────────> completed
   │                  ├──error────────> failed
   │                  ├──cancel───────> cancelled
   │                  ├──deadline─────> timedout
   │                  ├──budget───────> budget_exhausted
   │                  └──lease lost───> interrupted
   └──skip/fail_fast──────────────────> skipped
```

- `failed` 可按 `MaxRetries` 自动重试；重试生成新的 `Attempt`（同一 AgentRun 记录 `Attempt+1`，重置开始时间与错误）。
- `skipped` 仅用于 fail_fast 取消后尚未开始的成员。

### 4.3 预算与终止优先级

终止原因优先级：`user_cancel > parent_cancel > server_shutdown > budget > timeout > failure`。
- 预算检查点：每个 AgentRun 启动前、每个 AgentRun 结束后、每次 handoff 前。
- 墙钟：TeamRun 级 deadline；每个 AgentRun 的 `MaxDuration = min(成员超时, 团队剩余)`。
- token：`UsageDetails.TotalTokens` 累加；超过 `MaxTokens` 后不再启动新成员，并把 run 标为 `budget_exhausted`（除非已全部完成）。

---

## 5. 事件契约

### 5.1 命名空间

| 事件 | 方向 | 载荷（关键字段） | 持久化 |
| --- | --- | --- | --- |
| `team_run_start` | SSE | runId, teamId, strategy, members[] | 是 |
| `team_agent_start` | SSE | runId, agentRunId, memberId, agentId, role, briefPreview | 是 |
| `team_agent_delta` | SSE | runId, agentRunId, memberId, text | 否（实时） |
| `tool_start` | SSE | runId, agentRunId, callId, name, category, argumentsJson | 是（脱敏预览） |
| `tool_end` | SSE | runId, agentRunId, callId, name, status, denied, isError, preview, durationMs | 是 |
| `approval_required` | SSE | runId, agentRunId, callId, name, argumentsJson, timeoutSeconds | 是 |
| `approval_decided` | SSE | runId, agentRunId, name, approved | 是 |
| `handoff` | SSE | runId, fromMemberId, toMemberId, reason, briefPreview | 是 |
| `task_complete` | SSE | runId, agentRunId, memberId, status, durationMs, tokens | 是 |
| `team_budget_warning` | SSE | runId, kind(tokens/wallclock/handoffs), used, limit | 是 |
| `team_run_paused` / `team_run_resumed` | SSE | runId | 是 |
| `run_complete` | SSE | runId, status, partial, usage, outputs[] | 是 |
| `error` | SSE | runId, message, code | 是 |

兼容：
- 不复用 `/api/chat` 的 `delta`/`run_complete` 名称冲突：团队流使用 `team_agent_delta` 与 `run_complete`（带 `runId`），旧客户端只订阅旧端点，不受影响。
- `tool_start/tool_end` 复用旧事件名与字段，并新增 `runId/agentRunId`；旧消费者忽略新字段。
- 审批沿用 `callId` 与既有 `/api/approvals/{callId}`，团队监控页只负责展示与跳转。

### 5.2 SSE 端点

`GET /api/team-runs/{id}/events?afterSeq=0`

- 先回放 `ah_team_run_events` 中 `Seq > afterSeq` 的里程碑；
- 再订阅 `TeamRunHub` 的实时事件（含 delta）；
- 5 秒心跳 `: ping`；
- 客户端断开不影响运行（运行由 TeamRunManager 持有，不依赖 SSE 连接）；
- 非 owner 实例：回放数据库里程碑 + 轮询新里程碑；实时 delta 仅 owner 实例可见（文档明确）。

---

## 6. 失败语义

| 场景 | 行为 | 终态 |
| --- | --- | --- |
| 成员抛异常（fail_fast） | 取消其他子运行，run 失败 | `failed` |
| 成员抛异常（continue） | 记录失败，继续其他成员 | `partial`（至少一个成功）或 `failed` |
| 成员超时 | 该 AgentRun `timedout`；按失败策略处理 | `partial/failed/timedout` |
| 团队墙钟耗尽 | 取消所有子运行 | `timedout` |
| token 预算耗尽 | 不再启动新成员；已启动的允许完成 | `budget_exhausted`（或 `partial` 若结果可用） |
| 用户取消 | CTS 传播，子运行 `cancelled` | `cancelled` |
| 父会话取消 | 同用户取消，原因 `parent_cancel` | `cancelled` |
| 服务关闭 | 取消并落 `server_shutdown` | `cancelled`/`interrupted` |
| 租约过期 | 回收为 `interrupted`，不重放 | `interrupted` |
| 监督者输出无法解析 | 回退确定性成员选择；仍失败则 finish | 正常或 `partial` |
| 监督者要求不存在成员 | 拒绝该 handoff，写 `error` 事件，继续 | 正常/`partial` |
| 成员声明越权 | 保存时 400；运行时二次校验失败则该成员 `failed` | `failed/partial` |
| 持久化失败 | 运行失败并写 `error`；不谎报成功 | `failed` |

---

## 7. 边界与不变量

1. **权限单调**：`member.tools ⊆ agentRuntime.tools`；`member.skills ⊆ agentRuntime.skills`；`member.mcp ⊆ agentRuntime.mcp`。保存校验 + 运行时 `ToolFilter` + `SkillNames` 双重强制。
2. **上下文隔离**：子运行只收到 `TaskBrief`（目标、约束、显式产物引用、期望输出）；不注入父会话 `ChatHistory`。
3. **运行快照**：TeamRun 记录团队名/策略/失败策略/预算快照；运行中编辑团队不改变当前 run。
4. **单 owner**：TeamRun 同一时刻只有一个租约持有者执行；条件 UPDATE 认领；非 owner 只读。
5. **取消树**：TeamRun 的 CTS 是子运行 CTS 的父令牌；任何子运行都不能脱离父令牌。
6. **至多一次**：已开始的 AgentRun 不因重启自动重放；租约过期一律 `interrupted`。
7. **预算单调**：用量只增不减；`MaxTokens/MaxWallClock/MaxHandoffs` 达到后不再新增工作。
8. **深度/宽度**：`Depth ≤ MaxDepth`；成员数 ≤ `MaxMembers`；并发 ≤ `MaxConcurrency`；交接 ≤ `MaxHandoffs`。
9. **无环交接**：禁止 `from == to`；监督者每次 handoff 必须带新 brief；同一对 `(from,to)` 连续重复超过 3 次视为环并终止。
10. **审计不可缺**：每次委派（`team_agent_start`）、每次交接（`handoff`）、每次工具审批（`approval_*`）都有事件；事件带 actor（发起人）。
11. **数据范围**：`OwnerUserId` 非空时，非 `dataScope=all` 用户只能读自己的 run；团队 CRUD 走 `teams.*` 权限。
12. **旧契约稳定**：`/api/chat` 事件名、字段、会话事件类型不变；新增表不改旧列。

---

## 8. 权限与安全

### 8.1 RBAC

新增菜单/权限码：
- 目录 `multi-agent`（多智能体）
- 页面 `multi-agent.teams`（`component=teams`，route `/multi-agent`）
- 按钮：`teams.view`、`teams.create`、`teams.edit`、`teams.delete`、`teams.run`、`teams.cancel`

角色：
- admin：全部。
- operator：`teams.view/create/edit/run/cancel`（不含 delete）。
- viewer：`teams.view`。

接口映射：
- `GET /api/teams*`、`GET /api/team-runs*`、`GET /api/team-runs/{id}/events` → `teams.view`
- `POST /api/teams` → `teams.create`
- `PUT/DELETE /api/teams/{id}` → `teams.edit/teams.delete`
- `POST /api/team-runs` → `teams.run`
- `POST /api/team-runs/{id}/pause|resume` → `teams.run`
- `POST /api/team-runs/{id}/cancel` → `teams.cancel`

### 8.2 工具/技能/MCP 收窄

保存时：
- 读取目标 Agent 的运行时（`state.GetEntry(agentId).Runtime`）；
- 工具声明必须 ⊆ `Runtime.Tools.Where(IsToolAllowed).Name`；
- 技能声明必须 ⊆ `Runtime.Skills.Name`；
- MCP 声明必须 ⊆ 运行时 MCP server 名（从工具名前缀或 `Runtime.McpToolsets`）；
- 为空数组表示“显式不允许任何”，`null` 表示继承。

运行时：
- `TeamRuntimeFactory` 用 `HarnessRuntimeBuilder.BuildOptions(profile)` 构建，然后：
  - `options.ToolFilter = tool => allowedTools.Contains(tool.Name)`（系统工具仍由运行时决定，需在文档说明）；
  - `options.SkillMode = "selected"; options.SkillNames = memberSkills`（声明非 null 时）；
  - `options.McpServers` 按声明过滤（声明非 null 时）。
- 审批：`AgentRunOptions.ApprovalPolicy = state.Approvals`，审批卡片经团队 SSE + 既有 `/api/approvals` 处理；超时默认拒绝。

### 8.3 审计

- 团队 CRUD：写 `ConfigChangeEntity`（kind=`teams`）与操作日志。
- 每次委派：`team_agent_start` 事件（含 member/agent/brief 摘要/actor）。
- 每次交接：`handoff` 事件（from/to/reason/brief 摘要）。
- 每次工具：`tool_start/tool_end`（参数脱敏）。
- 每次审批：`approval_required/decided`。

---

## 9. API 设计

| 方法 | 路径 | 权限 | 说明 |
| --- | --- | --- | --- |
| GET | `/api/teams` | teams.view | 分页/搜索；返回成员数与最近运行 |
| GET | `/api/teams/{id}` | teams.view | 团队详情 + 成员 |
| POST | `/api/teams` | teams.create | 创建（含成员） |
| PUT | `/api/teams/{id}` | teams.edit | 更新（`If-Match`/version） |
| DELETE | `/api/teams/{id}` | teams.delete | 删除（有运行中 run 拒绝） |
| GET | `/api/teams/{id}/options` | teams.view | 可选 Agent/工具/技能/MCP，用于前端表单 |
| POST | `/api/team-runs` | teams.run | `{teamId, goal, input?, sessionId?}` |
| GET | `/api/team-runs` | teams.view | 分页；按 team/status/owner 过滤 |
| GET | `/api/team-runs/{id}` | teams.view | 运行详情 + 树（agent runs/handoffs/artifacts/usage） |
| GET | `/api/team-runs/{id}/events` | teams.view | SSE（回放 + 实时） |
| POST | `/api/team-runs/{id}/cancel` | teams.cancel | 取消 |
| POST | `/api/team-runs/{id}/pause` | teams.run | 暂停调度 |
| POST | `/api/team-runs/{id}/resume` | teams.run | 恢复调度 |
| GET | `/api/team-runs/{id}/artifacts/{artifactId}` | teams.view | 读取产物（归属校验） |

错误码：
- `400 team_invalid`（校验失败，`fields[]`）
- `403 forbidden`（RBAC）
- `404 team_not_found / run_not_found`
- `409 team_in_use`（删除有运行中 run）、`409 run_not_paused`、`409 run_terminal`
- `422 budget_exceeded`（启动前预算不合法）
- `503 run_lease_busy`（其他实例持有租约且请求要求立即执行）

---

## 10. 前端设计

页面 `/multi-agent`，组件 `TeamCenter.vue`，两个页签：

1. **团队**
   - 列表：名称、策略、成员数、预算摘要、启停、最近运行、操作（编辑/删除/运行）。
   - 新建/编辑对话框：基本信息（ID/名称/策略/失败策略/预算）+ 成员表（选择 Agent、角色、顺序、权重、工具/技能/MCP 多选）。
   - 校验提示与 409 版本冲突提示。
2. **运行**
   - 列表：状态、策略、成员进度、耗时、token、发起人、操作（监控/取消/暂停/恢复）。
   - 监控抽屉：左侧运行树（TeamRun → AgentRun），右侧时间线/逐 Agent 输出；顶部预算进度条；失败节点红色并可展开错误；空态与预算提示。
   - SSE：`fetch` + reader 解析 `event:`/`data:`；断线自动重连（`afterSeq`），终态停止。
   - 响应式：320/390 单列；1024/1440 双列；键盘可达（Tab/Enter/Esc，按钮有 aria-label）；亮暗主题沿用 CSS 变量。

---

## 11. 分阶段落地

> 落地状态（2026-12-20）：P1-P5 已全部完成，见 `docs/multi-agent-five-round-report.md`。schema v25；
> 单测 133/133；五轮 API/SSE 97/97、进程级 4/4、UI 7/7；构建 0 警告 0 错误。

### P1 数据与配置（可独立验收）
1. 新增实体与 schema v25、索引。
2. `TeamRepository` + `TeamRunRepository`。
3. `TeamValidation`（成员、策略、预算、权限交集）。
4. `TeamApi` CRUD + `teams.*` RBAC + 菜单 + 种子 demo team。
5. 单测：校验、唯一性、版本冲突、权限交集。

### P2 编排引擎
1. `TeamModels` + 状态机 + 预算跟踪。
2. `SequentialTeamStrategy`、`ParallelTeamStrategy`、`SupervisorTeamStrategy`。
3. `TeamOrchestrator`（取消树、失败策略、重试、结果聚合）。
4. 单测：顺序/并行/监督、部分失败、预算、取消、环/超深/超宽。

### P3 运行宿主
1. `TeamRuntimeFactory`（收窄运行时 + 独立子会话 + 事件映射）。
2. `TeamRunManager`（落库、租约/心跳/回收、pause/resume/cancel、SSE hub）。
3. API 运行端点 + SSE；Program 集成启动/关闭/父取消传播。
4. 单测/集成测试：租约冲突、重启恢复、事件顺序、旧接口回归。

### P4 前端
1. `TeamCenter.vue` + `api.ts` + `types.ts` + `App.vue` 路由分支。
2. 监控 SSE、主题/响应式/键盘。
3. 浏览器验证脚本与截图。

### P5 测试与文档
1. 五轮测试（R1-R5），失败修复后整体重跑。
2. 更新 `multi-agent-analysis.md`/`multi-agent-design.md`/`multi-agent-five-round-report.md`/`architecture.md`/`test-report.md`/`agent-optimization-log.md`。
3. 构建 0 警告 0 错误；提交并推送 `feature/multi-agent`。

---

## 12. 关键取舍（需用户知悉）

1. **跨实例实时 delta 不保证**：里程碑事件落库可跨实例回放；逐 token delta 只在 owner 实例内存中。原因是避免高频率写库与跨实例广播成本。
2. **重启不自动重放已开始的子运行**：沿用后台任务“至多一次副作用”语义；只允许未开始的成员继续，其余 `interrupted` 并明确提示。
3. **群聊/辩论仅预留**：本轮不做完整实现，避免在未验证的情况下扩大状态空间；接口与事件模型已留扩展点。
4. **工具收窄依赖运行时重建**：每个成员按需构建收窄运行时（复用共享 MCP 连接与 ChatClient），用完释放；比“共享运行时 + 执行期拒绝”更安全，但有一定装配成本。
5. **团队删除保护**：有 `queued/running/paused` 运行时拒绝删除，避免孤儿运行。
6. **运行可见范围（已确认，保持现状）**：viewer 只能查看本人发起的团队运行；不授予跨用户运行读取。该行为已经用户确认，代码保持不变。

---

## 13. 实现结果与设计偏差（落地后回填）

| 项 | 设计 | 实际实现 | 原因 |
| --- | --- | --- | --- |
| 墙钟终态 | 预算耗尽统一 `budget_exhausted` | 墙钟优先 `timedout` | 与成员 `timedout` 语义一致，用户更容易区分“太慢”和“额度用完” |
| 租约回收 | 启动时回收一次 | 启动 + 每 10s 周期回收 | 重启可能发生在租约到期前；一次回收会留下永久 running |
| 子运行回收 | 仅运行终态 | 同步把 pending/running 子运行标记 `interrupted` | 避免运行树悬挂 |
| 租约被接管 | 由 owner 写终态 | owner 写失败即停止广播；回收器补发 `run_complete(interrupted)` | 避免 SSE 出现 cancelled 与库内 interrupted 冲突 |
| 运行可见范围 | DataScope=all 可读全部 | 还需拥有 `teams.run`；viewer 仅本人运行 | 种子角色 DataScope 均为 all，仅靠 DataScope 无法阻止 viewer 跨用户读取 |
| 权重非法值 | API 归一化 | 直接 400 | 静默修正会掩盖配置错误 |
| 监督者校验 | 需要非监督者成员 | 需要“除监督者外至少一个启用成员” | 显式把唯一成员指为监督者时旧规则会漏判 |

v2 已补齐：群聊/辩论策略、嵌套团队、检查点恢复、handoff 强化与种子工具收窄（见第 15 节）。
仍未实现/保持预留：跨实例逐 token 广播、按部门/团队的 ACL、OpenTelemetry 指标导出。
这些取舍与验证边界见 `docs/multi-agent-five-round-report.md` 第 13 节。

## 14. 内置团队种子（补充设计）

### 14.1 设计目标

- 开箱即用：三套策略各有可直接运行的演示团队；
- 可幂等：全新库、旧库升级、重复执行、用户改动四种场景都不产生重复或覆盖；
- 不复制配置：成员只引用内置 agent profile，不复制模型、密钥、工具、MCP；
- 不自动运行：种子只定义团队，运行仍由 RBAC、预算、审批、租约约束。

### 14.2 自然键与所有权

| 实体 | 自然键 | 种子类 |
| --- | --- | --- |
| 团队 | `Id` | `DemoTeamSeed`（order 45） |
| 成员 | `TeamId + MemberId` | `DemoTeamMemberSeed`（order 46） |

两个种子类都使用 `[IgnoreUpdateSeed]`：missing-only 与 force 均只补缺失；用户改过的种子行不会被重置，`Source=manual` 的同名团队不会被触碰。种子行 `IsSystem=true`、`SeedSource=code:DemoTeamSeed`。

### 14.3 三套编排

| 团队 | 策略 | 成员（agent） | 关键预算 |
| --- | --- | --- | --- |
| demo-supervisor | supervisor | lead(default, supervisor) / researcher(researcher) / coder(coder) | 3 成员、并发 2、交接 4、50k tokens、300s |
| demo-sequential | sequential | research(researcher) → writer(default) → reviewer(coder) | 3 成员、并发 1、60k tokens、600s |
| demo-parallel | parallel | research-a/b/c(researcher) | 3 成员、并发 3、80k tokens、600s |

### 14.4 种子校验

种子测试覆盖：三套团队与策略、自然键唯一、成员引用现有 agent、定义/预算校验、顺序成员顺序、并行并发预算、监督者解析 lead 且有可交接 worker。详细清单见 `docs/multi-agent-seeds.md`。

### 14.5 与真实模型的关系

真实模型验证使用的临时 model/agent 不写入种子；测试后删除并恢复默认模型。种子团队本身在 Mock 与真实 Ollama 下均可运行；小模型可能误用工具或输出非法决策，后者由 `supervisor_decision_invalid` 事件与回退选择兜底。

## 15. v2 增量设计：群聊/辩论、嵌套团队、检查点与 handoff 强化

### 15.1 目标与不变量

目标：在**不新增平行运行时**的前提下，把开源对照中判定为 P0/P1 的缺口补进现有 `TeamRun → AgentRun → Handoff → Artifact` 闭环。

不变量：

1. 顶层 `TeamRun` 仍是唯一调度单元；嵌套团队创建**独立 TeamRun**，不复用父运行 ID。
2. 子智能体权限 ≤ 成员声明 ≤ Agent 档案；任何策略都不能扩大工具范围。
3. 群聊/辩论必须有界：轮次、转录、交接、token、墙钟、取消至少一道硬边界。
4. 检查点只保证“已完成成员不重跑”，不承诺成员内部副作用幂等。
5. 没有检查点或检查点损坏时，恢复必须**明确失败**，不能静默从头重放。

### 15.2 策略扩展与状态

`TeamStrategy` 新增 `GroupChat`、`Debate`；`TeamDefinition.MaxRounds`（1-20）随运行快照固化。

| 策略 | 发言者选择 | 终止条件 | 预算/取消 |
| --- | --- | --- | --- |
| GroupChat | 启用成员按 `SortOrder` 轮转 | 轮次耗尽；末行含终止标记；连续 2 次无效发言 | 每次发言走 `RunMemberAsync`，受 token/墙钟/取消约束 |
| Debate | 前两名成员按轮次交替；第三名及以后的首个 `Reviewer/Lead` 做评审 | 轮次耗尽或提前命中终止标记；评审后结束 | 评审同样计入成员预算 |

终止标记只匹配**最后一行**：`[[FINAL]]` 结尾、`FINAL:` 开头、“已达成共识”“结论已明确”。这样即使模型回显了简报中的 `[[FINAL]]` 提示，也不会误终止。

共享转录上限 6000 字符，超出丢弃最旧发言；每轮结束写检查点，半轮崩溃从该轮起点重跑，不重复已完成轮次。

### 15.3 嵌套团队

数据模型：

- `TeamMemberDefinition.TeamId` / `AgentTeamMemberEntity.NestedTeamId`：与 `AgentId` 二选一。
- `TeamRunEntity.ParentRunId` / `Depth`：子运行指向父运行。
- `TeamRunEntity.ResumeFromCheckpoint`：恢复标记。

校验分三层：

1. 单团队：成员必须二选一；引用自身直接拒绝；有嵌套成员时 `MaxDepth >= 1`。
2. 团队图（保存/启动前）：DFS 检测团队环、缺失团队、同一团队重复委派、`depth+1 > MaxDepth`。
3. 运行期：`TeamMemberAgentExecutor` 再检查 `context.Depth + 1 <= context.Team.MaxDepth`；`MaxDepthUpperBound=4` 兜底。

执行与预算：

- 子团队创建独立 `TeamRun`（`ParentRunId`、`Depth`、`TeamSnapshotJson`），同步等待完成。
- 子团队 token 上限 = `min(子团队 MaxTokens, 父团队剩余 token)`；父成员结果回传子团队 usage，父预算继续累计。
- 父取消令牌链到子运行；父运行暂停只阻止新成员，不强制中断正在执行的子团队。

### 15.4 检查点与恢复

检查点表：`ah_team_run_checkpoints(Id, RunId, Seq, Strategy, PayloadJson, CreatedAt)`，唯一 `(RunId, Seq)`。

载荷 `TeamCheckpointState`：

```json
{
  "strategy": "sequential",
  "round": 1,
  "startedAt": "2026-12-20T09:00:00Z",
  "agentRuns": 2,
  "handoffs": 1,
  "inputTokens": 1200,
  "outputTokens": 800,
  "members": [{ "memberId": "research", "agentRunId": "ar-...-01", "status": "completed", "text": "..." }],
  "transcript": [{ "memberId": "pro", "text": "..." }],
  "usedMembers": ["researcher"]
}
```

写入时机：

| 策略 | 写入点 |
| --- | --- |
| sequential / parallel / supervisor | 每个成员结束后（并发 fan-out 用信号量串行化） |
| groupchat / debate | 每轮结束（`AutoCheckpoint=false`，避免半轮重复） |

恢复流程：

1. 实例启动/周期回收发现租约过期。
2. 有检查点 → 状态改回 `queued`、`ResumeFromCheckpoint=true`，发 `team_run_recovered`；无检查点 → `interrupted`（保持原有语义）。
3. 认领后加载最近检查点；损坏或缺失 → `failed` + `checkpoint_invalid`，不重放。
4. 编排器用 `RestoredResults` 重建前序上下文；`completed` 成员按成员 ID 跳过，失败成员允许重试。
5. 手动入口：`POST /api/team-runs/{id}/recover`，仅 `interrupted` 且存在检查点时可用。

### 15.5 handoff 协议强化

状态机：`Pending → Accepted → Completed | Rejected`。

| 校验 | 失败结果 |
| --- | --- |
| 交给自身或监督者 | `handoff_self`，拒绝 |
| 重复交给已接受过的成员 | `handoff_duplicate_target`，拒绝 |
| 同一对成员连续 >3 次 | `handoff_loop`，拒绝 |
| 上下文包 >16000 字符 | `handoff_payload_too_large`，拒绝 |
| 简报 >8000 字符 | 截断 + `team_handoff_truncated`，接受 |
| 目标成员执行失败/取消 | `Rejected`，监督者进入下一轮 |

结构化载荷来自监督者 JSON 的 `context`/`payload` 字段，原样存入 `ah_team_handoffs.PayloadJson`；`handoff` 事件携带 `status` 与 `hasPayload`。

### 15.6 API 与前端

新增：

- `POST /api/team-runs/{id}/recover`：从检查点恢复；409 覆盖非 interrupted、无检查点、状态已变化。
- 团队 DTO 增加 `maxRounds`、成员 `teamId`；运行 DTO 增加 `parentRunId`、`depth`、`resumeFromCheckpoint`、`hasCheckpoint`；交接 DTO 增加 `payloadJson`。

前端：

- 设计器新增群聊/辩论策略、最大轮次、嵌套团队选择；选择嵌套团队后禁用 Agent 选择并清空能力收窄。
- 监控抽屉在 `interrupted + hasCheckpoint` 时显示“从检查点恢复”。
- 时间线新增 `team_message`、`team_message_invalid`、`team_checkpoint`、`team_run_recovered`、`team_nested_start/complete`。

### 15.7 失败语义

| 场景 | 终态/行为 |
| --- | --- |
| 群聊连续两次无效发言 | `partial` + `Error`，保留已有发言 |
| 辩论任一方失败且 `fail_fast` | `failed`，错误汇总 |
| 轮次/转录/载荷超限 | 拒绝或截断，事件可观测 |
| 团队环/重复委派/超深 | 保存/启动 400，不创建运行 |
| 子团队预算上限 | 子运行 `budget_exhausted`，父成员按失败/部分成功处理 |
| 检查点损坏 | `failed` + `checkpoint_invalid` |
| 无检查点租约过期 | `interrupted`（不自动重放） |

### 15.8 限制

- 成员内部副作用不幂等；恢复以成员/轮次为边界。
- 群聊半轮崩溃会重跑该轮。
- 嵌套子运行不在主运行树内联展开，通过 `childRunId` 单独查看。
- 跨实例逐 token delta 不广播；里程碑事件与 `afterSeq` 可续传。
- 团队级 ACL 未引入，仍由 RBAC + owner 数据范围控制。

