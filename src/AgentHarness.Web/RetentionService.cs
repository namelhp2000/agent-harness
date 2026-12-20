using System.Diagnostics;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting;
using SqlSugar;

namespace AgentHarness.Web;

/// <summary>一次保留清理的结果（管理端展示 + 五轮验证断言）。</summary>
public sealed record RetentionReport(
    DateTimeOffset At,
    bool Skipped,
    string? Reason,
    int SessionsTrimmed,
    long EventsDeleted,
    long SnapshotsDeleted,
    int BranchesDeleted,
    int CheckpointDirectoriesDeleted,
    long DurationMs);

/// <summary>
/// 会话事件/快照、分支、检查点目录的保留清理：
/// - 只处理“已不活跃”的会话（更新时间早于 retention.sessionEventDays，且不在近期保护窗口）；
/// - 事件按会话整段删除，保持单会话 Seq 连续，不影响其他会话回放/回滚；
/// - 分支按每会话上限删除最旧分支；
/// - 检查点按天清理已删除/长期不活跃会话目录；
/// - 跨实例用启动租约锁串行，避免两个实例同时清理。
/// </summary>
public sealed class RetentionService
{
    private readonly HarnessDatabase? _database;
    private HarnessConfig _config;
    private readonly string _repoRoot;
    private readonly IHarnessLogger _logger;
    private readonly Func<bool> _anyRunning;
    private RetentionReport? _last;

    public RetentionService(
        HarnessDatabase? database,
        HarnessConfig config,
        string repoRoot,
        IHarnessLogger logger,
        Func<bool> anyRunning)
    {
        this._database = database;
        this._config = config;
        this._repoRoot = repoRoot;
        this._logger = logger;
        this._anyRunning = anyRunning;
    }

    public RetentionReport? Last => Volatile.Read(ref this._last);

    /// <summary>热重载后更新保留策略。</summary>
    public void UpdateConfig(HarnessConfig config)
    {
        this._config = config;
    }

    public async Task<RetentionReport> RunAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        if (this._database is null)
        {
            return this.Complete(new RetentionReport(started, true, "数据库未启用", 0, 0, 0, 0, 0, 0));
        }

        if (!this._config.Retention.Enabled && !manual)
        {
            return this.Complete(new RetentionReport(started, true, "retention.enabled=false", 0, 0, 0, 0, 0, 0));
        }

        if (this._anyRunning())
        {
            return this.Complete(new RetentionReport(
                started, true, "存在运行中的会话，稍后重试", 0, 0, 0, 0, 0, 0));
        }

        var locks = new StartupLockRepository(this._database);
        string owner = SharedStorageSelfCheck.InstanceId();
        if (!await locks.TryAcquireAsync("retention", owner, TimeSpan.FromMinutes(30), cancellationToken)
                .ConfigureAwait(false))
        {
            return this.Complete(new RetentionReport(
                started, true, "另一实例正在清理（retention 租约被占用）", 0, 0, 0, 0, 0, 0));
        }

        int sessionsTrimmed = 0;
        long eventsDeleted = 0;
        long snapshotsDeleted = 0;
        int branchesDeleted = 0;
        int checkpointDirs = 0;
        try
        {
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-this._config.Retention.SessionEventDays);
            DateTimeOffset activeCutoff = DateTimeOffset.UtcNow.AddDays(-this._config.Retention.MinActiveDays);

            using SqlSugarClient db = this._database.CreateIsolatedClient();

            // 1) 按天清理不活跃会话的事件/快照。
            List<string> oldSessions = await db.Queryable<SessionEntity>()
                .Where(row => row.UpdatedAt < cutoff)
                .Select(row => row.SessionId)
                .ToListAsync()
                .ConfigureAwait(false);
            foreach (string[] chunk in Chunk(oldSessions, 100))
            {
                eventsDeleted += await db.Deleteable<SessionEventEntity>()
                    .Where(row => chunk.Contains(row.SessionId))
                    .ExecuteCommandAsync().ConfigureAwait(false);
                snapshotsDeleted += await db.Deleteable<SessionSnapshotEntity>()
                    .Where(row => chunk.Contains(row.SessionId))
                    .ExecuteCommandAsync().ConfigureAwait(false);
                sessionsTrimmed += chunk.Length;
            }

            // 2) 事件总量上限：按最旧会话整段删除，直到低于上限（不拆单会话事件）。
            long maxEvents = this._config.Retention.MaxSessionEvents;
            long total = await db.Queryable<SessionEventEntity>().CountAsync().ConfigureAwait(false);
            while (total > maxEvents)
            {
                List<string> oldest = await db.Queryable<SessionEntity>()
                    .Where(row => row.UpdatedAt < activeCutoff)
                    .OrderBy(row => row.UpdatedAt)
                    .Take(50)
                    .Select(row => row.SessionId)
                    .ToListAsync()
                    .ConfigureAwait(false);
                if (oldest.Count == 0)
                {
                    break;
                }

                foreach (string[] chunk in Chunk(oldest, 100))
                {
                    eventsDeleted += await db.Deleteable<SessionEventEntity>()
                        .Where(row => chunk.Contains(row.SessionId))
                        .ExecuteCommandAsync().ConfigureAwait(false);
                    snapshotsDeleted += await db.Deleteable<SessionSnapshotEntity>()
                        .Where(row => chunk.Contains(row.SessionId))
                        .ExecuteCommandAsync().ConfigureAwait(false);
                    sessionsTrimmed += chunk.Length;
                }

                long after = await db.Queryable<SessionEventEntity>().CountAsync().ConfigureAwait(false);
                if (after >= total)
                {
                    break;
                }

                total = after;
            }

            // 3) 分支每会话上限：删除最旧分支，保留最近 N 个。
            int branchCap = this._config.Retention.BranchPerSession;
            List<BranchCount> groups = await db.Ado
                .SqlQueryAsync<BranchCount>("SELECT SessionId, COUNT(*) AS Total FROM ah_session_branches GROUP BY SessionId")
                .ConfigureAwait(false);
            foreach (BranchCount group in groups.Where(item => item.Total > branchCap))
            {
                List<string> ids = await db.Queryable<SessionBranchEntity>()
                    .Where(row => row.SessionId == group.SessionId)
                    .OrderBy(row => row.CreatedAt)
                    .Take(group.Total - branchCap)
                    .Select(row => row.Id)
                    .ToListAsync()
                    .ConfigureAwait(false);
                if (ids.Count == 0)
                {
                    continue;
                }

                branchesDeleted += await db.Deleteable<SessionBranchEntity>()
                    .Where(row => ids.Contains(row.Id))
                    .ExecuteCommandAsync().ConfigureAwait(false);
            }

            // 4) 检查点目录：只删除已删除会话或长期不活跃会话的目录。
            checkpointDirs = await this.TrimCheckpointDirectoriesAsync(db, cutoff, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("retention", "保留清理失败：" + ex.Message);
            return this.Complete(new RetentionReport(
                started, true, "清理失败：" + ex.Message,
                sessionsTrimmed, eventsDeleted, snapshotsDeleted, branchesDeleted, checkpointDirs,
                (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds));
        }
        finally
        {
            await locks.ReleaseAsync("retention", owner, CancellationToken.None).ConfigureAwait(false);
        }

        var report = new RetentionReport(
            started,
            false,
            null,
            sessionsTrimmed,
            eventsDeleted,
            snapshotsDeleted,
            branchesDeleted,
            checkpointDirs,
            (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds);
        HarnessMetrics.Count("retention.events.deleted", (int)Math.Min(int.MaxValue, eventsDeleted));
        HarnessMetrics.Count("retention.branches.deleted", branchesDeleted);
        HarnessMetrics.Count("retention.checkpoints.deleted", checkpointDirs);
        this._logger.Info(
            "retention",
            $"保留清理完成：会话 {sessionsTrimmed}，事件 {eventsDeleted}，快照 {snapshotsDeleted}，" +
            $"分支 {branchesDeleted}，检查点目录 {checkpointDirs}，耗时 {report.DurationMs}ms。");
        return this.Complete(report);
    }

    private async Task<int> TrimCheckpointDirectoriesAsync(
        SqlSugarClient db,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        string root = Path.IsPathRooted(this._config.Sessions.CheckpointDirectory)
            ? Path.GetFullPath(this._config.Sessions.CheckpointDirectory)
            : Path.GetFullPath(Path.Combine(this._repoRoot, this._config.Sessions.CheckpointDirectory));
        if (!Directory.Exists(root))
        {
            return 0;
        }

        int removed = 0;
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string sessionId = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 64 ||
                sessionId.Any(ch => !char.IsLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))
            {
                continue;
            }

            SessionEntity? session = await db.Queryable<SessionEntity>()
                .Where(row => row.SessionId == sessionId)
                .FirstAsync()
                .ConfigureAwait(false);
            DateTimeOffset? updated = session?.UpdatedAt;
            if (updated is not null && updated >= cutoff)
            {
                continue;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                this._logger.Warn("retention", $"检查点目录删除失败 {directory}：{ex.Message}");
            }
        }

        return removed;
    }

    private RetentionReport Complete(RetentionReport report)
    {
        Volatile.Write(ref this._last, report);
        return report;
    }

    private static IEnumerable<string[]> Chunk(List<string> values, int size)
    {
        for (int index = 0; index < values.Count; index += size)
        {
            yield return values.Skip(index).Take(size).ToArray();
        }
    }

    private sealed class BranchCount
    {
        public string SessionId { get; set; } = string.Empty;

        public int Total { get; set; }
    }
}
