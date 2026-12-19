using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Text;

namespace AgentHarness.Web;

/// <summary>
/// 把运行期工具/审批事件转成会话事件草稿并入队；不改变 SSE 输出，仅用于事件溯源与审计。
/// 事件在会话下次保存时统一落库（保证同会话序号单调）。
/// </summary>
public sealed class SessionEventSink : IAgentEventSink
{
    private readonly Action<SessionEventDraft> _enqueue;
    private readonly Func<string, string> _categoryResolver;

    public SessionEventSink(Action<SessionEventDraft> enqueue, Func<string, string> categoryResolver)
    {
        this._enqueue = enqueue;
        this._categoryResolver = categoryResolver;
    }

    public void Emit(AgentEvent agentEvent)
    {
        switch (agentEvent)
        {
            case ToolCallStartedEvent started:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.ToolCall,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["callId"] = started.CallId,
                        ["name"] = started.ToolName,
                        ["category"] = this._categoryResolver(started.ToolName),
                        ["arguments"] = Truncate(started.ArgumentsJson, 4000),
                    })));
                break;

            case ToolCallCompletedEvent completed:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.ToolResult,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["callId"] = completed.CallId,
                        ["name"] = completed.ToolName,
                        ["status"] = completed.Status.ToString().ToLowerInvariant(),
                        ["isError"] = completed.IsError,
                        ["errorCode"] = completed.ErrorCode,
                        ["durationMs"] = Math.Round(completed.Duration.TotalMilliseconds, 1),
                        ["attempts"] = completed.Attempts,
                        ["truncated"] = completed.Truncated,
                        ["resultChars"] = completed.ResultChars,
                        ["keptChars"] = completed.KeptChars,
                        ["truncationReason"] = completed.TruncationReason,
                        ["spillId"] = completed.SpillId,
                        ["preview"] = Truncate(completed.ResultPreview, 2000),
                    })));
                break;

            case ApprovalRequestedEvent requested:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.Approval,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["callId"] = requested.CallId,
                        ["name"] = requested.ToolName,
                        ["decision"] = "requested",
                    })));
                break;

            case ApprovalDecidedEvent decided:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.Approval,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["name"] = decided.ToolName,
                        ["decision"] = decided.Approved ? "approved" : "denied",
                    })));
                break;

            case CompactionEvent compaction:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.Compaction,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["removed"] = compaction.RemovedMessages,
                        ["remaining"] = compaction.RemainingMessages,
                        ["reason"] = compaction.Reason,
                        ["beforeTokens"] = compaction.BeforeTokens,
                        ["afterTokens"] = compaction.AfterTokens,
                        ["targetTokens"] = compaction.TargetTokens,
                        ["forced"] = compaction.Forced,
                    })));
                break;

            case RunCompletedEvent run:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.RunCompleted,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["iterations"] = run.Iterations,
                        ["toolCalls"] = run.ToolCalls,
                        ["durationMs"] = Math.Round(run.Duration.TotalMilliseconds, 1),
                        ["timedOut"] = run.TimedOut,
                        ["contextTokens"] = run.ContextTokens,
                        ["contextBudget"] = run.ContextBudget,
                        ["overflowRecovered"] = run.OverflowRecovered,
                        ["compactions"] = run.Compactions,
                        ["terminationReason"] = run.TerminationReason,
                        ["succeeded"] = run.Succeeded,
                    })));
                break;

            case SystemPromptEvent prompt:
                this._enqueue(new SessionEventDraft(
                    SessionEventTypes.SystemPrompt,
                    Serialize(new Dictionary<string, object?>
                    {
                        ["prefixHash"] = prompt.PrefixHash,
                        ["prefixChanged"] = prompt.PrefixChanged,
                        ["stableChars"] = prompt.StableChars,
                        ["dynamicChars"] = prompt.DynamicChars,
                        ["dynamicSections"] = prompt.DynamicSections,
                    })));
                break;
        }
    }

    /// <summary>取消/超时等非正常路径的终态事件（宿主在收尾时补写，字段与代理事件保持一致）。</summary>
    public static SessionEventDraft RunTerminated(int iterations, int toolCalls, string terminationReason)
        => new(
            SessionEventTypes.RunCompleted,
            Serialize(new Dictionary<string, object?>
            {
                ["iterations"] = iterations,
                ["toolCalls"] = toolCalls,
                ["timedOut"] = terminationReason == RunTerminationReasons.Timeout,
                ["terminationReason"] = terminationReason,
                ["succeeded"] = false,
                ["cancelled"] = RunTerminationReasons.IsCancellation(terminationReason),
            }));

    private static string Serialize(Dictionary<string, object?> payload)
        => JsonSerializer.Serialize(payload, AgentJson.Options);

    private static string Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? string.Empty : TextTruncation.Truncate(value, max, "…");
}
