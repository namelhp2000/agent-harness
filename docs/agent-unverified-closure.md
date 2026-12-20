# 未验证项闭环清单（2026-12-20）

> 起点 `main` HEAD `42d78c610168103cedad5e6570f248c5534c67f9`，本周期逐项处理上一轮报告中的 8 个未验证项。
> 判定口径只有三种：**已验证**（有可复现证据）、**部分验证**（只覆盖了可获得的替代路径）、**环境阻塞**（缺少运行时/凭据）。
> 本地桩不写成真实厂商，本地独立进程的 HTTP MCP 不写成第三方远程，CDP 模拟不写成真机。

## 0. 环境能力探测

证据：`evidence/unverified-env-20261220/probe.txt`、`evidence/unverified-sandbox-20261220-110505/namespace-probe.json`。

| 能力 | 结果 | 影响 |
| --- | --- | --- |
| docker / podman / bwrap / nsjail / firejail | 全部缺失 | 无法做 OS 级隔离与逃逸验证 |
| unshare 用户命名空间 | 可用（`unshare -Ur` 成功） | 仅能证明命名空间基础可用 |
| unshare PID 命名空间 | 被拒绝（`不允许的操作`） | 无法构造 PID 隔离/逃逸场景 |
| MySQL / MariaDB / PostgreSQL 客户端与服务端 | 均缺失，3306/5432 未监听 | 多数据库验证环境阻塞 |
| 厂商模型密钥（OPENAI/ANTHROPIC/DEEPSEEK/AZURE/GEMINI/QWEN/MOONSHOT） | 未设置 | 只能用本地 OpenAI 兼容桩 |
| 公网 | 可访问 PyPI/GitHub；DeepWiki、AWS Knowledge、Context7 MCP 端点可 POST | 可验证真实第三方远程 MCP |

## 1. 大于 1MB 的工具输出（结论：已验证）

**可行性**：可修复。原实现有两个硬上限：`ToolOutputBudget.HardCaptureChars = 2,000,000`、
`ResultSpillOptions.MaxPerFileChars = 1,000,000`，20MB 输出在内层就被拒绝；`Read` 使用
`File.ReadAllText`，分块读取也会整文件加载。

**改动**（低风险、可回滚）：

| 文件 | 改动 |
| --- | --- |
| `src/AgentHarness.Core/Tools/ToolOutputBudget.cs` | 捕获硬上限 2M → 24M 字符（覆盖 20MB ASCII），仍保留硬上限 |
| `src/AgentHarness.Core/Tools/ToolResultSpill.cs` | 单文件上限 1M → 24M 字符；`Save` 改 64KB 分块流式写盘；`Read` 改 `FileStream + StreamReader` 跳过 offset、单次最多 32,000 字符（`MaxReadCharsPerCall`），不再整文件读入；新增 `spill.save/read/failed/filecap/rejected` 计数器 |
| `src/AgentHarness.Core/Tools/Middleware/ToolResultProjectionMiddleware.cs` | `read_tool_result` 自身结果不再二次落盘（避免 spill 套 spill） |
| `src/AgentHarness.Hosting/HarnessConfig.cs` | `ResultSpill.MaxPerFileChars` 默认与代码默认对齐 |

**验证**：

- 单测 `tests/AgentHarness.Core.Tests/LargeOutputSpillTests.cs`（6 项，含 1MB/5MB/20MB 三组 Theory）：
  落盘字节数精确、分块拼接 SHA-256 与原文一致、单次读取被夹到 32k、越界 offset 返回空串、
  超单条上限写入截断标记、单条超总量预算拒绝。
- E2E（真实浏览器 + SSE/磁盘证据，`evidence/unverified-20261220-110523/R1-large-output/`）：

| 输入 | 工具输出字符 | spill 文件字节 | 模型可见预览 | 内存增量 | 分块回读 |
| --- | --- | --- | --- | --- | --- |
| 1MB | 1,052,100 | 1,052,100 | 2,101 | +11.2MB | offset=700,000 内容逐字符一致 |
| 5MB | 5,250,245 | 5,250,245 | 2,101 | +28.2MB | 一致 |
| 20MB | 20,976,032 | 20,976,052 | 2,102 | +162.1MB | 一致 |
| 26MB（超单条上限） | 约 26.0M 字符 | 24,000,060 | 2,102 | — | 文件尾部含“单条上限”标记 |

  峰值 RSS 402.8MB，之后 `/api/health` 正常；`spill.save=5 / spill.read=3 / spill.save.filecap=1`。
- UI：对话页工具卡显示“已截断 / 可读取”，展开后可见 `spillId` 与 `read_tool_result` 指引
  （`R1-large-output/r1-ui-1m.png`）。
- 安全边界：`id=../../etc/passwd` 被标识校验拒绝，未命中文件。

**注意**：`tools.file.maxReadBytes` 在数据库中由工具模块配置覆盖（`DatabaseConfigStore.ApplyToolModule`），
E2E 通过 `PUT /api/admin/tools/file` 调到 32MB，这是配置页同路径，不是测试后门。

## 2. 旧库 schema 迁移（结论：已验证）

**方法**：`git worktree` 检出 v14/v16/v19/v20 的提交，分别启动旧版 Web 生成旧库与种子数据、
创建一条会话并完成一轮对话；停止后按旧库实际列注入一条旧版格式档案（旧版 API 保存会等待整轮运行时重建，
不适合作为迁移夹具）；再用当前版本对同一库启动，触发 CodeFirst 加列与回填。
脚本：`scripts/unverified_migrate_check.py`；证据：`evidence/unverified-migrate-20261220-103948/`。

| 版本 | 旧 schema | 结果 | 关键点 |
| --- | --- | --- | --- |
| v14 | 14 | 18/18 | schema→22，legacy-agent 保留，菜单/角色/字典/参数可用，会话事件回填 |
| v16 | 16 | 18/18 | 同上；v15 引入的字典/参数行保留 |
| v19 | 19 | 18/18 | 同上 |
| v20 | 20 | 18/18 | 会话事件 4 条；v21/v22 新表（`ah_session_branches`、`ah_background_tasks`）自动创建 |

合计 **72/72 通过**；四版均满足：旧列不丢、关键表行数不减少、角色菜单授权（91 个菜单码）仍在、
`/api/meta?agent=legacy-agent` 可装配工具、升级后原管理员密码仍可登录。
浏览器复核 v14/v20：配置页能看到 `legacy-agent`，字典页/角色页可打开，对话页可正常回复
（`R2-migration/r2-v14-config.png`、`r2-v20-chat.png`）。

**不可升级场景**：当前升级只做“加列/建表/回填”，未做破坏性改名或类型变更；若未来出现列重命名、
主键调整或 SqlSugar CodeFirst 无法表达的变更，必须新增显式迁移脚本与回滚脚本，不能依赖本机制。

## 3. 第三方远程 MCP（结论：已验证，第三方真实端点）

- 探测到公开无鉴权 HTTP MCP：`https://mcp.deepwiki.com/mcp`（另有 AWS Knowledge、Context7 可 POST）。
- 在配置页/管理 API 新建 `deepwiki`（transport=http，无鉴权头），测试连接发现 3 个工具：
  `deepwiki__ask_wiki_question`、`deepwiki__read_wiki_contents`、`deepwiki__read_wiki_structure`；
  绑定档案后进入 `/api/meta`，并在对话中真实调用 `read_wiki_structure` 返回
  “Available pages for microsoft/vscode: …”（`R3-remote-mcp/deepwiki.sse.json`、`r3-deepwiki-test.png`）。
- 确定性边界用本地**独立进程** `scripts/local_http_mcp.py`（不是第三方，报告单独标注）：
  鉴权头 `Authorization: Bearer ${LOCAL_MCP_TOKEN}` 展开后服务端收到真实值；
  initialize 走 `text/event-stream` 可解析；1MB 结果落盘 1,048,576 字节且分块回读一致；
  服务器超时 5s 被终止（`status=TimedOut`，5.25s，错误文案区分“下游取消”与工具级 120s）；
  缺少 `${NOT_SET_VAR}` 时测试接口返回 400 并点名变量；
  杀掉独立进程后调用返回 `Connection refused`，重启后下一次调用自动重连成功。
- 统计：R3 16/16 通过。证据：`evidence/unverified-20261220-110523/R3-remote-mcp/`。

## 4. 复制智能体（结论：已验证）

**补齐的能力**（此前无接口、无按钮）：

| 层 | 改动 |
| --- | --- |
| API | `POST /api/admin/agents/{sourceId}/duplicate`，body `{id, name?}`；id 必填且校验/查重（409），名称缺省“原名 副本”；复制模型引用、指令、模式、迭代/工具/温度等运行参数、工具/技能/MCP 绑定；`IsDefault=false`，`Enabled` 跟随源档案；不复制任何密钥（档案只引用模型名） |
| RBAC | `RbacMiddleware` 为 `/duplicate` 增加显式规则：需要 `agents.create`，只有 `agents.edit` 不能绕过创建权限 |
| 审计 | `agent.duplicate`，detail 含 `source=…; tools=…; skills=…; mcp=…; secrets=not-copied` |
| 前端 | 智能体列表新增“复制”按钮（`agents.create`），对话框可改新 id/名称，冲突就地提示，成功后刷新列表 |

**验证**（R4 19/19）：源档案（工具白名单 + 技能 selected + 非默认运行参数）与复制品 effective 配置逐字段相等；
默认标记未复制；无密钥字段；命名冲突 409、非法 id 400；禁用档案复制后仍禁用且不进入运行时；
空绑定档案复制后 `/api/meta` 工具集与源完全一致（37/37）；viewer 复制返回 403（`agents.create`）；
审计存在 3 条 `agent.duplicate`；浏览器点击“复制”→ 对话框 → 新行出现。
证据：`R4-duplicate-multi/r4-duplicate-dialog.png`、`r4-agents-after-copy.png`。

## 5. 弱网与移动端（结论：已验证，CDP 模拟而非真机）

R5 用 Playwright CDP `Network.emulateNetworkConditions` 与真实视口：

- 3G（500kbps、RTT 400ms）：消息完整返回，1.8s。
- 离线发送：UI 出现 `Failed to fetch` 失败态与本轮“失败”终态；恢复网络后重发成功。
- 断流：`slow` 工具（10s）运行 1.5s 后切离线，8s 后恢复网络，运行按钮在 25s 内回到可用状态，
  可继续发送新消息并收到回复（`r5-sse-disconnect.png`）。
- 视口 320/390/1024：对话、智能体配置、工作台、个人中心均无横向溢出；320/390/1024 各发一条消息均成功
  （`r5-mobile-320.png`、`r5-mobile-390.png`、`r5-mobile-1024.png`）。
- 亮/暗主题：当前版本无常驻开关，通过持久化偏好 `ah.theme` 分别渲染 light/dark 并截图
  （`r5-theme-light.png`、`r5-theme-dark.png`）。

**限制**：未在真实手机/真实蜂窝网络验证，不写成真机通过。

## 6. 多实例与数据库（结论：部分验证）

- 两个实例（5170/5171）共享同一 SQLite 与同一配置版本号：A 新建档案后 B 在 ≤15s 内轮询可见；
  B 修改后 A 热重载生效；A/B 并发保存不同档案均 200 且数据一致；配置版本号递增（11）。
- 失败回滚：新增 required MCP（命令不存在）返回 400，`运行期应用失败，已自动回滚`，数据库中不残留。
- **MySQL/PostgreSQL：环境阻塞**（无客户端/服务端，3306/5432 未监听），未做真实多数据库验证。
- SQLite 并发写仍受单写者限制；本轮只验证双实例低频保存，不声称高并发写入能力。

## 7. 真实厂商模型（结论：部分验证；唯一需要外部凭据的阻塞项）

- 环境没有任何厂商密钥（只检查变量名，未读取/打印值）。
- 用本地 OpenAI 兼容桩 `scripts/unverified_model_stub.py` 覆盖真实厂商才有的协议行为，
  **明确标注非真实厂商**：

| 用例 | 结果 |
| --- | --- |
| 分片流式 + 工具调用增量（arguments 分片） | 工具 `now` 实际执行成功，最终文本 `TOOL_DONE` |
| 429 限流（前两次 429，Retry-After=0） | 自动重试 3 次后返回 `RETRY_OK`，耗时 3.08s |
| 模型响应超时（桩 sleep 15s，timeout=5s，maxRetries=2） | 18.2s 内失败并回传“请求超时”，服务仍健康，不悬挂 |
| 浏览器 | 模型页显示 `local-stub`，UI 对话返回 `STUB_OK` |

证据：`evidence/unverified-model-20261220-110350/`（11/11）。**真实厂商仍需外部凭据，未计为已验证。**

## 8. 容器/OS 隔离（结论：环境阻塞）

- 无 docker/podman/bwrap/nsjail/firejail；`unshare -Ur` 可用但 PID 命名空间被拒绝，无法做逃逸实验。
- 已验证的是**进程级沙箱边界**（`scripts/unverified_sandbox_check.py`，11/11）：
  命令在 `workspace` 根内执行；`HARNESS_SANDBOX_SECRET`、`HARNESS_ADMIN_PASSWORD` 不出现在子进程环境；
  `PATH` 等白名单变量可用；3s 超时命令被终止（`status=Failed`，3.14s）；`GET /api/admin/sandbox`
  报告 `implementation=process`。
- 保留可插拔实现（`IToolSandbox` / `sandbox.implementation=custom`），但**不声称 OS 隔离已验证**。

## 9. 复现命令

```bash
cd frontend && npm run build && cd ..
export PATH="$HOME/.dotnet:$PATH"
dotnet build AgentHarness.sln -warnaserror
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj

python3 scripts/unverified_migrate_check.py        # 旧库 v14/v16/v19/v20 → 当前
python3 scripts/unverified_rounds.py               # 五轮 R1-R5
python3 scripts/unverified_model_check.py          # 本地兼容桩（非真实厂商）
python3 scripts/unverified_sandbox_check.py        # 容器探测 + 进程级边界
```

## 10. 仍缺的运行时/凭据

| 项 | 状态 | 说明 |
| --- | --- | --- |
| 真实厂商模型密钥 | 阻塞 | 环境无密钥；桩只证明协议与重试/超时，不代表厂商行为 |
| MySQL / PostgreSQL | 阻塞 | 无客户端与服务端 |
| docker/podman/bwrap 等容器运行时 | 阻塞 | 只能验证进程级边界 |
| 真实手机/蜂窝网络 | 阻塞 | CDP 模拟不等于真机 |
| 高并发多写实例 | 未验证 | 仅验证两实例低频保存 |
