using System.Threading.Channels;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;

namespace AgentHarness.Hosting.Logging;

/// <summary>日志级别与严重度：落库过滤、状态码映射统一在这里，避免各中间件各写一套。</summary>
public static class LogLevels
{
    public const string Debug = "debug";
    public const string Info = "info";
    public const string Warn = "warn";
    public const string Error = "error";

    public static int Rank(string? level) => (level ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "debug" or "trace" => 0,
        "info" or "information" => 1,
        "warn" or "warning" => 2,
        "error" or "fatal" or "critical" => 3,
        _ => 1,
    };

    public static string Normalize(string? level)
    {
        string value = (level ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "debug" or "trace" => Debug,
            "warn" or "warning" => Warn,
            "error" or "fatal" or "critical" => Error,
            _ => Info,
        };
    }

    public static bool Meets(string? configuredMinimum, string? actual)
        => Rank(actual) >= Rank(configuredMinimum);

    /// <summary>HTTP 状态码 → 日志级别：5xx error，4xx warn，其余 info。</summary>
    public static string FromStatus(int statusCode) => statusCode switch
    {
        >= 500 => Error,
        >= 400 => Warn,
        _ => Info,
    };
}

/// <summary>日志中心的运行时指标（队列/丢弃/写入），用于诊断页和 /api/admin/logs/stats。</summary>
public sealed record LogRuntimeStats(
    bool Enabled,
    string MinimumLevel,
    int QueueCapacity,
    int BatchSize,
    int RetentionDays,
    long Accepted,
    long Written,
    long Dropped,
    long Failed,
    int Queued);

public sealed record LogCenterStatus(LogRuntimeStats Runtime, LogStoreStats? Store);

/// <summary>
/// 日志中心：异常/操作日志的统一异步写入入口。
/// 架构要点：
/// - 有界 Channel + 单个后台消费者批量落库，请求线程只做 TryWrite，绝不等待数据库；
/// - 队列满时丢弃并计数（DropWrite），保证高负载下不拖慢主流程；
/// - 停机时先 Complete 再限时 drain，避免丢失已接受日志；
/// - 按保留天数在启动与每 6 小时清理一次；
/// - 存储通过 ILogStore 抽象，后续可替换为 ElasticSearch 等实现。
/// </summary>
public sealed class LogCenter : IAsyncDisposable
{
    private readonly IHarnessLogger _logger;
    private readonly Channel<LogEnvelope>? _channel;
    private readonly CancellationTokenSource _cts = new();
    private Task? _worker;
    private Task? _retentionTask;
    private long _accepted;
    private long _written;
    private long _dropped;
    private long _failed;
    private int _disposed;

    public LogCenter(ILogStore? store, LogSettings settings, IHarnessLogger logger)
    {
        this.Store = store;
        this.Settings = settings;
        this._logger = logger;
        this.MinimumLevel = LogLevels.Normalize(settings.MinimumLevel);
        if (!settings.Enabled || store is null)
        {
            return;
        }

        int capacity = Math.Clamp(settings.QueueCapacity, 16, 200_000);
        this._channel = Channel.CreateBounded<LogEnvelope>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public ILogStore? Store { get; }

    public LogSettings Settings { get; }

    public string MinimumLevel { get; }

    public bool Enabled => this._channel is not null;

    public void Start()
    {
        if (!this.Enabled || this._worker is not null)
        {
            return;
        }

        this._worker = Task.Run(() => this.RunAsync(this._cts.Token));
        this._retentionTask = Task.Run(() => this.RetentionLoopAsync(this._cts.Token));
        this._logger.Info(
            "logs",
            $"日志中心已启动：级别 {this.MinimumLevel}，队列 {this.Settings.QueueCapacity}，" +
            $"批量 {this.Settings.BatchSize}，保留 {this.Settings.RetentionDays} 天。");
    }

    public bool TryWriteError(ErrorLogEntity entry)
    {
        if (!this.Enabled ||
            !this.Settings.ErrorEnabled ||
            !LogLevels.Meets(this.MinimumLevel, entry.Level))
        {
            return false;
        }

        return this.Enqueue(new LogEnvelope(LogKind.Error, entry));
    }

    public bool TryWriteOperation(OperationLogEntity entry)
    {
        if (!this.Enabled ||
            !this.Settings.OperationEnabled ||
            !LogLevels.Meets(this.MinimumLevel, entry.Level))
        {
            return false;
        }

        return this.Enqueue(new LogEnvelope(LogKind.Operation, entry));
    }

    public Task<LogPage<ErrorLogEntity>> QueryErrorsAsync(LogQuery query) => this.RequireStore().QueryErrorsAsync(query);

    public Task<LogPage<OperationLogEntity>> QueryOperationsAsync(LogQuery query)
        => this.RequireStore().QueryOperationsAsync(query);

    public Task<LogPage<AuthAuditEntity>> QueryLoginAsync(LogQuery query) => this.RequireStore().QueryLoginAsync(query);

    public Task<int> DeleteBeforeAsync(DateTime before, LogKind kind) => this.RequireStore().DeleteBeforeAsync(before, kind);

    public async Task<LogCenterStatus> GetStatusAsync()
    {
        LogStoreStats? stats = null;
        if (this.Store is not null)
        {
            try
            {
                stats = await this.Store.GetStatsAsync();
            }
            catch (Exception ex)
            {
                this._logger.Warn("logs", "读取日志统计失败：" + ex.Message);
            }
        }

        return new LogCenterStatus(this.BuildRuntime(), stats);
    }

    public LogRuntimeStats BuildRuntime() => new(
        this.Enabled,
        this.MinimumLevel,
        this.Settings.QueueCapacity,
        this.Settings.BatchSize,
        this.Settings.RetentionDays,
        Interlocked.Read(ref this._accepted),
        Interlocked.Read(ref this._written),
        Interlocked.Read(ref this._dropped),
        Interlocked.Read(ref this._failed),
        this._channel?.Reader.Count ?? 0);

    /// <summary>清理早于 cutoff 的日志，返回删除行数。</summary>
    public async Task<int> CleanupExpiredAsync(DateTime cutoff)
    {
        ILogStore store = this.RequireStore();
        int deleted = 0;
        foreach (LogKind kind in Enum.GetValues<LogKind>())
        {
            deleted += await store.DeleteBeforeAsync(cutoff, kind);
        }

        return deleted;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        if (this._channel is not null)
        {
            this._channel.Writer.TryComplete();
            if (this._worker is not null)
            {
                try
                {
                    await this._worker.WaitAsync(TimeSpan.FromSeconds(8));
                }
                catch (TimeoutException)
                {
                    this._logger.Warn("logs", "日志队列在 8 秒内未完成 drain，剩余日志可能丢失。");
                }
                catch (Exception ex)
                {
                    this._logger.Warn("logs", "日志队列停止异常：" + ex.Message);
                }
            }
        }

        // 先取消保留期任务再等待，避免它在数据库释放后继续查询。
        this._cts.Cancel();
        if (this._retentionTask is not null)
        {
            try
            {
                await this._retentionTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                this._logger.Warn("logs", "日志保留期任务在 10 秒内未停止，将由进程退出回收。");
            }
            catch (OperationCanceledException)
            {
                // 停机时清理任务被取消属于预期。
            }
            catch (Exception ex)
            {
                this._logger.Warn("logs", "日志保留期任务停止异常：" + ex.Message);
            }
        }

        this._cts.Dispose();
    }

    private bool Enqueue(LogEnvelope envelope)
    {
        if (this._channel is null || !this._channel.Writer.TryWrite(envelope))
        {
            long dropped = Interlocked.Increment(ref this._dropped);
            if (dropped == 1 || dropped % 1000 == 0)
            {
                this._logger.Warn("logs", $"日志队列已满，累计丢弃 {dropped} 条（容量 {this.Settings.QueueCapacity}）。");
            }

            return false;
        }

        Interlocked.Increment(ref this._accepted);
        return true;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        ChannelReader<LogEnvelope> reader = this._channel!.Reader;
        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var errors = new List<ErrorLogEntity>();
                var operations = new List<OperationLogEntity>();
                int batchSize = Math.Max(1, this.Settings.BatchSize);
                while (errors.Count + operations.Count < batchSize && reader.TryRead(out LogEnvelope? envelope))
                {
                    if (envelope.Entity is ErrorLogEntity error)
                    {
                        errors.Add(error);
                    }
                    else if (envelope.Entity is OperationLogEntity operation)
                    {
                        operations.Add(operation);
                    }
                }

                await this.FlushAsync(errors, operations).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停机。
        }
        catch (Exception ex)
        {
            this._logger.Warn("logs", "日志消费者异常退出：" + ex.Message, ex);
        }
    }

    private async Task FlushAsync(List<ErrorLogEntity> errors, List<OperationLogEntity> operations)
    {
        if (this.Store is null || (errors.Count == 0 && operations.Count == 0))
        {
            return;
        }

        try
        {
            await this.Store.InsertErrorsAsync(errors).ConfigureAwait(false);
            await this.Store.InsertOperationsAsync(operations).ConfigureAwait(false);
            Interlocked.Add(ref this._written, errors.Count + operations.Count);
        }
        catch (Exception ex)
        {
            Interlocked.Add(ref this._failed, errors.Count + operations.Count);
            this._logger.Warn("logs", $"日志批量落库失败（{errors.Count + operations.Count} 条）：{ex.Message}");
        }
    }

    private async Task RetentionLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, this.Settings.RetentionDays));
                int deleted = await this.CleanupExpiredAsync(cutoff).ConfigureAwait(false);
                if (deleted > 0)
                {
                    this._logger.Info("logs", $"已清理 {deleted} 条早于 {cutoff:yyyy-MM-dd} 的日志。");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                this._logger.Warn("logs", "日志保留期清理失败：" + ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(6), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private ILogStore RequireStore()
        => this.Store ?? throw new InvalidOperationException("数据库未启用，日志中心不可用。");

    private sealed record LogEnvelope(LogKind Kind, object Entity);
}
