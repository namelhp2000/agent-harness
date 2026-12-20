using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Tools;

namespace AgentHarness.Cli;

/// <summary>反问 / 澄清（elicitation）自测：判定规则、前置暂停、工具路径、超时。</summary>
internal static partial class SelfTestRunner
{
    /// <summary>测试替身：立即返回预设回答（null 表示超时/跳过），并记录收到的请求。</summary>
    private sealed class StubElicitationBroker : IElicitationBroker
    {
        private readonly string? _answer;
        private readonly bool _enabled;
        private readonly IReadOnlyList<string>? _selected;
        private readonly bool _otherSelected;
        private readonly string? _otherText;
        private readonly IReadOnlyList<ElicitationAnswerItem>? _answers;

        public StubElicitationBroker(
            string? answer,
            bool enabled = true,
            IReadOnlyList<string>? selected = null,
            bool otherSelected = false,
            string? otherText = null,
            IReadOnlyList<ElicitationAnswerItem>? answers = null)
        {
            this._answer = answer;
            this._enabled = enabled;
            this._selected = selected;
            this._otherSelected = otherSelected;
            this._otherText = otherText;
            this._answers = answers;
        }

        public List<ElicitationRequest> Requests { get; } = [];

        public bool Enabled => this._enabled;

        public ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink)
        {
            this.Requests.Add(request);
            sink.Emit(new UserInputRequestedEvent(
                request.Id,
                request.Title,
                request.EffectiveQuestions(),
                request.TimeoutSeconds,
                request.Source)
            {
                Reason = request.Reason,
                CallId = request.CallId,
            });
            return new ElicitationTicket(request, session, sink);
        }

        public ValueTask<ElicitationAnswer?> WaitAsync(
            ElicitationTicket ticket,
            CancellationToken cancellationToken = default)
        {
            if (this._answer is null)
            {
                ticket.Sink.Emit(new UserInputCancelledEvent(ticket.Request.Id, "timeout"));
                return new ValueTask<ElicitationAnswer?>((ElicitationAnswer?)null);
            }

            var answer = new ElicitationAnswer(ticket.Request.Id, this._answer, this._selected)
            {
                OtherSelected = this._otherSelected,
                OtherText = this._otherText,
                Answers = this._answers,
            };
            ticket.Sink.Emit(new UserInputResolvedEvent(
                ticket.Request.Id,
                ElicitationValidation.ComposeAnswerText(ticket.Request, answer),
                ticket.Request.Source)
            {
                Answers = ElicitationValidation.ResolveItems(ticket.Request, answer),
                Selected = this._selected,
                OtherSelected = this._otherSelected,
                OtherText = this._otherText,
            });
            return new ValueTask<ElicitationAnswer?>(answer);
        }
    }

    private static Task TestElicitationDetectorAsync()
    {
        Assert(ElicitationDetector.Detect("帮我优化一下", null) is not null, "缺少对象的短句应触发反问");
        Assert(ElicitationDetector.Detect("帮我优化 README 的安装章节", null) is null, "给出对象后不应触发");
        Assert(ElicitationDetector.Detect("把这段内容写入文件", null) is not null, "写文件缺少目标应触发");
        Assert(ElicitationDetector.Detect("把这段内容写入文件 notes.md", null) is null, "给出文件名后不应触发");
        Assert(ElicitationDetector.Detect("现在几点了？", null) is null, "无关请求不应触发");

        ElicitationRule custom = new(
            "custom",
            ["导出"],
            ["csv", "xlsx"],
            "要导出成什么格式？",
            ["csv", "xlsx"]);
        Assert(
            ElicitationDetector.Detect("帮我导出一下", [custom])?.Question == "要导出成什么格式？",
            "自定义规则应生效");
        Assert(
            ElicitationDetector.Detect("帮我导出 csv", [custom]) is null,
            "自定义规则缺槽满足后不应触发");
        return Task.CompletedTask;
    }

    private static async Task TestElicitationPreflightAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("已按 README 安装章节优化。");
        var broker = new StubElicitationBroker("优化 README 的安装章节");
        var events = new List<AgentEvent>();
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions
        {
            EnableCompaction = false,
        }, logger);
        var session = new AgentSession { SessionId = "elicit-preflight" };

        AgentResponse response = await agent.RunAsync(
            [ChatMessage.User("帮我优化一下")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(events.Add),
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = true },
            },
            CancellationToken.None);

        Assert(broker.Requests.Count == 1, "应发起一次反问");
        Assert(broker.Requests[0].Source == "preflight", "来源应为 preflight");
        Assert(events.OfType<UserInputRequestedEvent>().Any(), "应发出 user_input 请求事件");
        Assert(events.OfType<UserInputResolvedEvent>().Any(), "应发出回答事件");
        Assert(
            session.ChatHistory.Any(message => message.Role == ChatRole.Assistant && message.Text == broker.Requests[0].Question),
            "问题应写入会话历史");
        Assert(
            session.ChatHistory.Any(message => message.Role == ChatRole.User && message.Text.Contains("README")),
            "回答应作为用户消息写入会话历史");
        Assert(client.Requests.Count == 1, "回答后应继续调用模型一次");
        Assert(
            client.Requests[0].Any(message => message.Role == ChatRole.User && message.Text.Contains("README")),
            "模型请求应包含澄清回答");
        Assert(
            response.Messages.Any(message => message.Text.Contains("已按 README")),
            "应返回模型最终回答");
    }

    private static async Task TestElicitationToolAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTool("ask_user", """{"question":"目标是什么？","options":["只做演示","按默认范围处理"],"allowFreeText":true}""")
            .ThenText("已按你的回答继续。");
        var broker = new StubElicitationBroker("按默认范围处理");
        var options = new ChatClientAgentOptions { EnableCompaction = false };
        options.Tools.Add(ElicitationTools.CreateAskUserTool());
        var agent = new ChatClientAgent(client, options, logger);
        var session = new AgentSession { SessionId = "elicit-tool" };
        var events = new List<AgentEvent>();

        AgentResponse response = await agent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(events.Add),
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = false },
            },
            CancellationToken.None);

        Assert(broker.Requests.Count == 1, "ask_user 应发起一次反问");
        Assert(broker.Requests[0].Source == "tool", "来源应为 tool");
        Assert(broker.Requests[0].Options.Count == 2, "应携带两个候选项");

        FunctionResultContent? result = session.ChatHistory
            .SelectMany(message => message.FunctionResults)
            .FirstOrDefault();
        Assert(result is not null, "工具结果应写入历史");
        Assert(result!.Result.Contains("按默认范围处理"), "回答应回填到工具结果");
        Assert(
            response.Messages.Any(message => message.Text.Contains("已按你的回答继续")),
            "应继续生成最终回答");
        Assert(client.Requests.Count == 2, "工具调用后应再调用模型一次");
    }

    private static async Task TestElicitationTimeoutAsync(IHarnessLogger logger)
    {
        var client = new ScriptedChatClient();
        var broker = new StubElicitationBroker(null);
        var events = new List<AgentEvent>();
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions { EnableCompaction = false }, logger);
        var session = new AgentSession { SessionId = "elicit-timeout" };

        await agent.RunAsync(
            [ChatMessage.User("帮我整理一下")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(events.Add),
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = true },
            },
            CancellationToken.None);

        Assert(client.Requests.Count == 0, "未回答时本轮不应调用模型");
        Assert(session.ChatHistory.Count == 2, "历史应包含用户问题与助手反问");
        Assert(events.OfType<UserInputCancelledEvent>().Any(item => item.Reason == "timeout"), "应发出超时事件");
        Assert(events.OfType<WarningEvent>().Any(item => item.Message.Contains("未收到澄清回答")), "应给出警告");
    }

    private static async Task TestElicitationDisabledAsync(IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("直接回答。");
        var broker = new StubElicitationBroker("不应被使用");
        var events = new List<AgentEvent>();
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions { EnableCompaction = false }, logger);
        var session = new AgentSession { SessionId = "elicit-disabled" };

        AgentResponse response = await agent.RunAsync(
            [ChatMessage.User("帮我优化一下")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(events.Add),
                Elicitation = null,
            },
            CancellationToken.None);

        Assert(broker.Requests.Count == 0, "关闭反问后不应提问");
        Assert(!events.OfType<UserInputRequestedEvent>().Any(), "关闭反问后不应发出请求事件");
        Assert(response.Messages.Any(message => message.Text == "直接回答。"), "应直接返回模型回答");
    }

    /// <summary>结构化约束：必填 / 多选上限 / 选项合法性 / 长度 / 规范化的边界。</summary>
    private static Task TestElicitationSchemaAsync()
    {
        var multi = new ElicitationRequest("e1", "选几个", [new("a"), new("b"), new("c")], true, 300)
        {
            Multiple = true,
            Required = true,
            MinSelections = 1,
            MaxSelections = 2,
            MinLength = 2,
            MaxLength = 5,
        };

        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "a", ["a"])) is null,
            "单个合法选项应通过");
        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "", ["a", "b"])) is null,
            "两个选项在上限内应通过");
        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "a", ["a", "x"])) is not null,
            "不在候选内的选项应拒绝");
        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "a", ["a", "b", "c"])) is not null,
            "超过多选上限应拒绝");
        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "", [])) is not null,
            "必填问题空回答应拒绝");
        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "x", [])) is not null,
            "短于最小长度应拒绝");
        Assert(ElicitationValidation.Validate(multi, new ElicitationAnswer("e1", "abcdef", [])) is not null,
            "超过最大长度应拒绝");

        var single = new ElicitationRequest("e2", "选一个", [new("a"), new("b")], false, 300);
        Assert(ElicitationValidation.Validate(single, new ElicitationAnswer("e2", "", ["a", "zzz"])) is not null,
            "单选不在候选内的选项应拒绝");
        Assert(ElicitationValidation.Validate(single, new ElicitationAnswer("e2", "自由文本", [])) is not null,
            "不允许自由输入时应拒绝任意文本");
        Assert(ElicitationValidation.Validate(single, new ElicitationAnswer("e2", "a", ["a"])) is null,
            "单选合法值应通过");

        ElicitationRequest optional = multi with { Required = false };
        Assert(ElicitationValidation.Validate(optional, new ElicitationAnswer("e1", "", [])) is null,
            "非必填问题允许空回答");

        IReadOnlyList<string> normalized = ElicitationValidation.NormalizeOptionValues(
            [" 重复 ", "重复", "", "选项", new string('x', 200)]);
        Assert(normalized.Count == 3, "选项应去空白 / 去重 / 丢弃空值");
        Assert(normalized[0] == "重复", "选项应保留首个非空值");
        Assert(normalized[2].Length == ElicitationValidation.MaxOptionLength, "超长选项应截断到上限");

        IReadOnlyList<string> normalizedMany = ElicitationValidation.NormalizeOptionValues(
            Enumerable.Range(0, 40).Select(index => $"opt-{index}"));
        Assert(normalizedMany.Count == ElicitationValidation.MaxOptionCount, "选项数量应限制在上限");

        IReadOnlyList<string> selected = ElicitationValidation.NormalizeSelected([" a ", "a", "", "b"]);
        Assert(selected.Count == 2 && selected[0] == "a", "已选项应去空白并按顺序去重");
        return Task.CompletedTask;
    }

    /// <summary>工具兜底：模型乱填参数（重复/超量/空题/未知题型）返回可读错误，不击穿到前端；关闭时不提问。</summary>
    private static async Task TestElicitationToolGuardsAsync(IHarnessLogger logger)
    {
        var duplicateOptions = new List<string> { " 重复 ", "重复", "另一个" };
        (int requests, string duplicateError) = await RunRawAskUserAsync(
            JsonSerializer.Serialize(new { question = "请选择范围", options = duplicateOptions, allowFreeText = false, multiple = true }),
            logger);
        Assert(requests == 0, "重复选项不应发起提问");
        Assert(duplicateError.Contains("重复", StringComparison.Ordinal), "重复选项应返回可读错误：" + duplicateError);

        var tooManyOptions = Enumerable.Range(0, 30).Select(index => $"选项{index}").ToList();
        (int tooManyRequests, string tooManyError) = await RunRawAskUserAsync(
            JsonSerializer.Serialize(new { question = "选一个", options = tooManyOptions }),
            logger);
        Assert(tooManyRequests == 0, "超量选项不应发起提问");
        Assert(tooManyError.Contains("最多 20 个", StringComparison.Ordinal), "超量选项应返回上限错误：" + tooManyError);

        (int emptyRequests, string emptyError) = await RunRawAskUserAsync(
            """{"question":"   ","options":["a","b"]}""",
            logger);
        Assert(emptyRequests == 0, "空问题不应发起提问");
        Assert(emptyError.Contains("题面不能为空", StringComparison.Ordinal), "空问题应返回可读错误：" + emptyError);

        (int unknownRequests, string unknownError) = await RunRawAskUserAsync(
            """{"questions":[{"question":"选一个","type":"dropdown","options":["a","b"]}]}""",
            logger);
        Assert(unknownRequests == 0, "未知题型不应发起提问");
        Assert(unknownError.Contains("不支持", StringComparison.Ordinal), "未知题型应返回可读错误：" + unknownError);

        (int missingRequests, string missingError) = await RunRawAskUserAsync(
            """{"questions":[{"question":"选一个","type":"single","options":[]}]}""",
            logger);
        Assert(missingRequests == 0, "空选项的选择题不应发起提问");
        Assert(missingError.Contains("至少需要一个选项", StringComparison.Ordinal), "空选项应返回可读错误：" + missingError);

        var disabledClient = new ScriptedChatClient()
            .ThenCallTool("ask_user", """{"question":"目标是什么？"}""")
            .ThenText("已基于假设继续。");
        var disabledBroker = new StubElicitationBroker("a", enabled: false);
        var disabledAgentOptions = new ChatClientAgentOptions { EnableCompaction = false };
        disabledAgentOptions.Tools.Add(ElicitationTools.CreateAskUserTool());
        var disabledAgent = new ChatClientAgent(disabledClient, disabledAgentOptions, logger);
        var disabledSession = new AgentSession { SessionId = "elicit-tool-disabled" };

        await disabledAgent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            disabledSession,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                Elicitation = new ElicitationRunOptions { Broker = disabledBroker, Preflight = false },
            },
            CancellationToken.None);

        Assert(disabledBroker.Requests.Count == 0, "broker 关闭时不应发起提问");
        Assert(disabledSession.ChatHistory.SelectMany(message => message.FunctionResults)
            .Any(result => result.Result.Contains("未启用反问机制")), "关闭时应把原因回填给模型");
    }

    /// <summary>
    /// 「其他」答案模型：必须填写、计入选择数量、单选取舍、长度上限、
    /// 未开放时拒绝，以及写回模型的组合文本。
    /// </summary>
    private static Task TestElicitationOtherAsync()
    {
        var single = new ElicitationRequest("e4", "选一个或自定义", [new("a"), new("b")], false, 300)
        {
            AllowOther = true,
            OtherLabel = "其它",
        };

        ElicitationAnswer otherAnswer = new("e4", string.Empty) { OtherSelected = true, OtherText = "混合云" };
        Assert(ElicitationValidation.Validate(single, new ElicitationAnswer("e4", "", ["a"])) is null,
            "普通单选项应通过");
        Assert(ElicitationValidation.Validate(single, otherAnswer) is null,
            "只选「其他」并填写内容应通过");

        string? emptyOther = ElicitationValidation.Validate(
            single,
            new ElicitationAnswer("e4", "") { OtherSelected = true });
        Assert(emptyOther is not null && emptyOther.Contains("需要填写"), "选了「其他」未填写应拒绝");

        Assert(ElicitationValidation.Validate(
                single,
                new ElicitationAnswer("e4", "", ["a"]) { OtherSelected = true, OtherText = "混合云" }) is null,
            "单选问题里「其他」与选项同时提交时以自定义为准，不判成多选");

        var noOther = new ElicitationRequest("e5", "选一个", [new("a")], false, 300);
        Assert(ElicitationValidation.Validate(
                noOther,
                new ElicitationAnswer("e5", "") { OtherSelected = true, OtherText = "x" }) is not null,
            "未开放「其他」时应拒绝");

        Assert(ElicitationValidation.Validate(
                single,
                new ElicitationAnswer("e5", "")
                {
                    OtherSelected = true,
                    OtherText = new string('x', ElicitationValidation.MaxOtherLength + 1),
                }) is not null,
            "「其他」内容超过长度上限应拒绝");

        // 数量上限把「其他」计入：两项上限时「一个选项 + 其他」合法，两个选项 + 其他超限。
        var multi = new ElicitationRequest("e6", "选几个", [new("a"), new("b"), new("c")], false, 300)
        {
            Multiple = true,
            MinSelections = 1,
            MaxSelections = 2,
            AllowOther = true,
        };
        Assert(ElicitationValidation.Validate(
                multi,
                new ElicitationAnswer("e6", "", ["a"]) { OtherSelected = true, OtherText = "自定义" }) is null,
            "「其他」应计入数量并落在一项选项 + 其他");
        Assert(ElicitationValidation.Validate(
                multi,
                new ElicitationAnswer("e6", "", ["a", "b"]) { OtherSelected = true, OtherText = "自定义" }) is not null,
            "选项 + 其他超过数量上限应拒绝");

        var minTwo = multi with { MinSelections = 2 };
        Assert(ElicitationValidation.Validate(
                minTwo,
                new ElicitationAnswer("e6", "") { OtherSelected = true, OtherText = "自定义" }) is not null,
            "「其他」单独一项不满足最小选择数");

        string composed = ElicitationValidation.ComposeAnswerText(
            single,
            new ElicitationAnswer("e4", "", ["a"]) { OtherSelected = true, OtherText = "混合云" });
        Assert(composed.Contains("已选：a", StringComparison.Ordinal), "组合文本应包含选中项");
        Assert(composed.Contains("其它：混合云", StringComparison.Ordinal), "组合文本应包含「其他」内容");

        Assert(
            ElicitationValidation.ComposeAnswerText(single, new ElicitationAnswer("e4", " 直接回答 ")) == "直接回答",
            "纯文本回答应原样写回（去首尾空白）");
        Assert(
            ElicitationValidation.ComposeAnswerText(single, otherAnswer).Contains("其它：混合云", StringComparison.Ordinal),
            "只选「其他」时组合文本应包含自定义内容");
        Assert(!otherAnswer.IsEmpty, "只选「其他」的回答不应视为空");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 四种形态的工具归一化：纯文本 / 单选 / 多选 / 带「其他」，
    /// 并检查回答回填到工具结果时的文本（含「其他」缺失的拦截）。
    /// </summary>
    private static async Task TestElicitationFormsAsync(IHarnessLogger logger)
    {
        (ElicitationRequest textRequest, string textResult) = await RunAskUserAsync(
            """{"question":"描述范围","allowFreeText":true,"maxLength":120}""",
            "登录页表单校验", null, false, null, logger);
        Assert(textRequest.Options.Count == 0 && textRequest.AllowFreeText, "纯文本形态应没有选项且允许输入");
        Assert(!textRequest.AllowOther, "没有选项时不应出现「其他」");
        Assert(textResult.Contains("登录页表单校验", StringComparison.Ordinal), "纯文本回答应回填到工具结果");

        (ElicitationRequest singleRequest, string singleResult) = await RunAskUserAsync(
            """{"question":"选目标","options":["修缺陷","加功能"],"allowFreeText":false,"multiple":false}""",
            string.Empty, ["加功能"], false, null, logger);
        Assert(!singleRequest.Multiple && singleRequest.MaxSelections == 1, "单选形态应限制为一个选项");
        Assert(singleRequest.AllowFreeText, "选择题始终允许自定义回答（自由输入）");
        Assert(singleResult.Contains("已选：加功能", StringComparison.Ordinal), "单选回答应回填选中项");

        (ElicitationRequest multiRequest, string multiResult) = await RunAskUserAsync(
            """{"question":"选模块","options":["前端","后端","数据库"],"multiple":true,"allowFreeText":false}""",
            string.Empty, ["前端", "后端"], false, null, logger);
        Assert(multiRequest.Multiple && multiRequest.MinSelections == 1, "多选形态应有最小选择数");
        Assert(multiResult.Contains("已选：前端、后端", StringComparison.Ordinal), "多选回答应回填全部选中项");

        (ElicitationRequest otherRequest, string otherResult) = await RunAskUserAsync(
            """{"question":"选环境","options":["测试","预发"],"multiple":false,"allowFreeText":false,"allowOther":true,"otherLabel":"其他环境"}""",
            string.Empty, null, true, "混合云", logger);
        Assert(otherRequest.AllowOther && otherRequest.OtherLabel == "其他环境", "「其他」与展示名应保留");
        Assert(otherResult.Contains("其他环境：混合云", StringComparison.Ordinal), "「其他」内容应回填到工具结果");

        (_, string missingOtherResult) = await RunAskUserAsync(
            """{"question":"选环境","options":["测试","预发"],"allowOther":true}""",
            string.Empty, null, true, null, logger);
        Assert(missingOtherResult.Contains("需要填写", StringComparison.Ordinal), "选了「其他」未填写应被工具拦截");

        (_, string combinedResult) = await RunAskUserAsync(
            """{"question":"选环境","options":["测试","预发"],"allowOther":true}""",
            string.Empty, ["测试"], true, "混合云", logger);
        Assert(combinedResult.Contains("已选：测试", StringComparison.Ordinal) &&
               combinedResult.Contains("混合云", StringComparison.Ordinal),
            "单选里选项与「其他」同时提交时应以自定义为准并回填两者");

        (ElicitationRequest noOptionOther, _) = await RunAskUserAsync(
            """{"question":"说明范围","allowOther":true,"allowFreeText":false}""",
            "范围说明", null, false, null, logger);
        Assert(!noOptionOther.AllowOther && noOptionOther.AllowFreeText,
            "没有选项时「其他」应退化为自由输入");
    }

    /// <summary>用原始 JSON 调用一次 ask_user，返回（实际发起的提问数，工具结果文本）。</summary>
    private static async Task<(int Requests, string Result)> RunRawAskUserAsync(string rawArguments, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("ask_user", rawArguments).ThenText("已继续。");
        var broker = new StubElicitationBroker("a");
        var options = new ChatClientAgentOptions { EnableCompaction = false };
        options.Tools.Add(ElicitationTools.CreateAskUserTool());
        var agent = new ChatClientAgent(client, options, logger);
        var session = new AgentSession { SessionId = "elicit-guards-" + Guid.NewGuid().ToString("N")[..6] };

        await agent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = false },
            },
            CancellationToken.None);

        string result = session.ChatHistory
            .SelectMany(message => message.FunctionResults)
            .LastOrDefault()?.Result ?? string.Empty;
        return (broker.Requests.Count, result);
    }

    /// <summary>跑一次 ask_user 工具调用，返回请求与工具结果文本。</summary>
    private static async Task<(ElicitationRequest Request, string Result)> RunAskUserAsync(
        string toolArguments,
        string answer,
        IReadOnlyList<string>? selected,
        bool otherSelected,
        string? otherText,
        IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("ask_user", toolArguments).ThenText("已继续。");
        var broker = new StubElicitationBroker(
            answer,
            selected: selected,
            otherSelected: otherSelected,
            otherText: otherText);
        var options = new ChatClientAgentOptions { EnableCompaction = false };
        options.Tools.Add(ElicitationTools.CreateAskUserTool());
        var agent = new ChatClientAgent(client, options, logger);
        var session = new AgentSession { SessionId = "elicit-forms-" + Guid.NewGuid().ToString("N")[..6] };

        await agent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = false },
            },
            CancellationToken.None);

        string result = session.ChatHistory
            .SelectMany(message => message.FunctionResults)
            .FirstOrDefault()?.Result ?? string.Empty;
        return (broker.Requests.Single(), result);
    }

    /// <summary>多题表单：单选 + 多选 + 文本 + 确认，逐题答案回填与检查点。</summary>
    private static async Task TestUserInputMultiQuestionAsync(IHarnessLogger logger)
    {
        const string rawArguments = """
        {"title":"发布前确认","questions":[
          {"id":"goal","question":"本次发布目标？","type":"single",
           "options":[{"value":"fix","label":"修缺陷"},{"value":"feature","label":"加功能"}],"required":true},
          {"id":"mods","question":"涉及哪些模块？","type":"multi",
           "options":["前端","后端"],"minSelections":1,"maxSelections":2,"required":true},
          {"id":"note","question":"补充说明","type":"text","required":false,"maxLength":20},
          {"id":"ok","question":"确认发布？","type":"confirm","required":true}
        ]}
        """;
        var answers = new List<ElicitationAnswerItem>
        {
            new("goal", null, ["fix"]),
            new("mods", null, ["前端", "后端"]),
            new("note", "灰度 10%"),
            new("ok", null, ["yes"]),
        };
        var client = new ScriptedChatClient().ThenCallTool("ask_user", rawArguments).ThenText("已按确认继续。");
        var broker = new StubElicitationBroker(string.Empty, answers: answers);
        var options = new ChatClientAgentOptions { EnableCompaction = false };
        options.Tools.Add(ElicitationTools.CreateAskUserTool());
        var agent = new ChatClientAgent(client, options, logger);
        var session = new AgentSession { SessionId = "user-input-multi" };
        int checkpoints = 0;

        AgentResponse response = await agent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                CheckpointAsync = (_, _) =>
                {
                    checkpoints++;
                    return Task.CompletedTask;
                },
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = false },
            },
            CancellationToken.None);

        ElicitationRequest request = broker.Requests.Single();
        Assert(request.Questions.Count == 4, "应携带 4 道题");
        Assert(request.Questions.Select(question => question.Type).SequenceEqual(["single", "multi", "text", "confirm"]),
            "题型应保持 single/multi/text/confirm 顺序");
        Assert(request.Title == "发布前确认", "表单标题应保留");
        Assert(request.Questions[1].MaxSelections == 2, "多选上限应保留");
        Assert(request.Questions[0].Options[0].Label == "修缺陷", "选项展示名应保留");

        string result = session.ChatHistory
            .SelectMany(message => message.FunctionResults)
            .FirstOrDefault()?.Result ?? string.Empty;
        Assert(result.Contains("1. 本次发布目标？", StringComparison.Ordinal), "多题回答应按题号回填：" + result);
        Assert(result.Contains("已选：修缺陷", StringComparison.Ordinal), "单选答案应按展示名回填");
        Assert(result.Contains("已选：前端、后端", StringComparison.Ordinal), "多选答案应回填");
        Assert(result.Contains("灰度 10%", StringComparison.Ordinal), "文本答案应回填");
        Assert(result.Contains("是", StringComparison.Ordinal), "确认答案应回填");
        Assert(checkpoints >= 2, "ask_user 挂起前应额外落一次检查点（实际 " + checkpoints + " 次）");
        Assert(response.Messages.Any(message => message.Text.Contains("已按确认继续")), "回答后应继续生成最终回答");
    }

    /// <summary>严格校验：未知题型 / 重复与空选项 / 缺题 / 可选空答案 / 多题缺答与未知题号。</summary>
    private static Task TestUserInputValidationAsync()
    {
        static ElicitationQuestion Question(string id, string type, params string[] options)
            => new(id, "题面 " + id, type, options.Select(option => new ElicitationOption(option)).ToList());

        Assert(
            ElicitationValidation.ValidateDefinition([Question("q1", "dropdown", "a")], out _)
                ?.Contains("不支持", StringComparison.Ordinal) == true,
            "未知题型应拒绝");
        Assert(
            ElicitationValidation.ValidateDefinition([Question("q1", "single", "a", "a")], out _)
                ?.Contains("重复", StringComparison.Ordinal) == true,
            "重复选项应拒绝");
        Assert(
            ElicitationValidation.ValidateDefinition(
                [new ElicitationQuestion("q1", "题面", "single", [new(" "), new("a")])],
                out _)?.Contains("空选项", StringComparison.Ordinal) == true,
            "空选项应拒绝");
        Assert(
            ElicitationValidation.ValidateDefinition([Question("q1", "text", "a")], out _)
                ?.Contains("不接受 options", StringComparison.Ordinal) == true,
            "文本题不应接受选项");
        Assert(
            ElicitationValidation.ValidateDefinition([Question("q1", "confirm", "yes")], out _)
                ?.Contains("不接受 options", StringComparison.Ordinal) == true,
            "确认题不应接受选项");
        Assert(
            ElicitationValidation.ValidateDefinition(
                Enumerable.Range(0, ElicitationValidation.MaxQuestions + 1)
                    .Select(index => Question($"q{index}", "text"))
                    .ToList(),
                out IReadOnlyList<ElicitationQuestion> truncated) is null &&
            truncated.Count == ElicitationValidation.MaxQuestions,
            "超过题目数量上限应截断到上限而不是整条拒绝");
        Assert(
            ElicitationValidation.ValidateDefinition(
                [new ElicitationQuestion("q1", "题面", "single", [new("a")], DefaultValue: "b")],
                out _)?.Contains("不在选项内", StringComparison.Ordinal) == true,
            "默认值不在选项内应拒绝");

        Assert(
            ElicitationValidation.ValidateDefinition(
                [
                    Question("goal", "single", "fix", "feature"),
                    new ElicitationQuestion("note", "说明", "text", [], Required: false),
                ],
                out IReadOnlyList<ElicitationQuestion> normalized) is null,
            "合法多题定义应通过");
        Assert(normalized[0].MaxSelections == 1 && normalized[0].MinSelections == 0, "单选题应被约束为最多一项");

        var request = new ElicitationRequest("form1", string.Empty, [], true, 300) { Questions = normalized };
        Assert(
            ElicitationValidation.Validate(request, new ElicitationAnswer("form1", string.Empty)
            {
                Answers = [new ElicitationAnswerItem("goal", null, ["fix"])],
            }) is null,
            "可选文本题缺省应通过");
        Assert(
            ElicitationValidation.Validate(request, new ElicitationAnswer("form1", string.Empty)
            {
                Answers = [new ElicitationAnswerItem("goal", null, ["bad"])],
            })?.Contains("不在可选范围", StringComparison.Ordinal) == true,
            "未知选项应拒绝");
        Assert(
            ElicitationValidation.Validate(request, new ElicitationAnswer("form1", string.Empty)
            {
                Answers = [new ElicitationAnswerItem("goal", null, ["fix"]), new ElicitationAnswerItem("ghost", "x")],
            })?.Contains("不存在的问题", StringComparison.Ordinal) == true,
            "未知题号应拒绝");

        var requiredTwo = new ElicitationRequest("form2", string.Empty, [], true, 300)
        {
            Questions =
            [
                Question("a", "single", "x"),
                Question("b", "text"),
            ],
        };
        Assert(
            ElicitationValidation.Validate(requiredTwo, new ElicitationAnswer("form2", string.Empty)
            {
                Answers = [new ElicitationAnswerItem("a", null, ["x"])],
            })?.Contains("第 2 题", StringComparison.Ordinal) == true,
            "多题缺少必答项应指出题号");

        var confirm = new ElicitationRequest("c1", "确认？", [], true, 300)
        {
            Questions = [new ElicitationQuestion("ok", "确认？", "confirm", [])],
        };
        Assert(ElicitationValidation.Validate(confirm, new ElicitationAnswer("c1", string.Empty) { Selected = ["yes"] }) is null,
            "确认题 yes 应通过");
        Assert(ElicitationValidation.Validate(confirm, new ElicitationAnswer("c1", string.Empty) { Selected = ["maybe"] }) is not null,
            "确认题非法值应拒绝");
        Assert(
            ElicitationValidation.ComposeAnswerText(confirm, new ElicitationAnswer("c1", string.Empty) { Selected = ["no"] }) == "否",
            "确认题组合文本应为是/否");

        var optionalText = new ElicitationRequest("t1", "说明", [], true, 300)
        {
            Questions = [new ElicitationQuestion("note", "说明", "text", [], Required: false)],
        };
        Assert(ElicitationValidation.Validate(optionalText, new ElicitationAnswer("t1", string.Empty)) is null,
            "可选文本题允许空答案（不再强制跳过整轮）");
        return Task.CompletedTask;
    }
}
