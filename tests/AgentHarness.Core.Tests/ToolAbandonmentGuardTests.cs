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
    private static AIFunction Blocking(string name, int milliseconds)
        => new(
            name,
            "不响应取消令牌的同步阻塞工具",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                Thread.Sleep(milliseconds);
                return new ValueTask<object?>("done");
            },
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

            for (int i = 0; i < 2; i++)
            {
                FunctionResultContent timedOut = await invoker.InvokeAsync(
                    TestTools.Call(name),
                    [Blocking(name, 800)],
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
                [Blocking(name, 800)],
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

            // 后台线程最终结束后，活跃计数回落（熔断状态保留到冷却期结束）。
            await Task.Delay(1000);
            Assert.Equal(0, ToolAbandonmentGuard.ActiveAbandonedFor(name));
        }
        finally
        {
            ToolAbandonmentGuard.Reset(name);
        }
    }
}
