using System.Collections.Concurrent;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools;

/// <summary>
/// 被放弃的阻塞工具台账与熔断。
/// 托管线程无法强制中止，因此这里做两件可辩护的事：
/// 1) 记录仍在后台运行的“已放弃调用”数量并输出指标，避免泄漏不可见；
/// 2) 同一工具连续多次不响应取消令牌时，在冷却期内快速失败，
///    防止调用方不断重试继续堆积不可回收的线程。
/// 工具正常完成（在超时前返回）会清除连续计数，视为已恢复。
/// </summary>
public static class ToolAbandonmentGuard
{
    /// <summary>连续被放弃多少次后进入熔断；第一次超时仍允许调用方观察与重试。</summary>
    private const int TripThreshold = 2;

    /// <summary>熔断冷却期。</summary>
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

    private static readonly ConcurrentDictionary<string, ToolState> States = new(StringComparer.Ordinal);

    /// <summary>当前仍在后台运行的已放弃调用数（用于泄漏观测）。</summary>
    public static int ActiveAbandoned
        => States.Values.Sum(state => Math.Max(0, Volatile.Read(ref state.Active)));

    /// <summary>指定工具当前仍在后台运行的已放弃调用数。</summary>
    public static int ActiveAbandonedFor(string toolName)
        => States.TryGetValue(toolName, out ToolState? state)
            ? Math.Max(0, Volatile.Read(ref state.Active))
            : 0;

    /// <summary>该工具是否因连续不响应取消而处于熔断冷却期。</summary>
    public static bool IsTripped(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName) || !States.TryGetValue(toolName, out ToolState? state))
        {
            return false;
        }

        long until = Interlocked.Read(ref state.BlockedUntilTicks);
        if (until == 0)
        {
            return false;
        }

        if (DateTime.UtcNow.Ticks < until)
        {
            return true;
        }

        Interlocked.CompareExchange(ref state.BlockedUntilTicks, 0, until);
        return false;
    }

    /// <summary>登记一次“已放弃等待”：调用不会返回，任务仍在后台运行。</summary>
    public static void Abandon(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return;
        }

        ToolState state = States.GetOrAdd(toolName, static _ => new ToolState());
        Interlocked.Increment(ref state.Active);
        int consecutive = Interlocked.Increment(ref state.ConsecutiveAbandoned);
        HarnessMetrics.Count("tool.abandoned");
        if (consecutive >= TripThreshold)
        {
            Interlocked.Exchange(
                ref state.BlockedUntilTicks,
                DateTime.UtcNow.Add(Cooldown).Ticks);
            HarnessMetrics.Count("tool.abandoned.trip");
        }
    }

    /// <summary>被放弃的后台调用最终结束（成功或异常），减少活跃泄漏计数。</summary>
    public static void Release(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName) || !States.TryGetValue(toolName, out ToolState? state))
        {
            return;
        }

        if (Interlocked.Decrement(ref state.Active) < 0)
        {
            Interlocked.Exchange(ref state.Active, 0);
        }

        HarnessMetrics.Count("tool.abandoned.released");
    }

    /// <summary>工具在超时前正常完成：清除连续放弃计数与熔断状态。</summary>
    public static void Succeeded(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName) || !States.TryGetValue(toolName, out ToolState? state))
        {
            return;
        }

        Interlocked.Exchange(ref state.ConsecutiveAbandoned, 0);
        Interlocked.Exchange(ref state.BlockedUntilTicks, 0);
    }

    /// <summary>测试辅助：清理指定工具的台账，避免用例间互相影响。</summary>
    public static void Reset(string toolName) => States.TryRemove(toolName, out _);

    private sealed class ToolState
    {
        public int Active;
        public int ConsecutiveAbandoned;
        public long BlockedUntilTicks;
    }
}
