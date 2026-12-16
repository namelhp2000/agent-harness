using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentHarness.Data;
using AgentHarness.Hosting.Logging;

namespace AgentHarness.Hosting.Security;

/// <summary>认证后的调用者视图：用户资料 + 有效权限码 + 后端下发的菜单树。</summary>
public sealed record AuthUserInfo(
    string Id,
    string Username,
    string DisplayName,
    bool Enabled,
    bool MustChangePassword,
    IReadOnlyList<string> RoleIds,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Menus,
    IReadOnlyList<MenuNode> MenuTree,
    DateTime? LastLoginAt)
{
    /// <summary>数据范围：all 可访问全部会话，self 仅本人创建的会话。</summary>
    public string DataScope { get; init; } = "all";

    public bool LockedOut { get; init; }

    public DateTime? LockoutUntil { get; init; }

    public int FailedCount { get; init; }
}

public sealed record AuthPrincipal(AuthUserInfo User, JwtClaims Claims, bool IsAutomation);

public sealed record AuthLoginResult(
    bool Ok,
    string? Error,
    int StatusCode,
    int? RetryAfterSeconds,
    string? Token,
    DateTimeOffset? ExpiresAt,
    AuthUserInfo? User)
{
    /// <summary>刷新令牌（仅登录/刷新/改密成功时返回；服务端只保存其 SHA-256 摘要）。</summary>
    public string? RefreshToken { get; init; }
}

/// <summary>会话列表条目：用于“登录设备/会话”面板。</summary>
public sealed record AuthSessionInfo(
    string Id,
    string Ip,
    string UserAgent,
    DateTime CreatedAt,
    DateTime LastSeenAt,
    DateTime ExpiresAt,
    bool Current);

/// <summary>角色权限预览：授予的菜单/按钮码、数量与树。</summary>
public sealed record RolePreview(
    string Id,
    string Name,
    string DisplayName,
    bool Enabled,
    IReadOnlyList<string> Codes,
    int PageCount,
    int ButtonCount,
    IReadOnlyList<MenuNode> Tree)
{
    public IReadOnlyList<string> DirectCodes { get; init; } = [];

    public IReadOnlyList<string> ParentRoleIds { get; init; } = [];

    public string DataScope { get; init; } = "all";
}

/// <summary>角色预览结果。</summary>
public sealed record RolePreviewResult(bool Ok, string? Error, int StatusCode, RolePreview? Preview);

/// <summary>菜单新增/编辑请求；null 字段表示“保持原值”，空字符串表示“清空”。</summary>
public sealed record MenuUpsertRequest(
    string? Code,
    string? Name,
    string? Type,
    string? ParentCode,
    string? Route,
    string? Component,
    string? Icon,
    int? Sort,
    string? Description,
    bool? Visible,
    bool? Enabled);

/// <summary>操作者信息，用于权限变更审计。</summary>
public sealed record AuthActor(string? Id, string? Name)
{
    public static readonly AuthActor Unknown = new(null, null);
}

public sealed record MenuMutationResult(bool Ok, string? Error, int StatusCode, MenuEntity? Menu);

public sealed record UserMutationResult(
    bool Ok,
    string? Error,
    int StatusCode,
    AuthUserInfo? User,
    string? TemporaryPassword);

/// <summary>用户级直接授权的读取/写入结果。</summary>
public sealed record UserGrantResult(
    bool Ok,
    string? Error,
    int StatusCode,
    IReadOnlyList<string> Allow,
    IReadOnlyList<string> Deny);

/// <summary>
/// 账号、角色与权限服务。设计参考 ASP.NET Core Identity 的“哈希 + 安全戳”与
/// vue-element-admin 的“权限码驱动菜单/按钮”模式，但保持零额外 NuGet 依赖。
/// </summary>
public sealed class AuthService
{
    private const int MaxFailures = 5;
    private const int LockoutMinutes = 15;
    private const int PasswordHistoryDepth = 3;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(14);

    private readonly HarnessDatabase? _database;
    private readonly UserRepository? _users;
    private readonly RoleRepository? _roles;
    private readonly MenuRepository? _menus;
    private readonly AuthSessionRepository? _sessions;
    private readonly AuthAuditRepository? _audits;
    private readonly PasswordHistoryRepository? _passwords;
    private readonly Action<string>? _log;
    private readonly string _repoRoot;
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);
    private readonly int _tokenHours;
    private readonly bool _seedSecurity;
    private int _auditSinceTrim;

    public AuthService(
        HarnessDatabase? database,
        string repoRoot,
        Action<string>? log = null,
        string? jwtSecret = null,
        bool seedSecurity = true)
    {
        this._database = database;
        this._repoRoot = repoRoot;
        this._log = log;
        this._seedSecurity = seedSecurity;
        this._users = database is null ? null : new UserRepository(database);
        this._roles = database is null ? null : new RoleRepository(database);
        this._menus = database is null ? null : new MenuRepository(database);
        this._sessions = database is null ? null : new AuthSessionRepository(database);
        this._audits = database is null ? null : new AuthAuditRepository(database);
        this._passwords = database is null ? null : new PasswordHistoryRepository(database);
        this.Tokens = new JwtTokenService(
            jwtSecret ?? Environment.GetEnvironmentVariable("HARNESS_JWT_SECRET"),
            repoRoot,
            log);
        this._tokenHours = int.TryParse(Environment.GetEnvironmentVariable("HARNESS_JWT_HOURS"), out int hours)
            ? Math.Clamp(hours, 1, 24 * 30)
            : 8;
    }

    public bool Enabled => this._database is not null && this._users is not null && this._roles is not null;
    public JwtTokenService Tokens { get; }

    public int TokenHours => this._tokenHours;

    public async Task InitializeAsync()
    {
        MenuCatalog.Initialize(this._repoRoot);
        if (!this.Enabled)
        {
            this._log?.Invoke("数据库未启用，Web 登录与 RBAC 将保持关闭。");
            return;
        }

        if (!this._seedSecurity)
        {
            this._log?.Invoke("种子已禁用：跳过菜单/角色/初始管理员自动补齐。");
            return;
        }

        // 1) 菜单表只补种缺失的系统节点；数据库中的改名、排序、显隐、启停不会被覆盖。
        await this._menus!.SeedAsync(MenuCatalog.All.Select(item => new MenuEntity
        {
            Code = item.Code,
            Name = item.Name,
            Type = item.Type,
            ParentCode = item.ParentCode,
            Route = item.Route,
            Component = item.Component,
            Icon = item.Icon,
            Sort = item.Sort,
            Description = item.Description,
            Visible = true,
            Enabled = true,
            IsSystem = true,
            UpdatedAt = DateTime.UtcNow,
        }).ToList());

        List<RoleEntity> existingRoles = await this._roles!.GetAllAsync();
        var seededRoleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (MenuCatalog.BuiltinRoleDefinition definition in MenuCatalog.BuiltinRoles)
        {
            string name = definition.Name;
            RoleEntity? role = existingRoles.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            bool created = false;
            if (role is null)
            {
                role = new RoleEntity
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = name,
                    DisplayName = definition.DisplayName,
                    Description = definition.Description,
                    IsBuiltin = true,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                };
                await this._roles.InsertAsync(role);
                created = true;
            }
            else if (!role.IsBuiltin)
            {
                role.IsBuiltin = true;
                role.UpdatedAt = DateTime.UtcNow;
                await this._roles.UpdateAsync(role);
            }

            seededRoleIds.Add(role.Id);
            IReadOnlyList<string> expected = MenuCatalog.Expand(definition.Menus, out _);
            List<string> current = await this._roles.GetMenuCodesAsync(role.Id);
            // 只给新建角色或尚无任何菜单授权的角色写基线；已有角色的自定义授权不被覆盖。
            if ((created || current.Count == 0) &&
                !expected.OrderBy(code => code, StringComparer.Ordinal)
                    .SequenceEqual(current.OrderBy(code => code, StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase))
            {
                await this._roles.SetMenuCodesAsync(role.Id, expected);
            }
        }

        // 2) 既有自定义角色：没有菜单记录时，从旧版权限码迁移（menu.chat / agents.manage ...）。
        foreach (RoleEntity role in existingRoles.Where(item => !seededRoleIds.Contains(item.Id)))
        {
            if (role.IsBuiltin)
            {
                continue;
            }

            List<string> currentMenus = await this._roles.GetMenuCodesAsync(role.Id);
            if (currentMenus.Count > 0)
            {
                continue;
            }

            List<string> legacy = await this._roles.GetPermissionCodesAsync(role.Id);
            var mapped = new List<string>();
            foreach (string code in legacy)
            {
                if (MenuCatalog.LegacyMap.TryGetValue(code, out IReadOnlyList<string>? targets))
                {
                    mapped.AddRange(targets);
                }
                else if (MenuCatalog.IsKnown(code))
                {
                    mapped.Add(code);
                }
            }

            if (mapped.Count > 0)
            {
                await this._roles.SetMenuCodesAsync(role.Id, MenuCatalog.Expand(mapped, out _));
                this._log?.Invoke($"角色 '{role.Name}' 的旧版权限码已迁移为菜单授权。");
            }
        }

        // 3) 首次启动创建默认 admin，并要求首次登录改密。
        List<UserEntity> users = await this._users!.GetAllAsync();
        if (users.Count == 0)
        {
            RoleEntity adminRole = (await this._roles!.FindByNameAsync("admin"))!;
            string? configured = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD");
            bool generated = string.IsNullOrWhiteSpace(configured);
            string password = generated ? PasswordHasher.Generate(16) : configured!;
            (string hash, string salt, int iterations) = PasswordHasher.Create(password);
            var admin = new UserEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                Username = "admin",
                DisplayName = "系统管理员",
                PasswordHash = hash,
                PasswordSalt = salt,
                PasswordIterations = iterations,
                MustChangePassword = true,
                Enabled = true,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                PasswordChangedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };
            await this._users.InsertAsync(admin);
            await this._users.SetRolesAsync(admin.Id, [adminRole.Id]);
            await this.RecordPasswordAsync(admin.Id, hash, salt, iterations);

            if (generated)
            {
                string path = Path.Combine(this._repoRoot, ".harness", "initial-admin-password.txt");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllTextAsync(path, password);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    this._log?.Invoke("初始管理员密码文件写入失败：" + ex.Message);
                }

                this._log?.Invoke(
                    $"已创建默认管理员 admin，初始密码见 {path}（首次登录必须修改）。" +
                    "也可通过 HARNESS_ADMIN_PASSWORD 指定初始密码。");
            }
            else
            {
                this._log?.Invoke("已使用 HARNESS_ADMIN_PASSWORD 创建默认管理员 admin（首次登录必须修改）。");
            }
        }
    }

    public async Task<AuthLoginResult> LoginAsync(
        string? username,
        string? password,
        string clientKey,
        string? userAgent = null)
    {
        if (!this.Enabled)
        {
            return Fail("数据库未启用，无法使用账号登录。", 503);
        }

        string name = (username ?? string.Empty).Trim();
        string key = name.ToLowerInvariant() + "|" + clientKey;
        UserEntity? user = await this._users!.FindByUsernameAsync(name);

        // 已知账号走持久化失败锁定；未知用户名保留进程内限速，避免撞库时无限探测。
        if (user is null && this.IsRateLimited(key, out int retryAfter))
        {
            await this.AuditAsync("auth", "login.rate_limited", false, null, name, AuthActor.Unknown,
                null, null, $"来源 {clientKey} 触发登录限速", clientKey);
            return new AuthLoginResult(
                false, $"登录失败次数过多，请在 {retryAfter} 秒后重试。",
                429, retryAfter, null, null, null);
        }

        DateTime now = DateTime.UtcNow;
        if (user is not null && user.LockoutUntil is DateTime lockout && lockout > now)
        {
            int seconds = Math.Max(1, (int)Math.Ceiling((lockout - now).TotalSeconds));
            await this.AuditAsync("auth", "login.locked", false, user, user.Username, AuthActor.Unknown,
                null, null, $"账号处于锁定期，剩余 {seconds} 秒", clientKey);
            return new AuthLoginResult(
                false, $"账号已被临时锁定，请在 {seconds} 秒后重试。",
                429, seconds, null, null, null);
        }

        if (user is null ||
            !PasswordHasher.Verify(password ?? string.Empty, user.PasswordHash, user.PasswordSalt, user.PasswordIterations))
        {
            if (user is null)
            {
                this.RecordFailure(key);
            }

            string detail = "用户名或密码错误";
            int status = 401;
            int? retry = null;
            if (user is not null)
            {
                user.FailedCount += 1;
                if (user.FailedCount >= MaxFailures)
                {
                    user.FailedCount = 0;
                    user.LockoutUntil = now.AddMinutes(LockoutMinutes);
                    status = 429;
                    retry = LockoutMinutes * 60;
                    detail = $"连续失败 {MaxFailures} 次，账号锁定 {LockoutMinutes} 分钟";
                }

                user.UpdatedAt = now;
                await this._users.UpdateAsync(user);
            }

            await this.AuditAsync("auth", status == 429 ? "login.locked" : "login.failed", false, user, name,
                AuthActor.Unknown, null, null, detail, clientKey);
            return new AuthLoginResult(
                false,
                status == 429 ? $"密码错误次数过多，账号已锁定 {LockoutMinutes} 分钟。" : "用户名或密码错误。",
                status, retry, null, null, null);
        }

        if (!user.Enabled)
        {
            await this.AuditAsync("auth", "login.disabled", false, user, user.Username, AuthActor.Unknown,
                null, null, "账号已禁用", clientKey);
            return Fail("账号已被禁用，请联系管理员。", 403);
        }

        this._failures.TryRemove(key, out _);
        user.FailedCount = 0;
        user.LockoutUntil = null;
        user.LastLoginAt = now;
        user.UpdatedAt = now;
        await this._users.UpdateAsync(user);

        (AuthSessionEntity session, string refreshToken) = await this.CreateAuthSessionAsync(user, clientKey, userAgent);
        AuthUserInfo info = await this.BuildUserInfoAsync(user);
        (string token, DateTimeOffset expires) = this.Tokens.Issue(
            user.Id, user.Username, user.SecurityStamp, session.Id, this._tokenHours);
        await this.AuditAsync("auth", "login.success", true, user, user.Username, AuthActor.Unknown,
            null, null, "登录成功", clientKey);
        return new AuthLoginResult(true, null, 200, null, token, expires, info)
        {
            RefreshToken = session.Id + "." + refreshToken,
        };
    }

    public async Task<AuthPrincipal?> AuthenticateAsync(string token)
    {
        if (!this.Enabled)
        {
            return null;
        }

        JwtValidation validation = this.Tokens.Validate(token);
        if (!validation.Valid || validation.Claims is null)
        {
            return null;
        }

        AuthSessionEntity? session = await this._sessions!.FindAsync(validation.Claims.SessionId);
        if (session is null || session.RevokedAt is not null || session.ExpiresAt <= DateTime.UtcNow)
        {
            return null;
        }

        UserEntity? user = await this._users!.FindByIdAsync(validation.Claims.UserId);
        if (user is null || !user.Enabled ||
            !string.Equals(user.SecurityStamp, validation.Claims.SecurityStamp, StringComparison.Ordinal))
        {
            return null;
        }

        // 会话活跃时间按分钟节流，避免每个请求都写库。
        DateTime now = DateTime.UtcNow;
        if (now - session.LastSeenAt > TimeSpan.FromMinutes(1))
        {
            session.LastSeenAt = now;
            await this._sessions.UpdateAsync(session);
        }

        AuthUserInfo info = await this.BuildUserInfoAsync(user);
        return new AuthPrincipal(info, validation.Claims, IsAutomation: false);
    }

    /// <summary>
    /// 刷新令牌：token 形如 "sid.secret"，服务端只保存 secret 的 SHA-256 摘要。
    /// 每次刷新都会轮换 secret，旧刷新令牌立即失效（重放保护）。
    /// </summary>
    public async Task<AuthLoginResult> RefreshAsync(
        string? refreshToken,
        string clientKey,
        string? userAgent = null)
    {
        if (!this.Enabled)
        {
            return Fail("数据库未启用。", 503);
        }

        (string? sessionId, string? secret) = SplitRefreshToken(refreshToken);
        if (sessionId is null || secret is null)
        {
            return Fail("刷新令牌格式非法。", 401);
        }

        AuthSessionEntity? session = await this._sessions!.FindAsync(sessionId);
        DateTime now = DateTime.UtcNow;
        if (session is null || session.RevokedAt is not null || session.ExpiresAt <= now ||
            !FixedTimeEquals(HashRefreshToken(secret), session.RefreshTokenHash))
        {
            await this.AuditAsync("auth", "refresh.failed", false, null, session?.Username, AuthActor.Unknown,
                null, sessionId, "刷新令牌无效、已撤销或已过期", clientKey);
            return Fail("登录状态已失效，请重新登录。", 401);
        }

        UserEntity? user = await this._users!.FindByIdAsync(session.UserId);
        if (user is null || !user.Enabled)
        {
            await this._sessions.RevokeAsync(session.Id, now);
            return Fail("账号不存在或已被禁用。", 401);
        }

        string nextSecret = NewRefreshToken();
        session.RefreshTokenHash = HashRefreshToken(nextSecret);
        session.LastSeenAt = now;
        session.ExpiresAt = now.Add(RefreshLifetime);
        session.Ip = clientKey;
        session.UserAgent = Truncate(userAgent, 256);
        await this._sessions.UpdateAsync(session);

        AuthUserInfo info = await this.BuildUserInfoAsync(user);
        (string token, DateTimeOffset expires) = this.Tokens.Issue(
            user.Id, user.Username, user.SecurityStamp, session.Id, this._tokenHours);
        await this.AuditAsync("auth", "refresh.success", true, user, user.Username, AuthActor.Unknown,
            null, session.Id, "刷新访问令牌并轮换刷新令牌", clientKey);
        return new AuthLoginResult(true, null, 200, null, token, expires, info)
        {
            RefreshToken = session.Id + "." + nextSecret,
        };
    }

    public async Task LogoutAsync(string? sessionId, string? tokenId, DateTimeOffset tokenExpiresAt, AuthActor actor)
    {
        if (sessionId is not null)
        {
            await this._sessions!.RevokeAsync(sessionId, DateTime.UtcNow);
        }

        if (!string.IsNullOrWhiteSpace(tokenId))
        {
            this.Tokens.Revoke(tokenId, tokenExpiresAt);
        }

        await this.AuditAsync("auth", "logout", true, null, actor.Name, actor, null, sessionId, "退出当前会话");
    }

    /// <summary>登出全部设备：撤销该用户所有登录会话，旧访问令牌与刷新令牌同时失效。</summary>
    public async Task<int> LogoutAllAsync(string userId, AuthActor actor)
    {
        if (!this.Enabled)
        {
            return 0;
        }

        int revoked = await this._sessions!.RevokeAllAsync(userId, DateTime.UtcNow);
        await this.AuditAsync("auth", "logout.all", true, null, actor.Name, actor, "user", userId,
            $"撤销 {revoked} 个登录会话");
        return revoked;
    }

    /// <summary>当前用户的活跃登录会话；currentSid 用于标记“本机”。</summary>
    public async Task<IReadOnlyList<AuthSessionInfo>> ListAuthSessionsAsync(string userId, string? currentSid)
    {
        if (!this.Enabled)
        {
            return [];
        }

        DateTime now = DateTime.UtcNow;
        List<AuthSessionEntity> rows = await this._sessions!.ListByUserAsync(userId);
        return rows
            .Where(row => row.RevokedAt is null && row.ExpiresAt > now)
            .Select(row => new AuthSessionInfo(
                row.Id,
                row.Ip ?? string.Empty,
                row.UserAgent ?? string.Empty,
                row.CreatedAt,
                row.LastSeenAt,
                row.ExpiresAt,
                string.Equals(row.Id, currentSid, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>撤销指定会话；只能撤销属于当前用户的会话。</summary>
    public async Task<(bool Ok, string? Error, int Status)> RevokeAuthSessionAsync(
        string userId,
        string sessionId,
        AuthActor actor)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503);
        }

        AuthSessionEntity? session = await this._sessions!.FindAsync(sessionId);
        if (session is null || !string.Equals(session.UserId, userId, StringComparison.Ordinal))
        {
            return (false, "会话不存在。", 404);
        }

        bool revoked = await this._sessions.RevokeAsync(sessionId, DateTime.UtcNow);
        await this.AuditAsync("auth", "session.revoke", revoked, null, session.Username, actor,
            "session", sessionId, revoked ? "撤销登录会话" : "会话已失效");
        return revoked ? (true, null, 200) : (false, "会话已失效。", 409);
    }

    public async Task<List<AuthAuditEntity>> QueryAuditAsync(
        string? category,
        string? userId,
        string? action,
        int limit)
        => this.Enabled
            ? await this._audits!.QueryAsync(category, userId, action, limit)
            : [];

    public async Task<AuthUserInfo?> GetUserInfoAsync(string userId)
    {
        if (!this.Enabled)
        {
            return null;
        }

        UserEntity? user = await this._users!.FindByIdAsync(userId);
        return user is null ? null : await this.BuildUserInfoAsync(user);
    }

    public async Task<AuthLoginResult> ChangePasswordAsync(
        string userId,
        string? currentPassword,
        string? newPassword,
        string clientKey = "local",
        string? userAgent = null)
    {
        if (!this.Enabled)
        {
            return Fail("数据库未启用。", 503);
        }

        UserEntity? user = await this._users!.FindByIdAsync(userId);
        if (user is null || !user.Enabled)
        {
            await this.AuditAsync("auth", "password.change", false, user, user?.Username,
                new AuthActor(userId, user?.Username), "user", userId, "账号不存在或已被禁用", clientKey);
            return Fail("账号不存在或已被禁用。", 401);
        }

        if (!PasswordHasher.Verify(currentPassword ?? string.Empty, user.PasswordHash, user.PasswordSalt, user.PasswordIterations))
        {
            await this.AuditAsync("auth", "password.change", false, user, user.Username,
                new AuthActor(user.Id, user.Username), "user", user.Id, "当前密码不正确", clientKey);
            return Fail("当前密码不正确。", 400);
        }

        List<string> errors = PasswordHasher.Validate(newPassword, user.Username);
        if (errors.Count > 0)
        {
            string reason = string.Join("；", errors);
            await this.AuditAsync("auth", "password.change", false, user, user.Username,
                new AuthActor(user.Id, user.Username), "user", user.Id, reason, clientKey);
            return Fail(reason, 400);
        }

        if (PasswordHasher.Verify(newPassword!, user.PasswordHash, user.PasswordSalt, user.PasswordIterations) ||
            await this.IsPasswordReusedAsync(user.Id, newPassword!))
        {
            string reason = $"新密码不能与当前密码或最近 {PasswordHistoryDepth} 次使用过的密码相同。";
            await this.AuditAsync("auth", "password.change", false, user, user.Username,
                new AuthActor(user.Id, user.Username), "user", user.Id, reason, clientKey);
            return Fail(reason, 400);
        }

        (string hash, string salt, int iterations) = PasswordHasher.Create(newPassword!);
        user.PasswordHash = hash;
        user.PasswordSalt = salt;
        user.PasswordIterations = iterations;
        user.MustChangePassword = false;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.PasswordChangedAt = DateTime.UtcNow;
        user.FailedCount = 0;
        user.LockoutUntil = null;
        user.UpdatedAt = DateTime.UtcNow;
        await this._users.UpdateAsync(user);
        await this.RecordPasswordAsync(user.Id, hash, salt, iterations);

        // 改密后所有旧会话立即失效，再为当前设备创建新会话，避免其他设备继续使用旧令牌。
        await this._sessions!.RevokeAllAsync(user.Id, DateTime.UtcNow);
        (AuthSessionEntity session, string refreshToken) = await this.CreateAuthSessionAsync(user, clientKey, userAgent);

        AuthUserInfo info = await this.BuildUserInfoAsync(user);
        (string token, DateTimeOffset expires) = this.Tokens.Issue(
            user.Id, user.Username, user.SecurityStamp, session.Id, this._tokenHours);
        await this.AuditAsync("auth", "password.change", true, user, user.Username, new AuthActor(user.Id, user.Username),
            "user", user.Id, "修改密码并撤销其他会话", clientKey);
        return new AuthLoginResult(true, null, 200, null, token, expires, info)
        {
            RefreshToken = session.Id + "." + refreshToken,
        };
    }

    public async Task<List<AuthUserInfo>> ListUsersAsync()
    {
        if (!this.Enabled)
        {
            return [];
        }

        var result = new List<AuthUserInfo>();
        foreach (UserEntity user in await this._users!.GetAllAsync())
        {
            result.Add(await this.BuildUserInfoAsync(user));
        }

        return result;
    }

    public async Task<List<RoleEntity>> ListRolesAsync()
        => this.Enabled ? await this._roles!.GetAllAsync() : [];

    public async Task<List<string>> GetRolePermissionsAsync(string roleId)
        => this.Enabled ? await this._roles!.GetMenuCodesAsync(roleId) : [];

    /// <summary>角色的父角色与继承得到的菜单码（用于列表展示与前端编辑器）。</summary>
    public async Task<(IReadOnlyList<string> ParentRoleIds, IReadOnlyList<string> InheritedCodes)> GetRoleInheritanceAsync(
        string roleId)
    {
        if (!this.Enabled)
        {
            return ([], []);
        }

        List<string> parents = await this._roles!.GetParentRoleIdsAsync(roleId);
        List<string> inherited = await this.GetInheritedMenuCodesAsync(roleId);
        List<MenuEntity> allMenus = await this._menus!.GetAllAsync();
        IReadOnlyList<string> normalized = MenuCatalog.ExpandWithEntities(allMenus, inherited, out _);
        return (parents, normalized);
    }

    public async Task<RolePreviewResult> PreviewRoleAsync(string roleId)
    {
        if (!this.Enabled)
        {
            return new RolePreviewResult(false, "数据库未启用。", 503, null);
        }

        RoleEntity? role = await this._roles!.FindByIdAsync(roleId);
        if (role is null)
        {
            return new RolePreviewResult(false, "角色不存在。", 404, null);
        }

        List<string> direct = await this._roles.GetMenuCodesAsync(roleId);
        List<string> inherited = await this.GetInheritedMenuCodesAsync(roleId);
        List<string> parentRoleIds = await this._roles.GetParentRoleIdsAsync(roleId);
        List<MenuEntity> allMenus = await this._menus!.GetAllAsync();
        IReadOnlyList<string> normalizedDirect = MenuCatalog.ExpandWithEntities(allMenus, direct, out _);
        IReadOnlyList<string> normalized = MenuCatalog.ExpandWithEntities(
            allMenus, direct.Concat(inherited), out _);
        IReadOnlyList<MenuNode> tree = MenuCatalog.BuildTreeFromEntities(allMenus, normalized);
        var byCode = allMenus.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
        int pages = normalized.Count(code => byCode.TryGetValue(code, out MenuEntity? item) && item.Type == MenuTypes.Page);
        int buttons = normalized.Count(code => byCode.TryGetValue(code, out MenuEntity? item) && item.Type == MenuTypes.Button);
        return new RolePreviewResult(
            true,
            null,
            200,
            new RolePreview(role.Id, role.Name, role.DisplayName, role.Enabled, normalized, pages, buttons, tree)
            {
                DirectCodes = normalizedDirect,
                ParentRoleIds = parentRoleIds,
                DataScope = role.DataScope,
            });
    }

    public async Task<(bool Ok, string? Error, int Status, string? RoleId)> CopyRoleAsync(
        string roleId,
        string? name,
        string? displayName,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503, null);
        }

        RoleEntity? source = await this._roles!.FindByIdAsync(roleId);
        if (source is null)
        {
            return (false, "角色不存在。", 404, null);
        }

        IReadOnlyList<string> sourceCodes = await this._roles.GetMenuCodesAsync(roleId);
        (List<string> codes, string? normalizeError) = await this.NormalizeMenusAsync(sourceCodes);
        if (normalizeError is not null)
        {
            return (false, normalizeError, 400, null);
        }

        List<string> parentIds = await this._roles.GetParentRoleIdsAsync(roleId);
        return await this.CreateRoleAsync(
            name,
            string.IsNullOrWhiteSpace(displayName) ? source.DisplayName + " 副本" : displayName,
            source.Description,
            codes,
            parentIds,
            source.DataScope,
            actor);
    }

    public async Task<int> CountRoleUsersAsync(string roleId)
        => this.Enabled ? await this._roles!.CountUsersAsync(roleId) : 0;

    public async Task<UserMutationResult> CreateUserAsync(
        string? username,
        string? displayName,
        string? password,
        IReadOnlyList<string>? roleIds,
        bool mustChangePassword = true,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return MutationFail("数据库未启用。", 503);
        }

        string name = (username ?? string.Empty).Trim();
        if (!IsValidUsername(name))
        {
            return MutationFail("用户名需为 3-32 位字母、数字、下划线、点或短横线。", 400);
        }

        List<UserEntity> all = await this._users!.GetAllAsync();
        if (all.Any(user => string.Equals(user.Username, name, StringComparison.OrdinalIgnoreCase)))
        {
            return MutationFail($"用户名 '{name}' 已存在。", 409);
        }

        bool generated = string.IsNullOrWhiteSpace(password);
        string actualPassword = generated ? PasswordHasher.Generate(14) : password!;
        List<string> errors = PasswordHasher.Validate(actualPassword, name);
        if (errors.Count > 0)
        {
            return MutationFail(string.Join("；", errors), 400);
        }

        List<RoleEntity> roles = await this._roles!.GetAllAsync();
        List<string> selectedRoles = (roleIds ?? [])
            .Where(id => roles.Any(role => role.Id == id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (selectedRoles.Count == 0 && roles.Count > 0)
        {
            RoleEntity? viewer = roles.FirstOrDefault(role => role.Name == "viewer");
            selectedRoles.Add((viewer ?? roles[0]).Id);
        }

        (string hash, string salt, int iterations) = PasswordHasher.Create(actualPassword);
        var user = new UserEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            Username = name,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? name : displayName.Trim(),
            PasswordHash = hash,
            PasswordSalt = salt,
            PasswordIterations = iterations,
            MustChangePassword = mustChangePassword,
            Enabled = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            PasswordChangedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await this._users.InsertAsync(user);
        await this._users.SetRolesAsync(user.Id, selectedRoles);
        await this.RecordPasswordAsync(user.Id, hash, salt, iterations);
        await this.AuditAsync("permission", "user.create", true, user, user.Username, actor ?? AuthActor.Unknown,
            "user", user.Id, $"创建账号并分配 {selectedRoles.Count} 个角色");
        return new UserMutationResult(
            true, null, 200,
            await this.BuildUserInfoAsync(user),
            generated ? actualPassword : null);
    }

    public async Task<UserMutationResult> UpdateUserAsync(
        string actorId,
        string userId,
        string? displayName,
        bool? enabled,
        IReadOnlyList<string>? roleIds,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return MutationFail("数据库未启用。", 503);
        }

        UserEntity? user = await this._users!.FindByIdAsync(userId);
        if (user is null)
        {
            return MutationFail("用户不存在。", 404);
        }

        bool nextEnabled = enabled ?? user.Enabled;
        if (string.Equals(actorId, userId, StringComparison.Ordinal) && !nextEnabled)
        {
            return MutationFail("不能禁用当前登录账号。", 400);
        }

        List<string>? nextRoles = null;
        if (roleIds is not null)
        {
            List<RoleEntity> roles = await this._roles!.GetAllAsync();
            nextRoles = roleIds.Where(id => roles.Any(role => role.Id == id)).Distinct(StringComparer.Ordinal).ToList();
            if (string.Equals(actorId, userId, StringComparison.Ordinal))
            {
                return MutationFail("不能修改当前登录账号的角色，请由其他管理员操作。", 400);
            }
        }

        if (!await this.HasOtherAdminAsync(userId, nextEnabled, nextRoles))
        {
            return MutationFail("系统至少需要保留一个启用状态的管理员账号。", 400);
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            user.DisplayName = displayName.Trim();
        }

        user.Enabled = nextEnabled;
        user.UpdatedAt = DateTime.UtcNow;
        await this._users.UpdateAsync(user);
        if (nextRoles is not null)
        {
            await this._users.SetRolesAsync(userId, nextRoles);
        }

        await this.AuditAsync("permission", "user.update", true, user, user.Username, actor ?? new AuthActor(actorId, null),
            "user", userId,
            $"启用={nextEnabled}" + (nextRoles is null ? string.Empty : $"；角色数={nextRoles.Count}"));
        return new UserMutationResult(true, null, 200, await this.BuildUserInfoAsync(user), null);
    }

    public async Task<UserMutationResult> ResetPasswordAsync(
        string userId,
        string? newPassword,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return MutationFail("数据库未启用。", 503);
        }

        UserEntity? user = await this._users!.FindByIdAsync(userId);
        if (user is null)
        {
            return MutationFail("用户不存在。", 404);
        }

        bool generated = string.IsNullOrWhiteSpace(newPassword);
        string password = generated ? PasswordHasher.Generate(14) : newPassword!;
        List<string> errors = PasswordHasher.Validate(password, user.Username);
        if (errors.Count > 0)
        {
            return MutationFail(string.Join("；", errors), 400);
        }

        if (!generated && await this.IsPasswordReusedAsync(user.Id, password))
        {
            return MutationFail($"新密码不能与最近 {PasswordHistoryDepth} 次使用过的密码相同。", 400);
        }

        (string hash, string salt, int iterations) = PasswordHasher.Create(password);
        user.PasswordHash = hash;
        user.PasswordSalt = salt;
        user.PasswordIterations = iterations;
        user.MustChangePassword = true;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        user.PasswordChangedAt = DateTime.UtcNow;
        user.FailedCount = 0;
        user.LockoutUntil = null;
        user.UpdatedAt = DateTime.UtcNow;
        await this._users.UpdateAsync(user);
        await this.RecordPasswordAsync(user.Id, hash, salt, iterations);

        // 重置密码后旧令牌全部失效；如果管理员重置的是自己，当前会话也会退出。
        int revoked = await this._sessions!.RevokeAllAsync(user.Id, DateTime.UtcNow);
        await this.AuditAsync("auth", "password.reset", true, user, user.Username, actor ?? AuthActor.Unknown,
            "user", userId, $"管理员重置密码，撤销 {revoked} 个会话");
        return new UserMutationResult(
            true, null, 200,
            await this.BuildUserInfoAsync(user),
            password);
    }

    public async Task<(bool Ok, string? Error, int Status, string? RoleId)> CreateRoleAsync(
        string? name,
        string? displayName,
        string? description,
        IReadOnlyList<string>? permissions,
        IReadOnlyList<string>? parentRoleIds = null,
        string? dataScope = null,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503, null);
        }

        string roleName = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidRoleName(roleName))
        {
            return (false, "角色标识需为 2-32 位小写字母、数字、下划线或短横线。", 400, null);
        }

        List<RoleEntity> roles = await this._roles!.GetAllAsync();
        if (roles.Any(role => string.Equals(role.Name, roleName, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, $"角色 '{roleName}' 已存在。", 409, null);
        }

        (List<string> codes, string? normalizeError) = await this.NormalizeMenusAsync(permissions);
        if (normalizeError is not null)
        {
            return (false, normalizeError, 400, null);
        }

        (List<string> parents, string? parentError) = await this.NormalizeParentRolesAsync(null, parentRoleIds);
        if (parentError is not null)
        {
            return (false, parentError, 400, null);
        }

        var role = new RoleEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = roleName,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? roleName : displayName.Trim(),
            Description = description,
            IsBuiltin = false,
            Enabled = true,
            DataScope = NormalizeDataScope(dataScope),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await this._roles.InsertAsync(role);
        await this._roles.SetMenuCodesAsync(role.Id, codes);
        if (parents.Count > 0)
        {
            await this._roles.SetParentRoleIdsAsync(role.Id, parents);
        }

        await this.AuditAsync("permission", "role.create", true, null, role.Name, actor ?? AuthActor.Unknown,
            "role", role.Id, $"创建角色，菜单数={codes.Count}，继承={parents.Count}，数据范围={role.DataScope}");
        return (true, null, 200, role.Id);
    }

    public async Task<(bool Ok, string? Error, int Status, string? RoleId)> UpdateRoleAsync(
        string roleId,
        string? displayName,
        string? description,
        IReadOnlyList<string>? permissions,
        IReadOnlyList<string>? parentRoleIds = null,
        string? dataScope = null,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503, null);
        }

        RoleEntity? role = await this._roles!.FindByIdAsync(roleId);
        if (role is null)
        {
            return (false, "角色不存在。", 404, null);
        }

        if (role.IsBuiltin && permissions is not null)
        {
            return (false, "内置角色的权限由系统维护，请新建自定义角色后再分配。", 400, null);
        }

        List<string>? parents = null;
        if (parentRoleIds is not null)
        {
            (parents, string? parentError) = await this.NormalizeParentRolesAsync(roleId, parentRoleIds);
            if (parentError is not null)
            {
                return (false, parentError, 400, null);
            }
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            role.DisplayName = displayName.Trim();
        }

        role.Description = description ?? role.Description;
        if (!string.IsNullOrWhiteSpace(dataScope))
        {
            role.DataScope = NormalizeDataScope(dataScope);
        }

        if (role.IsBuiltin && string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase))
        {
            role.DataScope = "all";
        }

        role.UpdatedAt = DateTime.UtcNow;
        await this._roles.UpdateAsync(role);

        if (permissions is not null && !role.IsBuiltin)
        {
            (List<string> codes, string? normalizeError) = await this.NormalizeMenusAsync(permissions);
            if (normalizeError is not null)
            {
                return (false, normalizeError, 400, null);
            }

            await this._roles.SetMenuCodesAsync(role.Id, codes);
        }

        if (parents is not null)
        {
            await this._roles.SetParentRoleIdsAsync(role.Id, parents);
        }

        await this.AuditAsync("permission", "role.update", true, null, role.Name, actor ?? AuthActor.Unknown,
            "role", role.Id,
            $"菜单变更={permissions is not null}，继承变更={parents is not null}，数据范围={role.DataScope}");
        return (true, null, 200, role.Id);
    }

    public async Task<(bool Ok, string? Error, int Status)> DeleteRoleAsync(string roleId, AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503);
        }

        RoleEntity? role = await this._roles!.FindByIdAsync(roleId);
        if (role is null)
        {
            return (false, "角色不存在。", 404);
        }

        if (role.IsBuiltin)
        {
            return (false, "内置角色不能删除。", 400);
        }

        if (await this._roles.CountUsersAsync(roleId) > 0)
        {
            return (false, "该角色仍被用户引用，请先解除分配。", 400);
        }

        int children = (await this._roles.GetAllRoleParentsAsync())
            .Count(row => string.Equals(row.ParentRoleId, roleId, StringComparison.Ordinal));
        if (children > 0)
        {
            return (false, $"该角色仍被 {children} 个角色继承，请先解除继承关系。", 400);
        }

        await this._roles.DeleteAsync(roleId);
        await this._roles.DeleteRoleMenusAsync(roleId);
        await this._roles.DeleteRoleParentsAsync(roleId);
        await this.AuditAsync("permission", "role.delete", true, null, role.Name, actor ?? AuthActor.Unknown,
            "role", roleId, "删除角色及其菜单/继承关系");
        return (true, null, 200);
    }

    /// <summary>启用/禁用角色；内置 admin 角色禁止禁用，避免系统失去唯一管理员角色。</summary>
    public async Task<(bool Ok, string? Error, int Status)> SetRoleEnabledAsync(
        string roleId,
        bool enabled,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503);
        }

        RoleEntity? role = await this._roles!.FindByIdAsync(roleId);
        if (role is null)
        {
            return (false, "角色不存在。", 404);
        }

        if (!enabled && string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "内置 admin 角色不能禁用。", 409);
        }

        role.Enabled = enabled;
        role.UpdatedAt = DateTime.UtcNow;
        await this._roles.UpdateAsync(role);
        await this.AuditAsync("permission", "role.toggle", true, null, role.Name, actor ?? AuthActor.Unknown,
            "role", roleId, enabled ? "启用角色" : "禁用角色");
        return (true, null, 200);
    }

    // ---------------- 菜单管理 ----------------

    public async Task<List<MenuEntity>> ListMenusAsync()
        => this.Enabled ? await this._menus!.GetAllAsync() : [];

    public async Task<MenuMutationResult> CreateMenuAsync(MenuUpsertRequest request, AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return new MenuMutationResult(false, "数据库未启用。", 503, null);
        }

        List<MenuEntity> all = await this._menus!.GetAllAsync();
        (MenuEntity? entity, string? error, int status) = BuildMenu(request, all, null);
        if (entity is null)
        {
            return new MenuMutationResult(false, error, status, null);
        }

        await this._menus.InsertAsync(entity);
        await this.AuditAsync("permission", "menu.create", true, null, entity.Name, actor ?? AuthActor.Unknown,
            "menu", entity.Code, $"新增 {entity.Type} 节点，父级={entity.ParentCode ?? "-"}");
        return new MenuMutationResult(true, null, 200, entity);
    }

    public async Task<MenuMutationResult> UpdateMenuAsync(string code, MenuUpsertRequest request, AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return new MenuMutationResult(false, "数据库未启用。", 503, null);
        }

        MenuEntity? current = await this._menus!.FindAsync(code);
        if (current is null)
        {
            return new MenuMutationResult(false, "菜单不存在。", 404, null);
        }

        List<MenuEntity> all = await this._menus.GetAllAsync();
        (MenuEntity? entity, string? error, int status) = BuildMenu(request, all, current);
        if (entity is null)
        {
            return new MenuMutationResult(false, error, status, null);
        }

        await this._menus.UpdateAsync(entity);
        await this.AuditAsync("permission", "menu.update", true, null, entity.Name, actor ?? AuthActor.Unknown,
            "menu", entity.Code,
            $"可见={entity.Visible}，启用={entity.Enabled}，父级={entity.ParentCode ?? "-"}，排序={entity.Sort}");
        return new MenuMutationResult(true, null, 200, entity);
    }

    /// <summary>删除菜单：系统节点、含子节点、被角色或用户级授权引用时返回 409。</summary>
    public async Task<(bool Ok, string? Error, int Status)> DeleteMenuAsync(string code, AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return (false, "数据库未启用。", 503);
        }

        MenuEntity? entity = await this._menus!.FindAsync(code);
        if (entity is null)
        {
            return (false, "菜单不存在。", 404);
        }

        if (entity.IsSystem)
        {
            return (false, "系统内置菜单不可删除；如需下线请改为禁用或隐藏，可随时恢复。", 409);
        }

        int children = await this._menus.CountChildrenAsync(code);
        if (children > 0)
        {
            return (false, $"该菜单仍有 {children} 个子节点，请先删除或迁移子节点。", 409);
        }

        int roleRefs = await this._menus.CountRoleRefsAsync(code);
        if (roleRefs > 0)
        {
            return (false, $"该菜单仍被 {roleRefs} 个角色引用，请先在角色管理中取消勾选。", 409);
        }

        int userRefs = await this._menus.CountUserRefsAsync(code);
        if (userRefs > 0)
        {
            return (false, $"该菜单仍被 {userRefs} 条用户级授权引用，请先清理后再删除。", 409);
        }

        await this._menus.DeleteAsync(code);
        await this.AuditAsync("permission", "menu.delete", true, null, entity.Name, actor ?? AuthActor.Unknown,
            "menu", code, "删除自定义菜单");
        return (true, null, 200);
    }

    private static readonly Regex MenuCodePattern = new(
        "^[a-z][a-z0-9._-]{0,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> PageComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat", "config", "users", "menus", "roles", "maintenance", "profile",
    };

    /// <summary>
    /// 校验并构造菜单实体。current 为 null 表示新增；类型不允许修改，避免把有子节点的页面改成按钮。
    /// </summary>
    private static (MenuEntity? Entity, string? Error, int Status) BuildMenu(
        MenuUpsertRequest request,
        IReadOnlyList<MenuEntity> all,
        MenuEntity? current)
    {
        string type = (request.Type ?? current?.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (type is not (MenuTypes.Directory or MenuTypes.Page or MenuTypes.Button))
        {
            return (null, "菜单类型只能是 directory / page / button。", 400);
        }

        string code;
        if (current is null)
        {
            code = (request.Code ?? string.Empty).Trim();
            if (!MenuCodePattern.IsMatch(code))
            {
                return (null, "权限码需为 1-64 位小写字母开头，仅含小写字母、数字、点、下划线或短横线。", 400);
            }

            if (all.Any(item => string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, $"权限码 '{code}' 已存在。", 409);
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.Code) &&
                !string.Equals(request.Code.Trim(), current.Code, StringComparison.Ordinal))
            {
                return (null, "权限码是稳定主键，创建后不可修改；请新建节点后迁移授权。", 400);
            }

            code = current.Code;
            if (!string.IsNullOrWhiteSpace(request.Type) &&
                !string.Equals(request.Type.Trim(), current.Type, StringComparison.OrdinalIgnoreCase))
            {
                return (null, "菜单类型创建后不可修改，避免破坏层级与授权语义。", 400);
            }
        }

        string name = (request.Name ?? current?.Name ?? string.Empty).Trim();
        if (name.Length is 0 or > 128)
        {
            return (null, "菜单名称长度需在 1-128 个字符之间。", 400);
        }

        string? Parent(string? value, string? fallback)
        {
            if (value is null)
            {
                return fallback;
            }

            string trimmed = value.Trim();
            return trimmed.Length == 0 ? null : trimmed;
        }

        string? parent = Parent(request.ParentCode, current?.ParentCode);
        if (parent is not null)
        {
            MenuEntity? parentEntity = all.FirstOrDefault(item =>
                string.Equals(item.Code, parent, StringComparison.OrdinalIgnoreCase));
            if (parentEntity is null)
            {
                return (null, $"父节点 '{parent}' 不存在。", 400);
            }

            if (string.Equals(parentEntity.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                return (null, "父节点不能是自己。", 400);
            }

            if (type == MenuTypes.Directory)
            {
                return (null, "目录只能位于根级，不能再挂到其他目录下。", 400);
            }

            if (type == MenuTypes.Page && parentEntity.Type != MenuTypes.Directory)
            {
                return (null, "页面只能挂在目录下。", 400);
            }

            if (type == MenuTypes.Button && parentEntity.Type != MenuTypes.Page)
            {
                return (null, "按钮只能挂在页面下。", 400);
            }

            // 防止把页面挪到自己子孙下面形成环。
            string? cursor = parentEntity.ParentCode;
            int guard = 0;
            while (!string.IsNullOrEmpty(cursor) && guard++ < 32)
            {
                if (string.Equals(cursor, code, StringComparison.OrdinalIgnoreCase))
                {
                    return (null, "不能把节点移动到自己的子孙节点下。", 400);
                }

                cursor = all.FirstOrDefault(item =>
                    string.Equals(item.Code, cursor, StringComparison.OrdinalIgnoreCase))?.ParentCode;
            }
        }
        else if (type == MenuTypes.Button)
        {
            return (null, "按钮必须指定所属页面。", 400);
        }

        string? Text(string? value, string? fallback)
        {
            if (value is null)
            {
                return fallback;
            }

            string trimmed = value.Trim();
            return trimmed.Length == 0 ? null : trimmed;
        }

        string? route = Text(request.Route, current?.Route);
        string? component = Text(request.Component, current?.Component);
        if (type == MenuTypes.Page)
        {
            if (string.IsNullOrWhiteSpace(route) || !route.StartsWith('/'))
            {
                return (null, "页面必须配置以 / 开头的路由地址。", 400);
            }

            if (string.IsNullOrWhiteSpace(component) || !PageComponents.Contains(component))
            {
                return (null, $"页面必须配置组件，可选：{string.Join(" / ", PageComponents.OrderBy(item => item))}。", 400);
            }

            if (all.Any(item =>
                    item.Type == MenuTypes.Page &&
                    string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase) == false &&
                    string.Equals(item.Route, route, StringComparison.OrdinalIgnoreCase)))
            {
                return (null, $"路由 '{route}' 已被其他页面占用。", 409);
            }
        }
        else
        {
            route = null;
            component = null;
        }

        string? icon = Text(request.Icon, current?.Icon);
        string? description = Text(request.Description, current?.Description);
        int sort = request.Sort ?? current?.Sort ?? 0;

        return (new MenuEntity
        {
            Code = code,
            Name = name,
            Type = type,
            ParentCode = parent,
            Route = route,
            Component = component,
            Icon = icon,
            Sort = sort,
            Description = description,
            Visible = request.Visible ?? current?.Visible ?? true,
            Enabled = request.Enabled ?? current?.Enabled ?? true,
            IsSystem = current?.IsSystem ?? false,
            UpdatedAt = DateTime.UtcNow,
        }, null, 200);
    }

    // ---------------- 用户级直接授权 ----------------

    public async Task<(IReadOnlyList<string> Allow, IReadOnlyList<string> Deny)> GetUserGrantsAsync(string userId)
    {
        if (!this.Enabled)
        {
            return ([], []);
        }

        List<UserMenuEntity> rows = await this._users!.GetMenuGrantsAsync(userId);
        return (
            rows.Where(item => string.Equals(item.Effect, "allow", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.MenuCode).ToList(),
            rows.Where(item => string.Equals(item.Effect, "deny", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.MenuCode).ToList());
    }

    /// <summary>
    /// 覆盖用户级直接授权。allow 会自动补齐祖先与同页面读取码；deny 原样保存并向下剪枝，
    /// 冲突时 deny 优先（deny &gt; allow &gt; 角色）。
    /// </summary>
    public async Task<UserGrantResult> SetUserGrantsAsync(
        string userId,
        IReadOnlyList<string>? allow,
        IReadOnlyList<string>? deny,
        AuthActor? actor = null)
    {
        if (!this.Enabled)
        {
            return new UserGrantResult(false, "数据库未启用。", 503, [], []);
        }

        UserEntity? user = await this._users!.FindByIdAsync(userId);
        if (user is null)
        {
            return new UserGrantResult(false, "用户不存在。", 404, [], []);
        }

        List<MenuEntity> all = await this._menus!.GetAllAsync();
        var byCode = all.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> expanded = MenuCatalog.ExpandWithEntities(all, allow, out IReadOnlyList<string>? unknown);
        if (unknown is not null)
        {
            return new UserGrantResult(
                false,
                $"未知权限码：{string.Join("、", unknown.Select(code => $"'{code}'"))}。",
                400, [], []);
        }

        var denyList = new List<string>();
        foreach (string raw in deny ?? [])
        {
            string code = (raw ?? string.Empty).Trim();
            if (code.Length == 0)
            {
                continue;
            }

            if (!byCode.TryGetValue(code, out MenuEntity? entity))
            {
                return new UserGrantResult(false, $"未知权限码：'{code}'。", 400, [], []);
            }

            if (!denyList.Contains(entity.Code, StringComparer.OrdinalIgnoreCase))
            {
                denyList.Add(entity.Code);
            }
        }

        await this._users.SetMenuGrantsAsync(userId, expanded, denyList);
        await this.AuditAsync("permission", "user.grant", true, user, user.Username, actor ?? AuthActor.Unknown,
            "user", userId, $"allow={expanded.Count}，deny={denyList.Count}");
        return new UserGrantResult(
            true,
            null,
            200,
            expanded,
            denyList);
    }

    public static bool IsValidUsername(string name)
        => name.Length is >= 3 and <= 32 &&
           name.All(character => char.IsLetterOrDigit(character) || character is '_' or '.' or '-');

    private static bool IsValidRoleName(string name)
        => name.Length is >= 2 and <= 32 &&
           name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private async Task<(List<string> Codes, string? Error)> NormalizeMenusAsync(IReadOnlyList<string>? menus)
    {
        List<MenuEntity> all = await this._menus!.GetAllAsync();
        IReadOnlyList<string> expanded = MenuCatalog.ExpandWithEntities(all, menus, out IReadOnlyList<string>? unknown);
        string? error = unknown is null
            ? null
            : $"未知权限码：{string.Join("、", unknown.Select(code => $"'{code}'"))}。";
        return (error is null ? expanded.ToList() : [], error);
    }

    private async Task<bool> HasOtherAdminAsync(string targetUserId, bool targetEnabled, IReadOnlyList<string>? targetRoleIds)
    {
        List<RoleEntity> roles = await this._roles!.GetAllAsync();
        RoleEntity? admin = roles.FirstOrDefault(role => role.Name == "admin");
        if (admin is null)
        {
            return true;
        }

        List<UserRoleEntity> links = await this._users!.GetAllUserRolesAsync();
        List<UserEntity> users = await this._users.GetAllAsync();
        foreach (UserEntity user in users)
        {
            bool enabled = user.Id == targetUserId ? targetEnabled : user.Enabled;
            if (!enabled)
            {
                continue;
            }

            List<string> roleIds = user.Id == targetUserId && targetRoleIds is not null
                ? targetRoleIds.ToList()
                : links.Where(link => link.UserId == user.Id).Select(link => link.RoleId).ToList();
            if (roleIds.Contains(admin.Id, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<AuthUserInfo> BuildUserInfoAsync(UserEntity user)
    {
        List<MenuEntity> allMenus = await this._menus!.GetAllAsync();
        List<RoleEntity> roles = await this._roles!.GetAllAsync();
        List<string> roleIds = await this._users!.GetRoleIdsAsync(user.Id);
        List<RoleMenuEntity> roleMenus = await this._roles.GetAllRoleMenusAsync();
        List<UserMenuEntity> grants = await this._users.GetMenuGrantsAsync(user.Id);
        List<RoleParentEntity> roleParents = await this._roles.GetAllRoleParentsAsync();

        var byCode = allMenus.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
        var roleById = roles.ToDictionary(role => role.Id, StringComparer.Ordinal);

        // 有效角色 = 启用角色 + 递归继承的启用父角色（禁用角色与其父链都不生效）。
        var activeRoleIds = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(roleIds.Where(id =>
            roleById.TryGetValue(id, out RoleEntity? role) && role.Enabled));
        while (queue.Count > 0)
        {
            string id = queue.Dequeue();
            if (!activeRoleIds.Add(id))
            {
                continue;
            }

            foreach (RoleParentEntity link in roleParents.Where(row =>
                         string.Equals(row.RoleId, id, StringComparison.Ordinal)))
            {
                if (roleById.TryGetValue(link.ParentRoleId, out RoleEntity? parent) && parent.Enabled)
                {
                    queue.Enqueue(parent.Id);
                }
            }
        }

        // 角色授权：只看启用角色（含继承）+ 启用菜单。
        var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RoleMenuEntity link in roleMenus)
        {
            if (activeRoleIds.Contains(link.RoleId) && byCode.ContainsKey(link.MenuCode))
            {
                granted.Add(link.MenuCode);
            }
        }

        // 用户级直接授权：allow 追加、deny 排除；deny > allow > 角色。
        var allowed = grants
            .Where(item => item.Effect == "allow" && byCode.ContainsKey(item.MenuCode))
            .Select(item => item.MenuCode)
            .ToList();
        HashSet<string> denied = grants
            .Where(item => item.Effect == "deny" && byCode.ContainsKey(item.MenuCode))
            .Select(item => item.MenuCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string code in allowed)
        {
            granted.Add(code);
        }

        granted.RemoveWhere(code => !IsUsable(code, byCode, denied));

        // 补齐祖先（目录/页面）后再按“启用 + 未被 deny”过滤一次，避免禁用页面下的按钮漏出。
        IReadOnlyList<string> expanded = MenuCatalog.ExpandWithEntities(allMenus, granted, out _);
        List<string> codes = expanded.Where(code => IsUsable(code, byCode, denied)).ToList();
        IReadOnlyList<MenuNode> tree = MenuCatalog.BuildTreeFromEntities(allMenus, codes);
        List<RoleEntity> assigned = roles.Where(role => roleIds.Contains(role.Id, StringComparer.Ordinal)).ToList();

        // 数据范围取所有有效角色中最大的一个：任一 all 即 all，否则 self。
        string dataScope = activeRoleIds
            .Select(id => roleById.TryGetValue(id, out RoleEntity? role) ? role : null)
            .Any(role => role is not null &&
                         (string.Equals(role.DataScope, "all", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase)))
            ? "all"
            : "self";

        return new AuthUserInfo(
            user.Id,
            user.Username,
            user.DisplayName,
            user.Enabled,
            user.MustChangePassword,
            roleIds,
            assigned.Select(role => role.Name).ToList(),
            codes,
            codes,
            tree,
            user.LastLoginAt)
        {
            DataScope = dataScope,
            LockedOut = user.LockoutUntil is DateTime lockout && lockout > DateTime.UtcNow,
            LockoutUntil = user.LockoutUntil,
            FailedCount = user.FailedCount,
        };
    }

    /// <summary>节点自身与所有祖先都启用，且未被用户级 deny 命中时才算有效。</summary>
    private static bool IsUsable(string code, IReadOnlyDictionary<string, MenuEntity> byCode, HashSet<string> denied)
    {
        string? current = code;
        int guard = 0;
        while (!string.IsNullOrEmpty(current) && guard++ < 32)
        {
            if (denied.Contains(current) || !byCode.TryGetValue(current, out MenuEntity? entity) || !entity.Enabled)
            {
                return false;
            }

            current = entity.ParentCode;
        }

        return true;
    }

    private static string NormalizeDataScope(string? value)
        => string.Equals(value, "self", StringComparison.OrdinalIgnoreCase) ? "self" : "all";

    /// <summary>校验继承关系：父角色必须存在、不能继承自己、不能形成环。</summary>
    private async Task<(List<string> Parents, string? Error)> NormalizeParentRolesAsync(
        string? roleId,
        IReadOnlyList<string>? requested)
    {
        List<string> parents = (requested ?? [])
            .Select(item => (item ?? string.Empty).Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (parents.Count == 0)
        {
            return ([], null);
        }

        List<RoleEntity> roles = await this._roles!.GetAllAsync();
        var roleIds = roles.Select(role => role.Id).ToHashSet(StringComparer.Ordinal);
        List<string> unknown = parents.Where(id => !roleIds.Contains(id)).ToList();
        if (unknown.Count > 0)
        {
            return ([], $"继承角色不存在：{string.Join("、", unknown)}。");
        }

        if (roleId is not null && parents.Contains(roleId, StringComparer.Ordinal))
        {
            return ([], "角色不能继承自己。");
        }

        List<RoleParentEntity> links = await this._roles.GetAllRoleParentsAsync();
        ILookup<string, string> parentMap = links.ToLookup(row => row.RoleId, row => row.ParentRoleId);
        if (roleId is not null)
        {
            foreach (string parent in parents)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal);
                var stack = new Stack<string>();
                stack.Push(parent);
                while (stack.Count > 0)
                {
                    string current = stack.Pop();
                    if (!visited.Add(current))
                    {
                        continue;
                    }

                    if (string.Equals(current, roleId, StringComparison.Ordinal))
                    {
                        return ([], "继承关系会形成环：该角色的父角色链中包含自己。");
                    }

                    foreach (string next in parentMap[current])
                    {
                        stack.Push(next);
                    }
                }
            }
        }

        return (parents, null);
    }

    /// <summary>递归合并启用父角色的菜单码（跳过禁用父角色及其父链），用于角色预览。</summary>
    private async Task<List<string>> GetInheritedMenuCodesAsync(string roleId)
    {
        List<RoleEntity> roles = await this._roles!.GetAllAsync();
        var byId = roles.ToDictionary(role => role.Id, StringComparer.Ordinal);
        ILookup<string, string> parentMap = (await this._roles.GetAllRoleParentsAsync())
            .ToLookup(row => row.RoleId, row => row.ParentRoleId);
        List<RoleMenuEntity> roleMenus = await this._roles.GetAllRoleMenusAsync();

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (string parent in parentMap[roleId])
        {
            queue.Enqueue(parent);
        }

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (!visited.Add(current) ||
                !byId.TryGetValue(current, out RoleEntity? role) ||
                !role.Enabled)
            {
                continue;
            }

            foreach (string next in parentMap[current])
            {
                queue.Enqueue(next);
            }
        }

        return roleMenus
            .Where(link => visited.Contains(link.RoleId))
            .Select(link => link.MenuCode)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<(AuthSessionEntity Session, string RefreshToken)> CreateAuthSessionAsync(
        UserEntity user,
        string clientKey,
        string? userAgent)
    {
        string secret = NewRefreshToken();
        DateTime now = DateTime.UtcNow;
        var session = new AuthSessionEntity
        {
            Id = Guid.NewGuid().ToString("N"),
            UserId = user.Id,
            Username = user.Username,
            RefreshTokenHash = HashRefreshToken(secret),
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now.Add(RefreshLifetime),
            Ip = Truncate(clientKey, 64),
            UserAgent = Truncate(userAgent, 256),
        };
        await this._sessions!.InsertAsync(session);

        // 顺带清理 30 天前已撤销且过期的会话，避免表无限增长。
        await this._sessions.DeleteStaleAsync(now.AddDays(-30));
        return (session, secret);
    }

    private static (string? SessionId, string? Secret) SplitRefreshToken(string? token)
    {
        string value = (token ?? string.Empty).Trim();
        int index = value.IndexOf('.');
        if (index <= 0 || index >= value.Length - 1)
        {
            return (null, null);
        }

        string sessionId = value[..index];
        string secret = value[(index + 1)..];
        return sessionId.Length is > 0 and <= 64 && secret.Length >= 16
            ? (sessionId, secret)
            : (null, null);
    }

    private static string NewRefreshToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string HashRefreshToken(string secret)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool FixedTimeEquals(string left, string right)
    {
        byte[] a = Encoding.UTF8.GetBytes(left);
        byte[] b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    /// <summary>检查新密码是否命中最近 N 次历史（只比较哈希）。</summary>
    private async Task<bool> IsPasswordReusedAsync(string userId, string password)
    {
        List<PasswordHistoryEntity> history =
            await this._passwords!.GetRecentAsync(userId, PasswordHistoryDepth);
        return history.Any(item =>
            PasswordHasher.Verify(password, item.PasswordHash, item.PasswordSalt, item.PasswordIterations));
    }

    private async Task RecordPasswordAsync(string userId, string hash, string salt, int iterations)
    {
        await this._passwords!.InsertAsync(new PasswordHistoryEntity
        {
            UserId = userId,
            PasswordHash = hash,
            PasswordSalt = salt,
            PasswordIterations = iterations,
            CreatedAt = DateTime.UtcNow,
        });
        await this._passwords.TrimAsync(userId, 5);
    }

    /// <summary>安全审计写入：审计失败只记录日志，绝不影响主流程。</summary>
    private async Task AuditAsync(
        string category,
        string action,
        bool success,
        UserEntity? user,
        string? username,
        AuthActor actor,
        string? targetType,
        string? targetId,
        string? detail,
        string? ip = null,
        string? reason = null)
    {
        if (this._audits is null)
        {
            return;
        }

        try
        {
            RequestLogContext? scope = RequestLogScope.Current;
            await this._audits.InsertAsync(new AuthAuditEntity
            {
                At = DateTime.UtcNow,
                Category = category,
                Action = action,
                Success = success,
                UserId = user?.Id,
                Username = user?.Username ?? Truncate(username, 64),
                ActorId = actor.Id,
                ActorName = actor.Name,
                TargetType = targetType,
                TargetId = targetId,
                Detail = Truncate(detail, 512),
                Reason = Truncate(success ? reason : reason ?? detail, 512),
                Ip = Truncate(ip ?? scope?.Ip, 64),
                UserAgent = Truncate(scope?.UserAgent, 512),
                TraceId = Truncate(scope?.TraceId, 64),
            });

            if (Interlocked.Increment(ref this._auditSinceTrim) % 100 == 0)
            {
                await this._audits.TrimAsync(5000);
            }
        }
        catch (Exception ex)
        {
            this._log?.Invoke("安全审计写入失败：" + ex.Message);
        }
    }

    private bool IsRateLimited(string key, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!this._failures.TryGetValue(key, out List<DateTimeOffset>? failures))
        {
            return false;
        }

        lock (failures)
        {
            DateTimeOffset threshold = DateTimeOffset.UtcNow - FailureWindow;
            failures.RemoveAll(item => item < threshold);
            if (failures.Count < MaxFailures)
            {
                return false;
            }

            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((failures[0] + FailureWindow - DateTimeOffset.UtcNow).TotalSeconds));
            return true;
        }
    }

    private void RecordFailure(string key)
    {
        List<DateTimeOffset> failures = this._failures.GetOrAdd(key, _ => []);
        lock (failures)
        {
            failures.Add(DateTimeOffset.UtcNow);
            DateTimeOffset threshold = DateTimeOffset.UtcNow - FailureWindow;
            failures.RemoveAll(item => item < threshold);
            if (this._failures.Count > 2048)
            {
                foreach (string stale in this._failures.Keys.Take(512))
                {
                    this._failures.TryRemove(stale, out _);
                }
            }
        }
    }

    private static AuthLoginResult Fail(string error, int status)
        => new(false, error, status, null, null, null, null);

    private static UserMutationResult MutationFail(string error, int status)
        => new(false, error, status, null, null);
}
