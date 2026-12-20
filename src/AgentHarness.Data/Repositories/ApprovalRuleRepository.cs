using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Data;

/// <summary>审批规则仓储：把“总是允许/总是拒绝”从文件迁移到数据库。</summary>
public sealed class ApprovalRuleRepository
{
    private readonly HarnessDatabase _database;

    public ApprovalRuleRepository(HarnessDatabase database) => this._database = database;

    public Task<List<ApprovalRuleEntity>> GetAllAsync()
        => this._database.Db.Queryable<ApprovalRuleEntity>().OrderBy(x => x.Id).ToListAsync();

    public Task<int> CountAsync() => this._database.Db.Queryable<ApprovalRuleEntity>().CountAsync();

    public async Task<ApprovalRuleEntity?> GetByIdAsync(long id)
        => id <= 0
            ? null
            : await this._database.Db.Queryable<ApprovalRuleEntity>()
                .Where(row => row.Id == id)
                .FirstAsync()
                .ConfigureAwait(false);

    public async Task<long> AddAsync(
        string? tool,
        string? category,
        bool allow,
        string? scopeKind = null,
        string? scopeId = null,
        DateTimeOffset? expiresAt = null,
        string? createdBy = null)
    {
        string decision = allow ? "allow" : "deny";
        string scope = ApprovalScopes.Normalize(scopeKind);
        string? normalizedScopeId = scope == ApprovalScopes.Global ? null : scopeId;
        List<ApprovalRuleEntity> existing = await this._database.Db.Queryable<ApprovalRuleEntity>()
            .Where(x => x.ToolPattern == tool && x.Category == category && x.Decision == decision &&
                        (x.ScopeKind == null ? ApprovalScopes.Global : x.ScopeKind) == scope &&
                        x.ScopeId == normalizedScopeId)
            .ToListAsync().ConfigureAwait(false);
        if (existing.Count > 0)
        {
            return existing[0].Id;
        }

        var entity = new ApprovalRuleEntity
        {
            ToolPattern = tool,
            Category = category,
            Decision = decision,
            ScopeKind = scope,
            ScopeId = normalizedScopeId,
            ExpiresAt = expiresAt?.UtcDateTime,
            CreatedBy = createdBy,
            CreatedAt = DateTime.UtcNow,
        };
        entity.Id = await this._database.Db.Insertable(entity).ExecuteReturnIdentityAsync().ConfigureAwait(false);
        return entity.Id;
    }

    public async Task<bool> RemoveByIdAsync(long id)
    {
        if (id <= 0)
        {
            return false;
        }

        return await this._database.Db.Deleteable<ApprovalRuleEntity>()
            .Where(row => row.Id == id)
            .ExecuteCommandAsync().ConfigureAwait(false) > 0;
    }

    public async Task<bool> RemoveAsync(string? tool, string? category, bool? allow)
    {
        List<ApprovalRuleEntity> rows = await this.GetAllAsync().ConfigureAwait(false);
        List<int> ids = rows
            .Where(row => string.Equals(row.ToolPattern, tool, StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(row.Category, category, StringComparison.OrdinalIgnoreCase) &&
                          (allow is null || string.Equals(row.Decision, allow.Value ? "allow" : "deny", StringComparison.OrdinalIgnoreCase)))
            .Select(row => row.Id)
            .ToList();

        if (ids.Count == 0)
        {
            return false;
        }

        await this._database.Db.Deleteable<ApprovalRuleEntity>().In(ids).ExecuteCommandAsync().ConfigureAwait(false);
        return true;
    }

    public Task ReplaceAllAsync(IReadOnlyList<ApprovalRule> rules)
        => this._database.InTransactionAsync(async () =>
        {
            await this._database.Db.Deleteable<ApprovalRuleEntity>().ExecuteCommandAsync().ConfigureAwait(false);
            List<ApprovalRuleEntity> rows = rules.Select(rule => new ApprovalRuleEntity
            {
                ToolPattern = rule.ToolPattern,
                Category = rule.Category,
                Decision = rule.Allow ? "allow" : "deny",
                ScopeKind = rule.EffectiveScope,
                ScopeId = rule.EffectiveScope == ApprovalScopes.Global ? null : rule.ScopeId,
                ExpiresAt = rule.ExpiresAt?.UtcDateTime,
                CreatedBy = rule.CreatedBy,
                CreatedAt = DateTime.UtcNow,
            }).ToList();

            if (rows.Count > 0)
            {
                await this._database.Db.Insertable(rows).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return rows.Count;
        });

    public static ApprovalRule ToRule(ApprovalRuleEntity entity)
        => new(
            entity.ToolPattern,
            entity.Category,
            !string.Equals(entity.Decision, "deny", StringComparison.OrdinalIgnoreCase),
            entity.ScopeKind,
            entity.ScopeId,
            entity.ExpiresAt is { } expiresAt ? new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc), TimeSpan.Zero) : null,
            entity.CreatedBy,
            entity.Id);
}
