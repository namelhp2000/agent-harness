using AgentHarness.Core.Agent;

namespace AgentHarness.Data;

/// <summary>后台子智能体任务持久化（状态、结果、错误与时间戳）。</summary>
public sealed class BackgroundTaskRepository : IBackgroundTaskStore
{
    private readonly HarnessDatabase _database;

    public BackgroundTaskRepository(HarnessDatabase database) => this._database = database;

    public async Task<IReadOnlyList<BackgroundTaskInfo>> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<BackgroundTaskEntity> rows = await this._database.Db.Queryable<BackgroundTaskEntity>()
            .OrderBy(row => row.CreatedAt)
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.Select(ToInfo).ToList();
    }

    public async Task SaveAsync(BackgroundTaskInfo info, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await this._database.Db.Storageable(new BackgroundTaskEntity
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
            UpdatedAt = DateTime.UtcNow,
        }).WhereColumns(row => row.Id).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await this._database.Db.Deleteable<BackgroundTaskEntity>()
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
        };
}
