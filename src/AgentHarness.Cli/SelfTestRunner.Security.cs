using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SqlSugar;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Cli.ConsoleUi;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    private static async Task TestAuthAsync(string workRoot, string repoRoot)
    {
        const string initialPassword = "InitPass123";
        string? previous = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD");
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", initialPassword);
        string dbPath = Path.Combine(workRoot, "auth-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        using var database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Provider = "sqlite",
                ConnectionString = $"Data Source={dbPath}",
                AutoMigrate = true,
                SeedFromConfig = false,
            },
            workRoot,
            message => Console.Error.WriteLine(message));
        database.Initialize();

        try
        {
            // 菜单/角色/初始管理员统一由代码种子创建，再初始化登录服务。
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
            config.Seed.Profile = SeedProfiles.Minimal;
            await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly);

            var auth = new AuthService(database, workRoot);
            await auth.InitializeAsync();

            AuthLoginResult wrong = await auth.LoginAsync("admin", "wrong-password", "test");
            Assert(!wrong.Ok && wrong.StatusCode == 401, "错误密码应返回 401。");

            AuthLoginResult login = await auth.LoginAsync("admin", initialPassword, "test");
            Assert(login.Ok && login.Token is not null, $"默认 admin 应能登录：{login.Error}");
            Assert(login.User!.MustChangePassword, "首次登录应要求修改密码。");
            Assert(login.User.Permissions.Contains("users.create"), "admin 应拥有用户管理按钮权限。");
            Assert(login.User.MenuTree.Any(node => node.Code == "system" &&
                                                   node.Children.Any(child => child.Code == "system.users")),
                "admin 应返回包含系统管理/用户管理的菜单树。");
            Assert(login.User.MenuTree.Any(node => node.Code == "config" &&
                                                   node.Children.Any(child => child.Code == "config.agents")),
                "配置中心目录与页签应出现在菜单树中。");

            AuthPrincipal? principal = await auth.AuthenticateAsync(login.Token!);
            Assert(principal is { IsAutomation: false } && principal.User.Username == "admin", "令牌应能解析为 admin。");
            string tampered = login.Token![..^1] + (login.Token[^1] == 'A' ? "B" : "A");
            Assert(!auth.Tokens.Validate(tampered).Valid, "被篡改的令牌应校验失败。");
            auth.Tokens.Revoke(principal!.Claims.TokenId, principal.Claims.ExpiresAt);
            Assert(await auth.AuthenticateAsync(login.Token!) is null, "撤销后的令牌应失效。");

            AuthLoginResult weak = await auth.ChangePasswordAsync(login.User.Id, initialPassword, "short");
            Assert(!weak.Ok && weak.StatusCode == 400, "弱密码应被拒绝。");

            AuthLoginResult changed = await auth.ChangePasswordAsync(login.User.Id, initialPassword, "AdminPass1234");
            Assert(changed.Ok && changed.Token is not null, $"合法改密应成功：{changed.Error}");
            Assert(!changed.User!.MustChangePassword, "改密后不应再要求改密。");
            Assert(await auth.AuthenticateAsync(login.Token!) is null, "改密后旧令牌应失效。");
            Assert(await auth.AuthenticateAsync(changed.Token!) is not null, "改密后新令牌应有效。");

            List<RoleEntity> roles = await auth.ListRolesAsync();
            Assert(roles.Any(role => role.Name == "admin") &&
                   roles.Any(role => role.Name == "operator") &&
                   roles.Any(role => role.Name == "viewer"), "应初始化三个内置角色。");
            RoleEntity adminRole = roles.Single(role => role.Name == "admin");
            Assert((await auth.GetRolePermissionsAsync(adminRole.Id)).Count == MenuCatalog.AllCodes.Count,
                "admin 角色应拥有全部菜单/按钮权限码。");
            RoleEntity viewerRole = roles.Single(role => role.Name == "viewer");
            List<string> viewerPermissions = await auth.GetRolePermissionsAsync(viewerRole.Id);
            Assert(viewerPermissions.Contains("chat.use") && !viewerPermissions.Contains("agents.create"),
                "viewer 应为只读权限。");
            Assert(viewerPermissions.Contains("config.agents") && !viewerPermissions.Contains("agents.edit"),
                "viewer 可查看配置页签但不能修改。");

            (bool roleOk, string? roleError, _, string? roleId) = await auth.CreateRoleAsync(
                "auditor", "审计员", "测试角色", ["chat", "chat.use"]);
            Assert(roleOk && roleId is not null, $"创建自定义角色失败：{roleError}");
            UserMutationResult created = await auth.CreateUserAsync(
                "auditor1", "审计用户", null, [roleId!], mustChangePassword: false);
            Assert(created.Ok && !string.IsNullOrWhiteSpace(created.TemporaryPassword), "创建用户应返回临时密码。");
            AuthLoginResult auditorLogin = await auth.LoginAsync("auditor1", created.TemporaryPassword!, "test");
            Assert(auditorLogin.Ok, $"新用户应能登录：{auditorLogin.Error}");
            Assert(auditorLogin.User!.Permissions.Contains("chat") && auditorLogin.User.Permissions.Contains("chat.use") &&
                   auditorLogin.User.Permissions.All(code => code is "chat" or "chat.use"),
                "新用户权限应仅来自自定义角色。");

            // 角色启用/禁用：禁用后角色授权立即失效，启用后恢复。
            (bool disableRoleOk, string? disableRoleError, _) = await auth.SetRoleEnabledAsync(roleId!, false);
            Assert(disableRoleOk, $"禁用角色失败：{disableRoleError}");
            AuthUserInfo? roleDisabledInfo = await auth.GetUserInfoAsync(created.User!.Id);
            Assert(roleDisabledInfo is not null && roleDisabledInfo.Permissions.Count == 0,
                "禁用角色后该角色不应再产生任何权限。");
            await auth.SetRoleEnabledAsync(roleId!, true);

            (bool adminDisableOk, _, int adminDisableStatus) = await auth.SetRoleEnabledAsync(adminRole.Id, false);
            Assert(!adminDisableOk && adminDisableStatus == 409, "内置 admin 角色不应允许禁用。");

            // 用户级直接授权：allow 追加（补齐祖先），deny 优先于角色授权。
            UserGrantResult grant = await auth.SetUserGrantsAsync(created.User!.Id, ["users.view"], ["chat.use"]);
            Assert(grant.Ok, $"用户级授权失败：{grant.Error}");
            AuthUserInfo? grantedInfo = await auth.GetUserInfoAsync(created.User!.Id);
            Assert(grantedInfo is not null && grantedInfo.Permissions.Contains("users.view"),
                "用户级 allow 应追加菜单权限。");
            Assert(grantedInfo!.Permissions.Contains("system") && grantedInfo.Permissions.Contains("system.users"),
                "用户级 allow 应自动补齐祖先目录与页面。");
            Assert(!grantedInfo.Permissions.Contains("chat.use"),
                "用户级 deny 应优先于角色授权。");

            // 菜单管理：新增自定义页面 → 授予角色 → 禁用 → 删除保护 → 清理。
            MenuMutationResult customMenu = await auth.CreateMenuAsync(new MenuUpsertRequest(
                "custom.reports", "自定义报表", MenuTypes.Page, null, "/custom/reports", "config", "DataAnalysis",
                80, "自测自定义页面", true, true));
            Assert(customMenu.Ok && customMenu.Menu is { IsSystem: false }, $"新增菜单失败：{customMenu.Error}");

            MenuMutationResult duplicateMenu = await auth.CreateMenuAsync(new MenuUpsertRequest(
                "custom.reports", "重复页面", MenuTypes.Page, null, "/custom/reports2", "config", null, 0, null, true, true));
            Assert(!duplicateMenu.Ok && duplicateMenu.StatusCode == 409, "重复权限码应返回 409。");

            MenuMutationResult badButton = await auth.CreateMenuAsync(new MenuUpsertRequest(
                "custom.bad", "错误按钮", MenuTypes.Button, "system", null, null, null, 0, null, true, true));
            Assert(!badButton.Ok, "按钮挂在目录下应被拒绝。");

            (bool customRoleOk, string? customRoleError, _, string? customRoleId) = await auth.CreateRoleAsync(
                "reporter", "报表角色", "自定义页面授权", ["custom.reports"]);
            Assert(customRoleOk && customRoleId is not null, $"创建报表角色失败：{customRoleError}");
            UserMutationResult reporter = await auth.CreateUserAsync(
                "reporter1", "报表用户", null, [customRoleId!], mustChangePassword: false);
            Assert(reporter.Ok, $"创建报表用户失败：{reporter.Error}");
            AuthUserInfo? reporterInfo = await auth.GetUserInfoAsync(reporter.User!.Id);
            Assert(reporterInfo is not null && reporterInfo.Permissions.Contains("custom.reports"),
                "自定义菜单应能通过数据库授权并出现在有效权限中。");

            MenuMutationResult disabledMenu = await auth.UpdateMenuAsync("custom.reports", new MenuUpsertRequest(
                null, null, null, null, null, null, null, null, null, null, false));
            Assert(disabledMenu.Ok, $"禁用菜单失败：{disabledMenu.Error}");
            AuthUserInfo? disabledMenuInfo = await auth.GetUserInfoAsync(reporter.User.Id);
            Assert(disabledMenuInfo is not null && !disabledMenuInfo.Permissions.Contains("custom.reports"),
                "禁用菜单后其权限应立即失效。");

            (bool deleteMenuOk, string? deleteMenuError, int deleteMenuStatus) = await auth.DeleteMenuAsync("custom.reports");
            Assert(!deleteMenuOk && deleteMenuStatus == 409,
                $"被角色引用的菜单应禁止删除（实际 {deleteMenuStatus} {deleteMenuError}）。");
            (bool deleteSystemOk, _, int deleteSystemStatus) = await auth.DeleteMenuAsync("chat");
            Assert(!deleteSystemOk && deleteSystemStatus == 409, "系统内置菜单应禁止删除。");

            await auth.UpdateUserAsync(login.User.Id, reporter.User.Id, null, true, []);
            await auth.DeleteRoleAsync(customRoleId!);
            (bool cleanDeleteOk, string? cleanDeleteError, _) = await auth.DeleteMenuAsync("custom.reports");
            Assert(cleanDeleteOk, $"解除引用后应能删除自定义菜单：{cleanDeleteError}");

            // 只授予按钮码时，服务端应自动补齐祖先页面与目录。
            (bool leafOk, string? leafError, _, string? leafRoleId) = await auth.CreateRoleAsync(
                "leafonly", "叶子角色", "只授予删除按钮", ["agents.delete"]);
            Assert(leafOk && leafRoleId is not null, $"创建叶子角色失败：{leafError}");
            IReadOnlyList<string> leafMenus = await auth.GetRolePermissionsAsync(leafRoleId!);
            Assert(leafMenus.Contains("config") && leafMenus.Contains("config.agents") && leafMenus.Contains("agents.delete"),
                "只授予按钮码时应补齐目录与页面祖先。");

            (bool copyOk, string? copyError, _, string? copyId) = await auth.CopyRoleAsync(leafRoleId!, "leafcopy", "叶子副本");
            Assert(copyOk && copyId is not null, $"复制角色失败：{copyError}");
            RolePreviewResult preview = await auth.PreviewRoleAsync(copyId!);
            Assert(preview.Ok && preview.Preview!.Codes.Contains("agents.delete") && preview.Preview.Tree.Count > 0,
                "复制出的角色应保留权限并返回预览树。");

            UserMutationResult disabled = await auth.UpdateUserAsync(
                login.User.Id, created.User!.Id, null, false, null);
            Assert(disabled.Ok, $"禁用用户失败：{disabled.Error}");
            AuthLoginResult disabledLogin = await auth.LoginAsync("auditor1", created.TemporaryPassword!, "test");
            Assert(!disabledLogin.Ok && disabledLogin.StatusCode == 403, "禁用用户登录应返回 403。");

            (bool builtinDelete, _, int builtinStatus) = await auth.DeleteRoleAsync(adminRole.Id);
            Assert(!builtinDelete && builtinStatus == 400, "内置角色不应允许删除。");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previous);
        }
    }

}
