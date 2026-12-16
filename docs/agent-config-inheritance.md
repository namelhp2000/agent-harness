# 智能体配置继承与工具/技能调用链路

## 1. 解析链路

```text
appsettings.json
  → appsettings.{Environment}.json
  → HARNESS_CFG__* / HARNESS_* 环境变量
  → 数据库配置覆盖（模型档案 / 智能体档案 / 工具 / MCP / 技能）
  → AgentProfileResolver.Resolve(agentId)
       ├─ AgentSettings = 全局 agent + 档案覆盖
       ├─ ModelSettings = 按档案 model 名称选择模型档案（default = 根 model）
       ├─ ToolSelection / SkillSelection / McpServers 合并
       └─ 指令文件读取、压缩/审批/后台参数解析
  → HarnessRuntimeBuilder.BuildOptions(profile)
       ├─ 工具过滤、技能来源、MCP 连接、上下文提供器
       └─ ChatClientAgentOptions
  → ChatClientAgent / ToolInvoker 运行时
```

管理端保存后 `ApplyAndRespondAsync` 会重建 `WebHostState` 的运行时条目并清理元数据缓存，下一次请求即使用新配置。

## 2. 继承矩阵

| 配置项 | 全局默认 | 模型档案 | 智能体档案 | 运行时合并/语义 |
| --- | --- | --- | --- | --- |
| 指令 | `agent.instructions` / `instructionsFile` | — | `instructions` / `instructionsFile` | 档案内联 > 档案文件 > 全局内联 > 全局文件 > 内置默认 |
| 模型 | `model` | `models.<name>` 完整连接参数 | `model` 选择档案名 | 选择而非字段合并；`default` 指根 `model` |
| 迭代/工具调用/结果上限/超时 | `agent.*` | — | 同名字段覆盖 | 标量 `profile ?? global` |
| 并行度 / 只读重试 | `agent.maxParallelToolCalls` / `toolMaxRetries` | — | — | 当前仅全局；1 / 0 保持串行、不重试 |
| 工具白名单 | `agent.tools.include` | — | `agents.<id>.tools.include` | 档案为空继承全局；非空覆盖全局 |
| 工具黑名单/类别黑名单 | `agent.tools.exclude*` | — | 同名字段 | 与全局合并，档案不能放开全局禁止项 |
| MCP 服务器 | `agent.mcpServers` | — | `agents.<id>.mcpServers` | 空继承全局；非空覆盖；`none` 完全禁用 |
| 技能总开关 | `skills.enabled` + `agent.enableSkills` | — | `enableSkills` | 全局与档案同时为真才启用 |
| 技能白名单 | `skills.include` | — | `skills.include` | 档案为空继承；非空覆盖 |
| 技能黑名单/追加目录 | `skills.exclude` / `paths` | — | 同名 | 与全局合并/追加 |
| MCP 技能源 | `skills.sources` | — | `skills.mcpSources` | 空继承；非空覆盖；且必须属于该档案选中的 MCP 服务器 |
| 技能脚本 | `skills.enableScripts` | — | `skills.enableScripts` | 档案值 `??` 全局；脚本执行受审批与超时约束 |
| 压缩 | `compaction.enabled` + `agent.enableCompaction` | — | `enableCompaction` | 档案覆盖后再与档案能力位取与；策略/预算/窗口来自全局 |
| 审批 | `approval.mode` / `rules` / `web.approvalTimeoutSeconds` | — | 初始 `mode`（execute/plan） | 审批模式与规则全局；档案仅决定初始 plan/execute |
| 后台任务 | `backgroundAgents.*` | — | `enableBackgroundAgents` | 档案只控制是否允许派生；并发/超时/深度/审批全局 |
| LoopAgent | `loopAgent.*` | — | — | 全局 |
| 消息注入 / 检查点 | `messageInjection` / `sessions.checkpointEachStep` | — | — | 全局 |
| Todo / 记忆 | `tools.enableTodo` / `memory.enabled` | — | `enableTodo` / `enableMemory` | 全局能力与档案开关同时为真 |

## 3. 生效配置预览

- 接口：`GET /api/admin/agents/{id}/effective`（需要 `agents.view`）。
- 返回：模型、指令来源、限制、能力、工具选择与暴露列表、技能清单、MCP、压缩、审批、后台参数，以及 `sources` 字段来源标注。
- 不返回任何密钥；只返回 `hasCredentials`、`apiKeyEnv`、`apiKeySource`。
- 界面：配置中心 → 智能体 → 操作列「生效配置」，展示继承来源、工具/技能表格与完整 JSON。

字段来源含义：

| 值 | 含义 |
| --- | --- |
| `profile` / `profileFile` | 档案显式覆盖 |
| `global` | 继承全局 |
| `global+profile` | 全局与档案合并（黑名单、追加目录等） |
| `none` | 未配置 |

## 4. 工具调用优化

| 能力 | 实现 |
| --- | --- |
| 注册与分组 | 工具带 `Category`；`/api/meta` 与生效配置按类别统计 |
| 按需暴露 | 统一 `ToolFilter` 在静态/技能/MCP/插件工具装配后过滤；技能采用渐进披露（清单 → `load_skill` → 资源） |
| 并行调用 | `agent.maxParallelToolCalls`（1-16）；仅同批全部为 `IsParallelSafe` 且无需审批的只读工具才并行，结果按调用顺序回填 |
| 超时与取消 | `toolTimeoutSeconds` 链接请求取消令牌；超时杀当前等待并回填错误 |
| 重试 | `agent.toolMaxRetries`（0-3）；只读且并行安全工具对超时/IO/HTTP 瞬时错误重试，有副作用工具永不自动重试 |
| 错误回填 | 未知工具、参数异常、超时、执行异常统一转为 `FunctionResultContent(isError=true)`，不中断循环 |
| 结果截断 | `maxToolResultChars` 截断并追加提示 |
| 审批 / plan | `RequiresApproval` 工具在 plan 模式直接拒绝；审批拒绝返回可继续对话的错误 |
| 可观测 | `tool.call` Activity 记录工具名、CallId、耗时、结果长度、尝试次数、错误类型；事件流记录开始/完成/审批 |

并行安全工具：`read_file`、`list_directory`、`search_files`、`grep`、`now`、`http_get`（仍受审批与 SSRF 限制）。写文件、删目录、Shell、Todo、记忆、后台任务、技能脚本默认不并行。

## 5. 技能链路

| 阶段 | 行为 |
| --- | --- |
| 发现 | 目录 `skills.paths`、`skills.sources`（directory / mcp / class / inline）、档案 `additionalPaths` |
| 渐进披露 | 每轮只注入技能清单；`load_skill` 加载正文；`read_skill_resource` 读取资源；正文按 `maxBodyChars` 截断 |
| 资源/脚本 | 资源路径限制在技能目录；脚本受 `enableScripts`、审批、`scriptTimeoutSeconds` 约束 |
| MCP / 类技能 | MCP 技能源必须对应该档案选中的服务器；类技能通过 include/exclude 过滤 |
| 按智能体隔离 | 每个档案独立构建 `AgentSkillsProvider` 与工具过滤；禁用技能/禁用 MCP 不会泄露到其他档案 |

## 6. 可验证方式

```bash
# 离线：继承、并行、重试、超时、错误回填
HARNESS_MODEL_PROVIDER=mock HARNESS_DB_CONNECTION='Data Source=/tmp/selftest.db' \
  dotnet run --project src/AgentHarness.Cli -- --self-test

# 在线：保存档案 → 运行时工具隔离 → 生效配置
BASE=http://localhost:5170 ./scripts/audit/effective-config-test.sh

# 全量回归
BASE=http://localhost:5170 ./scripts/audit/config-matrix-test.sh
BASE=http://localhost:5181 ./scripts/audit/legacy-regression.sh
```

`effective-config-test.sh` 会创建临时智能体，分别验证“排除 now”“仅暴露 now”在 `/api/meta` 与生效配置中立即生效，然后删除该档案。
