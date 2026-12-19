using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Text;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;

namespace AgentHarness.Core.Tests;

/// <summary>Agent 主循环的边界契约：工具上限、运行预算、上下文预算与并行取消。</summary>
public sealed class AgentLoopTests
{
    private static ChatClientAgent CreateAgent(
        IChatClient client,
        RecordingSink sink,
        Action<ChatClientAgentOptions>? configure = null)
    {
        var options = new ChatClientAgentOptions
        {
            Instructions = "测试指令",
            EnableCompaction = false,
            MaxIterations = 6,
            MaxToolCalls = 10,
        };
        configure?.Invoke(options);
        return new ChatClientAgent(client, options);
    }

    [Fact]
    public async Task ToolCallLimit_EmitsLimitExceededAndKeepsHistoryReplayable()
    {
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "echo", "{}"), ("c2", "echo", "{}"));
        var sink = new RecordingSink();
        ChatClientAgent agent = CreateAgent(client, sink, options =>
        {
            options.MaxToolCalls = 1;
            options.Tools.Add(TestTools.Echo());
        });
        var session = new AgentSession();

        // 超限即结束本轮（不再请求模型），但历史必须可重放。
        await agent.RunAsync(
            [ChatMessage.User("并行调用两个工具")],
            session,
            new AgentRunOptions { EventSink = sink });
        List<ToolCallCompletedEvent> completed = sink.OfType<ToolCallCompletedEvent>().ToList();
        Assert.Equal(2, completed.Count);
        Assert.All(completed, item =>
        {
            Assert.Equal(ToolCallStatus.LimitExceeded, item.Status);
            Assert.Equal(ToolErrorCodes.ToolCallLimit, item.ErrorCode);
        });

        // 历史中的两个调用都必须有配对的工具结果，否则下一次请求会被模型服务整体拒绝。
        int calls = session.ChatHistory.SelectMany(message => message.FunctionCalls).Count();
        int results = session.ChatHistory.SelectMany(message => message.FunctionResults).Count();
        Assert.Equal(2, calls);
        Assert.Equal(2, results);
    }

    [Fact]
    public async Task RunBudget_StopsLoopAndReportsTimedOut()
    {
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "slow", "{}"))
            .ThenText("不应到达");
        var sink = new RecordingSink();
        ChatClientAgent agent = CreateAgent(client, sink, options =>
        {
            options.MaxRunDuration = TimeSpan.FromMilliseconds(30);
            options.ToolTimeout = TimeSpan.FromSeconds(5);
            options.Tools.Add(TestTools.Slow(200));
        });
        var session = new AgentSession();

        await agent.RunAsync(
            [ChatMessage.User("慢任务")],
            session,
            new AgentRunOptions { EventSink = sink, MaxDuration = TimeSpan.FromMilliseconds(30) });

        Assert.Contains(sink.OfType<WarningEvent>(), item => item.Message.Contains("时间预算", StringComparison.Ordinal));
        RunCompletedEvent run = Assert.Single(sink.OfType<RunCompletedEvent>());
        Assert.True(run.TimedOut);
        Assert.Equal(1, client.CallCount);

        int calls = session.ChatHistory.SelectMany(message => message.FunctionCalls).Count();
        int results = session.ChatHistory.SelectMany(message => message.FunctionResults).Count();
        Assert.Equal(1, calls);
        Assert.Equal(1, results);
    }

    [Fact]
    public async Task ContextBudget_CompactsBeforeRequestAndReportsBreakdown()
    {
        var client = new ScriptedChatClient().ThenText("好的");
        var sink = new RecordingSink();
        ChatClientAgent agent = CreateAgent(client, sink, options =>
        {
            options.EnableCompaction = true;
            options.CompactionTokenBudget = 300;
            options.MinRetainedMessages = 2;
        });
        var session = new AgentSession();
        for (int i = 0; i < 20; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('长', 200)));
        }

        await agent.RunAsync(
            [ChatMessage.User("继续")],
            session,
            new AgentRunOptions { EventSink = sink });

        ModelRequestEvent request = Assert.Single(sink.OfType<ModelRequestEvent>());
        Assert.Equal(300, request.ContextBudget);
        Assert.True(request.EstimatedTokens > 0);
        Assert.True(request.MessageTokens > 0);
        Assert.True(request.InstructionsTokens > 0);
        Assert.Equal(request.EstimatedTokens, request.MessageTokens + request.InstructionsTokens + request.ToolTokens);

        CompactionEvent compaction = Assert.Single(sink.OfType<CompactionEvent>());
        Assert.Equal("context_budget", compaction.Reason);
        Assert.True(compaction.BeforeTokens > compaction.AfterTokens);
    }

    [Fact]
    public async Task ParallelBatchCancellation_SettlesEveryCallAndPropagates()
    {
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "slow", "{}"), ("c2", "slow", "{}"));
        var sink = new RecordingSink();
        ChatClientAgent agent = CreateAgent(client, sink, options =>
        {
            options.MaxParallelToolCalls = 2;
            options.ToolTimeout = TimeSpan.FromSeconds(10);
            options.Tools.Add(TestTools.Slow(3000));
        });
        var session = new AgentSession();
        using var cts = new CancellationTokenSource();

        Task<AgentResponse> running = agent.RunAsync(
            [ChatMessage.User("并发慢任务")],
            session,
            new AgentRunOptions { EventSink = sink },
            cts.Token);
        await Task.Delay(60);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        // 取消后不应留下「已经开始但没有结算」的工具任务：每个已开始的调用要么完成事件，要么被历史修复补齐。
        Assert.All(sink.OfType<ToolCallCompletedEvent>(), item => Assert.True(item.Duration > TimeSpan.Zero));
        Assert.True(sink.OfType<ToolCallStartedEvent>().Count() <= 2);
    }

    [Fact]
    public void TokenEstimator_PrefersCjkOverAscii()
    {
        int ascii = TokenEstimator.Estimate(new string('a', 400));
        int cjk = TokenEstimator.Estimate(new string('中', 400));

        Assert.Equal(100, ascii);
        Assert.True(cjk > ascii * 2, $"CJK 估算应显著高于 ASCII：ascii={ascii} cjk={cjk}");
        Assert.Equal(0, TokenEstimator.Estimate(string.Empty));
    }

    [Fact]
    public void TokenEstimator_CountsMessageOverhead()
    {
        var empty = new ChatMessage(ChatRole.User);
        Assert.Equal(TokenEstimator.MessageOverheadTokens, empty.EstimateTokenCount());
    }
}
