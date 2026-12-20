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
/// - 回答/超时/跳过时清除 pending，并把问答审计记录写入 <see cref="LogStateKey"/>；
/// - 客户端断开（取消等待）时保留记录，刷新后可由会话详情还原卡片并续跑。
/// </summary>
public sealed class ElicitationBroker : IElicitationBroker
{
    public const string PendingStateKey = "elicitation.pending";
    public const string ResumeStateKey = "elicitation.resume";

    /// <summary>问答审计记录（问题 + 结构化答案 + 写回模型的文本），最多保留 20 条。</summary>
    public const string LogStateKey = "userinput.log";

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
        IReadOnlyList<ElicitationQuestion> questions = request.EffectiveQuestions();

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

        sink.Emit(new UserInputRequestedEvent(
            request.Id,
            request.Title,
            questions,
            Math.Clamp(request.TimeoutSeconds, 5, 3600),
            request.Source)
        {
            Reason = request.Reason,
            CallId = request.CallId,
            CreatedAt = state.CreatedAt,
        });

        this._logger?.Info(
            "elicitation",
            $"begin id={request.Id} session={session.SessionId} source={request.Source} reason={request.Reason ?? "-"} " +
            $"questions={questions.Count} types={string.Join(",", questions.Select(question => question.Type))} " +
            $"timeout={Math.Clamp(request.TimeoutSeconds, 5, 3600)}s");

        return ticket;
    }

    public async ValueTask<ElicitationAnswer?> WaitAsync(
        ElicitationTicket ticket,
        CancellationToken cancellationToken = default)
    {
        string id = ticket.Request.Id;
        int timeoutSeconds = Math.Clamp(ticket.Request.TimeoutSeconds, 5, 3600);
        long started = Stopwatch.GetTimestamp();

        ElicitationAnswer? answer;
        try
        {
            answer = await ticket.Completion.Task
                .WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException) when (ticket.Completion.Task.IsCompletedSuccessfully)
        {
            // 回答与超时同时到达：以已经写入等待槽的回答为准，避免“HTTP 说成功、运行却按超时结束”。
            answer = ticket.Completion.Task.Result;
        }
        catch (TimeoutException)
        {
            // 先原子地摘掉等待槽，再清理状态：保证并发回答不会拿到一个已经结束的 ticket。
            this.Remove(id);
            ticket.Session.StateBag.Remove(PendingStateKey);
            ticket.Sink.Emit(new UserInputCancelledEvent(id, "timeout"));
            this.Record(ticket, "timeout", string.Empty, []);
            this._logger?.Warn(
                "elicitation",
                $"timeout id={id} session={ticket.Session.SessionId} source={ticket.Request.Source} " +
                $"after={timeoutSeconds}s");
            return null;
        }
        catch (OperationCanceledException) when (ticket.Completion.Task.IsCompletedSuccessfully)
        {
            // 客户端断开与回答竞态：回答已到达就照常写回历史，后续模型调用会因取消而自然结束。
            answer = ticket.Completion.Task.Result;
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

        this.Remove(id);
        ticket.Session.StateBag.Remove(PendingStateKey);
        if (answer is null)
        {
            ticket.Sink.Emit(new UserInputCancelledEvent(id, "dismissed"));
            this.Record(ticket, "dismissed", string.Empty, []);
            this._logger?.Info(
                "elicitation",
                $"dismissed id={id} session={ticket.Session.SessionId} elapsed={Elapsed(started)}");
            return null;
        }

        // 事件里的 answer 与写回模型上下文的文本保持一致，避免前端/日志/模型看到三种说法。
        string composed = ElicitationValidation.ComposeAnswerText(ticket.Request, answer);
        IReadOnlyList<ElicitationAnswerItem> answers = ElicitationValidation.ResolveItems(ticket.Request, answer);
        ticket.Sink.Emit(new UserInputResolvedEvent(id, composed, ticket.Request.Source)
        {
            Answers = answers,
            Selected = answer.Selected,
            OtherSelected = answer.OtherSelected,
            OtherText = answer.OtherText,
        });
        this.Record(ticket, "answered", composed, answers);
        this._logger?.Info(
            "elicitation",
            $"answered id={id} session={ticket.Session.SessionId} source={ticket.Request.Source} " +
            $"items={answers.Count} chars={composed.Length} elapsed={Elapsed(started)}");
        return answer;
    }

    /// <summary>
    /// 运行在进入 WaitAsync 之前被取消时清理等待槽：问题仍保留在会话状态中，回答接口会走 resume。
    /// 重复调用（WaitAsync 已自行摘除）是安全的。
    /// </summary>
    public void Cancel(ElicitationTicket ticket) => this.Remove(ticket.Request.Id);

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

    /// <summary>丢弃指定请求（运行已终止时清理遗留槽位，不触发续跑）。</summary>
    public void Drop(string id) => this.Remove(id);

    /// <summary>跳过问题（按未回答处理）。</summary>
    public bool TryDismiss(string id)
    {
        PendingElicitation? pending = this.Remove(id);
        if (pending is null)
        {
            return false;
        }

        pending.Ticket.Session.StateBag.Remove(PendingStateKey);
        pending.Ticket.Dismissed = true;
        return pending.Ticket.Completion.TrySetResult(null);
    }

    /// <summary>把问答审计记录写入会话状态（随会话持久化，刷新/重启后可诊断）。</summary>
    public static void AppendLog(AgentSession session, ElicitationLogEntry entry)
    {
        List<ElicitationLogEntry> log = session.StateBag.GetValue<List<ElicitationLogEntry>>(LogStateKey) ?? [];
        log.Add(entry);
        if (log.Count > 20)
        {
            log.RemoveRange(0, log.Count - 20);
        }

        session.StateBag.SetValue(LogStateKey, log);
    }

    private void Record(
        ElicitationTicket ticket,
        string status,
        string composed,
        IReadOnlyList<ElicitationAnswerItem> answers)
    {
        AppendLog(ticket.Session, new ElicitationLogEntry(
            ticket.Request.Id,
            ticket.Request.Source,
            status,
            DateTimeOffset.UtcNow,
            ticket.Request.Title,
            ticket.Request.EffectiveQuestions(),
            answers,
            composed)
        {
            Anchor = ticket.Session.ChatHistory.Count,
        });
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
