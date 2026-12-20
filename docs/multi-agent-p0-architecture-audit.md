# 多智能体 P0 架构审计（群聊/辩论 · 嵌套团队 · 检查点恢复）

日期：2026-12-20  
分支：`feature/multi-agent`  
审计基线：`e3bbb4b6d825c53435e718f85f3f29a7ea2c0080`（审计前 HEAD）  
复核方式：逐段读代码 + 真实 HTTP/SSE + 双实例（5170/5171）+ 故障注入 + Playwright；不照抄旧报告。  
范围：**只审 P0**。P1（handoff 强化、跨实例逐 token、团队 ACL 等）不在本文结论内。

---

## 0. 结论先行

**P0 三项在本次架构修复后均已落实；修复前并非“全部落实”，存在 7 个架构级缺口（见 §7）。**

| P0 项 | 修复前判定 | 修复后判定 | 依据 |
| --- | --- | --- | --- |
| P0-1 群聊 / 辩论 | 部分落实 | **已落实** | 轮次/上下文有界、轮内检查点、重复发言熔断、轮次预算前置、发言轮转、迁移/权限/UI 全链路通过 |
| P0-2 嵌套团队 | 部分落实 | **已落实（1 项保留限制）** | 引用保护、引用方重校验、预算预留、深度沿链封顶、父恢复回收陈旧子运行、子运行可查/权限正确 |
| P0-3 检查点恢复 | 部分落实 | **已落实（1 项保留限制）** | 检查点+事件同事务、配置指纹、并发 recover、租约未过期拒绝、已完成成员不重跑、保留清理 |

保留限制（明确写成限制，不计为通过）：

1. **子团队检查点不“随父恢复继续”**：父恢复时把旧的未完成子运行标记 `interrupted` 并重跑该嵌套成员（新子运行从零开始），避免同一子团队并发执行两次；子运行自身的中间进度不续跑。
2. 群聊/辩论的逐 token delta 仍只在进程内 SSE 广播（跨实例只保证里程碑事件与 `afterSeq` 续传），属 P1 范围。

---

## 1. 审计方法与环境

| 项 | 值 |
| --- | --- |
| 运行实例 | `dotnet AgentHarness.Web.dll`，`127.0.0.1:5170/5171`，`HARNESS_MODEL_PROVIDER=mock` |
| 数据库 | SQLite `.harness/harness.db`，schema v26（本轮未加列，指纹/轮内步骤写入检查点 JSON） |
| 账号 | admin / operator1 / viewer1（同密码），RBAC 与数据范围 `all` |
| 故障注入 | 直连 SQLite 改 `Status/LeaseUntil/ResumeFromCheckpoint` 与检查点 JSON；不修改产品数据模型 |
| 脚本 | `/tmp/p0_rounds.py`（84 项 HTTP/SSE）、`/tmp/p0_ui.py`（14 项 Playwright） |
| 单测 | `dotnet test tests/AgentHarness.Core.Tests` → 159/159 |

---

## 2. 链路一：群聊 / 辩论

### 2.1 端到端逐段

| 段 | 输入 | 输出 / 状态 | 失败分支 | 幂等 / 锁 | 可观测 | 代码 |
| --- | --- | --- | --- | --- | --- | --- |
| UI 入口 | 设计器选择 `groupchat/debate`、`MaxRounds`、成员 | 保存请求 | 前端表单校验 | 版本号 `If-Match` | 表单回显 | `TeamCenter.vue:807-906`、`:1002` |
| API/校验 | `POST/PUT /api/teams` | 201/200 或 400 fields | 策略非法、成员<2、`MaxRounds` 0/21 拒绝 | 乐观锁 `Version` | 审计 `teams update` | `TeamApi.cs:153-205`、`TeamValidation.cs:95-102/207-219` |
| 数据模型/迁移 | `AgentTeamEntity.MaxRounds` | 旧库默认 3 | 无迁移脚本变更（CodeFirst v26） | — | — | `TeamEntities.cs:43-44` |
| 编排状态机 | run 快照 + 预算 | `running → completed/partial/budget_exhausted/timedout/cancelled` | 取消/墙钟/token/连续无效发言/重复发言 | `TeamRunControl` 暂停/取消令牌 | `team_run_start`、`team_message`、`team_repeat_detected`、`team_round_budget` | `TeamOrchestrator.cs:1302-1520` |
| 子运行/子会话 | 成员 + 简报 | 独立 `SessionEntry` + `AgentRunId` | 模型失败 → 重试/失败 | `_agentSequence` 递增，恢复后继续编号 | `team_agent_start/task_complete` | `TeamMemberAgentExecutor.cs:124-368` |
| 上下文/预算 | 转录 + 剩余 token | 简报 ≤ 转录 6000 字符、单条 1200 字符 | 超限裁剪，不报错 | 轮次边界 `CheckBudget` | `team_round_budget` | `TeamOrchestrator.cs:140-151`、`:613-634`、`:1352-1374` |
| 事务/并发 | 每轮/每发言检查点 | 检查点行 + `team_checkpoint` 同事务 | 写失败只发 `team_checkpoint_failed`，不阻塞 | `_checkpointGate` 串行；事务内分配 Seq | `team_checkpoint`（含 `roundStep/fingerprint`） | `TeamRunManager.cs:963-979`、`TeamRunRepository.cs:442-508` |
| 事件/SSE | 持久化事件 | `id/event/data` 帧，`afterSeq` 续传 | 断线重连、终态后关闭 | 运行内 Seq 唯一 | 双实例可读同一 run | `TeamApi.cs:509-530、745-862` |
| 恢复/取消/预算 | `interrupted` + 检查点 | 从 `Round/RoundStep` 继续 | 指纹不一致拒绝；无检查点拒绝 | `RoundStep` 防同轮重放 | `team_run_recovered`、`team_run_recover_rejected` | `TeamRunManager.cs:517-570`、`TeamOrchestrator.cs:1315-1330` |
| 权限/审计 | `teams.run`、数据范围 | viewer 仅本人运行 | 403 `run_forbidden` | — | `recordConfigChange(run/cancel/recover)` | `TeamApi.cs:696-743` |
| UI 回显 | 监控抽屉 | 轮次、逐条发言、检查点、重复/预算告警 | 运行错误原文展示 | — | 时间线标签 | `TeamCenter.vue:592-632` |

### 2.2 修复前发现的架构薄弱点（已修）

| # | 问题 | 证据 | 修复 |
| --- | --- | --- | --- |
| A1 | 轮内崩溃重放整轮：检查点只在轮末写，`Round` 未推进时已完成的发言会重跑（重复副作用） | 旧 `GroupChat` 轮末 `SaveCheckpoint`（审计前 `TeamOrchestrator.cs:1365-1376`） | 新增 `TeamCheckpointState.RoundStep`（`TeamModels.cs:448`）；每条发言后落检查点并跳过已发言者（`TeamOrchestrator.cs:1407-1460`） |
| A2 | 终止只靠末行标记：模型重复输出相同内容时仍会跑满轮次 | `TeamChatSupport.IsTermination` 只匹配末行 | 规范化文本（去空白/标点）+ 同成员连续重复 2 次熔断为 `partial`，事件 `team_repeat_detected`（`TeamOrchestrator.cs:1265-1277、1424-1440`） |
| A3 | token 预算只在成员启动时检查：轮次已开始才发现预算不足 | 旧循环只判 `Budget.StopReason` | 轮次前 `CheckBudget()` + `team_round_budget`；预算截断不报 `completed` 而是 `budget_exhausted`（`TeamOrchestrator.cs:1352-1374、1516-1530`） |
| A4 | 发言顺序固定：首位成员长期占优；轮次恢复不幂等 | 旧 `foreach (members)` | 按 `(round + step) % count` 轮转，`RoundStep` 恢复（`TeamOrchestrator.cs:1391-1394`） |
| A5 | 检查点与 `team_checkpoint` 事件两次独立写入：可能出现“事件可见、检查点丢失” | 旧 `RepositoryCheckpointSink` 顺序两次写 | 新增 `AppendCheckpointAndEventAsync` 单事务（`TeamRunRepository.cs:442-508`），sink 只调用一次（`TeamRunManager.cs:963-979`） |
| A6 | 检查点无上限：长跑运行检查点表持续增长 | 旧代码无裁剪 | 每运行保留最近 24 条（`TeamRunManager.cs:22`、`TeamRunRepository.cs:510-537`） |
| A7 | 辩论裁决后崩溃会重复评审 | 旧代码仅循环内写检查点 | 裁决后 `RoundStep=1` 落检查点，恢复时跳过（`TeamOrchestrator.cs:1641-1655`） |

### 2.3 运行证据

- 群聊 3 轮：`team_run_start → team_message×N → team_checkpoint×N → run_complete`，发言数 ≤ 3×2，事件 Seq 严格递增。
- 跨实例：同 run 在 5171 以 `afterSeq=0` 读到与 5170 相同数量事件。
- 检查点与事件 1:1：`team_checkpoint` 事件数 = `ah_team_run_checkpoints` 行数（事务保证）。
- 重复熔断：mock 在转录稳定后重复输出，实际触发 `team_repeat_detected` 并以 `partial` 结束（`p0-r2-gc` 6 条发言/3 轮内终止）。
- 辩论：`pro → con → judge`，评审事件与 `[[FINAL]]` 裁决落库，2 轮内结束。
- `MaxRounds=0/21` 保存 400，`=20` 保存成功。

---

## 3. 链路二：嵌套团队

### 3.1 端到端逐段

| 段 | 输入 | 输出 / 状态 | 失败分支 | 幂等 / 锁 | 可观测 | 代码 |
| --- | --- | --- | --- | --- | --- | --- |
| UI 入口 | 成员选择“嵌套团队” | 成员 `teamId` | 与 `agentId` 二选一 | — | 设计器回显 | `TeamCenter.vue:1024` |
| API/校验 | 团队定义 | 400 fields | 自引用/环/重复委派/超深/引用不存在 | — | 审计 | `TeamValidation.cs:132-152、233-279`；`TeamApi.cs:533-585` |
| 引用保护 | 删除/停用/改图 | 409 `team_referenced` / 400 fields | 被引用团队删除、停用、加嵌套破坏引用方深度 | — | 错误码 + referrers | `TeamApi.cs:243-253、179-190、647-724` |
| 数据模型 | `NestedTeamId`、`ParentRunId`、`Depth` | 父子运行树 | — | — | 运行树 | `TeamEntities.cs:92-93、187-190` |
| 编排状态机 | 父成员 `teamId` | 子 TeamRun（独立租约） | 深度超限、子团队缺失/停用 | 子运行独立 `TryClaim` | `team_nested_start/complete` | `TeamMemberAgentExecutor.cs:41-122` |
| 子运行/子会话 | 父剩余 token | 子团队预算 ≤ 预留份额 | 预算不足 → `budget_exhausted`，不启动 | 预留/释放（`TryReserveTokens`/`ReleaseReservation`） | `team_nested_complete` 带 usage | `TeamBudget.cs:110-180`；`TeamMemberAgentExecutor.cs:68-102` |
| 事务/并发 | 并行嵌套 | 子运行串行记账、共享父取消令牌 | 并行超支（修复前） | 父预算锁 + 预留 | 子运行 usage | `TeamBudget.cs:145-180` |
| 事件/SSE | 父子各自事件流 | `parentRunId` 可反查 | — | — | `GET /api/team-runs?parentRunId=` | `TeamRunRepository.cs:29-51`；`TeamApi.cs:326-355` |
| 恢复/取消/预算 | 父取消/父恢复 | 子运行 `cancelled` / 陈旧子运行 `interrupted` | 父恢复重复执行子团队 | 父恢复先终止旧子运行 | `team_descendants_superseded` | `TeamRunManager.cs:551-570`、`TeamRunRepository.cs:539-575` |
| 权限/审计 | 子运行继承 owner | 跨用户 403 | viewer 读他人子运行 | — | 审计 run | `TeamApi.cs:701-715` |
| UI 回显 | 嵌套开始/完成、运行树 | 子运行状态/深度 | — | — | 时间线 | `TeamCenter.vue:601-612` |

### 3.2 修复前发现的架构薄弱点（已修）

| # | 问题 | 证据 | 修复 |
| --- | --- | --- | --- |
| B1 | 被引用团队可删除，留下悬空引用 | 删除只校验系统团队与活动运行（旧 `TeamApi.cs:220-234`） | 反查 `NestedTeamId`，409 `team_referenced` 并返回 referrers（`TeamApi.cs:243-253、647-665`） |
| B2 | 被引用团队可停用，引用方运行期才失败 | 停用无引用检查 | 有启用的引用方时 400（`TeamApi.cs:181-190`） |
| B3 | 修改被引用团队只校验自身图，引用方深度/环可能失效 | `ValidateNestedAsync` 只以被编辑团队为根 | 新增 `ValidateReferrersAsync` 对所有直接引用方重跑图校验（`TeamApi.cs:667-724`） |
| B4 | 并行嵌套共享“剩余 token”各自封顶，合计可超支 | 旧 `RunNestedAsync(..., context.Budget.RemainingTokens)` | 按 `剩余/同批嵌套成员数` 预留，子预算=预留额度，结算释放（`TeamMemberAgentExecutor.cs:68-102`；`TeamBudget.cs:145-180`） |
| B5 | `MaxDepth` 只按子团队自身解释，深层可被“每层都声明 1”绕过 | 旧 `RunNestedAsync` 用 `definition.MaxDepth` | 深度上限沿链传递取小（`TeamRunManager.cs:756-762`），执行器二次校验（`TeamMemberAgentExecutor.cs:47-53`） |
| B6 | 父恢复会重跑嵌套成员，但旧子运行仍可能被回收器重新排队 → 同一子团队执行两次 | 无父子关联清理 | 父恢复前把旧子运行标记 `interrupted`（`TeamRunRepository.cs:539-575`），事件 `team_descendants_superseded`（`TeamRunManager.cs:551-570`） |
| B7 | 子运行无法按父运行检索 | 列表仅 teamId/status | 新增 `parentRunId` 过滤（`TeamRunRepository.cs:29-51`、`TeamApi.cs:326-355`） |

### 3.3 运行证据

- `p0-r3-a`：父 completed，子运行 `parentRunId` 命中 1 条、`depth=1`、`teamId=p0-r3-b`，父结果 `outputs[].childTeamRunId` 非空。
- 删除/停用被引用团队分别返回 409/400；给 B 增加嵌套 C 时返回 `引用方 'p0-r3-a'：…嵌套深度…`。
- 两层嵌套：`p0-r3-a2 → p0-r3-b2 → p0-r3-c2`，第二层子运行 `depth=2`。
- 预算预留：父 `maxTokens=200`、两个并行嵌套子团队，子预算合计 ≤ 200（修复前两者各自接近 200）。
- 运行期深度封顶：把被引用团队 `MaxDepth` 改为 0 后运行，父终态 `failed/partial`，成员错误明确写“嵌套深度超过允许上限”。
- 取消后 4 秒内无 `queued/running/paused` 子运行。
- 跨用户读子运行 403。

---

## 4. 链路三：检查点恢复

### 4.1 端到端逐段

| 段 | 输入 | 输出 / 状态 | 失败分支 | 幂等 / 锁 | 可观测 | 代码 |
| --- | --- | --- | --- | --- | --- | --- |
| UI 入口 | interrupted + `hasCheckpoint` | “从检查点恢复”按钮 | 无检查点不显示按钮 | 二次点击由服务端 409 兜底 | 按钮/提示 | `TeamCenter.vue:1181-1184`、`:637-645` |
| API | `POST /api/team-runs/{id}/recover` | 200 / 409 | 租约有效、非 interrupted、无检查点 | 条件 UPDATE 只允许一次 | `team_run_recover_rejected` | `TeamApi.cs:449-520` |
| 数据模型 | `ResumeFromCheckpoint`、检查点 Seq | 取最大 Seq 恢复 | payload 损坏 → `failed` | 同 run 内 Seq 唯一 | `team_checkpoint` | `TeamRunRepository.cs:436-471`、`TeamRunManager.cs:471-515` |
| 编排状态机 | `Round/RoundStep/成员结果/用量` | 跳过已完成成员/已发言步骤 | 指纹不一致拒绝；旧检查点无指纹则继续并告警 | `_checkpointGate` + 事务 | `team_run_recovered` | `TeamOrchestrator.cs:43-78、155-190` |
| 子运行/子会话 | 已完成成员 | 不创建新子运行 | 失败成员允许重试 | AgentRunId 序号延续 | `team_agent_start` 不增加 | `TeamOrchestrator.cs:853-857`、`915-921` |
| 事务/并发 | 两个实例同时 recover | 仅一个 200 | 另一个 409 | `WHERE Status='interrupted'` | 审计 recover | `TeamRunRepository.cs:457-477` |
| 事件/SSE | afterSeq | 恢复事件续传 | 终态后关闭 | Seq 单调 | `team_run_recovered` | `TeamApi.cs:745-862` |
| 恢复/取消/预算 | 租约过期 | 回收器 requeue 或 interrupted | 无检查点 → interrupted（不自动重放） | 条件 UPDATE | `team_run_recovered` | `TeamRunManager.cs:91-139`；`TeamRunRepository.cs:129-190` |
| 权限/审计 | `teams.run` + owner | 403 跨用户 | — | — | 审计 recover | `TeamApi.cs:457-461、717-743` |
| UI 回显 | 恢复后状态/时间线 | 完成/失败原因 | 指纹/租约拒绝原因展示 | — | 标签 | `TeamCenter.vue:588-632` |

### 4.2 修复前发现的架构薄弱点（已修）

| # | 问题 | 证据 | 修复 |
| --- | --- | --- | --- |
| C1 | 检查点与事件非原子 | 旧 sink 两次独立写 | 单事务写（`TeamRunRepository.cs:442-508`） |
| C2 | 恢复不校验配置：快照被改/策略变更后用旧进度重放 | 旧检查点无指纹 | `TeamFingerprint`（`TeamModels.cs:480-520`）+ 恢复时比对，不一致 `failed` 且事件 `config_fingerprint_mismatch`（`TeamRunManager.cs:517-548`） |
| C3 | recover 不区分租约仍有效 | 旧逻辑只看 `interrupted` | `run_lease_active` 409 + 拒绝事件（`TeamApi.cs:521-537`） |
| C4 | 并发 recover 依赖条件 UPDATE（本身正确），但缺少拒绝原因可观测 | 旧仅 409 文案 | 三种拒绝都写 `team_run_recover_rejected`（`TeamApi.cs:521-556`） |
| C5 | 群聊轮内恢复重复发言 | 无 `RoundStep` | `RoundStep` + 轮内检查点（见 A1） |
| C6 | 辩论裁决重复执行 | 无“裁决已完成”标记 | `RoundStep=1` 跳过评审（`TeamOrchestrator.cs:1641-1655`） |
| C7 | 父恢复与旧子运行重复执行 | 无父子清理 | 见 B6 |
| C8 | 检查点无保留上限 | 无裁剪 | 24 条上限（`TeamRunManager.cs:22`） |
| C9 | 无恢复/拒绝/预算/交接指标 | 无接口 | `GET /api/team-runs/metrics`（`TeamApi.cs:359-393`） |

### 4.3 运行证据

| 场景 | 结果 |
| --- | --- |
| interrupted + 检查点 → recover | 200，终态 completed，`team_run_recovered` 事件存在 |
| 已完成成员不重跑 | `team_agent_start` 事件数恢复前后不变，`ah_team_agent_runs` 行数不变 |
| 双实例并发 recover | HTTP 结果集合 = `[200, 409]`，仅一个成功 |
| 租约未过期 | 409 `run_lease_active`，`team_run_recover_rejected` 计数 +1 |
| 无检查点 | 409 `checkpoint_missing` |
| 指纹被篡改 | 恢复后 `failed`，错误含“指纹”，事件 `reason=config_fingerprint_mismatch` |
| 群聊恢复 | `team_message` 事件数不变（不重复发言） |
| 父恢复 + 陈旧子运行 | 子运行 `interrupted`，父事件含 `team_descendants_superseded` |
| 30 成员顺序运行 | `team_checkpoint` 事件 30+，检查点行 ≤ 24（保留生效） |
| 双实例租约过期接管 | 回收器 requeue → 重执行 → completed，存在 `team_run_recovered` |
| 指标 | `recovery.recovered≥1`、`recovery.rejected≥1`，viewer 403 |

---

## 5. 横切面

| 主题 | 现状 | 证据/代码 |
| --- | --- | --- |
| 事务边界 | 检查点+事件单事务；团队创建/更新成员替换单事务 | `TeamRunRepository.cs:442-508`；`TeamRepository.cs:73-96` |
| 幂等键 | runId 服务端生成；recover/claim 条件 UPDATE 幂等；AgentRunId 由 run+序号确定，恢复后同 ID | `TeamRunManager.cs:158`、`TeamOrchestrator.cs:234` |
| 错误码 | `team_invalid/team_referenced/team_in_use/run_terminal/run_not_running/run_not_paused/run_not_interrupted/run_lease_active/checkpoint_missing/run_forbidden` | `TeamApi.cs` 全文 |
| 审计 | create/update/delete/run/cancel/recover 写 `RecordConfigChangeAsync` | `TeamApi.cs:717-743` |
| 指标 | runs 状态、recovery（成功/拒绝）、checkpoints、budget（warning/exhausted）、handoff（rejected/pending） | `TeamApi.cs:359-393` |
| UI 可解释性 | 新事件均映射到时间线：轮内步骤、重复发言、轮次预算、父恢复回收、恢复拒绝、旧检查点无指纹、重试 | `TeamCenter.vue:592-632` |

---

## 6. 关键状态迁移

```
TeamRun: queued → running → completed | partial | failed | cancelled | timedout | budget_exhausted | interrupted
                running ⇄ paused
                interrupted --recover(条件UPDATE)--> queued --claim--> running
                running --lease expired + checkpoint--> queued（回收器）
                running --lease expired 无 checkpoint--> interrupted
父恢复:  interrupted → running 时，先对 ParentRunId=父 的子运行执行 running/paused/queued → interrupted
检查点:  seq 单调；恢复取 max(seq)；同一事务内追加 checkpoint + team_checkpoint 事件；保留最近 24 条
```

---

## 7. 架构级薄弱点汇总（修复前 → 修复后）

| 编号 | 类别 | 修复前 | 修复后 |
| --- | --- | --- | --- |
| A1 | 群聊/辩论 | 轮内重放 | RoundStep 轮内检查点 |
| A2 | 群聊/辩论 | 只靠末行标记 | 重复发言熔断 + 事件 |
| A3 | 群聊/辩论 | 轮次预算滞后 | 轮次前检查 + `budget_exhausted` 语义 |
| A4 | 群聊/辩论 | 固定发言顺序 | 按轮轮转 |
| A5 | 事务 | 检查点/事件两次写 | 单事务 |
| A6 | 保留 | 无上限 | 24 条 |
| A7 | 辩论 | 裁决可重放 | RoundStep 标记 |
| B1-B7 | 嵌套 | 悬空引用、引用方不校验、并行超支、深度可绕过、父恢复重复子团队、子运行不可按父查 | 全部修复 |
| C1-C9 | 恢复 | 非原子、无指纹、租约不拒、拒绝不可观测、群聊/辩论重放、父/子重复、无保留、无指标 | 全部修复 |

未改动的部分（避免“为改而改”）：顺序/并行/监督者策略状态机、成员运行时收窄、审批边界、会话隔离、SSE 帧格式、RBAC 模型。

---

## 8. 五轮验证数据（最终一轮，失败项修复后整体重跑）

| 轮次 | 覆盖 | 结果 |
| --- | --- | --- |
| R1 | P0 全链路静态复核 + schema/表结构 + 种子 + RBAC + 旧库可读 + UI 入口 | 通过 |
| R2 | 群聊/辩论：轮次有界、轮转、终止、重复、预算、检查点事务、跨实例 SSE、MaxRounds 边界 | 通过 |
| R3 | 嵌套：子运行可查、删除/停用保护、引用方重校验、两层嵌套、预算预留、取消、运行期深度封顶、悬空引用 | 通过 |
| R4 | 恢复：正常/并发/租约/无检查点/指纹/群聊不重复/父子回收/保留/双实例回收/指标 | 通过 |
| R5 | UI 全量（Playwright 14 项）+ 旧功能回归 + 分页 + 5 路并发 + 指标权限 | 通过 |
| 合计 | HTTP/SSE 84 项 + UI 14 项 | **98/98** |
| 单测/构建 | `dotnet test` 159/159；`dotnet build` 0 警告 0 错误 | 通过 |

真实模型：Ollama 在本环境仍不可用（无 `ollama` 可执行文件、`11434` 未监听），本轮**未重复下载**，全部编排证据来自离线 Mock；真实模型结论不计入通过率。

截图：

- [多智能体 P0 监控（亮色）](screenshots/multi-agent-p0-monitor-light.png)
- [恢复后监控](screenshots/multi-agent-p0-monitor-recovered.png)
- [暗色主题](screenshots/multi-agent-p0-monitor-dark.png)
- [320px 响应式](screenshots/multi-agent-p0-responsive-320.png)
- [390px 响应式](screenshots/multi-agent-p0-responsive-390.png)

---

## 9. P0 逐项结论

### P0-1 群聊 / 辩论：已落实

- 上下文有界：转录 6000 字符、单条发言 1200 字符、轮次 1-20（`TeamModels.cs:393-399`、`TeamOrchestrator.cs:140-151、613-634`）。
- 终止：末行标记 + 连续无效发言熔断 + 连续重复发言熔断；终止原因写入 `partial` 的 error。
- 预算：成员启动前 + 每轮开始前双重检查；预算截断不伪装成 completed。
- 轮次检查点与事件：同一事务。
- 发言公平：按轮轮转，恢复从 `RoundStep` 续跑。

### P0-2 嵌套团队：已落实（保留限制 1 项）

- 删除/停用/改图都有引用保护与引用方重校验。
- `MaxDepth` 沿链取小，运行期二次校验。
- 预算预留避免并行超支。
- 父子运行可查（`parentRunId`）、权限继承 owner、跨用户 403。
- 父取消/失败通过共享取消令牌传播；父恢复回收陈旧子运行。
- 限制：子运行不续跑自身检查点（重跑整个嵌套成员）。

### P0-3 检查点恢复：已落实（保留限制 1 项）

- 检查点与事件原子、Seq 单调、保留 24 条。
- 配置指纹不兼容拒绝恢复。
- 并发 recover 仅一个成功；租约未过期拒绝并留痕。
- 已完成成员/已发言步骤不重跑；无检查点明确 409。
- 限制：跨实例逐 token delta 不在 P0 范围（里程碑事件可续传）。

---

## 10. 限制与未验证

1. 真实模型（Ollama/OpenAI）未运行：环境无 Ollama、无密钥；编排行为用 Mock 验证，真实模型输出格式仍需后续验证。
2. 子团队检查点不随父恢复续跑（见 §0）。
3. 逐 token delta 跨实例广播未实现（P1）。
4. 小时级长稳、跨机数据库、团队级 ACL、OpenTelemetry 导出未验证。
5. 故障注入使用直连 SQLite（租约/状态/检查点），不是真实进程 kill；`ReclaimExpiredAsync` 的进程级行为由单测与既有 `multi-instance` 套件覆盖。

---

## 11. 复现

```bash
# 构建与单测
dotnet build AgentHarness.sln
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj

# 双实例（mock 模型）
HARNESS_MODEL_PROVIDER=mock HARNESS_WEB_TOKEN=test-token HARNESS_WEB_PORT=5170 \
  HARNESS_WEB_HOST=127.0.0.1 dotnet src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll
HARNESS_MODEL_PROVIDER=mock HARNESS_WEB_TOKEN=test-token HARNESS_WEB_PORT=5171 \
  HARNESS_WEB_HOST=127.0.0.1 dotnet src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll

# 五轮 + UI
python3 /tmp/p0_rounds.py
python3 /tmp/p0_ui.py
```
