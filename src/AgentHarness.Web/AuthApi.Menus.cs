using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
{
    private static void MapMenus(WebApplication app, AuthService auth)
    {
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
    }
}
