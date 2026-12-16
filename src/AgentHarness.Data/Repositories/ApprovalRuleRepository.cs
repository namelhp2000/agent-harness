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

    public async Task AddAsync(string? tool, string? category, bool allow)
    {
        string decision = allow ? "allow" : "deny";
        bool exists = await this._database.Db.Queryable<ApprovalRuleEntity>().AnyAsync(x =>
            x.ToolPattern == tool && x.Category == category && x.Decision == decision).ConfigureAwait(false);
        if (exists)
        {
            return;
        }

        await this._database.Db.Insertable(new ApprovalRuleEntity
        {
            ToolPattern = tool,
            Category = category,
            Decision = decision,
            CreatedAt = DateTime.UtcNow,
        }).ExecuteCommandAsync().ConfigureAwait(false);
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
                CreatedAt = DateTime.UtcNow,
            }).ToList();

            if (rows.Count > 0)
            {
                await this._database.Db.Insertable(rows).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return rows.Count;
        });

    public static ApprovalRule ToRule(ApprovalRuleEntity entity)
        => new(entity.ToolPattern, entity.Category,
            !string.Equals(entity.Decision, "deny", StringComparison.OrdinalIgnoreCase));
}
