using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
{
    private static void MapAudit(WebApplication app, AuthService auth)
    {
        // 认证事件与权限变更审计：只读查询，需要 system.audit 权限。
        app.MapGet("/api/admin/audit", async (string? category, string? userId, string? action, int? limit) =>
        {
            List<AuthAuditEntity> entries = await auth.QueryAuditAsync(
                category, userId, action, limit ?? 200);
            return Results.Ok(new { entries });
        });
    }
}
