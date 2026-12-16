# Agent Harness 全系统功能审计（2026-12-16）

本文从系统架构分层出发，对当前实现做一次端到端功能审计：先列出分层与功能模块，再按“离线自测 → 在线 API/SSE → 重启/鉴权/浏览器”三轮验证，记录用例与结果，最后给出测试矩阵、结论与仍存在的限制。

## 1. 审计范围与方法

| 轮次 | 环境 | 手段 | 规模 |
| --- | --- | --- | --- |
| 第一轮 | 离线，`HARNESS_MODEL_PROVIDER=mock` | `dotnet build` + `--self-test` | 41 项用例 |
| 第二轮 | 在线，`http://localhost:5170`，无密钥自动回退 Mock | HTTP / SSE 脚本 `/tmp/api-test.sh` | 111 项断言 |
| 第三轮 | 在线 + 第二实例 + 桌面浏览器 | 重启恢复、Bearer 鉴权、配置中心/对话 UI 实测 | 16 项检查 |

基线数据（审计前后一致）：智能体 4、模型档案 4、工具 20、MCP 服务器 1、技能配置 2、会话 0、审批规则 0、schema v2。第二轮所有写操作均在结束时回滚到基线。

## 2. 架构分层与功能模块清单

| 架构层 | 功能模块 | 关键实现 | 对外入口 |
| --- | --- | --- | --- |
| Abstractions | 对话消息、Agent 事件、会话、工具契约 | `ChatMessage`、`AgentEvent`、`AgentSession`、`AITool` | 被 Core/Web 引用 |
| Core · Agent | 对话循环、流式、工具回填、运行中插话、检查点回调 | `ChatClientAgent`、`LoopAgent` | `AIAgent.RunAsync / RunStreamingAsync` |
| Core · Tools | 文件/时间/HTTP/Shell/待办/记忆/技能脚本工具、路径安全、审批策略 | `FileSystemTools`、`ToolInvoker`、`PolicyToolApprovalPolicy` | 工具表 |
| Core · Skills | 渐进披露、目录/zip/Git/内联技能、脚本执行、文件树与预览 | `AgentSkillsSource`、`SkillSources`、`SkillBrowser` | `/api/skills/{name}/tree|file` |
| Core · MCP | stdio / Streamable HTTP 传输、工具/资源/提示词、白黑名单 | `McpClient`、`McpToolset`、`McpTransportRegistry` | `/api/mcp/{server}/call|resource|prompt` |
| Core · Sessions | 文件 / 内存 / 数据库会话存储、自动保存、恢复 | `AgentSessionStore`、`DatabaseSessionStore` | `/api/sessions` |
| Core · Compaction | 滑动窗口、摘要压缩、工具结果优先裁剪、pipeline 组合、上下文窗口钳制 | `CompactionStrategies` | 运行期自动触发 |
| Core · Diagnostics | 分级日志、JSONL 审计日志、复合事件接收器 | `HarnessLogger`、`EventJournal` | `.harness/journal.jsonl` |
| Hosting · Config | appsettings + 环境变量 + 数据库覆盖、校验、热重载 | `ConfigLoader`、`DatabaseConfigStore` | `/api/config`、`/api/admin/reload` |
| Hosting · Providers | Provider 注册表、别名、密钥引用、Mock 回退 | `ModelProviderRegistry`、`HarnessRuntimeBuilder` | `/api/admin/models` |
| Hosting · Plugins | 模型 Provider / 工具 / MCP 传输 / 技能来源四类扩展点 | `HarnessPluginHost`、`ToolPluginRegistry` | `/api/admin/plugins` |
| Hosting · Profiles | 每智能体的模型、工具、技能、MCP、模式解析与合并 | `AgentProfileResolver` | `/api/agents`、`/api/meta` |
| Data | SQLite 建表/迁移、实体仓储、事务探针、seed/apply | `HarnessDatabase`、各 `*Repository` | `/api/admin/database` |
| Web | 最小 API、SSE、审批代理、会话管理、静态 SPA | `Program.cs`、`ApprovalBroker`、`SessionManager` | HTTP |
| Web · Security | 登录 + RBAC（JWT + 权限码），`HARNESS_WEB_TOKEN` 自动化令牌；health 与静态资源放行 | `AuthService`、`RbacMiddleware` | 全部 `/api/*` |
| Frontend | Vue3 + Element Plus：配置中心 5 页签、模型厂商、技能文件浏览、对话时间线 | `ConfigCenter.vue`、`App.vue` | 浏览器 |

## 3. 三轮测试记录

### 3.1 第一轮：构建 + 离线自测（41/41）

```bash
DOTNET_ROOT=/workspace/.dotnet11 PATH=/workspace/.dotnet11:$PATH \
  dotnet build AgentHarness.sln -c Debug
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli --no-build -- --self-test
```

覆盖分组与结果：

| 分组 | 用例 |
| --- | --- |
| 对话与流式 | 工具循环（模型→工具→回填→回答）、流式增量聚合、运行中消息注入 + 事件 |
| 工具调用 | 审批拒绝/允许、路径逃逸、Shell/HTTP 限制、工具开关过滤、异步技能脚本、评测循环 |
| 技能 | 渐进披露、资源读取、脚本执行、zip 导入、内联技能与白名单、文件树/预览/逃逸/符号链接 |
| MCP | stdio 连接与工具/资源/提示词、MCP 工具进入 Agent 循环、HTTP 传输、工具白黑名单、`none` 隔离 |
| 审批 | 规则允许/拒绝优先于模式并持久化、plan 模式拦截写操作 |
| 会话与恢复 | 文件/内存/数据库三种 store、历史与待办恢复、检查点逐步骤回调 |
| 压缩 | 超阈值裁剪、摘要压缩、工具结果优先压缩 |
| Provider | 内置厂商/别名/`apiKeyEnv`、Ollama 默认值、配置校验、模型档案 seed/更新/默认切换/Apply |
| 插件 | 四类扩展点加载与发现、MCP 传输注册表、未知传输拒绝 |
| 数据库 | 建表、实体 CRUD、事务提交/回滚、配置覆盖、会话数据库持久化 |
| 可观测性 | 运行事件写入 JSONL，含 `RunStartedEvent` / `RunCompletedEvent` |

结果：**41/41 通过**（新增符号链接防护与审计日志两项断言）。

### 3.2 第二轮：在线 API / SSE（111/111）

脚本只做读与可回滚的写，结束时恢复基线。

| 组 | 数量 | 关键断言与结果 |
| --- | --- | --- |
| 健康检查与发现 | 9 | health 200、schema v2、4 档案、默认工具 28、审批模式齐全、会话开启、技能可见 |
| 多智能体隔离 | 18 | 工具数 planner 14 < coder 21 < researcher 24 < default 28；planner/researcher 无 `write_file`/`run_command`；coder 无 `http_get`；researcher 技能白名单 1；coder 切换 deepseek 后 default 仍 openai；`none` 时 coder MCP 0、default 保持 1；未绑定调用 `ok:false`；部分更新保留其他字段 |
| 对话与流式 | 14 | SSE 依次收到 `run_start`/`model_request`/`delta`/`done`，无 `error`；会话落库消息 2 条、可列表/重命名；空标题 400、未运行插话 409、空插话 400、非法 ID 400、不存在 404 |
| 审批 | 10 | 待审批数组、未知 callId 早到决定 `accepted=true` 且不记忆、非法模式 400、模式切换与 meta 同步、规则增删 |
| 技能导入与浏览 | 11 | 技能配置 2；文件树含节点；读取 `SKILL.md` 内容非空；`../` 逃逸 400；未知技能 404；缺 path 400 |
| 模型 Provider | 13 | 5 个内置 Provider；mock 档案创建/入库/部分更新保留 provider/删除；非法 provider 400；重复 409；默认档案禁删 400 |
| 配置 / 工具 / MCP / 数据库 / 插件 | 20 | 配置快照含 `config.agents` 且无 `apiKey`/`sk-`；工具 20；内置模块禁删；MCP 部分更新成功；非法 URL 400；临时 MCP 增删；数据库 sqlite + 事务提交/回滚；四类扩展点可发现；coder 基线恢复 |
| 清理 | 2 | 会话删除 200，再查 404 |

结果：**111/111 通过**。

### 3.3 第三轮：重启恢复 + 鉴权 + 浏览器

| 检查 | 结果 |
| --- | --- |
| 重启前创建会话、重命名并对话 | 会话 ID 生成，SSE `done`，标题“重启恢复测试” |
| 重启 Web 进程后恢复 | `GET /api/sessions/{id}` 200，标题保留、消息 2 条，列表可见 |
| 鉴权实例 `:5181`（`HARNESS_WEB_TOKEN`） | `/api/health` 无 token 200；`/api/agents` 无 token 401、Bearer 200、错误 token 401、`X-Harness-Token` 200；`/api/chat` 无 token 401；SPA `/` 无 token 200；`/api/admin/models` Bearer 200；鉴权实例读取会话 200/401 符合预期 |
| 浏览器 · 配置中心 | 5 个页签：智能体 4 / 模型 4 / 工具 20 / MCP 1 / 技能 2；模型厂商下拉含 openai、deepseek、ollama、mock、azure-openai；技能“浏览”树含 `SKILL.md`、`references/checklist.md`、`scripts/smoke.sh`，预览非空 |
| 浏览器 · 对话 | 发送“你好”后出现 AI 回复（Mock 标注，列出 28 个工具），左侧会话列表出现“你好 2 条 · 554 tok” |
| 清理 | 删除 UI 测试会话；数据库回到基线（会话 0） |

## 4. 按功能的测试矩阵

图例：● 通过；○ 未在本轮直接触发（由同层其他用例或离线用例覆盖）；— 不适用。

| 功能 | 第一轮 离线 | 第二轮 在线 API | 第三轮 重启/浏览器 | 结论与证据 |
| --- | --- | --- | --- | --- |
| 对话与流式 | ● 工具循环、增量聚合 | ● SSE 4 类事件 + done，无 error | ● 浏览器回复可见 | 通过；Mock 与真实流式路径共用 `RunStreamingAsync` |
| 工具调用 | ● 审批/路径/异步/开关 | ● 每智能体工具表 28/21/24/14 | ● UI 显示 28 工具 | 通过；隔离按 include/exclude/category 生效 |
| 技能导入与文件浏览 | ● 目录/zip/内联/脚本/符号链接 | ● 技能 2、树/文件/逃逸 400 | ● 树 + 预览 | 通过；新增符号链接不进入文件树 |
| MCP | ● stdio/http/资源/提示词/白黑名单 | ● 绑定、`none` 隔离、工具/资源/提示词、越权拒绝 | ● 默认继承 demo | 通过；空列表=继承全部，`none`=完全关闭 |
| 审批 | ● 允许/拒绝/规则/plan | ● 模式切换、规则增删、早到决定 | ○ | 通过；在线 Mock 不触发真实弹窗 |
| 会话持久化与恢复 | ● 三种 store、检查点 | ● CRUD/重命名/消息落库 | ● 重启后标题与 2 条消息恢复 | 通过 |
| 历史压缩 | ● 滑动/摘要/工具结果/窗口/管道 | ○ 在线未构造超阈值会话 | ● 离线专项 | 通过（离线 47/47；见 test-report 20 节） |
| 运行中插话 | ● 注入 + 事件 | ● 未运行 409、空内容 400 | ○ | 负向通过；正向在线未触发（Mock 单轮完成） |
| 检查点 | ● 每步骤回调持久化 | ● 对话后会话已保存 | ● 重启可读 | 通过 |
| 模型 Provider | ● 注册表/别名/密钥引用/校验 | ● 5 厂商、档案 CRUD、部分更新、按智能体切换 | ● UI 厂商下拉 | 通过；密钥仅存环境变量名 |
| 插件体系 | ● 四类扩展点加载 | ● `/api/admin/plugins` 总览 | ● UI 厂商来自注册表 | 通过 |
| 配置中心 | ● 配置覆盖/校验 | ● 快照不含密钥、管理 CRUD、热重载 | ● 5 页签与表单 | 通过 |
| 数据库 | ● 建表/CRUD/事务/会话 | ● 表计数、事务探针 | ● 重启数据保留 | 通过 |
| 鉴权 | — | ○ 未启用实例 | ● 8 项 Token 矩阵 | 通过；单 Token 粗粒度 |
| 可观测性 | ● JSONL 事件断言 | ● journal 增长且含 `agent_event` | ○ | 通过；无轮转/指标导出 |
| 前端交互 | — | — | ● 配置中心 + 对话 | 通过；控制台无错误 |

## 5. 本轮发现并修复的问题

| # | 问题 | 现象 | 修复 |
| --- | --- | --- | --- |
| 1 | 技能文件树会进入符号链接目录 | `ReadFile` 已拒绝链接文件，但 `BuildDirectory` 会递归链接目录，可能枚举技能目录之外的内容 | `SkillBrowser.BuildDirectory` 先读取属性，跳过所有 `ReparsePoint`（文件与目录）；新增自测断言“链接不出现、链接文件读取被拒绝” |
| 2 | 模型档案部分更新回退 provider | `PUT /api/admin/models/{name}` 未传 `provider` 时校验按 `openai` 处理，可能误报 baseUrl 或覆盖语义 | `Validate` 接收已有档案，provider/model/baseUrl/timeout 等按“请求值 → 已有值”合并；在线用例验证仅改 description 后 provider 仍为 `mock` |
| 3 | 智能体部分更新被误判为缺少 name | `PUT /api/admin/agents/{id}` 只传 `mcpServers` 或 `model` 时返回 400“name 不能为空”，且 model/mode 回退默认值参与校验 | `ValidateAgent` 接收已有档案并合并必填项、范围项与 MCP 列表；在线用例完成“只改 model”“只改 mcpServers”并通过 |
| 4 | MCP 服务器部分更新被误判为缺少 command/url | `PUT /api/admin/mcp-servers/{name}` 仅改超时会按 stdio 校验并要求 command | `ValidateMcp` 接收已有档案，transport/command/url/timeout 按合并值校验；在线用例仅改 `timeoutSeconds` 成功 |
| 5 | 可观测性缺少自动化回归 | 审计日志只有实现，没有断言 | 新增离线用例：运行一次对话后校验 JSONL 行数、`kind=agent_event`、包含 `RunStartedEvent` 与 `RunCompletedEvent` 载荷 |

涉及文件：

- [SkillBrowser.cs](../src/AgentHarness.Core/Skills/SkillBrowser.cs)
- [ModelAdminApi.cs](../src/AgentHarness.Web/ModelAdminApi.cs)
- [AdminEndpoints.cs](../src/AgentHarness.Web/AdminEndpoints.cs)
- [SelfTestRunner.cs](../src/AgentHarness.Cli/SelfTestRunner.cs)

## 6. 结论

1. 列出的 15 个功能域均有可运行实现，三轮共 168 项检查通过（41 离线 + 111 在线 + 16 重启/鉴权/UI）。
2. 多智能体隔离在工具、技能、MCP、模型四个维度均按配置生效，未发现“每个智能体都调用全部工具”的问题；隔离语义为：工具/技能按 include/exclude/glob，MCP 空列表继承全部、`none` 完全关闭、显式列表只加载指定服务器，模型按档案独立解析 provider/endpoint/密钥引用。
3. 配置中心与运行期热重载一致：管理 API 写入数据库后重建运行时，`/api/meta` 立即反映新工具/技能/MCP；部分更新缺陷已修复并回归。
4. 持久化与恢复可靠：SQLite 会话在进程重启后保留标题与消息；文件/内存/数据库三种 store 均有离线覆盖。
5. 安全基线可用但仍是“单机工具”级别：Bearer Token 能保护全部 API，技能路径与符号链接逃逸被拒绝；插件与工具执行仍在同一进程内，不构成强安全边界。

## 7. 仍存在的限制与风险

**隔离与权限**

- MCP 的“空列表=继承全部启用服务器”是隐式语义，API 调用方容易误以为空表示不加载；必须显式传 `["none"]`。前端表单已提示，但直接调 API 无提示。
- MCP 调试接口 `/api/mcp/{server}/call|resource|prompt` 默认开启（`web.enableMcpDebugApi=true`），任何通过鉴权的调用方都能调用该智能体绑定的 MCP 工具；它不是细粒度授权接口。
- 鉴权只有单一静态 Token（环境变量），无用户、角色、租户、调用方审计；`/api/health` 与静态 SPA 按设计免鉴权。
- 智能体隔离是配置层过滤，不是进程/沙箱隔离；插件以完全信任方式在进程内运行，可访问文件系统与数据库。

**能力边界**

- 在线 Mock 模型单轮完成，无法在 HTTP 层触发真实审批弹窗与运行中正向插话；这两条正向路径仅由离线 `ScriptedChatClient` 覆盖。
- 历史压缩在线未构造超阈值会话；离线用例已覆盖滑动/摘要/工具结果/窗口钳制/pipeline 五种路径（test-report 第 20 节）。
- SSE 不支持断线续传或事件回放；连接中断后需重新拉取会话，运行结果依赖结束时的保存。
- 技能浏览限制 600 个节点、单文件预览 512 KB；二进制文件只返回 `isBinary`，不提供下载或十六进制预览；符号链接被一律隐藏，合法的链接技能也无法浏览。
- 模型密钥只从环境变量读取，没有加密密钥库、轮换或按请求覆盖；`hasCredentials` 仅表示变量存在。
- 令牌估算为启发式；摘要压缩依赖模型调用，失败时只保证不破坏会话，不保证摘要质量。

**运维与观测**

- JSONL 审计日志无轮转、无保留策略，长期运行会持续增长；只记录 Agent 事件，不含 HTTP 访问日志与鉴权失败审计。
- 无指标（QPS/延迟/令牌消耗聚合）与分布式追踪导出；当前可观测性以日志和 SSE 为主。
- SQLite 为单写者模型；多实例共享同一数据库时（本次鉴权实例）只做了读验证，并发配置写入可能遇到锁等待。
- 未做压力/并发/长稳测试；本轮为功能审计，不覆盖性能与容量结论。

## 8. 复现命令

```bash
# 构建
DOTNET_ROOT=/workspace/.dotnet11 PATH=/workspace/.dotnet11:$PATH dotnet build AgentHarness.sln -c Debug

# 第一轮：离线自测
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli -c Debug --no-build -- --self-test

# 第二轮：在线 API / SSE（需 Web 已在 5170 启动）
bash /tmp/api-test.sh

# 第三轮：鉴权实例
HARNESS_WEB_TOKEN=audit-token-123 HARNESS_WEB_PORT=5181 \
  dotnet src/AgentHarness.Web/bin/Debug/net11.0/AgentHarness.Web.dll
```
