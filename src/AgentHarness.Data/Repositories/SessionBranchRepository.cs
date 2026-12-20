namespace AgentHarness.Data;

/// <summary>分支元数据（列表展示用，不含快照正文）。</summary>
public sealed record SessionBranchInfo(
    string Id,
    string Label,
    int Anchor,
    int MessageCount,
    DateTimeOffset CreatedAt);

/// <summary>
/// 会话分支快照仓储：编辑重发/切换分支时保存被截断的历史。
/// 快照正文按会话 + 分支存储，读取时还原为 <see cref="AgentHarness.Abstractions.Agent.AgentSession"/>。
/// </summary>
public sealed class SessionBranchRepository
{
    private readonly HarnessDatabase _database;

    public SessionBranchRepository(HarnessDatabase database) => this._database = database;

    public async Task SaveAsync(
        string sessionId,
        SessionBranchInfo info,
        string payload,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await this._database.Db.Storageable(new SessionBranchEntity
        {
            Id = info.Id,
            SessionId = sessionId,
            Label = info.Label,
            Anchor = info.Anchor,
            MessageCount = info.MessageCount,
            Payload = payload,
            CreatedAt = info.CreatedAt.UtcDateTime,
        }).WhereColumns(row => row.Id).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task<string?> GetPayloadAsync(string sessionId, string branchId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SessionBranchEntity? row = await this._database.Db.Queryable<SessionBranchEntity>()
            .Where(row => row.Id == branchId && row.SessionId == sessionId)
            .FirstAsync()
            .ConfigureAwait(false);
        return row?.Payload;
    }

    public async Task<IReadOnlyList<SessionBranchInfo>> ListAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<SessionBranchEntity> rows = await this._database.Db.Queryable<SessionBranchEntity>()
            .Where(row => row.SessionId == sessionId)
            .OrderBy(row => row.CreatedAt)
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.Select(row => new SessionBranchInfo(
            row.Id,
            row.Label,
            row.Anchor,
            row.MessageCount,
            new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc), TimeSpan.Zero))).ToList();
    }

    public async Task DeleteAsync(string sessionId, string branchId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await this._database.Db.Deleteable<SessionBranchEntity>()
            .Where(row => row.Id == branchId && row.SessionId == sessionId)
            .ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task DeleteAllAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await this._database.Db.Deleteable<SessionBranchEntity>()
            .Where(row => row.SessionId == sessionId)
            .ExecuteCommandAsync().ConfigureAwait(false);
    }
}
