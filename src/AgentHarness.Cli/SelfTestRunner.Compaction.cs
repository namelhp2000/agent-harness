using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SqlSugar;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Cli.ConsoleUi;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    private static async Task TestCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var session = new AgentSession();
        for (int i = 0; i < 24; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('x', 400)));
        }

        int initialTokens = session.EstimateTokenCount();
        var client = new ScriptedChatClient().ThenText("完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionTokenBudget = 800;
        options.EnableSkills = false;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        await runtime.Agent.RunAsync("继续", session);

        Assert(session.EstimateTokenCount() < initialTokens, "压缩后 token 估算应下降");
        Assert(session.ChatHistory.Count < 26, $"压缩后消息数应下降，实际 {session.ChatHistory.Count}");
    }

    private static async Task TestSummarizingCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var session = new AgentSession();
        for (int i = 0; i < 30; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('y', 400)));
        }

        var client = new ScriptedChatClient().ThenText("完成").ThenText("摘要：用户正在进行压缩测试。");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionStrategy = CompactionStrategies.Summarize;
        options.CompactionTokenBudget = 800;
        options.MinRetainedMessages = 4;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        await runtime.Agent.RunAsync("继续", session);

        Assert(session.ChatHistory.Count > 0, "压缩后历史不应为空");
        Assert(session.ChatHistory[0].Role == ChatRole.System, "摘要应以 system 消息插入开头");
        Assert(session.ChatHistory[0].Text.Contains("摘要", StringComparison.Ordinal), $"摘要内容缺失：{session.ChatHistory[0].Text}");
        Assert(session.ChatHistory.Count <= 10, $"摘要压缩后消息数应明显下降，实际 {session.ChatHistory.Count}");
    }

    private static async Task TestToolResultCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var session = new AgentSession();
        session.ChatHistory.Add(ChatMessage.User("查看长结果"));
        var toolMessage = new ChatMessage(ChatRole.Tool);
        toolMessage.Contents.Add(new FunctionResultContent("call_long", "read_file", new string('z', 5000)));
        session.ChatHistory.Add(toolMessage);

        var client = new ScriptedChatClient().ThenText("完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionStrategy = CompactionStrategies.ToolResults;
        options.CompactionTokenBudget = 2000;
        options.MinRetainedMessages = 2;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        await runtime.Agent.RunAsync("继续", session);

        bool compacted = session.ChatHistory
            .SelectMany(m => m.FunctionResults)
            .Any(r => r.Result.Contains("工具结果已压缩", StringComparison.Ordinal));
        Assert(compacted, "冗长工具结果应被压缩并留下标记");
    }

    private static async Task TestCompactionPipelineAsync()
    {
        var session = new AgentSession();
        for (int i = 0; i < 30; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('x', 300)));
        }

        var contextWindow = new ContextWindowCompactionStrategy(
            new SlidingWindowCompactionStrategy(),
            contextWindowTokens: 3000,
            maxOutputTokens: 500,
            reserveTokens: 500);
        Assert(contextWindow.EffectiveBudget == 2000,
            $"窗口预算应为 3000-500-500=2000，实际 {contextWindow.EffectiveBudget}");

        CompactionOutcome outcome = await contextWindow.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 1_000_000, MinRetainedMessages = 4 });
        Assert(outcome.RemovedMessages > 0, "配置预算很大时，上下文窗口仍应触发压缩。");
        Assert(session.EstimateTokenCount() <= 2000,
            $"压缩后 token 应落在窗口预算内，实际 {session.EstimateTokenCount()}");

        var toolSession = new AgentSession();
        var callMessage = new ChatMessage(ChatRole.Assistant);
        callMessage.Contents.Add(new FunctionCallContent("call_big", "big_tool", JsonUtils.ParseSafe("{}"), "{}"));
        var resultMessage = new ChatMessage(ChatRole.Tool);
        resultMessage.Contents.Add(new FunctionResultContent("call_big", "big_tool", new string('y', 5000)));
        toolSession.ChatHistory.Add(callMessage);
        toolSession.ChatHistory.Add(resultMessage);

        ICompactionStrategy pipeline = CompactionStrategies.Create("pipeline", ["toolResults", "sliding"]);
        Assert(pipeline.Name.Contains("pipeline", StringComparison.Ordinal) && pipeline.Name.Contains("toolResults", StringComparison.Ordinal),
            $"pipeline 名称应包含子策略，实际 {pipeline.Name}");

        await pipeline.CompactAsync(
            toolSession,
            new ScriptedChatClient(),
            new CompactionPreferences
            {
                TokenBudget = 1_000_000,
                ToolResultThreshold = 300,
                MinRetainedMessages = 2,
            });

        FunctionResultContent compacted = toolSession.ChatHistory.SelectMany(message => message.FunctionResults).First();
        Assert(compacted.Result.Length < 2000, $"工具结果应被压缩，实际长度 {compacted.Result.Length}");
        Assert(compacted.Result.Contains("已压缩", StringComparison.Ordinal), "工具结果应带压缩标记。");
    }

}
