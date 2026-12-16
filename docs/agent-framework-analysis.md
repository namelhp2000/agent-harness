# microsoft/agent-framework 源码架构分析

本文是对 <https://github.com/microsoft/agent-framework>（下称 Agent Framework）的源码级分析，作为本项目 `AgentHarness` 的设计依据。

分析基线：仓库 `main` 分支（浅克隆），.NET 侧代码位于 `dotnet/`，解决方案文件为 `dotnet/agent-framework-dotnet.slnx`，`global.json` 要求 SDK 11.x。

## 1. 仓库总体结构

| 目录 | 内容 |
| --- | --- |
| `dotnet/` | .NET 实现（本项目的主要参考对象） |
| `python/` | Python 实现（与 .NET 能力对齐） |
| `go/` | Go 实现（较新） |
| `declarative-agents/` | 声明式 Agent 的 YAML Schema 与示例 |
| `skills/` | 官方技能包（`SKILL.md` + `references/`），遵循 agentskills.io 规范 |
| `docs/` | 设计文档、迁移指南、教程 |

.NET 解决方案内约 40 个项目，可归为六层：

1. **抽象层**：`Microsoft.Agents.AI.Abstractions`
2. **核心运行时**：`Microsoft.Agents.AI`
3. **Harness**：`Microsoft.Agents.AI.Harness`
4. **MCP / 技能**：`Microsoft.Agents.AI.Mcp`
5. **模型与服务集成**：`Microsoft.Agents.AI.OpenAI`、`.AzureAI.Persistent`、`.Anthropic`、`.Foundry`、`.A2A`、`.AGUI`、`.Copilot`、`.Mem0`、`.Valkey`、`.CosmosNoSql` 等
6. **托管与工作流**：`Microsoft.Agents.AI.Hosting.*`、`Microsoft.Agents.AI.Workflows*`、`Microsoft.Agents.AI.DevUI`、`Microsoft.Agents.AI.Declarative`

## 2. 抽象层：AIAgent / AgentSession / AIContextProvider

### 2.1 AIAgent

`AIAgent` 是所有智能体的根抽象，关键成员：

- `Id` / `Name` / `Description`：可被派生类覆盖（`IdCore`）。
- `RunAsync(IEnumerable<ChatMessage>, AgentSession?, AgentRunOptions?, CancellationToken)`：非流式运行。
- `RunStreamingAsync(...)`：流式运行，返回 `AgentResponseUpdate`。
- `CreateSessionAsync` / `SerializeSessionAsync` / `DeserializeSessionAsync`：会话生命周期与持久化。
- `GetService(Type, object?)`：服务定位，便于取出底层 `IChatClient`、`AIAgentMetadata` 等。
- `CurrentRunContext`（`AsyncLocal<AgentRunContext>`）：让工具函数在执行期间访问当前运行上下文。

设计要点：**Agent 不绑定模型协议**。模型能力由 Microsoft.Extensions.AI 的 `IChatClient` 提供，Agent 负责编排（会话、上下文、工具调用、审批、遥测）。

### 2.2 AgentSession 与状态

- `AgentSession` 是可序列化的会话容器，核心是 `StateBag`（`AgentSessionStateBag`，键值对，值以 `JsonElement` 存储）。
- 上下文提供器通过 `ProviderSessionState<TState>` 把强类型状态放进 `StateBag`，从而"提供器自己管理自己的状态"，且随会话一起持久化。
- `AgentSessionStore` / `AgentSessionStoreKey` 提供会话存储抽象。

### 2.3 AIContextProvider（最重要的扩展点）

两阶段生命周期：

```csharp
ValueTask<AIContext> InvokingAsync(InvokingContext context, CancellationToken ct);
ValueTask InvokedAsync(InvokedContext context, CancellationToken ct);
```

- `InvokingAsync` 返回 `AIContext { Instructions, Messages, Tools }`，运行时会把这些内容**合并**进本次模型调用：指令拼接、消息前置、工具追加。
- `InvokedAsync` 在运行结束后回调，提供器可据此更新状态（例如记忆写入、评测）。
- 基类默认会用 `AgentRequestMessageSourceType` 过滤输入消息，只把"外部消息"交给提供器，避免提供器看到自己注入的内容而递归；返回的消息会被打上 `AIContextProvider` 来源标记。

这条设计让 Todo、文件记忆、技能、文件访问、后台 Agent 等能力都以"插件"形式叠加，而不是写死在 Agent 循环里。

## 3. 核心运行时：ChatClientAgent 与中间件管道

### 3.1 ChatClientAgent

`ChatClient/ChatClientAgent.cs` 把 `IChatClient` 包装成 `AIAgent`：

- 持有 `ChatOptions`、`ChatHistoryProvider`、`AIContextProviders`、`ChatClientAgentOptions`。
- 每次运行：取历史 → 合并提供器上下文 → 调用 ChatClient（其内部已包含函数调用中间件）→ 保存历史。
- 支持 `UseProvidedChatClientAsIs`（Harness 用它接管管道构建）、按服务调用持久化（`RequirePerServiceCallChatHistoryPersistence`）、历史提供器冲突检测。

### 3.2 Chat 客户端中间件

`Microsoft.Agents.AI/ChatClient/*` 用 `DelegatingChatClient` 组合出一整条管道（内 → 外）：

| 中间件 | 职责 |
| --- | --- |
| `FunctionInvokingChatClient` | 自动执行工具调用并回填结果，`MaximumIterationsPerRequest` 限制循环 |
| `MessageInjectingChatClient` | 允许运行中途注入消息（用户打断、后台事件） |
| `PerServiceCallChatHistoryPersistingChatClient` | 每次服务调用后立即持久化历史，支持崩溃恢复与审计 |
| `AIContextProviderChatClient` + `CompactionProvider` | 调用前按上下文窗口压缩历史 |
| `ApprovalResponseBindingChatClient` | 把用户审批结果绑定回对应的工具调用请求 |
| `ApprovalNotRequiredFunctionBypassingChatClient` | 无需审批的工具跳过审批链路，减少开销 |
| `PromptCachePreservingChatClient` | 规范化消息 `AuthorName` 等字段，保持提示词缓存命中 |

`AIAgentBuilder` 同理为 Agent 提供装饰器管道（`DelegatingAIAgent`）。

### 3.3 历史压缩（Compaction）

`Compaction/` 目录是一组策略组合：

- `ContextWindowCompactionStrategy`：按上下文窗口与最大输出 token 计算预算。
- `SlidingWindowCompactionStrategy`、`TruncationCompactionStrategy`：滑窗 / 截断。
- `SummarizationCompactionStrategy`：用模型摘要。
- `ToolResultCompactionStrategy`：优先压缩冗长的工具结果。
- `PipelineCompactionStrategy`：把多个策略串起来。
- 通过 `AsChatReducer()` 接入 `ChatHistoryProvider`。

## 4. Harness 层：把"能用的智能体"预组装好

`Microsoft.Agents.AI.Harness/HarnessAgent.cs` 是本项目最直接的参考。它继承 `DelegatingAIAgent`，在构造函数里用工厂方法把零件装好：

**Chat client 管道（内 → 外）**

1. `FunctionInvokingChatClient`（`MaximumIterationsPerRequest`）
2. `MessageInjectingChatClient`
3. `PerServiceCallChatHistoryPersistingChatClient`
4. `AIContextProviderChatClient(CompactionProvider)`（仅在给出上下文窗口参数时启用）
5. `UseApprovalResponseBinding` / `UseApprovalNotRequiredFunctionBypassing`
6. `PromptCachePreservingChatClient`（当设置了 `Name`）
7. OpenTelemetry

**默认上下文提供器**

| 提供器 | 能力 | 关闭开关 |
| --- | --- | --- |
| `TodoProvider` | `todos_add/complete/remove/get_remaining/get_all`，状态在会话里 | `DisableTodoProvider` |
| `AgentModeProvider` | plan / execute 模式跟踪 | `DisableAgentModeProvider` |
| `FileMemoryProvider` | 会话级文件便签（`agent-file-memory/<时间戳_GUID>`） | `DisableFileMemory` |
| `AgentSkillsProvider` | 文件系统技能发现与渐进披露 | `DisableAgentSkillsProvider` |
| `FileAccessProvider` | 共享工作目录读写工具（需显式启用） | 设置 `FileAccessStore` |
| `BackgroundAgentsProvider` | 后台并行子 Agent（需显式启用） | 设置 `BackgroundAgents` |

**默认装饰器**：`ToolApprovalAgent`（"不再询问"自动审批规则）、`OpenTelemetryAgent`、可选 `LoopAgent`（评测器驱动的重试直到满足条件）。

**默认工具**：`HostedWebSearchTool`。

**默认指令**：`DefaultInstructions` 要求模型先思考、解释工具调用目的、连续工具调用不超过 4 次、失败要换策略、结束时给结论。

关键结论：**Harness = 有观点的默认组合 + 每个能力都能单独关闭或替换**。这正是本项目要复刻的形态。

## 5. 技能（Skills）：渐进披露

`Microsoft.Agents.AI/Skills/` 实现 agentskills.io 规范：

- `AgentSkill`：`Frontmatter`（name/description/license/metadata）+ `GetContentAsync()` + `GetResourceAsync()` + `GetScriptAsync()`。
- 具体实现：`AgentFileSkill`（文件系统）、`AgentInlineSkill` / `AgentClassSkill`（代码定义）、`AgentMcpSkill`（MCP 提供的技能）。
- 来源：`AgentSkillsSource` 及其装饰器（缓存、去重、过滤、内存）。
- `AgentSkillsProvider` 分四层暴露：
  1. **广告**：把 `name: description` 注入系统提示词（不占 token）；
  2. **加载**：`load_skill` 返回完整 `SKILL.md`；
  3. **读资源**：`read_skill_resource` 读 `references/` 等附属文件；
  4. **跑脚本**：`run_skill_script` 执行 `scripts/`，可配置为需要审批。
- 安全说明写得很明确：技能内容不做净化，脚本执行是高危能力，只应信任可信来源；并给出 `ReadOnlyToolsAutoApprovalRule` 只自动批准只读技能工具。

## 6. MCP 集成

`Microsoft.Agents.AI.Mcp`：

- `McpClientTaskExtensions`：把 MCP 客户端调用适配成 `AIFunction`（工具名、描述、`inputSchema` 直接来自服务器）。
- `TaskAwareMcpClientAIFunction`：支持长任务（返回 task 句柄而非阻塞）。
- `Skills/AgentMcpSkillsSource`：把 MCP 服务器暴露的技能当作技能来源，前端仍走统一的 `load_skill` / `read_skill_resource` / `run_skill_script`。

即：**MCP 工具与本地工具在模型看来完全同构**，都是 `AITool`。

## 7. 其它值得借鉴的设计

- **工作流**：`Microsoft.Agents.AI.Workflows` 用图/执行器描述确定性编排，与"自主 Agent"互补；`HandoffBuilder`、`Magentic` 等编排器建立在相同执行器抽象上。
- **声明式 Agent**：YAML 描述 Agent/工具/工作流，运行时加载（`Declarative` + `Workflows.Declarative`），配合 `declarative-agents/schema`。
- **托管**：`Hosting.AspNetCore`、`Hosting.A2A`、`AGUI.AspNetCore` 把 Agent 暴露为 HTTP / A2A / AG-UI 端点；`DevUI` 用于本地调试。
- **评测**：`Evaluation/` 提供 `EvalItem`、`EvalCheck`、`LocalEvaluator`、`ExpectedToolCall`，可对工具轨迹打分；`LoopAgent` 直接消费评测器做"自我改进循环"。
- **信任边界**：`AIAgent`、`AIContextProvider`、`AgentSkillsProvider` 的 XML 注释里反复强调提示词注入、LLM 输出不可信、会话数据敏感——安全是被写进 API 契约的。

## 8. 本项目（AgentHarness）与 Agent Framework 的逐项对照

基线：本仓库 v2 配置（多模型/多智能体档案）。状态说明：**已实现** = 有实现且自测/接口测试覆盖；**部分实现** = 有等价能力但机制不同；**缺口** = 尚未实现。

### 8.1 抽象与运行时

| Agent Framework | 本项目 | 状态 | 说明 |
| --- | --- | --- | --- |
| `IChatClient`（Microsoft.Extensions.AI） | `IChatClient`（自研） | 已实现 | 核心无第三方依赖；语义一致：`GetResponseAsync` / `GetStreamingResponseAsync` |
| `DelegatingChatClient` + `ChatClientBuilder` | 同名同构 | 已实现 | 重试 / 日志 / 遥测中间件 |
| `AIAgent` / `DelegatingAIAgent` | 同名同构 | 已实现 | 运行、会话、流式 |
| `ChatClientAgent` + `FunctionInvokingChatClient` | `ChatClientAgent` 内置工具循环 | 已实现 | 合并为一个类，便于阅读 |
| `AIContextProvider` 两阶段生命周期 | 同名同构 | 已实现 | `InvokingAsync` 合并指令/消息/工具，`InvokedAsync` 收尾 |
| `AgentSession` / `StateBag` / `AgentSessionStore` | 同名同构 | 已实现 | 数据库（SqlSugar）/文件/内存三种存储 |
| `HarnessAgent` + `HarnessAgentOptions` | `HarnessAgentFactory` + `HarnessOptions` | 已实现 | 工厂式组装 |
| 模型档案（多 provider） | `models` + 档案 `model` 引用 | 已实现 | OpenAI 兼容协议，环境变量注入密钥 |
| 多智能体 | `agents` 档案 + CLI/Web 切换 | 已实现 | 每个档案独立工具/技能/MCP/模块配置 |

### 8.2 Harness 能力

| Agent Framework | 本项目 | 状态 | 说明 |
| --- | --- | --- | --- |
| `TodoProvider` | `TodoProvider` | 已实现 | 会话级待办，工具 `todos_*` |
| `AgentModeProvider` | `AgentModeProvider` | 已实现 | plan/execute；档案可设初始模式，plan 下运行时拦截副作用工具 |
| `FileMemoryProvider` | `FileMemoryProvider` | 已实现 | 会话级文件便签 |
| `AgentSkillsProvider` | `AgentSkillsProvider` | 已实现 | 文件 + 内联 + MCP + 类技能来源；广告 → 加载 → 资源 → 脚本四层 |
| `FileAccessProvider` | `FileSystemTools` | 部分实现 | 作为静态工具集，读写删可分别开关 |
| `BackgroundAgentsProvider` | `BackgroundAgentsProvider` + `BackgroundAgentManager` | 已实现 | spawn / status / result / cancel / list；并发、超时、深度与每会话配额；按档案开关 |
| `ToolApprovalAgent` + 自动规则 | `IToolApprovalPolicy` + `ApprovalRuleSet` | 已实现 | 三种模式 + 规则（工具/类别通配）+ 数据库/JSON 持久化 |
| `MessageInjectingChatClient` | `AgentRunOptions.MessageProvider` | 已实现 | Web “插话”端到端验证 |
| `PerServiceCallChatHistoryPersistingChatClient` | `AgentRunOptions.CheckpointAsync` | 已实现 | 每个模型/工具步骤后落盘 |
| `PromptCachePreservingChatClient` | 未实现 | 缺口 | 无缓存层，未做消息规范化 |
| OpenTelemetry 装饰器 | `TelemetryChatClient` + `EventJournal` + `OtlpTelemetryExporter` | 已实现 | `ActivitySource` + JSONL 审计 + 零依赖 OTLP/HTTP 导出 |
| `LoopAgent` | `LoopAgent` | 已实现 | 成功条件 + 失败反馈重试 + 事件缓冲 |
| `HostedWebSearchTool` | `HttpTools` | 部分实现 | 抓取 URL，不调用托管搜索服务 |

### 8.3 压缩

| Agent Framework | 本项目 | 状态 | 说明 |
| --- | --- | --- | --- |
| `SlidingWindowCompactionStrategy` | `SlidingWindowCompactionStrategy` | 已实现 | 工具调用与结果成对移除 |
| `SummarizationCompactionStrategy` | `SummarizingCompactionStrategy` | 已实现 | 模型摘要插入 system 消息 |
| `ToolResultCompactionStrategy` | `ToolResultCompactionStrategy` | 已实现 | 超长工具结果预览化 |
| `ContextWindowCompactionStrategy` / `PipelineCompactionStrategy` | 同名实现 | 已实现 | 窗口预算钳制 + 子策略组合（toolResults → sliding） |

### 8.4 MCP 与技能

| Agent Framework | 本项目 | 状态 | 说明 |
| --- | --- | --- | --- |
| MCP stdio 客户端 | `McpStdioTransport` | 已实现 | 子进程 + 换行 JSON-RPC，超时/回收 |
| MCP Streamable HTTP | `McpHttpTransport` | 已实现 | JSON / SSE 响应、`Mcp-Session-Id` |
| MCP 工具适配 | `McpToolLoader` | 已实现 | `{server}__{tool}`，透传 inputSchema |
| MCP 资源/提示词 | 资源/提示词工具化 + 调试 API | 已实现 | `exposeResourcesAsTools` / `exposePromptsAsTools` |
| MCP 技能来源 | `McpSkillSource` | 已实现 | 约定 `skills_list/load/resource/script`；缺省回退 `skill://` 资源；服务器未连接时降级为空 |
| `AgentFileSkill` / `AgentInlineSkill` | 文件 + 内联 | 已实现 | 目录扫描 + `skills.inline` |
| `AgentClassSkill` / `AgentMcpSkill` | 类技能 + MCP 技能 | 已实现 | `IAgentClassSkill` + `ClassSkillRegistry`；插件程序集自动发现；内容访问统一走 `ISkillContentProvider` |

### 8.5 评测、托管与编排

| Agent Framework | 本项目 | 状态 | 说明 |
| --- | --- | --- | --- |
| `LocalEvaluator` / `ExpectedToolCall` | `EvaluationRunner` + `evals/*.json` | 部分实现 | 支持期望/禁止工具与文本断言，无评分模型 |
| `Hosting.AspNetCore` / AG-UI | `AgentHarness.Web` SSE + Vue 3 控制台 | 部分实现 | 自研 API 与页面，未实现 AG-UI 协议 |
| A2A / DevUI | 未实现 | 缺口 | 范围外 |
| Workflows / Declarative / Handoff / Magentic | 未实现 | 缺口 | 本项目聚焦单 Agent harness |

### 8.6 持久化与管理（本项目扩展）

agent-framework 把会话存储抽象为 `AgentSessionStore`，但没有内置配置管理面。本项目在此之上补齐：

| 能力 | 实现 | 状态 | 说明 |
| --- | --- | --- | --- |
| ORM 持久化 | SqlSugar Core `5.1.4.222` | 已实现 | CodeFirst 建表、仓储、事务；默认 SQLite，可切 MySQL/PostgreSQL/SQL Server/Oracle |
| 会话入库 | `ah_sessions` + `SqlSugarAgentSessionStore` | 已实现 | 完整历史/状态 JSON + 列表列；重启恢复已实测 |
| 审批规则入库 | `ah_approval_rules` + `ApprovalRuleRepository` | 已实现 | “总是允许/拒绝”写库；数据库关闭时回退 JSON 文件 |
| 智能体/工具/MCP/技能入库 | `ah_agents` / `ah_tools` / `ah_mcp_servers` / `ah_skills` | 已实现 | 首次从 appsettings seed，之后以数据库为准 |
| 配置管理 API | `/api/admin/*` | 已实现 | 五类实体 CRUD、启停、参数校验、事务自检、热重载 |
| 配置中心页面 | `frontend` Vue 3 + Element Plus | 已实现 | 列表/表单/启停/删除，保存后自动刷新运行时视图 |
| 配置优先级 | appsettings → 环境变量 → 数据库 | 已实现 | 密钥仍只来自环境变量 |

### 8.7 有意的差异

1. **依赖收敛**：核心运行时仅用 BCL 与 ASP.NET Core 共享框架；唯一第三方依赖是数据层的 `SqlSugarCore`（及其 SQLite 驱动），用于满足可切换数据库的持久化需求。
2. **模型接入收敛**：只实现 OpenAI Chat Completions 兼容协议（覆盖 OpenAI / Azure OpenAI / DeepSeek / Ollama / vLLM），密钥只来自环境变量。
3. **离线可验证**：内置 Mock 模型、示例 MCP 服务器与评测套件，`--self-test` 覆盖 33 条链路（含数据库建表/CRUD/事务/会话恢复、Ollama 配置归一化），无需密钥。
4. **配置优先**：智能体、工具、技能、MCP、模块开关全部配置化；新增智能体档案不需要写代码，并可在 Web 配置中心维护。
5. **安全默认值**：Shell 默认关闭，写操作/网络/脚本默认需审批，Web 可选 Token 鉴权，调试接口与配置管理接口共用同一鉴权边界。

## 9. 本轮对照结论与差距补齐（基线 2026-12-16）

对照上游 `main` 的 .NET 实现逐项复核后，本轮把“可落地且不破坏现有架构”的差距补齐，并把有意的差异写成约束。

### 9.1 逐项状态（完整 / 部分 / 未覆盖）

| 能力 | 上游 | 本项目 | 状态 | 差距与处理 |
| --- | --- | --- | --- | --- |
| Agent 根抽象 | `AIAgent`（Run/RunStreaming/会话/GetService/CurrentRunContext） | 同名同构 | 完整 | 本轮补 `AgentRunContext` + `CurrentRunContext`（AsyncLocal，支持嵌套运行）；`ChatClientAgent.GetService<IChatClient>` 可取底层客户端 |
| 会话与状态 | `AgentSession` + `StateBag` + `AgentSessionStore` | 同名 + DB/文件/内存 | 完整 | 本轮新增 `schemaVersion` 与异步 `SerializeSessionAsync` / `DeserializeSessionAsync`；未来版本拒绝加载 |
| 上下文提供器 | `AIContextProvider` 两阶段 + 状态键归属 | 同名 | 完整 | 本轮增加 `StateKeys` 冲突检测：重复键在构造期报错，避免会话状态互相覆盖 |
| 模型抽象 | `IChatClient`（Microsoft.Extensions.AI） | 自研同名接口 | 完整（语义） | 无二进制兼容；语义、默认流式退化、`GetService` 一致，见 9.3 |
| 中间件管道 | `DelegatingChatClient` / `ChatClientBuilder` | 同名同构 | 完整 | 重试、日志、遥测三层；函数调用循环在 Agent 内（等价 `FunctionInvokingChatClient`） |
| Harness 组合 | `HarnessAgent` + Options | `HarnessAgentFactory` + `HarnessOptions` | 完整 | 工具/提供器/技能/MCP/审批/压缩全部可配置开关 |
| 工具调用与审批 | `FunctionInvokingChatClient` + 审批中间件 | `ChatClientAgent` 循环 + `ToolInvoker` | 完整 | 迭代/调用上限、plan 拦截、超时、截断、审批规则、事件 |
| MCP | stdio/HTTP + 工具/资源/提示词 | 同名 + 传输注册表 | 完整 | 远端工具与本地工具同构为 `AITool` |
| MCP 技能源 | `AgentMcpSkillsSource` | `McpSkillSource` | 完整 | 工具约定 + 资源回退；与本地技能共用加载/资源/脚本/审批 |
| 技能来源 | 文件/内联/类/MCP | 文件/内联/类/MCP + 注册表 | 完整 | `ISkillSource` 内置四种来源，插件可继续扩展 |
| 渐进披露 | 广告/加载/资源/脚本四层 | 同名四层 | 完整 | 脚本默认需审批、超时、路径校验 |
| 会话压缩 | 滑窗/摘要/工具结果/窗口/管道 | 五种全部具备 | 完整 | 本轮补 `ContextWindowCompactionStrategy`、`PipelineCompactionStrategy` 与配置校验 |
| 运行中注入 | `MessageInjectingChatClient` | `AgentRunOptions.MessageProvider` | 完整 | 末轮插话追加一轮，不静默丢弃 |
| 逐步持久化 | `PerServiceCallChatHistoryPersistingChatClient` | `AgentRunOptions.CheckpointAsync` | 完整 | Web 每步保存，崩溃可恢复 |
| Prompt Cache | `PromptCachePreservingChatClient` | 未实现 | 未覆盖（不适用） | 本项目请求体不发送 `AuthorName`/缓存键，规范化无收益；接入需要缓存字段的厂商时再加中间件 |
| 遥测 | OpenTelemetry 装饰器 + OTLP | ActivitySource + JSONL + **OTLP/HTTP** | 完整 | 本轮补零依赖 OTLP 导出（`agent.run`/`chat.completion`/`tool.call`） |
| 评测 | `LocalEvaluator` / `LoopAgent` | `EvaluationRunner` + `LoopAgent` | 完整 | 期望/禁止工具 + 文本断言；无评分模型 |
| 托管 | ASP.NET Core / AG-UI / A2A | ASP.NET Core + SSE + Vue | 部分 | 自研 REST/SSE，未实现 AG-UI/A2A 协议 |
| Workflows / Handoff / Magentic | 图执行器编排 | 未实现 | 未覆盖（有意） | 见 9.4 |
| 声明式 Agent | YAML Schema + 运行时 | 配置档案（JSON） | 未覆盖（有意） | 见 9.4 |
| BackgroundAgents | 后台并行子 Agent | `BackgroundAgentsProvider` + 任务管理器 | 完整 | 并发/超时/深度/会话配额；结果回读与取消；Web 面板展示 |

### 9.2 本轮实际改动

1. **抽象契约**：`AgentRunContext` / `AIAgent.CurrentRunContext`；`ChatClientAgent.GetService` 暴露 `IChatClient` 与选项；会话 payload `schemaVersion=1`；异步序列化 API。
2. **提供器契约**：`StateKeys` 重复声明在 `ChatClientAgent` 构造期抛 `InvalidOperationException`。
3. **压缩**：新增上下文窗口策略（预算 = min(配置预算, 窗口 − 输出 − 预留)）与 pipeline 组合策略；新增 `compaction.contextWindowTokens/reserveTokens/pipeline` 配置、启动校验和诊断字段。
4. **遥测**：新增 `OtlpTelemetryExporter`（BCL + HttpClient，无 NuGet），批量导出 OTLP/HTTP JSON；新增 `HarnessDiagnostics` 统一 ActivitySource，并给 agent 运行与工具调用加 span；`telemetry.otlpEndpoint/serviceName/exportTimeoutSeconds` 可配置，Web/CLI 均接线。
5. **验证**：自测新增 3 条（抽象契约、压缩组合、OTLP 导出），离线 47/47；在线 391 条断言全部通过。

### 9.2.1 三项能力补齐（2026-12-16，最新）

1. **BackgroundAgents**：`IBackgroundAgentHost` / `BackgroundAgentManager` / `BackgroundAgentsProvider`；spawn → status → result → cancel → list；并发信号量、总超时、`AsyncLocal` 深度限制、每会话配额、完成历史裁剪；`backgroundAgents.*` 配置与档案 `enableBackgroundAgents`；Web `/api/background-tasks`（含会话数据范围）与聊天页任务面板。
2. **MCP 技能源**：`McpSkillSource`（type=mcp）接入 `SkillSourceRegistry`；工具约定 `skills_list/load/resource/script`，缺省回退 `skill://<name>/...` 资源；`McpClientProvider` 复用已连接服务器、按需连接技能专用服务器且不暴露其工具；档案 `skills.mcpSources` 控制启用范围；未知服务器/连接失败降级为空技能集。
3. **类技能**：`IAgentClassSkill` + `[AgentSkill]` + `ClassSkillRegistry` + `ClassSkillsSource`（type=class）；插件程序集自动发现或 `HarnessPluginContext.RegisterClassSkill` 显式注册；`ISkillContentProvider` 统一文件/MCP/类技能的资源与脚本访问，脚本仍走 `run_skill_script` 的审批与 plan 拦截。

验证：离线 51/51；在线新功能专项 39/39，既有套件 391 条全部通过（合计 430 条）。

### 9.3 版本与兼容约束

- 上游基线：`microsoft/agent-framework` `main`（2026-12）；.NET 侧 `AIAgent` 已使用 `field` 关键字、`CreateSessionCoreAsync` 等受保护抽象。
- 本项目不引用上游 NuGet 包，**兼容性是语义级而非二进制级**：保留 `AIAgent.RunAsync/RunStreamingAsync/CreateSessionAsync/SerializeSession*/GetService` 的调用形态，新增成员只增不改。
- 会话持久化以 `schemaVersion` 约束：新增字段不升版本；破坏性调整递增版本并保留迁移分支，反序列化遇到更高版本直接拒绝。
- `IChatClient` 与上游同名但类型不同，插件不得跨框架直接传递实例；跨框架接入应通过适配器实现本项目 `IChatClient`。
- 会话 `StateBag` 使用 JSON 值；提供器状态必须是可 JSON 序列化的 POCO，且键必须唯一。

### 9.4 高阶能力的取舍与扩展方案

| 能力 | 不适合当前架构的原因 | 扩展方案 |
| --- | --- | --- |
| Workflows / Handoff / Magentic | 本项目定位“单 Agent harness + 多档案”，没有图执行器、检查点编排与分布式调度；引入会显著扩大核心依赖与状态模型 | 在宿主层新增 `IWorkflowOrchestrator`，把每个节点映射为一次 `AIAgent.RunAsync`；节点间状态复用 `AgentSession` 序列化；先做进程内 DAG，再评估持久化调度 |
| 声明式 Agent | 现有 `appsettings` + 数据库配置已覆盖模型/工具/技能/MCP/审批；再引入 YAML Schema 会形成两套配置源与校验 | 增加 `declarative` 配置加载器，把 YAML 编译为 `HarnessConfig`（同一套校验/装配），不新增运行时路径 |
| Prompt Cache 保留 | 请求不发送 `AuthorName`/缓存键，当前无可保留字段 | 当接入需要该字段的厂商时，新增 `PromptCachePreservingChatClient`，在 `HarnessAgentFactory` 管道最外层插入 |
| AG-UI / A2A | 协议栈与现有 REST/SSE + Vue 控制台重复，且缺少互操作方 | 以适配器端点暴露现有 Agent：AG-UI 映射事件流，A2A 映射任务/消息；核心不变 |

> BackgroundAgents 已在本次补齐（`BackgroundAgentsProvider` + `BackgroundAgentManager`），不再是“有意不实现”；默认 `maxDepth=1`、单任务超时 300s、并发 2，后台任务使用独立会话与继承/收紧的审批策略。

### 9.5 仍有限制

1. 未接入真实模型密钥时仍回退 Mock，推理质量不代表生产表现。
2. OTLP 导出为 HTTP/JSON，不含 gRPC、采样策略与重试队列持久化；高吞吐场景应换成 OpenTelemetry SDK 导出器。
3. JSONL 审计为单进程单写者（`FileShare.Read`）；多实例部署需为每个实例配置独立 `journalPath`，或改用集中日志。
4. 压缩预算基于字符估算（约 3 字符/token），与厂商分词器存在偏差；上下文窗口需按模型手工配置。
5. 后台任务状态保存在进程内，重启即丢失；跨进程恢复需要把任务表落库（当前未做）。
6. MCP 技能协议为约定式（`skills_list/load/resource/script` 或 `skill://` 资源回退），没有统一的 MCP Skills 标准；不同服务器需按约定适配。
7. Workflows、声明式 Agent、AG-UI/A2A 仍未实现，按 9.4 扩展。

## 10. 从源码分析中得到的三条设计准则

1. **一切皆中间件**：模型调用、工具执行、历史持久化、压缩、审批都是可组合的装饰层，新能力应优先做成 `IChatClient` / `AIAgent` / `AIContextProvider` 之一，而不是修改核心循环。
2. **状态归提供器所有**：提供器把自己的状态写进 `AgentSessionStateBag`，核心循环只负责合并上下文，保持核心稳定、能力可插拔。
3. **安全边界显式化**：审批、路径校验、超时、输出截断、迭代上限必须是运行时强制，而不是靠提示词约束模型。
