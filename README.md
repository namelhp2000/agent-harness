# AgentHarness · C# 智能体 Harness

Agent Harness 是一个配置驱动、前后端分离的智能体运行平台。后端基于 .NET 11 / ASP.NET Core，前端使用 Vue 3 + TypeScript + Vite + Element Plus，数据层通过 SqlSugar 支持 SQLite、SQL Server、MySQL、PostgreSQL 和 Oracle。系统参考 [microsoft/agent-framework](https://github.com/microsoft/agent-framework) 的分层架构，把模型、工具、技能、MCP、上下文提供器、会话、审批、压缩、消息注入、评测循环、数据库持久化和 Web 控制台组装成可直接使用的系统；核心运行时零第三方依赖。

系统覆盖智能体全生命周期：模型与智能体配置、工具/技能/MCP 绑定、SSE 流式对话、思考过程、多模态输入、工具审批、反问交互、会话检查点与文件回滚、后台子智能体、上下文压缩，以及顺序、并行、监督者、群聊/辩论和嵌套团队的多智能体编排。配套 JWT/RBAC、菜单与按钮权限、字典与系统参数、通知中心、日志中心、主题与多页签，以及事件溯源、租约和多实例并发写入。

An extensible agent harness built with .NET 11 and Vue 3: multi-agent orchestration, tools/skills/MCP binding, streaming chat, approvals, checkpoints, RBAC, event sourcing and multi-instance writes.

- 完整架构说明：[docs/architecture.md](docs/architecture.md)
- 前后端分层与接口说明：[docs/frontend-backend.md](docs/frontend-backend.md)
- 运行环境（.NET 11）：[docs/runtime-environment.md](docs/runtime-environment.md)
- 配置字段参考：[docs/configuration.md](docs/configuration.md)
- 与 agent-framework 的逐项对照：[docs/agent-framework-analysis.md](docs/agent-framework-analysis.md)
- 测试记录与结论：[docs/test-report.md](docs/test-report.md)
- 智能体绑定 → 对话运行时验证矩阵：[docs/binding-matrix.md](docs/binding-matrix.md)
- Harness 能力差距矩阵与分批落地：[docs/harness-gap-matrix.md](docs/harness-gap-matrix.md)
- 开源 harness 对照与本系统演进路线：[docs/harness-benchmark.md](docs/harness-benchmark.md)
- 登录与 RBAC 权限体系：[docs/rbac.md](docs/rbac.md)

核心特点：

- **配置驱动**：模型档案、智能体档案、工具开关、技能来源、MCP 服务器、压缩策略、审批规则、Web 与安全开关全部可配置，且真实生效。
- **数据库持久化**：SqlSugar + CodeFirst，默认 SQLite，连接串可切 MySQL/PostgreSQL；智能体/工具/MCP/技能/会话/审批规则全部入库，重启恢复。
- **可视化配置中心**：Web 端可直接增删改查智能体、工具、MCP、技能，支持启用/禁用与参数校验，保存后热重载运行时；MCP 页支持粘贴 Claude Desktop/Cursor 风格 `mcpServers` JSON 批量导入、草稿测试连接、状态/工具数/最近错误展示，并内置官方 npx stdio 种子（filesystem/memory/sequential-thinking/everything 等，默认停用、一键启用）；技能页支持上传 zip 或填 Git 仓库地址导入开源技能（SKILL.md 目录格式）。
- **多智能体档案**：`default` / `researcher` / `coder` / `planner` 可在 CLI 与 Web 中切换，各自拥有不同的工具白名单、技能、MCP 与模块开关；`mcpServers: ["none"]` 可完全关闭某个档案的 MCP。
- **零密钥可体验**：内置离线 Mock 模型和示例 MCP 服务器；未配置密钥时自动回退并提示。
- **密钥只在环境变量**：代码、配置、日志、Web API 都不包含密钥。

## 1. 能力清单

| 能力 | 实现 | 位置 |
| --- | --- | --- |
| 模型接入 | 模型 Provider 注册表（OpenAI / Azure OpenAI / DeepSeek / **Ollama 本地或远程** / Mock / 插件自定义），SSE 流式 + 工具调用；每个智能体可独立绑定 provider、model、endpoint 与密钥环境变量 | `Hosting/Plugins/ModelProviders.cs` |
| 模型档案 | 根 `model` + 具名 `models`，持久化到 `ah_models`，智能体按名引用；密钥只保存环境变量名 | `Hosting/HarnessConfig.cs` |
| 智能体档案 | 模型、指令、模式、上限、工具白/黑名单、技能、MCP、模块开关可覆盖 | `Hosting/AgentProfileResolver.cs` |
| 工具运行时 | 参数 JSON Schema、反射绑定、审批、超时、结果截断、类别标签 | `Core/Tools/ToolInvoker.cs` |
| 内置工具 | 文件读写/列目录/搜索/grep、时间、HTTP、命令（默认关闭）；读写删可分别开关 | `Core/Tools` |
| MCP | stdio + Streamable HTTP JSON-RPC；工具、资源、提示词均可适配为 Agent 工具；服务器级白/黑名单；进程退出检测 + 指数退避重连 + 输出截断；`mcpServers` JSON 批量导入；官方 npx 种子与跨平台命令解析 | `Core/Mcp` / `Hosting/Mcp` |
| Skills | 目录扫描 + 内联技能 + zip/Git 导入；可扩展技能来源注册表；渐进披露：广告 → `load_skill` → `read_skill_resource` → `run_skill_script`；配置中心文件树与内容预览 | `Core/Skills` / `Hosting/SkillImporter.cs` |
| 上下文提供器 | Todo、AgentMode（plan/execute）、FileMemory、Skills；状态存入 `AgentSessionStateBag` | `Core/Providers` |
| 会话 | 多会话、历史 + 状态序列化、数据库/文件/内存存储、逐步检查点（崩溃恢复） | `Core/Sessions` / `Data` |
| 数据库 | SqlSugar CodeFirst、8 张表、仓储、事务；默认 SQLite，可切 MySQL/PostgreSQL | `AgentHarness.Data` |
| 配置管理 | `/api/admin/*` CRUD + 校验 + 事务自检 + 热重载；配置中心覆盖智能体、模型、工具、MCP、技能五类实体 | `Web/AdminEndpoints.cs` |
| 插件化 | 模型 Provider、工具、MCP 传输、技能来源四类注册表 + `IHarnessPlugin` 加载器；`GET /api/admin/plugins` 发现 | `Hosting/Plugins` / `Core/Mcp` / `Core/Skills` |
| 审批 | 只读放行 / 交互确认 / 全部放行 / 全部拒绝；规则（工具/类别通配）+ 持久化；plan 模式运行时拦截 | `Abstractions/Tools` |
| 上下文压缩 | `sliding` / `toolResults` / `summarize` / `pipeline`，并按模型上下文窗口钳制预算 | `Core/Agent/Compaction.cs` |
| 运行中消息注入 | `AgentRunOptions.MessageProvider` + Web “插话” | `Core/Agent/ChatClientAgent.cs` |
| 评测循环 | `LoopAgent` 失败重试 + `--eval` 评测运行器 | `Core/Agent/LoopAgent.cs` / `Cli/EvaluationRunner.cs` |
| 稳定性 | 429/5xx/超时重试、迭代与工具调用上限 | `Core/ChatClients/ResilienceMiddleware.cs` |
| 可观测 | 事件流、JSONL 审计日志、`ActivitySource` 遥测 | `Core/Diagnostics` |
| Web 控制台 | 流式对话、工具/技能/MCP 过程卡片、会话管理、审批弹窗、智能体切换、配置中心、运行中插话、登录会话与安全审计 | `src/AgentHarness.Web` |
| 安全 | 工作区沙箱、命令黑名单、HTTP 主机限制、可选 Bearer Token、调试/配置接口开关、CORS 白名单 | 见架构文档 |
| 自测 | 109 条离线链路（含菜单/RBAC/改密、代码种子/分层/force/校验、npx MCP 种子/占位符、模型 Provider/插件加载/技能文件浏览、数据库建表/CRUD/事务/会话恢复、Ollama 配置归一化），无需密钥 | `src/AgentHarness.Cli/SelfTestRunner.cs` |

## 2. 快速开始

环境要求：.NET SDK 11.0+（仓库在 11.0.101 上验证）；前端构建需要 Node.js 20+，npm 或 pnpm 10+（仓库已配置 esbuild 构建许可）。安装与验证见 [docs/runtime-environment.md](docs/runtime-environment.md)。

```bash
# 0) 切换到 .NET 11 SDK（本项目安装在 .dotnet11；系统级安装可跳过）
export DOTNET_ROOT=/workspace/.dotnet11
export PATH="$DOTNET_ROOT:$PATH"
dotnet --version   # 11.0.101

# 1) 构建后端 + 前端（前端产物输出到 Web/wwwroot）
dotnet build AgentHarness.sln
cd frontend && npm install && npm run build && cd ..
#    pnpm 用户：cd frontend && pnpm install && pnpm run build

# 2) 离线体验（不需要密钥）
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli

# 3) 离线自测（64 项）
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli -- --self-test

# 4) 查看配置解析结果 / 智能体档案
dotnet run --project src/AgentHarness.Cli -- --print-config
dotnet run --project src/AgentHarness.Cli -- --list-agents

# 5) 评测套件
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli -- --eval evals/smoke.json

# 6) 接入真实模型（示例：OpenAI）
export HARNESS_MODEL_PROVIDER=openai
export HARNESS_MODEL=gpt-4o-mini
export HARNESS_BASE_URL=https://api.openai.com/v1
export HARNESS_API_KEY=sk-***          # 只放在环境变量里
dotnet run --project src/AgentHarness.Cli

# 7) Ollama（本地，无需 API Key）
ollama serve                              # 默认 127.0.0.1:11434
ollama pull llama3.2
HARNESS_MODEL_PROVIDER=ollama \
  HARNESS_MODEL=llama3.2 \
  dotnet run --project src/AgentHarness.Cli -- --prompt "你好"

# 连接远程 Ollama（地址可写主机:端口，会自动补 http:// 与 /v1）
HARNESS_MODEL_PROVIDER=ollama \
  HARNESS_MODEL=qwen2.5:7b \
  HARNESS_OLLAMA_BASE_URL=192.168.1.20:11434 \
  dotnet run --project src/AgentHarness.Cli -- --prompt "你好"

# 8) 单轮 / 指定档案
dotnet run --project src/AgentHarness.Cli -- --agent researcher --prompt "盘点工作区"

# 9) Web 控制台（默认 http://localhost:5170/，直接托管已构建前端）
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Web

# 9.1) 前端开发态（Vite 5173，/api 代理到 5170；浏览器只访问 http://localhost:5173）
cd frontend && npm run dev
#      pnpm 用户：pnpm run dev
#     后端不在 5170 时用 HARNESS_API_TARGET 覆盖代理目标（必须是进程环境变量，不读 frontend/.env）
HARNESS_API_TARGET=http://127.0.0.1:5180 npm run dev
```

> 开发态代理默认指向 `http://127.0.0.1:5170`，不要改回 `localhost`：Windows 会先解析成 `::1`，Node 双栈重试失败时报 `AggregateError [ECONNREFUSED]`（`internalConnectMultiple`）并可能中断 dev server。后端未启动时代理返回带 `BACKEND_UNREACHABLE` 的 502 JSON、终端只提示一条“请先启动 dotnet run --project src/AgentHarness.Web”，Vite 进程保持存活；后端起来后无需重启 Vite 即自动恢复。

> 若 `pnpm install` 报 `ERR_PNPM_IGNORED_BUILDS: esbuild`：仓库已通过 `frontend/pnpm-workspace.yaml` 同时配置 pnpm 10/11 的 `onlyBuiltDependencies` 与 pnpm 12+ 的 `allowBuilds`；仍失败时执行 `corepack enable` 升级 pnpm，或运行 `pnpm approve-builds` 勾选 `esbuild`。详见 [docs/frontend-backend.md](docs/frontend-backend.md) 5.8。

> MCP 示例服务器编译产物位于 `mcp-servers/AgentHarness.DemoMcpServer/bin/<Configuration>/net11.0/`，配置中的相对 `.dll` 会自动解析为最新构建。

## 3. 配置概览

配置文件位于 `src/AgentHarness.Web/appsettings.json`（环境覆盖文件同目录）；CLI 通过仓库根自动定位，发布时从输出目录回退读取，`--config` / `HARNESS_CONFIG` 可显式覆盖。

配置分四层：全局能力层（`models` / `tools` / `skills` / `mcpServers` / `database` / 各模块）、智能体档案层（`agents`）、运行期环境变量、数据库配置实体。加载链路为 `appsettings.json → appsettings.{环境}.json → HARNESS_CFG__* / HARNESS_* → 数据库`；其中模型端点（`HARNESS_MODEL_PROVIDER`/`HARNESS_MODEL`/`HARNESS_BASE_URL`）与工具总开关（`HARNESS_ENABLE_SHELL` 等）在数据库之后仍强制生效，便于同一数据库在不同部署环境切换模型服务。完整字段见 [docs/configuration.md](docs/configuration.md)。

```json
{
  "model": { "provider": "openai", "model": "gpt-4o-mini", "baseUrl": "https://api.openai.com/v1" },
  "models": {
    "fast": { "provider": "openai", "model": "gpt-4o-mini" },
    "ollama": { "provider": "ollama", "model": "llama3.2", "baseUrl": "http://localhost:11434/v1" }
  },
  "agent": { "name": "HarnessAgent", "mode": "execute", "enableTodo": true },
  "defaultAgent": "default",
  "agents": {
    "researcher": {
      "name": "只读研究员",
      "model": "default",
      "tools": { "excludeCategories": ["shell"], "exclude": ["write_file"] },
      "skills": { "include": ["workspace-*"] },
      "enableMemory": false
    }
  },
  "tools": {
    "file": { "enabled": true, "enableWrite": true, "enableDelete": true },
    "shell": { "enabled": false, "allowedCommands": [] },
    "http": { "enabled": true, "allowedHosts": [] },
    "time": { "enabled": true, "defaultTimezone": "Asia/Shanghai" }
  },
  "skills": { "sources": [{ "type": "directory", "path": "skills" }], "inline": [] },
  "database": { "enabled": true, "provider": "sqlite", "connectionString": "Data Source=.harness/harness.db" },
  "sessions": { "store": "database", "checkpointEachStep": true },
  "approval": { "mode": "readonly", "rules": [], "persistRules": true },
  "compaction": { "enabled": true, "strategy": "sliding", "tokenBudget": 48000 },
  "messageInjection": { "enabled": true, "maxQueuedMessages": 8 },
  "loopAgent": { "enabled": false, "maxAttempts": 2 },
  "mcpServers": [
    {
      "name": "demo",
      "transport": "stdio",
      "command": "dotnet",
      "args": ["mcp-servers/AgentHarness.DemoMcpServer/bin/Debug/net11.0/AgentHarness.DemoMcpServer.dll"],
      "exposeResourcesAsTools": true,
      "exposePromptsAsTools": true
    }
  ]
}
```

### 模型环境变量（唯一密钥入口）

| 变量 | 说明 | 默认 |
| --- | --- | --- |
| `HARNESS_MODEL_PROVIDER` | `openai` / `azure-openai` / `deepseek` / `openai-compatible` / `mock` | 配置文件值 |
| `HARNESS_MODEL` | 模型名或 Azure 部署名 | `gpt-4o-mini` |
| `HARNESS_BASE_URL` | OpenAI 兼容端点 | `https://api.openai.com/v1` |
| `HARNESS_API_KEY` | 密钥（也可用 `OPENAI_API_KEY` / `DEEPSEEK_API_KEY` / `AZURE_OPENAI_API_KEY` 回退） | 无 |
| `HARNESS_API_VERSION` | Azure OpenAI `api-version` | `2024-10-21` |

其它运行参数（迭代上限、审批模式、压缩策略、Web 端口、Bearer Token 等）见 [docs/configuration.md](docs/configuration.md#15-其它环境变量)。

## 4. CLI 命令

| 命令 | 作用 |
| --- | --- |
| `/help` | 命令帮助 |
| `/tools` | 列出工具，标记哪些需要审批 |
| `/skills`、`/skill <name>` | 技能列表 / 查看技能正文 |
| `/mcp` | 查看 MCP 服务器、工具、资源、提示词 |
| `/mcp-call <server> <tool> [json]` | 直接调用 MCP 工具 |
| `/todos` | 查看当前会话待办 |
| `/agents` | 查看所有智能体档案 |
| `/rules` | 查看审批规则 |
| `/memory` | 查看会话记忆文件 |
| `/session list\|save\|load\|delete` | 会话管理 |
| `/new` | 新建会话 |
| `/approvals readonly\|all\|deny` | 切换审批模式 |
| `/verbose`、`/config`、`/clear`、`/exit` | 详细模式 / 生效配置 / 清屏 / 退出 |

启动参数：`--config`、`--agent`、`--prompt`、`--session`、`--eval`、`--self-test`、`--list-agents`、`--print-config`、`--yes`、`--verbose`。

## 5. 一次请求的流转

```
用户输入
  └─ ChatClientAgent.PrepareAsync
       ├─ 取会话历史 + 本次输入（输入立即写入历史，支持崩溃恢复）
       ├─ 应用档案初始模式（plan/execute）
       ├─ 依次调用 AIContextProvider.InvokingAsync
       │    ├─ TodoProvider        → 待办指令 + todos_* 工具 + 当前清单
       │    ├─ FileMemoryProvider  → 记忆说明 + memory_* 工具 + 已有文件
       │    └─ AgentSkillsProvider → 技能清单 + load/read/run 技能工具
       └─ 合并指令、消息、工具 → 应用档案工具白/黑名单 → 去重
  └─ 循环（≤ MaxIterations）
       ├─ 运行中消息注入（可选）
       ├─ IChatClient（重试 → 日志 → 遥测 → OpenAI 兼容实现）
       ├─ 有工具调用？→ ToolInvoker
       │    ├─ 审批（规则 → 模式 → 交互）
       │    ├─ 超时 + 异常转错误结果 + 结果截断
       │    └─ 结果回填，触发检查点
       └─ 无工具调用 → 结束
  └─ CompleteRunAsync
       ├─ 历史压缩（滑窗 / 摘要 / 工具结果）
       ├─ AIContextProvider.InvokedAsync
       ├─ 最终检查点
       └─ 事件：RunCompleted（迭代数 / 工具数 / token / 耗时）
```

## 6. 项目结构

```
AgentHarness.sln
frontend/                            # Vue 3 + TypeScript + Vite + Element Plus 独立工程
  src/App.vue                        #   控制台：会话、SSE、工具卡片、审批、插话
  src/components/ConfigCenter.vue    #   配置中心：智能体/工具/MCP/技能 CRUD
  vite.config.ts                     #   开发代理 + 构建到 Web/wwwroot
evals/smoke.json                     # 离线评测套件
docs/
  architecture.md                    # 完整系统架构
  frontend-backend.md                # 前后端分层、接口与数据库契约
  configuration.md                   # 配置字段参考
  agent-framework-analysis.md        # agent-framework 源码分析与对照
  test-report.md                     # 测试记录（数据库、Ollama、Vue 重构）
skills/workspace-inspector/          # 示例技能：SKILL.md + references + scripts
mcp-servers/AgentHarness.DemoMcpServer/   # 示例 MCP 服务器（工具/资源/提示词）
src/
  AgentHarness.Abstractions/         # 契约层
  AgentHarness.Core/                 # 运行时实现
    Agent/                           #   ChatClientAgent、HarnessAgentFactory、Compaction、LoopAgent
    ChatClients/                     #   OpenAI 兼容、Mock、重试/日志/遥测
    Tools/                           #   ToolInvoker、文件/命令/HTTP/时间
    Providers/                       #   Todo、AgentMode、FileMemory
    Skills/                          #   技能发现、渐进披露、脚本
    Mcp/                             #   stdio / HTTP 客户端与工具适配
    Sessions/                        #   会话接口 + 文件/内存存储（数据库实现见 Data）
    Diagnostics/                     #   日志、事件、JSONL 审计
  AgentHarness.Data/                 # SqlSugar 实体、仓储、建表/seed、数据库会话与审批规则
  AgentHarness.Hosting/              # 配置、校验、档案解析、数据库覆盖、运行时装配
  AgentHarness.Cli/                  # REPL、自测、评测、配置诊断
  AgentHarness.Web/                  # SSE API + 管理 API + 静态托管
    appsettings.json                 #   非敏感配置（不含密钥，唯一权威来源）
    wwwroot/                         #   前端构建产物（Vite 生成）
src/AgentHarness.Hosting/Seed/Seeds/     # 代码种子：菜单/角色/管理员/模型/智能体/工具/MCP/技能/审批规则
workspace/                           # 文件工具沙箱
```

## 7. Web 控制台

前端技术栈：Vue 3 + TypeScript + Vite + Element Plus，独立工程位于 `frontend/`。

```bash
# 生产态：先构建前端，再启动后端（只需 dotnet run）
cd frontend && npm install && npm run build && cd ..
# pnpm 用户：cd frontend && pnpm install && pnpm run build && cd ..
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Web
# 浏览器打开 http://localhost:5170/

# 开发态：后端 5170 + Vite 5173（/api 自动代理，浏览器只开 5173）
dotnet run --project src/AgentHarness.Web
cd frontend && npm run dev   # http://localhost:5173（pnpm：pnpm run dev）
# 后端换端口：HARNESS_API_TARGET=http://localhost:5180 npm run dev（详见 docs/frontend-backend.md 5.2）
```

界面能力：

- **智能体切换**：顶部下拉选择档案，工具/技能/MCP 面板即时刷新。
- **流式对话**：SSE 增量渲染；支持停止本轮运行。
- **过程可见**：工具调用卡片（名称、类别、参数、结果、耗时、错误态），MCP 与技能工具分类展示。
- **审批交互**：允许 / 拒绝 / 本会话全部允许 / **总是允许此工具**（写入持久规则），带超时自动拒绝。
- **运行中插话**：运行期间可向会话队列插入消息，Agent 下一轮模型调用前消费。
- **会话管理**：新建、切换、重命名、删除；历史恢复后按时间线展示。
- **配置中心**：顶栏“配置中心”按钮打开列表弹窗，四个标签页管理智能体 / 工具 / MCP / 技能，带搜索、刷新、启停、删除与空/加载态；新增/编辑使用右侧分区表单抽屉（01–04 分组、字段提示、逐字段校验、窄屏单列），保存后热重载运行时；顶部显示数据库/schema 信息。
- **能力概览**：侧栏显示当前档案的工具、技能、MCP 数量与标签。
- **离线演示**：提示“帮我写个文件”即可走完 工具调用 → 审批 → 执行 → 结果回填。

主要 API 见 [docs/frontend-backend.md](docs/frontend-backend.md)。

## 8. 安全模型

- **审批**：`write_file` / `create_directory` / `delete_file` / `run_command` / `run_skill_script` / `http_get` / 可配置的 MCP 工具都标记 `RequiresApproval`；规则优先，其次审批模式；plan 模式运行时拦截副作用工具。
- **审批规则**：支持工具名/类别通配，拒绝优先；数据库启用时写入 `ah_approval_rules`，否则写入 `.harness/approval-rules.json`。
- **路径沙箱**：文件、记忆、技能资源统一 `Path.GetFullPath` 校验，拒绝逃逸。
- **命令执行**：默认关闭；开启后有黑名单、允许命令前缀、审批、超时、输出截断。
- **网络**：HTTP 工具可限制允许主机、响应大小与超时。
- **密钥**：只从环境变量读取，配置/日志/API 均不包含。
- **Web**：可选 `HARNESS_WEB_TOKEN` Bearer 鉴权；可关闭配置诊断与 MCP 调试接口；CORS 白名单。
- **审计**：运行事件写入 `.harness/journal.jsonl`，会话默认写入 SQLite `ah_sessions`（`store=file` 时写入 `.harness/sessions/*.json`）。

> 默认监听 `0.0.0.0:5170`。公网部署请启用 `HARNESS_WEB_TOKEN`、关闭调试接口，并置于反向代理/容器之后。

## 9. 扩展点

1. **加工具**：实现 `IToolPlugin` 并注册到 `ToolPluginRegistry`，或用 `AIFunctionFactory.Create(...)` 包装后加入 `HarnessOptions.ExtraTools`。
2. **加上下文能力**：继承 `AIContextProvider`，实现 `InvokingAsync` / `InvokedAsync`，状态写入 `session.StateBag`。
3. **加模型提供方**：实现 `IModelProviderFactory` 并注册到 `ModelProviderRegistry`，模型档案即可写 `provider: "<name>"`。
4. **加 MCP 服务器**：在 `mcpServers` 增加 stdio 或 http 配置；自定义传输实现 `IMcpTransportFactory`。
5. **加技能**：新建 `skills/<name>/SKILL.md`，或在 `skills.inline` 直接声明；自定义来源实现 `ISkillSource`。
6. **加智能体档案**：在 `agents` 下新增档案并绑定模型档案、设置工具/技能/MCP 覆盖，无需改代码。
7. **加压缩策略**：实现 `ICompactionStrategy`，扩展 `CompactionStrategies.Create`。
8. **打包插件**：实现 `IHarnessPlugin`，把程序集放入 `plugins/` 或配置 `plugins.assemblies`；完整契约见 [docs/plugin-architecture.md](docs/plugin-architecture.md)。

## 10. 验证

```bash
dotnet build AgentHarness.sln
dotnet build AgentHarness.sln -c Release
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli -- --self-test
HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli -- --eval evals/smoke.json
```

测试结果（64 项自测、5 项评测、36 项本轮 API/隔离/技能浏览、9 项 Ollama 链路、14 项 Vue 重构/托管、9 项配置中心视觉/交互、12 项技能导入/隔离验证）见 [docs/test-report.md](docs/test-report.md)。

## 11. 已知限制

- 真实模型调用需要用户自备密钥；未提供时使用规则驱动的 Mock，仅用于链路验证。Ollama 是例外：本地默认免密钥，可直接连接。
- 本环境未安装真实 Ollama，Ollama 链路通过兼容的本地模拟服务验证；真实接入条件见 [docs/configuration.md](docs/configuration.md) 的“Ollama（本地或远程）”一节。
- 仅内置 OpenAI Chat Completions 兼容协议；Anthropic / Foundry 等可通过 `IModelProviderFactory` 插件扩展。
- 未实现 `BackgroundAgentsProvider`、工作流/声明式 Agent、MCP 技能源与类技能；Prompt Cache 因请求体无缓存字段而不适用；OTLP/HTTP 导出已实现。
- MCP 服务器发起的 sampling / roots 请求返回“不支持”，避免挂起。
- 默认 SQLite 适合单机；MySQL/PostgreSQL 的连接串切换已实现，但本环境没有对应服务器，未做真实连通性验证。
- 配置热重载会拒绝在有会话运行时执行，避免中断正在进行的工具调用。
- 默认 SQLite 适合单机；多实例部署需切换 MySQL/PostgreSQL 并自行处理会话并发（未实现分布式锁）。
- Web 控制台已接入多用户登录与 RBAC（菜单/按钮/接口同源权限码、刷新令牌、登录会话、失败锁定、安全审计）；`HARNESS_WEB_TOKEN` 仅作为 CI 自动化超级令牌。

## 12. 版本管理

- 仓库忽略 `bin/`、`obj/`、`node_modules/`、`.harness/`、`*.db`、构建产物与密钥文件。
- 提交信息采用 Conventional Commits；每次任务结束时提交一条对应改动。
- 代码与文档改动提交后推送到 Gitee `gitee/main`（`https://gitee.com/namelhp/agent-harness`），新 tag 一并推送；凭据不写入仓库。
- 源码包 `AgentHarness-src.zip` 包含 `.git`，解压后可直接查看提交历史、分支与标签。
- 详细规范见 [docs/git-workflow.md](docs/git-workflow.md)。
