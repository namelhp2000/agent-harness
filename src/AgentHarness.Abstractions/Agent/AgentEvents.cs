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
    IReadOnlyList<string>? ToolNames = null) : AgentEvent
{
    /// <summary>本次请求的估算 token 总量（消息 + 指令 + 工具 schema）。</summary>
    public int EstimatedTokens { get; init; }

    /// <summary>本次请求生效的上下文预算；0 表示未启用预算。</summary>
    public int ContextBudget { get; init; }

    /// <summary>消息部分估算 token。</summary>
    public int MessageTokens { get; init; }

    /// <summary>系统指令估算 token。</summary>
    public int InstructionsTokens { get; init; }

    /// <summary>工具描述与 schema 估算 token。</summary>
    public int ToolTokens { get; init; }

    /// <summary>第几次实际模型请求（溢出恢复/收尾调用会递增）。</summary>
    public int Attempt { get; init; } = 1;

    /// <summary>是否为达到迭代上限后追加的「不调用工具」收尾请求。</summary>
    public bool GraceCall { get; init; }
}

public sealed record TextDeltaEvent(string Delta) : AgentEvent;

/// <summary>思考过程增量（与正文分开推送）；是否下发到前端由 agent.showReasoning 决定。</summary>
public sealed record ReasoningDeltaEvent(string Delta) : AgentEvent;

public sealed record ToolCallStartedEvent(string CallId, string ToolName, string ArgumentsJson) : AgentEvent;

public sealed record ToolCallCompletedEvent(string CallId, string ToolName, bool IsError, string ResultPreview, TimeSpan Duration) : AgentEvent
{
    /// <summary>完整结果（已受 MaxToolResultChars 限制），供 Web / 审计展示。</summary>
    public string? ResultText { get; init; }

    /// <summary>
    /// 结构化结果状态。与 <see cref="IsError"/> 同时存在是为了兼容旧消费者：
    /// 新代码按状态分支，旧代码继续只看 IsError。
    /// </summary>
    public ToolCallStatus Status { get; init; } = ToolCallStatus.Succeeded;

    /// <summary>稳定错误码（见 <see cref="ToolErrorCodes"/>）；成功为 OK 或 null。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>实际尝试次数（含重试）。</summary>
    public int Attempts { get; init; } = 1;

    /// <summary>结果是否被截断。</summary>
    public bool Truncated { get; init; }

    /// <summary>截断前的结果字符数。</summary>
    public int ResultChars { get; init; }

    /// <summary>截断后模型实际看到的字符数（未截断时等于 <see cref="ResultChars"/>）。</summary>
    public int KeptChars { get; init; }

    /// <summary>截断原因：spill / result_limit / tool_capture / compaction；未截断为 null。</summary>
    public string? TruncationReason { get; init; }

    /// <summary>超长结果落盘引用标识（未落盘为 null），供前端/模型按标识回读。</summary>
    public string? SpillId { get; init; }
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

public sealed record CompactionEvent(int RemovedMessages, int RemainingMessages) : AgentEvent
{
    /// <summary>触发原因：run_end（运行结束）/ context_budget（运行中预算）/ manual。</summary>
    public string? Reason { get; init; }

    /// <summary>压缩前估算 token。</summary>
    public int BeforeTokens { get; init; }

    /// <summary>压缩后估算 token。</summary>
    public int AfterTokens { get; init; }

    /// <summary>本次压缩的目标 token 上限（不高于配置预算），用于解释“压缩到多少”。</summary>
    public int TargetTokens { get; init; }

    /// <summary>是否为超限恢复触发的强制压缩（目标为预算的一半）。</summary>
    public bool Forced { get; init; }
}

/// <summary>
/// 工具执行前持久化失败：本轮不再执行任何工具，直接以可识别终态结束。
/// 宿主据此返回 <c>session_persistence_failed</c>，旧消费者仍可按普通警告处理。
/// </summary>
public sealed record SessionPersistenceFailedEvent(
    string AgentId,
    string? SessionId,
    string Message,
    string Operation,
    int PendingToolCalls) : AgentEvent;

/// <summary>
/// 系统提示组装指标：稳定前缀（缓存友好）+ 动态上下文分离。
/// 只用于观测，不改变模型请求；<see cref="PrefixChanged"/> 为true 表示本轮前缀相对上一次运行变化。
/// </summary>
public sealed record SystemPromptEvent(
    string PrefixHash,
    bool PrefixChanged,
    int StableChars,
    int DynamicChars,
    IReadOnlyList<string> DynamicSections) : AgentEvent;

/// <summary>运行中注入的用户/系统消息（对应 MessageInjectingChatClient）。</summary>
public sealed record MessageInjectedEvent(string Text, ChatRole Role = ChatRole.User) : AgentEvent;

public sealed record WarningEvent(string Message) : AgentEvent;

public sealed record RunCompletedEvent(string AgentId, string? SessionId, int Iterations, int ToolCalls, TimeSpan Duration, UsageDetails? Usage) : AgentEvent
{
    /// <summary>运行结束时会话历史的估算 token（与下一次请求的上下文规模接近）。</summary>
    public int ContextTokens { get; init; }

    /// <summary>压缩预算（token）；0 表示未配置预算。</summary>
    public int ContextBudget { get; init; }

    /// <summary>是否因运行级时间预算（<see cref="AgentRunOptions.MaxDuration"/>）被提前结束。</summary>
    public bool TimedOut { get; init; }

    /// <summary>各工具状态计数（仅统计失败态之后仍为 0 的项省略），用于运行统计与回归比对。</summary>
    public IReadOnlyDictionary<string, int> ToolStatusCounts { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>本运行是否发生过「模型报告上下文超限 → 压缩 → 重试」的恢复。</summary>
    public bool OverflowRecovered { get; init; }

    /// <summary>本运行实际发生的压缩次数（运行中/结束/超限恢复）。</summary>
    public int Compactions { get; init; }

    /// <summary>
    /// 运行结束原因（见 <see cref="RunTerminationReasons"/>）。
    /// 旧消费者可忽略；新 UI 用它在同一条终态里区分取消/超时/持久化失败。
    /// </summary>
    public string TerminationReason { get; init; } = RunTerminationReasons.Completed;

    /// <summary>运行是否成功（取消或持久化失败为 false）。</summary>
    public bool Succeeded { get; init; } = true;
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

    /// <summary>
    /// 单轮运行的墙钟预算；超时后本轮以「已超时」正常收尾（已产生的工具结果与会话检查点保留），
    /// 而不是把取消异常抛给宿主。为空或 &lt;= 0 表示不限制。
    /// </summary>
    public TimeSpan? MaxDuration { get; set; }

    /// <summary>
    /// 工具执行前是否强制持久化助手消息（含 tool_calls）。默认开启：
    /// 落盘失败时本轮不执行任何工具，并以 <c>session_persistence_failed</c> 结束。
    /// </summary>
    public bool RequirePersistenceBeforeToolExecution { get; set; } = true;

    public IAgentEventSink Events => this.EventSink ?? NullAgentEventSink.Instance;
}
