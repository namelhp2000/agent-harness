using System.Diagnostics;

namespace AgentHarness.Abstractions.Agent;

/// <summary>
/// 用户等待计时器：反问 / 工具审批等待期间把运行预算暂停，等待时长不计入单轮墙钟预算。
/// 否则预算拉长到 1 小时后，用户思考 50 分钟再回答仍会“一回答就超时”，
/// 与“等待用户不算处理时间”的语义相悖。
/// </summary>
public sealed class UserWaitClock
{
    private long _waitedTicks;

    /// <summary>本 run 累计等待用户的时长。</summary>
    public TimeSpan Waited => TimeSpan.FromTicks(Interlocked.Read(ref this._waitedTicks));

    public void Add(TimeSpan elapsed)
    {
        if (elapsed > TimeSpan.Zero)
        {
            Interlocked.Add(ref this._waitedTicks, elapsed.Ticks);
        }
    }

    /// <summary>开始一段等待；返回的 scope 释放时把本次等待时长累加进 <see cref="Waited"/>。</summary>
    public IDisposable Pause() => new WaitScope(this);

    private sealed class WaitScope : IDisposable
    {
        private readonly UserWaitClock _clock;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        private int _disposed;

        public WaitScope(UserWaitClock clock) => this._clock = clock;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this._disposed, 1) == 1)
            {
                return;
            }

            this._clock.Add(Stopwatch.GetElapsedTime(this._startedAt));
        }
    }
}
