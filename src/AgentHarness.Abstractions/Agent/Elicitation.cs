namespace AgentHarness.Abstractions.Agent;

/// <summary>
/// 反问 / 澄清（elicitation）：当用户请求缺少必要信息时，运行时暂停当前轮次，
/// 把结构化问题推给前端，等用户回答后再继续。
///
/// 设计对应关系：
/// - MCP `elicitation/create`：问题 + 选项 + 是否允许自由输入；
/// - Microsoft Agent Framework 的审批：用同一个会话继续运行；
/// - LangGraph `interrupt()`：暂停与恢复必须有持久化状态（这里落在 AgentSession.StateBag）。
/// </summary>
public sealed record ElicitationOption(string Value, string? Label = null, string? Description = null);

/// <summary>一次反问请求。Id 由 broker 生成，前端与回答接口用它对应。</summary>
public sealed record ElicitationRequest(
    string Id,
    string Question,
    IReadOnlyList<ElicitationOption> Options,
    bool AllowFreeText = true,
    int TimeoutSeconds = 300)
{
    /// <summary>触发来源：preflight（规则前置闸门）或 tool（模型调用 ask_user）。</summary>
    public string Source { get; init; } = "preflight";

    /// <summary>命中的规则 ID 或工具名，用于日志与诊断。</summary>
    public string? Reason { get; init; }
}

/// <summary>用户回答。Selected 是选项值，Answer 是自由输入或被选中的文本。</summary>
public sealed record ElicitationAnswer(string Id, string Answer, IReadOnlyList<string>? Selected = null)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(this.Answer) && (this.Selected is null || this.Selected.Count == 0);
}

/// <summary>
/// 反问 broker：负责生成请求、挂起等待、把待回答状态写入会话（可持久化），
/// 并在回答/超时/取消时发出对应事件。Web 宿主实现为可查询的挂起表，CLI/测试可注入轻量实现。
/// </summary>
public interface IElicitationBroker
{
    /// <summary>该 broker 是否生效（关闭开关时为 false，运行时不提问）。</summary>
    bool Enabled { get; }

    /// <summary>
    /// 注册一个待回答请求：写入会话状态并发 <c>ElicitationRequestedEvent</c>。
    /// 调用方应在注册后立刻做一次会话检查点，保证进程异常时仍能恢复。
    /// </summary>
    ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink);

    /// <summary>
    /// 等待回答。超时返回 null（并发取消事件）；调用方取消时保留会话中的待回答记录，
    /// 以便刷新后用回答接口继续。
    /// </summary>
    ValueTask<ElicitationAnswer?> WaitAsync(ElicitationTicket ticket, CancellationToken cancellationToken = default);
}

/// <summary>一次挂起中的反问；由 broker 创建并跟踪生命周期。</summary>
public sealed class ElicitationTicket
{
    public ElicitationTicket(ElicitationRequest request, AgentSession session, IAgentEventSink sink)
    {
        this.Request = request;
        this.Session = session;
        this.Sink = sink;
    }

    public ElicitationRequest Request { get; }

    public AgentSession Session { get; }

    public IAgentEventSink Sink { get; }

    /// <summary>等待槽：先注册再等待，避免回答先于等待到达。</summary>
    public TaskCompletionSource<ElicitationAnswer?> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>会话状态袋中的待回答记录（可序列化，刷新/重启后可恢复卡片）。</summary>
public sealed record PendingElicitationState(
    string Id,
    string Question,
    IReadOnlyList<ElicitationOption> Options,
    bool AllowFreeText,
    int TimeoutSeconds,
    string Source,
    string? Reason,
    DateTimeOffset CreatedAt);

/// <summary>断流后已回答、等待续跑的记录。</summary>
public sealed record ElicitationResumeState(string Id, string Answer, DateTimeOffset At);

/// <summary>单次运行的反问开关与规则（由宿主按配置注入，便于 CLI/测试独立控制）。</summary>
public sealed class ElicitationRunOptions
{
    public IElicitationBroker? Broker { get; set; }

    /// <summary>是否在模型调用前用确定性规则做一次前置判定。</summary>
    public bool Preflight { get; set; } = true;

    /// <summary>前置判定规则；为空时使用内置规则。</summary>
    public IReadOnlyList<ElicitationRule> Rules { get; set; } = [];

    public int TimeoutSeconds { get; set; } = 300;

    public bool IsActive => this.Broker is { Enabled: true };
}

/// <summary>确定性判定规则：命中任一关键词，且缺少任一必备信息时触发。</summary>
public sealed record ElicitationRule(
    string Id,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> RequireAny,
    string Question,
    IReadOnlyList<string> Options,
    bool AllowFreeText = true,
    int? MaxLength = null);
