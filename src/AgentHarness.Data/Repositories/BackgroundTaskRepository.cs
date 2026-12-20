using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using SqlSugar;

namespace AgentHarness.Data;

/// <summary>后台子智能体任务持久化（状态、结果、错误与时间戳）。</summary>
public sealed class BackgroundTaskRepository : IBackgroundTaskStore
{
    private readonly HarnessDatabase _database;

    public BackgroundTaskRepository(HarnessDatabase database) => this._database = database;

    public async Task<IReadOnlyList<BackgroundTaskInfo>> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<BackgroundTaskEntity> rows = await db.Queryable<BackgroundTaskEntity>()
            .OrderBy(row => row.CreatedAt)
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.Select(ToInfo).ToList();
    }

    public async Task<BackgroundTaskInfo?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        BackgroundTaskEntity? row = await db.Queryable<BackgroundTaskEntity>()
            .Where(item => item.Id == id)
            .FirstAsync()
            .ConfigureAwait(false);
        return row is null ? null : ToInfo(row);
    }

    public async Task SaveAsync(BackgroundTaskInfo info, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Storageable(new BackgroundTaskEntity
        {
            Id = info.Id,
            Title = info.Title,
            Prompt = info.Prompt,
            AgentId = info.AgentId,
            OwnerSessionId = info.OwnerSessionId,
            Status = info.Status.ToString().ToLowerInvariant(),
            ChildSessionId = info.ChildSessionId,
            Result = info.Result,
            Error = info.Error,
            Depth = info.Depth,
            CreatedAt = info.CreatedAt.UtcDateTime,
            StartedAt = info.StartedAt?.UtcDateTime,
            CompletedAt = info.CompletedAt?.UtcDateTime,
            LeaseOwner = info.LeaseOwner,
            LeaseUntil = info.LeaseUntil?.UtcDateTime,
            HeartbeatAt = info.HeartbeatAt?.UtcDateTime,
            Attempt = info.Attempt,
            UpdatedAt = DateTime.UtcNow,
        }).WhereColumns(row => row.Id).ExecuteCommandAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 原子认领：单条条件 UPDATE。多实例同时执行时只有一个能把 queued 改成 running。
    /// </summary>
    public async Task<bool> TryClaimAsync(
        string id,
        string owner,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        DateTime until = (now + leaseDuration).UtcDateTime;
        DateTime utcNow = now.UtcDateTime;
        int rows = await DbRetry.ExecuteAsync(
                () => db.Updateable<BackgroundTaskEntity>()
                    .SetColumns(row => new BackgroundTaskEntity
                    {
                        Status = "running",
                        LeaseOwner = owner,
                        LeaseUntil = until,
                        HeartbeatAt = utcNow,
                        StartedAt = utcNow,
                        Attempt = row.Attempt + 1,
                        UpdatedAt = utcNow,
                    })
                    .Where(row => row.Id == id && row.Status == "queued")
                    .ExecuteCommandAsync(),
                "background.claim")
            .ConfigureAwait(false);
        if (rows > 0)
        {
            HarnessMetrics.Count("background.claim");
        }

        return rows > 0;
    }

    public async Task<bool> RenewLeaseAsync(
        string id,
        string owner,
        DateTimeOffset leaseUntil,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        DateTime until = leaseUntil.UtcDateTime;
        DateTime now = DateTime.UtcNow;
        int rows = await DbRetry.ExecuteAsync(
                () => db.Updateable<BackgroundTaskEntity>()
                    .SetColumns(row => new BackgroundTaskEntity
                    {
                        LeaseUntil = until,
                        HeartbeatAt = now,
                        UpdatedAt = now,
                    })
                    .Where(row => row.Id == id && row.Status == "running" && row.LeaseOwner == owner)
                    .ExecuteCommandAsync(),
                "background.heartbeat")
            .ConfigureAwait(false);
        return rows > 0;
    }

    public async Task<IReadOnlyList<BackgroundTaskInfo>> ListClaimableAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<BackgroundTaskEntity> rows = await db.Queryable<BackgroundTaskEntity>()
            .Where(row => row.Status == "queued")
            .OrderBy(row => row.CreatedAt, OrderByType.Asc)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.Select(ToInfo).ToList();
    }

    /// <summary>
    /// 过期租约回收：running 且 lease_until 已过期的任务标记 interrupted，并清空租约。
    /// 这是“至多一次执行”语义：宁可标记中断，也不重复执行已产生副作用的任务。
    /// </summary>
    public async Task<int> ReclaimExpiredAsync(
        DateTimeOffset now,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        DateTime utcNow = now.UtcDateTime;
        int rows = await DbRetry.ExecuteAsync(
                () => db.Updateable<BackgroundTaskEntity>()
                    .SetColumns(row => new BackgroundTaskEntity
                    {
                        Status = "interrupted",
                        Error = reason,
                        CompletedAt = utcNow,
                        LeaseOwner = null,
                        LeaseUntil = null,
                        UpdatedAt = utcNow,
                    })
                    .Where(row => row.Status == "running" &&
                                  (row.LeaseUntil == null || row.LeaseUntil < utcNow))
                    .ExecuteCommandAsync(),
                "background.reclaim")
            .ConfigureAwait(false);
        return rows;
    }

    /// <summary>
    /// 带租约条件的状态回写：只有租约持有者能改 running 任务；queued 任务允许第一次落库。
    /// </summary>
    public async Task<bool> UpdateLeasedAsync(
        BackgroundTaskInfo info,
        string owner,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        var entity = new BackgroundTaskEntity
        {
            Id = info.Id,
            Title = info.Title,
            Prompt = info.Prompt,
            AgentId = info.AgentId,
            OwnerSessionId = info.OwnerSessionId,
            Status = info.Status.ToString().ToLowerInvariant(),
            ChildSessionId = info.ChildSessionId,
            Result = info.Result,
            Error = info.Error,
            Depth = info.Depth,
            CreatedAt = info.CreatedAt.UtcDateTime,
            StartedAt = info.StartedAt?.UtcDateTime,
            CompletedAt = info.CompletedAt?.UtcDateTime,
            LeaseOwner = info.LeaseOwner,
            LeaseUntil = info.LeaseUntil?.UtcDateTime,
            HeartbeatAt = info.HeartbeatAt?.UtcDateTime,
            Attempt = info.Attempt,
            UpdatedAt = DateTime.UtcNow,
        };
        int rows = await DbRetry.ExecuteAsync(
                () => db.Updateable(entity)
                    .WhereColumns(row => row.Id)
                    .Where(row => row.LeaseOwner == owner || row.Status == "queued")
                    .ExecuteCommandAsync(),
                "background.update")
            .ConfigureAwait(false);
        return rows > 0;
    }

    /// <summary>
    /// 显式重试：仅当任务处于终态且无租约时改回 queued；条件 UPDATE 保证并发/重复点击只成功一次。
    /// 不改变 Attempt，认领时再由 TryClaimAsync +1，保持“每次执行至多一次”的语义。
    /// </summary>
    public async Task<BackgroundRequeueOutcome> TryRequeueAsync(
        string id,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        BackgroundTaskEntity? row = await db.Queryable<BackgroundTaskEntity>()
            .Where(item => item.Id == id)
            .FirstAsync()
            .ConfigureAwait(false);
        if (row is null)
        {
            return new BackgroundRequeueOutcome(false, false, null);
        }

        string status = row.Status ?? string.Empty;
        if (!IsRetryableStatus(status) || row.LeaseUntil is { } lease && lease > DateTime.UtcNow)
        {
            return new BackgroundRequeueOutcome(false, true, status);
        }

        DateTime utcNow = now.UtcDateTime;
        int rows = await DbRetry.ExecuteAsync(
                () => db.Updateable<BackgroundTaskEntity>()
                    .SetColumns(item => new BackgroundTaskEntity
                    {
                        Status = "queued",
                        Error = null,
                        Result = null,
                        ChildSessionId = null,
                        CompletedAt = null,
                        LeaseOwner = null,
                        LeaseUntil = null,
                        HeartbeatAt = null,
                        UpdatedAt = utcNow,
                    })
                    .Where(item => item.Id == id && item.Status == status)
                    .ExecuteCommandAsync(),
                "background.retry")
            .ConfigureAwait(false);
        return rows > 0
            ? new BackgroundRequeueOutcome(true, true, "queued")
            : new BackgroundRequeueOutcome(false, true, status);
    }

    private static bool IsRetryableStatus(string status)
        => status is "interrupted" or "failed" or "timedout" or "cancelled";

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Deleteable<BackgroundTaskEntity>()
            .Where(row => row.Id == id)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    private static BackgroundTaskInfo ToInfo(BackgroundTaskEntity row)
        => new()
        {
            Id = row.Id,
            Title = row.Title,
            Prompt = row.Prompt,
            AgentId = row.AgentId,
            OwnerSessionId = row.OwnerSessionId,
            Status = Enum.TryParse(row.Status, ignoreCase: true, out BackgroundTaskStatus status)
                ? status
                : BackgroundTaskStatus.Interrupted,
            ChildSessionId = row.ChildSessionId,
            Result = row.Result,
            Error = row.Error,
            Depth = row.Depth,
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero),
            StartedAt = row.StartedAt is { } started
                ? new DateTimeOffset(DateTime.SpecifyKind(started, DateTimeKind.Utc), TimeSpan.Zero)
                : null,
            CompletedAt = row.CompletedAt is { } completed
                ? new DateTimeOffset(DateTime.SpecifyKind(completed, DateTimeKind.Utc), TimeSpan.Zero)
                : null,
            Attempt = row.Attempt,
            LeaseOwner = row.LeaseOwner,
            LeaseUntil = row.LeaseUntil is { } lease
                ? new DateTimeOffset(DateTime.SpecifyKind(lease, DateTimeKind.Utc), TimeSpan.Zero)
                : null,
            HeartbeatAt = row.HeartbeatAt is { } heartbeat
                ? new DateTimeOffset(DateTime.SpecifyKind(heartbeat, DateTimeKind.Utc), TimeSpan.Zero)
                : null,
        };
}
