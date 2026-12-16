using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
{
    private static void MapRoleMutations(WebApplication app, AuthService auth)
    {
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
    }
}
