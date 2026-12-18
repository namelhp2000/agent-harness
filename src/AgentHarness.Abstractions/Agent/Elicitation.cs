namespace AgentHarness.Abstractions.Agent;

/// <summary>
/// 反问 / 澄清（elicitation）：当用户请求缺少必要信息时，运行时暂停当前轮次，
/// 把结构化问题推给前端，等用户回答后再继续。
///
/// 这是 harness 自身的一等能力：判定、暂停、持久化、事件、恢复都在运行时内完成，
/// 不依赖任何外部协议或传输。问题模型刻意保持扁平、可序列化，
/// 对应的前端渲染语义见 <see cref="ElicitationRequest"/> 上的字段说明。
/// </summary>
public sealed record ElicitationOption(string Value, string? Label = null, string? Description = null);

/// <summary>
/// 一次反问请求。Id 由 broker 生成，前端与回答接口用它对应。
/// 字段分三组：题干、选项（单选/多选）、自由输入约束（必填/长度/默认值/占位）。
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
        Multiple = this.Multiple,
        Required = this.Required,
        MinSelections = this.MinSelections,
        MaxSelections = this.MaxSelections,
        MinLength = this.MinLength,
        MaxLength = this.MaxLength,
        DefaultValue = this.DefaultValue,
        Placeholder = this.Placeholder,
    };
}

/// <summary>用户回答。Selected 是选项值，Answer 是自由输入或被选中的文本。</summary>
public sealed record ElicitationAnswer(string Id, string Answer, IReadOnlyList<string>? Selected = null)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(this.Answer) && (this.Selected is null || this.Selected.Count == 0);
}

/// <summary>
/// 结构化问题的取值约束：工具、配置与 HTTP 接口共用同一套上限，
/// 避免模型乱填或客户端绕过前端校验时写入超长/非法数据。
/// </summary>
public static class ElicitationValidation
{
    public const int MaxQuestionLength = 500;

    public const int MaxOptionCount = 20;

    public const int MaxOptionLength = 160;

    public const int MaxAnswerLength = 4000;

    /// <summary>规范化候选值：去空白、去重（忽略大小写）、截断超长项、限制数量。</summary>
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

    /// <summary>
    /// 校验回答是否满足问题约束；返回 null 表示通过，否则返回可直接展示给用户的错误文案。
    /// 服务端在唤醒挂起运行之前调用，防止前端校验被绕过。
    /// </summary>
    public static string? Validate(ElicitationRequest request, ElicitationAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answer);

        string text = (answer.Answer ?? string.Empty).Trim();
        IReadOnlyList<string> selected = NormalizeSelected(answer.Selected);
        if (text.Length == 0 && selected.Count == 0)
        {
            return request.Required ? "请先选择或输入回答。" : null;
        }

        var optionValues = new HashSet<string>(
            request.Options.Select(option => option.Value),
            StringComparer.Ordinal);
        foreach (string value in selected)
        {
            if (!optionValues.Contains(value))
            {
                return $"选项“{Shorten(value)}”不在可选范围内，请重新选择。";
            }
        }

        if (!request.Multiple && selected.Count > 1)
        {
            return "该问题只允许选择一个选项。";
        }

        if (request.MaxSelections is int maxSelections && selected.Count > maxSelections)
        {
            return $"最多选择 {maxSelections} 项。";
        }

        if (selected.Count > 0 && selected.Count < Math.Max(0, request.MinSelections))
        {
            return $"至少选择 {request.MinSelections} 项。";
        }

        string joined = string.Join(", ", selected);
        bool derivedFromSelection =
            selected.Count > 0 &&
            (text.Length == 0 ||
             string.Equals(text, joined, StringComparison.Ordinal) ||
             (selected.Count == 1 && string.Equals(text, selected[0], StringComparison.Ordinal)));

        if (!request.AllowFreeText && text.Length > 0 && !derivedFromSelection)
        {
            // 只接受选项时，允许把选项的展示名作为回答回传（前端某些客户端只发 label）。
            bool matchesLabel = request.Options.Any(option =>
                string.Equals(option.Label, text, StringComparison.Ordinal) ||
                string.Equals(option.Value, text, StringComparison.Ordinal));
            if (!matchesLabel)
            {
                return "该问题只接受给定选项，请直接选择。";
            }
        }

        if (text.Length > MaxAnswerLength)
        {
            return $"回答过长，最多 {MaxAnswerLength} 个字符。";
        }

        if (!derivedFromSelection)
        {
            if (request.MinLength is int minLength && minLength > 0 && text.Length < minLength)
            {
                return $"回答至少需要 {minLength} 个字符（当前 {text.Length}）。";
            }

            if (request.MaxLength is int maxLength && maxLength > 0 && text.Length > maxLength)
            {
                return $"回答最多 {maxLength} 个字符（当前 {text.Length}）。";
            }
        }

        return null;
    }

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
    /// 注册一个待回答请求：写入会话状态并发 <c>ElicitationRequestedEvent</c>。
    /// 调用方应在注册后立刻做一次会话检查点，保证进程异常时仍能恢复。
    /// </summary>
    ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink);

    /// <summary>
    /// 等待回答。超时返回 null（并发取消事件）；调用方取消时保留会话中的待回答记录，
    /// 以便刷新后用回答接口继续。
    /// </summary>
    ValueTask<ElicitationAnswer?> WaitAsync(ElicitationTicket ticket, CancellationToken cancellationToken = default);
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
    public bool Multiple { get; init; }

    public bool Required { get; init; } = true;

    public int MinSelections { get; init; }

    public int? MaxSelections { get; init; }

    public int? MinLength { get; init; }

    public int? MaxLength { get; init; }

    public string? DefaultValue { get; init; }

    public string? Placeholder { get; init; }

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
        Multiple = this.Multiple,
        Required = this.Required,
        MinSelections = this.MinSelections,
        MaxSelections = this.MaxSelections,
        MinLength = this.MinLength,
        MaxLength = this.MaxLength,
        DefaultValue = this.DefaultValue,
        Placeholder = this.Placeholder,
    };
}

/// <summary>断流后已回答、等待续跑的记录。</summary>
public sealed record ElicitationResumeState(string Id, string Answer, DateTimeOffset At);

/// <summary>单次运行的反问开关与规则（由宿主按配置注入，便于 CLI/测试独立控制）。</summary>
public sealed class ElicitationRunOptions
{
    public IElicitationBroker? Broker { get; set; }

    /// <summary>是否在模型调用前用确定性规则做一次前置判定。</summary>
    public bool Preflight { get; set; } = true;

    /// <summary>前置判定规则；为空时使用内置规则。</summary>
    public IReadOnlyList<ElicitationRule> Rules { get; set; } = [];

    public int TimeoutSeconds { get; set; } = 300;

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
