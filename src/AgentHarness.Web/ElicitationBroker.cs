using System.Diagnostics;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Core.Diagnostics;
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
    private readonly IHarnessLogger? _logger;
    private bool _enabled;

    public ElicitationBroker(bool enabled, IHarnessLogger? logger = null)
    {
        this._enabled = enabled;
        this._logger = logger;
    }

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
        PendingElicitationState state = request.ToState(DateTimeOffset.UtcNow);

        // 同一会话串行运行，同一时刻只应有一个待回答记录；出现覆盖说明有并行提问，记日志便于定位。
        if (session.StateBag.GetValue<PendingElicitationState>(PendingStateKey) is { } previous)
        {
            this._logger?.Warn(
                "elicitation",
                $"同一会话出现并发提问，覆盖旧记录：session={session.SessionId} old={previous.Id} new={request.Id}");
        }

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
            request.Source)
        {
            Reason = request.Reason,
            Multiple = request.Multiple,
            Required = request.Required,
            MinSelections = request.MinSelections,
            MaxSelections = request.MaxSelections,
            MinLength = request.MinLength,
            MaxLength = request.MaxLength,
            DefaultValue = request.DefaultValue,
            Placeholder = request.Placeholder,
            AllowOther = request.AllowOther,
            OtherLabel = request.OtherLabel,
        });

        this._logger?.Info(
            "elicitation",
            $"begin id={request.Id} session={session.SessionId} source={request.Source} reason={request.Reason ?? "-"} " +
            $"options={request.Options.Count} multiple={request.Multiple} required={request.Required} " +
            $"other={request.AllowOther} timeout={Math.Clamp(request.TimeoutSeconds, 5, 3600)}s");

        return ticket;
    }

    public async ValueTask<ElicitationAnswer?> WaitAsync(
        ElicitationTicket ticket,
        CancellationToken cancellationToken = default)
    {
        string id = ticket.Request.Id;
        int timeoutSeconds = Math.Clamp(ticket.Request.TimeoutSeconds, 5, 3600);
        long started = Stopwatch.GetTimestamp();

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
                this._logger?.Info(
                    "elicitation",
                    $"dismissed id={id} session={ticket.Session.SessionId} elapsed={Elapsed(started)}");
                return null;
            }

            // 事件里的 answer 与写回模型上下文的文本保持一致，避免前端/日志/模型看到三种说法。
            string composed = ElicitationValidation.ComposeAnswerText(ticket.Request, answer);
            ticket.Sink.Emit(new ElicitationAnsweredEvent(id, composed, ticket.Request.Source)
            {
                Selected = answer.Selected,
                OtherSelected = answer.OtherSelected,
                OtherText = answer.OtherText,
            });
            this._logger?.Info(
                "elicitation",
                $"answered id={id} session={ticket.Session.SessionId} source={ticket.Request.Source} " +
                $"selected={answer.Selected?.Count ?? 0} other={answer.OtherSelected} " +
                $"chars={composed.Length} elapsed={Elapsed(started)}");
            return answer;
        }
        catch (TimeoutException)
        {
            this.Remove(id);
            ticket.Session.StateBag.Remove(PendingStateKey);
            ticket.Sink.Emit(new ElicitationCancelledEvent(id, "timeout"));
            this._logger?.Warn(
                "elicitation",
                $"timeout id={id} session={ticket.Session.SessionId} source={ticket.Request.Source} " +
                $"after={timeoutSeconds}s");
            return null;
        }
        catch (OperationCanceledException)
        {
            // 客户端断开：只移除内存等待槽，保留 StateBag 中的 pending，
            // 刷新后回答接口会把回答追加进历史并让 /api/chat 续跑。
            this.Remove(id);
            this._logger?.Info(
                "elicitation",
                $"detached id={id} session={ticket.Session.SessionId} elapsed={Elapsed(started)}（保留 pending 供恢复）");
            throw;
        }
    }

    /// <summary>回答一个仍在本进程等待的请求；返回是否命中活等待者。</summary>
    public bool TryAnswer(string id, ElicitationAnswer answer)
    {
        PendingElicitation? pending = this.Remove(id);
        if (pending is null)
        {
            return false;
        }

        // 同步清除持久化状态：并发/重复提交时第二次请求会走「无活等待者」分支并拿到 409，
        // 而不是再写一条回答并制造第二次续跑。
        pending.Ticket.Session.StateBag.Remove(PendingStateKey);
        return pending.Ticket.Completion.TrySetResult(answer);
    }

    /// <summary>跳过问题（按未回答处理）。</summary>
    public bool TryDismiss(string id)
    {
        PendingElicitation? pending = this.Remove(id);
        if (pending is null)
        {
            return false;
        }

        pending.Ticket.Session.StateBag.Remove(PendingStateKey);
        return pending.Ticket.Completion.TrySetResult(null);
    }

    private static string Elapsed(long started)
        => $"{Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds)}ms";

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
