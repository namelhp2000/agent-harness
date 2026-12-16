# 架构与代码质量评审（2026-12-16）

## 1. 范围与方法

- 范围：`AgentHarness.Abstractions / Core / Data / Hosting / Web / Cli`、插件与 MCP 示例、前端控制台、种子与审计脚本。
- 方法：阅读项目依赖与关键实现、构建告警统计、模块评分、3 轮全量回归、冷启动计时、优雅停机计时。
- 评分：1-5 分，5 为最佳；分数是工程判断，不是形式化度量。
- 约束：保持现有 HTTP 接口、配置键、数据库 schema 与命令行为兼容；不做大规模重写。

## 2. 模块评分

| 模块 | 可维护性 | 可扩展性 | 结构清晰度 | 功能完整性 | 高可用性 | 结论 |
| --- | --- | --- | --- | --- | --- | --- |
| Abstractions / Core 契约 | 4 | 4 | 4 | 4 | 4 | 契约稳定，无反向依赖 |
| 配置（HarnessConfig / DatabaseConfigStore） | 4 | 4 | 4 | 5 | 4 | 校验完整，优先级清晰 |
| 数据层（SqlSugar / 实体 / 仓储 / 迁移） | 4 | 4 | 4 | 5 | 4 | 多 provider 可用，本轮补探活 |
| 种子（JSON 分层 + 代码种子） | 4 | 5 | 4 | 5 | 4 | 校验与幂等完整 |
| 安全 / Auth / RBAC | 4 | 4 | 4 | 5 | 3 | 单实例会话与登录限速 |
| Agent 运行时 / 工具 / 技能 / MCP | 4 | 5 | 4 | 4 | 3 | 循环有上限，无分布式任务队列 |
| Web API / 前端控制台 | 3 | 4 | 3 | 4 | 3 | 大文件集中，本轮拆出健康端点 |
| 日志 / 可观测性 | 4 | 4 | 4 | 5 | 4 | 有界队列 + drain，按实例存储 |
| CLI / 自测 | 4 | 3 | 4 | 5 | 5 | 覆盖高，但 SelfTestRunner 过大 |
| 插件 / MCP 集成 | 4 | 5 | 4 | 4 | 3 | 发现机制成熟，插件进程内运行 |
| 运行时生命周期 / HA | 3 → 4 | 3 → 4 | 3 → 4 | 3 → 4 | 2 → 4 | 本轮补齐存活/就绪/停机边界 |

## 3. 问题清单与优先级

### P0（本轮已修复）

| 编号 | 问题 | 严重级别 | 改进方案 | 影响范围 |
| --- | --- | --- | --- | --- |
| A1 | 只有 `/api/health`，且始终返回 200，无法区分“进程活着”和“可接流量”；数据库不可用时负载均衡仍会转发 | 高 | 新增 `/api/health/live` 与 `/api/health/ready`；ready 执行 `SELECT 1`，停机或探活失败返回 503 | Web、运维、负载均衡 |
| A2 | 没有显式停机状态；收到 SIGTERM 后无法在探针层提前摘流 | 高 | `ApplicationStopping` 标记 + ready 返回 `stopping/503`；显式 `HostOptions.ShutdownTimeout=30s` | Web 生命周期 |
| A3 | 启动失败路径未释放已创建的数据库连接 | 中 | 两个启动 catch 中统一 `database?.Dispose()` | Web 启动 |
| A4 | 健康检查没有启动耗时、实例标识、运行时长，难以定位多实例/慢启动 | 中 | 增加 `instance`、`startedAt`、`startupMs`、`uptimeSeconds`；启动 banner 打印耗时 | 可观测性 |
| A5 | 健康检查没有独立回归脚本 | 中 | 新增 `scripts/audit/health-ha-test.sh`，14 项检查，连续 3 轮通过 | 测试体系 |

### P1（建议下一阶段实施）

| 编号 | 问题 | 严重级别 | 改进方案 | 影响范围 |
| --- | --- | --- | --- | --- |
| B1 | `WebHostState`（926 行）与 `AdminEndpoints`（1294 行）职责集中，配置热重载与 CRUD 混在一起 | 中 | 抽出 `AgentConfigService` / `ModelConfigService`，端点只做参数校验与响应映射 | Web 可维护性 |
| B2 | 审批 Broker、会话运行锁、后台智能体均为进程内状态；多实例下审批与取消不跨实例 | 高 | 引入数据库/Redis 协调层，或明确单实例部署并做粘性会话 | 高可用、集群部署 |
| B3 | 登录限速按实例内存计数，多实例可绕过 | 中 | 限速计数迁移到数据库/Redis；保留当前内存实现作为单机默认 | 安全、HA |
| B4 | 日志队列按实例独立，`/api/admin/logs` 只能看到当前实例 | 中 | 保持本地队列，增加集中式 `ILogStore`（ElasticSearch/OTLP）实现 | 可观测性 |
| B5 | `SelfTestRunner` 3338 行，单文件覆盖全部领域 | 低 | 按 Agent/Config/DB/Security/Log 拆成 partial 文件或独立测试项目 | 可维护性 |
| B6 | `/api/chat` 只受 Agent 循环与 HttpClient 超时约束，没有请求级总超时 | 中 | 增加 `web.chatTimeoutSeconds`，超时向 SSE 发 `error` 事件并释放运行锁 | 稳定性 |

### P2（长期/部署层）

| 编号 | 问题 | 严重级别 | 改进方案 | 影响范围 |
| --- | --- | --- | --- | --- |
| C1 | SQL Server 在本环境是手工解包运行，无 systemd/容器编排 | 中 | 生产使用官方容器 + 健康探针 + 持久卷 + 定期备份 | 部署 |
| C2 | SQL Server 高可用（AlwaysOn/故障转移）未覆盖 | 高 | 连接串指向可用性组监听器；应用侧只读重试，写失败上抛 | 生产 HA |
| C3 | 前端没有端到端自动化，主要依赖接口审计 | 低 | 补充 Playwright 冒烟：登录、配置页、日志页 | 前端质量 |
| C4 | 详细健康端点公开模型/数据库摘要 | 低 | 生产可只暴露 live/ready；详细端点加内网限制或令牌 | 安全 |
| C5 | 会话、审计日志无自动归档/备份策略（日志仅保留期清理） | 中 | 增加备份脚本与恢复演练；按租户/时间分区 | 运维 |

## 4. 本轮实施内容

| 文件 | 改动 |
| --- | --- |
| `src/AgentHarness.Web/HealthEndpoints.cs` | 新增 `/api/health`、`/live`、`/ready`；提供可测试的 `EvaluateReadinessAsync` |
| `src/AgentHarness.Data/HarnessDatabase.cs` | 新增 `PingAsync`：`SELECT 1` + 2 秒超时，失败返回 false |
| `src/AgentHarness.Web/Program.cs` | 启动时间/实例信息；停机标记；`HostOptions.ShutdownTimeout=30s`；启动失败释放数据库；banner 打印启动耗时 |
| `src/AgentHarness.Web/RbacMiddleware.cs` | `/api/health/*` 全部公开，避免新探针被 401 拦截 |
| `scripts/audit/health-ha-test.sh` | 健康/就绪/公开性 14 项检查 |
| 文档 | 本文、`architecture.md` §17、`test-report.md` §30、`sqlserver-runbook.md` 探针说明 |

接口兼容性：`/api/health` 原有字段全部保留，仅新增字段；`/api/agents` 等业务接口未改动；数据库 schema 未变。

## 5. 质量指标前后对比

| 指标 | 优化前 | 优化后 | 说明 |
| --- | --- | --- | --- |
| 构建警告 | 0 | 0 | `dotnet build AgentHarness.sln -c Debug` |
| 构建错误 | 0 | 0 | 同上 |
| 离线自测 | 59/59 | 59/59（连续 3 次） | 无回归 |
| SQLite 在线回归 | 456/456 | 456/456/轮 × 3 轮 | 每轮另加健康检查 14×3 |
| 健康探针检查 | 0（无独立探针） | 14/14 × 9 次 | live/ready/公开性 |
| 单轮总检查数 | 456 | 498（456 + 42） | 3 轮共 1494 |
| 总断言数（含自测） | 515（456+59） | 1671（1494 + 177） | 0 失败 |
| 模块依赖环 | 0 | 0 | 层级：Abstractions → Core → Data/Hosting → Web/Cli |
| 最大依赖深度 | 3 | 3 | 未新增跨层引用 |
| 冷启动（空库 + standard 种子） | 2816/2919/2971 ms，均值 2902 | 2898/2809/2800 ms，均值 2836 | 降低约 2.3%，在噪声范围内；探针未增加启动成本 |
| 优雅停机 | 无量化 | 27/34/37 ms，0 次 drain 超时 | SIGTERM 后端口关闭，日志队列无告警 |
| 运行期错误率 | 未统计 | 3 轮功能测试 0 失败 | 受控异常探针除外 |
| 最大源文件 | `SelfTestRunner.cs` 3338 行 | 同左 | 未改动；列为 P1 重构项 |

说明：未引入 SonarQube/NDepend 等复杂度工具；以构建告警、依赖环、最大文件行数、长文件清单作为可复现的代理指标。重复代码未做 token 级统计，避免引入不可复现的工具依赖。

## 6. 测试记录

### 6.1 离线自测

| 轮次 | 结果 |
| --- | --- |
| 1 | 59/59 |
| 2 | 59/59 |
| 3 | 59/59 |

### 6.2 健康探针模块

| 轮次 | SQLite 5170 |
| --- | --- |
| 1 | 14/14（连续 3 次） |
| 2 | 14/14（连续 3 次） |
| 3 | 14/14（连续 3 次） |

### 6.3 全量在线回归（SQLite）

每轮：auth 29、权限 6、配置 175、RBAC 30、菜单 45、加固 20、安全 55、新功能 39、日志 26、legacy 31 = **456/456**。

| 轮次 | 结果 |
| --- | --- |
| 1 | 456/456 |
| 2 | 456/456 |
| 3 | 456/456 |

### 6.4 优雅停机

| 轮次 | 退出耗时 | drain 告警 | 端口关闭 |
| --- | --- | --- | --- |
| 1 | 37 ms | 0 | 是 |
| 2 | 34 ms | 0 | 是 |
| 3 | 27 ms | 0 | 是 |

### 6.5 SQL Server

上一轮已在真实 SQL Server 2022 Developer Edition 完成 **458/458** 与重启持久化验证。本轮沙箱重置后 `/opt/mssql` 与 `/tmp` 工具被清理，未重新安装实例；本次改动只新增通用 `SELECT 1` 探活与 Web 端点，未修改 SQL Server 分支。部署/验证步骤见 [sqlserver-runbook.md](sqlserver-runbook.md)。

## 7. 高可用能力评估

| 能力 | 现状 | 结论 |
| --- | --- | --- |
| 存活探针 | `/api/health/live` | 已具备 |
| 就绪探针 | `/api/health/ready`，数据库 2 秒探活，停机 503 | 已具备 |
| 优雅停机 | 30 秒宿主超时；先摘流标记，再 drain 日志、释放后台任务/DB | 已具备 |
| 请求超时 | 模型/工具/HTTP 均有超时；`/api/chat` 无总超时 | 部分具备，见 B6 |
| 重试 | 模型请求按 `maxRetries`；数据库无自动重连重试 | 部分具备 |
| 无状态化 | 配置/会话在数据库；审批、运行锁、后台任务在内存 | 单实例 OK，多实例需改造 |
| 多实例 | 共享数据库可读；审批/取消/限速不跨实例 | 需粘性会话或协调层，见 B2/B3 |
| 日志 | 有界队列 + 停机 drain + 保留期清理 | 单实例具备；集中式需 B4 |
| 备份/恢复 | 文档有 SQL Server 数据目录说明，无自动备份 | 未覆盖，见 C5 |

## 8. 仍存在的限制

1. 审批、会话运行锁、后台智能体是进程内状态，无法直接水平扩展到多实例。
2. 登录限速为单实例内存计数。
3. `/api/chat` 没有请求级总超时；依赖 Agent 循环上限和模型/工具超时。
4. SQL Server 本轮未重新启动验证；上一轮真实实例结果仍有效，代码层未改 provider 分支。
5. 未引入静态分析/复杂度平台，复杂度指标为代理值。
6. 前端无端到端自动化；本轮为接口与页面可访问性回归。
7. 详细健康端点仍公开模型与数据库摘要，生产可按 C4 收紧。

## 9. P1 落地：结构拆分（2026-12-16 第二轮）

### 9.1 完成项

| 编号 | 原问题 | 本轮结果 | 证据 |
| --- | --- | --- | --- |
| B1 | `AdminEndpoints` 1294 行，CRUD 与配置应用混在一起 | 按智能体/工具/MCP/技能/系统拆为 6 个 partial 文件；用户/角色/菜单从 `AuthApi` 拆为 4 个文件 | 最大管理端点文件 1294 → 334 行 |
| B5 | `SelfTestRunner` 3338 行单文件 | 按 Agent/Session/Compaction/Skills/MCP/Config/Plugins/Database/Security/Observability/Seed 拆为 11 个领域 partial + 主文件 + 测试替身 | 最大自测文件 3338 → 485 行；仍为 59 个用例 |
| 新增 | 配置解析/热重载散落在端点和 `WebHostState` | 新增 `ConfigReloadService`（加载、校验、应用、失败语义）与 `WebRuntimeComposer`（运行时装配） | 端点不再直接调用 `ConfigLoader/DatabaseConfigStore` 组合逻辑 |
| B6 前置 | 配置应用失败语义分散 | 统一为 `AdminMutationResult(ok/saved/applied/message/entity)`，行为不变 | 175 项配置矩阵通过 |

### 9.2 文件布局

```text
Web/
  AdminEndpoints.cs              入口 + 共享字段 + MapAdminApi
  AdminEndpoints.Agents.cs       智能体 CRUD / 校验 / DTO
  AdminEndpoints.Tools.cs        工具 CRUD / 校验 / DTO
  AdminEndpoints.Mcp.cs          MCP CRUD / 校验 / DTO
  AdminEndpoints.Skills.cs       技能 CRUD / 导入 / DTO
  AdminEndpoints.System.cs       数据库状态 / 种子 / reload
  AdminEndpoints.Shared.cs       种子执行、配置应用、通用校验
  ModelAdminApi.cs               模型 CRUD（原已独立）
  AuthApi.cs                     登录/刷新/me/登出/会话/改密 + 共享 helper
  AuthApi.Users.cs               用户与直接授权
  AuthApi.Roles.cs               角色列表
  AuthApi.Menus.cs               菜单与权限列表
  AuthApi.Roles.Mutations.cs     角色增删改/复制/预览/启停
  AuthApi.Audit.cs               认证审计查询
  WebHostState.cs                运行时资产与状态访问
  WebRuntimeComposer.cs          按配置构建/释放运行时、后台任务、OTLP
  ConfigReloadService.cs         配置加载、校验、热重载与结果映射

Cli/
  SelfTestRunner.cs              入口、断言、通用 helper
  SelfTestRunner.Agent.cs        工具循环/审批/模式/守卫/后台
  SelfTestRunner.Session.cs      会话/待办/流式/注入/检查点
  SelfTestRunner.Compaction.cs   压缩策略
  SelfTestRunner.Skills.cs       技能发现/导入/浏览/类技能
  SelfTestRunner.Mcp.cs          MCP 连接/选择/HTTP/传输注册表
  SelfTestRunner.Config.cs       配置解析/覆盖/校验/模型库
  SelfTestRunner.Plugins.cs      插件加载
  SelfTestRunner.Database.cs     数据库 CRUD/会话 store/SQL Server 静态审计
  SelfTestRunner.Security.cs     认证与 RBAC
  SelfTestRunner.Observability.cs 遥测/日志脱敏/日志中心
  SelfTestRunner.Seed.cs         种子/分层/代码种子
  SelfTestRunner.Helpers.cs      跨领域测试辅助
  SelfTestRunner.TestDoubles.cs  测试替身与模拟客户端
```

### 9.3 兼容性

- 路由：拆分前后唯一路由集合均为 **79 条**，无新增、无缺失；方法/路径/请求体/响应结构未改。
- 配置键：`HARNESS_*`、`appsettings.json`、数据库配置覆盖逻辑未改。
- 数据库 schema：v10 未变，未新增表/列/索引。
- 依赖方向：`Abstractions → Core → Data/Hosting → Web/Cli` 未变，未新增项目引用。

### 9.4 测试与指标

| 指标 | 拆分前 | 拆分后 |
| --- | --- | --- |
| 构建警告 / 错误 | 0 / 0 | 0 / 0 |
| 离线自测 | 59/59 | 59/59 × 3 |
| 全量在线回归 | 456/456 | 456/456 × 3 轮 |
| 健康探针 | 14/14 | 14/14 × 3 |
| 配置重载专项 | 未单测 | 3/3（reload 200 + applied=true + 18 个档案） |
| 最大管理端点文件 | 1294 行 | 334 行 |
| 最大自测文件 | 3338 行 | 485 行 |
| 最大源文件 | 3338 行（SelfTestRunner） | 2023 行（HarnessConfig，未改动） |
| 冷启动（3 次均值） | 2836 ms | 2850 ms（噪声范围内） |
| 路由数 | 79 | 79 |

### 9.5 本轮未闭环的 P1/P2

1. `WebHostState` 仍有 819 行，持有运行时切换与元数据缓存；进一步拆分需要引入运行时生命周期接口，风险高于收益，暂缓。
2. `AdminEndpoints.Shared.cs` 仍承载种子执行与通用校验，后续可独立为 `SeedAdminService`。
3. B2/B3/B4/B6 仍为进程内实现：审批、运行锁、登录限速、日志队列、`/api/chat` 总超时。
4. P2 项（SQL Server 高可用、备份恢复、前端 E2E、详细健康端点收紧）未在本轮处理。

## 10. 后续路线（更新）

1. P1-B2/B3：引入数据库/Redis 协调审批、运行锁与登录限速，明确多实例部署模式。
2. P1-B4/B6：集中式日志存储；`/api/chat` 总超时与 SSE 错误收尾。
3. P2-C5：数据库备份/恢复脚本与演练记录；P2-C3 前端 E2E；P2-C4 收紧详细健康端点。
4. 可选：将 `AdminEndpoints.Shared` 的种子执行拆为独立服务；为 `WebHostState` 引入运行时生命周期接口。
