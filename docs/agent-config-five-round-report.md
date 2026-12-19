# 智能体配置五轮浏览器验证报告

> 代码基线：`021667d` + 本轮优化（未提交前的工作区）。
> 验证方式：Playwright Chromium（无头，真实 DOM/点击/SSE）+ 真实 HTTP API + 真实服务进程重启。
> 最终证据目录：`evidence/config-chain-20261220-005536/`。

## 1. 结果总览

| 轮次 | 组织方式 | 通过 | 失败 | 未验证（不计入通过） |
| --- | --- | ---: | ---: | --- |
| R1 | 功能主链路：UI 新建 → 绑定工具/技能/MCP → 保存 → 生效预览 → 对话调用 → 审计 | 15 | 0 | 真实模型工具调用 |
| R2 | 权限与多角色：admin / operator / viewer 的页面按钮与接口正反用例 | 16 | 0 | 自定义角色组合（只测内置三角色） |
| R3 | 边界与异常：非法绑定、重复项、缺失密钥、停用项、超长字段、并发保存 | 19 | 0 | 第三方远程 MCP、真实密钥轮换 |
| R4 | 持久化与生命周期：重启、种子幂等、旧配置兼容、热重载、失败回滚 | 14 | 0 | 多节点/分布式热重载、OS 级隔离 |
| R5 | 全量回归与体验：全部页面、320/390/1024/1440、亮/暗主题、键盘、分页、历史回放、断流、性能 | 14 | 0 | 真实弱网/移动设备、真实模型长会话 |
| **合计** |  | **78** | **0** |  |

最终运行命令输出：`summary.json` 中 `totals = {pass: 78, fail: 0, checks: 78}`。

## 2. 每轮设计与证据

### R1 功能主链路（15/15）

步骤：

1. 浏览器登录 admin，进入「配置中心 · 智能体」，点击「新增智能体」；
2. 填写 `r1-alpha` / 名称 / 描述；工具白名单选择 `list_directory`、`read_file`；
3. 技能 Tab 选择「仅选择」，从技能库添加 `web-search`；
4. MCP Tab 绑定 `demo`；保存并在「确认保存 · 变更摘要」中确认；
5. 打开「生效配置」：检查工具、技能、MCP、诊断区；
6. `GET /api/meta?agent=r1-alpha`：核对最终工具表；
7. 对话页选择该档案，发送「看看工作目录文件」，等待工具卡与最终回答；
8. `GET /api/admin/audit?category=agents` 核对 `agent.create`。

关键断言：

- 绑定持久化：`tools.include=["list_directory","read_file"]`、`skills.mode=selected/names=["web-search"]`、`mcpServers=["demo"]`；
- 生效预览包含四项绑定且 `diagnosticSummary.errors=0`；
- `/api/meta` 工具数 7（2 个可配置 + 4 个技能系统工具 + `ask_user`），且不含未绑定的 `write_file`；
- 对话实际出现 `工具 list_directory 已执行完毕`；
- 审计出现 `agent.create`，运行时 `applied=true`。

截图：

- `R1/01-create-form.png`：三项绑定的表单原貌；
- `R1/02-created.png`：保存后列表；
- `R1/04-chat-tool-call.png`：工具卡 + 最终回答 + 运行统计。

### R2 权限与多角色（16/16）

准备：admin 通过 `/api/admin/users` 创建 `r2-operator`（operator）与 `r2-viewer`（viewer），
显式 `mustChangePassword=false`（否则首次登录会进入改密页，这是测试准备问题，不是权限缺陷）。

断言：

- operator：UI 可见并可用「新增智能体」「编辑」；API 创建智能体 200；访问 `/api/admin/users` 403；
- viewer：UI「新增智能体」按钮存在但 `disabled=true`；13 个编辑/删除/默认按钮全部禁用；
  「生效配置」可点到；API 创建/编辑/工具启停均 403；读取配置列表 200；
- 内置角色 admin/operator/viewer 均存在。

截图：`R2/01-operator-agents.png`、`R2/02-viewer-agents.png`（可见只读提示与禁用按钮）。

### R3 边界与异常（19/19）

服务端保存校验（均返回 400 且带字段错误）：

1. 重复工具黑名单 `["x","x"]`；
2. `tools.include=["none","read_file"]`；
3. `skills.mode=selected` 且 names 为空；
4. `mcpServers=["ghost-mcp"]`；
5. `skills.mcpSources=["ghost-source"]`；
6. 非法技能模式 `bogus`；
7. 129 字符工具名；
8. 重复 MCP 绑定 `["demo","demo"]`。

可保存但应告警的配置 `r3-warn`：

- include `read_*` + `ghost_tool`，exclude `read_file`，类别 `skill`、`netwrok`；
- 技能选中 `web-search` + `missing-skill`；MCP 绑定 `demo`；
- 生效诊断返回：`tools.include.unmatched`、`tools.exclude.shadows-include`、
  `tools.category.system-ignored`、`tools.category.unknown`、`skills.selected.missing`、`tools.filtered-out`。

其他：

- 绑定停用 MCP → `mcp.binding.disabled` 警告；
- 缺 `API_KEY` 的 MCP 启用被 400 拒绝，并点名变量；
- 5 路并发 PUT 全部 2xx，运行时仍 `applied=true`；
- 生效预览工具数 6 与 `/api/meta` 一致。

截图：`R3/01-diagnostics.png`；文本：`r3-diagnostics.txt`。

### R4 持久化与生命周期（14/14）

1. 准备 `r4-persist`（read_file + web-search + demo），记录智能体列表；
2. 杀掉服务进程并用**同一 SQLite** 重启；
3. 重启后 ID 集合一致（9 → 9），`r4-persist` 生效预览仍含 read_file / web-search / demo；
4. 种子角色仍为 3 个，没有重复；
5. 旧配置兼容：`skills.include=["web-search"]` 且无 mode → 预览 `mode=legacy`、技能数 1；
6. 热重载：改为 `selected/workspace-inspector` 后，无需重启预览立即变化；
7. required MCP 指向不存在命令 → 保存返回 400 且 `rolledBack=true`，MCP 列表无残留，运行时仍 `applied=true`；
8. 停用的不可用 MCP 尝试启用 → 400 + 回滚，数据库仍为停用。

截图：`R4/01-after-restart.png`、`R4/02-effective-after-restart.png`。

### R5 全量回归与体验（14/14）

- 12 个页面路由全部加载且正文非空；
- 19 个智能体时分页可用（第 1/2 页内容不同）；
- 1440 / 1024 / 390 / 320 四档均无横向溢出（`scrollWidth - innerWidth = 0`）；
- 暗色主题生效（`data-theme=dark`）；
- 键盘：聚焦「生效配置」按 Enter 打开、Escape 关闭；
- 历史回放：发送「历史回放检查消息」→ 刷新 → 内容仍在；
- 断流：浏览器 `AbortController` 中断 SSE 后，新建会话仍 200；
- 性能抽测（5 次）：

| 接口 | 平均 | 最大值（p95 取样） |
| --- | ---: | ---: |
| `/api/admin/agents` | 35.3ms | 156.6ms |
| `/api/admin/agents/r1-alpha/effective` | 8.0ms | 9.6ms |
| `/api/meta?agent=r1-alpha` | 4.9ms | 5.3ms |

- 页面无 JS 运行时错误（过滤了登录前资源 401 与 Element Plus 弃用警告）。

截图：`R5/01-pagination.png`、`R5/02-responsive-{1440,1024,390,320}.png`、`R5/03-theme-dark.png`、`R5/04-history-replay.png`。

## 3. 验证中发现并修复的问题

> 五轮干跑用于打磨测试脚本与暴露产品问题；最终全量运行 78/78。以下产品问题在优化阶段已修复，并由最终五轮覆盖。

| 问题 | 证据/现象 | 修复 | 回归 |
| --- | --- | --- | --- |
| required MCP 连接失败返回 500 并留下启用配置 | 创建 `/nonexistent/mcp-broken` required 服务器时 HTTP 500，运行时 `applied=false`，配置仍在库 | `ApplyAsync` 捕获所有非取消异常；MCP/智能体高风险写操作 `ApplyWithRollbackAsync` 回滚数据库并重应用旧配置 | R4 两项回滚用例 |
| 生效预览工具数 19 vs `/api/meta` 37 | 预览直接读 `Runtime.Tools`，漏提供器注入工具 | 预览复用 `/api/meta` 探测结果，新增 `AllTools` 记录过滤前集合 | R1/R3 数量一致性 |
| 绑定冲突/静默丢失不可见 | `ghost_tool`、`read_*` 与 exclude 冲突、类别 `skill` 均无提示 | 新增诊断规则与页面诊断表 | R3 5 类 code |
| 配置变更无审计 | 审计表只有认证/审批 | 注入 `AuthService`，配置 CRUD/启停/绑定写审计 | R1 `agent.create` |
| 热重载失败无持久状态 | 仅一次 toast | `RuntimeApplyStatus` + 智能体页常驻告警 | R4 回滚后 `applied=true` |
| MCP url/headers 变量不展开 | `${VAR}` 原样发送，远端 401 | 环境体检覆盖 url/headers；HTTP 请求展开；缺失失败关闭 | 单测 2 项 |

测试脚本自身修正（不计入产品缺陷）：工具多选第二次输入未清空、生效配置是 `el-dialog` 而非 drawer、
分页数据不足 10 条、创建角色用户默认需改密。

## 4. 未验证项（明确不计入通过）

1. **真实模型密钥**：全程离线 Mock；未验证 OpenAI/DeepSeek 等真实厂商的工具调用、并行工具、流式中断差异。
2. **第三方远程 MCP**：只测本机 stdio demo；HTTP `${VAR}` 展开有单测，但无真实远端鉴权联调。
3. **OS 级隔离**：只验证应用层白名单/审批；未验证容器、seccomp、网络命名空间等。
4. **多节点/分布式**：并发为单进程 5 路 PUT；未验证多实例共享数据库时的热重载一致性。
5. **真实弱网/移动设备**：320/390 为视口模拟，未在真实设备与高延迟网络验证。
6. **超长会话下的绑定变更**：未在数千条历史 + 运行中会话上执行强制重载（当前设计会拒绝重载）。

## 5. 证据索引

```
evidence/config-chain-20261220-005536/
├── summary.json                     # 78/78 汇总
├── server.log                       # 运行期日志（含 MCP/模型回退）
├── r1-effective.txt / r3-diagnostics.txt
├── r5-performance.json
├── R1/{checks.json,steps.log,01-create-form.png,02-created.png,04-chat-tool-call.png}
├── R2/{checks.json,steps.log,01-operator-agents.png,02-viewer-agents.png}
├── R3/{checks.json,steps.log,01-diagnostics.png}
├── R4/{checks.json,steps.log,01-after-restart.png,02-effective-after-restart.png}
└── R5/{checks.json,steps.log,01-pagination.png,02-responsive-*.png,03-theme-dark.png,04-history-replay.png}
```

## 6. 复现命令

```bash
# 1) SDK 11（本机未预装时）
curl -sSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --version 11.0.101 --install-dir "$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"

# 2) 依赖与构建（顺序重要：先前端，后 .NET，保证 wwwroot 被复制）
cd frontend && npm install && npm run build && cd ..
dotnet build AgentHarness.sln -warnaserror
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj

# 3) 五轮浏览器验证（脚本自行启动/重启服务、使用独立 SQLite、清理旧库）
python3 scripts/config_chain_rounds.py

# 4) 查看结果
cat evidence/config-chain-*/summary.json
```

服务启动参数（脚本内等价）：

```bash
HARNESS_MODEL_PROVIDER=mock \
HARNESS_ADMIN_PASSWORD='Admin12345!' \
HARNESS_CFG__Seed__AdminMustChangePassword=false \
HARNESS_CFG__Web__ApprovalTimeoutSeconds=8 \
HARNESS_DB_CONNECTION='Data Source=/tmp/harness-config-rounds.db' \
HARNESS_WEB_PORT=5170 \
dotnet run --project src/AgentHarness.Web --no-build
```

## 7. 结论

- 智能体配置模块的「绑定 → 校验 → 持久化 → 热重载 → 装配 → `/api/meta` → 对话 → 审计」链路已被真实浏览器与真实进程重启覆盖；
- 最终五轮 78 项检查全部通过，未通过项为 0；
- 仍有 6 类环境相关能力未验证，已单列，不能视为通过；
- 回滚方式：还原本轮提交；数据库回滚逻辑只影响写操作失败分支，正常运行路径不变。
