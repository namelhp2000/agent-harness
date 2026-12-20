using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// TeamRun 持久化：租约认领/续期/过期回收、运行树、事件。
/// 租约语义与后台任务一致：条件 UPDATE 认领，过期即 interrupted，绝不自动重放。
/// </summary>
public sealed class TeamRunRepository
{
    private readonly HarnessDatabase _database;

    public TeamRunRepository(HarnessDatabase database) => this._database = database;

    public async Task InsertAsync(TeamRunEntity run, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Insertable(run).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task<TeamRunEntity?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEntity>().Where(row => row.Id == id).FirstAsync().ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<TeamRunEntity> Items, int Total)> ListAsync(
        string? teamId,
        string? status,
        string? ownerUserId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        RefAsync<int> total = 0;
        List<TeamRunEntity> items = await db.Queryable<TeamRunEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(teamId), row => row.TeamId == teamId)
            .WhereIF(!string.IsNullOrWhiteSpace(status), row => row.Status == status)
            .WhereIF(!string.IsNullOrWhiteSpace(ownerUserId), row => row.OwnerUserId == ownerUserId)
            .OrderBy(row => row.CreatedAt, OrderByType.Desc)
            .ToPageListAsync(Math.Max(1, page), Math.Clamp(pageSize, 1, 200), total)
            .ConfigureAwait(false);
        return (items, total);
    }

    public async Task<IReadOnlyList<TeamRunEntity>> ListByStatusAsync(string status, int limit = 200, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEntity>()
            .Where(row => row.Status == status)
            .OrderBy(row => row.CreatedAt)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<int> CountByStatusAsync(string status, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEntity>().Where(row => row.Status == status).CountAsync().ConfigureAwait(false);
    }

    public async Task<bool> HasActiveRunsAsync(string teamId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEntity>()
            .AnyAsync(row => row.TeamId == teamId &&
                             (row.Status == "queued" || row.Status == "running" || row.Status == "paused"))
            .ConfigureAwait(false);
    }

    /// <summary>原子认领：只有 queued 能被改成 running；多实例并发只有一个成功。</summary>
    public async Task<bool> TryClaimAsync(
        string runId,
        string owner,
        DateTime now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        DateTime leaseUntil = now + leaseDuration;
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "running",
                LeaseOwner = owner,
                LeaseUntil = leaseUntil,
                HeartbeatAt = now,
                Attempt = row.Attempt + 1,
                StartedAt = row.StartedAt ?? now,
                Version = row.Version + 1,
            })
            .Where(row => row.Id == runId && row.Status == "queued")
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    public async Task<bool> RenewLeaseAsync(
        string runId,
        string owner,
        DateTime now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        DateTime leaseUntil = now + leaseDuration;
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity { LeaseUntil = leaseUntil, HeartbeatAt = now })
            .Where(row => row.Id == runId && row.LeaseOwner == owner && (row.Status == "running" || row.Status == "paused"))
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    /// <summary>回收过期租约：running 且租约过期 → interrupted。返回被回收的运行 ID。</summary>
    public async Task<IReadOnlyList<string>> ReclaimExpiredAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<string> expired = await db.Queryable<TeamRunEntity>()
            .Where(row => row.Status == "running" && row.LeaseUntil != null && row.LeaseUntil < now)
            .Select(row => row.Id)
            .ToListAsync()
            .ConfigureAwait(false);
        if (expired.Count == 0)
        {
            return [];
        }

        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "interrupted",
                Error = "运行所在实例离线，租约过期；已开始的子运行不会自动重放。",
                CancelReason = "lease_expired",
                CompletedAt = now,
                Version = row.Version + 1,
            })
            .Where(row => expired.Contains(row.Id) && row.Status == "running")
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        if (affected > 0)
        {
            await MarkAgentRunsInterruptedAsync(db, now, "运行所在实例离线，租约过期；该子运行已被标记 interrupted。")
                .ConfigureAwait(false);
            return expired;
        }

        return [];
    }

    /// <summary>把已判定 interrupted 的运行下悬挂的子运行同步标记，避免运行树出现永久 running。</summary>
    private static async Task MarkAgentRunsInterruptedAsync(SqlSugarClient db, DateTime now, string reason)
    {
        List<string> runIds = await db.Queryable<TeamRunEntity>()
            .Where(row => row.Status == "interrupted" && row.CancelReason == "lease_expired")
            .Select(row => row.Id)
            .ToListAsync()
            .ConfigureAwait(false);
        if (runIds.Count == 0)
        {
            return;
        }

        await db.Updateable<TeamAgentRunEntity>()
            .SetColumns(row => new TeamAgentRunEntity
            {
                Status = "interrupted",
                Error = reason,
                CompletedAt = now,
            })
            .Where(row => runIds.Contains(row.RunId) && (row.Status == "pending" || row.Status == "running"))
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    public async Task<bool> PauseAsync(string runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity { Status = "paused", Version = row.Version + 1 })
            .Where(row => row.Id == runId && row.Status == "running")
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    public async Task<bool> ResumeAsync(string runId, DateTime now, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        DateTime leaseUntil = now + leaseDuration;
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "running",
                LeaseUntil = leaseUntil,
                HeartbeatAt = now,
                Version = row.Version + 1,
            })
            .Where(row => row.Id == runId && row.Status == "paused")
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    public async Task<bool> CancelAsync(string runId, string reason, DateTime now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "cancelled",
                CancelReason = reason,
                Error = "团队运行已取消。",
                CompletedAt = now,
                Version = row.Version + 1,
            })
            .Where(row => row.Id == runId &&
                          (row.Status == "queued" || row.Status == "running" || row.Status == "paused"))
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    /// <summary>owner 完成运行：仅当租约仍由自己持有且状态为 running/paused。</summary>
    public async Task<bool> CompleteAsync(
        string runId,
        string owner,
        string status,
        string? resultJson,
        string? usageJson,
        string? error,
        string? cancelReason,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = status,
                ResultJson = resultJson,
                UsageJson = usageJson,
                Error = error,
                CancelReason = cancelReason,
                CompletedAt = now,
                LeaseUntil = null,
                HeartbeatAt = now,
                Version = row.Version + 1,
            })
            .Where(row => row.Id == runId && row.LeaseOwner == owner && (row.Status == "running" || row.Status == "paused"))
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    public async Task UpsertAgentRunAsync(TeamAgentRunEntity agentRun, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Storageable(agentRun).WhereColumns(row => row.Id).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task AddHandoffAsync(TeamHandoffEntity handoff, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Insertable(handoff).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task AddArtifactAsync(TeamArtifactEntity artifact, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Insertable(artifact).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task<TeamArtifactEntity?> GetArtifactAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamArtifactEntity>().Where(row => row.Id == artifactId).FirstAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamArtifactEntity>> ListArtifactsAsync(string runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamArtifactEntity>()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamAgentRunEntity>> ListAgentRunsAsync(string runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamAgentRunEntity>()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .OrderBy(row => row.Id)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamHandoffEntity>> ListHandoffsAsync(string runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamHandoffEntity>()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    /// <summary>追加里程碑事件；序号在运行内单调递增。高频 delta 不调用此方法。</summary>
    public async Task<long> AppendEventAsync(
        string runId,
        string type,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        for (int attempt = 0; attempt < 6; attempt++)
        {
            long max = await db.Queryable<TeamRunEventEntity>()
                .Where(row => row.RunId == runId)
                .MaxAsync(row => row.Seq)
                .ConfigureAwait(false);
            long seq = max + 1;
            try
            {
                await db.Insertable(new TeamRunEventEntity
                {
                    RunId = runId,
                    Seq = seq,
                    Type = type,
                    PayloadJson = payloadJson,
                    At = DateTime.UtcNow,
                }).ExecuteCommandAsync().ConfigureAwait(false);
                return seq;
            }
            catch (Exception ex) when (IsUniqueViolation(ex) && attempt < 5)
            {
                // 多个并发里程碑（工具事件/暂停/取消）可能同时取到同一个 Seq；重试即可。
                await Task.Delay(10 * (attempt + 1), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"团队事件序号分配失败：{runId}");
    }

    private static bool IsUniqueViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<IReadOnlyList<TeamRunEventEntity>> ListEventsAsync(
        string runId,
        long afterSeq,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEventEntity>()
            .Where(row => row.RunId == runId && row.Seq > afterSeq)
            .OrderBy(row => row.Seq)
            .Take(Math.Clamp(limit, 1, 2000))
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TeamRunEntity>> ListActiveByOwnerSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEntity>()
            .Where(row => row.OwnerSessionId == sessionId &&
                          (row.Status == "queued" || row.Status == "running" || row.Status == "paused"))
            .ToListAsync()
            .ConfigureAwait(false);
    }

    /// <summary>取消后把未完成的子运行标记为 cancelled，避免运行树出现悬挂状态。</summary>
    public async Task<int> CancelPendingAgentRunsAsync(
        string runId,
        string reason,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Updateable<TeamAgentRunEntity>()
            .SetColumns(row => new TeamAgentRunEntity
            {
                Status = "cancelled",
                Error = reason,
                CompletedAt = now,
            })
            .Where(row => row.RunId == runId && (row.Status == "pending" || row.Status == "running"))
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    /// <summary>启动恢复：把非终态但已无租约归属的 paused 运行标记为 interrupted（不重放）。</summary>
    public async Task<IReadOnlyList<string>> ReclaimOrphanPausedAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<string> orphans = await db.Queryable<TeamRunEntity>()
            .Where(row => row.Status == "paused" && (row.LeaseUntil == null || row.LeaseUntil < now))
            .Select(row => row.Id)
            .ToListAsync()
            .ConfigureAwait(false);
        if (orphans.Count == 0)
        {
            return [];
        }

        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "interrupted",
                Error = "运行已暂停且所在实例离线，恢复时已明确标记为 interrupted。",
                CancelReason = "lease_expired",
                CompletedAt = now,
                Version = row.Version + 1,
            })
            .Where(row => orphans.Contains(row.Id) && row.Status == "paused")
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        if (affected > 0)
        {
            await MarkAgentRunsInterruptedAsync(db, now, "运行已暂停且所在实例离线，该子运行已被标记 interrupted。")
                .ConfigureAwait(false);
            return orphans;
        }

        return [];
    }

    public async Task<(int Agents, int Completed, int Failed, int Handoffs)> GetRunCountsAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int agents = await db.Queryable<TeamAgentRunEntity>().Where(row => row.RunId == runId).CountAsync().ConfigureAwait(false);
        int completed = await db.Queryable<TeamAgentRunEntity>()
            .Where(row => row.RunId == runId && row.Status == "completed")
            .CountAsync()
            .ConfigureAwait(false);
        int failed = await db.Queryable<TeamAgentRunEntity>()
            .Where(row => row.RunId == runId && (row.Status == "failed" || row.Status == "timedout" || row.Status == "budget_exhausted" || row.Status == "interrupted"))
            .CountAsync()
            .ConfigureAwait(false);
        int handoffs = await db.Queryable<TeamHandoffEntity>().Where(row => row.RunId == runId).CountAsync().ConfigureAwait(false);
        return (agents, completed, failed, handoffs);
    }

    public async Task<Dictionary<string, TeamRunEntity>> GetLatestByTeamIdsAsync(
        IReadOnlyList<string> teamIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<string> ids = teamIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<TeamRunEntity> rows = await db.Queryable<TeamRunEntity>()
            .Where(row => ids.Contains(row.TeamId))
            .OrderBy(row => row.CreatedAt, OrderByType.Desc)
            .ToListAsync()
            .ConfigureAwait(false);
        return rows
            .GroupBy(row => row.TeamId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    }

    public async Task<Dictionary<string, (int Agents, int Completed, int Failed, int Handoffs)>> GetRunStatsAsync(        IReadOnlyList<string> runIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new Dictionary<string, (int Agents, int Completed, int Failed, int Handoffs)>(StringComparer.Ordinal);
        List<string> ids = runIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            return result;
        }

        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<TeamAgentRunEntity> agents = await db.Queryable<TeamAgentRunEntity>()
            .Where(row => ids.Contains(row.RunId))
            .Select(row => new TeamAgentRunEntity { RunId = row.RunId, Status = row.Status })
            .ToListAsync()
            .ConfigureAwait(false);
        List<TeamHandoffEntity> handoffs = await db.Queryable<TeamHandoffEntity>()
            .Where(row => ids.Contains(row.RunId))
            .Select(row => new TeamHandoffEntity { RunId = row.RunId })
            .ToListAsync()
            .ConfigureAwait(false);
        foreach (string id in ids)
        {
            List<TeamAgentRunEntity> runs = agents.Where(row => row.RunId == id).ToList();
            result[id] = (
                runs.Count,
                runs.Count(row => row.Status == "completed"),
                runs.Count(row => row.Status is "failed" or "timedout" or "budget_exhausted" or "interrupted"),
                handoffs.Count(row => row.RunId == id));
        }

        return result;
    }
}
