# AgentHarness 全链路验证测试报告

- 仓库：`https://gitee.com/namelhp/agent-harness`（基线 `main@32a09da`）
- 环境：.NET 11 SDK、Node 20+/Vite 6、SQLite、Linux x64；离线 Mock 模型；审批 `readonly`，审批超时 8s；服务端口 5170
- 账号：`admin / Admin12345!`（由 `HARNESS_ADMIN_PASSWORD` 注入，`mustChangePassword=false`）
- 测试日期：2026-12-19
- 可复现脚本：`scripts/e2e_full_chain.py`（仅标准库，46 项）
- 原始日志：`docs/evidence/round1-findings.txt`、`round2-e2e.txt`、`round3-regression.txt`、`restart-replay.txt`
- 截图：`docs/screenshots/01-08*.png`

---

## 1. 测试目标与范围

验证智能体系统在真实启动（后端 + 前端 + SQLite + stdio/HTTP MCP 子进程）条件下的端到端行为，覆盖：

1. 登录、JWT、RBAC、dataScope、审计
2. 对话主循环、SSE 事件、思考过程、斜杠命令
3. 工具调用与审批（允许/拒绝/超时）、内置工具、文件工具、todo
4. ask_user 单题/多题、断流恢复、续跑
5. 技能发现/加载/资源读取/脚本执行（含审批与沙箱边界）
6. MCP stdio 生命周期与重连；MCP HTTP 创建/发现/调用/删除
7. 会话列表/详情/检查点/回滚、重启回放
8. 上下文压缩
9. 后台子智能体
10. 前端渲染、审批弹窗、停止、窄屏

不纳入通过率：真实模型密钥、第三方 MCP、OS 级沙箱/容器、HTTPS 反向代理、高并发压测、真机移动端。

---

## 2. 测试策略

| 类型 | 覆盖方式 | 示例 |
|---|---|---|
| 正常流程 | 主路径端到端 | 登录→对话→工具→结果；技能四步；MCP 调用 |
| 边界场景 | 参数/长度/空值/权限边界 | 空消息、非法 sessionId、未知 agent、多题 min/max、窄屏 390px |
| 异常场景 | 失败注入与中断 | 审批拒绝/超时、MCP 进程被杀、客户端断流、取消、回滚 |
| 回归 | 修复后重跑同一用例集 | 第二轮/第三轮 46 项 |

---

## 3. 可复现步骤

### 3.1 构建

```bash
cd agent-harness
export PATH=/workspace/.dotnet:$PATH
dotnet build AgentHarness.sln
cd frontend && npm install && npm run build && cd ..
```

### 3.2 启动（审批超时 8s，便于异常用例）

```bash
export PATH=/workspace/.dotnet:$PATH
export HARNESS_MODEL_PROVIDER=mock
export HARNESS_ADMIN_PASSWORD='Admin12345!'
export HARNESS_CFG__Seed__AdminMustChangePassword=false
export HARNESS_CFG__Web__ApprovalTimeoutSeconds=8
dotnet run --project src/AgentHarness.Web --no-build
```

### 3.3 执行 46 项 E2E

```bash
python3 scripts/e2e_full_chain.py --base http://localhost:5170
```

脚本会：创建受限角色/用户、执行对话与审批、杀 stdio MCP 进程验证重连、内置 HTTP MCP 服务验证 HTTP 生命周期、临时把 default 档案压缩预算调到 1000 再恢复、写入并回滚工作区文件。退出码 0 表示 46/46。

### 3.4 重启回放

```bash
# 第一次运行：创建 pending 问题后退出，记录 session/eid
python3 - <<'PY'
# 见 docs/evidence/restart-replay.txt 中 BEFORE_RESTART 的复现命令
PY
# 重启服务后再次回答并续跑，见 restart-replay.txt
```

### 3.5 前端 UI（Playwright + Chromium）

真实登录 → 新建会话 → “现在几点了” → “帮我写个文件” → 点击精确“允许” → “纯文本澄清” → 点击“停止” → 390×844 窄屏截图。证据见 `docs/screenshots/`。

---

## 4. 用例矩阵与三轮结果

> 图例：✅ 通过；❌ 失败；➖ 未纳入（真实模型/第三方/OS 沙箱等）。

| ID | 模块 | 用例 | 预期 | R1 | R2 | R3 |
|---|---|---|---|---|---|---|
| A01 | 认证 | 管理员登录 | 200 + JWT + 权限 | ✅ | ✅ | ✅ |
| A02 | 认证 | 错误密码 | 400/401 | ✅ | ✅ | ✅ |
| A03 | 认证 | 无令牌访问业务接口 | 401 | ✅ | ✅ | ✅ |
| A04 | RBAC | 创建仅对话角色 | 200 + id | ✅ | ✅ | ✅ |
| A05 | RBAC | 创建受限用户 | 200 + user | ✅ | ✅ | ✅ |
| A06 | RBAC | 受限用户登录 | 200 + token | ✅ | ✅ | ✅ |
| A07 | RBAC | 受限用户访问配置中心 | 403 | ✅ | ✅ | ✅ |
| A08 | RBAC | 受限用户读 meta | 200 | ✅ | ✅ | ✅ |
| A09 | 会话 | 创建会话 | 200 + sessionId | ✅ | ✅ | ✅ |
| A10 | RBAC | 读他人会话 | 403 | ✅ | ✅ | ✅ |
| A11 | RBAC | 会话列表 | 200 | ✅ | ✅ | ✅ |
| B01 | 对话 | 正常对话完成 | run_complete + done | ✅ | ✅ | ✅ |
| B02 | MCP | stdio 工具调用成功 | tool_end 成功 | ✅ | ✅ | ✅ |
| B03 | SSE | 增量输出 | delta > 0 | ✅ | ✅ | ✅ |
| B04 | 思考 | reasoning_delta | > 0 | ✅ | ✅ | ✅ |
| B05 | 边界 | 未知智能体 | 400 | ✅ | ✅ | ✅ |
| B06 | 边界 | 空消息 | 400 | ✅ | ✅ | ✅ |
| B07 | 边界 | 非法会话 ID | 400 | ✅ | ✅ | ✅ |
| B08 | 命令 | 斜杠命令展开 | command 事件 | ✅ | ✅ | ✅ |
| B09 | 审批 | 写文件触发并允许 | 审批 200 + 成功 | ✅ | ✅ | ✅ |
| B10 | 审批 | 允许后工具成功 | Succeeded | ✅ | ✅ | ✅ |
| B11 | 审批 | 拒绝后不执行 | Denied + 文件不存在 | ✅ | ✅ | ✅ |
| B12 | 审批 | 超时自动拒绝 | 8s 内 Denied + 收尾 | ✅ | ✅ | ✅ |
| B13 | 反问 | 挂起并返回 ID | 有 elicitation ID | ✅ | ✅ | ✅ |
| B14 | SSE | 心跳持续 | ≥2 次 ping | ❌ | ✅ | ✅ |
| B15 | 取消 | 主动取消 | 200/409 且释放 | ❌ | ✅ | ✅ |
| B16 | 断流 | 回答进入 resume | live=false, resume=true | ❌ | ✅ | ✅ |
| B17 | 断流 | 续跑完成 | run_complete + delta | ❌ | ✅ | ✅ |
| B18 | 断流 | 历史完整/pending 清空 | mc≥4 | ❌ | ✅ | ✅ |
| B19 | 反问 | 多题逐题回答 | 4 题 + 完成 | ✅ | ✅ | ✅ |
| B20 | 工具 | todo 执行 | todos_add 成功 | ✅ | ✅ | ✅ |
| B21 | 技能 | 渐进披露四步 | 四工具出现 | ✅ | ✅ | ✅ |
| B22 | 技能 | 脚本经审批执行 | exit_code=0 | ❌ | ✅ | ✅ |
| B23 | 后台 | 派生 + 回读 | spawn/result | ✅ | ✅ | ✅ |
| B24 | 后台 | 任务 API | 200 + tasks | ✅ | ✅ | ✅ |
| B25 | 检查点 | 生成检查点 | >0 | ✅ | ✅ | ✅ |
| B26 | 回滚 | 缩短历史并删文件 | 200 + 文件不存在 | ✅ | ✅ | ✅ |
| B27 | 压缩 | 超预算触发 | compaction 事件 | ✅ | ✅ | ✅ |
| B28 | MCP | stdio 杀进程重连 | 工具仍成功 | ✅ | ✅ | ✅ |
| B29 | MCP | HTTP 配置创建 | 200 | ✅ | ✅ | ✅ |
| B30 | MCP | HTTP 连接/发现 | serverName/toolCount | ✅ | ✅ | ✅ |
| B31 | MCP | HTTP 工具调用 | HTTP-MCP-OK | ✅ | ✅ | ✅ |
| B32 | MCP | HTTP 配置删除 | 200 | ✅ | ✅ | ✅ |
| B33 | 配置 | 4 个档案 | default/coder/planner/researcher | ✅ | ✅ | ✅ |
| B34 | 审计 | 登录/角色/用户记录 | 有对应 action | ✅ | ✅ | ✅ |
| B35 | 健康 | /api/health | 200 + ok | ✅ | ✅ | ✅ |

### 三轮统计

| 轮次 | 用例数 | 通过 | 失败 | 通过率 | 说明 |
|---|---|---|---|---|---|
| 第一轮 | 46 | 40 | 6 | 87.0% | B14/B15/B16/B17/B18/B22 |
| 第二轮 | 46 | 46 | 0 | 100.0% | 修复后全量重跑，`round2-e2e.txt` |
| 第三轮 | 46 | 46 | 0 | 100.0% | 回归，`round3-regression.txt` |

补充 UI 验证（不计入 46 项分母）：登录、工作台、对话、工具卡片、思考折叠、审批弹窗、反问卡片、停止、窄屏 390px，共 9 项，全部通过（截图 01-08）。

---

## 5. 第一轮问题与修复

### 5.1 问题清单

| 编号 | 用例 | 现象 | 根因 | 等级 |
|---|---|---|---|---|
| P1 | B22 | 技能脚本被拒：“拒绝访问工作区之外的路径” | 工作区沙箱被共享给技能，技能目录在工作区外 | 高 |
| P2 | B14 | 断流后 8s 仍未取消；心跳未持续 | SseWriter 心跳后未取消上一轮 WaitToReadAsync，下一轮并发读异常终止写循环 | 高 |
| P3 | B15 | 无显式取消入口，仅靠 TCP 断流 | 缺少 cancel API；写出失败未联动运行取消 | 高 |
| P4 | B16/B17/B18 | 断流后回答 live=true 但丢失，resume=false | 反问检查点期间取消，OCE 直接抛出，未清理 broker 等待槽 | 高 |

### 5.2 修复摘要

- P1：`SkillScriptRunner` 检测共享 `ProcessToolSandbox` 根是否覆盖技能目录，否则创建以技能目录为根的专用沙箱；`IToolSandbox` 增加可选 `RootDirectory`。
- P2：SseWriter 每轮心跳用独立 `CancellationTokenSource` 取消挂起读；心跳 15s→5s；写出失败回调取消运行。
- P3：`SessionEntry.BeginRun/EndRun/CancelRun`；新增 `POST /api/sessions/{id}/cancel`；前端 `stop()` 先调 cancel 再 abort。
- P4：`IElicitationBroker.Cancel(ticket)`；`ElicitationTools` 在检查点+等待外统一 catch OCE 清理等待槽，保留 pending 供 resume。

详见 `docs/agent-optimization-log.md`。

---

## 6. 第二轮执行记录

- 命令：`python3 scripts/e2e_full_chain.py --base http://localhost:5170`
- 结果：**46/46（100%）**
- 关键证据：
  - B12 审批超时 8.1s，`Denied/APPROVAL_DENIED`，仍有 `run_complete`
  - B14 心跳 3 次
  - B15 取消返回 409（运行已被断流取消）或 200
  - B16 `live=false, resume=true`；B17/B18 续跑成功，mc=4
  - B22 脚本 `exit_code=0`
  - B27 compaction `removedMessages=1`，token 8772→7485
  - B28 杀 stdio MCP 后调用成功
  - B30/B31 HTTP MCP `serverName=e2e-http-mcp`，结果 `HTTP-MCP-OK`
- 原始输出：`docs/evidence/round2-e2e.txt`

## 7. 第三轮回归记录

- 命令同上
- 结果：**46/46（100%）**
- 原始输出：`docs/evidence/round3-regression.txt`
- 回归未发现新增问题；审批规则表未被污染（仅默认 7 条）。

## 8. 重启回放专项

`docs/evidence/restart-replay.txt`：

```
BEFORE_RESTART {"messageCount": 2, "pending": true}
AFTER_RESTART  {"status": 200, "messageCount": 2, "pending": true, "items": 3}
ANSWER         {"live": false, "resume": true}
RESUME_EVENTS  ["run_start","model_request","delta","run_complete","done"]
FINAL          {"messageCount": 4, "pending": false}
REPLAY_COMPLETED {"messageCount": 8, "items": 8}
```

结论：进程重启后会话历史、pending 问题、检查点均恢复；回答走 resume，续跑完成。

---

## 9. 未验证项（不计入通过率）

| 项 | 原因 | 建议 |
|---|---|---|
| 真实模型（OpenAI/DeepSeek 等） | 环境无密钥，运行时回退 Mock | 在有密钥环境重跑 46 项 + 真实流式/工具调用专项 |
| 第三方 MCP（npm/远程服务） | 未引入外部依赖 | 用受控内网 MCP 验证认证、超时、重连、工具冲突 |
| OS 级沙箱/容器隔离 | 未配置 Docker/nsjail | 验证 `run_command`、脚本逃逸、文件边界 |
| HTTPS/反向代理 | 本地 HTTP | 验证 SSE buffering、超时、Header 透传 |
| 高并发/压测 | 单用户串行 | 多会话并发、审批风暴、SQLite 锁 |
| 真机移动端 | 仅 Chromium 390×844 | 真机 Safari/微信内置浏览器 |
| 自动化令牌 | 未启用 | 验证 RBAC 绕过风险与审计 |

---

## 10. 限制与残留风险

1. Mock 模型行为与真实模型不同，工具选择/推理格式/流式分片可能暴露新问题（R1）。
2. 审批“总是允许”为全局持久化规则，测试时曾误点导致 write_file 免审批；已删除规则并在用例中改用精确“允许”。建议产品侧收敛为会话级/限时（R3）。
3. 压缩在 `minRetainedMessages` 下限仍可能超预算（实测 7485 > 1000）；真实预算 48k 下影响小，但需监控。
4. 回滚不会截断更新的检查点，可能形成时间线分支（R6）。
5. 断流后 pending 问题仍在，用户下一条普通消息会被预检路径当作回答（R9）；建议 UI 明确状态。
6. 桌面→窄屏动态 resize 且输入框聚焦时可能出现横向滚动视觉裁切；重新进入页面正常（R12）。

---

## 11. 结论

- 第一轮 40/46，定位 4 类高等级缺陷并全部修复。
- 第二轮 46/46（100%），第三轮回归 46/46（100%）；重启回放、UI 关键路径通过。
- 无阻塞性问题、无高频异常、无已知逻辑漏洞；残留项集中在未验证环境与可优化设计，已在第 9/10 节明确。

---

# 第二轮优化复测（五项残留风险）

## 12. 五项判定

| 项 | 判定 | 结论摘要 |
|---|---|---|
| 1. 审批“总是允许”粒度过粗 | **已优化** | 规则改为 global/agent/session 三作用域，默认会话 24h；global 与规则管理接口需 `approval.rules`；规则可查看/按 ID 撤销；创建/撤销写审计；移除进程内会话放行集合，撤销立即生效 |
| 2. 压缩下限可能超预算 | **已优化** | 摘要目标严格 `<=budget`（小预算不再取 1000 下限）；移除循环有守卫；事件新增 `targetTokens` 可直接断言 |
| 3. 回滚不截断后续检查点 | **已优化** | 恢复前截断目标 Seq 之后的事件/快照，并删除后续检查点与文件；再次回滚“未来”检查点返回 404 |
| 4. 后台任务仅内存态 | **已优化** | 新增 `ah_background_tasks`（schema v21），任务状态/结果/错误落库；启动加载并把运行中任务标记 `interrupted`；重启后 API 可见 |
| 5. pending 消息被当回答 | **已优化** | 回答必须携带 elicitationId 且属于同一会话；普通消息会作废旧问题（写 dismissed 审计），旧 ID 回答 409；重复/跨会话回答 409 |

## 13. 可复现命令

```bash
cd agent-harness
export PATH=/workspace/.dotnet:$PATH DOTNET_ROOT=/workspace/.dotnet

# 后端构建（0 警告 0 错误）
dotnet build AgentHarness.sln --nologo

# 单元测试（46 项，含本轮新增 10 项）
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj --nologo

# 前端构建
cd frontend && npm run build

# 三轮真实启动验证（脚本会自行停止旧进程、用临时 SQLite 启动服务并编排重启）
bash scripts/run_optimization_rounds.sh 1
bash scripts/run_optimization_rounds.sh 2
bash scripts/run_optimization_rounds.sh 3

# 或一次跑完三轮
bash scripts/run_optimization_rounds.sh all
```

服务环境（脚本内置）：`HARNESS_MODEL_PROVIDER=mock`、`HARNESS_CFG__Web__ApprovalTimeoutSeconds=8`、`HARNESS_CFG__Compaction__MinRetainedMessages=2`、临时 `HARNESS_DB_CONNECTION`。

## 14. 三轮统计

| 轮次 | 范围 | 结果 |
|---|---|---|
| 第一轮（功能） | `e2e_full_chain.py` 46 项 + `e2e_optimization_rounds.py --round 1` 14 项 | **60/60（100%）** |
| 第二轮（边界） | `--round 2` 10 项 + 重启前 1 项 + 重启后 2 项 | **13/13（100%）** |
| 第三轮（全量） | `e2e_full_chain.py` 46 项 + `--round 3` 28 项 + 重启前 1 项 + 重启后 2 项 | **77/77（100%）** |
| 单元测试 | `AgentHarness.Core.Tests`（新增审批作用域/压缩/截断/后台持久化 10 项） | **46/46（100%）** |

关键证据：

- C02–C08：会话规则 id=8、`scope=session`、`scopeId=会话ID`；跨会话仍弹；同会话不再弹；按 ID 撤销后重新弹；agent 规则 `scopeId=default` 跨会话生效，撤销后恢复弹窗。
- C09/C10：无 `approval.rules` 的审批用户提交 global 作用域返回 403；规则 POST/DELETE 403。
- C12：审计同时存在 `approval/rule.create` 与 `approval/rule.revoke`。
- C14：预算 1000，12 轮全部 `run_complete`；压缩事件 `targetTokens=1000`、`beforeTokens=1193→afterTokens=1152`。
- C15/C16：回滚到中间检查点后 future id 返回 404；连续 6 次回滚消息数单调下降，最终文件被删除。
- C17/C18：断流后普通消息得到正常回复，`pendingElicitation=null`，旧问题回答 409；重复回答 `[200,409]`，跨会话 409。
- D01–D03：重启前后 `bg-0001/bg-0002` 均可见且结果保留；模拟崩溃的 `bg-0002` 变为 `interrupted`，`error=服务重启，任务已中断…`。

## 15. 证据文件

- `docs/evidence/optimization-build-backend.txt`（0 警告 0 错误）
- `docs/evidence/optimization-build-frontend.txt`
- `docs/evidence/optimization-unit-tests.txt`（46/46）
- `docs/evidence/optimization-round1-fullchain.txt`、`optimization-round1.txt`
- `docs/evidence/optimization-round2.txt`、`optimization-restart2-before.txt`、`optimization-restart2-after.txt`
- `docs/evidence/optimization-round3-fullchain.txt`、`optimization-round3.txt`、`optimization-restart3-before.txt`、`optimization-restart3-after.txt`
- 截图：`docs/screenshots/09-chat-overview-final.png`（登录后工作台，schema v21）、`10-chat-page-final.png`（对话工作台）、`11-approval-scope-final.png`（审批弹窗显示“本会话总是拒绝/本会话总是允许”）

## 16. 仍存在的限制

1. 离线 Mock 模型：真实 Provider 的流式/工具调用/推理格式差异未覆盖（沿用 R1）。
2. 压缩保留下限：`targetTokens` 不高于预算，但 `minRetainedMessages` 是硬下限；Mock 回复很长时 2 条保留仍约 1152 tokens > 1000，属设计取舍，不再出现“目标 > 预算”或死循环。
3. 审批规则自助撤销：普通用户通过卡片写入的会话规则默认 24h 过期；规则列表/撤销接口需 `approval.rules`，普通用户没有自助撤销页（管理员可撤销）。
4. 历史规则迁移：v21 把旧审批规则回填为 global（无过期），旧版本误点的“总是允许”需管理员显式撤销。
5. 后台任务：优雅停机记为 `cancelled`；只有异常退出留下的 `running` 行会在下次启动标记 `interrupted`。
6. 未覆盖真实第三方 MCP、OS 级容器沙箱、HTTPS/反代、高并发压测（沿用第 9 节）。
