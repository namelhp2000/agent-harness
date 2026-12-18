# 智能体绑定 → 对话运行时：全链路与验证矩阵

更新：2026-12-17
适用代码：`AgentHarness.Web` / `AgentHarness.Hosting` / `AgentHarness.Core`

本文回答一个问题：**智能体档案里绑定的工具、技能、MCP，是否真的在对话里生效并可调用**。
所有结论按三档标注，避免把「配置正确」误当成「已调用验证」：

| 档位 | 含义 | 证据来源 |
| --- | --- | --- |
| 配置态 | 数据库/配置文件里的绑定值 | `/api/admin/agents`、`/api/admin/skills`、`/api/admin/mcp-servers` |
| 运行时态 | 装配后真正可用的资产 | `/api/meta?agent=…`（工具表含 `isSystem`、技能清单、MCP 工具/资源/提示词） |
| 真实调用 | 对话中模型发起并成功执行 | `/api/chat` SSE：`model_request.toolNames`、`tool_start`、`tool_end` |

---

## 1. 结论摘要

1. 四个内置档案（`default` / `coder` / `planner` / `researcher`）的工具、技能、MCP 绑定**全部按配置生效**：配置规则推导出的工具集合 = `/api/meta` 工具表 = 对话首轮 `model_request.toolNames`，三者集合完全一致。
2. 技能调用工具（`list_skills` / `load_skill` / `read_skill_resource` / `run_skill_script`）由 `AgentSkillsProvider` 按技能可见性自动注入并标记 `isSystem=true`，**不受**档案/全局工具白黑名单影响；技能为空时这四个工具整体不出现。
3. MCP `demo`（stdio）连通正常：`tools/list`、`tools/call`、`resources/read`、`prompts/get` 全部实测通过；工具白/黑名单（`toolDeny: skills_*`）有效。另用最小 HTTP MCP 服务器验证了 Streamable HTTP 传输与对话内调用。
4. `mcpServers: ["none"]`、`skills.mode=off/selected`、`skills.mcpSources: ["none"]`、模块开关（`enableTodo=false` 等）的隔离均实测生效。
5. 本轮修复了 2 个真实问题（对话工具清单不可观测、无效档案静默回退默认档案），并补了 2 个离线可复现的 Mock 触发点与 1 条自测用例。

---

## 2. 全链路分层与「绑定不生效」失效点

```
配置/数据库(ah_agents/admin_*)
  → AgentProfileResolver.Resolve          合并全局基线 + 档案覆盖
  → HarnessRuntimeBuilder.BuildOptions    过滤规则、技能四态、MCP 选择、技能源
  → HarnessAgentFactory.CreateAsync       静态工具 / MCP 适配 / 上下文提供器 / ToolFilter
  → /api/meta                             运行时快照（工具、技能、MCP）
  → POST /api/chat (SSE)                  对话工具表（model_request.toolNames）
  → ChatClientAgent.PrepareAsync          提供器注入 + 统一过滤 + 去重
  → 模型发起 FunctionCall
  → ToolInvoker.InvokeAsync               查找/审批/超时/执行/截断
  → McpClient / 本地 AIFunction            真实执行
  → FunctionResultContent 回填会话 + SSE tool_end
```

| 层 | 载体 | 可能造成「绑定不生效」的点 | 本次验证 |
| --- | --- | --- | --- |
| L1 配置/数据库 | `ah_agents.ToolsJson/SkillsJson/McpServersJson`、`ah_tools`、`ah_mcp_servers` | ① 数据库覆盖了 appsettings 但未热重载；② 档案被禁用（`Enabled=false`）→ 运行时不存在；③ 同一字段同时存在旧 `include/exclude` 与新 `mode/names`；④ 工具/技能/ MCP 名称拼写与真实名称不一致；⑤ 种子只在首次写入，之后改动 seed 不会覆盖既有行 | 配置态读取 + 热更新用例 + 全新库对照 |
| L2 档案解析 | `AgentProfileResolver` | ① 档案 `tools.include` 为空被误判为「关闭」；② `mcpServers: []` 被当成「一个都不连」；③ `skills.mode=inherit` 覆盖了基线而非继承；④ 档案不存在时静默回退默认档案 | 静态矩阵 + 无效档案 400 用例 |
| L3 运行时装配 | `HarnessRuntimeBuilder.BuildOptions` | ① 全局 `tools.*` 模块关闭（如 `enableShellTool=false`）导致工具根本没装配；② `CombineToolFilters` 档案规则与全局排除的合并顺序；③ 插件 `ExtraTools` 未参与过滤 | 静态矩阵（模块开关优先级用例） |
| L4 系统技能工具 | `AgentSkillsProvider.InvokingCoreAsync` | ① 技能为空时仍注入 4 个空工具；② 技能工具被档案白名单误过滤；③ `run_skill_script` 在 `enableScripts=false` 时仍出现 | 静态矩阵 + `isSystem` 断言 |
| L5 技能绑定四态 | `SkillBinding.Apply` + `CombineSkillSelection` | ① `selected` 名字与技能库不匹配（大小写、旧名）；② `off` 仍加载技能源；③ 旧 `include` 通配在迁移后语义漂移 | 静态矩阵（四态）+ 临时档案 |
| L6 MCP 与技能源 | `McpToolLoader`、`EnsureSkillSourceServersAsync` | ① 服务器 `enabled=false`/`required=false` 连接失败被静默跳过；② `toolAllow/toolDeny` 匹配的是远端名而非暴露名；③ 档案白名单把 `demo__*` 一并过滤；④ `skills.mcpSources: ["none"]` 只关技能源、不关 MCP 工具；⑤ 档案 `mcpServers: ["none"]` 时 MCP 技能源仍被加载 | MCP 矩阵 + 隔离用例 |
| L7 `/api/meta` | `WebHostState.GetMetaAsync` | ① 按档案缓存未清理（配置重载后陈旧）；② 提供器工具靠「一次性会话」探测，探测失败只记 Debug 日志；③ 把系统工具错误地套用工具过滤（或反之） | 全档案 meta 对照 |
| L8 对话工具表 | `ChatClientAgent.PrepareAsync` | ① 提供器异常被吞掉（只发 `warning` 事件），工具静默缺失；② 同名工具去重后版本不确定；③ **对话实际下发的工具清单原先不可观测**（本轮修复） | `model_request.toolNames` 与 meta 集合比对 |
| L9 模型发起调用 | 模型策略 | ① 真实模型可能「看到工具但不调用」；② Mock 只能覆盖预置意图 | 结论单列，见第 9 节限制 |
| L10 执行 | `ToolInvoker` / `McpClient` | ① 工具不在当前工具表 → 返回 `isError`「不存在名为…」（越权调用被拒）；② 未走审批策略；③ MCP 远端报错被包装成工具错误 | 越权用例 + 审批用例 |
| L11 回填/审计 | 会话历史、SSE、`ChatRunRecorder` | ① 结果截断；② 事件缺失导致前端工具卡片丢失 | SSE `tool_end.result` 断言 |

> 补充：`/api/mcp/{server}/call|resource|prompt` 是**管理员排障接口**（权限 `mcp.debug`），直接面向 MCP 服务器，不经过档案工具过滤；模型侧永远看不到被过滤的工具。

---

## 3. 绑定语义与优先级

1. **模块开关 > 绑定清单**：`enableTodo`/`enableMemory`/`enableAgentMode`/`enableBackgroundAgents`/`enableSkills` 为 false 时，对应提供器不装配，`include` 里写了也不会出现（本次用 `enableTodo=false` + `include:["todos_*"]` 验证）。
2. **工具 include 是全量白名单**：静态工具、插件工具、MCP 工具、提供器工具一视同仁；因此「白名单里没有 `demo__*`」= MCP 已连接但工具不可用（`planner` 即如此，`/api/meta` 的 MCP 工具列表为空，与运行时一致）。
3. **exclude / excludeCategories 始终合并**，档案无法通过空列表放开全局安全限制。
4. **技能绑定**：`inherit`（沿用基线）/ `all`（当前可见全部）/ `selected`（显式清单）/ `off`（不加载）；`selected` 只认名称，不认通配；旧 `include/exclude`（含 `none`、通配）由迁移器展开为显式清单。
5. **MCP 选择**：`[]` = 继承（默认连接全部已启用服务器）；`["none"]` = 一个都不连；`["demo"]` = 只连指定服务器。
6. **MCP 技能源**：`skills.mcpSources` 为空 = 继承基线；`["none"]` = 不加载任何 MCP 来源技能（MCP 工具不受影响）；服务器必须在档案的 `mcpServers` 内才会被用于技能源。
7. **无效档案**：`/api/chat` 收到未知或已禁用的 `agent` 返回 400，不再静默回退默认档案（本轮修复）。
8. **plan 模式**：工具仍在工具表里（配置态可见），但运行时对 `RequiresApproval` 工具直接拒绝并回填错误，不进入审批。

---

## 4. 每档案生效矩阵（配置态 → 运行时态 → 真实调用）

基线：`/workspace` 服务实例，数据库 `/tmp/agentux.db`，模型 `mock(offline)`（无真实密钥）。

| 档案 | 配置态绑定 | `/api/meta` 工具（非系统 / 系统） | 对话 `toolNames` | 技能 | MCP |
| --- | --- | --- | --- | --- | --- |
| `default` | 工具无限制；技能 `all`；MCP 继承 | 29 / 4 | 集合一致（33） | 5（builtin + imported + mcp + class + inline） | demo 连接，6 个工具 + 2 资源 + 1 提示词 |
| `coder` | `exclude: http_get`、`excludeCategories: network` | 28 / 4 | 集合一致（32） | 5 | demo 6 个工具 |
| `planner` | `include` 只读白名单；`enableMemory=false`；`enableScripts=false`；MCP 继承 | 11 / 3 | 集合一致（14） | 5（不含脚本工具） | demo 已连接但工具 0（白名单未含 `demo__*`） |
| `researcher` | `include` 只读 + `http_get` + `demo__*`；技能 `selected=["workspace-inspector"]`；`enableScripts=false` | 21 / 3 | 集合一致（24） | 1 | demo 6 个工具 |

要点：

- `planner` 的 `include` 里写了 `memory_*`，但 `enableMemory=false`，因此**运行时没有记忆工具**（配置态与运行时态的差异被显式记录，不是缺陷）。
- `planner` / `researcher` 关闭脚本后，`run_skill_script` 不注入；`list_skills` / `load_skill` / `read_skill_resource` 仍注入。
- 技能工具在 `/api/meta` 中 `isSystem=true`、`category=skill`。

### 4.1 能力类别真实调用矩阵

| 类别 | 代表工具 | 使用档案 | 结果 |
| --- | --- | --- | --- |
| 文件读 | `list_directory` | default / coder / planner / 交叉档案 | 成功 |
| 文件写 | `write_file` | default / coder | 触发审批（category=file）→ 允许后落盘成功；`planner` / `researcher` 工具表中不存在，模型无法调用 |
| 时间 | `now`（本地）/ `demo__get_current_time`（MCP） | default / coder / researcher / 临时档案 | MCP 存在时优先命中 MCP 工具；`mcp=none` 的档案命中本地 `now` |
| HTTP | `http_get` | default / researcher | 抓取 `https://example.com` 成功（内容含 `Example Domain`）；`coder` 不可见且未调用 |
| 待办 | `todos_add` | default / planner | 成功 |
| 记忆 | `memory_write` | default / researcher | 成功 |
| 后台任务 | `background_spawn` → `background_result` | default | 派发 + 回读成功 |
| 技能 | `list_skills` → `load_skill` → `read_skill_resource` → `run_skill_script` | default（脚本审批）、`e2e-skillscript`（脚本成功） | 审批分类为 `skill`；`workspace-inspector/scripts/smoke.sh` 返回 `exit_code=0` |
| MCP | `demo__word_count` / `demo__resource__*` / `demo__prompt__*` | default / researcher | 对话内 `tools/call` 成功；资源与提示词经调试接口验证 |

---

## 5. MCP 连通性结论

### 5.1 stdio（`demo`，默认配置）

| 项 | 结论 |
| --- | --- |
| 传输 | `stdio`，`dotnet mcp-servers/AgentHarness.DemoMcpServer/bin/Debug/net11.0/AgentHarness.DemoMcpServer.dll` |
| 握手 | `initialize` → `serverInfo/version`、`protocolVersion` 正常回填；`/api/meta` 的 `mcp[].serverName/serverVersion/protocolVersion` 有值 |
| `tools/list` | 暴露 6 个：`get_current_time`、`word_count`、`sum_numbers`、`resource__harness-handbook`、`resource__server-status`、`prompt__code_review` |
| 白/黑名单 | `toolDeny: ["skills_*"]` 生效（`demo__skills*` 不在 meta，也不在对话工具表） |
| `tools/call` | `get_current_time`、`word_count`（4 词 → 结果含 4）成功；未知工具返回 `isError` |
| 资源 | `resources/list` 2 条（`demo://handbook`、`demo://status`）；`resources/read` 返回正文 |
| 提示词 | `prompts/list` 1 条（`code_review`）；带 `language` 参数渲染正常；缺参时由服务器兜底（服务器行为，非 harness 缺陷） |
| 对话内调用 | `default` / `researcher` 的「现在几点了」命中 `demo__get_current_time`，`tool_end.isError=false` |

### 5.2 HTTP（Streamable HTTP，临时验证）

为验证非 stdio 路径，启动最小 HTTP MCP 服务器（`127.0.0.1:5199/mcp`，JSON 响应），通过管理端注册为 `httpdemo` 后：

| 项 | 结论 |
| --- | --- |
| 注册/热重载 | `POST /api/admin/mcp-servers` 成功后立即出现在档案可选项 |
| 连通 | `initialize`、`tools/list`（`get_time`、`echo`）成功 |
| `tools/call` | 调试接口 `echo("hello-http")` 返回 `echo:hello-http` |
| 对话内调用 | 临时档案绑定 `httpdemo` 后，「现在几点了」命中 `httpdemo__get_time` 并返回 HTTP MCP 文本 |
| 清理 | 删除服务器与临时档案后，`/api/admin/mcp-servers` 不再包含 `httpdemo` |

> 结论：两种传输共用 `IMcpTransport`（stdio 换行 JSON-RPC / HTTP POST + 可选 SSE 响应），工具适配与对话链路完全一致；HTTP 传输的会话头 `Mcp-Session-Id` 由客户端维护。

---

## 6. 临时档案隔离与交叉组合

| 临时档案 | 绑定 | 结论 |
| --- | --- | --- |
| `e2e-off` | `skills.mode=off`、`mcp=["none"]`、工具 include `["now","list_directory"]` | 技能 0、无技能工具、MCP 0；对话工具表恰为 2 个；「列出技能」不触发 `list_skills` |
| `e2e-selected` | 技能 `selected=["release-notes"]` | 只出现 `release-notes`；`list_skills` 结果不含其他技能；脚本工具按默认开启注入 |
| `e2e-nomcpsrc` | 技能 `all` + `mcpSources=["none"]`，MCP 绑定 `demo` | MCP 技能（`demo-mcp-skill`）不加载，其余技能正常；MCP 工具仍在且可调用 |
| `e2e-cross` | 工具 include `["list_directory","now","demo__*"]` + 技能 `selected=["workspace-inspector"]` + MCP `demo` | 三类能力共存：本地工具、MCP 工具、技能系统工具；对话工具表 = meta；`write_file`/`http_get` 不可见且未被调用 |
| `e2e-plan` | `mode=plan` + 绑定 `write_file` | 工具在表中，运行时报错「当前处于 plan 模式」，未进入审批、未落盘 |
| `e2e-hot` | 先 `include=["now"]`，后改为 `["now","list_directory"]` | 保存后立即生效（无需重启），对话可调用新工具 |
| `e2e-http` | 绑定 HTTP MCP | 见 5.2 |
| `e2e-missing`（不存在） | `/api/chat` | 400「智能体不存在或已禁用」 |

---

## 7. 本轮修复清单

| # | 问题 | 根因 | 复现路径 | 修复 |
| --- | --- | --- | --- | --- |
| 1 | 无法核对「对话实际下发的 tools 列表」与绑定是否一致 | `ModelRequestEvent` 只带 `ToolCount`，SSE `model_request` 只有 `iteration/messageCount/toolCount` | 抓 SSE 只能看到数量，看不到名字；比对只能靠推断 | `ModelRequestEvent` 增加可选 `ToolNames`，SSE `model_request` 增加 `toolNames`（**增量字段，兼容旧前端**） |
| 2 | 传入不存在/已禁用的 `agent` 会静默以默认档案运行 | `WebHostState.GetEntry` 对未知 ID 回退默认；`/api/chat` 未校验 | `POST /api/chat {"agent":"typo",…}` → 实际用 `default` 的全部工具，权限被放大 | 新增 `WebHostState.HasEntry`，`/api/chat` 对显式无效档案返回 400（空值仍走默认，行为兼容） |
| 3 | 离线 Mock 无法覆盖记忆与 HTTP 工具链 | Mock 没有对应意图分支 | 「记住…」「抓取 https://…」不会触发工具 | Mock 增加 `URL → http_get`、`记住/记忆 → memory_write` 两个确定性分支 |
| 4 | 缺少「未绑定工具不可见且越权调用被拒」的离线回归 | 只有在线用例 | — | 新增自测 `工具过滤：未绑定工具不可见且强行调用被拒绝`（74 → 75 条），同时断言 `ToolNames` 不含被过滤工具 |

### 迁移说明

- `model_request.toolNames` 为新增可选字段：旧前端忽略即可；旧的自定义事件消费方（CLI/审计）不受影响。
- `/api/chat` 的 400 只影响「显式传入无效 agent」的调用；不传 `agent` 或传空字符串仍使用默认档案，与旧行为一致。
- 未改动任何配置结构、数据库表结构或技能/MCP 绑定语义。

---

## 8. 三轮验证结果

| 轮次 | 用例 | 结果 | 说明 |
| --- | --- | --- | --- |
| 第一轮：构建 + 离线 | 解决方案构建、CLI 自测 75、评测 5、静态矩阵 6 | 75/75、5/5、6/6 | 静态矩阵覆盖四档案「配置规则推导 = meta」、技能四态、系统工具注入、MCP 暴露与技能源隔离、目录归属 |
| 第二轮：在线 API/SSE | 20（live 14 + isolate 3 + cross 1 + mcp 2） | 首次 18/20，定位 2 项后 20/20 | 2 项分别为：`web-search` 脚本缺 `requests`（环境依赖）、`planner` 绑定 `ollama` 但本机无服务（模型绑定）；均非绑定链缺陷，改为专用档案验证并单列结论 |
| 第三轮：修复后重跑 + 浏览器 | 30（static 6 + live 14 + isolate 7 + cross 1 + mcp 2）+ 全新库静态 6 + 浏览器 2 | 30/30、6/6、2/2 | 浏览器：切到 `researcher` 后头显示 24 工具 / 1 技能，对话出现 `list_skills`、`load_skill` 卡片、无控制台错误；配置中心编辑抽屉显示「技能 · 仅选择 1 项」 |

---

## 9. 限制与边界

1. **无真实模型密钥**：全部对话走 `MockChatClient`，只能证明「工具可用且能被调用」，不能证明真实模型的选择倾向（例如是否会主动用某个工具）。接真实模型后建议按本矩阵重跑 `live` 组。
2. **`planner` 绑定 `ollama`**：演示种子把它绑到 ollama，本机没有 Ollama 时对话直接报模型连接错误（配置态正确、运行时不可用）。矩阵验证时临时切到 mock 模型，结束后恢复原值。
3. **`web-search` 脚本依赖**：`scripts/search.py` 需要 `requests` 等第三方包，未安装时 `run_skill_script` 返回 `exit_code=1` 与 stderr；harness 不自动安装依赖。脚本成功路径用 `workspace-inspector/scripts/smoke.sh` 验证。
4. **MCP 调试接口**：`/api/mcp/{server}/…` 仅对 `mcp.debug` 权限开放，直接调用服务器能力，不套用档案工具过滤；如需完全禁用请关闭 `web.enableMcpDebugApi`。
5. **HTTP MCP 为自建桩**：验证的是传输与协议链路，未覆盖第三方服务器（如 SSE 长连接、鉴权头、会话恢复）。
6. **数据库与种子漂移**：`ah_agents` 是可编辑配置源，种子不会覆盖既有行；例如既有库里 `planner.mode=execute`，而 seed 为 `plan`。全新库验证结果与本仓库 seed 一致。
7. **本地导入技能**：`skills/imported/web-search` 属于运行期数据（未纳入版本管理），部署时需放在持久化卷，否则矩阵中的「imported 来源」用例会缺项。

### 2026-12-18 更正：planner 不再静态裁剪工具

上表 `planner` 的只读白名单与 `enableScripts=false` 属于旧种子/迁移行为，已修正：
`planner` 保留完整工具表与脚本能力，plan 模式由运行时拦截写/命令/脚本，切换到 execute 后
`run_skill_script`、`write_file`、`http_get` 等即可用（仍受审批规则约束）。
历史库由 `PlannerCapabilityMigrator` 一次性迁移；`researcher` 仍保持脚本关闭的只读档案。
因此上表 `planner` 行的工具数量与“不含脚本工具”描述仅代表修正前快照。
