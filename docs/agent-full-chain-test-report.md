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
