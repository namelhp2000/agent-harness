using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

/// <summary>
/// 内置反问工具：模型在工具循环中发现自己缺少必要信息时，调用 ask_user 暂停本轮，
/// 把结构化问题交给前端；回答作为工具结果回填后继续。
/// 与前置规则（ElicitationDetector）共用同一个 ElicitationBroker 与 SSE 事件。
/// </summary>
public static class ElicitationTools
{
    public const string AskUserToolName = "ask_user";

    public static AITool CreateAskUserTool() => AIFunctionFactory.Create(
        AskUserAsync,
        AskUserToolName,
        "向用户提出一个澄清问题并等待回答。仅当缺少完成任务所必需的信息（目标、范围、文件、选项）时使用；" +
        "不要用它确认显而易见的事情。可以提供若干选项，也允许用户自由输入。",
        requiresApproval: false,
        category: "elicitation",
        isSystem: true);

    private static async Task<object?> AskUserAsync(
        string question,
        bool allowFreeText = true,
        string[]? options = null,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        IElicitationBroker? broker = arguments?.Services?.GetService(typeof(IElicitationBroker)) as IElicitationBroker;
        AgentSession? session = arguments?.Services?.GetService(typeof(AgentSession)) as AgentSession;
        IAgentEventSink? sink = arguments?.Services?.GetService(typeof(IAgentEventSink)) as IAgentEventSink;
        if (broker is null || !broker.Enabled || session is null || sink is null)
        {
            return "错误：当前运行未启用反问机制。请基于已有信息给出最佳回答，并明确说明你的假设。";
        }

        int timeoutSeconds = arguments?.Services?.GetService(typeof(ElicitationRunOptions)) is ElicitationRunOptions runOptions
            ? Math.Clamp(runOptions.TimeoutSeconds, 5, 3600)
            : 300;

        var request = new ElicitationRequest(
            "elicit_" + Guid.NewGuid().ToString("N")[..12],
            question,
            (options ?? []).Where(option => !string.IsNullOrWhiteSpace(option))
                .Select(option => new ElicitationOption(option))
                .ToList(),
            allowFreeText,
            timeoutSeconds)
        {
            Source = "tool",
            Reason = AskUserToolName,
        };

        ElicitationTicket ticket = broker.Begin(request, session, sink);
        ElicitationAnswer? answer = await broker.WaitAsync(ticket, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            return "用户未在时限内回答。请基于合理假设继续，并在回答开头说明你采用的假设。";
        }

        string selected = answer.Selected is { Count: > 0 }
            ? string.Join(", ", answer.Selected)
            : string.Empty;
        return string.IsNullOrEmpty(selected)
            ? $"用户回答：{answer.Answer}"
            : $"用户回答：{answer.Answer}\n已选选项：{selected}";
    }
}
