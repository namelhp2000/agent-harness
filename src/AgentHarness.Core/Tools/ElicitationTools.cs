using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

/// <summary>
/// 内置反问工具：模型在工具循环中发现自己缺少必要信息时，调用 ask_user 暂停本轮，
/// 把一张结构化表单交给前端；回答作为工具结果回填后继续。
///
/// 这是 harness 的一等能力，不是 MCP/插件，也不依赖具体模型厂商：
/// - 题型固定为 single / multi / text / confirm；
/// - 问题与选项字段有稳定 JSON Schema（见下方 DTO），模型不需要猜格式；
/// - 定义非法时返回可读错误给模型修正，而不是静默去重/截断后继续。
/// </summary>
public static class ElicitationTools
{
    public const string AskUserToolName = "ask_user";

    /// <summary>工具入参中的单个选项；兼容字符串写法（"选项"）与对象写法（{"value":"a","label":"A"}）。</summary>
    [JsonConverter(typeof(AskUserOptionInputConverter))]
    public sealed class AskUserOptionInput
    {
        [Description("选项回传值，必填且在同一题内唯一")]
        public string? Value { get; set; }

        [Description("展示名；缺省时显示 value")]
        public string? Label { get; set; }

        [Description("补充说明，帮助用户理解选项含义")]
        public string? Description { get; set; }
    }

    /// <summary>工具入参中的单道问题。</summary>
    public sealed class AskUserQuestionInput
    {
        [Description("问题 id；缺省时自动生成 q1、q2…，答案按该 id 回传")]
        public string? Id { get; set; }

        [Description("题面，必填")]
        public string? Question { get; set; }

        [Description("题型：single（单选）/ multi（多选）/ text（文本）/ confirm（确认）")]
        public string? Type { get; set; }

        [Description("候选项；single/multi 必填，text/confirm 不能提供")]
        public List<AskUserOptionInput>? Options { get; set; }

        [Description("是否必答，默认 true")]
        public bool? Required { get; set; }

        [Description("默认值；选择题必须是某个选项的 value 或 label")]
        public string? DefaultValue { get; set; }

        [Description("输入框占位提示")]
        public string? Placeholder { get; set; }

        [Description("多选最少选择数量，默认必答时为 1")]
        public int? MinSelections { get; set; }

        [Description("多选最多选择数量，默认等于选项数量")]
        public int? MaxSelections { get; set; }

        [Description("文本最少字符数")]
        public int? MinLength { get; set; }

        [Description("文本最多字符数")]
        public int? MaxLength { get; set; }

        [Description("选择题是否追加「其他」项，选中后必须填写内容")]
        public bool? AllowOther { get; set; }

        [Description("「其他」的展示名，最多 16 个字符")]
        public string? OtherLabel { get; set; }

        [Description("选择题是否允许自由输入补充说明，默认 false；text 题始终允许输入")]
        public bool? AllowFreeText { get; set; }
    }

    public static AITool CreateAskUserTool() => AIFunctionFactory.Create(
        AskUserAsync,
        AskUserToolName,
        "向用户提出结构化问题并等待回答。仅当缺少完成任务所必需的信息时使用，不要确认显而易见的事情。\n" +
        "一次最多 10 道题（超过会截断为前 10 道并告知你）。每题字段：question（题面）、" +
        "type（single/multi/text/confirm）、options（[{value,label,description}]，single/multi 需要至少一个选项）、" +
        "required（是否必答）、defaultValue、placeholder、minSelections/maxSelections、minLength/maxLength、" +
        "allowOther/otherLabel。\n" +
        "options 只是建议项：single/multi 始终允许用户填写「其他/自定义回答」，必填题只要求有实际内容，" +
        "不要因为用户没选预设项就认为无效；用户在非必填题可以直接跳过。confirm 题可选是/否，并可附文字说明。\n" +
        "兼容旧写法：只传 question + options + multiple。题型非法、选项为空/重复、题面为空等会被拒绝并返回可读错误，" +
        "请按错误提示修正后重试；不要假设用户已经回答。",
        requiresApproval: false,
        category: "elicitation",
        isSystem: true);

    private static async Task<object?> AskUserAsync(
        string? question = null,
        string[]? options = null,
        bool allowFreeText = true,
        bool multiple = false,
        bool allowOther = false,
        string? otherLabel = null,
        int? maxLength = null,
        string? defaultValue = null,
        string? placeholder = null,
        string? title = null,
        AskUserQuestionInput[]? questions = null,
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

        // 兼容旧参数：没有 questions 时把旧字段合成一道题；两者都没有才是真的缺题。
        List<ElicitationQuestion>? raw = MapQuestions(questions, question, options, allowFreeText, multiple, allowOther,
            otherLabel, maxLength, defaultValue, placeholder, out string? mapError);
        if (mapError is not null)
        {
            return "错误：" + mapError;
        }

        int submitted = raw?.Count ?? 0;
        string? definitionError = ElicitationValidation.ValidateDefinition(raw, out IReadOnlyList<ElicitationQuestion> normalized);
        if (definitionError is not null)
        {
            return $"错误：问题定义不合法：{definitionError} 请修正 questions 后重试；不要假设用户已经回答。";
        }

        int timeoutSeconds = arguments?.Services?.GetService(typeof(ElicitationRunOptions)) is ElicitationRunOptions runOptions
            ? Math.Clamp(runOptions.TimeoutSeconds, 5, 3600)
            : 300;
        string id = "elicit_" + Guid.NewGuid().ToString("N")[..12];
        ToolCallContext? call = arguments?.Services?.GetService(typeof(ToolCallContext)) as ToolCallContext;

        ElicitationQuestion primary = normalized[0];
        var request = new ElicitationRequest(
            id,
            primary.Question,
            primary.Options,
            primary.AllowFreeText,
            timeoutSeconds)
        {
            Source = "tool",
            Reason = AskUserToolName,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Questions = normalized,
            CallId = call?.CallId,
            Multiple = primary.Multiple,
            Required = primary.Required,
            MinSelections = primary.MinSelections,
            MaxSelections = primary.MaxSelections,
            MinLength = primary.MinLength,
            MaxLength = primary.MaxLength,
            DefaultValue = primary.DefaultValue,
            Placeholder = primary.Placeholder,
            AllowOther = primary.AllowOther,
            OtherLabel = primary.OtherLabel,
        };

        ElicitationTicket ticket = broker.Begin(request, session, sink);

        try
        {
            if (arguments?.Services?.GetService(typeof(ElicitationRunOptions)) is ElicitationRunOptions optionsWithCheckpoint &&
                optionsWithCheckpoint.CheckpointAsync is { } checkpoint)
            {
                try
                {
                    await checkpoint(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 检查点失败不阻断提问：问题仍可回答，只是崩溃恢复能力下降。
                    sink.Emit(new WarningEvent($"反问问答检查点失败：{ex.Message}"));
                }
            }

            // 等待用户回答期间暂停运行预算，避免“思考很久后一提交就超时”。
            IDisposable? waitScope = session.GetService<UserWaitClock>()?.Pause();
            ElicitationAnswer? answer;
            try
            {
                answer = await broker.WaitAsync(ticket, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                waitScope?.Dispose();
            }

            if (answer is null)
            {
                return ticket.Dismissed
                    ? "用户跳过了这个问题。请基于合理假设继续，并在回答开头说明你采用的假设。"
                    : "用户未在时限内回答。请基于合理假设继续，并在回答开头说明你采用的假设。";
            }

            string? invalid = ElicitationValidation.Validate(request, answer);
            if (invalid is not null)
            {
                return $"错误：用户回答未通过校验（{invalid}）。请基于已有信息继续，或重新提问。";
            }

            string composed = ElicitationValidation.ComposeAnswerText(request, answer);
            int dropped = submitted - normalized.Count;
            if (dropped > 0)
            {
                composed = $"（本次仅展示前 {normalized.Count} 道题，另有 {dropped} 道未展示；如需继续请问。）\n" + composed;
            }

            return composed.Contains('\n', StringComparison.Ordinal)
                ? $"用户回答：\n{composed}"
                : $"用户回答：{composed}";
        }
        catch (OperationCanceledException)
        {
            // 运行在等待建立前就被取消（常见于提问检查点写入期间断流）：
            // 移除活等待槽但保留 pending，回答接口才能正确走 resume，而不是把回答投递到无人消费的槽位。
            broker.Cancel(ticket);
            throw;
        }
    }

    /// <summary>
    /// 把工具入参规范成问题列表。旧参数（question/options/multiple）与新参数（questions）共用同一套字段，
    /// 缺题时返回错误而不是悄悄发起一个空问题。
    /// </summary>
    private static List<ElicitationQuestion>? MapQuestions(
        AskUserQuestionInput[]? questions,
        string? question,
        string[]? options,
        bool allowFreeText,
        bool multiple,
        bool allowOther,
        string? otherLabel,
        int? maxLength,
        string? defaultValue,
        string? placeholder,
        out string? error)
    {
        error = null;
        var result = new List<ElicitationQuestion>();
        if (questions is { Length: > 0 })
        {
            for (int index = 0; index < questions.Length; index++)
            {
                AskUserQuestionInput input = questions[index];

                // 未显式给题型时按是否有选项推断；多选必须写明 type=multi，避免模型靠布尔值猜。
                string type = string.IsNullOrWhiteSpace(input.Type)
                    ? (input.Options is { Count: > 0 } ? ElicitationTypes.Single : ElicitationTypes.Text)
                    : input.Type.Trim();

                result.Add(new ElicitationQuestion(
                    input.Id ?? $"q{index + 1}",
                    input.Question ?? string.Empty,
                    type,
                    (input.Options ?? []).Select(option => new ElicitationOption(
                        (option?.Value ?? string.Empty).Trim(),
                        string.IsNullOrWhiteSpace(option?.Label) ? null : option.Label.Trim(),
                        string.IsNullOrWhiteSpace(option?.Description) ? null : option.Description.Trim())).ToList(),
                    input.Required ?? true,
                    input.DefaultValue,
                    input.Placeholder,
                    input.MinSelections ?? 0,
                    input.MaxSelections,
                    input.MinLength,
                    input.MaxLength,
                    input.AllowOther ?? false,
                    input.OtherLabel,
                    input.AllowFreeText ?? (type == ElicitationTypes.Text)));
            }

            return result;
        }

        if (question is null)
        {
            error = "缺少题目。请提供 questions 数组（推荐），或至少提供 question。";
            return null;
        }

        IReadOnlyList<ElicitationOption> legacyOptions = (options ?? [])
            .Select(option => new ElicitationOption((option ?? string.Empty).Trim()))
            .ToList();
        string legacyType = legacyOptions.Count > 0
            ? (multiple ? ElicitationTypes.Multi : ElicitationTypes.Single)
            : ElicitationTypes.Text;
        result.Add(new ElicitationQuestion(
            "q1",
            question.Trim(),
            legacyType,
            legacyOptions,
            Required: true,
            DefaultValue: defaultValue,
            Placeholder: placeholder,
            MinSelections: multiple ? 1 : 0,
            MaxSelections: multiple ? legacyOptions.Count + (allowOther ? 1 : 0) : null,
            MinLength: null,
            MaxLength: maxLength is > 0 ? Math.Min(maxLength.Value, ElicitationValidation.MaxAnswerLength) : null,
            // 自由回答是一等能力：旧参数下只要带选项就始终提供「其他」，不依赖模型显式声明。
            AllowOther: legacyOptions.Count > 0,
            OtherLabel: otherLabel,
            // 自由回答始终可用：没有选项时是文本题，有选项时也允许「其他/自定义」。
            AllowFreeText: true));
        return result;
    }

    /// <summary>选项 JSON 转换器：接受 "选项" 字符串或 {"value":..} 对象，两种写法归一到同一结构。</summary>
    private sealed class AskUserOptionInputConverter : JsonConverter<AskUserOptionInput>
    {
        public override AskUserOptionInput? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    return new AskUserOptionInput { Value = reader.GetString() };
                case JsonTokenType.StartObject:
                    using (JsonDocument document = JsonDocument.ParseValue(ref reader))
                    {
                        JsonElement root = document.RootElement;
                        return new AskUserOptionInput
                        {
                            Value = root.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.String
                                ? value.GetString()
                                : null,
                            Label = root.TryGetProperty("label", out JsonElement label) && label.ValueKind == JsonValueKind.String
                                ? label.GetString()
                                : null,
                            Description = root.TryGetProperty("description", out JsonElement description) &&
                                          description.ValueKind == JsonValueKind.String
                                ? description.GetString()
                                : null,
                        };
                    }

                default:
                    throw new JsonException("选项必须是字符串或 {value,label,description} 对象。");
            }
        }

        public override void Write(Utf8JsonWriter writer, AskUserOptionInput value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("value", value.Value);
            if (value.Label is not null)
            {
                writer.WriteString("label", value.Label);
            }

            if (value.Description is not null)
            {
                writer.WriteString("description", value.Description);
            }

            writer.WriteEndObject();
        }
    }
}
