using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Core.Sessions;

/// <summary>
/// 会话事件类型（对外契约，写入 SSE/API 文档后保持稳定）：
/// - user_message / assistant_message：历史消息追加，payload 为 { message: 消息结构 }；
/// - tool_call / tool_result / approval：工具与审批审计事件，不参与历史重建；
/// - compaction / history_replaced / restore：历史被压缩或整体替换（payload 只记录计数，正文以快照为准）；
/// - checkpoint：用户可见的步骤检查点；
/// - snapshot / session_created / session_migrated / run_completed：状态与生命周期事件。
/// - system_prompt：系统提示组装指标（稳定前缀哈希与动态小节），仅观测。
/// </summary>
public static class SessionEventTypes
{
    public const string Snapshot = "snapshot";
    public const string SessionCreated = "session_created";
    public const string SessionMigrated = "session_migrated";
    public const string UserMessage = "user_message";
    public const string AssistantMessage = "assistant_message";
    public const string ToolCall = "tool_call";
    public const string ToolResult = "tool_result";
    public const string Approval = "approval";
    public const string Compaction = "compaction";
    public const string HistoryReplaced = "history_replaced";
    public const string Restore = "restore";
    public const string Checkpoint = "checkpoint";
    public const string RunCompleted = "run_completed";

    /// <summary>系统提示组装指标（稳定前缀哈希 / 是否变化 / 动态小节）。</summary>
    public const string SystemPrompt = "system_prompt";

    /// <summary>参与历史重建的事件（其余事件只用于审计/回放观察）。</summary>
    public static readonly IReadOnlySet<string> HistoryEvents = new HashSet<string>(StringComparer.Ordinal)
    {
        Snapshot, UserMessage, AssistantMessage,
    };

    public static bool IsKnown(string type) => type switch
    {
        Snapshot or SessionCreated or SessionMigrated or UserMessage or AssistantMessage or
        ToolCall or ToolResult or Approval or Compaction or HistoryReplaced or Restore or
        Checkpoint or RunCompleted or SystemPrompt => true,
        _ => false,
    };
}

/// <summary>待追加的事件（尚未分配序号）。IdempotencyKey 相同的事件重复提交时只写一次。</summary>
public sealed record SessionEventDraft(string Type, string PayloadJson, string? IdempotencyKey = null);

/// <summary>已落盘的事件。Seq 在单个会话内单调递增（从 1 开始）。</summary>
public sealed record SessionEventRecord(
    long Seq,
    string Type,
    string PayloadJson,
    DateTimeOffset At,
    string? IdempotencyKey = null,
    string? Actor = null);

/// <summary>会话快照：覆盖到 Seq（含）的完整会话 payload，用于「最近快照 + 后续事件」恢复。</summary>
public sealed record SessionSnapshotRecord(
    long Seq,
    string PayloadJson,
    int MessageCount,
    string Reason,
    DateTimeOffset CreatedAt);

/// <summary>追加结果：Ok=false 时 Conflict/Error 说明原因，调用方可据 ActualSeq 重试。</summary>
public sealed record SessionEventAppendResult(
    bool Ok,
    long LastSeq,
    int Appended,
    int Duplicates,
    bool Conflict = false,
    long? ActualSeq = null,
    string? Error = null);

public sealed record SessionEventStats(
    string SessionId,
    long LastSeq,
    int EventCount,
    int SnapshotCount,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    IReadOnlyDictionary<string, int> Counts);

/// <summary>会话事件存储（追加式）。实现需保证同会话 Seq 单调、重复键幂等、期望序号冲突可检测。</summary>
public interface ISessionEventStore
{
    Task<long> GetLastSeqAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 追加事件。<paramref name="expectedSeq"/> 为调用方看到的最后序号：
    /// 实际序号不一致时返回 Conflict 且不写入；传 -1 表示不校验。
    /// </summary>
    Task<SessionEventAppendResult> AppendAsync(
        string sessionId,
        long expectedSeq,
        IReadOnlyList<SessionEventDraft> events,
        string? actor = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SessionEventRecord>> ReadAsync(
        string sessionId,
        long afterSeq = 0,
        int limit = 500,
        CancellationToken cancellationToken = default);

    Task<SessionSnapshotRecord?> ReadLatestSnapshotAsync(string sessionId, CancellationToken cancellationToken = default);

    Task SaveSnapshotAsync(
        string sessionId,
        long seq,
        string payloadJson,
        int messageCount,
        string reason,
        CancellationToken cancellationToken = default);

    Task<SessionEventStats> GetStatsAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 回滚后截断：删除 Seq 大于 <paramref name="seq"/> 的事件与快照，
    /// 使后续事件/检查点不再参与恢复，也不能再次回滚到“未来”状态。
    /// </summary>
    Task<int> TruncateAfterAsync(string sessionId, long seq, CancellationToken cancellationToken = default);

    Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>会话事件工具：payload 构造、幂等键与哈希。</summary>
public static class SessionEventPayloads
{
    /// <summary>单条事件 payload 上限（字符）；超出的事件会被替换为截断标记，避免拖垮数据库。</summary>
    public const int MaxPayloadChars = 8 * 1024 * 1024;

    public static string Message(ChatMessage message)
        => JsonSerializer.Serialize(
            new Dictionary<string, object?> { ["message"] = AgentSessionSerializer.SerializeMessage(message) },
            AgentJson.Options);

    public static string StateChange(int previousCount, int messageCount, string reason)
        => JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["previousCount"] = previousCount,
                ["messageCount"] = messageCount,
            },
            AgentJson.Options);

    public static string ShortHash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    /// <summary>生成稳定幂等键：同一会话同一条消息重复保存时不会写入第二条事件。</summary>
    public static string MessageKey(int index, ChatMessage message)
        => $"msg:{index}:{ShortHash(message.Role + "|" + message.AuthorName + "|" + message.Text + "|" + message.Contents.Count)}";
}

/// <summary>事件回放结果：Session 为重建出的会话；Skipped/Warnings 记录损坏或未知事件。</summary>
public sealed record SessionReplayResult(
    AgentSession? Session,
    int Applied,
    int Skipped,
    IReadOnlyList<string> Warnings,
    long BaseSeq);

/// <summary>
/// 事件回放器：从最近快照（可选）+ 后续事件重建会话。
/// 单条事件损坏/未知只跳过并告警，不阻断整个会话。
/// </summary>
public static class SessionEventProjector
{
    private const int MaxWarnings = 20;

    public static SessionReplayResult Rebuild(
        string sessionId,
        SessionSnapshotRecord? snapshot,
        IEnumerable<SessionEventRecord> events)
    {
        var warnings = new List<string>();
        AgentSession? session = null;
        long baseSeq = 0;

        if (snapshot is not null)
        {
            try
            {
                session = Deserialize(snapshot.PayloadJson);
                baseSeq = snapshot.Seq;
            }
            catch (JsonException ex)
            {
                Warn(warnings, $"快照 seq={snapshot.Seq} 无法解析，已退回按事件重建：{ex.Message}");
            }
        }

        int applied = 0;
        int skipped = 0;
        foreach (SessionEventRecord record in events.OrderBy(item => item.Seq))
        {
            if (record.Seq <= baseSeq)
            {
                continue;
            }

            session ??= new AgentSession { SessionId = sessionId };
            try
            {
                if (Apply(session, record))
                {
                    applied++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                skipped++;
                Warn(warnings, $"事件 seq={record.Seq} type={record.Type} 损坏已跳过：{ex.Message}");
            }
        }

        if (session is not null)
        {
            session.SessionId = sessionId;
            session.UpdatedAt = DateTimeOffset.UtcNow;
        }

        return new SessionReplayResult(session, applied, skipped, warnings, baseSeq);
    }

    /// <summary>应用单条事件；返回 false 表示类型未知（已跳过，但不算异常）。</summary>
    private static bool Apply(AgentSession session, SessionEventRecord record)
    {
        switch (record.Type)
        {
            case SessionEventTypes.Snapshot:
            {
                AgentSession restored = Deserialize(record.PayloadJson);
                session.ChatHistory.Clear();
                session.ChatHistory.AddRange(restored.ChatHistory.Select(message => message.Clone()));
                session.StateBag.LoadFrom(restored.StateBag.ToJson());
                return true;
            }

            case SessionEventTypes.UserMessage:
            case SessionEventTypes.AssistantMessage:
            {
                using JsonDocument document = JsonDocument.Parse(record.PayloadJson);
                if (!document.RootElement.TryGetProperty("message", out JsonElement messageElement))
                {
                    throw new JsonException("缺少 message 字段。");
                }

                ChatMessage? message = AgentSessionSerializer.DeserializeMessage(messageElement);
                if (message is null)
                {
                    throw new JsonException("消息结构无法识别。");
                }

                session.ChatHistory.Add(message);
                return true;
            }

            case SessionEventTypes.Compaction:
            case SessionEventTypes.HistoryReplaced:
            case SessionEventTypes.Restore:
                // 历史被压缩/整体替换：正文以当时写入的快照为准，事件只用于审计与计数。
                return true;

            default:
                return SessionEventTypes.IsKnown(record.Type);
        }
    }

    private static AgentSession Deserialize(string payloadJson)
    {
        using JsonDocument document = JsonDocument.Parse(payloadJson);
        return AgentSessionSerializer.Deserialize(document.RootElement);
    }

    private static void Warn(List<string> warnings, string message)
    {
        if (warnings.Count < MaxWarnings)
        {
            warnings.Add(message);
        }
        else if (warnings.Count == MaxWarnings)
        {
            warnings.Add("更多损坏事件告警已省略。");
        }
    }
}

/// <summary>内存事件存储：用于单元测试与 file/memory 会话模式（进程重启后不保留）。</summary>
public sealed class InMemorySessionEventStore : ISessionEventStore
{
    private readonly Dictionary<string, List<SessionEventRecord>> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionSnapshotRecord> _snapshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public Task<long> GetLastSeqAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            return Task.FromResult(this._events.TryGetValue(sessionId, out List<SessionEventRecord>? rows) && rows.Count > 0
                ? rows[^1].Seq
                : 0);
        }
    }

    public async Task<SessionEventAppendResult> AppendAsync(
        string sessionId,
        long expectedSeq,
        IReadOnlyList<SessionEventDraft> events,
        string? actor = null,
        CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = this._gates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (this._events)
            {
                List<SessionEventRecord> rows = this._events.TryGetValue(sessionId, out List<SessionEventRecord>? existing)
                    ? existing
                    : this._events[sessionId] = [];
                long last = rows.Count == 0 ? 0 : rows[^1].Seq;
                if (expectedSeq >= 0 && expectedSeq != last)
                {
                    return new SessionEventAppendResult(false, last, 0, 0, Conflict: true, ActualSeq: last);
                }

                HashSet<string> keys = rows
                    .Where(row => !string.IsNullOrWhiteSpace(row.IdempotencyKey))
                    .Select(row => row.IdempotencyKey!)
                    .ToHashSet(StringComparer.Ordinal);

                int appended = 0;
                int duplicates = 0;
                foreach (SessionEventDraft draft in events)
                {
                    if (!string.IsNullOrWhiteSpace(draft.IdempotencyKey) && !keys.Add(draft.IdempotencyKey))
                    {
                        duplicates++;
                        continue;
                    }

                    last++;
                    rows.Add(new SessionEventRecord(
                        last,
                        draft.Type,
                        Cap(draft.PayloadJson),
                        DateTimeOffset.UtcNow,
                        draft.IdempotencyKey,
                        actor));
                    appended++;
                }

                return new SessionEventAppendResult(true, last, appended, duplicates);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<IReadOnlyList<SessionEventRecord>> ReadAsync(
        string sessionId,
        long afterSeq = 0,
        int limit = 500,
        CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            IReadOnlyList<SessionEventRecord> rows = this._events.TryGetValue(sessionId, out List<SessionEventRecord>? events)
                ? events.Where(row => row.Seq > afterSeq).Take(Math.Max(1, limit)).ToList()
                : [];
            return Task.FromResult(rows);
        }
    }

    public Task<SessionSnapshotRecord?> ReadLatestSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            return Task.FromResult(this._snapshots.TryGetValue(sessionId, out SessionSnapshotRecord? snapshot) ? snapshot : null);
        }
    }

    public Task SaveSnapshotAsync(
        string sessionId,
        long seq,
        string payloadJson,
        int messageCount,
        string reason,
        CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            this._snapshots[sessionId] = new SessionSnapshotRecord(seq, payloadJson, messageCount, reason, DateTimeOffset.UtcNow);
        }

        return Task.CompletedTask;
    }

    public Task<SessionEventStats> GetStatsAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            List<SessionEventRecord> rows = this._events.TryGetValue(sessionId, out List<SessionEventRecord>? events) ? events : [];
            return Task.FromResult(new SessionEventStats(
                sessionId,
                rows.Count == 0 ? 0 : rows[^1].Seq,
                rows.Count,
                this._snapshots.ContainsKey(sessionId) ? 1 : 0,
                rows.Count == 0 ? null : rows[0].At,
                rows.Count == 0 ? null : rows[^1].At,
                rows.GroupBy(row => row.Type, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal)));
        }
    }

    public Task<int> TruncateAfterAsync(string sessionId, long seq, CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            int removed = 0;
            if (this._events.TryGetValue(sessionId, out List<SessionEventRecord>? rows))
            {
                removed = rows.RemoveAll(row => row.Seq > seq);
            }

            if (this._snapshots.TryGetValue(sessionId, out SessionSnapshotRecord? snapshot) && snapshot.Seq > seq)
            {
                this._snapshots.Remove(sessionId);
            }

            return Task.FromResult(removed);
        }
    }

    public Task DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        lock (this._events)
        {
            this._events.Remove(sessionId);
            this._snapshots.Remove(sessionId);
        }

        return Task.CompletedTask;
    }

    private static string Cap(string payload)
        => payload.Length <= SessionEventPayloads.MaxPayloadChars
            ? payload
            : JsonSerializer.Serialize(
                new Dictionary<string, object?>
                {
                    ["truncated"] = true,
                    ["length"] = payload.Length,
                },
                AgentJson.Options);
}
