using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>认证、会话、当前用户、密码、审计、用户与角色管理 API。</summary>
internal static partial class AuthApi
{
    private static void MapMenus(WebApplication app, AuthService auth)
    {
        // 完整菜单树：角色编辑器与菜单管理页面共用，数据来自 ah_menus（数据库是权威来源）。
        app.MapGet("/api/admin/menus", async (int? page, int? pageSize, string? keyword) =>
        {
            List<MenuEntity> menus = await auth.ListMenusAsync();
            List<MenuEntity> filtered = menus;
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                Dictionary<string, MenuEntity> byCode = menus.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
                Dictionary<string, List<string>> children = menus
                    .Where(item => !string.IsNullOrWhiteSpace(item.ParentCode))
                    .GroupBy(item => item.ParentCode!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Select(item => item.Code).ToList(), StringComparer.OrdinalIgnoreCase);
                var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void AddSubtree(string code)
                {
                    if (!included.Add(code)) return;
                    if (!children.TryGetValue(code, out List<string>? childCodes)) return;
                    foreach (string child in childCodes) AddSubtree(child);
                }

                foreach (MenuEntity menu in menus.Where(item => ListPaging.Match(keyword, item.Code, item.Name, item.Route, item.Description)))
                {
                    AddSubtree(menu.Code);
                    string? parent = menu.ParentCode;
                    while (!string.IsNullOrWhiteSpace(parent) && byCode.TryGetValue(parent, out MenuEntity? ancestor))
                    {
                        included.Add(ancestor.Code);
                        parent = ancestor.ParentCode;
                    }
                }

                filtered = menus.Where(item => included.Contains(item.Code)).ToList();
            }

            IReadOnlyList<MenuNode> treeAll = MenuCatalog.BuildTreeFromEntities(filtered);
            (int current, int size, int pages) = ListPaging.Resolve(page, pageSize, treeAll.Count);
            List<MenuNode> tree = ListPaging.Slice(treeAll, page, pageSize);
            return Results.Ok(new
            {
                tree,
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
                total = treeAll.Count,
                page = current,
                pageSize = ListPaging.Requested(page, pageSize) ? size : treeAll.Count,
                totalPages = ListPaging.Requested(page, pageSize) ? pages : 1,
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
