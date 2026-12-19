# 智能体配置全链路深度分析（工具 / MCP / 技能绑定）

> 范围：AgentHarness `main`（基线 `021667d`）的智能体档案、工具、MCP、技能绑定与设置。
> 方法：先沿「实体/种子/RBAC → 管理 API → 前端配置页 → 校验 → 持久化 → 热重载 → 能力装配 → `/api/meta` → 对话运行时 → SSE/日志/审计」逐段审计，再对照
> hermes-agent（`91dbbc20`）与 deepseek-harness（`9e7a0955`）的同类处理。本文只描述分析与设计，落地结果见
> [agent-config-five-round-report.md](agent-config-five-round-report.md) 与 `agent-optimization-log.md`。

## 1. 结论摘要

1. **能力预览此前不是“最终能力”**：管理端“生效配置”直接读 `HarnessRuntime.Tools`（静态 + MCP，19 个），
   而 `/api/meta` 还会探测技能/待办/记忆/计划模式/后台智能体等上下文提供器注入的工具（37 个）。
   用户看到的数量与模型实际收到的工具表不一致，无法据此判断绑定是否成功。
2. **“写了但没生效”普遍是静默的**：白名单通配符拼错、include 与 exclude 同时命中、类别写成 `netwrok`、
   选中不存在的技能、绑定已停用的 MCP、`mcpSources` 不在档案 MCP 绑定内——运行时都只是少几个能力，
   没有冲突检测或显式提示。
3. **配置变更没有审计**：RBAC 鉴权完整，但智能体/工具/MCP/技能的增删改与启停只落业务表，
   没有 actor/action/target 审计，无法追溯“谁改了绑定”。
4. **热重载失败只存在于一次 toast**：写入数据库后运行期构建失败时，旧运行时继续服务；HTTP 仍可能返回 200，
   页面没有持久状态解释“数据库已保存、运行期未应用”。`required` MCP 启动失败还可能抛 `Win32Exception`，
   被全局异常处理成 500，并留下一个每次启动都会失败的启用配置。
5. **MCP 远程密钥只检查了 `env`**：HTTP 传输的 `url`/`headers` 中的 `${VAR}` 既不检查也不展开，
   变量缺失会退化成远端 401/404；hermes-agent 对同类情况是“失败关闭并点名变量”。
6. **服务端保存校验不完整**：重复项、`none` 与其它项混用、`selected` 空清单、
   `mcpSources` 引用不存在的服务器等，前端会拦一部分，但直接调 API 可以写入。

## 2. 上游参考实现

### 2.1 hermes-agent

| 主题 | 处理方式 | 证据 |
| --- | --- | --- |
| 工具集解析 | 工具按 toolset 注册，`resolve_toolset` 递归展开 includes，带 memo 与去重；平台/会话选中的 toolset 决定最终工具 | `tools/toolsets.py:404-450`；`cli-config.yaml.example:1466-1506`（`platform_toolsets`）、`1594-1650`（`toolsets` / presets） |
| 技能来源优先级 | `skills.external_dirs` 中本地目录优先，技能按来源与名称去重 | `cli-config.yaml.example:1217-1233` |
| MCP 配置 | stdio/http 共存，`env`/`headers` 支持变量；`mcp_server_enabled` 统一判定启停 | `cli-config.yaml.example:1660-1710`；`tools/mcp/models.py:279` |
| 远程 MCP 密钥 | HTTP url/headers 渲染后若仍含未解析 `${VAR}`，直接抛错并点名变量（失败关闭） | `tools/mcp/transport.py:1340-1356` |
| MCP 保存校验 | MCP 管理页保存时对整批条目逐项校验，任一条目可疑则拒绝整次保存，避免部分写入 | `hermes_cli/mcp_config.py:288-310` |
| MCP 安全审查 | 校验命令/参数、网络出口、持久化风险等 IOC | `hermes_cli/mcp_security.py:335-379` |

可借鉴：**失败关闭 + 点名缺失变量 + 整批保存原子性**。hermes 不把“变量没配好”留到远端报错。

### 2.2 deepseek-harness

| 主题 | 处理方式 | 证据 |
| --- | --- | --- |
| MCP 配置 schema | `schemastery` 定义 stdio/http 必填项、默认值、重连、工具加载策略；未知/缺失字段在加载期报错 | `packages/mcp/mcp-client/src/config.ts:64-107` |
| MCP 诊断码 | 稳定错误码：`CREDENTIALS_UNAVAILABLE`、`CREDENTIAL_NOT_FOUND`、`TOOL_REGISTRATION_FAILED`、`AUTHORIZATION_REQUIRED` 等 | `packages/mcp/mcp-client/src/diagnostic.ts:11-25` |
| 工具限制 | `tools.restrict()` 只接受已注册工具；空过滤拒绝；**未知 allow 名称直接抛错并列出已知工具**，deny 则可任意 | `packages/core/tools/src/index.ts:262-295` |
| 未知工具调用 | 统一 `ToolNotFoundError`，附带可用工具上下文 | `packages/core/tools/src/contracts.ts:369-485` |
| 预设注册 | 重复 id 抛错；预设激活失败记录为 broken；`diagnostic()` 可重新审计 | `packages/preset/agent-preset-registry/src/index.ts:123-170` |
| 生命周期 | 文档化 turn/step、工具与审批的时序 | `docs/agent-lifecycle.md`；`docs/config-catalog.md` |

可借鉴：**稳定诊断码 + 未知工具即报错 + 预设可复检**。这比“运行时少几个工具”更可运维。

## 3. 本系统逐段审计

### 3.1 实体、种子与 RBAC

| 项 | 输入 | 输出 | 触发 | 异常/边界 | 风险 |
| --- | --- | --- | --- | --- | --- |
| `AgentConfigEntity` / `ToolConfigEntity` / `McpServerConfigEntity` / `SkillConfigEntity` | 管理端 JSON、种子 | SqlSugar 行 | 启动 seed、CRUD | 字段以 JSON 文本存工具/技能绑定；无外键 | 绑定合法性只能靠应用层校验 |
| 种子 `CoreRoleSeed` | 内置定义 | admin/operator/viewer 与菜单 | 首次启动、missing-only | 不覆盖管理员改动 | operator 拥有配置全量权限；viewer 只读 |
| `RbacMiddleware` | 路径 + 方法 | 403 或放行 | 每次 `/api/admin/*` | 未知子路径可能落到默认权限 | 需持续维护路径映射（本系统已集中 `PermissionForPath`） |

审计结论：**实体层没有“绑定关系表”**，工具/技能/MCP 绑定都是 JSON 数组；优点是迁移简单，缺点是数据库无法约束、
统计与级联需要应用层补。当前删除 MCP 会主动解除智能体绑定，删除技能会解除绑定，方向正确。

### 3.2 管理 API 与保存前校验

| 端点 | 输入 | 输出 | 异常分支 | 边界 |
| --- | --- | --- | --- | --- |
| `POST/PUT /api/admin/agents` | `AgentUpsertRequest` | 保存 + 热重载 | 400 字段校验；409 冲突；404 | 部分更新按“请求值 → 已有值”合并 |
| `POST /api/admin/mcp-servers` | 传输、命令/URL、env/headers、required 等 | 保存 + 热重载 | 400 校验；500 运行期异常（修复前） | required 服务器连接失败会拖垮整个运行时 |
| `POST /api/admin/tools`、`/skills` | 模块参数/目录/内联 | 保存 + 热重载 | 400 | 技能导入需验证是否真正加载 |

基线校验缺口（已修复）：

- 工具白名单/黑名单/类别、技能 names/paths/mcpSources、MCP 绑定列表未做**空值、重复、超长**校验；
- `tools.include` 中 `none` 可以与其它项混用（前端有提示，后端没有）；
- `skills.mode=selected` 允许空清单，语义退化成 off；
- `skills.mcpSources` 只检查 `none` 互斥，不检查服务器是否存在；
- 配置变更没有审计记录。

### 3.3 前端配置页

| 页面 | 关键交互 | 现状/缺口 |
| --- | --- | --- |
| 智能体 | 抽屉表单，工具/技能/MCP 分 Tab；保存前 diff 确认 | 信息层级完整；但“生效配置”之前不同步提供器注入工具，且无诊断 |
| 工具 | 模块开关 + 工具级开关 | 类别为自由文本时易拼错，排除类别无建议（诊断已补提示） |
| MCP | stdio/http 表单、测试连接、工具列表 | 已有 `missingEnv` 提示；url/headers 变量此前不检查 |
| 技能 | 目录扫描、导入、绑定 | 绑定页有“未保存修改”提示；`selected` 空清单此前可提交 |

diff 确认是一个好设计：保存前能看见“将改什么”。但 diff 只比较表单，不解释**运行时会不会生效**，所以仍需诊断层。

### 3.4 持久化与热重载

`ConfigReloadService.ApplyEffectiveAsync`：

1. `ConfigLoader.Load` 读 appsettings；
2. `DatabaseConfigStore.ApplyAsync` 叠加数据库行（仅 enabled 行）；
3. `ConfigLoader.ValidateOrThrow`；
4. `WebHostState.ApplyConfigAndReloadAsync`：先构建新 `entries`，再原子替换字典与运行时；旧会话存在时拒绝重载。

边界与风险：

- 第 3 步失败：数据库已写入，运行期未应用；基线只弹一次 toast，无持久状态。
- 第 4 步抛非 `InvalidOperationException/IOException`（如 MCP 进程 `Win32Exception`）：`ApplyAsync` 未捕获，
  端点返回 500，配置仍留在数据库。
- 新 `entries` 构建成功但 `Approvals.ResetRules` 失败：仍会记录失败（本次实现），但运行时已替换，属于极端分支。
- 并发保存：`_reloadGate` 串行化，最终配置为最后一次写入；无版本号，无法判断“我保存后被别人覆盖”。

### 3.5 档案能力装配

`AgentProfileResolver` + `HarnessRuntimeBuilder` + `HarnessAgentFactory`：

| 阶段 | 规则 | 边界 |
| --- | --- | --- |
| 工具合并 | 档案 `include` 非空则覆盖全局；`exclude` 与全局并集；`excludeCategories` 并集 | 空 include 表示继承全局，不能用“空”表达“无工具”，需 `none` |
| 工具过滤 | `BuildToolFilter` 编译为 `Func<AITool,bool>`，作用于静态 + MCP + 插件工具 | **`IsSystem` 工具绕过过滤**（技能、`ask_user`） |
| MCP 解析 | 档案列表为空 → 全局全部启用；非空按名筛选；`none` → 无 | 已停用服务器被静默跳过 |
| 技能解析 | `inherit/all/selected/off`；旧 `include/exclude` 迁移为显式清单 | `selected` 中不存在的技能被静默忽略；`mcpSources` 未绑定服务器被跳过 |
| 系统工具 | 技能四件套、`ask_user` 等由提供器注入 | 不受类别排除影响；类别写 `skill` 不会关闭技能 |

**关键发现**：`excludeCategories: ["skill"]` 看起来能关闭技能工具，实际因为 `IsSystem` 直接绕过过滤而完全无效。
这是一个典型的“配置语义与运行时语义不一致”，必须显式提示。

### 3.6 `/api/meta` 与对话运行时

`/api/meta` 会：

1. 解析档案；
2. 枚举静态/MCP/插件工具；
3. 逐个调用 `IContextProvider.InvokingAsync` 探测提供器注入的工具；
4. 应用 `IsToolAllowed`，去重排序；
5. 返回工具、技能、MCP、审批、档案。

对话时 `HarnessAgentFactory` 再按同一过滤器装配，提供器在实际运行时注入工具。因此：

- `/api/meta` 是“模型最终会看到的工具表”的可靠近似；
- `HarnessRuntime.Tools` 只是“工厂直接持有的工具”，不含提供器注入项；
- 管理端预览若直接读 `Runtime.Tools`，就会低估能力（实测 19 vs 37）。

### 3.7 SSE、日志与审计

- SSE 的 `model_request.toolNames` 是本轮实际下发的工具名，可作为“绑定是否生效”的运行时证据；
- 工具执行、审批、错误都有事件与日志；
- 基线审计只覆盖认证/权限/审批等，不覆盖配置 CRUD；
- 配置变更缺少 actor、before/after、结果，无法回答“谁把 MCP 解绑了”。

## 4. 问题清单与优先级

| ID | 问题 | 影响 | 优先级 | 处理 |
| --- | --- | --- | --- | --- |
| F1 | 生效预览工具数不含提供器注入工具 | 预览与 `/api/meta` 不一致，误导配置 | P0 | 预览复用 `/api/meta` 探测结果，新增 `AllTools` 记录过滤前集合 |
| F2 | 无绑定诊断（未命中/冲突/未知类别/缺失技能/停用 MCP） | 能力静默丢失 | P0 | 新增 `AgentBindingDiagnostics`，稳定 code/level/field/message/suggestion |
| F3 | 保存校验不完整（重复、none 混用、selected 空、mcpSources 不存在） | 非法配置可入库 | P0 | 服务端补齐校验，返回字段级错误 |
| F4 | 配置 CRUD 无审计 | 无法追责/回溯 | P1 | 注册 `AuthService`，智能体/工具/MCP/技能写操作记录审计 |
| F5 | 热重载失败无持久状态；非 IO 异常变 500 | 用户不知道“已保存未应用” | P0 | `RuntimeApplyStatus` + 页面常驻告警；`ApplyAsync` 捕获所有非取消异常 |
| F6 | required MCP 失败留下启用配置，重启可能再次失败 | 服务不可用风险 | P0 | 保存/启停失败自动回滚数据库并重新应用旧配置 |
| F7 | MCP url/headers `${VAR}` 未检查/未展开 | 远端 401/404，根因不可见 | P1 | 环境体检覆盖 url/headers；HTTP 传输展开变量；缺失即失败关闭 |
| F8 | 预览 `model.isMock` 不反映运行期回退 | 误以为在用真实模型 | P1 | 增加 `runtime.mockFallback` 与页面提示 |
| F9 | 配置页无诊断区、无过滤清单 | 用户无法定位“为什么没生效” | P1 | 预览新增诊断表、被过滤工具、技能库差集、MCP 缺失变量 |
| F10 | DB 实体缺少 `RunTimeoutSeconds/ShowReasoning/EnableBackgroundAgents` | 这些能力只能改 appsettings | P2 | 记录为已知限制，未在本轮扩大 schema |

## 5. 优化设计

### 5.1 `AgentBindingDiagnostics`（Core，纯函数）

输入事实：工具 include/exclude/categories + 已知工具（名称/类别）+ 过滤结果；技能模块开关、mode、names、
技能库、附加目录、mcpSources、脚本开关；MCP 选择、服务器配置/启停/缺失变量、运行时问题。

输出 `BindingDiagnostic(code, level, field, message, suggestion)`，规则包括：

- `tools.include.none-mixed` / `tools.include.none`
- `tools.include.unmatched`
- `tools.exclude.shadows-include` / `tools.category.shadows-include`
- `tools.category.system-ignored`（`skill/elicitation/system` 不受过滤）
- `tools.category.unknown`
- `tools.filtered-out`（info，列出被过滤静态工具）
- `skills.mode.invalid` / `skills.selected.empty` / `skills.selected.missing`
- `skills.off-with-selection` / `skills.module-disabled` / `skills.scripts.global-off`
- `skills.mcpSources.none-mixed` / `skills.mcpSources.missing` / `skills.mcpSources.unbound`
- `mcp.selection.none-mixed` / `mcp.binding.missing` / `mcp.binding.disabled`
- `mcp.env.missing` / `mcp.runtime.failed`

纯函数无 IO，管理端与单测共用，避免“前端提示一套、后端校验另一套”。

### 5.2 有效能力预览

`EffectiveConfigPreview` 改为接收 `MetaDto` 与技能库：

- 工具清单 = `/api/meta` 的最终工具表，标记 `system`，数量与对话一致；
- `filtered` = `Runtime.AllTools` 中 `!IsSystem && !IsToolAllowed` 的静态工具；
- `skills.filtered` = 技能库差集；
- `mcp.servers` 带 `missingEnvironment`；
- `runtime.issues` / `runtime.apply` / `runtime.mockFallback`；
- `diagnostics` + `diagnosticSummary`。

### 5.3 保存校验与服务端兜底

- 列表字段统一 `CheckListEntries`：空值、重复项、长度（工具 128、MCP 名 64、路径 512）；
- `none` 必须单独出现（tools/skills.mcpSources/mcpServers）；
- `selected` 必须有 names；
- `mcpServers` / `mcpSources` 必须引用已配置服务器；
- 技能模式非 selected 时清空 names；
- 工具选择 JSON 显式 null 归一为空数组，避免旧客户端触发 NRE。

### 5.4 热重载原子性与回滚

- `WebHostState.LastApply` 记录 `applied/at/error/agentCount/toolCount`；
- `ApplyAsync` 捕获所有非取消异常，返回 `applied=false` 而不是 500；
- 管理端写操作在 `applied=false` 时返回 400，明确 `saved/applied`；
- 对高风险写操作（MCP 创建/更新/启停/删除、智能体创建/更新/启停）执行 `ApplyWithRollbackAsync`：
  构建失败 → 恢复数据库快照 → 重新应用旧配置 → 返回 `rolledBack=true`；
- MCP 删除回滚同时恢复被解除的智能体绑定。

### 5.5 权限与审计一致性

- `AuthService` 在 `builder.Build()` 前创建并注册为单例，管理端点可注入；
- 智能体 create/update/delete/default/toggle、工具 create/update/delete/toggle、
  MCP create/update/delete/toggle、技能 create/update/delete/toggle/binding 均写审计；
- 审计失败不阻断已落库的配置写入（仅吞掉审计异常），但配置本身有业务表可核。

### 5.6 MCP 远程密钥

- `McpEnvironmentInspector.FindMissing` 增加 `url` 与 `headers` 的 `${VAR}` 扫描；
- `McpClient` HTTP 请求构造时对 URL 与 header 值调用 `Expand`；
- 缺失变量时 `DescribeMissing` 点名变量并失败关闭（与 hermes `_require_rendered_remote` 一致）；
- MCP 页面已有的 `missingEnv` 字段自动受益，不需要新接口。

### 5.7 配置页信息层级

- 智能体页新增运行时应用失败常驻告警；
- 生效配置弹窗新增：Mock 回退告警、能力诊断表（级别/字段/说明/建议）、被过滤工具清单、
  技能库差集、MCP 缺失变量列、工具“系统/可配置”标记。

## 6. 与上游的取舍

- 采用 hermes 的**失败关闭**：远程 MCP 变量缺失不进入连接阶段。
- 采用 dsh 的**稳定诊断码 + 未知项报错**：诊断 code 可供测试与运维检索；但本系统对“白名单未命中”只告警不拒绝，
  因为插件工具可能在配置保存后才加载，强拒绝会误伤。
- 未采用 dsh 的完整 schema 生成器：本系统配置同时来自 appsettings/环境变量/数据库，迁移成本高；
  以“服务端校验 + 诊断”达到等效可运维性。
- 未引入独立绑定关系表：当前 JSON 绑定 + 应用层级联足够，关系表会显著增加迁移与热重载复杂度。

## 7. 验证与证据

- 单元测试：`tests/AgentHarness.Core.Tests/ConfigBindingTests.cs`，18 项；总计 101 项通过。
- 浏览器五轮：`scripts/config_chain_rounds.py`，78 项检查全通过；
  证据 `evidence/config-chain-20261220-005536/`（每轮 `checks.json`、`steps.log`、截图、`summary.json`）。
- 复现命令见 [agent-config-five-round-report.md](agent-config-five-round-report.md) 第 6 节。

## 8. 残留限制

1. 未使用真实模型密钥，对话均为离线 Mock；真实厂商的工具调用差异未验证。
2. 未接入第三方远程 MCP（仅本机 demo stdio）；HTTP `${VAR}` 展开有单测，但无真实远端联调。
3. 未验证 OS 级沙箱隔离（进程/网络/文件系统），仅验证应用层工具白名单与审批。
4. 未做多节点并发/分布式热重载；并发测试为单进程内 5 路 PUT。
5. `AgentConfigEntity` 仍缺少部分运行参数的数据库列（见 F10），只能走 appsettings。
6. 诊断对“插件保存后才注册的工具”只告警不阻断，属于有意取舍。
