using System.Collections.Concurrent;
using System.Diagnostics;

namespace AgentHarness.Core.Diagnostics;

/// <summary>
/// 进程级轻量性能计数器：只做无锁原子累加，不参与任何业务判定。
/// 用途是给“基线 / 优化后”对比与线上排查提供可复现数字
/// （重建次数、技能扫描次数、MCP 工具集加载次数、缓存命中、各阶段耗时）。
/// 计数器的存在不改变执行路径，因此基线与优化后可用同一份口径对比。
/// </summary>
public static class HarnessMetrics
{
    private static readonly ConcurrentDictionary<string, long> Counters = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> Timers = new(StringComparer.Ordinal);

    /// <summary>累加一次计数。</summary>
    public static void Count(string name, long delta = 1)
        => Counters.AddOrUpdate(name, delta, (_, current) => current + delta);

    /// <summary>累加一段耗时（微秒），供平均值/总量统计。</summary>
    public static void AddMicros(string name, long micros)
        => Timers.AddOrUpdate(name, micros, (_, current) => current + micros);

    /// <summary>计时作用域：Dispose 时把耗时累加到 <paramref name="name"/>。</summary>
    public static Scope Measure(string name) => new(name);

    /// <summary>计数快照（拷贝，调用方可安全序列化）。</summary>
    public static IReadOnlyDictionary<string, long> CounterSnapshot()
        => new Dictionary<string, long>(Counters, StringComparer.Ordinal);

    /// <summary>耗时快照，单位微秒累计值。</summary>
    public static IReadOnlyDictionary<string, long> TimerSnapshot()
        => new Dictionary<string, long>(Timers, StringComparer.Ordinal);

    /// <summary>清空计数（仅测试与基准脚本使用）。</summary>
    public static void Reset()
    {
        Counters.Clear();
        Timers.Clear();
    }

    /// <summary>耗时统计作用域。</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly string _name;
        private readonly long _start;

        internal Scope(string name)
        {
            this._name = name;
            this._start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
            => AddMicros(this._name, (long)(Stopwatch.GetElapsedTime(this._start).TotalMicroseconds));
    }
}
