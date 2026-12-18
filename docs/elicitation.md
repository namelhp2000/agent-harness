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
| `allowOther` / `otherLabel` | 是否追加「其他」项及其展示名 | 选项组末尾多一个虚线项，选中后就地出现输入框 |
| `multiple` | 单选 / 多选 | 单选先选中再提交；多选勾选后统一提交 |
| `required` | 是否必答（默认 true） | 空回答时禁用提交并提示 |
| `minSelections` / `maxSelections` | 已选项数量下限 / 上限（「其他」计入） | 预校验、计数与上限提示 |
| `minLength` / `maxLength` | 自由输入长度约束 | 预校验、`maxlength`、字数提示 |
| `defaultValue` | 自由输入预填值 | 卡片出现时填入输入框 |
| `placeholder` | 输入框占位提示 | 直接展示 |
| `timeoutSeconds` | 等待秒数（5-3600） | 倒计时；以服务端创建时间为基准 |
| `source` | `preflight` / `tool` | 标签显示「规则判定 / 模型提问」 |
| `reason` | 规则 ID 或工具名 | 日志与诊断用 |

### 四种形态

| 形态 | 触发条件 | 渲染 |
| --- | --- | --- |
| 纯文本 | `options=[]` + `allowFreeText=true` | 只有一个输入框，带字符计数与长度校验 |
| 单选 | `options` 非空 + `multiple=false` | `radiogroup`/`radio`，点选后高亮，回车或按钮提交 |
| 多选 | `options` 非空 + `multiple=true` | `checkbox`，显示「已选 N 项 · 最多 M 项」 |
| 单选/多选 + 其他 | `options` 非空 + `allowOther=true` | 末尾追加「其他」项，选中后就地出现输入框；取消选中不丢已填内容 |

### 回答载荷

回答刻意拆成三段，前端不做字符串拼接：

```json
{ "answer": "自由输入框文本", "selected": ["安装"], "otherSelected": true, "otherText": "混合云" }
```

服务端 `ElicitationValidation.ComposeAnswerText` 统一组合成写回模型的文本：

```
已选：安装、配置
其他模块：网关
补充：还有一些历史数据
```

纯文本问题原样回填（去首尾空白），因此旧客户端只发 `answer` 或 `selected` 的行为不变。

服务端校验（`ElicitationValidation.Validate`）在唤醒运行前执行，前端校验被绕过也会被拒绝：

- 必答；选项必须来自候选；单选不允许多值；
- 多选数量上下限，**「其他」计入数量**（因此单选 + 选项 + 其他会被拒绝）；
- **选了「其他」必须填写内容**（唯一允许出现但必须拦下的半空状态），内容 ≤200 字符；
- 未选择「其他」但带了自定义文本时按普通补充处理，不报错也不丢失；
- 自由输入长度；只接受选项时拒绝任意文本。

### 「其他」为什么不是选项值

没有用 `__other__` 之类的魔法值，而是用 `allowOther` + `otherSelected` 布尔字段：

- 选项值域保持纯净，用户真的把某个选项命名为「其他」也不会与保留值冲突；
- 「选了其他但没填」可以用布尔字段准确表达，不会被空字符串吞掉；
- 旧客户端不会意外构造出保留值，兼容风险更低。

「其他」的自定义内容不进入 `selected`，避免污染选项合法性校验与去重逻辑。


## 3. SSE 事件契约

| 事件 | 关键字段 |
| --- | --- |
| `elicitation_required` | 上表全部字段（`reason`、`multiple`、`required`、`allowOther`、`otherLabel`、数量/长度约束、`defaultValue`、`placeholder`） |
| `elicitation_answered` | `id`、`answer`（组合后的文本）、`source`、`selected[]`、`otherSelected`、`otherText` |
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
- **工具路径断流**：历史末尾是带 `tool_calls` 的助手消息。直接追加用户消息会违反
  「`tool_calls` 后必须紧跟 `tool` 消息」的协议约束（真实 OpenAI 兼容服务会拒绝），
  因此续跑时把回答补成该调用的工具结果（`用户回答：…`），`Mock` 与真实模型走同一条路径。
- **重复提交**：`StateGate` 串行化同会话回答；第一个请求消费 pending，后续返回 `409`。
- **续跑令牌一次性**：回答接口写入 `elicitation.resume`，`/api/chat` 校验后立即删除；
  复用返回 400；超过 1 小时视为过期；续跑请求不允许再携带新消息/图片。
- **进程重启**：pending 与 resume 都随会话持久化（文件或数据库 store），重启后可继续。

## 5. 前端渲染

- 卡片整体 `role="group"` + `aria-labelledby` 指向题干；选项组单选为 `radiogroup`、
  多选为 `group`，选项是原生 `button` + `role="radio"/"checkbox"` + `aria-checked`；
  错误提示 `role="alert"`；倒计时 `role="timer"` 且不逐秒播报。
- 键盘：单选 roving tabindex（只有选中项可 Tab），方向键移动并切换选中，`Home/End` 跳首尾；
  多选方向键只移动焦点；`Enter/Space` 切换，输入框内 `Enter` 提交。
- 焦点：卡片出现时有选项则聚焦选项组，纯文本问题直接聚焦输入框；选中「其他」后焦点移入
  就地输入框，取消选中后内容保留、再次选中即恢复。
- 选中态：选项左侧对勾 + 高对比边框（`aria-hidden` 的对勾不会被读屏重复播报）。
- 多选显示「已选 N 项 · 最多 M 项」，达到上限后继续点选给出提示而不改变状态。
- 纯文本显示「已输入 N 字符 · 上限 M · 至少 K」，超出/不足在提交时给出就地错误。
- 问题与选项一律使用 Vue 插值（无 `v-html`），HTML/脚本按文本显示。
- 超长题干与选项 `white-space: pre-wrap; overflow-wrap: anywhere`，选项按钮可换行。
- 390px 视口下无横向滚动；选项按钮占满行宽。
- 刷新恢复：`pendingElicitation` 带回完整约束（含 `allowOther`/`otherLabel`）与 `createdAt`，
  倒计时按真实剩余时间继续。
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

- 离线自测：`--self-test` 中与反问相关的 9 项（判定、前置、工具、超时、关闭、schema、
  工具兜底、其他项、四形态归一化），全量 92/92。
- 离线评测：`--eval evals/smoke.json` 5/5。
- 端到端：MCP 关闭实例上覆盖四形态、其他未填写、单选与其他互斥、非法回答、重复提交、
  断流续跑（前置与工具两条路径）、令牌复用、跳过、超时、无歧义，47 项断言全过。
- 浏览器：Chromium 真实渲染五种卡片状态（纯文本/单选/多选/单选+其他/多选+其他）、
  「其他」内容保留、就地错误、键盘方向键、390px 布局、HTML 转义，34 项断言全过。

## 附录：开源方案对照（仅作形状与取舍参考，不构成依赖）

| 参考 | 做法 | 借鉴 | 不照搬的原因 |
| --- | --- | --- | --- |
| Microsoft Agent Framework 工具审批 | 宿主维护挂起项，暂停 → 外部输入 → 继续 | 同一会话内挂起/恢复的语义 | 审批只有允许/拒绝，不能表达补参数、多选与自定义内容 |
| LangGraph `interrupt()` | 中断必须带持久化快照，恢复靠线程检查点 | 暂停必须有可恢复状态 | 不引入图执行器；`StateBag + 会话存储` 已足够 |
| Vercel AI SDK / assistant-ui HITL | 事件流把待人工输入推到 UI，UI 只依赖契约渲染；生成式 UI 用组件而非 HTML | 事件契约 + 前端纯渲染 | 不引入其运行时与组件库；本项目的卡片形态固定，没必要上生成式 UI |
| MCP elicitation 表单 | 扁平 `requestedSchema`（string/boolean/enum），accept/decline/cancel | 扁平、可序列化、限制枚举 | 只作为 schema 形状参考；需要多选、数量/长度约束、默认值，且不能形成协议依赖 |
| LangGraph Studio interrupt | 图停在节点上，在 Studio 里填表单后继续 | 「节点内暂停、同一轮继续」的体验 | 没有图节点概念，暂停点放在 Agent 循环入口与 ask_user 工具 |
| Slack Block Kit | `static_select` / `multi_static_select` / `plain_text_input` / `option_groups`，块级校验在服务端 | 选项数量上限、块级错误、移动端优先的紧凑布局 | 不引入 Block Kit 协议；但保留了「选项 + 自由输入」两类控件的组合方式 |
| shadcn 表单（RadioGroup/Checkbox/Input + 错误文案） | 受控组件、显式选中态、`aria-invalid` + 错误文案就近展示 | 单选/多选的受控状态与无障碍标注 | 不引入 React 组件库；用原生 button + Element Plus 输入框实现同等语义 |
| OpenAI / Anthropic 工具 schema | 工具参数显式、可校验，模型乱填由运行时兜底 | 参数规范化与上限钳制 | 不绑定厂商 API；schema 在 Core 内自持 |
