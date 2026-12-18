using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
{
    private static void MapUsers(WebApplication app, AuthService auth)
    {
        app.MapGet("/api/admin/users", async (int? page, int? pageSize, string? keyword) =>
        {
            List<AuthUserInfo> all = await auth.ListUsersAsync();
            List<AuthUserInfo> filtered = string.IsNullOrWhiteSpace(keyword)
                ? all
                : all.Where(user => ListPaging.Match(keyword, user.Username, user.DisplayName)).ToList();
            (int current, int size, int pages) = ListPaging.Resolve(page, pageSize, filtered.Count);
            List<AuthUserInfo> users = ListPaging.Slice(filtered, page, pageSize);
            return Results.Ok(new
            {
                users,
                total = filtered.Count,
                page = current,
                pageSize = ListPaging.Requested(page, pageSize) ? size : filtered.Count,
                totalPages = ListPaging.Requested(page, pageSize) ? pages : 1,
            });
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
    }
}
