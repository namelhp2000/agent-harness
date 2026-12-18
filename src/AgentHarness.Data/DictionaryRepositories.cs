using SqlSugar;

namespace AgentHarness.Data;

/// <summary>字典类型/字典项仓储：管理端分页查询与运行期快照读取共用。</summary>
public sealed class DictionaryRepository
{
    private readonly HarnessDatabase _database;

    public DictionaryRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<DictTypeEntity>> ListTypesAsync()
        => this.Db.Queryable<DictTypeEntity>()
            .OrderBy(x => x.Sort)
            .OrderBy(x => x.Code)
            .ToListAsync();

    public Task<List<DictTypeEntity>> ListTypesPageAsync(string? keyword, int page, int pageSize)
        => this.Db.Queryable<DictTypeEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(keyword),
                x => x.Code.Contains(keyword!) || x.Name.Contains(keyword!))
            .OrderBy(x => x.Sort)
            .OrderBy(x => x.Code)
            .Skip((Math.Max(page, 1) - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

    public Task<int> CountTypesAsync(string? keyword)
        => this.Db.Queryable<DictTypeEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(keyword),
                x => x.Code.Contains(keyword!) || x.Name.Contains(keyword!))
            .CountAsync();

    public Task<DictTypeEntity?> FindTypeAsync(string code)
        => this.Db.Queryable<DictTypeEntity>().Where(x => x.Code == code).FirstAsync()!;

    public Task<bool> TypeExistsAsync(string code)
        => this.Db.Queryable<DictTypeEntity>().AnyAsync(x => x.Code == code);

    public async Task InsertTypeAsync(DictTypeEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateTypeAsync(DictTypeEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    /// <summary>删除类型及其全部字典项。返回删除的项数。</summary>
    public Task<int> DeleteTypeAsync(string code)
        => this._database.InTransactionAsync(async () =>
        {
            int items = await this.Db.Deleteable<DictItemEntity>()
                .Where(x => x.TypeCode == code)
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
            await this.Db.Deleteable<DictTypeEntity>()
                .Where(x => x.Code == code)
                .ExecuteCommandAsync()
                .ConfigureAwait(false);
            return items;
        });

    public Task<List<DictItemEntity>> ListItemsPageAsync(
        string? typeCode,
        string? keyword,
        int page,
        int pageSize)
        => this.Db.Queryable<DictItemEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(typeCode), x => x.TypeCode == typeCode)
            .WhereIF(!string.IsNullOrWhiteSpace(keyword),
                x => x.Value.Contains(keyword!) || x.Label.Contains(keyword!))
            .OrderBy(x => x.TypeCode)
            .OrderBy(x => x.Sort)
            .OrderBy(x => x.Value)
            .Skip((Math.Max(page, 1) - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

    public Task<int> CountItemsAsync(string? typeCode, string? keyword)
        => this.Db.Queryable<DictItemEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(typeCode), x => x.TypeCode == typeCode)
            .WhereIF(!string.IsNullOrWhiteSpace(keyword),
                x => x.Value.Contains(keyword!) || x.Label.Contains(keyword!))
            .CountAsync();

    public Task<List<DictItemEntity>> ListAllItemsAsync(bool includeDisabled)
        => this.Db.Queryable<DictItemEntity>()
            .WhereIF(!includeDisabled, x => x.Enabled)
            .OrderBy(x => x.TypeCode)
            .OrderBy(x => x.Sort)
            .OrderBy(x => x.Value)
            .ToListAsync();

    public Task<List<DictItemEntity>> ListItemsByTypeAsync(string typeCode, bool includeDisabled)
        => this.Db.Queryable<DictItemEntity>()
            .Where(x => x.TypeCode == typeCode)
            .WhereIF(!includeDisabled, x => x.Enabled)
            .OrderBy(x => x.Sort)
            .OrderBy(x => x.Value)
            .ToListAsync();

    public Task<DictItemEntity?> FindItemAsync(int id)
        => this.Db.Queryable<DictItemEntity>().Where(x => x.Id == id).FirstAsync()!;

    public Task<bool> ItemValueExistsAsync(string typeCode, string value, int? excludeId = null)
        => this.Db.Queryable<DictItemEntity>()
            .Where(x => x.TypeCode == typeCode && x.Value == value)
            .WhereIF(excludeId is not null, x => x.Id != excludeId!.Value)
            .AnyAsync();

    public async Task InsertItemAsync(DictItemEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        entity.Id = await this.Db.Insertable(entity).ExecuteReturnIdentityAsync().ConfigureAwait(false);
    }

    public async Task UpdateItemAsync(DictItemEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteItemAsync(int id)
        => this.Db.Deleteable<DictItemEntity>().Where(x => x.Id == id).ExecuteCommandAsync();

    /// <summary>按类型统计字典项数量，供类型列表展示。</summary>
    public async Task<Dictionary<string, int>> CountItemsByTypeAsync()
    {
        List<DictItemEntity> items = await this.Db.Queryable<DictItemEntity>()
            .Select(x => new DictItemEntity { TypeCode = x.TypeCode })
            .ToListAsync()
            .ConfigureAwait(false);
        return items
            .GroupBy(x => x.TypeCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>系统参数仓储：按分组/关键字分页，运行期整表快照读取。</summary>
public sealed class SystemParameterRepository
{
    private readonly HarnessDatabase _database;

    public SystemParameterRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<SystemParameterEntity>> ListAllAsync()
        => this.Db.Queryable<SystemParameterEntity>()
            .OrderBy(x => x.GroupName)
            .OrderBy(x => x.Key)
            .ToListAsync();

    public Task<List<SystemParameterEntity>> ListPageAsync(string? group, string? keyword, int page, int pageSize)
        => this.Db.Queryable<SystemParameterEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(group), x => x.GroupName == group)
            .WhereIF(!string.IsNullOrWhiteSpace(keyword),
                x => x.Key.Contains(keyword!) || x.Name.Contains(keyword!) || x.Description!.Contains(keyword!))
            .OrderBy(x => x.GroupName)
            .OrderBy(x => x.Key)
            .Skip((Math.Max(page, 1) - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

    public Task<int> CountAsync(string? group, string? keyword)
        => this.Db.Queryable<SystemParameterEntity>()
            .WhereIF(!string.IsNullOrWhiteSpace(group), x => x.GroupName == group)
            .WhereIF(!string.IsNullOrWhiteSpace(keyword),
                x => x.Key.Contains(keyword!) || x.Name.Contains(keyword!) || x.Description!.Contains(keyword!))
            .CountAsync();

    public Task<List<string>> ListGroupsAsync()
        => this.Db.Queryable<SystemParameterEntity>()
            .Select(x => x.GroupName)
            .Distinct()
            .ToListAsync();

    public Task<SystemParameterEntity?> FindAsync(string key)
        => this.Db.Queryable<SystemParameterEntity>().Where(x => x.Key == key).FirstAsync()!;

    public Task<bool> ExistsAsync(string key)
        => this.Db.Queryable<SystemParameterEntity>().AnyAsync(x => x.Key == key);

    public async Task InsertAsync(SystemParameterEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public async Task UpdateAsync(SystemParameterEntity entity)
    {
        entity.UpdatedAt = DateTime.UtcNow;
        await this.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
    }

    public Task<int> DeleteAsync(string key)
        => this.Db.Deleteable<SystemParameterEntity>().Where(x => x.Key == key).ExecuteCommandAsync();
}
