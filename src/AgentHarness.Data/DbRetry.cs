using System.Diagnostics;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Data;

/// <summary>
/// 瞬时数据库错误重试：指数退避 + 全抖动。
/// 只重试“可安全重放”的单语句/短事务；调用方必须保证幂等（唯一约束/幂等键/条件更新）。
/// </summary>
public static class DbRetry
{
    private static readonly string[] TransientMarkers =
    [
        "database is locked",
        "database table is locked",
        "sqlite_busy",
        "sqlite_locked",
        "lock wait timeout",
        "deadlock",
        "could not obtain lock",
        "serialization failure",
        "40001", // PostgreSQL serialization_failure
        "40P01", // PostgreSQL deadlock_detected
        "1205",  // SQL Server deadlock victim
        "timeout expired",
        "the connection was not closed",
        "transport connection",
        "connection reset",
    ];

    /// <summary>是否为可重试的瞬时错误（锁忙、死锁、连接抖动、超时）。</summary>
    public static bool IsTransient(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            string message = current.Message ?? string.Empty;
            if (TransientMarkers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<T> ExecuteAsync<T>(
        Func<Task<T>> action,
        string operation,
        int maxAttempts = 5,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        int attempts = Math.Clamp(maxAttempts, 1, 10);
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException &&
                                       attempt < attempts &&
                                       IsTransient(ex))
            {
                HarnessMetrics.Count("db.retry");
                if (ex.Message.Contains("lock", StringComparison.OrdinalIgnoreCase) ||
                    ex.Message.Contains("busy", StringComparison.OrdinalIgnoreCase))
                {
                    HarnessMetrics.Count("db.lock.wait");
                }

                await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static async Task ExecuteAsync(
        Func<Task> action,
        string operation,
        int maxAttempts = 5,
        CancellationToken cancellationToken = default)
        => await ExecuteAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, operation, maxAttempts, cancellationToken).ConfigureAwait(false);

    /// <summary>指数退避（50ms 起）叠加全抖动，避免多实例同一时刻重试撞车。</summary>
    public static TimeSpan Backoff(int attempt)
    {
        double baseMs = Math.Min(2000, 50 * Math.Pow(2, Math.Max(0, attempt - 1)));
        double jitter = Random.Shared.NextDouble() * baseMs;
        return TimeSpan.FromMilliseconds(Math.Max(10, jitter));
    }

    /// <summary>计时作用域：记录一次数据库写操作的耗时，便于压测分位数解释。</summary>
    public static Scope Measure(string name) => new(name);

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
            => HarnessMetrics.AddMicros(this._name, (long)(Stopwatch.GetElapsedTime(this._start).TotalMicroseconds));
    }
}
