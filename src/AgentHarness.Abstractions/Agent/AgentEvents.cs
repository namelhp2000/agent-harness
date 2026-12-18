using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Abstractions.Agent;

/// <summary>harness 事件：CLI、日志、遥测都通过这些事件观察运行过程。</summary>
public abstract record AgentEvent
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record RunStartedEvent(string AgentId, string? SessionId, int HistoryMessageCount) : AgentEvent;

/// <summary>
/// 每轮模型调用前发出。<see cref="ToolNames"/> 是本轮真正随请求下发的工具名（含技能系统工具与 MCP 工具），
/// 便于宿主/测试把「对话实际 tools 列表」与 /api/meta 的绑定结果做一致性比对。
/// </summary>
public sealed record ModelRequestEvent(
    int Iteration,
    int MessageCount,
    int ToolCount,
    IReadOnlyList<string>? ToolNames = null) : AgentEvent;

public sealed record TextDeltaEvent(string Delta) : AgentEvent;

/// <summary>思考过程增量（与正文分开推送）；是否下发到前端由 agent.showReasoning 决定。</summary>
public sealed record ReasoningDeltaEvent(string Delta) : AgentEvent;

public sealed record ToolCallStartedEvent(string CallId, string ToolName, string ArgumentsJson) : AgentEvent;

public sealed record ToolCallCompletedEvent(string CallId, string ToolName, bool IsError, string ResultPreview, TimeSpan Duration) : AgentEvent
{
    /// <summary>完整结果（已受 MaxToolResultChars 限制），供 Web / 审计展示。</summary>
    public string? ResultText { get; init; }
}

public sealed record ApprovalRequestedEvent(string CallId, string ToolName, string ArgumentsJson) : AgentEvent;

public sealed record ApprovalDecidedEvent(string ToolName, bool Approved) : AgentEvent;

/// <summary>
/// 运行需要用户补充信息（内置 ask_user / 规则前置）。宿主据此渲染问题卡片。
/// 题型、选项、必填、长度与默认值全部在 <see cref="Questions"/> 里，前端只靠契约即可渲染与校验。
/// 顶层单题属性是旧客户端的兼容视图，新代码以 Questions 为准。
/// </summary>
public sealed record UserInputRequestedEvent(
    string Id,
    string? Title,
    IReadOnlyList<ElicitationQuestion> Questions,
    int TimeoutSeconds,
    string Source) : AgentEvent
{
    public string? Reason { get; init; }

    /// <summary>发起提问的工具调用 ID（工具路径）。</summary>
    public string? CallId { get; init; }

    /// <summary>问题创建时间；刷新/重连后前端据此还原真实剩余时间。</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;

    public ElicitationQuestion? First => this.Questions.Count == 1 ? this.Questions[0] : null;

    public string Question => this.First?.Question ?? string.Empty;

    public IReadOnlyList<ElicitationOption> Options => this.First?.Options ?? [];

    public bool AllowFreeText => this.First?.AllowFreeText ?? false;

    public bool Multiple => this.First?.Multiple ?? false;

    public bool Required => this.First?.Required ?? true;

    public int MinSelections => this.First?.MinSelections ?? 0;

    public int? MaxSelections => this.First?.MaxSelections;

    public int? MinLength => this.First?.MinLength;

    public int? MaxLength => this.First?.MaxLength;

    public string? DefaultValue => this.First?.DefaultValue;

    public string? Placeholder => this.First?.Placeholder;

    public bool AllowOther => this.First?.AllowOther ?? false;

    public string? OtherLabel => this.First?.OtherLabel;
}

/// <summary>用户已回答/已确认；来源为 preflight/tool，前端据此决定是否补一条用户气泡。</summary>
public sealed record UserInputResolvedEvent(string Id, string Answer, string Source) : AgentEvent
{
    /// <summary>逐题答案（多题时按 QuestionId 对齐）。</summary>
    public IReadOnlyList<ElicitationAnswerItem> Answers { get; init; } = [];

    /// <summary>单题兼容视图：已选选项值。</summary>
    public IReadOnlyList<string>? Selected { get; init; }

    /// <summary>单题兼容视图：是否选择了「其他」。</summary>
    public bool OtherSelected { get; init; }

    /// <summary>单题兼容视图：「其他」里填写的内容。</summary>
    public string? OtherText { get; init; }
}

/// <summary>反问被取消（超时 / 跳过 / 会话中断）。</summary>
public sealed record UserInputCancelledEvent(string Id, string Reason) : AgentEvent;

public sealed record CompactionEvent(int RemovedMessages, int RemainingMessages) : AgentEvent;

/// <summary>运行中注入的用户/系统消息（对应 MessageInjectingChatClient）。</summary>
public sealed record MessageInjectedEvent(string Text, ChatRole Role = ChatRole.User) : AgentEvent;

public sealed record WarningEvent(string Message) : AgentEvent;

public sealed record RunCompletedEvent(string AgentId, string? SessionId, int Iterations, int ToolCalls, TimeSpan Duration, UsageDetails? Usage) : AgentEvent
{
    /// <summary>运行结束时会话历史的估算 token（与下一次请求的上下文规模接近）。</summary>
    public int ContextTokens { get; init; }

    /// <summary>压缩预算（token）；0 表示未配置预算。</summary>
    public int ContextBudget { get; init; }
}

/// <summary>事件接收器。</summary>
public interface IAgentEventSink
{
    void Emit(AgentEvent agentEvent);
}

/// <summary>空实现，便于在不关心事件时使用。</summary>
public sealed class NullAgentEventSink : IAgentEventSink
{
    public static NullAgentEventSink Instance { get; } = new();

    public void Emit(AgentEvent agentEvent)
    {
    }
}

/// <summary>委托式接收器。</summary>
public sealed class DelegateAgentEventSink : IAgentEventSink
{
    private readonly Action<AgentEvent> _handler;

    public DelegateAgentEventSink(Action<AgentEvent> handler) => this._handler = handler;

    public void Emit(AgentEvent agentEvent) => this._handler(agentEvent);
}

/// <summary>单次运行参数。</summary>
public sealed class AgentRunOptions
{
    public int? MaxIterations { get; set; }

    public int? MaxToolCalls { get; set; }

    public ChatOptions? ChatOptions { get; set; }

    public IAgentEventSink? EventSink { get; set; }

    public IToolApprovalPolicy? ApprovalPolicy { get; set; }

    /// <summary>
    /// 运行中消息注入：每轮模型调用前轮询一次，返回的消息会追加到本次上下文。
    /// Web 宿主用它实现“运行中插话”，脚本化测试也可以直接喂消息。
    /// </summary>
    public Func<IReadOnlyList<ChatMessage>>? MessageProvider { get; set; }

    /// <summary>每个模型/工具步骤后的持久化回调（对应 PerServiceCallChatHistoryPersisting）。</summary>
    public Func<AgentSession, CancellationToken, Task>? CheckpointAsync { get; set; }

    /// <summary>反问 / 澄清：前置规则判定与挂起等待（为空表示本轮不启用）。</summary>
    public ElicitationRunOptions? Elicitation { get; set; }

    public IAgentEventSink Events => this.EventSink ?? NullAgentEventSink.Instance;
}
