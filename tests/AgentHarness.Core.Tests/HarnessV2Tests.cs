using System.Net;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Skills;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 第三轮 harness 对照优化回归：上下文溢出恢复、压缩结构完整性、
/// 迭代收尾调用、技能参数解析与安全截断。
/// </summary>
public sealed class HarnessV2Tests
{
    // ---------- 1. 压缩结构完整性 ----------

    [Fact]
    public async Task SlidingCompaction_KeepsFirstRetainedMessageAsUser()
    {
        AgentSession session = BuildTurnHistory(turns: 12, chars: 240);
        var strategy = new SlidingWindowCompactionStrategy();

        CompactionOutcome outcome = await strategy.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 400, MinRetainedMessages = 2 });

        Assert.True(outcome.RemovedMessages > 0);
        ChatMessage first = session.ChatHistory.First(message => message.Role != ChatRole.System);
        Assert.Equal(ChatRole.User, first.Role);
    }

    [Fact]
    public async Task SlidingCompaction_NeverSplitsToolCallAndResult()
    {
        AgentSession session = new() { SessionId = "pair" };
        session.ChatHistory.Add(ChatMessage.User("读文件"));
        var assistant = new ChatMessage(ChatRole.Assistant);
        assistant.Contents.Add(TestTools.Call("echo", "{}", "c1"));
        session.ChatHistory.Add(assistant);
        var tool = new ChatMessage(ChatRole.Tool);
        tool.Contents.Add(new FunctionResultContent("c1", "echo", new string('x', 4000), isError: false));
        session.ChatHistory.Add(tool);
        session.ChatHistory.Add(ChatMessage.Assistant("已读取"));
        for (int index = 0; index < 6; index++)
        {
            session.ChatHistory.Add(ChatMessage.User("继续" + index));
            session.ChatHistory.Add(ChatMessage.Assistant("好的" + index));
        }

        var strategy = new SlidingWindowCompactionStrategy();
        await strategy.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 200, MinRetainedMessages = 2 });

        foreach (ChatMessage message in session.ChatHistory)
        {
            foreach (FunctionCallContent call in message.FunctionCalls)
            {
                Assert.Contains(
                    session.ChatHistory.SelectMany(item => item.FunctionResults),
                    result => result.CallId == call.CallId);
            }

            foreach (FunctionResultContent result in message.FunctionResults)
            {
                Assert.Contains(
                    session.ChatHistory.SelectMany(item => item.FunctionCalls),
                    call => call.CallId == result.CallId);
            }
        }
    }

    [Fact]
    public async Task SummarizeCompaction_MergesPreviousSummaryInsteadOfDroppingIt()
    {
        AgentSession session = BuildTurnHistory(turns: 12, chars: 240);
        session.ChatHistory.Insert(
            0,
            ChatMessage.System("## 历史对话摘要（自动生成）\n旧目标：保留 API 兼容与审计字段。"));

        var client = new ScriptedChatClient().ThenText("新摘要：已完成迁移，剩余回归测试。");
        var strategy = new SummarizingCompactionStrategy();
        CompactionOutcome outcome = await strategy.CompactAsync(
            session,
            client,
            new CompactionPreferences { TokenBudget = 400, MinRetainedMessages = 2, MaxSummaryChars = 2000 });

        Assert.True(outcome.RemovedMessages > 0);
        // 上一轮摘要必须进入摘要请求，而不是被当作旧消息静默丢弃（由摘要模型合并事实）。
        Assert.Contains("旧目标", client.Requests[0][1].Text, StringComparison.Ordinal);
        ChatMessage summary = Assert.Single(
            session.ChatHistory,
            message => message.Role == ChatRole.System && message.Text.Contains("历史对话摘要"));
        Assert.Contains("新摘要", summary.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForceCompaction_ReducesHistoryEvenWhenBelowConfiguredBudget()
    {
        AgentSession session = BuildTurnHistory(turns: 8, chars: 300);
        int before = session.EstimateTokenCount();
        var strategy = new SummarizingCompactionStrategy();

        CompactionOutcome outcome = await strategy.CompactAsync(
            session,
            new ScriptedChatClient().ThenText("强制压缩摘要"),
            new CompactionPreferences { TokenBudget = 4000, MinRetainedMessages = 2, Force = true });

        Assert.True(before < 4000, "测试前提：正常预算下不会触发压缩");
        Assert.True(outcome.RemovedMessages > 0);
        Assert.InRange(outcome.TargetTokens, 1, 4000);
        Assert.True(session.EstimateTokenCount() < before);
    }

    [Fact]
    public async Task ContextWindowCompaction_PropagatesForceToInnerStrategy()
    {
        AgentSession session = BuildTurnHistory(turns: 4, chars: 300);
        var wrapper = new ContextWindowCompactionStrategy(
            new SlidingWindowCompactionStrategy(),
            contextWindowTokens: 1_000_000,
            maxOutputTokens: 0,
            reserveTokens: 0);

        CompactionOutcome outcome = await wrapper.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 4000, MinRetainedMessages = 2, Force = true });

        Assert.True(outcome.RemovedMessages > 0, "Force 必须穿透 ContextWindow 包装器");
        Assert.InRange(outcome.TargetTokens, 1, 4000);
    }

    [Fact]
    public async Task ToolResultCompaction_DoesNotSplitSurrogatePair()
    {
        const string emoji = "😀";
        AgentSession session = new() { SessionId = "surrogate" };
        var tool = new ChatMessage(ChatRole.Tool);
        tool.Contents.Add(new FunctionResultContent(
            "c1",
            "echo",
            new string('a', 499) + emoji + new string('b', 100),
            isError: false));
        session.ChatHistory.Add(ChatMessage.User("执行"));
        session.ChatHistory.Add(tool);

        var strategy = new ToolResultCompactionStrategy();
        await strategy.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 100000, ToolResultThreshold = 200 });

        string text = session.ChatHistory.SelectMany(message => message.FunctionResults).Single().Result;
        string preview = text.Split('\n')[0];
        Assert.False(char.IsHighSurrogate(preview[^1]), "预览结尾不能是孤立的高代理字符");
        Assert.Contains("工具结果已压缩", text, StringComparison.Ordinal);
    }

    // ---------- 2. 上下文溢出恢复 ----------

    [Fact]
    public async Task OverflowRecovery_NonStreaming_CompactsAndRetriesOnce()
    {
        var client = new ScriptedChatClient()
            .ThenError(new ModelHttpException(
                "模型服务返回 400 BadRequest：context_length_exceeded maximum context length is 8192",
                HttpStatusCode.BadRequest))
            .ThenText("恢复后的回答");
        var sink = new RecordingSink();
        ChatClientAgent agent = CreateAgent(client, options =>
        {
            options.EnableCompaction = true;
            options.CompactionTokenBudget = 8000;
            options.MinRetainedMessages = 2;
        });
        AgentSession session = BuildTurnHistory(turns: 12, chars: 400);

        AgentResponse response = await agent.RunAsync(
            [ChatMessage.User("继续")],
            session,
            new AgentRunOptions { EventSink = sink });

        Assert.Contains("恢复后的回答", response.Text, StringComparison.Ordinal);
        Assert.Equal(2, client.CallCount);
        CompactionEvent compaction = Assert.Single(sink.OfType<CompactionEvent>());
        Assert.Equal("context_overflow", compaction.Reason);
        Assert.True(compaction.Forced);
        RunCompletedEvent run = Assert.Single(sink.OfType<RunCompletedEvent>());
        Assert.True(run.OverflowRecovered);
        Assert.Equal(1, run.Compactions);
    }

    [Fact]
    public async Task OverflowRecovery_Streaming_RetriesOnlyBeforeAnyOutput()
    {
        var client = new ScriptedChatClient()
            .ThenError(new InvalidOperationException("prompt is too long for this model"))
            .ThenText("流式恢复");
        ChatClientAgent agent = CreateAgent(client, options =>
        {
            options.EnableCompaction = true;
            options.CompactionTokenBudget = 8000;
            options.MinRetainedMessages = 2;
        });
        AgentSession session = BuildTurnHistory(turns: 12, chars: 400);
        var sink = new RecordingSink();

        string text = string.Empty;
        await foreach (AgentResponseUpdate update in agent.RunStreamingAsync(
            [ChatMessage.User("继续")],
            session,
            new AgentRunOptions { EventSink = sink }))
        {
            text += update.Text;
        }

        Assert.Contains("流式恢复", text, StringComparison.Ordinal);
        Assert.Equal(2, client.CallCount);
        Assert.True(Assert.Single(sink.OfType<RunCompletedEvent>()).OverflowRecovered);
    }

    [Fact]
    public async Task OverflowRecovery_UnrecognizedError_IsNotRetried()
    {
        var client = new ScriptedChatClient()
            .ThenError(new InvalidOperationException("boom"))
            .ThenText("不应到达");
        ChatClientAgent agent = CreateAgent(client, options =>
        {
            options.EnableCompaction = true;
            options.CompactionTokenBudget = 8000;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.RunAsync(
            [ChatMessage.User("继续")],
            BuildTurnHistory(turns: 12, chars: 400),
            new AgentRunOptions { EventSink = new RecordingSink() }));
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public void ContextOverflowDetector_HandlesInnerExceptionAndChineseMarkers()
    {
        Assert.True(ContextOverflowDetector.IsContextOverflow(
            new InvalidOperationException("outer", new Exception("maximum context length exceeded"))));
        Assert.True(ContextOverflowDetector.IsContextOverflow(new Exception("输入过长：上下文超限")));
        Assert.False(ContextOverflowDetector.IsContextOverflow(new Exception("429 rate limit")));
        Assert.False(ContextOverflowDetector.IsContextOverflow(null));
    }

    // ---------- 3. 迭代上限后的收尾调用 ----------

    [Fact]
    public async Task GraceCall_AfterMaxIterations_RemovesToolsAndFinishes()
    {
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "echo", "{}"))
            .ThenText("收尾答案");
        var sink = new RecordingSink();
        ChatClientAgent agent = CreateAgent(client, options =>
        {
            options.MaxIterations = 1;
            options.Tools.Add(TestTools.Echo());
        });

        AgentResponse response = await agent.RunAsync(
            [ChatMessage.User("调用一次工具")],
            new AgentSession(),
            new AgentRunOptions { EventSink = sink });

        Assert.Contains("收尾答案", response.Text, StringComparison.Ordinal);
        Assert.Equal(2, client.CallCount);
        Assert.Empty(client.RequestOptions[1]!.Tools);
        Assert.Contains(sink.OfType<ModelRequestEvent>(), item => item.GraceCall);
        Assert.Contains(sink.OfType<WarningEvent>(), item =>
            item.Message.Contains("收尾请求", StringComparison.Ordinal));
    }

    // ---------- 4. 技能脚本参数解析 ----------

    [Fact]
    public void SkillArguments_ParseJsonArrayQuotesAndEscapes()
    {
        Assert.Equal(
            ["a b", "c\"d"],
            SkillScriptRunner.ParseArguments("[\"a b\", \"c\\\"d\"]"));
        Assert.Equal(["x y", "z"], SkillScriptRunner.ParseArguments("'x y' z"));
        Assert.Equal(["a b", "c"], SkillScriptRunner.ParseArguments("a\\ b c"));
        Assert.Equal(["保留"], SkillScriptRunner.ParseArguments("\"保留"));
        Assert.Empty(SkillScriptRunner.ParseArguments("   "));
    }

    // ---------- 5. 后台结果安全截断 ----------

    [Fact]
    public async Task BackgroundResult_TruncationDoesNotSplitSurrogatePair()
    {
        const string emoji = "😀";
        await using var manager = new BackgroundAgentManager(
            (_, _) => Task.FromResult<AIAgent>(
                new ChatClientAgent(
                    new ScriptedChatClient().ThenText(new string('a', 9) + emoji + "tail"),
                    new ChatClientAgentOptions
                    {
                        Instructions = "后台测试",
                        EnableCompaction = false,
                        MaxIterations = 2,
                    })),
            new BackgroundAgentOptions
            {
                MaxConcurrent = 1,
                TimeoutSeconds = 10,
                MaxRetainedTasks = 10,
                MaxResultChars = 10,
                MaxDepth = 1,
            },
            new SilentLogger());

        BackgroundTaskInfo spawned = await manager.SpawnAsync(new BackgroundTaskRequest { Prompt = "emoji" });
        BackgroundTaskInfo done = await manager.WaitAsync(spawned.Id, TimeSpan.FromSeconds(10))
            ?? throw new InvalidOperationException("任务快照为空。");

        Assert.Equal(BackgroundTaskStatus.Completed, done.Status);
        string prefix = done.Result!.Split('\n')[0];
        Assert.False(char.IsHighSurrogate(prefix[^1]), "后台结果截断不能留下孤立的高代理字符");
    }

    private static ChatClientAgent CreateAgent(
        IChatClient client,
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

    /// <summary>构造 user/assistant 交替的历史，便于验证压缩后的轮次边界。</summary>
    private static AgentSession BuildTurnHistory(int turns, int chars)
    {
        var session = new AgentSession { SessionId = "turns-" + Guid.NewGuid().ToString("N")[..8] };
        for (int index = 0; index < turns; index++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('用', chars) + index));
            session.ChatHistory.Add(ChatMessage.Assistant(new string('答', chars) + index));
        }

        return session;
    }
}
