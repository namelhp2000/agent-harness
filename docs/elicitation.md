# 内置反问 / 澄清机制（Elicitation）

本文说明 harness 的内置反问能力：当用户请求信息不全时，先提出一个结构化问题并暂停本轮，
等用户回答后继续执行。这是 **harness 运行时自身的能力**，判定、暂停、持久化、事件与恢复
全部在进程内完成，不依赖 MCP 或任何外部协议/传输。

## 1. 能力边界与分层

```
用户消息
  │
  ├─(A) Agent 循环前置闸门：ElicitationDetector（确定性规则）
  │        └─ 命中 → 提问（本轮不调用模型）
  │
  └─(B) 内置系统工具 ask_user（模型自主决定，工具循环内）
           └─ 调用 → 挂起等待
                    │
                    ▼
          IElicitationBroker（Web 宿主实现）
            · 生成 id、写 Session.StateBag["elicitation.pending"]
            · 发 ElicitationRequestedEvent → SSE elicitation_required
            · TaskCompletionSource 等待回答 / 超时 / 取消
                    │
                    ▼
          POST /api/sessions/{sid}/elicitations/{id}（回答）
            · 有活等待者：唤醒，本轮继续（SSE 不断流）
            · 无活等待者（刷新/断流/重启）：校验并追加回答，
              返回 resume=true，前端用 /api/chat + resumeElicitationId 续跑
```

分层原则：

- **判定有两种来源（规则 / 模型），但暂停、持久化、事件、恢复只有一份实现**。
- 判定放在 Agent 循环入口，而不是工具或上下文提供器：规则可以在任何模型调用与工具副作用
  之前短路；上下文提供器只负责往上下文里加东西，没有暂停整轮运行的控制权。
- 规则是数据（`elicitation.rules`），不是散落在循环里的 `if`。

## 2. 结构化问题模型

`ElicitationRequest` 是唯一的问题模型，HTTP、SSE、持久化共用：

| 字段 | 含义 | 前端行为 |
| --- | --- | --- |
| `id` | 问题 ID（`elicit_` + 12 位） | 回答接口与事件对应 |
| `question` | 题干（≤500 字符） | 纯文本渲染（插值转义） |
| `options[]` | `{ value, label?, description? }`，≤20 项，单项 ≤160 字符 | 选项按钮；label 缺省用 value |
| `allowFreeText` | 是否允许自由输入 | 是否显示输入框 |
| `multiple` | 单选 / 多选 | 单选点选即提交；多选勾选后统一提交 |
| `required` | 是否必答（默认 true） | 空回答时禁用提交并提示 |
| `minSelections` / `maxSelections` | 已选项数量下限 / 上限 | 预校验并显示错误 |
| `minLength` / `maxLength` | 自由输入长度约束 | 预校验、`maxlength`、字数提示 |
| `defaultValue` | 自由输入预填值 | 卡片出现时填入输入框 |
| `placeholder` | 输入框占位提示 | 直接展示 |
| `timeoutSeconds` | 等待秒数（5-3600） | 倒计时；以服务端创建时间为基准 |
| `source` | `preflight` / `tool` | 标签显示「规则判定 / 模型提问」 |
| `reason` | 规则 ID 或工具名 | 日志与诊断用 |

服务端校验（`ElicitationValidation.Validate`）在唤醒运行前执行，前端校验被绕过也会被拒绝：
必答、选项必须来自候选、单选不允许多值、多选数量上下限、自由输入长度、只接受选项时拒绝任意文本。

## 3. SSE 事件契约

| 事件 | 关键字段 |
| --- | --- |
| `elicitation_required` | 上表全部字段（`reason`、`multiple`、`required`、数量/长度约束、`defaultValue`、`placeholder`） |
| `elicitation_answered` | `id`、`answer`、`source`、`selected[]` |
| `elicitation_cancelled` | `id`、`reason`（`timeout` / `dismissed`） |

顺序稳定：`run_start → (delta 问题文本) → elicitation_required → elicitation_answered →
model_request → delta… → run_complete → done`。工具路径在 `tool_start` 之后出现同样的事件。

## 4. 生命周期与持久化

- **暂停**：broker 用 `TaskCompletionSource` 挂起（与 `ApprovalBroker` 同一范式）。
- **超时**：清除待回答记录，发 `elicitation_cancelled(timeout)`，本轮以「问题已提出」结束。
- **跳过**：`/dismiss` 清除记录，发 `elicitation_cancelled(dismissed)`，不写历史、不续跑。
- **客户端断开**：只解除内存等待槽，`StateBag` 中的 pending 保留；会话在 `finally` 落盘。
- **陈旧 pending**：会话详情与回答接口按 `createdAt + timeoutSeconds` 判定过期并就地清除，
  刷新不会复活一个后端早已放弃的问题。
- **重复提交**：`StateGate` 串行化同会话回答；第一个请求消费 pending，后续返回 `409`。
- **续跑令牌一次性**：回答接口写入 `elicitation.resume`，`/api/chat` 校验后立即删除；
  复用返回 400；超过 1 小时视为过期；续跑请求不允许再携带新消息/图片。
- **进程重启**：pending 与 resume 都随会话持久化（文件或数据库 store），重启后可继续。

## 5. 前端渲染

- 卡片整体 `role="group"` + `aria-labelledby` 指向题干；多选按钮用 `aria-pressed`；
  错误提示 `role="alert"`；倒计时 `role="timer"` 且不逐秒播报。
- 问题与选项一律使用 Vue 插值（无 `v-html`），HTML/脚本按文本显示。
- 超长题干与选项 `white-space: pre-wrap; overflow-wrap: anywhere`，选项按钮可换行。
- 390px 视口下无横向滚动；选项按钮占满行宽。
- 刷新恢复：`pendingElicitation` 带回完整约束与 `createdAt`，倒计时按真实剩余时间继续。
- 错误态：预校验错误显示在卡片内；`409`（已回答/已超时）自动移除陈旧卡片并提示。

## 6. 配置与可观测性

```json
"elicitation": {
  "enabled": true,
  "preflight": true,
  "tool": true,
  "timeoutSeconds": 300,
  "rules": [
    {
      "id": "write-file-target",
      "keywords": ["写入文件", "保存到文件"],
      "requireAny": [".txt", ".md", "/", "路径", "文件名为"],
      "question": "要把内容写入哪个文件？",
      "options": ["mock-demo.txt", "notes.md"],
      "allowFreeText": true,
      "maxLength": 80
    }
  ]
}
```

- `rules` 为空时使用内置规则；非空时只使用配置规则。
- 关闭 `enabled` 后：不注册 `ask_user`、不执行预检、回答/续跑接口直接拒绝。
- 校验：`timeoutSeconds ∈ [5,3600]`、规则必须有 `question`/`keywords`、
  `maxLength > 0`、选项 ≤20 且单项 ≤160、不允许自由输入时必须有可选项。
- 日志（级别 Info/Warning，`HARNESS_VERBOSE=1` 可见）：

```
elicitation: begin id=... session=... source=preflight reason=summarize-target options=2 multiple=False required=True timeout=300s
elicitation: answered id=... session=... source=preflight selected=0 chars=15 elapsed=318ms
elicitation: detached id=... session=... elapsed=251ms（保留 pending 供恢复）
elicitation: dismissed id=... session=... elapsed=339ms
elicitation: timeout id=... session=... source=preflight after=10s
```

一次反问从开始到结束可用 `id` 串起来定位。

## 7. 与 MCP 的关系

没有关系。代码、配置、事件与持久化都不引用 MCP 类型或开关；MCP 只是若干结构化提问方案中的
一种形状参考（见附录）。已验证 `mcpServers=[]`、数据库无 MCP 记录、启动摘要 `MCP: 0` 时，
触发、提问、回答、断流恢复与续跑全部正常。

## 8. 验证

- 离线自测：`--self-test` 中与反问相关的 7 项（判定、前置、工具、超时、关闭、schema、工具兜底）。
- 离线评测：`--eval evals/smoke.json` 5/5。
- 端到端：MCP 关闭实例上覆盖前置/工具/多选/非法回答/重复提交/断流续跑/令牌复用/跳过/超时/无歧义。
- 浏览器：Chromium 真实渲染多选卡片与含 HTML 的题干，检查转义、ARIA 与 390px 布局。

## 附录：开源方案对照（仅作形状与取舍参考，不构成依赖）

| 参考 | 借鉴 | 不照搬的原因 |
| --- | --- | --- |
| Microsoft Agent Framework 工具审批 | 同一会话内「暂停 → 外部输入 → 继续」的语义；挂起项由宿主维护 | 审批只有允许/拒绝，不能表达补参数与多选 |
| LangGraph `interrupt()` | 暂停必须有持久化快照才能恢复 | 不引入图执行器；现有 `StateBag + 会话存储` 已够用 |
| Vercel AI SDK / assistant-ui HITL | 用事件流把「待人工输入」推到 UI，UI 只依赖契约渲染 | 不引入其运行时与组件库 |
| OpenAI / Anthropic 工具 schema | 工具参数必须显式、可校验，模型乱填由运行时兜底 | 不绑定厂商 API |
| MCP elicitation `requestedSchema` | 扁平 question + options + accept/decline/cancel 的形状 | 本实现需要多选/长度/默认值/工具路径，且不能形成协议依赖 |
