using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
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

        MapUsers(app, auth);
        MapRoleList(app, auth);
        MapMenus(app, auth);
        MapRoleMutations(app, auth);
        MapAudit(app, auth);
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
