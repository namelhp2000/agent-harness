# AgentHarness 系统架构说明

本文描述当前仓库（v2 配置）的完整架构、装配流程、配置到运行时的映射、扩展点与信任边界。
对照 `microsoft/agent-framework` 的逐项差异见 [agent-framework-analysis.md](./agent-framework-analysis.md)，
配置字段逐项说明见 [configuration.md](./configuration.md)，测试记录见 [test-report.md](./test-report.md)。

## 1. 目标与设计原则

1. **配置驱动**：模型、智能体档案、工具、技能、MCP、压缩、会话、审批、Web 全部由 `src/AgentHarness.Web/appsettings.json` + 环境变量决定；代码里不写死业务参数。
2. **装配与运行分离**：宿主（CLI / Web）只负责读取配置与生命周期；`HarnessAgentFactory` 负责把零件装成可运行 Agent。
3. **一切皆可插拔**：工具是 `AITool`，上下文能力是 `AIContextProvider`，模型是 `IChatClient`，审批是 `IToolApprovalPolicy`，存储是 `IAgentSessionStore`。
4. **安全边界运行时强制**：审批、工作区路径校验、命令黑名单、工具白名单、迭代/工具调用上限、输出截断都在运行时执行，不依赖提示词。
5. **依赖收敛**：核心运行时只使用 BCL + ASP.NET Core 共享框架；数据层引入 `SqlSugarCore`（含 SQLite 驱动）以满足可切换数据库的持久化需求，其余项目无第三方依赖。

## 2. 分层与项目结构

```
┌─────────────────────────────────────────────────────────────────────┐
│ 宿主层                                                              │
│  AgentHarness.Cli（REPL / 单轮 / 自测 / 评测 / 配置诊断）            │
│  AgentHarness.Web（HTTP API + SSE + 静态托管 + SPA 回退）            │
│  frontend（Vue 3 + TypeScript + Vite + Element Plus，构建到 wwwroot）│
├─────────────────────────────────────────────────────────────────────┤
│ 配置与装配层  AgentHarness.Hosting                                  │
│  HarnessConfig / ConfigLoader / ConfigValidator / AgentProfileResolver│
│  HarnessRuntimeBuilder / ApprovalRuleStore / DatabaseConfigStore     │
│  插件层：ModelProviderRegistry / ToolPluginRegistry / PluginHost      │
├─────────────────────────────────────────────────────────────────────┤
│ 数据访问层  AgentHarness.Data（SqlSugar）                           │
│  CodeFirst 建表 / 仓储 / 事务 / appsettings seed                    │
│  Agents / Models / Tools / McpServers / Skills / Sessions / Rules    │
├─────────────────────────────────────────────────────────────────────┤
│ 运行时核心  AgentHarness.Core                                       │
│  ChatClientAgent（模型循环 + 工具 + 压缩 + 注入 + 检查点）           │
│  ChatClients（OpenAI 兼容 / Mock / 重试 / 日志 / 遥测）              │
│  Providers（Todo / AgentMode / FileMemory / Skills）                │
│  Tools（文件 / 命令 / HTTP / 时间 / 工具调度与审批）                 │
│  Skills（SKILL.md 扫描 + 内联技能 + 来源注册表 + 渐进披露）          │
│  MCP（stdio / Streamable HTTP / 传输注册表 + 工具/资源/提示词适配）  │
│  Sessions（接口 + 文件 / 内存实现；数据库实现位于 Data）             │
├─────────────────────────────────────────────────────────────────────┤
│ 抽象层  AgentHarness.Abstractions                                   │
│  AIAgent / AgentSession / AIContextProvider / AITool / ChatClient    │
│  审批策略与规则 / 事件模型 / 会话存储接口                            │
└─────────────────────────────────────────────────────────────────────┘
```

| 项目 | 职责 |
| --- | --- |
| `src/AgentHarness.Abstractions` | 稳定接口与数据模型，不依赖其他项目 |
| `src/AgentHarness.Core` | 默认实现：模型客户端、Agent 循环、工具、技能、MCP、提供器、会话接口 |
| `src/AgentHarness.Data` | SqlSugar 实体、CodeFirst 建表、仓储、事务、会话/审批规则/配置持久化 |
| `src/AgentHarness.Hosting` | 配置模型、appsettings 加载、校验、档案解析、数据库 seed/覆盖、运行时装配；插件宿主与 Provider/工具注册表 |
| `src/AgentHarness.Cli` | 命令行宿主、自测、评测运行器、配置诊断 |
| `src/AgentHarness.Web` | ASP.NET Core 宿主、REST/SSE API、静态托管与 SPA 回退；配置文件也在此项目 |
| `frontend` | 独立 Vue 3 + TypeScript + Vite + Element Plus 前端工程（控制台 + 配置中心） |
| `mcp-servers/AgentHarness.DemoMcpServer` | 离线示例 MCP 服务器（工具 + 资源 + 提示词） |
| `skills/workspace-inspector` | 示例技能（SKILL.md + references + scripts） |
| `evals/smoke.json` | 离线评测套件 |

## 3. 启动与装配流程

CLI 与 Web 共用同一条装配链：

```
读取配置（src/AgentHarness.Web/appsettings.json / --config / HARNESS_CONFIG）
  → appsettings.{环境}.json 合并 + HARNESS_CFG__* / HARNESS_* 环境变量覆盖
  → 相对路径解析（工作区、会话、记忆、日志、技能、MCP 参数）
  → SqlSugar 建库建表（CodeFirst；默认 SQLite）
  → 首次 seed：智能体 / 工具 / MCP / 技能 / 审批规则写入数据库
  → 数据库覆盖：以可编辑的数据库配置为准
  → ConfigValidator.Validate（模型、档案引用、工具、技能、MCP、数值边界）
  → AgentProfileResolver.Resolve(profileId)
       默认 agent + 档案覆盖 + 全局模块配置 → ResolvedProfile
  → HarnessRuntimeBuilder.BuildOptions(profile) → HarnessOptions
  → HarnessRuntimeBuilder.CreateChatClient(profile) → IChatClient
  → HarnessAgentFactory.CreateAsync(...) → HarnessRuntime
  → 宿主运行（CLI REPL / Web API）
```

`HarnessRuntime` 持有 Agent、静态工具、上下文提供器、技能、MCP 连接以及工具过滤器；Web 为每个智能体档案各建一个运行时（`RuntimeCatalog` 语义），共享会话存储、审批规则与事件日志。

### 3.1 模型管道（由内向外）

1. 具体客户端：`OpenAiCompatibleChatClient`（OpenAI / Azure OpenAI / DeepSeek / 任意兼容端点）或 `MockChatClient`。
2. `RetryingChatClient`：429 / 5xx / 超时重试，次数来自 `model.maxRetries`（或档案）。
3. `LoggingChatClient`：请求/响应摘要与耗时。
4. `TelemetryChatClient`：`ActivitySource("AgentHarness")` span；配置 `telemetry.otlpEndpoint` 后由零依赖 OTLP/HTTP 导出器批量上报。

密钥只在 `ConfigLoader.ResolveModel` 中从环境变量读取，不进入配置对象、不写日志、不返回 Web API。

### 3.2 Agent 组装顺序

`HarnessAgentFactory.CreateAsync`：

1. 构建模型管道。
2. 静态工具：文件（读写删可分别关闭）、时间、HTTP、命令（默认关闭）、`ExtraTools` 扩展。
3. MCP：按档案选择服务器；连接后把远端工具/资源/提示词适配为 `AITool`；白/黑名单过滤。
4. 上下文提供器：Todo、AgentMode、FileMemory、Skills（文件 + 内联，白/黑名单过滤）。
5. 核心 `ChatClientAgent`：合并指令/消息/工具，去重后交给模型。
6. 装饰器：`LoggingAgent`；可选 `LoopAgent`（评测循环，失败重试）。
7. 返回 `HarnessRuntime`（含工具表、技能、MCP 连接、技能冲突记录，供宿主展示与释放）。

### 3.1 技能装配

- 目录来源（`skills.paths` / `sources[type=directory]`）先按完整路径排序，再递归扫描 `**/SKILL.md`，避免文件系统枚举顺序导致同名结果漂移。
- 每个技能带 `origin`：`imported/` 子目录 → `imported`；内置 `skills` 根 → `builtin`；其余目录 → `external`；内联/MCP/类技能各有独立值。
- 同名技能按 `inline > imported > external > builtin > mcp > class` 保留一个生效版本，被覆盖方写入 `AgentSkillsSource.Conflicts`，随 `HarnessRuntime.SkillConflicts` 暴露给配置页。
- `skills.builtinVisibleToAgents=false` 时，`include` 为空的档案会剔除 `builtin` 技能（显式 include 不受影响）。
- 各档案运行时各自持有过滤后的技能表；`/api/meta` 与 `list_skills` 读同一份，配置页的“全量目录”是独立扫描 + 各运行时并集，二者不会互相污染。


## 4. 配置体系

### 4.1 三层配置

| 层 | 位置 | 作用 |
| --- | --- | --- |
| 全局能力层 | `models` / `tools` / `skills` / `memory` / `sessions` / `approval` / `compaction` / `telemetry` / `web` / `mcpServers` / `database` | 定义所有可用能力及默认值 |
| 智能体档案层 | `agents.<id>` | 覆盖模型、指令、模式、上限、工具白/黑名单、技能、MCP、模块开关 |
| 运行期覆盖 | 环境变量 / CLI 参数 | 模型连接与密钥、端口、审批模式、数据库连接、少量开关；不写入仓库 |
| 数据库覆盖 | `ah_agents` / `ah_tools` / `ah_mcp_servers` / `ah_skills` | 首次由 appsettings seed，之后以数据库为准；管理 API 可热重载 |

配置来源优先级：代码默认值 < `src/AgentHarness.Web/appsettings.json` < 同目录 `appsettings.{环境}.json` < 环境变量 < 数据库配置实体。密钥只从环境变量读取，不进入任何一层配置文件或数据库。

### 4.2 档案解析

`AgentProfileResolver` 的合并规则：

1. 以 `agent`（默认智能体）为基础。
2. 档案中非空字段覆盖基础值（数值、指令、模式、模块开关等）。
3. 工具选择：档案 `tools.include/exclude/excludeCategories` 编译为运行时过滤器，作用于**静态工具 + MCP 工具**；技能调用工具是系统工具（`AITool.IsSystem`），由技能可见性自动注入，不参与该过滤器。
4. 模型：档案 `model` 引用 `models` 下的具名档案；`default` 使用根 `model`（环境变量覆盖只作用于它）。
5. MCP：档案 `mcpServers` 为空表示使用全部启用服务器；非空则按名称筛选。`["none"]` 是保留值，表示该档案完全不加载 MCP（与其他名称互斥）。
6. 技能绑定：`agent.skills` 为全局基线，档案 `skills.mode`（`inherit/all/selected/off`）+ `names` 显式清单覆盖或继承基线；旧 `include/exclude` 只在 `mode` 为空时按通配语义生效，并由启动迁移一次性展开。
7. 绑定诊断：`AgentBindingDiagnostics` 对工具白名单/黑名单/类别、技能选择、MCP 绑定做纯函数分析，
   输出稳定 code/level/field/message/suggestion；管理端“生效配置”与单测共用。
8. 热重载：`WebHostState.LastApply` 记录最近一次应用结果；高风险写操作在运行期构建失败时自动回滚数据库
   并重新应用旧配置（见第 36 节）。

### 4.3 配置校验

`ConfigValidator` 在启动期拦截：

- 未知模型 provider、非法 baseUrl、超时/重试越界；
- 档案引用不存在的模型 / MCP 服务器 / 指令文件；
- 审批模式、规则决策、压缩策略、会话存储类型非法；
- 数值边界（迭代、工具调用、端口、审批超时等）；
- MCP 名称重复、stdio 缺命令、HTTP 缺 URL、传输类型非法；
- 内联技能缺名称/正文、技能来源类型不支持；
- 管理端保存前的绑定校验：列表空值/重复/超长、`none` 互斥、`selected` 非空、
  `mcpServers` 与 `skills.mcpSources` 必须引用已配置服务器。

CLI 校验失败退出码 2；Web 启动失败并打印原因，不会带病运行。运行期应用失败不会只返回一次 toast：
`LastApply` 会记录 `applied/at/error`，高风险写操作自动回滚（第 36 节）。

## 5. 运行时核心

### 5.1 单轮 Agent 循环

`ChatClientAgent.RunAsync / RunStreamingAsync`：

1. `PrepareAsync`：加载/创建会话；写入初始模式；把输入消息立即写入历史（支持崩溃恢复）；依次执行提供器 `InvokingAsync` 合并指令/消息/工具；应用工具过滤器；去重。
2. 循环（受 `maxIterations` 限制）：
   - 运行中消息注入（`AgentRunOptions.MessageProvider`）；
   - 调用模型（流式/非流式）；
   - 追加 assistant 消息并触发检查点；
   - 有工具调用则经 `ToolInvoker` 执行（审批、超时、结果截断、事件），追加 tool 消息并触发检查点；
   - 无工具调用则结束。
3. `CompleteRunAsync`：压缩历史；`InvokedAsync` 回调提供器；最终检查点；发出 `RunCompletedEvent`。

### 5.2 工具调度与审批

`ToolInvoker`：

- 按名称查找工具，未知工具返回错误结果；
- 调用 `IToolApprovalPolicy.EvaluateAsync`：
  - 不需要审批 → 直接执行；
  - 规则命中 → 按规则（deny 优先）；
  - 否则按模式：`readonly` 逐个询问、`all` 放行、`deny` 拒绝；
  - plan 模式下有副作用的工具直接拒绝；
- 超时（`agent.toolTimeoutSeconds`）与结果长度截断（`agent.maxToolResultChars`）；
- 发出 `ApprovalRequested/ApprovalDecided/ToolStarted/ToolCompleted` 事件。

审批规则 `ApprovalRuleSet` 支持工具名通配（`write_*`）与类别（`file` / `shell` / `network` / `mcp` / `skill`），显式拒绝优先。规则可来自配置，也可由 Web 的“总是允许此工具”写入数据库 `ah_approval_rules`（数据库关闭时回退 `.harness/approval-rules.json`）。

### 5.3 历史压缩

`CompactionStrategies`：

| 策略 | 行为 |
| --- | --- |
| `sliding` | 从最旧消息开始滑窗裁剪，保持工具调用与结果成对 |
| `toolResults` | 优先把超长工具结果替换为预览 + 标记，再按需滑窗 |
| `summarize` | 移除旧消息并调用模型生成摘要，以 system 消息插入历史开头 |
| `pipeline` | 按 `compaction.pipeline` 顺序串联多个策略（默认 toolResults → sliding） |
| `contextWindow`（包装层） | `compaction.contextWindowTokens>0` 时，把预算钳制为 min(配置预算, 窗口 − 最大输出 − 预留) |

预算、保留条数、摘要长度、摘要提示词均可配置；压缩后发出 `CompactionEvent`。历史压缩只改变会话历史，不改变运行中的 `ApiMessages` 快照。

### 5.4 运行中消息注入与检查点

- `AgentRunOptions.MessageProvider`：每轮模型调用前轮询；新消息进入模型上下文与会话历史，并发出 `MessageInjectedEvent`。Web 的“插话”按钮即通过会话队列实现。
- `AgentRunOptions.CheckpointAsync`：assistant / tool 消息落盘后回调；Web 在 `sessions.checkpointEachStep=true` 时保存会话，进程崩溃后仍可恢复已完成步骤。
- `AIAgent.CurrentRunContext`：运行期间通过 `AsyncLocal` 暴露当前 Agent / 会话 / 选项，工具与提供器无需显式传递会话；运行结束自动恢复外层上下文，支持嵌套运行。

### 5.5 技能（渐进披露）

`AgentSkillsProvider` 分四层：

1. 广告：把 `name: description` 注入系统提示（不占大量 token）；
2. `load_skill(name)`：加载完整 `SKILL.md`；
3. `read_skill_resource(name, path)`：读取 `references/` 等资源；
4. `run_skill_script(name, script, args)`：执行 `scripts/`，可配置为必须审批。

技能来源：目录扫描（`skills.sources` / `skills.paths`）+ 配置内联技能（`skills.inline`）。绑定层（`skills.mode/names`）只决定“启用哪些技能”，旧 `include/exclude` 仅在未迁移时生效。

**技能工具是系统工具**：`list_skills / load_skill / read_skill_resource / run_skill_script` 由 `AgentSkillsProvider` 在存在可见技能时注入 `AIContext.Tools`，全部标记 `IsSystem=true`、`Category=skill`：

- 不进入 `ah_tools` 用户工具清单（schema v12 删除历史行，`/api/admin/tools` 也不返回）；
- 不受档案/全局 `tools.include/exclude/excludeCategories` 影响（`ChatClientAgent` 过滤时跳过系统工具），避免“工具白名单误关技能”；
- 技能为空或绑定 `off` 时不注入、`/api/meta` 也不暴露；
- 脚本能力由 `skills.enableScripts`（全局 + 档案覆盖）控制，`/api/meta` 用 `isSystem` 标识这些工具。

开源技能导入：`SkillImporter` 支持 zip 包与 Git 仓库（http/https，浅克隆 depth=1），只提取包含 `SKILL.md` 的目录，复制到第一个扫描路径下的 `imported/<name>`；导入完成后由管理 API 触发运行时重建，因此无需改代码或重启即可被 `AgentSkillsSource` 发现。zip 解压拒绝 `..` 路径逃逸，仓库/压缩包体积与脚本执行时间均有上限。

### 5.6 MCP

`McpClient` 是 JSON-RPC 2.0 客户端，传输层可替换：

- **stdio**：子进程 + 换行分隔 JSON；处理服务器请求（不支持的方法返回 JSON-RPC 错误）、超时、stderr 日志、进程树回收。
- **Streamable HTTP**：POST JSON-RPC，兼容 `application/json` 与 `text/event-stream` 响应，维护 `Mcp-Session-Id`。

`McpToolLoader` 把远端能力适配为本地 `AITool`：

- 工具：名称 `{server}__{tool}`，参数 schema 直接使用服务器 `inputSchema`；
- 资源：`{server}__resource__{name}`（`exposeResourcesAsTools=true`）；
- 提示词：`{server}__prompt__{name}`（`exposePromptsAsTools=true`），参数为 JSON 字符串。

支持服务器级工具白/黑名单、是否需审批、超时、是否必需（`required` 失败策略）。

### 5.7 会话

`IAgentSessionStore`：

- `SqlSugarAgentSessionStore`（默认，`sessions.store=database`）：`ah_sessions` 保存完整会话 JSON（`PayloadJson`）与列表列（标题、消息数、token 估算、时间、`OwnerUserId`）；
- `FileAgentSessionStore`：每会话一个 JSON 文件（原子写），数据库关闭时的回退；
- `InMemoryAgentSessionStore`：`sessions.store=memory` 或会话功能关闭时使用。

Web 创建会话时把当前登录用户写入状态包 `web_owner`，持久化为 `OwnerUserId`；`GET /api/sessions` 与单会话读写按角色
`DataScope` 过滤：`all` 可见全部，`self` 仅本人；历史无 owner 的会话仅 `all` 可见，自动化令牌视为 `all`。

会话历史包含用户、助手、工具调用与结果消息；`AgentSessionStateBag` 保存 Todo、模式、标题等提供器状态。审批规则默认写入 `ah_approval_rules`，数据库关闭时回退 `.harness/approval-rules.json`。

### 5.8 评测循环（LoopAgent）

`LoopAgent` 装饰器在最终回答不满足 `successContains` 时，把失败原因作为反馈重新运行，最多 `maxAttempts` 次。失败尝试的事件与流式增量会先缓冲、成功后放行，避免用户看到被丢弃的回答。

### 5.9 CLI 评测

`--eval <file>` 使用 `EvaluationRunner`：每个用例新建会话，运行 Agent，核对期望工具、禁止工具与最终文本，输出通过率并以退出码反映结果。

## 6. Web 宿主

### 6.1 API

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/health` | 健康检查（无需鉴权） |
| GET | `/api/agents` | 智能体档案列表 |
| GET | `/api/meta?agent=` | 工具/技能/MCP/审批/档案元数据 |
| GET | `/api/config?agent=` | 生效配置与能力诊断（可关闭） |
| GET/POST | `/api/sessions` | 会话列表 / 新建 |
| GET/PATCH/DELETE | `/api/sessions/{id}` | 详情 / 重命名 / 删除 |
| POST | `/api/sessions/{id}/inject` | 运行中插话 |
| POST | `/api/chat` | SSE 流式对话（`agent` 选择档案） |
| GET | `/api/approvals` | 待审批列表 |
| POST | `/api/approvals/{callId}` | 同意/拒绝（`scope=once/session/always`） |
| POST | `/api/approval-mode` | 切换审批模式 |
| GET/POST/DELETE | `/api/approval-rules` | 审批规则管理 |
| GET | `/api/skills/{name}?agent=` | 技能详情 |
| POST | `/api/mcp/{server}/call` | MCP 调试调用（可关闭） |
| POST | `/api/mcp/{server}/resource` | 读取 MCP 资源（可关闭） |
| POST | `/api/mcp/{server}/prompt` | 渲染 MCP 提示词（可关闭） |
| GET/POST/PUT/DELETE | `/api/admin/agents` | 智能体配置 CRUD（数据库） |
| GET/POST/PUT/DELETE | `/api/admin/tools` | 工具模块 / 工具开关 CRUD |
| GET/POST/PUT/DELETE | `/api/admin/mcp-servers` | MCP 服务器 CRUD |
| GET/POST/PUT/DELETE | `/api/admin/skills` | 技能目录 / 内联技能 CRUD |
| GET | `/api/admin/database` | 数据库状态与各表行数 |
| POST | `/api/admin/database/transaction-probe` | 事务回滚/提交自检 |
| POST | `/api/admin/reload` | 重新加载 appsettings + 数据库并热重载 |

完整的请求字段、校验规则与错误约定见 [frontend-backend.md](frontend-backend.md)。

### 6.2 SSE 事件

`run_start` / `model_request`（含 `toolNames`：本轮真正下发给模型的工具名）/ `delta` / `reasoning_delta` / `tool_start` / `tool_end` / `approval_required` / `approval_decided` / `message_injected` / `compaction` / `warning` / `run_complete` / `done` / `error` / `cancelled`。

### 6.3 安全开关

- `HARNESS_WEB_TOKEN`：设置后除 `/api/health` 外全部 API 需要 `Authorization: Bearer` 或 `X-Harness-Token`；比较使用定时安全比较。
- `web.enableConfigApi=false`：关闭配置诊断。
- `web.enableMcpDebugApi=false`：关闭 MCP 调试接口（该接口绕过审批，默认仅建议可信网络开启）。
- `web.allowedOrigins`：配置后启用 CORS 白名单。
- `web.host` 默认 `0.0.0.0`；仅本机使用可设为 `127.0.0.1`。

### 6.4 前端页签宿主与状态保留

菜单页在前端以浏览器式页签打开，路由仍是 Hash（`#/config/models`），路由表来自后端菜单树，因此页签天然受 RBAC 约束。核心由三部分组成：

| 模块 | 职责 |
| --- | --- |
| `frontend/src/tabs.ts` | 页签模型 `{key,path,title,icon,pinned,closable}`、固定优先排序、拖拽/键盘移动、按用户读写 localStorage、恢复时按当前权限过滤 |
| `frontend/src/components/TabBar.vue` | 页签栏交互：切换、关闭、固定、右键菜单、拖拽、中键关闭、双击刷新、横向滚轮、键盘操作 |
| `frontend/src/components/PageHost.vue` | 页面宿主：按页签懒挂载业务页面，用 `v-show` 保留表单/筛选/滚动；关闭页签即销毁实例；`epochs` 变化时重建以支持“刷新当前页签” |

对话页内联在 `App.vue` 中常驻（`v-show` 而非 `v-if`），切换页签不会卸载 SSE 读取循环，也不会重复订阅；切回时按需贴底。移动端（< 768px）隐藏页签栏但保留页签状态，放大后恢复。详见 [tabs-ui.md](tabs-ui.md)。

## 7. 扩展点

| 扩展点 | 方式 |
| --- | --- |
| 新工具 | 实现 `IToolPlugin` 并注册到 `ToolPluginRegistry`；或用 `AIFunctionFactory` 包装后加入 `HarnessOptions.ExtraTools` |
| 新模型提供方 | 实现 `IModelProviderFactory` 并注册到 `ModelProviderRegistry`；OpenAI 兼容端点只需新增模型档案 |
| 新 MCP 传输 | 实现 `IMcpTransportFactory` + `IMcpTransport` 并注册到 `McpTransportRegistry` |
| 新技能来源 | 实现 `ISkillSource` 并注册到 `SkillSourceRegistry`，配置 `skills.sources[].type` 即可启用 |
| 插件打包 | 实现 `IHarnessPlugin`，把程序集放入 `plugins/` 或写入 `plugins.assemblies` |
| 新上下文能力 | 实现 `AIContextProvider`（`InvokingAsync` / `InvokedAsync`），加入 `CoreAgentOptions.ContextProviders` |
| 新会话存储 | 实现 `IAgentSessionStore`，替换 `HarnessRuntimeBuilder.CreateSessionStore` |
| 新审批策略 | 实现 `IToolApprovalPolicy`，或组合 `ApprovalRuleSet` |
| 新智能体 | 在 `agents` 下新增档案并绑定模型档案，无需改代码 |
| 新压缩策略 | 实现 `ICompactionStrategy` 并扩展 `CompactionStrategies.Create` |
| 新遥测导出 | 订阅 `HarnessDiagnostics.Source`，或替换 `OtlpTelemetryExporter`；OTLP 端点由 `telemetry.otlpEndpoint` 配置 |

扩展契约、加载顺序与示例代码见 [plugin-architecture.md](plugin-architecture.md)。

## 8. 信任边界

| 边界 | 风险 | 控制 |
| --- | --- | --- |
| 模型输出 | 提示词注入、越权工具调用 | 工具白名单、审批、plan 模式、迭代/调用上限 |
| 文件系统 | 路径穿越、覆盖重要文件 | 工作区根目录强制校验、读写分离开关、写操作需审批 |
| 命令执行 | 任意命令 | 默认关闭、黑名单、允许命令前缀、超时、结果截断、审批 |
| 网络抓取 | SSRF / 数据外泄 | 默认需审批、允许主机列表、大小与超时限制 |
| MCP 服务器 | 不可信进程/远端 | 仅连接配置内服务器、必需/可选策略、工具白/黑名单、可要求审批 |
| 技能脚本 | 任意代码执行 | 脚本默认需审批、超时、只加载可信技能目录 |
| 会话数据 | 本地敏感信息 | 存于 `.harness/`，不进入 Web 响应以外的通道；不提交密钥 |
| Web API | 未授权/越权访问 | 本地账号 + JWT（含会话 `sid`）+ RBAC；每个接口按“方法 + 路径”映射菜单/按钮权限码（401/403），未登记路径默认拒绝；`HARNESS_WEB_TOKEN` 仅作 CI 自动化令牌 |
| 账号安全 | 暴力破解、密码复用 | 5 次失败锁定 15 分钟、密码历史禁复用最近 3 次、强制改密、安全戳轮换、登录/刷新/登出审计 |
| 会话安全 | 令牌泄露、会话残留 | 访问令牌短周期 + 刷新令牌轮换（只存摘要）+ 会话列表/单撤销/登出全部；改密与重置撤销全部旧会话 |
| 密钥 | 泄漏 | 只从环境变量读取；配置/日志/API 均不包含密钥 |

## 8.1 菜单驱动的权限体系

Web 层采用“后端下发菜单树 + 前端动态路由 + 按钮级权限”的模型（详见 [rbac.md](rbac.md)）：

| 层 | 实现 | 说明 |
| --- | --- | --- |
| 菜单目录 | `Hosting/Security/MenuCatalog.cs` → `ah_menus` | 目录/页面/按钮三级；数据库为权威来源，启动时只补种缺失的系统节点（`IsSystem=1`），不覆盖人工调整 |
| 菜单管理 | `MenuAdmin.vue` + `/api/admin/menus` | 树形表格增删改、同级排序、图标/路由/权限码、显示/隐藏、启用/禁用；系统节点/有子节点/被引用时 409 保护 |
| 角色授权 | `ah_role_menus`（RoleId + MenuCode） | 角色勾选页面与按钮；授予子节点自动补齐祖先与读取码；角色可启用/禁用 |
| 用户级授权 | `ah_user_menus`（UserId + MenuCode + Effect） | allow 追加、deny 排除；优先级 **deny > allow > 角色**，deny 对页面/目录向下剪枝 |
| 角色继承 | `ah_role_parents`（RoleId + ParentRoleId） | v6 多级继承启用父角色的菜单/按钮，带环检测；父角色禁用则整条父链失效 |
| 数据范围 | `ah_roles.DataScope` + `ah_sessions.OwnerUserId` | `all` 可见全部会话，`self` 仅本人创建；单会话读写越权返回 403 |
| 认证会话 | `ah_auth_sessions` + JWT `sid` | 一次登录一行；刷新令牌只存 SHA-256 摘要，轮换、撤销、登出全部 |
| 账号安全 | `ah_users.FailedCount/LockoutUntil` + `ah_password_history` | 5 次失败锁定 15 分钟；禁止复用最近 3 次密码 |
| 安全审计 | `ah_auth_audit` | 认证事件与权限变更统一落库，`system.audit` 权限可查 |
| 后端校验 | `RbacMiddleware` | 读接口用页面读取码（`*.view`），写接口用按钮码；**未登记路径默认拒绝**，白名单 `/api/auth/*`、`/api/health` |
| 前端路由 | `frontend/src/router.ts` | 由 `menuTree` 的页面节点生成 Hash 路由表；未授权路径不在表中，直接回退；菜单树变化后 `refreshMe()` 重建 |
| 前端按钮 | `PermissionButton.vue` | 同一权限码驱动禁用与 tooltip，前后端校验同源 |
| 角色编辑 | `RoleAdmin.vue` | `el-tree` 父子联动/半选/批量勾选，角色复制、权限预览、继承角色、数据范围、启用/禁用（admin 禁改） |
| 会话安全 | `ProfileView.vue` + `token.ts/api.ts` | 登录会话列表、单撤销/登出全部；访问令牌 401 自动刷新一次并重放 |

schema 版本 6（v4→v5：菜单 `Visible/Enabled/IsSystem`、角色 `Enabled`、用户级授权表 `ah_user_menus`；
v5→v6：角色继承、认证会话、认证审计、密码历史、用户失败锁定、角色数据范围；旧 `ah_role_permissions` 继续写入以兼容脚本）。
参考实现：若依 `sys_menu`/`sys_role_menu` 的三级菜单与 `data_scope`、Casbin 的角色继承、vue-element-admin 的权限路由与
`v-permission`、ASP.NET Core Identity 的密码哈希/安全戳/锁定/密码历史、ASP.NET Core Policy 的“接口声明能力 + 默认拒绝”。

## 9. 与 agent-framework 的对应关系

| Agent Framework | 本项目 | 状态 |
| --- | --- | --- |
| `AIAgent` / `DelegatingAIAgent` | 同名同构 | 已实现 |
| `ChatClientAgent` + 函数调用中间件 | `ChatClientAgent` 内置工具循环 | 已实现 |
| 模型管道（重试/日志/遥测） | 同名中间件 | 已实现 |
| `AIContextProvider` | 同名同构 | 已实现 |
| Todo / AgentMode / FileMemory / Skills 提供器 | 同名实现 | 已实现 |
| `HarnessAgent` + Options | `HarnessAgentFactory` + `HarnessOptions` | 已实现 |
| 审批模式 + 自动规则 | `IToolApprovalPolicy` + `ApprovalRuleSet` + 持久化 | 已实现 |
| 压缩策略（滑窗/摘要/工具结果/窗口/管道） | `ICompactionStrategy` 五种实现 | 已实现 |
| 会话版本与异步序列化 | `schemaVersion` + `SerializeSessionAsync` / `DeserializeSessionAsync` | 已实现 |
| 运行上下文 | `AIAgent.CurrentRunContext` + `AgentRunContext` | 已实现 |
| 遥测 | ActivitySource + JSONL + OTLP/HTTP 导出 | 已实现 |
| 运行中消息注入 | `AgentRunOptions.MessageProvider` + Web 插话 | 已实现 |
| 逐步历史持久化 | `AgentRunOptions.CheckpointAsync` | 已实现 |
| MCP 工具/资源/提示词 | stdio + Streamable HTTP 适配 + 可扩展传输注册表 | 已实现 |
| 技能渐进披露 | 文件 + 内联 + 可扩展技能来源 | 已实现 |
| 模型 Provider 抽象 | `IModelProviderFactory` 注册表 + 每档案 provider/model/endpoint/密钥引用 | 已实现 |
| 工具插件 | `IToolPlugin` + 按档案过滤/审批/禁用 | 已实现 |
| `LoopAgent` | `LoopAgent` 装饰器 | 已实现 |
| 评测（`LocalEvaluator`） | `EvaluationRunner` + `evals/*.json` | 已实现 |
| 配置/会话持久化 | SqlSugar CodeFirst + 仓储 + 管理 API + 前端配置中心 | 已实现（超出 agent-framework 的范围） |
| `BackgroundAgentsProvider` | 未实现（可用多智能体档案 + 宿主并行调用替代） | 缺口（有意） |
| Prompt cache 保留 | 不适用：请求体不发送 `AuthorName`/缓存键 | 未覆盖（有意） |
| MCP 技能源 / 类技能 | 未实现；可用 `ISkillSource` / 内联技能替代 | 部分 |
| 工作流 / 声明式 Agent / A2A / AG-UI | 未实现 | 范围外 |

## 10. 已知限制

1. 内置模型接入覆盖 OpenAI Chat Completions 兼容协议（含 Azure / DeepSeek / Ollama / Mock）；Anthropic、Foundry 等可通过 `IModelProviderFactory` 插件扩展。
2. 未接入真实模型时使用 `MockChatClient`，其行为是规则驱动的演示，不代表真实推理质量。
3. `BackgroundAgentsProvider`、Workflows、声明式 Agent、MCP 技能源与类技能未实现；Prompt Cache 因请求体无缓存字段而不适用；扩展方案见 [agent-framework-analysis.md](./agent-framework-analysis.md) 第 9.4 节。
4. 默认 SQLite 适合单机；多实例部署需要切换到 MySQL/PostgreSQL 并自行处理共享会话并发（本项目未做分布式锁）。
5. 菜单由数据库 `ah_menus` 权威维护，管理界面支持新增目录/页面/按钮；变更在下次请求或 `refreshMe()` 后生效，无实时推送。
6. 技能脚本与命令执行属于高危能力，默认关闭/需审批；生产环境应配合容器与最小权限运行。
7. MySQL/PostgreSQL 的连接串切换与 SqlSugar 类型映射已实现，但当前环境没有对应数据库服务器，未做真实连通性验证。
8. JSONL 审计日志为单进程单写者（`FileShare.Read`）。同机多实例需为每个实例配置独立 `telemetry.journalPath`；OTLP 导出为 HTTP/JSON，不含 gRPC 与持久化重试队列。

## 11. 故障排查

| 现象 | 排查 |
| --- | --- |
| 启动报“配置校验失败” | 按提示修正 `src/AgentHarness.Web/appsettings.json`；`--print-config` 查看生效值 |
| 页面 404 / 空白 | 在 `frontend` 执行 `npm run build`，确认 `src/AgentHarness.Web/wwwroot/index.html` 存在 |
| 模型返回 401/404 | 检查 `HARNESS_API_KEY`、`HARNESS_BASE_URL`、`HARNESS_MODEL`、Azure 的 `HARNESS_API_VERSION` |
| 一直提示“离线 Mock” | 未检测到密钥；设置环境变量后重启 |
| 工具数量与预期不符 | 检查档案 `tools.include/exclude/excludeCategories` 与模块开关；`/api/config` 查看能力 |
| 模型厂商不可用 | 确认 `model.provider` 已注册（`GET /api/admin/plugins`）；检查 `apiKeyEnv` 指向的环境变量 |
| 插件未生效 | 检查 `plugins.enabled`、程序集路径与类型名；查看启动日志 `plugin` 类别与 `/api/admin/plugins` 的错误字段 |
| MCP 连接失败 | 确认程序集/命令可执行、`args` 路径正确、`required` 是否为 true；查看日志 |
| Web 401 | 设置了 `HARNESS_WEB_TOKEN`，需带 Bearer Token（`/api/health` 除外） |
| 审批弹窗不出现 | 审批模式为 `all`，或工具命中 allow 规则，或工具本身不需要审批 |
| OTLP 无数据 | 确认 `telemetry.otlpEndpoint` 指向收集器基地址（如 `http://localhost:4318`）、`telemetry.enabled=true`；查看日志 `telemetry` 类别；`/api/config` 的 `otlpEnabled` 应为 true |

## 12. 后台智能体与统一技能来源（增量）

### 12.1 调用链

```text
父 Agent 运行
  └─ BackgroundAgentsProvider.InvokingAsync
       └─ background_spawn(prompt, agent?, title?)
            └─ BackgroundAgentManager.SpawnAsync
                 ├─ 配额/深度/档案校验
                 ├─ SemaphoreSlim 并发闸门 + CancelAfter 超时
                 └─ 子 Agent（独立 AgentSession）RunAsync
       ├─ background_status / background_list  → 任务快照
       ├─ background_result(wait_seconds)      → 结果回读
       └─ background_cancel                    → 取消传播
Web：GET/DELETE /api/background-tasks* → BackgroundAgentManager（按会话数据范围过滤）
```

- 任务状态：`queued → running → completed | failed | cancelled | timedOut`，JSON 使用小写字符串。
- 生命周期：管理器由宿主（Web/CLI）创建并释放；配置热重载会先取消旧任务、再替换运行时。
- 深度限制用 `AsyncLocal<int>` 沿异步调用链传播，子任务无法无限派生。

### 12.2 技能来源统一模型

```text
skills.sources[] → SkillSourceRegistry（directory / inline / mcp / class）→ AgentSkillsSource
AgentSkillsSource → AgentSkillsProvider（list/load/read/run 四层）
AgentSkill.ContentProvider
  ├─ null            → 本地文件系统（目录技能）
  ├─ McpSkillContentProvider → skills_resource / skills_script（MCP）
  └─ ClassSkillContentProvider → IAgentClassSkill 实例方法
```

- MCP 连接由 `McpClientProvider` 复用：工具服务器登记共用连接，技能专用服务器标记 owned 并在运行时释放时关闭。
- 技能浏览 `SkillBrowser` 对虚拟技能（MCP/类/内联）使用正文 + 资源/脚本清单构造文件树，读取时委托 `ContentProvider`。
- 权限一致性：三种来源的 `run_skill_script` 都经过同一个 `ToolInvoker`，审批、plan 拦截、超时与结果截断完全一致。

## 13. 种子机制（Seed）

```text
启动
 └─ database.Initialize()（schema v7：配置实体新增 IsSystem）
 └─ SeedService.RunAsync(mode)
      ├─ menus     : MenuCatalog → ah_menus（缺失插入；force 更新系统节点）
      ├─ roles     : 内置角色 + 菜单授权（缺失创建；force 重置内置角色）
      ├─ admin     : 无 admin 时创建（HARNESS_ADMIN_PASSWORD 或随机密码文件）
      ├─ models    : default + openai/azure-openai/deepseek/ollama/mock
      ├─ agents    : default/researcher/coder/planner
      ├─ tools     : file/shell/http/time/todo + 23 个内置工具
      ├─ mcp       : appsettings 中的服务器（demo）
      ├─ skills    : 目录 + 内联
      └─ approval  : appsettings approval.rules
 └─ DatabaseConfigStore.ApplyAsync（数据库覆盖 appsettings）
 └─ AuthService.InitializeAsync（missing-only，不覆盖已有角色授权）
```

- 幂等键：菜单 `code`、角色 `name`、模型/智能体/工具/MCP/技能 `name|id`、审批 `tool|category`。
- `IsSystem` 决定 `force` 的作用域；用户新增行不参与删除/更新。
- 报告写入 `ah_meta(seed.lastReport)`，`GET /api/admin/seed` 读取；`POST /api/admin/seed/run` 与 CLI `--seed/--seed-force` 共用同一实现。
- 种子在插件加载与最终校验之前执行，因此插件注册的模型 Provider 不会影响种子基线；插件注册的技能来源仍由 `skills.sources` 在运行时加载。

## 14. 日志模块（异常 / 操作 / 登录）

### 14.1 设计目标与分层

日志模块按“采集 → 脱敏 → 异步队列 → 存储 → 查询/导出”分层，Web 层只做 HTTP 适配，
Hosting 的 `LogCenter` 负责队列与保留期，`Data.ILogStore` 负责落库与分页查询。
这样替换存储（ElasticSearch / ClickHouse）或增加新的采集端（Worker/CLI）时，不需要改动中间件与 API。

| 层 | 位置 | 职责 |
| --- | --- | --- |
| 请求上下文 | `Web/Logging/LogMiddlewares.cs`、`Hosting/Logging/RequestLogContext.cs` | 生成/透传 TraceId，写响应头 `X-Trace-Id`；AsyncLocal 保存 IP/UA/用户，供三类日志共用 |
| 异常采集 | `UseHarnessExceptionLogging` | 全局 try/catch，记录异常类型、消息、完整堆栈、脱敏参数、耗时、状态码、IP/UA/用户；返回 `{error,code,traceId,path,timestamp}` |
| 操作采集 | `UseHarnessOperationLogging` + `OperationLogAttribute` | 拦截 `/api` 写操作与导出；按路径推导模块/动作/目标，也可用特性覆盖；只入队不写库 |
| 登录采集 | `AuthService.AuditAsync` → `ah_auth_audit` | 登录成功/失败/锁定/禁用/限速、刷新、登出、撤销会话、改密/重置，补 `reason / userAgent / traceId` |
| 队列与保留期 | `Hosting/Logging/LogCenter.cs` | 有界 Channel（默认 2048），后台批量落库（默认 64/批）；满队列丢弃并计数；启动与每 6 小时按保留天数清理 |
| 存储 | `Data/LogStore.cs` | `ah_error_logs` / `ah_operation_logs` 写入与统一过滤分页；登录日志复用 `ah_auth_audit`（Category=auth） |

### 14.2 请求链路

```
Kestrel
 └─ UseHarnessRequestTrace          生成 TraceId，设置 X-Trace-Id 与 AsyncLocal 上下文
 └─ UseHarnessExceptionLogging      捕获未处理异常 → ah_error_logs + 标准错误体
 └─ UseDefaultFiles / UseStaticFiles
 └─ UseHarnessOperationLogging      写操作/导出 → ah_operation_logs（异步）
 └─ UseHarnessAuth                  认证 + RBAC（失败也处于操作日志包裹内，401/403 会被记录）
 └─ MapAdminApi / LogEndpoints / AuthApi
```

- **TraceId**：优先使用 `Activity.Current.TraceId`（W3C 32 位十六进制），没有诊断监听时生成 GUID(N)；
  与操作日志、登录日志中的 `TraceId` 一致，前端详情可复制。
- **异常/操作日志顺序**：操作拦截器在异常向外抛出前写入失败记录，异常中间件随后写异常记录，
  因此一次 500 会同时留下“操作失败 + 异常堆栈”，且共享同一个 TraceId。
- **登录日志**：认证审计读取同一 AsyncLocal 上下文，自动带 IP/UA/TraceId；失败事件把失败原因写入 `Reason`。

### 14.3 脱敏与截断

- 结构化 JSON 按字段名“包含匹配”脱敏：password / secret / token / authorization / cookie / apiKey /
  credential / connectionString 等；状态字段（`mustChangePassword`、`tokenBudget` 等）不误伤。
- 纯文本与查询串用正则兜底 `password=xxx`、`token: xxx`、`Bearer xxx`。
- 参数按 `logs.maxParameterChars`（默认 2000）截断，堆栈按 `logs.maxStackChars`（默认 8000）截断；
  multipart 请求只记录类型与字节数，不落文件内容。

### 14.4 查询、导出与清理 API

| 方法 | 路径 | 权限 | 说明 |
| --- | --- | --- | --- |
| GET | `/api/admin/logs/errors` | `logs.view` | 过滤：from/to、level、userId、traceId、keyword；分页 page/pageSize |
| GET | `/api/admin/logs/operations` | `logs.view` | 额外支持 module、action、result(success/failure) |
| GET | `/api/admin/logs/login` | `logs.view` | 认证审计；支持 action、result、traceId、keyword |
| GET | `/api/admin/logs/stats` | `logs.view` | 三类日志总量/最早时间 + 队列积压/丢弃/写入指标 + 生效配置 |
| GET | `/api/admin/logs/export` | `logs.export` | kind=error/operation/login，CSV（UTF-8 BOM），最多 `exportMaxRows` 行 |
| POST | `/api/admin/logs/cleanup` | `logs.clean` | `{kind,days|before,confirm:true,confirmText:"CLEAN"}`，截止时间须早于当前 1 天 |
| POST | `/api/admin/logs/probe` | `logs.clean` | 受控异常自检，验证采集→脱敏→落库→TraceId 返回整条链路 |

### 14.5 扩展方式

- **新增采集点**：在端点加 `.WithMetadata(new OperationLogAttribute("module","action"))`，
  或在业务服务里调用 `LogCenter.TryWriteOperation`；无需修改中间件。
- **新增日志类别**：实现 `ILogStore` 的新仓储方法并扩展 `LogKind`，查询 API 增加对应分支。
- **替换存储**：实现 `ILogStore` 并在 `Program.cs` 注入；`LogCenter` 与前端无感。
- **调整级别/容量/保留期**：修改 `logs` 配置或 `HARNESS_LOG_*` 环境变量，重启生效（配置校验会拦截非法值）。

### 14.6 已知限制

- 流式对话 `/api/chat` 与 `/api/auth/*` 默认不做操作日志（体积与隐私考虑），认证事件由登录日志覆盖；
  如需审计对话请求，可在 `logs.ignoredPaths` 中移除并配合参数截断。
- SQLite 未额外建索引；超大日志表建议切换 MySQL/PostgreSQL 并按 `At/TraceId/Module` 建索引。
- 队列满时采用丢弃策略（`dropped` 指标可观测），不保证 100% 持久化；审计级合规场景应降低采样或直连存储。
- 登录日志与操作日志分表存储，跨表关联需按 `TraceId` 查询；`/api/admin/audit` 保留为兼容入口。

## 15. 数据层：实体映射、索引与升级策略

### 15.1 映射规范

所有 SqlSugar 实体集中在 `src/AgentHarness.Data` 的三个文件：
`Entities.cs`（配置/会话）、`SecurityEntities.cs`（认证与 RBAC）、`LogEntities.cs`（日志）。

- **表**：`[SugarTable("表名", "表注释")]`，表注释与数据字典一致。
- **字段**：每个属性必须显式声明 `ColumnName`、`Length` 或 `ColumnDataType`、`IsNullable`、
  `DefaultValue`（可空字段除外）、`ColumnDescription`；主键声明 `IsPrimaryKey`，自增列声明 `IsIdentity`。
- **类型**：字符串统一 `varchar(n)`/`TEXT`，整数 `integer`，长整数 `bigint`，布尔 `bit`，
  浮点 `real`，时间 `datetime`；实际 provider 映射由 SqlSugar 完成。
- **默认值**：新库由 CodeFirst 写入 `DEFAULT`；时间字段由仓储写入 `UtcNow`，不依赖数据库时钟。
- **命名**：索引前缀 `ux_`（唯一）/`ix_`（普通），格式 `前缀_表名_字段语义`，保证跨库唯一且可读。

### 15.2 索引策略

| 类别 | 示例 | 用途 |
| --- | --- | --- |
| 唯一键 | `ux_ah_users_username`、`ux_ah_user_roles_user_role`、`ux_ah_auth_sessions_refresh_hash` | 防重复、保证令牌/授权关系唯一 |
| 时间 | `ix_ah_auth_audit_at`、`ix_ah_error_logs_at`、`ix_ah_operation_logs_at` | 列表倒序、时间范围过滤、保留期清理 |
| 关联 | `ix_ah_error_logs_trace`、`ix_ah_operation_logs_trace`、`ix_ah_auth_audit_trace` | 三类日志按 TraceId 串联排查 |
| 业务过滤 | `ix_ah_operation_logs_module_action_at`、`ix_ah_auth_audit_category_at` | 模块/动作/类别 + 时间组合查询 |
| 权限 | `ix_ah_user_roles_role`、`ix_ah_role_menus_menu`、`ix_ah_role_permissions_perm` | RBAC 反查 |
| 会话 | `ix_ah_sessions_owner_updated`、`ix_ah_auth_sessions_expires` | 用户会话列表、过期清理 |

完整清单与字段说明见 [data-dictionary.md](data-dictionary.md)（由
`scripts/tools/gen-data-dictionary.py` 从实体注解生成）。

### 15.3 升级兼容

- `HarnessDatabase.Initialize` 使用 `CodeFirst.InitTables`：**只新增表/列/索引，不删除、不重建**，
  历史数据保留；`schema.version` 升到 **v9**。
- 唯一索引上线前自动清理关联表中的完全重复行（保留最小 Id），避免脏数据导致启动失败；
  用户/角色主表不做自动删除，若历史库存在重复用户名/角色名，需先人工去重（系统写入路径本身已保证唯一）。
- 历史上由 `ALTER TABLE ADD COLUMN` 增加的列在旧库中物理上仍可空、无 DDL 默认值，
  CodeFirst 不会强制修改；应用写入始终赋非空值，新库则与实体完全一致。
- 索引创建是幂等的（`IF NOT EXISTS` 语义），重复启动不会重复建索引，也不会删除自定义索引。

### 15.4 Provider 差异与 SQL Server 兼容

- 实体注解使用可移植类型：`varchar(n)` / `TEXT` / `integer` / `bigint` / `bit` / `real` / `datetime`；
  SqlSugar 按 provider 映射（SQL Server 字符串为 `nvarchar(n)`，布尔为 `bit`，自增为 `IDENTITY`）。
- SQL Server 的 `TEXT/ntext` 是旧类型：不支持默认值、不能进索引、非 Unicode，
  且 `varchar(8000)` 堆栈列会触发 8060 字节行限制。
- 处理方式：
  1. `PayloadJson` 移除 TEXT 默认值，由仓储写入 `"{}"`；
  2. `StackTrace` 改为 `TEXT` 大文本；
  3. `ApplySqlServerTextCompatibility()` 在 CodeFirst 后把 15 个大文本列
     `ALTER COLUMN ... nvarchar(max)`，已是目标类型时跳过；
  4. 唯一索引宽度控制在 128 字符以内，大文本列不建索引；
  5. 保留字（`Key/Value/Action/Level/Module/Path/Method/Target`）由 SqlSugar 自动加 `[]`，
     应用查询全部使用表达式，未拼接裸 SQL；
  6. 字符串列启用 `SqlServerCodeFirstNvarchar`，生成 `nvarchar(n)`；
  7. **默认值去重引号**：SqlSugar SQL Server 模板统一包一层引号，实体注解的字符串默认值
     已带引号；`NormalizeSqlServerColumnDefault()` 在 CodeFirst 前剥掉一层，避免
     `DEFAULT ''default''` 触发 SQL Server 错误 142（“约束 'TABLE' 的定义中有语法错误”）；
  8. `ReadSchemaVersion()` 先判断 `ah_meta` 是否存在，全新库不再查询不存在的表。
- 兼容边界：CodeFirst 只增表/列/索引，不重建表；SQL Server 首次升级需要 `ALTER TABLE` 权限。
- 静态 DDL 快照：[sqlserver-schema.sql](sqlserver-schema.sql)（21 张表的历史快照；v15 新增的 3 张字典/参数表以 [data-dictionary.md](data-dictionary.md) 为准；v16 仅补授内置角色的字典/参数菜单，无表结构变更）。
- 真实实例验证：SQL Server 2022 Developer Edition（Debian 13、单 CPU）已完成建表、种子、登录、
  配置/会话/日志读写与重启恢复；启动步骤与连接串见 [sqlserver-runbook.md](sqlserver-runbook.md)。
- 验证：静态审计 + SQLite 全量回归 + SQL Server 在线回归；
  审计用例覆盖 TEXT 默认值、TEXT 索引、唯一索引宽度、默认值引号、`ah_*` 表名/约束名与保留字。

## 16. 种子数据（代码种子统一调度）

### 16.1 设计目标

- **单一来源**：菜单/权限、内置角色、初始管理员、模型、智能体、工具、MCP、技能、审批规则全部由
  `ISqlSugarEntitySeedData<TEntity>` 代码种子类声明，JSON 分层文件与 `SeedCatalog` 已移除。
- **分层**：core（安全基线）→ platform（运行能力）→ content（内容与审批）→ demo（演示）。
- **可选择**：`seed.profile=minimal|standard|demo` 决定加载范围；同类实体允许按层拆成多个种子类。
- **可诊断**：加载前统一校验字段、跨实体引用、order 冲突与跨类自然键，错误带类名与条目索引。
- **可扩展**：插件程序集内的种子类会被自动发现，与内置种子共用同一套校验与执行语义。

### 16.2 组件

```text
程序集（宿主 + 已加载 + plugins）
        │
        ▼
SeedClassCatalog.Load(config, repoRoot, profile)   ← 发现 + 校验 + 按 order 排序
        │
        ▼
SeedService.RunAsync(mode)
  ├── MenuCatalog.Initialize()                     ← 菜单/角色运行时目录（同一份种子数据）
  ├── SeedEntitiesAsync(descriptor, mode)          ← 按自然键插入/接管/重置（必要时调用种子类钩子）
  └── SeedReport（categories + layers，source=code:类名）
```

- `SeedClassCatalog`：扫描可见类型，校验 `[SeedData]`、order 冲突、profile/layer 合法、自然键为空/类内重复，
  以及菜单父子引用、角色菜单码、admin 角色覆盖全部菜单、智能体模型/MCP 引用、目录技能存在、规则唯一。
- `MenuCatalog`：不再读取 JSON，直接从 `CoreMenuSeed` / `CoreRoleSeed` 装配；`All/Expand/BuildTree` API 不变。
- `SeedService`：唯一调度器；按 order 执行，负责自然键幂等、系统标记、来源归属、force 重置与删除。
- `AuthService.InitializeAsync`：只装配菜单目录并迁移旧版权限码，不再重复播种菜单/角色/管理员。
- `DatabaseConfigStore`：只做“数据库 → 配置覆盖”，不再从 appsettings 首次播种。

### 16.3 profile 与依赖

| profile | 加载范围 |
| --- | --- |
| `minimal` | core：菜单、内置角色、初始管理员 |
| `standard` | minimal + platform + content：模型、智能体、工具、MCP、技能、审批规则 |
| `demo` | 全部：追加演示模型/智能体/技能/规则、代码种子示例与插件种子 |

- 依赖由 `order` 表达：菜单 10 → 角色 20 → 管理员 30 → 模型/智能体/工具/MCP 210-240 →
  技能/规则 250-260 → demo 410+；同 order 冲突即阻断。
- 报告分层由 `[SeedData(Layer=...)]` 指定，缺省按 profile 推导（minimal→core、standard→platform、demo→demo）。

### 16.4 幂等、force 与归属

- `IsSystem` 区分系统内置/用户新增；`SeedSource=code:完整类名` 记录归属。
- `missing-only`：只插入缺失项；已有行只补系统标记与来源（接管旧 JSON 基线），不覆盖内容；
  admin 角色额外补齐新增菜单码，其他内置角色授权不被覆盖。
- `force`：把同一来源的系统行重置为基线；`[IgnoreUpdateSeed]` 跳过；
  删除本类基线之外、由本类或旧 JSON（来源 `null`/`json`）创建的系统行；`PruneOnForce=false` 可关闭删除。
- 用户新增行、其他代码种子类拥有的行、用户/角色授权、会话与审计数据永不删除。
- 旧库升级：`seedSource=json` 的历史行按自然键被对应类接管，首次 `force` 后来源变为 `code:类名`。
- 初始管理员只在不存在时创建；`force` 不重置密码，只保证启用且具备 admin 角色。

### 16.5 初始管理员密码

- 创建条件：`ah_users` 为空、种子启用、profile 含 core，由 `CoreAdminSeed` 创建 `admin`。
- 密码优先级：环境变量（`seed.adminPasswordEnv`，默认 `HARNESS_ADMIN_PASSWORD`）→ `seed.adminPassword`（appsettings）
  → 随机 16 位写入 `seed.initialPasswordFile`（默认 `.harness/initial-admin-password.txt`，0600）。
- 显式密码（环境变量/配置项）不生成随机密码文件；随机密码必须先落盘再插入管理员行。
- 弱密码（如 `123456`）不阻断初始化，但强制 `mustChangePassword=true` 并以 WRN 记录策略明细；
  首次登录业务 API 返回 403，改密接口才施加完整策略。
- 密码文件写入失败会以 ERR 记录路径与原因并抛出，导致启动失败（不创建“密码无从得知”的管理员）。
- 管理员已存在时只记录解释性 WRN 并跳过，不覆盖密码、不生成文件；`force` 仅修复启用状态与 admin 角色。
- 重置三种途径：环境变量重建、CLI `--reset-admin-password`、管理端 `POST /api/admin/users/{id}/reset-password`。

### 16.6 扩展方式

| 场景 | 做法 |
| --- | --- |
| 调整基线内容 | 修改 `Hosting/Seed/Seeds/` 对应类的 `HasData()`；执行 `--seed` 校验、`--seed-force` 重置 |
| 新增分层数据 | 新建种子类，设置新的 `order`、`Profile`、`Layer`，自然键不得与既有类重复 |
| 新增实体类别 | 在 `SeedClassCatalog.Keys` 注册自然键与报告分类；需要关联表时实现 `ISeedEntityHooks<TEntity>` |
| 角色授权 | 角色种子类实现 `ISeedRoleMenus`，执行器写入 `ah_role_menus`（菜单码自动补祖先与读取码） |
| 插件自带默认数据 | 在插件程序集声明 `[SeedData]` 类并加入 `plugins`，宿主启动时自动发现 |

详细字段、示例与 API 见 `docs/configuration.md` 第 21 节。

## 17. 健康检查、优雅停机与高可用边界（2026-12-16）

### 17.1 端点与语义

| 端点 | 用途 | 成功 | 失败 | 是否鉴权 |
| --- | --- | --- | --- | --- |
| `GET /api/health` | 详细诊断，兼容旧脚本与人工排查 | 200 `status=ok` | — | 否 |
| `GET /api/health/live` | 存活探针，只判断进程是否在运行 | 200 `status=alive`（停机中为 `stopping`，仍 200） | 进程不存在 | 否 |
| `GET /api/health/ready` | 就绪探针，判断是否可接业务流量 | 200 `status=ready` | 停机中 `stopping` 503；数据库探活失败 `unready` 503 | 否 |

- `/api/health` 保留原有字段（`status/time/provider/model/mock/approvalMode/profiles/database`），新增 `instance/startedAt/startupMs/uptimeSeconds`。
- `/api/health/ready` 的 `checks.database` 取值：`ok` / `failed` / `skipped`（未启用数据库）。
- 三个端点均在 `RbacMiddleware` 白名单内（按 `/api/health` 前缀匹配），便于负载均衡与编排系统直接探活。
- 实例标识优先取 `HARNESS_INSTANCE_ID`，否则为 `{MachineName}-{ProcessId}`；多实例部署时应显式注入，便于区分日志与探针响应。

### 17.2 就绪判定流程

```text
/api/health/ready
      │
      ├── 停机标记已置位 ──────────────► 503 stopping（提前摘流）
      ├── database == null ───────────► 200 ready（checks.database=skipped）
      └── HarnessDatabase.PingAsync ──► SELECT 1（2 秒取消）
                ├── 成功 ─────────────► 200 ready
                └── 失败/超时 ────────► 503 unready
```

`PingAsync` 使用 linked `CancellationTokenSource` + `CancelAfter(2s)`，超时随查询一起取消，避免探针悬挂。

### 17.3 启动与停机生命周期

| 阶段 | 行为 |
| --- | --- |
| 启动 | 记录 `startedAt`；`ApplicationStarted` 计算 `startupMs` 并打印到 banner；健康端点立即可用 |
| 启动失败 | 两个启动异常分支均 `database?.Dispose()`，避免连接/文件句柄泄漏 |
| 收到 SIGTERM | `ApplicationStopping` 置停机标记并记日志 → ready 立即返回 503，负载均衡停止转发 |
| 停机等待 | `HostOptions.ShutdownTimeout = 30s`；日志队列 drain，后台任务与数据库连接释放 |
| 停机完成 | 进程退出，端口关闭 |

### 17.4 高可用能力矩阵

| 能力 | 现状 | 说明 |
| --- | --- | --- |
| 存活探针 | 具备 | `/api/health/live` |
| 就绪探针 | 具备 | `/api/health/ready`，含数据库 2 秒探活 |
| 优雅停机 | 具备 | 30 秒宿主超时 + 停机摘流 + 日志 drain |
| 请求超时 | 部分 | 模型、工具、HTTP 均有超时；`/api/chat` 无请求级总超时 |
| 重试 | 部分 | 模型按 `maxRetries` 重试；数据库无自动重连重试 |
| 无状态化 | 部分 | 配置、会话、日志在数据库；审批、运行锁、后台任务在进程内 |
| 多实例 | 受限 | 共享数据库可读；审批/取消/登录限速不跨实例 |
| 日志 | 单实例具备 | 有界队列 + 停机 drain + 保留期清理；集中式采集未接入 |

### 17.5 多实例部署限制

1. **审批与取消**：`ApprovalBroker`、会话运行锁、后台智能体任务都是进程内状态。请求落到另一个实例时，审批决定与取消信号无法送达，必须使用粘性会话或引入数据库/Redis 协调层。
2. **登录限速**：按实例内存计数，多实例下阈值等价于放大 N 倍。
3. **日志查询**：`/api/admin/logs` 读当前实例的内存队列 + 数据库记录，跨实例需集中式日志存储。
4. **推荐的当前形态**：单实例 + 反向代理；需要水平扩展时先完成上述协调层改造，再进行多副本部署。
5. **探针配置建议**：`live` 用于重启判定（不做依赖检查），`ready` 用于摘流；就绪失败阈值建议连续 2-3 次，避免数据库瞬时抖动导致全部实例同时摘流。

完整评审问题清单、指标对比与测试记录见 [architecture-review.md](./architecture-review.md)。

## 18. 端点、自测与配置重载的组织方式（2026-12-16）

### 18.1 管理端点按领域拆分

`AdminApi` 与 `AuthApi` 都是 `partial` 静态类，入口各保留一个 `Map*` 方法，路由注册顺序与响应结构不变：

| 文件 | 职责 |
| --- | --- |
| `AdminEndpoints.cs` | 共享字段、`MapAdminApi` 入口（依次注册智能体/工具/MCP/技能/系统/模型） |
| `AdminEndpoints.Agents.cs` | `/api/admin/agents`、校验、DTO |
| `AdminEndpoints.Tools.cs` | `/api/admin/tools`、校验、DTO |
| `AdminEndpoints.Mcp.cs` | `/api/admin/mcp-servers`、校验、DTO |
| `AdminEndpoints.Skills.cs` | `/api/admin/skills`、zip/git 导入、DTO |
| `AdminEndpoints.System.cs` | `/api/admin/database`、`/api/admin/seed*`、`/api/admin/reload` |
| `AdminEndpoints.Shared.cs` | 种子执行、配置应用结果映射、通用范围校验 |
| `ModelAdminApi.cs` | `/api/admin/models`、`/api/admin/plugins`（原已独立） |
| `AuthApi.cs` | 登录、刷新、me、登出、会话、改密与共享 helper |
| `AuthApi.Users.cs` | `/api/admin/users*`、直接授权 |
| `AuthApi.Roles.cs` | `/api/admin/roles` 列表 |
| `AuthApi.Menus.cs` | `/api/admin/menus*`、`/api/admin/permissions` |
| `AuthApi.Roles.Mutations.cs` | 角色增删改/复制/预览/启停 |
| `AuthApi.Audit.cs` | `/api/admin/audit` |

约束：

1. 新增端点时按领域加到对应文件；跨领域共享的只有校验、DTO 与结果映射，放在 `AdminEndpoints.Shared.cs`。
2. 不得在领域文件内直接组合“加载配置 + 校验 + 应用”，统一调用 `state.ConfigReload`。
3. 路由路径、HTTP 方法、请求体与响应结构属于对外契约，调整前先补审计脚本。

### 18.2 配置解析与热重载组件

```text
AdminEndpoints.* / AuthApi.*
        │
        ▼
ConfigReloadService（Web）
  ├── LoadFresh()             ConfigLoader.Load + DatabaseConfigStore.ApplyAsync
  ├── LoadEffectiveAsync()    加载 + 校验，失败抛 InvalidOperationException
  ├── ApplyAsync()            调用 WebHostState.ApplyConfigAndReloadAsync，失败返回 applied=false
  └── ApplyEffectiveAsync()   加载 + 校验 + 应用
        │
        ▼
WebHostState（运行时资产）
  └── ApplyConfigAndReloadAsync
        ├── 运行中会话检查（有则拒绝）
        ├── WebRuntimeComposer.BuildEntriesAsync
        ├── 原子替换 entries/default/background/config
        └── 释放旧运行时与后台任务
```

- `WebRuntimeComposer` 负责按配置构建智能体运行时、后台任务管理器与 OTLP 导出器，`WebHostState` 只保留状态与生命周期。
- 配置校验失败时数据库已写入但运行期不应用，返回 `saved=true, applied=false`；该语义在拆分前后一致。

### 18.3 自测按领域拆分

`SelfTestRunner` 保持 `internal static partial class` 与 `--self-test` 入口不变，用例注册顺序不变；各领域文件只放测试方法：

| 文件 | 覆盖领域 |
| --- | --- |
| `SelfTestRunner.Agent.cs` | 工具循环、审批、模式、工具守卫、后台智能体 |
| `SelfTestRunner.Session.cs` | 会话持久化、待办、流式、插话、检查点、会话存储 |
| `SelfTestRunner.Compaction.cs` | 滑窗/摘要/工具结果/管线压缩 |
| `SelfTestRunner.Skills.cs` | 技能发现、内联、导入、浏览、类技能、MCP 技能源 |
| `SelfTestRunner.Mcp.cs` | MCP 连接、选择、HTTP 传输、传输注册表 |
| `SelfTestRunner.Config.cs` | 配置解析、覆盖、校验、模型库、新功能配置 |
| `SelfTestRunner.Plugins.cs` | 插件四类扩展点 |
| `SelfTestRunner.Database.cs` | 数据库 CRUD、会话 store、SQL Server 静态审计 |
| `SelfTestRunner.Security.cs` | 认证、强制改密、令牌失效、RBAC |
| `SelfTestRunner.Observability.cs` | 遥测、日志脱敏、日志中心 |
| `SelfTestRunner.Seed.cs` | 代码种子：profile、幂等、force、校验、初始密码 |
| `SelfTestRunner.Helpers.cs` | 跨领域测试辅助（工具调用、JSON 读取、端口/路径） |
| `SelfTestRunner.TestDoubles.cs` | 模拟客户端、后台智能体、类技能/插件、流式替身 |

新增用例时在对应领域文件内添加 `TestXxxAsync`，并在 `SelfTestRunner.RunAsync` 注册；断言使用共享 `Assert`，不要复制 `RunTestAsync` 逻辑。

## 19. 安全基线与信任边界（2026-12-16）

### 19.1 请求链路安全控制

| 层 | 控制 |
| --- | --- |
| 传输 | 生产由反向代理终止 TLS；HSTS 在应用看到 HTTPS 时下发 |
| 响应头 | `X-Content-Type-Options`、`X-Frame-Options: DENY`、`Referrer-Policy`、`Permissions-Policy`、CSP、`X-Permitted-Cross-Domain-Policies`；关闭 Kestrel `Server` 头 |
| 认证 | JWT + 服务端会话校验；刷新令牌轮换；停用/改密/登出使旧令牌失效 |
| 授权 | 权限码 + 菜单；管理端点逐项校验；会话与后台任务按 owner 隔离 |
| CORS | 默认不启用；来源必须是 http/https 绝对来源，禁止 `*` 与路径/查询串 |
| 缓存 | `/api/auth/*` 统一 `Cache-Control: no-store` |
| 审计 | 操作/错误/登录日志统一脱敏；CSV 导出防公式注入 |

### 19.2 出站访问（SSRF）

```text
http_get
  ├── 仅 http/https、禁止 userinfo
  ├── allowedHosts 非空 → 仅允许匹配主机（可含内网）
  ├── allowedHosts 为空 → 拒绝 localhost/.local/.internal
  │     └── DNS 解析后拒绝回环/私网/链路本地/CGNAT/保留/组播
  ├── 关闭自动重定向，逐跳校验，最多 5 次
  └── 响应体按字节上限读取（默认 2 MB）
```

- 这是**收紧**的默认行为：需要访问内网时必须显式配置 `tools.http.allowedHosts`。
- MCP HTTP 与技能 git 导入由管理员配置，属于受控信任边界，未做私网封锁；生产建议配合出口代理与允许列表。

### 19.3 文件、压缩包与技能

| 场景 | 控制 |
| --- | --- |
| 技能文件读取 | 路径规范化 + 逐段符号链接解析，最终真实路径必须在技能根目录内 |
| zip 导入 | 非法路径拒绝、实际解压字节上限、条目数上限、忽略符号链接条目 |
| git/目录导入 | 跳过符号链接文件与目录、跳过 `.git`、复制文件数/字节上限 |
| 文件工具 | 工作区根目录约束；写入/删除仍需审批 |
| 记忆文件 | 会话 ID 白名单字符，目录必须位于记忆根目录内 |

### 19.4 配置与日志

- `/api/config` 与 `ConfigLoader.ToJson` 对 `database.connectionString` 统一脱敏，输出 `Password=***`。
- 健康端点只返回脱敏后的连接摘要。
- 日志默认敏感键：password/passwd/pwd/secret/token/authorization/cookie/apiKey 等；请求体按 JSON/文本规则掩码。
- 初始管理员密码与 JWT 密钥文件权限为 600。

### 19.5 信任边界

| 边界 | 信任假设 | 风险与措施 |
| --- | --- | --- |
| 浏览器 → API | 令牌持有者已通过登录 | RBAC、会话 owner、CSP、CORS |
| 管理员配置 | 管理员可信 | MCP 命令/URL、插件目录、git 地址可执行代码或访问内网；生产需限制配置权限与出口 |
| 模型输出 | 不可信 | 工具调用需审批；HTTP/文件/命令工具有独立边界 |
| 插件/技能脚本 | 部署方信任 | 仅从可信目录加载；无签名校验（低危，后续哈希白名单） |

完整问题清单、修复与剩余风险见 [security-audit.md](./security-audit.md)。

## 20. 智能体配置继承与工具/技能运行时（2026-12-17）

### 20.1 继承链路

```text
全局默认 config.agent + 模块配置
  → 模型档案（按名称选择，不做字段合并）
  → 智能体档案（标量 null 继承、列表按语义合并）
  → ResolvedProfile
  → HarnessRuntimeBuilder（过滤/能力门/来源装配）
  → ChatClientAgent + ToolInvoker
```

关键语义：

- 工具白名单：档案为空继承全局，非空覆盖；黑名单与类别黑名单始终合并。
- 技能白名单：档案为空继承，非空覆盖；黑名单/追加目录合并，MCP 技能源非空覆盖。
- MCP 服务器：空继承、非空覆盖、`none` 禁用；MCP 技能源还必须属于该档案实际选中的服务器。
- 指令：档案内联 > 档案文件 > 全局内联 > 全局文件。
- 审批、LoopAgent、消息注入、检查点、后台限制为全局；档案只控制自身能力开关与初始模式。

完整矩阵见 [agent-config-inheritance.md](./agent-config-inheritance.md)。

### 20.2 生效配置预览

`GET /api/admin/agents/{id}/effective` 返回解析后的模型、限制、工具、技能、MCP、压缩、审批与后台参数，并标注 `profile` / `global` / `global+profile` 来源。配置中心「生效配置」对话框直接消费该接口；保存档案后运行时重建，下一次请求即生效。

### 20.3 工具运行时增强

| 能力 | 设计 |
| --- | --- |
| 并行 | `agent.maxParallelToolCalls`（默认 1）；仅 `IsParallelSafe` 且无需审批的只读工具并行，结果按调用顺序回填 |
| 重试 | `agent.toolMaxRetries`（默认 0）；只读工具对超时/IO/HTTP 瞬时错误重试，写操作不重试 |
| 超时/取消 | 链接请求令牌与工具超时；超时按错误回填 |
| 错误回填 | 未知工具、异常、超时统一 `FunctionResultContent(isError=true)` |
| 截断 | `maxToolResultChars` 单条结果上限 |
| 审批/plan | plan 模式拒绝副作用工具；审批拒绝不中断循环 |
| 可观测 | `tool.call` Activity 记录尝试次数、结果长度、错误类型；事件流记录开始/完成/审批 |

### 20.4 技能运行时

技能采用渐进披露：清单 → `load_skill` → `read_skill_resource` → `run_skill_script`。目录、MCP、类、内联来源统一注册；技能源、脚本开关、include/exclude 均按档案隔离。MCP 技能源额外校验档案选中的 MCP 服务器，避免跨档案泄露。

## 21. 思考过程与多模态（Reasoning / Multimodal，增量）

### 21.1 协议差异与解析位置

| 来源 | 非流式字段 | 流式字段 | 处理 |
| --- | --- | --- | --- |
| OpenAI / vLLM | `message.reasoning_content` | `delta.reasoning_content` | `ReasoningContent`，插入正文之前 |
| OpenRouter 等 | `message.reasoning` | `delta.reasoning` | 同上（`reasoning_content` 优先） |
| DeepSeek | `message.reasoning_content` | `delta.reasoning_content` | 同上 |
| Anthropic Messages（经网关） | `content[]` 中 `{type:"thinking",thinking}` | `content_block_delta` + `thinking_delta` | 同一套内容块解析 |
| 多模态输出 | `content[]` 中 `image_url` / `image` | 同结构 | `ImageContent` |

解析统一收敛在 `OpenAiCompatibleChatClient`：`AppendContentParts`（非流式内容块）、`TryReadAnthropicStreamChunk`（原生 Anthropic 流式事件）、`BuildUserContent`（请求侧 content array）。**原生 Anthropic `/v1/messages` 协议本身未适配**，仅支持经 OpenAI 兼容网关映射后的 thinking 块。

### 21.2 内容模型与事件

- 新增内容类型：`ReasoningContent`（思考文本）、`ImageContent`（data URL 或 http(s) 直链，含 `MediaType` / `Name` / `SizeBytes`）。
- `ChatMessage.Reasoning` / `ChatMessage.Images` 聚合；`ChatResponseUpdate.Reasoning` 支持增量聚合。
- 事件：`ReasoningDeltaEvent` → SSE `reasoning_delta`，与 `delta`（正文）分开推送。
- Agent 循环：`ChatClientAgent` 在流式循环中先发 `reasoning_delta` 再发 `delta`；停止/断流时 `PersistPartialAssistant` 同时写回已收到的思考与正文。

### 21.3 持久化与展示边界

- 会话序列化新增 `contents[].type=reasoning|image`，刷新后可恢复思考与缩略图（`schemaVersion` 仍为 1，新增字段向后兼容）。
- **思考内容不回传模型**：`ConvertMessages` 只拼接 `TextContent`，assistant 历史中的 reasoning 不会进入下一次请求，也不会进入工具调用参数。
- **思考内容不写日志明文**：审计日志（`EventJournal`）只记录 `{type:"ReasoningDeltaEvent",length}`；工具事件只含参数与结果，不包含思考。
- `agent.showReasoning=false` 时 SSE 通道直接丢弃 `reasoning_delta`（后端不推送），但会话历史仍然保留；前端按同一开关隐藏思考区。
- 不支持思考的模型不产生 `ReasoningContent`，前端不渲染空块；长思考在固定高度内滚动，避免撑高气泡。

### 21.4 多模态链路

```
前端选择/粘贴 → 本地校验（类型/单张/总量/数量）→ /api/chat { message, images[] }
→ ChatImageValidator（开关、视觉能力、数量、单张、总量、MIME 白名单、文件头嗅探）
→ ChatMessage(User, [TextContent, ImageContent...])
→ OpenAI content array: [{type:text},{type:image_url,image_url:{url}}]
→ 会话持久化（data URL 内联，历史接口回传 data URL 供缩略图渲染）
```

- 校验失败返回 400 与明确原因（关开关、模型不支持、超限、MIME 不符、base64 损坏、文件头与声明不一致）。
- 远端图片只接受 http(s)，由模型服务侧拉取，服务端不做代理下载（避免 SSRF）；`multimodal.allowRemoteUrls=false` 可完全禁用直链。
- 工具结果中的图片仅用于展示，不构造 `ImageContent`、不回传模型；这是有意的取舍：多数 provider 不接受 tool 消息带图，且会放大上下文。
- Mock 模型在收到图片时返回“已收到 N 张图片 + 类型/体积”的演示回答，并附带一段思考过程，用于离线验证全链路。

### 21.5 已知限制

- 图片以 data URL 内联进会话记录（SQLite/文件），大图会放大会话体积；生产建议压缩图片或调低 `multimodal.maxImageBytes`。
- 未做图片转码/缩略图生成，直接依赖浏览器渲染原始 data URL。
- Anthropic 原生工具调用（`tool_use` 块）未适配，需通过 OpenAI 兼容网关。

## 22. 对话页信息架构与内容展示（2026-12-17）

> 完整板块清单、开源参考与 P0/P1/P2 分级见 [chat-ui-ia.md](chat-ui-ia.md)。本节只记录落地后的架构与数据流。

### 22.1 目标与边界

- 目标：在不改变权限模型与既有接口语义的前提下，补齐对话页的 Markdown 渲染、工具时间线、单轮运行统计、会话分组/搜索、滚动跟随与移动端布局。
- 边界：不引入新的消息类型到模型上下文；运行统计与工具元数据只写入会话 `StateBag`，不参与模型请求；引用/产物、一键重试列为 P1/P2，不在本轮落地。

### 22.2 板块与数据来源

| 板块 | 数据来源 | 说明 |
| --- | --- | --- |
| 会话侧栏 | `GET /api/sessions` | 前端按 `updatedAt` 分为今天/昨天/近 7 天/更早；搜索为前端标题过滤；重命名复用 `PATCH /api/sessions/{id}` |
| 消息流 | `TimelineItemDto` | 用户/助手/系统提示/工具/运行统计五类条目 |
| 思考过程 | `ChatMessage.Reasoning` + `reasoning_delta` | `agent.showReasoning=false` 时后端不下发、前端不渲染 |
| 工具调用 | `tool_start` / `tool_end` + `web_tool_meta` | 连续工具卡片在时间线中合并为一组 |
| 运行统计 | `run_complete` + `web_runs` | 流式实时，结束后持久化，刷新后按锚点插回 |
| 附件 | `ImageContent` | 历史恢复回传 data URL/直链、名称、MIME、大小 |
| 错误与重试 | `error` / `cancelled` / `approval_*` | 本轮只做视觉区分与状态留痕；一键重试为 P1 |

### 22.3 运行统计与工具元数据持久化

```
RunStartedEvent ─┐
ModelRequestEvent ├─→ ChatRunRecorder（IAgentEventSink 装饰器）
ToolCall*Event   │      ├─ iterations / toolCalls / duration / usage
Approval*Event   ┘      └─ callId → { category, durationMs, status }

运行结束（ok / error / cancelled）
  → ChatRunStore.Persist(session, recorder, status, error)
  → StateBag["web_runs"]     追加 { anchor, iterations, toolCalls, durationMs,
                                     inputTokens, outputTokens, status, error, at }
  → StateBag["web_tool_meta"] 合并 { callId: { category, durationMs, status } }
  → 会话保存（与原有 SaveAsync 同一次写入）
```

- `anchor` = 运行结束时的 `ChatHistory.Count`；`TimelineBuilder` 在遍历到该下标的消息之后插入 `type=run` 条目。
- 历史被压缩导致锚点越界时，统计追加到时间线末尾，避免数据丢失。
- `web_runs` 最多保留 50 轮、`web_tool_meta` 最多 200 条，写入时裁剪最旧记录，避免无限增长。
- `status` 取值：`ok` / `error` / `cancelled`；工具状态：`running` / `done` / `error` / `cancelled` / `denied`。
- 审批拒绝在 `ChatRunRecorder` 中由 `ApprovalRequestedEvent + ApprovalDecidedEvent(false)` 推断，写入 `denied`；SSE 侧同时给 `tool_end` 增加 `denied=true` 与 `category`。
- 运行被停止时，仍在 `running` 的工具由 `ChatRunRecorder.Finish` 统一标记为 `cancelled`；前端在收到 `cancelled` 时也做同样处理。

### 22.4 前端渲染约定

- Markdown：`markdown-it`（`html:false`，原生 HTML 转义）+ `highlight.js` core（仅注册常用语言）；代码块带语言标签与复制按钮；表格包横向滚动容器；引用/链接带 `target=_blank rel=noopener`。
- 长文本：超过 1600 字符默认折叠，提供「展开全文」；用户与助手消息都适用。
- 工具时间线：连续工具条目合并为 `.tool-group`，组头展示数量与总耗时；卡片收起态展示名称、类别、参数摘要、状态与耗时，展开后展示格式化参数与完整结果；失败/取消/审批拒绝分色。
- 运行统计：`RunStatsCard` 折叠展示迭代/工具/耗时/token（token 受开关控制且无数据时不渲染）；错误信息在展开区展示。
- 滚动：仅当用户位于底部附近时自动跟随；否则显示「回到底部」悬浮按钮与新内容提示，用户点击后恢复跟随。
- 移动端（≤720px）：会话侧栏改为抽屉（`position:fixed` + 遮罩），顶栏压缩为两行，气泡占满剩余宽度，工具/统计卡片取消左缩进。

### 22.5 配置

```json
"web": {
  "chat": {
    "showTokenUsage": true,
    "showRunStats": true,
    "collapseToolDetails": true
  }
}
```

- 通过 `/api/meta` 的 `chatUi` 下发；前端只读，不落本地存储。
- 环境变量覆盖：`HARNESS_CFG__WEB__CHAT__SHOWTOKENUSAGE` 等。
- 三个开关只影响展示，不改变后端采集与持久化；关闭后仍可重新打开查看历史数据。
- 默认值：展示 token、展示运行统计、工具明细默认折叠。

### 22.6 兼容性与限制

- 会话 payload `schemaVersion` 不变；`web_runs` / `web_tool_meta` 是 `StateBag` 新键，旧会话缺失时按空处理，不渲染空统计面板。
- 旧版会话的工具卡片没有耗时/类别，历史恢复仍可渲染名称、参数、结果与错误状态。
- `web_runs` 与工具元数据随会话保存，不写入独立表；如需跨会话分析，应另建运行记录表（P1）。
- 运行统计锚点依赖消息顺序；若未来在运行结束后重写历史（如手动裁剪），锚点可能偏移，届时需要改为稳定的 runId 关联。

## 23. 技能 ZIP/Git 导入的生效校验（2026-12-17）

### 23.1 全链路

```
配置中心「技能」页
  → POST /api/admin/skills/import/zip（或 /import/git）
  → SkillImporter：校验 zip/路径穿越/符号链接、查找 SKILL.md、解压到
      第一个“已启用”目录扫描路径下的 imported/<name>
  → ApplyImportAsync：保存配置 + 重载 HarnessConfig + 重建运行时（技能重新扫描）
  → VerifyImport：以重建后的运行时为准，逐个核对导入技能是否真的被加载
  → 返回 200 / 409；前端刷新 /api/admin/skills 与 /api/meta
  → /api/skills/{name}、/api/skills/{name}/tree|file、对话 list_skills/load_skill
```

### 23.2 修复的“假成功”场景

| 场景 | 原行为 | 现行为 |
| --- | --- | --- |
| 没有启用的技能目录（目录行被禁用/未配置） | 回退写入 `skills/imported`，但运行时根本不扫描 → 提示成功 | `ResolveImportRoot` 直接抛错，HTTP 400：「没有启用的技能目录扫描路径…」 |
| 同名技能已由内联/其它目录提供 | 文件覆盖写入，运行时按名字去重“先到先得”，导入版本被忽略 → 提示成功 | 校验发现导入路径未被加载，HTTP 409，错误信息包含冲突来源与路径 |
| 技能被智能体 `skills.include/exclude` 过滤 | 全局已加载，但当前档案看不到 → 用户以为失败 | HTTP 200，`entity.filteredAgents` 列出不可见档案，前端用警告色提示 |
| SKILL.md 在 zip 根目录（没有外层技能目录） | 已支持 | 保持支持，并新增离线用例 |
| 运行期重载失败（如存在运行中会话） | `applied=false`，但导入弹窗仍显示上次成功 | 每次导入先清空旧结果，弹窗按 `applied` 显示错误态 |
| 列表看不到导入结果 | 只作为目录行右侧「已加载技能」标签，列可能被横向滚动遮住 | 目录行首列显示「N 个已加载」，并在导入结果里说明查看位置 |

### 23.3 响应字段（`AdminMutationResult.entity`）

```json
{
  "imported": ["web-search"],
  "skipped": [],
  "directory": "skills/imported",
  "verified": true,
  "conflicts": [],
  "filteredAgents": ["只读研究员(researcher)"],
  "scanPaths": ["/workspace/skills"]
}
```

- `verified=false` 时接口返回 409，`error` 为可直接展示的原因；`saved/applied` 仍表示文件与配置写入状态。
- `verified=true` 但 `filteredAgents` 非空时接口返回 200，`message` 附带过滤提示；前端显示警告而不是绿色成功。
- `scanPaths` 为本次重载后实际生效的技能扫描路径，便于排查相对路径/工作目录问题。

### 23.4 运维限制

- `skills/imported` 属于运行期数据，不在代码仓库管理范围。容器/发布环境必须把它放在持久化卷中，否则重新部署会丢失。
- 导入目标固定为**第一个启用的目录扫描路径**；禁用该目录时导入会明确失败，需要先启用或新增目录来源。
- 校验以运行时实际加载结果为准，不依赖“文件已写入”这一单一条件。

### 23.5 真实包复现与大小写兼容（2026-12-17）

用用户提供的 `web-search.zip`（`web-search/SKILL.md` 32KB、CRLF、`skill.json`、`scripts/search.py`）复现：

- 目录来源与导入器原先都用 `Directory.EnumerateFiles(root, "SKILL.md")`，在 Linux 上区分大小写，`skill.md`/`Skill.md` 会被跳过。
- 现已改为枚举文件后按 `Path.GetFileName == SKILL.md (OrdinalIgnoreCase)` 过滤，目录扫描与 zip/Git 导入保持一致；新增离线断言，并用混合大小写 zip 实测导入生效。
- 真实包导入、列表、meta、详情、文件树、`load_skill`、`read_skill_resource` 均正常；`run_skill_script` 能正确执行，但脚本依赖 `requests/beautifulsoup4` 未随包安装，运行返回明确的 `ModuleNotFoundError`。技能依赖需由部署环境预装（或在脚本内自带虚拟环境），harness 不自动 pip 安装。

### 23.6 导入提示可执行化（2026-12-17）

- 用户截图中的琥珀色提示并非失败：HTTP 200、`verified=true`，只是 `filteredAgents` 命中了当前使用的 `researcher` 档案。
- 前端标题改为「已导入 N 个技能，但部分智能体看不到」，正文给出「配置中心 → 智能体 → 技能 include 加入技能名，或切换到其他档案」的具体路径，并提供「配置相关智能体」按钮直达 `#/config/agents`。
- 后端成功消息同步给出处理步骤；缺失 SKILL.md 的 400 错误会列出 zip/仓库顶层条目，帮助判断是层级问题还是文件名问题；同名冲突 409 会提示删除或重命名；损坏 zip 会提示重新打包为标准 zip。

### 3.2 技能绑定的解析顺序

1. 全量技能库 = 目录/内联/类/MCP 技能按 origin 去重后的结果（配置页展示的也是这一份）。
2. 全局基线 = 全量库再应用 `skills.include/exclude` 与 `builtinVisibleToAgents`；`/api/admin/skills` 的 `catalog[].defaultVisible` 即该结果。
3. 档案可见 = 全局基线再应用档案 `include/exclude`；`include` 为空继承基线，`["none"]` 关闭，非空为集合覆盖。
4. `exclude` 始终取并集且优先；`additionalPaths` 只追加扫描目录，不参与绑定集合。
5. 技能集合与顺序无关，因此 `/api/meta`、`list_skills`、配置页三处只保证集合一致。

## 24. 绑定 → 运行时的一致性契约（2026-12-17）

详细矩阵与失效点清单见 [binding-matrix.md](binding-matrix.md)，本节只记录与代码结构相关的契约。

### 24.1 一份真相：装配即过滤

- 档案工具选择（`include` / `exclude` / `excludeCategories`）在 `HarnessAgentFactory.CreateAsync` 装配静态工具与 MCP 工具时就已生效（`options.ToolFilter`），运行期 `ChatClientAgent.PrepareAsync` 再用同一过滤器处理上下文提供器注入的工具；两处共用 `HarnessRuntime.ToolFilter`，因此 `/api/meta` 与对话工具表不会各算一套。
- 系统工具（`isSystem=true`，当前为技能四件套）在两处都显式豁免过滤，由「技能是否可见 + 技能脚本开关」决定。
- MCP 技能源（`skills.mcpSources`）只影响技能发现，不影响 MCP 工具；档案 `mcpServers: ["none"]` 时技能源也不会连接该服务器。

### 24.2 可观测性：对话工具表

- `ModelRequestEvent` 新增可选 `ToolNames`，`SseEventSink` 在 `model_request` 事件里输出 `toolNames`；这是**只增字段**，用于把「对话实际 tools 列表」与 `/api/meta` 对齐验证，也是排查「工具绑定没生效」的第一手证据。
- 每轮迭代都会发 `model_request`；工具表在同一次运行内稳定，取首轮即可。

### 24.3 入口校验

- `/api/meta` 对未知 `agent` 仍回退默认档案（保证前端首屏可用）；`/api/chat` 对显式传入的未知/禁用档案返回 400，避免「以为在用受限档案、实际以默认档案权限运行」。
- 会话不记录档案 ID，切换档案即切换运行时；审批、工具卡片、运行统计都随本次运行所属档案产生。

### 24.4 验证入口

```bash
# 第一轮：离线自测 + 静态矩阵（配置规则 → /api/meta）
dotnet run --project src/AgentHarness.Cli -c Debug -- --self-test
python3 /tmp/e2e/matrix.py static

# 第二轮/第三轮：在线 SSE 真实调用（需本地服务 + 管理令牌）
python3 /tmp/e2e/matrix.py live
python3 /tmp/e2e/matrix.py isolate   # 临时档案：四态 / mcpSources / 交叉 / plan / 热更新
python3 /tmp/e2e/matrix.py mcp       # stdio + HTTP MCP 连通与调用
```

## 25. Harness 完善：P0 正确性、项目规则、编辑工具、检查点（2026-12-17）

差距审计与取舍见 [harness-gap-matrix.md](harness-gap-matrix.md)。本节记录落到代码结构的部分。

### 25.1 P0：历史可重放（悬空工具调用）

- **不变式**：会话历史里「助手消息携带 `FunctionCalls`」必须有对应的 tool 结果，否则 OpenAI 兼容接口会拒绝整段历史，会话从此不可用。
- `SessionHistoryRepair.Repair` 在 `ChatClientAgent.PrepareAsync` 装配前扫描历史，为缺失结果补一条 `isError=true` 的工具消息（保持「调用 → 连续结果」结构）。
- `HandleToolCallsAsync` 在工具调用数超过 `maxToolCalls` 时不再静默丢弃：为整批调用回填「达到上限，未执行」错误结果后结束本轮。取消/进程退出留下的残缺历史由同一修复器兜底。

### 25.2 P0：运行中上下文预算

- 原有压缩只在整轮结束时执行；单轮内多次大工具结果可击穿模型窗口。
- 现在每次模型调用前执行 `EnsureContextBudgetAsync`：
  1. 估算「消息 + 系统指令 + 工具 schema」token；
  2. 超过 `min(compaction.tokenBudget, 模型窗口 - maxOutputTokens - reserveTokens)` 时先压缩会话历史；
  3. 用压缩后的历史重建本轮请求消息；
  4. 压缩后仍超限时只在**本次请求副本**上截断超长工具结果（不改写历史）。
- `run_complete` 增加 `contextTokens` / `contextBudget`，运行统计卡片展示占用比例。

### 25.3 P1：项目规则文件（对齐 CLAUDE.md / AGENTS.md）

- `ProjectRulesProvider`（Core/Providers）在每次运行时装配发现并注入：
  - 优先级（低→高）：工作区上层目录（最多 3 层）→ 工作区根 → 子目录（`maxDepth`）；
  - 每个目录按 `fileNames` 顺序加载 `AGENTS.md`、`CLAUDE.md`，并加载 `.harness/rules/*.md`；
  - 跳过 `.git`/`bin`/`obj`/`node_modules`/`dist`/`target`/符号链接，按文件与总量截断；
  - 注入内容带来源与作用域标注，并声明「项目约定不代表本轮用户指令」。
- 配置 `projectRules`（见配置文档）；`/api/meta` 返回 `projectRules`（仅路径/作用域/长度），缓存命中时也会重新扫描，文件增删无需重启即可反映。

### 25.4 P1：`edit_file` 精确替换 + diff

- 新工具 `edit_file(path, oldString, newString, replaceAll=false, dryRun=false)`，需审批、分类 `file`，与 `write_file` 共用工作区路径约束。
- 语义：唯一匹配才替换；多处匹配默认拒绝并提示补充上下文或 `replaceAll`；`dryRun` 只返回 diff；返回 unified diff（前 3 行上下文，超长截断）。
- 工具结果以 `--- a/` 开头，前端 `ToolCard` 识别为 diff 并高亮新增/删除/块头。
- 内置工具清单由 24 增至 25（`ah_tools` 种子自动补缺失行）。

### 25.5 P1：检查点与回退

- `SessionManager.SaveWithCheckpointAsync` 在每步（助手消息/工具结果）保存后写快照：内存列表 + `.harness/checkpoints/{sessionId}/{ticks}.json`，按 `sessions.maxCheckpoints` 淘汰。
- `GET /api/sessions/{id}/checkpoints` 列出快照（最新在前）；`POST /api/sessions/{id}/rollback` 恢复历史与 `StateBag`（待办/记忆/模式/运行统计）。
- 不指定 `checkpointId` 时回退「最近一个与当前历史不同的检查点」，即撤销最近一步。
- **边界**：只回退会话状态，不回滚已写入的工作区文件；文件级回退需快照工作区，见差距矩阵 P2。

### 25.6 P1：只读档位

- `AgentModeProvider` 新增 `readonly`：与 `plan` 一样，`ToolInvoker` 在运行时拒绝所有 `RequiresApproval` 工具；区别在提示语（readonly 不要求输出计划）。
- 初始模式由档案 `mode` 配置，仅在新会话（无模式状态）上生效；运行中切换仍由 `set_agent_mode` 或前端控制。

## 26. P2 能力：命令、hooks、仓库地图、文件级回退（2026-12-18）

### 26.1 自定义斜杠命令

- 配置 `commands.items[]`（名称、描述、模板、是否允许参数）；`GET /api/commands` 只返回启用项。
- `/api/chat` 在入口处用 `CommandCatalog.TryMatch` 匹配「第一段与命令名完全一致」的输入，
  展开后作为用户消息进入会话；SSE 额外发 `command` 事件（名称/参数/描述）。
- 未知命令与以 `/` 开头的路径保持原样，不误判；命令只做提示词展开，**不执行任何外部命令**。
- 权限：`GET /api/commands` 与对话同属 `chat.use`。

### 26.2 hooks（固定扩展点）

- 扩展点：`run_start` / `run_end` / `pre_tool` / `post_tool`；工具事件支持工具名通配 `match`。
- 执行位置：`ChatClientAgent` 运行前后、`ToolInvoker` 审批通过后与工具执行后（唯一工具执行入口）。
- 安全边界：
  - 默认 `hooks.enabled=false`，必须由管理员在配置中显式开启；
  - 命令来自配置而非模型；通过 `/bin/sh -c` 在工作区目录执行；
  - 单次超时 1–120s、输出上限、`ignore`/`abort` 失败策略；
  - 每次执行写审计日志（模块 `hook`：事件、命令、退出码、耗时、截断输出）；
  - `run_end`/`post_tool` 已无法回滚，`abort` 只记录；`run_start`/`pre_tool` 的 `abort` 会终止本次运行/工具。
- payload 通过 `HARNESS_*` 环境变量传递（agent/session/tool/args/result/ok），不在命令行拼接用户输入。

### 26.3 仓库地图

- `RepoMapProvider` 惰性扫描工作区：目录、文件类型分布、主要目录、关键文件（README/工程文件/解决方案）。
- 限制：`maxDepth`、`maxEntries`、`maxChars`；按 `refreshSeconds` 缓存，避免每次请求/启动全量扫描。
- 注入为上下文指令（与项目规则同层），`/api/meta.repoMap` 只回传统计，不返回正文。
- 定位是「轻量导航」，不做语法解析与符号图；精确内容仍用 `list_directory`/`search_files`/`grep`。

### 26.4 文件级回退

- `ToolInvoker` 在写/编辑/删除工具执行前后调用 `IFileChangeTracker`（由 `/api/chat` 按会话注入），
  记录 before/after（Base64，单文件上限 `sessions.maxSnapshotBytes`）。
- 快照随步骤检查点落盘（`{checkpointId}.files.json`），保留数量与历史检查点一致。
- 回退：先恢复会话历史与提供器状态，再按快照逆序还原文件：
  - 新建文件 → 删除；已存在文件 → 写回 before；
  - 若当前内容 ≠ 工具写后内容（用户已手工修改），默认**跳过**并报告；
    只有 `sessions.rollbackOverwriteExternal=true` 才强制覆盖；
  - 超过大小上限/工具执行中断的文件标记为不可回退，接口逐条返回原因。
- **边界**：只覆盖 write_file / edit_file / delete_file；`run_command` 等任意副作用不在快照范围。

### 26.5 OS 级沙箱（阻塞）

- 当前边界：工作区路径约束、命令黑名单/白名单、审批与超时；**不是** OS 沙箱。
- 若接入容器/命名空间运行时，建议在 `ToolInvoker` 执行层前增加统一接口：
  `ISandboxRunner.RunAsync(SandboxRequest{ Command, Workspace, Network, ReadOnly, Timeout })`，
  由 `tools.shell.sandbox` 配置选择实现；未配置时保持现有进程执行。
- 阻塞原因：本环境无 Docker/容器运行时与内核隔离能力，无法做真实逃逸验证；
  不以路径校验冒充沙箱，文档与 UI 不宣称已隔离。

## 27. 工作台首页与站内通知（2026-12-18）

### 27.1 首页定位

登录后的默认落地页由菜单 `home`（组件 `home`，路由 `#/home`，sort=5）提供，`#/chat` 仍可直接进入对话。
首页只做聚合展示，不新增重复统计接口：

- `/api/health`：服务状态、启动耗时、模型 provider、数据库 provider/schemaVersion；
- `/api/meta`：智能体、工具、MCP、技能计数与当前模型（需要对应查看权限）；
- `/api/admin/database`：表数量与数据库诊断（仅 `system.database` 权限，403 时隐藏卡片）；
- `/api/sessions`：当前用户可见的最近会话（`chat.use`）；
- `/api/notifications?type=alert`：最近系统告警。

任何一个接口 403/失败只影响对应卡片或区块，首页不会整体空白；每个区块都有加载骨架、空状态与重试入口。
快捷入口按 `can()` 过滤：新建对话、智能体配置、技能、日志、系统维护。

### 27.2 通知模型

| 表 | 作用 |
| --- | --- |
| `ah_notifications` | 公告与告警共用：类型、级别、标题、纯文本正文、来源、关联链接、目标范围、状态、发布时间、过期时间、启用、去重键、次数 |
| `ah_notification_reads` | 用户已读：`(NotificationId, UserId)` 唯一，只按当前用户查询 |

- 类型：`announcement` / `alert`；级别：`info` / `warning` / `error`。
- 目标范围：`all`、`role`、`user`，后两者在 `TargetValue` 存逗号分隔的角色/用户 ID，由仓储按当前用户角色交集判定。
- 可见条件：`status=published`、`enabled=1`、`PublishAt<=now`、`ExpiresAt is null or >now`，再叠加目标范围。
- 已读状态只返回当前用户；列表不会暴露其他用户的已读记录，也没有跨用户已读计数接口。
- 正文按纯文本渲染（前端文本插值，不使用 `v-html`）；链接白名单只允许单个 `/` 开头的站内路径或 `http(s)` 绝对地址。

### 27.3 告警来源与去重

告警只由真实事件产生，`DedupKey` 固定，重复发生只更新内容、`Occurrences` 与 `LastOccurredAt`，不会重复插入：

| 来源 | 触发点 | 去重键 |
| --- | --- | --- |
| `model` | 启动时配置了非 mock 模型但运行时回退 Mock | `model-fallback:{provider}/{model}` |
| `mcp` | `HarnessAgentFactory` 连接 MCP 服务器失败（捕获后继续启动） | `mcp-failure:{server}` |
| `database` | `/api/health/ready` 数据库探测失败（返回 503） | `database-ready-failed` |
| `seed` / `config` / `database` / `runtime` | 启动阶段异常退出，写 `.harness/startup-failure.json`，下次成功启动转成告警 | `startup-failure:{stage}` |

`NotificationService` 在数据库不可写时把告警暂存到 `.harness/pending-notifications.json`，下次启动补写；
启动失败标记同理。二者都是运行时诊断文件，不进入仓库。

### 27.4 RBAC 与菜单

- 新增页面：`system.notices`（公告管理，组件 `notices`，路由 `#/system/notices`）。
- 新增权限码：`notices.view`、`notices.create`、`notices.edit`、`notices.delete`；仅内置 `admin` 自动获得。
- 通知读取接口 `/api/notifications*` 对登录用户开放，但仓储强制按当前用户收敛；管理接口走 `notices.*`。
- `home` 页面授予所有内置角色；升级时由 schema v14 回填补授 `home`，不改变操作员/观察员的其他授权，也不扩大写权限。
- 右侧通知抽屉按 30 秒轮询与窗口 focus 刷新未读数，不使用 WebSocket。

### 27.5 公告生命周期

- 草稿：`status=draft`，用户不可见；可编辑后发布。
- 定时：`status=published` 且 `PublishAt` 在未来，到点后自然可见。
- 下架：改为 `draft` 或 `Enabled=false`；删除会同时清理已读记录。
- 过期：`ExpiresAt<=now` 自动不可见，管理列表仍可查看。
- 告警不可通过公告 CRUD 删除；接口仅允许删除 `announcement`。

## 28. Harness 执行契约、预算与测试接缝（2026-12-19，起点 HEAD `fbe8eaf`）

本节记录本轮「开源 harness 对照 → 本系统落地」后的运行时契约。设计论证与开源位置见
[harness-benchmark.md](harness-benchmark.md)。

### 28.1 工具执行：一个状态机，两张卡片

所有工具调用（含未执行）都经过 `ToolInvoker`，并遵守同一条事件序列：

```text
ApprovalRequested?  ->  ApprovalDecided?
ToolCallStarted     ->  ToolCallCompleted(Status, ErrorCode, Attempts, Truncated, ResultChars)
```

| 路径 | Status | ErrorCode | 是否执行工具函数 |
| --- | --- | --- | --- |
| 正常返回且无「错误：」前缀 | `Succeeded` | `OK` | 是 |
| 返回「错误：」文本 | `Failed` | `TOOL_ERROR` | 是 |
| 抛异常 | `Failed` | `TOOL_ERROR` | 是 |
| 缺参/类型不匹配（`ArgumentException`、`JsonException`） | `InvalidArguments` | `INVALID_ARGS` | 否 |
| 超时 | `TimedOut` | `TIMEOUT` | 是（结果丢弃） |
| 审批拒绝 | `Denied` | `APPROVAL_DENIED` | 否 |
| plan / readonly 模式拦截 | `Rejected` | `MODE_RESTRICTED` | 否 |
| 未知工具 / 空工具名 | `UnknownTool` | `UNKNOWN_TOOL` | 否 |
| 同名但非 `AIFunction` | `NotInvokable` | `NOT_INVOKABLE` | 否 |
| pre_tool hook abort | `HookAborted` | `HOOK_ABORTED` | 否 |
| 本轮工具调用超限 | `LimitExceeded` | `TOOL_CALL_LIMIT` | 否 |
| 调用方取消 | （无结束事件） | — | 中断 |

约定：

- 拒绝路径**也发 `ToolCallStartedEvent`**，SSE 与运行统计不再各自合成「被拒绝」卡片。
- `IsError` 仍保留，用于旧消费者与前端渲染；新代码读 `Status`。
- 错误文案不变（模型可见文本是兼容面），只增加结构化元数据。
- 审批拒绝的 `ResultPreview` 固定为「审批被拒绝，工具未执行。」，`ResultText` 是模型看到的完整说明。

### 28.2 取消与并行批次

`ChatClientAgent.InvokeBatchAsync` 在并行批次中：

1. 每个调用捕获「调用方取消」导致的 `OperationCanceledException`，让任务正常结算；
2. `Task.WhenAll` 之后再检查 `cancellationToken`，已取消则统一抛出；
3. 未产生结果的槽位补一条错误结果，避免模型历史出现「有调用无结果」。

这与 deepseek-harness「取消后工具体必须静默（quiescence）才变成 ABORTED」的语义一致。

### 28.3 运行时间预算

`ChatClientAgentOptions.MaxRunDuration` / `AgentRunOptions.MaxDuration` /
`config.agents.runTimeoutSeconds`（秒，0 表示不限，默认 3600）三处入口，默认 1 小时；
运行期由系统参数 `agent.runTimeoutSeconds` 覆盖，反问/审批等待经 `UserWaitClock` 从预算中扣除。

- 检查点是「每次模型调用前」，属于协作式预算：不强行中断在途工具，
  单次调用上限仍由 `ToolTimeout` 与模型客户端超时负责。
- 触发时：发 `WarningEvent`，`RunCompletedEvent.TimedOut=true`，正常走
  `CompleteRunAsync`（压缩、上下文提供器回调、检查点、`run_end` hook 都照常执行）。
- 因检查点在批次之间，历史里不会出现悬空工具调用；会话可直接继续。

### 28.4 上下文预算：单一估算口径

`AgentHarness.Abstractions.Text.TokenEstimator`：

- ASCII 4 字符/token，非 ASCII（CJK / 假名 / emoji）1.5 字符/token；
- 每条消息附加 4 token 协议开销，工具调用额外 +8，图片按 256 token 下限估算。

`ChatMessage.EstimateTokenCount`、压缩策略、`ChatClientAgent.MeasureRequest` 全部走该口径，
请求预算 = 消息 + 指令 + 工具 schema。

可观测字段：

| 事件 | 新增字段 |
| --- | --- |
| `ModelRequestEvent` | `EstimatedTokens`、`ContextBudget`、`MessageTokens`、`InstructionsTokens`、`ToolTokens` |
| `CompactionEvent` | `Reason`（`run_end` / `context_budget`）、`BeforeTokens`、`AfterTokens` |
| `ToolCallCompletedEvent` | `Status`、`ErrorCode`、`Attempts`、`Truncated`、`ResultChars` |
| `RunCompletedEvent` | `TimedOut`、`ToolStatusCounts` |

SSE 对应字段：`model_request.estimatedTokens/contextBudget/messageTokens/instructionsTokens/toolTokens`、
`tool_end.status/errorCode/attempts/truncated/resultChars/denied`、
`compaction.reason/beforeTokens/afterTokens`、`run_complete.timedOut/toolStatusCounts`。

### 28.5 测试接缝

| 层 | 位置 | 覆盖 |
| --- | --- | --- |
| 单元/契约 | `tests/AgentHarness.Core.Tests`（xunit） | 工具状态矩阵、取消传播、并行结算、预算明细、token 估算 |
| 离线集成 | `dotnet run --project src/AgentHarness.Cli -- --self-test` | 115 项端到端自测（工具/审批/技能/MCP/子智能体/重启/压缩/反问） |
| 在线 API/SSE | `scripts/*.py` 矩阵脚本 + 浏览器脚本 | 见 [test-report.md](test-report.md) 对应章节 |

新增能力的落点：

- 新的工具失败原因：加 `ToolCallStatus` 成员 + `ToolErrorCodes` 映射 + 一条契约测试。
- 新的横切工具能力：实现 `IToolMiddleware` 并登记 `ToolMiddlewareOrder` 区间（见 §29.1），不要改回 `ToolInvoker` 主流程。
- 新的预算来源：只改 `MeasureRequest` 与 `TokenEstimator`，不要在策略里各自估算。

## 29. 工具执行管道化与可插拔沙箱（2026-12-19，方案 B）

### 29.1 管道形状

`ToolInvoker` 不再是「一个方法里写完全部逻辑」，而是按顺序执行 `IToolMiddleware` 的洋葱模型。
顺序是契约，定义在 `ToolMiddlewareOrder`；注册顺序无关，构造时按 `Order` 排序：

| 顺序 | 中间件 | 职责 | 短路后的状态 |
| --- | --- | --- | --- |
| 100 | `ToolValidationMiddleware` | 工具查找、参数解析、服务注入、`path` 提取 | `UNKNOWN_TOOL` / `NOT_INVOKABLE` |
| 200 | `ToolPolicyMiddleware` | plan / readonly 模式拒绝副作用工具 | `MODE_RESTRICTED` |
| 300 | `ToolApprovalMiddleware` | `approval_required` / `approval_decided`，拒绝即收尾 | `APPROVAL_DENIED` |
| 400 | `ToolSnapshotMiddleware` | `pre_tool` hook、写前快照；返回后写后快照 + `post_tool` | `HOOK_ABORTED` |
| 450 | `ToolSandboxMiddleware` | 注入 `IToolSandbox`，守卫 `RequiresSandbox` 工具 | `SANDBOX_UNAVAILABLE` |
| 500 | `ToolExecutionMiddleware` | `tool_start` / `tool_end`、超时、重试、异常→错误码 | `TIMEOUT` / `INVALID_ARGS` / `TOOL_ERROR` |
| 600 | `ToolResultProjectionMiddleware` | 原始返回值格式化、按上限截断、「错误：」文本分类 | 不短路（只决定成败） |

必须遵守的不变量：

1. **事件成对**：`ToolCallEmitter` 是唯一发事件的地方；短路路径补发 start+end，执行路径保证只有一张 end 卡片。
2. **沙箱守卫在执行之前**：缺少沙箱时不会先发 start 再补一张 end，也不会把拒绝算成「执行失败」。
3. **投影只负责文本**：重试时每次重新投影；模型可见文本与历史版本逐字一致。
4. **中间件可替换**：`new ToolInvoker(logger, options, middlewares)` 可注入自定义管道；
   默认列表见 `ToolInvoker.CreateDefaultMiddlewares`。

扩展点：新增横切能力（限速、计费、脱敏、审计）实现 `IToolMiddleware` 并选择 `Order`
区间即可；新增失败原因加 `ToolCallStatus` + `ToolErrorCodes` + 一条契约测试。

### 29.2 沙箱契约

`IToolSandbox`（`Abstractions/Tools/IToolSandbox.cs`）是进程执行的唯一入口：

```csharp
Task<ToolSandboxResult> ExecuteAsync(ToolSandboxRequest request, CancellationToken ct);
```

`ProcessToolSandbox`（默认实现）保证：

| 约束 | 实现方式 |
| --- | --- |
| 工作目录不逃逸 | `WorkspacePathGuard`（与文件工具共用）：`GetFullPath` + 根目录前缀 + 逐段解析符号链接真实目标 |
| 禁止 shell 拼接 | 参数走 `ProcessStartInfo.ArgumentList`；`a; rm -rf /` 只是普通参数 |
| 环境变量不泄漏 | 清空后按白名单重建（PATH/HOME/LANG/TZ/SystemRoot…），只叠加调用方显式声明的变量 |
| 超时清理 | 链接 CTS + `Kill(entireProcessTree: true)`；调用方取消同样先杀树再抛 `OperationCanceledException` |
| 输出上限 | stdout/stderr 各自 20 万字符硬上限，超出置 `OutputTruncated` |
| 可插拔 | 宿主实现 `IToolSandbox` 并在 `HarnessOptions.Sandbox` 注入；命令工具与技能脚本都只依赖接口 |

消费者：`ShellTools`（`run_command`）、`SkillScriptRunner`（`run_skill_script`）。
两者不再各自 `Process.Start`；技能脚本按技能目录创建默认沙箱，命令工具按工作区创建。

**边界如实说明**：默认实现是「进程级受控执行」，不是容器 / namespace / seccomp 级隔离。
它能防路径逃逸、环境泄漏、命令拼接与孤儿进程，但无法阻止被批准的命令访问网络、
读取运行用户可读的其它文件。需要强隔离时替换 `IToolSandbox`（容器、bubblewrap、Windows Job Object 等），
上层管道与错误码无需改动。

### 29.3 对外错误码契约

`tool_end.errorCode` 是稳定字符串，新增两项：

| 状态 | `errorCode` | 含义 |
| --- | --- | --- |
| `SandboxViolation` | `SANDBOX_VIOLATION` | 沙箱拒绝执行（路径越界、符号链接逃逸、启动被禁止） |
| `SandboxUnavailable` | `SANDBOX_UNAVAILABLE` | 工具声明必须沙箱执行，但宿主未提供实现 |

兼容性：旧消费方仍可按 `isError` + `result` 文本工作；新消费方可按 `status` / `errorCode` 分支。
枚举值只追加不重排（`Succeeded=0` 起），SSE 与 REST 使用同一映射（`ToolErrorCodes.ForStatus`）。

### 29.4 运行预算默认值与热覆盖

`config.agents.runTimeoutSeconds` 默认由 `0` → `600` → **`3600`（1 小时）**，并新增系统参数 `agent.runTimeoutSeconds` 运行期覆盖：

- `3600`：单轮最长 1 小时；超时在两次模型调用/工具批次之间收尾，保留历史与检查点，`run_complete.timedOut=true`；
- `0`：不限制（长任务/评测场景可显式关闭）；
- 系统参数只接受 `0` 或 `60-86400`，保存时校验；缺失/非法回退到档案/appsettings 解析值，旧库无需迁移；
- 优先级：`profiles[].runTimeoutSeconds` / appsettings < 系统参数（每次运行读取，热生效，跨实例 ≤ `web.configWatchSeconds`）；`HARNESS_RUN_TIMEOUT_SECONDS` 仅为测试/自动化缩短同一代码路径；
- 预算不会中断在途工具（在途工具受 `toolTimeoutSeconds` 默认 120s 约束）；
- **反问/审批等待暂停计时**：`UserWaitClock` 记录等待用户时长并从墙钟预算中扣除，避免“思考 1 小时后一提交就超时”；SSE 心跳与“等待用户不计空闲”的保护不变。

## 30. 事件溯源会话与管理端沙箱配置（2026-12-19，方案 C）

### 30.1 目标与边界

方案 C 只解决「会话历史的事实来源」和「沙箱配置可运营」，不重写 `AIAgent` / `AgentEvent` /
`ChatMessage` / `SessionEntry`。现有 `/api/sessions*`、`/api/chat` SSE 与会话列表契约保持不变；
文件 / 内存存储仍走旧投影模式，事件溯源仅在 `sessions.store=database` 且
`sessions.enableEventSourcing=true`（默认）时启用。

### 30.2 事件模型（`ah_session_events`）

| 列 | 说明 |
| --- | --- |
| `SessionId` | 会话 ID；与 `Seq` 组成唯一索引 |
| `Seq` | 会话内单调序号，从 1 开始；写入时按期望序号做冲突检测 |
| `Type` | 事件类型，见下表 |
| `PayloadJson` | 统一 JSON；消息事件为 `{ "message": 会话消息结构 }` |
| `IdempotencyKey` | 幂等键（同会话内查重）；消息事件形如 `msg:{index}:{hash}` |
| `Actor` | 写入者：`web` / `migration` 等 |
| `CreatedAt` | 写入时间 |

事件类型是稳定契约（`SessionEventTypes`）：

| 类型 | 参与历史重建 | 说明 |
| --- | --- | --- |
| `user_message` / `assistant_message` | 是 | 消息追加；payload 复用 `AgentSessionSerializer.SerializeMessage` |
| `snapshot` | 是 | 完整会话 payload（迁移初始事件/显式快照事件） |
| `tool_call` / `tool_result` | 否 | 工具名、类别、状态、错误码、耗时、截断信息 |
| `approval` | 否 | `requested` / `approved` / `denied` |
| `compaction` / `history_replaced` | 否 | 压缩或历史整体替换（正文以当时快照为准） |
| `restore` | 否 | 检查点回退 |
| `checkpoint` | 否 | 步骤检查点（ID、原因、条数、文件数） |
| `run_completed` | 否 | 迭代数、工具数、耗时、预算、是否超时 |
| `session_created` / `session_migrated` | 否 | 生命周期/迁移标记 |

### 30.3 快照与回放（`ah_session_snapshots`）

- 快照 = 覆盖到 `Seq`（含）的完整会话 payload；`(SessionId, Seq)` 唯一；
- 写入策略：首次保存、历史被压缩/整体替换、每 `eventSnapshotEvery`（默认 50）条事件、
  检查点与回退时立即写；快照只在会话非空时写；
- 读取顺序：优先读 `ah_sessions.PayloadJson`（投影）；投影缺失或 JSON 损坏时，
  读取最近快照 + 其后事件，由 `SessionEventProjector.Rebuild` 重建；
- 损坏/未知事件只跳过并告警（最多 20 条），不影响其余事件与会话可读性；
- 回放不依赖进程内状态：重启后同一会话的 `messageCount` 与投影一致（验证脚本断言）。

### 30.4 并发与一致性

| 场景 | 机制 |
| --- | --- |
| 同会话并发写 | `SessionEntry.EventGate` 串行化事件追加；`(SessionId, Seq)` 唯一索引兜底 |
| 期望序号冲突 | `AppendAsync(expectedSeq)` 返回 `Conflict + ActualSeq`；调用方重同步后重试一次 |
| 重复提交 | `IdempotencyKey` 查重，重复草稿计入 `Duplicates` 不落库 |
| 消息增量 | `LastEventMessageCount` 记录已写事件的历史条数；只追加新消息 |
| 历史收缩/回退 | 追加 `history_replaced`，并立即写快照（避免事件日志无法重建） |
| 事件表故障 | 保存主流程不回滚；事件下次保存补写（幂等键防重复） |

### 30.5 旧数据迁移

`SessionEventMigration` 在启动时执行，也可通过 `POST /api/admin/session-events/migrate` 重跑：

1. 扫描 `ah_sessions`；
2. 已有事件的会话直接跳过（幂等）；
3. 无事件且 payload 可解析的会话，追加 `snapshot` 事件（幂等键 `migrate:{sessionId}:snapshot`）
   并写同序号快照行；
4. payload 损坏的会话记失败 + 告警，不阻塞其余会话；
5. 重复执行不会产生重复事件（验证脚本断言事件总数不变）。

### 30.6 管理端沙箱配置

- 存储：`ah_meta` key=`tools.sandbox`，与 appsettings 的 `tools.sandbox` 同构；
  `DatabaseConfigStore.ApplyAsync` 在工具配置之后覆盖生效值；
- 接口：`GET/PUT /api/admin/sandbox`、`POST /api/admin/sandbox/reset`；
  读复用 `tools.view`，写复用 `tools.edit`（与工具配置同源，不新增权限码漂移）；
- 校验：实现名（process/custom）、自定义实现是否注册、根目录存在且为目录、
  环境变量名格式与数量、输出/超时范围、最大超时 ≥ 默认超时；
- 危险配置：仓库外根目录、敏感环境变量（KEY/TOKEN/SECRET/PASSWORD…）、
  输出 > 1,000,000、默认超时 > 600s、最大超时 > 1800s、自定义实现；
  保存要求 `confirm=true` + `confirmText=SANDBOX`；
- 生效：保存后调用 `ConfigReloadService.ApplyEffectiveAsync` 重建运行时（无需重启进程）；
  应用失败时恢复数据库旧值并再次热重载，返回 `rolledBack=true`；
- 操作日志：`PUT /api/admin/sandbox` 由请求日志中间件自动落库（操作者、路径、结果）。
- 插件扩展：`HarnessPluginContext.RegisterToolSandbox(name, factory)` 注册自定义实现；
  `ToolSandboxRegistry` 拒绝覆盖内置 `process`。

### 30.7 可观测与诊断

`GET /api/admin/session-events/{sessionId}?afterSeq=&limit=` 返回统计、快照摘要、事件预览
与回放摘要（`messageCount/applied/skipped/warnings`），权限复用 `system.audit`；
回填写接口复用 `system.reseed`。会话事件表与快照表也出现在 `/api/admin/database` 状态里。

### 30.8 已知限制

1. 事件正文（消息/工具结果）与现有投影并存，存储量约为旧模式 1.5-2 倍；清理策略仍按会话删除。
2. `tool_call` / `approval` 等审计事件不参与历史重建；强一致的工具时间线仍以投影 `StateBag` 为准。
3. 自定义沙箱仅提供注册点，本仓库未内置容器实现；默认仍是进程级约束，不是 OS 级隔离。
4. 沙箱配置热生效要求当前没有运行中的会话（与既有配置重载规则一致），运行中保存会返回失败。
5. 迁移以会话为单位；单会话 payload 损坏无法自动修复，只能保留告警并跳过该会话。

## 31. 第三轮 harness 优化：循环韧性、压缩完整性与取消终态

本章对应 `docs/harness-benchmark-v2.md` 的落地项，目标是补齐与 hermes-agent / deepseek-harness
在「上下文溢出恢复、迭代收尾、压缩结构、可观测与取消语义」上的差距，不改变既有事件/存储契约。

### 31.1 上下文溢出恢复（reactive compaction）

- 识别：`ContextOverflowDetector.IsContextOverflow` 按稳定标记（`context_length_exceeded`、
  `maximum context length`、`上下文超限` 等）识别，支持内层异常；未识别时原样抛出，
  不把限流/鉴权误判为可压缩。
- 处理：`ChatClientAgent.TryRecoverFromContextOverflowAsync` 每个运行最多执行一次：
  1) 先对历史中的超长工具结果做零模型调用的裁剪（阈值 `max(500, budget/8)`）；
  2) 再用 `CompactionPreferences.Force` 强制压缩，目标为 `min(budget/2, currentTokens/2)`，
     且强制模式下 `MinRetainedMessages` 降到 `min(2, 配置值)`；
  3) 重建 `ApiMessages` 后只重试一次模型请求。
- 边界：流式请求只在「尚未产出任何 delta/reasoning」时允许重试，避免重复文本；
  压缩后 token 未下降或仍失败时保留原始模型异常。
- 观测：`CompactionEvent.Reason=context_overflow`、`Forced=true`；`RunCompletedEvent`
  增加 `OverflowRecovered` 与 `Compactions`；`ModelRequestEvent.Attempt` 从 1 递增。

### 31.2 迭代上限后的收尾调用（grace call）

`ShouldRunGraceCall` 仅在「已达到 `MaxIterations` 且上一轮确实产生工具调用」时成立，
追加**一次**不携带工具的模型请求，让模型基于已有工具结果给出最终回答；`RunState.GraceCallUsed`
保证不会重复。`ModelRequestEvent.GraceCall=true` 供前端/审计识别。
收尾请求仍受运行级时间预算约束；若模型返回工具调用（理论上不应发生），本轮结束。

### 31.3 压缩结构不变量

`CompactionHelper.RemoveOldest` 现在保证：

1. 开头的系统消息（含自动摘要）不参与移除；
2. 移除后首个非系统消息必须是 `user`，否则继续移除，直到回到轮次边界或触达保留下限；
3. 移除带工具调用的 assistant 时，成对移除其 tool 结果；同一 tool 消息里仍有有效结果时只删匹配项；
4. 自动摘要头 `## 历史对话摘要（自动生成）` 在跨轮压缩时被读取，并并入下一次摘要请求；
   摘要失败时回退为「旧摘要 + 失败说明」；
5. 摘要长度做 shrink 校验与安全截断，避免压缩后反而变大。

`CompactionPreferences.Force` 必须穿透 `ContextWindowCompactionStrategy`（已修复），
否则窗口包装器会丢掉强制语义，导致溢出恢复空转。

### 31.4 取消与 SSE 终态

- 运行取消仍通过 `SessionEntry.CancelRun()` 与 linked token 传播；
- SSE 写出只跟随 `HttpContext.RequestAborted`（客户端断开），不再跟随运行 token；
  服务端主动取消时，`Program.cs` 仍能写入 `event: cancelled` 并完成通道；
- 客户端断开时，写出失败回调继续调用 `CancelRun()`，保证 Gate/审批/反问被释放；
- 取消原因仍只有 `cancelled` 一个终态（P1 差距：未区分 user/disconnect/shutdown/timeout）。

### 31.5 技能脚本参数

`SkillScriptRunner.ParseArguments` 优先解析 JSON 字符串数组；否则按 shell 风格处理
单/双引号、反斜杠转义与空白分隔；不配对的引号按字面量保留。这样模型可以安全传递
含空格、引号的参数，不再依赖 `Split(' ')`。

### 31.6 安全截断

新增/统一使用 `TextTruncation.Truncate`：
- 压缩预览与摘要（`Compaction.cs`）；
- 后台任务标题/结果（`BackgroundAgents.cs`）；
- 会话事件预览（`SessionEventSink.cs`）。

截断会避免切断 UTF-16 代理对，防止 JSON 序列化/前端渲染出现孤立代理字符。

### 31.7 配置与回滚

- 无新增配置项、无数据库 schema 变更；`Force` 是内部运行期参数。
- 回滚方式：还原本轮提交即可；已写入的历史压缩结果仍是合法历史（不会破坏回放）。
- 兼容性：新增 SSE/事件字段均为追加，旧前端忽略；`CompactionEvent.Forced` 缺省 false。

### 31.8 已知限制

1. 单条超大 user 消息导致溢出时，压缩没有可移除历史，仍会返回原错误；
2. 强制压缩仍受 `MinRetainedMessages` 下限影响（强制模式最低 2 条）；
3. 估算器对 CJK 仍为近似值，溢出恢复依赖模型侧错误标记；
4. 取消原因未分类、后台子任务未随父取消、超长工具结果未 spill，仍列在 v2 文档 P1/P2。

## 32. 第四轮 harness 加固：持久化前置、取消传播、结果 spill 与稳定前缀（2026-12-19）

起点 HEAD `8d00f46`。本轮不做容器/OS 级隔离，只闭环上一轮列出的五项运行期风险；
所有改动保持 API / SSE / 工具结果向后兼容，可回滚，无数据库 schema 变更。

### 32.1 强制 persist-before-execute

旧行为：助手消息（含 `tool_calls`）追加到会话后调用检查点，但检查点失败只发告警，
随后仍然执行工具；进程/数据库异常时会话里可能留下「已执行但未落盘」的副作用。

新行为（`ChatClientAgent.PersistBeforeToolExecutionAsync`）：
- 每个工具批次执行前，用 `CancellationToken.None` 强制落盘（取消不能成为跳过持久化的理由）；
- 落盘失败：本轮不再执行任何工具，`RunState.PersistenceFailed=true`；
- 为每个待执行调用补写一条错误工具结果，保证历史可重放（不出现悬空 `tool_calls`）；
- 发出 `SessionPersistenceFailedEvent`（含 operation / 待执行调用数），
  `RunCompletedEvent.TerminationReason=session_persistence_failed`、`Succeeded=false`；
- Web 宿主把 SSE 终态写成 `error{code=session_persistence_failed,retryable=true}`，
  旧前端仍能按既有 `error` 事件处理。
- 开关：`AgentRunOptions.RequirePersistenceBeforeToolExecution`（默认 true），便于宿主灰度回滚。

### 32.2 后台子任务随父取消

`BackgroundAgentManager` 新增 `CancelByParentAsync(ownerSessionId, reason)`：
- 只取消该会话 Queued/Running 的任务，协作式取消（复用各自 CTS）；
- 任务落库为 `Cancelled`，`BackgroundTaskInfo.CancelReason=parent_cancel`，错误信息写明来源；
- Web `/api/chat` 在取消类终态收尾时统一调用，避免孤儿运行继续写子会话；
- `DisposeAsync` 先把未结束任务标记为 `server_shutdown` 再取消，覆盖进程关闭路径。

### 32.3 取消原因分类

新增 `RunTerminationReasons` 契约：`completed / user_cancel / timeout / disconnect /
parent_cancel / server_shutdown / session_persistence_failed`。
- `SessionEntry.CancelRun(reason)` 记录显式原因；断流回调显式传 `disconnect`；
- 停机钩子 `SessionManager.CancelAllRuns(server_shutdown)` 批量标记运行中会话；
- `ResolveCancelReason(requestAborted)` 优先级：显式原因 > 请求断流 > user_cancel；
- SSE `cancelled` 追加 `reason/code`，`run_complete` 追加 `terminationReason/succeeded`；
- 会话事件 `run_completed` 追加 `terminationReason/succeeded/cancelled`，旧字段（iterations、
  toolCalls、timedOut）保持不变，旧消费方无需解析新字段。

### 32.4 超长工具结果 spill

`ToolResultSpillStore`（`src/AgentHarness.Core/Tools/ToolResultSpill.cs`）：
- 超过 `ThresholdChars` 才落盘，小结果原样返回；
- 完整内容写入工作区内 `.harness/tool-results/spill-<hash>.txt`，模型只看到预览 +
  `spillId: spill-...`，并可用 `read_tool_result(id, offset, max_chars)` 分段回读；
- 单条上限 `MaxPerFileChars`、目录总量 `MaxTotalBytes`、文件数 `MaxFiles`、
  过期 `RetentionHours`；超限按最旧优先清理，单条超过总量上限时拒绝落盘并退回内存截断；
- 标识只允许 `[A-Za-z0-9_-]{4,80}`，解析后的绝对路径必须位于根目录内，杜绝路径逃逸；
- `ToolCallCompletedEvent.SpillId` 与 SSE `tool_end.spillId` 为追加字段。

### 32.5 稳定 system head / prompt cache

`SystemPromptComposer` 把系统提示拆成稳定区与动态区：
- 稳定区：基础指令 + `IsStableContext=true` 的提供器（当前为项目规则）；
- 动态区：仓库地图、待办、记忆、技能清单、模式、后台智能体等，
  统一放在 `<!-- harness:dynamic-context -->` 标记之后；
- `SystemPromptEvent` 输出 `PrefixHash`（只哈希稳定区）、`PrefixChanged`、稳定/动态字符数与动态小节名；
- 配置 `systemPrompt.stableHead` 可关闭退回旧顺序；`enablePromptCacheKey` 开启后，
  OpenAI 兼容请求会携带 `prompt_cache_key=harness-{agent}-{prefixHash}`，不支持的服务端忽略。

### 32.6 配置与兼容

新增配置（全部有默认值，旧配置文件无需迁移）：
```jsonc
{
  "tools": { "resultSpill": { "enabled": true, "thresholdChars": 12000, "previewChars": 1200,
             "maxPerFileChars": 1000000, "maxTotalBytes": 67108864, "maxFiles": 500,
             "retentionHours": 24, "directory": ".harness/tool-results" } },
  "systemPrompt": { "stableHead": true, "enablePromptCacheKey": false, "promptCacheKeyPrefix": "" }
}
```
兼容性：
- 事件/SSE 只追加字段；`RunCompletedEvent` 旧字段语义不变；
- 小工具结果、未启用 spill/稳定前缀时行为与旧版本一致；
- 无 schema 变更，回滚还原本轮提交即可。

### 32.7 已知限制

1. 断流与主动停止共用同一运行令牌，极端竞态下原因可能记为 `user_cancel`；
2. `server_shutdown` 依赖进程收到停机信号，强杀进程无法写终态；
3. spill 只覆盖工具结果，不覆盖 SSE 文本增量；读取工具受 `run_skill_script` 同类审批策略约束；
4. 前缀缓存标记仅在支持的 provider 生效，其余服务端按普通请求处理；
5. 仍不做容器/OS 级隔离，沙箱仍是进程级。

## 33. 工具结果截断链路：统一预算与结构化预览（2026-12-19）

起点 HEAD `3fac53b`。用户反馈 web-search 检索结果被截断不可用；定位为「工具层裸切先于 spill」+
「截断不识别 JSON」+「技能输出信封遮挡 JSON」三处叠加，而非单一上限问题。

### 33.1 数据流与截断点

```
search.py (JSON ~1.4KB)
  → SkillScriptRunner (exit_code/stdout/stderr 信封, 20k 上限)
  → http_get / 工具层 (max_chars 8000 或 12k 裸切)      ← 根因 1
  → ToolResultProjection (spill 阈值 12k；收到的已是残文) ← 根因 2
  → TextTruncation (按字符切，不识别 JSON)
  → 压缩 PruneToolResults (固定 500 字符裸切)            ← 根因 3
  → 模型上下文 / SSE / 前端
```

### 33.2 统一预算（`ToolOutputBudget`）

- `CaptureChars(configured, spill)`：spill 启用时下限 = `ThresholdChars + max(4000, PreviewChars)`；
- `FullCapture(configured, spill)`：http/shell/技能脚本按全文或 200k 档位捕获，硬上限 2MB；
- `RequestFloor(spill)`：模型传入的 `max_chars` 不允许低于「阈值 + 预览预算」；
- `http_get` 在 spill 启用时直接捕获全文（仅受 `MaxResponseBytes` 约束），模型只看预览。

### 33.3 结构化截断（`StructuredTruncation`）

- web-search 契约 `{query,count,elapsed_ms,sources,results[]}`：
  - 顶层标量原样保留；
  - `results` 按完整条目保留，URL/标题优先，snippet 按字段截断；
  - 条目放不下时先收缩 snippet（200→160→120→80→50→30→20），再丢尾部条目；
  - 输出 `truncation` 元数据（原/保留字符、条目数、丢弃数、原因、snippetChars、spillId）。
- 任意 JSON 数组：保留前 N 个条目并追加 `count/truncation`。
- 技能脚本信封：先定位 `--- stdout ---` 中的 JSON，结构化截断后拼回 `exit_code/stderr`。
- 非 JSON：UTF-16 安全截断 + 文本元数据（原长度/保留长度/原因/spillId）。

### 33.4 spill 与回读

- 预览是合法 JSON 时，`spillId/recoverable/readWith` 放在 `truncation` 内，不再追加破坏 JSON 的尾注；
- 非 JSON 预览在尾部标注“完整内容已落盘 spillId=…，可用 read_tool_result 读取”；
- 完整原文写入 `.harness/tool-results/spill-*.txt`，受单条/总量/数量/过期限制，标识与路径双重校验。

### 33.5 压缩与请求裁剪

`PruneToolResults`、`TrimOversizedToolResults` 改用 `StructuredTruncation.CompactPreview`：
压缩后 JSON 仍可解析，已有 `spillId` 会被继承；文本回退仍保证不切断代理对。

### 33.6 沙箱环境

`ProcessToolSandbox.EnvironmentWhitelist` 追加 `HTTP_PROXY/HTTPS_PROXY/ALL_PROXY/NO_PROXY`
及小写形式。代理配置不是密钥，但技能脚本依赖它访问外网；缺失会造成“本机可跑、沙箱超时”。

### 33.7 可观测性与前端

- `ToolCallCompletedEvent`：`KeptChars`、`TruncationReason`、`SpillId`；
- SSE `tool_end` / 会话 `tool_result`：同步上述字段；
- 前端工具卡：`已截断`、`可读取` 轻量标记 + “原始 N / 保留 M / spillId”说明。

### 33.8 兼容与回滚

- 只追加字段与新增文件；小结果、未启用 spill、旧配置行为不变；
- 回滚还原本轮提交即可；spill 目录可随时清空。

### 33.9 限制

1. `http_get` 返回的 HTML 仍是原始标记，结构化只解决“不丢内容”，不做正文抽取；
2. 单条 spill 文件上限 1MB、捕获硬上限 2MB，超出部分仍会截断并标注；
3. 外部搜索源可用性受网络/代理影响，失败时脚本返回 `count=0` 与 `error`（非截断问题）；
4. 前端历史恢复只渲染结果文本（含元数据），不回填 `truncated/spillId` 徽标（下一轮可补）。

## 34. 对话页交互层：终态一致性与信息层级（2026-12-19，起点 HEAD `8e3b53f`）

本轮只改前端表现层与事件消费，不动 `/api/chat` 的 SSE 事件名、字段、持久化结构、主题变量与 RBAC。

### 34.1 事件到 UI 状态

| SSE 事件 | 前端状态 | 展示 |
| --- | --- | --- |
| `run_start` / `reasoning_delta` / `delta` | `timeline` 末尾 assistant 草稿 | 思考胶囊（运行中脉冲点，正文限高滚动）+ 正文 Markdown |
| `tool_start` / `tool_end` | `timeline` 中 `type=tool` | 连续工具合并为 `ToolTimeline`；组头显示次数、工具名摘要、状态计数、≥100ms 才显示总耗时 |
| `approval_required` | `approvalQueue`（仅 `running=true` 接收） | 审批弹窗；终态清空 |
| `user_input_required` / `elicitation_required` | `elicitationQueue`（仅 `running=true` 接收） | 反问卡片；刷新恢复走 `restoreElicitation`，不受该限制 |
| `error` / `cancelled` / `run_complete` | `finishRun` | 运行卡终态 + 错误 note（含“重试本轮”） |

### 34.2 终态一致性规则

1. `finishRun(status)` 统一清理 `approvalQueue`、`elicitationQueue`、草稿与提交中态，避免取消/失败后弹窗或卡片滞留。
2. `send()` 与 `resumeAfterElicitation()` 的 `finally` 在流结束后再清一次，覆盖“取消与晚到挂起事件”的竞争窗口。
3. `stop()` 先调 `/api/sessions/{id}/cancel`，再 abort 本地流，随后立即把 `running` 置 false；此后到达的 `approval_required` / `elicitation_required` 被直接丢弃。
4. 审批弹窗只在 `running=true` 时可见；刷新恢复的待答问题仍通过会话详情回填。

### 34.3 静态资源构建顺序（排障要点）

`Program.cs:73` 把 `WebRootPath` 固定为 `AppContext.BaseDirectory/wwwroot`（即 `bin/Debug/net11.0/wwwroot`）。因此前端改动必须：

```bash
cd frontend && npm run build     # 产物写入 src/AgentHarness.Web/wwwroot
dotnet build AgentHarness.sln    # 再复制到 bin/.../wwwroot
```

只 `npm run build` 而不 `dotnet build` 时，浏览器仍会拿到 bin 下的旧 bundle（本轮排障即由此发现）。

### 34.4 不变项

- SSE 事件名/字段、`/api/sessions`、`/api/approvals`、`/api/chat` 请求体均未变；
- 主题（`html.dark` + CSS 变量）与 `web.chat.*` 开关行为未变；
- 工具卡参数/结果、spill 徽标与 `read_tool_result` 语义未变。

## 35. 对话页性能与重放：增量渲染、窗口化、消息级重试（2026-12-19，起点 HEAD `09f1f0c`）

本轮不改 SSE 协议与存储结构，只在三条链路上补齐能力：Markdown 渲染成本、长历史首屏成本、消息级重放。

### 35.1 增量 Markdown 渲染（`frontend/src/markdown.ts`）

- `MarkdownStreamState` 按消息实例持有（`MarkdownView.vue` 每个组件一份），字段：`text / scanPos / fence / prevBlank / boundary / prefixHtml / prefixLength / tailText / tailHtml / renders`。
- `advance()` 只在完整行上推进行级扫描：维护代码围栏（``` / ~~~，含长度比较），记录“空行之后、围栏已闭合”的位置为候选切分点。
- 切分点还要求下一行能独立成块：行首为空格/Tab、`- * + > |`、`数字.`/`数字)` 的行一律不切，避免列表编号重排、表格断列、引用续行丢失。
- 稳定前缀一次性渲染后缓存为 HTML；后续每个分片只重解析 `text.slice(prefixLength)`，尾部文本未变化时直接复用（滚动等重渲染几乎零成本）。
- 文本不满足 `startsWith`（切会话/编辑/回退）时 `resetState` 回退整段渲染；文本 < 1800 字符也走整段渲染，避免无意义切分。
- 指标：`markdownMetrics{renders, full, incremental, tailReuse}` 挂在 `globalThis.__ahMarkdown`，另有 `__ahMarkdownFullRender / __ahMarkdownIncrementalRender / __ahMarkdownNewState` 供 e2e 做等价性与耗时对比（只读诊断，不参与业务）。
- 等价性由 e2e 断言：同一文本 60 个前缀序列，增量渲染与整段渲染的最终 HTML（空白归一化后）完全一致。

### 35.2 长历史窗口化（`App.vue`）

- `timelineGroups` 仍在完整时间线上分组（连续工具仍是同组），`visibleGroups` 只渲染最近 `RENDER_WINDOW=80` 组；`hiddenGroups>0` 时正文顶部出现“加载更早的 N 段”。
- “加载更早”先记录 `scrollHeight`，`nextTick` 后按增量回补 `scrollTop`，阅读位置不跳。
- 切换/新建/回退/消息级重放都会把窗口重置回 80 组。
- 效果：520 条历史首屏 ~2xx ms、2100 条 ~2xx ms，首屏只渲染 ~70 条消息；`/api/sessions/{id}` 仍返回全量（兼容旧消费方），窗口化只发生在前端渲染层。

### 35.3 消息级重放（`POST /api/sessions/{id}/rewind`）

- `TimelineItemDto` 新增可选 `Index`：历史回放时用户消息带上其在 `ChatHistory` 中的下标（实时流式消息为空）。
- `POST /api/sessions/{id}/rewind { historyIndex }`：
  1. 校验会话 ID、访问权、非运行中（`409`），拿 `Gate`；
  2. 校验下标在范围内且目标消息 `Role=User`，否则 `400`；
  3. `ChatHistory.RemoveRange(index, count-index)`；`ChatRunStore.TrimAfter` 丢弃锚点越界的运行统计；`TrimElicitationLog` 丢弃越界的问答审计（否则旧“已回答”气泡会回插到新历史末尾）；
  4. 保存会话并返回完整 `SessionDetail`。
- 前端在历史用户消息上提供“从此处重试”（仅 `!running` 且有 `index`），二次确认后调用 rewind、用该消息文本重发，形成“从某条消息重跑”的语义（不是分支树，旧分支不保留）。
- 工作区文件不回退（与检查点回退解耦），提示文案已写明。

### 35.4 断流终态补齐（`App.vue`）

- 新增 `runSettled`：`finishRun` 置 true；`send()` / `resumeAfterElicitation()` 的 `finally` 在 `runSettled=false` 时补一次终态——
  把仍在 `running` 的工具卡标为 `cancelled`、写“连接中断，本轮已中止（可重试）”错误 note、生成 `status=error` 的运行统计。
- 此前 SSE 被中断（无 `run_complete/error/cancelled`）时工具卡会永久停在“运行中”，本轮修复后 e2e 断言 `runningCards=0`、无审批弹窗、有可重试入口。

### 35.5 展示层细节

- 工具组收起态在 `失败/拒绝` 计数后直接点名工具（最多 2 个 + “等 N 个”）。
- 会话标题两行截断 + 原文 `title`；≤360px 隐藏顶栏账号名（保留 `aria-label`），320px 无横向溢出。
- 消息区 `role=region` + `tabindex=0` + `aria-busy`，并新增 `.sr-only` 的 `role=status aria-live=polite` 播报运行状态（不逐分片朗读）。

### 35.6 不变与回滚

- 未改 `/api/chat` SSE 事件与字段、工具结果结构、spill、主题变量、RBAC；唯一接口新增是 `rewind`（新增路由，旧客户端不调用即无影响）。
- 回滚粒度：`markdown.ts`+`MarkdownView.vue`（渲染）、`App.vue` 的 `RENDER_WINDOW`（窗口化）、`App.vue` 的 `retryFromMessage`+`api.rewindSession`+`Program.cs` 的 rewind 路由（重放），三者互不依赖。

## 36. 智能体配置绑定诊断、能力预览与热重载回滚（2026-12-19）

### 36.1 问题

- “生效配置”读 `HarnessRuntime.Tools`，不含技能/待办/记忆/计划模式/后台智能体等提供器注入的工具，
  与 `/api/meta` 不一致（实测 19 vs 37）。
- 白名单未命中、include 与 exclude 冲突、`excludeCategories` 写 `skill`、选中不存在的技能、
  绑定已停用 MCP 等，运行时只是少能力，配置页无提示。
- 配置 CRUD 无审计；热重载失败只弹一次 toast；required MCP 连接异常返回 500 且留下坏配置。
- MCP HTTP `url`/`headers` 的 `${VAR}` 既不检查也不展开。

### 36.2 组成

| 组件 | 职责 |
| --- | --- |
| `Core/Configuration/AgentBindingDiagnostics.cs` | 纯函数诊断，稳定 code/level/field/message/suggestion |
| `HarnessRuntime.AllTools` | 保留过滤前全部静态/MCP/插件工具，供“为什么被过滤”解释 |
| `EffectiveConfigPreview` | 复用 `/api/meta` 工具表；输出诊断、被过滤工具、技能库差集、MCP 缺失变量、Mock 回退 |
| `WebHostState.LastApply` | 最近一次应用结果（applied/at/error/agentCount/toolCount） |
| `AdminApi.ApplyWithRollbackAsync` | 构建失败 → 恢复数据库快照 → 重新应用旧配置 → 返回 `rolledBack=true` |
| `AuthService` 单例 | 管理端点写配置审计（actor/action/target/detail） |
| `McpEnvironmentInspector` | `env` + `url` + `headers` 的 `${VAR}` 扫描；HTTP 传输展开变量，缺失失败关闭 |

### 36.3 写路径

```
管理端保存
  → 服务端字段/重复/none/引用校验
  → 写业务表
  → ApplyEffectiveAsync（加载 + 校验 + 构建新 entries）
      ├─ 成功：原子替换运行时；LastApply=applied
      └─ 失败：LastApply=failed
            → ApplyWithRollbackAsync 恢复数据库快照
            → 重新应用旧配置
            → 400 {saved:false, applied:false, rolledBack:true}
```

高风险写操作：MCP 创建/更新/启停/删除、智能体创建/更新/启停。MCP 删除回滚会同时恢复被解除的智能体绑定。

### 36.4 读路径

```
GET /api/admin/agents/{id}/effective
  → GetEntry + /api/meta（含提供器探测）
  → BuildSkillCatalogAsync（技能库差集）
  → AgentBindingDiagnostics.Analyze
  → 工具（系统/可配置）、技能、MCP、诊断、运行时状态
```

### 36.5 诊断规则与语义

- `error`：按现状无法生效（如 `mcp.binding.missing`、`skills.selected.empty`）；
- `warning`：会静默丢失能力（未命中白名单、被黑名单/类别覆盖、停用 MCP、缺环境变量、技能不存在）；
- `info`：提示（`none`、off 残留、被过滤静态工具）。
- `skill/elicitation/system` 类别不参与工具过滤，因此 `tools.category.system-ignored` 只告警，不假装能关闭。

### 36.6 与上游差异

- 采用 hermes 的远程 MCP 失败关闭与 dsh 的稳定诊断码/未知工具报错；
- “白名单未命中”只告警不拒绝：插件工具可能在保存后才注册，强拒绝会误伤；
- 不引入绑定关系表：JSON 绑定 + 应用层级联已满足当前规模，关系表会显著增加迁移与热重载复杂度。

### 36.7 验证与回滚

- 单测 `ConfigBindingTests` 18 项；总计 101 项通过；构建 0 警告 0 错误。
- 五轮浏览器 78/78 通过，证据 `evidence/config-chain-20261220-005536/`。
- 回滚：新增组件可独立还原；正常运行路径不经过回滚分支；诊断/预览为只读，不影响 SSE、审批与工具执行。

---

## 37. 未完善项闭环（对话体验、分支与多实例）

### 37.1 审批键盘

`web.chat.approvalKeyboardShortcuts`（默认 true）随 `meta.chatUi` 下发。前端只把数字键当作
“选中”，Enter 需要 3 秒内二次确认，Esc 先撤销确认、再按才按拒绝处理；输入框/文本域/富文本、
IME 组合与带修饰键时不响应。无 `chat.approve` 的用户键盘完全不响应，按钮本身也禁用。
Esc 的语义是“失败安全”：任何路径都不会因为键盘放行工具。

### 37.2 会话分支

`ah_session_branches`（schema v22）保存整段 `AgentSession` payload（`AgentSessionSerializer`）。
编辑重发/切换分支前先写快照，目录（id/label/anchor/messageCount）写入 StateBag `web_branches`
随会话持久化；切换时先把当前历史存为“切换前”分支，再恢复目标快照，随后删除目标快照记录。
时间线、工具卡、运行统计来自消息与 StateBag，因此天然按分支隔离。每会话最多 20 个快照，
删除会话时级联清理；损坏快照返回 409 且不修改当前会话。

接口：

- `GET /api/sessions/{id}/branches`
- `POST /api/sessions/{id}/branches/{branchId}/switch`

### 37.3 会话读写权限

- 读：`CanAccessSession`（`dataScope=all` 可读全部会话）。
- 写：新增 `CanModifySession`，要求 `web_owner` 与当前用户一致；自动化令牌与未认领会话除外。
- 覆盖重放、分支切换、改名、删除、插话、取消、反问回答/跳过、恢复运行。

### 37.4 虚拟时间线

`VirtualTimeline.vue` 用估算高度占位、实测高度修正前缀和，按 `scrollTop ± overscan` 取窗口；
`ResizeObserver` 更新行高，视口上方行高变化时补偿 `scrollTop`。只有 `stickBottom=true`
（用户/程序在底部）时才跟随底部，避免测量回调把上翻的用户拉回。高度缓存按 `resetKey`
（会话 ID）重置。会话内查找通过 `scrollToKey` 定位，代码复制不依赖渲染窗口。

### 37.5 离屏代码高亮

fence 先输出转义纯文本与 `data-lang/data-highlight-pending`；`MarkdownView` 用
IntersectionObserver（200px 预取）在进入视口时调用 `highlightCodeElement`。折叠正文中被裁掉的
代码块不会高亮（`isIntersecting=false`），展开/滚动后才 tokenize。

### 37.6 多实例与强制重载

- `ah_meta.config.version`：每次配置成功应用后递增；本实例记录已知版本。
- 后台轮询（`web.configWatchSeconds`，默认 5s）：版本变化且本实例无运行会话时重新加载应用；
  失败保留旧运行时，同版本 30s 内不重试；有运行会话时推迟。
- `POST /api/admin/reload {force:true}`：先取消运行（最多等 5s）再重建；普通重载仅返回
  `applied=false`，不打断运行。

### 37.7 弱网与断流

`web.chat.streamIdleTimeoutSeconds`（默认 45s）由前端 1s 轮询检测，超时 abort；断流后按
0.5/1/2s 退避读取会话详情，若服务端已写入 run 终态则直接替换本地时间线，否则补“连接中断”终态
并保留重试入口。

### 37.8 验证

- 单测 104/104；五轮浏览器 63/63（`evidence/gap-20261220-090854/`）。
- 构建 0 警告 0 错误。

## 38. Harness 执行效率：装配指纹、技能缓存、MCP 并行与 SSE 批量（2026-12-20，起点 HEAD `b8e5b483`）

本节描述运行时装配层的执行效率设计，语义与绑定规则不变（见 §36、§37）。

### 38.1 装配指纹与精确失效

每个档案装配完成后记录 `AgentRuntimeEntry.Fingerprint`：

```
指纹 = SHA256(
  全局配置(去掉 agents / agent / defaultAgent)
+ 解析后的档案(Agent / ModelSettings / Model / MCP 列表 / SkillPaths / 特性开关 / LoopAgent)
+ 该档案实际使用的每个技能目录签名
)
```

配置保存时先算指纹，与上一个 `entries` 中的同名档案比较：

- 相同 → 直接复用旧 `AgentRuntimeEntry`（ChatClient + HarnessRuntime + MCP 引用计数全部保留），
  计入 `runtime.profile.reused`；
- 不同 → 仅重建该档案，计入 `runtime.profile.built`；
- 指纹计算失败 → 空串，退化为全量重建（宁慢勿错）。

技能目录签名由 `SkillScanCache` 计算（SKILL.md 的路径/修改时间/大小 + 技能目录与 scripts 目录 mtime），
因此“改技能文件”会让对应档案失效，而“只改某个档案的描述/绑定”不会连带重建其他档案。

### 38.2 技能扫描缓存

`DirectorySkillSource.LoadAsync` 先枚举 `SKILL.md` 并计算签名：

- 命中（目录 + origin + 签名一致）→ 直接返回已解析的 `AgentSkill` 列表（只读共享），跳过读正文与
  递归枚举资源/脚本；
- 未命中或签名变化 → 重新解析并写回缓存（容量上限 64 个目录，超限整体清空）。

### 38.3 MCP 并行加载

`HarnessAgentFactory` 对同一档案内启用的服务器并行 `McpToolLoader.LoadAsync`，结果按配置顺序合并，
保证工具表可复现；非必需服务器失败记 `RuntimeIssue` + `McpWarnings`，必需服务器失败则先释放已加载的
工具集再抛错，避免残留子进程与引用计数。

### 38.4 `/api/meta` 并发与规则缓存

- 元信息缓存按档案维度；锁粒度从“全局一把锁”改为“每档案一把锁”，不同档案的冷构建可并行，
  同一档案的并发请求仍只构建一次。
- 项目规则来源清单增加 2 秒 TTL 缓存：热路径不再每个请求读规则文件；配置应用与系统参数变更时清空。

### 38.5 SSE 批量写出

`SseWriter` 每次被唤醒时先取完通道中所有就绪事件，合并为一次 `WriteAsync + FlushAsync`；
没有更多事件时立即返回，不引入额外等待。

### 38.6 可观测性

`GET /api/admin/metrics`（`system.database`）输出：

- `counters`：`meta.request/build/cache.hit`、`config.apply/load`、`runtime.profile.built/reused`、
  `runtime.tool.built`、`factory.build`、`skills.scan/load/cache.hit`、`mcp.server.load`、
  `rules.refresh/cache.hit`、`sse.frame/batch/flush/bytes`、`http.request`、`agent.put.dbwrite`；
- `timersMicros`：上述阶段的累计微秒（`*.ms`）；
- `process`：工作集、私有内存、托管堆、线程数、GC 次数、运行时长；
- `runtime`：配置版本、最近一次应用结果、档案数、默认档案、工具数、每档案指纹前缀。

该接口只读、不含配置正文与密钥，用于基线与优化后对比以及线上定位“慢在装配还是慢在存储”。

### 39. 未验证项闭环后的边界（2026-12-20）

- **大输出**：工具输出先受 `HardCaptureChars`（24M 字符）约束，再由投影层按阈值落盘；
  spill 写盘为 64KB 分块，读取为 `FileStream + StreamReader` 的 offset/limit 分块（单次 ≤32k），
  模型只会看到有界预览 + `spillId`。`read_tool_result` 自身结果不落盘，避免递归。
  单条超 `MaxPerFileChars` 会截断并写标记，单条超 `MaxTotalBytes` 拒绝落盘。
- **超时语义**：`ToolExecutionMiddleware` 以 `ownTimeout` 区分本层超时与下游取消，
  下游取消不重试并按实际耗时回报，避免把 MCP/HTTP 的 5s 超时写成工具级 120s。
- **复制智能体**：`POST /api/admin/agents/{sourceId}/duplicate` 复制模型引用、运行参数与
  工具/技能/MCP 绑定，不复制密钥与默认标记；RBAC 要求 `agents.create`，写 `agent.duplicate` 审计。
- **配置优先级**：数据库工具模块（`ah_tools.settingsJson`）优先于 `appsettings`/`HARNESS_CFG__*`，
  调整 `file.maxReadBytes`、`shell.enabled` 等必须走管理 API/配置页，改环境变量不会生效。
- **多实例**：配置版本号存库，实例按 `web.configWatchSeconds` 轮询；保存失败会回滚数据库并重建运行时。
- **MCP**：HTTP/SSE 传输支持自定义 headers、`${VAR}` 展开（缺失时点名变量）、超时与自动重连；
  真实第三方端点（DeepWiki）与本地独立进程均已验证，但 OS 级隔离仍不可用。

## 40. 高并发多实例写入（2026-12-20，schema v23）

目标：让多个 Web 实例共享同一数据库时，配置、会话事件、后台任务、通知与缓存具备
“不丢更新、不重复、可重试、可解释”的写入语义；SQLite 只承诺正确性，PostgreSQL 才承诺并发吞吐。

### 40.1 数据模型

| 表/列 | 作用 |
| --- | --- |
| `ah_agents/models/tools/mcp_servers/skills.Version` | 乐观并发版本；`UPDATE ... WHERE Version=@expected` |
| `ah_config_changes` | 配置变更表，自增 `Id` 即全局版本号（原子分配） |
| `ah_instances` | 实例注册与 5s 心跳，60s 未活跃视为离线 |
| `ah_idempotency_keys` | 写请求幂等键（用户+方法+路径+Key），完成后 24h 可重放 |
| `ah_background_tasks.LeaseOwner/LeaseUntil/HeartbeatAt/Attempt` | 后台任务租约与认领次数 |
| `ah_session_leases` | 会话执行租约（跨实例互斥） |
| `ah_session_events(SessionId,Seq)` | 唯一索引，作为事件序号最后防线 |

### 40.2 写入链路

```mermaid
sequenceDiagram
  participant C as 客户端
  participant W as Web 实例
  participant M as 中间件
  participant D as 数据库
  C->>W: PUT /api/admin/agents/coder (If-Match/version=v)
  W->>M: 认证
  M->>D: Idempotency-Key? 查/占位
  W->>D: UPDATE ... WHERE Id=? AND Version=v
  alt 0 行
    W-->>C: 409 config_version_conflict + ETag
  else 1 行
    W->>W: 应用运行时（失败则带版本条件回滚）
    M->>D: INSERT ah_config_changes（自增版本）
    M->>W: MarkConfigVersion（本实例不重复重载）
    W-->>C: 200 + ETag/version
  end
```

其他实例每 5s（带 0-1s 抖动）读取 `MAX(Id)`；发现新版本后按 `Kind` 分类：
`dict/param` 立即失效本地缓存；`agent/model/tool/mcp/skill/approval/runtime/seed` 在无运行会话/
后台任务时去抖 800ms 后重载一次，避免多实例重载风暴。

### 40.3 后台任务

- 派生时生成全局唯一 ID（时间戳+随机后缀），先落 `queued`。
- 任意实例的调度循环每 2s 回收过期租约（标记 `interrupted`，**不重复执行**）并列出 `queued`。
- 认领是单条条件 UPDATE：`Status='queued'` → `running`，同时写 `LeaseOwner/LeaseUntil/Attempt+1`；
  只有一个实例能成功。
- 执行期间每 10s 心跳续租；续租失败立即取消本地执行，避免双写。
- 调度器按本实例空闲并发槽认领，避免一次认领过多导致本地排队超过租约。
- 状态回写带 `LeaseOwner` 条件，非持有者不能覆盖。
- 配置热重载前检查 `BackgroundAgents.AnyRunning`，避免释放仍被任务使用的运行时。

### 40.4 会话事件与会话执行

- `AppendAsync`：进程内 `SemaphoreSlim` → 数据库事务内读取 last seq → 幂等键去重 → 连续分配 →
  插入 → 提交；唯一冲突/锁忙按指数退避+抖动重试 6 次，仍失败返回 conflict。
- 会话执行：`SessionExecution` 在读取会话**之前**获取（进程内按会话 `SemaphoreSlim` + 跨实例
  `ah_session_leases`），抢不到返回 409 `session_busy`。这保证两个实例不会各自持旧快照后写覆盖，
  也不再出现同一进程内并发修改非并发集合的异常。

### 40.5 瞬时错误与 SQLite

- `DbRetry`：识别 `database is locked / busy / deadlock / serialization / timeout` 等，
  50ms 起指数退避并叠加全抖动，最多 5-6 次。
- SQLite 启动设置 `journal_mode=WAL`、`synchronous=NORMAL`、`busy_timeout=30000`；
  连接串追加 `Default Timeout=30`，让每个连接都等待写锁而不是立即失败。
- 后台任务/心跳/会话租约使用 `SqlSugarScope.CopyNew()` 的独立客户端，避免长生命周期
  `Task.Run` 共享 AsyncLocal 上下文导致 `sqlite3_stmt` 已释放。

### 40.6 可观测性

`GET /api/admin/multi-instance`（RBAC `system.database`）返回：
实例存活列表、后台任务状态/过期租约、重复事件序号、重复告警键、幂等键数量、配置版本、
以及 `HarnessMetrics` 计数器（配置冲突、事件序号冲突、DB 重试/锁等待、租约回收、幂等重放）。
前端「系统维护」页新增“多实例写入”卡片。

### 40.7 边界与回滚

- SQLite 共享文件仍是单写者；本改造保证正确性，不宣称写吞吐线性扩展。
- 后台任务是至多一次：进程被 kill 时 running 任务标记 interrupt，不自动重跑。
- 多实例同时首次种子仍建议单实例执行。
- 文件快照/检查点/日志目录默认同机共享，多机部署需独立目录或对象存储。
- 所有新增列/表可保留，回退对应中间件或条件更新即可恢复旧行为；详见
  [multi-instance-write-analysis.md](./multi-instance-write-analysis.md) 第 10.4 节。

## 41. 核心缺口收口：启动租约、热重载排队、后台重试与保留清理（2026-12-20，schema v24）

> 台账 [core-gap-register-v2.md](./core-gap-register-v2.md)；
> 五轮 [core-gap-five-round-report.md](./core-gap-five-round-report.md)（38/38）。

### 41.1 启动种子租约（`ah_startup_locks`）

多实例冷启动时，种子与 schema 迁移不再并发执行：

1. 表结构：`Key` 主键、`Owner`、`ExpiresAt`/`UpdatedAt`（Unix 毫秒，避免 SQLite 时区解释差异）。
2. 获取：先条件 `UPDATE ... WHERE Key=? AND ExpiresAt < now` 抢占过期锁；失败则 `INSERT`；
   主键冲突说明其他实例持有，返回等待。
3. `SeedService` 等待 `seed.lockWaitSeconds`（默认 60s），超时跳过并记录
   `seed.lock.timeout`；租约 10 分钟，进程崩溃后可被下一实例抢占。
4. 附带修复：`HarnessDatabase.SetMeta` 改为 UPDATE→INSERT→冲突再 UPDATE，消除并发
   初始化时 `ah_meta.Key` 唯一约束导致的启动失败。

### 41.2 配置热重载挂起队列

- `WebHostState.ApplyConfigAndReloadAsync` 在存在运行中会话/后台任务时不再抛业务失败，
  而是保存最新配置到 `_pendingConfig` 并记录 `PendingReloadInfo`，抛
  `ConfigReloadPendingException`。
- `ConfigReloadService` 捕获该异常返回 `queued=true`；管理端统一返回 200，前端显示
  “配置已保存，等待应用”，不再把可解释的排队当成 400 失败。
- 跨实例配置轮询循环每轮先调用 `TryApplyPendingReloadAsync`：空闲时应用，成功后清理挂起；
  失败保留旧运行时并下一轮重试。
- 新增 `GET /api/admin/config/pending` 与 `pendingReload` 指标。

### 41.3 后台任务显式重试

- `IBackgroundTaskStore.TryRequeueAsync`：读取状态，仅 `interrupted/failed/timedout/cancelled`
  且无有效租约时执行条件 `UPDATE ... SET status='queued' WHERE Id=? AND Status=?`；
  并发/重复点击只有一次成功。
- 不修改 `Attempt`，由 `TryClaimAsync` 在认领时 +1，保持“每次 Attempt 至多执行一次”。
- `POST /api/background-tasks/{id}/retry` 返回 200/404/409；前端任务详情新增“重试任务”。

### 41.4 共享目录自检与实例日志隔离

- 启动写 `.harness/storage-probe/<instanceId>.json`，并对检查点、spill、实例日志目录做
  “建目录 → 写探针 → 删除”自检；读取其他实例探针判断跨实例可见性。
- 任一目录不可写或不可见：WARN，并在 `/api/admin/multi-instance` 的 `storage` 暴露
  `ok/checks`，避免静默失败。
- 实例日志目录为 `.harness/logs/<instanceId>/`；数据库日志中心仍为共享（按实例字段区分）。

### 41.5 保留清理（`retention`）

- 配置：`sessionEventDays=180`、`maxSessionEvents=500000`、`branchPerSession=50`、
  `checkpointDays=30`、`intervalHours=6`、`minActiveDays=7`。
- 事件/快照按会话整段删除，保证单会话 Seq 连续；总量超限时按最旧会话整段删除；
  分支每会话保留最近 N 个；检查点只清理已删除/长期不活跃会话目录。
- 有运行中会话时跳过；跨实例用 `retention` 启动租约串行；`GET/POST /api/admin/retention[/run]`。

### 41.6 管理端与可观测性

- `/api/admin/multi-instance` 新增 `pendingReload` 与 `storage`。
- 计数器：`seed.lock.wait/acquired.afterWait/timeout`、`config.reload.queued/pending.applied`、
  `background.retry`、`retention.*`。
- 个人中心新增“我的审批规则”，普通用户可撤销自己创建的 session/agent 规则；global 仍需
  `approval.rules`。

### 41.7 边界

- SQLite 单写者、后台至多一次、多机共享存储、PostgreSQL/MySQL 未实测等限制不变；
  详见五轮报告第 7-8 节。

---

## 42. 多智能体团队：Team 定义、编排引擎与 TeamRun 运行宿主（2026-12-20，schema v25）

> 分析：[multi-agent-analysis.md](./multi-agent-analysis.md)；设计：[multi-agent-design.md](./multi-agent-design.md)；
> 五轮：[multi-agent-five-round-report.md](./multi-agent-five-round-report.md)（API/SSE 97/97，进程级 4/4，单测 133/133）。

### 42.1 定位：复用现有 Agent 运行时，不做平行系统

- 团队只保存“引用 + 角色 + 顺序/权重 + 预算 + 策略”，成员通过 `AgentId` 引用现有
  `ah_agents` 档案；不复制指令、模型、工具配置。
- 每个成员运行都由 `TeamRuntimeFactory` 基于现有 `HarnessRuntimeBuilder` 构建收窄运行时，
  复用 `ChatClient`、工具、技能、MCP 连接、审批与 Session 事件；不注入 `BackgroundAgentHost`。
- 每个成员使用独立 `AgentSession`，只接收 `TaskBrief`（目标、成员标识、显式输入、前序结果摘要），
  父会话历史不回灌。

### 42.2 数据模型（7 张新表）

| 表 | 作用 | 关键列 |
| --- | --- | --- |
| `ah_agent_teams` | 团队定义 | Strategy、FailurePolicy、MaxMembers/Concurrency/Depth/Tokens/WallClock/Handoffs/Retries、SupervisorMemberId、Version |
| `ah_agent_team_members` | 成员 | MemberId、AgentId、Role、SortOrder、Weight、Tool/Skill/McpAllowJson、Instructions |
| `ah_team_runs` | 运行实例 | Status、TeamSnapshotJson、BudgetJson、UsageJson、ResultJson、LeaseOwner/LeaseUntil、OwnerSessionId、Attempt、Depth |
| `ah_team_agent_runs` | 子运行 | AgentRunId、MemberId、Status、TaskBrief、OutputText、ChildSessionId、ParentAgentRunId、HandoffFromMemberId、Attempt、Token/Duration |
| `ah_team_handoffs` | 交接 | From/To、Reason、Brief、Status、CreatedAt |
| `ah_team_artifacts` | 产物 | AgentRunId、MemberId、Name、Kind、Content、Hash、SizeChars |
| `ah_team_run_events` | 里程碑事件 | RunId+Seq 唯一、Type、PayloadJson、At |
| `ah_team_run_checkpoints` | 运行检查点 | RunId+Seq 唯一、Strategy、PayloadJson、CreatedAt（v2） |

迁移：`HarnessDatabase.SchemaVersion = 25`，`InitTables` 幂等注册新实体；旧库原地升级，不改旧表语义。

### 42.3 编排与状态机

- 策略：`SequentialTeamStrategy`（按 SortOrder，前序结果作摘要）、`ParallelTeamStrategy`
  （SemaphoreSlim 限制 MaxConcurrency，fail_fast 取消同批）、`SupervisorTeamStrategy`
  （每轮结构化 JSON delegate/finish，失败回退确定性选择）。
- 策略注册表 `TeamStrategyRegistry` 可替换/扩展；群聊/辩论预留 `ITeamStrategy`。
- TeamRun 状态：`queued → running → completed/partial/failed/cancelled/timedout/budget_exhausted/interrupted`，
  中间可 `paused`。
- 预算：成员数/并发/深度在启动前校验；token/墙钟/交接运行中单调记账；墙钟优先 `timedout`，
  token/交接耗尽 `budget_exhausted`。
- 环控制：禁止自我交接；连续同一 `from->to` 超过 3 次判环；`MaxHandoffs` 硬上限。

### 42.4 运行宿主与租约

- `TeamRunManager`：`StartRunAsync` 写 `queued` 并异步派发；`TryClaimAsync` 条件 UPDATE 认领，
  多实例只有一个成功；心跳 5s 续 30s 租约。
- 启动恢复：回收过期 running / 无租约 paused → `interrupted`，同步把 pending/running 子运行
  标记 `interrupted`，并补发 `run_complete(interrupted)`。
- 周期回收器（10s）：解决“重启发生在租约到期前”导致永久 running 的问题，同时重新调度 queued。
- 取消：CTS 树向全部子运行传播；父会话取消通过 `CancelByParentAsync` 传播到该会话发起的运行。
- 暂停只阻止启动新成员，不强制中断正在执行的成员；恢复继续调度。
- 终态写入要求 `LeaseOwner` 与状态条件；写失败时不广播终态，避免 SSE 与数据库冲突。

### 42.5 API 与 SSE

- `/api/teams`：列表（分页/过滤）、详情、options、创建、更新（版本冲突 409）、删除（系统团队/运行中保护）。
- `/api/team-runs`：启动、列表（分页/状态/团队过滤）、详情（运行树/交接/产物/预算/用量）、
  cancel/pause/resume、artifact、events。
- 事件命名空间：`team_run_*`、`team_agent_*`、`handoff`、`task_complete`、`tool_start/end`、
  `approval_required/decided`、`team_budget_warning`、`run_complete`；v2 新增 `team_message`、
  `team_message_invalid`、`team_checkpoint`、`team_run_recovered`、`team_nested_start/complete`；旧对话事件不变。
- SSE：先按 `afterSeq` 回放持久化事件，再接实时 Hub；5s 心跳；终态退出；`id:` 为运行内 Seq。
- 数据范围：拥有 `teams.run` 且 DataScope=all 可读全部运行；viewer 只读本人运行（已确认，保持现状）。

### 42.6 权限、工具边界与审计

- 权限码：`teams.view/create/edit/delete/run/cancel`；菜单 `multi-agent` / `multi-agent.teams`。
- 成员声明的工具/技能/MCP 必须是该 Agent 有效能力的子集，保存与运行前两次校验；
  执行期 `TeamToolBoundaryPolicy` 再次拒绝未声明工具；审批仍走 `ApprovalBroker`。
- 审计写入 `ah_config_changes`（Kind=teams）：create/update/delete/run/cancel，含 actor、实例与摘要。
- 内置团队种子（Seed order 45/46，`[IgnoreUpdateSeed]`）：
  - `demo-supervisor`：lead(default) + researcher/coder，监督者+交接；
  - `demo-sequential`：research(researcher) → writer(default) → reviewer(coder)；
  - `demo-parallel`：三个 researcher worker 并行 fan-out/fan-in。
  - 自然键为团队 `Id` 与 `TeamId|MemberId`；全新库插入 3/9，旧库只补缺失，重复执行 inserted=0，用户改动与 manual 同名团队不被覆盖；只定义不自动运行。详见 `docs/multi-agent-seeds.md`。
  - v2 起种子成员显式 `toolAllow` 只读工具（read_file / list_directory / search_files / grep / now）；
    旧库启动时仅对 ToolAllowJson 为空的内置成员补齐，不覆盖用户已配置的收窄。

### 42.7 前端

- `TeamCenter.vue`：团队/运行双 Tab；团队 CRUD、成员与能力收窄、预算与失败策略；
  运行监控抽屉（运行树、时间线、逐 Agent 输出、预算条、暂停/恢复/取消/从检查点恢复、失败与预算提示）；
  设计器支持群聊/辩论、最大轮次与嵌套团队选择；v2 事件进入时间线。
- 沿用配置中心风格；亮/暗/跟随系统；1440/1024/390/320 无横向溢出；窄屏卡片 `tabindex=0`，
  Enter 打开编辑或监控；SSE 使用 `afterSeq` 续传，终态停止。

### 42.8 边界

- 群聊/辩论已实现：轮次 1-20、按 SortOrder 轮转、终止标记、无效发言熔断、轮次检查点。
- 嵌套团队已实现：成员 `teamId` 引用另一个团队，定义期检测环/重复/超深，运行期 `MaxDepth` 与父级取消/预算生效。
- 检查点恢复：成员/轮次边界落 `ah_team_run_checkpoints`；有检查点自动续跑并跳过已完成成员，无检查点仍 `interrupted`。
- 逐 token delta 只在 owner 实例广播；跨实例依赖里程碑事件回放。
- 租约恢复对“成员内部副作用”仍是最多一次语义，不承诺幂等。
- 真实厂商模型、跨机共享库、数据库替换未在本轮验证；详见五轮报告第 13 节。

### 42.9 v3 追溯复核结论

- 6 个 P0/P1 缺口全部有代码、API/SSE、UI 与运行证据；逐项表见 `docs/multi-agent-p0p1-traceability.md`。
- schema v26 在 v24 旧库、全新库、重复启动三种场景均成功建表。
- 群聊/辩论 `MaxRounds` 保存即校验 1-20；取消先写终态再取消令牌，避免“已取消但返回 409”。
- 交接状态在监控 UI 可见；种子成员只读工具在旧库只补空值、不覆盖用户配置。
- 部分项保持明确取舍：类型化消息总线、OpenTelemetry 指标、团队级 ACL 未实现，不计为通过。

---

## 43. 多智能体 P0 架构加固（2026-12-20）

审计：`docs/multi-agent-p0-architecture-audit.md`。只加固 P0 三项，不改变既有策略语义与 RBAC 模型。

### 43.1 不变式（新增/强化）

| 不变式 | 实现 |
| --- | --- |
| 群聊/辩论上下文有界 | 转录 6000 字符、单条 1200 字符、轮次 1-20；`TeamLimits` + `AddTranscript`/`BuildChatBrief` |
| 轮内恢复不重放 | `TeamCheckpointState.RoundStep`；每条发言后落检查点，恢复从下一步继续 |
| 终止可解释 | 末行标记 + 连续无效发言 + 规范化重复发言熔断（`team_repeat_detected`） |
| 预算前置 | 成员启动前 + 每轮开始前 `CheckBudget()`；轮次截断 → `budget_exhausted` |
| 检查点与事件原子 | 单事务插入 checkpoint + `team_checkpoint`，事务内分配 Seq；每运行保留 24 条 |
| 配置兼容 | `TeamFingerprint`（策略/预算/成员引用/白名单摘要）；不一致拒绝恢复并留事件 |
| 恢复唯一性 | `interrupted → queued` 条件 UPDATE；租约有效 → 409 `run_lease_active` |
| 嵌套引用完整 | 删除被引用团队 409；停用被启用的引用方阻止；改图后对引用方重跑图校验 |
| 预算逐层汇总 | 嵌套子运行按“剩余/同批嵌套成员数”预留，子预算=预留额度，结算释放 |
| 深度沿链生效 | `depthCeiling = min(父链, 当前 MaxDepth)`，运行期二次校验 |
| 父恢复不重复子团队 | 恢复前把 `ParentRunId=父` 的 queued/running/paused 子运行标记 interrupted（`team_descendants_superseded`） |
| 子运行可查 | `GET /api/team-runs?parentRunId=`；子运行继承 owner，跨用户 403 |
| 可观测 | `GET /api/team-runs/metrics`：runs 状态、恢复成功/拒绝、检查点、预算告警/耗尽、交接 rejected/pending |

### 43.2 事务与锁

- 检查点写入：`TeamRunRepository.AppendCheckpointAndEventAsync` 单事务；`ITeamCheckpointSink` 只调用一次。
- 租约：`TryClaim`/`RenewLease`/`Complete`/`Reclaim` 全部条件 UPDATE；心跳 5s、租约 30s、回收 10s。
- 预算：`TeamBudgetTracker` 单锁；`TryReserveTokens`/`ReleaseReservation` 与 `AddUsage` 分离，避免并行嵌套超支。

### 43.3 明确限制

1. 子团队检查点不随父恢复续跑：父恢复终止旧子运行后重跑该嵌套成员。
2. 跨实例逐 token delta 不广播；里程碑与 `afterSeq` 可续传。
3. 真实模型（Ollama）未在本环境验证；编排证据来自离线 Mock。

---

## 44. 对话流存活与断流语义（2026-12-20）

| 不变式 | 实现 |
| --- | --- |
| 心跳即活跃 | 服务端每 5s 发 `: ping`；前端 `streamChat` 对任何字节回调 `onActivity`，重置空闲计时 |
| 等待用户不计空闲 | 审批/反问挂起期间不触发空闲断流，避免“用户思考超时”被当成断流 |
| 断流≠用户取消 | 断流由请求断开触发，终态原因 `disconnect`；显式停止为 `user_cancel`，两者在会话详情与 UI 文案中区分 |
| 终态可解释 | `RunStatsDto.TerminationReason` 随会话详情返回，UI 按原因给出“已完成/已取消/失败 + 是否可重试” |
| 空闲兜底 | 真正无任何字节超过 `web.chat.streamIdleTimeoutSeconds`（默认 45s）才 abort，并退避核对服务端终态 |

---

## 45. 反问自由回答契约（2026-12-20）

| 不变式 | 实现 |
| --- | --- |
| 题目数量是软边界 | 单次最多 10 题；超出截断为前 10 题并在工具结果说明，不整条失败（`ElicitationValidation.MaxQuestions`） |
| 选项是建议不是唯一答案 | 单选/多选强制 `AllowOther/AllowFreeText=true`；自定义文本可直接作为答案，不要求命中 `value` |
| 单选语义 | 选项与自定义同时存在时以自定义为准（计 1 项），不判成多选 |
| text/confirm | text 完全自由；confirm 可选是/否并附说明，组合为「是（说明：…）」 |
| 必填只要求有内容 | 空值/纯空白拒绝；非必填可跳过；总长 4000、自定义 1000 |
| 兼容旧客户端 | 单题 `answer/selected` 仍可用；`value/values` 结构不变 |
| 生命周期 | 运行 cancelled/failed 清理 pending 反问；切换会话清空上一会话卡片；断流仍按 `disconnect` 取消 |
