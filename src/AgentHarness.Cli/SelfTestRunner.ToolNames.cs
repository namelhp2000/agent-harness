using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Tools;

namespace AgentHarness.Cli;

/// <summary>
/// 工具名解析与兜底自测：覆盖空名、迟到分片、name 分片拼接、legacy function_call、
/// 未知工具拒绝，以及合法 ask_user 的端到端回归。
/// </summary>
internal static partial class SelfTestRunner
{
    private static string Sse(params string[] chunks)
        => string.Join("\n\n", chunks.Select(chunk => "data: " + chunk)) + "\n\ndata: [DONE]\n\n";

    /// <summary>流式/非流式解析：name 不能丢、不能被子序列空值覆盖，legacy function_call 必须兼容。</summary>
    private static async Task TestToolNameParsingAsync()
    {
        var handler = new StubHttpMessageHandler()
            // 1) name 迟到分片：首片 name 为空，第二片才给出真实名称。
            .Then(Sse(
                """{"id":"s1","choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_late","function":{"name":"","arguments":"{\"questions\":"}}]}}]}""",
                """{"id":"s1","choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ask_user","arguments":"[]}"}}]}}]}""",
                """{"id":"s1","choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""), "text/event-stream")
            // 2) name 逐段流式：ask + _user 需要拼接而不是互相覆盖。
            .Then(Sse(
                """{"id":"s2","choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ask","arguments":"{\"q\":"}}]}}]}""",
                """{"id":"s2","choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"_user","arguments":"1}"}}]}}]}"""), "text/event-stream")
            // 3) legacy function_call 流式格式（无 index / id）。
            .Then(Sse(
                """{"id":"s3","choices":[{"delta":{"function_call":{"name":"now","arguments":"{}"}}}]}""",
                """{"id":"s3","choices":[{"delta":{"function_call":{"arguments":""}},"finish_reason":"function_call"}]}"""), "text/event-stream")
            // 4) 自始至终没有 name：必须保留空名（交给运行时拒绝），参数不能丢。
            .Then(Sse(
                """{"id":"s4","choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_empty","function":{"arguments":"{\"question\":\"x\"}"}}]}}]}"""), "text/event-stream")
            // 5) 非流式 legacy function_call。
            .Then("""{"id":"n1","choices":[{"message":{"role":"assistant","content":null,"function_call":{"name":"now","arguments":"{}"}},"finish_reason":"function_call"}]}""")
            // 6) 非流式 legacy 且缺 name。
            .Then("""{"id":"n2","choices":[{"message":{"role":"assistant","content":null,"function_call":{"arguments":"{\"question\":\"x\"}"}},"finish_reason":"function_call"}]}""");

        using var client = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "stub", BaseUrl = "https://stub.local/v1" },
            httpClient: new HttpClient(handler));

        ChatResponse late = await CollectStreamingAsync(client);
        FunctionCallContent lateCall = late.Message.FunctionCalls.Single();
        Assert(lateCall.Name == "ask_user", $"name 迟到分片应合并为 ask_user，实际 '{lateCall.Name}'");
        Assert(lateCall.RawArguments == """{"questions":[]}""", $"迟到分片参数应完整，实际 '{lateCall.RawArguments}'");

        ChatResponse fragmented = await CollectStreamingAsync(client);
        FunctionCallContent fragmentedCall = fragmented.Message.FunctionCalls.Single();
        Assert(fragmentedCall.Name == "ask_user", $"name 分片应拼接为 ask_user，实际 '{fragmentedCall.Name}'");
        Assert(fragmentedCall.RawArguments == """{"q":1}""", $"分片参数应完整，实际 '{fragmentedCall.RawArguments}'");

        ChatResponse legacy = await CollectStreamingAsync(client);
        FunctionCallContent legacyCall = legacy.Message.FunctionCalls.Single();
        Assert(legacyCall.Name == "now", $"legacy function_call 应解析出 now，实际 '{legacyCall.Name}'");

        ChatResponse empty = await CollectStreamingAsync(client);
        FunctionCallContent emptyCall = empty.Message.FunctionCalls.Single();
        Assert(emptyCall.Name.Length == 0, $"缺失 name 时应保留空名，实际 '{emptyCall.Name}'");
        Assert(emptyCall.RawArguments.Contains("question", StringComparison.Ordinal), "缺失 name 时参数不应丢失");

        ChatResponse nonStreamLegacy = await client.GetResponseAsync([ChatMessage.User("问题")]);
        Assert(nonStreamLegacy.Message.FunctionCalls.Single().Name == "now", "非流式 legacy function_call 应解析出 now");

        ChatResponse nonStreamEmpty = await client.GetResponseAsync([ChatMessage.User("问题")]);
        Assert(nonStreamEmpty.Message.FunctionCalls.Single().Name.Length == 0, "非流式缺失 name 时应保留空名");
    }

    /// <summary>工具运行时：空名 / 未知名都拒绝执行，返回结构化错误且事件分类可诊断。</summary>
    private static async Task TestToolNameRejectionAsync(IHarnessLogger logger)
    {
        bool executed = false;
        var tool = AIFunctionFactory.Create(
            () =>
            {
                executed = true;
                return "should-not-run";
            },
            "now",
            "自测工具");

        var events = new List<AgentEvent>();
        var sink = new DelegateAgentEventSink(events.Add);
        var session = new AgentSession { SessionId = "tool-name-rejection" };
        var invoker = new ToolInvoker(logger);

        FunctionResultContent emptyResult = await invoker.InvokeAsync(
            new FunctionCallContent("call_empty", "", null, """{"question":"x"}"""),
            [tool],
            session,
            sink);

        Assert(emptyResult.IsError, "空工具名必须返回错误结果");
        Assert(emptyResult.Result.Contains("缺少工具名", StringComparison.Ordinal), $"空名错误应可读：{emptyResult.Result}");
        Assert(emptyResult.Result.Contains("call_empty", StringComparison.Ordinal), "空名错误应携带 call_id 便于排查");
        Assert(emptyResult.Result.Contains("now", StringComparison.Ordinal), "空名错误应列出可用工具");
        Assert(!executed, "空工具名绝不能执行工具");

        FunctionResultContent unknownResult = await invoker.InvokeAsync(
            new FunctionCallContent("call_unknown", "not_a_tool", null, "{}"),
            [tool],
            session,
            sink);

        Assert(unknownResult.IsError, "未知工具必须返回错误结果");
        Assert(unknownResult.Result.Contains("不存在名为 'not_a_tool'", StringComparison.Ordinal), $"未知名错误应可读：{unknownResult.Result}");
        Assert(unknownResult.Result.Contains("已拒绝执行", StringComparison.Ordinal), "未知名错误应明确拒绝执行");
        Assert(!executed, "未知工具绝不能执行");

        Assert(
            events.OfType<ToolCallStartedEvent>().Count(started => string.IsNullOrEmpty(started.ToolName)) == 1,
            "空名调用仍应发出工具卡片事件（name 为空，由前端显示未知工具）");
        Assert(
            events.OfType<ToolCallCompletedEvent>().Count(completed => completed.IsError) == 2,
            "空名与未知名都应以错误结束");
    }

    /// <summary>
    /// 端到端：空名不崩溃、错误回填后模型继续；迟到 name 的 ask_user 能正常提问并恢复；
    /// legacy function_call 能执行真实工具。
    /// </summary>
    private static async Task TestToolNameEndToEndAsync(IHarnessLogger logger)
    {
        // 场景一：空名 ask_user -> 拒绝执行 -> 模型收到结构化错误后改用文本收尾。
        var emptyHandler = new StubHttpMessageHandler()
            .Then(Sse(
                """{"id":"e1","choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_empty","function":{"arguments":"{\"question\":\"目标是什么？\"}"}}]}}]}""",
                """{"id":"e1","choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""), "text/event-stream")
            .Then(Sse(
                """{"id":"e2","choices":[{"delta":{"content":"工具名缺失，已改回文本回答。"}}]}""",
                """{"id":"e2","choices":[{"delta":{},"finish_reason":"stop"}]}"""), "text/event-stream");

        using var emptyClient = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "stub", BaseUrl = "https://stub.local/v1" },
            httpClient: new HttpClient(emptyHandler));

        var emptyBroker = new StubElicitationBroker("不应被调用");
        var emptyEvents = new List<AgentEvent>();
        var emptyOptions = new ChatClientAgentOptions { EnableCompaction = false };
        emptyOptions.Tools.Add(ElicitationTools.CreateAskUserTool());
        var emptyAgent = new ChatClientAgent(emptyClient, emptyOptions, logger);
        var emptySession = new AgentSession { SessionId = "tool-name-empty" };

        string emptyText = await RunAgentStreamingAsync(
            emptyAgent,
            [ChatMessage.User("先问我目标")],
            emptySession,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(emptyEvents.Add),
                Elicitation = new ElicitationRunOptions { Broker = emptyBroker, Preflight = false },
            });

        Assert(emptyBroker.Requests.Count == 0, "空工具名不应触发反问");
        Assert(
            emptySession.ChatHistory.SelectMany(message => message.FunctionResults)
                .Any(result => result.IsError && result.Result.Contains("缺少工具名", StringComparison.Ordinal)),
            "空工具名应把结构化错误回填给模型");
        Assert(
            emptyText.Contains("已改回文本回答", StringComparison.Ordinal),
            $"拒绝空名调用后模型应继续收尾，实际：'{emptyText}'");
        Assert(
            emptyEvents.OfType<ToolCallCompletedEvent>().Any(completed => completed.IsError && string.IsNullOrEmpty(completed.ToolName)),
            "前端应收到空名工具卡片（错误态）");

        // 场景二：name 迟到分片的合法 ask_user 仍能提问、回答并继续生成。
        var lateHandler = new StubHttpMessageHandler()
            .Then(Sse(
                """{"id":"l1","choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_late","function":{"name":"","arguments":"{\"question\":\"请选择范围？\",\"options\":[\"演示\",\"完整\"]}"}}]}}]}""",
                """{"id":"l1","choices":[{"delta":{"tool_calls":[{"index":0,"function":{"name":"ask_user","arguments":""}}]}}]}""",
                """{"id":"l1","choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""), "text/event-stream")
            .Then(Sse(
                """{"id":"l2","choices":[{"delta":{"content":"已按完整范围继续。"}}]}""",
                """{"id":"l2","choices":[{"delta":{},"finish_reason":"stop"}]}"""), "text/event-stream");

        using var lateClient = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "stub", BaseUrl = "https://stub.local/v1" },
            httpClient: new HttpClient(lateHandler));

        var lateBroker = new StubElicitationBroker("完整");
        var lateOptions = new ChatClientAgentOptions { EnableCompaction = false };
        lateOptions.Tools.Add(ElicitationTools.CreateAskUserTool());
        var lateAgent = new ChatClientAgent(lateClient, lateOptions, logger);
        var lateSession = new AgentSession { SessionId = "tool-name-late" };

        string lateText = await RunAgentStreamingAsync(
            lateAgent,
            [ChatMessage.User("先问我范围")],
            lateSession,
            new AgentRunOptions
            {
                EventSink = new DelegateAgentEventSink(_ => { }),
                Elicitation = new ElicitationRunOptions { Broker = lateBroker, Preflight = false },
            });

        Assert(lateBroker.Requests.Count == 1, "name 迟到分片的 ask_user 应正常发起提问");
        Assert(lateBroker.Requests[0].Options.Count == 2, "ask_user 选项应完整解析");
        Assert(
            lateText.Contains("已按完整范围继续", StringComparison.Ordinal),
            $"回答后应继续生成最终回答，实际：'{lateText}'");

        // 场景三：legacy function_call 能执行真实工具并回到模型。
        var legacyHandler = new StubHttpMessageHandler()
            .Then(Sse(
                """{"id":"g1","choices":[{"delta":{"function_call":{"name":"now","arguments":"{}"}}}]}""",
                """{"id":"g1","choices":[{"delta":{},"finish_reason":"function_call"}]}"""), "text/event-stream")
            .Then(Sse(
                """{"id":"g2","choices":[{"delta":{"content":"时间已获取。"}}]}""",
                """{"id":"g2","choices":[{"delta":{},"finish_reason":"stop"}]}"""), "text/event-stream");

        using var legacyClient = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "stub", BaseUrl = "https://stub.local/v1" },
            httpClient: new HttpClient(legacyHandler));

        var legacyOptions = new ChatClientAgentOptions { EnableCompaction = false };
        legacyOptions.Tools.Add(AIFunctionFactory.Create(() => "2026-01-01T00:00:00Z", "now", "当前时间"));
        var legacyAgent = new ChatClientAgent(legacyClient, legacyOptions, logger);
        var legacySession = new AgentSession { SessionId = "tool-name-legacy" };

        string legacyText = await RunAgentStreamingAsync(
            legacyAgent,
            [ChatMessage.User("现在几点")],
            legacySession,
            new AgentRunOptions { EventSink = new DelegateAgentEventSink(_ => { }) });

        Assert(
            legacySession.ChatHistory.SelectMany(message => message.FunctionResults)
                .Any(result => !result.IsError && result.Result.Contains("2026-01-01", StringComparison.Ordinal)),
            "legacy function_call 应执行 now 工具并回填结果");
        Assert(
            legacyText.Contains("时间已获取", StringComparison.Ordinal),
            $"legacy 工具调用后应继续生成回答，实际：'{legacyText}'");
    }

    private static async Task<string> RunAgentStreamingAsync(
        AIAgent agent,
        IReadOnlyList<ChatMessage> messages,
        AgentSession session,
        AgentRunOptions options)
    {
        var text = new StringBuilder();
        await foreach (AgentResponseUpdate update in agent.RunStreamingAsync(messages, session, options))
        {
            text.Append(update.Text);
        }

        return text.ToString();
    }

    private static async Task<ChatResponse> CollectStreamingAsync(IChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync([ChatMessage.User("问题")]))
        {
            updates.Add(update);
        }

        return ChatResponseUpdate.ToResponse(updates);
    }
}
