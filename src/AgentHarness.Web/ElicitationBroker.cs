using AgentHarness.Abstractions.Agent;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>挂起中的反问：一张等待回答的问题卡片。</summary>
public sealed class PendingElicitation
{
    public PendingElicitation(ElicitationTicket ticket, string? ownerUserId)
    {
        this.Ticket = ticket;
        this.OwnerUserId = ownerUserId;
        this.CreatedAt = DateTimeOffset.UtcNow;
    }

    public ElicitationTicket Ticket { get; }

    public string Id => this.Ticket.Request.Id;

    public string SessionId => this.Ticket.Session.SessionId;

    public string? OwnerUserId { get; }

    public DateTimeOffset CreatedAt { get; }
}

/// <summary>
/// Web 反问 broker：把「问题」挂起等待前端回答，与 ApprovalBroker 同一范式
/// （先注册等待槽、再等待，避免回答与注册的竞态）。
///
/// 持久化策略：
/// - 注册时把 <see cref="PendingElicitationState"/> 写入会话 StateBag，宿主检查点/结束时落盘；
/// - 超时/回答后清除；
/// - 客户端断开（取消等待）时保留记录，刷新后可由会话详情还原卡片并续跑。
/// </summary>
public sealed class ElicitationBroker : IElicitationBroker
{
    public const string PendingStateKey = "elicitation.pending";
    public const string ResumeStateKey = "elicitation.resume";

    private readonly object _gate = new();
    private readonly Dictionary<string, PendingElicitation> _pending = new(StringComparer.Ordinal);
    private bool _enabled;

    public ElicitationBroker(bool enabled) => this._enabled = enabled;

    public bool Enabled => this._enabled;

    /// <summary>配置热重载后同步开关；已挂起的问题仍按自身超时处理。</summary>
    public void UpdateConfig(HarnessConfig config) => this._enabled = config.Elicitation.Enabled;

    public IReadOnlyList<PendingElicitation> ListPending()
    {
        lock (this._gate)
        {
            return this._pending.Values.OrderBy(item => item.CreatedAt).ToList();
        }
    }

    public bool TryGetPending(string id, out PendingElicitation? pending)
    {
        lock (this._gate)
        {
            return this._pending.TryGetValue(id, out pending);
        }
    }

    public ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink)
    {
        var ticket = new ElicitationTicket(request, session, sink);
        var state = new PendingElicitationState(
            request.Id,
            request.Question,
            request.Options,
            request.AllowFreeText,
            request.TimeoutSeconds,
            request.Source,
            request.Reason,
            DateTimeOffset.UtcNow);

        // 先写状态、再注册等待槽、最后发事件：前端拿到卡片时状态一定可持久化。
        session.StateBag.SetValue(PendingStateKey, state);
        lock (this._gate)
        {
            this._pending[request.Id] = new PendingElicitation(ticket, session.StateBag.GetValue<string>("web_owner"));
        }

        sink.Emit(new ElicitationRequestedEvent(
            request.Id,
            request.Question,
            request.Options,
            request.AllowFreeText,
            Math.Clamp(request.TimeoutSeconds, 5, 3600),
            request.Source));

        return ticket;
    }

    public async ValueTask<ElicitationAnswer?> WaitAsync(
        ElicitationTicket ticket,
        CancellationToken cancellationToken = default)
    {
        string id = ticket.Request.Id;
        int timeoutSeconds = Math.Clamp(ticket.Request.TimeoutSeconds, 5, 3600);

        try
        {
            ElicitationAnswer? answer = await ticket.Completion.Task
                .WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), cancellationToken)
                .ConfigureAwait(false);

            this.Remove(id);
            ticket.Session.StateBag.Remove(PendingStateKey);
            if (answer is null)
            {
                ticket.Sink.Emit(new ElicitationCancelledEvent(id, "dismissed"));
                return null;
            }

            ticket.Sink.Emit(new ElicitationAnsweredEvent(id, answer.Answer, ticket.Request.Source));
            return answer;
        }
        catch (TimeoutException)
        {
            this.Remove(id);
            ticket.Session.StateBag.Remove(PendingStateKey);
            ticket.Sink.Emit(new ElicitationCancelledEvent(id, "timeout"));
            return null;
        }
        catch (OperationCanceledException)
        {
            // 客户端断开：只移除内存等待槽，保留 StateBag 中的 pending，
            // 刷新后回答接口会把回答追加进历史并让 /api/chat 续跑。
            this.Remove(id);
            throw;
        }
    }

    /// <summary>回答一个仍在本进程等待的请求；返回是否命中活等待者。</summary>
    public bool TryAnswer(string id, ElicitationAnswer answer)
    {
        PendingElicitation? pending = this.Remove(id);
        return pending?.Ticket.Completion.TrySetResult(answer) == true;
    }

    /// <summary>跳过问题（按未回答处理）。</summary>
    public bool TryDismiss(string id)
    {
        PendingElicitation? pending = this.Remove(id);
        return pending?.Ticket.Completion.TrySetResult(null) == true;
    }

    private PendingElicitation? Remove(string id)
    {
        lock (this._gate)
        {
            if (this._pending.Remove(id, out PendingElicitation? pending))
            {
                return pending;
            }

            return null;
        }
    }
}
