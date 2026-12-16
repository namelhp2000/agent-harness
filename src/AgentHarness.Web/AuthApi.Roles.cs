using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
{
    private static void MapRoleList(WebApplication app, AuthService auth)
    {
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
    }
}
