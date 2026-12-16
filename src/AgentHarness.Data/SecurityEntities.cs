using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// 本地账号。密码使用 PBKDF2-SHA256 加盐哈希，绝不明文存储；
/// SecurityStamp 在改密/重置时轮换，使旧 JWT 立即失效。
/// </summary>
[SugarTable("ah_users", "本地账号")]
[SugarIndex("ux_ah_users_username", nameof(Username), OrderByType.Asc, true)]
[SugarIndex("ix_ah_users_enabled", nameof(Enabled), OrderByType.Asc)]
public sealed class UserEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "用户 ID")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Username), Length = 64, DefaultValue = "''", ColumnDescription = "登录名（唯一）")]
    public string Username { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(DisplayName), Length = 128, DefaultValue = "''", ColumnDescription = "显示名")]
    public string DisplayName { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PasswordHash), Length = 512, DefaultValue = "''", ColumnDescription = "PBKDF2 密码哈希")]
    public string PasswordHash { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PasswordSalt), Length = 256, DefaultValue = "''", ColumnDescription = "密码盐")]
    public string PasswordSalt { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PasswordIterations), DefaultValue = "120000", ColumnDescription = "PBKDF2 迭代次数")]
    public int PasswordIterations { get; set; } = 120_000;

    /// <summary>首次登录或管理员重置密码后为 true，必须先改密才能访问业务 API。</summary>
    [SugarColumn(ColumnName = nameof(MustChangePassword), DefaultValue = "0", ColumnDescription = "是否强制下次登录改密")]
    public bool MustChangePassword { get; set; }

    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    [SugarColumn(ColumnName = nameof(SecurityStamp), Length = 64, DefaultValue = "''", ColumnDescription = "安全戳（改密轮换）")]
    public string SecurityStamp { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC，应用写入）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(LastLoginAt), IsNullable = true, ColumnDescription = "最近登录时间（UTC）")]
    public DateTime? LastLoginAt { get; set; }

    /// <summary>连续失败次数；登录成功后清零。与 LockoutUntil 一起实现持久化失败锁定。</summary>
    [SugarColumn(ColumnName = nameof(FailedCount), DefaultValue = "0", ColumnDescription = "连续登录失败次数")]
    public int FailedCount { get; set; }

    /// <summary>锁定截止时间；早于当前时间表示未锁定。</summary>
    [SugarColumn(ColumnName = nameof(LockoutUntil), IsNullable = true, ColumnDescription = "锁定截止时间（UTC）")]
    public DateTime? LockoutUntil { get; set; }

    /// <summary>最近一次改密时间，用于密码策略与账号安全审计。</summary>
    [SugarColumn(ColumnName = nameof(PasswordChangedAt), IsNullable = true, ColumnDescription = "最近改密时间（UTC）")]
    public DateTime? PasswordChangedAt { get; set; }
}

/// <summary>角色：权限的集合，内置 admin / operator / viewer 三个系统角色。</summary>
[SugarTable("ah_roles", "角色")]
[SugarIndex("ux_ah_roles_name", nameof(Name), OrderByType.Asc, true)]
[SugarIndex("ix_ah_roles_enabled", nameof(Enabled), OrderByType.Asc)]
public sealed class RoleEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "角色 ID")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Name), Length = 64, DefaultValue = "''", ColumnDescription = "角色名（唯一）")]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(DisplayName), Length = 128, DefaultValue = "''", ColumnDescription = "显示名")]
    public string DisplayName { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    [SugarColumn(ColumnName = nameof(IsBuiltin), DefaultValue = "0", ColumnDescription = "是否内置角色")]
    public bool IsBuiltin { get; set; }

    /// <summary>禁用后该角色的全部菜单/按钮授权都不再生效（内置 admin 角色禁止禁用）。</summary>
    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    /// <summary>数据范围：all（全部会话）/ self（仅本人创建的会话）。</summary>
    [SugarColumn(ColumnName = nameof(DataScope), Length = 16, DefaultValue = "'all'", ColumnDescription = "数据范围：all/self")]
    public string DataScope { get; set; } = "all";

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC，应用写入）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>用户-角色关联。</summary>
[SugarTable("ah_user_roles", "用户-角色关联")]
[SugarIndex("ux_ah_user_roles_user_role", nameof(UserId), OrderByType.Asc, nameof(RoleId), OrderByType.Asc, true)]
[SugarIndex("ix_ah_user_roles_role", nameof(RoleId), OrderByType.Asc)]
public sealed class UserRoleEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, ColumnDescription = "用户 ID")]
    public string UserId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(RoleId), Length = 64, ColumnDescription = "角色 ID")]
    public string RoleId { get; set; } = string.Empty;
}

/// <summary>角色-权限关联；权限码由代码中的目录定义，菜单与按钮共用同一套码。</summary>
[SugarTable("ah_role_permissions", "角色-权限关联")]
[SugarIndex("ux_ah_role_permissions_role_perm", nameof(RoleId), OrderByType.Asc, nameof(PermissionCode), OrderByType.Asc, true)]
[SugarIndex("ix_ah_role_permissions_perm", nameof(PermissionCode), OrderByType.Asc)]
public sealed class RolePermissionEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(RoleId), Length = 64, ColumnDescription = "角色 ID")]
    public string RoleId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PermissionCode), Length = 64, ColumnDescription = "权限码")]
    public string PermissionCode { get; set; } = string.Empty;
}

/// <summary>
/// 菜单表：目录 / 页面 / 按钮三级，启动时由代码中的 MenuCatalog 同步（Code 为稳定主键）。
/// 借鉴若依 sys_menu 的层级模型，但把“按钮权限”和“页面菜单”统一为一棵树。
/// </summary>
[SugarTable("ah_menus", "菜单与权限节点")]
[SugarIndex("ix_ah_menus_parent", nameof(ParentCode), OrderByType.Asc)]
[SugarIndex("ix_ah_menus_type", nameof(Type), OrderByType.Asc)]
public sealed class MenuEntity
{
    [SugarColumn(ColumnName = nameof(Code), Length = 64, IsPrimaryKey = true, ColumnDescription = "节点/权限码")]
    public string Code { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Name), Length = 128, DefaultValue = "''", ColumnDescription = "显示名")]
    public string Name { get; set; } = string.Empty;

    /// <summary>directory / page / button。</summary>
    [SugarColumn(ColumnName = nameof(Type), Length = 16, DefaultValue = "'button'", ColumnDescription = "节点类型：directory/page/button")]
    public string Type { get; set; } = "button";

    [SugarColumn(ColumnName = nameof(ParentCode), Length = 64, IsNullable = true, ColumnDescription = "父节点 Code")]
    public string? ParentCode { get; set; }

    [SugarColumn(ColumnName = nameof(Route), Length = 128, IsNullable = true, ColumnDescription = "前端路由")]
    public string? Route { get; set; }

    [SugarColumn(ColumnName = nameof(Component), Length = 64, IsNullable = true, ColumnDescription = "前端组件标识")]
    public string? Component { get; set; }

    [SugarColumn(ColumnName = nameof(Icon), Length = 64, IsNullable = true, ColumnDescription = "图标名")]
    public string? Icon { get; set; }

    [SugarColumn(ColumnName = nameof(Sort), DefaultValue = "0", ColumnDescription = "排序值")]
    public int Sort { get; set; }

    [SugarColumn(ColumnName = nameof(Description), Length = 512, IsNullable = true, ColumnDescription = "描述")]
    public string? Description { get; set; }

    /// <summary>是否在侧边栏/路由中显示；按钮节点忽略该字段。</summary>
    [SugarColumn(ColumnName = nameof(Visible), DefaultValue = "1", ColumnDescription = "是否可见")]
    public bool Visible { get; set; } = true;

    /// <summary>禁用后该节点及全部子孙不再参与授权、导航与路由（数据保留可随时恢复）。</summary>
    [SugarColumn(ColumnName = nameof(Enabled), DefaultValue = "1", ColumnDescription = "是否启用")]
    public bool Enabled { get; set; } = true;

    /// <summary>由代码目录 MenuCatalog 种入的系统节点：可编辑、可禁用/隐藏，但不允许删除。</summary>
    [SugarColumn(ColumnName = nameof(IsSystem), DefaultValue = "0", ColumnDescription = "是否系统内置")]
    public bool IsSystem { get; set; }

    /// <summary>种子来源：json（分层文件）或 code:完整类名；force 时只重置/删除 json 来源。</summary>
    [SugarColumn(ColumnName = nameof(SeedSource), Length = 192, IsNullable = true, ColumnDescription = "种子来源：json / code:类名")]
    public string? SeedSource { get; set; }

    [SugarColumn(ColumnName = nameof(UpdatedAt), ColumnDescription = "更新时间（UTC，应用写入）")]
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// 用户级直接授权（在角色之外追加/排除单个菜单或按钮）。
/// 优先级：deny &gt; allow &gt; 角色授权；冲突时 deny 生效，便于临时冻结某项能力。
/// </summary>
[SugarTable("ah_user_menus", "用户级菜单授权")]
[SugarIndex("ux_ah_user_menus_user_menu", nameof(UserId), OrderByType.Asc, nameof(MenuCode), OrderByType.Asc, true)]
[SugarIndex("ix_ah_user_menus_menu", nameof(MenuCode), OrderByType.Asc)]
public sealed class UserMenuEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, ColumnDescription = "用户 ID")]
    public string UserId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(MenuCode), Length = 64, ColumnDescription = "菜单/权限码")]
    public string MenuCode { get; set; } = string.Empty;

    /// <summary>allow / deny。</summary>
    [SugarColumn(ColumnName = nameof(Effect), Length = 8, DefaultValue = "'allow'", ColumnDescription = "allow/deny")]
    public string Effect { get; set; } = "allow";
}

/// <summary>角色-菜单关联：角色拥有的页面与按钮集合，是 RBAC 的授权事实来源。</summary>
[SugarTable("ah_role_menus", "角色-菜单关联")]
[SugarIndex("ux_ah_role_menus_role_menu", nameof(RoleId), OrderByType.Asc, nameof(MenuCode), OrderByType.Asc, true)]
[SugarIndex("ix_ah_role_menus_menu", nameof(MenuCode), OrderByType.Asc)]
public sealed class RoleMenuEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(RoleId), Length = 64, ColumnDescription = "角色 ID")]
    public string RoleId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(MenuCode), Length = 64, ColumnDescription = "菜单/权限码")]
    public string MenuCode { get; set; } = string.Empty;
}

/// <summary>
/// 角色继承：RoleId 继承 ParentRoleId 的菜单/按钮授权（可多级，递归合并启用角色）。
/// 借鉴 Casbin 的 role hierarchy（g 规则），但落在关系表里，便于审计与环检测。
/// </summary>
[SugarTable("ah_role_parents", "角色继承")]
[SugarIndex("ux_ah_role_parents_role_parent", nameof(RoleId), OrderByType.Asc, nameof(ParentRoleId), OrderByType.Asc, true)]
[SugarIndex("ix_ah_role_parents_parent", nameof(ParentRoleId), OrderByType.Asc)]
public sealed class RoleParentEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(RoleId), Length = 64, ColumnDescription = "子角色 ID")]
    public string RoleId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(ParentRoleId), Length = 64, ColumnDescription = "父角色 ID")]
    public string ParentRoleId { get; set; } = string.Empty;
}

/// <summary>
/// 认证会话：一次登录对应一行，JWT 的 sid 指向它。
/// 刷新令牌只保存 SHA-256 摘要，支持刷新轮换、会话列表与“登出全部”。
/// </summary>
[SugarTable("ah_auth_sessions", "认证会话")]
[SugarIndex("ux_ah_auth_sessions_refresh_hash", nameof(RefreshTokenHash), OrderByType.Asc, true)]
[SugarIndex("ix_ah_auth_sessions_user", nameof(UserId), OrderByType.Asc)]
[SugarIndex("ix_ah_auth_sessions_expires", nameof(ExpiresAt), OrderByType.Asc)]
[SugarIndex("ix_ah_auth_sessions_user_revoked", nameof(UserId), OrderByType.Asc, nameof(RevokedAt), OrderByType.Asc)]
public sealed class AuthSessionEntity
{
    [SugarColumn(ColumnName = nameof(Id), Length = 64, IsPrimaryKey = true, ColumnDescription = "会话 ID（JWT sid）")]
    public string Id { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, ColumnDescription = "用户 ID")]
    public string UserId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Username), Length = 64, DefaultValue = "''", ColumnDescription = "用户名快照")]
    public string Username { get; set; } = string.Empty;

    /// <summary>刷新令牌摘要（SHA-256 Base64），不保存明文。</summary>
    [SugarColumn(ColumnName = nameof(RefreshTokenHash), Length = 128, DefaultValue = "''", ColumnDescription = "刷新令牌 SHA-256 摘要")]
    public string RefreshTokenHash { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(LastSeenAt), ColumnDescription = "最近活跃时间（UTC）")]
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    /// <summary>刷新令牌过期时间；到期后必须重新登录。</summary>
    [SugarColumn(ColumnName = nameof(ExpiresAt), ColumnDescription = "刷新令牌过期时间（UTC）")]
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(RevokedAt), IsNullable = true, ColumnDescription = "撤销时间（UTC）")]
    public DateTime? RevokedAt { get; set; }

    [SugarColumn(ColumnName = nameof(Ip), Length = 64, IsNullable = true, ColumnDescription = "登录 IP")]
    public string? Ip { get; set; }

    [SugarColumn(ColumnName = nameof(UserAgent), Length = 256, IsNullable = true, ColumnDescription = "登录 User-Agent")]
    public string? UserAgent { get; set; }
}

/// <summary>
/// 安全审计：认证事件（登录/登出/刷新/改密/锁定）与权限变更（角色/菜单/授权）统一落库。
/// Category=auth|permission；Detail 保存人类可读摘要，便于系统维护页面直接展示。
/// </summary>
[SugarTable("ah_auth_audit", "安全审计与登录日志")]
[SugarIndex("ix_ah_auth_audit_at", nameof(At), OrderByType.Desc)]
[SugarIndex("ix_ah_auth_audit_category_at", nameof(Category), OrderByType.Asc, nameof(At), OrderByType.Desc)]
[SugarIndex("ix_ah_auth_audit_user", nameof(UserId), OrderByType.Asc)]
[SugarIndex("ix_ah_auth_audit_trace", nameof(TraceId), OrderByType.Asc)]
[SugarIndex("ix_ah_auth_audit_action", nameof(Action), OrderByType.Asc)]
public sealed class AuthAuditEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(At), ColumnDescription = "事件时间（UTC）")]
    public DateTime At { get; set; } = DateTime.UtcNow;

    [SugarColumn(ColumnName = nameof(Category), Length = 16, DefaultValue = "'auth'", ColumnDescription = "类别：auth/permission")]
    public string Category { get; set; } = "auth";

    [SugarColumn(ColumnName = nameof(Action), Length = 48, DefaultValue = "''", ColumnDescription = "事件动作，如 login.success")]
    public string Action { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Success), DefaultValue = "1", ColumnDescription = "是否成功")]
    public bool Success { get; set; } = true;

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, IsNullable = true, ColumnDescription = "目标用户 ID")]
    public string? UserId { get; set; }

    [SugarColumn(ColumnName = nameof(Username), Length = 64, IsNullable = true, ColumnDescription = "目标用户名")]
    public string? Username { get; set; }

    [SugarColumn(ColumnName = nameof(ActorId), Length = 64, IsNullable = true, ColumnDescription = "操作者用户 ID")]
    public string? ActorId { get; set; }

    [SugarColumn(ColumnName = nameof(ActorName), Length = 64, IsNullable = true, ColumnDescription = "操作者用户名")]
    public string? ActorName { get; set; }

    [SugarColumn(ColumnName = nameof(TargetType), Length = 32, IsNullable = true, ColumnDescription = "目标类型：user/role/menu/session")]
    public string? TargetType { get; set; }

    [SugarColumn(ColumnName = nameof(TargetId), Length = 64, IsNullable = true, ColumnDescription = "目标 ID")]
    public string? TargetId { get; set; }

    [SugarColumn(ColumnName = nameof(Detail), Length = 512, IsNullable = true, ColumnDescription = "人类可读摘要")]
    public string? Detail { get; set; }

    /// <summary>失败原因（登录失败/锁定/禁用/刷新失败/改密失败等），成功时可为空。</summary>
    [SugarColumn(ColumnName = nameof(Reason), Length = 512, IsNullable = true, ColumnDescription = "失败原因")]
    public string? Reason { get; set; }

    [SugarColumn(ColumnName = nameof(Ip), Length = 64, IsNullable = true, ColumnDescription = "客户端 IP")]
    public string? Ip { get; set; }

    /// <summary>请求 User-Agent，用于识别异常登录设备。</summary>
    [SugarColumn(ColumnName = nameof(UserAgent), Length = 512, IsNullable = true, ColumnDescription = "客户端 User-Agent")]
    public string? UserAgent { get; set; }

    /// <summary>与异常/操作日志关联的 TraceId。</summary>
    [SugarColumn(ColumnName = nameof(TraceId), Length = 64, IsNullable = true, ColumnDescription = "关联 TraceId")]
    public string? TraceId { get; set; }
}

/// <summary>
/// 密码历史：保存最近若干次密码哈希，改密/重置时禁止复用。
/// 与 ASP.NET Core Identity 的 PasswordHistory 类似，只存哈希不存明文。
/// </summary>
[SugarTable("ah_password_history", "密码历史")]
[SugarIndex("ix_ah_password_history_user_created", nameof(UserId), OrderByType.Asc, nameof(CreatedAt), OrderByType.Desc)]
public sealed class PasswordHistoryEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, ColumnDescription = "用户 ID")]
    public string UserId { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PasswordHash), Length = 512, DefaultValue = "''", ColumnDescription = "历史密码哈希")]
    public string PasswordHash { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PasswordSalt), Length = 256, DefaultValue = "''", ColumnDescription = "历史密码盐")]
    public string PasswordSalt { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(PasswordIterations), DefaultValue = "120000", ColumnDescription = "PBKDF2 迭代次数")]
    public int PasswordIterations { get; set; } = 120_000;

    [SugarColumn(ColumnName = nameof(CreatedAt), ColumnDescription = "创建时间（UTC）")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
