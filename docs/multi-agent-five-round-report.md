# 多智能体五轮测试报告（AgentHarness · feature/multi-agent）

- 起点：`main` HEAD `6eaef74991130df58ab9338a70fa1932eb93f375`
- 分支：`feature/multi-agent`（只提交/推送该分支，不合并 main，不强推）
- 环境：Linux / .NET 11 / ASP.NET Core / SqlSugar + SQLite（schema v25）/ Vue 3 + Vite
- 实例：5170（离线 Mock，主验证）、5171（第二实例，验证跨实例读取与历史回放）、5172（OpenAI 兼容慢速 stub，验证墙钟/预算/并发/重启）
- 账号：admin（全量）、operator1（可创建/运行、不可删除）、viewer1（只读）
- 真实浏览器：Chrome（`/opt/google/chrome/chrome`），1440 / 1024 / 390 / 320，亮色与暗色
- 结论：**自动化 97/97 通过；进程级恢复/租约 4/4 通过；单测 133/133 通过；UI 检查 7/7 通过；构建 0 警告 0 错误**

> 说明：本报告只记录实际执行过的验证。未能用真实厂商模型、跨机共享库或群聊/辩论策略验证的内容单列在“限制与未验证项”，不计入通过。

---

## 1. 测试方法

1. 所有 API 断言走真实 HTTP（Python urllib），不直接调用内部类。
2. 团队/运行事件走真实 SSE（`GET /api/team-runs/{id}/events`），包含 `id:` 持久化序号、历史回放、实时帧。
3. 逐 agent 输出、工具、审批、交接、预算与终态均从运行详情与事件流读取并交叉校验。
4. 慢模型通过本地 OpenAI 兼容 stub 提供固定 8s 延迟与 `usage`（600+400 tokens），用于稳定制造墙钟、token 预算与并发占用，不使用测试专用后门。
5. 进程崩溃用 `kill -9`，随后立即在同一端口重启（租约尚未过期），验证恢复器是否能补做回收。
6. 每轮失败修复后**整体重跑 R1-R5**；本报告数据来自最后一次全量重跑。

运行入口：

```bash
# 单测
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj

# 五轮 API/SSE
python3 /tmp/rounds.py

# 浏览器
node /tmp/e2e/ui-check.js
```

---

## 2. 架构与实现落点（摘要）

| 层 | 实现 | 关键点 |
| --- | --- | --- |
| 定义与校验 | `src/AgentHarness.Core/MultiAgent/TeamModels.cs`、`TeamValidation.cs` | Team/成员/角色/权重/预算；工具、技能、MCP 只能收窄；监督者必须另有可交接成员 |
| 编排引擎 | `src/AgentHarness.Core/MultiAgent/TeamOrchestrator.cs` | sequential、parallel fan-out/fan-in、supervisor + handoff；策略注册表可插拔；交接环/自身交接拒绝 |
| 预算与控制 | `src/AgentHarness.Core/MultiAgent/TeamBudget.cs` | token/墙钟/交接单调记账；成员数/并发/深度启动前校验；CTS 取消树 + 暂停/恢复 |
| 持久化 | `src/AgentHarness.Data/TeamEntities.cs`、`Repositories/TeamRepository.cs`、`Repositories/TeamRunRepository.cs` | 7 张表；租约认领/心跳/过期回收；事件序号冲突重试 |
| 运行宿主 | `src/AgentHarness.Web/TeamRunManager.cs` | queue→claim→orchestrate→complete；10s 回收器；暂停/恢复/取消；终态一致性 |
| 成员执行 | `src/AgentHarness.Web/TeamMemberAgentExecutor.cs`、`TeamRuntimeFactory.cs` | 每成员独立子会话与收窄运行时；不注入父会话历史；执行期工具边界拒绝 |
| API/SSE | `src/AgentHarness.Web/TeamApi.cs`、`TeamRunHub.cs`、`TeamContracts.cs` | 团队 CRUD、运行启动/停止/查询/运行树/产物；SSE 回放 + 实时 + 心跳；数据范围 |
| 前端 | `frontend/src/components/TeamCenter.vue`、`api.ts`、`types.ts`、`App.vue` | 团队/运行双 Tab，成员与策略配置，监控抽屉（树/时间线/逐 Agent 输出/预算），窄屏卡片与键盘可达 |
| 种子与 RBAC | `src/AgentHarness.Hosting/Seed/Seeds/TeamSeeds.cs`、`CoreSeeds.cs` | `demo-supervisor` 种子团队；`teams.view/create/edit/delete/run/cancel`；菜单 `multi-agent` |

### 2.1 数据模型

`ah_agent_teams` → `ah_agent_team_members` → `ah_team_runs` → `ah_team_agent_runs` → `ah_team_handoffs` / `ah_team_artifacts` / `ah_team_run_events`。

- `TeamRun` 保存 `TeamSnapshotJson`，团队后续修改不影响历史运行语义。
- `TeamRun` 状态：`queued/running/paused/completed/partial/failed/cancelled/timedout/budget_exhausted/interrupted`。
- `AgentRun` 状态：`pending/running/completed/failed/cancelled/skipped/timedout/budget_exhausted/interrupted`。
- 终态优先级：取消/超时 → 墙钟 `timedout` → 预算 `budget_exhausted` → fail_fast `failed` → 有完成有失败 `partial` → 全部完成 `completed`。

### 2.2 事件契约

`team_run_queued`、`team_run_started`、`team_run_start`、`team_agent_start`、`team_agent_delta`、`team_agent_reasoning`、`tool_start`、`tool_end`、`approval_required`、`approval_decided`、`handoff`、`task_complete`、`team_agent_retry`、`team_budget_warning`、`team_run_paused`、`team_run_resumed`、`warning`、`error`、`run_complete`。

高频 delta 只走内存 Hub；里程碑事件落 `ah_team_run_events` 并带运行内自增 `Seq`，SSE `id:` 可直接用于断线续传（`afterSeq`）。

---

## 3. R1：团队/成员 CRUD、配置校验、顺序编排、结果聚合

| # | 用例 | 结果 | 证据 |
| --- | --- | --- | --- |
| 1 | 团队列表与种子团队 | 通过 | `demo-supervisor`，supervisor，3 成员 |
| 2 | 创建顺序团队 | 通过 | 201，成员 m0/m1/m2 |
| 3 | 详情与版本 | 通过 | version=0，成员完整 |
| 4 | 更新名称 | 通过 | 200，version=1 |
| 5 | 过期版本更新 | 通过 | 409 `version_conflict` |
| 6 | 非法策略 | 通过 | 400，提示 Strategy |
| 7 | 重复成员 ID | 通过 | 400 |
| 8 | 权重 0 | 通过 | 400（修复后不再静默改为 1） |
| 9 | 工具越权（researcher 声明 write_file） | 通过 | 400，能力子集校验 |
| 10 | 不存在的 Agent | 通过 | 400 |
| 11 | 成员数超 MaxMembers | 通过 | 400 |
| 12 | 监督者缺少可交接成员 | 通过 | 400（修复后） |
| 13 | 配置选项能力目录 | 通过 | 返回 agents/tools/skills/mcpServers |
| 14 | 启动顺序运行 | 通过 | 202 |
| 15 | 顺序执行顺序 | 通过 | m0→m1→m2 |
| 16 | 结构化聚合 | 通过 | 3 个成员输出均落库 |
| 17 | 末成员结果作为摘要 | 通过 | summary 非空 |
| 18 | 每成员产物 | 通过 | artifacts=3 |
| 19 | 独立子会话 | 通过 | 三个不同 childSessionId |
| 20 | 预算快照回读 | 通过 | maxMembers/maxConcurrency 等一致 |
| 21-26 | 事件契约 6 类 | 通过 | queued/started/start/agent_start/task_complete/run_complete |
| 27 | SSE 持久化自增 id | 通过 | id 唯一且递增 |
| 28 | 团队分页 | 通过 | page/pageSize/total |
| 29 | 删除团队 | 通过 | 200 |
| 30 | 删除后 404 | 通过 | 404 |
| 31-32 | 监督者/顺序校验补充 | 通过 | 单测同源校验 |

**R1 小计：32/32**

---

## 4. R2：并行、监督者选择与交接、部分失败、并发上限

| # | 用例 | 结果 | 证据 |
| --- | --- | --- | --- |
| 1 | 创建并行团队 | 通过 | 201 |
| 2 | fan-out 全部完成 | 通过 | completed，4 成员 |
| 3 | 成员并发启动 | 通过 | 4 个 startedAt 在 70ms 内 |
| 4 | 并发上限写入预算 | 通过 | maxConcurrency=2 |
| 5 | 监督者运行 | 通过 | completed |
| 6 | 交接记录 | 通过 | 2 次 handoff |
| 7 | 交接字段完整 | 通过 | from/to/reason/brief |
| 8 | 监督者与 worker 均入树 | 通过 | supervisor+worker |
| 9 | 结果回传并汇总 | 通过 | summary 含 worker 结果 |
| 10 | 交接预算耗尽 | 通过 | budget_exhausted，error=交接预算耗尽（handoffs） |
| 11 | 交接数不超预算 | 通过 | maxHandoffs=1 → 1 |
| 12 | 部分失败 | 通过 | partial：ok=completed，bad(planner/ollama)=failed |
| 13 | 失败成员错误明确 | 通过 | 连接 ollama 失败信息 |
| 14 | 慢模型并行创建 | 通过 | 201 |
| 15 | 慢模型并行完成 | 通过 | 4/4 completed |
| 16 | 并发上限实测 | 通过 | 同时 running 最大 2 |
| 17 | 并发墙钟 | 通过 | 16.8s（2 批 × 8s） |
| 18 | 运行中删除团队保护 | 通过 | 409 `team_in_use` |

**R2 小计：18/18**

---

## 5. R3：递归/环/超深/超宽、预算、取消、超时、重启恢复、租约

| # | 用例 | 结果 | 证据 |
| --- | --- | --- | --- |
| 1 | MaxDepth=5 | 通过 | 400 |
| 2 | MaxConcurrency=17 | 通过 | 400 |
| 3 | MaxMembers=51 | 通过 | 400 |
| 4 | MaxRetries=4 | 通过 | 400 |
| 5 | token 预算耗尽 | 通过 | budget_exhausted，usage=600+400=1000 |
| 6 | 超限后不再启动成员 | 通过 | agentRuns=1，后续成员未执行 |
| 7 | 墙钟耗尽 | 通过 | timedout，约 3.0s |
| 8 | 子运行 timedout | 通过 | 两个 timedout |
| 9 | 运行中取消 | 通过 | 200 |
| 10 | 取消终态 | 通过 | cancelled |
| 11 | 取消传播 | 通过 | 子运行 cancelled |
| 12 | 终态再取消 | 通过 | 409 |
| 13 | 暂停 | 通过 | 200，paused |
| 14 | 暂停期间不启动新成员 | 通过 | 4s 内 agent 数不变 |
| 15 | 恢复 | 通过 | 200 |
| 16 | 恢复后完成 | 通过 | completed，2 成员 |
| 17 | 第二实例读取 | 通过 | 5171 读到 running 运行 |
| 18 | 第二实例历史 SSE | 通过 | 回放 queued/agent_start |
| 19 | 重启恢复（租约未过期） | 通过 | kill -9 后立即重启，约 19s 后 `interrupted` |
| 20 | 重启后子运行一致 | 通过 | agent 同步 `interrupted`（修复后） |
| 21 | queued 恢复 | 通过 | Attempt 1→2，重新调度并 completed |
| 22 | 租约冲突 | 通过 | 篡改 LeaseOwner 后 run/agent 均 `interrupted`，终态事件为 interrupted |

递归与环的补充说明：

- 成员没有“启动团队运行”的工具，无法从子运行递归创建团队，深度只有 `ValidateBeforeRun` 的结构化校验；`MaxDepth` 属于预留能力（当前恒为 0 层）。
- 交接环检测在编排器内：禁止自我交接；连续同一 `from->to` 超过 3 次判环；配合 `MaxHandoffs` 硬上限。HTTP 层无法让 Mock 监督者输出指定 JSON，因此环检测以单测覆盖，未伪造成 HTTP 通过。

**R3 小计：18/18（HTTP）+ 4/4（进程级）**

---

## 6. R4：权限、工具边界、审批、数据范围、窄屏/主题/键盘

| # | 用例 | 结果 | 证据 |
| --- | --- | --- | --- |
| 1 | viewer 查看团队 | 通过 | 200 |
| 2 | viewer 创建团队 | 通过 | 403 |
| 3 | viewer 启动运行 | 通过 | 403 |
| 4 | viewer 删除团队 | 通过 | 403 |
| 5 | operator 创建团队 | 通过 | 201 |
| 6 | operator 启动运行 | 通过 | 202 |
| 7 | operator 删除团队 | 通过 | 403（仅 admin 可删） |
| 8 | viewer 读取他人运行 | 通过 | 403（修复后：仅 `teams.run` + DataScope=all 可读全部） |
| 9 | admin 删除 operator 团队 | 通过 | 200 |
| 10 | 收窄工具团队创建 | 通过 | toolAllow=["now"] |
| 11 | 收窄后运行完成 | 通过 | completed |
| 12 | 未声明 write_file 未执行 | 通过 | 无 `tool_start/write_file`，无审批 |
| 13 | 写文件触发审批 | 通过 | `approval_required`，运行挂起 |
| 14 | 审批通过 | 通过 | 200 |
| 15 | 审批后完成 | 通过 | completed |
| 16 | 审计 | 通过 | `ah_config_changes` Kind=teams：create 78、update 5、delete 69、run 106、cancel 11 |
| 17 | 1440 亮/暗 | 通过 | overflow=0，tabs 团队/运行，无 console error |
| 18 | 1024 | 通过 | overflow=0 |
| 19 | 390 | 通过 | overflow=0，卡片渲染完整 |
| 20 | 320 暗色 | 通过 | overflow=0，卡片渲染完整 |
| 21 | 键盘可达 | 通过 | 卡片 `tabindex=0`，聚焦 outline=solid，Enter 打开“编辑团队”对话框 |
| 22 | 监控面板 | 通过 | 树 5 行、时间线 21 项、逐 Agent 输出、预算提示 |

**R4 小计：16/16（HTTP）+ 7/7（UI）**

---

## 7. R5：全量回归、压力与长稳

| # | 用例 | 结果 | 证据 |
| --- | --- | --- | --- |
| 1 | 旧单智能体对话 | 通过 | SSE run_start/delta/done |
| 2 | 对话工具调用 | 通过 | tool_start（time/now） |
| 3 | 技能渐进披露 | 通过 | list_skills → tool_start |
| 4 | MCP 工具发现 | 通过 | 返回 demo 工具列表（MCP=1） |
| 5 | 通知分页 | 通过 | 200 |
| 6 | 通知未读数 | 通过 | `{"unread":3}` |
| 7 | 会话列表 | 通过 | 190 条（累积测试会话） |
| 8 | 运行分页 | 通过 | total=95，pageSize=2 |
| 9 | 并发启动 8 个团队运行 | 通过 | 8/8 受理 |
| 10 | 压力下全部完成 | 通过 | 8/8 completed，运行树各 4 成员 |
| 11 | 长稳暂停/恢复/取消 | 通过 | cancelled，无悬挂成员 |
| 12 | 压力后健康 | 通过 | /api/health ok |
| 13 | 旧主题/布局 | 通过 | 与 R4 UI 检查合并验证 |

**R5 小计：13/13**

---

## 8. 失败修复记录（均由本轮测试暴露）

| # | 问题 | 修复 | 回归 |
| --- | --- | --- | --- |
| 1 | 监督者被显式指定为唯一成员时仍可创建，运行必失败 | `TeamValidation` 增加“至少一个可交接的其他启用成员” | R1 |
| 2 | 成员 weight=0 被 API 静默改为 1，绕过校验 | 去掉归一化，交由校验返回 400 | R1 |
| 3 | 墙钟耗尽被归类为 `budget_exhausted` | 墙钟优先返回 `timedout`，未启动成员标记 `timedout` | R3 |
| 4 | 重启发生在租约到期前时，运行永久停留 `running` | `TeamRunManager` 增加 10s 周期回收器（多实例条件 UPDATE 安全） | R3 |
| 5 | 回收运行后子运行仍 `running`，运行树悬挂 | 回收时同步把 pending/running 子运行标记 `interrupted` | R3 |
| 6 | 无权限读取运行返回 500 | `Results.Forbid()` 改为显式 403 JSON | R4 |
| 7 | 租约被接管时本实例仍广播 `run_complete(cancelled)`，与库内 `interrupted` 冲突 | 终态写入失败不再广播；由回收器补发 `run_complete(interrupted)` | R3 |
| 8 | viewer（DataScope=all）可读取他人运行树与产物 | 仅拥有 `teams.run` 且 DataScope=all 可读全部；viewer 仅本人运行 | R4 |
| 9 | 团队事件 Seq 并发冲突 | 唯一冲突重试 + 每运行事件信号量 | R1-R5 压力 |
| 10 | 390/320 表格裁切 | 窄屏卡片列表 + Enter 打开 | R4 UI |

---

## 9. 截图

| 文件 | 内容 |
| --- | --- |
| `docs/screenshots/multi-agent-01-teams.jpg` | 团队列表与操作入口 |
| `docs/screenshots/multi-agent-02-run-monitor.jpg` | 监督者运行监控：树 5 行、时间线 21 项、逐 Agent 输出、交接与预算 |
| `docs/screenshots/multi-agent-03-1440-light.png` | 1440 亮色团队页 |
| `docs/screenshots/multi-agent-04-runs-1440.png` | 1440 运行历史 |
| `docs/screenshots/multi-agent-05-monitor-1440.png` | 1440 监控抽屉 |
| `docs/screenshots/multi-agent-06-390-light.png` | 390 亮色卡片布局 |
| `docs/screenshots/multi-agent-07-320-dark.png` | 320 暗色卡片布局 |
| `docs/screenshots/multi-agent-08-1440-dark.png` | 1440 暗色团队页 |

UI 指标：1440/1024/390/320 的 `scrollWidth - innerWidth` 均为 0；没有 console error / pageerror。

---

## 10. 限制与未验证项（不写成通过）

1. **真实厂商模型未验证**：API/SSE 行为用离线 Mock 与本地慢速 OpenAI 兼容 stub 验证；真实 OpenAI/DeepSeek 的网络、限流、usage 差异不在本轮范围。
2. **token 预算依赖模型返回 usage**：Mock 返回 0 时不会触发 token 预算；本轮用 stub 的 1000 tokens 验证。真实模型 usage 缺失时预算只能按 0 计。
3. **交接环检测只到单测**：HTTP 层无法强制 Mock 监督者输出指定 JSON；代码路径与单测已覆盖，但未做 UI/HTTP 端到端环注入。
4. **递归深度是结构性防护**：成员没有启动团队的工具，`MaxDepth` 当前不会产生嵌套团队；若未来增加“团队工具”，必须重新验证深度与预算继承。
5. **群聊/辩论未实现**：仅保留策略接口与事件扩展点；本轮没有对应 UI 与测试。
6. **跨实例实时 delta**：里程碑事件可回放；逐 token delta 只在 owner 实例广播，其他实例需刷新/历史回放。
7. **进程恢复是“至多一次副作用”**：已开始的子运行不自动重放；恢复后为 `interrupted`，由用户决定是否重新发起。
8. **审批只验证 once**：session/agent/global 作用域沿用既有审批链路，未在团队运行中逐一重测。
9. **多机与数据库**：只在同机、共享 SQLite 下验证；跨机 NFS、PostgreSQL/MySQL、分布式锁未验证。
10. **压力规模有限**：8 个并发运行、单次长稳约数分钟；未做小时级压测与内存曲线。
11. **团队数据隔离按“运行归属 + 权限”实现**：团队定义本身对所有 `teams.view` 可见；没有按部门/团队的 ACL。

---

## 11. 结论

- 多智能体闭环已可用：定义 → 运行 → 编排 → 子会话 → 事件/SSE → 监控 → 取消/暂停/恢复 → 审计。
- 与现有单智能体运行时共用 Agent/工具/审批/会话/事件基础设施，没有引入平行运行时。
- 五轮测试最终全量通过；构建 0 警告 0 错误；单测 133/133。
- 需要用户决策的取舍见设计文档第 12 节与上节限制。
- 运行可见范围（已确认，保持现状）：viewer 只能查看本人发起的团队运行，代码行为不变。
