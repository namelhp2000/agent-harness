using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Web;

/// <summary>持久化的单轮运行统计；Anchor 为运行结束时的会话历史条数，用于插回时间线。</summary>
public sealed record RunStatsRecord(
    int Anchor,
    int Iterations,
    int ToolCalls,
    double DurationMs,
    long InputTokens,
    long OutputTokens,
    string Status,
    string? Error,
    DateTimeOffset At,
    int ContextTokens = 0,
    int ContextBudget = 0,
    string? TerminationReason = null);

/// <summary>持久化的工具调用元数据：历史恢复时补回类别、耗时与状态。</summary>
public sealed record ToolMetaRecord(string? Category, double? DurationMs, string Status);

/// <summary>
/// 运行期事件采集器：只观察事件，不改变 SSE 输出。
/// 采集迭代数、工具数/耗时/状态、usage 与总耗时，运行结束后写入会话 StateBag。
/// </summary>
public sealed class ChatRunRecorder : IAgentEventSink
{
    private readonly Func<string, string> _categoryResolver;
    private readonly Dictionary<string, ToolMetaRecord> _tools = new(StringComparer.Ordinal);
    private readonly System.Diagnostics.Stopwatch _watch = new();

    public ChatRunRecorder(Func<string, string> categoryResolver) => this._categoryResolver = categoryResolver;

    public int Iterations { get; private set; }

    public int ToolCalls { get; private set; }

    public double DurationMs { get; private set; }

    public UsageDetails? Usage { get; private set; }

    /// <summary>运行结束时的会话上下文估算 token 与预算（用于前端占用展示）。</summary>
    public int ContextTokens { get; private set; }

    public int ContextBudget { get; private set; }

    /// <summary>运行结束原因（RunCompletedEvent 携带；取消时由宿主补写）。</summary>
    public string? TerminationReason { get; private set; }

    public IReadOnlyDictionary<string, ToolMetaRecord> Tools => this._tools;

    public void Emit(AgentEvent agentEvent)
    {
        switch (agentEvent)
        {
            case RunStartedEvent:
                if (!this._watch.IsRunning) this._watch.Start();
                break;

            case ModelRequestEvent modelRequest:
                this.Iterations = Math.Max(this.Iterations, modelRequest.Iteration);
                break;

            case ToolCallStartedEvent started:
                this._tools[started.CallId] = new ToolMetaRecord(
                    this._categoryResolver(started.ToolName), null, "running");
                break;

            case ToolCallCompletedEvent completed:
                // 统一契约：拒绝/超时/参数错误都由 Status 表达，不再靠 ApprovalDecided 事件合成记录。
                this._tools[completed.CallId] = new ToolMetaRecord(
                    this._categoryResolver(completed.ToolName),
                    Math.Round(completed.Duration.TotalMilliseconds, 1),
                    completed.Status == ToolCallStatus.Denied
                        ? "denied"
                        : completed.IsError ? "error" : "done");
                break;

            case ApprovalRequestedEvent:
                break;

            case ApprovalDecidedEvent:
                break;

            case RunCompletedEvent run:
                this.Iterations = Math.Max(this.Iterations, run.Iterations);
                this.ToolCalls = Math.Max(this.ToolCalls, run.ToolCalls);
                this.DurationMs = Math.Round(run.Duration.TotalMilliseconds, 1);
                this.Usage = run.Usage;
                this.ContextTokens = run.ContextTokens;
                this.ContextBudget = run.ContextBudget;
                this.TerminationReason = run.TerminationReason;
                this._watch.Stop();
                break;
        }
    }

    /// <summary>收尾：固定状态，把仍在运行的调用标记为取消/失败，并补齐统计兜底值。</summary>
    public void Finish(string status, string? error)
    {
        this._watch.Stop();
        if (this.DurationMs <= 0)
        {
            this.DurationMs = Math.Round(this._watch.Elapsed.TotalMilliseconds, 1);
        }

        this.ToolCalls = Math.Max(this.ToolCalls, this._tools.Count);
        string fallback = status == "cancelled" ? "cancelled" : "error";
        foreach (string callId in this._tools.Where(pair => pair.Value.Status == "running").Select(pair => pair.Key).ToList())
        {
            ToolMetaRecord meta = this._tools[callId];
            this._tools[callId] = meta with { Status = fallback };
        }

        this.Error = string.IsNullOrWhiteSpace(error)
            ? null
            : error.Length <= 500 ? error : error[..500] + "…";
    }

    public string? Error { get; private set; }

    /// <summary>取消路径由宿主补写终止原因（RunCompletedEvent 不会在取消时发出）。</summary>
    public void SetTerminationReason(string? reason) => this.TerminationReason = reason;
}

/// <summary>运行统计与工具元数据的会话级持久化（StateBag，随会话一起序列化）。</summary>
public static class ChatRunStore
{
    private const string RunsKey = "web_runs";
    private const string ToolsKey = "web_tool_meta";
    private const int MaxRuns = 50;
    private const int MaxTools = 200;

    public static void Persist(AgentSession session, ChatRunRecorder recorder, string status, string? error)
    {
        recorder.Finish(status, error);

        int anchor = session.ChatHistory.Count;
        List<RunStatsRecord> runs = session.StateBag.GetValue<List<RunStatsRecord>>(RunsKey) ?? [];
        runs.Add(new RunStatsRecord(
            anchor,
            recorder.Iterations,
            recorder.ToolCalls,
            recorder.DurationMs,
            recorder.Usage?.InputTokens ?? 0,
            recorder.Usage?.OutputTokens ?? 0,
            status,
            recorder.Error,
            DateTimeOffset.UtcNow,
            recorder.ContextTokens,
            recorder.ContextBudget,
            recorder.TerminationReason));
        if (runs.Count > MaxRuns)
        {
            runs.RemoveRange(0, runs.Count - MaxRuns);
        }

        session.StateBag.SetValue(RunsKey, runs);

        Dictionary<string, ToolMetaRecord> tools =
            session.StateBag.GetValue<Dictionary<string, ToolMetaRecord>>(ToolsKey) ??
            new Dictionary<string, ToolMetaRecord>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ToolMetaRecord> pair in recorder.Tools)
        {
            tools[pair.Key] = pair.Value;
        }

        while (tools.Count > MaxTools)
        {
            tools.Remove(tools.Keys.First());
        }

        session.StateBag.SetValue(ToolsKey, tools);
    }

    public static IReadOnlyList<RunStatsRecord> GetRuns(AgentSession session)
        => session.StateBag.GetValue<List<RunStatsRecord>>(RunsKey) ?? [];

    /// <summary>
    /// 消息级重放（历史截断到 <paramref name="historyCount"/>）后，丢弃锚点落在被删除区间里的运行统计，
    /// 否则旧轮次的迭代/耗时卡片会挂到新的历史末尾，看起来像本轮数据。
    /// </summary>
    public static void TrimAfter(AgentSession session, int historyCount)
    {
        List<RunStatsRecord> runs = session.StateBag.GetValue<List<RunStatsRecord>>(RunsKey) ?? [];
        if (runs.RemoveAll(run => run.Anchor > historyCount) > 0)
        {
            session.StateBag.SetValue(RunsKey, runs);
        }
    }

    public static IReadOnlyDictionary<string, ToolMetaRecord> GetToolMeta(AgentSession session)
        => session.StateBag.GetValue<Dictionary<string, ToolMetaRecord>>(ToolsKey) ??
           new Dictionary<string, ToolMetaRecord>(StringComparer.Ordinal);
}
