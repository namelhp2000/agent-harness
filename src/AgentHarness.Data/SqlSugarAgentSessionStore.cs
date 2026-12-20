using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using SqlSugar;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Sessions;

namespace AgentHarness.Data;

/// <summary>把会话（历史 + 状态）持久化到数据库；PayloadJson 保留完整结构，列用于列表排序。</summary>
public sealed class SqlSugarAgentSessionStore : IAgentSessionStore
{
    private readonly HarnessDatabase _database;
    private readonly ISessionEventStore? _events;

    public SqlSugarAgentSessionStore(HarnessDatabase database, ISessionEventStore? events = null)
    {
        this._database = database;
        this._events = events;
    }

    public async Task SaveAsync(AgentSession session, CancellationToken cancellationToken = default)
    {
        string payload = JsonSerializer.Serialize(AgentSessionSerializer.Serialize(session));
        string? owner = session.StateBag.GetValue<string>("web_owner");
        if (string.IsNullOrWhiteSpace(owner))
        {
            // 会话在升级前创建或由非 Web 渠道创建：保留数据库中已有归属，避免覆盖为 null。
            owner = await this._database.Db.Queryable<SessionEntity>()
                .Where(x => x.SessionId == session.SessionId)
                .Select(x => x.OwnerUserId)
                .FirstAsync()
                .ConfigureAwait(false);
        }

        var entity = new SessionEntity
        {
            SessionId = session.SessionId,
            Title = DeriveTitle(session),
            MessageCount = session.ChatHistory.Count,
            TokenEstimate = session.EstimateTokenCount(),
            CreatedAt = session.CreatedAt,
            UpdatedAt = session.UpdatedAt,
            OwnerUserId = string.IsNullOrWhiteSpace(owner) ? null : owner,
            IsInternal = IsInternalSession(session),
            PayloadJson = payload,
        };

        await this._database.Db.Storageable(entity)
            .WhereColumns(x => x.SessionId)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    public async Task<AgentSession?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        SessionEntity? entity = await this._database.Db.Queryable<SessionEntity>()
            .Where(x => x.SessionId == sessionId)
            .FirstAsync()
            .ConfigureAwait(false);

        if (entity is null)
        {
            return await this.LoadFromEventsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(entity.PayloadJson))
        {
            return await this.LoadFromEventsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(entity.PayloadJson);
            return AgentSessionSerializer.Deserialize(document.RootElement);
        }
        catch (JsonException)
        {
            // 投影（payload）损坏时用事件回放兜底，不让单个坏行导致会话不可读。
            return await this.LoadFromEventsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>最近快照 + 后续事件重建会话；没有事件时返回 null。</summary>
    private async Task<AgentSession?> LoadFromEventsAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (this._events is null)
        {
            return null;
        }

        try
        {
            SessionSnapshotRecord? snapshot = await this._events.ReadLatestSnapshotAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<SessionEventRecord> events = await this._events
                .ReadAsync(sessionId, snapshot?.Seq ?? 0, 10_000, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is null && events.Count == 0)
            {
                return null;
            }

            SessionReplayResult replay = SessionEventProjector.Rebuild(sessionId, snapshot, events);
            return replay.Session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<SessionEntity> rows = await this._database.Db.Queryable<SessionEntity>()
            .OrderBy(x => x.UpdatedAt, OrderByType.Desc)
            .ToListAsync()
            .ConfigureAwait(false);

        return rows
            .Where(row => row.MessageCount > 0 && !row.IsInternal)
            .Select(row => new SessionSummary(row.SessionId, row.UpdatedAt, row.MessageCount, row.TokenEstimate)
            {
                Title = string.IsNullOrWhiteSpace(row.Title) ? null : row.Title,
                OwnerUserId = row.OwnerUserId,
            })
            .ToList();
    }

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        int affected = await this._database.Db.Deleteable<SessionEntity>()
            .Where(x => x.SessionId == sessionId)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        if (this._events is not null)
        {
            await this._events.DeleteAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }

        return affected > 0;
    }

    public async Task<int> CountAsync()
        => await this._database.Db.Queryable<SessionEntity>().CountAsync().ConfigureAwait(false);

    /// <summary>团队成员的子会话带 team_run_id：标记为内部会话，普通列表不展示。</summary>
    private static bool IsInternalSession(AgentSession session)
        => !string.IsNullOrWhiteSpace(session.StateBag.GetValue<string>("team_run_id"))
           || session.StateBag.GetValue<bool>("web_internal");

    private static string DeriveTitle(AgentSession session)
    {
        string? custom = session.StateBag.GetValue<string>("web_title");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return custom.Trim();
        }

        ChatMessage? first = session.ChatHistory.FirstOrDefault(m =>
            m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Text));
        if (first is null)
        {
            return "新会话";
        }

        string text = first.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 60 ? text : text[..60] + "…";
    }
}
