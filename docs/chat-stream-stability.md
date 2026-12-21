# 智能体对话链路的稳定性专项（Vite 崩溃排查）

用户现象：操作智能体对话时前端“直接崩”，终端只剩

```text
VITE v6.4.6  ready in 420 ms
[ELIFECYCLE] Command failed with exit code -1073740791.
```

`-1073740791` = `0xC0000409`（STATUS_STACK_BUFFER_OVERRUN），Windows 上 Node 进程 `abort()` 的典型退出码。
它不是 JS 异常（那会是 exit 1 + 堆栈），而是进程级 fail-fast：V8 致命错误（如堆上限）、原生断言，
或未捕获的 socket 错误被放大后中止。终端里没有 `http proxy error`，说明不是“后端未启动”那条路径。

## 1. 复现与结论

在 Linux 沙箱里用同一份代码、真实浏览器把对话链路能压的路径都压了一遍，结论是：

| 场景 | 结果 |
| --- | --- |
| 30 轮连续对话（经 Vite 代理） | 全部回复；Vite RSS 331→327MB，浏览器堆 23→49MB |
| 停止按钮 5 次（慢流中途取消） | 每次都能回到可发送态；上游 SSE 全部关闭 |
| 慢流中途切页签再回来 | 流在后台继续，消息完整，无重复消息 |
| 慢流中途离开页面（about:blank） | 上游 SSE 2s 内关闭，后端收到 RequestAborted |
| 刷新中断后从历史会话恢复 | 不卡“运行中”，历史可继续对话 |
| 单帧 4MB 大输出 | 0.9s 渲染完成（超出 12 万字按上限截断），页面 8ms 内可交互 |
| 390 窄屏 + 亮色主题 | 对话正常、无横向溢出 |
| 生产入口 5170（不起 Vite） | 3 轮 + 停止 + 离页中止全部正常 |
| 20 并发 SSE / 4MB 帧 / 10 条长流混合 | Vite 存活，RSS 峰值 340MB 后回落 |

也就是说：**对话链路本身没有可复现的崩溃/泄漏**，Linux 下无法等价复现 Windows 的原生 abort。
按现有证据，最可能的触发点是 Windows + Node 在“客户端中止长连接”时的 socket 写放大：
浏览器刷新/切走 → 代理仍在向已关闭的响应 socket 写 → 未捕获的 `error` → 进程 fail-fast。

## 2. 全链路检查结果

### 2.1 前端（`App.vue`）

- SSE 用 `fetch` + `getReader()`，按 `\n\n` 切帧，`TextDecoder({stream:true})` 处理跨块 UTF-8；
  心跳 `: ping` 只重置空闲计时，不解析。**没有 EventSource，也没有重复订阅**：`running` 期间发送按钮变停止。
- 空闲超时 45s（`web.chat.streamIdleTimeoutSeconds`），等待审批/反问期间不计空闲。定时器在 `finally` 清理。
- 页签 keep-alive 下流继续在后台跑，这是设计行为，不是泄漏。
- 虚拟列表（`VirtualTimeline.vue`）只渲染窗口内的行，滚动时旧行会被丢弃——所以“DOM 条数不增长”是正常现象，
  断言必须按内容而不是节点数（本轮测试脚本已改为回显标记）。
- 发现可改进点：刷新/关页时没有显式中断 SSE；`getReader()` 的读锁没有释放。

### 2.2 开发态代理（`vite.config.ts`）

- 目标已固定 `127.0.0.1`（上一轮修复），不会再出现 `AggregateError`。
- 但 SSE 走 `http-proxy` 默认行为：没有关闭读写超时、没有 `setNoDelay`、没有在浏览器断开时主动销毁上游，
  也没有给 `res` / `proxyRes` 挂 `error` 监听。客户端中止后代理继续向已关闭 socket 写，是 Node 原生 abort 的典型温床。

### 2.3 后端（`Program.cs` / `SseWriter`）

- 响应头 `text/event-stream` + `X-Accel-Buffering: no`，每 5s 发 `: ping`；写失败或 `RequestAborted` 会取消本轮 Agent；
  取消是幂等的，前端 `stop()` 也会显式调 `/api/sessions/{id}/cancel`。
- 心跳与取消路径正常：离页后 2s 内上游连接关闭（本轮测试断言）。

## 3. 本次改动

### `frontend/vite.config.ts`：SSE 专项代理

```ts
proxy.on('proxyReq', (proxyReq) => {
  proxyReq.setTimeout(0)              // 长连接不设超时
  proxyReq.socket?.setNoDelay(true)   // 不攒包，帧尽快到达
  proxyReq.socket?.setKeepAlive(true, 30000)
})
proxy.on('proxyRes', (proxyRes, req, res) => {
  if (!contentType.startsWith('text/event-stream')) return
  if (!res.headersSent) res.flushHeaders()
  res.setTimeout(0); res.socket?.setNoDelay(true)
  res.on('close', dropUpstream)       // 浏览器断开 → 立刻销毁上游，后端才能收到 RequestAborted
  res.on('error', ...)                // 写已关闭 socket 不再变成未捕获错误
  proxyRes.on('error', ...)           // 上游中断时主动结束响应，前端按断流进入终态核对
})
```

### `frontend/src/components/MarkdownView.vue`：超长消息渲染上限

单条消息超过 **12 万字**时只渲染前 12 万字，并在正文上方提示“内容过长，仅渲染前 … 字（共 … 字）”，
「复制」仍取全文。4MB 单帧的渲染耗时从 3.4s 降到 0.9s，避免超大 DOM 把低内存机器上的标签页拖垮。

### `frontend/src/App.vue`：连接生命周期

- 新增 `pagehide`（非 bfcache）时 `abortController.abort()`：刷新/关页立即结束请求，代理不会在响应已关闭后继续转发，
  后端也能马上取消本轮，避免白跑一次模型调用。
- `streamChat` 的读循环包 `try/finally`，退出时 `reader.releaseLock()`，不把 body 与底层连接悬挂住。
- 既有行为全部保留：停止按钮、断流终态核对、页签 keep-alive、滚动跟随。

## 4. 验证

脚本：`python3 scripts/chat_stream_rounds.py`（临时 SQLite、后端 5170、Vite 5173、模型桩 5191）。

| 轮次 | 内容 | 结果 |
| --- | --- | --- |
| R1 | 开发态 30 轮长稳 + 内存/连接采样 | 10/10 |
| R2 | 停止 ×5、切页签、离页中止、刷新恢复 | 12/12 |
| R3 | 4MB 单帧大输出（含截断提示） | 8/8 |
| R4 | 390 窄屏 + 亮色主题 | 6/6 |
| R5 | 生产入口 5170：3 轮 + 停止 + 离页 | 4/4 |

合计 **37/37**。关键数据：

- 30 轮：Vite RSS 331 → 327MB（无增长），浏览器堆 23 → 49MB，SSE 连接结束后 `active=0`。
- 中断：39 条上游 SSE，7 条被取消，结束后 `active=0`、无悬挂。
- 4MB：渲染 0.9s，可交互 8ms；只渲染前 12 万字并给出截断提示，全文仍可复制。
- 全程 `pageerror` 为 0，Vite 进程存活。

回归：`scripts/e2e_icons_rounds.py` 112/112、`scripts/dev_proxy_check.py` 29/29、
`vue-tsc -b && vite build`、`dotnet build AgentHarness.sln -warnaserror`、`dotnet test AgentHarness.sln`。

## 5. 若 Windows 上再次停止，按这个顺序取证

1. **看完整终端**：`0xC0000409` 前面通常有一行 `FATAL ERROR: ...`（例如 Reached heap limit）或
   `Error: write EPIPE/ECONNRESET`。截图只截到图标行会把关键行漏掉。
2. **确认 Node 版本**：`node -v`。Vite 6 官方支持 Node 18/20/22；Node 24+ 与部分 Vite 6.x 组合出现过原生 abort，
   建议切到 Node 22 LTS 最新补丁再试。
3. **带诊断启动**：`set NODE_OPTIONS=--trace-uncaught&& npm run dev`（CMD）或
   `$env:NODE_OPTIONS="--trace-uncaught"; npm run dev`（PowerShell），把完整输出留档。
4. **内存**：若出现 `Reached heap limit`，用 `node --max-old-space-size=4096 node_modules/vite/bin/vite.js` 复跑，
   并用本脚本的 RSS 采样对比。
5. **Windows 事件查看器** → Windows Logs → Application，筛 `node.exe` 的 Application Error（含 faulting module），
   可区分是 Node 自身、esbuild 还是系统组件。

## 6. 未验证项

- Windows 原生 abort（`0xC0000409`）无法在 Linux 沙箱复现，本轮只能证明“对话链路无崩溃/无泄漏”，
  并消除已知的“向已关闭 socket 继续写”的路径；真机结论仍需按第 5 节取一次完整日志。
- 审批 / 反问等待期间的长连接（>45s）只验证了空闲超时不计时逻辑与代码路径，未用真实审批工具跑满 1 小时。
- 多标签页同时对话未纳入本轮脚本（后端允许并发，但未做并发窗口的 UI 断言）。
