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
        CancellationToken cancellationToken = default,
        string? parentRunId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        RefAsync<int> total = 0;
        List<TeamRunEntity> items = await db.Queryable<TeamRunEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(teamId), row => row.TeamId == teamId)
            .WhereIF(!string.IsNullOrWhiteSpace(status), row => row.Status == status)
            .WhereIF(!string.IsNullOrWhiteSpace(ownerUserId), row => row.OwnerUserId == ownerUserId)
            .WhereIF(!string.IsNullOrWhiteSpace(parentRunId), row => row.ParentRunId == parentRunId)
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

    /// <summary>
    /// 回收过期租约：有检查点的运行重新排队并从检查点继续；没有检查点的标记 interrupted。
    /// 返回被回收/重新排队的运行 ID，调用方负责补发事件与调度。
    /// </summary>
    public async Task<TeamReclaimOutcome> ReclaimExpiredAsync(DateTime now, CancellationToken cancellationToken = default)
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
            return TeamReclaimOutcome.Empty;
        }

        List<string> checkpointed = await db.Queryable<TeamCheckpointEntity>()
            .Where(row => expired.Contains(row.RunId))
            .Select(row => row.RunId)
            .Distinct()
            .ToListAsync()
            .ConfigureAwait(false);
        List<string> requeue = expired.Intersect(checkpointed, StringComparer.Ordinal).ToList();
        List<string> interrupted = expired.Except(checkpointed, StringComparer.Ordinal).ToList();

        if (interrupted.Count > 0)
        {
            await db.Updateable<TeamRunEntity>()
                .SetColumns(row => new TeamRunEntity
                {
                    Status = "interrupted",
                    Error = "运行所在实例离线，租约过期；无检查点，已开始的子运行不会自动重放。",
                    CancelReason = "lease_expired",
                    CompletedAt = now,
                    Version = row.Version + 1,
                })
                .Where(row => interrupted.Contains(row.Id) && row.Status == "running")
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
            await MarkAgentRunsInterruptedAsync(db, now, interrupted, "运行所在实例离线，租约过期；该子运行已被标记 interrupted。")
                .ConfigureAwait(false);
        }

        if (requeue.Count > 0)
        {
            await db.Updateable<TeamRunEntity>()
                .SetColumns(row => new TeamRunEntity
                {
                    Status = "queued",
                    ResumeFromCheckpoint = true,
                    LeaseOwner = null,
                    LeaseUntil = null,
                    Error = null,
                    CancelReason = null,
                    CompletedAt = null,
                    Version = row.Version + 1,
                })
                .Where(row => requeue.Contains(row.Id) && row.Status == "running")
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
        }

        return new TeamReclaimOutcome(interrupted, requeue);
    }

    /// <summary>把指定运行下悬挂的子运行同步标记 interrupted。</summary>
    private static async Task MarkAgentRunsInterruptedAsync(
        SqlSugarClient db,
        DateTime now,
        IReadOnlyList<string> runIds,
        string reason)
    {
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

    /// <summary>设置运行级审批模式（null 表示清除覆盖，回退进程默认）。</summary>
    public async Task<bool> SetApprovalModeAsync(string runId, string? mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity { ApprovalMode = mode, Version = row.Version + 1 })
            .Where(row => row.Id == runId)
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

    public async Task UpsertHandoffAsync(TeamHandoffEntity handoff, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        await db.Storageable(handoff).WhereColumns(row => row.Id).ExecuteCommandAsync().ConfigureAwait(false);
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

    /// <summary>追加检查点；序号在运行内单调递增，恢复时取最大序号。</summary>
    public async Task AppendCheckpointAsync(
        string runId,
        string strategy,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        for (int attempt = 0; attempt < 6; attempt++)
        {
            long max = await db.Queryable<TeamCheckpointEntity>()
                .Where(row => row.RunId == runId)
                .MaxAsync(row => row.Seq)
                .ConfigureAwait(false);
            try
            {
                await db.Insertable(new TeamCheckpointEntity
                {
                    RunId = runId,
                    Seq = max + 1,
                    Strategy = strategy,
                    PayloadJson = payloadJson,
                    CreatedAt = DateTime.UtcNow,
                }).ExecuteCommandAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsUniqueViolation(ex) && attempt < 5)
            {
                await Task.Delay(10 * (attempt + 1), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException($"团队检查点序号分配失败：{runId}");
    }

    /// <summary>
    /// 检查点与里程碑事件同一事务写入：要么都可见，要么都不可见。
    /// 返回事件 Seq；检查点序号在事务内分配，恢复时取最大 Seq。
    /// </summary>
    public async Task<long> AppendCheckpointAndEventAsync(
        string runId,
        string strategy,
        string checkpointJson,
        string eventType,
        string eventJson,
        int keepCheckpoints,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        for (int attempt = 0; attempt < 6; attempt++)
        {
            long checkpointSeq = await db.Queryable<TeamCheckpointEntity>()
                .Where(row => row.RunId == runId)
                .MaxAsync(row => row.Seq)
                .ConfigureAwait(false);
            long eventSeq = await db.Queryable<TeamRunEventEntity>()
                .Where(row => row.RunId == runId)
                .MaxAsync(row => row.Seq)
                .ConfigureAwait(false);
            try
            {
                db.Ado.BeginTran();
                await db.Insertable(new TeamCheckpointEntity
                {
                    RunId = runId,
                    Seq = checkpointSeq + 1,
                    Strategy = strategy,
                    PayloadJson = checkpointJson,
                    CreatedAt = DateTime.UtcNow,
                }).ExecuteCommandAsync().ConfigureAwait(false);
                await db.Insertable(new TeamRunEventEntity
                {
                    RunId = runId,
                    Seq = eventSeq + 1,
                    Type = eventType,
                    PayloadJson = eventJson,
                    At = DateTime.UtcNow,
                }).ExecuteCommandAsync().ConfigureAwait(false);
                if (keepCheckpoints > 0 && checkpointSeq + 1 > keepCheckpoints)
                {
                    long border = checkpointSeq + 1 - keepCheckpoints;
                    await db.Deleteable<TeamCheckpointEntity>()
                        .Where(row => row.RunId == runId && row.Seq <= border)
                        .ExecuteCommandAsync()
                        .ConfigureAwait(false);
                }

                db.Ado.CommitTran();
                return eventSeq + 1;
            }
            catch (Exception ex) when (IsUniqueViolation(ex) && attempt < 5)
            {
                db.Ado.RollbackTran();
                await Task.Delay(10 * (attempt + 1), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        throw new InvalidOperationException($"团队检查点/事件事务写入失败：{runId}");
    }

    /// <summary>检查点保留策略：只保留最近 N 条，避免运行时间越长表越大。</summary>
    public async Task<int> TrimCheckpointsAsync(string runId, int keep, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (keep <= 0)
        {
            return 0;
        }

        using SqlSugarClient db = this._database.CreateIsolatedClient();
        long max = await db.Queryable<TeamCheckpointEntity>()
            .Where(row => row.RunId == runId)
            .MaxAsync(row => row.Seq)
            .ConfigureAwait(false);
        long border = max - keep;
        if (border <= 0)
        {
            return 0;
        }

        return await db.Deleteable<TeamCheckpointEntity>()
            .Where(row => row.RunId == runId && row.Seq <= border)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 父运行从检查点恢复前，把旧的嵌套子运行标记 interrupted：
    /// 子运行由崩溃实例同步执行，重放父成员会产生新的子运行，旧子运行必须终止，避免重复副作用。
    /// </summary>
    public async Task<int> InterruptDescendantsAsync(
        string parentRunId,
        DateTime now,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<string> ids = await db.Queryable<TeamRunEntity>()
            .Where(row => row.ParentRunId == parentRunId &&
                          (row.Status == "queued" || row.Status == "running" || row.Status == "paused"))
            .Select(row => row.Id)
            .ToListAsync()
            .ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return 0;
        }

        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "interrupted",
                Error = reason,
                CancelReason = "parent_recovered",
                CompletedAt = now,
                LeaseOwner = null,
                LeaseUntil = null,
                Version = row.Version + 1,
            })
            .Where(row => ids.Contains(row.Id) &&
                          (row.Status == "queued" || row.Status == "running" || row.Status == "paused"))
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        await MarkAgentRunsInterruptedAsync(db, now, ids, reason).ConfigureAwait(false);
        return affected;
    }

    /// <summary>按事件类型统计（观测指标：恢复次数/拒绝原因/预算超支等）。</summary>
    public async Task<int> CountEventsByTypeAsync(string type, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamRunEventEntity>()
            .Where(row => row.Type == type)
            .CountAsync()
            .ConfigureAwait(false);
    }

    /// <summary>按交接状态统计（观测指标：交接失败/拒绝）。</summary>
    public async Task<int> CountHandoffsByStatusAsync(string status, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamHandoffEntity>()
            .Where(row => row.Status == status)
            .CountAsync()
            .ConfigureAwait(false);
    }

    public async Task<TeamCheckpointEntity?> GetLatestCheckpointAsync(
        string runId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamCheckpointEntity>()
            .Where(row => row.RunId == runId)
            .OrderBy(row => row.Seq, OrderByType.Desc)
            .FirstAsync()
            .ConfigureAwait(false);
    }

    public async Task<bool> HasCheckpointAsync(string runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<TeamCheckpointEntity>().AnyAsync(row => row.RunId == runId).ConfigureAwait(false);
    }

    /// <summary>显式从检查点恢复：仅 interrupted 且存在检查点的运行可重新排队。</summary>
    public async Task<bool> RequeueInterruptedAsync(string runId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int affected = await db.Updateable<TeamRunEntity>()
            .SetColumns(row => new TeamRunEntity
            {
                Status = "queued",
                ResumeFromCheckpoint = true,
                LeaseOwner = null,
                LeaseUntil = null,
                Error = null,
                CancelReason = null,
                CompletedAt = null,
                Version = row.Version + 1,
            })
            .Where(row => row.Id == runId && row.Status == "interrupted")
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return affected > 0;
    }

    private static bool IsUniqueViolation(Exception exception)    {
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

    /// <summary>启动恢复：无检查点的 paused 运行标记 interrupted；有检查点的重新排队继续。</summary>
    public async Task<TeamReclaimOutcome> ReclaimOrphanPausedAsync(DateTime now, CancellationToken cancellationToken = default)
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
            return TeamReclaimOutcome.Empty;
        }

        List<string> checkpointed = await db.Queryable<TeamCheckpointEntity>()
            .Where(row => orphans.Contains(row.RunId))
            .Select(row => row.RunId)
            .Distinct()
            .ToListAsync()
            .ConfigureAwait(false);
        List<string> requeue = orphans.Intersect(checkpointed, StringComparer.Ordinal).ToList();
        List<string> interrupted = orphans.Except(checkpointed, StringComparer.Ordinal).ToList();

        if (interrupted.Count > 0)
        {
            await db.Updateable<TeamRunEntity>()
                .SetColumns(row => new TeamRunEntity
                {
                    Status = "interrupted",
                    Error = "运行已暂停且所在实例离线，恢复时已明确标记为 interrupted。",
                    CancelReason = "lease_expired",
                    CompletedAt = now,
                    Version = row.Version + 1,
                })
                .Where(row => interrupted.Contains(row.Id) && row.Status == "paused")
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
            await MarkAgentRunsInterruptedAsync(db, now, interrupted, "运行已暂停且所在实例离线，该子运行已被标记 interrupted。")
                .ConfigureAwait(false);
        }

        if (requeue.Count > 0)
        {
            await db.Updateable<TeamRunEntity>()
                .SetColumns(row => new TeamRunEntity
                {
                    Status = "queued",
                    ResumeFromCheckpoint = true,
                    LeaseOwner = null,
                    LeaseUntil = null,
                    Error = null,
                    CancelReason = null,
                    CompletedAt = null,
                    Version = row.Version + 1,
                })
                .Where(row => requeue.Contains(row.Id) && row.Status == "paused")
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
        }

        return new TeamReclaimOutcome(interrupted, requeue);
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

/// <summary>租约回收结果：interrupted 明确失败；requeued 从检查点继续。</summary>
public sealed record TeamReclaimOutcome(IReadOnlyList<string> Interrupted, IReadOnlyList<string> Requeued)
{
    public static readonly TeamReclaimOutcome Empty = new([], []);

    public int Count => this.Interrupted.Count + this.Requeued.Count;
}
