using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 压缩结构回归：历史必须以 user 开头，且当前轮（最后一条 user 及其之后）不能被裁剪。
/// 矩阵验证中，minRetainedMessages 为 6 或强制压缩时曾出现「历史以 assistant 开头」与悬空工具结果。
/// </summary>
public sealed class CompactionStructureRegressionTests
{
    private static AgentSession BuildTurns(int turns)
    {
        var session = new AgentSession { SessionId = "matrix" };
        for (int index = 0; index < turns; index++)
        {
            session.ChatHistory.Add(ChatMessage.User($"第 {index} 轮请求" + new string('长', 180)));
            var assistant = new ChatMessage(ChatRole.Assistant);
            assistant.Contents.Add(TestTools.Call("echo", "{}", $"call-{index}"));
            session.ChatHistory.Add(assistant);
            var tool = new ChatMessage(ChatRole.Tool);
            tool.Contents.Add(new FunctionResultContent($"call-{index}", "echo", new string('x', 2200), false));
            session.ChatHistory.Add(tool);
            session.ChatHistory.Add(ChatMessage.Assistant($"第 {index} 轮完成"));
        }

        return session;
    }

    [Fact]
    public async Task ToolOnlyHistory_IsNotEmptiedByPipeline()
    {
        var session = new AgentSession { SessionId = "tool-only" };
        var call = new ChatMessage(ChatRole.Assistant);
        call.Contents.Add(new FunctionCallContent("call_big", "big_tool", JsonUtils.ParseSafe("{}"), "{}"));
        session.ChatHistory.Add(call);
        var result = new ChatMessage(ChatRole.Tool);
        result.Contents.Add(new FunctionResultContent("call_big", "big_tool", new string('y', 5000)));
        session.ChatHistory.Add(result);

        ICompactionStrategy pipeline = CompactionStrategies.Create("pipeline", ["toolResults", "sliding"]);
        await pipeline.CompactAsync(session, new ScriptedChatClient(), new CompactionPreferences
        {
            TokenBudget = 1_000_000,
            ToolResultThreshold = 300,
            MinRetainedMessages = 2,
        });

        Assert.NotEmpty(session.ChatHistory);
        FunctionResultContent compacted = session.ChatHistory.SelectMany(message => message.FunctionResults).First();
        Assert.True(compacted.Result.Length < 2000);
        Assert.Contains("已压缩", compacted.Result);
    }

    [Fact]
    public async Task SlidingCompaction_WithHighMinRetained_KeepsUserHeadAndCurrentTurn()
    {
        AgentSession session = BuildTurns(4);
        string current = session.ChatHistory.Last(message => message.Role == ChatRole.User).Text;

        var strategy = new SlidingWindowCompactionStrategy();
        CompactionOutcome outcome = await strategy.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 20, MinRetainedMessages = 6 });

        Assert.True(outcome.RemovedMessages > 0);
        ChatMessage head = session.ChatHistory.First(message => message.Role != ChatRole.System);
        Assert.Equal(ChatRole.User, head.Role);
        Assert.Contains(session.ChatHistory, message => message.Role == ChatRole.User && message.Text == current);
    }

    [Fact]
    public async Task ForcedCompaction_KeepsLastUserMessage()
    {
        AgentSession session = BuildTurns(3);
        string current = session.ChatHistory.Last(message => message.Role == ChatRole.User).Text;

        var strategy = new SlidingWindowCompactionStrategy();
        await strategy.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 100, MinRetainedMessages = 2, Force = true });

        ChatMessage head = session.ChatHistory.First(message => message.Role != ChatRole.System);
        Assert.Equal(ChatRole.User, head.Role);
        Assert.Contains(session.ChatHistory, message => message.Role == ChatRole.User && message.Text == current);
    }
}
