# 前后端分层与接口说明

本文说明 AgentHarness 的职责边界、数据流与接口契约。实现以 `.NET 11` 为运行时，后端 ASP.NET Core（Minimal API + SSE + 静态托管），前端为独立的 **Vue 3 + TypeScript + Vite + Element Plus** 工程。

## 1. 职责边界

| 层 | 代码位置 | 负责 | 不负责 |
| --- | --- | --- | --- |
| 前端工程 | `frontend/`（构建到 `src/AgentHarness.Web/wwwroot`） | 会话列表、流式对话渲染、工具/MCP/技能过程展示、审批弹窗、配置中心表单与客户端校验 | 不直接访问数据库；不拼装 Agent；不保存业务配置（只缓存选中的会话/智能体 ID） |
| Web 宿主 | `src/AgentHarness.Web/*.cs` | HTTP 契约、SSE 编码、请求校验、鉴权、错误映射、配置 CRUD 路由、静态文件与 SPA 回退 | 不实现 Agent 循环、不直接写 SQL（通过仓储）；不内嵌前端源码 |
| 配置与装配 | `src/AgentHarness.Hosting` | appsettings 加载/合并、配置校验、档案合并、数据库配置 seed/覆盖、运行时装配 | 不处理 HTTP，不做页面渲染 |
| 数据访问 | `src/AgentHarness.Data` | SqlSugar 实体、CodeFirst 建表、仓储、事务、会话/审批规则/配置实体持久化 | 不引用 ASP.NET Core，不包含业务规则 |
| 运行时核心 | `src/AgentHarness.Core` | 模型客户端、Agent 循环、工具、技能、MCP、压缩、提供器、会话序列化 | 不读 appsettings，不感知 Web |
| 抽象契约 | `src/AgentHarness.Abstractions` | `AIAgent`、`AgentSession`、`AITool`、审批策略、事件、存储接口 | 不依赖上层 |
| CLI 宿主 | `src/AgentHarness.Cli` | REPL/单轮、离线自测、评测、配置诊断 | 不提供 Web API |

依赖方向固定为：

```
Abstractions ← Core ← Data ← Hosting ← Web / Cli
```

`Data` 只依赖 `Core`（复用 `AgentSessionSerializer` 与 `IAgentSessionStore`）；`Hosting` 依赖 `Core + Data`，是唯一同时理解 appsettings 与数据库配置的层。

## 2. 配置加载与生效链路

```
src/AgentHarness.Web/appsettings.json
  → appsettings.{HARNESS_ENVIRONMENT|ASPNETCORE_ENVIRONMENT}.json（同目录，可选，深度合并）
  → HARNESS_CFG__* 通用环境变量（如 HARNESS_CFG__Web__Port=5180）
  → HARNESS_* 兼容环境变量（模型、端口、开关等）
  → 相对路径解析（仓库根为基准）
  → SqlSugar 建库建表
  → 首次 seed：把 appsettings 中的智能体/工具/MCP/技能/审批规则写入数据库
  → 数据库覆盖：之后以数据库中的可编辑配置为准
  → ConfigValidator 最终校验
  → AgentProfileResolver → HarnessRuntimeBuilder → HarnessRuntime
```

优先级从低到高：

1. 代码内默认值；
2. `appsettings.json`；
3. `appsettings.{环境}.json`；
4. 环境变量（`HARNESS_CFG__*` 最高，兼容变量次之）；
5. 数据库中的配置实体（智能体/工具/MCP/技能；首次由 appsettings seed）。

说明：

- 密钥不进入 appsettings，也不进入数据库；只从环境变量读取（`HARNESS_API_KEY` 等）。
- `database.enabled=false` 时跳过数据库，会话回退文件存储，审批规则回退规则文件。
- 配置写入数据库后，管理 API 会尝试**热重载**运行时；若存在运行中的会话则返回 `applied=false`，配置已保存，重启或空闲后生效。

## 3. 数据库结构

默认 SQLite：`.harness/harness.db`（相对仓库根）。连接串可切换 MySQL / PostgreSQL / SQL Server / Oracle。

| 表 | 实体 | 关键列 | 用途 |
| --- | --- | --- | --- |
| `ah_agents` | `AgentConfigEntity` | `Id` PK、`Name`、`Model`、`Instructions`、`Mode`、上限字段、`ToolsJson`、`SkillsJson`、`McpServersJson`、`Enabled`、`IsDefault` | 智能体档案 |
| `ah_models` | `ModelConfigEntity` | `Name` PK、`Provider`、`Model`、`BaseUrl`、`ApiVersion`、`ApiKeyEnv`、`ExtraHeadersJson`、`Enabled`、`IsDefault` | 模型档案（仅保存密钥环境变量名） |
| `ah_tools` | `ToolConfigEntity` | `Name` PK、`Kind(module/tool)`、`Category`、`Enabled`、`SettingsJson` | 工具模块参数 / 按工具名开关 |
| `ah_mcp_servers` | `McpServerConfigEntity` | `Name` PK、`Transport`、`Command/ArgsJson/Url/HeadersJson`、`Enabled`、`ToolAllowJson/ToolDenyJson` | MCP 服务器 |
| `ah_skills` | `SkillConfigEntity` | `Name` PK、`Kind(directory/inline)`、`Path`、`Body`、`Enabled` | 技能目录来源 / 内联技能 |
| `ah_sessions` | `SessionEntity` | `SessionId` PK、`Title`、`MessageCount`、`TokenEstimate`、`PayloadJson` | 会话（完整历史 + 状态） |
| `ah_approval_rules` | `ApprovalRuleEntity` | `Id` 自增、`ToolPattern`、`Category`、`Decision` | “总是允许/拒绝”规则 |
| `ah_meta` | `MetaEntity` | `Key` PK、`Value` | schema 版本、seed 标记 |

seed 标记（`seed.agents` / `seed.models` / `seed.tools` / `seed.mcp` / `seed.skills` / `seed.approvalRules`）保证：首次启动导入 appsettings；之后即使表被清空也不会被 appsettings 意外覆盖回去。

## 4. 后端 API

统一约定：

- 除 `/api/health` 外，设置 `HARNESS_WEB_TOKEN` 后所有 `/api/*` 需要 `Authorization: Bearer <token>` 或 `X-Harness-Token`。
- 请求/响应均为 JSON（UTF-8）；SSE 接口返回 `text/event-stream`。
- 错误响应：`{ "error": "中文说明" }`；管理 API 校验失败附带 `fields: string[]`。
- `400` 参数/校验错误，`401` 未授权，`404` 不存在，`409` 冲突（重复/运行中），`500` 服务器错误。

### 4.1 运行期接口

| 方法 | 路径 | 请求 | 响应 | 说明 |
| --- | --- | --- | --- | --- |
| GET | `/api/health` | — | `{status,time,provider,model,mock,approvalMode,profiles,database}` | 健康检查，不需要鉴权 |
| GET | `/api/agents` | — | `{defaultAgent,agents[]}` | 智能体档案列表 |
| GET | `/api/meta?agent=` | — | `MetaDto`；档案不存在/已禁用时 400 `{error}` | 工具/技能/MCP/审批/档案元数据；技能系统工具带 `isSystem=true`；与 `/api/chat` 一致，不再对无效档案静默回退默认档案 |
| PUT | `/api/admin/skills/bindings/{agentId}` | `{mode,names,enableScripts?}` | `MutationResult` | 技能页直接维护“该智能体启用哪些技能”；`mode` 为 `inherit/all/selected/off`；RBAC 复用 `skills.edit` |
| GET | `/api/config?agent=` | — | 生效配置 + 能力诊断 | 可由 `web.enableConfigApi=false` 关闭 |
| GET | `/api/sessions` | — | `SessionListItemDto[]` | 会话列表（数据库或文件） |
| POST | `/api/sessions` | — | `SessionDetailDto` | 新建会话 |
| GET | `/api/sessions/{id}` | — | `SessionDetailDto` | 会话详情（时间线） |
| PATCH | `/api/sessions/{id}` | `{title}` | `SessionDetailDto` | 重命名（1-80 字符） |
| DELETE | `/api/sessions/{id}` | — | `{deleted}` | 运行中拒绝删除（409） |
| POST | `/api/sessions/{id}/inject` | `{message}` | `{queued}` | 运行中插话；未运行返回 409 |
| POST | `/api/chat` | `{sessionId?,message,agent?}` | SSE | 流式对话；事件见 4.4 |
| GET | `/api/approvals` | — | `PendingApprovalDto[]` | 待审批调用 |
| POST | `/api/approvals/{callId}` | `{approved,scope}` | `{accepted,remembered}` | `scope=once/session/always` |
| POST | `/api/approval-mode` | `{mode}` | `{mode}` | `readonly/all/deny` |
| GET | `/api/approval-rules` | — | `{rules,storage,path}` | 规则列表；`storage=database/file` |
| POST | `/api/approval-rules` | `{tool?,category?,decision}` | `{added,storage}` | 至少提供 tool 或 category |
| DELETE | `/api/approval-rules?tool=&category=&decision=` | — | `{removed}` | 未命中返回 404 |
| GET | `/api/skills/{name}?agent=` | — | `SkillDetailDto` | 技能正文/资源/脚本 |
| GET | `/api/skills/{name}/tree?agent=` | — | `SkillFileNode` | 技能目录文件树（目录/文件、大小、截断标记） |
| GET | `/api/skills/{name}/file?path=&agent=` | — | `SkillFileContent` | 单文件预览（语言、二进制、截断）；路径越界返回 400 |
| POST | `/api/mcp/{server}/call` | `{tool,arguments}` | `{ok,text}` | 需 `web.enableMcpDebugApi=true` |
| POST | `/api/mcp/{server}/resource` | `{uri}` | `{ok,text}` | 同上 |
| POST | `/api/mcp/{server}/prompt` | `{name,arguments}` | `{ok,text}` | 同上 |

### 4.2 配置管理接口

所有管理接口在 `database.enabled=false` 时返回 400（只读），GET 返回 `{enabled:false}`。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/admin/agents` | `{enabled,defaultAgent,profiles,agents[]}` |
| POST | `/api/admin/agents` | 创建智能体（`id` 必填，1-64，字母/数字/`_`/`-`） |
| PUT | `/api/admin/agents/{id}` | 更新（ID 不可改） |
| DELETE | `/api/admin/agents/{id}` | 删除；默认智能体不可删，至少保留一个启用档案 |
| POST | `/api/admin/agents/{id}/default` | 切换默认档案 |
| GET | `/api/admin/models` | `{enabled,providers[],models[]}`；含 `hasCredentials` / `keySource`、`hasApiKey` / `apiKeyMasked`（只回显掩码）与 `supportsVision` |
| POST | `/api/admin/models` | 创建模型档案；云端厂商必须能解析到 `apiKey` 或 `apiKeyEnv`，Ollama/Mock 可无密钥；`apiKey` 加密落库 |
| PUT | `/api/admin/models/{name}` | 更新；`apiKey` 留空保留原密文，`clearApiKey=true` 显式清除；默认档案不可禁用或取消默认 |
| POST | `/api/admin/models/test` | 保存前测试连接（可用草稿中的新 Key），不写数据库 |
| POST | `/api/admin/models/{name}/test` | 已保存档案测试连接（解密库内密文） |
| DELETE | `/api/admin/models/{name}` | 被智能体引用或最后一个启用档案时拒绝 |
| POST | `/api/admin/models/{name}/default` | 切换默认模型 |
| GET | `/api/admin/plugins` | 插件、模型 Provider、工具插件、MCP 传输、技能来源的注册与发现结果 |
| GET | `/api/admin/tools` | `{enabled,modules,tools[]}` |
| POST | `/api/admin/tools` | `kind=module` 仅允许 file/shell/http/time/todo；`kind=tool` 支持 `*` 通配 |
| PUT | `/api/admin/tools/{name}` | 更新开关/参数 |
| DELETE | `/api/admin/tools/{name}` | 内置模块不可删，只能禁用 |
| GET | `/api/admin/mcp-servers` | `{enabled,running,servers[]}`；每项含 `status/toolCount/lastError/lastConnectedAt/reconnectAttempts/source` |
| POST | `/api/admin/mcp-servers` | stdio 需要 command；http 需要合法 URL；敏感 env/headers 加密落库 |
| PUT | `/api/admin/mcp-servers/{name}` | 更新；`******` 占位符保留原密文 |
| DELETE | `/api/admin/mcp-servers/{name}` | 自动从数据库智能体解除绑定并删除；内置服务器只能停用（400） |
| POST | `/api/admin/mcp-servers/{name}/toggle` | 启停并热重载；停用立即释放进程与工具 |
| POST | `/api/admin/mcp-servers/{name}/debug` | 测试已保存配置（不落库、不改变运行连接） |
| POST | `/api/admin/mcp-servers/test` | 测试表单草稿（保存前）；命令/参数/cwd/超时校验 |
| POST | `/api/admin/mcp-servers/import/preview` | 解析 `mcpServers` JSON，逐项返回 `create/conflict/invalid` 与错误，敏感值掩码 |
| POST | `/api/admin/mcp-servers/import` | 确认导入，`mode=skip|overwrite`；成功后热重载 |
| GET | `/api/admin/skills` | `{enabled,skills[]}`；目录来源附带 `resolvedSkills` |
| POST | `/api/admin/skills` | `kind=directory` 需要存在的目录；`inline` 需要 body |
| PUT | `/api/admin/skills/{**name}` | 更新 |
| DELETE | `/api/admin/skills/{**name}` | 删除 |
| POST | `/api/admin/skills/import/zip` | multipart 上传 zip（字段 `file`），解压到 `skills/imported/<name>` 并热重载；返回 `{imported,skipped,directory}` |
| POST | `/api/admin/skills/import/git` | 请求体 `{url,path?}`，浅克隆 http/https 仓库并导入其中含 `SKILL.md` 的技能 |
| GET | `/api/dicts` | 登录可读：`{version,types[]}`，仅启用类型与启用项 |
| GET | `/api/dicts/{code}` | 登录可读：`{dict,tree}`，tree 为按 `ParentValue` 组装的层级结构 |
| GET | `/api/admin/dicts/types` | 分页 `{enabled,types[],total,page,pageSize,cache}`；支持 `keyword` |
| POST/PUT/DELETE | `/api/admin/dicts/types[/{code}]` | 类型增删改；系统内置类型不可删除 |
| POST | `/api/admin/dicts/types/{code}/toggle` | 启停类型并失效缓存 |
| GET | `/api/admin/dicts/items` | 分页 `{items[],total}`；支持 `typeCode/keyword` |
| POST/PUT/DELETE | `/api/admin/dicts/items[/{id}]` | 字典项增删改；服务端计算 `level/path`，系统内置项不可删除 |
| POST | `/api/admin/dicts/items/{id}/toggle` | 启停字典项并失效缓存 |
| GET | `/api/system/params` | 登录可读：`{version,items[]}`，仅 `isPublic` 且非 secret |
| GET | `/api/system/params/{key}` | 登录可读：单个公开参数 |
| GET | `/api/admin/sys-params` | 分页 `{items[],total,groups[],valueTypes[],cache}`；secret 值固定 `******` |
| POST/PUT/DELETE | `/api/admin/sys-params[/{key}]` | 参数增删改；secret 加密落库，`isEditable=false` 拒绝修改，内置项拒绝删除 |
| GET | `/api/admin/database` | `{enabled,provider,connection(脱敏),isSqlite,path,schemaVersion,tables[],warning}` |
| POST | `/api/admin/database/transaction-probe` | `{rolledBack,committed,rowsAfterRollback,rowsAfterCommit}` |
| POST | `/api/admin/database/reseed` | 兼容别名：补齐缺失种子（需 confirm=true） |
| POST | `/api/admin/reload` | 重新读取 appsettings + 数据库并热重载运行时 |

写操作统一返回：

```json
{
  "ok": true,
  "saved": true,
  "applied": true,
  "message": "智能体已更新",
  "entity": { }
}
```

`applied=false` 表示已落库但运行期未应用（通常是有会话正在运行，或 MCP 连接失败）；`message` 会给出原因。

### 4.3 智能体请求字段

```json
{
  "id": "researcher",
  "name": "只读研究员",
  "description": "只做调查与总结",
  "model": "default",
  "instructions": "你是只读研究员……",
  "mode": "execute",
  "maxIterations": 12,
  "maxToolCalls": 40,
  "maxToolResultChars": 32000,
  "toolTimeoutSeconds": 120,
  "temperature": 0.3,
  "maxOutputTokens": null,
  "compactionTokenBudget": 48000,
  "enableAgentMode": true,
  "enableTodo": true,
  "enableMemory": true,
  "enableSkills": true,
  "enableCompaction": true,
  "tools": { "include": ["read_file"], "exclude": ["write_file"], "excludeCategories": ["shell"] },
  "skills": { "include": [], "exclude": [], "additionalPaths": [], "enableScripts": true },
  "mcpServers": ["demo"],
  "enabled": true,
  "isDefault": false
}
```

校验规则（服务端，客户端同步提示）：ID 模式、名称非空 ≤128、model 必须存在于 `models` 或 `default`、mode ∈ `execute/plan`、迭代 1-100、工具调用 1-1000、工具结果 1000-10000000、温度 0-2、压缩预算 ≥1000、MCP 引用必须存在。

### 4.4 SSE 事件

`run_start`、`model_request`、`delta`、`reasoning_delta`、`tool_start`、`tool_end`、`approval_required`、`approval_decided`、`message_injected`、`compaction`、`warning`、`done`、`error`、`cancelled`。

`reasoning_delta` 载荷为 `{"text":"…"}`，与 `delta`（正文）分开推送；`agent.showReasoning=false` 时后端不产生该事件（会话历史仍保留思考内容）。前端遇到 `reasoning_delta` 时进入同一个助手气泡的「思考过程」折叠区，遇到 `delta` 时写正文，因此顺序天然是“先思考、后回答”。

前端用 `fetch` + `ReadableStream` 解析（`EventSource` 不支持 POST），逐帧按空行切分，按 `event:` 分发。

### 4.5 `/api/chat` 多模态字段

```json
{ "sessionId": "abc123", "message": "这张图里有什么？", "agent": "default",
  "images": [ { "url": "data:image/png;base64,...", "mediaType": "image/png", "name": "a.png" } ] }
```

- `images` 可省略；`message` 与 `images` 至少一个非空。
- 校验失败返回 400 `{ error }`，前端直接提示（`ApiError`）。
- 会话详情 `GET /api/sessions/{id}` 的时间线条目新增 `reasoning` 与 `images[]`（`{url,name,mediaType,sizeBytes}`），历史恢复直接渲染缩略图。
- `GET /api/meta` 新增 `showReasoning` 与 `multimodal`（`enabled` / `maxImagesPerMessage` / `maxImageBytes` / `maxTotalImageBytes` / `allowedMimeTypes` / `allowRemoteUrls` / `visionSupported`），前端据此显示图片入口与限制提示。

## 5. 前端工程

### 5.1 技术栈与目录

- Vue 3（`<script setup lang="ts">`）+ TypeScript + Vite 6 + Element Plus。
- 独立工程目录 `frontend/`，不参与 .NET 编译；生产构建输出到 `src/AgentHarness.Web/wwwroot`，由 ASP.NET Core 静态托管。

| 路径 | 职责 |
| --- | --- |
| `frontend/src/App.vue` | 控制台主界面：智能体/审批模式切换、会话侧栏、时间线、SSE 消费、运行中插话、审批弹窗、思考折叠区、图片选择/粘贴/预览 |
| `frontend/src/components/ToolCard.vue` | 工具调用卡片（参数/结果折叠、类别、耗时、错误态） |
| `frontend/src/components/ConfigCenter.vue` | 配置中心：列表弹窗（搜索/刷新/新增/启停/删除）+ 分区表单抽屉（智能体、模型、工具、MCP、技能 CRUD 与字段级校验）+ 技能文件浏览弹窗 |
| `frontend/src/api.ts` | 类型化 API 封装与错误映射（`ApiError`、`fields`） |
| `frontend/src/types.ts` | 与后端 DTO 对齐的 TypeScript 类型 |
| `frontend/src/styles.css` | 暗色主题、响应式布局 |
| `frontend/vite.config.ts` | 开发端口 5173、`/api` 代理到 5170、构建输出目录 |

状态集中在 `App.vue` 的 Composition API refs 中；组件通过 props/emits 通信，不引入额外状态库。所有服务端文本通过 Vue 插值渲染，默认转义，避免 XSS。

### 5.2 开发态与生产态

**结论：开发态只在浏览器访问 `http://localhost:5173`，接口不要配成 `http://localhost:5170` 绝对地址。** 前端所有请求都写相对路径 `/api/...`，由 Vite 开发服务器代理到后端；把 5170 写死到前端会变成跨源请求，而默认配置下后端不返回 CORS 头，浏览器会拦截。

```bash
# 开发态：两个进程
dotnet run --project src/AgentHarness.Web      # 后端 http://localhost:5170
cd frontend && npm run dev                     # 前端 http://localhost:5173，/api 代理到 5170
# 浏览器只访问 http://localhost:5173

# 生产态：构建一次，之后只需 dotnet run
cd frontend && npm install && npm run build    # 输出到 src/AgentHarness.Web/wwwroot
dotnet run --project src/AgentHarness.Web      # 直接访问 http://localhost:5170（前端与 API 同源）
```

请求链路与配置位置：

| 环节 | 取值 | 位置 |
| --- | --- | --- |
| 开发服务器端口 | `5173`（`strictPort: true`，被占用直接失败，不会静默换端口） | `frontend/vite.config.ts:35-38` |
| 代理规则 | `'/api'` → `process.env.HARNESS_API_TARGET \|\| 'http://127.0.0.1:5170'`，`changeOrigin: true` | `frontend/vite.config.ts:12-57` |
| 代理失败兜底 | 后端不可达时返回 `502` + `{"code":"BACKEND_UNREACHABLE"}`，终端只打印一条启动提示；Vite 不退出 | `frontend/vite.config.ts:17-33` |
| 前端请求基址 | 全部相对路径 `/api/...`，没有 `VITE_API_BASE` / `VITE_API_BASE_URL` 之类的基址变量 | `frontend/src/api.ts`（`refreshAccessToken`、`request`、`requestBlob`） |
| 构建输出 | `../src/AgentHarness.Web/wwwroot`（生产由 ASP.NET Core 静态托管） | `frontend/vite.config.ts:59-62` |
| 后端 CORS | 仅当 `web.allowedOrigins` 非空才注册并启用；默认空数组 → 不下发任何 `Access-Control-Allow-*` 头 | `src/AgentHarness.Web/Program.cs:72-78`、`130-133`；`src/AgentHarness.Web/appsettings.json:322-330` |

浏览器 → `http://localhost:5173` → Vite（`changeOrigin` 改写 Host）→ `http://127.0.0.1:5170/api/*`。对浏览器而言始终是同源，因此开发态既不需要前端 API 基址，也不需要后端 CORS。

#### 为什么代理目标写 127.0.0.1 而不是 localhost

Windows 上 `localhost` 会同时解析出 `::1` 与 `127.0.0.1`，Node 的 `autoSelectFamily` 会并发尝试（`internalConnectMultiple` / `afterConnectMultiple`）。后端未启动或只监听 IPv4 时，两个连接都失败并抛出 `AggregateError [ECONNREFUSED]`，终端只剩一堆栈，dev server 也可能随之中断（`exit code -1073740791`）。固定 `127.0.0.1` 只走单地址连接，既匹配 Kestrel 默认的 `0.0.0.0:5170`，也不会再产生聚合错误。

#### 后端未启动时

- 代理返回 `502` 与 `{"error":"后端未启动或不可达（http://127.0.0.1:5170）…","code":"BACKEND_UNREACHABLE"}`，登录页直接把这句话弹出来，而不是“请求失败（HTTP 502）”。
- 终端打印一次（5 秒内节流）：

  ```text
  [vite] /api 代理失败：http://127.0.0.1:5170 不可达（ECONNREFUSED）
         请先启动后端：dotnet run --project src/AgentHarness.Web
         后端不在该地址时，用进程环境变量 HARNESS_API_TARGET 覆盖。
  ```

- Vite 进程保持存活；后端起来后无需重启前端，下一次请求自动恢复。
- 回归脚本：`python3 scripts/dev_proxy_check.py`（在线/离线/恢复/自定义端口/开发态页签、图标保存、SSE、主题、390 窄屏）。

#### 后端不在 5170 时

代理目标已经支持环境变量覆盖，无需改代码：

```bash
# 后端跑在 5180
HARNESS_API_TARGET=http://127.0.0.1:5180 npm run dev          # Linux / macOS / Git Bash
$env:HARNESS_API_TARGET="http://127.0.0.1:5180"; npm run dev   # Windows PowerShell
set HARNESS_API_TARGET=http://127.0.0.1:5180&& npm run dev     # Windows CMD
```

- 变量名：**`HARNESS_API_TARGET`**，只影响开发态代理，生产构建不读取它。
- 必须是**进程环境变量**（命令行前置、`export`、PowerShell/CMD 赋值）。`vite.config.ts` 读 `process.env`，未使用 Vite 的 `loadEnv`，因此写在 `frontend/.env`、`.env.local` 里的同名变量**不会生效**。
- 后端自身端口由 `web.port`（默认 5170）或 `HARNESS_CFG__WEB__PORT` / `HARNESS_WEB_PORT` 决定，两边要一致。

#### 前端直接跨源请求后端（不使用代理）

当前前端只支持相对 `/api`，没有内置直连模式；若确实要让 5173 直接请求 `http://localhost:5170/api`，需要同时做两件事：

1. 前端补基址能力：在 `frontend/src/api.ts` 里引入 `const API_BASE = import.meta.env.VITE_API_BASE_URL ?? ''`，并让 `request` / `refreshAccessToken` / `requestBlob` 的 `fetch` 都拼 `API_BASE + path`；用 `VITE_API_BASE_URL=http://localhost:5170 npm run dev` 启用，默认空串保持原来的相对路径行为。
2. 后端放行来源：`web.allowedOrigins` 加入 `http://localhost:5173`。

```json
{
  "web": {
    "port": 5170,
    "allowedOrigins": ["http://localhost:5173"]
  }
}
```

或环境变量（数组用 JSON）：`HARNESS_CFG__WEB__ALLOWEDORIGINS='["http://localhost:5173"]'`。改完需重启后端。

约束（`HarnessConfig` 校验，`src/AgentHarness.Hosting/HarnessConfig.cs:1630-1642`）：

- 只接受 `http` / `https` 绝对来源，**不允许 `*`**、路径、查询串或片段；非法值直接让配置校验失败。
- 只按来源匹配，不开放凭据共享（未启用 `AllowCredentials`）。前端使用 `Authorization: Bearer`，不依赖 Cookie，因此够用。
- 来源必须写浏览器地址栏里的那一份（`localhost` 与 `127.0.0.1` 视为不同来源，要按实际访问地址填）。

后端只提供 `/api/*` 与静态文件；非 API 的未知路径回退到 `index.html`，未命中的 `/api/*` 返回 JSON 404。

#### 实测（2026-12-17）

后端 `dotnet run --project src/AgentHarness.Web`（5170）+ `cd frontend && npm run dev`（5173）：

| 检查 | 命令 | 结果 |
| --- | --- | --- |
| 开发页面 | `curl -o /dev/null -w '%{http_code}' http://127.0.0.1:5173/` | `200` |
| 代理健康检查（无鉴权） | `curl http://127.0.0.1:5173/api/health` | `200`，返回 `status/time/instance/database` 等字段 |
| 代理业务接口（需登录） | 先 `POST http://127.0.0.1:5173/api/auth/login` 取 token，再 `curl -H "Authorization: Bearer $TOKEN" http://127.0.0.1:5173/api/agents` | `200`，返回 `defaultAgent` 与 `agents` 列表；未带 token 为 `401` |
| 代理变量生效 | `HARNESS_API_TARGET=http://127.0.0.1:5999 npm run dev -- --port 5174` 后请求 `http://127.0.0.1:5174/api/health` | `500`，Vite 日志 `http proxy error: /api/health ... ECONNREFUSED 127.0.0.1:5999`，证明读取的是环境变量而非默认值 |
| `.env` 不生效 | 在 `frontend/.env.probe` 写同名变量后启动 | 仍走默认 5170，返回 `200`，与上文“必须是进程环境变量”一致 |
| 跨源默认被拦 | `curl -H 'Origin: http://localhost:5173' http://127.0.0.1:5170/api/health` | 响应无 `Access-Control-Allow-Origin`；`OPTIONS /api/agents` 预检返回 `401` |

### 5.3 配置中心交互

界面分两层：**列表弹窗**（`el-dialog`）与**表单抽屉**（`el-drawer`，右侧 760px，窄屏铺满）。整体使用 Element Plus 深色变量与既定暗色主题，间距统一为 8/12/14/16/24 的节奏。

1. 顶栏“配置中心” → 弹窗头部显示数据库版本与总行数（`GET /api/admin/database`），并提供关闭按钮；
2. 标签页 `智能体/模型/工具/MCP/技能` 带数量角标 → 对应 `GET /api/admin/*`，每个标签有标题与一句话说明；
3. 工具栏：关键词搜索（名称、模型、说明、已加载技能等）、刷新、新增；窄屏下自动换行，搜索框占满一行；
4. 列表：`el-table` + `v-loading`，加载中显示“正在加载…”，无数据时显示图标、标题、说明与“新增”快捷按钮（搜索无结果时仅提示换关键词）；
5. 行操作：编辑、启用/禁用（开关带 loading）、设为默认（智能体/模型）、删除（二次确认）；内置工具模块隐藏删除，默认智能体/默认模型不可删除或停用；
6. 表单抽屉：头部显示“新增/编辑 + 实体类型”、说明与（编辑智能体时）「预览生效配置」；智能体表单按 `01-07` 分区（基本信息、模型与模式、系统指令、能力范围、运行参数、模块开关、高级选项），模型为带 provider/模型/视觉徽标的下拉，工具/MCP 为可搜索分组多选，技能为四态单选（跟随全局 / 全部可用 / 仅选择 / 关闭），选择“仅选择”时展示可搜索勾选清单并显示“不在技能库/冲突/旧规则待迁移”标记；数值项带范围提示，温度用滑块+数字，排除规则与额外目录收进「高级选项」折叠区；底部固定“取消 / 保存配置”与落库提示；
7. 校验反馈：字段级 `error` 直接显示在对应控件下方（ID 模式、必填、数字范围、JSON 对象、stdio 命令、http URL、provider 注册、密钥环境变量名、内联技能正文等）；智能体表单随输入实时校验，但只对已交互字段飘红，底部显示“还有 N 项需要修正”并可「定位错误」滚动聚焦；服务端校验仍为最终依据，`ApiError.fields` 会以消息形式展示；
8. 技能页信息架构：顶部「技能库 / 智能体绑定」切换。技能库只做发现与浏览（搜索、来源/标签筛选、来源设置、冲突、详情侧滑、被引用档案）；智能体绑定是独立视图（左侧档案列表 + 右侧四态单选与勾选清单），保存调用 `PUT /api/admin/skills/bindings/{agentId}`，只表达“启用哪些技能”；
9. 技能导入：技能标签页“导入技能”弹窗支持上传 zip 与填写 Git 地址（可选子目录）；导入后展示 `imported / skipped / directory`，并刷新列表与运行时；
10. 技能浏览：技能行“浏览”打开文件弹窗，左侧 `el-tree` 展示 `SKILL.md`、`references/`、`scripts/` 等真实目录结构，右侧等宽字体预览文件内容；支持多技能来源切换、大小/语言/截断/二进制标记；后端对路径做目录内约束与 512 KB 预览上限；
11. 保存成功 → 提示 `message`，刷新列表并触发父组件重新加载 `/api/agents`、`/api/meta` 与配置快照，实现运行时热更新；编辑智能体时先弹「变更摘要」（字段级 `原值 → 新值`），确认后才 `PUT`；
12. 系统工具标识：工具页顶部提示“技能调用工具是系统工具，不在此列表”；对话页能力卡显示“其中系统工具 N”，`/api/meta` 的 `tools[].isSystem` 为唯一判定依据；
13. 响应式：≤900px 工具栏换行、表头信息精简、表单双列改单列；≤860px 技能绑定视图改为上下布局；≤820px 抽屉占满宽度、技能浏览改为上下布局；≤720px 表单单列、能力卡两列、页脚按钮纵向排列、标签页压缩内边距。

智能体能力范围的语义（详见 [agent-config-ux.md](agent-config-ux.md)）：工具/MCP 为**留空 = 继承全局**、**选中具体项 = 只暴露这些**、**`none` = 显式关闭**。技能改为 `mode/names` 四态，不再使用 include/exclude 表达绑定；旧档案例外，打开时会提示迁移。

### 5.4 API 契约兼容与迁移说明

本次重构 **未修改任何 `/api/*` 路径、请求体或响应字段**，SSE 事件名与载荷也保持不变，因此外部调用方无需迁移。变化仅限：

| 变化 | 旧 | 新 | 影响 |
| --- | --- | --- | --- |
| 配置文件位置 | 仓库根 `appsettings.json` | `src/AgentHarness.Web/appsettings.json` | CLI 自动定位，无需改命令；显式 `--config`/`HARNESS_CONFIG` 继续可用 |
| 前端源码 | `src/AgentHarness.Web/wwwroot` 内嵌 `app.js`/`styles.css` | `frontend/` 独立工程，构建产物写入 `wwwroot` | 页面 URL 与 API 不变；静态资源文件名带 hash |
| 前端路由 | 无 | 保留根路径单页，非 API 路径回退 `index.html` | 直接访问 `/` 即可 |
| 开发方式 | 修改后刷新 | Vite 5173 + `/api` 代理，或构建后用 5170 | 生产仍只需 `dotnet run` |

## 6. 扩展方式

| 需求 | 步骤 |
| --- | --- |
| 新增可配置实体 | `Data/Entities.cs` 加实体 → `HarnessDatabase.Initialize` 注册 → 仓储 → `AdminEndpoints` CRUD → `frontend/src/components/ConfigCenter.vue` 表单 |
| 新增运行时能力 | 在 `Core` 实现工具/提供器/客户端 → `HarnessRuntimeBuilder` 装配 → 配置字段 → 前端展示 |
| 新增模型厂商 | 实现 `IModelProviderFactory` 并注册（插件或内置）→ 模型档案 `provider` 即可引用 → 前端厂商下拉自动出现 |
| 新增工具插件 | 实现 `IToolPlugin` 并注册 → 工具自动参与档案过滤/审批 → `tools.disabledPlugins` 可控 |
| 新增 MCP 传输 | 实现 `IMcpTransportFactory` + `IMcpTransport` 并注册 → `mcpServers[].transport` 直接可用 |
| 新增技能来源 | 实现 `ISkillSource` 并注册 → `skills.sources[].type` 引用 → 技能仍走统一过滤与渐进披露 |
| 新增插件 | 实现 `IHarnessPlugin` → 放入 `plugins/` 或配置 `plugins.assemblies`；详见 [plugin-architecture.md](plugin-architecture.md) |
| 新增前端页面能力 | 在 `frontend/src/components` 建组件，经 `api.ts` 调用现有 API；`npm run build` 后由 Web 静态托管 |
| 切换数据库 | 只改 `database.provider` 与 `connectionString`，或设置 `HARNESS_DB_PROVIDER` / `HARNESS_DB_CONNECTION` |
| 新增环境覆盖 | 优先使用 `HARNESS_CFG__<Section>__<Key>`；常用项可在 `ConfigLoader.ApplyEnvironmentOverrides` 增加兼容变量 |

## 7. 实测记录

接口、数据库与前端页面的逐项测试结果见 [test-report.md](test-report.md)。其中：

- 建表、CRUD、事务回滚/提交、重启恢复均已实测；
- MySQL/PostgreSQL 已实现连接串切换与类型映射，但本环境没有对应服务器，未做真实连通性验证；
- 真实模型调用需要 `HARNESS_API_KEY`，本地未提供凭据，因此使用 Mock 模型完成端到端链路验证；
- Vue 控制台与配置中心已通过浏览器实测：加载、SSE 对话、工具卡片、配置中心标签页、模型档案、技能文件浏览、无控制台错误；
- Vite 开发态 `5173` 的 `/api` 代理已实测；生产态由 `dotnet run` 托管 `wwwroot` 构建产物。

### 5.5 思考区与图片交互（前端行为约定）

- 思考区：助手气泡内独立区块，标题显示「思考过程 · N 字」，点击标题展开/收起；流式期间默认展开（标题为「思考中…」），历史恢复默认收起；正文使用固定高度滚动（桌面 240px、移动 190px），避免长思考把气泡撑高。
- 助手气泡在只收到思考、还没收到正文时也会先出现，正文到达后追加在同一气泡；`tool_start` 会重置草稿，工具调用后的新一轮思考生成新的气泡。
- 图片：`添加图片` 按钮 + 输入区粘贴（`@paste`）；选中后先在本地校验类型/单张/总量/数量，再转 data URL 预览，可逐张删除；发送中禁用入口，失败用 `ElMessage` + 行内错误提示。
- 气泡图片使用 `el-image` + `preview-src-list`，点击放大；移动端（≤720px）侧栏隐藏、图片缩到 108×82。
- `meta.showReasoning=false` 时前端不渲染思考区（即使历史数据里仍存有 reasoning）。

### 5.6 对话页渲染与运行统计恢复（2026-12-17）

前端新增/调整：

| 文件 | 作用 |
| --- | --- |
| `frontend/src/markdown.ts` | markdown-it 实例、highlight.js 语言注册、代码块复制按钮、表格包裹、链接安全属性 |
| `frontend/src/components/MarkdownView.vue` | Markdown 渲染、长文本折叠、代码复制事件委托 |
| `frontend/src/components/RunStatsCard.vue` | 单轮运行统计卡片（折叠详情、错误信息、token 开关） |
| `frontend/src/components/ToolCard.vue` | 工具状态（执行中/完成/失败/取消/审批拒绝）、参数摘要、结果复制 |
| `frontend/src/App.vue` | 时间线分组、会话分组/搜索、运行统计汇总、滚动跟随、移动端抽屉 |
| `frontend/src/types.ts` | `ChatUiInfo`、`RunStats`、`TimelineGroup`，时间线新增 `run` 类型与工具元数据字段 |

接口与事件（保持向后兼容，仅新增可选字段）：

| 位置 | 变更 |
| --- | --- |
| `MetaDto` | 新增可选 `chatUi`：`{ showTokenUsage, showRunStats, collapseToolDetails }` |
| `TimelineItemDto` | 新增可选 `category`、`durationMs`、`status`、`denied`、`run` |
| `TimelineItemDto.type` | 新增 `run`（单轮运行统计） |
| SSE `tool_end` | 新增 `category`、`denied`；原有 `callId/name/result/isError/durationMs` 不变 |
| `SessionDetailDto` | 结构不变；`items` 中会额外出现 `type=run` 条目 |
| 会话 `StateBag` | 新增 `web_runs`、`web_tool_meta`，由 `ChatRunStore` 维护 |

历史恢复映射：

- `user/assistant`：正文 + `reasoning`（默认折叠）+ `images`（data URL/直链）。
- `tool`：名称、参数、结果、`isError`、`status`、`category`、`durationMs`、`denied`，来自 `FunctionCallContent/FunctionResultContent` + `web_tool_meta`。
- `run`：迭代数、工具数、耗时、token、状态、错误、结束时间，来自 `web_runs`。

前端行为约定：

- 自动跟随：滚动位置距底部 < 80px 时才随流式内容滚动；用户上滚后不再打断，显示「回到底部」。
- 工具分组：连续 `tool` 条目合并为一组；组头显示数量与总耗时，卡片状态与结果独立展示。
- 无数据不渲染：无 `run` 记录不显示统计卡；token 为 0 或开关关闭时不显示 token；无工具不显示分组。
- 关闭 `web.chat.showRunStats` 后历史 `run` 条目不渲染，但数据仍保留在会话中。

### 5.7 技能导入结果与生效校验（2026-12-17）

接口路径不变：`POST /api/admin/skills/import/zip`、`POST /api/admin/skills/import/git`。

响应语义：

| 情况 | HTTP | `applied` | `entity.verified` | 前端表现 |
| --- | --- | --- | --- | --- |
| 导入并生效 | 200 | true | true | 绿色成功提示；若有 `filteredAgents` 则改警告色 |
| 已写入但运行时未加载 | 409 | true | false | 错误提示，内容含冲突来源/未启用目录/检查建议 |
| 运行期重载失败（有运行中会话等） | 200 | false | — | 警告提示，保留 `entity.imported` 便于重试 |
| zip 无 SKILL.md、非法路径、无启用目录 | 400 | — | — | 错误提示，直接展示后端原因 |

`entity` 新增字段：`verified`、`conflicts`、`filteredAgents`、`scanPaths`。

前端（`ConfigCenter.vue`）：

- 每次点击「开始导入」先清空上次结果，避免失败时仍显示旧的成功提示。
- 导入结果 alert 按 `applied/verified/filteredAgents/conflicts` 选择 success/warning/error 类型。
- 目录类型技能行首列显示「N 个已加载」，并在导入结果中提示到「目录行 → 已加载技能」查看。
- 导入后仍调用 `loadAll()` 刷新 `/api/admin/skills`，并 emit `changed` 让外层刷新 `/api/meta`。

补充（2026-12-17）：

- `filteredAgents` 非空时，导入成功提示的标题为「已导入 N 个技能，但部分智能体看不到」，正文包含技能名、被过滤档案与「技能 include」处理路径；弹窗底部新增「配置相关智能体」按钮，跳转 `#/config/agents`。
- 400（缺少 SKILL.md）错误会附带包内顶层条目；409（同名冲突）会提示删除/重命名同名技能；损坏 zip 会提示重新打包。

### 5.8 前端依赖安装（npm / pnpm，2026-12-17）

pnpm 10+ 默认不执行依赖的构建脚本。`vite` 的传递依赖 `esbuild` 需要 postinstall，在默认 `strictDepBuilds` 下 `pnpm install` 会直接失败：

```
WARN The "pnpm" field in package.json is no longer read by pnpm...
ERR_PNPM_IGNORED_BUILDS  Ignored build scripts: esbuild@0.25.12
help: Run "pnpm approve-builds" to pick which dependencies should be allowed to run scripts.
```

pnpm 12 起 `package.json` 的 `pnpm` 字段不再读取，允许列表必须放在 `frontend/pnpm-workspace.yaml`。为兼容 pnpm 10/11 与 12+，仓库同时保留两种键：

```yaml
# pnpm 10/11
onlyBuiltDependencies:
  - esbuild
# pnpm 12+
allowBuilds:
  esbuild: true
```

推荐流程（Windows / macOS / Linux 一致）：

```bash
# pnpm 不存在时（CommandNotFoundException）
corepack enable
corepack prepare pnpm@latest --activate
# 或：npm install -g pnpm

cd frontend
pnpm install
pnpm run build
```

### 5.9 智能体配置页交互改造（2026-12-17）

设计依据与开源对比见 [agent-config-ux.md](agent-config-ux.md)。本次仅改前端交互，后端只新增一个**可空**字段：

| 变化 | 位置 | 兼容性 |
| --- | --- | --- |
| `models[].supportsVision`（bool?） | `GET/POST/PUT /api/admin/models`、`AdminModelDto`、`ah_models` | 新增可空字段；旧前端忽略、旧请求不传时保持原值；CodeFirst 自动加列，无回填 |
| 模型档案「图片输入能力」 | 配置中心 → 模型 → 编辑 | 三态：按厂商默认 / 支持 / 不支持 |
| 智能体表单重排与多选 | 配置中心 → 智能体 → 新增/编辑 | 提交的 `AgentUpsertRequest` 结构与取值完全不变 |

行为约定：

- 模型下拉按「根模型 / 模型档案 / 仅运行期模型」分组，每项显示 `provider · model · 密钥状态`，并用徽标标注「默认 / 视觉 / 无视觉 / 已禁用」；选中后展示能力卡（厂商、模型、视觉、工具调用、思考过程、endpoint）。工具与思考过程没有按模型声明的字段，UI 只写“受白名单约束 / 跟随全局展示开关”，不伪造能力。
- 工具、技能、MCP 都是 `filterable + multiple`，按类别 / 类型 / 传输分组；工具与技能保留 `allow-create` 以支持 `workspace-*` 通配。每个多选下方提供「留空继承全局 / 显式关闭」两个快捷动作，标签页标题实时显示 `继承全局 / N 项 / 显式关闭`。
- 指令区 `maxlength=8000` + 字数统计，内置四个模板（只读研究员、工具优先、简洁回答、结构化输出），插入到光标位置。
- 运行参数统一给出 `最小值 - 最大值 · 默认值`；温度改为滑块 + 数字双通道，可「恢复默认」写回 `null`。
- 排除规则、额外技能目录、MCP 技能源、技能脚本开关收进「高级选项」`el-collapse`。
- 编辑已有智能体时，保存前弹「变更摘要」逐项列出 `原值 → 新值`（指令按字符数对比），确认后才发 `PUT`；无变更直接提示“未检测到修改”。
- 抽屉头部「预览生效配置」直接复用 `GET /api/admin/agents/{id}/effective`，保存前即可核对合并结果。

如仍被拦截，可执行 `pnpm approve-builds` 并勾选 `esbuild`。使用 npm 时保持原流程：`npm install && npm run build`。

### 5.10 技能来源分类与展示（2026-12-17）

链路分析、开源对照与缺陷清单见 [skills-pipeline.md](skills-pipeline.md)。接口变化均为**追加字段**：

| 变化 | 位置 | 兼容性 |
| --- | --- | --- |
| `skills[]` 项新增 `origin` | `GET /api/meta`（`SkillInfoDto`） | 追加在末尾，默认 `external` |
| 响应新增 `catalog` / `conflicts` / `builtinVisibleToAgents` / `scanPaths` | `GET /api/admin/skills` | 追加字段；`skills[]` 原结构与含义保留 |
| `skills[]` 项新增 `pathExists` | `GET /api/admin/skills` | 追加可空布尔；仅目录来源有意义 |
| `skills.mcpSources` 含 `none` 与其他值 | `POST/PUT /api/admin/agents` | 返回 400：`none 必须单独使用` |
| `skills.builtinVisibleToAgents` | `appsettings` / `HARNESS_CFG__Skills__BuiltinVisibleToAgents` | 新增标量，默认 true |

`catalog[]` 结构：`{ name, description, origin, sourceType, path, resources[], scripts[], agents[] }`：
- `origin`：`builtin | imported | external | inline | mcp | class`；
- `path`：文件系统技能为相对路径，MCP/类技能保留 `mcp://` / `class://` URI；
- `agents`：当前运行时里能看到该技能的档案 ID（用于“被档案过滤”判断）；
- `conflicts[]`：`{ name, keptOrigin, keptPath, ignoredOrigin, ignoredPath }`。

前端行为：

- 配置中心「技能」页顶部新增「已加载技能」面板，按 origin 分组卡片展示名称、`sourceType`、路径、可见档案数、脚本数；同名冲突用警告横幅列出“生效 / 被覆盖”及各自路径；统计标签改为按实际出现的来源生成（避免“内置 0”）。
- 来源配置表保留原有增删改/启停/浏览，行内新增「目录不存在」标记；`resolvedSkills` 改为全量目录视角，不再受默认档案过滤影响。
- 智能体 → 能力范围 → 技能：选项改为**真实技能名**（此前误用来源配置名），按 origin 分组并可搜索；选项右侧标注来源与路径，被当前表单 include/exclude 过滤的技能追加「当前档案过滤」；下方实时显示「全局 N 个 · 当前档案可见 M 个 · 被过滤 K 个」，并说明内置技能默认可见规则。
- 搜索框同时过滤技能目录面板与来源表。


### 5.11 智能体技能绑定：双栏穿梭（2026-12-17）

交互规范见 [skills-pipeline.md](skills-pipeline.md) 第 4 节。接口不变，仅 `catalog[]` 追加 `defaultVisible`：

| 变化 | 位置 | 说明 |
| --- | --- | --- |
| `catalog[].defaultVisible` | `GET /api/admin/skills` | 按全局 `skills.include/exclude` 与 `builtinVisibleToAgents` 计算，用于初始化“自定义绑定”右栏 |
| `skills.include` 语义 | `POST/PUT /api/admin/agents` | 空 = 继承；`["none"]` = 关闭；其它 = 自定义集合（**顺序无意义**） |

前端行为：

- 「能力范围 → 技能」改为双栏穿梭：左栏全局技能库（按 origin 分组、名称/描述/路径搜索、来源筛选、已加载与冲突标记、已绑定置灰），右栏已绑定列表（来源、描述摘要、路径、单条移除、全部清空、撤销）。
- 顶部三态分段：`继承全局 / 自定义绑定 / 显式关闭`。切到自定义用 `defaultVisible` 清单初始化（避免误清空），再次进入恢复上次草稿；切到关闭保留草稿，可一键恢复。
- 支持双击添加、按钮添加、`添加当前结果（N）` 批量添加当前搜索+筛选下未绑定的技能。
- 右栏**不提供拖拽排序**：`skills.include` 是集合语义，顺序不影响 meta 与 `list_skills`，界面明确写明。
- 历史通配（如 `workspace-*`）在右栏显示为「通配模式」并给出当前匹配数量，可单独移除；不存在的技能名标记为「不存在」。
- 有未保存改动时面板底部提示并可撤销；关闭抽屉会二次确认。
- 保存前差异摘要的技能行改为 `继承全局 / 显式关闭 / 自定义 N 项：a, b`，与界面模式一致。

### 5.12 技能页：紧凑列表 + 详情侧滑（2026-12-17）

- `GET /api/admin/skills` 返回 `catalog / conflicts / sources / scanPaths`，前端用 `catalog` 渲染主表（名称、来源、状态、资源/脚本数、路径），用 `sources` 渲染来源配置表。
- 行点击调用 `GET /api/skills/{name}` 读取详情（正文、资源、脚本、来源路径）；资源/脚本点击调用 `GET /api/skills/{name}/file?path=...` 内联预览；「浏览文件」复用 `/api/skills/{name}/tree`。
- 详情/文件接口在档案运行时找不到技能时，会回退到全量目录扫描（覆盖未被任何档案引用的技能与冲突副本），避免 404。
- 技能页顶部合并了统计、搜索、来源筛选、刷新、导入与新增来源；来源配置单独成表，不再与技能混排。
- 列表加载失败、详情读取失败均展示原因与「重试」；空状态区分“未配置扫描目录”和“目录内没有 SKILL.md”。
- 目录类技能的展示以磁盘扫描为准：磁盘上已删除的技能不会因为运行时旧快照继续出现在列表里。

### 5.13 布局与溢出约束（2026-12-17）

配置中心四个页签、技能详情侧滑与技能文件弹窗共用一套布局约束，规则集中在 `frontend/src/styles.css` 顶部的「布局加固」块，组件内不再各写一份。

| 约束 | 实现 | 作用范围 |
| --- | --- | --- |
| 盒模型统一 | `* { box-sizing: border-box }` | 全局 |
| flex/grid 子项可收缩 | 关键容器统一 `min-width: 0`（`.app-shell`、`.workspace`、`.sidebar`、`.chat-panel`、`.config-body`、`.config-toolbar`、`.toolbar-actions`、`.drawer-shell/body/foot`、`.skill-page/toolbar/tools`、`.skill-browser`、`.browser-preview`、`.preview-body`、`.transfer-col`、`.drawer-head > div` 等） | 主区、抽屉、弹窗 |
| 网格列可收缩 | 双栏用 `minmax(0, 1fr)`（技能双栏、技能文件浏览、表单栅格、详情元信息） | 配置中心 |
| 弹窗宽度 | `.el-dialog { max-width: calc(100vw - 24px) }`，配置中心 `width: min(1180px, 96vw)`，文件浏览 `min(1000px, 96vw)` | 全部弹窗 |
| 抽屉宽度 | 桌面 600/760px，`≤820px` 用 `100%`；`.el-drawer { max-width: 100vw }` | 表单/技能详情 |
| 工具栏换行 | `.config-toolbar`、`.toolbar-actions`、`.skill-toolbar`、`.skill-tools` 均 `flex-wrap: wrap`，窄屏搜索框独占一行 | 四个页签 + 技能页 |
| 宽表滚动 | 表格固定在各页签容器内，`el-table` 内层 `.el-scrollbar__wrap` 横向滚动；页面不产生横向滚动 | agents/models/tools/mcp/skills |
| 长文本截断 | 单元格 `.cell-code` / `.cell-ellipsis` 使用 `nowrap + ellipsis`，并在 `title` 中给出完整路径/描述；正文用 `pre-wrap + overflow-wrap:anywhere` | 表格与详情 |
| 弹窗高度 | `.skill-browser` 固定 `height: clamp(300px, 56vh, 560px)` + `grid-template-rows: minmax(0,1fr)`，左右两栏各自滚动 | 技能文件浏览 |
| 抽屉标题收缩 | `.drawer-head > div { min-width: 0 }`、首列 `flex: 1`、标题 `overflow-wrap: anywhere` | 技能详情/表单抽屉 |
| 窄屏页签 | `≤480px` 压缩页签内边距、隐藏计数徽标，五个页签在 390px 内完整显示 | 配置中心 |

只给容器 `max-height` 不会约束自动网格行：`.skill-browser` 旧写法 `min-height:420px; max-height:62vh` 会让行按内容撑高，长 `SKILL.md` 把弹窗顶出视口。改为固定 `height` + `minmax(0,1fr)` 行后，`.preview-body` 才真正成为滚动容器。

### 5.14 技能来源：扫描与接入设置（2026-12-17）

来源配置从技能列表下方提升为独立的「扫描与接入设置」，默认收起；技能页顶部只保留搜索、来源筛选、刷新、导入、列表与详情。

| 区域 | 内容 |
| --- | --- |
| 目录来源 | `ah_skills` 中 `kind=directory` 的行；显示名称、状态、已发现技能数、启用开关、浏览/编辑/删除；最近扫描时间在分组标题 |
| MCP 接入 | `kind=mcp` 的行（`path` 为服务器名）；表单从「MCP」页签的服务器下拉选择，自动带出名称与描述 |
| 内联技能 | `kind=inline` 的行；不再与目录来源混排，但仍会出现在上方技能列表 |
| 配置文件接入 | `appsettings skills.sources` 中的 `mcp` / `class` 等非目录来源，只读展示 `type / target / skills / status` |

接口在保持兼容的前提下追加字段：

```json
{
  "scannedAt": "2026-12-17T12:43:00Z",
  "integrations": [
    { "type": "mcp", "target": "demo", "enabled": true, "skills": ["demo-mcp-skill"], "status": "ok", "issue": null }
  ],
  "skills": [
    { "name": "skills", "kind": "directory", "status": "ok", "issue": null, "resolvedSkills": ["web-search"] }
  ]
}
```

- `status` 取值：`ok | missing | disabled | empty | invalid`；前端只在 `missing / empty / invalid` 时显示黄色提示条，`disabled` 视为用户主动停用。
- `scannedAt` 为最近一次 `BuildSkillCatalogAsync` 完成时间；`integrations` 中已被数据库 MCP 行接管的服务器会被排除，避免重复展示。
- `kind` 新增 `mcp`。`DatabaseConfigStore.ApplySkillsAsync` 合并顺序为：目录行 → 配置文件非目录来源 → 数据库 MCP 行（同服务器覆盖并继承 `enabled`）。删除数据库 MCP 行后，配置文件中的同名来源恢复。
- 运行时未改动：目录/内联仍走 `DirectorySkillSource` / `InlineSkillSource`，MCP 仍走 `McpSkillSource`；来源启停只影响“是否发现技能”，智能体 `include/exclude` 仍决定“谁能用”。

## 8. 增量契约：项目规则、检查点、上下文占用（2026-12-17）

### 8.1 `/api/meta` 新增字段（只增，兼容旧前端）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `projectRules` | `[{path,scope,chars}]?` | 已注入的项目规则来源；无规则时为 `null` |

- 该字段在缓存命中时也会重新扫描规则目录，文件新增/删除后刷新页面即可看到，无需重启服务。

### 8.2 会话检查点

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `GET` | `/api/sessions/{id}/checkpoints` | 返回 `{sessionId, checkpoints:[{id,at,messageCount,reason}]}`，最新在前 |
| `POST` | `/api/sessions/{id}/rollback` | body `{checkpointId?: string}`；省略时回退最近一个与当前历史不同的检查点；返回与 `GET /api/sessions/{id}` 相同的详情 |

- 权限：与会话读取一致（`chat.use`，且只能操作自己的会话）。
- 运行中（`entry.IsRunning`）返回 409；无可用检查点返回 404；快照损坏/不属于该会话返回 400。
- 回退只恢复会话历史与 `StateBag`，**不还原工作区文件**。

### 8.3 运行统计与 SSE

- `run_complete` 新增 `contextTokens` / `contextBudget`（估算 token 与压缩预算）。
- 会话详情的 `run` 时间线条目新增 `contextTokens` / `contextBudget`；旧数据缺失时前端按 0 处理。
- 运行统计卡片显示「上下文 113/48000（0%）」，窄屏不换行溢出。

### 8.4 工具卡片 diff

- `ToolCard` 识别结果以 `--- a/` 开头且包含 `+++ b/` 的内容，按行渲染 unified diff：新增绿色、删除红色、块头蓝色、文件头灰色。
- 其它工具结果仍按纯文本展示；`edit_file` 的摘要行放在 diff 之后，避免破坏识别。

### 8.5 前端构建顺序（易踩坑）

- Web 宿主通过静态 Web 资产清单提供 `wwwroot`，`dotnet build` 会把前端产物同步到 `bin/.../wwwroot`。
- 正确顺序：`cd frontend && npm run build` → `dotnet build src/AgentHarness.Web` → 重启服务；只重建前端而不重建 Web 时，浏览器可能仍拿到旧 `index-*.js`。

## 9. 增量契约：命令、hooks、仓库地图与文件回退（2026-12-18）

### 9.1 新接口

| 方法 | 路径 | 权限 | 说明 |
| --- | --- | --- | --- |
| `GET` | `/api/commands` | `chat.use` | `{enabled, items:[{name,description,template,allowArguments}]}`；关闭时 `items=[]` |
| `GET` | `/api/hooks` | 配置查看权限 | `{enabled,count,events[]}`；**不返回命令正文** |

### 9.2 `/api/meta` 新增字段（只增）

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `repoMap` | `{files,directories,truncated,chars,builtAt,languages,topDirectories}?` | 仓库地图统计（TTL 缓存） |
| `hooks` | `{enabled,count,events[]}?` | hooks 状态，与 `/api/hooks` 一致 |

### 9.3 SSE `command` 事件

```json
{ "name": "review", "arguments": "并发安全", "description": "审查改动风险" }
```

- 仅在输入被识别为已配置命令时发送；随后正常进入 `run_start` / `model_request` 流程。
- 前端可忽略（未知事件兼容）；当前用于输入选择的反馈与排障。

### 9.4 回退响应与语义

- `POST /api/sessions/{id}/rollback` 仍返回 `SessionDetailDto`，新增可选 `rollback`：
  `{ restored, skipped, items:[{path,restored,reason}] }`。
- 行为变化：现在会**同时还原本步骤被工具修改的文件**；默认跳过被外部修改的文件（原因逐条返回）。
  前端确认文案与成功提示已同步；旧客户端忽略 `rollback` 字段即可。
- 文件快照缺失/超大/工具中断时 `skipped` 计数并附原因，不会静默吞掉。

### 9.5 前端交互

- 输入框以 `/` 开头且无空格时显示命令菜单（名称 + 描述），↑/↓ 选择、Enter 回填、Esc 关闭；
  参数直接写在命令后，由服务端展开。
- 输入区提示：命令数量、仓库地图文件数、hooks 是否启用。
- 回退确认文案更新为「同时恢复文件，外部修改默认跳过」；成功后提示恢复/跳过数量。

## 10. 对话页单列极简 + 右侧按需面板（2026-12-18）

### 10.1 布局与断点

| 宽度 | 会话栏 | 右侧面板 | 正文 |
| --- | --- | --- | --- |
| ≥1280 | 默认展开，可收起 | 默认关闭，固定 360px | 单列最大 820px，水平居中 |
| 1024–1279 | 默认收起（挂载时 `innerWidth<1100`），可展开 | 抽屉（`position:fixed` + 遮罩） | 单列自适应，无横向溢出 |
| ≤720 | 抽屉（`translateX(-100%)` + 遮罩） | 抽屉（`min(100vw,420px)`） | 单列满宽，隐藏菜单栏 |

- 正文统一包在 `.chat-column`（`max-width:820px; margin:0 auto`），消息、工具时间线、运行入口与输入区同一列宽。
- 顶部只保留：品牌、当前智能体、审批模式、连接状态（含 Mock 标识）、会话栏开关、面板开关、新会话、账号菜单。
- 左栏收起/右面板开关均为普通 `button`，带 `title` 与 `aria-expanded`；Esc 关闭覆盖层。

### 10.2 组件拆分

| 组件 | 职责 |
| --- | --- |
| `ChatMessage.vue` | 用户/助手消息、图片、思考过程细条（默认收起，运行中的最后一条展开） |
| `ToolTimeline.vue` | 连续工具调用合并为一条摘要（次数/总耗时/成功/失败/拒绝/运行中），运行中自动展开，历史默认收起 |
| `ChatRightPanel.vue` | 工具 / 技能·MCP / 运行统计 / 会话信息 四个页签；`v-show` 保持挂载，关闭后页签与滚动位置保留 |
| `ChatComposer.vue` | 多行输入、图片、斜杠命令、停止、运行中插话、发送快捷键；`/` 菜单支持 ↑/↓、Enter、Esc 与鼠标点击 |
| `ToolCard.vue` | 单次工具参数/结果；`edit_file` 的 unified diff 自动展开并按新增/删除/块头着色 |

### 10.3 交互与兼容

- **工具时间线**：运行中的分组自动展开；全部结束后自动收起。收起态仍展示审批拒绝/失败/取消的工具卡片，避免关键状态被隐藏。
- **运行统计**：正文只保留一行 `.run-footer`（迭代/工具/耗时/状态 + 「详情」）；点击打开右侧「运行统计」页签。历史 `run` 条目仍持久化，`showRunStats` 关闭时不渲染。
- **检查点与回退**：右侧「会话信息」页签读取 `GET /api/sessions/{id}/checkpoints`，支持回退到最近或指定检查点；`rollback.items` 逐条显示恢复/跳过原因。
- **标题同步**：首轮消息后后端自动生成标题，前端在 `refreshSessions()` 后用现有列表数据同步当前会话标题，不新增接口。
- **无接口语义变化**：仅复用 `meta.chatUi`、`meta.showReasoning`、`meta.multimodal`、`meta.projectRules`、`meta.repoMap`、`meta.hooks`、`/api/commands`、`/api/background-tasks` 等既有契约；SSE 事件未改动。

### 10.4 验证入口

- 构建：`cd frontend && npm run build`（`vue-tsc -b` + Vite，0 告警）；`dotnet build -c Debug`（0 警告 0 错误）。
- 浏览器：1920/1440/1280/1024/390 五档宽度，覆盖侧栏收起、面板抽屉、工具/思考折叠、审批拒绝、图片、diff、斜杠命令、停止、插话、断线提示、日志与配置入口。
- 截图：`screenshots/chat-redesign-2026-12-18/`。

## 11. 增量契约：工作台首页与站内通知（2026-12-18）

### 11.1 页面与路由

| 菜单码 | 路由 | 组件 | 说明 |
| --- | --- | --- | --- |
| `home` | `#/home` | `HomeView.vue` | 登录后默认落地页；`#/chat` 仍可直接进入对话 |
| `system.notices` | `#/system/notices` | `NotificationAdmin.vue` | 公告管理；需要 `notices.view` |

- 路由仍完全由后端菜单树生成；`home` 已加入所有内置角色。
- 顶部通知铃铛常驻，未读角标来自 `/api/notifications/unread-count`，30 秒轮询 + 窗口 focus 刷新。
- 通知抽屉按“全部/未读/公告/告警”筛选；点击单条先标记已读，再跳转站内 `Link` 或新窗口打开 `http(s)` 链接。
- 首页快捷入口使用现有 `can()` 判断，不新增前端权限常量。

### 11.2 用户通知接口

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/notifications?type=&unread=&page=&pageSize=` | 当前用户可见通知，分页；`type` 为 `announcement`/`alert`，非法值按全部处理 |
| GET | `/api/notifications/unread-count` | 当前用户未读数 |
| POST | `/api/notifications/{id}/read` | 单条已读；不可见返回 404，不泄露存在性 |
| POST | `/api/notifications/read-all` | 全部已读，返回 `{ marked }` |

响应中的 `read` 只表示当前用户；不返回其他用户已读记录。通知字段：

```json
{
  "id": 12,
  "type": "announcement",
  "level": "info",
  "title": "系统维护窗口",
  "body": "纯文本正文",
  "source": "manual",
  "link": "/chat",
  "targetScope": "all",
  "targetValue": null,
  "status": "published",
  "publishAt": "2026-12-18T04:00:00Z",
  "expiresAt": null,
  "enabled": true,
  "dedupKey": null,
  "createdBy": "…",
  "createdByName": "系统管理员",
  "createdAt": "2026-12-18T03:50:00Z",
  "updatedAt": "2026-12-18T03:50:00Z",
  "occurrences": 1,
  "lastOccurredAt": null,
  "read": false
}
```

### 11.3 公告管理接口

| 方法 | 路径 | 权限 | 说明 |
| --- | --- | --- | --- |
| GET | `/api/admin/notifications?status=&keyword=&page=&pageSize=` | `notices.view` | 包含草稿与过期公告 |
| POST | `/api/admin/notifications` | `notices.create` | 新建草稿或直接发布 |
| PUT | `/api/admin/notifications/{id}` | `notices.edit` | 编辑内容、目标、时间、启用状态 |
| POST | `/api/admin/notifications/{id}/publish` | `notices.edit` | 立即发布（发布时间置为当前） |
| POST | `/api/admin/notifications/{id}/unpublish` | `notices.edit` | 下架为草稿 |
| DELETE | `/api/admin/notifications/{id}` | `notices.delete` | 删除公告及已读记录；告警返回 400 |

请求体：

```json
{
  "title": "标题（必填，≤200）",
  "body": "纯文本正文（必填，≤8000）",
  "level": "info | warning | error",
  "link": "/chat 或 https://example.com（可空）",
  "targetScope": "all | role | user",
  "targetValue": "角色/用户 ID，逗号分隔；all 时为空",
  "status": "draft | published",
  "publishAt": "ISO 8601，可空（默认当前）",
  "expiresAt": "ISO 8601，可空；必须晚于 publishAt",
  "enabled": true
}
```

校验失败返回 `400 { error }`；未登录 401；权限不足 403；公告不存在 404。
链接只允许单个 `/` 开头的站内路径或 `http(s)`，`javascript:`、`//host` 等返回 400。
正文由前端 `{{ }}` 文本插值渲染，后端不返回 HTML。

### 11.4 错误与空状态

- 首页每个区块独立请求：`/api/meta` 403 时展示“无配置权限”而不是空白；数据库诊断 403 时隐藏表数量。
- 通知抽屉：加载骨架、空列表、加载失败 + 重试；已读失败使用 `ElMessage` 提示，不改变本地状态。
- 公告管理：表格空状态、加载失败重试、表单前端校验与后端错误原文展示。
- 告警不可由普通用户删除；公告管理页只展示 `announcement`。

## 12. 增量契约：侧边导航折叠/抽屉（2026-12-18）

### 12.1 布局与断点

| 视口 | 导航形态 | 宽度 | 交互 |
| --- | --- | --- | --- |
| >1024px | 桌面侧栏 | 展开 248px / 折叠 64px | 顶栏按钮切换；折叠后仅图标，悬停/点击子菜单弹出浮层 |
| 721–1024px | 平板自动折叠 | 64px | 不显示桌面切换按钮；子菜单浮层仍可用 |
| ≤720px | 手机抽屉 | `min(282px, 86vw)` | 顶栏汉堡按钮打开，遮罩/关闭按钮/Esc 关闭，选中菜单后自动关闭 |

- 导航数据仍来自 `auth.menuTree`，按 `type=directory/page` 与 `visible` 过滤；按钮权限节点不进入导航。
- 不新增路由、不改变 RBAC；无权限菜单继续不渲染。
- 首页卡片栅格沿用 `.status-grid` 自适应，导航宽度变化不产生横向溢出。

### 12.2 持久化与无障碍

- localStorage 键：`ah.menu.collapsed`，值 `'1'` 折叠 / `'0'` 展开；仅桌面生效，刷新、切页、退出再登录后保持。
- 顶栏切换按钮：
  - `aria-label`/`title`：`展开导航` / `折叠导航` / `打开导航` / `关闭导航`；
  - `aria-expanded`：桌面表示展开状态，手机表示抽屉状态；
  - `aria-controls="main-navigation"`。
- 折叠态目录按钮：`aria-haspopup="true"`、`aria-expanded`，`Enter`/`Space` 切换浮层、`Esc` 关闭。
- 浮层使用 `<Teleport to="body">` + `position: fixed`，滚动/容器 overflow 不裁剪；`scroll`（capture）与 `resize` 时重新计算位置。
- 长菜单名通过 `.rail-label` 省略号 + `title` 保留完整名称；折叠态目录/页面均有 `title` 与 `aria-label`。
- 菜单为空时渲染 `没有可访问的菜单`，无角色用户显示“当前账号没有可访问的页面，请联系管理员分配角色。”；菜单接口 401 沿用现有登录态重置，网络失败不会渲染半截菜单。

### 12.3 与现有功能的交互

- `navigate()` 统一关闭手机抽屉与浮层，避免遮住目标页面；路由前进/后退也会关闭抽屉。
- 折叠态首页快捷入口、状态卡、最近会话保持可点击；对话 SSE、配置中心、技能、日志、通知铃铛不受影响。
- 聊天会话栏仍使用原有 `sidebarOpen/sidebarCollapsed`，与主导航状态互不覆盖；手机端打开导航会先关闭会话抽屉。

## 13. 增量契约：列表分页统一（2026-12-18）

### 13.1 统一分页组件

前端新增 `frontend/src/components/ListPager.vue`，包装 Element Plus `el-pagination`，所有列表分页必须复用它，不再各自拼 `el-pagination`。

| 能力 | 桌面（>720px） | 窄屏（≤720px）或 `compact` |
| --- | --- | --- |
| 布局 | `total, sizes, prev, pager, next, jumper` | `total, prev, pager, next` |
| 页码按钮 | `pager-count=7` | `pager-count=3` |
| 每页条数 | 由 `page-sizes` 决定（默认 10/20/50/100） | 隐藏 |
| 跳页 | 显示 | 隐藏 |

- Props：`page`、`pageSize`、`total`、`pageSizes`、`disabled`、`compact`；事件：`update:page`、`update:pageSize`、`change`。
- `total=0` 时不渲染分页条，避免空列表下方出现孤立页码。
- 当前页由 `Element Plus` 的 `is-active` 同步 `aria-current="page"`；根节点为 `role="navigation"`、`aria-label="列表分页"`，可用键盘 Tab/Enter 操作。
- 窄屏由 `window.innerWidth` 媒体查询与 `resize` 监听共同驱动，分页条 `flex-wrap` 换行且页面不产生横向溢出。
- 切换每页条数时组件内部同时把 `page` 置 1，避免停留在越界页。

样式统一在 `frontend/src/styles.css` 的 `.list-pager`（桌面右对齐、≤720px 居中紧凑）。

### 13.2 分页清单与前后端取舍

| 列表 | 位置 | 分页方式 | 默认每页 | 排序/筛选 | 说明 |
| --- | --- | --- | --- | --- | --- |
| 用户管理 | `#/system/users` | 后端 | 20（10/20/50/100） | 关键词按用户名/显示名，后端过滤 | 角色下拉仍取全量角色 |
| 角色管理 | `#/system/roles` | 后端 | 20（10/20/50/100） | 关键词按名称/显示名/描述 | 父角色选项使用全量 `allRoles` |
| 菜单管理 | `#/system/menus` | 后端（按顶层节点） | 20（10/20/50/100） | 关键词匹配节点并保留祖先/子树 | 子节点随父展示，不单独计数 |
| 公告管理 | `#/system/notices` | 后端 | 20（10/20/50/100） | 状态 + 关键词 | 删除最后一条自动回退上一页 |
| 日志中心（异常/操作/登录） | `#/system/logs` | 后端 | 50（20/50/100/200） | 时间、级别、关键字、结果等 | 三个页签各自请求与页码 |
| 通知抽屉 | 顶栏铃铛 | 后端 | 20（固定） | 全部/未读/公告/告警 | `compact` 布局，仅页码与总数 |
| 配置中心：智能体 | `#/config/agents` | 前端 | 10（10/20/50） | 关键词前端过滤 | 配置数据量小，接口保持全量 |
| 配置中心：模型 | `#/config/models` | 前端 | 10（10/20/50） | 同上 | |
| 配置中心：工具 | `#/config/tools` | 前端 | 10（10/20/50） | 同上 | |
| 配置中心：MCP | `#/config/mcp` | 前端 | 10（10/20/50） | 同上 | |
| 配置中心：技能 | `#/config/skills` | 前端 | 10（10/20/50） | 同上 | 扫描结果保留在内存 |
| 对话会话栏 / 个人中心登录会话 / 后台任务 | 侧栏与弹窗 | 不分页 | — | — | 非表格型小列表，保持现有滚动/加载更多语义 |

### 13.3 后端分页接口（只增字段，兼容旧调用）

新增 `src/AgentHarness.Web/ListPaging.cs`：`Requested`、`Resolve`（默认 20、上限 100、页码收敛到 `1..totalPages`）、`Slice`、`Match`。

| 方法 | 路径 | 新增查询参数 | 响应新增字段 |
| --- | --- | --- | --- |
| GET | `/api/admin/users` | `page`、`pageSize`、`keyword` | `total`、`page`、`pageSize`、`totalPages` |
| GET | `/api/admin/roles` | `page`、`pageSize`、`keyword` | 同上；`roles`/`builtin` 保留 |
| GET | `/api/admin/menus` | `page`、`pageSize`、`keyword` | 同上；`tree` 为分页后的顶层树，`flat` 仍为全量 |

- **兼容性**：未传 `page`/`pageSize` 时 `Slice` 返回全量，`pageSize` 回填为当前条数、`totalPages=1`，旧前端与旧脚本行为不变。
- `page` 越界（含 0、负数、999）由 `Resolve` 收敛到边界页；非法 `pageSize` 收敛到 `1..100`。
- 用户/角色先过滤后分页；`total` 为过滤后的总数，与 `items` 同源，避免 total/items 不一致。
- 菜单分页只对**顶层节点**计数：`total` 为可见顶层数，`tree` 只含当前页顶层节点及其完整子树；`flat` 保持全量，供表单父级下拉使用。
- 菜单关键词筛选：命中的节点连同其整棵子树保留，并补齐所有祖先；筛选后不会出现孤立子节点。过滤只影响 `tree`/`total`，不影响表单使用的 `flat`。
- 日志与通知沿用原有后端分页；`NotificationRepository` 在 count 后把 `page` 收敛到 `totalPages`，两个通知接口均返回 `totalPages`。

### 13.4 前端行为约定

- 搜索/筛选变化统一 `page=1` 后重新加载；搜索框回车与「查询」按钮等价。
- 请求使用递增 `loadSeq` 序号，只接受最后一次请求的响应，快速连点/连续筛选不会用旧响应覆盖新结果。
- 删除或下架导致当前页为空且 `total>0` 时，自动回退到上一页；`total=0` 时隐藏分页条并展示空态。
- 加载中保留分页条（`disabled`），空表不闪现分页；表格 `v-loading` 与分页请求共用同一状态。
- 配置中心的前端分页在关键词/页签/每页条数变化时将对应列表页码重置为 1。
- 分页状态不写入 URL/localStorage，刷新后回到第 1 页（与现有筛选条件一致）。


## 14. 增量契约：全站亮色/暗色主题（2026-12-18）

### 14.1 入口与位置

- 入口位于顶栏右侧工具区、通知铃铛左侧，与用户截图红框中的主题图标位置一致；图标随状态显示太阳（亮色）、月亮（暗色）、显示器（跟随系统）。
- 点击图标打开下拉菜单：`亮色` / `暗色` / `跟随系统`，当前项带勾选与高亮。
- 按钮 `title`/`aria-label` 为 `主题：亮色`、`主题：暗色`、`主题：跟随系统`；菜单项可用键盘上下选择、Enter 确认。
- 不新增菜单、路由、后端接口或数据库字段；主题选择属于本机偏好。

### 14.2 三态与持久化

| 模式 | 存储值 | 行为 |
| --- | --- | --- |
| 亮色 | `light` | 强制 `html` 不带 `dark` 类 |
| 暗色 | `dark` | 强制 `html.dark`（默认值，保持改造前观感） |
| 跟随系统 | `system` | 读取 `prefers-color-scheme`，系统切换时实时跟随，无需刷新 |

- localStorage 键：`ah.theme`；非法值按默认 `dark` 处理。
- 首屏：`frontend/public/theme-init.js` 以同步经典脚本在 `<head>` 中执行，先于样式表与 Vue 应用写入 `html.dark`、`data-theme`、`color-scheme`，避免亮色用户看到暗色闪屏；脚本为同源静态文件，满足现有 CSP `script-src 'self'`，不使用内联脚本。
- 运行期状态集中在 `frontend/src/theme.ts`：`themeMode`、`resolvedTheme`、`setThemeMode()`；`matchMedia` 变化时更新 `resolvedTheme`，组件无需重复注册监听。
- 主题状态不写入 URL、不调用后端；刷新后沿用本机选择。

### 14.3 CSS 变量分层

- `frontend/src/styles.css` 的 `:root` 定义亮色调色板，`html.dark` 覆盖为暗色调色板；Element Plus 暗色变量仍由 `element-plus/theme-chalk/dark/css-vars.css` 在 `html.dark` 下生效，亮色使用 Element Plus 默认亮色变量并按项目主色覆盖。
- 新增语义变量：
  - 文本：`--text-soft`、`--text-dim`、`--accent-soft`、`--accent-text`、`--accent-strong-text`、`--icon-muted`、`--danger-text`；
  - 表面：`--topbar-bg`、`--sidebar-bg`、`--sidebar-bg-solid`、`--composer-bg`、`--surface-solid`、`--surface-solid-2`、`--surface-deep`、`--surface-translucent`、`--surface-translucent-strong`、`--surface-card`、`--dialog-bg`；
  - 代码/阴影/遮罩：`--code-bg`、`--code-text`、`--code-fade`、`--hljs-comment/number/type/var/meta/keyword/string/title`、`--link`、`--shadow-lg`、`--shadow-drawer`、`--shadow-sm`、`--backdrop`、`--glow-1/2`。
- Element Plus 主色：亮色 `#4f5ae0`（白字对比度约 5.4:1），暗色 `#5763f0`（约 4.7:1），并同步 `--el-color-primary-light-*`/`dark-2`，避免默认蓝色派生色混入。
- 原有组件内的深色字面量（侧栏、对话气泡、工具卡片、代码块、diff、配置抽屉、日志详情、登录卡片、通知抽屉等）已替换为上述变量；未替换的中性 `rgba(148,163,184,…)` 作为两种主题下都可用的浅灰填充/描边。

### 14.4 覆盖范围

- 登录页、启动校验页、顶栏、侧栏与折叠浮层、移动端菜单抽屉；
- 工作台首页、对话页（消息气泡、思考过程、工具卡片、代码块、Markdown 表格、diff、输入区、右侧运行面板）；
- 配置中心 5 个页签、技能页、表单抽屉、diff 弹窗、导入/浏览弹窗；
- 日志中心三页签与详情、公告管理、用户/角色/菜单管理、系统维护、个人中心；
- 通知铃铛抽屉、ElMessage/ElMessageBox/下拉/选择器等 Element Plus 浮层；
- 分页条、空态、加载态、窄屏（≤720px）布局。

### 14.5 兼容与限制

- 不改后端接口、数据库与鉴权；主题切换不影响登录态、SSE、配置保存、分页请求。
- 主题仅保存在当前浏览器 localStorage，不跨设备同步；登录页复用上次选择，但登录页本身不放置切换按钮。
- 代码块与 diff 跟随主题使用浅色/深色代码背景，语法高亮颜色由 `--hljs-*` 控制。

## 15. 增量契约：字典与系统参数（2026-12-18）

### 15.1 前端结构

- `字典管理`（`/config/dicts`）与 `系统参数`（`/config/params`）是**独立页面**，由菜单树中的 `config.dicts` / `config.params` 直接路由，不再作为配置中心内部页签；配置中心仅保留智能体/模型/工具/MCP/技能五个页签。页面复用后端菜单下发的页面码与按钮码，无权限时守卫回退，接口同时 403。
- 独立页直接复用 `DictAdmin.vue` / `ParamAdmin.vue` 的内联模式（`inline`），页头、搜索、分页、弹窗与主题样式与其它独立页保持一致；深链、刷新、前进后退均由现有 Hash 路由守卫处理。
- `frontend/src/dicts.ts`：登录后拉取 `/api/dicts` 并缓存类型/项；`reloadDicts()` 在管理端保存后刷新；`dictLabel/dictColor/dictItems` 统一提供“字典优先 + 调用方回退”的读取方式。
- `DictTag.vue`：状态标签组件，props 为 `code/value/fallback/type/size/effect`；标签色来自字典项 `tagColor`，字典不可用时自动退回静态文案。
- 通知抽屉、公告管理、日志中心已迁移到字典标签；`features.dicts.enabled=false` 时整体回退到原静态映射，行为与旧版本一致。
- 窄屏：类型/字典项在 ≤1100px 折为单列，≤720px 使用移动端抽屉导航；表格横向滚动由 Element Plus 容器承担，页面本身不产生横向溢出。

### 15.2 管理页交互

- 字典管理：左侧类型分页 + 搜索，右侧字典项分页 + 搜索；新增/编辑弹窗支持树形父级、标签色、排序、启停与备注；树形预览按 `/api/dicts/{code}` 展示层级。
- 系统参数：分组筛选 + 关键字搜索 + 分页；新增/编辑弹窗按值类型提示，secret 值不回显（留空保留原密文）；预览弹窗展示脱敏值与元信息。
- 保存成功后同时刷新本地列表与全局字典缓存，状态标签无需刷新页面即可更新。

### 15.3 兼容与限制

- 新增接口只增不改，旧的 5 个配置页签、登录、SSE、主题、通知、分页与日志行为保持不变。
- 字典缓存为单进程快照，多实例部署时其他实例需等待自身缓存失效（当前项目单实例）。
- 树形字典移动父级不会级联重写子节点路径，需从根到叶调整。

## 16. 增量契约：模型档案 API Key（2026-12-18）

### 16.1 字段与接口

| 变化 | 位置 | 兼容性 |
| --- | --- | --- |
| 请求新增 `apiKey` / `clearApiKey` | `POST/PUT /api/admin/models` | 追加字段；旧客户端不传时保持原密钥 |
| 响应新增 `hasApiKey` / `apiKeyMasked` | `GET /api/admin/models`、`AdminModelDto` | 追加字段；不返回明文 |
| `POST /api/admin/models/test` | 草稿测试连接 | 新增；权限 `models.view/create/edit` 任一 |
| `POST /api/admin/models/{name}/test` | 已保存档案测试连接 | 新增；从 `ApiKeyCipher` 解密后调用 |
| `ah_models.ApiKeyCipher` | 数据库 | 新增可空 TEXT 列，CodeFirst 自动加列；旧行保持 NULL，继续走 `apiKeyEnv` |

### 16.2 行为约定

- 新增云端厂商（`openai` / `azure-openai` / `deepseek` / OpenAI 兼容）必须能解析到密钥；Ollama / Mock 可无密钥。
- 编辑时 `apiKey` 留空或不传 = 保留原密文；`clearApiKey=true` = 显式清除；两者同时出现返回 400。
- 密钥使用 `SecretProtector`（AES-GCM）加密，列表只显示掩码；`keySource=模型档案密钥` 表示运行时使用档案密钥。
- 测试连接返回 `{ok, provider, model, keySource, latencyMs, message|error}`；错误信息会脱敏 Key。
- 前端兼容 provider 别名（`openai-compatible` / `custom` / `azure`），编辑旧别名档案不会误报“请选择已注册的厂商”。
