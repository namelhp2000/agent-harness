# 核心缺口修复五轮验证报告（2026-12-20）

> 起点：`main@cf2768a335f96bd9b6d7d63cb4cc4804c3e3a1e9`（schema v23）。
> 本轮：合并台账 → 修复 7 项核心缺口 → schema v24 → 五轮真实双实例 + HTTP + Playwright。
> 证据：`evidence/core-gap-five-rounds-20261220-134110/`（`rounds.json`、实例日志、截图）。
> 复现：`python3 scripts/core_gap_rounds.py`（约 3 分钟）；快速子集 `--skip-r5` / `--only-r3`。

## 0. 结论

| 目标 | 结果 |
| --- | --- |
| 核心未修复项是否已处理 | S01–S07 全部修复并复验（台账 33 项：已修复 22、设计取舍 5、环境阻塞 6、未修复 0） |
| 多实例首次种子 | 单实例执行，其他实例等待后跳过；人为持锁 40s 时 `seed.lock.wait=1`，无重复用户/菜单 |
| 运行中配置热重载 | 不再 400；返回 200 `queued=true`，空闲后自动应用，最后一次保存生效；取消运行后同样应用 |
| 后台任务重试 | 显式接口 + 前端按钮；重复点击 409；跨实例只执行一次（Attempt=2）；租约未过期 409、过期回收后可重试 |
| 共享目录/检查点 | 启动自检 3 个目录可写、跨实例探针可见；A 的检查点 B 可列出；失败会 WARN 并暴露 `storage` |
| 保留清理 | 旧会话事件整段删除、近期事件保留、分支 55→50、检查点目录删除；近期会话回放 200 |
| SQL Server DDL | 由当前 35 个实体生成：35 表、35 主键、128 默认值、66 索引、404 列/表描述 |
| 主题 | 顶栏三态（亮色/暗色/跟随系统）常驻且持久化，R5 浏览器复验通过（非回归） |
| 构建/单测 | 后端 0 警告 0 错误；前端 Vite 构建通过；单测 117/117 |
| 五轮 | R1 12/12、R2 8/8、R3 10/10、R4 5/5、R5 3/3，合计 **38/38** |

## 1. 环境与方法

| 项 | 值 |
| --- | --- |
| 服务 | ASP.NET Core（.NET 11），`AgentHarness.Web` |
| 实例 | 5170 / 5171，`HARNESS_INSTANCE_ID=cg-a/b-<stamp>` |
| 数据库 | 共享 `.harness/core-gap-rounds.db`，SQLite WAL |
| 模型 | `mock`（确定性，避免外部密钥影响并发/故障结论） |
| 恢复手段 | `write_file` 触发审批暂停，制造可控的“运行中会话”，再保存配置/取消/杀进程 |
| 浏览器 | Playwright Chromium headless，1440/1024/390/320 |
| 构建 | `dotnet build AgentHarness.sln -warnaserror`；`npm run build` |

## 2. R1 台账复核与修复项闭环（12/12）

| 检查 | 结果 |
| --- | --- |
| 健康/实例标识 | ok，`cg-a-<stamp>` |
| schema | v24，`ah_*` 表 35 张 |
| 种子报告 | `missing-only`，executed=true |
| 共享目录自检 | `storage.ok=true`，checkpoints/spill/instance-logs 均可写、跨实例可见 |
| 待应用接口 | `pending=false` |
| 后台重试 | 首次 200，任务 completed 且 Attempt=2 |
| 重试幂等 | 第二次 409 |
| 审批自助 | `/mine` 列出本人规则 1 条，撤销后 DB 行删除 |
| DDL 快照 | `CREATE TABLE` = 35 |
| 主题源码 | light/dark/system 三态存在 |

## 3. R2 并发启动/种子锁 + 热重载排队（8/8）

| 场景 | 结果 |
| --- | --- |
| 冷启动双实例同时启动 | 两个实例均健康；admin=1、菜单=91；种子锁行已释放 |
| 人为持锁 40s 竞争 | `seed.lock.wait=1`、`seed.lock.acquired.afterWait=1`；后启动实例等待而非并发播种 |
| 运行中保存配置 | 200 `queued=true`；`/api/admin/config/pending` 返回 pending=true、runningSessions=1 |
| 空闲自动应用 | 审批结束（会话结束）后 ≤5s pending 清零，描述=最后一次保存 `R2 待应用-final` |
| 取消后应用 | 取消运行后 queued 保存自动应用，描述=`R2 取消后应用` |
| 并发启动遗留修复 | `SetMeta` 唯一键竞争导致启动失败，改为 UPDATE→INSERT→冲突再 UPDATE |

## 4. R3 重试 + 跨实例检查点 + 共享目录 + 保留清理（10/10）

| 场景 | 结果 |
| --- | --- |
| B 实例重试 A 库中的 failed 任务 | 200；completed；Attempt=2；ChildSession 唯一 |
| 重复点击 | 409 |
| 未过期租约重试 | 409；租约过期回收为 interrupted 后重试 200 |
| 跨实例检查点 | A 会话（`8815cc0e7205`）在 B 可列出 1 个检查点，目录存在 |
| 共享目录可见 | A/B 探针均存在，storage.ok=true |
| 保留清理 | 旧会话 5 条事件清零；近期会话 5 条保留；55 分支裁到 50；检查点目录删 1；耗时 21ms |
| 回放 | 近期会话详情 200 |
| 清理报告 | skipped=false，sessionsTrimmed=1、eventsDeleted=5、branchesDeleted=5 |

## 5. R4 故障注入与一致性（5/5）

| 场景 | 结果 |
| --- | --- |
| 外部持有 SQLite 写事务 3s | 6/6 配置写成功（WAL + busy_timeout + DbRetry） |
| 写入中 kill B | 16 个在途客户端全部断开（预期），B 重启后健康 |
| 租约过期 | running→interrupted，Attempt=1，LeaseOwner=null，未重复执行 |
| 挂起配置 + kill 实例 | 保存返回 200；A 被杀后重启，版本轮询自动应用，描述=`R4 重启后应用` |
| 数据一致性 | `duplicateSessionSeq=0`、`duplicateNotificationDedup=0`、`duplicateBackgroundChild=0`、`expiredBackgroundLeases=0` |

## 6. R5 全量回归与浏览器（3/3）

| 检查 | 结果 |
| --- | --- |
| 登录/对话/配置页/409 冲突提示/通知/日志分页/多实例卡片/实例 B 访问 | ok |
| 主题三态 | 菜单含“亮色/暗色/跟随系统”；选择暗色后刷新 `data-theme=dark` |
| 视口 | 320/390/1024/1440 均无横向溢出 |

截图（`evidence/core-gap-five-rounds-20261220-134110/screenshots/`）：

| 截图 | 说明 |
| --- | --- |
| [r5-01-home-1440.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-01-home-1440.png) | 登录后工作台 |
| [r5-02-chat-1440.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-02-chat-1440.png) | 对话发送与回复 |
| [r5-03-config-1440.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-03-config-1440.png) | 智能体配置页 |
| [r5-05-maintenance-1440.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-05-maintenance-1440.png) | 多实例写入/存储自检卡片 |
| [r5-06-logs-1440.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-06-logs-1440.png) | 日志分页 |
| [r5-09-config-conflict.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-09-config-conflict.png) | 409 冲突提示 |
| [r5-theme-dark.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-theme-dark.png) | 暗色主题持久化 |
| [r5-config-320.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-config-320.png) | 320 视口 |
| [r5-config-390.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-config-390.png) | 390 视口 |
| [r5-config-1024.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-config-1024.png) | 1024 视口 |
| [r5-config-1440.png](../../evidence/core-gap-five-rounds-20261220-134110/screenshots/r5-config-1440.png) | 1440 视口 |

## 7. 架构改动与边界

| 改动 | 行为 |
| --- | --- |
| 启动租约 | `ah_startup_locks(Key PK, Owner, ExpiresAt/UpdatedAt Unix ms)`；条件 UPDATE 抢占过期锁，INSERT 竞争，等待/超时跳过；租约 10 分钟，崩溃可重入 |
| 配置挂起 | 运行中保存不再失败；内存保存最新配置 + 版本号，5s 轮询空闲时应用；仅本实例挂起，其他实例按 `ah_config_changes` 版本轮询 |
| 后台重试 | 终态任务条件 UPDATE 回 queued；调度器原子认领后 Attempt+1；重复点击/租约冲突 409 |
| 保留清理 | 事件/快照按会话整段删除（保留 Seq 连续性）；分支每会话上限；检查点按天；跨实例 `retention` 租约 |
| 存储自检 | 启动写实例探针，检测目录可写与跨实例可见，失败 WARN 并在管理端可见 |
| 静态 DDL | CLI 反射实体生成 SQL Server DDL（主键/默认值/扩展属性/索引），避免文档漂移 |

边界（未变）：

1. SQLite 仍是单写者；本轮验证正确性/恢复，不宣称写吞吐线性扩展。
2. 后台任务“至多一次”按 Attempt 保证；重试是显式的新 Attempt，不自动重跑。
3. 保留清理默认 180 天事件、50 分支/会话、30 天检查点；近期 7 天会话受保护；清理失败保留旧数据并记录原因。
4. 共享目录自检只证明同机/同挂载可见；跨机 NFS/对象存储未验证。
5. PostgreSQL/MySQL 仍无服务端；SQL Server DDL 只做静态生成，未连真库执行。

## 8. 仍存环境阻塞

真实厂商模型密钥、PostgreSQL/MySQL、容器/OS 隔离、真实手机/蜂窝网络、第三方远程 MCP 企业凭据、多机共享存储——均未具备，保留在 [core-gap-register-v2.md](core-gap-register-v2.md) D 表。

## 9. 复现命令

```bash
cd frontend && npm run build && cd ..
export PATH="$HOME/.dotnet:$PATH"
dotnet build AgentHarness.sln -warnaserror
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj
dotnet run --project src/AgentHarness.Cli -- --emit-sqlserver-schema docs/sqlserver-schema.sql
python3 scripts/core_gap_rounds.py
```
