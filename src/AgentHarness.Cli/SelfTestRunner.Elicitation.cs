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

        public StubElicitationBroker(string? answer) => this._answer = answer;

        public List<ElicitationRequest> Requests { get; } = [];

        public bool Enabled => true;

        public ElicitationTicket Begin(ElicitationRequest request, AgentSession session, IAgentEventSink sink)
        {
            this.Requests.Add(request);
            sink.Emit(new ElicitationRequestedEvent(
                request.Id,
                request.Question,
                request.Options,
                request.AllowFreeText,
                request.TimeoutSeconds,
                request.Source));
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
}
