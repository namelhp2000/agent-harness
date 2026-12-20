using System.Collections.Concurrent;
using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Sessions;
using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// SqlSugar 会话事件存储：同会话写入串行化 + (SessionId, Seq) 唯一索引兜底，
/// 期望序号不一致返回冲突；IdempotencyKey 重复的草稿会被跳过（重复提交幂等）。
/// </summary>
public sealed class SqlSugarSessionEventStore : ISessionEventStore
{
    private const int MaxReadLimit = 5000;

    private readonly HarnessDatabase _database;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public SqlSugarSessionEventStore(HarnessDatabase database) => this._database = database;

    public async Task<long> GetLastSeqAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await DbRetry.ExecuteAsync(
                () => this.ReadLastSeqAsync(sessionId),
                "session.seq.read")
            .ConfigureAwait(false);
    }

    public async Task<SessionEventAppendResult> AppendAsync(
        string sessionId,
        long expectedSeq,
        IReadOnlyList<SessionEventDraft> events,
        string? actor = null,
        CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            long current = await this.ReadLastSeqAsync(sessionId).ConfigureAwait(false);
            return new SessionEventAppendResult(true, current, 0, 0);
        }

        SemaphoreSlim gate = this._gates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            const int maxAttempts = 6;
            string? lastError = null;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await this.AppendOnceAsync(sessionId, expectedSeq, events, actor, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    bool unique = IsUniqueViolation(ex);
                    bool transient = DbRetry.IsTransient(ex);
                    if (!unique && !transient)
                    {
                        throw;
                    }

                    lastError = ex.Message;
                    HarnessMetrics.Count("session.append.retry");
                    if (unique)
                    {
                        HarnessMetrics.Count("session.seq.conflict");
                    }
                    else
                    {
                        HarnessMetrics.Count("db.lock.wait");
                    }

                    if (attempt == maxAttempts)
                    {
                        break;
                    }

                    await Task.Delay(DbRetry.Backoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }

            long actual = await this.ReadLastSeqAsync(sessionId).ConfigureAwait(false);
            return new SessionEventAppendResult(
                false,
                actual,
                0,
                0,
                Conflict: true,
                ActualSeq: actual,
                Error: lastError);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 单次尝试：事务内读取最后序号 → 去重幂等键 → 连续分配 Seq → 插入 → 提交。
    /// (SessionId, Seq) 唯一索引是最后防线；并发插入失败会回滚并由外层退避重试。
    /// </summary>
    private async Task<SessionEventAppendResult> AppendOnceAsync(
        string sessionId,
        long expectedSeq,
        IReadOnlyList<SessionEventDraft> events,
        string? actor,
        CancellationToken cancellationToken)
    {
        using DbRetry.Scope scope = DbRetry.Measure("session.append.ms");
        return await this._database.InTransactionAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            long last = await this.ReadLastSeqAsync(sessionId).ConfigureAwait(false);
            if (expectedSeq >= 0 && expectedSeq != last)
            {
                return new SessionEventAppendResult(false, last, 0, 0, Conflict: true, ActualSeq: last);
            }

            List<string> keys = events
                .Where(item => !string.IsNullOrWhiteSpace(item.IdempotencyKey))
                .Select(item => item.IdempotencyKey!)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            HashSet<string> existing = keys.Count == 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await this._database.Db.Queryable<SessionEventEntity>()
                        .Where(row => row.SessionId == sessionId && keys.Contains(row.IdempotencyKey!))
                        .Select(row => row.IdempotencyKey)
                        .ToListAsync()
                        .ConfigureAwait(false))
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => key!)
                    .ToHashSet(StringComparer.Ordinal);

            var rows = new List<SessionEventEntity>();
            int duplicates = 0;
            foreach (SessionEventDraft draft in events)
            {
                if (!string.IsNullOrWhiteSpace(draft.IdempotencyKey))
                {
                    if (existing.Contains(draft.IdempotencyKey))
                    {
                        duplicates++;
                        continue;
                    }

                    existing.Add(draft.IdempotencyKey);
                }

                last++;
                rows.Add(new SessionEventEntity
                {
                    SessionId = sessionId,
                    Seq = last,
                    Type = draft.Type,
                    PayloadJson = Cap(draft.PayloadJson),
                    IdempotencyKey = string.IsNullOrWhiteSpace(draft.IdempotencyKey) ? null : draft.IdempotencyKey,
                    Actor = string.IsNullOrWhiteSpace(actor) ? null : actor,
                    CreatedAt = DateTime.UtcNow,
                });
            }

            if (rows.Count == 0)
            {
                return new SessionEventAppendResult(true, last, 0, duplicates);
            }

            await this._database.Db.Insertable(rows).ExecuteCommandAsync().ConfigureAwait(false);
            return new SessionEventAppendResult(true, last, rows.Count, duplicates);
        }).ConfigureAwait(false);
    }

    private static bool IsUniqueViolation(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            string message = current.Message ?? string.Empty;
            if (message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("重复", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<IReadOnlyList<SessionEventRecord>> ReadAsync(
        string sessionId,
        long afterSeq = 0,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int size = Math.Clamp(limit, 1, MaxReadLimit);
        List<SessionEventEntity> rows = await this._database.Db.Queryable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId && row.Seq > afterSeq)
            .OrderBy(row => row.Seq, OrderByType.Asc)
            .Take(size)
            .ToListAsync()
            .ConfigureAwait(false);

        return rows.Select(ToRecord).ToList();
    }

    public async Task<SessionSnapshotRecord?> ReadLatestSnapshotAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SessionSnapshotEntity? row = await this._database.Db.Queryable<SessionSnapshotEntity>()
            .Where(item => item.SessionId == sessionId)
            .OrderBy(item => item.Seq, OrderByType.Desc)
            .FirstAsync()
            .ConfigureAwait(false);

        return row is null
            ? null
            : new SessionSnapshotRecord(
                row.Seq,
                row.PayloadJson ?? "{}",
                row.MessageCount,
                row.Reason,
                new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc)));
    }

    public async Task SaveSnapshotAsync(
        string sessionId,
        long seq,
        string payloadJson,
        int messageCount,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entity = new SessionSnapshotEntity
        {
            SessionId = sessionId,
            Seq = seq,
            MessageCount = messageCount,
            Reason = string.IsNullOrWhiteSpace(reason) ? "auto" : reason,
            PayloadJson = payloadJson,
            CreatedAt = DateTime.UtcNow,
        };

        await this._database.Db.Storageable(entity)
            .WhereColumns(item => new { item.SessionId, item.Seq })
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    public async Task<SessionEventStats> GetStatsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int eventCount = await this._database.Db.Queryable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId)
            .CountAsync()
            .ConfigureAwait(false);
        SessionEventEntity? first = await this._database.Db.Queryable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId)
            .OrderBy(row => row.Seq, OrderByType.Asc)
            .FirstAsync()
            .ConfigureAwait(false);
        SessionEventEntity? last = await this._database.Db.Queryable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId)
            .OrderBy(row => row.Seq, OrderByType.Desc)
            .FirstAsync()
            .ConfigureAwait(false);
        List<EventTypeCount> counts = await this._database.Db.Queryable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId)
            .GroupBy(row => row.Type)
            .Select(row => new EventTypeCount { Type = row.Type, Count = SqlFunc.AggregateCount(row.Id) })
            .ToListAsync()
            .ConfigureAwait(false);
        int snapshots = await this._database.Db.Queryable<SessionSnapshotEntity>()
            .Where(item => item.SessionId == sessionId)
            .CountAsync()
            .ConfigureAwait(false);

        return new SessionEventStats(
            sessionId,
            last?.Seq ?? 0,
            eventCount,
            snapshots,
            first is null ? null : ToOffset(first.CreatedAt),
            last is null ? null : ToOffset(last.CreatedAt),
            counts.ToDictionary(item => item.Type, item => (int)item.Count, StringComparer.Ordinal));
    }

    public async Task<int> TruncateAfterAsync(
        string sessionId,
        long seq,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int removed = await this._database.Db.Deleteable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId && row.Seq > seq)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        await this._database.Db.Deleteable<SessionSnapshotEntity>()
            .Where(row => row.SessionId == sessionId && row.Seq > seq)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        return removed;
    }

    public async Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await this._database.Db.Deleteable<SessionEventEntity>()
            .Where(row => row.SessionId == sessionId)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        await this._database.Db.Deleteable<SessionSnapshotEntity>()
            .Where(row => row.SessionId == sessionId)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    private async Task<long> ReadLastSeqAsync(string sessionId)
    {
        SessionEventEntity? row = await this._database.Db.Queryable<SessionEventEntity>()
            .Where(item => item.SessionId == sessionId)
            .OrderBy(item => item.Seq, OrderByType.Desc)
            .FirstAsync()
            .ConfigureAwait(false);
        return row?.Seq ?? 0;
    }

    private static SessionEventRecord ToRecord(SessionEventEntity row)
        => new(
            row.Seq,
            row.Type,
            row.PayloadJson ?? "{}",
            ToOffset(row.CreatedAt),
            row.IdempotencyKey,
            row.Actor);

    private static DateTimeOffset ToOffset(DateTime value)
        => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static string Cap(string payload)
        => payload.Length <= SessionEventPayloads.MaxPayloadChars
            ? payload
            : JsonSerializer.Serialize(
                new Dictionary<string, object?>
                {
                    ["truncated"] = true,
                    ["length"] = payload.Length,
                });

    private sealed class EventTypeCount
    {
        public string Type { get; set; } = string.Empty;

        public long Count { get; set; }
    }
}
