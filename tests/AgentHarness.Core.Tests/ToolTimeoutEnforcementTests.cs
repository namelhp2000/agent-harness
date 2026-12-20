using System.Diagnostics;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 工具级超时的强制语义：即使工具实现不响应取消令牌（同步阻塞的插件/脚本/SDK），
/// 单次调用也不能无限期占住会话；调用方取消时同样要尽快返回。
/// </summary>
public sealed class ToolTimeoutEnforcementTests
{
    private static AIFunction Blocking(int milliseconds)
        => new(
            "blocking",
            "不响应取消令牌的同步阻塞工具",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                Thread.Sleep(milliseconds);
                return new ValueTask<object?>("done");
            },
            category: "test");

    private static ToolInvoker Invoker(TimeSpan timeout)
        => new(
            new SilentLogger(),
            new ToolInvokerOptions { Timeout = timeout, ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools });

    [Fact]
    public async Task Timeout_IsEnforcedEvenWhenToolIgnoresCancellation()
    {
        var sink = new RecordingSink();
        var stopwatch = Stopwatch.StartNew();
        FunctionResultContent result = await Invoker(TimeSpan.FromMilliseconds(150)).InvokeAsync(
            TestTools.Call("blocking"),
            [Blocking(1500)],
            new AgentSession(),
            sink);
        stopwatch.Stop();

        Assert.True(result.IsError);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(1000),
            $"调用耗时 {stopwatch.Elapsed.TotalMilliseconds:0}ms，超时未生效");
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.TimedOut, completed.Status);
        Assert.Equal(ToolErrorCodes.Timeout, completed.ErrorCode);
    }

    [Fact]
    public async Task CallerCancellation_ReturnsWithoutWaitingForBlockingTool()
    {
        var sink = new RecordingSink();
        using var cts = new CancellationTokenSource();
        var stopwatch = Stopwatch.StartNew();
        Task<FunctionResultContent> running = Invoker(TimeSpan.FromSeconds(30)).InvokeAsync(
            TestTools.Call("blocking"),
            [Blocking(1500)],
            new AgentSession(),
            sink,
            cancellationToken: cts.Token);

        await Task.Delay(100);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(1000),
            $"取消后耗时 {stopwatch.Elapsed.TotalMilliseconds:0}ms，未及时退出");
        Assert.Empty(sink.OfType<ToolCallCompletedEvent>());
    }
}
