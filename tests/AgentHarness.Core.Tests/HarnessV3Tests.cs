using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 第四轮 harness 优化回归：persist-before-execute、父取消传播、取消原因分类、
/// 超长工具结果 spill、稳定 system head / 前缀哈希。
/// </summary>
public sealed class HarnessV3Tests
{
    // ---------- 1. 强制 persist-before-execute ----------

    [Fact]
    public async Task PersistBeforeToolExecute_FailureAbortsWithoutRunningTools()
    {
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "echo", "{}"))
            .ThenText("不应到达");
        int executed = 0;
        AIFunction echo = new(
            "echo",
            "回显",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                executed++;
                return ValueTask.FromResult<object?>("ok");
            },
            category: "test");

        var agent = new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                Instructions = "测试",
                EnableCompaction = false,
                Tools = { echo },
            },
            new SilentLogger());

        var sink = new RecordingSink();
        var session = new AgentSession { SessionId = "persist-fail" };
        var options = new AgentRunOptions
        {
            EventSink = sink,
            CheckpointAsync = (_, _) => throw new IOException("磁盘只读"),
        };

        AgentResponse response = await agent.RunAsync([ChatMessage.User("执行")], session, options);

        Assert.Equal(0, executed);
        Assert.Equal(1, client.CallCount);
        Assert.Equal(ChatFinishReason.Error, response.FinishReason);
        Assert.Single(sink.OfType<SessionPersistenceFailedEvent>());
        RunCompletedEvent run = Assert.Single(sink.OfType<RunCompletedEvent>());
        Assert.Equal(RunTerminationReasons.SessionPersistenceFailed, run.TerminationReason);
        Assert.False(run.Succeeded);
        // 助手消息里的 tool_calls 必须有对应结果，历史才能被模型服务接受。
        Assert.Contains(session.ChatHistory.SelectMany(message => message.FunctionResults), item => item.CallId == "c1");
    }

    [Fact]
    public async Task PersistBeforeToolExecute_WithoutCheckpoint_StillRunsTools()
    {
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "echo", "{}"))
            .ThenText("完成");
        int executed = 0;
        AIFunction echo = new(
            "echo",
            "回显",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                executed++;
                return ValueTask.FromResult<object?>("ok");
            },
            category: "test");

        var agent = new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                Instructions = "测试",
                EnableCompaction = false,
                Tools = { echo },
            },
            new SilentLogger());

        var sink = new RecordingSink();
        await agent.RunAsync([ChatMessage.User("执行")], new AgentSession { SessionId = "no-checkpoint" }, new AgentRunOptions { EventSink = sink });

        Assert.Equal(1, executed);
        Assert.Equal(2, client.CallCount);
        Assert.Empty(sink.OfType<SessionPersistenceFailedEvent>());
    }

    // ---------- 2/3. 父取消传播与取消原因分类 ----------

    [Fact]
    public async Task CancelByParent_PropagatesAndRecordsReason()
    {
        await using var manager = new BackgroundAgentManager(
            (_, _) => Task.FromResult<AIAgent>(new ChatClientAgent(new BlockingChatClient(), new ChatClientAgentOptions { EnableCompaction = false }, new SilentLogger())),
            new BackgroundAgentOptions { MaxConcurrent = 1, TimeoutSeconds = 30 },
            new SilentLogger());

        BackgroundTaskInfo info = await manager.SpawnAsync(new BackgroundTaskRequest { Prompt = "长任务", OwnerSessionId = "s1" });
        await WaitUntilAsync(() => manager.Get(info.Id)?.Status == BackgroundTaskStatus.Running, TimeSpan.FromSeconds(5));

        int cancelled = await manager.CancelByParentAsync("s1", RunTerminationReasons.ParentCancel);
        BackgroundTaskInfo? done = await manager.WaitAsync(info.Id, TimeSpan.FromSeconds(10));

        Assert.Equal(1, cancelled);
        Assert.NotNull(done);
        Assert.Equal(BackgroundTaskStatus.Cancelled, done!.Status);
        Assert.Equal(RunTerminationReasons.ParentCancel, done.CancelReason);
        Assert.Contains("父运行", done.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelReason_UserCancel_IsRecorded()
    {
        await using var manager = NewBlockingManager(30);
        BackgroundTaskInfo info = await manager.SpawnAsync(new BackgroundTaskRequest { Prompt = "长任务", OwnerSessionId = "s2" });
        await WaitUntilAsync(() => manager.Get(info.Id)?.Status == BackgroundTaskStatus.Running, TimeSpan.FromSeconds(5));

        await manager.CancelAsync(info.Id);
        BackgroundTaskInfo? done = await manager.WaitAsync(info.Id, TimeSpan.FromSeconds(10));

        Assert.Equal(BackgroundTaskStatus.Cancelled, done!.Status);
        Assert.Equal(RunTerminationReasons.UserCancel, done.CancelReason);
    }

    [Fact]
    public async Task CancelReason_Timeout_IsRecorded()
    {
        await using var manager = NewBlockingManager(1);
        BackgroundTaskInfo info = await manager.SpawnAsync(new BackgroundTaskRequest { Prompt = "长任务", OwnerSessionId = "s3" });

        BackgroundTaskInfo? done = await manager.WaitAsync(info.Id, TimeSpan.FromSeconds(10));

        Assert.Equal(BackgroundTaskStatus.TimedOut, done!.Status);
        Assert.Equal(RunTerminationReasons.Timeout, done.CancelReason);
    }

    [Fact]
    public async Task CancelReason_ServerShutdown_IsRecorded()
    {
        var manager = NewBlockingManager(30);
        BackgroundTaskInfo info = await manager.SpawnAsync(new BackgroundTaskRequest { Prompt = "长任务", OwnerSessionId = "s4" });
        await WaitUntilAsync(() => manager.Get(info.Id)?.Status == BackgroundTaskStatus.Running, TimeSpan.FromSeconds(5));

        await manager.DisposeAsync();
        BackgroundTaskInfo? done = manager.Get(info.Id);

        Assert.Equal(BackgroundTaskStatus.Cancelled, done!.Status);
        Assert.Equal(RunTerminationReasons.ServerShutdown, done.CancelReason);
    }

    [Fact]
    public void CancellationReasons_NormalizeUnknownToUserCancel()
    {
        Assert.Equal(RunTerminationReasons.UserCancel, RunTerminationReasons.Normalize("unknown"));
        Assert.Equal(RunTerminationReasons.Disconnect, RunTerminationReasons.Normalize(RunTerminationReasons.Disconnect));
        Assert.True(RunTerminationReasons.IsCancellation(RunTerminationReasons.ParentCancel));
        Assert.False(RunTerminationReasons.IsCancellation(RunTerminationReasons.Timeout));
    }

    // ---------- 4. 超长工具结果 spill ----------

    [Fact]
    public async Task Spill_LargeResult_KeepsPreviewAndSupportsReadById()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 200, PreviewChars = 80, MaxFiles = 10, MaxTotalBytes = 1024 * 1024 },
                root);
            string big = new string('x', 5000);
            ToolInvoker invoker = NewInvoker(store);
            AIFunction tool = new("big", "大结果", JsonSchemaFactory.EmptyObjectSchema, (_, _) => ValueTask.FromResult<object?>(big), category: "test");
            var sink = new RecordingSink();

            FunctionResultContent result = await invoker.InvokeAsync(
                TestTools.Call("big", "{}", "c-big"),
                [tool],
                new AgentSession { SessionId = "spill" },
                sink,
                cancellationToken: CancellationToken.None);

            ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
            Assert.NotNull(completed.SpillId);
            Assert.True(completed.Truncated);
            Assert.Equal(5000, completed.ResultChars);
            Assert.Contains(completed.SpillId!, result.Result, StringComparison.Ordinal);
            Assert.True(result.Result.Length < 1000, "模型只应看到预览，不应拿到完整内容");

            string? restored = store.Read(completed.SpillId!);
            Assert.Equal(big, restored);

            AITool readTool = store.CreateReadTool();
            Assert.Equal("read_tool_result", readTool.Name);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Spill_SmallResult_IsUnchanged()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(new ToolResultSpillOptions { ThresholdChars = 1000 }, root);
            ToolInvoker invoker = NewInvoker(store);
            AIFunction tool = new("small", "小结果", JsonSchemaFactory.EmptyObjectSchema, (_, _) => ValueTask.FromResult<object?>("ok-small"), category: "test");
            var sink = new RecordingSink();

            FunctionResultContent result = await invoker.InvokeAsync(
                TestTools.Call("small", "{}", "c-small"),
                [tool],
                new AgentSession { SessionId = "spill-small" },
                sink,
                cancellationToken: CancellationToken.None);

            Assert.Equal("ok-small", result.Result);
            Assert.Null(Assert.Single(sink.OfType<ToolCallCompletedEvent>()).SpillId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Spill_Cleanup_RemovesExpiredAndOversizedFiles()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 10, MaxFiles = 2, MaxTotalBytes = 1024 * 1024, RetentionHours = 1 },
                root);
            string oldId = store.Save("old", "c1", new string('a', 100))!;
            Assert.NotNull(oldId);
            string oldPath = Path.Combine(store.RootDirectory, oldId + ".txt");
            File.SetLastWriteTimeUtc(oldPath, DateTime.UtcNow.AddHours(-3));

            int removed = store.Cleanup();

            Assert.Equal(1, removed);
            Assert.False(File.Exists(oldPath));
            Assert.Null(store.Read(oldId));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Spill_PathEscape_IsRejected()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(new ToolResultSpillOptions { ThresholdChars = 10 }, root);
            Assert.Null(store.Read("../escape"));
            Assert.Null(store.Read("..\\escape"));
            Assert.Null(store.Read("spill-../../etc/passwd"));
            Assert.False(store.Delete("../escape"));
            Assert.DoesNotContain(
                Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories),
                entry => Path.GetFullPath(entry).Contains("..", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Spill_RespectsPerFileAndTotalLimits()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 10, MaxPerFileChars = 500, MaxTotalBytes = 300, MaxFiles = 10 },
                root);
            // 单条超过总量上限：拒绝落盘（调用方退回内存截断）。
            Assert.Null(store.Save("huge", "c1", new string('x', 5000)));

            var wide = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 10, MaxPerFileChars = 500, MaxTotalBytes = 1024 * 1024 },
                root);
            string id = wide.Save("wide", "c2", new string('y', 5000))!;
            Assert.NotNull(id);
            string text = File.ReadAllText(Path.Combine(wide.RootDirectory, id + ".txt"));
            Assert.True(text.Length < 5000);
            Assert.Contains("单条上限", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ---------- 5. 稳定 system head / 前缀哈希 ----------

    [Fact]
    public async Task StableSystemHead_KeepsPrefixStableWhenDynamicContextChanges()
    {
        int tick = 0;
        var client = new ScriptedChatClient().ThenText("第一次").ThenText("第二次");
        var agent = new ChatClientAgent(
            client,
            new ChatClientAgentOptions
            {
                Instructions = "BASE-INSTRUCTIONS",
                EnableCompaction = false,
                ContextProviders =
                {
                    new StableRulesProvider("RULES-稳定"),
                    new DynamicClockProvider(() => "时间=" + (++tick)),
                },
            },
            new SilentLogger());

        var sink = new RecordingSink();
        var session = new AgentSession { SessionId = "prompt" };
        await agent.RunAsync([ChatMessage.User("第一次")], session, new AgentRunOptions { EventSink = sink });
        await agent.RunAsync([ChatMessage.User("第二次")], session, new AgentRunOptions { EventSink = sink });

        string first = client.RequestOptions[0]!.Instructions!;
        string second = client.RequestOptions[1]!.Instructions!;
        Assert.StartsWith("BASE-INSTRUCTIONS", first, StringComparison.Ordinal);
        Assert.True(
            first.IndexOf("RULES-稳定", StringComparison.Ordinal) <
            first.IndexOf(SystemPromptComposer.DynamicMarker, StringComparison.Ordinal),
            "稳定区必须在动态标记之前");
        Assert.True(
            first.IndexOf(SystemPromptComposer.DynamicMarker, StringComparison.Ordinal) <
            first.IndexOf("时间=1", StringComparison.Ordinal),
            "动态上下文必须在稳定前缀之后");
        Assert.Contains("时间=2", second, StringComparison.Ordinal);

        List<SystemPromptEvent> events = sink.OfType<SystemPromptEvent>().ToList();
        Assert.Equal(2, events.Count);
        Assert.True(events[0].PrefixChanged);
        Assert.False(events[1].PrefixChanged);
        Assert.Equal(events[0].PrefixHash, events[1].PrefixHash);
        Assert.Contains(events[1].DynamicSections, name => name.Contains("DynamicClock", StringComparison.Ordinal));
        Assert.Equal("BASE-INSTRUCTIONS\n\nRULES-稳定".Length, events[1].StableChars);
    }

    private static BackgroundAgentManager NewBlockingManager(int timeoutSeconds)
        => new(
            (_, _) => Task.FromResult<AIAgent>(new ChatClientAgent(
                new BlockingChatClient(),
                new ChatClientAgentOptions { EnableCompaction = false },
                new SilentLogger())),
            new BackgroundAgentOptions { MaxConcurrent = 1, TimeoutSeconds = timeoutSeconds },
            new SilentLogger());

    private static ToolInvoker NewInvoker(ToolResultSpillStore store)
        => new(new SilentLogger(), new ToolInvokerOptions
        {
            MaxResultChars = 100_000,
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
            SpillStore = store,
        });

    private static string NewTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "harness-spill-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }
    }

    private sealed class BlockingChatClient : IChatClient
    {
        public string ProviderName => "blocking";

        public async Task<ChatResponse> GetResponseAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return new ChatResponse(ChatMessage.Assistant("unreachable"), ChatFinishReason.Stop);
        }
    }

    private sealed class StableRulesProvider(string text) : AIContextProvider
    {
        public override bool IsStableContext => true;

        protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Instructions = text });
    }

    private sealed class DynamicClockProvider(Func<string> text) : AIContextProvider
    {
        protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
            => new(new AIContext { Instructions = text() });
    }
}
