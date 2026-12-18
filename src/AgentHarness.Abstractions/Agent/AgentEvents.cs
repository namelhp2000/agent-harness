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
/// 运行需要用户补充信息（反问 / 澄清）。宿主据此渲染问题卡片。
/// 题面之外的约束（多选/必填/长度/默认值）全部在事件里，前端只靠契约即可渲染与校验。
/// </summary>
public sealed record ElicitationRequestedEvent(
    string Id,
    string Question,
    IReadOnlyList<ElicitationOption> Options,
    bool AllowFreeText,
    int TimeoutSeconds,
    string Source) : AgentEvent
{
    public string? Reason { get; init; }

    public bool Multiple { get; init; }

    public bool Required { get; init; } = true;

    public int MinSelections { get; init; }

    public int? MaxSelections { get; init; }

    public int? MinLength { get; init; }

    public int? MaxLength { get; init; }

    public string? DefaultValue { get; init; }

    public string? Placeholder { get; init; }

    /// <summary>是否提供「其他」选项（选中后必须填写内容）。</summary>
    public bool AllowOther { get; init; }

    /// <summary>「其他」的展示名，缺省为「其他」。</summary>
    public string? OtherLabel { get; init; }
}

/// <summary>用户已回答；来源为 preflight/tool，前端据此决定是否补一条用户气泡。</summary>
public sealed record ElicitationAnsweredEvent(string Id, string Answer, string Source) : AgentEvent
{
    /// <summary>已选选项值；单选/多选回答回显用。</summary>
    public IReadOnlyList<string>? Selected { get; init; }

    /// <summary>是否选择了「其他」。</summary>
    public bool OtherSelected { get; init; }

    /// <summary>「其他」里填写的内容。</summary>
    public string? OtherText { get; init; }
}

/// <summary>反问被取消（超时 / 跳过 / 会话中断）。</summary>
public sealed record ElicitationCancelledEvent(string Id, string Reason) : AgentEvent;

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
