# AgentHarness 优化迭代记录

- 基线：`main@32a09da`
- 分支：`main`
- 本次修复提交：
  - `b5bc647` fix(skills): 技能脚本按技能目录使用独立沙箱
  - `a40dad4` fix(sse): 修复心跳写循环并支持显式取消运行
  - `ccd14fd` fix(elicitation): 取消时清理反问等待槽，修复回答丢失
- 文档/脚本/证据随最终文档提交一并入库（见文末“交付物提交”）

---

## 1. 问题总览

| 编号 | 等级 | 模块 | 问题 | 状态 | 提交 |
|---|---|---|---|---|---|
| P1 | 高 | 技能 | 技能脚本被工作区沙箱误判越界，`run_skill_script` 全部失败 | 已修复 | `b5bc647` |
| P2 | 高 | SSE | 心跳循环并发读导致写任务提前退出；断流后运行不取消 | 已修复 | `a40dad4` |
| P3 | 高 | 取消 | 无显式取消接口，停止依赖 TCP 断流，会话 Gate 可能长期占用 | 已修复 | `a40dad4` |
| P4 | 高 | 反问 | 检查点期间取消导致等待槽泄漏，断流后的回答 live=true 但丢失 | 已修复 | `ccd14fd` |
| P5 | 中 | 审批 | “总是允许”全局持久化、无过期，误点会长期放开工具 | 未修复（设计风险） | — |
| P6 | 中 | 压缩 | 达到最小保留条数仍可能超预算；可能以 assistant 开头 | 未修复（设计风险） | — |
| P7 | 中 | 回滚 | 回滚不截断后续检查点，可形成时间线分支 | 未修复（设计风险） | — |
| P8 | 中 | 后台 | 任务仅内存态、子任务继承全部工具权限 | 未修复（设计风险） | — |
| P9 | 中 | 安全 | 真实模型/第三方 MCP/OS 沙箱未验证 | 残留（环境限制） | — |

> P5-P9 不影响本次“无阻塞、无高频异常、无已知逻辑漏洞”的结论；均为可优化设计或外部环境验证项，已在分析文档风险表登记。

---

## 2. P1 技能脚本沙箱

### 根因
`HarnessAgentFactory` 把以 `tools.workspaceRoot` 为根的 `ProcessToolSandbox` 共享给 `AgentSkillsProvider`。仓库内置技能位于 `skills/`（工作区外），`SkillScriptRunner` 以技能目录作为工作目录执行时，被 `WorkspacePathGuard.Resolve` 判定为越界：

```
错误：拒绝访问工作区之外的路径：/workspace/agent-harness/skills/web-search
```

### 改动
- `src/AgentHarness.Abstractions/Tools/IToolSandbox.cs:84-89`：新增可选 `RootDirectory`（默认接口成员，返回 null 表示实现自管边界）。
- `src/AgentHarness.Core/Skills/AgentSkillsProvider.cs:346-360`：若共享沙箱是 `ProcessToolSandbox` 且根不覆盖技能目录，创建以技能目录为根的专用沙箱。
- `AgentSkillsProvider.cs:401-409`：抽取 `CreateSkillSandbox`。

### 影响面
- 技能脚本恢复可用；自定义 `IToolSandbox` 实现不受影响（仍优先复用）。
- 技能脚本仍被限制在自身目录，安全边界不扩大。

### 验证
- `scripts/e2e_full_chain.py` B21/B22：`run_skill_script` 审批后 `exit_code=0`，输出 `search.py --help`。
- 第二轮/第三轮均通过。

### 可复现
```bash
python3 scripts/e2e_full_chain.py --base http://localhost:5170
# 观察 B22 PASS 与 exit_code=0
```

---

## 3. P2/P3 SSE 心跳与取消

### 根因
1. `SseWriter.WriteAsync` 每轮创建 `WaitToReadAsync`；心跳超时分支直接 `continue`，上一轮等待仍挂起。下一轮对同一 Channel 并发读触发异常，而异常类型不在 catch 列表内，写任务静默结束。
2. 写任务退出后没有任何信号通知 Agent，运行继续占用会话 Gate；客户端断流时审批/反问要等到超时才结束。
3. 服务端没有显式取消入口，前端“停止”只能 `AbortController.abort()`，依赖 TCP 断开检测。

### 改动
- `src/AgentHarness.Web/ApprovalBroker.cs:503-558`：
  - 每轮心跳使用独立 `CancellationTokenSource`，心跳到点先取消挂起读并等待其结束，再写 `: ping`。
  - 心跳 15s→5s，缩短断流发现时间。
  - 新增 `onDisconnected` 回调，`IOException/ObjectDisposedException` 时触发取消。
- `src/AgentHarness.Web/SessionManager.cs:59-100`：
  - `BeginRun/EndRun/CancelRun`，运行令牌与请求断开令牌联动。
- `src/AgentHarness.Web/Program.cs:493-527`：
  - 新增 `POST /api/sessions/{id}/cancel`，做会话归属校验、幂等取消，并等待 Gate 释放（最多 3s）。
- `src/AgentHarness.Web/Program.cs:677-688,783-805`：
  - 运行使用 `entry.BeginRun` 令牌；写出失败调用 `entry.CancelRun`；`finally` 先 `EndRun` 再释放 Gate。
- `frontend/src/App.vue:878-886`、`frontend/src/api.ts:308-310`：
  - 停止按钮先调 `cancelSession` 再 abort。

### 影响面
- 断流/停止后运行及时取消，部分历史仍保存；pending 反问保留供恢复。
- 正常完成不受影响；心跳更频繁但负载可忽略。
- 新增取消接口受 `chat.use` + 会话归属保护。

### 验证
- B14：11s 内收到 3 次 ping。
- B15：取消返回 200 或 409（运行已自行结束）。
- B16-B18：断流后回答 `live=false/resume=true`，续跑 `run_complete`，mc=4。
- 重启回放专项：pending 在重启后仍可回答并续跑。

### 可复现
```bash
# 服务端审批超时 8s
HARNESS_CFG__Web__ApprovalTimeoutSeconds=8 dotnet run --project src/AgentHarness.Web --no-build
python3 scripts/e2e_full_chain.py --base http://localhost:5170
# B14/B15/B16/B17/B18
```

---

## 4. P4 反问等待槽泄漏

### 根因
`ElicitationTools.AskUserAsync` 的顺序是：

```
Begin(ticket) → checkpoint(cancellationToken) → WaitAsync(ticket, cancellationToken)
```

断流取消若发生在 `checkpoint` 写入期间，`OperationCanceledException` 会直接抛出：

- `ElicitationBroker.WaitAsync` 的 finally/取消清理逻辑尚未执行；
- 等待槽仍留在 `_pending`；
- 之后用户回答命中 `TryAnswer`，返回 `live=true`，但没有任何消费者；
- `TryAnswer` 同时清除 pending，且不会设置 resume 状态，导致回答彻底丢失。

### 改动
- `src/AgentHarness.Abstractions/Agent/Elicitation.cs:911-921`：`IElicitationBroker.Cancel(ticket)` 默认实现。
- `src/AgentHarness.Web/ElicitationBroker.cs:199-206`：`Cancel` 幂等移除等待槽，保留 StateBag pending。
- `src/AgentHarness.Core/Tools/ElicitationTools.cs:165-208`：
  - 用 try/catch 包住“检查点 + 等待 + 结果合成”；
  - 捕获 OCE 时 `broker.Cancel(ticket)` 后继续抛出。

### 影响面
- 断流后回答不再被误判为 live；统一走 resume 分支，回答写入历史并续跑。
- 正常回答/超时/跳过路径不变。

### 验证
- B16：`{"live": false, "resume": true}`。
- B17/B18：续跑完成，pending 清空，mc≥4。
- `docs/evidence/restart-replay.txt`：重启后仍可 resume。

### 可复现
```bash
python3 scripts/e2e_full_chain.py --base http://localhost:5170
# B13-B18
```

---

## 5. 测试过程中修正的“测试脚本问题”（非产品缺陷）

为保证可追溯，记录首轮误判，避免后续复现踩坑：

| 现象 | 原因 | 处理 |
|---|---|---|
| 多条用例 401 | 测试客户端 `req()` 未默认携带登录令牌 | 改为 `token=None` 时使用全局令牌，显式 `""` 才匿名 |
| 审批未弹窗/直接成功 | UI 自动化 `button:has-text("允许")` 子串匹配到了“总是允许”，写入了全局规则 | 删除 `write_file` 规则；改用 `get_by_role(name="允许", exact=True)` |
| HTTP MCP 连接被拒 | 临时测试服务端口改为 18766，但配置 URL 仍写 18765 | 统一端口 |
| 压缩用例未触发 | 预算 1000 但默认 `minRetainedMessages=6`，3 轮仅 6 条 | 用例改为 6 轮 |

---

## 6. 残留风险与后续建议

| 编号 | 建议 | 优先级 |
|---|---|---|
| P5 | “总是允许”改为会话级/限时，或在 UI 二次确认 | 高 |
| P6 | 压缩按“轮”成对移除，达到下限仍超预算时告警 | 中 |
| P7 | 回滚后截断/标记后续检查点，避免分支 | 中 |
| P8 | 后台任务持久化队列；按任务收敛工具与审批 | 中 |
| P9 | 在真实模型、第三方 MCP、容器沙箱环境补跑专项 | 高 |

---

## 7. 交付物提交

最终文档提交包含：

- `docs/agent-full-chain-analysis.md`
- `docs/agent-full-chain-test-report.md`
- `docs/agent-optimization-log.md`
- `docs/evidence/round1-findings.txt`
- `docs/evidence/round2-e2e.txt`
- `docs/evidence/round3-regression.txt`
- `docs/evidence/restart-replay.txt`
- `docs/evidence/build-backend.txt`
- `docs/evidence/build-frontend.txt`
- `docs/screenshots/01-08*.png`
- `scripts/e2e_full_chain.py`

推送后以 `git ls-remote` 校验的 main SHA 为准。
