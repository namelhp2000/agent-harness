using AgentHarness.Core.Concurrency;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 按 key 的事件闸门必须可回收：运行结束后不能永久保留 SemaphoreSlim，
/// 且回收与并发 Acquire 不能丢串行化或死锁。
/// </summary>
public sealed class KeyedSemaphoreGateTests
{
    [Fact]
    public async Task SameKey_IsSerialized_AndRetireRemovesEntry()
    {
        var gate = new KeyedSemaphoreGate();
        IDisposable first = await gate.AcquireAsync("run-1");
        Task<IDisposable> second = gate.AcquireAsync("run-1").AsTask();

        await Task.Delay(120);
        Assert.False(second.IsCompleted, "同一 key 的第二个租约不应在第一个释放前完成");
        Assert.Equal(1, gate.Count);

        first.Dispose();
        IDisposable held = await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, gate.Count);

        gate.Retire("run-1");
        Assert.Equal(0, gate.Count);

        // 旧租约释放不抛异常；新 Acquire 使用新闸门且立即可用。
        held.Dispose();
        Assert.Equal(0, gate.Count);
        using (await gate.AcquireAsync("run-1"))
        {
            Assert.Equal(1, gate.Count);
        }
    }

    [Fact]
    public async Task ConcurrentAcquireAndRetire_CompletesWithoutDeadlockAndLeavesNoEntry()
    {
        var gate = new KeyedSemaphoreGate();
        var tasks = new List<Task>();
        for (int i = 0; i < 50; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                for (int round = 0; round < 20; round++)
                {
                    using (await gate.AcquireAsync("run-" + (index % 5)).ConfigureAwait(false))
                    {
                        await Task.Yield();
                    }
                }
            }));
        }

        for (int i = 0; i < 5; i++)
        {
            gate.Retire("run-" + i);
            await Task.Delay(2);
        }

        Task all = Task.WhenAll(tasks);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10))));
        await all;

        for (int i = 0; i < 5; i++)
        {
            gate.Retire("run-" + i);
        }

        Assert.Equal(0, gate.Count);
    }
}
