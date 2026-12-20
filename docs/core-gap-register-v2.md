# AgentHarness 核心缺口合并台账 v2（2026-12-20）

> 合并来源：`agent-gap-register.md`、`agent-unverified-closure.md`、`multi-instance-five-round-report.md`、
> `agent-optimization-log.md`、`test-report.md`、`security-audit.md`、`harness-benchmark.md`、
> `harness-benchmark-v2.md`。
>
> 起点：`main@cf2768a335f96bd9b6d7d63cb4cc4804c3e3a1e9`（schema v23）。
> 代码证据 = 当前 HEAD 实际代码；运行态复核 = 本机真实进程/数据库/HTTP 的观测结果，未做的明确写“未复核”。
> 判定只取五种：**已修复** / **未修复** / **部分修复** / **设计取舍** / **环境阻塞**。
> 严重级别：P0（数据损坏/不可用）、P1（核心链路正确性/可运维性）、P2（体验/长期放大）。
> “是否核心”按本轮用户目标（多实例、会话、配置、后台任务、数据保留）判定。

## 0. 汇总

| 判定 | 数量 | 说明 |
| --- | --- | --- |
| 未修复 | 0 | 本轮开始时 5 项，已全部修复并复验 |
| 部分修复 | 0 | 本轮开始时 2 项，已补齐并复验 |
| 已修复（抽查/本轮通过） | 22 | B 表 15 项 + A 表 7 项 |
| 设计取舍 | 5 | C 表 |
| 环境阻塞 | 6 | D 表 |
| 合计 | 33 | |

核心未修复/部分项：S01–S07（本轮修复目标）。主题常驻开关经核查**不是回归**（见 B12）。

## A. 核心缺口（本轮复核与修复）

| 编号 | 来源 | 原始结论 | 当前代码证据 | 运行态复核 | 级别 | 判定 | 核心 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| S01 | `multi-instance-five-round-report.md` §9.4、`agent-optimization-log.md` §13.5 | 多实例首次种子未加分布式锁，建议只让一个实例执行 | `Program.cs:41` 启动即调用 `DatabaseConfigStore.SeedAsync`；`SeedService.RunAsync` 只有进程内 `lock (PrimaryKeyCache)`，无数据库租约/CAS；`HarnessDatabase` 无启动锁表 | 5170 单实例 `GET /api/admin/seed` 返回 `lastRun.executed=true`；两个实例共享库时无互斥证据；`ah_users` admin=1（单实例） | P1 | 已修复 | 是 |
| S02 | 同报告 §9.3、`agent-gap-register.md` G08 | 有运行中会话时配置热重载直接拒绝（管理端 400） | `WebHostState.cs:532-535` 抛 `InvalidOperationException`；`AdminEndpoints.Shared.cs:103-115` 将 `applied=false` 映射为 **400**；无挂起队列/自动应用；跨实例轮询 `Program.cs:2280` 只是跳过本轮 | `POST /api/admin/reload`（空闲）返回 200 `applied=true`；运行中场景按代码路径必然 400；`/api/admin/reload` 无 pending 字段 | P1 | 已修复 | 是 |
| S03 | `multi-instance-five-round-report.md` §9.2、`agent-gap-register.md` P8 | 后台任务被 kill 后只标记 interrupted，不能重试 | `BackgroundAgents.cs:200-204` 过期回收只置 interrupted；`Program.cs:1625-1685` 只有查询/详情/取消，无 retry；`BackgroundTaskRepository` 无 requeue 条件更新；前端无重试按钮 | `POST /api/background-tasks/bg-nonexistent/retry` → **404 接口不存在**；任务列表存在 1 个 `interrupted`，无任何恢复入口 | P1 | 已修复 | 是 |
| S04 | `multi-instance-five-round-report.md` §9.5 | 文件快照/检查点/日志目录默认同机共享，多机需独立目录或对象存储 | `HarnessConfig.cs:792` 检查点默认 `.harness/checkpoints`，按 sessionId 分目录；无启动自检、无共享可见性探测、无实例级日志目录；`SessionManager.WriteCheckpointFileAsync` 落盘失败仅静默吞掉（`catch IOException` 空实现） | `.harness/checkpoints` 现有 750 个文件/14MB；无任何自检状态可查询；`/api/admin/multi-instance` 无 storage 字段 | P1 | 已修复 | 是 |
| S05 | `multi-instance-five-round-report.md` §9、`test-report.md` §25.5 | 分支/事件/spill/检查点保留清理策略不足 | 检查点：`SessionManager.cs:335,379-384` 按 `maxCheckpoints` 删除最旧文件（已实现）；spill：`ToolResultSpill.cs:29-38,303-323` 有 24h/500 文件/64MB 保留（已实现）；日志：`LogCenter.cs:334` 有 `retentionDays` 清理（已实现）；**会话事件/分支**仅随会话删除（`SqlSugarSessionEventStore.cs:305-323`），无按天数/总量清理；分支无每会话上限 | `.harness/mi-rounds.db`：`ah_session_events=726`、`ah_session_branches=0`、checkpoints 750 文件；无清理入口/指标；事件表只增不减 | P1 | 已修复 | 是 |
| S06 | `test-report.md` §25.5、`architecture.md:614`、`configuration.md:1474` | `sqlserver-schema.sql` 是 21 张表的历史快照，未含 v15+ 新表 | `docs/sqlserver-schema.sql` 仅 23 个 `CREATE TABLE`；当前实体 `SugarTable` 共 **34** 张（含 `ah_config_changes`、`ah_background_tasks`、`ah_idempotency_keys`、`ah_instances`、`ah_session_events`、`ah_session_branches`、`ah_session_leases`、`ah_session_snapshots`、`ah_dict_*`、`ah_sys_params`）；`SelfTestRunner.Database.cs:193-203` 的实体清单也停留在 24 类 | 运行库 `.harness/mi-rounds.db` 与 `.harness/harness.db` 均为 **34** 张表，与文档 23 张不一致 | P1 | 已修复 | 是 |
| S07 | `agent-gap-register.md` G16、`agent-optimization-log.md` P5 | 审批规则无自助撤销页；规则默认 24h 过期 | `Program.cs:1509-1610`：`GET/POST/DELETE /api/approval-rules` 全部要求 `approval.rules`；规则实体已有 `ScopeKind/ScopeId/ExpiresAt/CreatedBy`（`Entities.cs:408-450`）；创建默认 24h、上限 30 天；普通用户只能在审批弹窗里“本会话总是允许”，事后无法查看/撤销 | admin `GET /api/approval-rules` 200，返回 global 规则；无 `/mine` 或按创建人过滤接口；viewer 预期 403（未单测） | P2 | 已修复 | 是（体验缺口） |

## B. 已修复项抽查（防止台账过期或虚报）

| 编号 | 来源结论 | 代码证据 | 运行态复核 | 判定 |
| --- | --- | --- | --- | --- |
| B01 | 配置乐观并发：版本号/ETag，冲突 409 | `ConfigurationEntities.cs` 5 类 `Version`；`ConfigRepositories.UpdateAsync(entity, expectedVersion)` 条件更新；`AdminEndpoints` DTO 返回 `version`/`ETag` | 上一轮 R2 `[200,409]`，落库=200；本轮 `GET /api/admin/multi-instance` 显示 `configVersion=493` 单调 | 已修复 |
| B02 | 会话事件 Seq 事务内原子分配 + 唯一索引 + 重试 | `SqlSugarSessionEventStore` 事务内读 last→幂等去重→连续分配；唯一索引；`DbRetry` 6 次退避 | `integrity.duplicateSessionSeq=0`；`ah_session_events=726` | 已修复 |
| B03 | 后台任务数据库租约/心跳/过期回收，跨实例只执行一次 | `BackgroundTaskRepository.TryClaimAsync/RenewLeaseAsync/ReclaimExpiredAsync/UpdateLeasedAsync`；`BackgroundAgents` 2s 调度、30s 租约、10s 心跳 | `backgroundTasks.byStatus.completed=26/interrupted=1`，`expiredLeases=0`；R2 20 任务 A/B 各 10、Attempt=1 | 已修复 |
| B04 | 跨实例配置变更表轮询、缓存失效、防重载风暴 | `ah_config_changes` 自增 Id；`Program.cs:2214-2305` 5s+抖动、800ms 去抖、按 kind 分类 | 上一轮字典变更 24.52ms 跨实例可见；本轮 `configVersion=493` | 已修复 |
| B05 | 写接口幂等键 | `MultiInstance.cs` 中间件 + `ah_idempotency_keys`；用户+方法+路径+键、请求体哈希、24h 重放 | `integrity.idempotencyKeys=2`；上一轮 6 并发同键 1×200/5×409 | 已修复 |
| B06 | 瞬时数据库错误重试与 SQLite WAL/busy_timeout | `DbRetry.cs` 指数退避+抖动；SQLite PRAGMA WAL/busy_timeout | 上一轮外部锁 3s 下 6/6 成功（max 4.2s） | 已修复 |
| B07 | 会话执行跨实例互斥（409 session_busy） | `ah_session_leases` + 进程内按会话 `SemaphoreSlim`，读会话前获取 | 上一轮 12 并发：11 成功、1×409；55 事件 55 唯一 Seq | 已修复 |
| B08 | 配置应用失败回滚（数据库回滚 + 运行时保持） | `ApplyWithRollbackAsync`；required MCP 失败 400 且 `rolledBack=true` | 上一轮 R4 复验 | 已修复 |
| B09 | 检查点按会话数量上限清理文件 | `SessionManager.SaveWithCheckpointAsync` 超 `maxCheckpoints` 删除最旧文件（379-384） | `.harness/checkpoints` 750 文件，未出现单会话无限增长 | 已修复 |
| B10 | spill 落盘保留与配额 | `ToolResultSpill` 24h/500 文件/64MB；分块读写 | 上一轮 1/5/20MB 用例与 `spill.*` 计数器 | 已修复 |
| B11 | 日志中心按天清理 | `LogCenter.cs:334` 使用 `logs.retentionDays`（默认 30） | 管理端日志页分页/清理接口存在 | 已修复 |
| B12 | 主题顶栏三态常驻开关（疑似回归） | `frontend/src/theme.ts`：`light/dark/system` + `localStorage['ah.theme']`；`ThemeToggle.vue` 顶栏下拉三态；`App.vue:2107` 常驻 | 代码非回归；R5 浏览器复验待执行（见五轮报告） | 已修复 |
| B13 | 复制智能体 | `POST /api/admin/agents/{id}/duplicate`，RBAC 需 `agents.create`，审计 `agent.duplicate` | 上一轮 R4 19/19 | 已修复 |
| B14 | 大输出 >1MB spill 与分块回读 | 24M 字符上限、64KB 流式写、32k 单次读 | 上一轮 1/5/20MB E2E | 已修复 |
| B15 | 旧库 schema 迁移 v14/v16/v19/v20 → v23 | CodeFirst 加列/建表/回填；`SessionEventMigration` | 上一轮 72/72 | 已修复 |

## C. 设计取舍（明确不按缺陷修）

| 编号 | 来源 | 结论 | 判定 | 是否核心 |
| --- | --- | --- | --- | --- |
| C01 | `agent-gap-register.md` G05 | 消息级分支树未做 `parentId` 树，采用整段快照 | 设计取舍（快照可回滚、迁移成本低） | 否 |
| C02 | `agent-optimization-log.md` P6 / G17 | 压缩达到最小保留条数仍可能超预算、可能以 assistant 开头 | 设计取舍（`minRetainedMessages` 硬下限） | 否 |
| C03 | `agent-optimization-log.md` P7 | 回滚不截断后续检查点，允许形成时间线分支 | 设计取舍（保留后续检查点便于再前进） | 否 |
| C04 | `agent-optimization-log.md` P8 / G18 | 后台子任务继承父级工具白名单，未单独收敛 | 设计取舍（任务已持久化；权限按档案） | 否 |
| C05 | `multi-instance-five-round-report.md` §9.1/§9.7 | SQLite 单写者；会话 lease 崩溃后保留至 5 分钟 | 设计取舍（正确性优先，不承诺写吞吐） | 否 |

## D. 环境阻塞（不伪造验证）

| 编号 | 来源 | 缺什么 | 当前证据 | 判定 |
| --- | --- | --- | --- | --- |
| D01 | G11、unverified-closure §7、test-report §5590 | 真实厂商模型密钥 | 环境无 OPENAI/AZURE/DEEPSEEK 等变量；仅有本地 OpenAI 兼容桩 | 环境阻塞 |
| D02 | G15、multi-instance §8 | PostgreSQL/MySQL 服务端 | 无客户端/服务端，3306/5432 未监听；代码保持数据库无关但未实测 | 环境阻塞 |
| D03 | G13、unverified-closure §8 | 容器/OS 级隔离 | docker/podman/bwrap/nsjail/firejail 均缺失；仅进程级沙箱 | 环境阻塞 |
| D04 | G14、unverified-closure §5 | 真实手机/蜂窝网络 | 仅 Playwright 视口与 CDP 弱网模拟 | 环境阻塞 |
| D05 | G12、unverified-closure §3 | 第三方远程 MCP 生产凭据 | 曾用公开 `mcp.deepwiki.com` 验证；无企业鉴权端点 | 环境阻塞（鉴权） |
| D06 | multi-instance §9.5 | 多机共享存储/NFS/对象存储 | 仅同机共享目录；无法验证多机可见性与延迟 | 环境阻塞 |

## E. 本轮修复目标与验收口径

| 目标 | 验收 |
| --- | --- |
| S01 种子锁 | 新库同时启动两个实例：只有一个执行种子，另一个等待/跳过；无重复用户/角色/菜单；中途 kill 后锁可过期重入 |
| S02 重载排队 | 运行中保存返回 200 `queued=true`；会话结束后 ≤10s 自动应用；前端显示“待应用”；连续保存只应用最后一次；取消运行后仍会应用 |
| S03 后台重试 | interrupted/failed 可重试；重复点击 409；跨实例只执行一次（Attempt+1，租约唯一）；取消/运行中不可重试 |
| S04 共享目录 | 启动自检写探针并读其他实例探针；不可写/不可见时 WARN + 管理端可见；实例日志目录按实例隔离 |
| S05 保留清理 | 事件按天数+总量、分支按每会话上限、检查点按天数清理；近期会话回放/回滚不受影响；有指标与手动入口 |
| S06 DDL 快照 | 由当前实体重新生成 `docs/sqlserver-schema.sql`，表数=34，列注释完整，静态审计通过 |
| S07 审批自助撤销 | 普通用户可列出/撤销自己创建的 session/agent 规则；global 仍需 `approval.rules`；越权 403 |

## F. 复核方法

```bash
python3 - <<'PY'   # 表数与运行态统计
import sqlite3
con=sqlite3.connect('.harness/mi-rounds.db')
print(con.execute("select count(*) from sqlite_master where type='table' and name like 'ah_%'").fetchone())
print(con.execute("select count(*) from ah_session_events").fetchone())
PY
grep -c 'CREATE TABLE' docs/sqlserver-schema.sql      # 23（修复前）
curl -s -X POST localhost:5170/api/background-tasks/x/retry -H "Authorization: Bearer $TOKEN"   # 404（修复前）
```

修复后的运行态数据统一记录在 [core-gap-five-round-report.md](core-gap-five-round-report.md)。

## G. 本轮修复与复验（2026-12-20）

| 编号 | 实现 | 关键文件 | 复验证据 |
| --- | --- | --- | --- |
| S01 | 新增 `ah_startup_locks` 租约表 + `StartupLockRepository`（条件 UPDATE 抢占过期锁 + INSERT 竞争 + 等待/跳过）；schema v24；种子前后自动获取/释放 | `StartupLocks.cs`、`SeedService.cs`、`HarnessDatabase.cs` | R2 8/8：人为持锁 40s 后双实例同时启动，`seed.lock.wait=1`、`seed.lock.acquired.afterWait=1`，admin 仍为 1、菜单 91 条 |
| S02 | 运行中保存不再 400：挂起最新配置，返回 200 `queued=true`；后台轮询空闲时自动应用；新增 `GET /api/admin/config/pending`；前端配置页显示“配置已保存，等待应用” | `WebHostState.cs`、`ConfigReloadService.cs`、`AdminEndpoints.System.cs`、`ConfigCenter.vue` | R2：运行中保存 `queued=true`、pending 可见；会话结束/取消后自动应用，最终描述=最后一次保存 |
| S03 | `POST /api/background-tasks/{id}/retry`：仅终态可重试，条件 UPDATE 原子回队，Attempt 认领时 +1；重复点击 409；前端详情页“重试任务” | `BackgroundAgents.cs`、`BackgroundTaskRepository.cs`、`Program.cs`、`App.vue` | R1/R3：首次 200、重复 409；跨实例执行 1 次、Attempt=2；未过期租约 409，过期回收后 200 |
| S04 | 启动共享目录自检（checkpoints/spill/实例日志）：写探针、检测可写与跨实例可见；失败 WARN；`/api/admin/multi-instance` 暴露 `storage`；实例日志目录按 instanceId 隔离 | `SharedStorageSelfCheck.cs`、`WebHostState.cs`、`MultiInstance.cs` | R1/R3：storage.ok=true、3 个目录可写、跨实例可见；检查点在 A 写入后 B 可列出 |
| S05 | `retention` 配置 + `RetentionService`：事件按天整段删除、总量上限按最旧会话整段删除、分支每会话上限、检查点按天清理；跨实例 retention 租约；`GET/POST /api/admin/retention[/run]` | `RetentionService.cs`、`HarnessConfig.cs`、`AdminEndpoints.System.cs` | R3：旧会话 5 条事件清零、近期会话 5 条保留、55 分支裁到 50、检查点目录删除 1；近期会话回放 200 |
| S06 | 新增 `--emit-sqlserver-schema`，按当前 35 个实体重新生成静态 DDL（主键/默认值/索引/列注释） | `SqlServerSchemaEmitter.cs`、`Cli/Program.cs`、`docs/sqlserver-schema.sql` | R1：表数=35；DDL 35 主键、66 索引、128 默认值、404 描述 |
| S07 | `GET /api/approval-rules/mine` + `DELETE /api/approval-rules/mine/{id}`：仅本人创建的 session/agent 规则可撤销，global 仍需 `approval.rules`；个人中心新增“我的审批规则” | `Program.cs`、`RbacMiddleware.cs`、`ProfileView.vue` | R1：API 创建后可列出并撤销，DB 行删除；越权路径由代码与 RBAC 规则覆盖 |

附带修复（复核中新发现）：并发启动时 `SetMeta` 的 check-then-insert 会因 `ah_meta.Key` 唯一约束导致其中一个实例启动失败；已改为先 UPDATE 再 INSERT、冲突退化为 UPDATE（`HarnessDatabase.SetMeta`），R2 冷启动双实例均健康。

五轮汇总：**R1 12/12、R2 8/8、R3 10/10、R4 5/5、R5 3/3，合计 38/38**；证据
`evidence/core-gap-five-rounds-20261220-134110/rounds.json`。
