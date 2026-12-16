using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static class AuthApi
{
    public static void Map(WebApplication app, AuthService auth)
    {
        app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext context) =>
        {
            AuthLoginResult result = await auth.LoginAsync(
                request.Username, request.Password, ClientKey(context), UserAgent(context));
            if (!result.Ok)
            {
                if (result.RetryAfterSeconds is int retry)
                {
                    context.Response.Headers.RetryAfter = retry.ToString();
                }

                return Results.Json(
                    new { error = result.Error, code = "login_failed" },
                    statusCode: result.StatusCode);
            }

            return Results.Ok(SessionPayload(result));
        });

        // 刷新令牌不依赖访问令牌，因此中间件对该路径放行；刷新时轮换刷新令牌。
        app.MapPost("/api/auth/refresh", async (RefreshRequest request, HttpContext context) =>
        {
            AuthLoginResult result = await auth.RefreshAsync(
                request.RefreshToken, ClientKey(context), UserAgent(context));
            return result.Ok
                ? Results.Ok(SessionPayload(result))
                : Results.Json(new { error = result.Error, code = "refresh_failed" }, statusCode: result.StatusCode);
        });

        app.MapGet("/api/auth/me", (HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            return principal is null
                ? Results.Unauthorized()
                : Results.Ok(new
                {
                    user = principal.User,
                    permissions = principal.User.Permissions,
                    menus = principal.User.Menus,
                    menuTree = principal.User.MenuTree,
                    dataScope = principal.User.DataScope,
                    sessionId = principal.Claims?.SessionId,
                    expiresAt = principal.Claims?.ExpiresAt,
                    automation = principal.IsAutomation,
                });
        });

        app.MapPost("/api/auth/logout", async (HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal?.Claims is not null)
            {
                await auth.LogoutAsync(
                    principal.Claims.SessionId,
                    principal.Claims.TokenId,
                    principal.Claims.ExpiresAt,
                    Actor(context));
            }

            return Results.Ok(new { ok = true });
        });

        // 登录会话列表：当前用户可见自己的设备；管理员不会看到他人会话，避免隐私越界。
        app.MapGet("/api/auth/sessions", async (HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || principal.IsAutomation)
            {
                return Results.Ok(new { sessions = Array.Empty<object>() });
            }

            IReadOnlyList<AuthSessionInfo> sessions = await auth.ListAuthSessionsAsync(
                principal.User.Id, principal.Claims?.SessionId);
            return Results.Ok(new { sessions });
        });

        // 登出全部设备：撤销当前用户的全部登录会话。
        app.MapDelete("/api/auth/sessions", async (HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || principal.IsAutomation)
            {
                return Results.Json(new { error = "自动化令牌没有登录会话。" }, statusCode: 400);
            }

            int revoked = await auth.LogoutAllAsync(principal.User.Id, Actor(context));
            return Results.Ok(new { revoked });
        });

        app.MapDelete("/api/auth/sessions/{id}", async (string id, HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || principal.IsAutomation)
            {
                return Results.Json(new { error = "自动化令牌没有登录会话。" }, statusCode: 400);
            }

            (bool ok, string? error, int status) = await auth.RevokeAuthSessionAsync(
                principal.User.Id, id, Actor(context));
            return ok
                ? Results.Ok(new { revoked = true })
                : Results.Json(new { error }, statusCode: status);
        });

        app.MapPost("/api/auth/change-password", async (ChangePasswordRequest request, HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || principal.IsAutomation)
            {
                return Results.Json(new { error = "自动化令牌不能修改密码。" }, statusCode: 400);
            }

            AuthLoginResult result = await auth.ChangePasswordAsync(
                principal.User.Id,
                request.CurrentPassword,
                request.NewPassword,
                ClientKey(context),
                UserAgent(context));
            if (!result.Ok)
            {
                return Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
            }

            return Results.Ok(SessionPayload(result));
        });

        app.MapGet("/api/admin/users", async () =>
        {
            List<AuthUserInfo> users = await auth.ListUsersAsync();
            return Results.Ok(new { users });
        });

        app.MapPost("/api/admin/users/{id}/toggle", async (string id, ToggleRequest request, HttpContext context) =>
        {
            string actorId = context.GetPrincipal()?.User.Id ?? string.Empty;
            UserMutationResult result = await auth.UpdateUserAsync(
                actorId, id, null, request.Enabled, null, Actor(context));
            return result.Ok
                ? Results.Ok(new { user = result.User })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapPost("/api/admin/users", async (CreateUserRequest request, HttpContext context) =>
        {
            UserMutationResult result = await auth.CreateUserAsync(
                request.Username,
                request.DisplayName,
                request.Password,
                request.RoleIds,
                request.MustChangePassword ?? true,
                Actor(context));
            return result.Ok
                ? Results.Ok(new { user = result.User, temporaryPassword = result.TemporaryPassword })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapPut("/api/admin/users/{id}", async (string id, UpdateUserRequest request, HttpContext context) =>
        {
            string actorId = context.GetPrincipal()?.User.Id ?? string.Empty;
            UserMutationResult result = await auth.UpdateUserAsync(
                actorId, id, request.DisplayName, request.Enabled, request.RoleIds, Actor(context));
            return result.Ok
                ? Results.Ok(new { user = result.User })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapPost("/api/admin/users/{id}/reset-password", async (string id, ResetPasswordRequest request, HttpContext context) =>
        {
            UserMutationResult result = await auth.ResetPasswordAsync(id, request.NewPassword, Actor(context));
            return result.Ok
                ? Results.Ok(new { user = result.User, temporaryPassword = result.TemporaryPassword })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapGet("/api/admin/users/{id}/effective", async (string id) =>
        {
            AuthUserInfo? info = await auth.GetUserInfoAsync(id);
            return info is null
                ? Results.NotFound(new { error = "用户不存在或数据库未启用。" })
                : Results.Ok(new
                {
                    user = info,
                    permissions = info.Permissions,
                    menus = info.Menus,
                    menuTree = info.MenuTree,
                    dataScope = info.DataScope,
                });
        });

        app.MapGet("/api/admin/users/{id}/grants", async (string id) =>
        {
            (IReadOnlyList<string> allow, IReadOnlyList<string> deny) = await auth.GetUserGrantsAsync(id);
            return Results.Ok(new { allow, deny });
        });

        // 用户级直接授权：deny > allow > 角色。返回规范化后的集合，前端据此刷新有效权限。
        app.MapPut("/api/admin/users/{id}/grants", async (string id, UserGrantRequest request, HttpContext context) =>
        {
            UserGrantResult result = await auth.SetUserGrantsAsync(
                id, request.Allow, request.Deny, Actor(context));
            return result.Ok
                ? Results.Ok(new { allow = result.Allow, deny = result.Deny })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapGet("/api/admin/roles", async () =>
        {
            var roles = new List<object>();
            foreach (RoleEntity role in await auth.ListRolesAsync())
            {
                List<string> menuCodes = await auth.GetRolePermissionsAsync(role.Id);
                (IReadOnlyList<string> parentRoleIds, IReadOnlyList<string> inheritedCodes) =
                    await auth.GetRoleInheritanceAsync(role.Id);
                roles.Add(new
                {
                    role.Id,
                    role.Name,
                    role.DisplayName,
                    role.Description,
                    role.IsBuiltin,
                    role.Enabled,
                    role.DataScope,
                    parentRoleIds,
                    inheritedCodes,
                    userCount = await auth.CountRoleUsersAsync(role.Id),
                    menuCodes,
                    permissions = menuCodes,
                });
            }

            return Results.Ok(new
            {
                roles,
                builtin = MenuCatalog.BuiltinRoles.Select(item => item.Name).ToList(),
            });
        });

        // 完整菜单树：角色编辑器与菜单管理页面共用，数据来自 ah_menus（数据库是权威来源）。
        app.MapGet("/api/admin/menus", async () =>
        {
            List<MenuEntity> menus = await auth.ListMenusAsync();
            return Results.Ok(new
            {
                tree = MenuCatalog.BuildTreeFromEntities(menus),
                flat = menus.Select(item => new
                {
                    item.Code,
                    item.Name,
                    item.Type,
                    item.ParentCode,
                    item.Route,
                    item.Component,
                    item.Icon,
                    item.Sort,
                    item.Description,
                    item.Visible,
                    item.Enabled,
                    item.IsSystem,
                    item.UpdatedAt,
                }),
                counts = new
                {
                    directory = menus.Count(item => item.Type == MenuTypes.Directory),
                    page = menus.Count(item => item.Type == MenuTypes.Page),
                    button = menus.Count(item => item.Type == MenuTypes.Button),
                },
            });
        });

        app.MapPost("/api/admin/menus", async (MenuUpsertRequest request, HttpContext context) =>
        {
            MenuMutationResult result = await auth.CreateMenuAsync(request, Actor(context));
            return result.Ok
                ? Results.Ok(new { menu = result.Menu })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapPut("/api/admin/menus/{code}", async (string code, MenuUpsertRequest request, HttpContext context) =>
        {
            MenuMutationResult result = await auth.UpdateMenuAsync(code, request, Actor(context));
            return result.Ok
                ? Results.Ok(new { menu = result.Menu })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapDelete("/api/admin/menus/{code}", async (string code, HttpContext context) =>
        {
            (bool ok, string? error, int status) = await auth.DeleteMenuAsync(code, Actor(context));
            return ok
                ? Results.Ok(new { deleted = true })
                : Results.Json(new { error }, statusCode: status);
        });

        // 兼容旧前端的扁平权限列表。
        app.MapGet("/api/admin/permissions", async () =>
        {
            List<MenuEntity> menus = await auth.ListMenusAsync();
            return Results.Ok(new { permissions = menus });
        });

        app.MapPost("/api/admin/roles/{id}/toggle", async (string id, ToggleRequest request, HttpContext context) =>
        {
            (bool ok, string? error, int status) = await auth.SetRoleEnabledAsync(
                id, request.Enabled ?? true, Actor(context));
            return ok
                ? Results.Ok(new { enabled = request.Enabled ?? true })
                : Results.Json(new { error }, statusCode: status);
        });

        app.MapPost("/api/admin/roles", async (RoleUpsertRequest request, HttpContext context) =>
        {
            (bool ok, string? error, int status, string? roleId) = await auth.CreateRoleAsync(
                request.Name,
                request.DisplayName,
                request.Description,
                Normalize(request),
                request.ParentRoleIds,
                request.DataScope,
                Actor(context));
            return ok
                ? Results.Ok(new { id = roleId })
                : Results.Json(new { error }, statusCode: status);
        });

        app.MapPut("/api/admin/roles/{id}", async (string id, RoleUpsertRequest request, HttpContext context) =>
        {
            (bool ok, string? error, int status, string? roleId) = await auth.UpdateRoleAsync(
                id,
                request.DisplayName,
                request.Description,
                Normalize(request),
                request.ParentRoleIds,
                request.DataScope,
                Actor(context));
            return ok
                ? Results.Ok(new { id = roleId })
                : Results.Json(new { error }, statusCode: status);
        });

        app.MapPost("/api/admin/roles/{id}/copy", async (string id, RoleCopyRequest request, HttpContext context) =>
        {
            (bool ok, string? error, int status, string? roleId) = await auth.CopyRoleAsync(
                id, request.Name, request.DisplayName, Actor(context));
            return ok
                ? Results.Ok(new { id = roleId })
                : Results.Json(new { error }, statusCode: status);
        });

        app.MapGet("/api/admin/roles/{id}/preview", async (string id) =>
        {
            RolePreviewResult result = await auth.PreviewRoleAsync(id);
            return result.Ok
                ? Results.Ok(new { role = result.Preview })
                : Results.Json(new { error = result.Error }, statusCode: result.StatusCode);
        });

        app.MapDelete("/api/admin/roles/{id}", async (string id, HttpContext context) =>
        {
            (bool ok, string? error, int status) = await auth.DeleteRoleAsync(id, Actor(context));
            return ok
                ? Results.Ok(new { deleted = true })
                : Results.Json(new { error }, statusCode: status);
        });

        // 认证事件与权限变更审计：只读查询，需要 system.audit 权限。
        app.MapGet("/api/admin/audit", async (string? category, string? userId, string? action, int? limit) =>
        {
            List<AuthAuditEntity> entries = await auth.QueryAuditAsync(
                category, userId, action, limit ?? 200);
            return Results.Ok(new { entries });
        });
    }

    private static object SessionPayload(AuthLoginResult result) => new
    {
        token = result.Token,
        refreshToken = result.RefreshToken,
        expiresAt = result.ExpiresAt,
        user = result.User,
        permissions = result.User!.Permissions,
        menus = result.User.Menus,
        menuTree = result.User.MenuTree,
        dataScope = result.User.DataScope,
        mustChangePassword = result.User.MustChangePassword,
    };

    private static AuthActor Actor(HttpContext context)
    {
        AuthPrincipal? principal = context.GetPrincipal();
        return principal is null
            ? AuthActor.Unknown
            : new AuthActor(principal.User.Id, principal.User.Username);
    }

    private static string ClientKey(HttpContext context)
        => context.Connection.RemoteIpAddress?.ToString() ?? "local";

    private static string? UserAgent(HttpContext context)
    {
        string value = context.Request.Headers.UserAgent.ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static List<string>? Normalize(RoleUpsertRequest request)
        => request.MenuCodes ?? request.Permissions;
}
