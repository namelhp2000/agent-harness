using SqlSugar;

namespace AgentHarness.Data;

/// <summary>用户仓储：账号、角色关联与安全戳。</summary>
public sealed class UserRepository
{
    private readonly HarnessDatabase _database;

    public UserRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<UserEntity>> GetAllAsync()
        => Db.Queryable<UserEntity>().OrderBy(user => user.CreatedAt).ToListAsync();

    public Task<UserEntity?> FindByIdAsync(string id)
        => Db.Queryable<UserEntity>().Where(user => user.Id == id).FirstAsync()!;

    public Task<UserEntity?> FindByUsernameAsync(string username)
        => Db.Queryable<UserEntity>().Where(user => user.Username == username).FirstAsync()!;

    public Task<bool> ExistsAsync(string username)
        => Db.Queryable<UserEntity>().AnyAsync(user => user.Username == username);

    public Task InsertAsync(UserEntity user) => Db.Insertable(user).ExecuteCommandAsync();

    public Task UpdateAsync(UserEntity user) => Db.Updateable(user).ExecuteCommandAsync();

    public async Task<List<string>> GetRoleIdsAsync(string userId)
        => (await Db.Queryable<UserRoleEntity>().Where(row => row.UserId == userId).ToListAsync())
            .Select(row => row.RoleId)
            .ToList();

    public Task<List<UserRoleEntity>> GetAllUserRolesAsync() => Db.Queryable<UserRoleEntity>().ToListAsync();

    /// <summary>用户的直接授权记录（allow / deny）。</summary>
    public Task<List<UserMenuEntity>> GetMenuGrantsAsync(string userId)
        => Db.Queryable<UserMenuEntity>().Where(row => row.UserId == userId).ToListAsync();

    public Task<List<UserMenuEntity>> GetAllUserMenusAsync() => Db.Queryable<UserMenuEntity>().ToListAsync();

    /// <summary>覆盖用户的直接授权；同一菜单码在 allow/deny 中同时出现时保留 deny。</summary>
    public Task SetMenuGrantsAsync(string userId, IReadOnlyList<string> allow, IReadOnlyList<string> deny)
        => this._database.InTransactionAsync(async () =>
        {
            await Db.Deleteable<UserMenuEntity>().Where(row => row.UserId == userId).ExecuteCommandAsync();
            var denySet = deny.ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<UserMenuEntity> rows = allow
                .Where(code => !denySet.Contains(code))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(code => new UserMenuEntity { UserId = userId, MenuCode = code, Effect = "allow" })
                .Concat(denySet.Select(code => new UserMenuEntity { UserId = userId, MenuCode = code, Effect = "deny" }))
                .ToList();
            if (rows.Count > 0)
            {
                await Db.Insertable(rows).ExecuteCommandAsync();
            }

            return rows.Count;
        });

    public Task SetRolesAsync(string userId, IReadOnlyList<string> roleIds)
        => this._database.InTransactionAsync(async () =>
        {
            await Db.Deleteable<UserRoleEntity>().Where(row => row.UserId == userId).ExecuteCommandAsync();
            List<UserRoleEntity> rows = roleIds
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(roleId => new UserRoleEntity { UserId = userId, RoleId = roleId })
                .ToList();
            if (rows.Count > 0)
            {
                await Db.Insertable(rows).ExecuteCommandAsync();
            }

            return rows.Count;
        });
}

/// <summary>角色仓储：角色与权限码关联。</summary>
public sealed class RoleRepository
{
    private readonly HarnessDatabase _database;

    public RoleRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<RoleEntity>> GetAllAsync()
        => Db.Queryable<RoleEntity>().OrderBy(role => role.CreatedAt).ToListAsync();

    public Task<RoleEntity?> FindByIdAsync(string id)
        => Db.Queryable<RoleEntity>().Where(role => role.Id == id).FirstAsync()!;

    public Task<RoleEntity?> FindByNameAsync(string name)
        => Db.Queryable<RoleEntity>().Where(role => role.Name == name).FirstAsync()!;

    public Task InsertAsync(RoleEntity role) => Db.Insertable(role).ExecuteCommandAsync();

    public Task UpdateAsync(RoleEntity role) => Db.Updateable(role).ExecuteCommandAsync();

    public Task DeleteAsync(string id) => Db.Deleteable<RoleEntity>().Where(role => role.Id == id).ExecuteCommandAsync();

    public async Task<List<string>> GetPermissionCodesAsync(string roleId)
        => (await Db.Queryable<RolePermissionEntity>().Where(row => row.RoleId == roleId).ToListAsync())
            .Select(row => row.PermissionCode)
            .ToList();

    public Task<List<RolePermissionEntity>> GetAllRolePermissionsAsync()
        => Db.Queryable<RolePermissionEntity>().ToListAsync();

    public Task SetPermissionsAsync(string roleId, IReadOnlyList<string> permissionCodes)
        => this._database.InTransactionAsync(async () =>
        {
            await Db.Deleteable<RolePermissionEntity>().Where(row => row.RoleId == roleId).ExecuteCommandAsync();
            List<RolePermissionEntity> rows = permissionCodes
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(code => new RolePermissionEntity { RoleId = roleId, PermissionCode = code })
                .ToList();
            if (rows.Count > 0)
            {
                await Db.Insertable(rows).ExecuteCommandAsync();
            }

            return rows.Count;
        });

    public async Task<int> CountUsersAsync(string roleId)
        => await Db.Queryable<UserRoleEntity>().Where(row => row.RoleId == roleId).CountAsync();

    /// <summary>读取角色的菜单/按钮码集合。</summary>
    public async Task<List<string>> GetMenuCodesAsync(string roleId)
        => (await Db.Queryable<RoleMenuEntity>().Where(row => row.RoleId == roleId).ToListAsync())
            .Select(row => row.MenuCode)
            .ToList();

    public Task<List<RoleMenuEntity>> GetAllRoleMenusAsync() => Db.Queryable<RoleMenuEntity>().ToListAsync();

    public Task SetMenuCodesAsync(string roleId, IReadOnlyList<string> menuCodes)
        => this._database.InTransactionAsync(async () =>
        {
            await Db.Deleteable<RoleMenuEntity>().Where(row => row.RoleId == roleId).ExecuteCommandAsync();
            await Db.Deleteable<RolePermissionEntity>().Where(row => row.RoleId == roleId).ExecuteCommandAsync();
            List<RoleMenuEntity> rows = menuCodes
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(code => new RoleMenuEntity { RoleId = roleId, MenuCode = code })
                .ToList();
            if (rows.Count > 0)
            {
                await Db.Insertable(rows).ExecuteCommandAsync();
            }

            // 兼容旧表：同时把页面/按钮码写入 ah_role_permissions，方便外部脚本继续读取。
            List<RolePermissionEntity> legacy = rows
                .Select(row => new RolePermissionEntity { RoleId = roleId, PermissionCode = row.MenuCode })
                .ToList();
            if (legacy.Count > 0)
            {
                await Db.Insertable(legacy).ExecuteCommandAsync();
            }

            return rows.Count;
        });

    public async Task DeleteRoleMenusAsync(string roleId)
    {
        await Db.Deleteable<RoleMenuEntity>().Where(row => row.RoleId == roleId).ExecuteCommandAsync();
        await Db.Deleteable<RolePermissionEntity>().Where(row => row.RoleId == roleId).ExecuteCommandAsync();
    }

    /// <summary>角色继承的父角色（多级继承在服务层做递归合并与环检测）。</summary>
    public async Task<List<string>> GetParentRoleIdsAsync(string roleId)
        => (await Db.Queryable<RoleParentEntity>().Where(row => row.RoleId == roleId).ToListAsync())
            .Select(row => row.ParentRoleId)
            .ToList();

    public Task<List<RoleParentEntity>> GetAllRoleParentsAsync() => Db.Queryable<RoleParentEntity>().ToListAsync();

    public Task SetParentRoleIdsAsync(string roleId, IReadOnlyList<string> parentRoleIds)
        => this._database.InTransactionAsync(async () =>
        {
            await Db.Deleteable<RoleParentEntity>().Where(row => row.RoleId == roleId).ExecuteCommandAsync();
            List<RoleParentEntity> rows = parentRoleIds
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(parentId => new RoleParentEntity { RoleId = roleId, ParentRoleId = parentId })
                .ToList();
            if (rows.Count > 0)
            {
                await Db.Insertable(rows).ExecuteCommandAsync();
            }

            return rows.Count;
        });

    public Task DeleteRoleParentsAsync(string roleId)
        => Db.Deleteable<RoleParentEntity>()
            .Where(row => row.RoleId == roleId || row.ParentRoleId == roleId)
            .ExecuteCommandAsync();
}

/// <summary>
/// 菜单仓储：数据库是菜单的权威来源，代码中的 MenuCatalog 只在启动时“补种”缺失的系统节点，
/// 不覆盖也不删除已有节点，因此菜单管理页面里的改名、排序、图标、显示/隐藏、启用/禁用都能保留。
/// </summary>
public sealed class MenuRepository
{
    private readonly HarnessDatabase _database;

    public MenuRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<MenuEntity>> GetAllAsync()
        => Db.Queryable<MenuEntity>().OrderBy(menu => menu.Sort).ToListAsync();

    public Task<MenuEntity?> FindAsync(string code)
        => Db.Queryable<MenuEntity>().Where(menu => menu.Code == code).FirstAsync()!;

    /// <summary>只补种缺失的系统节点（IsSystem=1），已存在的节点一个字段都不改。</summary>
    public async Task<int> SeedAsync(IReadOnlyList<MenuEntity> definitions)
    {
        HashSet<string> existing = (await this.GetAllAsync())
            .Select(item => item.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<MenuEntity> inserts = definitions
            .Where(item => !existing.Contains(item.Code))
            .Select(item =>
            {
                item.IsSystem = true;
                item.Enabled = true;
                item.Visible = true;
                item.UpdatedAt = DateTime.UtcNow;
                return item;
            })
            .ToList();

        if (inserts.Count > 0)
        {
            await Db.Insertable(inserts).ExecuteCommandAsync();
        }

        return inserts.Count;
    }

    public Task InsertAsync(MenuEntity menu) => Db.Insertable(menu).ExecuteCommandAsync();

    public Task UpdateAsync(MenuEntity menu) => Db.Updateable(menu).ExecuteCommandAsync();

    /// <summary>删除节点并清掉对应的角色/用户授权（调用方需先做引用检查）。</summary>
    public Task DeleteAsync(string code)
        => this._database.InTransactionAsync(async () =>
        {
            await Db.Deleteable<MenuEntity>().Where(menu => menu.Code == code).ExecuteCommandAsync();
            await Db.Deleteable<RoleMenuEntity>().Where(row => row.MenuCode == code).ExecuteCommandAsync();
            await Db.Deleteable<UserMenuEntity>().Where(row => row.MenuCode == code).ExecuteCommandAsync();
            return 1;
        });

    public Task<int> CountChildrenAsync(string code)
        => Db.Queryable<MenuEntity>().Where(menu => menu.ParentCode == code).CountAsync();

    public Task<int> CountRoleRefsAsync(string code)
        => Db.Queryable<RoleMenuEntity>().Where(row => row.MenuCode == code).CountAsync();

    public Task<int> CountUserRefsAsync(string code)
        => Db.Queryable<UserMenuEntity>().Where(row => row.MenuCode == code).CountAsync();
}

/// <summary>登录会话仓储：刷新令牌轮换、会话列表与“登出全部”的事实来源。</summary>
public sealed class AuthSessionRepository
{
    private readonly HarnessDatabase _database;

    public AuthSessionRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<AuthSessionEntity?> FindAsync(string id)
        => Db.Queryable<AuthSessionEntity>().Where(row => row.Id == id).FirstAsync()!;

    public Task<List<AuthSessionEntity>> ListByUserAsync(string userId)
        => Db.Queryable<AuthSessionEntity>()
            .Where(row => row.UserId == userId)
            .OrderBy(row => row.CreatedAt, OrderByType.Desc)
            .ToListAsync();

    public Task InsertAsync(AuthSessionEntity session) => Db.Insertable(session).ExecuteCommandAsync();

    public Task UpdateAsync(AuthSessionEntity session) => Db.Updateable(session).ExecuteCommandAsync();

    public async Task<bool> RevokeAsync(string id, DateTime at)
    {
        int affected = await Db.Updateable<AuthSessionEntity>()
            .SetColumns(row => new AuthSessionEntity { RevokedAt = at })
            .Where(row => row.Id == id && row.RevokedAt == null)
            .ExecuteCommandAsync();
        return affected > 0;
    }

    public Task<int> RevokeAllAsync(string userId, DateTime at)
        => Db.Updateable<AuthSessionEntity>()
            .SetColumns(row => new AuthSessionEntity { RevokedAt = at })
            .Where(row => row.UserId == userId && row.RevokedAt == null)
            .ExecuteCommandAsync();

    /// <summary>清理已过期且已撤销的会话，避免审计表无限增长。</summary>
    public Task<int> DeleteStaleAsync(DateTime before)
        => Db.Deleteable<AuthSessionEntity>()
            .Where(row => row.ExpiresAt < before && row.RevokedAt != null)
            .ExecuteCommandAsync();
}

/// <summary>认证与权限变更审计仓储。</summary>
public sealed class AuthAuditRepository
{
    private readonly HarnessDatabase _database;

    public AuthAuditRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task InsertAsync(AuthAuditEntity entry) => Db.Insertable(entry).ExecuteCommandAsync();

    public Task<List<AuthAuditEntity>> QueryAsync(
        string? category,
        string? userId,
        string? action,
        int limit)
    {
        ISugarQueryable<AuthAuditEntity> query = Db.Queryable<AuthAuditEntity>();
        if (!string.IsNullOrWhiteSpace(category))
        {
            query = query.Where(row => row.Category == category);
        }

        if (!string.IsNullOrWhiteSpace(userId))
        {
            query = query.Where(row => row.UserId == userId || row.ActorId == userId);
        }

        if (!string.IsNullOrWhiteSpace(action))
        {
            query = query.Where(row => row.Action.Contains(action));
        }

        return query
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync();
    }

    public Task<int> CountAsync() => Db.Queryable<AuthAuditEntity>().CountAsync();

    /// <summary>只保留最近若干条审计，避免 SQLite 文件无限增长。</summary>
    public Task<int> TrimAsync(int keep)
    {
        List<int> ids = Db.Queryable<AuthAuditEntity>()
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Take(Math.Clamp(keep, 100, 100_000))
            .Select(row => row.Id)
            .ToList();
        if (ids.Count == 0)
        {
            return Task.FromResult(0);
        }

        return Db.Deleteable<AuthAuditEntity>()
            .Where(row => !ids.Contains(row.Id))
            .ExecuteCommandAsync();
    }
}

/// <summary>密码历史仓储：只保存哈希，用于禁止复用最近若干次密码。</summary>
public sealed class PasswordHistoryRepository
{
    private readonly HarnessDatabase _database;

    public PasswordHistoryRepository(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task<List<PasswordHistoryEntity>> GetRecentAsync(string userId, int count)
        => Db.Queryable<PasswordHistoryEntity>()
            .Where(row => row.UserId == userId)
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Take(Math.Clamp(count, 1, 32))
            .ToListAsync();

    public Task InsertAsync(PasswordHistoryEntity entry) => Db.Insertable(entry).ExecuteCommandAsync();

    /// <summary>只保留最近 keep 条历史，旧的直接删除。</summary>
    public Task TrimAsync(string userId, int keep)
    {
        List<int> ids = Db.Queryable<PasswordHistoryEntity>()
            .Where(row => row.UserId == userId)
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Take(Math.Clamp(keep, 1, 64))
            .Select(row => row.Id)
            .ToList();
        if (ids.Count == 0)
        {
            return Task.FromResult(0);
        }

        return Db.Deleteable<PasswordHistoryEntity>()
            .Where(row => row.UserId == userId && !ids.Contains(row.Id))
            .ExecuteCommandAsync();
    }
}
