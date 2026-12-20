using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Web.Tests;

/// <summary>
/// 审批模式作用域：会话/团队覆盖只影响对应会话，进程默认仍作为回退；
/// 切换模式后该会话挂起的审批立即了结，不影响其他会话。
/// </summary>
public sealed class ApprovalModeScopeTests
{
    private static AIFunction WriteTool()
        => new(
            "write_file",
            "写文件",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => new ValueTask<object?>("ok"),
            requiresApproval: true,
            category: "file");

    private static ToolApprovalRequest Request(AgentSession session, string callId = "call-1")
        => new(callId, WriteTool(), new AIFunctionArguments(), "{}", session);

    private static AgentSession Session(string id, string? mode = null)
    {
        var session = new AgentSession { SessionId = id };
        if (mode is not null)
        {
            session.StateBag.SetValue(ApprovalBroker.SessionModeStateKey, mode);
        }

        return session;
    }

    [Fact]
    public void UnknownModeName_IsRejectedWithoutChangingState()
    {
        var broker = new ApprovalBroker(ApprovalMode.ReadOnly, 30);
        Assert.False(ApprovalBroker.TryParseModeName("loud", out _));
        Assert.Equal(ApprovalMode.ReadOnly, broker.Mode);
    }

    [Fact]
    public async Task SessionOverride_AppliesToThatSessionOnly()
    {
        var broker = new ApprovalBroker(ApprovalMode.ReadOnly, 30);
        AgentSession allowed = Session("s-allowed", "all");
        AgentSession fallback = Session("s-fallback");

        Assert.Equal(ApprovalMode.ApproveAll, broker.ResolveMode(allowed));
        Assert.Equal(ApprovalMode.ReadOnly, broker.ResolveMode(fallback));
        Assert.Equal(
            ToolApprovalDecision.Approve,
            await broker.EvaluateAsync(Request(allowed, "call-a")));
        Assert.False(broker.ShouldPrompt("s-allowed", "write_file", "file", modeOverride: broker.ResolveMode(allowed)));
        Assert.True(broker.ShouldPrompt("s-fallback", "write_file", "file"));

        AgentSession denied = Session("s-denied", "deny");
        Assert.Equal(
            ToolApprovalDecision.Deny,
            await broker.EvaluateAsync(Request(denied, "call-b")));
        Assert.Empty(broker.ListPending());
    }

    [Fact]
    public async Task ResolvePendingForSession_OnlyCompletesMatchingSession()
    {
        var broker = new ApprovalBroker(ApprovalMode.ReadOnly, 30);
        AgentSession first = Session("s-1");
        AgentSession second = Session("s-2");

        Task<ToolApprovalDecision> firstTask = broker.EvaluateAsync(Request(first, "call-1")).AsTask();
        Task<ToolApprovalDecision> secondTask = broker.EvaluateAsync(Request(second, "call-2")).AsTask();

        DateTime deadline = DateTime.UtcNow.AddSeconds(2);
        while (broker.ListPending().Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, broker.ListPending().Count);
        Assert.Equal(1, broker.ResolvePendingForSession("s-1", approved: true));
        Assert.Equal(ToolApprovalDecision.Approve, await firstTask.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(secondTask.IsCompleted, "其他会话的挂起审批不应被一并了结");

        Assert.True(broker.Decide("call-2", approved: false));
        Assert.Equal(ToolApprovalDecision.Deny, await secondTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void GlobalModeChange_StillAppliesToSessionsWithoutOverride()
    {
        var broker = new ApprovalBroker(ApprovalMode.ReadOnly, 30);
        AgentSession plain = Session("s-plain");
        AgentSession overridden = Session("s-overridden", "readonly");

        Assert.True(broker.TrySetMode("all"));
        Assert.Equal(ApprovalMode.ApproveAll, broker.ResolveMode(plain));
        Assert.Equal(ApprovalMode.ReadOnly, broker.ResolveMode(overridden));
        Assert.False(broker.ShouldPrompt("s-plain", "write_file", "file", modeOverride: broker.ResolveMode(plain)));
        Assert.True(broker.ShouldPrompt("s-overridden", "write_file", "file", modeOverride: broker.ResolveMode(overridden)));
    }
}
