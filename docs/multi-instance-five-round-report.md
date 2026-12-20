# 高并发多实例写入：五轮稳定性验证报告

> 基线：`main@2ea6014`；验证时间 2026-12-20；schema v23；数据库 SQLite（WAL）。
> 真实进程：两个 `AgentHarness.Web` 实例（5170 / 5171）共享同一 SQLite 文件，真实 HTTP；
> R5 使用 Playwright Chromium 真实浏览器。原始数据与截图见 `evidence/multi-instance-five-rounds/`。

## 0. 结论

| 验收目标 | 结果 |
| --- | --- |
| 0 丢失更新（配置） | 达成：同一版本并发 PUT 得到 `[200, 409]`，落库值与 200 写入一致 |
| 0 重复事件序号 | 达成：R2/R3/R4 结束时 `duplicateSessionSeq=0`，同会话 55 条事件 `55` 个不同 Seq |
| 0 后台任务重复执行 | 达成：20 个排队任务被两实例分担（10/10），每个 `Attempt=1`、全部 completed |
| 5xx 可解释且可重试 | 达成：五轮 980 个压测请求 0 个 5xx、0 个网络错误；故障注入中的客户端断连为主动 kill/超时，服务端重启后恢复 |
| 冲突返回 409 而非覆盖 | 达成：配置冲突 409 + ETag；同会话跨实例并发 409 `session_busy`；幂等键在途 409 |
| 压力下无不可恢复死锁 | 达成：外部持有写锁 3s 时 6/6 请求等待后成功（max 4.2s），10 分钟长稳 720/720 成功 |
| 版本/ETag | 达成：DTO 返回 `version`，PUT 支持 `version`/`If-Match`，成功返回 `ETag` |
| 后台租约/心跳/回收 | 达成：30s 租约、10s 心跳、2s 回收；过期任务标记 interrupted，未重复执行 |
| 跨实例缓存失效/热重载 | 达成：字典变更 24.52ms 内在另一实例可见；无重载风暴（每批变更一次去抖重载） |
| 幂等键 | 达成：顺序重放 `X-Idempotent-Replay: true`；6 并发同键仅 1 行、1 个 200、5 个 409 |
| 指标管理端可见 | 达成：`GET /api/admin/multi-instance` + 「系统维护」页“多实例写入”卡片 |
| 构建 | 0 警告 0 错误；单测 117/117 |

**总体：通过。** 需要如实说明：SQLite 共享文件仍是单写者，本报告证明的是**正确性、可重试与故障恢复**，
不是写吞吐的线性扩展；PostgreSQL 因环境无法安装，未做真实服务端验证。

## 1. 环境与方法

| 项 | 值 |
| --- | --- |
| 服务 | ASP.NET Core (.NET 11)，`AgentHarness.Web` |
| 实例 A/B | `127.0.0.1:5170` / `127.0.0.1:5171`，`HARNESS_INSTANCE_ID=mi-a/b-*` |
| 数据库 | 共享 `.harness/mi-rounds.db`，`journal_mode=wal` |
| 模型 | `mock`（离线，确定性；避免真实厂商密钥/网络影响并发结论） |
| 账号 | `admin`（首登改密为 `Admin123456!`） |
| 压测客户端 | Python `urllib` 线程池，真实 HTTP/SSE |
| 浏览器 | Playwright Chromium headless，1440/1024/390/320 |
| 证据 | `evidence/multi-instance-five-rounds/rounds.json`、`logs/instance-*.log`、`screenshots/*.png` |

复现命令：

```bash
dotnet build AgentHarness.sln -warnaserror
python3 scripts/multi_instance_rounds.py            # 五轮 + 10 分钟长稳
python3 scripts/multi_instance_rounds.py --skip-soak # 快速回归
```

## 2. R1 单实例并发写基线

同一实例并发发起 20 个新会话聊天 + 60 个配置/通知/字典写，共 80 个请求。

| 指标 | 值 |
| --- | --- |
| 状态 | `200 × 80` |
| 错误率 | 0% |
| p50 / p95 / p99 | 810.05 / 3243.16 / 3929.98 ms |
| max / avg | 4171.75 / 1100.99 ms |
| 事件 | 100 条，序号重复 0 |
| 通知 / 智能体 | 21 / 24 |
| 后台/通知重复 | 0 / 0 |

说明：配置写入 20 个是 `POST /api/admin/agents`，每次都会触发运行时装配，因此 p95 高于纯会话写；
这不是锁等待，而是装配成本。会话与配置分两波执行，因为配置应用要求“无运行中会话”，
混跑会被业务规则拒绝（400，不是 5xx）。

## 3. R2 双实例共享 SQLite

| 场景 | 结果 | 断言 |
| --- | --- | --- |
| 并发保存同一版本 | `[200, 409]`，落库 `R2 实例A写入`，version=1 | 200 的值未被 409 覆盖 |
| 跨实例缓存失效 | 字典类型写入 A，B 在 **24.52ms** 可见 | < 20s 目标 |
| 默认档案竞争 | A 切 coder、B 切 planner 并发，均 200，DB `IsDefault=1` 恰好 1 行 | 不出现双默认/无默认 |
| 同会话并发事件 | 12 请求：11 成功、1 个 409 `session_busy`；55 事件 / 55 唯一 Seq；history=22 | 事件不重复、消息不丢（11×2） |
| 后台任务只执行一次 | 20 个 queued 任务：A 完成 10、B 完成 10；每个 Attempt=1，全部 completed | 0 重复执行 |

## 4. R3 故障注入

| 场景 | 结果 |
| --- | --- |
| 外部持有 SQLite 写事务 3s，期间 6 个配置写 | 6/6 `200`，最长 4211.26ms；WAL + busy_timeout + 重试生效 |
| 聊天写入中 `kill -9` 实例 B | 9 个请求完成、11 个客户端连接中断；B 重启后健康 |
| 后台任务租约过期 | 标记 `interrupted`，`Attempt=1`，`LeaseOwner=null`，错误“租约过期，任务已回收（未重复执行）” |
| 客户端 80ms 超时中断聊天 | 请求 `-1`（主动断开），无重复 Seq，非法半写未破坏会话表 |
| 重启恢复 | 先写入 6 个 queued 任务，kill A 再重启；6 个全部完成，`Attempt=1` |
| 数据一致性 | `duplicateSessionSeq=0`、`duplicateNotificationDedup=0`、`duplicateBackgroundChild=0`、`expiredBackgroundLeases=0` |

kill 实例造成的 11 个客户端错误是**预期故障注入结果**（连接被操作系统重置），不是服务端 5xx；
重启后没有重复执行或重复事件。

## 5. R4 高并发压力与 10 分钟长稳

| 波次 | 请求 | 状态 | p50 | p95 | p99 | max |
| --- | --- | --- | --- | --- | --- | --- |
| 100 新会话并发写 + 60 配置/通知/字典写 | 160 | 200 × 160 | 1717.90 | 4830.19 | 4990.50 | 5609.35 |
| 100 混合读 | 100 | 200 × 100 | 134.08 | 251.32 | 260.50 | 261.36 |
| 10 分钟长稳（每 5s 3 写 + 3 读） | 720 | 200 × 720 | 15.03 | 550.47 | 755.38 | 1857.08 |
| **合计** | **980** | **200 × 980** | **61.78** | **2914.85** | **4828.13** | **5609.35** |

| 幂等场景 | 结果 |
| --- | --- |
| 顺序重放同键 | 两次均 200，第二次 `X-Idempotent-Replay: true`，DB 仅 1 行 |
| 6 并发同键 | 1 × 200、5 × 409（in-progress），DB 仅 1 行 |
| 失败率 | 0.00% |
| 长稳期间配置版本 | v492（变更表自增，无少记） |
| 服务端完整性 | 重复 Seq=0、重复通知键=0、过期租约=0、幂等键=2 |

p99 约 4.8s 主要来自 100 个会话同时触发运行时装配与 SSE 写；瓶颈是 SQLite 单写者 + 每会话运行时构建，
不是不可恢复锁。读请求 p99 约 308ms，说明 WAL 下读写并行有效。

## 6. R5 全量回归与浏览器

Playwright 真实登录、对话、配置、通知、日志分页、主题、四个视口与第二实例访问：

| 检查 | 结果 |
| --- | --- |
| 登录 | ok |
| 对话（发送并看到用户消息/回复） | ok |
| 配置页（coder 可见） | ok |
| 409 冲突提示（UI 保存旧版本 → “配置已被其他实例修改”） | ok |
| 通知页 | ok |
| 系统维护页“多实例写入”卡片 | ok |
| 日志分页 | ok |
| 主题切换 | ok |
| 实例 B 访问同一会话 | ok |
| 数据对账 | API 138 会话 = DB 138 会话；重复 Seq=0 |

截图：

| 截图 | 说明 |
| --- | --- |
| [r5-01-home-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-01-home-1440.png) | 登录后工作台 |
| [r5-02-chat-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-02-chat-1440.png) | 对话发送与回复 |
| [r5-03-config-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-03-config-1440.png) | 智能体配置页 |
| [r5-04-notifications-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-04-notifications-1440.png) | 通知页 |
| [r5-05-maintenance-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-05-maintenance-1440.png) | 多实例写入指标卡片 |
| [r5-06-logs-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-06-logs-1440.png) | 日志分页 |
| [r5-07-config-320.png](../evidence/multi-instance-five-rounds/screenshots/r5-07-config-320.png) | 320 视口 |
| [r5-07-config-390.png](../evidence/multi-instance-five-rounds/screenshots/r5-07-config-390.png) | 390 视口 |
| [r5-07-config-1024.png](../evidence/multi-instance-five-rounds/screenshots/r5-07-config-1024.png) | 1024 视口 |
| [r5-07-config-1440.png](../evidence/multi-instance-five-rounds/screenshots/r5-07-config-1440.png) | 1440 视口 |
| [r5-08-instance-b-chat.png](../evidence/multi-instance-five-rounds/screenshots/r5-08-instance-b-chat.png) | 实例 B 访问同一会话 |
| [r5-09-config-conflict.png](../evidence/multi-instance-five-rounds/screenshots/r5-09-config-conflict.png) | 409 冲突提示 |

## 7. 架构改动

| 目标 | 实现 |
| --- | --- |
| 配置乐观并发 | 5 张配置表 `Version`；PUT 支持 body `version` 或 `If-Match`；条件 UPDATE 0 行 → 409 + 当前版本；成功 `ETag` |
| 会话事件 Seq | 事务内读 last → 幂等去重 → 连续分配 → 插入；唯一索引；锁忙/冲突指数退避 + 抖动重试 6 次 |
| 后台任务租约 | `status/lease_owner/lease_until/heartbeat_at/attempt`；条件 UPDATE 原子认领；2s 调度；10s 心跳；过期标记 interrupted |
| 跨实例变更 | `ah_config_changes` 自增 Id；5s 轮询 + 0-1s 抖动；按 kind 分类失效/热重载；800ms 去抖 |
| 幂等键 | `ah_idempotency_keys` + 中间件；用户+方法+路径+Key；请求体哈希；24h 重放 |
| 瞬时错误 | `DbRetry` 指数退避 + 全抖动；SQLite WAL、busy_timeout、Default Timeout=30 |
| 会话执行互斥 | `ah_session_leases` + 进程内按会话 `SemaphoreSlim`，在读取会话之前获取；冲突 409 |
| 指标 | `HarnessMetrics` 计数器 + `/api/admin/multi-instance` + 前端卡片 |
| 实例心跳 | `ah_instances` 5s 心跳，60s 清理离线实例 |

## 8. SQLite 与 PostgreSQL 能力边界

| 能力 | SQLite 共享文件（本次实测） | PostgreSQL |
| --- | --- | --- |
| 多进程读 | 支持（WAL） | 支持 |
| 多进程写 | 串行；写事务排队（本次 3s 外部锁下请求等待 4.2s 后成功） | 行级并发 |
| 高并发写吞吐 | 不适合作为“真正高并发”生产库 | 适合，建议 `FOR UPDATE SKIP LOCKED` 认领 |
| 唯一约束/条件更新/自增版本 | 支持（已验证） | 支持 |
| 本次验证 | 正确性、重试、故障恢复通过 | **环境无法安装（apt 网络不可达），未做真实服务端验证** |

PostgreSQL 路径在代码层保持数据库无关：没有 SQLite 专用 SQL；PRAGMA 仅在 `IsSqlite` 时执行；
`ah_config_changes.Id` 使用自增主键，租约/幂等均为条件 UPDATE。**但未在真实 PostgreSQL 上跑过，
不能宣称已验证。** 生产高并发多写建议 PostgreSQL/MySQL/SQL Server，并把 SQLite 仅用于单机/嵌入式。

## 9. 仍存限制

> 2026-12-20 后续收口：第 2/3/4/5 条已在本轮修复并复验（后台重试接口、配置挂起队列、
> 共享目录自检、事件/分支/检查点保留清理、启动种子租约），见
> [core-gap-five-round-report.md](./core-gap-five-round-report.md)。SQLite 单写者与 PostgreSQL
> 未实测仍然成立。

1. **SQLite 单写者**：并发写吞吐受 fsync/单写锁限制；本报告不把它写成“高并发吞吐”。
2. **后台任务至多一次**：进程被 kill 时 running 任务标记 interrupted，不自动重跑；重跑需用户重新派生。
3. **配置热重载**：有运行中会话或后台任务时拒绝/推迟；管理端保存可能返回 400（可解释、可重试）。
4. **多实例首次种子**：未加分布式种子锁，建议只让一个实例执行首次种子。
5. **文件快照/检查点/日志目录**：默认同机共享，多机部署需独立目录或对象存储。
6. **PostgreSQL 未实测**：仅代码路径兼容，未做真实服务端五轮。
7. **会话 lease 行**：进程崩溃后保留到 5 分钟租约到期，期间同会话请求返回 409；这是有意的互斥代价。

## 10. 原始证据

- [rounds.json](../evidence/multi-instance-five-rounds/rounds.json)：五轮原始指标
- [instance-a.log](../evidence/multi-instance-five-rounds/logs/instance-a.log)
- [instance-b.log](../evidence/multi-instance-five-rounds/logs/instance-b.log)
- [test-report.md](./test-report.md)：构建/单测/回归汇总
- [multi-instance-write-analysis.md](./multi-instance-write-analysis.md)：全链路审计与改造映射
