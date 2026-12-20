using AgentHarness.Abstractions.Agent;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>反问自由回答契约：题目数量截断、选择题始终可自定义、确认题可附说明、边界校验。</summary>
public sealed class ElicitationValidationTests
{
    private static ElicitationQuestion Single(string id = "q1", bool required = true) => new(
        id,
        "你现在处于哪个阶段？",
        ElicitationTypes.Single,
        [new ElicitationOption("g1", "高一"), new ElicitationOption("g2", "高二")],
        required);

    private static ElicitationRequest Request(params ElicitationQuestion[] questions)
    {
        // 生产路径会先经 ValidateDefinition 规范化（补全 allowOther/allowFreeText），测试保持同一条路径。
        Assert.Null(ElicitationValidation.ValidateDefinition(questions, out IReadOnlyList<ElicitationQuestion> normalized));
        return new ElicitationRequest(
            "elicit_test",
            normalized[0].Question,
            normalized[0].Options,
            AllowFreeText: true)
        {
            Questions = normalized,
            Source = "tool",
        };
    }

    [Fact]
    public void Definition_AllowsSixQuestions()
    {
        var raw = Enumerable.Range(1, 6)
            .Select(index => new ElicitationQuestion($"q{index}", $"问题 {index}", ElicitationTypes.Text, []))
            .ToList();

        string? error = ElicitationValidation.ValidateDefinition(raw, out IReadOnlyList<ElicitationQuestion> normalized);

        Assert.Null(error);
        Assert.Equal(6, normalized.Count);
    }

    [Fact]
    public void Definition_TruncatesInsteadOfRejectingTooManyQuestions()
    {
        var raw = Enumerable.Range(1, 12)
            .Select(index => new ElicitationQuestion($"q{index}", $"问题 {index}", ElicitationTypes.Text, []))
            .ToList();

        string? error = ElicitationValidation.ValidateDefinition(raw, out IReadOnlyList<ElicitationQuestion> normalized);

        Assert.Null(error);
        Assert.Equal(ElicitationValidation.MaxQuestions, normalized.Count);
    }

    [Fact]
    public void Definition_ChoiceAlwaysAllowsCustomAnswer()
    {
        var raw = new List<ElicitationQuestion> { Single() };

        Assert.Null(ElicitationValidation.ValidateDefinition(raw, out IReadOnlyList<ElicitationQuestion> normalized));
        Assert.True(normalized[0].AllowOther);
        Assert.True(normalized[0].AllowFreeText);
    }

    [Fact]
    public void Answer_ChoiceAcceptsCustomTextWithoutSelection()
    {
        ElicitationRequest request = Request(Single());
        var answer = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers = [new ElicitationAnswerItem("q1", Text: "我是初三学生，准备中考")],
        };

        Assert.Null(ElicitationValidation.Validate(request, answer));
        string composed = ElicitationValidation.ComposeAnswerText(request, answer);
        Assert.Contains("我是初三学生", composed, StringComparison.Ordinal);
    }

    [Fact]
    public void Answer_RequiredChoiceRejectsBlank()
    {
        ElicitationRequest request = Request(Single());
        var answer = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers = [new ElicitationAnswerItem("q1")],
        };

        string? error = ElicitationValidation.Validate(request, answer);
        Assert.NotNull(error);
        Assert.Contains("请先选择或输入", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Answer_OptionalQuestionCanBeSkipped()
    {
        ElicitationRequest request = Request(Single(required: false));
        var answer = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers = [new ElicitationAnswerItem("q1")],
        };

        Assert.Null(ElicitationValidation.Validate(request, answer));
    }

    [Fact]
    public void Answer_ConfirmAcceptsNoteAndComposesIt()
    {
        ElicitationRequest request = Request(new ElicitationQuestion(
            "q1", "是否按此计划执行？", ElicitationTypes.Confirm, []));
        var answer = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers = [new ElicitationAnswerItem("q1", Text: "只在周末执行", Selected: ["yes"])],
        };

        Assert.Null(ElicitationValidation.Validate(request, answer));
        string composed = ElicitationValidation.ComposeAnswerText(request, answer);
        Assert.Contains("是", composed, StringComparison.Ordinal);
        Assert.Contains("只在周末执行", composed, StringComparison.Ordinal);
    }

    [Fact]
    public void Answer_CustomTextLengthBoundary()
    {
        ElicitationRequest request = Request(Single());
        var ok = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers =
            [
                new ElicitationAnswerItem(
                    "q1",
                    OtherSelected: true,
                    OtherText: new string('字', ElicitationValidation.MaxOtherLength)),
            ],
        };
        var tooLong = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers =
            [
                new ElicitationAnswerItem(
                    "q1",
                    OtherSelected: true,
                    OtherText: new string('字', ElicitationValidation.MaxOtherLength + 1)),
            ],
        };

        Assert.Null(ElicitationValidation.Validate(request, ok));
        Assert.NotNull(ElicitationValidation.Validate(request, tooLong));
    }

    [Fact]
    public void Answer_UnknownSelectedValueIsRejectedButFreeTextIsNot()
    {
        ElicitationRequest request = Request(Single());
        var unknown = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers = [new ElicitationAnswerItem("q1", Selected: ["not-an-option"])],
        };
        var freeText = new ElicitationAnswer("elicit_test", string.Empty)
        {
            Answers = [new ElicitationAnswerItem("q1", Text: "选项都不符合，我是复读生")],
        };

        Assert.NotNull(ElicitationValidation.Validate(request, unknown));
        Assert.Null(ElicitationValidation.Validate(request, freeText));
    }

    [Fact]
    public void Definition_TextQuestionStaysFreeInput()
    {
        var raw = new List<ElicitationQuestion>
        {
            new("q1", "请描述你的薄弱环节", ElicitationTypes.Text, [], true, MaxLength: 200),
        };

        Assert.Null(ElicitationValidation.ValidateDefinition(raw, out IReadOnlyList<ElicitationQuestion> normalized));
        Assert.True(normalized[0].AllowFreeText);
        Assert.Empty(normalized[0].Options);
    }
}
