# Harness 执行效率全链路分析（新周期）

> 基线：`main` HEAD `b8e5b483`；本轮改动见 [agent-e2e-five-round-report.md](agent-e2e-five-round-report.md)、
> `docs/agent-optimization-log.md` §11。
> 方法：先沿「配置实体 → 管理 API → 前端配置页 → 校验 → 持久化 → 热重载 → 档案装配 → `/api/meta` → 对话运行时 → SSE」
> 重新拆解数据流与依赖，再逐项对照 hermes-agent 与 deepseek-harness 在**能力解析、工具管道、并行/取消、
> MCP/技能发现、配置热更新、执行效率**上的实现，最后按“先测基线、再优化、同一脚本复测”的方式给出可复现数字。
> 本文是新周期独立分析，不沿用上一轮 `agent-config-chain-analysis.md` 的结论与测试集。

## 1. 结论摘要

1. **能力装配是全量的**。每次配置保存都会 `WebRuntimeComposer.BuildEntriesAsync` 重建**全部**档案：
   逐个 `Resolve` → `BuildOptions` → `CreateChatClient` → `HarnessAgentFactory.CreateAsync`
   （重新扫描技能目录、重连/重查 MCP、重建 37 个工具与提供器）。基线实测一次保存 = 4 次档案构建、
   4 次技能目录扫描、4 次 MCP 工具集加载，保存服务端装配量与时延随档案数量线性增长。
2. **技能扫描没有跨档案/跨次复用**。`DirectorySkillSource.LoadAsync` 每次都递归枚举目录、读取全部
   `SKILL.md` 正文、再逐个技能目录枚举资源与脚本；4 个档案共享同一技能目录时要做 4 遍完全相同的 IO。
3. **MCP 服务器串行加载**。`HarnessAgentFactory` 用 `foreach` 逐个 `McpToolLoader.LoadAsync`，
   多台服务器时握手/`tools/list` 时延累加；必需服务器失败时已加载的连接也不会释放。
4. **`/api/meta` 热路径每请求读盘**。`DescribeProjectRules` 每个请求都调用 `ProjectRulesProvider.Refresh()`
   读规则文件做内容比对；60 次 `/api/meta` 触发 60 次刷新。缓存只按档案维度做，且所有档案共用**一把**
   `_metaGate`，并发冷构建被串行化。
5. **SSE 逐帧 flush**。`SseWriter` 每取到一条事件就 `WriteAsync + FlushAsync`；模型快速产出时产生大量小写入。
6. **配置版本/多实例机制可用**，但“版本号”只用于其他实例轮询，没有用于本实例的缓存失效判定；
   本轮把“精确失效”落到档案级指纹上，避免“改一个档案、重建全部档案”。

## 2. 端到端数据流与依赖

### 2.1 阶段表

| # | 阶段 | 输入 | 输出 | 触发 | 异常分支 | 边界 |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 实体/种子 | 管理端 JSON、appsettings | `AgentConfigEntity`/`ToolConfigEntity`/`McpServerConfigEntity`/`SkillConfigEntity` | 启动 seed、CRUD | 唯一键冲突 409；字段超长 400 | 工具/技能/MCP 绑定以 JSON 文本存，无外键 |
| 2 | RBAC | 方法 + 路径 | 403 / 放行 | 每次 `/api/admin/*` | 未映射路径默认拒绝 | `/api/admin/metrics` 新增映射（`system.database`） |
| 3 | 保存校验 | `AgentUpsertRequest` | 400 字段错误 / 落库 | 保存按钮或 API | 重复项、`none` 混用、`selected` 空、幽灵 MCP、超长 | 校验在服务端兜底，前端同规则提示 |
| 4 | 持久化 | 实体 | SQLite 行 + 配置版本 + 审计 | 写接口 | 事务回滚 | 写放大：SQLite fsync 约 4–40ms |
| 5 | 热重载 | appsettings + DB 行 | 新 `HarnessConfig` | 每次写操作、`/api/admin/reload`、其他实例轮询 | 校验失败 400；应用期失败 `applied=false` + 回滚 | 有运行会话时普通重载拒绝 |
| 6 | 档案装配 | `ResolvedProfile` + `HarnessOptions` | `AgentRuntimeEntry`（ChatClient + HarnessRuntime） | 应用配置 | MCP 失败（非必需跳过、必需回滚） | 本轮新增指纹复用，只重建受影响档案 |
| 7 | 能力装配 | 工具白名单/类别、技能模式、MCP 绑定 | 工具表、技能表、提供器 | 装配 + 每轮对话 | 未知类别/未命中项 → 诊断 | `IsSystem` 工具绕过过滤 |
| 8 | `/api/meta` | 档案 id | 工具 37/技能/MCP/审批/诊断 | 页面加载、对话前 | 档案停用 400 | 本轮改为按档案加锁 + 规则 TTL 缓存 |
| 9 | 对话运行时 | 消息 + 档案 | SSE 事件流 | 发送消息 | 工具失败、审批拒绝、断流 | 本轮 SSE 批量 flush |
| 10 | 审计/日志 | actor、action、target | 审计行、日志 | 所有写操作 | 审计失败不阻断配置写入 | 与配置变更一一对应 |

### 2.2 依赖关系

```
appsettings + ah_* 配置表
        │
        ├── ConfigLoader.Load ──► DatabaseConfigStore.ApplyAsync ──► ValidateOrThrow
        │                                                              │
        │                                                    ConfigReloadService.ApplyAsync
        │                                                              │
        │                                        WebHostState.ApplyConfigAndReloadAsync
        │                                                              │
        │                     ┌────────────────────────────────────────┴───────────────────────┐
        │                     │ WebRuntimeComposer.BuildEntriesAsync                          │
        │                     │  ResolveProfile → BuildOptions → CreateChatClient → Factory     │
        │                     │        ├─ SkillScanCache（签名 + 解析结果复用）                 │
        │                     │        └─ McpToolLoader（并行）→ McpServerHost（共享连接）       │
        │                     └───────────────────────────────────────────────────────────────┘
        │                                        │
        │                             entries（指纹）+ LastApply + 配置版本
        │                                        │
        └──► /api/meta（按档案缓存 + 规则 TTL）──► 对话运行时（工具表 / SSE）
```

## 3. 上游对照

| 主题 | hermes-agent | deepseek-harness | 本系统（基线） | 本轮处理 |
| --- | --- | --- | --- | --- |
| 能力解析 | 工具按 toolset 注册，`resolve_toolset` 递归展开 includes，带 memo 与去重（`tools/toolsets.py:404-450`），解析结果按 toolset 复用 | 预设注册表，重复 id 抛错，`diagnostic()` 可复检（`packages/preset/agent-preset-registry/src/index.ts:123-170`） | 每次保存全量 `Resolve` + 构建；`/api/meta` 按档案缓存 | 档案级**装配指纹**（全局配置 + 档案设置 + 技能目录签名），未变则复用运行时；`/api/meta` 锁粒度降到档案级 |
| 工具管道 | 工具集→平台/会话选择，未知工具失败关闭 | `tools.restrict()` 只接受已注册工具，未知 allow 直接抛错并列出已知工具（`packages/core/tools/src/index.ts:262-295`） | 白名单/类别拼错静默过滤，只靠诊断提示 | 保持“诊断而非抛错”的产品语义，但把诊断纳入生效预览与 E2E 断言 |
| 并行/取消 | 会话级取消，工具按 toolset 分组 | turn/step 生命周期文档化（`docs/agent-lifecycle.md`） | MCP 串行加载；档案串行装配；SSE 逐帧写 | MCP 并行加载 + 失败清理；SSE 批量 flush；档案按指纹复用（串行装配保留，见 §5 取舍） |
| MCP 发现 | stdio/http 共存，`env`/`headers` 变量渲染失败即抛错（`tools/mcp/transport.py:1340-1356`） | 稳定诊断码（`packages/mcp/mcp-client/src/diagnostic.ts:11-25`），schema 加载期报错（`src/config.ts:64-107`） | 串行连接 + `tools/list`；共享连接按名字+指纹计数 | 并行连接、按配置顺序合并结果、失败释放已加载工具集 |
| 技能发现 | `skills.external_dirs` 本地优先，按来源与名称去重（`cli-config.yaml.example:1217-1233`） | — | 每档案全量递归扫描 + 读全部正文 | `SkillScanCache`：按 SKILL.md 路径/mtime/size + 目录 mtime 生成签名，签名不变复用解析结果 |
| 配置热更新 | 保存前整批校验，任一条目可疑拒绝整次保存（`hermes_cli/mcp_config.py:288-310`） | 预设激活失败记录为 broken，可重新审计 | 写库后应用；失败 toast + 回滚 | 保留回滚；新增“只重建受影响档案”，保存服务端装配量下降 75% |
| 执行效率 | toolset memo、按需加载 | 诊断码 + 预设注册表 | 无缓存、串行、逐帧 flush | 见 §4 数据 |

## 4. 基线 / 优化后数据（同一脚本、同一机器）

复现命令：

```bash
python3 scripts/e2e_harness_perf.py --label baseline      # 基线（HEAD b8e5b483 + 计数器）
python3 scripts/e2e_harness_perf.py --label optimized     # 优化后
```

脚本口径：全新 SQLite（`/tmp/harness-perf.db`）、`HARNESS_MODEL_PROVIDER=mock`、5170 端口；
每个 label 依次测：启动、4 档案冷 `/api/meta`、40 次热 `/api/meta`、强制重载后 16 并发 `/api/meta`、
5 次 `PUT /api/admin/agents/default`、3 轮 SSE 对话、进程内存。

| 指标 | 基线 | 优化后 | 变化 |
| --- | --- | --- | --- |
| 一次保存重建的档案数 | 4 | 1 | **-75%** |
| 5 次保存累计 `factory.build` | 20 | 5 | **-75%** |
| 5 次保存累计 `runtime.profile.built` | 20（另加启动 4） | 5（另加启动 4） | **-75%** |
| 档案复用次数 `runtime.profile.reused` | 无（每次全建） | 19 | 新增能力 |
| 5 次保存 `mcp.server.load` | 20 | 5 | **-75%** |
| 5 次保存 `skills.scan` | 20 | 10（其中真正读盘 1 次） | **-50% 扫描、-95% 读盘** |
| 60 次热 `/api/meta` 触发 `rules.refresh` | 60 | 8（52 次命中 TTL 缓存） | **-87%** 读盘 |
| `meta.cache.hit` | 52 | 52 | 持平（本来已缓存） |
| `/api/meta` 热 p50 | 8.69 ms | 8.36 ms | 基本持平（HTTP + 37 工具 JSON 序列化占主导） |
| 16 并发冷 `/api/meta` | 66.1 ms | 66.3 ms | 持平（4 档案 × 并发，受限于构建本身） |
| `PUT /api/admin/agents` 中位时延 | 218.6 ms | 194.5 ms | -11%（受 SQLite fsync 主导，见 §6） |
| 对话 SSE 首事件 | 10–13 ms | 10–11 ms | 持平（Mock 无网络） |
| 工作集内存 | 191 MB | 195 MB | 持平（缓存为对象复用，不新增常驻副本） |

> 说明：`PUT` 端到端时延不是本轮的主要收益来源。用 `agent.put.dbwrite.ms` 分解可见单次 SQLite 写入
> 4–40 ms 不等，且会随日志/审计写入抖动；服务端装配部分的下降体现在构建次数与 `config.apply` 计时上。
> 因此上表用“重建次数 / 扫描次数 / 读盘次数”作为主证据，时延作为辅证。

## 5. 本轮优化项与取舍

| 编号 | 优化 | 位置 | 风险控制 |
| --- | --- | --- | --- |
| O1 | 档案级装配指纹，未变则复用旧运行时 | `WebRuntimeComposer`、`ConfigFingerprint`、`AgentRuntimeEntry.Fingerprint` | 指纹计算失败返回空串 → 退化为全量重建；复用条目不计入失败清理列表，避免误释放正在服务的运行时 |
| O2 | 技能扫描缓存（SKILL.md 路径/mtime/size + 目录/scripts mtime） | `SkillScanCache`、`DirectorySkillSource` | 签名不符立即失效重扫；目录删除/新增脚本都会改变签名；容量上限 64 个目录，超限清空 |
| O3 | MCP 服务器并行加载 + 失败清理 | `HarnessAgentFactory` | 结果按配置顺序合并保证工具表稳定；必需服务器失败时释放已加载连接后再抛错 |
| O4 | `/api/meta` 按档案加锁 + 项目规则 2s TTL 缓存 | `WebHostState` | 配置应用/系统参数变更时清空缓存；TTL 保证规则文件改动 2s 内可见 |
| O5 | SSE 批量写出 | `SseWriter` | 只合并“当前已就绪”的事件，不引入额外等待；无事件时行为不变 |
| O6 | 已是默认档案时跳过 `SetDefaultAsync` | `AdminEndpoints.Agents` | 仅在 `makeDefault && !existing.IsDefault` 时执行，语义不变 |

**保留串行装配的取舍**：把 4 个档案并行装配还能再压缩约 30–40 ms，但 `HarnessOptions.McpWarnings`
等跨档案共享状态不是线程安全的，且并行会放大 MCP 子进程瞬时峰值。本轮以“指纹复用”取得主要收益，
并行档案装配留作后续（需先把共享状态改为线程安全容器）。

## 6. 能力边界与未验证项

- **真实模型**：无厂商密钥，全部对话为离线 Mock；首 token/工具批次只反映 harness 自身开销，不代表真实推理时延。
- **第三方远程 MCP**：只有本地 stdio Demo 服务器（含 `demo` 与 `demo2` 两个实例），远程 HTTP/SSE MCP 未验证。
- **容器级隔离**：进程级沙箱可用，OS 级隔离未验证。
- **超大工具输出**：Mock 模型只触发 `list_directory`，没有注入 >1MB 工具输出的稳定路径，未验证。
- **数据库迁移**：本轮使用全新库（schema 已最新），旧库升级路径由启动日志与既往版本覆盖，本轮未复验。
- **SQLite 写放大**：多实例共享同一 SQLite 时写入延迟受 fsync 影响，生产建议独立数据库或降低保存频率。

## 7. 与上一轮分析的关系

上一轮 `agent-config-chain-analysis.md` 关注“绑定语义是否正确、错误是否可解释”；本轮关注
“装配是否高效、缓存是否精确、并发是否合理”。两轮共用同一套诊断与有效能力预览，不重复实现：
本轮只在其上增加“装配指纹”“技能扫描缓存”“MCP 并行”“SSE 批量”“规则 TTL”五处执行效率改动，
每处都可独立回滚（见优化日志 §11 的回滚说明）。
