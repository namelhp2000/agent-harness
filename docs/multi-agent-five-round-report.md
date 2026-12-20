# 多智能体五轮测试报告（AgentHarness · feature/multi-agent）

- 起点：`main` HEAD `6eaef74991130df58ab9338a70fa1932eb93f375`
- 分支：`feature/multi-agent`（只提交/推送该分支，不合并 main，不强推）
- 环境：Linux / .NET 11 / ASP.NET Core / SqlSugar + SQLite（schema v25）/ Vue 3 + Vite
- 实例：5170（离线 Mock，主验证）、5171（第二实例，验证跨实例读取与历史回放）、5172（真实 Ollama `qwen2.5:0.5b` + 本地 OpenAI 兼容桩，验证真实编排/墙钟/预算/并发/重启）
- 账号：admin（全量）、operator1（可创建/运行、不可删除）、viewer1（只读）
- 真实浏览器：Chrome（`/opt/google/chrome/chrome`），1440 / 1024 / 390 / 320，亮色与暗色
- 结论：**最终全量自动化 103/103 通过；进程级恢复/租约 4/4 通过；单测 142/142 通过；UI 检查 7/7 通过；构建 0 警告 0 错误**（首次 97/97，补充种子与真实模型后第二次全量 103/103，见第 12 节）

> 说明：本报告只记录实际执行过的验证。真实厂商模型之外，本地 Ollama `qwen2.5:0.5b` 的真实编排数据单列在第 12 节；跨机共享库与群聊/辩论未验证的内容单列在“限制与未验证项”，不计入通过。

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

---

## 12. 种子与真实模型复验（2026-12-20，第二次全量五轮）

### 12.1 本轮变更

- 新增三套可幂等内置团队种子：`demo-supervisor`、`demo-sequential`、`demo-parallel`（9 个成员，全部引用内置 agent profile）。
- 补齐监督者可观测性：非法 JSON 决策落 `error/supervisor_decision_invalid`；显式选择已交接成员时回退到未使用成员，交接原因标记“编排器回退选择”。
- 新增 `TeamSeedTests` 7 个用例；核心单测 142/142。
- 真实模型使用本机 Ollama `qwen2.5:0.5b`（397 MB，支持 tools），临时档案/agent 测试后已删除。

### 12.2 种子与升级验证

| 场景 | 结果 |
| --- | --- |
| 全新库 | 插入 3 团队 / 9 成员；IsSystem=1、Enabled=1；schema v25 |
| 旧库补种（删两套新种子） | 插入 2 团队 / 6 成员；`demo-supervisor` 不变 |
| 用户改名 + 缺失并行种子 | 仅补并行；改名与自定义描述保留 |
| missing-only 重复执行 | teams/teamMembers `inserted=0`、`updated=0` |
| force 重跑 | 团队/成员仍 skipped，用户改动保留（`[IgnoreUpdateSeed]`） |
| 自然键/成员唯一 | 单测与数据库唯一索引双重保证 |
| RBAC | admin 全量；operator 可创建/运行/取消、删除 403；viewer 只读、运行 403、跨用户运行 403 |

### 12.3 真实模型调用数据

模型：`qwen2.5:0.5b`，provider=ollama，baseUrl=`http://127.0.0.1:11434`，连接测试 1.5s 通过。测试 agent 使用 `maxIterations=2`、`maxOutputTokens=96`、无工具。

| 编排 | 成员/调用 | 墙钟 | input | output | total | 结果 |
| --- | --- | --- | --- | --- | --- | --- |
| sequential | 3 agent runs | 20.6s | 3,127 | 234 | 3,361 | completed，三成员均有输出 |
| parallel | 2 agent runs（并发 2） | 13.7s | 1,902 | 192 | 2,094 | completed，两成员均有输出 |
| supervisor | 5 agent runs / 2 交接 | 20.4s | 4,851 | 204 | 5,055 | completed，两 worker 各一次、无重复交接 |

真实监督者曾输出 `"memberId":"lead"`（监督者自身）与 `"agent=ollama-worker"`（非 memberId），编排器均回退到未使用 worker；最终交接为 `lead→worker-a`、`lead→worker-b`，没有把回退结果计为“真实模型 JSON 成功”。

### 12.4 格式错误与回退（桩，单独统计）

- 桩模型固定返回 `not-a-json-decision`；监督者连续 3 次解析失败，每次落 `error/supervisor_decision_invalid`（curl SSE `afterSeq=0` 可回放 3 条），并回退到 `w1`、`w2`。
- 两次交接原因均为“监督者未选择可用成员，编排器回退选择”；运行最终 `completed`，摘要来自 worker 结果。
- 该组使用本地 OpenAI 兼容桩，不与 12.3 的真实模型成功数据合并。

### 12.5 五轮统计（第二次全量）

| 轮次 | 通过/总数 | 覆盖 |
| --- | --- | --- |
| R1 种子与配置 | 36/36 | 三套种子、幂等、成员/预算校验、CRUD、版本冲突、RBAC、分页、SSE 契约 |
| R2 顺序与并行 | 20/20 | 种子/临时团队顺序与并行、真实模型部分失败（ollama-worker + 缺失模型）、慢速桩并发上限 2、usage 记账 |
| R3 监督者与边界 | 18/18 | 监督者交接、交接预算、token/墙钟耗尽、取消树、暂停恢复、多实例历史 SSE、无效 JSON 回退 |
| R4 权限与稳定性 | 16/16 | viewer/operator/admin、跨用户运行 403、工具边界、审批、窄屏/主题/键盘 |
| R5 UI 与回归 | 13/13 | 团队/监控 UI、单智能体对话、工具、技能、MCP、通知、分页、8 并发、长稳 |
| **合计** | **103/103** | 真实 HTTP/SSE + 两个实例 + 真实模型 + 桩 |

进程级补充：

| 检查 | 结果 |
| --- | --- |
| 运行中 SIGKILL 5170，租约过期后重启 | TeamRun=`interrupted`，子运行 `interrupted`，事件 `run_complete` 落库 |
| 重启后健康 | 200，服务可继续接单 |
| 同一运行重复 pause/resume/cancel | 终态 409，无悬挂子运行 |
| 第二实例读取/回放 | 运行详情与历史 SSE 可读，权限口径一致 |

### 12.6 本轮失败与修复

1. 种子详情测试误读 `budget` 字段 → 改为团队 DTO 的 `maxConcurrency`。
2. 慢速桩首轮请求在新临时 agent 热加载后超时 → 重启实例预构建运行时；属于测试装配问题，不是编排缺陷。
3. 真实小模型输出非法 memberId 时无可观测证据 → 新增 `supervisor_decision_invalid` 事件（修复后复验）。
4. 真实监督者重复选择已交接 worker → `ResolveTarget` 跳过已使用成员，回退原因改为“编排器回退选择”（修复后复验，交接数从 3 降为 2 且不重复）。
5. 修复后整体重跑五轮，最终 103/103。

### 12.7 截图

- [团队列表（三套种子）](screenshots/multi-agent-01-teams.jpg)
- [监督者运行监控](screenshots/multi-agent-02-run-monitor.jpg)
- [1440 亮色](screenshots/multi-agent-03-1440-light.png)
- [1440 运行历史](screenshots/multi-agent-04-runs-1440.png)
- [1440 监控抽屉](screenshots/multi-agent-05-monitor-1440.png)
- [390 移动端](screenshots/multi-agent-06-390-light.png)
- [320 暗色](screenshots/multi-agent-07-320-dark.png)
- [1440 暗色](screenshots/multi-agent-08-1440-dark.png)

### 12.8 未验证/限制（不写成通过）

- 未验证 OpenAI/DeepSeek 等厂商真实模型；本轮真实模型仅 Ollama `qwen2.5:0.5b`。
- 真实模型只做了单轮 sequential/parallel/supervisor，没有做小时级长稳；小模型输出质量不代表大模型。
- 小时级压力、跨机共享数据库、PostgreSQL/MySQL 未验证。
- 群聊/辩论仍只有扩展点，无 UI/测试。
- 团队成员继承 agent 全部工具时，小模型可能误调用写工具进入审批等待；生产配置应显式收窄成员工具。

## 13. v2 五轮（2026-12-20，群聊/辩论 + 嵌套 + 检查点）

### 13.1 环境与真实模型说明

| 项 | 结果 |
| --- | --- |
| 服务 | 5170 / 5171 双实例，同一 SQLite（schema v26），`HARNESS_MODEL_PROVIDER=mock` |
| 真实模型 | **环境阻塞**：本轮无 `/tmp/ollama`、11434 无监听，未重新下载；真实模型调用记 0 |
| 模型替身 | 离线 Mock（全部编排轮次）+ 本地 OpenAI 兼容慢速桩（5199，可调 2/10/20s，用于超时、取消、SIGKILL 恢复） |
| 编排 API | 真实 HTTP；事件读取真实 SSE `GET /api/team-runs/{id}/events?afterSeq=` |
| 浏览器 | Playwright + 本机 Chromium 1228，1440/1024/390/320，亮/暗主题 |

不把 Mock/桩结果写成“真实模型成功”。下文的模型调用均为 Mock 或慢速桩，真实 Ollama 数据为空。

### 13.2 五轮统计（最终全量重跑）

| 轮次 | 通过/总数 | 覆盖 |
| --- | --- | --- |
| R1 矩阵/种子/配置/权限 | 22/22 | 三套种子与只读 toolAllow、群聊/辩论创建校验、MaxDepth=0 拒绝、创建嵌套、团队环拒绝、重复 ID、工具越权、viewer/operator RBAC、乐观锁 |
| R2 群聊/辩论 | 13/13 | 群聊有界轮次、summary、`team_message`/`team_checkpoint`/`run_complete` SSE、辩论两方+评审、空目标、缺失团队 |
| R3 嵌套 + 检查点 | 21/21 | 父子运行、`team_nested_start/complete`、子运行深度/成员、SIGKILL 5170 后 5171 自动从检查点恢复、已完成成员不重跑、恢复事件、手动 recover 409 |
| R4 故障与安全 | 17/17 | 墙钟超时、取消终态、监督者交接状态机、跨用户 403（详情/SSE）、未认证 401、跨实例 SSE/afterSeq、暂停后另一实例恢复 |
| R5 API 回归与并发 | 9/9 | agents/sessions/notifications/tools/skills/mcp 回归、分页、5 并发全部终态 |
| **合计** | **82/82** | 修复后连续两次全量通过 |

Playwright R5 UI 单列：

| 检查 | 结果 |
| --- | --- |
| 登录、多智能体页面、三套种子可见 | 通过 |
| 设计器含嵌套团队字段、策略含群聊/辩论、辩论显示最大轮次 | 通过 |
| 运行监控含运行树/时间线/预算 | 通过 |
| 暗色主题、1024/390/320 无横向溢出、窄屏卡片、键盘焦点、无控制台错误 | 通过 |
| **UI 合计** | **17/17** |

### 13.3 关键运行证据

- **群聊**：`MaxRounds=2`、2 成员，运行 `completed`；`team_message` 逐轮出现，`team_checkpoint` 每轮一条，Agent 数 ≤ 4。
- **辩论**：`pro → con → judge` 三段均落 `ah_team_agent_runs`；评审发言进入 `team_message`；summary 为评审结论。
- **嵌套**：父运行 `completed`；事件 `team_nested_start` / `team_nested_complete` 带 `childRunId`；子运行 `parentRunId=父`、`depth=1`、2 个成员；父成员结果完成。
- **SIGKILL 恢复**：慢速顺序团队（fast=Mock，slow=慢速桩 10s）。kill 5170 后，5171 在租约过期后自动重新排队；最终 `completed`，`fast` 成员 AgentRun 计数 = 1（未重跑），`slow` 恢复后完成；`team_run_recovered` 与历史 `team_checkpoint` 可由 SSE 回放。
- **超时/取消**：墙钟 2s 的运行落 `timedout`；20s 慢速运行取消后落 `cancelled`。
- **handoff**：监督者运行 `completed`；事件状态含 `completed`，无 `fromMemberId == toMemberId`；重复目标/自交/超大载荷由单测覆盖。
- **跨实例/权限**：5171 回放 5170 运行事件；`afterSeq` 续传无重复；viewer 读他人运行与 SSE 均 403；未认证 401。
- **并发**：5 个群聊运行全部到达终态，无永久 running。

### 13.4 修复项（修复后整体重跑）

1. **种子工具收窄过度**：初版只读列表包含 `todos_get_remaining` / `memory_*` / `get_agent_mode`，default 档案运行时未注册，监督者成员直接失败。收窄为 5 个三档案共有工具；旧库启动仅补齐空 `ToolAllowJson`。
2. **终止标记误判**：Mock 回显简报中的 `[[FINAL]]` 导致辩论首轮即终止。改为只检查输出最后一行。
3. **辩论评审无事件**：评审发言进入转录但未发 `team_message`；已补事件。
4. **事件表名回退**：`[SugarTable]` 被误并入 XML 注释，SqlSugar 落到 `TeamRunEventEntity` 表；已恢复 `ah_team_run_events`。
5. **团队更新漏字段**：`UpdateAsync` 未写 `MaxRounds`；已补。
6. **乐观锁测试口径**：新建团队 Version=0，测试用 `version-1` 无法制造冲突；改为 `version+1`，服务端行为未变。

### 13.5 截图

- [监控抽屉（亮色，含运行树/时间线/预算）](screenshots/multi-agent-v2-monitor-light.png)
- [1440 亮色](screenshots/multi-agent-v2-1440-light.png)
- [1440 暗色](screenshots/multi-agent-v2-1440-dark.png)
- [1024 暗色](screenshots/multi-agent-v2-1024-dark.png)
- [390 暗色](screenshots/multi-agent-v2-390-dark.png)
- [320 暗色](screenshots/multi-agent-v2-320-dark.png)

### 13.6 未验证/限制（不写成通过）

- **真实 Ollama/厂商模型未运行**：本轮环境阻塞，真实模型数据为空；Mock 与慢速桩不计为真实模型。
- 群聊/辩论的模型质量、长上下文退化未验证；只有有界性与协议正确性证据。
- 嵌套团队只验证一层与深度校验；多层（2-4 层）未做真实运行。
- 成员内部副作用不幂等；群聊半轮崩溃会重跑该轮。
- 跨实例逐 token delta 不广播；只有里程碑事件与 `afterSeq` 续传。
- 团队级 ACL、OpenTelemetry 指标未实现。
- 小时级长稳、跨机共享库、PostgreSQL/MySQL 未验证。

## 14. v3 追溯复核五轮（2026-12-20）

### 14.1 目的与方式

逐项复核 `docs/multi-agent-p0p1-traceability.md` 的 P0/P1 映射，不以旧报告结论为准：

- 代码级证据：模型/迁移/校验/编排/持久化/SSE/UI 逐层对照；
- 运行态证据：真实 HTTP/SSE、5170/5171 双实例、SIGKILL、慢速桩、Playwright；
- 迁移证据：v24 旧库、全新库、重复启动；
- 种子证据：旧库补空值、用户配置保留、种子实跑。

### 14.2 结果

| 套件 | 通过/总数 | 覆盖 |
| --- | --- | --- |
| 主五轮（R1-R5） | 82/82 | 种子/配置/RBAC、群聊/辩论、嵌套、SIGKILL 恢复、超时/取消、跨实例 SSE、旧功能、并发 |
| 追溯补充 | 40/40 | v24→v26/全新库/重复启动、种子修复与实跑、子预算/父取消、无检查点 interrupted、handoff rejected、MaxRounds 边界 |
| Playwright UI | 20/20 | 设计器、监控、预算、取消、历史、从检查点恢复、交接状态、亮暗、320/390/1024/1440、键盘 |
| **合计** | **142/142** | 三类分开统计，不重复计数 |

单测 150/150；构建 0 警告 0 错误。

### 14.3 本轮发现并修复

1. 群聊/辩论 `MaxRounds=0` 仍可保存 → 校验收紧为 1-20，API 400。
2. 取消竞态：运行已 cancelled 但 cancel 返回 409 → 先原子写终态再取消令牌，返回 200。
3. 交接状态 UI 不可见 → 增加 `待接受/已接受/已完成/已拒绝` 标签与“含上下文包”。
4. 取消后日志误报“等待回收器写入 interrupted” → 已取消场景改 info。

### 14.4 关键证据

- 迁移：v24 旧库启动后 schema v26，团队/事件/检查点表与 `ParentRunId/Depth/ResumeFromCheckpoint/NestedTeamId` 列齐全；重复启动健康；全新库同样建表。
- 种子：`writer` 自定义 `["now"]` 重启后保留，`research` 空值补齐为 5 只读工具；demo-sequential 实跑 3 成员 completed，无写工具调用。
- 嵌套：子运行 budget `maxTokens=100`（父剩余）；父取消后子运行 `cancelled`。
- 恢复：有检查点 SIGKILL 自动续跑且已完成成员不重跑；无检查点保持 `interrupted`，recover 409。
- handoff：失败 worker 使交接从 accepted 进入 `rejected`，运行 fail_fast 终止。
- UI：点击“从检查点恢复”成功且按钮消失；监督者运行交接行显示状态标签。

### 14.5 真实模型

本轮 Ollama 仍不可用（无 `/tmp/ollama`、11434 无监听），未重新下载；真实模型调用 0。编排使用离线 Mock，超时/恢复使用本地 OpenAI 兼容慢速桩，单独统计。

### 14.6 限制

- 真实模型、多层嵌套真实运行、小时级长稳、跨机数据库未验证。
- 成员内部副作用不幂等；群聊半轮崩溃重跑该轮。
- delta 不跨实例；无 OpenTelemetry；无团队级 ACL。
- 未把“部分（设计取舍）”的类型化状态/可观测性写成已落实。


---

## 15. P0 架构审计五轮（2026-12-20，审计后重跑）

审计文档：[multi-agent-p0-architecture-audit.md](multi-agent-p0-architecture-audit.md)。本轮只审 P0（群聊/辩论、嵌套团队、检查点恢复），先修架构级缺口，再整体重跑五轮；任何失败修复后五轮全部重跑。

### 15.1 结论

| P0 项 | 结论 | 关键依据 |
| --- | --- | --- |
| 群聊/辩论 | 已落实 | 轮内 `RoundStep` 检查点、重复发言熔断、轮次预算前置、发言轮转、检查点+事件同事务 |
| 嵌套团队 | 已落实（1 项限制） | 引用保护/引用方重校验、预算预留、深度沿链取小、父恢复回收陈旧子运行、`parentRunId` 可查 |
| 检查点恢复 | 已落实（1 项限制） | 配置指纹、并发 recover 单成功、租约未过期拒绝、已完成成员不重跑、保留 24 条 |

保留限制：子团队检查点不随父恢复续跑（父恢复终止旧子运行后重跑嵌套成员）；跨实例逐 token delta 不在 P0。

### 15.2 五轮结果

| 轮次 | 覆盖 | 结果 |
| --- | --- | --- |
| R1 | 链路静态复核、schema/表结构、种子、RBAC、旧库可读、UI 入口 | 14/14 |
| R2 | 群聊/辩论：轮次/轮转/终止/重复/预算/检查点事务/跨实例 SSE/MaxRounds 边界 | 18/18 |
| R3 | 嵌套：可查/权限、删除停用保护、引用方重校验、两层嵌套、预算预留、取消、运行期深度封顶 | 17/17 |
| R4 | 恢复：正常/并发/租约/无检查点/指纹/群聊不重复/父子回收/保留/双实例回收/指标 | 17/17 |
| R5 | 旧功能回归、分页、单智能体对话、5 路并发、指标权限 | 18/18 |
| **HTTP/SSE 合计** | `p0_rounds.py` | **84/84** |
| **Playwright** | `p0_ui.py`：监控、恢复、预算、检查点时间线、亮暗、320/390/1024/1440、脚本错误 | **14/14** |
| **总计** | — | **98/98** |

单测 **159/159**（新增 8 项：指纹、轮内恢复、轮转、重复熔断、轮次预算、裁决不重放、预算预留、深度 ceiling）；构建 **0 警告 0 错误**。

### 15.3 修复的架构问题

1. 群聊/辩论轮内崩溃重放整轮 → `RoundStep` + 每发言落检查点。
2. 终止只靠末行标记 → 重复发言规范化熔断（`team_repeat_detected`）。
3. 轮次预算滞后、预算截断报 completed → 轮次前检查 + `budget_exhausted`。
4. 固定发言顺序 → 按轮轮转。
5. 检查点与事件两次写 → 单事务。
6. 检查点无保留上限 → 24 条。
7. 被引用团队可删除/停用、改图不重校验引用方 → `team_referenced` + `ValidateReferrersAsync`。
8. 并行嵌套预算各自封顶 → 预留/释放。
9. `MaxDepth` 可被每层声明绕过 → 沿链取小。
10. 父恢复与旧子运行重复执行 → `InterruptDescendantsAsync`。
11. 恢复不校验配置 → 配置指纹拒绝。
12. recover 不区分有效租约、拒绝不可观测 → `run_lease_active` + 拒绝事件。
13. 无聚合指标 → `GET /api/team-runs/metrics`。
14. 子运行无法按父检索 → `parentRunId` 过滤。

### 15.4 关键运行数据

- 群聊：事件 Seq 单调、`team_checkpoint` 事件数=检查点行数；跨实例同 run 事件数一致。
- 嵌套：父 completed、子 `depth=1`、`parentRunId` 命中 1 条；两层嵌套子运行 `depth=2`；父 200 token 时两个子预算合计 ≤200。
- 恢复：`team_agent_start` 事件数恢复前后不变；并发 recover 结果 `[200,409]`；租约有效 409 `run_lease_active`；指纹篡改恢复后 failed。
- 保留：30 成员顺序运行产生 >24 条 `team_checkpoint` 事件，检查点行 ≤24。
- 双实例：租约过期由另一实例回收并重执行，`team_run_recovered` 存在。
- UI：interrupted+检查点显示“从检查点恢复”，点击后完成；亮/暗、320/390/1024/1440 无横向溢出。

截图：`docs/screenshots/multi-agent-p0-monitor-light.png`、`multi-agent-p0-monitor-recovered.png`、`multi-agent-p0-monitor-dark.png`、`multi-agent-p0-responsive-320.png`、`multi-agent-p0-responsive-390.png`。

### 15.5 真实模型与限制

Ollama 仍不可用（无 `ollama`、11434 未监听），未重复下载；真实模型调用 0，编排证据来自 Mock。故障注入使用直连 SQLite 修改租约/状态/检查点（不是真实进程 kill）；子团队检查点不随父续跑；逐 token delta 不跨实例；小时级长稳、跨机库、团队 ACL、OpenTelemetry 未验证。
