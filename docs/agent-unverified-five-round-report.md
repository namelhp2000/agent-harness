# 未验证项闭环五轮验证报告（2026-12-20）

> 起点 `main` HEAD `42d78c610168103cedad5e6570f248c5534c67f9`。本轮按**边界**组织五轮，
> 每轮都真实操作浏览器（Playwright Chromium）+ API/SSE/进程/数据库证据，不复用上一轮测试集。
> 逐项结论见 [agent-unverified-closure.md](agent-unverified-closure.md)。
> 最终证据目录：`evidence/unverified-20261220-110523/`（每轮 `checks.json`、`steps.log`、截图、SSE 原文）。
> 迁移证据：`evidence/unverified-migrate-20261220-103948/`；模型桩：`evidence/unverified-model-20261220-110350/`；
> 沙箱：`evidence/unverified-sandbox-20261220-110505/`；环境探测：`evidence/unverified-env-20261220/probe.txt`。

## 1. 环境与口径

| 项 | 值 |
| --- | --- |
| 运行时 | .NET 11.0.101 / ASP.NET Core / SqlSugar + SQLite（schema v22） |
| 前端 | Vue 3 + TS + Vite + Element Plus |
| 服务 | 5170；多实例轮 5171（共享同一 SQLite） |
| 模型 | 离线 Mock；第 7 项另用本地 OpenAI 兼容桩（**非真实厂商**） |
| 浏览器 | Playwright Chromium headless，真实点击/输入/滚动；R5 用 CDP 模拟 3G/离线 |
| 构建 | `dotnet build AgentHarness.sln -warnaserror` 0 警告 0 错误 |
| 单测 | 117/117（新增 `LargeOutputSpillTests` 6 项） |

## 2. 五轮设计（互不替代）

| 轮次 | 边界 | 主要输入 | 判定依据 |
| --- | --- | --- | --- |
| R1 大输出与数据完整性 | 1MB / 5MB / 20MB / 超单条上限 / 非法 id / 路径穿越 | `read_file` 大文件 + `read_tool_result` 分段 | 工具事件 `resultChars`、spill 文件字节、分块内容逐字符相等、预览长度、RSS 增量 |
| R2 旧库迁移 | v14 / v16 / v19 / v20 → v22 | 旧版启动生成库 + 旧格式档案/会话 | schema、表/列、行数、角色菜单、字典/参数、会话事件、API + 浏览器 |
| R3 远程 MCP 传输 | 真实第三方 DeepWiki + 本地独立进程 | HTTP/SSE、鉴权头、`${VAR}`、超时、断连重启、1MB 结果 | 工具发现、真实调用返回、服务端日志、错误文案、重连后成功 |
| R4 复制智能体与多实例 | 复制 API/UI/RBAC/审计/冲突/禁用/空绑定；双实例 | 源档案带工具+技能；A/B 并发保存；required MCP 失败 | effective 配置等价、403/409/400、审计明细、B 轮询可见、并发 200、回滚不残留 |
| R5 全量回归与弱网/移动/性能 | 16 页面、320/390/1024/1440、亮暗、3G/离线/断流、24 轮长会话 | 真实页面操作 + CDP 网络模拟 | 无横向溢出、失败态/恢复、虚拟滚动行数、`/api/meta` p50、首 token |

## 3. 结果统计

| 轮次 | 通过 | 失败 | 未验证 | 合计 |
| --- | --- | --- | --- | --- |
| R1 大输出与数据完整性 | 31 | 0 | 0 | 31 |
| R2 旧库迁移 | 23 | 0 | 0 | 23 |
| R3 远程 MCP 传输 | 16 | 0 | 0 | 16 |
| R4 复制智能体与多实例 | 19 | 0 | 0 | 19 |
| R5 全量回归与弱网/移动/性能 | 40 | 0 | 0 | 40 |
| **合计** | **129** | **0** | **0** | **129** |

补充证据（不计入五轮统计，单独脚本）：

| 验证 | 结果 | 目录 |
| --- | --- | --- |
| 旧库迁移 v14/v16/v19/v20 | 72/72 | `evidence/unverified-migrate-20261220-103948/` |
| 本地 OpenAI 兼容桩（非真实厂商） | 11/11 | `evidence/unverified-model-20261220-110350/` |
| 容器探测 + 进程级沙箱边界 | 11/11（OS 隔离环境阻塞） | `evidence/unverified-sandbox-20261220-110505/` |

> 说明：五轮脚本开发过程中出现过 3 次**测试脚本自身**问题（hash 直达被路由守卫重定向、
> 工具卡折叠态读不到落盘提示、文件读取上限被数据库工具模块覆盖），修正后均从 R1 起重跑；
> 其中“超时文案”是产品缺陷，修复后整体重跑了五轮，上表是最后一次完整运行。

## 4. 关键证据

### R1（31/31）

- 1MB/5MB/20MB：`resultChars=1,052,100 / 5,250,245 / 20,976,032`，spill 文件字节分别
  `1,052,100 / 5,250,245 / 20,976,052`，与工具输出完全一致；预览始终 ≤ 2,102 字符。
- 分块回读：`offset=700,000 / max_chars=8000` 返回内容与 spill 文件切片逐字符相等；回读结果不再二次落盘。
- 26MB：单文件被夹到 24,000,060 字节并在尾部写“单条上限”标记；`spill.save.filecap=1`。
- 内存：ΔRSS 11.2 / 28.2 / 162.1 MB，峰值 402.8MB，之后健康检查正常。
- 安全：`id=../../etc/passwd` 被拒绝，未读到工作区外文件。
- 截图：`r1-ui-1m.png`（工具卡“已截断/可读取”）、`r1-chat-final.png`。

### R2（23/23）

- 迁移脚本四版各 18 项：schema 22、旧档案保留、旧列不丢、行数不减、91 个角色菜单码保留、
  v20 会话事件 4 条、v21/v22 新表创建。
- 当前版本对每版库：登录成功、`/api/meta?agent=legacy-agent` 装配 6 个工具、会话事件存在。
- 浏览器：v14/v20 配置页可见旧档案，字典/角色页可打开，对话页可回复
  （`r2-v14-config.png`、`r2-v14-chat.png`、`r2-v20-config.png`、`r2-v20-chat.png`）。

### R3（16/16）

- 第三方真实远程：DeepWiki 匿名 HTTP MCP，发现 3 个工具，`read_wiki_structure` 真实调用返回
  “Available pages for microsoft/vscode: …”。
- 本地独立进程：`Authorization: Bearer ${LOCAL_MCP_TOKEN}` 展开后服务端收到真实 token；
  initialize 走 SSE 可解析；1MB 结果落盘 1,048,576 字节，分块回读一致。
- 超时：`slow` 6s，服务器超时 5s，5.25s 终止并回传
  “调用被下游取消或超时（已用 5.0s，工具级超时 120s 未到…）”，不再误写 120s。
- 缺变量：`${NOT_SET_VAR}` 测试返回 400 并点名变量。
- 断线重连：杀进程后调用失败（Connection refused），重启后调用成功。
- 截图：`r3-mcp-page.png`、`r3-deepwiki-test.png`、`r3-chat-local-mcp.png`。

### R4（19/19）

- 复制：源/复制品 effective 的 model/tools/skills/mcpServers/maxIterations/maxToolCalls/temperature/mode 全等；
  默认标记不复制；无密钥字段；冲突 409、非法 id 400。
- 禁用档案复制后仍禁用且不进入运行时；空绑定复制后 `/api/meta` 工具集 37/37 一致。
- RBAC：viewer 复制返回 403（`需要 agents.create`）；审计含 `source=r4-src` 与 `secrets=not-copied`。
- 多实例：A 写入 B ≤15s 可见；B 修改 A 生效；并发保存 `[200,200]`；required MCP 失败 400 且回滚无残留；
  `configVersion=11`。
- 截图：`r4-duplicate-dialog.png`、`r4-agents-after-copy.png`。

### R5（40/40）

- 16 个页面 1440 视口均可见且无横向溢出；320/390/1024 四个关键页面无溢出，三档视口各发消息成功。
- 亮/暗：`ah.theme=light/dark` 分别渲染并截图（当前无 UI 常驻开关）。
- 3G：消息 1.8s 完成；离线：出现 `Failed to fetch` 与“失败”终态，恢复后重发成功。
- 断流：10s 慢工具运行 1.5s 后断网，8s 后恢复，25s 内回到可用终态并可继续对话。
- 长会话：24 轮完成，虚拟列表渲染约 9 行，可滚动。
- 性能：`/api/meta` p50 4.5ms（p95 7.0ms），首 token 0.007s（Mock）。
- 截图：`r5-mobile-320/390/1024.png`、`r5-theme-light/dark.png`、`r5-3g.png`、`r5-offline.png`、
  `r5-online-again.png`、`r5-sse-disconnect.png`、`r5-long-session.png`。

## 5. 本轮修复与改动

| 类型 | 内容 | 回滚方式 |
| --- | --- | --- |
| 缺陷 | 下游（MCP/HTTP）超时被误报为“工具级 120s 超时”，且会无意义重试 | 还原 `ToolExecutionMiddleware` 的 `ownTimeout` 分支 |
| 能力 | spill 捕获/单文件上限提升到 24M 字符，流式写盘、分块读取、禁止二次落盘 | 还原 `ToolResultSpill` 与上限常量 |
| 能力 | 新增复制智能体 API + 配置页按钮 + RBAC 规则 + 审计 | 删除 `/duplicate` 端点、按钮与 RBAC 分支 |
| 测试支撑 | Mock 增加“调用工具 <名称> <JSON>”通用钩子（离线演示用，不改变真实模型路径） | 删除 `TryParseExplicitToolCall` 分支 |

## 6. 构建与回归

```bash
cd frontend && npm run build && cd ..
export PATH="$HOME/.dotnet:$PATH"
dotnet build AgentHarness.sln -warnaserror        # 0 警告 0 错误
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj   # 117/117
python3 scripts/unverified_rounds.py             # 129/129
```

## 7. 仍未验证/限制（不计入通过）

1. 真实厂商模型：环境无密钥，仅本地兼容桩验证协议行为，**非真实厂商**。
2. MySQL / PostgreSQL：无客户端/服务端，环境阻塞。
3. 容器/OS 隔离：docker/podman/bwrap 缺失、PID 命名空间被拒绝，仅验证进程级边界。
4. 真实手机与蜂窝网络：CDP 模拟不等于真机。
5. 高并发多实例写入：仅验证两实例低频保存，SQLite 单写者限制仍在。
6. 主题切换：应用无 UI 常驻开关，通过偏好持久化验证两套主题渲染；这属于体验缺口，非本轮修复项。
