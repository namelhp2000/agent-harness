using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

/// <summary>
/// 内置反问工具：模型在工具循环中发现自己缺少必要信息时，调用 ask_user 暂停本轮，
/// 把结构化问题交给前端；回答作为工具结果回填后继续。
/// 与前置规则（ElicitationDetector）共用同一个 ElicitationBroker 与 SSE 事件。
/// 工具参数全部经过规范化，模型乱填（空问题 / 超长 / 重复选项 / 非法上限）不会击穿到前端。
/// </summary>
public static class ElicitationTools
{
    public const string AskUserToolName = "ask_user";

    public static AITool CreateAskUserTool() => AIFunctionFactory.Create(
        AskUserAsync,
        AskUserToolName,
        "向用户提出一个澄清问题并等待回答。仅当缺少完成任务所必需的信息（目标、范围、文件、选项）时使用；" +
        "不要用它确认显而易见的事情。可以提供若干选项（单选或多选），也允许用户自由输入；" +
        "需要用户给出候选项之外的自定义答案时，设置 allowOther=true 追加一个「其他」项（选中后必须填写内容）。",
        requiresApproval: false,
        category: "elicitation",
        isSystem: true);

    private static async Task<object?> AskUserAsync(
        string question,
        bool allowFreeText = true,
        string[]? options = null,
        bool multiple = false,
        bool allowOther = false,
        string? otherLabel = null,
        int? maxLength = null,
        string? defaultValue = null,
        string? placeholder = null,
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

        string normalizedQuestion = (question ?? string.Empty).Trim();
        if (normalizedQuestion.Length == 0)
        {
            return "错误：question 不能为空。请重新组织问题，或基于已有信息给出最佳回答并说明假设。";
        }

        if (normalizedQuestion.Length > ElicitationValidation.MaxQuestionLength)
        {
            normalizedQuestion = normalizedQuestion[..ElicitationValidation.MaxQuestionLength];
        }

        IReadOnlyList<string> normalizedOptions = ElicitationValidation.NormalizeOptionValues(options);

        // 没有选项就无法只靠选择回答，必须允许自由输入；只有一个选项时多选没有意义。
        // 「其他」同理：没有候选项时它等同于自由输入，不单独呈现。
        bool effectiveFreeText = allowFreeText || normalizedOptions.Count == 0;
        bool effectiveMultiple = multiple && normalizedOptions.Count > 1;
        bool effectiveOther = allowOther && normalizedOptions.Count > 0;
        string? normalizedOtherLabel = effectiveOther && !string.IsNullOrWhiteSpace(otherLabel)
            ? otherLabel.Trim()[..Math.Min(otherLabel.Trim().Length, 16)]
            : null;

        int? effectiveMaxLength = maxLength is int limit && limit > 0
            ? Math.Min(limit, ElicitationValidation.MaxAnswerLength)
            : null;

        int timeoutSeconds = arguments?.Services?.GetService(typeof(ElicitationRunOptions)) is ElicitationRunOptions runOptions
            ? Math.Clamp(runOptions.TimeoutSeconds, 5, 3600)
            : 300;

        var request = new ElicitationRequest(
            "elicit_" + Guid.NewGuid().ToString("N")[..12],
            normalizedQuestion,
            normalizedOptions.Select(option => new ElicitationOption(option)).ToList(),
            effectiveFreeText,
            timeoutSeconds)
        {
            Source = "tool",
            Reason = AskUserToolName,
            Multiple = effectiveMultiple,
            Required = true,
            MinSelections = effectiveMultiple ? 1 : 0,
            MaxSelections = effectiveMultiple ? normalizedOptions.Count + (effectiveOther ? 1 : 0) : 1,
            MaxLength = effectiveMaxLength,
            DefaultValue = string.IsNullOrWhiteSpace(defaultValue) ? null : defaultValue.Trim(),
            Placeholder = string.IsNullOrWhiteSpace(placeholder) ? null : placeholder.Trim(),
            AllowOther = effectiveOther,
            OtherLabel = normalizedOtherLabel,
        };

        ElicitationTicket ticket = broker.Begin(request, session, sink);
        ElicitationAnswer? answer = await broker.WaitAsync(ticket, cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            return "用户未在时限内回答。请基于合理假设继续，并在回答开头说明你采用的假设。";
        }

        string? invalid = ElicitationValidation.Validate(request, answer);
        if (invalid is not null)
        {
            return $"错误：用户回答未通过校验（{invalid}）。请基于已有信息继续，或重新提问。";
        }

        // 选中项 / 其他内容 / 自由补充由同一套组合逻辑生成，模型看到的文本与前端提交的结构一致。
        string composed = ElicitationValidation.ComposeAnswerText(request, answer);
        return composed.Contains('\n', StringComparison.Ordinal)
            ? $"用户回答：\n{composed}"
            : $"用户回答：{composed}";
    }
}
