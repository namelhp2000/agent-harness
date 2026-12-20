# 未完善项五轮浏览器验证报告

> 代码基线：`main@87ab598` + 本轮修改（提交 SHA 见交付说明）。
> 验证方式：Playwright Chromium（无头，真实 DOM/键盘/滚动/SSE）+ 真实 HTTP API + 真实进程重启 + 双实例共享 SQLite。
> 证据目录：`evidence/gap-20261220-090854/`。
> 最终运行：`python3 scripts/gap_rounds.py` → `summary.json` `{pass:63, fail:0, checks:63}`。

## 1. 结果总览

| 轮次 | 组织方式 | 通过 | 失败 | 未验证（不计入通过） |
| --- | --- | ---: | ---: | --- |
| R1 | 未完善项功能闭环：审批键盘、编辑重发/分支、真虚拟滚动、离屏高亮、会话内查找 | 16 | 0 | 真实厂商模型 |
| R2 | 权限与安全：admin/operator/viewer、跨会话写越权、审批权限、审计 | 13 | 0 | 自定义角色组合 |
| R3 | 故障注入：SSE 空闲超时、断流重试、键盘开关、非法配置、5 路并发 | 8 | 0 | 第三方远程 MCP |
| R4 | 持久化与多实例：重启、分支持久化、损坏快照、双实例热重载、强制重载、MCP 回滚 | 14 | 0 | 容器级隔离、MySQL/PG |
| R5 | 全量回归与体验：长代码流式、离屏高亮、增量渲染、页面/宽度/主题/键盘/性能 | 12 | 0 | 真实手机/弱网 |
| **合计** |  | **63** | **0** |  |

## 2. 每轮设计与证据

### R1 未完善项功能闭环（16/16）

1. 发送「现在几点了？」：工具卡执行完毕；时间线使用 `.vlist`，仅 4 行 DOM。
2. 审批键盘：
   - 按 `4` 后提示「已选中「允许」」，服务端 pending 仍为 1（只选中不执行）；
   - Enter 第一次提示「再次按 Enter 确认」，弹窗仍在；
   - Esc 第一次「已撤销确认」，第二次关闭并按拒绝处理，pending=0。
3. 编辑重发：刷新会话获得历史下标 → 点击「编辑重发」→ 确认 → 产生分支 `编辑前 09:09:24`；
   通过分支条切回，服务端分支变为 `切换前 09:09:25`，历史仍完整。
4. 2100 条历史：`data-total=2100`，DOM 仅 10 行；滚到顶部首行仍是「第 1 轮」；
   滚动到代码块后 `__ahHighlight.highlighted=1`；代码复制返回「已复制」；
   会话内查找「第 500 轮」返回 `1/2` 并定位。

截图：`R1/01-tool-run.png`、`02-approval-key-selected.png`、`03-branch-bar.png`、`04-long-history-top.png`、`05-find.png`。

### R2 权限与安全（13/13）

- 内置三角色存在；operator/viewer 可登录。
- viewer 对他人会话：只读分支 200（`dataScope=all` 的只读语义），切换分支 403，强制重载 403，审批接口 403。
- viewer 审批弹窗四个按钮全部 `disabled`，按数字键不产生选中提示（键盘不能绕过权限）。
- operator 正常审批成功。
- 审计：admin 创建智能体后出现 `agent.create`。

**本轮发现并修复的高风险缺陷**：`dataScope=all` 原本同时放行会话写操作，viewer 可删除/重放/切换他人会话。
新增 `CanModifySession` 后，写操作要求会话归属；只读浏览保持团队可见。

截图：`R2/01-viewer-approval.png`、`02-operator-approved.png`。

### R3 故障注入（8/8）

服务以 `streamIdleTimeoutSeconds=3`、`approvalKeyboardShortcuts=false` 启动。

- 关闭快捷键后按 `4` 无提示、弹窗不执行。
- Playwright 路由把 `/api/chat` 挂起 10s：前端 4.0s 触发空闲超时提示，运行态结束。
- 路由直接 abort：出现「重试本轮」；解除路由后点击重试成功。
- 重复工具绑定返回 400 并带字段错误。
- 5 路并发创建全部 2xx，运行时仍 `applied=true`。

截图：`R3/01-idle-timeout.png`、`02-retry-after-abort.png`。

### R4 持久化与多实例（14/14）

1. 重启前记录 `messageCount=4`、分支 1 个；停服后用 SQLite 写坏分支 payload；同库重启。
2. 重启后会历史与分支目录一致；损坏分支切换返回 409，当前会话 `messageCount=4` 不变。
3. 2100 条历史重启后仍可打开（`data-total=2100`）。
4. 5170 创建 `r4-shared`；启动 5171（同库）；25s 内 5171 列表出现该配置（配置版本轮询）。
5. 审批挂起时普通重载 `applied=false`（保留运行）；`force=true` 重载 `applied=true` 且弹窗清理。
6. required MCP 指向不存在命令：400、`rolledBack=true`、MCP 列表无残留。

截图：`R4/01-after-restart.png`、`02-force-reload.png`；日志 `server-5170.log`、`server-b-5171.log`。

### R5 全量回归与体验（12/12）

- 本地 OpenAI 兼容桩（`scripts/gap_stub_model.py`，明确不是真实厂商）返回 8 个代码块：
  DOM 8 块，仅 3 块高亮、5 块 pending；滚到末尾后高亮 4 块。
- 增量 Markdown 与整段渲染 HTML 完全一致。
- 13 个页面路由全部加载；无 JS 运行时错误。
- 1440/1024/390/320 无横向溢出；暗色主题 `data-theme=dark`。
- Shift+Enter 只换行；Enter 发送并收到桩回复。
- 2100 条会话详情接口 5 次：`[20.5, 14.4, 14.9, 13.9, 14.3]ms`。

截图：`R5/01-code-highlight.png`、`02-responsive-320.png`、`03-theme-dark.png`、`04-final.png`；数据 `R5/performance.json`。

## 3. 干跑中发现并修复的问题

> 正式五轮之前用同一脚本分轮干跑，暴露以下产品问题；修复后整体重跑五轮。

| 问题 | 现象 | 根因 | 修复 | 回归 |
| --- | --- | --- | --- | --- |
| 虚拟列表强制回底 | 设置 `scrollTop=0.1*height` 后位置被拉回底部，无法上翻 2100 条历史 | 高度测量回调在“原本贴底”时无条件 `scrollTop=scrollHeight`，与异步测量竞争 | 增加 `stickBottom` 状态，仅用户/程序仍在底部时才跟随；改由 `totalHeight` 监听统一贴底 | R1/R4/R5 |
| 会话写操作越权 | viewer 可切换/删除/重放他人会话 | 写端点复用只读的 `CanAccessSession`，`dataScope=all` 同时授予写 | 新增 `CanModifySession`，写操作要求归属；只读保持 all | R2 |
| 代码块永不高亮 | 折叠正文把代码块裁掉，IntersectionObserver 判定不可见 | 产品行为正确；测试未展开/未滚到可视区 | 测试先展开并 `scrollIntoView`，同时验证“不可见不高亮” | R1/R5 |

测试脚本自身修正（不计产品缺陷）：分支下拉需用可见 popper、会话实时消息无历史下标需刷新、审计返回键为 `entries`、主题按钮为 `aria-label` 下拉、R5 桩回复是 `OK`。

## 4. 测试评价

### 4.1 覆盖率

- 台账 27 项：已修复并复验 18 项、设计取舍 4 项、环境不具备 5 项（真实模型、第三方 MCP、OS 隔离、真机、MySQL/PG）。
- 对话页四项未完善项（键盘、分支、虚拟滚动、离屏高亮）全部闭环。
- 多实例、弱网断流、超长会话强制重载均有真实进程/浏览器证据。
- 权限覆盖 admin/operator/viewer 的页面与接口正反用例；新增跨会话写越权用例。

### 4.2 缺陷密度与等级

- 本轮开发+干跑共发现产品缺陷 2 个：1 个高（会话写越权）、1 个中（虚拟列表回底）。
- 正式五轮 63 项检查 0 失败；无阻断级缺陷。
- 两个缺陷均已修复并在最终五轮中复验。

### 4.3 残留风险

| 风险 | 等级 | 说明 |
| --- | --- | --- |
| 真实模型差异 | 高 | 工具调用/并行工具/流式中断只用 Mock 与本地桩验证 |
| 第三方远程 MCP | 中 | 无远端凭据；本地 stdio/HTTP 覆盖协议，不覆盖鉴权与公网抖动 |
| OS 级隔离 | 中 | 环境无容器运行时，仅应用层与进程级边界 |
| 多节点一致性 | 中 | 双进程共享 SQLite 已验证；MySQL/PG 与分布式锁未验证 |
| 分支快照存储放大 | 低 | 每分支保存整段会话 payload，上限 20 个；大历史会占空间 |
| 会话只读可见范围 | 低 | `dataScope=all` 下所有登录用户可读全部会话，需按组织策略确认 |

### 4.4 是否建议发布

**建议发布（受控环境）**：对话页与配置链路的未完善项已闭环，权限写边界已收紧，63 项真实浏览器检查全通过。
上生产前需在具备真实模型密钥与远程 MCP 的环境补跑专项；若对外多租户使用，应先确认 `dataScope=all` 的只读可见范围是否符合合规要求。

### 4.5 后续优先级

1. 真实模型密钥环境补跑工具调用/流式中断专项（高）。
2. 远程 MCP 鉴权、超时、断线专项（高）。
3. 分支快照改为增量存储或定期清理（中）。
4. 容器沙箱与多节点数据库验证（中）。
5. 审批规则“我的规则”自助撤销页（低）。

## 5. 证据索引

```
evidence/gap-20261220-090854/
├── summary.json                    # 63/63
├── server-5170.log / server-b-5171.log
├── R1/{checks.json,steps.log,01-tool-run.png,02-approval-key-selected.png,03-branch-bar.png,04-long-history-top.png,05-find.png}
├── R2/{checks.json,steps.log,01-viewer-approval.png,02-operator-approved.png}
├── R3/{checks.json,steps.log,01-idle-timeout.png,02-retry-after-abort.png}
├── R4/{checks.json,steps.log,01-after-restart.png,02-force-reload.png}
└── R5/{checks.json,steps.log,performance.json,01-code-highlight.png,02-responsive-320.png,03-theme-dark.png,04-final.png}
```

## 6. 复现命令

```bash
export PATH="$HOME/.dotnet:$PATH"
cd frontend && npm install && npm run build && cd ..
dotnet build AgentHarness.sln -warnaserror
dotnet test tests/AgentHarness.Core.Tests/AgentHarness.Core.Tests.csproj
python3 scripts/gap_rounds.py
cat evidence/gap-*/summary.json
```

脚本自行：释放 5170、初始化 SQLite、注入 2100 条历史、启动/停止服务、启动双实例与本地模型桩、清理进程。
