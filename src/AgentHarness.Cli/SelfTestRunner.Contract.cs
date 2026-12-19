using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Tools;

namespace AgentHarness.Cli;

/// <summary>
/// 工具执行 / 事件契约自测：验证所有失败路径都有结构化状态与错误码，
/// 且 SSE 与统计不再需要解析中文错误文本。
/// </summary>
internal static partial class SelfTestRunner
{
    private static async Task TestToolContractAsync(string workRoot, IHarnessLogger logger)
    {
        var sink = new RecordingSink();
        var invoker = new ToolInvoker(logger, new ToolInvokerOptions
        {
            Timeout = TimeSpan.FromMilliseconds(80),
            ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools,
        });
        AgentSession session = await new ChatClientAgent(new ScriptedChatClient()).CreateSessionAsync();

        var tools = new List<AITool>
        {
            AIFunctionFactory.Create((string path) => path, "needs_path", "需要 path"),
            new AIFunction(
                "slow_tool",
                "慢工具",
                JsonSchemaFactory.EmptyObjectSchema,
                async (_, cancellationToken) =>
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    return "late";
                },
                parallelSafe: true,
                category: "test"),
            new AIFunction(
                "write_tool",
                "写操作",
                JsonSchemaFactory.EmptyObjectSchema,
                (_, _) => new ValueTask<object?>("written"),
                requiresApproval: true,
                category: "file"),
        };

        FunctionResultContent unknown = await invoker.InvokeAsync(Call("missing_tool", new { }), tools, session, sink);
        FunctionResultContent invalidArgs = await invoker.InvokeAsync(Call("needs_path", new { }), tools, session, sink);
        FunctionResultContent timeout = await invoker.InvokeAsync(Call("slow_tool", new { }), tools, session, sink);
        FunctionResultContent denied = await invoker.InvokeAsync(Call("write_tool", new { }), tools, session, sink);

        Assert(unknown.IsError && invalidArgs.IsError && timeout.IsError && denied.IsError,
            "四类失败都应回填错误结果");

        List<ToolCallCompletedEvent> completions = sink.Events.OfType<ToolCallCompletedEvent>().ToList();
        Assert(completions.Count == 4, $"每次调用都应有结束事件，实际 {completions.Count}");
        Assert(completions[0].Status == ToolCallStatus.UnknownTool && completions[0].ErrorCode == ToolErrorCodes.UnknownTool,
            $"未知工具状态错误：{completions[0].Status}/{completions[0].ErrorCode}");
        Assert(completions[1].Status == ToolCallStatus.InvalidArguments && completions[1].ErrorCode == ToolErrorCodes.InvalidArgs,
            $"参数错误状态错误：{completions[1].Status}/{completions[1].ErrorCode}");
        Assert(completions[2].Status == ToolCallStatus.TimedOut && completions[2].ErrorCode == ToolErrorCodes.Timeout,
            $"超时状态错误：{completions[2].Status}/{completions[2].ErrorCode}");
        Assert(completions[3].Status == ToolCallStatus.Denied && completions[3].ErrorCode == ToolErrorCodes.ApprovalDenied,
            $"审批拒绝状态错误：{completions[3].Status}/{completions[3].ErrorCode}");

        // 拒绝也要有「开始 + 结束」，否则前端只能靠审批事件自行补卡片。
        Assert(sink.Events.OfType<ToolCallStartedEvent>().Count() == 4, "每次调用都应有开始事件");
    }

    private static async Task TestToolContractTruncationAsync(string workRoot, IHarnessLogger logger)
    {
        var sink = new RecordingSink();
        var invoker = new ToolInvoker(logger, new ToolInvokerOptions { MaxResultChars = 120 });
        AgentSession session = new();

        var big = new AIFunction(
            "big_tool",
            "大输出",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => new ValueTask<object?>(new string('x', 1000)));

        FunctionResultContent result = await invoker.InvokeAsync(Call("big_tool", new { }), [big], session, sink);
        Assert(!result.IsError, "截断不应被当成错误");
        Assert(result.Result.Contains("结果被截断", StringComparison.Ordinal), "截断提示缺失");

        ToolCallCompletedEvent completed = sink.Events.OfType<ToolCallCompletedEvent>().Single();
        Assert(completed.Truncated && completed.ResultChars == 1000,
            $"截断元数据错误：truncated={completed.Truncated} chars={completed.ResultChars}");
    }

    private static async Task TestRunBudgetAsync(string workRoot, IHarnessLogger logger)
    {
        var sink = new RecordingSink();
        var slow = new AIFunction(
            "slow_step",
            "慢步骤",
            JsonSchemaFactory.EmptyObjectSchema,
            async (_, cancellationToken) =>
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                return "done";
            },
            parallelSafe: true,
            category: "test");
        var client = new ScriptedChatClient().ThenCallTool("slow_step").ThenText("不应到达");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.ExtraTools.Add(slow);
        options.MaxRunDuration = TimeSpan.FromMilliseconds(50);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        await runtime.Agent.RunAsync(
            "执行慢步骤",
            session,
            new AgentRunOptions { EventSink = sink });

        Assert(sink.Events.OfType<WarningEvent>().Any(item => item.Message.Contains("时间预算", StringComparison.Ordinal)),
            "应发出运行时间预算告警");
        RunCompletedEvent run = sink.Events.OfType<RunCompletedEvent>().Single();
        Assert(run.TimedOut, "运行结束事件应标记 TimedOut");

        int calls = session.ChatHistory.SelectMany(message => message.FunctionCalls).Count();
        int results = session.ChatHistory.SelectMany(message => message.FunctionResults).Count();
        Assert(calls == 1 && results == 1, $"超时收尾后历史应可重放：calls={calls} results={results}");
    }

    private static async Task TestContextBudgetEventAsync(string workRoot, IHarnessLogger logger)
    {
        var sink = new RecordingSink();
        var client = new ScriptedChatClient().ThenText("已压缩");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionTokenBudget = 400;
        options.MinRetainedMessages = 2;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        for (int i = 0; i < 20; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('长', 200)));
        }

        await runtime.Agent.RunAsync("继续", session, new AgentRunOptions { EventSink = sink });

        ModelRequestEvent request = sink.Events.OfType<ModelRequestEvent>().First();
        Assert(request.ContextBudget == 400, $"预算应透出：{request.ContextBudget}");
        Assert(request.EstimatedTokens == request.MessageTokens + request.InstructionsTokens + request.ToolTokens,
            "预算明细应可加总");

        CompactionEvent? compaction = sink.Events.OfType<CompactionEvent>().FirstOrDefault();
        Assert(compaction is { Reason: "context_budget" }, "运行中压缩应标记原因");
        Assert(compaction!.BeforeTokens > compaction.AfterTokens, "压缩后 token 应下降");
    }

    /// <summary>把事件收进列表，供断言事件契约。</summary>
    private sealed class RecordingSink : IAgentEventSink
    {
        public List<AgentEvent> Events { get; } = [];

        public void Emit(AgentEvent agentEvent)
        {
            lock (this.Events)
            {
                this.Events.Add(agentEvent);
            }
        }
    }
}
