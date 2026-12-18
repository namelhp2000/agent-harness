# 内置反问 / 澄清机制（Elicitation）设计说明

本文说明 harness 新增的「信息不全时先反问、再执行」能力：调研了哪些项目、各方案的代价、为什么这样分层，以及实现链路与验证方式。

## 1. 调研：别人怎么表达「反问」

| 参考对象 | 表达方式 | 暂停 / 恢复方式 | 代价 |
| --- | --- | --- | --- |
| Microsoft Agent Framework | 工具级审批：`ApprovalRequiredAIFunction` 包装函数，运行结果里出现 `ToolApprovalRequestContent` / `ToolApprovalRequestContent.ToolCall`；工作流编排里以 `RequestInfoEvent` 冒泡到宿主 | 宿主把审批结果作为下一条消息（`to_function_approval_response`）连同**同一个 AgentSession** 再跑一次 | 反问能力依附于「需要审批的工具」，表达的是「允许/拒绝」，而不是「补充参数」；需要宿主自己维护待处理项 |
| MCP 2025-06-18+ Elicitation | 协议级请求 `elicitation/create`，带 `requestedSchema`（扁平对象、只允许原始类型与枚举），客户端据此渲染表单 | 服务端发请求后等待客户端回执：`accept` / `decline` / `cancel`；请求本身带 schema，回答结构化 | 适合「参数化表单」，不适合自由对话式澄清；客户端必须实现表单渲染与校验；schema 只支持扁平结构 |
| LangGraph `interrupt()` | 在图节点里调用 `interrupt(payload)`，把 payload 作为中断值暴露给调用方 | 必须配 checkpointer 持久化线程状态；恢复时再次 `invoke(Command(resume=value))`，恢复值成为 `interrupt()` 的返回值 | 语义最接近「暂停/恢复」，但要求宿主有完整的状态快照与重放；没有 checkpointer 就无法恢复 |
| OpenAI Responses / Assistants | 服务端返回 `requires_action`（工具调用待提交） | 客户端 `submit_tool_outputs`，用同一个 response/thread 继续 | 平台绑定；本地 harness 无法复用其调度语义 |

结论与取舍：

1. **反问必须是一等事件，而不是提示词**。提示词只能影响模型「愿不愿意问」，不能保证暂停、持久化、恢复与前端呈现。
2. **借 MCP 的「结构化提问」形状**（question + options + allowFreeText），但不受其扁平 JSON Schema 限制；借 Agent Framework 的「同一会话 + 新输入恢复」语义；借 LangGraph 的「checkpointer 是恢复前提」这一结论。
3. 不引入图执行器：本仓库已有 `AgentSession.StateBag` + 会话持久化 + SSE 事件，足以承担「中断点 + 状态快照」，无需新增运行时。

## 2. 分层：判定、暂停、回注分别放在哪

```
用户消息
  │
  ├─(A) Agent 循环前置闸门：ElicitationGate（确定性规则）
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
            · 无活等待者（刷新/断流/重启）：把回答追加为会话消息，
              返回 resume=true，前端用 /api/chat + resumeElicitationId 续跑
```

### 2.1 为什么「判定」放在 Agent 循环，而不是工具或上下文提供器

- **不是工具**：信息不全时模型还没有开始干活，不应该先产生一次模型调用再靠模型自觉调用工具；确定性规则放在循环入口可以在**任何模型调用和工具副作用之前**短路。
- **不是上下文提供器**：提供器只负责「往上下文里加东西」（指令/消息/工具），没有「暂停整轮运行」的控制权；把暂停塞进提供器会让它同时承担控制流，职责混乱。
- **放在循环里**：CLI、Web、后台智能体走同一个 `ChatClientAgent`，行为天然一致；同时循环已经持有 `EventSink`、会话和检查点回调，提问的持久化与事件都在同一条路径上。

### 2.2 为什么同时保留模型驱动的 `ask_user` 工具

规则只能覆盖「可枚举的缺槽」，真实对话里的歧义（指代不明、范围不清）需要模型判断。工具调用是最自然的表达方式（与 Agent Framework 的审批工具、MCP 的 elicitation 请求同构），且复用同一套 broker/事件/恢复链路，不为第二条路径写第二套机制。

分层原则：**判定可以有两种来源（规则 / 模型），但暂停、持久化、事件、恢复只有一份实现**。

### 2.3 暂停与恢复

- **暂停**：`ElicitationBroker` 用 `TaskCompletionSource` 挂起（与现有 `ApprovalBroker` 同一范式），默认 300 秒超时，可配置。
- **超时**：清除待回答记录，发 `elicitation_cancelled`，本轮按「问题已提出」结束；用户可直接在下一条消息里回答。
- **客户端断开**：等待被取消，但 `StateBag` 里的 pending 记录保留，会话在 `finally` 中落盘；刷新后会话详情带回 `pendingElicitation`，回答走「无活等待者」分支。
- **回答回注**：
  - 预检路径：回答作为一条 **user 消息** 追加到会话历史（问题已先作为 assistant 消息写入），随后同一轮继续调用模型。
  - 工具路径：回答作为 **tool result** 回填，模型在同一轮继续。
  - 断流恢复：回答在回答接口里直接追加到会话历史，`/api/chat` 以空输入 + `resumeElicitationId` 续跑（历史已含问题与回答，不会重复提问）。

### 2.4 前端呈现

- SSE 新增 `elicitation_required` / `elicitation_answered` / `elicitation_cancelled`。
- 对话区底部渲染问题卡片：题干、选项按钮（单选/多选由 `allowFreeText` 与 options 决定）、自由输入框、倒计时、跳过。
- 回答后：预检路径补一条用户气泡；工具路径在卡片位置标注「已回答」并保留选项，最终回答继续流式输出。
- 刷新/重新打开会话：会话详情中的 `pendingElicitation` 直接还原卡片，回答后自动续跑。

### 2.5 Mock 模型下如何稳定触发

- **预检路径**：完全确定性，不需要模型配合。内置规则 `summarize-target` 对「帮我优化一下」这类「只有动作、没有对象」的短句命中；规则可在 `elicitation.rules` 覆盖。
- **工具路径**：`MockChatClient` 在消息包含「信息不全 / 先问我 / 澄清」且工具表里有 `ask_user` 时，固定发起 `ask_user` 调用；回答回填后走既有的「工具结果 → 最终回答」分支。
- 两条路径都不依赖真实模型，端到端可重复。

## 3. 配置与接口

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

- `rules` 为空时使用内置规则；非空时只使用配置规则（避免「内置规则悄悄生效」）。
- 关闭 `enabled` 后：不注册 `ask_user` 工具、不执行预检、`/api/chat` 忽略 `resumeElicitationId`。
- 接口：
  - `POST /api/sessions/{sessionId}/elicitations/{id}`：`{ answer, selected[], dismissed? }`
  - `POST /api/sessions/{sessionId}/elicitations/{id}/dismiss`
  - `POST /api/chat` 新增 `resumeElicitationId`
  - `GET /api/sessions/{sessionId}` 新增 `pendingElicitation`
  - `GET /api/meta` 新增 `elicitation: { enabled, preflight, tool, timeoutSeconds }`

## 4. 为什么不是「堆一个 if」

- 判定（`ElicitationDetector` / 模型工具）、传输（`IElicitationBroker` + SSE）、恢复（回答接口 + `resumeElicitationId`）、呈现（前端卡片）四层职责分离；
- 规则是数据（配置），不是散落在循环里的分支；
- 暂停复用既有审批范式，持久化复用既有 `StateBag` + 会话存储，不新增第二套会话状态；
- 关闭开关时所有入口同时失效，原有对话路径不受影响。

## 5. 参考链接

- Microsoft Agent Framework（工具审批 / `ToolApprovalRequestContent` / `RequestInfoEvent`）：
  https://github.com/microsoft/agent-framework
  https://learn.microsoft.com/agent-framework/agents/tools/tool-approval
- MCP Elicitation（`elicitation/create` + `requestedSchema` + accept/decline/cancel）：
  https://modelcontextprotocol.io/specification/2025-06-18/client/elicitation
- LangGraph `interrupt()` / `Command(resume=…)` / checkpointer：
  https://docs.langchain.com/oss/python/langgraph/interrupts
- OpenAI Responses / Assistants 的 `requires_action` + `submit_tool_outputs`（平台侧中断恢复语义）：
  https://platform.openai.com/docs/guides/function-calling
