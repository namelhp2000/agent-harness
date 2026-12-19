using System.Diagnostics;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 工具事件发射器：保证 started / completed 成对出现，并统一状态、错误码、预览与日志。
/// 拒绝路径和执行路径都经过这里，避免「某条分支忘了发完成事件」导致前端卡片悬挂。
/// </summary>
internal static class ToolCallEmitter
{
    public static void EnsureStarted(ToolExecutionContext context)
    {
        if (context.StartedEmitted)
        {
            return;
        }

        context.StartedEmitted = true;
        context.Sink.Emit(new ToolCallStartedEvent(
            context.Call.CallId,
            context.Tool?.Name ?? context.Call.Name,
            context.Call.RawArguments));
    }

    /// <summary>未进入执行阶段的拒绝/中止：补发 started 与 completed 两张卡片。</summary>
    public static FunctionResultContent Reject(
        ToolExecutionContext context,
        ToolCallStatus status,
        string message,
        string? preview = null,
        string? logMessage = null)
    {
        EnsureStarted(context);
        if (logMessage is not null)
        {
            context.Logger.Warn("tool", logMessage);
        }

        return Complete(context, status, message, attempts: 0, truncated: false, preview);
    }

    /// <summary>终态收尾：设置遥测标签、发 completed 事件并生成模型可见结果。</summary>
    public static FunctionResultContent Complete(
        ToolExecutionContext context,
        ToolCallStatus status,
        string message,
        int attempts,
        bool truncated,
        string? preview = null,
        int? resultChars = null)
    {
        bool isError = ToolErrorCodes.IsFailure(status);
        context.Status = status;
        context.ResultText = message;
        int originalChars = resultChars ?? (context.ResultChars > 0 ? context.ResultChars : message.Length);
        context.ResultChars = originalChars;
        if (context.KeptChars <= 0 || context.KeptChars > message.Length)
        {
            context.KeptChars = message.Length;
        }

        context.Attempts = attempts;
        context.Truncated = truncated;
        context.Activity?.SetTag("harness.tool.status", status.ToString());
        context.Activity?.SetTag("harness.tool.attempts", attempts);
        context.Activity?.SetTag("harness.tool.result_chars", originalChars);
        if (isError)
        {
            context.Activity?.SetStatus(ActivityStatusCode.Error, status.ToString());
        }

        context.Sink.Emit(new ToolCallCompletedEvent(
            context.Call.CallId,
            context.Tool?.Name ?? context.Call.Name,
            isError,
            preview ?? Preview(message),
            context.Elapsed)
        {
            ResultText = message,
            Status = status,
            ErrorCode = ToolErrorCodes.ForStatus(status),
            Attempts = attempts,
            Truncated = truncated,
            ResultChars = originalChars,
            KeptChars = context.KeptChars,
            TruncationReason = context.TruncationReason,
            SpillId = context.SpillId,
        });

        context.Result = new FunctionResultContent(context.Call.CallId, context.Call.Name, message, isError);
        return context.Result;
    }

    /// <summary>工具名截断到 160 字符，保持单行，便于 SSE 与日志展示。</summary>
    public static string Preview(string text)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= 160 ? singleLine : singleLine[..160] + "…";
    }
}
