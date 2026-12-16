using SqlSugar;

namespace AgentHarness.Data;

/// <summary>智能体配置仓储。</summary>
public sealed class AgentConfigRepository
{
    private readonly HarnessDatabase _database;

    public AgentConfigRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<AgentConfigEntity>> GetAllAsync()
        => this.Db.Queryable<AgentConfigEntity>()
            .OrderBy(x => x.IsDefault, OrderByType.Desc)
            .OrderBy(x => x.Id)
            .ToListAsync();

    public Task<AgentConfigEntity?> FindAsync(string id)
        => this.Db.Queryable<AgentConfigEntity>().Where(x => x.Id == id).FirstAsync()!;

    public Task<bool> ExistsAsync(string id)
        => this.Db.Queryable<AgentConfigEntity>().AnyAsync(x => x.Id == id);

    public Task<int> CountAsync() => this.Db.Queryable<AgentConfigEntity>().CountAsync();

    public async Task InsertAsync(AgentConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateAsync(AgentConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteAsync(string id)
        => this.Db.Deleteable<AgentConfigEntity>().Where(x => x.Id == id).ExecuteCommandAsync();

    /// <summary>首次 seed：在事务里整体替换，避免半套配置。</summary>
    public Task ReplaceAllAsync(IReadOnlyList<AgentConfigEntity> entities)
        => this._database.InTransactionAsync(async () =>
        {
            await this.Db.Deleteable<AgentConfigEntity>().ExecuteCommandAsync().ConfigureAwait(false);
            if (entities.Count > 0)
            {
                await this.Db.Insertable(entities.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return entities.Count;
        });

    public async Task SetDefaultAsync(string id)
    {
        await this._database.InTransactionAsync(async () =>
        {
            await this.Db.Updateable<AgentConfigEntity>()
                .SetColumns(x => x.IsDefault == false)
                .Where(x => x.IsDefault)
                .ExecuteCommandAsync().ConfigureAwait(false);
            await this.Db.Updateable<AgentConfigEntity>()
                .SetColumns(x => x.IsDefault == true)
                .Where(x => x.Id == id)
                .ExecuteCommandAsync().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }
}

/// <summary>工具配置仓储（模块 + 工具名覆盖）。</summary>
public sealed class ToolConfigRepository
{
    private readonly HarnessDatabase _database;

    public ToolConfigRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<ToolConfigEntity>> GetAllAsync()
        => this.Db.Queryable<ToolConfigEntity>().OrderBy(x => x.Kind).OrderBy(x => x.Name).ToListAsync();

    public Task<ToolConfigEntity?> FindAsync(string name)
        => this.Db.Queryable<ToolConfigEntity>().Where(x => x.Name == name).FirstAsync()!;

    public Task<bool> ExistsAsync(string name)
        => this.Db.Queryable<ToolConfigEntity>().AnyAsync(x => x.Name == name);

    public Task<int> CountAsync() => this.Db.Queryable<ToolConfigEntity>().CountAsync();

    public async Task InsertAsync(ToolConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateAsync(ToolConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteAsync(string name)
        => this.Db.Deleteable<ToolConfigEntity>().Where(x => x.Name == name).ExecuteCommandAsync();

    public Task ReplaceAllAsync(IReadOnlyList<ToolConfigEntity> entities)
        => this._database.InTransactionAsync(async () =>
        {
            await this.Db.Deleteable<ToolConfigEntity>().ExecuteCommandAsync().ConfigureAwait(false);
            if (entities.Count > 0)
            {
                await this.Db.Insertable(entities.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return entities.Count;
        });
}

/// <summary>MCP 服务器配置仓储。</summary>
public sealed class McpServerConfigRepository
{
    private readonly HarnessDatabase _database;

    public McpServerConfigRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<McpServerConfigEntity>> GetAllAsync()
        => this.Db.Queryable<McpServerConfigEntity>().OrderBy(x => x.Name).ToListAsync();

    public Task<McpServerConfigEntity?> FindAsync(string name)
        => this.Db.Queryable<McpServerConfigEntity>().Where(x => x.Name == name).FirstAsync()!;

    public Task<bool> ExistsAsync(string name)
        => this.Db.Queryable<McpServerConfigEntity>().AnyAsync(x => x.Name == name);

    public Task<int> CountAsync() => this.Db.Queryable<McpServerConfigEntity>().CountAsync();

    public async Task InsertAsync(McpServerConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateAsync(McpServerConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteAsync(string name)
        => this.Db.Deleteable<McpServerConfigEntity>().Where(x => x.Name == name).ExecuteCommandAsync();

    public Task ReplaceAllAsync(IReadOnlyList<McpServerConfigEntity> entities)
        => this._database.InTransactionAsync(async () =>
        {
            await this.Db.Deleteable<McpServerConfigEntity>().ExecuteCommandAsync().ConfigureAwait(false);
            if (entities.Count > 0)
            {
                await this.Db.Insertable(entities.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return entities.Count;
        });
}

/// <summary>模型配置仓储（模型档案 CRUD 与默认切换）。</summary>
public sealed class ModelConfigRepository
{
    private readonly HarnessDatabase _database;

    public ModelConfigRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<ModelConfigEntity>> GetAllAsync()
        => this.Db.Queryable<ModelConfigEntity>()
            .OrderBy(x => x.IsDefault, OrderByType.Desc)
            .OrderBy(x => x.Name)
            .ToListAsync();

    public Task<ModelConfigEntity?> FindAsync(string name)
        => this.Db.Queryable<ModelConfigEntity>().Where(x => x.Name == name).FirstAsync()!;

    public Task<bool> ExistsAsync(string name)
        => this.Db.Queryable<ModelConfigEntity>().AnyAsync(x => x.Name == name);

    public Task<int> CountAsync() => this.Db.Queryable<ModelConfigEntity>().CountAsync();

    public async Task InsertAsync(ModelConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateAsync(ModelConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteAsync(string name)
        => this.Db.Deleteable<ModelConfigEntity>().Where(x => x.Name == name).ExecuteCommandAsync();

    public Task ReplaceAllAsync(IReadOnlyList<ModelConfigEntity> entities)
        => this._database.InTransactionAsync(async () =>
        {
            await this.Db.Deleteable<ModelConfigEntity>().ExecuteCommandAsync().ConfigureAwait(false);
            if (entities.Count > 0)
            {
                await this.Db.Insertable(entities.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return entities.Count;
        });

    public async Task SetDefaultAsync(string name)
    {
        await this._database.InTransactionAsync(async () =>
        {
            await this.Db.Updateable<ModelConfigEntity>()
                .SetColumns(x => x.IsDefault == false)
                .Where(x => x.IsDefault)
                .ExecuteCommandAsync().ConfigureAwait(false);
            await this.Db.Updateable<ModelConfigEntity>()
                .SetColumns(x => x.IsDefault == true)
                .Where(x => x.Name == name)
                .ExecuteCommandAsync().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }
}

/// <summary>技能配置仓储（目录来源 + 内联技能）。</summary>
public sealed class SkillConfigRepository
{
    private readonly HarnessDatabase _database;

    public SkillConfigRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<SkillConfigEntity>> GetAllAsync()
        => this.Db.Queryable<SkillConfigEntity>().OrderBy(x => x.Kind).OrderBy(x => x.Name).ToListAsync();

    public Task<SkillConfigEntity?> FindAsync(string name)
        => this.Db.Queryable<SkillConfigEntity>().Where(x => x.Name == name).FirstAsync()!;

    public Task<bool> ExistsAsync(string name)
        => this.Db.Queryable<SkillConfigEntity>().AnyAsync(x => x.Name == name);

    public Task<int> CountAsync() => this.Db.Queryable<SkillConfigEntity>().CountAsync();

    public async Task InsertAsync(SkillConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateAsync(SkillConfigEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteAsync(string name)
        => this.Db.Deleteable<SkillConfigEntity>().Where(x => x.Name == name).ExecuteCommandAsync();

    public Task ReplaceAllAsync(IReadOnlyList<SkillConfigEntity> entities)
        => this._database.InTransactionAsync(async () =>
        {
            await this.Db.Deleteable<SkillConfigEntity>().ExecuteCommandAsync().ConfigureAwait(false);
            if (entities.Count > 0)
            {
                await this.Db.Insertable(entities.ToList()).ExecuteCommandAsync().ConfigureAwait(false);
            }

            return entities.Count;
        });
}
