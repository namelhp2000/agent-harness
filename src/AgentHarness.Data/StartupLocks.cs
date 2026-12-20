using AgentHarness.Core.Diagnostics;
using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// 跨实例启动/后台维护用的短租约锁：主键为锁名称，Owner 为实例标识，ExpiresAt 过期后可抢占。
/// 只用于“同一时刻只允许一个实例执行”的启动种子、保留清理等低频任务。
/// </summary>
[SugarTable("ah_startup_locks", "跨实例启动租约锁")]
public sealed class StartupLockEntity
{
    [SugarColumn(ColumnName = nameof(Key), Length = 64, IsPrimaryKey = true, ColumnDescription = "锁名称")]
    public string Key { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Owner), Length = 128, ColumnDescription = "持有者实例标识")]
    public string Owner { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ExpiresAt), ColumnDescription = "租约到期时间（Unix 毫秒，UTC）")]
    public long ExpiresAt { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（Unix 毫秒，UTC）")]
    public long UpdatedAt { get; set; }
}

/// <summary>启动租约锁仓储：条件 UPDATE 抢占过期锁 + INSERT 竞争，保证多实例只有一个持有者。</summary>
public sealed class StartupLockRepository
{
    private readonly HarnessDatabase _database;

    public StartupLockRepository(HarnessDatabase database) => this._database = database;

    public async Task<bool> TryAcquireAsync(
        string key,
        string owner,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long until = now + (long)Math.Max(1000, ttl.TotalMilliseconds);
        // 1) 过期锁直接抢占（条件 UPDATE，只有一个实例能成功）。
        int updated = await DbRetry.ExecuteAsync(
                () => db.Updateable<StartupLockEntity>()
                    .SetColumns(row => new StartupLockEntity
                    {
                        Owner = owner,
                        ExpiresAt = until,
                        UpdatedAt = now,
                    })
                    .Where(row => row.Key == key && row.ExpiresAt < now)
                    .ExecuteCommandAsync(),
                "startup.lock.update")
            .ConfigureAwait(false);
        if (updated > 0)
        {
            HarnessMetrics.Count("startup.lock.acquire");
            return true;
        }

        // 2) 首次创建；主键冲突说明其他实例先插入，返回 false 由调用方等待。
        try
        {
            await db.Insertable(new StartupLockEntity
            {
                Key = key,
                Owner = owner,
                ExpiresAt = until,
                UpdatedAt = now,
            }).ExecuteCommandAsync().ConfigureAwait(false);
            HarnessMetrics.Count("startup.lock.acquire");
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            bool exists = await db.Queryable<StartupLockEntity>()
                .AnyAsync(row => row.Key == key)
                .ConfigureAwait(false);
            if (exists)
            {
                return false;
            }

            throw;
        }
    }

    public async Task ReleaseAsync(string key, string owner, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            await db.Updateable<StartupLockEntity>()
                .SetColumns(row => new StartupLockEntity { ExpiresAt = now, UpdatedAt = now })
                .Where(row => row.Key == key && row.Owner == owner)
                .ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 释放失败不影响正确性：租约到期后可被其他实例抢占。
        }
    }
}
