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
    private static async Task TestSessionPersistenceAsync(string workRoot, IHarnessLogger logger)
    {
        var store = new FileAgentSessionStore(Path.Combine(workRoot, "sessions"));
        var client = new ScriptedChatClient()
            .ThenCallTool("todos_add", """{"items":["整理需求","实现功能"]}""")
            .ThenText("已记录待办");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableTodo = true;

        AgentSession session;
        await using (HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger))
        {
            session = await runtime.Agent.CreateSessionAsync();
            await runtime.Agent.RunAsync("列个待办", session);
        }

        var provider = new TodoProvider();
        Assert(provider.GetItems(session).Count == 2, "待办应有 2 条");
        await store.SaveAsync(session);

        AgentSession? loaded = await store.LoadAsync(session.SessionId);
        Assert(loaded is not null, "会话应能重新加载");
        Assert(loaded!.ChatHistory.Count == session.ChatHistory.Count, "历史消息数应一致");
        Assert(provider.GetItems(loaded).Count == 2, "待办状态应随会话恢复");

        IReadOnlyList<SessionSummary> list = await store.ListAsync();
        Assert(list.Any(s => s.SessionId == session.SessionId), "会话列表应包含刚保存的会话");
    }

    private static async Task TestTodoAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new MockChatClient();
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableTodo = true;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("帮我列个待办", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null, "应产生工具结果");
        Assert(!result!.IsError, $"待办工具不应失败：{result.Result}");
        Assert(result.Result.Contains("分析需求", StringComparison.Ordinal), $"待办内容缺失：{result.Result}");
        Assert(new TodoProvider().GetItems(session).Count == 2, "会话状态应记录 2 条待办");
    }

    private static async Task TestAsyncToolAsync(string repoRoot, string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTool(
                "run_skill_script",
                JsonSerializer.Serialize(new
                {
                    skill = "workspace-inspector",
                    script = "scripts/smoke.sh",
                    arguments = workRoot,
                }))
            .ThenText("脚本完成");

        HarnessOptions options = BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll), skills: true);
        options.SkillPaths.Add(Path.Combine(repoRoot, "skills"));

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("运行技能脚本", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null && !result.IsError, $"脚本工具执行失败：{result?.Result}");
        Assert(result!.Result.Contains("OK workspace-inspector", StringComparison.Ordinal), $"脚本输出缺失：{result.Result}");
        Assert(!result.Result.Contains("Task`1", StringComparison.Ordinal), "异步工具结果未被等待：" + result.Result);
        Assert(response.Text == "脚本完成", $"最终文本不符合预期：{response.Text}");
    }

    private static async Task TestStreamingAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("流式增量输出");
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools), logger);

        AgentSession session = await runtime.Agent.CreateSessionAsync();
        var sb = new StringBuilder();
        await foreach (AgentResponseUpdate update in runtime.Agent.RunStreamingAsync([ChatMessage.User("你好")], session))
        {
            sb.Append(update.Text);
        }

        Assert(sb.ToString().Contains("流式增量输出", StringComparison.Ordinal), $"流式输出不符合预期：{sb}");
        Assert(session.ChatHistory.Count == 2, $"流式运行后历史应为 2 条，实际 {session.ChatHistory.Count}");
    }

    private static async Task TestInjectionAfterRoundAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("第一段").ThenText("已回应插话");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableSkills = false;
        options.EnableCompaction = false;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = new AgentSession { SessionId = "inject-after-round" };
        int polls = 0;
        var runOptions = new AgentRunOptions
        {
            // 第一次轮询为空；末轮模型响应后再轮询时注入一条消息。
            MessageProvider = () => ++polls == 2 ? [ChatMessage.User("迟到的插话")] : [],
        };

        await runtime.Agent.RunAsync("开始", session, runOptions);

        Assert(client.Requests.Count == 2, $"末轮插话应追加一轮模型调用，实际 {client.Requests.Count} 次");
        Assert(session.ChatHistory.Any(m =>
                m.Role == ChatRole.User && m.Text.Contains("迟到的插话", StringComparison.Ordinal)),
            "插话消息应写入会话历史");
        Assert(session.ChatHistory.Any(m =>
                m.Role == ChatRole.Assistant && m.Text.Contains("已回应插话", StringComparison.Ordinal)),
            "第二轮模型回复应写入会话历史");
    }

    private static async Task TestPartialStreamAsync(string workRoot, IHarnessLogger logger)
    {
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            new PartialStreamingChatClient(), BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools), logger);

        var session = new AgentSession { SessionId = "partial-stream" };
        using var cts = new CancellationTokenSource();
        bool cancelled = false;
        try
        {
            await foreach (AgentResponseUpdate update in runtime.Agent
                .RunStreamingAsync([ChatMessage.User("打个招呼")], session, null, cts.Token))
            {
                if (update.Text.Length > 0)
                {
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert(cancelled, "取消应向上传播，而不是被吞掉");
        Assert(session.ChatHistory.Any(m =>
                m.Role == ChatRole.Assistant && m.Text.Contains("部分回复", StringComparison.Ordinal)),
            "取消后应保留已输出的部分回复");
    }

    private static async Task TestMessageInjectionAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("now", "{}").ThenText("时间已获取");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableMessageInjection = true;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = await runtime.Agent.CreateSessionAsync();

        bool served = false;
        var events = new List<AgentEvent>();
        var runOptions = new AgentRunOptions
        {
            EventSink = new DelegateAgentEventSink(events.Add),
            MessageProvider = () =>
            {
                if (served)
                {
                    return [];
                }

                served = true;
                return [ChatMessage.User("补充：只需要时间")];
            },
        };

        await runtime.Agent.RunAsync([ChatMessage.User("现在几点")], session, runOptions);

        Assert(events.OfType<MessageInjectedEvent>().Any(e => e.Text.Contains("补充", StringComparison.Ordinal)), "应发出 MessageInjectedEvent");
        Assert(session.ChatHistory.Any(m => m.Role == ChatRole.User && m.Text.Contains("补充", StringComparison.Ordinal)), "注入消息应写入会话历史");
    }

    private static async Task TestCheckpointAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("now", "{}").ThenText("完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = await runtime.Agent.CreateSessionAsync();

        int checkpoints = 0;
        var runOptions = new AgentRunOptions
        {
            CheckpointAsync = (_, _) =>
            {
                checkpoints++;
                return Task.CompletedTask;
            },
        };

        await runtime.Agent.RunAsync("检查点测试", session, runOptions);
        Assert(checkpoints >= 3, $"应至少触发 3 次检查点，实际 {checkpoints}");
    }

    private static Task TestSessionStoreSelectionAsync(string workRoot)
    {
        var config = new HarnessConfig();
        config.Sessions.Store = "memory";
        Assert(HarnessRuntimeBuilder.CreateSessionStore(config, null) is InMemoryAgentSessionStore, "store=memory 应使用内存存储");

        config.Sessions.Store = "file";
        config.Sessions.Directory = Path.Combine(workRoot, "store-file");
        Assert(HarnessRuntimeBuilder.CreateSessionStore(config, null) is FileAgentSessionStore, "store=file 应使用文件存储");

        return Task.CompletedTask;
    }

    private static async Task TestDatabaseSessionStoreAsync(string workRoot)
    {
        string directory = Path.Combine(workRoot, "db-session");
        Directory.CreateDirectory(directory);
        using HarnessDatabase database = HarnessDatabase.Create(new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = "Data Source=session-test.db",
            AutoMigrate = true,
        }, directory);
        database.Initialize();

        var store = new SqlSugarAgentSessionStore(database);
        var session = new AgentSession { SessionId = "db-session-test" };
        session.ChatHistory.Add(ChatMessage.User("数据库会话持久化测试"));
        await store.SaveAsync(session);

        AgentSession? loaded = await store.LoadAsync("db-session-test");
        Assert(loaded is not null && loaded.ChatHistory.Count == 1, "会话应能从数据库恢复");
        Assert(loaded!.ChatHistory[0].Text.Contains("数据库会话", StringComparison.Ordinal), "会话内容应保持一致");

        IReadOnlyList<SessionSummary> list = await store.ListAsync();
        Assert(list.Any(item => item.SessionId == "db-session-test"), "会话列表应包含数据库中的会话");

        Assert(await store.DeleteAsync("db-session-test"), "删除会话应返回 true");
        Assert(await store.LoadAsync("db-session-test") is null, "删除后不应再读到会话");
    }

}
