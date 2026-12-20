namespace AgentHarness.Abstractions.Agent;

/// <summary>候选项：Value 是回传值，Label/Description 只用于展示。</summary>
public sealed record ElicitationOption(string Value, string? Label = null, string? Description = null);

/// <summary>
/// 反问题型。题型是稳定契约的一部分，前端按它选择渲染控件，服务端按它校验答案：
/// <list type="bullet">
/// <item><see cref="Single"/>：单选，必须提供选项；</item>
/// <item><see cref="Multi"/>：多选，必须提供选项；</item>
/// <item><see cref="Text"/>：自由文本，不提供选项；</item>
/// <item><see cref="Confirm"/>：确认，固定回答 yes/no。</item>
/// </list>
/// </summary>
public static class ElicitationTypes
{
    public const string Single = "single";

    public const string Multi = "multi";

    public const string Text = "text";

    public const string Confirm = "confirm";

    public const string ConfirmYes = "yes";

    public const string ConfirmNo = "no";

    public static IReadOnlyList<string> All { get; } = [Single, Multi, Text, Confirm];

    public static string Normalize(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsKnown(string? value)
        => Normalize(value) is Single or Multi or Text or Confirm;

    public static bool IsConfirmValue(string? value)
        => Normalize(value) is ConfirmYes or ConfirmNo;

    /// <summary>把常见的“是/否”写法归一到 yes/no，便于模型与前端用同一种值域。</summary>
    public static string NormalizeConfirmValue(string? value)
        => Normalize(value) switch
        {
            "yes" or "true" or "是" or "确认" or "同意" => ConfirmYes,
            "no" or "false" or "否" or "取消" or "拒绝" => ConfirmNo,
            string other => other,
        };
}

/// <summary>
/// 一道结构化问题。Id 在同一个表单内唯一，答案按 Id 回传；
/// 题干、题型、选项、必填与约束全部随问题一起持久化，刷新后不依赖模型上下文即可还原。
/// </summary>
public sealed record ElicitationQuestion(
    string Id,
    string Question,
    string Type,
    IReadOnlyList<ElicitationOption> Options,
    bool Required = true,
    string? DefaultValue = null,
    string? Placeholder = null,
    int MinSelections = 0,
    int? MaxSelections = null,
    int? MinLength = null,
    int? MaxLength = null,
    bool AllowOther = false,
    string? OtherLabel = null,
    bool AllowFreeText = true)
{
    public bool Multiple => ElicitationTypes.Normalize(this.Type) == ElicitationTypes.Multi;

    public bool IsText => ElicitationTypes.Normalize(this.Type) == ElicitationTypes.Text;

    public bool IsConfirm => ElicitationTypes.Normalize(this.Type) == ElicitationTypes.Confirm;

    public bool IsChoice => this.Multiple || ElicitationTypes.Normalize(this.Type) == ElicitationTypes.Single;
}

/// <summary>
/// 一次反问请求。既支持旧版的单题字段（Question/Options/...），也支持 <see cref="Questions"/> 多题组合：
/// 生产路径始终把问题规范成 <see cref="Questions"/>，旧字段只为兼容既有调用方与历史数据。
/// </summary>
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

    /// <summary>表单标题；多题时展示在卡片顶部。</summary>
    public string? Title { get; init; }

    /// <summary>结构化问题列表；为空时由旧字段合成一道题。</summary>
    public IReadOnlyList<ElicitationQuestion> Questions { get; init; } = [];

    /// <summary>发起提问的工具调用 ID（工具路径），用于把卡片归属到具体工具调用。</summary>
    public string? CallId { get; init; }

    /// <summary>是否多选；false 时前端点选即提交。</summary>
    public bool Multiple { get; init; }

    /// <summary>是否必答；false 时允许空回答（跳过仍走 dismiss 接口）。</summary>
    public bool Required { get; init; } = true;

    /// <summary>已选选项的最小数量（0 表示不限制）。</summary>
    public int MinSelections { get; init; }

    /// <summary>已选选项的最大数量；null 表示不限制。</summary>
    public int? MaxSelections { get; init; }

    /// <summary>自由输入的最小长度；null 表示不限制。</summary>
    public int? MinLength { get; init; }

    /// <summary>自由输入的最大长度；null 表示不限制。</summary>
    public int? MaxLength { get; init; }

    /// <summary>自由输入预填值（前端只读展示前填入输入框）。</summary>
    public string? DefaultValue { get; init; }

    /// <summary>输入框占位提示。</summary>
    public string? Placeholder { get; init; }

    /// <summary>
    /// 是否在候选选项之外追加一个「其他」项；选中后必须就地填写内容。
    /// 没有候选选项时无意义（纯文本问题由 <see cref="AllowFreeText"/> 表达）。
    /// </summary>
    public bool AllowOther { get; init; }

    /// <summary>「其他」的展示名；null 时使用「其他」。仅用于展示，不进入选项值域。</summary>
    public string? OtherLabel { get; init; }

    /// <summary>
    /// 实际生效的问题列表：优先使用 <see cref="Questions"/>；旧调用只填了单题字段时合成一道题，
    /// 保证事件、持久化、校验、前端渲染只有一套数据来源。
    /// </summary>
    public IReadOnlyList<ElicitationQuestion> EffectiveQuestions()
    {
        if (this.Questions.Count > 0)
        {
            return this.Questions;
        }

        string type = this.Options.Count > 0
            ? (this.Multiple ? ElicitationTypes.Multi : ElicitationTypes.Single)
            : ElicitationTypes.Text;
        return
        [
            new ElicitationQuestion(
                string.IsNullOrWhiteSpace(this.Id) ? "q1" : this.Id,
                this.Question,
                type,
                this.Options,
                this.Required,
                this.DefaultValue,
                this.Placeholder,
                this.MinSelections,
                this.MaxSelections,
                this.MinLength,
                this.MaxLength,
                this.AllowOther,
                this.OtherLabel,
                this.AllowFreeText),
        ];
    }

    /// <summary>转为可持久化的会话状态（字段一一对应，避免两套模型漂移）。</summary>
    public PendingElicitationState ToState(DateTimeOffset createdAt) => new(
        this.Id,
        this.Question,
        this.Options,
        this.AllowFreeText,
        this.TimeoutSeconds,
        this.Source,
        this.Reason,
        createdAt)
    {
        Title = this.Title,
        Questions = this.EffectiveQuestions(),
        CallId = this.CallId,
        Multiple = this.Multiple,
        Required = this.Required,
        MinSelections = this.MinSelections,
        MaxSelections = this.MaxSelections,
        MinLength = this.MinLength,
        MaxLength = this.MaxLength,
        DefaultValue = this.DefaultValue,
        Placeholder = this.Placeholder,
        AllowOther = this.AllowOther,
        OtherLabel = this.OtherLabel,
    };
}

/// <summary>单题答案：题型不同，使用的字段不同（选项值 / 文本 / 其他内容）。</summary>
public sealed record ElicitationAnswerItem(
    string QuestionId,
    string? Text = null,
    IReadOnlyList<string>? Selected = null,
    bool OtherSelected = false,
    string? OtherText = null)
{
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(this.Text) &&
        (this.Selected is null || this.Selected.Count == 0) &&
        !this.OtherSelected &&
        string.IsNullOrWhiteSpace(this.OtherText);
}

/// <summary>
/// 用户回答。单题时保留旧字段（Answer/Selected/OtherSelected/OtherText），
/// 多题时使用 <see cref="Answers"/> 逐题回传；服务端始终以问题列表为准做校验与组合。
/// </summary>
public sealed record ElicitationAnswer(string Id, string Answer, IReadOnlyList<string>? Selected = null)
{
    /// <summary>是否选择了「其他」；未选择时 <see cref="OtherText"/> 视为普通补充文本。</summary>
    public bool OtherSelected { get; init; }

    /// <summary>「其他」里填写的内容（未选择「其他」时可以为空）。</summary>
    public string? OtherText { get; init; }

    /// <summary>多题答案；为空时用旧字段合成单题答案。</summary>
    public IReadOnlyList<ElicitationAnswerItem>? Answers { get; init; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(this.Answer) &&
        (this.Selected is null || this.Selected.Count == 0) &&
        !this.OtherSelected &&
        string.IsNullOrWhiteSpace(this.OtherText) &&
        (this.Answers is null || this.Answers.Count == 0 || this.Answers.All(item => item.IsEmpty));
}

/// <summary>
/// 结构化问题的取值约束：工具、配置与 HTTP 接口共用同一套上限与规则。
/// 与旧版“静默去重/截断”不同，定义非法时返回可读错误，避免模型以为问题已按原意下发。
/// </summary>
public static class ElicitationValidation
{
    /// <summary>
    /// 单次反问最多展示的问题数。超过时截断（不整条失败），并在工具结果中告知模型，
    /// 避免“问了 6 个问题就整轮失败、用户无法作答”的死角。
    /// </summary>
    public const int MaxQuestions = 10;

    public const int MaxQuestionLength = 500;

    public const int MaxOptionCount = 20;

    public const int MaxOptionLength = 160;

    public const int MaxOptionLabelLength = 80;

    public const int MaxOptionDescriptionLength = 200;

    public const int MaxAnswerLength = 4000;

    /// <summary>「其他」自定义内容的长度上限（等价于一个更长的选项值）。</summary>
    public const int MaxOtherLength = 1000;

    /// <summary>「其他」的默认展示名。</summary>
    public const string DefaultOtherLabel = "其他";

    /// <summary>
    /// 校验并规范化问题定义。返回 null 表示通过，<paramref name="normalized"/> 为可直接下发的问题；
    /// 否则返回可直接展示/回填给模型的错误文案。
    /// </summary>
    public static string? ValidateDefinition(
        IReadOnlyList<ElicitationQuestion>? questions,
        out IReadOnlyList<ElicitationQuestion> normalized)
    {
        normalized = [];
        if (questions is null || questions.Count == 0)
        {
            return "至少需要一个问题（questions 不能为空）。";
        }

        // 题目过多时截断而不是整条拒绝：用户仍能回答前 N 题，模型会收到“已截断”的说明。
        if (questions.Count > MaxQuestions)
        {
            questions = questions.Take(MaxQuestions).ToList();
        }

        var result = new List<ElicitationQuestion>(questions.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < questions.Count; index++)
        {
            ElicitationQuestion question = questions[index];
            int number = index + 1;
            string type = ElicitationTypes.Normalize(question.Type);
            if (!ElicitationTypes.IsKnown(type))
            {
                return $"第 {number} 题的题型 '{question.Type}' 不支持；可用：single / multi / text / confirm。";
            }

            string prompt = (question.Question ?? string.Empty).Trim();
            if (prompt.Length == 0)
            {
                return $"第 {number} 题的题面不能为空。";
            }

            if (prompt.Length > MaxQuestionLength)
            {
                return $"第 {number} 题的题面超过 {MaxQuestionLength} 个字符（当前 {prompt.Length}）。";
            }

            string id = string.IsNullOrWhiteSpace(question.Id) ? $"q{number}" : question.Id.Trim();
            if (id.Length > 64)
            {
                return $"第 {number} 题的 id 过长（最多 64 个字符）。";
            }

            if (!ids.Add(id))
            {
                return $"问题 id 重复：'{id}'。";
            }

            var options = new List<ElicitationOption>();
            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ElicitationOption raw in question.Options ?? [])
            {
                string value = (raw.Value ?? string.Empty).Trim();
                if (value.Length == 0)
                {
                    return $"第 {number} 题存在空选项。";
                }

                if (value.Length > MaxOptionLength)
                {
                    return $"第 {number} 题选项 '{Shorten(value)}' 超过 {MaxOptionLength} 个字符。";
                }

                if (!values.Add(value))
                {
                    return $"第 {number} 题选项 '{Shorten(value)}' 重复。";
                }

                string? label = string.IsNullOrWhiteSpace(raw.Label) ? null : raw.Label.Trim();
                if (label is { Length: > MaxOptionLabelLength })
                {
                    return $"第 {number} 题选项 '{Shorten(value)}' 的展示名超过 {MaxOptionLabelLength} 个字符。";
                }

                string? description = string.IsNullOrWhiteSpace(raw.Description) ? null : raw.Description.Trim();
                if (description is { Length: > MaxOptionDescriptionLength })
                {
                    return $"第 {number} 题选项 '{Shorten(value)}' 的说明超过 {MaxOptionDescriptionLength} 个字符。";
                }

                options.Add(new ElicitationOption(value, label, description));
                if (options.Count > MaxOptionCount)
                {
                    return $"第 {number} 题选项最多 {MaxOptionCount} 个。";
                }
            }

            bool isChoice = type is ElicitationTypes.Single or ElicitationTypes.Multi;
            if (isChoice && options.Count == 0)
            {
                return $"第 {number} 题是选择题，至少需要一个选项。";
            }

            if (!isChoice && options.Count > 0)
            {
                return $"第 {number} 题是 {type} 题，不接受 options。";
            }

            if (!isChoice && question.AllowOther)
            {
                return $"第 {number} 题是 {type} 题，不支持 allowOther。";
            }

            // 自由回答是一等能力：选择题始终提供「其他/自定义回答」，不再依赖模型显式声明。
            bool allowOther = isChoice;
            int capacity = options.Count + (allowOther ? 1 : 0);
            int minSelections = Math.Max(0, question.MinSelections);
            int? maxSelections = question.MaxSelections;
            if (type == ElicitationTypes.Single)
            {
                if (minSelections > 1)
                {
                    return $"第 {number} 题是单选题，minSelections 不能大于 1。";
                }

                if (maxSelections is > 1)
                {
                    return $"第 {number} 题是单选题，maxSelections 不能大于 1。";
                }

                maxSelections = 1;
            }
            else if (type == ElicitationTypes.Multi)
            {
                if (minSelections == 0 && question.Required)
                {
                    minSelections = 1;
                }

                maxSelections ??= capacity;
                if (maxSelections > capacity)
                {
                    return $"第 {number} 题最多只能选 {capacity} 项，maxSelections={maxSelections} 越界。";
                }

                if (maxSelections < minSelections)
                {
                    return $"第 {number} 题的 maxSelections 不能小于 minSelections。";
                }
            }

            int? minLength = null;
            int? maxLength = null;
            if (type == ElicitationTypes.Text)
            {
                minLength = question.MinLength is > 0 ? question.MinLength : null;
                maxLength = question.MaxLength is > 0 ? question.MaxLength : null;
                if (maxLength > MaxAnswerLength)
                {
                    return $"第 {number} 题的 maxLength 不能超过 {MaxAnswerLength}。";
                }

                if (minLength is int low && maxLength is int high && low > high)
                {
                    return $"第 {number} 题的 minLength 不能大于 maxLength。";
                }
            }

            string? defaultValue = string.IsNullOrWhiteSpace(question.DefaultValue) ? null : question.DefaultValue.Trim();
            if (defaultValue is not null)
            {
                if (isChoice && !options.Any(option =>
                        string.Equals(option.Value, defaultValue, StringComparison.Ordinal) ||
                        string.Equals(option.Label, defaultValue, StringComparison.Ordinal)))
                {
                    return $"第 {number} 题的 defaultValue '{Shorten(defaultValue)}' 不在选项内。";
                }

                if (type == ElicitationTypes.Confirm)
                {
                    defaultValue = ElicitationTypes.NormalizeConfirmValue(defaultValue);
                    if (!ElicitationTypes.IsConfirmValue(defaultValue))
                    {
                        return $"第 {number} 题是确认题，defaultValue 只能是 yes 或 no。";
                    }
                }

                if (type == ElicitationTypes.Text && maxLength is int limit && defaultValue.Length > limit)
                {
                    return $"第 {number} 题的 defaultValue 超过 maxLength（{limit}）。";
                }

                if (isChoice)
                {
                    defaultValue = options
                        .FirstOrDefault(option => string.Equals(option.Label, defaultValue, StringComparison.Ordinal)
                                                  || string.Equals(option.Value, defaultValue, StringComparison.Ordinal))
                        ?.Value ?? defaultValue;
                }
            }

            string? otherLabel = allowOther && !string.IsNullOrWhiteSpace(question.OtherLabel)
                ? question.OtherLabel.Trim()
                : null;
            if (otherLabel is { Length: > 16 })
            {
                return $"第 {number} 题的 otherLabel 最多 16 个字符。";
            }

            result.Add(new ElicitationQuestion(
                id,
                prompt,
                type,
                options,
                type == ElicitationTypes.Confirm || question.Required,
                defaultValue,
                string.IsNullOrWhiteSpace(question.Placeholder) ? null : question.Placeholder.Trim(),
                minSelections,
                maxSelections,
                minLength,
                maxLength,
                allowOther,
                otherLabel,
                // 文本题、确认题（可附说明）、选择题（可自由填写）都允许自由回答。
                true));
        }

        normalized = result;
        return null;
    }

    /// <summary>规范化候选值：去空白、去重（忽略大小写）、截断超长项、限制数量。仅用于展示与旧调用兼容。</summary>
    public static IReadOnlyList<string> NormalizeOptionValues(IEnumerable<string?>? values)
    {
        var result = new List<string>();
        if (values is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? raw in values)
        {
            string value = (raw ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (value.Length > MaxOptionLength)
            {
                value = value[..MaxOptionLength];
            }

            if (!seen.Add(value))
            {
                continue;
            }

            result.Add(value);
            if (result.Count >= MaxOptionCount)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>规范化回答中的已选项：去空白、去重、限量。</summary>
    public static IReadOnlyList<string> NormalizeSelected(IEnumerable<string?>? values)
    {
        var result = new List<string>();
        if (values is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? raw in values)
        {
            string value = (raw ?? string.Empty).Trim();
            if (value.Length == 0 || !seen.Add(value))
            {
                continue;
            }

            result.Add(value);
            if (result.Count >= MaxOptionCount)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>问题的「其他」展示名（后端与前端共用同一默认值，避免两处漂移）。</summary>
    public static string OtherLabelOf(ElicitationQuestion question)
        => string.IsNullOrWhiteSpace(question.OtherLabel)
            ? DefaultOtherLabel
            : question.OtherLabel.Trim();

    public static string OtherLabelOf(ElicitationRequest request)
    {
        IReadOnlyList<ElicitationQuestion> questions = request.EffectiveQuestions();
        return questions.Count > 0 ? OtherLabelOf(questions[0]) : DefaultOtherLabel;
    }

    /// <summary>
    /// 把结构化回答组合成写回模型上下文的一段文本。
    /// 单题保持旧格式（已选 / 其他 / 补充），多题按题号分行，模型不需要猜哪段对应哪道题。
    /// </summary>
    public static string ComposeAnswerText(ElicitationRequest request, ElicitationAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answer);

        IReadOnlyList<ElicitationQuestion> questions = request.EffectiveQuestions();
        IReadOnlyList<ElicitationAnswerItem> items = ResolveItems(request, answer);
        if (questions.Count == 1)
        {
            ElicitationAnswerItem? item = items.FirstOrDefault(candidate =>
                string.Equals(candidate.QuestionId, questions[0].Id, StringComparison.Ordinal)) ?? items.FirstOrDefault();
            return item is null ? (answer.Answer ?? string.Empty).Trim() : ComposeItem(questions[0], item);
        }

        var parts = new List<string>();
        for (int index = 0; index < questions.Count; index++)
        {
            ElicitationQuestion question = questions[index];
            ElicitationAnswerItem? item = items.FirstOrDefault(candidate =>
                string.Equals(candidate.QuestionId, question.Id, StringComparison.Ordinal));
            string text = item is null ? "（未回答）" : ComposeItem(question, item);
            parts.Add($"{index + 1}. {question.Question}\n   {text}");
        }

        return string.Join("\n", parts);
    }

    /// <summary>
    /// 校验回答是否满足问题约束；返回 null 表示通过，否则返回可直接展示给用户的错误文案。
    /// 服务端在唤醒挂起运行之前调用，防止前端校验被绕过。
    /// </summary>
    public static string? Validate(ElicitationRequest request, ElicitationAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answer);

        IReadOnlyList<ElicitationQuestion> questions = request.EffectiveQuestions();
        IReadOnlyList<ElicitationAnswerItem> items = ResolveItems(request, answer);

        if (answer.Answers is { Count: > 0 })
        {
            var knownIds = new HashSet<string>(questions.Select(question => question.Id), StringComparer.Ordinal);
            foreach (ElicitationAnswerItem item in answer.Answers)
            {
                string id = (item.QuestionId ?? string.Empty).Trim();
                if (id.Length > 0 && !knownIds.Contains(id))
                {
                    return $"回答了不存在的问题：'{Shorten(id)}'。";
                }
            }
        }

        for (int index = 0; index < questions.Count; index++)
        {
            ElicitationQuestion question = questions[index];
            ElicitationAnswerItem? item = items.FirstOrDefault(candidate =>
                string.Equals((candidate.QuestionId ?? string.Empty).Trim(), question.Id, StringComparison.Ordinal));
            string prefix = questions.Count > 1
                ? $"第 {index + 1} 题「{Shorten(question.Question)}」："
                : string.Empty;

            if (item is null || item.IsEmpty)
            {
                if (question.Required)
                {
                    return prefix + (question.IsText ? "请填写回答。" : "请先选择或输入回答。");
                }

                continue;
            }

            string? invalid = ValidateItem(question, item, prefix);
            if (invalid is not null)
            {
                return invalid;
            }
        }

        return null;
    }

    /// <summary>
    /// 把旧版单题字段与新版多题答案统一成「按问题 Id 对齐」的答案项。
    /// 单题且未显式给 QuestionId 时，把旧字段归属到第一题。
    /// </summary>
    public static IReadOnlyList<ElicitationAnswerItem> ResolveItems(ElicitationRequest request, ElicitationAnswer answer)
    {
        IReadOnlyList<ElicitationQuestion> questions = request.EffectiveQuestions();
        if (answer.Answers is { Count: > 0 })
        {
            return answer.Answers
                .Select(item => string.IsNullOrWhiteSpace(item.QuestionId) && questions.Count == 1
                    ? item with { QuestionId = questions[0].Id }
                    : item)
                .ToList();
        }

        if (questions.Count == 0)
        {
            return [];
        }

        return
        [
            new ElicitationAnswerItem(
                questions[0].Id,
                answer.Answer,
                answer.Selected,
                answer.OtherSelected,
                answer.OtherText),
        ];
    }

    private static string? ValidateItem(ElicitationQuestion question, ElicitationAnswerItem item, string prefix)
    {
        string text = (item.Text ?? string.Empty).Trim();
        IReadOnlyList<string> selected = NormalizeSelected(item.Selected);
        string otherText = (item.OtherText ?? string.Empty).Trim();
        bool otherSelected = item.OtherSelected;

        if (otherSelected && !question.AllowOther)
        {
            return prefix + "该问题不支持「其他」选项。";
        }

        if (otherSelected && otherText.Length == 0)
        {
            return prefix + $"选择了「{OtherLabelOf(question)}」后需要填写具体内容。";
        }

        if (otherText.Length > MaxOtherLength)
        {
            return prefix + $"「{OtherLabelOf(question)}」内容最多 {MaxOtherLength} 个字符（当前 {otherText.Length}）。";
        }

        if (text.Length > MaxAnswerLength)
        {
            return prefix + $"回答过长，最多 {MaxAnswerLength} 个字符。";
        }

        if (question.IsConfirm)
        {
            if (selected.Count == 0)
            {
                // 兼容旧客户端：确认题可能只回传文本形式的 yes/no。
                if (text.Length > 0 && ElicitationTypes.IsConfirmValue(text))
                {
                    return null;
                }

                return question.Required ? prefix + "请选择「确认」或「取消」。" : null;
            }

            if (selected.Count != 1 || !ElicitationTypes.IsConfirmValue(selected[0]))
            {
                return prefix + "确认题只能回答 yes 或 no。";
            }

            // 允许附带说明（自由文本），由组合阶段拼成「是（说明：…）」。
            if (text.Length > MaxAnswerLength)
            {
                return prefix + $"补充说明过长，最多 {MaxAnswerLength} 个字符。";
            }

            return null;
        }

        if (question.IsText)
        {
            if (selected.Count > 0 || otherSelected)
            {
                return prefix + "文本题不接受选项。";
            }

            if (text.Length == 0)
            {
                return question.Required ? prefix + "请填写回答。" : null;
            }

            if (question.MinLength is int minLength && text.Length < minLength)
            {
                return prefix + $"回答至少需要 {minLength} 个字符（当前 {text.Length}）。";
            }

            if (question.MaxLength is int maxLength && text.Length > maxLength)
            {
                return prefix + $"回答最多 {maxLength} 个字符（当前 {text.Length}）。";
            }

            return null;
        }

        var optionValues = new HashSet<string>(
            question.Options.Select(option => option.Value),
            StringComparer.Ordinal);
        foreach (string value in selected)
        {
            if (!optionValues.Contains(value))
            {
                return prefix + $"选项“{Shorten(value)}”不在可选范围内，请重新选择。";
            }
        }

        // 单选题：自定义回答与选项是“二选一”，用户同时填了两者时以自定义为准，不判成多选。
        int selectionCount = question.Multiple
            ? selected.Count + (otherSelected ? 1 : 0)
            : (otherSelected || selected.Count > 0 ? 1 : 0);
        if (text.Length == 0 && selectionCount == 0 && otherText.Length == 0)
        {
            return question.Required ? prefix + "请先选择或输入回答。" : null;
        }

        if (!question.Multiple && selectionCount > 1)
        {
            return prefix + "该问题只允许选择一个选项。";
        }

        if (question.MaxSelections is int maxSelections && selectionCount > maxSelections)
        {
            return prefix + $"最多选择 {maxSelections} 项（当前 {selectionCount} 项）。";
        }

        if (selectionCount > 0 && selectionCount < Math.Max(0, question.MinSelections))
        {
            return prefix + $"至少选择 {question.MinSelections} 项（当前 {selectionCount} 项）。";
        }

        // 只接受选项时，允许把选项的展示名作为回答回传（某些客户端只发 label），
        // 也允许回传「其他」里填的内容（它本身就是用户给出的答案）。
        bool derivedFromSelection =
            selectionCount > 0 &&
            (text.Length == 0 ||
             string.Equals(text, string.Join("、", selected), StringComparison.Ordinal) ||
             string.Equals(text, string.Join(", ", selected), StringComparison.Ordinal) ||
             (selected.Count == 1 && !otherSelected && string.Equals(text, selected[0], StringComparison.Ordinal)) ||
             (otherText.Length > 0 && string.Equals(text, otherText, StringComparison.Ordinal)));

        if (!question.AllowFreeText && text.Length > 0 && !derivedFromSelection)
        {
            bool matchesLabel = question.Options.Any(option =>
                string.Equals(option.Label, text, StringComparison.Ordinal) ||
                string.Equals(option.Value, text, StringComparison.Ordinal));
            if (!matchesLabel)
            {
                return prefix + "该问题只接受给定选项，请直接选择。";
            }
        }

        if (!derivedFromSelection)
        {
            if (question.MinLength is int min && min > 0 && text.Length < min)
            {
                return prefix + $"回答至少需要 {min} 个字符（当前 {text.Length}）。";
            }

            if (question.MaxLength is int limit && limit > 0 && text.Length > limit)
            {
                return prefix + $"回答最多 {limit} 个字符（当前 {text.Length}）。";
            }
        }

        return null;
    }

    private static string ComposeItem(ElicitationQuestion question, ElicitationAnswerItem item)
    {
        string text = (item.Text ?? string.Empty).Trim();
        IReadOnlyList<string> selected = NormalizeSelected(item.Selected);
        string otherText = (item.OtherText ?? string.Empty).Trim();

        if (question.IsConfirm)
        {
            string verdict = selected.Count > 0
                ? ConfirmText(selected[0])
                : (text.Length > 0 && ElicitationTypes.IsConfirmValue(text) ? ConfirmText(text) : "（未回答）");
            return text.Length > 0 && !ElicitationTypes.IsConfirmValue(text)
                ? $"{verdict}（说明：{text}）"
                : verdict;
        }

        if (question.IsText)
        {
            return text.Length > 0 ? text : otherText.Length > 0 ? otherText : "（未填写）";
        }

        if (selected.Count == 0 && !item.OtherSelected)
        {
            return text.Length > 0 ? text : otherText.Length > 0 ? otherText : "（未填写）";
        }

        var parts = new List<string>();
        if (selected.Count > 0)
        {
            // 回显优先用展示名，模型与用户看到的是「修缺陷」而不是内部值 fix；
            // 结构化答案仍保留 value，程序化消费不受影响。
            IEnumerable<string> labels = selected.Select(value =>
                question.Options.FirstOrDefault(option => string.Equals(option.Value, value, StringComparison.Ordinal))
                    ?.Label ?? value);
            parts.Add("已选：" + string.Join("、", labels));
        }

        if (item.OtherSelected)
        {
            parts.Add($"{OtherLabelOf(question)}：{otherText}");
        }
        else if (otherText.Length > 0 && !string.Equals(otherText, text, StringComparison.Ordinal))
        {
            parts.Add("补充：" + otherText);
        }

        bool textDerived =
            text.Length == 0 ||
            string.Equals(text, string.Join("、", selected), StringComparison.Ordinal) ||
            string.Equals(text, string.Join(", ", selected), StringComparison.Ordinal) ||
            (selected.Count == 1 && string.Equals(text, selected[0], StringComparison.Ordinal)) ||
            (otherText.Length > 0 && string.Equals(text, otherText, StringComparison.Ordinal));
        if (!textDerived)
        {
            parts.Add("补充：" + text);
        }

        return parts.Count > 0 ? string.Join("\n", parts) : text;
    }

    private static string ConfirmText(string value)
        => ElicitationTypes.NormalizeConfirmValue(value) == ElicitationTypes.ConfirmYes ? "是" : "否";

    private static string Shorten(string value)
        => value.Length <= 40 ? value : value[..40] + "…";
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
    /// 注册一个待回答请求：写入会话状态并发 <c>UserInputRequestedEvent</c>。
    /// 调用方应在注册后立刻做一次会话检查点，保证进程异常时仍能恢复。
    /// </summary>
    ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink);

    /// <summary>
    /// 等待回答。超时返回 null（并发取消事件）；调用方取消时保留会话中的待回答记录，
    /// 以便刷新后用回答接口继续。
    /// </summary>
    ValueTask<ElicitationAnswer?> WaitAsync(ElicitationTicket ticket, CancellationToken cancellationToken = default);

    /// <summary>
    /// 运行在开始等待前就被取消（如会话检查点写入期间断流）时调用：移除内存等待槽，
    /// 但保留会话中的 pending，后续回答仍可走 resume 分支。
    /// </summary>
    void Cancel(ElicitationTicket ticket)
    {
        // 默认实现无需清理；具体 broker 负责移除自己的等待槽。
    }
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

    /// <summary>是否是用户主动跳过（区别于超时）；由 broker 在挂起槽上标记。</summary>
    public bool Dismissed { get; set; }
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
    DateTimeOffset CreatedAt)
{
    public string? Title { get; init; }

    /// <summary>结构化问题列表；旧数据可能为空，由 <see cref="ToRequest"/> 合成单题。</summary>
    public IReadOnlyList<ElicitationQuestion> Questions { get; init; } = [];

    /// <summary>发起提问的工具调用 ID。</summary>
    public string? CallId { get; init; }

    public bool Multiple { get; init; }

    public bool Required { get; init; } = true;

    public int MinSelections { get; init; }

    public int? MaxSelections { get; init; }

    public int? MinLength { get; init; }

    public int? MaxLength { get; init; }

    public string? DefaultValue { get; init; }

    public string? Placeholder { get; init; }

    public bool AllowOther { get; init; }

    public string? OtherLabel { get; init; }

    /// <summary>还原为校验用的请求（断流/重启后回答走同一套校验）。</summary>
    public ElicitationRequest ToRequest() => new(
        this.Id,
        this.Question,
        this.Options,
        this.AllowFreeText,
        this.TimeoutSeconds)
    {
        Source = this.Source,
        Reason = this.Reason,
        Title = this.Title,
        Questions = this.Questions,
        CallId = this.CallId,
        Multiple = this.Multiple,
        Required = this.Required,
        MinSelections = this.MinSelections,
        MaxSelections = this.MaxSelections,
        MinLength = this.MinLength,
        MaxLength = this.MaxLength,
        DefaultValue = this.DefaultValue,
        Placeholder = this.Placeholder,
        AllowOther = this.AllowOther,
        OtherLabel = this.OtherLabel,
    };
}

/// <summary>断流后已回答、等待续跑的记录。</summary>
public sealed record ElicitationResumeState(string Id, string Answer, DateTimeOffset At);

/// <summary>
/// 反问问答的审计记录：问题、结构化答案与写回模型的文本一起持久化，
/// 刷新/重启后可用于诊断，不依赖模型上下文是否仍保留原始问题。
/// </summary>
public sealed record ElicitationLogEntry(
    string Id,
    string Source,
    string Status,
    DateTimeOffset At,
    string? Title,
    IReadOnlyList<ElicitationQuestion> Questions,
    IReadOnlyList<ElicitationAnswerItem> Answers,
    string Composed)
{
    /// <summary>
    /// 回答发生时历史中的消息数。时间线据此把「用户回答」插回工具结果之后，
    /// 刷新后仍能在正确位置回显，而不必往模型上下文里追加重复消息。
    /// </summary>
    public int Anchor { get; init; }
}

/// <summary>单次运行的反问开关与规则（由宿主按配置注入，便于 CLI/测试独立控制）。</summary>
public sealed class ElicitationRunOptions
{
    public IElicitationBroker? Broker { get; set; }

    /// <summary>是否在模型调用前用确定性规则做一次前置判定（默认关闭，提问以 ask_user 工具为主）。</summary>
    public bool Preflight { get; set; }

    /// <summary>前置判定规则；为空时使用内置规则。</summary>
    public IReadOnlyList<ElicitationRule> Rules { get; set; } = [];

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>提问挂起前的检查点回调（宿主注入），保证进程异常时问题已落盘。</summary>
    public Func<CancellationToken, Task>? CheckpointAsync { get; set; }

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
