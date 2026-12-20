using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 工具执行契约：所有路径都产出「开始 + 结束」事件，且结束事件带稳定的状态与错误码。
/// 这些断言替代了靠中文错误文本推断状态的做法。
/// </summary>
public sealed class ToolContractTests
{
    private static ToolInvoker CreateInvoker(int maxResultChars = 32000, int maxRetries = 0, TimeSpan? timeout = null)
        => new(null, new ToolInvokerOptions
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(5),
            MaxResultChars = maxResultChars,
            MaxRetries = maxRetries,
            ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools,
        });

    private static (AgentSession Session, RecordingSink Sink) Context()
        => (new AgentSession(), new RecordingSink());

    [Fact]
    public async Task UnknownTool_ProducesStartedAndCompletedWithCode()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker().InvokeAsync(
            TestTools.Call("missing_tool"),
            [TestTools.Echo()],
            session,
            sink);

        Assert.True(result.IsError);
        Assert.Single(sink.OfType<ToolCallStartedEvent>());
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.UnknownTool, completed.Status);
        Assert.Equal(ToolErrorCodes.UnknownTool, completed.ErrorCode);
        Assert.True(completed.IsError);
    }

    [Fact]
    public async Task MissingRequiredArgument_IsClassifiedAsInvalidArguments()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker().InvokeAsync(
            TestTools.Call("needs_path"),
            [TestTools.RequiresPath()],
            session,
            sink);

        Assert.True(result.IsError);
        Assert.Contains("参数校验失败", result.Result, StringComparison.Ordinal);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.InvalidArguments, completed.Status);
        Assert.Equal(ToolErrorCodes.InvalidArgs, completed.ErrorCode);
    }

    [Fact]
    public async Task ToolException_IsFailedWithAttemptCount()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker().InvokeAsync(
            TestTools.Call("broken"),
            [TestTools.Throws()],
            session,
            sink);

        Assert.True(result.IsError);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.Failed, completed.Status);
        Assert.Equal(1, completed.Attempts);
    }

    [Fact]
    public async Task Timeout_IsClassifiedAsTimedOut()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker(timeout: TimeSpan.FromMilliseconds(50)).InvokeAsync(
            TestTools.Call("slow"),
            [TestTools.Slow(2000)],
            session,
            sink);

        Assert.True(result.IsError);
        Assert.Contains("超时", result.Result, StringComparison.Ordinal);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.TimedOut, completed.Status);
        Assert.Equal(ToolErrorCodes.Timeout, completed.ErrorCode);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesAndSkipsCompletionEvent()
    {
        (AgentSession session, RecordingSink sink) = Context();
        using var cts = new CancellationTokenSource();
        Task<FunctionResultContent> running = CreateInvoker().InvokeAsync(
            TestTools.Call("slow"),
            [TestTools.Slow(5000)],
            session,
            sink,
            cancellationToken: cts.Token);

        await Task.Delay(50);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Single(sink.OfType<ToolCallStartedEvent>());
        Assert.Empty(sink.OfType<ToolCallCompletedEvent>());
    }

    [Fact]
    public async Task ApprovalDenied_IsDeniedAndStillEmitsBothCards()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker().InvokeAsync(
            TestTools.Call("write_note"),
            [TestTools.Writer()],
            session,
            sink);

        Assert.True(result.IsError);
        Assert.Contains("审批", result.Result, StringComparison.Ordinal);
        Assert.Single(sink.OfType<ApprovalRequestedEvent>());
        Assert.Single(sink.OfType<ToolCallStartedEvent>());
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.Denied, completed.Status);
        Assert.Equal("审批被拒绝，工具未执行。", completed.ResultPreview);
        Assert.Equal(ToolErrorCodes.ApprovalDenied, completed.ErrorCode);
    }

    [Fact]
    public async Task OversizedResult_IsMarkedTruncatedWithOriginalLength()
    {
        (AgentSession session, RecordingSink sink) = Context();
        string payload = new('x', 500);
        FunctionResultContent result = await CreateInvoker(maxResultChars: 100).InvokeAsync(
            TestTools.Call("echo"),
            [TestTools.Echo(result: payload)],
            session,
            sink);

        Assert.True(result.Result.Length > 100);
        Assert.Contains("结果被截断", result.Result, StringComparison.Ordinal);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.True(completed.Truncated);
        Assert.Equal(payload.Length, completed.ResultChars);
        Assert.Equal(ToolCallStatus.Succeeded, completed.Status);
    }

    [Fact]
    public async Task StructuredJsonFailure_IsClassifiedAsError()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker().InvokeAsync(
            TestTools.Call("json_failure"),
            [TestTools.JsonFailure()],
            session,
            sink);

        Assert.True(result.IsError);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.Failed, completed.Status);
        Assert.Equal(ToolErrorCodes.ToolError, completed.ErrorCode);
    }

    [Fact]
    public async Task SuccessfulTool_ReportsOkCode()
    {
        (AgentSession session, RecordingSink sink) = Context();
        FunctionResultContent result = await CreateInvoker().InvokeAsync(
            TestTools.Call("echo"),
            [TestTools.Echo()],
            session,
            sink);

        Assert.False(result.IsError);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.Succeeded, completed.Status);
        Assert.Equal(ToolErrorCodes.None, completed.ErrorCode);
    }
}
