# 内置反问（User Input / Human-in-the-loop）

反问是 harness 的一等能力：模型在缺少必要信息时暂停本轮，向用户展示一张结构化表单，
拿到答案后作为工具结果继续。它不是 MCP 工具、不是插件，也不依赖具体模型厂商。

> 术语：代码中的 `Elicitation*` 是历史命名；对模型、SSE 与前端暴露的契约统一使用
> `ask_user` 与 `user_input_*`。

## 1. 设计原则

1. **模型驱动 + 可选规则前置**：默认由模型调用 `ask_user` 决定何时提问；
   `elicitation.preflight` 默认关闭，避免关键词规则误命中正常请求。
2. **一套数据模型**：问题定义、SSE 载荷、持久化状态、前端渲染共用
   `ElicitationQuestion`，只有一份来源，避免“事件里一套、数据库里一套”。
3. **严格校验，不做静默降级**：未知题型、空题、空选项、重复选项、超长文本、
   越界选择数都会返回可读错误；模型收到错误后可修正重试，用户收到 400 而不是一张坏卡片。
4. **不阻塞、可恢复**：run 在等待期间挂起；问题写入会话状态并落检查点，
   刷新/重连/进程重启后仍能还原；回答、跳过、超时、重复提交都有确定语义。
5. **与工具审批分离**：审批（`ApprovalBroker`）回答“是否允许执行”，
   反问回答“任务需要什么信息”，事件、卡片、权限、超时互不复用。

## 2. 数据契约

### 2.1 问题

```json
{
  "id": "goal",
  "question": "本次发布的主要目标？",
  "type": "single",
  "options": [
    { "value": "fix", "label": "修缺陷", "description": "只修问题，不加功能" },
    { "value": "feature", "label": "加功能" }
  ],
  "required": true,
  "defaultValue": "fix",
  "placeholder": null,
  "minSelections": 0,
  "maxSelections": 1,
  "minLength": null,
  "maxLength": null,
  "allowOther": false,
  "otherLabel": null,
  "allowFreeText": false
}
```

| 字段 | 说明 |
| --- | --- |
| `type` | `single` 单选 / `multi` 多选 / `text` 文本 / `confirm` 确认 |
| `options` | 仅 `single`/`multi` 使用；`text`/`confirm` 提供选项会被拒绝 |
| `required` | 必答；`confirm` 恒为必答 |
| `defaultValue` | 选择题必须是某个 `value` 或 `label`；确认题只能是 `yes`/`no` |
| `minSelections`/`maxSelections` | 仅多选；默认 `min=1`（必答）、`max=选项数+「其他」` |
| `minLength`/`maxLength` | 自由文本长度；上限 4000 |
| `allowOther` | 选择题追加「其他」项，选中后必须填写内容 |
| `allowFreeText` | 选择题允许自由输入补充；`text` 始终允许，`confirm` 不允许 |

限制：一次 1-5 题；题面 ≤500 字符；选项 ≤20 个、值 ≤160 字符、展示名 ≤80、说明 ≤200；
问题 id 同一表单内唯一。

### 2.2 回答

```json
{
  "answers": [
    { "questionId": "goal", "selected": ["fix"] },
    { "questionId": "modules", "selected": ["front", "back"] },
    { "questionId": "note", "answer": "灰度 10%" },
    { "questionId": "confirm", "selected": ["yes"] }
  ]
}
```

单题仍兼容 `answer` / `selected` / `otherSelected` / `otherText` 顶层字段。
服务端按 `questionId` 对齐；未知题号、未知选项、缺必答项都会返回 400 与可读错误。

## 3. 内置工具 `ask_user`

工具定义（[ElicitationTools.cs](../src/AgentHarness.Core/Tools/ElicitationTools.cs)）的分类固定为 `elicitation`、
`isSystem: true`、无需审批。入参既支持推荐的 `questions` 数组，也兼容旧写法
`question + options + multiple`。

推荐的模型输入：

```json
{
  "title": "发布前确认",
  "questions": [
    { "id": "goal", "question": "本次发布目标？", "type": "single",
      "options": [{ "value": "fix", "label": "修缺陷" }, { "value": "feature", "label": "加功能" }],
      "required": true },
    { "id": "modules", "question": "涉及哪些模块？", "type": "multi",
      "options": ["前端", "后端"], "minSelections": 1, "maxSelections": 2 },
    { "id": "note", "question": "补充说明", "type": "text", "required": false, "maxLength": 100 },
    { "id": "confirm", "question": "确认发布？", "type": "confirm" }
  ]
}
```

`AIFunctionFactory` 会为 `questions`/`options` 生成完整的嵌套对象 Schema（含字段说明），
不再退化成 `{"type":"object"}`；模型不需要猜 JSON 结构。选项也兼容字符串写法。

定义不合法时工具**不会发起提问**，而是把错误作为工具结果回填，例如：

```text
错误：问题定义不合法：第 2 题选项 '重复' 重复。 请修正 questions 后重试；不要假设用户已经回答。
```

### 3.1 工具超时

普通工具默认 120s 超时；`ask_user` 的执行超时会自动放宽到
`elicitation.timeoutSeconds + 30s`，避免用户思考超过 2 分钟时工具被提前掐断、
而问题卡片还挂在界面上。修复前这是“问答卡死/模型继续乱答”的主要根因之一。

## 4. 服务端行为

### 4.1 状态机

```text
idle -> pending -> answered -> run continues
                 -> dismissed -> run continues with assumption
                 -> timeout   -> run continues with assumption
                 -> detached  -> pending kept, resume via answer + /api/chat
```

- **先注册等待槽、再发事件**：前端看到卡片时，回答一定不会丢。
- **回答前校验**：HTTP 接口按持久化的问题定义重新校验，前端校验被绕过也会 400。
- **幂等**：第一次回答后立即摘除等待槽与 pending；重复提交返回 409，
  不会写第二条回答、也不会触发第二次续跑。
- **超时/回答竞态**：等待槽已有结果时以结果为准，不会出现“HTTP 返回成功、run 按超时结束”。
- **跳过**：返回 `dismissed=true`，工具结果会说明“用户跳过了问题”，而不是误报超时。
- **断流**：客户端断开只移除内存等待槽，pending 保留在会话状态；回答接口走持久化分支，
  把回答写回历史并设置 `elicitation.resume`，前端调用 `/api/chat` 携带
  `resumeElicitationId` 续跑。
- **检查点**：前置路径与工具路径都会在问题写入状态后主动落一次检查点，
  进程异常/重启后仍可恢复（不再依赖“客户端恰好断流触发保存”）。

### 4.2 SSE 事件

| 事件 | 载荷 |
| --- | --- |
| `user_input_required` | `id`、`title`、`source`(`tool`/`preflight`)、`reason`、`callId`、`timeoutSeconds`、`createdAt`、`questions[]`；另带单题兼容字段 `question/options/...` |
| `user_input_resolved` | `id`、`answer`（组合文本）、`source`、`answers[]`（逐题）、单题兼容字段 |
| `user_input_cancelled` | `id`、`reason`(`dismissed`/`timeout`) |

旧的 `elicitation_required/answered/cancelled` 不再由服务端发出；前端仍保留别名兼容，
便于回放旧日志。

### 4.3 HTTP 接口

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `POST` | `/api/sessions/{sessionId}/elicitations/{id}` | 提交回答（`answers[]` 或单题兼容字段） |
| `POST` | `/api/sessions/{sessionId}/elicitations/{id}/dismiss` | 跳过 |
| `GET` | `/api/sessions/{id}` | `pendingElicitation` 含 `questions[]`、`createdAt`，用于刷新恢复 |
| `POST` | `/api/chat` | `resumeElicitationId` 续跑断流后的回答 |

错误示例：未知选项返回
`400 {"error":"选项“nope”不在可选范围内，请重新选择。"}`；
未知题号返回 `400 {"error":"回答了不存在的问题：'ghost'。"}`；
缺少必答项返回 `400 {"error":"第 2 题「...」：请先选择或输入回答。"}`。

## 5. 持久化与历史回显

- `elicitation.pending`：待回答问题（含 `questions[]`、`createdAt`、`callId`），随会话保存。
- `userinput.log`：最近 20 条问答审计记录（问题、逐题答案、组合文本、`anchor`、状态）。
- `elicitation.resume`：断流回答后的待续跑标记。
- 工具路径的回答不在聊天历史里，时间线按 `anchor` 把它插回 tool result 之后；
  刷新后仍能看到“已回答”气泡，且不往模型上下文重复追加消息。

## 6. 前端

`App.vue` 内置渲染组件按 `type` 渲染：

- `single`：互斥选项，可选「其他」与自由补充；
- `multi`：复选、最少/最多提示、上限即时校验；
- `text`：多行输入、字数上限；
- `confirm`：确认 / 取消两个按钮；
- 逐题必填校验、逐题错误定位、提交中禁用、失败可重试；
- 暗色/亮色与 390 窄屏单列布局；
- 刷新/重连后从 `pendingElicitation` 还原卡片与真实剩余时间；
- 历史消息中回显已回答内容。

## 7. 配置

```json
"elicitation": {
  "enabled": true,
  "tool": true,
  "preflight": false,
  "timeoutSeconds": 300
}
```

- `enabled`：总开关；关闭后 `ask_user` 返回“未启用”，模型按假设继续。
- `tool`：是否把 `ask_user` 注册进工具列表（默认开启）。
- `preflight`：确定性规则前置判定（默认关闭）；规则可用 `elicitation.rules` 覆盖。
- `timeoutSeconds`：等待上限（5-3600s）；工具执行超时会自动加 30s 余量。

## 8. 与工具审批的区别

| | 反问 `user_input_*` | 工具审批 `approval_*` |
| --- | --- | --- |
| 回答的问题 | 任务需要什么信息 | 是否允许执行某次工具调用 |
| 载荷 | `questions[]` / `answers[]` | 工具名、参数、风险说明 |
| 结果 | 文本答案回填工具结果 | allow/deny 决定是否执行 |
| 事件 | `user_input_required/resolved/cancelled` | `approval_required/resolved` |

两者都有独立的 broker、队列、卡片与超时，互不复用状态。

## 9. 兼容性

- 旧单题事件/回答字段仍被服务端与前端接受；旧会话的 `pendingElicitation`
  没有 `questions` 时前端按旧字段合成一题。
- 普通对话不触发任何反问；关闭 `elicitation.enabled` 后行为与旧版本一致。
- 规则前置默认关闭，不影响既有对话；需要时显式开启。

## 10. 工具名健壮性（空名 / 未知工具）

反问与普通工具共用同一套工具名解析与拒绝逻辑，任何一层都不能把空工具名当成合法调用：

- **流式合并**：`tool_calls` 按 `index` 累加 `id/name/arguments`；`name` 迟到分片、
  逐段分片（`ask` + `_user`）都会合并；后续分片里的空 name **不会覆盖**已解析出的名称。
- **legacy 兼容**：流式与非流式的 `function_call`（无 `index/id`）都会被识别并转成
  `FunctionCallContent`；`arguments` 同时接受字符串与对象。
- **运行时拒绝**：`ToolInvoker` 对空名返回“缺少工具名（call_id=…），已拒绝执行”，
  未知名返回“不存在名为 'x' 的工具，已拒绝执行”，两者都附可用工具清单并提示模型重试；
  不会执行工具、不会中断本轮，错误作为 `isError` 工具结果回填，模型可继续收尾。
- **前端展示**：空名卡片显示“未知工具 / 缺少工具名”，不再用 callId 或 `generic`
  冒充名称；分类统一映射为中文（未知/通用/文件/命令/网络/待办/MCP/记忆/技能/反问）。
- **诊断**：解析到空 name 时后端写 WRN 日志（含 call_id），便于确认是模型还是网关丢字段。

## 11. 限制

- 离线 Mock 模型只覆盖脚本化提问，真实厂商模型是否“在该问的时候提问”未验证；
  工具 Schema 与错误提示已按稳定契约生成，但模型遵循度需接入真实密钥后回归。
- 问题/答案持久化在会话文件内，不是独立审计库；超长会话会按 20 条上限淘汰旧记录。
- 反问卡片一次只展示一张；多张排队时按到达顺序处理。
