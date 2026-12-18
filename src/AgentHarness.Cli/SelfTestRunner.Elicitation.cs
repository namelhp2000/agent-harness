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

        public StubElicitationBroker(string? answer, bool enabled = true)
        {
            this._answer = answer;
            this._enabled = enabled;
        }

        public List<ElicitationRequest> Requests { get; } = [];

        public bool Enabled => this._enabled;

        public ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink)
        {
            this.Requests.Add(request);
            sink.Emit(new ElicitationRequestedEvent(
                request.Id,
                request.Question,
                request.Options,
                request.AllowFreeText,
                request.TimeoutSeconds,
                request.Source)
            {
                Reason = request.Reason,
                Multiple = request.Multiple,
                Required = request.Required,
                MinSelections = request.MinSelections,
                MaxSelections = request.MaxSelections,
                MinLength = request.MinLength,
                MaxLength = request.MaxLength,
                DefaultValue = request.DefaultValue,
                Placeholder = request.Placeholder,
            });
            return new ElicitationTicket(request, session, sink);
        }

        public ValueTask<ElicitationAnswer?> WaitAsync(
            ElicitationTicket ticket,
            CancellationToken cancellationToken = default)
        {
            if (this._answer is null)
            {
                ticket.Sink.Emit(new ElicitationCancelledEvent(ticket.Request.Id, "timeout"));
                return new ValueTask<ElicitationAnswer?>((ElicitationAnswer?)null);
            }

            var answer = new ElicitationAnswer(ticket.Request.Id, this._answer);
            ticket.Sink.Emit(new ElicitationAnsweredEvent(ticket.Request.Id, answer.Answer, ticket.Request.Source));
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
        Assert(events.OfType<ElicitationRequestedEvent>().Any(), "应发出 elicitation 请求事件");
        Assert(events.OfType<ElicitationAnsweredEvent>().Any(), "应发出回答事件");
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
        Assert(events.OfType<ElicitationCancelledEvent>().Any(item => item.Reason == "timeout"), "应发出超时事件");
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
        Assert(!events.OfType<ElicitationRequestedEvent>().Any(), "关闭反问后不应发出请求事件");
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
        Assert(ElicitationValidation.Validate(single, new ElicitationAnswer("e2", "", ["a", "b"])) is not null,
            "单选问题不能提交多个选项");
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

    /// <summary>工具兜底：模型乱填参数（重复/超量/空问题）不会击穿到前端；关闭时不提问。</summary>
    private static async Task TestElicitationToolGuardsAsync(IHarnessLogger logger)
    {
        var toolOptions = new List<string> { " 重复 ", "重复" };
        for (int index = 0; index < 30; index++)
        {
            toolOptions.Add($"选项{index}");
        }

        string rawArguments = JsonSerializer.Serialize(new
        {
            question = "请选择范围",
            options = toolOptions,
            allowFreeText = false,
            multiple = true,
            maxLength = 999999,
            defaultValue = " 选项0 ",
            placeholder = " 输入范围 ",
        });

        var client = new ScriptedChatClient().ThenCallTool("ask_user", rawArguments).ThenText("已继续。");
        var broker = new StubElicitationBroker("重复");
        var agentOptions = new ChatClientAgentOptions { EnableCompaction = false };
        agentOptions.Tools.Add(ElicitationTools.CreateAskUserTool());
        var agent = new ChatClientAgent(client, agentOptions, logger);
        var session = new AgentSession { SessionId = "elicit-guards" };

        await agent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            session,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                Elicitation = new ElicitationRunOptions { Broker = broker, Preflight = false },
            },
            CancellationToken.None);

        ElicitationRequest request = broker.Requests.Single();
        Assert(request.Options.Count == ElicitationValidation.MaxOptionCount, "超量选项应截断到上限");
        Assert(request.Options[0].Value == "重复", "重复选项应去重并保留首个");
        Assert(request.Options.Select(option => option.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count()
               == request.Options.Count, "选项值不应重复");
        Assert(request.Multiple && request.MaxSelections == ElicitationValidation.MaxOptionCount,
            "多选上限应跟随规范化后的选项数量");
        Assert(request.MaxLength == ElicitationValidation.MaxAnswerLength, "模型给出的超长上限应被钳制");
        Assert(request.DefaultValue == "选项0" && request.Placeholder == "输入范围", "默认值与占位应去空白");

        var emptyClient = new ScriptedChatClient()
            .ThenCallTool("ask_user", """{"question":"   ","options":["a","b"]}""")
            .ThenText("已基于假设继续。");
        var emptyBroker = new StubElicitationBroker("a");
        var emptyAgentOptions = new ChatClientAgentOptions { EnableCompaction = false };
        emptyAgentOptions.Tools.Add(ElicitationTools.CreateAskUserTool());
        var emptyAgent = new ChatClientAgent(emptyClient, emptyAgentOptions, logger);
        var emptySession = new AgentSession { SessionId = "elicit-empty-question" };

        await emptyAgent.RunAsync(
            [ChatMessage.User("这个需求信息不全，先问我")],
            emptySession,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                Elicitation = new ElicitationRunOptions { Broker = emptyBroker, Preflight = false },
            },
            CancellationToken.None);

        Assert(emptyBroker.Requests.Count == 0, "空问题不应发起提问");
        Assert(emptySession.ChatHistory.SelectMany(message => message.FunctionResults)
            .Any(result => result.Result.Contains("question 不能为空")), "空问题应作为工具错误回填");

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
}
