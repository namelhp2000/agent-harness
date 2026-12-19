using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Core.Sessions;
using SqlSugar;

namespace AgentHarness.Data;

/// <summary>旧会话回填报告（管理端与启动日志共用）。</summary>
public sealed record SessionEventMigrationReport(
    int Scanned,
    int Migrated,
    int Skipped,
    int Failed,
    IReadOnlyList<string> Warnings,
    DateTimeOffset At);

/// <summary>
/// 旧会话迁移：把 ah_sessions.PayloadJson 幂等回填为初始快照事件 + 快照行。
/// 重复执行时已有事件的会话直接跳过；单行损坏只记警告，不阻塞其他会话。
/// </summary>
public static class SessionEventMigration
{
    public const string MigrationKeyPrefix = "migrate:";

    public static async Task<SessionEventMigrationReport> RunAsync(
        HarnessDatabase database,
        ISessionEventStore events,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        List<SessionEntity> rows = await database.Db.Queryable<SessionEntity>()
            .OrderBy(row => row.UpdatedAt, OrderByType.Asc)
            .ToListAsync()
            .ConfigureAwait(false);

        int migrated = 0;
        int skipped = 0;
        int failed = 0;
        var warnings = new List<string>();

        foreach (SessionEntity row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(row.SessionId) || string.IsNullOrWhiteSpace(row.PayloadJson))
            {
                skipped++;
                continue;
            }

            long last = await events.GetLastSeqAsync(row.SessionId, cancellationToken).ConfigureAwait(false);
            if (last > 0)
            {
                skipped++;
                continue;
            }

            int messageCount;
            try
            {
                using JsonDocument document = JsonDocument.Parse(row.PayloadJson);
                AgentSession session = AgentSessionSerializer.Deserialize(document.RootElement);
                messageCount = session.ChatHistory.Count;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                failed++;
                Warn(warnings, $"会话 {row.SessionId} 的 payload 无法解析，已跳过：{ex.Message}");
                continue;
            }

            try
            {
                SessionEventAppendResult append = await events.AppendAsync(
                        row.SessionId,
                        0,
                        [new SessionEventDraft(
                            SessionEventTypes.Snapshot,
                            row.PayloadJson,
                            MigrationKeyPrefix + row.SessionId + ":snapshot")],
                        "migration",
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!append.Ok)
                {
                    failed++;
                    Warn(warnings, $"会话 {row.SessionId} 回填事件失败：{append.Error ?? "序号冲突"}");
                    continue;
                }

                await events.SaveSnapshotAsync(
                        row.SessionId,
                        append.LastSeq,
                        row.PayloadJson,
                        messageCount,
                        "migration",
                        cancellationToken)
                    .ConfigureAwait(false);
                migrated++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                Warn(warnings, $"会话 {row.SessionId} 回填异常：{ex.Message}");
            }
        }

        log?.Invoke($"会话事件迁移：扫描 {rows.Count}，回填 {migrated}，跳过 {skipped}，失败 {failed}。");
        return new SessionEventMigrationReport(rows.Count, migrated, skipped, failed, warnings, DateTimeOffset.UtcNow);
    }

    private static void Warn(List<string> warnings, string message)
    {
        if (warnings.Count < 50)
        {
            warnings.Add(message);
        }
    }
}
