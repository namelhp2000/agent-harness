# AgentHarness 优化迭代记录

- 基线：`main@32a09da`
- 分支：`main`
- 本次修复提交：
  - `b5bc647` fix(skills): 技能脚本按技能目录使用独立沙箱
  - `a40dad4` fix(sse): 修复心跳写循环并支持显式取消运行
  - `ccd14fd` fix(elicitation): 取消时清理反问等待槽，修复回答丢失
- 文档/脚本/证据随最终文档提交一并入库（见文末“交付物提交”）

---

## 1. 问题总览

| 编号 | 等级 | 模块 | 问题 | 状态 | 提交 |
|---|---|---|---|---|---|
| P1 | 高 | 技能 | 技能脚本被工作区沙箱误判越界，`run_skill_script` 全部失败 | 已修复 | `b5bc647` |
| P2 | 高 | SSE | 心跳循环并发读导致写任务提前退出；断流后运行不取消 | 已修复 | `a40dad4` |
| P3 | 高 | 取消 | 无显式取消接口，停止依赖 TCP 断流，会话 Gate 可能长期占用 | 已修复 | `a40dad4` |
| P4 | 高 | 反问 | 检查点期间取消导致等待槽泄漏，断流后的回答 live=true 但丢失 | 已修复 | `ccd14fd` |
| P5 | 中 | 审批 | “总是允许”全局持久化、无过期，误点会长期放开工具 | 未修复（设计风险） | — |
| P6 | 中 | 压缩 | 达到最小保留条数仍可能超预算；可能以 assistant 开头 | 未修复（设计风险） | — |
| P7 | 中 | 回滚 | 回滚不截断后续检查点，可形成时间线分支 | 未修复（设计风险） | — |
| P8 | 中 | 后台 | 任务仅内存态、子任务继承全部工具权限 | 未修复（设计风险） | — |
| P9 | 中 | 安全 | 真实模型/第三方 MCP/OS 沙箱未验证 | 残留（环境限制） | — |

> P5-P9 不影响本次“无阻塞、无高频异常、无已知逻辑漏洞”的结论；均为可优化设计或外部环境验证项，已在分析文档风险表登记。

---

## 2. P1 技能脚本沙箱

### 根因
`HarnessAgentFactory` 把以 `tools.workspaceRoot` 为根的 `ProcessToolSandbox` 共享给 `AgentSkillsProvider`。仓库内置技能位于 `skills/`（工作区外），`SkillScriptRunner` 以技能目录作为工作目录执行时，被 `WorkspacePathGuard.Resolve` 判定为越界：

```
错误：拒绝访问工作区之外的路径：/workspace/agent-harness/skills/web-search
```

### 改动
- `src/AgentHarness.Abstractions/Tools/IToolSandbox.cs:84-89`：新增可选 `RootDirectory`（默认接口成员，返回 null 表示实现自管边界）。
- `src/AgentHarness.Core/Skills/AgentSkillsProvider.cs:346-360`：若共享沙箱是 `ProcessToolSandbox` 且根不覆盖技能目录，创建以技能目录为根的专用沙箱。
- `AgentSkillsProvider.cs:401-409`：抽取 `CreateSkillSandbox`。

### 影响面
- 技能脚本恢复可用；自定义 `IToolSandbox` 实现不受影响（仍优先复用）。
- 技能脚本仍被限制在自身目录，安全边界不扩大。

### 验证
- `scripts/e2e_full_chain.py` B21/B22：`run_skill_script` 审批后 `exit_code=0`，输出 `search.py --help`。
- 第二轮/第三轮均通过。

### 可复现
```bash
python3 scripts/e2e_full_chain.py --base http://localhost:5170
# 观察 B22 PASS 与 exit_code=0
```

---

## 3. P2/P3 SSE 心跳与取消

### 根因
1. `SseWriter.WriteAsync` 每轮创建 `WaitToReadAsync`；心跳超时分支直接 `continue`，上一轮等待仍挂起。下一轮对同一 Channel 并发读触发异常，而异常类型不在 catch 列表内，写任务静默结束。
2. 写任务退出后没有任何信号通知 Agent，运行继续占用会话 Gate；客户端断流时审批/反问要等到超时才结束。
3. 服务端没有显式取消入口，前端“停止”只能 `AbortController.abort()`，依赖 TCP 断开检测。

### 改动
- `src/AgentHarness.Web/ApprovalBroker.cs:503-558`：
  - 每轮心跳使用独立 `CancellationTokenSource`，心跳到点先取消挂起读并等待其结束，再写 `: ping`。
  - 心跳 15s→5s，缩短断流发现时间。
  - 新增 `onDisconnected` 回调，`IOException/ObjectDisposedException` 时触发取消。
- `src/AgentHarness.Web/SessionManager.cs:59-100`：
  - `BeginRun/EndRun/CancelRun`，运行令牌与请求断开令牌联动。
- `src/AgentHarness.Web/Program.cs:493-527`：
  - 新增 `POST /api/sessions/{id}/cancel`，做会话归属校验、幂等取消，并等待 Gate 释放（最多 3s）。
- `src/AgentHarness.Web/Program.cs:677-688,783-805`：
  - 运行使用 `entry.BeginRun` 令牌；写出失败调用 `entry.CancelRun`；`finally` 先 `EndRun` 再释放 Gate。
- `frontend/src/App.vue:878-886`、`frontend/src/api.ts:308-310`：
  - 停止按钮先调 `cancelSession` 再 abort。

### 影响面
- 断流/停止后运行及时取消，部分历史仍保存；pending 反问保留供恢复。
- 正常完成不受影响；心跳更频繁但负载可忽略。
- 新增取消接口受 `chat.use` + 会话归属保护。

### 验证
- B14：11s 内收到 3 次 ping。
- B15：取消返回 200 或 409（运行已自行结束）。
- B16-B18：断流后回答 `live=false/resume=true`，续跑 `run_complete`，mc=4。
- 重启回放专项：pending 在重启后仍可回答并续跑。

### 可复现
```bash
# 服务端审批超时 8s
HARNESS_CFG__Web__ApprovalTimeoutSeconds=8 dotnet run --project src/AgentHarness.Web --no-build
python3 scripts/e2e_full_chain.py --base http://localhost:5170
# B14/B15/B16/B17/B18
```

---

## 4. P4 反问等待槽泄漏

### 根因
`ElicitationTools.AskUserAsync` 的顺序是：

```
Begin(ticket) → checkpoint(cancellationToken) → WaitAsync(ticket, cancellationToken)
```

断流取消若发生在 `checkpoint` 写入期间，`OperationCanceledException` 会直接抛出：

- `ElicitationBroker.WaitAsync` 的 finally/取消清理逻辑尚未执行；
- 等待槽仍留在 `_pending`；
- 之后用户回答命中 `TryAnswer`，返回 `live=true`，但没有任何消费者；
- `TryAnswer` 同时清除 pending，且不会设置 resume 状态，导致回答彻底丢失。

### 改动
- `src/AgentHarness.Abstractions/Agent/Elicitation.cs:911-921`：`IElicitationBroker.Cancel(ticket)` 默认实现。
- `src/AgentHarness.Web/ElicitationBroker.cs:199-206`：`Cancel` 幂等移除等待槽，保留 StateBag pending。
- `src/AgentHarness.Core/Tools/ElicitationTools.cs:165-208`：
  - 用 try/catch 包住“检查点 + 等待 + 结果合成”；
  - 捕获 OCE 时 `broker.Cancel(ticket)` 后继续抛出。

### 影响面
- 断流后回答不再被误判为 live；统一走 resume 分支，回答写入历史并续跑。
- 正常回答/超时/跳过路径不变。

### 验证
- B16：`{"live": false, "resume": true}`。
- B17/B18：续跑完成，pending 清空，mc≥4。
- `docs/evidence/restart-replay.txt`：重启后仍可 resume。

### 可复现
```bash
python3 scripts/e2e_full_chain.py --base http://localhost:5170
# B13-B18
```

---

## 5. 测试过程中修正的“测试脚本问题”（非产品缺陷）

为保证可追溯，记录首轮误判，避免后续复现踩坑：

| 现象 | 原因 | 处理 |
|---|---|---|
| 多条用例 401 | 测试客户端 `req()` 未默认携带登录令牌 | 改为 `token=None` 时使用全局令牌，显式 `""` 才匿名 |
| 审批未弹窗/直接成功 | UI 自动化 `button:has-text("允许")` 子串匹配到了“总是允许”，写入了全局规则 | 删除 `write_file` 规则；改用 `get_by_role(name="允许", exact=True)` |
| HTTP MCP 连接被拒 | 临时测试服务端口改为 18766，但配置 URL 仍写 18765 | 统一端口 |
| 压缩用例未触发 | 预算 1000 但默认 `minRetainedMessages=6`，3 轮仅 6 条 | 用例改为 6 轮 |

---

## 6. 残留风险与后续建议

| 编号 | 建议 | 优先级 |
|---|---|---|
| P5 | “总是允许”改为会话级/限时，或在 UI 二次确认 | 高 |
| P6 | 压缩按“轮”成对移除，达到下限仍超预算时告警 | 中 |
| P7 | 回滚后截断/标记后续检查点，避免分支 | 中 |
| P8 | 后台任务持久化队列；按任务收敛工具与审批 | 中 |
| P9 | 在真实模型、第三方 MCP、容器沙箱环境补跑专项 | 高 |

---

## 7. 交付物提交

最终文档提交包含：

- `docs/agent-full-chain-analysis.md`
- `docs/agent-full-chain-test-report.md`
- `docs/agent-optimization-log.md`
- `docs/evidence/round1-findings.txt`
- `docs/evidence/round2-e2e.txt`
- `docs/evidence/round3-regression.txt`
- `docs/evidence/restart-replay.txt`
- `docs/evidence/build-backend.txt`
- `docs/evidence/build-frontend.txt`
- `docs/screenshots/01-08*.png`
- `scripts/e2e_full_chain.py`

推送后以 `git ls-remote` 校验的 main SHA 为准。

---

# 第二轮：五项残留风险闭环（2026-12-19）

## P5. 审批“总是允许”改为作用域规则（已优化）

**问题**：会话“总是允许”同时写入全局 DB 规则且无过期；进程内还保留会话放行集合，撤销不生效；规则列表无作用域/过期信息，普通用户可管理全局规则。

**修改**：

- `ApprovalRules.cs`：新增 `ApprovalScopes`（global/agent/session）、`ApprovalRule.ScopeKind/ScopeId/ExpiresAt/CreatedBy/Id`、`MatchesScope/IsExpired/EffectiveScope`、`RemoveById`；`Evaluate/HasRuleFor` 按会话/智能体/过期过滤，deny 优先。
- `ApprovalBroker.cs`：`ShouldPrompt/EvaluateAsync` 使用作用域规则；删除 `_autoApproveSessions` 与 `Decide(scope)`，避免“撤销后仍被内存放行”。
- `Program.cs`：审批回执支持 once/session/agent/global；默认 24h；global 需 `approval.rules`；规则 GET/POST/DELETE 统一鉴权；创建/撤销写 `approval/rule.create|revoke` 审计；先写规则再唤醒等待槽，避免同轮二次弹窗。
- `ApprovalRuleRepository/ApprovalRuleStore/WebHostState`：新增作用域/过期/创建人映射与按 ID 撤销；`AddAsync` 返回真实自增 ID（`ExecuteReturnIdentityAsync`）。
- 前端 `App.vue`：按钮文案改为“本会话总是拒绝/本会话总是允许”。

**验证**：C02–C13（session/agent/global、过期、撤销、403、审计、参数校验）全部通过。

**残留**：普通用户无“我的规则”自助撤销页；旧数据回填为 global，需管理员撤销。

## P6. 压缩目标严格不高于预算（已优化）

**修改**：

- `Compaction.cs`：摘要目标 `budget<=2?budget:Max(1,Min(budget/2,budget-1))`，移除 `Max(1000,budget/2)` 类下限；`RemoveOldest` 增加移除次数守卫，避免零进度死循环。
- `CompactionOutcome/CompactionEvent`：新增 `TargetTokens`，SSE `compaction` 事件输出 `targetTokens`，让“目标<=预算”可直接观测。

**验证**：单测预算 200/300/500/800/1999 均满足 `target<=budget` 且压缩后不超预算；预算 1 的滑窗 200 条消息 5s 内终止。C14 预算 1000、12 轮全部收尾，`targetTokens=1000`。

**残留**：`minRetainedMessages` 是硬下限，保留消息自身超预算时实际 token 会高于预算（设计取舍）。

## P7. 回滚截断后续检查点与事件（已优化）

**修改**：

- `SessionEvents.cs`/`SqlSugarSessionEventStore.cs`：新增 `TruncateAfterAsync`，删除目标 Seq 之后的会话事件与快照。
- `SessionManager.cs`：新增 `FindCheckpointEventSeqAsync`；恢复前截断事件、移除目标之后的检查点并删除其文件、重置 `LastEventSeq/LastEventMessageCount/EventInitialized/HasEventSnapshot`。

**验证**：C15 回滚到中间检查点后，回滚“未来”检查点 404；C16 连续回滚历史单调缩短，最终文件删除；单测验证截断后可继续追加且旧快照失效。

## P8. 后台任务持久化（已优化）

**修改**：

- `Entities.cs`：新增 `BackgroundTaskEntity`（`ah_background_tasks`）。
- `HarnessDatabase.cs`：schema v21，注册建表；`BackfillVersion21` 回填旧审批规则作用域。
- `BackgroundTaskRepository.cs`：upsert 任务状态/结果/错误/时间。
- `BackgroundAgents.cs`：新增 `IBackgroundTaskStore`、`Interrupted` 状态；派生先落库 `queued`，运行/完成/失败/取消持续持久化；启动 `LoadPersistedAsync` 把 `queued/running` 改为 `interrupted` 并保留错误说明；列表/查询/取消/等待合并持久化任务；计数器从历史 ID 续接。
- `WebHostState.cs`：创建管理器时注入仓储并在启动/热重载时加载历史任务。

**验证**：D01–D03 重启后任务仍可查询、完成结果保留；模拟崩溃的 running 行变为 interrupted。单测覆盖 fake store 的加载/续号/完成态跨管理器。

## P9. 反问回答归属与普通消息隔离（已优化）

**修改**：

- `Program.cs`：普通 `/api/chat` 不再读取/消费 pending；新增 `SupersedePendingElicitation`，新普通消息会清空遗留 pending 并记录 `dismissed` 审计；回答仍只接受 `/api/sessions/{id}/elicitations/{eid}`，校验会话归属与问题 ID。
- 重复回答、跨会话回答均 409；断流后旧 elicitationId 回答 409。

**验证**：C17/C18 通过；全链路 B13–B19 反问/续跑/多题仍通过。

## 验收与证据

- 后端构建 0 警告 0 错误；前端构建通过；单元测试 46/46。
- 第一轮 60/60，第二轮 13/13，第三轮 77/77。
- 证据：`docs/evidence/optimization-*.txt`；截图 `docs/screenshots/09-chat-overview-final.png`、`10-chat-page-final.png`、`11-approval-scope-final.png`。
- 可复现命令：`bash scripts/run_optimization_rounds.sh all`（或分别执行 1/2/3）。

## P10. 第三轮开源对照：循环韧性、压缩完整性与取消终态（已优化）

**对照来源**：hermes-agent `agent/conversation_loop.py`、`turn_tool_round.py`、
`context_compressor.py`、`interrupt_control.py`；deepseek-harness `packages/core/tools/src/pipeline.ts`、
`packages/compaction/compaction-basic/README.md`、`docs/subsystems/session.md`。
完整拆解与差距分级见 [harness-benchmark-v2.md](harness-benchmark-v2.md)。

**修改**：

- `ContextOverflowDetector.cs`（新增）：识别模型侧上下文超限（英文/中文/内层异常），
  未识别错误不重试。
- `ChatClientAgent.cs`：
  - `TryRecoverFromContextOverflowAsync`：先剪超长工具结果 → 强制压缩（目标
    `min(budget/2, current/2)`，保留下限降到 2）→ 重建请求视图 → 只重试一次；
  - 非流式/流式都接入；流式仅在零输出时重试；
  - `ShouldRunGraceCall`：迭代上限后追加一次不携带工具的收尾请求；
  - `CompactAsync` 支持 `force`，并累计 `Compactions` / `OverflowRecovered`。
- `Compaction.cs`：
  - `CompactionPreferences.Force`；
  - `RemoveOldest` 保护开头系统摘要、强制回到 user 轮次边界、工具调用/结果成对移除；
  - `ReadLeadingSummary/RemoveLeadingSummary`：跨轮摘要合并；
  - `PruneToolResults` 统一抽取并使用 `TextTruncation`；
  - `ContextWindowCompactionStrategy` 透传 `Force`（关键修复）。
- `ChatClientAgent.EmitModelRequest`：新增 `Attempt` / `GraceCall`；
  `RunCompletedEvent` 新增 `OverflowRecovered` / `Compactions`；SSE/会话事件同步。
- `Program.cs`：SSE 写出改为只跟随 `RequestAborted`，服务端取消时保留 `cancelled` 终态。
- `AgentSkillsProvider.ParseArguments`：JSON 数组 + shell 风格引号/转义解析。
- `BackgroundAgents` / `SessionEventSink`：安全截断。
- 新增 `scripts/e2e_boundary_rounds.py`、`scripts/compare_harness_v2.py`、`scripts/stub_model.py`；
  新增 `tests/AgentHarness.Core.Tests/HarnessV2Tests.cs`（13 项）。

**验证**：

- 构建 0 警告 0 错误；单测 59/59；离线自测 115/115。
- 功能：全链路 46/46；优化轮 1/2/3 = 14/14、10/10、28/28。
- 边界：并发/取消/断流 3/3；重放/损坏事件 3/3；超大输入/工具结果/极小预算 3/3。
- 前后比对：溢出从 `error` 变为 2 次请求后成功（forced 压缩 7809→3433）；
  收尾调用从无最终回答变为 `GRACE_FINAL`；压缩首条从 assistant 变为 user。

**风险与回滚**：

- 默认行为变化：溢出多一次摘要/重试、迭代上限多一次收尾请求；都只在触发条件下发生。
- 无 schema/配置变更；回滚还原本轮提交即可，已压缩历史仍合法。
- 残留：单条超大消息无法压缩恢复；取消原因未分类；子任务不随父取消；未做 spill/OS 隔离。


## P11. 第四轮：持久化前置、父取消传播、取消原因、spill 与稳定 system head（已优化）

**背景**：第三轮结束后仍列有五项运行期风险（落盘与副作用顺序、后台孤儿任务、取消原因不可分、
超长工具结果占满上下文、system 前缀每轮抖动）。本轮按「高置信、低风险、可回滚」全部闭环，
不做容器/OS 隔离。

**改动**：

1. `ChatClientAgent`：新增 `PersistBeforeToolExecutionAsync`，工具批次前强制落盘；
   失败则中止本轮、补错误 tool 结果、发 `SessionPersistenceFailedEvent`，
   `RunCompletedEvent` 追加 `TerminationReason/Succeeded`。
2. `BackgroundAgentManager`：新增 `CancelByParentAsync`、`CancelReason` 字段与关闭原因；
   任务状态仍为 `cancelled`，原因写入 `CancelReason` 与错误文本。
3. `RunTerminationReasons`：统一 `user_cancel / timeout / disconnect / parent_cancel /
   server_shutdown / session_persistence_failed`；`SessionEntry` 记录显式原因，
   断流回调传 `disconnect`，停机钩子批量标 `server_shutdown`；SSE 与会话事件追加字段。
4. `ToolResultSpillStore` + `read_tool_result`：阈值落盘、预览 + spillId、单条/总量/数量/过期上限、
   路径逃逸校验；`ToolCallCompletedEvent.SpillId`、SSE `tool_end.spillId` 为追加字段。
5. `SystemPromptComposer` + `AIContextProvider.IsStableContext`：稳定区前置、动态区后置，
   `SystemPromptEvent` 输出 `prefixHash/prefixChanged`；可选 `prompt_cache_key`。

**配置**：`tools.resultSpill.*`、`systemPrompt.*`，全部有默认值；无 schema 变更。

**验证**（起点 `8d00f46`）：

- 构建 0 警告 0 错误；单测 72/72（新增 13 项）；离线自测 115/115。
- 功能：全链路 46/46；优化轮 14/14、10/10、28/28；本轮 v3 每轮 3/3。
- 边界：并发取消/断流 3/3；重放/损坏事件 3/3；超大输入/工具结果/极小预算 3/3；
  跨会话前缀抖动/spill 目录扫描/并发取消 3/3。
- 关键观测：spill 触发结果 12605 字符、落盘文件 > 10k；前缀哈希跨轮/跨会话一致；
  断流终态 `disconnect`；取消终态 `user_cancel`。

**风险与回滚**：

- 工具执行前多一次持久化（原本检查点也在同一位置，增量是一次失败判定）；
- 落盘长期故障时该轮会直接结束，而不是继续执行工具——这是有意的安全取舍，可用
  `AgentRunOptions.RequirePersistenceBeforeToolExecution=false` 临时回退；
- spill 目录位于工作区 `.harness/tool-results`，需要宿主保证目录权限；
- 回滚还原本轮提交即可，事件/SSE 追加字段对旧消费方无影响。

**残留**：断流与主动停止同时发生时的归因精度；`prompt_cache_key` 仅字段级支持；
容器/OS 隔离仍不在范围内。

## P12. web-search / http_get 结果截断修复：统一预算 + 结构化预览（已优化）

**现象**：用户反馈 web-search 检索结果被截断、内容不可用。截图中的工具卡为 `http_get`，
结果在 8000/12000 字符处裸切，只有半截 HTML。

**根因（链路定位）**：
1. 工具层（http_get / shell / 技能脚本）有各自的字符上限，且可低于 spill 阈值；
   结果在进入投影层前已被裸切，spill 永远不会触发；
2. `TextTruncation` 只按字符切，不识别 JSON；长 snippet/多结果时截断后 JSON 不可解析；
3. 技能脚本输出被包成 `exit_code/stdout/stderr`，投影层看不到里面的 JSON；
4. 压缩 `PruneToolResults` 固定 500 字符裸切，压缩后再次破坏结构；
5. 沙箱环境白名单没有代理变量，技能脚本“本机可跑、沙箱内超时”。

**修复**：
- `ToolOutputBudget`：spill 启用时 http 捕获全文、shell/技能 200k 档位，`max_chars` 只作预览偏好；
- `StructuredTruncation`：web-search JSON 保留顶层字段与完整条目，URL/标题优先，snippet 逐步收缩
  （200→20）后再丢尾部；技能信封先定位 stdout JSON 再拼回；非 JSON 回退 UTF-16 安全截断；
- spill 预览：JSON 内嵌 `truncation{originalChars,keptChars,keptItems,droppedItems,reason,snippetChars,spillId}`，
  文本预览附“完整内容已落盘、可用 read_tool_result 读取”；
- 压缩/请求裁剪改用结构化预览，继承 spillId；
- `ProcessToolSandbox` 白名单补 `HTTP(S)_PROXY/ALL_PROXY/NO_PROXY`；
- SSE/前端追加 `keptChars/truncationReason/spillId` 与温和的“已截断/可读取”标记。

**验证**：
- 构建 0 警告 0 错误；单测 82/82（新增 9 项）；离线自测 115/115；
- 新增三轮：脚本与工具链 3/3、真实 web-search 端到端 3/3、回归 4/4；
- 回归：全链路 46/46、v3 各 3/3、优化轮 14/14 + 10/10 + 28/28、边界轮各 3/3；
- 证据：`docs/validation/web-search-truncation.json`（真实查询 1.6–1.8KB 可解析；502,960 字符大页面
  旧实现丢 490,960 字符；修复后预览 2,000 字符、spill 全文可读）。

**回滚**：还原提交即可；spill 关闭时行为回到原工具截断。

---

## 对话页 UI/IA 优化（2026-12-19，起点 HEAD `8e3b53f`）

**输入**：用户截图（思考条过重、工具组噪音且无结果、计划正文/表格溢出、会话标题截断、审批入口不明显），以及 hermes-agent / deepseek-harness 对话 UI 对比。

**对比结论**（详见 `docs/chat-ui-ia.md` 第 6 节）：
- hermes-agent 的 Web 对话实际是 xterm.js 内嵌 TUI（`web/src/pages/ChatPage.tsx:2-17`），消息/工具/审批都在 TUI（`ui-tui/src/components/streamingAssistant.tsx:14-63`、`thinking.tsx:410-479`、`prompts.tsx:84-117`）；
- deepseek-harness 是组件化消息流（`ChatView.tsx:65-86`、`ToolRow.tsx:337-458`、`ApprovalCard.tsx:18-64`、`use-chat-scroll.ts:66-108`），工具行有 `preparing/running/ok/error/stopped` 状态与 summary；
- 本系统缺的是信息层级与终态一致性，不是消息流协议。

**改动**：
1. 思考过程改轻量胶囊（运行点 + 字数 + 箭头），去掉重复“展开”，`prefers-reduced-motion` 兼容；
2. 工具组头补工具名摘要，<100ms 不显示耗时，补 `aria-label`；
3. 消息级“复制”按钮（hover/聚焦/触屏可见）；
4. 会话标题两行截断 + 原文 tooltip；
5. 表格最小宽度 420px，窄屏容器内横向滚动；
6. “回到底部”移到右下角并补 `aria-label`；
7. 终态清理：`finishRun` / `finally` 清空审批与反问队列，`stop()` 立即结束运行态，非运行中丢弃晚到挂起事件；
8. 错误 note 增加“重试本轮”（重发上一条输入）；
9. 消息区 `role="region"` + `tabindex="0"`，支持键盘滚动与焦点可见；
10. 新增 `scripts/e2e_chat_ui.py`（三轮 37 项）与截图 `docs/screenshots/chat-ui-*.png`。

**验证**：
- 构建 0 警告 0 错误；
- UI 三轮：15/15、12/12、10/10；
- harness 回归：`e2e_harness_v3.py` 三轮各 3/3；
- 修复 7 个问题（取消后卡片残留、审批重现、工具组无上下文、标题截断、窄屏表格、无重试入口、静态资源构建顺序）。

**回滚**：仅前端表现层与事件消费改动，还原提交即回到原界面；SSE/接口/主题/RBAC 未变。

## 2026-12-19 · 对话页独立复审：增量渲染、长历史窗口化、消息级重放、断流终态（起点 `09f1f0c`）

**背景**：上一轮结论未沿用，重新对照 hermes-agent / deepseek-harness 的可观察行为逐项判定，并回归上一轮 7 项修复。判定表见 `docs/chat-ui-ia.md` 第 10 节。

**改动**：
1. `frontend/src/markdown.ts`：新增 `MarkdownStreamState` 与 `renderMarkdownIncremental`，稳定前缀缓存、只重解析尾部；切分点要求“空行 + 围栏闭合 + 下一行可独立成块”；`markdownMetrics` + 全局诊断钩子供 e2e 做等价/耗时对比。
2. `App.vue`：长历史默认只渲染最近 80 组 + “加载更早”（回补 `scrollTop`）；`runSettled` 在流中断时补齐终态（工具卡 cancelled、错误 note、error 统计）；`retryFromMessage` 消息级重放；`.sr-only` 运行状态播报、消息区 `aria-busy`。
3. `ApiModels.cs` / `Program.cs` / `ChatRunRecorder.cs`：`TimelineItemDto.Index`、`POST /api/sessions/{id}/rewind`、`TrimAfter` 与问答审计锚点裁剪。
4. `ToolTimeline.vue`：收起态点名失败/拒绝工具；`styles.css`：320px 顶栏收敛、`.load-older`/`.msg-retry`/`.sr-only`。
5. 测试：新增 `scripts/e2e_chat_ui_audit.py`（31 项）与 `scripts/seed_chat_history.py`；修正 `e2e_harness_v3.py` F01/F05 的过严断言（语义见 test-report 78.5）。

**验证**：
- 构建 0 警告 0 错误（`npm run build` + `dotnet build`，注意 WebRootPath 在 bin 下）。
- UI 三轮：15/15、12/12 + audit 31/31、10/10；harness `e2e_harness_v3.py` 三轮各 3/3。
- 性能：520 条 237–258ms、2100 条 234–301ms（首屏 ~70 条消息）；增量渲染 3883 字 60 前缀 4–6ms → 1–2ms，HTML 一致。
- 截图：`docs/screenshots/chat-ui-audit-*.png`（390/zoom200/long520/long2100/incremental/disconnect/light/dark/retry）。

**回滚**：三块改动互相独立（渲染 / 窗口化 / 重放），可分别还原；SSE、工具结果、spill、主题、RBAC 未变，新增 rewind 路由对旧客户端无影响。

## 2026-12-19 · 智能体配置全链路：绑定诊断、有效能力预览、保存校验、审计与热重载回滚

**输入**：用户要求对智能体配置模块与工具/MCP/技能绑定做全链路分析，参考 hermes-agent / deepseek-harness，
先分析再优化，并用五种不同方式完成至少五轮真实浏览器验证。

**上游对照**（详见 `docs/agent-config-chain-analysis.md` 第 2 节）：

- hermes-agent：`resolve_toolset` 递归展开工具集（`tools/toolsets.py:404-450`）；远程 MCP 变量缺失失败关闭并点名
  （`tools/mcp/transport.py:1340-1356`）；MCP 整批保存校验（`hermes_cli/mcp_config.py:288-310`）。
- deepseek-harness：MCP schema 默认值/必填（`packages/mcp/mcp-client/src/config.ts:64-107`）；稳定诊断码
  （`diagnostic.ts:11-25`）；未知 allow 工具直接抛错（`packages/core/tools/src/index.ts:262-295`）。

**发现的问题**：

1. 生效预览直接读 `Runtime.Tools`（19），漏掉提供器注入工具，与 `/api/meta`（37）不一致；
2. 白名单未命中、include/exclude 冲突、类别写 `skill`、技能不存在、绑定停用 MCP 等均静默；
3. 保存校验缺重复项、`none` 混用、`selected` 空清单、`mcpSources` 引用不存在服务器；
4. 配置 CRUD 无审计；
5. 热重载失败只弹一次 toast；required MCP 连接异常返回 500 且留下坏配置；
6. MCP `url`/`headers` 的 `${VAR}` 不检查不展开。

**改动**：

1. 新增 `Core/Configuration/AgentBindingDiagnostics.cs`：纯函数输出稳定 code/level/field/message/suggestion，
   覆盖工具、技能、MCP 共 17 类诊断；
2. `HarnessRuntime.AllTools` 保留过滤前工具；`EffectiveConfigPreview` 复用 `/api/meta` 工具表，
   新增诊断表、被过滤工具、技能库差集、MCP 缺失变量、`runtime.mockFallback`、`LastApply`；
3. 服务端补齐列表空值/重复/超长、`none` 互斥、`selected` 非空、`mcpServers`/`mcpSources` 存在性校验；
4. `AuthService` 在 Build 前注册单例；智能体/工具/MCP/技能写操作写审计；
5. `WebHostState.LastApply` + `ApplyAsync` 捕获所有非取消异常；新增 `ApplyWithRollbackAsync`：
   MCP 创建/更新/启停/删除与智能体创建/更新/启停在构建失败时恢复数据库快照并重应用旧配置；
6. MCP 环境体检覆盖 `url`/`headers`，HTTP 传输展开变量，缺失失败关闭；
7. 前端：智能体页常驻运行期失败告警；生效配置弹窗增加 Mock 回退告警、能力诊断表、
   被过滤工具、技能差集、MCP 缺失变量列、系统/可配置工具标记。

**验证**：

- 构建 0 警告 0 错误（`dotnet build -warnaserror`）；前端 `vue-tsc -b && vite build` 通过；
- 单测 101/101（新增 18 项 `ConfigBindingTests`）；
- 新增 `scripts/config_chain_rounds.py`，五轮真实浏览器 + 真实重启：78/78 通过；
  证据 `evidence/config-chain-20261220-005536/`（每轮 checks/steps/截图，`summary.json`）；
- 性能抽测：agents 35.3ms/156.6ms、effective 8.0ms/9.6ms、meta 4.9ms/5.3ms（avg/max）。

**回滚**：新增诊断与预览为只读；保存校验只影响非法输入；审计失败不阻断配置写入；
自动回滚只在运行期构建失败分支触发，正常运行路径不变。文档见
`docs/agent-config-chain-analysis.md`、`docs/agent-config-five-round-report.md`、`docs/architecture.md` 第 36 节。

---

# 第四轮：未完善项闭环（2026-12-20）

基线 `87ab598`，台账见 [agent-gap-register.md](agent-gap-register.md)，五轮报告见
[agent-gap-five-round-report.md](agent-gap-five-round-report.md)。

## 1. 审批键盘安全操作

- `ChatUiSettings.ApprovalKeyboardShortcuts`（默认 true）→ `meta.chatUi` → 前端开关。
- 数字键 1-4 只选中；Enter 首次进入 3s 二次确认；Esc 先撤销确认、再按按拒绝处理。
- 输入框/文本域/富文本聚焦、IME 组合、Ctrl/Meta/Alt 修饰键不响应；无 `chat.approve` 直接不响应。
- 修复命令：`src/AgentHarness.Hosting/HarnessConfig.cs`、`ApiModels.cs`、`WebHostState.cs`、
  `frontend/src/App.vue`、`frontend/src/types.ts`。

## 2. 编辑重发与分支

- 新增 `SessionBranchEntity`（`ah_session_branches`，schema v22）与 `SessionBranchRepository`。
- 重放前保存整段会话快照；切换分支时先保存当前、再恢复目标；分支目录写入 StateBag 随会话持久化。
- 新增 `GET /api/sessions/{id}/branches`、`POST /api/sessions/{id}/branches/{bid}/switch`。
- 删除会话时清理分支；每会话最多 20 个快照；损坏 payload 返回 409 且不改会话。
- 前端：分支条 + 下拉切换；「从此处重试」改为「编辑重发」，确认文案说明原历史保存为分支。

## 3. 真虚拟滚动

- 新增 `frontend/src/components/VirtualTimeline.vue`：估算 + 实测高度前缀和、上下 overscan、
  ResizeObserver、上方高度变化补偿、`stickBottom` 贴底策略、按会话重置高度缓存。
- 替换 80 组窗口与“加载更早”；2100 条历史 DOM 约 10 行。
- 修复干跑中发现的“测量回调强制回底”问题（仅贴底时跟随）。

## 4. 离屏代码高亮

- `markdown.ts` 围栏只输出转义文本 + `data-lang` + `data-highlight-pending`，新增 `highlightCodeElement`。
- `MarkdownView.vue` 用 IntersectionObserver（200px 预取）在进入视口时高亮；复制仍读 data-copy 原文。
- 指标 `window.__ahHighlight = {blocks, highlighted}` 供验证。

## 5. 会话写权限收紧（干跑新发现）

- 问题：`dataScope=all` 的 viewer 可删除/重放/切换/回答他人会话。
- 修复：新增 `CanModifySession`，写操作要求会话归属；只读仍按 `CanAccessSession`。
- 覆盖端点：回滚、改名、重放、分支切换、删除、插话、取消、反问回答/跳过、恢复运行。

## 6. 多实例配置热重载

- `HarnessDatabase` 新增 `GetConfigVersionAsync/BumpConfigVersionAsync`（meta `config.version`）。
- `ConfigReloadService.ApplyAsync` 成功后递增版本；`WebHostState` 记录本实例已知版本。
- 启动后运行 `WatchExternalConfigAsync`：默认每 5s（`web.configWatchSeconds`）比较版本；
  无运行会话时重新加载并应用；失败保留旧运行时，同版本 30s 内不重试。

## 7. 超长会话强制重载

- `ApplyConfigAndReloadAsync(config, force)`：force 时先 `CancelAllRuns` 并最多等 5s。
- `POST /api/admin/reload {force:true}`；普通重载仍返回 `applied=false` 并保留运行。

## 8. 弱网/断流

- `ChatUiSettings.StreamIdleTimeoutSeconds`（默认 45）→ 前端 1s 轮询，超时 abort。
- 断流后按 0.5/1/2s 退避 GET 会话详情；服务端已写入 run 终态则直接同步，否则补“连接中断”。

## 9. 测试与构建

- 单测 104/104（新增 `GapRegressionTests` 3 项）。
- 五轮 63/63：R1 16、R2 13、R3 8、R4 14、R5 12；证据 `evidence/gap-20261220-090854/`。
- 后端 `-warnaserror` 0 警告 0 错误；前端构建通过。

## 10. 回滚

- 新增表与接口可单独还原；关闭 `approvalKeyboardShortcuts` 即回到纯鼠标审批；
  前端可回退到窗口化列表（保留旧渲染结构）；配置轮询设 `web.configWatchSeconds=0` 即关闭。
- 正常对话/配置路径不经过回滚与降级分支。

## 11. Harness 执行效率（新周期，起点 HEAD `b8e5b483`）

本轮先加“中性计数器”再改代码，保证基线与优化后同口径可复现（`/api/admin/metrics`）。

### 11.1 改动

| 编号 | 内容 | 位置 |
| --- | --- | --- |
| O1 | 档案级装配指纹：全局配置（去掉 agents/agent/defaultAgent）+ 解析后档案 + 技能目录签名；指纹未变复用旧运行时 | `WebRuntimeComposer.cs`、`ConfigFingerprint.cs`、`WebHostState.AgentRuntimeEntry.Fingerprint` |
| O2 | 技能扫描缓存：SKILL.md 路径/mtime/size + 技能目录与 scripts 目录 mtime 生成签名，签名不变复用已解析技能 | `Skills/SkillScanCache.cs`、`Skills/SkillSources.cs` |
| O3 | MCP 并行加载：同一档案内多服务器并行连接与 `tools/list`，结果按配置顺序合并；必需服务器失败时释放已加载连接 | `Agent/HarnessAgentFactory.cs` |
| O4 | `/api/meta` 按档案加锁（替换全局锁）；项目规则 2s TTL 缓存，配置应用/参数变更时清空 | `WebHostState.cs` |
| O5 | SSE 批量写出：一次取完当前就绪事件后合并 flush | `ApprovalBroker.cs`（SseWriter） |
| O6 | 已是默认档案时跳过 `SetDefaultAsync` 的双写事务 | `AdminEndpoints.Agents.cs` |

配套度量：`HarnessMetrics`（Core）+ `GET /api/admin/metrics`（`system.database` 权限）+ 请求级 `http.ms`
+ `agent.put.dbwrite.ms`，用于区分“服务端装配慢”与“SQLite 写慢”。

### 11.2 数据（同脚本、同机器）

| 指标 | 基线 | 优化后 |
| --- | --- | --- |
| 单次保存重建档案 | 4 | 1 |
| 5 次保存 `factory.build` | 20 | 5 |
| 5 次保存 `mcp.server.load` | 20 | 5 |
| 5 次保存 `skills.scan` / 读盘 | 20 / 20 | 10 / 1 |
| 60 次热 `/api/meta` 规则刷新 | 60 | 8 |
| `PUT` 中位时延 | 218.6 ms | 194.5 ms |
| `/api/meta` 热 p50 | 8.69 ms | 8.52→8.36 ms |

### 11.3 正确性与回滚

- 指纹计算失败（序列化异常）返回空串 → 一律全量重建，绝不误复用。
- 复用条目不计入失败清理列表；仅释放本次新建的运行时，避免误释放正在服务的连接。
- 技能缓存签名包含 `SKILL.md` 与目录/scripts mtime，内容或脚本变化都会失效；容量上限 64 个目录。
- 回滚方式：删除 `SkillScanCache` 调用、去掉指纹复用分支、MCP 改回串行、SSE 改回逐帧写，
  四处互不依赖，可单点还原；不影响存储结构与接口契约。

### 11.4 测试

- 单测 110/110（新增 `SkillScanCacheTests` 6 项：签名稳定性、内容/脚本变化失效、缓存复用、缺失目录、计数器）。
- 五轮 82/85（0 失败、3 项未验证），见 `docs/agent-e2e-five-round-report.md`。

## 12. 未验证项闭环（2026-12-20）

目标：把上一轮 8 个未验证项逐项闭环，先可行性判定再实现/验证，禁止把本地桩写成真实厂商。
详细台账：[agent-unverified-closure.md](agent-unverified-closure.md)；五轮：[agent-unverified-five-round-report.md](agent-unverified-five-round-report.md)。

### 12.1 代码改动

| 项 | 改动 | 风险 |
| --- | --- | --- |
| 大输出 | `ToolOutputBudget.HardCaptureChars` 2M→24M；spill 单文件 1M→24M；`Save` 64KB 流式写盘；`Read` 按 offset 分块（单次 ≤32k）；`read_tool_result` 不二次落盘；新增 spill 计数器 | 峰值内存随捕获上限增长，已用 20MB/26MB 压测（峰值 RSS 402.8MB） |
| 超时语义 | `ToolExecutionMiddleware` 区分“本层 CTS 到期”与“下游取消”：下游超时不再误报 120s，也不再无意义重试 | 仅错误文案与重试分支，状态仍为 TimedOut |
| 复制智能体 | 新增 `POST /api/admin/agents/{id}/duplicate`、RBAC `agents.create`、`agent.duplicate` 审计、配置页按钮/对话框 | 新端点，删除即回滚；不复制密钥与默认标记 |
| 测试支撑 | Mock 增加“调用工具 <名称> <JSON>”钩子 | 仅离线 Mock；真实模型路径不受影响 |

### 12.2 数据

| 指标 | 结果 |
| --- | --- |
| 1MB / 5MB / 20MB spill 文件字节 | 1,052,100 / 5,250,245 / 20,976,052（与工具输出完全一致） |
| 模型可见预览 | ≤2,102 字符（严格有界） |
| 分块回读 | offset=700,000、8000 字符逐字符一致；单次上限 32k |
| 26MB 输入 | 落盘 24,000,060 字节 + “单条上限”标记 |
| ΔRSS（1/5/20MB） | 11.2 / 28.2 / 162.1 MB |
| 双实例热重载 | ≤15s；并发保存 [200,200]；configVersion=11 |
| `/api/meta` p50 / 首 token | 4.5ms / 0.007s（Mock） |

### 12.3 测试与结论

- 单测 117/117；五轮 129/129（0 失败、0 未验证）。
- 旧库迁移 72/72（v14/v16/v19/v20 → v22）。
- 真实第三方远程 MCP（DeepWiki）已验证；本地独立进程覆盖鉴权/`${VAR}`/超时/重连/1MB。
- 真实厂商模型（无密钥）、MySQL/PostgreSQL、容器隔离、真机：环境阻塞，未计入通过。

## 13. 高并发多实例写入治理（2026-12-20，schema v23）

### 13.1 审计发现（先不改代码）

全链路审计记录在 [multi-instance-write-analysis.md](./multi-instance-write-analysis.md)。核心 P0：

1. **配置丢失更新**：5 张配置表无版本列，两个实例并发保存后写覆盖先写，且回滚是无条件回写。
2. **事件 `MAX+1` 竞态**：唯一索引只保证“不重复”，冲突后仅重试一次，压力下事件失败/丢失。
3. **后台任务跨实例重复**：任务 ID 进程内自增会撞主键；实例启动把其他实例 running 任务全部标 interrupted；
   无租约/心跳，无法区分“孤儿”和“别人正在执行”。
4. **配置版本读改写**：`ah_meta.config.version` 的 `SELECT+UPDATE` 会少记版本，其他实例漏掉热重载。
5. **告警 check-then-insert**：`DedupKey` 无唯一约束/无锁，并发产生重复通知。
6. **SQLite 未开 WAL**：写冲突直接 `database is locked`；进程内 `SemaphoreSlim` 不能跨进程。
7. **同会话并发**：两个实例/两个请求各自持旧 payload 快照，后写覆盖，消息丢失；同进程并发还会
   触发 `Collection was modified`。

### 13.2 改动清单

| 层 | 文件 | 改动 |
| --- | --- | --- |
| 数据模型 | `Entities.cs` | 5 表 `Version`；后台任务 `LeaseOwner/LeaseUntil/HeartbeatAt/Attempt`；新增 `ah_config_changes`/`ah_instances`/`ah_idempotency_keys`/`ah_session_leases` |
| 数据库初始化 | `HarnessDatabase.cs` | schema v23；SQLite WAL/synchronous/busy_timeout；`Default Timeout=30`；命名锁事务；配置变更记录/查询；`CreateIsolatedClient()` |
| 重试 | `DbRetry.cs` | 指数退避 50ms 起 + 全抖动；识别 SQLite busy/locked、PG 40001/40P01、SQL Server 1205、超时/连接抖动 |
| 配置仓储 | `ConfigRepositories.cs` | 5 类 `UpdateAsync(entity, expectedVersion)` 条件更新；默认档案切换事务内版本校验 |
| 事件 | `SqlSugarSessionEventStore.cs` | 事务内 Seq 分配 + 幂等去重 + 唯一索引 + 6 次退避重试；`AppendOnceAsync` 短事务 |
| 后台任务 | `BackgroundAgents.cs` | 全局唯一 ID；数据库租约认领/心跳/过期回收；调度器按空闲槽认领；`AnyRunning` 阻止热重载释放运行时 |
| 后台仓储 | `BackgroundTaskRepository.cs` | 条件 UPDATE 认领/续租/回收/带租约回写；每次操作用 `CopyNew()` 独立客户端 |
| Web 中间件 | `MultiInstance.cs` | 幂等键中间件；配置变更记录中间件；实例心跳；会话执行闸门；多实例诊断端点 |
| Web 宿主 | `Program.cs` | 注册中间件/实例心跳；新轮询器（变更表 + 分类失效 + 去抖 + 抖动）；会话执行闸门前置 |
| 配置 API | `AdminEndpoints.*`/`ModelAdminApi.cs` | DTO 返回 `version`；PUT 读取 body `version`/`If-Match`；冲突 409+ETag；成功 ETag；回滚带版本条件 |
| 前端 | `ConfigCenter.vue`/`types.ts`/`Api` | 保存回传 `version`；409 提示“已被其他实例修改，已刷新”并刷新列表 |
| 前端 | `SystemView.vue`/`api.ts` | “多实例写入”卡片：实例数、重复 Seq、冲突、重试、锁等待、租约回收 |
| 测试 | `OptimizationRegressionTests.cs` | 内存 Store 支持租约语义；断言改为“过期才回收”和“全局唯一 ID” |
| 验证 | `scripts/multi_instance_rounds.py` | 真实双进程 + 真实 HTTP + Playwright 五轮；R1-R5 与 10 分钟长稳 |

### 13.3 设计取舍

- **配置版本**：用整型 `Version` 条件更新，而不是数据库行版本（rowversion），保证 SQLite/PG/MySQL 语义一致。
- **配置版本号**：从 `ah_meta` 读改写改为 `ah_config_changes` 自增 Id，天然单调；`ah_meta.config.version`
  继续同步，兼容旧脚本/诊断。
- **后台任务语义**：选择“至多一次”——过期 running 标记 interrupted，不自动重跑，避免重复副作用；
  queued 任务可被任意实例认领，保证重启恢复。
- **会话执行**：选择“读取前加锁 + 冲突 409”，而不是事后合并 payload；合并难以处理分支/工具结果更新，
  且会让删除/回滚语义模糊。
- **SQLite**：WAL + busy_timeout + 短事务 + 退避重试，保证正确性；不承诺写吞吐。
- **独立客户端**：后台任务/心跳等长生命周期 `Task.Run` 使用 `CopyNew()`，避免 SqlSugarScope 的
  AsyncLocal 上下文共享导致 `sqlite3_stmt` 已释放。

### 13.4 数据

| 指标 | 结果 |
| --- | --- |
| 构建 | 0 警告 0 错误（`-warnaserror`） |
| 单测 | 117/117 |
| 五轮请求 | R1 80 + R2 若干 + R3 若干 + R4 980；R4 全部 200 |
| R4 p50/p95/p99 | 61.78 / 2914.85 / 4828.13 ms |
| R4 错误率 | 0.00% |
| R2 配置冲突 | [200, 409]，落库值=200 写入 |
| R2 事件 | 55 事件 / 55 唯一 Seq，history=22（11 成功×2） |
| R2 后台任务 | 20 个，A/B 各 10，`Attempt=1`，全部 completed |
| R3 外部锁 3s | 6/6 成功，max 4211.26ms |
| R3 租约过期 | interrupted，Attempt=1，不重复执行 |
| R4 长稳 | 600s，720/720 成功，p99 755.38ms |
| 完整性 | 重复 Seq=0、重复通知键=0、后台重复 child=0、过期租约=0 |

### 13.5 结论与限制

- 原审计中的 P0 全部关闭：配置丢失更新、事件序号竞态、后台重复执行、任务 ID 冲突、启动误标中断。
- 新增的 409 语义（配置版本、会话忙、幂等在途）均在前端/客户端可解释、可重试。
- SQLite 仍是单写者；本次证明正确性/恢复性，不证明吞吐线性扩展。
- PostgreSQL 环境无法安装（apt 镜像网络不可达），代码保持数据库无关但未做真实服务端验证。
- 后台任务至多一次、多实例首次种子、文件快照目录仍是已知限制，详见五轮报告第 9 节。

## 26. 核心缺口合并与修复（2026-12-20，schema v24）

> 起点 `main@cf2768a`；台账 [core-gap-register-v2.md](core-gap-register-v2.md)；
> 五轮 [core-gap-five-round-report.md](core-gap-five-round-report.md)（38/38）。

### 26.1 台账复核结论

合并 8 份文档后共 33 项：本轮开始时未修复 5 项、部分修复 2 项、已修复待抽查 15 项、
设计取舍 5 项、环境阻塞 6 项。逐项对照当前代码与运行态，未发现“文档已修但代码缺失”的虚报；
相反发现两处文档未记录的新问题：

1. 并发启动时 `HarnessDatabase.SetMeta` 的 check-then-insert 会触发 `ah_meta.Key` 唯一约束，
   导致其中一个实例启动失败；
2. 启动锁若用 `DateTime` 存 SQLite，跨时区读回可能被解释为本地时间，导致锁“立即过期”。

两处均已修复：`SetMeta` 改为 UPDATE→INSERT→冲突再 UPDATE；启动锁改用 Unix 毫秒 `long`。

### 26.2 修复项

| 编号 | 改动 | 关键点 |
| --- | --- | --- |
| S01 | 启动种子数据库租约 | `ah_startup_locks`；条件 UPDATE 抢占过期锁 + INSERT 竞争；等待 `seed.lockWaitSeconds` 后跳过；租约 10 分钟 |
| S02 | 配置热重载挂起队列 | 运行中保存返回 200 `queued=true`；后台 5s 轮询空闲自动应用；`/api/admin/config/pending`；前端待应用横幅 |
| S03 | 后台任务显式重试 | `POST /api/background-tasks/{id}/retry`；终态条件回队、Attempt+1；重复/租约冲突 409；前端“重试任务” |
| S04 | 共享目录启动自检 | checkpoints/spill/实例日志探针；跨实例可见性；WARN + `storage` 指标；实例日志目录隔离 |
| S05 | 保留/配额清理 | 事件按天整段、总量按最旧会话、分支每会话上限、检查点按天；`retention` 租约；手动/定时入口 |
| S06 | SQL Server DDL 重新生成 | CLI `--emit-sqlserver-schema`，35 表/35 主键/128 默认值/66 索引/404 描述 |
| S07 | 审批规则自助撤销 | `/api/approval-rules/mine` 列表/删除；仅本人 session/agent 规则，global 仍需 `approval.rules`；个人中心 UI |

### 26.3 五轮数据

| 轮次 | 结果 | 关键证据 |
| --- | --- | --- |
| R1 | 12/12 | schema v24、35 表、存储自检、重试 200/409、审批撤销、DDL 35 表 |
| R2 | 8/8 | 并发冷启动无重复；持锁 40s 时 wait=1；运行中保存 `queued=true`，结束后/取消后自动应用 |
| R3 | 10/10 | 跨实例重试 Attempt=2；租约 409/回收后 200；A 检查点 B 可读；分支 55→50，旧事件清零，近期保留 |
| R4 | 5/5 | 外部锁 3s 6/6；kill B 重启；租约回收；挂起配置跨重启应用；integrity 全 0 |
| R5 | 3/3 | 登录/对话/配置/通知/日志；主题三态持久化；320/390/1024/1440 无溢出 |

构建 0 警告 0 错误；单测 117/117；前端构建通过。

### 26.4 仍存限制

- SQLite 单写者不变；本轮证明正确性与可恢复性，不证明写吞吐扩展。
- 后台重试是显式的新 Attempt，不自动重跑；进程被杀时 running 仍先标记 interrupted。
- 保留清理默认保守（180 天事件、50 分支/会话、30 天检查点、7 天近期保护），需按业务调整。
- 共享目录只验证同机可见；跨机 NFS/对象存储、PostgreSQL/MySQL、真实厂商模型仍为环境阻塞。

---

## 27. 多智能体核心模块：Team 编排、独立子运行与五轮验证（2026-12-20，起点 HEAD `6eaef74`，schema v25）

### 27.1 目标

在不复制 Agent 运行时的前提下，新增可用的多智能体闭环：团队定义、三种编排、运行树、独立子会话、
预算/取消/暂停/恢复、租约恢复、RBAC/审计、API/SSE 与前端监控。

### 27.2 实现

| 层 | 内容 |
| --- | --- |
| Core | `TeamModels`、`TeamValidation`、`TeamBudget`/`TeamRunControl`、`TeamOrchestrator` + 三种策略 + 注册表 |
| Data | 7 张表（teams/members/runs/agent_runs/handoffs/artifacts/events）；TeamRepository、TeamRunRepository；schema v25 |
| Web | `TeamRuntimeFactory`（收窄运行时）、`TeamMemberAgentExecutor`（独立子会话）、`TeamRunManager`（租约/心跳/回收/暂停/取消）、`TeamApi`、`TeamRunHub` |
| 前端 | `TeamCenter.vue`、`api.ts`、`types.ts`、`App.vue`；团队/运行双 Tab、监控抽屉、窄屏卡片、键盘可达 |
| 安全/种子 | `teams.*` 权限与菜单、`demo-supervisor` 种子、审计 Kind=teams |

### 27.3 验证

- 构建 0 警告 0 错误；单测 133/133。
- API/SSE 五轮 97/97（R1 32、R2 18、R3 18、R4 16、R5 13）。
- 进程级 4/4：租约未过期重启 → interrupted；子运行同步 interrupted；queued 重新调度；租约冲突一致终态。
- UI 7/7：1440/1024/390/320 无横向溢出，亮/暗，键盘 Enter 打开编辑，监控树/时间线/输出/预算。
- 详见 [multi-agent-five-round-report.md](./multi-agent-five-round-report.md)。

### 27.4 修复

| 问题 | 修复 |
| --- | --- |
| 监督者可为唯一成员 | 校验增加“至少一个可交接的其他启用成员” |
| weight=0 被静默归一 | 直接 400 |
| 墙钟被判为 budget_exhausted | 墙钟优先 timedout |
| 重启早于租约到期导致永久 running | 10s 周期回收器 |
| 回收后子运行悬挂 | 同步 interrupted |
| 无权限返回 500 | 显式 403 JSON |
| 租约接管后终态事件冲突 | owner 写失败不广播，回收器补发 interrupted |
| viewer 可读他人运行 | 需 `teams.run` + DataScope=all |
| 事件 Seq 并发冲突 | 唯一冲突重试 + 每运行信号量 |

### 27.5 未实现/边界

群聊/辩论仅扩展点；嵌套团队工具未提供；跨实例逐 token delta 不广播；真实厂商模型、跨机共享库、
小时级压力未验证。取舍与需用户决策项见设计文档第 12-13 节。

### 27.6 种子与真实模型复验（2026-12-20）

| 项 | 结果 |
| --- | --- |
| 内置团队种子 | 新增 3 套 / 9 成员；`[IgnoreUpdateSeed]`；全新库 3/9、旧库补 2/6、重复 inserted=0、用户改动保留 |
| 种子单测 | `TeamSeedTests` 7 个；核心单测 142/142 |
| 真实模型 | Ollama `qwen2.5:0.5b`；sequential 3 调用 / 20.6s / 3,361 tokens；parallel 2 调用 / 13.7s / 2,094 tokens；supervisor 5 调用 + 2 交接 / 20.4s / 5,055 tokens |
| 无效 JSON | 桩返回非 JSON，落 `supervisor_decision_invalid` 事件并回退；不与真实模型成功数据合并 |
| 重复交接 | 显式选择已用成员时回退到未使用成员，交接原因标注“编排器回退选择” |
| 五轮 | 103/103；运行中 SIGKILL 后重启 `interrupted` + `run_complete` 落库 |
| UI | 1440/1024/390/320、亮暗、键盘；无横向溢出、无控制台错误 |

运行可见范围已确认（保持现状）：viewer 只能查看本人发起的团队运行。

### 27.7 多智能体 v2：能力补齐与故障修复（2026-12-20）

| 项 | 结果 |
| --- | --- |
| 群聊/辩论 | `MaxRounds` 1-20、按 SortOrder 轮转、辩论两方+评审、终止标记只看末行、连续无效发言 partial |
| 嵌套团队 | 成员 `teamId`；定义期团队环/自引用/重复委派/超深；运行期 MaxDepth；子团队独立 TeamRun、父预算封顶、usage 回传 |
| 检查点恢复 | `ah_team_run_checkpoints`；成员/轮次边界；租约过期有检查点自动续跑、无检查点 interrupted；`/recover`；已完成成员不重跑 |
| handoff | Pending/Accepted/Completed/Rejected；结构化 payload；brief 8000 截断；payload 16000 拒绝；自交/监督者回流/重复目标/环拒绝 |
| 种子 | 三套种子显式只读 `toolAllow`（5 个共有工具）；旧库仅补空值，不覆盖用户收窄 |
| 事件 | 里程碑全部落 `ah_team_run_events`；SSE afterSeq 跨实例续传；delta 仍本实例 |
| 五轮 | 82/82；UI 17/17；修复后连续两次全量通过 |
| 构建/单测 | 0 警告 0 错误；148/148 |
| 真实模型 | Ollama 环境阻塞，真实调用 0；Mock + 慢速桩单独统计 |

故障与修复：

| 问题 | 修复 |
| --- | --- |
| 种子只读工具含 default 未注册工具，监督者失败 | 收窄为 read_file/list_directory/search_files/grep/now |
| Mock 回显简报 `[[FINAL]]` 导致辩论首轮终止 | 终止标记只匹配最后一行 |
| 辩论评审无 `team_message` | 评审后补发事件 |
| `[SugarTable]` 并入 XML 注释，事件落到 `TeamRunEventEntity` | 恢复注释换行，表名回到 `ah_team_run_events` |
| `TeamRepository.UpdateAsync` 漏写 `MaxRounds` | 补齐更新列 |
| 乐观锁测试用 `version-1` 在 Version=0 时无效 | 测试改用 `version+1`，服务端行为不变 |

### 27.8 P0/P1 追溯复核（2026-12-20）

新增 `docs/multi-agent-p0p1-traceability.md`，逐项复核缺口 ID、设计、数据模型、API、运行时、事件、UI、权限、种子与证据。

| 项 | 结果 |
| --- | --- |
| P0/P1 落实 | 6/6（群聊/辩论、嵌套、检查点、handoff、跨实例里程碑、种子收窄） |
| 部分（取舍） | 2（类型化状态、可观测性指标导出） |
| P2 未实现 | 1（团队级 ACL） |
| 主五轮 | 82/82 |
| 追溯补充 | 40/40（迁移、种子、嵌套预算/取消、无检查点中断、handoff rejected、轮次边界） |
| UI | 20/20（含从检查点恢复、交接状态可见） |
| 单测/构建 | 150/150；0 警告 0 错误 |

本轮映射缺口修复：

| 问题 | 修复 |
| --- | --- |
| 群聊/辩论 `MaxRounds=0` 可保存 | 校验要求 1-20（`TeamValidation.cs`） |
| cancel 竞态返回 409 而运行已取消 | 先条件 UPDATE 终态，再取消令牌（`TeamRunManager.CancelAsync`） |
| 交接状态 UI 只有 from→to | 交接行增加状态标签与“含上下文包” |
| 取消后日志误报 interrupted | 收尾失败先读终态，已 cancelled 记 info |

真实模型：Ollama 仍不可用，真实调用 0；Mock + 慢速桩单独统计。

### 27.9 P0 架构审计与加固（2026-12-20）

新增 `docs/multi-agent-p0-architecture-audit.md`，只审 P0 三条链路，逐段写输入输出/状态迁移/失败分支/幂等/锁/可观测，并明确回答“P0 是否全部落实”：修复前部分落实，修复后全部落实（2 项保留限制）。

| 架构问题 | 修复 |
| --- | --- |
| 群聊/辩论轮内崩溃重放整轮 | `TeamCheckpointState.RoundStep` + 每发言落检查点（`TeamModels.cs`、`TeamOrchestrator.cs`） |
| 终止只靠末行标记 | 规范化文本 + 连续重复熔断 + `team_repeat_detected` |
| 轮次预算滞后、截断仍报 completed | 轮次前 `CheckBudget` + `team_round_budget`；截断改报 `budget_exhausted` |
| 固定发言顺序 | 按轮轮转（`(round + step) % count`） |
| 检查点与事件两次写 | `AppendCheckpointAndEventAsync` 单事务 |
| 检查点无上限 | 每运行保留 24 条 |
| 辩论裁决可重放 | 裁决后 `RoundStep=1`，恢复跳过评审 |
| 被引用团队可删除/停用 | 409 `team_referenced`；启用引用方存在时禁止停用 |
| 改图不校验引用方 | `ValidateReferrersAsync` 对直接引用方重跑环/深度/重复委派 |
| 并行嵌套预算超支 | `TryReserveTokens`/`ReleaseReservation`，子预算=预留额度 |
| `MaxDepth` 可被绕过 | 深度上限沿链取小，运行期二次校验 |
| 父恢复与旧子运行重复 | `InterruptDescendantsAsync` + `team_descendants_superseded` |
| 恢复不校验配置 | `TeamFingerprint`，不一致 `failed` + `config_fingerprint_mismatch` |
| recover 租约/拒绝不可观测 | `run_lease_active` + 三类 `team_run_recover_rejected` |
| 无聚合指标 | `GET /api/team-runs/metrics` |
| 子运行不可按父查 | `GET /api/team-runs?parentRunId=` |
| UI 不展示新事件 | 时间线新增轮内步骤/重复/轮次预算/父恢复回收/恢复拒绝/重试 |

数据：HTTP/SSE 84/84、Playwright 14/14、单测 159/159、构建 0/0。真实模型仍为 0（Ollama 不可用，未重复下载）。

### 27.10 断流提示误报修复（2026-12-20）

问题：用户在 ask_user 卡片填写超过 45s，界面出现“连接中断，本轮已在服务端结束（cancelled），已同步终态。”，本轮被取消。

根因：SSE 每 5s 的 `: ping` 心跳未被前端计入活跃（只认 `event:` 数据帧）→ 空闲计时到 45s 主动 abort → 服务端把请求断开映射为 `disconnect` 并取消运行 → 断流核对把 `cancelled` 原样展示。

修复：
- `streamChat` 增加 `onActivity`，任何字节到达即重置空闲计时（覆盖心跳）。
- 等待审批/反问期间不判定空闲，用户思考多久都不会取消。
- 断流核对文案按 `terminationReason` 区分 `disconnect`/`user_cancel`/`error`，并提示可重试。
- `RunStatsDto` 暴露 `TerminationReason`，历史运行可解释。
- 新增回归脚本 `scripts/e2e_chat_idle_heartbeat.py`。

验证：R1-R5 共 41/41（含 55s 等待、慢模型 50s、跳过、用户停止、权限、重启/双实例、亮暗与响应式）；构建 0/0；单测 165/165。

### 27.11 反问自由回答（2026-12-20）

问题：模型一次生成 6 个反问问题时，`ask_user` 直接失败并提示“一次最多提 5 个问题”；选择题没有“其他”就无法按实际情况回答。

根因：`MaxQuestions=5` 硬失败；`allowOther` 依赖模型显式声明；选择题要求命中预设 value；confirm 拒绝说明文本。

修复：
- 题目上限 5→10，超限截断并在工具结果告知模型，不再整条失败。
- 选择题始终提供“其他/自定义回答”，不再要求命中预设 value；单选自定义优先。
- text 完全自由；confirm 可附说明并组合进答案。
- 自定义长度 200→1000；保留纯空白、总长、重复提交、超时/断流边界。
- 工具描述与系统提示明确允许自由回答；前端去掉“先点其他”的两步操作，补 IME 回车保护与补充说明输入。
- 运行终止清理遗留 pending 反问；切换会话清空上一会话卡片。

验证：R1-R5 共 50/50（含真实重启前后 R4、12 题截断、旧结构兼容、断流）；构建 0/0；单测 175/175。

### 27.12 单轮运行预算改为 1 小时（2026-12-20）

问题：截图提示「本轮运行已超过时间预算 600s，已停止继续调用模型；已产生的消息与检查点保留，可发送新消息继续。」用户要求把“需要等用户的那一段”放宽到 1 小时，并做五轮验证。

命中计时器（逐项排除）：
- 命中：`agent.runTimeoutSeconds`（`HarnessConfig.AgentOptions.RunTimeoutSeconds`，默认 600）→ `AgentRunOptions.MaxDuration` → `ChatClientAgent.IsRunBudgetExceeded`，提示文案唯一来源 `ChatClientAgent.cs` 的 `WarningEvent`。
- 未命中：前端 SSE 空闲 `web.chat.streamIdleTimeoutSeconds=45`（已有心跳/等待用户保护）、单工具 `toolTimeoutSeconds=120`、反问 `elicitation.timeoutSeconds=300`、审批 `web.approvalTimeoutSeconds=300`、JWT/会话。

修复：
- 默认值 600 → 3600（`HarnessConfig.cs`），注释与文档同步。
- 新增系统参数 `agent.runTimeoutSeconds`（种子值 `3600`，number，group=agent，可在 `/#/config/params` 查看/修改）；`RunTimeoutPolicy` 每次运行解析：档案/appsettings < 系统参数；`HARNESS_RUN_TIMEOUT_SECONDS` 仅测试缩短，不落盘。
- 键级范围校验：系统参数仅接受 `0`（不限制）或 `60-86400` 秒，非法值保存 400；appsettings 仍允许 0-86400 便于测试缩短。
- 运行时应用：`Program.cs` 每轮把生效预算写入 `AgentRunOptions.MaxDuration`；`0` 显式表示本轮不限制（修正此前“0 会回退到内置值”的语义）。
- 等待用户不计预算：新增 `UserWaitClock`，`ask_user` 与审批等待暂停计时；迁移/断流保护不变。
- `/api/config` 暴露 `agent.runTimeoutSeconds / runTimeoutSource / runTimeoutParamKey / runTimeoutRange`，便于断言与排查。

验证：五轮真实 HTTP/SSE + Playwright 共 72/72，见 `docs/test-report.md` §19；构建 0/0；单测 194/194。
