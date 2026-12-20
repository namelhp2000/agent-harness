# 高并发多实例写入：全链路架构审计

> 基线：`main@2ea601426fccf9e0c7823d81a4ad070251ba5f20`
> 范围：AgentHarness Web 宿主的全部写路径、共享状态、事务/锁边界与多实例竞争点。
> 结论先行：原实现的“可读共享”成立，但“可写共享”不成立——配置是最后写入者覆盖（lost update）、
> 会话事件是 `MAX+1` 竞态、后台任务是进程内状态且任务 ID 会跨实例撞车、告警去重是 check-then-insert。
> 本文件记录审计事实与风险分级；**2026-12-20 改造后 P0 已全部关闭**，落地清单见第 10 节，
> 五轮真实数据见 `docs/multi-instance-five-round-report.md`。

## 1. 部署拓扑与共享介质

```mermaid
flowchart LR
  LB[负载均衡 / 反向代理] --> A[实例 A :5170]
  LB --> B[实例 B :5171]
  A --> DB[(共享数据库)]
  B --> DB
  A --> FS[本地文件: .harness/journal.jsonl / checkpoints / memory]
  B --> FS
  A --> PROC[本地子进程: MCP / 技能脚本 / 后台智能体]
  B --> PROC
  DB --- T1[ah_agents/models/tools/mcp/skills]
  DB --- T2[ah_sessions / ah_session_events / snapshots / branches]
  DB --- T3[ah_background_tasks]
  DB --- T4[ah_notifications / logs / dicts / params / RBAC]
  DB --- T5[ah_meta.config.version]
```

| 介质 | 是否跨实例共享 | 说明 |
| --- | --- | --- |
| SQLite 文件 | 是（同机同路径） | **单写者**：任一时刻只允许一个写事务；`database is locked` 是正常背压 |
| PostgreSQL / MySQL / SQL Server | 是 | 多写者，但需要行锁/唯一约束/乐观并发才能避免逻辑竞争 |
| `.harness/journal.jsonl` | 否（默认同路径会互相干扰） | 单进程单写者，多实例必须为每个实例配置独立 `telemetry.journalPath` |
| `.harness/checkpoints` / 文件快照 | 否 | 检查点元数据在会话 payload 中，文件按会话 ID 落盘；同机多实例可读，但无跨实例锁 |
| 审批 Broker / 运行锁 / 登录限速 | 否 | 进程内内存状态，多实例不共享 |

## 2. 写路径清单（按资源）

| # | 写路径 | 入口 | 存储 | 事务边界 | 现有并发保护 | 多实例风险 |
| --- | --- | --- | --- | --- | --- | --- |
| W1 | 智能体配置保存 | `PUT /api/admin/agents/{id}` | `ah_agents` | 单行 update + 可选默认切换事务 | 进程内 `_reloadGate`（仅应用配置） | **丢失更新**：两个实例同时 PUT，后写覆盖先写；默认档案切换互相踩踏 |
| W2 | 模型/工具/MCP/技能保存 | `/api/admin/models|tools|mcp-servers|skills` | 对应表 | 单行/多行 update | 同上 | 同上；MCP 保存还会级联更新智能体绑定 |
| W3 | 字典/参数保存 | `/api/admin/dicts*`、`/api/admin/sys-params*` | `ah_dict_*`、`ah_sys_params` | 单行 update；删除类型为事务 | 唯一索引（类型/值） | 跨实例缓存不失效；并发更新丢失 |
| W4 | 会话创建 | `POST /api/sessions` | `ah_sessions` | 单行 upsert | 会话 ID 由调用方/服务端生成 | 一般安全；同 ID 并发创建为后写覆盖 |
| W5 | 会话消息保存 | `/api/chat` 内 `SaveAsync` | `ah_sessions.PayloadJson` | 单行 `Storageable` upsert | 进程内 `EventGate` | **同一会话被两实例同时写时整个 payload 后写覆盖**（消息丢失） |
| W6 | 会话事件追加 | `SessionManager.RecordEventsAsync` | `ah_session_events` | 原实现无显式事务 | 进程内 `SemaphoreSlim` + `(SessionId,Seq)` 唯一索引 | **`MAX+1` 竞态**：跨进程读到同一 last，唯一索引让一方失败；当前只重试一次 |
| W7 | 事件快照 | `SaveEventSnapshotAsync` | `ah_session_snapshots` | 单行 upsert | `(SessionId,Seq)` 唯一 | 旧实例可能用较旧快照覆盖较新快照（按 Seq 排序，影响可控） |
| W8 | 检查点/回滚/分支 | `/api/sessions/{id}/rollback|rewind|branches` | 会话 payload + 分支表 + 文件 | 多步无跨实例事务 | 进程内运行锁 | 与 W5 相同的 payload 覆盖风险；分支表本身按 ID 主键安全 |
| W9 | 后台任务派生 | `background_spawn` 工具 | `ah_background_tasks` | 单行 upsert | 进程内并发闸门/字典 | **任务 ID `bg-0001` 进程内自增，跨实例撞主键**；无租约，实例 B 启动会把 A 的运行中任务标记 interrupted |
| W10 | 后台任务状态更新 | `BackgroundAgentManager.PersistAsync` | `ah_background_tasks` | 单行 upsert | 无 | 两个实例同时写同一任务状态，后写覆盖；无重复执行防护 |
| W11 | 告警写入/合并 | `NotificationRepository.RaiseAlertAsync` | `ah_notifications` | 未显式事务 | `DedupKey` 仅普通列（无唯一索引） | **check-then-insert 竞态**：并发产生重复告警行 |
| W12 | 通知已读 | `POST /api/notifications/*/read` | `ah_notification_reads` | 单行 insert | 唯一索引 + 冲突吞掉 | 基本安全 |
| W13 | 错误/操作/登录日志 | 中间件 + `LogCenter` 批量队列 | `ah_error_logs` 等 | 批量 insert | 进程内串行 `_gate` | 追加型，多写安全；HTTP 重试会产生重复操作日志（审计噪声） |
| W14 | 审批规则 | `/api/admin/approval-rules`、审批决定 | `ah_approval_rules` | 单行/删除 | 无 | 后写覆盖；跨实例审批状态不共享（进程内 Broker） |
| W15 | RBAC（用户/角色/菜单/授权） | `/api/auth/*`、`/api/admin/users|roles|menus` | 多张表 | 部分事务 | 唯一索引去重 | 关联表批量替换可能丢更新；登录失败计数是读改写 |
| W16 | 登录会话/审计 | `AuthService` | `ah_auth_sessions`、`ah_auth_audit` | 单行 insert/update | 无 | 会话撤销可跨实例读；未知用户名限速仍进程内 |
| W17 | 种子 | 启动 `SeedService` | 全部配置表 | 部分事务 | `missing-only/force` | **多实例同时启动会各自执行种子**，可能重复插入/互相覆盖 |
| W18 | `ah_meta.config.version` | 每次配置应用后 | `ah_meta` | 读改写 | 无 | **读改写竞态少记版本**，导致其他实例漏掉一次热重载 |

## 3. 关键时序与竞争窗口

### 3.1 配置保存（W1/W2）

```mermaid
sequenceDiagram
  participant U as 管理员
  participant A as 实例A
  participant B as 实例B
  participant D as 数据库
  U->>A: PUT /agents/demo (基于 v3)
  U->>B: PUT /agents/demo (基于 v3)
  A->>D: SELECT 当前行 (v3)
  B->>D: SELECT 当前行 (v3)
  A->>D: UPDATE 整行 (无版本条件)
  B->>D: UPDATE 整行 (无版本条件)
  Note over D: B 覆盖 A：lost update<br/>A 返回 200，用户以为已保存
  A->>D: config.version = 4
  B->>D: config.version = 5
```

**锁边界**：数据库行锁只在单条 UPDATE 期间；`SELECT → 业务校验 → UPDATE` 之间没有锁。
**事务边界**：单行 UPDATE 自动提交；默认档案切换使用 `InTransactionAsync`，但两个实例的
`UPDATE all IsDefault=false` 会交叉，最终可能出现两个默认或没有默认。
**失败分支**：应用运行期（重建运行时）失败时走 `ApplyWithRollbackAsync` 回写旧实体；这一步是
**无条件回写**，会覆盖其他实例在此期间成功写入的新值。

### 3.2 会话事件序号（W6）

```mermaid
sequenceDiagram
  participant A as 实例A
  participant B as 实例B
  participant D as ah_session_events
  A->>D: SELECT MAX(Seq) = 10
  B->>D: SELECT MAX(Seq) = 10
  A->>D: INSERT seq=11 ✅
  B->>D: INSERT seq=11 ❌ UNIQUE
  Note over B: 捕获异常 → 重新读 last → 仅重试一次
  B->>D: INSERT seq=12（若期间无新写入）
```

唯一索引保证“不重复”，但不保证“不丢失”：重试一次仍失败时事件被放回内存队列，
若进程随后退出则审计事件丢失；且每次冲突都伴随一次异常与全表回读，压力下放大锁等待。

### 3.3 后台任务（W9/W10）

```mermaid
sequenceDiagram
  participant A as 实例A
  participant B as 实例B
  participant D as ah_background_tasks
  A->>D: INSERT bg-0001 queued
  A->>A: Task.Run 执行
  B->>B: 启动 LoadPersistedAsync
  B->>D: 把 queued/running 全部改成 interrupted
  Note over A,B: A 仍在执行，但数据库已标记 interrupted<br/>B 后续若实现“恢复队列”会重复执行
  A->>D: UPDATE bg-0001 completed
```

任务 ID 使用 `Interlocked.Increment`，两个实例都会生成 `bg-0001`，第二个 INSERT 直接主键冲突。
没有 `lease_owner/lease_until`，无法区分“孤儿任务”和“其他实例正在执行的任务”。

### 3.4 配置热重载（W18）

```mermaid
sequenceDiagram
  participant A as 实例A
  participant B as 实例B
  participant D as ah_meta
  A->>D: SELECT config.version = 7
  B->>D: SELECT config.version = 7
  A->>D: UPDATE config.version = 8
  B->>D: UPDATE config.version = 8
  Note over A,B: 两次变更只留下一个版本号，另一个实例可能永远看不到第二次变更
```

轮询侧还有两个问题：
1. 只比较 `config.version`，字典/参数缓存没有跨实例失效信号；
2. 版本变化且本实例无运行会话时**立即全量重建运行时**，多实例同时保存会形成重载风暴。

## 4. 锁与事务边界汇总

| 操作 | 事务 | 锁 | 备注 |
| --- | --- | --- | --- |
| 单行配置 update | 自动提交 | 行锁 | 无版本条件 |
| `SetDefaultAsync` | 显式事务 | 两行更新锁 | 两个实例可交叉 |
| `ReplaceAllAsync`（种子） | 显式事务 | 清表 + 批量插入 | 多实例同时执行会互相删插 |
| 会话 payload upsert | 自动提交 | 行锁 | 整个 JSON 后写覆盖 |
| 事件 append | 原实现无事务 | 唯一索引 | `MAX+1` 在事务外 |
| 快照 upsert | 自动提交 | 唯一索引 | 可能用旧快照覆盖新快照 |
| 后台任务 save | 自动提交 | 主键 | 状态后写覆盖 |
| 告警合并 | 无事务 | 无唯一约束 | check-then-insert |
| 日志批量写 | 单批 insert | 表锁（SQLite） | 队列 + 批量，压力下与业务写争锁 |

## 5. 失败分支

| 场景 | 当前行为 | 风险 |
| --- | --- | --- |
| SQLite `database is locked` | 异常向上冒泡；部分路径吞掉后静默丢写 | 5xx、丢失审计事件 |
| 配置应用失败 | 回写旧实体（无条件） | 覆盖并发成功写入 |
| 事件唯一冲突 | 重试一次，仍失败放回内存 | 进程退出丢事件 |
| 实例被 kill | 后台任务保持 running；下次启动全部标 interrupted | 无法判断是否真的中断；无法自动续跑 |
| 实例 B 启动 | 把 A 的 running 任务标 interrupted | 误伤 + 潜在重复执行 |
| 告警并发 | 插入重复行 | 通知列表重复 |
| 配置版本写失败 | 只记日志 | 其他实例不热重载，缓存长期陈旧 |
| 网络中断（MCP/模型） | 请求级失败，状态可能半写 | 需要幂等键避免重试重复创建 |

## 6. 现有约束

- SQLite 默认 `journal_mode` 未显式设置；高并发写会串行化并可能直接返回 `database is locked`。
- 进程级 `SemaphoreSlim`/`ConcurrentDictionary` 只约束单实例，不能作为跨实例锁。
- 会话运行锁、审批 Broker、登录限速、运行中会话集合均为进程内状态。
- `ah_session_events` 已有 `(SessionId, Seq)` 唯一索引，这是“不重复”的最后防线。
- 配置表没有版本列/行版本，无法做条件更新。
- 后台任务表没有租约列，无法区分“运行中”和“孤儿”。
- `config.version` 是普通 key-value，读改写非原子。

## 7. 风险分级

| 等级 | 风险 | 影响 | 处置 |
| --- | --- | --- | --- |
| P0 | 配置保存丢失更新 | 管理员以为保存成功，实际被覆盖 | 版本列 + 条件更新 + 409 |
| P0 | 会话事件 `MAX+1` 竞态 | 事件失败/丢失、审计断档 | 事务内分配 + 唯一约束 + 退避重试 |
| P0 | 后台任务跨实例重复执行 | 同一任务执行两次、重复副作用 | 数据库租约/原子认领/心跳/过期回收 |
| P0 | 后台任务 ID 冲突 | 主键异常，任务创建失败 | 全局唯一 ID（时间戳 + 随机） |
| P0 | 实例启动误标 running 为 interrupted | 误伤其他实例任务 | 只回收租约过期任务 |
| P1 | 配置版本读改写少记 | 其他实例不重载，缓存陈旧 | 变更表自增版本，单调单调 |
| P1 | 字典/参数缓存不跨实例失效 | 读到旧值 | 变更表轮询 + 本地失效 |
| P1 | 告警 check-then-insert | 重复通知 | 唯一索引 + 原子 upsert/重试 |
| P1 | SQLite 锁等待直接失败 | 5xx | WAL + busy_timeout + 退避重试 |
| P1 | 保存失败回滚无条件覆盖 | 丢失并发写入 | 回滚也走版本条件，冲突只提示 |
| P2 | 操作日志 HTTP 重试重复 | 审计噪声 | 幂等键 + 请求指纹 |
| P2 | 多实例同时种子 | 重复/覆盖 | 启动建议单实例或种子锁（本次记录限制） |
| P2 | 检查点/文件快照无跨实例锁 | 同会话并发回滚冲突 | 依赖会话运行锁；文档标注 |
| P3 | 登录限速进程内 | 阈值放大 N 倍 | 已知限制 |

## 8. 改造目标映射

| 目标 | 实现位置（详见五轮报告） |
| --- | --- |
| 可变配置版本/ETag + 409 | `AgentConfigEntity.Version` 等 5 张配置表 + 仓储条件更新 + `If-Match`/`version` |
| 事件 Seq 原子分配 | `SqlSugarSessionEventStore.AppendAsync` 事务内分配 + 唯一索引 + 指数退避 |
| 后台任务租约 | `ah_background_tasks.LeaseOwner/LeaseUntil/Attempt` + 原子 UPDATE 认领 + 心跳 |
| 跨实例变更表 | `ah_config_changes` 自增版本 + 5s 轮询 + 去抖 + 分类失效 |
| 幂等键 | `ah_idempotency_keys` + 写请求中间件 |
| 瞬时错误重试 | `DbRetry`（指数退避 + 抖动）+ SQLite WAL/busy_timeout |
| 指标 | `HarnessMetrics` 计数器 + `/api/admin/multi-instance` |
| 实例可见性 | `ah_instances` 心跳 + 诊断接口 |

## 9. SQLite 与 PostgreSQL 能力边界（审计结论）

| 能力 | SQLite（共享文件） | PostgreSQL |
| --- | --- | --- |
| 多进程同时读 | 支持（WAL） | 支持 |
| 多进程同时写 | **串行**，写事务排队；长事务会阻塞所有写 | 行级并发 |
| 唯一约束兜底 | 支持 | 支持 |
| 条件更新（乐观并发） | 支持 | 支持 |
| 原子认领（UPDATE ... WHERE） | 支持（单语句原子） | 支持（可用 `FOR UPDATE SKIP LOCKED` 更优） |
| 高并发写吞吐 | 受 fsync/单写者限制，不适合作为“真正高并发”生产库 | 适合 |
| 故障恢复 | WAL 自动恢复；进程 kill 后由租约回收 | 事务回滚 + 租约回收 |

因此：**共享 SQLite 只能验证“正确性”（不重复、不丢失、可重试），不能宣称“高并发吞吐”。**
真正的高并发多写需要 PostgreSQL/MySQL/SQL Server；本次在环境允许时补齐 PostgreSQL 路径，
否则在报告中明确该边界，不把 SQLite 多进程写成高并发。

## 10. 改造落地与不变量

### 10.1 数据库对象（schema v23）

| 对象 | 作用 | 关键约束/语义 |
| --- | --- | --- |
| `ah_agents/models/tools/mcp_servers/skills.Version` | 配置乐观并发 | `UPDATE ... WHERE Version=@expected`，0 行即 409 |
| `ah_config_changes` | 跨实例变更表 | 自增 `Id` 即全局版本；SQLite/PostgreSQL 都原子分配 |
| `ah_instances` | 实例心跳 | 5s 心跳；60s 未见视为离线 |
| `ah_idempotency_keys` | 写接口幂等 | 主键哈希；in-progress/completed；10 分钟崩溃兜底 |
| `ah_background_tasks.LeaseOwner/LeaseUntil/HeartbeatAt/Attempt` | 任务租约 | 条件 UPDATE 认领；10s 心跳；30s 租约；过期标记 interrupted |
| `ah_session_leases` | 会话执行租约 | 进程内 `SemaphoreSlim` + 数据库租约；抢不到 409 |
| `ah_session_events(SessionId,Seq)` 唯一索引 | 事件序号最后防线 | 事务内分配 + 唯一冲突退避重试 |

### 10.2 写路径不变量

1. **配置**：带版本写入时要么版本 +1 成功，要么 409；不会出现“返回 200 但被覆盖”。
2. **事件**：同一会话 `Seq` 连续且唯一；冲突最多重试 6 次，仍失败返回 conflict 由调用方重试。
3. **后台任务**：`queued → running` 只允许一次条件 UPDATE 成功；`Attempt` 记录认领次数；
   过期 running 只标记 interrupted，不重复执行（至多一次语义）。
4. **会话执行**：同一会话在进程内串行 + 跨实例租约；第二个实例返回 409 `session_busy`，
   避免两个实例各自持旧快照后写覆盖。
5. **缓存**：配置变更写入 `ah_config_changes`；其他实例 5s 轮询 + 1s 去抖，一次变更批次只重载一次。
6. **幂等**：同一用户 + 方法 + 路径 + `Idempotency-Key` 只执行一次；请求体不同返回 409；
   完成后 24h 内重放原响应。
7. **瞬时错误**：锁忙/死锁/连接抖动做指数退避 + 全抖动；SQLite WAL + 每连接 `Default Timeout=30`。

### 10.3 明确的能力边界

- SQLite 共享文件仍是**单写者**：本改造保证正确性与可重试，不承诺写吞吐线性扩展。
- 后台任务是**至多一次**：进程被 kill 时正在执行的任务会标记 interrupted，不会自动重跑，
  以免重复副作用；需要重跑应由用户重新派生。
- 配置热重载会重建运行时；有运行中会话或后台任务时拒绝/推迟重载（返回 400 或下一轮重试）。
- 多实例同时首次种子仍建议只让一个实例执行（本次未加分布式种子锁）。
- 文件快照/检查点与日志目录默认同机共享，生产多机应使用独立目录或对象存储。

### 10.4 可回滚点

- 配置版本列/ETag：删除 Version 条件与 DTO 字段即可回到最后写入者覆盖。
- 事件重试：保留唯一索引，回退 `AppendOnceAsync` 到单次读改写不会破坏表结构。
- 后台租约：新增列可保留；回退认领逻辑即可回到进程内执行。
- 会话租约：删除 `SessionExecution` 获取与 `ah_session_leases` 表即可。
- 变更表：轮询回退 `ah_meta.config.version` 即可；表可保留。
- 幂等中间件：移除 `UseHarnessIdempotency` 即可；表可保留。
