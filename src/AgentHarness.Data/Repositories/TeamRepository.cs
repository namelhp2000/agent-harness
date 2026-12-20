using SqlSugar;

namespace AgentHarness.Data;

/// <summary>团队定义与成员仓储：事务内替换成员，版本号做乐观并发。</summary>
public sealed class TeamRepository
{
    private readonly HarnessDatabase _database;

    public TeamRepository(HarnessDatabase database) => this._database = database;

    public async Task<(IReadOnlyList<AgentTeamEntity> Items, int Total)> ListAsync(
        string? query,
        bool? enabled,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        int safePage = Math.Max(1, page);
        int safeSize = Math.Clamp(pageSize, 1, 200);
        RefAsync<int> total = 0;
        List<AgentTeamEntity> items = await db.Queryable<AgentTeamEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(query), row =>
                row.Name.Contains(query!) || row.Id.Contains(query!) || (row.Description != null && row.Description.Contains(query!)))
            .WhereIF(enabled.HasValue, row => row.Enabled == enabled!.Value)
            .OrderBy(row => row.IsSystem, OrderByType.Desc)
            .OrderBy(row => row.UpdatedAt, OrderByType.Desc)
            .ToPageListAsync(safePage, safeSize, total)
            .ConfigureAwait(false);
        return (items, total);
    }

    public async Task<AgentTeamEntity?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<AgentTeamEntity>().Where(row => row.Id == id).FirstAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentTeamMemberEntity>> ListMembersAsync(string teamId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<AgentTeamMemberEntity>()
            .Where(row => row.TeamId == teamId)
            .OrderBy(row => row.SortOrder)
            .OrderBy(row => row.MemberId)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    /// <summary>查询引用了指定团队的成员（用于删除/停用前的悬空引用保护）。</summary>
    public async Task<IReadOnlyList<AgentTeamMemberEntity>> ListReferencingMembersAsync(
        string nestedTeamId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<AgentTeamMemberEntity>()
            .Where(row => row.NestedTeamId == nestedTeamId)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<Dictionary<string, int>> CountMembersAsync(IEnumerable<string> teamIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<string> ids = teamIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        using SqlSugarClient db = this._database.CreateIsolatedClient();
        List<TeamMemberCount> rows = await db.Queryable<AgentTeamMemberEntity>()
            .Where(row => ids.Contains(row.TeamId))
            .GroupBy(row => row.TeamId)
            .Select(row => new TeamMemberCount { TeamId = row.TeamId, Count = SqlFunc.AggregateCount(row.Id) })
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.ToDictionary(row => row.TeamId, row => row.Count, StringComparer.Ordinal);
    }

    public async Task CreateAsync(
        AgentTeamEntity team,
        IReadOnlyList<AgentTeamMemberEntity> members,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        try
        {
            db.Ado.BeginTran();
            await db.Insertable(team).ExecuteCommandAsync().ConfigureAwait(false);
            if (members.Count > 0)
            {
                await db.Insertable(members.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            db.Ado.CommitTran();
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }
    }

    /// <summary>按版本号更新；返回 false 表示版本冲突（调用方回 409）。</summary>
    public async Task<bool> UpdateAsync(
        AgentTeamEntity team,
        IReadOnlyList<AgentTeamMemberEntity> members,
        int expectedVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        try
        {
            db.Ado.BeginTran();
            int affected = await db.Updateable<AgentTeamEntity>()
                .SetColumns(row => new AgentTeamEntity
                {
                    Name = team.Name,
                    Description = team.Description,
                    Strategy = team.Strategy,
                    FailurePolicy = team.FailurePolicy,
                    MaxMembers = team.MaxMembers,
                    MaxConcurrency = team.MaxConcurrency,
                    MaxDepth = team.MaxDepth,
                    MaxTokens = team.MaxTokens,
                    MaxWallClockSeconds = team.MaxWallClockSeconds,
                    MaxHandoffs = team.MaxHandoffs,
                    MaxRounds = team.MaxRounds,
                    MaxRetries = team.MaxRetries,
                    SupervisorMemberId = team.SupervisorMemberId,
                    Enabled = team.Enabled,
                    UpdatedAt = DateTime.UtcNow,
                    Version = row.Version + 1,
                })
                .Where(row => row.Id == team.Id && row.Version == expectedVersion)
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
            if (affected == 0)
            {
                db.Ado.RollbackTran();
                return false;
            }

            await db.Deleteable<AgentTeamMemberEntity>().Where(row => row.TeamId == team.Id).ExecuteCommandAsync().ConfigureAwait(false);
            if (members.Count > 0)
            {
                await db.Insertable(members.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            db.Ado.CommitTran();
            return true;
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        try
        {
            db.Ado.BeginTran();
            await db.Deleteable<AgentTeamMemberEntity>().Where(row => row.TeamId == id).ExecuteCommandAsync().ConfigureAwait(false);
            int affected = await db.Deleteable<AgentTeamEntity>().Where(row => row.Id == id).ExecuteCommandAsync().ConfigureAwait(false);
            db.Ado.CommitTran();
            return affected > 0;
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }
    }

    public async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<AgentTeamEntity>().AnyAsync(row => row.Id == id).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentTeamEntity>> ListAllAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using SqlSugarClient db = this._database.CreateIsolatedClient();
        return await db.Queryable<AgentTeamEntity>().OrderBy(row => row.CreatedAt).ToListAsync().ConfigureAwait(false);
    }

    private sealed class TeamMemberCount
    {
        public string TeamId { get; set; } = string.Empty;

        public int Count { get; set; }
    }
}
