using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 事件溯源基线：事件追加幂等/冲突、快照+事件回放、损坏事件跳过告警、沙箱工厂创建。
/// </summary>
public sealed class SessionEventTests
{
    [Fact]
    public async Task Append_IsMonotonicAndConflictAware()
    {
        var store = new InMemorySessionEventStore();
        SessionEventAppendResult first = await store.AppendAsync(
            "s1",
            0,
            [Draft("user_message", "hello", "k1")]);
        Assert.True(first.Ok);
        Assert.Equal(1, first.LastSeq);

        SessionEventAppendResult conflict = await store.AppendAsync(
            "s1",
            0,
            [Draft("assistant_message", "stale", "k2")]);
        Assert.False(conflict.Ok);
        Assert.True(conflict.Conflict);
        Assert.Equal(1, conflict.ActualSeq);

        SessionEventAppendResult duplicate = await store.AppendAsync(
            "s1",
            1,
            [Draft("user_message", "hello", "k1")]);
        Assert.True(duplicate.Ok);
        Assert.Equal(1, duplicate.Duplicates);
        Assert.Equal(1, duplicate.LastSeq);

        SessionEventAppendResult next = await store.AppendAsync(
            "s1",
            1,
            [Draft("assistant_message", "world", "k2")]);
        Assert.True(next.Ok);
        Assert.Equal(2, next.LastSeq);
    }

    [Fact]
    public async Task Rebuild_FromSnapshotPlusEvents_ProducesSameHistory()
    {
        var store = new InMemorySessionEventStore();
        var seed = new AgentSession { SessionId = "s2" };
        seed.ChatHistory.Add(ChatMessage.User("第一问"));
        string payload = JsonSerializer.Serialize(AgentSessionSerializer.Serialize(seed), AgentJson.Options);
        await store.AppendAsync("s2", 0, [new SessionEventDraft(SessionEventTypes.Snapshot, payload, "snapshot-1")]);
        await store.SaveSnapshotAsync("s2", 1, payload, 1, "auto");

        await store.AppendAsync("s2", 1, [MessageDraft(2, ChatMessage.Assistant("第一答"))]);
        await store.AppendAsync("s2", 2, [MessageDraft(3, ChatMessage.User("第二问"))]);

        SessionSnapshotRecord? snapshot = await store.ReadLatestSnapshotAsync("s2");
        IReadOnlyList<SessionEventRecord> events = await store.ReadAsync("s2", snapshot!.Seq);
        SessionReplayResult replay = SessionEventProjector.Rebuild("s2", snapshot, events);

        Assert.NotNull(replay.Session);
        Assert.Equal(3, replay.Session!.ChatHistory.Count);
        Assert.Equal("第一答", replay.Session.ChatHistory[1].Text);
        Assert.Equal("第二问", replay.Session.ChatHistory[2].Text);
        Assert.Equal(2, replay.Applied);
        Assert.Equal(0, replay.Skipped);
    }

    [Fact]
    public async Task Rebuild_SkipsCorruptEvent_WithoutBlockingSession()
    {
        var store = new InMemorySessionEventStore();
        await store.AppendAsync("s3", 0,
        [
            MessageDraft(1, ChatMessage.User("正常")),
            new SessionEventDraft(SessionEventTypes.AssistantMessage, "{not-json", "bad"),
            MessageDraft(3, ChatMessage.Assistant("后续")),
        ]);

        IReadOnlyList<SessionEventRecord> events = await store.ReadAsync("s3", 0);
        SessionReplayResult replay = SessionEventProjector.Rebuild("s3", null, events);

        Assert.NotNull(replay.Session);
        Assert.Equal(2, replay.Session!.ChatHistory.Count);
        Assert.Equal(1, replay.Skipped);
        Assert.Contains(replay.Warnings, warning => warning.Contains("seq=2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rebuild_UnknownEvent_IsSkippedWithoutWarning()
    {
        var store = new InMemorySessionEventStore();
        await store.AppendAsync("s4", 0,
        [
            MessageDraft(1, ChatMessage.User("hi")),
            new SessionEventDraft("future_event", "{}", "future"),
        ]);

        SessionReplayResult replay = SessionEventProjector.Rebuild("s4", null, await store.ReadAsync("s4", 0));
        Assert.Single(replay.Session!.ChatHistory);
        Assert.Equal(1, replay.Skipped);
        Assert.Empty(replay.Warnings);
    }

    [Fact]
    public void SandboxFactory_ProcessAndUnknownCustom()
    {
        var context = new ToolSandboxContext(
            Path.GetTempPath(),
            ["PATH"],
            1000,
            2000,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10));

        IToolSandbox? process = ToolSandboxRegistry.Create("process", null, context);
        Assert.NotNull(process);
        Assert.Equal("process", process!.Name);

        Assert.Null(ToolSandboxRegistry.Create("custom", "not-registered", context));
        Assert.Contains("process", ToolSandboxRegistry.Names);
    }

    private static SessionEventDraft Draft(string type, string text, string key)
        => new(type, JsonSerializer.Serialize(new Dictionary<string, object?> { ["text"] = text }, AgentJson.Options), key);

    private static SessionEventDraft MessageDraft(int index, ChatMessage message)
        => new(
            message.Role == ChatRole.User ? SessionEventTypes.UserMessage : SessionEventTypes.AssistantMessage,
            SessionEventPayloads.Message(message),
            SessionEventPayloads.MessageKey(index, message));
}
