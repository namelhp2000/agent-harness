# 配置参考

配置文件默认是 **Web 项目内** 的 `src/AgentHarness.Web/appsettings.json`（环境覆盖文件同目录），可用 `--config <path>` 或 `HARNESS_CONFIG` 覆盖。CLI 通过仓库根自动定位到该文件；发布时 Web 项目会把 appsettings 复制到输出目录，运行时从 `AppContext.BaseDirectory` 回退读取。旧的仓库根 `appsettings.json` 仍作为兼容候选。
配置中的密钥字段不存在：**密钥只能来自环境变量**。

配置按 appsettings 方式分层加载：

1. `appsettings.json`；
2. `appsettings.{HARNESS_ENVIRONMENT 或 ASPNETCORE_ENVIRONMENT}.json`（可选，深度合并，数组整体覆盖）；
3. `HARNESS_CFG__<Section>__<Key>` 通用环境变量（如 `HARNESS_CFG__Web__Port=5180`、`HARNESS_CFG__Tools__Shell__Enabled=true`），值按 JSON 字面量解析；
4. `HARNESS_*` 兼容环境变量；
5. 数据库中的智能体/工具/MCP/技能配置（首次由 appsettings seed，之后以数据库为准）。

优先级：代码默认值 < `appsettings.json` < `appsettings.{环境}.json` < 环境变量 < 数据库配置。

> **部署级例外（高于数据库）**：模型端点与工具总开关属于部署环境事实，下列变量在数据库覆盖之后**再次生效**：
> `HARNESS_MODEL_PROVIDER`、`HARNESS_MODEL`、`HARNESS_BASE_URL`、`HARNESS_API_VERSION`、
> `HARNESS_ENABLE_SHELL`、`HARNESS_ENABLE_HTTP`、`HARNESS_ENABLE_TODO`、`HARNESS_ENABLE_AGENT_MODE`、
> `HARNESS_MAX_PARALLEL_TOOL_CALLS`（该字段不在智能体档案的管理端 DTO 中，只能由部署配置决定）。
> 其余 `HARNESS_CFG__*` / `HARNESS_*` 仍低于数据库，避免覆盖管理端的档案与工具编辑。
> 实现见 `ConfigLoader.ApplyDeploymentOverrides`，Web 启动、配置热重载、管理端预览与 CLI 均在同一位置调用。

## 1. 顶层结构

```json
{
  "version": 2,
  "model": { },
  "models": { "fast": { } },
  "agent": { },
  "defaultAgent": "default",
  "agents": { "researcher": { } },
  "tools": { },
  "skills": { },
  "memory": { },
  "database": { },
  "sessions": { },
  "approval": { },
  "compaction": { },
  "telemetry": { },
  "web": { },
  "messageInjection": { },
  "loopAgent": { },
  "backgroundAgents": { },
  "logs": { },
  "mcpServers": [ ],
  "plugins": { }
}
```

## 2. 模型

### `model`（默认模型）

| 字段 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `provider` | string | `openai` | `openai` / `azure-openai` / `azure` / `deepseek` / `ollama` / `openai-compatible` / `mock`；插件可注册更多 |
| `model` | string | `gpt-4o-mini` | 模型名；Ollama 留空或仍为 `gpt-4o-mini` 时归一化为 `llama3.2` |
| `baseUrl` | string | `https://api.openai.com/v1` | OpenAI 兼容端点；Azure 可留空并使用 `AZURE_OPENAI_ENDPOINT`；Ollama 默认 `http://localhost:11434/v1` |
| `apiVersion` | string | `2024-10-21` | Azure OpenAI 使用 |
| `timeoutSeconds` | int | `180` | 单次 HTTP 超时 |
| `maxRetries` | int | `2` | 429/5xx/超时重试次数 |
| `extraHeaders` | object | `{}` | 附加请求头（非敏感） |
| `apiKeyEnv` | string | null | 密钥所在环境变量名；留空使用 provider 内置回退链 |
| `description` | string | null | 说明 |

> `apiKey` 只存在于数据库档案与管理接口，**不写入 appsettings**（`ModelSettings.ApiKey` 标记 `[JsonIgnore]`，且仅由运行时解密注入）。

### `models`（具名模型档案）

键是档案名，值同上。智能体通过 `agent.model` / `agents.<id>.model` 引用，因此同一实例内不同智能体可以使用不同 provider、model、endpoint 与密钥。`default` 始终指向根 `model`（环境变量覆盖只作用于它）。

模型档案同时持久化到数据库表 `ah_models`，可在配置中心「模型」页或 `/api/admin/models` 增删改。密钥支持两种来源：

- **档案内直接保存**：管理接口接收 `apiKey`，使用 `SecretProtector`（AES-GCM，`enc:v1:` 前缀）加密后写入 `ah_models.ApiKeyCipher`；数据库不保存明文，列表/详情只返回 `apiKeyMasked`（如 `sk-u******1234`）。
- **环境变量引用**：`apiKeyEnv` 只保存变量名，由运行时解析。

数据库存在模型档案时以数据库为准，`appsettings` 负责首次 seed 与兜底。

`supportsVision` 也随档案入库（`ah_models.SupportsVision`，可空）：null 表示按 provider 默认（mock=true，其它=false），true/false 为显式声明。配置中心「模型」页的「图片输入能力」与智能体页的模型下拉徽标读取同一字段，`/api/admin/models` 会原样返回。

### 密钥引用与解析顺序

0. 数据库档案内保存的密钥（解密后注入，来源标记「模型档案密钥」）；
1. `model.apiKeyEnv` / `models.<name>.apiKeyEnv` 指定的环境变量；
2. `HARNESS_API_KEY`；
3. provider 专属变量（`OPENAI_API_KEY` / `DEEPSEEK_API_KEY` / `AZURE_OPENAI_API_KEY` / `OLLAMA_API_KEY`）；
4. 常见 OpenAI 兼容变量回退。

`GET /api/config` 与 `/api/admin/models` 会返回 `hasCredentials` 与 `apiKeySource`，模型列表额外返回 `hasApiKey` / `apiKeyMasked`；均不会返回密钥明文。

保存与编辑语义（`POST/PUT /api/admin/models`）：

| 场景 | 行为 |
| --- | --- |
| 新增云端厂商（openai / azure-openai / deepseek / OpenAI 兼容） | 必须能从 `apiKey`、已保存密文或 `apiKeyEnv` 解析到密钥，否则 400 |
| 新增 Ollama / Mock | 允许无密钥 |
| 编辑时 `apiKey` 留空或不传 | 保留原密文，不会误清空 |
| `clearApiKey=true` | 显式清除已保存密钥，允许保存（运行时回落到环境变量/Mock） |
| `apiKey` 与 `clearApiKey` 同时出现 | 400，提示二选一 |
| 保存前测试连接 | `POST /api/admin/models/test`（草稿）与 `POST /api/admin/models/{name}/test`（已保存） |

### 模型环境变量

| 变量 | 说明 |
| --- | --- |
| `HARNESS_MODEL_PROVIDER` | 覆盖默认模型 provider |
| `HARNESS_MODEL` | 覆盖默认模型名 |
| `HARNESS_BASE_URL` | 覆盖默认端点 |
| `HARNESS_API_VERSION` | Azure api-version |
| `HARNESS_API_KEY` | 通用密钥，优先级仅次于档案密钥与 `apiKeyEnv` |
| `OPENAI_API_KEY` / `DEEPSEEK_API_KEY` / `AZURE_OPENAI_API_KEY` | 按 provider 回退 |
| `AZURE_OPENAI_ENDPOINT` | Azure 端点（当 `baseUrl` 为空时） |
| `HARNESS_OLLAMA_MODEL` / `OLLAMA_MODEL` | Ollama 模型名，优先于 appsettings |
| `HARNESS_OLLAMA_BASE_URL` / `OLLAMA_BASE_URL` / `OLLAMA_HOST` | Ollama 地址，优先于 appsettings；`OLLAMA_HOST` 可只写 `主机:端口` |
| `OLLAMA_API_KEY` | 可选的远程 Ollama 网关鉴权；本地 Ollama 不需要 |

> 未检测到密钥时自动回退到离线 `MockChatClient`，并在日志中告警。**Ollama 例外**：默认不要求密钥，会直接连接；若远程网关需要鉴权，可设置 `HARNESS_API_KEY` 或 `OLLAMA_API_KEY`（作为 Bearer）。

### Ollama（本地或远程）

最小配置（`appsettings.json`）：

```json
{
  "model": {
    "provider": "ollama",
    "model": "llama3.2",
    "baseUrl": "http://localhost:11434/v1",
    "timeoutSeconds": 300
  }
}
```

也可以声明具名档案，再用 `agent.model` 引用：

```json
{
  "models": {
    "ollama": {
      "provider": "ollama",
      "model": "qwen2.5:7b",
      "baseUrl": "http://192.168.1.20:11434/v1"
    }
  },
  "agent": { "model": "ollama" }
}
```

环境变量方式（不需要改配置文件）：

```bash
# 本地
export HARNESS_MODEL_PROVIDER=ollama
export HARNESS_MODEL=llama3.2
export HARNESS_BASE_URL=http://localhost:11434/v1

# 远程（二选一；HARNESS_OLLAMA_BASE_URL 对所有 Ollama 模型档案生效）
export HARNESS_OLLAMA_BASE_URL=http://192.168.1.20:11434
# 或 export OLLAMA_HOST=192.168.1.20:11434

# 可选：远程网关鉴权
# export OLLAMA_API_KEY=***

dotnet run --project src/AgentHarness.Cli -- --prompt "你好"
```

地址与模型名归一化规则：

| 输入 | 结果 |
| --- | --- |
| `baseUrl` 为空、仍是 `https://api.openai.com/v1`，或使用 `ollama` provider 未写地址 | `http://localhost:11434/v1` |
| `OLLAMA_HOST=192.168.1.20:11434` | `http://192.168.1.20:11434/v1` |
| `http://host:11434` / `http://host:11434/` | 补成 `http://host:11434/v1` |
| `http://host:11434/v1/chat/completions` | 去掉 `/chat/completions`，保留 `/v1` |
| 显式路径 `http://host/ollama`（反向代理前缀） | 原样保留 |
| `model` 为空或仍为通用默认 `gpt-4o-mini` | `llama3.2` |

优先级：`HARNESS_OLLAMA_BASE_URL` > `OLLAMA_BASE_URL` > `OLLAMA_HOST` > appsettings；模型名同理 `HARNESS_OLLAMA_MODEL` > `OLLAMA_MODEL` > appsettings > `llama3.2`。具名档案的环境覆盖也可用通用写法：`HARNESS_CFG__Models__ollama__Model`、`HARNESS_CFG__Models__ollama__BaseUrl`。

连接失败时错误信息会包含实际请求地址、provider/模型名和 Ollama 排查提示（`ollama serve`、`ollama pull <model>`、默认端口 11434），并保留重试日志。

### 接入真实 Ollama 的条件

1. 安装 Ollama（Linux/macOS/Windows），确保 `ollama --version` 可执行。
2. 启动服务：`ollama serve`，默认监听 `127.0.0.1:11434`。
3. 拉取模型：`ollama pull llama3.2`（或 `qwen2.5:7b` 等），`ollama list` 能看到对应 tag。
4. 验证 OpenAI 兼容端点：`curl http://localhost:11434/v1/models` 返回模型列表；对话端点为 `/v1/chat/completions`。
5. 远程访问：在 Ollama 服务端设置 `OLLAMA_HOST=0.0.0.0:11434`（或使用反向代理），放通防火墙；Docker 部署需映射 `-p 11434:11434`。
6. 如通过带鉴权的网关暴露，设置 `HARNESS_API_KEY` 或 `OLLAMA_API_KEY`；Ollama 本身默认不校验密钥。
7. 模型需支持工具调用时，Agent 的工具循环才能生效；纯文本模型仍可对话，但不会发起工具调用。

## 3. 默认智能体 `agent`

| 字段 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `name` | string | `HarnessAgent` | 智能体名称 |
| `description` | string | null | 说明（Web/CLI 展示） |
| `model` | string | `default` | 引用的模型档案 |
| `instructions` | string | null | 系统指令；为空使用内置 `DefaultInstructions` |
| `instructionsFile` | string | null | 指令文件（相对仓库根）；`instructions` 优先 |
| `mode` | string | `execute` | 初始模式：`execute` / `plan`（plan 下拦截副作用工具） |
| `maxIterations` | int | `12` | 单轮最多模型往返 |
| `maxToolCalls` | int | `40` | 单轮最多工具调用 |
| `maxToolResultChars` | int | `32000` | 单条工具结果截断 |
| `toolTimeoutSeconds` | int | `120` | 单次工具执行超时 |
| `runTimeoutSeconds` | int | `3600` | 单轮运行墙钟预算（1 小时）；`0` 表示不限制。超时后在两次模型调用/工具批次之间协作式收尾（保留历史与检查点），发 `WarningEvent` 且 `run_complete.timedOut=true`；不会中断在途工具（在途工具受 `toolTimeoutSeconds` 约束）。反问/审批等待期间预算暂停，等待用户不计入。运行期可被系统参数 `agent.runTimeoutSeconds` 覆盖（优先级：档案/appsettings < 系统参数；`HARNESS_RUN_TIMEOUT_SECONDS` 仅用于测试缩短） |

| `maxParallelToolCalls` | int | `1` | 只读工具同批最大并行度（1-16）；1 保持串行 |
| `toolMaxRetries` | int | `0` | 只读且并行安全工具的瞬时失败重试次数（0-3） |
| `temperature` | double? | `0.3` | 模型温度 |
| `maxOutputTokens` | int? | null | 最大输出 token |
| `compactionTokenBudget` | int | `48000` | 历史压缩预算 |
| `enableAgentMode` | bool | `true` | 启用 plan/execute 模式跟踪 |
| `enableTodo` | bool | `true` | 启用 Todo 提供器 |
| `enableMemory` | bool | `true` | 启用文件记忆 |
| `enableSkills` | bool | `true` | 启用技能 |
| `enableCompaction` | bool | `true` | 启用历史压缩 |
| `showReasoning` | bool | `true` | 是否向前端推送模型思考过程（`reasoning_delta`）；关闭后不推送但会话仍持久化 |
| `tools` | object | `{}` | 工具选择，见下 |
| `skills` | object | `{}` | 技能选择，见下 |
| `mcpServers` | string[] | `[]` | 可用 MCP 服务器；空表示全部启用项；`["none"]` 表示完全不加载 MCP |

工具沙箱（`IToolSandbox`）不是环境变量开关：默认 `ProcessToolSandbox` 由代码装配，
宿主可在 `HarnessOptions.Sandbox` 注入自定义实现（容器 / bubblewrap 等）。
`run_command` 与 `run_skill_script` 都通过该契约执行；缺少实现时后者会被拒绝（`SANDBOX_UNAVAILABLE`）。

### 工具选择 `agent.tools` / `agents.<id>.tools`

| 字段 | 说明 |
| --- | --- |
| `include` | 允许的工具名模式（`*` 通配）；档案为空继承全局，非空覆盖全局 |
| `exclude` | 排除的工具名模式（优先级高于 include）；始终与全局黑名单合并 |
| `excludeCategories` | 排除类别：`file` / `shell` / `network` / `mcp` / `skill` / `todo` / `memory` / `system`；始终与全局合并 |

过滤器作用于静态工具、插件工具与 MCP 工具合并后的结果（即 `include` 里没有 `demo__*` 时，即使档案连了 MCP，其工具也不会出现）。系统技能工具（`list_skills` / `load_skill` / `read_skill_resource` / `run_skill_script`）**不受**该过滤器影响，由技能可见性与 `enableScripts` 决定。

### 运行时优先级（2026-12-17 复核）

1. 模块开关优先：`enableTodo` / `enableMemory` / `enableAgentMode` / `enableBackgroundAgents` / `enableSkills` 为 `false` 时，对应提供器不装配，`include` 中写了相关工具也不会出现（`planner` 的 `memory_*` 即属此类）。
2. 工具：`excludeCategories` → `exclude` → `include` 依次判定，任一不通过即不暴露；全局排除与档案排除取并集。
3. 技能：`mode` 决定集合（`inherit` / `all` / `selected` / `off`），`names` 只按名称精确匹配；技能为空时不注入任何技能工具。
4. MCP：`mcpServers: []` 表示继承（连接全部已启用服务器），`["none"]` 表示一个都不连；`skills.mcpSources` 只控制“MCP 来源技能”，不影响 MCP 工具本身。
5. 入口校验：`/api/meta?agent=未知` 回退默认档案；`POST /api/chat` 显式传入未知或已禁用的 `agent` 返回 400，避免静默以默认档案权限运行。
6. plan 模式：工具仍出现在工具表中，运行时会拒绝 `RequiresApproval` 工具并回填错误，不进入审批流程。

### 技能选择 `agent.skills` / `agents.<id>.skills`

| 字段 | 说明 |
| --- | --- |
| `mode` | `inherit`（沿用全局基线）/ `all`（全部可见技能）/ `selected`（仅 `names`）/ `off`（关闭）。为空表示旧配置，仍按 `include/exclude` 遗留语义运行，启动时会被迁移 |
| `names` | `selected` 模式的显式技能名清单（集合语义、按名称匹配、不支持通配） |
| `include` / `exclude` | **旧字段**：技能名白/黑名单（`*` 通配）、`["none"]` 表示关闭。仅当 `mode` 为空时生效；迁移后清空 |
| `additionalPaths` | 档案额外追加的技能目录（相对仓库根），与全局 `paths` 取并集 |
| `mcpSources` | 该档案可用的 MCP 技能服务器；留空继承全局，`["none"]` 显式清空；`none` 必须单独使用（服务端校验） |
| `enableScripts` | 覆盖全局脚本开关（可空）；旧的 `run_skill_script` 工具排除在迁移时转换为 `false` |

> 绑定只回答“启用哪些技能”。配置中心技能页提供「技能库 / 智能体绑定」两个视图；智能体表单的技能区为四态单选（跟随全局 / 全部可用 / 仅选择 / 关闭），选择“仅选择”时使用显式勾选清单，不再支持通配。旧档案在打开表单或技能页时会提示“旧规则待迁移”，保存后固定为显式清单，**之后新增技能不会自动纳入**。新增技能工具（`list_skills` 等）是系统工具，不在工具页出现，也不能被工具开关关闭。

## 4. 智能体档案 `agents`

```json
"agents": {
  "researcher": {
    "name": "只读研究员",
    "description": "只做调查与总结",
    "model": "default",
    "instructions": "……",
    "mode": "execute",
    "maxIterations": 8,
    "maxToolCalls": 20,
    "maxToolResultChars": 16000,
    "toolTimeoutSeconds": 60,
    "runTimeoutSeconds": 3600,
    "temperature": 0.2,
    "maxOutputTokens": 2000,
    "compactionTokenBudget": 32000,
    "enableAgentMode": true,
    "enableTodo": true,
    "enableMemory": false,
    "enableSkills": true,
    "enableCompaction": true,
    "tools": { "include": [], "exclude": [], "excludeCategories": ["shell"] },
    "skills": { "include": ["workspace-*"], "exclude": [], "additionalPaths": [] },
    "mcpServers": ["demo"]
  }
}
```

所有字段可空：未设置时继承默认 `agent` 与全局配置。`defaultAgent` 指定默认档案；不存在时回退到 `default`。

## 5. 工具 `tools`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `workspaceRoot` | `workspace` | 文件工具沙箱根目录 |
| `enableFileTools` | `true` | 文件工具总开关 |
| `enableShellTool` | `false` | 命令执行开关（`shell.enabled` 也可开启） |
| `enableHttpTool` | `true` | HTTP 抓取开关 |
| `enableTodo` | `true` | Todo 提供器开关 |

### `tools.file`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 文件工具开关 |
| `enableWrite` | `true` | 暴露 `write_file` / `create_directory`（需审批） |
| `enableDelete` | `true` | 暴露 `delete_file`（需审批） |
| `maxReadBytes` | `2000000` | 单文件读取上限 |
| `maxSearchResults` | `300` | 搜索结果上限 |

### `tools.shell`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `false` | 命令执行开关 |
| `timeoutSeconds` | `60` | 超时 |
| `maxOutputChars` | `20000` | 输出截断 |
| `deniedPatterns` | `[]` | 禁止的命令片段；为空使用内置黑名单 |
| `allowedCommands` | `[]` | 允许的命令前缀；为空表示除黑名单外都允许 |

### `tools.http`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | HTTP 工具开关 |
| `maxChars` | `12000` | 响应截断 |
| `timeoutSeconds` | `25` | 超时 |
| `allowedHosts` | `[]` | 允许主机（支持 `*.example.com`）。为空时只允许公网地址，回环/私网/链路本地/云元数据地址会被拒绝；需要访问内网时显式列出主机 |

### `tools.time`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 时间工具开关 |
| `defaultTimezone` | `""` | IANA 时区，如 `Asia/Shanghai` |

### `tools.sandbox`

进程级受控沙箱（命令/技能脚本共用）。管理端「系统维护 → 工具沙箱」修改的值写入数据库
`ah_meta`（key=`tools.sandbox`），优先级高于 appsettings；保存前校验路径与限额，保存后热生效。

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `implementation` | `process` | `process`（内置进程级）/ `custom`（插件注册的实现） |
| `customProvider` | `""` | `implementation=custom` 时的注册名；未注册会被校验拒绝 |
| `workspaceRoot` | `""` | 沙箱根目录；空表示沿用 `tools.workspaceRoot`。仓库外路径属于危险配置，需二次确认 |
| `environmentWhitelist` | `[]` | 允许继承的环境变量；空表示内置白名单。含 KEY/TOKEN/SECRET/PASSWORD 等属于危险配置 |
| `maxStdoutChars` / `maxStderrChars` | `200000` | 输出上限（1024-10000000） |
| `defaultTimeoutSeconds` | `60` | 请求未指定超时时的默认值（1-3600） |
| `maxTimeoutSeconds` | `600` | 单次执行最长超时，不能小于默认值 |

危险配置（仓库外根目录 / 敏感环境变量 / 超大限额 / 自定义实现）保存时要求
`confirm=true` 且 `confirmText=SANDBOX`；保存后热重载失败会自动回滚数据库值。

## 6. 技能 `skills`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 总开关 |
| `paths` | `[]` | 兼容旧配置的目录列表 |
| `sources` | `[]` | `[{ "type": "directory", "path": "skills", "enabled": true }]`；内置 `directory` / `inline` / `mcp` / `class`，`options` 传自定义参数（MCP 用 `options.server`） |
| `inline` | `[]` | 内联技能：`{ name, description, body, enabled }` |
| `include` / `exclude` | `[]` | **旧字段**：全局技能名白/黑名单（`*` 通配 / `none`）。仅当档案 `skills.mode` 为空时作为遗留语义生效；新配置请使用档案级 `mode/names` |
| `builtinVisibleToAgents` | `true` | 内置技能是否默认对每个档案可见；`false` 时 `inherit/all` 档案不再自动获得 `builtin` 技能（`selected` 显式选中不受影响）。环境变量：`HARNESS_CFG__Skills__BuiltinVisibleToAgents=false` |
| `enableScripts` | `true` | 是否允许执行 `scripts/` |
| `requireApprovalForScripts` | `true` | 脚本执行是否需要审批 |
| `maxBodyChars` | `24000` | 单技能正文上限 |
| `scriptTimeoutSeconds` | `60` | 脚本超时 |

**数据库托管与配置文件的关系**：配置中心的「扫描与接入设置」把来源写入 `ah_skills`（`SkillConfigEntity`），加载配置时按下列规则合并，配置文件不需要手工同步：

| 行 `kind` | 合并结果 | 说明 |
| --- | --- | --- |
| `directory` | 覆盖 `skills.paths` 与 `type=directory` 的 `sources` | 启用行的 `path` 组成扫描目录列表；删除最后一行会清空扫描目录 |
| `inline` | 覆盖 `skills.inline` | 正文直接写入配置，不落磁盘 |
| `mcp` | 覆盖同服务器的 `type=mcp` 来源 | `path` 存 MCP 服务器名；停用行会覆盖并停用配置文件中的同名来源，删除行后配置文件来源恢复 |

`class` 技能与其它插件来源没有数据库行，来源页只读展示（`integrations`），由 `appsettings` / 插件注册决定。接口仍兼容旧调用：`POST/PUT /api/admin/skills` 的 `kind` 由 `directory|inline` 扩展为 `directory|inline|mcp`，老客户端不受影响。

### 来源归类与重名优先级

技能按来源归类（`AgentSkill.Origin`）：

| origin | 判定方式 |
| --- | --- |
| `builtin` | 位于名为 `skills` 的内置扫描目录下（不含 `imported/`） |
| `imported` | 位于扫描目录的 `imported/` 子目录（zip / Git 导入的落地位置） |
| `external` | 档案 `additionalPaths` 或额外目录来源 |
| `inline` | 配置中心内联技能 |
| `mcp` | MCP 技能源 |
| `class` | C# 类技能 |

同名技能按固定优先级只保留一个生效版本：

```
inline (0) > imported (1) > external (2) > builtin (3) > mcp (4) > class (5)
```

被覆盖的版本不会删除，加载时会记录冲突（配置中心技能页展示“生效 / 被覆盖”），导入接口也会在返回结果里给出 `conflicts`。目录扫描已按路径排序，同一目录内的重名结果稳定。

### 开源技能导入（SKILL.md / zip / Git）

- **目录格式**：与 Anthropic Agent Skills / agentskills.io 一致——技能目录内含 `SKILL.md`（YAML frontmatter 至少包含 `name`、`description`），可选 `scripts/`（可执行脚本）与任意资源文件（如 `references/`、`REFERENCE.md`）。
- **目录扫描**：`skills.paths` / `skills.sources` 指向的目录会被递归扫描 `**/SKILL.md`；把开源技能目录直接放到 `skills/` 下即可被发现，无需改代码。
- **zip 导入**：`POST /api/admin/skills/import/zip`（multipart，字段名 `file`），或配置中心“技能 → 导入技能 → 上传 zip 包”。压缩包内可包含一个或多个技能目录。
- **Git 导入**：`POST /api/admin/skills/import/git`，请求体 `{ "url": "https://github.com/anthropics/skills", "path": "skills/pdf" }`；`path` 可省略（导入仓库内全部技能）。仅支持 http/https，浅克隆 `depth=1`，超时 180 秒。
- **落地位置**：统一导入到第一个技能扫描路径下的 `imported/<技能名>`（默认 `skills/imported/pdf`），导入后立即重建运行时，无需重启。
- **安全限制**：zip 解压拒绝 `..` 路径逃逸，压缩包与解压体积上限 200 MB；技能名会规范化为 `[A-Za-z0-9_.-]`。
- **脚本执行**：`.sh/.bash/.py/.js/.mjs/.ps1/.cmd/.bat` 分别使用 bash / python3 / node / pwsh / cmd 执行，受 `enableScripts`、`requireApprovalForScripts`、`scriptTimeoutSeconds` 约束。

## 7. 记忆、会话与数据库

### `memory`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 文件记忆开关 |
| `directory` | `.harness/memory` | 记忆目录 |
| `maxFilesPerSession` | `200` | 每会话最多注入的文件数 |

### `sessions`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 会话开关 |
| `store` | `database` | `database`（SqlSugar）/ `file` / `memory`；数据库关闭时 `database` 自动回退 `file` |
| `directory` | `.harness/sessions` | 文件存储目录（仅 `store=file` 使用） |
| `autoSave` | `true` | 运行结束后保存 |
| `checkpointEachStep` | `true` | 每个模型/工具步骤后落盘（数据库或文件均支持，崩溃恢复） |
| `enableEventSourcing` | `true` | 追加式会话事件（仅 `store=database`）：事件 + 快照，支持重启/断流/回退后重放；关闭时仅按投影 payload 读写 |
| `eventSnapshotEvery` | `50` | 每新增多少条事件写一次快照（5-500）；历史被压缩/整体替换时立即写快照 |

### `database`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 总开关；关闭后配置管理 API 只读，会话/审批回退文件 |
| `provider` | `sqlite` | `sqlite` / `mysql` / `postgresql` / `sqlserver` / `oracle` |
| `connectionString` | `Data Source=.harness/harness.db` | SQLite 相对路径以仓库根为基准；其它数据库填标准连接串 |
| `autoMigrate` | `true` | 启动时 CodeFirst 建库建表 |
| `seedFromConfig` | `true` | 首次启动把 appsettings 中的智能体/工具/MCP/技能/审批规则写入数据库 |

数据库表共 23 张：配置（`ah_agents`、`ah_models`、`ah_tools`、`ah_mcp_servers`、`ah_skills`、`ah_approval_rules`、`ah_sessions`、`ah_session_events`、`ah_session_snapshots`、`ah_meta`）、
认证/RBAC（`ah_users`、`ah_roles`、`ah_user_roles`、`ah_role_permissions`、`ah_menus`、`ah_role_menus`、`ah_user_menus`、`ah_role_parents`、`ah_auth_sessions`、`ah_auth_audit`、`ah_password_history`）、
日志（`ah_error_logs`、`ah_operation_logs`）。完整字段见 [data-dictionary.md](data-dictionary.md)，schema 版本 v20。

种子数据已改为分层声明式文件，按 `seed.profile` 选择 core/platform/content/demo；详见第 21 节。

### 7.1 切换数据库

```bash
# PostgreSQL
HARNESS_DB_PROVIDER=postgresql \
HARNESS_DB_CONNECTION="Host=127.0.0.1;Port=5432;Database=agentharness;Username=harness;Password=***" \
dotnet run --project src/AgentHarness.Web

# SQL Server
HARNESS_DB_PROVIDER=sqlserver \
HARNESS_DB_CONNECTION="Server=127.0.0.1,1433;Database=AgentHarness;User Id=sa;Password=***;TrustServerCertificate=True;Encrypt=False" \
dotnet run --project src/AgentHarness.Web
```

切换 provider 不会自动搬迁旧库数据；需要新建目标库后重新 seed，或自行做数据迁移。

### 7.2 Provider 差异与 SQL Server 兼容

| 项 | SQLite | SQL Server | MySQL / PostgreSQL |
| --- | --- | --- | --- |
| 字符串 | `varchar(n)` | `nvarchar(n)`（`SqlServerCodeFirstNvarchar=true`） | `varchar(n)` / `text` |
| 长文本 | `TEXT` | 启动时由 `TEXT` **ALTER 为 `nvarchar(max)`** | `TEXT` / `longtext` |
| 布尔 | `bit` | `bit` | `tinyint(1)` / `boolean` |
| 自增主键 | `AUTOINCREMENT` | `IDENTITY(1,1)` | `AUTO_INCREMENT` / `serial` |
| 时间 | `datetime` | `datetime2` / `datetimeoffset` | `datetime` / `timestamp` |
| 标识符引用 | `"列"` | `[列]`（Key/Value/Action/Level 等保留字由 SqlSugar 自动引用） | 反引号/双引号 |

SQL Server 专项处理：

1. `TEXT/ntext` 不支持默认值、不能建索引、非 Unicode；`ah_sessions.PayloadJson` 已移除数据库默认值（由应用写入 `"{}"`）。
2. `ah_error_logs.StackTrace` 改为大文本，避免 `varchar(8000)` 与其余列相加超过 8060 字节行限制。
3. 启动时 `HarnessDatabase.ApplySqlServerTextCompatibility()` 将 15 个大文本列原地升级为 `nvarchar(max)`，已是该类型时跳过；需要 `ALTER TABLE` 权限。
4. 唯一索引最大宽度 128 字符（`nvarchar` 约 256 字节），低于 SQL Server 900 字节限制；大文本列均不在索引中。
5. CodeFirst 只建表/加列/建索引，不删除已有列；跨 provider 切换请使用新库或手工迁移。
6. `MoreSettings.SqlServerCodeFirstNvarchar=true`：字符串列统一生成 `nvarchar(n)`，避免中文按 `varchar` 排序规则丢失。
7. **默认值单引号归一化**：SqlSugar 的 SQL Server 模板会统一包一层引号（`DEFAULT '{2}'`），
   而实体注解里的字符串默认值本身带引号（`'default'`、`''`）。启动时通过
   `HarnessDatabase.NormalizeSqlServerColumnDefault()` 剥掉一层，否则会生成
   `DEFAULT ''default''`，SQL Server 报“约束 'TABLE' 的定义中有语法错误”（错误 142）。
   SQLite/MySQL/PostgreSQL 不受影响。
8. 读取 `schema.version` 前先用 `DbMaintenance.IsAnyTable` 判断 `ah_meta` 是否存在，
   全新 SQL Server 库不再产生“对象名 'ah_meta' 无效”的多余异常。
9. 静态 DDL 快照见 [sqlserver-schema.sql](sqlserver-schema.sql)：21 张历史表、主键、默认值、描述与索引；v15 新增的字典/参数 3 张表以 [data-dictionary.md](data-dictionary.md) 为准（v16 仅补授菜单，无表结构变更）；
   生成过程不连接数据库，实体变更后需同步更新。

> 验证状态：已在 Debian 13 上安装 SQL Server 2022 Developer Edition（16.0.4315.2）并完成真实实例验证：
> CodeFirst 建 24 张表、种子执行、登录、配置读写、会话/日志写入、重启恢复均通过；
> 启动步骤、连接串与注意事项见 [sqlserver-runbook.md](sqlserver-runbook.md)。
> 静态审计仍保留（`SQL Server 映射静态审计` + `SQL Server DDL 静态审计`，离线自测 59/59 通过），
> 覆盖 TEXT 默认值、TEXT 索引、唯一索引宽度、默认值引号、表名复数/约束名与保留字引用；
> SQLite 已完整实测 456/456。

## 8. 审批 `approval`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `mode` | `readonly` | `readonly` 逐个询问 / `all` 全部放行 / `deny` 全部拒绝 |
| `rules` | `[]` | 静态规则：`{ "tool": "write_*", "category": "file", "decision": "allow" }` |
| `rulesPath` | `.harness/approval-rules.json` | 持久化规则文件（数据库关闭时使用） |
| `persistRules` | `true` | 是否持久化“总是允许/拒绝” |

规则优先级高于模式；拒绝规则优先于允许规则。`tool` 与 `category` 至少填一个。
数据库启用时，运行时记住的规则写入 `ah_approval_rules`，静态 `approval.rules` 会在首次 seed 时导入。

## 9. 压缩 `compaction`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 总开关 |
| `strategy` | `sliding` | `sliding` / `summarize` / `toolResults` / `pipeline` |
| `tokenBudget` | `48000` | 触发压缩的估算 token |
| `minRetainedMessages` | `6` | 至少保留消息数 |
| `maxSummaryChars` | `2000` | 摘要最大长度 |
| `summaryPrompt` | null | 自定义摘要提示词（`summarize` 策略） |
| `contextWindowTokens` | `128000` | 模型上下文窗口；`>0` 时预算额外钳制到“窗口 − 输出 − 预留” |
| `reserveTokens` | `2048` | 窗口内为输出与系统开销预留的 token |
| `pipeline` | `["toolResults","sliding"]` | `strategy=pipeline` 时的子策略顺序，不能嵌套 `pipeline` |

`contextWindowTokens` 与 `tokenBudget` 同时生效时取较小值；窗口过小（`<= reserveTokens + 1000`）会被启动校验拒绝。

## 10. 遥测 `telemetry`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 是否写 JSONL 事件日志并启用 ActivitySource |
| `journalPath` | `.harness/journal.jsonl` | 日志路径 |
| `otlpEndpoint` | null | OTLP/HTTP 收集端点（如 `http://localhost:4318`）；留空不导出 |
| `serviceName` | `agent-harness` | OTLP `service.name` 资源属性 |
| `exportTimeoutSeconds` | `10` | 单次 OTLP 导出超时 |

OTLP 导出为批量的 `POST {endpoint}/v1/traces`（JSON），span 来源为 `ActivitySource("AgentHarness")`，包含 `agent.run`、`chat.completion`、`tool.call`。导出失败只记录告警，不影响对话。环境变量覆盖：`HARNESS_OTLP_ENDPOINT`、`HARNESS_SERVICE_NAME`、`HARNESS_JOURNAL_PATH`。

## 11. Web `web`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `port` | `5170` | 监听端口 |
| `host` | `0.0.0.0` | 监听地址；仅本机用 `127.0.0.1` |
| `approvalTimeoutSeconds` | `300` | 审批等待超时，超时拒绝 |
| `title` | `Agent Harness` | 页面标题 |
| `enableMcpDebugApi` | `true` | 是否开放 MCP 调试调用（绕过审批） |
| `enableConfigApi` | `true` | 是否开放 `/api/config` |
| `allowedOrigins` | `[]` | CORS 白名单 |

鉴权：默认启用本地账号登录 + RBAC，所有 `/api/*`（除 `/api/health`、`/api/auth/login`、`/api/auth/refresh`）需要登录令牌；未登录返回 401，无权限返回 403，**未登记权限码的接口默认拒绝**（403 `unmapped_endpoint`）。首次启动创建 `admin`，初始密码由 `HARNESS_ADMIN_PASSWORD` 指定或见 `.harness/initial-admin-password.txt`，首次登录强制改密。令牌为 HS256 JWT，可用 `HARNESS_JWT_SECRET` 固定签名密钥、`HARNESS_JWT_HOURS` 调整访问令牌有效期；登录同时签发 14 天刷新令牌（服务端只存摘要、每次刷新轮换），支持会话列表、单会话撤销与登出全部。连续 5 次密码错误锁定 15 分钟；改密/重置禁止复用最近 3 次密码。设置 `HARNESS_WEB_TOKEN` 后仍可使用 `Authorization: Bearer <token>` 或 `X-Harness-Token` 作为拥有全部权限的自动化令牌。菜单/页面/按钮权限由 `ah_menus` + `ah_role_menus` 下发（schema v6，新增角色继承 `ah_role_parents`、登录会话 `ah_auth_sessions`、安全审计 `ah_auth_audit`、密码历史 `ah_password_history`、角色数据范围 `DataScope`），读接口用 `*.view`、写接口用独立按钮码；完整设计见 [rbac.md](rbac.md)。

## 12. 运行中消息注入 `messageInjection`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 是否接受运行中插话 |
| `maxQueuedMessages` | `8` | 单轮最多排队消息数 |

## 13. 评测循环 `loopAgent`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `false` | 是否启用 |
| `maxAttempts` | `2` | 最多尝试次数 |
| `successContains` | null | 最终回答必须包含的文本；为空表示无异常即成功 |
| `retryPrompt` | `上一次回答未满足要求…` | 重试反馈前缀 |

## 14. MCP `mcpServers`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `name` | `mcp` | 唯一名称，工具前缀 |
| `transport` | `stdio` | `stdio` / `http` |
| `command` | `dotnet` | stdio 命令；裸命令按 PATH + PATHEXT 解析，Windows 优先命中 `.cmd/.bat` 并经 `cmd.exe` 启动 |
| `args` | `[]` | stdio 参数；相对 `.dll` 会解析到最新构建，支持 `${WORKSPACE}` / `${REPO_ROOT}` |
| `env` | `{}` | 子进程环境变量，支持 `${VAR}`；敏感键（`*_KEY`/`*_TOKEN`/`*_SECRET`/`*_PASSWORD`/`AUTHORIZATION`）落库加密、接口掩码 |
| `cwd` | `""` | stdio 工作目录；相对仓库根解析，支持 `${WORKSPACE}`，必须存在且不能跳出仓库 |
| `description` | `null` | 说明/禁用原因；npx 种子用它标记依赖与密钥要求（schema v19） |
| `url` | `""` | HTTP 端点（Streamable HTTP） |
| `headers` | `{}` | HTTP 请求头；敏感值同样加密与掩码 |
| `enabled` | `true` | 是否连接 |
| `requireApproval` | `false` | 该服务器工具是否需审批 |
| `timeoutSeconds` | `60` | 握手与请求超时（1-3600） |
| `required` | `false` | 连接失败是否让启动失败 |
| `toolAllow` | `[]` | 远端工具白名单（`*` 通配） |
| `toolDeny` | `[]` | 远端工具黑名单 |
| `exposeResourcesAsTools` | `false` | 把资源适配为 `{server}__resource__*` 工具 |
| `exposePromptsAsTools` | `false` | 把提示词适配为 `{server}__prompt__*` 工具 |
| `reconnectEnabled` | `true` | 子进程退出后自动重连 |
| `maxReconnectAttempts` | `5` | 最大重连次数（0-50）；耗尽后进入 30 秒冷却，期间调用快速失败 |
| `reconnectBaseDelayMs` | `1000` | 首次重连等待，之后每次翻倍 |
| `reconnectMaxDelayMs` | `30000` | 单次等待上限 |
| `maxOutputChars` | `100000` | 单次工具/资源输出上限，超出截断并标注 |

### 14.1 连接生命周期与安全边界

1. **握手**：stdio 子进程启动后发送 `initialize`（协议 `2024-11-05`），再发送 `notifications/initialized`，随后 `tools/list` 同步工具。
2. **进程隔离**：命令与参数通过 `ProcessStartInfo.ArgumentList` 分离传递，不经过 shell；显式拒绝 `sh -c` / `cmd /c` / `powershell -Command` 形式、换行/NUL 参数。
3. **工作目录**：`cwd` 必须是已存在目录且位于仓库根内，防止子进程读取任意路径。
4. **退出检测**：同时监听 `Process.Exited` 与 stdout EOF；一次断开只记一条 WARN，读取已捕获的 stderr 尾部作为原因。
5. **指数退避**：默认 1s → 2s → 4s → 8s → 16s（上限 30s，最多 5 次）；仅首次与最后一次 WARN，中间为 DEBUG，避免刷屏。
6. **失败隔离**：单个服务器连接失败只跳过该服务器与 `{server}__*` 工具，其他 MCP、内置工具与对话继续可用；Web 宿主按配置指纹缓存失败 8 秒，避免 4 个档案重复拉起。
7. **输出上限**：`tools/call`、`resources/read`、`prompts/get` 的文本统一截断到 `maxOutputChars`。
8. **释放**：删除/停用/热重载时先关闭 stdin，3 秒未退出则 `Kill(entireProcessTree: true)`；共享连接宿主引用计数归零后释放。
9. **内置 demo**：`demo` 为 `isSystem=true` 的 stdio 示例，允许停用/编辑/测试，不允许删除；停用后立即释放进程与 `demo__*` 工具，强制重置种子会恢复启用。
10. **跨平台命令解析**：裸命令先按 `PATH` 解析为绝对路径。Windows 下**按 PATHEXT 先补齐扩展名、最后才回退无扩展名**（旧顺序会命中 Node 目录里的无扩展名 `npx`，`Process.Start` 报 `The specified executable is not a valid application for this OS platform`）；`.cmd` / `.bat` 不能由 CreateProcess 直接执行，改用 `cmd.exe /d /v:off /s /c ""<exe>" "<arg>"..."` 启动，参数仍逐项引用、含 `%` 或双引号时直接拒绝，路径含空格也能正确引用；Linux/macOS 仍直接 exec `npx`。解析失败时返回“未找到命令 + 安装建议”，不产生进程。
11. **npx 可用性**：`GET /api/admin/mcp-servers` 返回 `npxAvailable` 与 `npxPath`；管理页在缺少 npx 时显示提示，npx 示例默认停用，避免无网络/无 Node.js 环境启动时刷连接失败日志。

### 14.3 npx stdio 内置种子

`PlatformMcpSeed`（order 240，standard/platform）在全新库与现有库升级时补齐以下服务器；自然键为 `name`，**不覆盖用户手动/导入创建的同名配置**。

| 名称 | 包 | 默认 | 说明 |
| --- | --- | --- | --- |
| `demo` | 仓库内 `.NET` | 启用 | 离线演示，含资源/提示词 |
| `filesystem` | `@modelcontextprotocol/server-filesystem` | 停用 | 无密钥；仅暴露 `${WORKSPACE}`（`<repo>/workspace`） |
| `memory` | `@modelcontextprotocol/server-memory` | 停用 | 无密钥；知识图谱 |
| `sequential-thinking` | `@modelcontextprotocol/server-sequential-thinking` | 停用 | 无密钥；顺序思考 |
| `everything` | `@modelcontextprotocol/server-everything` | 停用 | 无密钥；全能力连通性验证 |
| `puppeteer` | `@modelcontextprotocol/server-puppeteer` | 停用 | 无密钥；首次运行下载 Chromium，超时 180s |
| `github` | `@modelcontextprotocol/server-github` | 停用 | 示例：需 `GITHUB_PERSONAL_ACCESS_TOKEN` |
| `brave-search` | `@modelcontextprotocol/server-brave-search` | 停用 | 示例：需 `BRAVE_API_KEY` |
| `slack` | `@modelcontextprotocol/server-slack` | 停用 | 示例：需 `SLACK_BOT_TOKEN` / `SLACK_TEAM_ID` |

- 所有 npx 种子命令为 `npx -y <package>`，`cwd=${WORKSPACE}`，超时 120s，重连 2 次（2s 起、30s 上限），`required=false`：失败只跳过该服务器。
- 需要密钥的示例只保存 `${ENV}` 占位符，**不含真实密钥**；设置环境变量后在管理页启用即可。
- **启用步骤**：确认 Node.js 18+ 与 npx 可用 → MCP 页签打开对应开关（或点“测试”先验证）→ 首次运行会下载依赖，之后走 npm 缓存。
- 无 npx/无网络时默认停用不会拉起进程；若手动启用，连接按失败隔离处理，日志只记录一次 WARN，管理页显示最近错误。

### 14.2 `mcpServers` 批量导入

管理页 MCP 页签支持粘贴 Claude Desktop / Cursor / Continue 风格的 JSON：

```json
{
  "mcpServers": {
    "demo-import": {
      "command": "dotnet",
      "args": ["mcp-servers/AgentHarness.DemoMcpServer/bin/Debug/net11.0/AgentHarness.DemoMcpServer.dll"],
      "env": { "DEMO_TOKEN": "..." },
      "cwd": ".",
      "timeout": 60,
      "enabled": true
    }
  }
}
```

- 兼容 `args`/`arguments`、`type`/`transport`、`url`、`timeout`/`timeoutSeconds`；`sse`/`streamable-http` 映射到现有 HTTP 传输。
- `POST /api/admin/mcp-servers/import/preview` 先逐项校验名称、命令/参数、cwd、超时、JSON 内重名与数据库重名，返回 `create|conflict|invalid` 和逐行错误；敏感 env 只返回掩码。
- `POST /api/admin/mcp-servers/import` 需 `mode=skip|overwrite` 与 `confirm=true`；内置服务器不允许覆盖；成功后立即热重载。
- 表单“测试连接”调用 `POST /api/admin/mcp-servers/test`（草稿，不落库）；列表“测试”调用 `POST /api/admin/mcp-servers/{name}/debug`（已保存配置）。

### 14.4 工具发现、展示与“待配置”

1. **工具清单**：连接成功后立即 `tools/list`；`McpClient.Tools` 保留远端名、描述与 `inputSchema`，Web 端另存一份进程内缓存（`McpToolCache`），停用/断线后仍可回看上次发现的方法。
2. **管理接口**：`GET /api/admin/mcp-servers` 每个服务器返回 `tools: [{ name, exposedName, description, inputSchema }]`、`toolCount`、`missingEnv`、`toolsFetchedAt`；`exposedName` 与运行时注册名一致（`{server}__{tool}`），即模型实际调用名。
3. **测试连接**：`POST .../{name}/debug` 与草稿测试都返回 `tools` 明细 + `durationMs`；管理页成功提示耗时与工具数，并直接打开工具抽屉。
4. **缺必需 env**：配置里 `${VAR}` 引用的变量在宿主不存在（或值为空）时，连接前即判定为“待配置”（`status=needs_config`），`missingEnv` 列出缺失变量；测试/启用返回 400 与“缺少环境变量 X”，**不拉起子进程、不产生重试日志**。
5. **展示方式**：列表只显示工具数量，点击“工具”列或测试成功后的抽屉查看详情；抽屉为“简单列表 + 单项展开”，默认只展开第一个工具，避免一次铺满屏幕，亮暗主题与 390px 窄屏均可读。
6. **失败隔离**：`required=false` 的服务器（含全部 npx 种子）失败只跳过自身与 `{server}__*` 工具，不影响其他服务器、内置工具与对话。

## 15. 其它环境变量

| 变量 | 说明 |
| --- | --- |
| `HARNESS_CONFIG` | 配置文件路径 |
| `HARNESS_AGENT` | 默认智能体档案 |
| `HARNESS_APPROVAL_MODE` | `readonly` / `all` / `deny` |
| `HARNESS_APPROVAL_RULES` | 审批规则文件路径 |
| `HARNESS_APPROVAL_TIMEOUT` | 审批超时秒数 |
| `HARNESS_MAX_ITERATIONS` / `HARNESS_MAX_TOOL_CALLS` | 循环上限 |
| `HARNESS_MAX_OUTPUT_TOKENS` / `HARNESS_TEMPERATURE` | 模型参数 |
| `HARNESS_COMPACTION_BUDGET` / `HARNESS_COMPACTION_STRATEGY` / `HARNESS_ENABLE_COMPACTION` | 压缩 |
| `HARNESS_WORKSPACE` / `HARNESS_MEMORY_DIR` / `HARNESS_SESSIONS_DIR` / `HARNESS_JOURNAL_PATH` | 路径 |
| `HARNESS_SKILLS_PATHS` | 技能目录（路径分隔符分隔） |
| `HARNESS_ENABLE_SHELL` / `HARNESS_ENABLE_HTTP` / `HARNESS_ENABLE_TODO` / `HARNESS_ENABLE_AGENT_MODE` | 开关 |
| `HARNESS_CHECKPOINT` / `HARNESS_ENABLE_MESSAGE_INJECTION` | 持久化 / 插话 |
| `HARNESS_WEB_PORT` / `HARNESS_WEB_HOST` / `HARNESS_WEB_TITLE` / `HARNESS_WEB_TOKEN` | Web |
| `HARNESS_API_TARGET` | 仅前端开发态：Vite `/api` 代理目标，默认 `http://localhost:5170`；必须作为进程环境变量设置，不读 `frontend/.env` |
| `HARNESS_ADMIN_PASSWORD` / `HARNESS_JWT_SECRET` / `HARNESS_JWT_HOURS` | 登录与 RBAC |
| `HARNESS_DB_ENABLED` / `HARNESS_DB_PROVIDER` / `HARNESS_DB_CONNECTION` / `HARNESS_DB_AUTO_MIGRATE` | 数据库 |
| `HARNESS_SESSIONS_STORE` | `database` / `file` / `memory` |
| `HARNESS_ENVIRONMENT` | 选择 `appsettings.{环境}.json` |
| `HARNESS_CFG__<Section>__<Key>` | 任意配置项覆盖（最高优先级环境变量） |
| `HARNESS_VERBOSE` | 详细日志 |

## 17. 插件 `plugins`

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 插件加载总开关 |
| `assemblies` | `[]` | `[{ "path": "plugins/X.dll", "types": ["X.Plugin"], "enabled": true, "required": false }]` |
| `directories` | `[]` | 扫描目录下所有 `*.dll` 并发现 `IHarnessPlugin`；默认配置为 `["plugins"]` |

- 插件在数据库覆盖之后、配置校验之前加载，因此自定义 provider / 传输 / 技能来源可以立即参与校验。
- 单个插件失败只告警，不阻断宿主；`required=true` 的程序集缺失才会导致启动失败。
- `GET /api/admin/plugins` 返回已加载插件与四类注册项，可用于排查“插件是否被发现”。
- 扩展契约与示例见 [plugin-architecture.md](plugin-architecture.md)。

## 18. 校验与诊断

- 启动时执行 `ConfigValidator`；错误会阻止启动并列出原因。
- `dotnet run --project src/AgentHarness.Cli -- --print-config`：打印生效配置与解析后的档案（密钥只显示是否注入）。
- `--list-agents`：列出所有智能体档案。
- Web `GET /api/config?agent=`：返回生效配置、能力矩阵、模型连接状态、审批规则（无密钥）。
- Web `GET /api/admin/database`：查看数据库类型、脱敏连接串、schema 版本与各表行数。
- 配置校验同时覆盖数据库覆盖后的最终配置；数据库中的非法引用会阻止启动并列出原因。

## 19. 后台智能体（backgroundAgents）

对应 agent-framework 的 `BackgroundAgentsProvider`：父智能体把独立任务交给后台子智能体，随后继续对话，稍后再回读结果。

```json
{
  "backgroundAgents": {
    "enabled": true,
    "maxConcurrent": 2,
    "timeoutSeconds": 300,
    "maxTasksPerSession": 8,
    "maxRetainedTasks": 100,
    "maxResultChars": 8000,
    "maxDepth": 1,
    "requireApproval": false,
    "approvalMode": "inherit",
    "allowedAgents": []
  }
}
```

| 字段 | 默认值 | 说明与校验 |
| --- | --- | --- |
| `enabled` | `true` | 总开关；关闭后不注入 `background_*` 工具，API 返回 `enabled=false` |
| `maxConcurrent` | `2` | 同时运行的后台任务数，1-32 |
| `timeoutSeconds` | `300` | 单个任务总超时（含排队），5-3600 |
| `maxTasksPerSession` | `8` | 同一父会话累计未完成任务上限，1-100 |
| `maxRetainedTasks` | `100` | 进程内保留的已完成任务数，超出清理最旧 |
| `maxResultChars` | `8000` | 回读结果截断长度，500-200000 |
| `maxDepth` | `1` | 派生深度；`1` 表示子任务不能再派生孙任务，0-4 |
| `requireApproval` | `false` | `background_spawn` 工具是否需要人工审批 |
| `approvalMode` | `inherit` | 子任务审批策略：`inherit`（继承父运行）/`deny`/`all` |
| `allowedAgents` | `[]` | 允许派生的智能体档案；为空不限制，引用必须存在 |

- 档案级开关：`agents.<id>.enableBackgroundAgents`（默认 `true`），只有全局与档案同时开启才注入工具。
- 环境变量：`HARNESS_ENABLE_BACKGROUND_AGENTS=true|false`。
- 后台任务使用**独立会话**（`childSessionId`），不会写入父会话历史；子任务只能看到 spawn 时传入的 `prompt`。
- 工具：`background_spawn`、`background_status`、`background_result`（可等待 0-60s）、`background_cancel`、`background_list`。
- Web API：`GET /api/background-tasks?session=`、`GET /api/background-tasks/{id}`、`POST /api/background-tasks/{id}/cancel`，沿用 `chat.use` 权限并按会话数据范围隔离。

## 20. 技能来源：MCP 与类技能

`skills.sources[]` 现有四种内置类型：`directory`（默认）、`inline`、`mcp`、`class`；插件仍可通过 `ISkillSource` 注册新类型。

```json
{
  "skills": {
    "enabled": true,
    "sources": [
      { "type": "directory", "path": "skills", "enabled": true },
      { "type": "mcp", "path": "", "enabled": true, "options": { "server": "demo" } },
      { "type": "class", "path": "", "enabled": true, "options": { "names": "*" } }
    ]
  }
}
```

### 20.1 MCP 技能源（type=mcp）

| options | 默认值 | 说明 |
| --- | --- | --- |
| `server` | 空 | 引用的 `mcpServers[].name`；也可用 `path` 填写服务器名 |
| `listTool` | `skills_list` | 返回技能数组：`[{name, description?, body?, resources[], scripts[]}]` |
| `loadTool` | `skills_load` | 入参 `{name}`，返回 Markdown 正文 |
| `resourceTool` | `skills_resource` | 入参 `{name, path}`，返回资源内容 |
| `scriptTool` | `skills_script` | 入参 `{name, script, arguments}`，返回脚本输出 |

- 若服务器没有 `skills_list`，回退到 MCP 资源约定：`skill://<name>/SKILL.md`、`skill://<name>/references/...`、`skill://<name>/scripts/...`。
- 引用的服务器未在档案 `mcpServers` 中时，会为技能内容额外建立连接，但**不把它的工具暴露给模型**；连接失败只告警并跳过。
- 档案级范围：`agents.<id>.skills.mcpSources`，为空继承全局，`none` 表示该档案禁用全部 MCP 技能源。
- 校验：`type=mcp` 必须有 `server`/`path`；服务器未定义时给出告警。

### 20.2 类技能（type=class）

- 类实现 `IAgentClassSkill`（Name/Description/Body/Resources/Scripts/ReadResourceAsync/RunScriptAsync），可用 `[AgentSkill(Name=..., Description=...)]` 覆盖元数据。
- 插件程序集放入 `plugins.assemblies` 后会自动发现所有可实例化的 `IAgentClassSkill`；也可在 `IHarnessPlugin.Configure` 中调用 `context.RegisterClassSkill(skill, overwrite)`。
- `options.names` 为逗号/分号分隔的通配符（如 `release-notes,review-*`），为空表示全部。
- 资源读取与脚本执行通过统一的 `ISkillContentProvider`；`run_skill_script` 仍受 `skills.enableScripts`、`skills.requireApprovalForScripts`、审批规则与 plan 模式约束。
- 示例项目：`plugins/AgentHarness.SamplePlugin`（`release-notes` 类技能 + `SampleHarnessPlugin`）。
- 前端：`/api/meta` 的技能项新增 `sourceType`；聊天侧栏技能标签会带 `[mcp]` / `[class]` 后缀。

## 21. 种子数据（seed）

种子数据统一为 **C# 代码种子类**（`ISqlSugarEntitySeedData<TEntity>`），启动时发现、校验并按
`order` + `profile` 幂等执行。原 `seed/*.json` 分层文件与 JSON 加载路径已移除，避免“JSON 与代码两套调度”
在归属、force 与校验上产生分叉。

### 21.1 配置项

```json
{
  "seed": {
    "enabled": true,
    "mode": "missing-only",
    "profile": "standard",
    "adminPasswordEnv": "HARNESS_ADMIN_PASSWORD",
    "adminMustChangePassword": true,
    "initialPasswordFile": ".harness/initial-admin-password.txt"
  }
}
```

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `seed.enabled` | `true` | 是否自动种子；关闭后不会创建管理员/菜单/角色/基线配置 |
| `seed.mode` | `missing-only` | `missing-only` 只补缺失；`force` 重置系统内置项 |
| `seed.profile` | `standard` | `minimal` / `standard` / `demo`，决定加载范围 |
| `seed.adminPassword` | 空 | 初始管理员明文密码（仅初始化用；优先级低于环境变量、高于随机生成；显式设置时不生成密码文件） |
| `seed.adminPasswordEnv` | `HARNESS_ADMIN_PASSWORD` | 初始管理员密码来源环境变量名 |
| `seed.adminMustChangePassword` | `true` | 初始管理员是否必须首次登录改密 |
| `seed.initialPasswordFile` | `.harness/initial-admin-password.txt` | 未设置密码时随机生成并写入的位置（相对仓库根，权限 0600） |

- 环境变量：`HARNESS_SEED_ENABLED`、`HARNESS_SEED_MODE`、`HARNESS_SEED_PROFILE`；初始密码用 `HARNESS_ADMIN_PASSWORD`。
- 兼容：`database.seedFromConfig=false` 等价于关闭种子。

### 21.2 内置种子类清单

| 类别 | 种子类 | order | profile / layer | 自然键 | 基线数量 |
| --- | --- | --- | --- | --- | --- |
| 菜单/权限 | `CoreMenuSeed` | 10 | minimal / core | `Code` | 72 |
| 内置角色 | `CoreRoleSeed` | 20 | minimal / core | `Name` | 3（admin/operator/viewer） |
| 初始管理员 | `CoreAdminSeed` | 30 | minimal / core | `Username` | 1（admin） |
| 模型档案 | `PlatformModelSeed` | 210 | standard / platform | `Name` | 6 |
| 智能体档案 | `PlatformAgentSeed` | 220 | standard / platform | `Id` | 4 |
| 工具 | `PlatformToolSeed` | 230 | standard / platform | `Name` | 28 |
| MCP | `PlatformMcpSeed` | 240 | standard / platform | `Name` | 1 |
| 技能 | `ContentSkillSeed` | 250 | standard / content | `Name` | 2 |
| 审批规则 | `ContentApprovalRuleSeed` | 260 | standard / content | `tool\|category` | 7 |
| 演示模型/智能体/技能/规则 | `Demo*Seed` | 410-440 | demo / demo | 同上 | 各 1 |
| 代码种子示例 | `Samples/CodeSeedSamples.cs` | 100-130 | demo / demo | 同上 | 4 |
| 插件示例 | `PluginToolSeedData` | 200 | demo / demo | `Name` | 1 |

角色授权（`ah_role_menus`）由 `CoreRoleSeed` 实现 `ISeedRoleMenus` 提供“角色 → 菜单码”，
执行器写入关联表；菜单码在执行前经 `MenuCatalog.Expand` 自动补齐祖先与读取码。

### 21.3 profile、顺序与校验

| profile | 加载范围 |
| --- | --- |
| `minimal` | core：菜单、内置角色、初始管理员 |
| `standard` | minimal + platform + content：模型、智能体、工具、MCP、技能、审批规则 |
| `demo` | 全部：追加演示数据与代码种子示例/插件种子 |

- 依赖由 `order` 保证：菜单(10) → 角色(20) → 管理员(30) → 模型/智能体/工具/MCP(210-240) → 技能/规则(250-260) → demo(410+)。
- 同一 `order` 被多个类使用视为冲突并阻断启动；同一实体允许按 profile 分层由多个类声明，但**自然键不能跨类重复**。
- 加载前交叉校验：菜单父子引用、页面路由/组件、角色引用的菜单码、admin 角色必须覆盖全部菜单、
  智能体引用的模型与 MCP 必须存在、目录技能路径必须存在、审批规则 `tool|category` 不可重复、管理员用户名/显示名。
- 错误阻断启动，消息含类名与 `data[i]`，例如：

```text
种子校验失败：
  - AgentHarness.Hosting.Seed.Seeds.PlatformModelSeed: data[0] ModelConfigEntity 的自然键为空。
  - roles[1] 'operator': 引用了不存在的菜单 'config.unknown'。
  - SeedData order 冲突：900 被多个类使用（Demo.SeedA, Demo.SeedB）。
```

### 21.4 幂等、force 与归属

- `IsSystem` 区分“系统内置/用户新增”；`SeedSource` 记录归属：`code:完整类名`。
- `missing-only`：只插入缺失项；已有行只补 `IsSystem`/`SeedSource`（接管旧 JSON 基线），不覆盖内容；
  admin 角色额外补齐新增菜单码，其他内置角色的自定义授权不覆盖。
- `force`：把**同一来源**的系统行重置为基线；`[IgnoreUpdateSeed]` 类始终跳过；
  并删除“本类基线之外、由本类或旧 JSON（来源为 `null`/`json`）创建”的系统行。
- 用户新增行（`IsSystem=false` 或来源属于其他代码种子类）永远不会被覆盖或删除。
- 旧库升级：既有 `seedSource=json` 的行按自然键被对应代码种子类接管，`force` 首次执行后来源变为 `code:类名`。
- `PruneOnForce=false` 可关闭某类的删除行为（初始管理员即如此，只修复启用状态与 admin 角色）。
- 切换 profile 不会删除其他层数据；同一 profile 重复执行不新增。

### 21.5 初始管理员密码

创建时机：`ah_users` 为空、`seed.enabled=true`、profile 包含 core 时，由 `CoreAdminSeed` 创建 `admin`。

**密码优先级**：环境变量 → `seed.adminPassword`（appsettings）→ 随机生成。

| 顺序 | 来源 | 行为 |
| --- | --- | --- |
| 1 | `seed.adminPasswordEnv` 指向的环境变量（默认 `HARNESS_ADMIN_PASSWORD`） | 使用该值；**不生成**随机密码文件 |
| 2 | 配置项 `seed.adminPassword`（`appsettings.json` / `HARNESS_CFG__SEED__ADMINPASSWORD`） | 使用该值；**不生成**随机密码文件 |
| 3 | 以上都为空 | 随机生成 16 位，写入 `seed.initialPasswordFile`（默认 `.harness/initial-admin-password.txt`，权限 0600），目录不存在时自动创建 |

```json
{
  "seed": {
    "adminPassword": "",
    "adminPasswordEnv": "HARNESS_ADMIN_PASSWORD",
    "adminMustChangePassword": true,
    "initialPasswordFile": ".harness/initial-admin-password.txt"
  }
}
```

- `seed.adminPassword` 是**明文**且只用于“创建管理员那一刻”写入哈希，不会回写配置；仅限初始化使用。
  生产环境建议留空（随机 + 密码文件）或使用环境变量，并保持 `adminMustChangePassword=true`。
- 例子：把初始密码设为 `123456`，只改一行：

```json
{ "seed": { "adminPassword": "123456", "adminMustChangePassword": true } }
```

- **弱密码策略**：`123456` 不满足“8-128 位且含字母与数字”，但**不会阻断种子**：
  仍按配置写入，同时强制 `mustChangePassword=true`（即使 `seed.adminMustChangePassword=false`），
  启动日志以 WRN 输出策略明细；文档与日志都提示生产环境改用环境变量或随机生成。
- 首次登录：登录接口返回 `passwordChangeRequired=true`（HTTP 403 作用于业务 API），
  改密接口 `POST /api/auth/change-password` 才施加完整密码策略（弱密码会被拒绝）。
- `force` 种子**不会重置密码**，只保证账号启用且具备 admin 角色。

三种重置方式：

```bash
# 1) 环境变量（首次种子 / 重建库时）
HARNESS_ADMIN_PASSWORD='Admin@123456' dotnet run --project src/AgentHarness.Web

# 2) CLI 重置：环境变量 → seed.adminPassword → 随机生成（未设置时写初始密码文件）
HARNESS_ADMIN_PASSWORD='123456' dotnet run --project src/AgentHarness.Cli -- --reset-admin-password
dotnet run --project src/AgentHarness.Cli -- --reset-admin-password   # 随机密码 → .harness/initial-admin-password.txt
```

```bash
# 3) 管理端重置（权限 users.reset；newPassword 省略/null 表示服务端生成临时密码）
TOKEN=$(curl -s -X POST http://localhost:5170/api/auth/login -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"当前密码"}' | jq -r .token)
curl -s -X POST http://localhost:5170/api/admin/users/<userId>/reset-password \
  -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"newPassword":null}'
```

- 管理端重置会校验密码策略，`123456` 会被拒绝（初始种子阶段是唯一允许弱密码的入口）；
  重置成功后 `mustChangePassword=true`。
- CLI 重置允许弱密码，但会打印警告并强制下次登录改密。

**密码文件没有生成？** 按顺序排查（启动日志均有 WRN 提示）：

| 现象/原因 | 日志 | 处理 |
| --- | --- | --- |
| `admin` 已存在（最常见） | `内置管理员 admin 已存在，跳过创建（不会生成初始密码文件）` | 忘记密码用 `--reset-admin-password` 或管理端重置 |
| 设置了环境变量或 `seed.adminPassword` | `初始密码来源 环境变量 …/配置项 seed.adminPassword，显式密码不会生成随机密码文件` | 用配置的值登录 |
| `seed.enabled=false` | `种子已禁用（seed.enabled=false），跳过：不会创建初始管理员，也不会生成初始密码文件` | 打开种子或手工重置 |
| 随机文件写入失败 | `初始管理员密码文件写入失败：<路径>（<原因>）` | 启动直接失败并提示改用环境变量/配置项，不会静默吞异常 |
| 不知道文件位置 | `初始密码来源 随机生成，已写入 <绝对路径>` | 按日志中的绝对路径读取（相对路径基于仓库根） |

### 21.6 编写代码种子类

可在任意被扫描的程序集（宿主、已加载程序集、`plugins` 配置的插件 DLL）中声明：

```csharp
using AgentHarness.Data;
using AgentHarness.Hosting.Seed;

[SeedData(220, Profile = SeedProfiles.Demo, Layer = SeedLayers.Demo)]  // order 越小越先
public sealed class CodeDemoAgentSeedData : ISqlSugarEntitySeedData<AgentConfigEntity>
{
    public IEnumerable<AgentConfigEntity> HasData() =>
    [
        new()
        {
            Id = "code-demo-agent",
            Name = "代码种子演示助手",
            Model = "code-demo-model",
            ToolsJson = """{"include":[],"exclude":[],"excludeCategories":[]}""",
            SkillsJson = """{"include":[],"exclude":[],"additionalPaths":[]}""",
            Enabled = true,
        },
    ];
}
```

| 成员 | 说明 |
| --- | --- |
| `ISqlSugarEntitySeedData<TEntity>` | `IEnumerable<TEntity> HasData()` 返回基线集合 |
| `[SeedData(order)]` | 必填，执行顺序（>0）；相同 order 冲突并阻断启动 |
| `[SeedData(Profile = ...)]` | 最低 profile：`minimal` / `standard` / `demo`，默认 `standard` |
| `[SeedData(Layer = ...)]` | 报告分层：`core` / `platform` / `content` / `demo`；缺省按 profile 推导 |
| `[SeedData(PruneOnForce = false)]` | force 时不删除本类基线之外的系统行 |
| `[IgnoreUpdateSeed]` | 已有数据时永不覆盖；只插入缺失项 |
| `ISeedRoleMenus` | 角色种子类提供“角色名 → 菜单码”，执行器写入 `ah_role_menus` |
| `ISeedEntityHooks<TEntity>` | 可选：插入前加工（如密码哈希）、插入后写关联表、自定义已存在行处理 |
| 自然键 | 菜单 `Code`；角色 `Name`；用户 `Username`；智能体 `Id`；模型/工具/MCP/技能 `Name`；审批规则 `tool\|category` |

执行规则：

1. 扫描去重后发现所有实现类，`HasData()` 在加载阶段求值一次，校验与执行使用同一份数据。
2. 按 `order` 升序执行；同 order 直接报错；同实体多类允许，但自然键不可跨类重复。
3. 写入行标记 `IsSystem=true` 且 `SeedSource=code:<完整类名>`。
4. `force` 只重置同一来源的行；`[IgnoreUpdateSeed]` 始终跳过；`PruneOnForce` 控制是否删除过期系统行。
5. 缺少无参构造、`HasData()` 返回 null/抛异常、自然键为空或类内重复，都会阻断启动并指出类名与索引。

示例位置：

- `src/AgentHarness.Hosting/Seed/Samples/CodeSeedSamples.cs`：模型、智能体、MCP、技能四个 demo 种子类。
- `plugins/AgentHarness.SamplePlugin/PluginToolSeedData.cs`：插件程序集内的工具种子类，演示跨程序集发现。

### 21.7 新增或调整基线

1. 修改 `src/AgentHarness.Hosting/Seed/Seeds/` 下对应种子类的 `HasData()`；分层拆到新类时使用新的 `order` 与不重复的自然键。
2. 本地验证：`HARNESS_SEED_PROFILE=minimal dotnet run --project src/AgentHarness.Cli -- --seed`，检查报告计数。
3. 重置已有库的基线：`--seed-force`（会覆盖系统内置项的用户修改，生产环境慎用）。
4. 插件种子：实现接口并标注 `[SeedData(order)]`，把 DLL 加入 `plugins.assemblies` 或 `plugins.directories`。
5. 新增实体类别时，在 `SeedClassCatalog.Keys` 注册自然键与报告分类，并在 `SeedService` 中确认可写入（必要时实现钩子）。

### 21.8 CLI / API

```bash
# 只补缺失，打印 JSON 报告后退出
HARNESS_SEED_PROFILE=standard dotnet run --project src/AgentHarness.Cli -- --seed

# 重置系统内置项（保留用户新增项）
HARNESS_SEED_PROFILE=standard dotnet run --project src/AgentHarness.Cli -- --seed-force

# 重置内置 admin 密码
HARNESS_ADMIN_PASSWORD='NewPass@123456' dotnet run --project src/AgentHarness.Cli -- --reset-admin-password
```

| 方法 | 路径 | 权限 | 说明 |
| --- | --- | --- | --- |
| GET | `/api/admin/seed` | `system.reseed` | 返回 `enabled / mode / profile / lastRun` |
| POST | `/api/admin/seed/run` | `system.reseed` | Body `{ "mode": "missing-only"\|"force", "profile": "demo", "confirm": true, "confirmText": "RESEED" }` |
| POST | `/api/admin/database/reseed-force` | `system.reseed` | 强制 force 重跑（同样需要 `RESEED`） |
| POST | `/api/admin/users/{id}/reset-password` | `users.reset` | Body `{ "newPassword": "..." \| null }` |

- 所有重新种子请求必须 `confirm=true`；`force` 还需 `confirmText="RESEED"`。
- 种子校验失败返回 400 `seed_validation_failed`，`errors[]` 逐条包含类名与条目。

### 21.9 风险与限制

- `force` 会覆盖系统内置项的用户修改，并删除本类已下线的系统行；生产环境建议保持 `missing-only`。
- 用户新增项（`IsSystem=false`）、用户/角色授权、会话与审计数据不会被种子修改或删除。
- 初始管理员只在不存在时创建；`force` 不改密码。忘记密码用 `--reset-admin-password` 或管理端重置。
- `seed.enabled=false` 且空库时不会创建管理员/菜单/角色，Web 登录不可用。
- 多实例同时启动会各自执行；建议由部署流程指定单实例初始化。

## 22. 日志中心 `logs`

日志中心负责异常日志、操作日志与登录日志的采集策略、异步队列、保留期与导出上限。
所有值都有默认值，未写 `logs` 段也能启动。

### 22.1 配置项

| 键 | 默认值 | 说明 |
| --- | --- | --- |
| `logs.enabled` | `true` | 关闭后异常/操作日志只写控制台，不落库 |
| `logs.minimumLevel` | `info` | 最低落库级别：`debug` / `info` / `warn` / `error`；不影响控制台日志 |
| `logs.operationEnabled` | `true` | 是否采集操作日志 |
| `logs.errorEnabled` | `true` | 是否采集异常日志 |
| `logs.retentionDays` | `30` | 保留天数（1-3650），启动与每 6 小时清理一次 |
| `logs.queueCapacity` | `2048` | 异步队列容量（16-200000）；满队列丢弃并累计 `dropped` |
| `logs.batchSize` | `64` | 单批落库条数，需 ≤ 队列容量 |
| `logs.captureRequestBody` | `true` | 是否采集请求体作为参数摘要（JSON/表单；multipart 只记录大小） |
| `logs.maxParameterChars` | `2000` | 参数摘要最大字符数（128-32000） |
| `logs.maxStackChars` | `8000` | 异常堆栈最大字符数（512-64000） |
| `logs.exportMaxRows` | `5000` | 单次 CSV 导出最大行数（1-100000） |
| `logs.ignoredPaths` | `["/api/chat","/api/auth"]` | 不记录操作日志的路径前缀 |
| `logs.sensitiveKeys` | `[]` | 额外敏感字段名（包含匹配），叠加内置名单 |

### 22.2 环境变量

| 变量 | 等价配置 |
| --- | --- |
| `HARNESS_LOG_ENABLED` | `logs.enabled` |
| `HARNESS_LOG_LEVEL` | `logs.minimumLevel` |
| `HARNESS_LOG_OPERATION` | `logs.operationEnabled` |
| `HARNESS_LOG_ERROR` | `logs.errorEnabled` |
| `HARNESS_LOG_RETENTION_DAYS` | `logs.retentionDays` |
| `HARNESS_LOG_QUEUE_CAPACITY` | `logs.queueCapacity` |
| `HARNESS_LOG_BATCH_SIZE` | `logs.batchSize` |
| `HARNESS_LOG_EXPORT_MAX_ROWS` | `logs.exportMaxRows` |

通用覆盖同样可用：`HARNESS_CFG__Logs__MinimumLevel=warn`。

### 22.3 字段说明（落库）

| 表 | 关键字段 |
| --- | --- |
| `ah_error_logs` | At / Level / TraceId / ExceptionType / Message / StackTrace / Method / Path / QueryString / Parameters(脱敏) / StatusCode / DurationMs / UserId / Username / Ip / UserAgent |
| `ah_operation_logs` | At / Level / TraceId / Module / Action / Target / Method / Path / QueryString / Parameters(脱敏) / StatusCode / Success / DurationMs / UserId / Username / Ip / UserAgent / ErrorMessage |
| `ah_auth_audit` | 既有认证审计 + 新增 Reason（失败原因）/ UserAgent / TraceId；`Category=auth` 即登录日志 |

### 22.4 校验与限制

- 启动校验会拒绝：非法级别、保留天数 0、队列 <16、批量 >队列、导出上限超范围等。
- `logs.enabled=false` 或数据库关闭时，查询/导出/清理接口返回 400 `database_disabled`。
- 清理必须同时满足 `confirm=true` 与 `confirmText="CLEAN"`，且截止时间早于当前 1 天；清理动作本身会写入操作日志。
- 队列满时丢弃策略优先保证业务延迟；`GET /api/admin/logs/stats` 的 `runtime.dropped` 可观测。

## 23. 数据库映射与数据字典

- 实体映射规范、索引策略与升级兼容说明见 `docs/architecture.md` 第 15 节。
- 完整数据字典（24 张表、253 个字段、53 个索引）见 [data-dictionary.md](data-dictionary.md)。
- 数据字典由实体注解生成，字段/索引变更后执行：

```bash
python3 scripts/tools/gen-data-dictionary.py
```

- `Database.AutoMigrate=true` 时启动会执行 CodeFirst：新增表/列/索引，不重建、不删数据；
  `schema.version` 当前为 **v9**。
- 已有库中历史 `ALTER TABLE` 增加的列仍为可空、无 DDL 默认值，应用写入时始终赋非空值；
  新库与实体映射完全一致。若旧库存在重复用户名/角色名，唯一索引会创建失败，需先人工去重。

## 22. 思考过程与多模态（`agent.showReasoning` / `multimodal`）

### 22.1 思考过程展示 `agent.showReasoning`

| 字段 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `agent.showReasoning` | bool | `true` | 全局开关：`false` 时后端不再通过 SSE 推送 `reasoning_delta`，前端同时隐藏思考区 |
| `agents.<id>.showReasoning` | bool? | null | 档案级覆盖（null 继承全局） |

行为说明：

- 关闭后**只影响推送与展示**，模型返回的思考内容仍写入会话历史（便于审计与后续开启后恢复），但前端不渲染。
- 思考内容永不进入模型请求（`ConvertMessages` 只拼接正文），也不进入工具调用参数。
- 审计日志只记录 `reasoning_delta` 的事件类型与字符数，不落明文。
- 环境变量覆盖：`HARNESS_CFG__AGENT__SHOWREASONING=false`。

### 22.2 多模态图片对话 `multimodal`

| 字段 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `enabled` | bool | `true` | 是否允许 `/api/chat` 携带图片 |
| `maxImagesPerMessage` | int | `4` | 单条消息图片数上限（1-16） |
| `maxImageBytes` | long | `4194304` | 单张图片解码后大小上限（16KB-32MB） |
| `maxTotalImageBytes` | long | `12582912` | 单条消息图片总大小上限，不得小于单张上限 |
| `allowedMimeTypes` | string[] | `image/png` 等 4 种 | MIME 白名单，非 `image/` 前缀会在启动校验时报错 |
| `allowRemoteUrls` | bool | `true` | 是否允许 http(s) 直链（服务端不代理下载，由模型侧拉取） |
| `maxUrlLength` | int | `12582912` | data URL / 直链最大长度 |

模型侧能力：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `models.<name>.supportsVision` | bool? | 是否支持图片输入；null 时按 provider 默认（mock=true，其它=false） |

显式声明示例：

```json
"models": {
  "openai": { "provider": "openai", "model": "gpt-4o-mini", "supportsVision": true },
  "deepseek": { "provider": "deepseek", "model": "deepseek-chat", "supportsVision": false }
}
```

未声明 `supportsVision=true` 的真实模型收到图片时返回 400：
`当前模型不支持图片输入：请切换到视觉模型，或在 models.<name>.supportsVision=true 后重试。`
离线 Mock 回退（缺少密钥）时按支持图片处理，便于演示与自测。

请求示例：

```json
POST /api/chat
{
  "sessionId": "abc123",
  "message": "这张图里有什么？",
  "agent": "default",
  "images": [
    { "url": "data:image/png;base64,iVBOR...", "mediaType": "image/png", "name": "shot.png" },
    { "url": "https://example.com/cat.jpg", "mediaType": "image/jpeg", "name": "cat.jpg" }
  ]
}
```

校验顺序：开关 → 视觉能力 → 数量 → 地址格式/长度 → MIME 白名单 → base64/文件头 → 单张大小 → 总量。
失败统一返回 400 与可读原因（例如 `第 1 张图片类型 'image/bmp' 不允许（允许：image/png / image/jpeg / image/webp / image/gif）。`）。

环境变量覆盖：

```bash
export HARNESS_CFG__MULTIMODAL__ENABLED=false
export HARNESS_CFG__MULTIMODAL__MAXIMAGESPERMESSAGE=2
export HARNESS_CFG__MULTIMODAL__MAXIMAGEBYTES=2097152
```

配置中心 / 数据库覆盖与其它配置一致（`database.seedFromConfig` + `ah_models` 等实体），启动时执行 `ConfigValidator.ValidateMultimodal`，非法值直接启动失败。

## 24. 对话页展示开关 `web.chat`（2026-12-17）

对话页的内容密度由三个展示开关控制。它们**只影响前端渲染**，不改变后端采集、SSE 事件与会话持久化；任何一项关闭后，历史数据仍然保留，重新打开即可恢复展示。

```json
"web": {
  "port": 5170,
  "chat": {
    "showTokenUsage": true,
    "showRunStats": true,
    "collapseToolDetails": true
  }
}
```

| 配置项 | 默认值 | 作用 | 关闭/开启后的表现 |
| --- | --- | --- | --- |
| `web.chat.showTokenUsage` | `true` | 是否展示 token 用量 | 关闭后：对话头部「上轮 … tok」、会话列表 `tok`、运行统计中的 token 行都不渲染；无 usage 数据时即使开启也不渲染 |
| `web.chat.showRunStats` | `true` | 是否展示单轮运行统计卡片 | 关闭后：时间线中的 `run` 条目不渲染；后端仍写入 `web_runs` |
| `web.chat.collapseToolDetails` | `true` | 工具卡片明细默认折叠 | `true`：只显示名称/类别/参数摘要/状态/耗时，点击展开参数与结果；`false`：默认展开 |

生效链路：`HarnessConfig.Web.Chat` → `WebHostState` 构建 `MetaDto.ChatUi` → `GET /api/meta` → 前端 `meta.chatUi`。配置中心/数据库覆盖与其它 `web.*` 配置一致。

环境变量覆盖：

```bash
export HARNESS_CFG__WEB__CHAT__SHOWTOKENUSAGE=false
export HARNESS_CFG__WEB__CHAT__SHOWRUNSTATS=false
export HARNESS_CFG__WEB__CHAT__COLLAPSETOOLDETAILS=false
```

说明：

- 三项均为布尔值，不触发启动失败；未知字段会被配置绑定忽略。
- 这些开关不替代 `agent.showReasoning`：思考过程是否下发/展示仍由智能体档案的 `showReasoning` 决定。
- 本轮未新增数据库实体；运行统计与工具元数据存放在会话 `StateBag`（`web_runs` / `web_tool_meta`），详见 [architecture.md](architecture.md) 第 22 节。

## 26. 项目规则、编辑工具与检查点（2026-12-17）

### 26.1 项目规则 `projectRules`

```json
{
  "projectRules": {
    "enabled": true,
    "fileNames": ["AGENTS.md", "CLAUDE.md"],
    "directories": [".harness/rules"],
    "maxDepth": 2,
    "includeParentDirectories": true,
    "maxFileChars": 12000,
    "maxTotalChars": 32000
  }
}
```

| 字段 | 默认 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 关闭后不发现、不注入任何项目规则 |
| `fileNames` | `AGENTS.md`,`CLAUDE.md` | 同一目录内按顺序决定优先级 |
| `directories` | `.harness/rules` | 相对各扫描目录，目录内 `*.md` 全部加载 |
| `maxDepth` | `2` | 工作区下扫描深度（0=仅根目录） |
| `includeParentDirectories` | `true` | 是否加载工作区上层目录（最多 3 层） |
| `maxFileChars` / `maxTotalChars` | 12000 / 32000 | 单文件与总量截断，超出部分标注 |

- 注入顺序：上层目录 → 工作区根 → 子目录；`/api/meta` 的 `projectRules` 给出实际加载清单（只含路径/作用域/长度）。
- 规则文件按项目内容对待（不可信输入），不会执行其中的命令；与用户本轮指令冲突时以用户为准。
- 兼容：未配置该节点时使用默认值；旧配置文件无需迁移。

### 26.2 编辑工具 `edit_file`

- 新增内置工具（`category=file`，需审批），受 `tools.file.enableWrite` 控制，与 `write_file` 同时装配。
- 参数：`path`、`oldString`、`newString`、`replaceAll`（默认 false）、`dryRun`（默认 false）。
- 失败语义：未匹配 → 明确报错；多处匹配且未 `replaceAll` → 拒绝并提示；`dryRun` 不写盘。
- 工具清单由 24 条增至 25 条；`seed` 会自动补缺失的 `ah_tools` 行，已有档案的 include/exclude 不受影响（若档案使用白名单且未包含 `edit_file`，该工具对其不可见，属预期）。

### 26.3 检查点 `sessions`

```json
{
  "sessions": {
    "enabled": true,
    "checkpointEachStep": true,
    "checkpointDirectory": ".harness/checkpoints",
    "maxCheckpoints": 20
  }
}
```

| 字段 | 默认 | 说明 |
| --- | --- | --- |
| `checkpointEachStep` | `true` | 每个助手消息/工具结果后保存快照 |
| `checkpointDirectory` | `.harness/checkpoints` | 快照目录；空字符串表示仅内存（重启丢失） |
| `maxCheckpoints` | `20` | 每会话保留数量，超出淘汰最旧 |

- 快照只含会话历史与 `StateBag`；**不包含工作区文件**，回退不会还原已写入的文件。
- 删除会话会同时删除其检查点目录；损坏的快照会被跳过。

### 26.4 只读模式 `readonly`

- `agent.mode` 与档案 `mode` 可选值：`execute` / `plan` / `readonly`。
- `readonly` 与 `plan` 都会在运行时拒绝需要审批的工具；区别是 `readonly` 的提示语不要求输出计划。
- 兼容：既有的 `execute`/`plan` 行为不变；读取旧档案默认仍是 `execute`。

### 26.5 审批规则清理

- 管理端“总是允许”会写入 `ah_approval_rules`；排查“为什么没有弹审批”时先查 `/api/meta` 的 `approvalRules`，并用 `DELETE /api/approval-rules?tool=…` 清理。

## 27. 命令、hooks、仓库地图与文件快照（2026-12-18）

### 27.1 斜杠命令 `commands`

```json
{
  "commands": {
    "enabled": true,
    "items": [
      {
        "name": "review",
        "description": "审查改动风险",
        "template": "请审查以下范围：{args}",
        "enabled": true,
        "allowArguments": true
      }
    ]
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `enabled` | 总开关；关闭时不返回命令，输入按普通消息处理 |
| `name` | 命令名（不含 `/`），大小写不敏感；重复/含空白/含斜杠会在启动期报错 |
| `template` | 提示词模板，`{args}` 替换为参数；不含占位符时参数追加到末尾 |
| `allowArguments` | false 时带参数会返回 400 |
| `enabled`（条目） | 单条命令开关 |

- 只在「第一段命令名与配置完全一致」时展开；`/usr/bin/ls`、未知命令按普通文本发送。
- 命令不会执行外部命令，因此不需要审批；权限码复用 `chat.use`。

### 27.2 hooks `hooks`

```json
{
  "hooks": {
    "enabled": false,
    "maxOutputChars": 4000,
    "items": [
      { "event": "pre_tool", "command": "echo $HARNESS_TOOL", "match": "write_file",
        "timeoutSeconds": 10, "failurePolicy": "ignore" }
    ]
  }
}
```

| 字段 | 说明 |
| --- | --- |
| `enabled` | **默认 false**；开启后才会执行任何 hook |
| `event` | `run_start` / `run_end` / `pre_tool` / `post_tool` |
| `match` | 工具名通配（仅工具事件生效，默认 `*`） |
| `timeoutSeconds` | 1–120s，超时会终止子进程 |
| `failurePolicy` | `ignore`（默认，仅审计）/ `abort`（pre_tool/run_start 中止运行） |

- 环境变量：`HARNESS_EVENT`、`HARNESS_AGENT`、`HARNESS_SESSION_ID`、`HARNESS_TOOL`、`HARNESS_ARGS`、
  `HARNESS_RESULT`、`HARNESS_OK` 等；工作目录为 `tools.workspaceRoot`。
- 审计：日志中心模块 `hook`，记录命令、退出码、耗时与截断输出；`GET /api/hooks` 只返回开关/数量/扩展点。
- 安全：命令仅来自管理员配置；不要在这里拼接不可信输入（payload 用环境变量传入）。
- 兼容：默认关闭，不配置 `hooks` 时行为与旧版本完全一致。

### 27.3 仓库地图 `repoMap`

```json
{ "repoMap": { "enabled": true, "maxDepth": 3, "maxEntries": 400, "maxChars": 6000, "refreshSeconds": 60 } }
```

- 惰性构建 + TTL 缓存；`maxEntries` 触顶会标注「结果已截断」，`maxChars` 触顶会追加截断说明。
- `/api/meta.repoMap` 返回文件/目录数、语言分布、主要目录、生成时间与字符数。
- 关闭后不扫描、不注入；旧配置无需迁移。

### 27.4 文件快照 `sessions`

```json
{
  "sessions": {
    "fileSnapshots": true,
    "maxSnapshotBytes": 524288,
    "rollbackOverwriteExternal": false
  }
}
```

| 字段 | 默认 | 说明 |
| --- | --- | --- |
| `fileSnapshots` | true | 是否记录写/编辑/删除文件的写前/写后快照 |
| `maxSnapshotBytes` | 512KB | 单文件上限；超过则该文件不记录并标记不可回退（0 表示关闭快照） |
| `rollbackOverwriteExternal` | false | 回退时是否覆盖“工具执行后又被用户修改”的文件 |

- 快照与检查点同生命周期：`maxCheckpoints` 淘汰时一并删除 `.files.json`。
- 回退接口逐条返回 `{path, restored, reason}`；默认策略下外部修改的文件会跳过并给出原因。

## 28. 工作台与站内通知（2026-12-18）

本节没有新增配置键；通知/告警随数据库启用自动生效。行为与运维边界如下。

### 28.1 首页数据源

| 区块 | 接口 | 权限 |
| --- | --- | --- |
| 服务/数据库/模型 | `/api/health` | 无需登录 |
| 智能体/工具/MCP/技能计数 | `/api/meta` | 对应 `*.view`；403 时显示“无配置权限” |
| 数据库表数量 | `/api/admin/database` | `system.database`；403 时隐藏 |
| 最近会话 | `/api/sessions` | `chat.use` |
| 最近告警 | `/api/notifications?type=alert` | 登录即可（按当前用户过滤） |

### 28.2 告警去重与暂存

- 告警写入 `ah_notifications`，同类事件使用固定 `DedupKey` 合并，`Occurrences` 累加，不会因每次启动/每次健康检查重复插入。
- 数据库不可用时，`NotificationService` 写入 `.harness/pending-notifications.json`；下次成功启动自动补写并清空。
- 启动阶段异常会写 `.harness/startup-failure.json`（真实异常摘要），下次成功启动转成一条 `startup-failure:{stage}` 告警后删除。
- 这两个文件是本地运行时数据，测试/部署清理时可直接删除；不要提交到仓库。
- 模型回退告警取决于实际配置：只有 `provider != mock` 且运行时回退 Mock 时才产生；故意使用 mock 不会产生。

### 28.3 公告目标范围与时间

- `all`：所有登录用户。
- `role`：目标值为角色 ID（逗号分隔），按用户当前角色 ID 交集匹配。
- `user`：目标值为用户 ID（逗号分隔）。
- 时间统一存 UTC；前端使用本地时间输入并转换为 ISO 8601。
- 过期时间必须晚于发布时间；未到发布时间或已过期的公告不会出现在用户通知列表。
- 关联链接只允许站内路径（单个 `/` 开头）或 `http(s)`；其他协议会被后端 400 拒绝。

### 28.4 权限码

| 权限码 | 作用 |
| --- | --- |
| `notices.view` | 进入公告管理页、读取公告列表 |
| `notices.create` | 新建公告草稿/发布 |
| `notices.edit` | 编辑、发布、下架 |
| `notices.delete` | 删除公告 |

仅内置 `admin` 角色默认拥有；`operator`、`viewer` 均无公告管理权限。所有登录用户都可以读取自己的通知。

## 29. 字典配置与系统参数（2026-12-18，schema v16）

### 29.1 数据表

| 表 | 主键 | 说明 |
| --- | --- | --- |
| `ah_dict_types` | `Code` | 字典类型（稳定小写点分编码），含名称、说明、树形标记、排序、启停与内置标记 |
| `ah_dict_items` | `Id`（自增） | 字典项，唯一约束 `(TypeCode, Value)`；含 `ParentValue / Level / Path` 树形字段、`TagColor`、排序、启停、备注 |
| `ah_sys_params` | `Key` | 系统参数，含分组、名称、值、值类型、说明、`IsPublic`、`IsEditable`、`UpdatedBy` |

schema 版本从 v14 升到 **v15**（建表），再升到 **v16**（为既有内置角色补授字典/参数菜单）；`HarnessDatabase.Initialize()` 自动建表与回填，旧库升级不需要手工 DDL。
完整字段与索引见 [data-dictionary.md](data-dictionary.md)。

### 29.2 字典

- 运行期读取：`GET /api/dicts`（登录即可）返回启用类型与启用项的完整包；`GET /api/dicts/{code}` 额外返回树形结构。
- 管理接口：`/api/admin/dicts/types*` 与 `/api/admin/dicts/items*`，支持分页、关键字、树形父子、标签色与启停；系统内置类型/项不可删除，但可禁用或调整。
- RBAC：`dicts.view/create/edit/delete/toggle`；页面码 `config.dicts`，读取码 `dicts.view`。
- 缓存：`DictionaryService` 持有进程内快照，任何写操作调用 `Invalidate()` 递增版本并清空快照；管理接口响应中的 `cache.version` 可用于确认失效。
- 树形：层级与路径由服务端根据父级自动计算（`level=parent.level+1`，`path=parent.path/value`），拒绝自引用、成环与超过 16 级。
- 兼容回退：数据库关闭、升级未执行或某内置类型缺失时，服务使用与前端静态文案一致的内置字典；未知值原样返回，旧数据不会显示为空白。
- 前端：`dicts.ts` 登录后拉取一次字典，`DictTag.vue` 供状态字段展示标签与颜色；通知抽屉/公告管理/日志中心的硬编码枚举已改为“字典优先 + 静态文案回退”。开关参数 `features.dicts.enabled=false` 可让前端整体回退到静态文案。

### 29.3 系统参数

- 公开读取：`GET /api/system/params`（登录即可）只返回 `isPublic=true` 且非 `secret` 的参数；`GET /api/system/params/{key}` 同上。
- 管理接口：`GET/POST /api/admin/sys-params`、`PUT/DELETE /api/admin/sys-params/{key}`，响应中 secret 值固定为 `******`，并带 `encrypted / hasValue` 标记。
- 值类型：`string / number / bool / json / secret`；写入时按类型校验，非法数字/布尔/JSON 返回 400。
- RBAC：`params.view/create/edit/delete`；页面码 `config.params`，读取码 `params.view`。
- 加密：secret 值使用 AES-GCM（12 字节 nonce + 16 字节 tag）加密后落库，格式 `enc:v1:base64(...)`。密钥优先级：
  1. 环境变量 `HARNESS_PARAM_SECRET`（任意口令，SHA-256 派生）；
  2. 仓库根 `.harness/param-secret.key`（首次自动生成 32 字节，Unix 权限 0600）。
  历史明文 secret 在启动时由 `EnsureEncryptedAsync()` 就地加密（幂等）；错误密钥解密会记录告警并回退默认值，不会把密文当明文返回。
- 热更新：`SystemParameterService` 写入后失效缓存并触发 `Changed`；内置消费点 `notifications.pageSize.default` 在每次通知列表请求时读取，修改后无需重启立即生效。运行时间预算 `agent.runTimeoutSeconds` 同样每次运行读取（`RunTimeoutPolicy`），保存后下一次运行生效；跨实例通过配置变更表在 `web.configWatchSeconds` 内失效本地缓存。
- 键级范围校验：`agent.runTimeoutSeconds` 仅接受 `0`（不限制）或 `60-86400`（秒），其它值保存时直接 400；appsettings 的 `agent.runTimeoutSeconds` 仍允许 0-86400，便于自动化把预算缩短到秒级验证同一代码路径。
- 只读保护：`isEditable=false` 的系统参数拒绝修改；系统内置参数拒绝删除。
- 操作日志：所有写接口由现有 `UseHarnessOperationLogging` 自动记录（模块 `dicts` / `sys-params`）；请求体字段 `paramValue` 已加入 `logs.sensitiveKeys`，敏感值不会以明文进入操作日志。

### 29.4 种子与升级

- 代码种子（`SeedData(40/41/42)`，`profile=minimal`）写入 13 个字典类型与 81 个字典项、5 个系统参数；自然键分别为 `Code` 与 `TypeCode|Value`、`Key`。
- 菜单新增 `config.dicts`、`config.params` 及 9 个按钮权限；admin/operator 获得全部 11 个节点，viewer 只读 4 个（两个页面 + `dicts.view` / `params.view`）。
- 升级时会话内菜单由 `CoreMenuSeed`（order=10）写入；角色授权由 `CoreRoleSeed`（order=20）写入。missing-only 模式只给 admin 补新菜单，
  因此 **v16 回填** `BackfillVersion16()` 会为既有内置 admin/operator/viewer 一次性补授缺失的字典/参数菜单，只插入缺失 `(RoleId, MenuCode)`，重复启动不产生重复行。
- 全新库启动（不预跑 `--seed`）：`Initialize()` 建表 → 代码种子写入菜单、角色、字典/参数与管理员；实测 schema=16、13 类型、81 项、4 参数、11 个菜单。
- 现有 v15 库启动：自动升级到 v16，字典/参数数据与菜单不重复插入；种子报告应为 `inserted=0`、`skipped=236`。
- `force` 只重置内置项，管理员新增/修改的数据保留；禁用/删除行为与既有配置模块一致。
- 自测：`--self-test` 的“字典配置”“系统参数”用例覆盖 13/81/5 种子计数、11 个菜单、三角色授权、重复种子幂等、v14→v16 建表、v15→v16 补授、树形、缓存失效、内置回退、AES 加解密、掩码、类型校验、热更新与删除保护。

### 29.5 已知限制

- 字典/参数缓存为单进程内存快照；多实例部署时各自失效，跨实例一致性依赖数据库轮询（当前项目为单实例部署）。
- 树形字典的父级变更不会级联重写子节点的 `Level/Path`；需要移动子树时请按层级从根到叶调整。
- 敏感参数只保护“值”，键名、分组与说明仍会出现在管理与操作日志中。
- `docs/sqlserver-schema.sql` 是历史静态快照，未包含 v15 新增的 3 张表；SQL Server 实际建表以实体注解与 [data-dictionary.md](data-dictionary.md) 为准。
