using System.Diagnostics;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 被放弃的阻塞工具仍会在后台线程运行（托管线程无法强杀），
/// 这里验证可观测台账与熔断：连续放弃后不再继续堆积调用。
/// </summary>
public sealed class ToolAbandonmentGuardTests
{
    private static AIFunction PendingTool(string name, TaskCompletionSource<object?> release)
        => new(
            name,
            "等待一个永不完成的信号（模拟不响应取消令牌的下游）",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => new ValueTask<object?>(release.Task),
            category: "test");

    private static ToolInvoker Invoker()
        => new(
            new SilentLogger(),
            new ToolInvokerOptions
            {
                Timeout = TimeSpan.FromMilliseconds(120),
                ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools,
            });

    [Fact]
    public async Task AbandonedTool_IsTrackedAndTripsCircuitToStopThreadAccumulation()
    {
        string name = "blocking-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ToolInvoker invoker = Invoker();
            var sink = new RecordingSink();
            var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            for (int i = 0; i < 2; i++)
            {
                FunctionResultContent timedOut = await invoker.InvokeAsync(
                    TestTools.Call(name),
                    [PendingTool(name, release)],
                    new AgentSession(),
                    sink);
                Assert.True(timedOut.IsError);
                Assert.Equal(ToolCallStatus.TimedOut, sink.OfType<ToolCallCompletedEvent>().Last().Status);
            }

            Assert.True(
                ToolAbandonmentGuard.ActiveAbandonedFor(name) >= 1,
                "被放弃的调用应记入后台台账");
            Assert.True(ToolAbandonmentGuard.IsTripped(name), "连续两次放弃后应熔断");

            var stopwatch = Stopwatch.StartNew();
            FunctionResultContent tripped = await invoker.InvokeAsync(
                TestTools.Call(name),
                [PendingTool(name, release)],
                new AgentSession(),
                sink);
            stopwatch.Stop();

            Assert.True(tripped.IsError);
            ToolCallCompletedEvent rejected = sink.OfType<ToolCallCompletedEvent>().Last();
            Assert.Equal(ToolCallStatus.Failed, rejected.Status);
            Assert.Contains("熔断", rejected.ResultText);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromMilliseconds(100),
                $"熔断后应快速失败，实际耗时 {stopwatch.ElapsedMilliseconds}ms");

            // 释放后台调用：活跃计数应回落（熔断状态保留到冷却期结束）。
            release.TrySetResult("late");
            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (ToolAbandonmentGuard.ActiveAbandonedFor(name) > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(0, ToolAbandonmentGuard.ActiveAbandonedFor(name));
        }
        finally
        {
            ToolAbandonmentGuard.Reset(name);
        }
    }
}
