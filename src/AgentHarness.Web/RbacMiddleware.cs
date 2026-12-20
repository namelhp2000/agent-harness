using System.Security.Cryptography;
using System.Text;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>接口所需权限：满足其中任意一个码即可通过（用于“多个页面都能读取”的共享接口）。</summary>
public sealed record PermissionRequirement(IReadOnlyList<string> Codes)
{
    public string Display => string.Join(" | ", this.Codes);
}

/// <summary>
/// 认证 + RBAC 中间件。
/// 借鉴 ASP.NET Core 的“认证中间件 + Policy 授权”分层：先确认身份，再按“方法 + 路径”映射到权限码。
/// 每个接口绑定到菜单目录中的页面码或按钮码（与前端 can() 使用同一份码），
/// 读接口通常用页面码，写接口用按钮码，因此前端隐藏按钮与服务端 403 完全同源。
/// 保留 HARNESS_WEB_TOKEN 作为自动化令牌（拥有全部权限），保证既有 CI/脚本可继续使用。
/// </summary>
public static class RbacMiddleware
{
    public const string PrincipalKey = "harness.auth";

    private static readonly string[] ConfigViews =
    [
        "agents.view", "models.view", "tools.view", "mcp.view", "skills.view",
    ];

    public static void UseHarnessAuth(
        this WebApplication app,
        AuthService auth,
        string? automationToken,
        IHarnessLogger logger)
    {
        bool hasAutomationToken = !string.IsNullOrWhiteSpace(automationToken);
        byte[] automationBytes = hasAutomationToken ? Encoding.UTF8.GetBytes(automationToken!) : [];

        app.Use(async (context, next) =>
        {
            PathString path = context.Request.Path;
            if (!path.StartsWithSegments("/api") ||
                path.StartsWithSegments("/api/health") ||
                path.StartsWithSegments("/api/auth/login") ||
                path.StartsWithSegments("/api/auth/refresh"))
            {
                await next().ConfigureAwait(false);
                return;
            }

            // 数据库未启用且未配置自动化令牌时保持旧的本地开发模式。
            if (!auth.Enabled && !hasAutomationToken)
            {
                await next().ConfigureAwait(false);
                return;
            }

            string provided = ReadToken(context);
            if (hasAutomationToken && FixedTimeEquals(provided, automationBytes))
            {
                context.Items[PrincipalKey] = AutomationPrincipal();
                RequestLogScope.StampUser("automation", "automation");
                await next().ConfigureAwait(false);
                return;
            }

            AuthPrincipal? principal = auth.Enabled ? await auth.AuthenticateAsync(provided) : null;
            if (principal is null)
            {
                logger.Debug("auth", $"401 {context.Request.Method} {path}");
                await WriteErrorAsync(context, 401, "未授权：请先登录或提供有效令牌。", "unauthorized");
                return;
            }

            context.Items[PrincipalKey] = principal;
            RequestLogScope.StampUser(principal.User.Id, principal.User.Username);

            // 首次登录/重置密码后只允许访问认证相关 API，避免绕过强制改密。
            if (principal.User.MustChangePassword && !path.StartsWithSegments("/api/auth"))
            {
                await WriteErrorAsync(context, 403, "首次登录需要先修改密码。", "password_change_required");
                return;
            }

            PermissionRequirement? required = RequiredPermission(context.Request.Method, path);
            if (required is null &&
                !path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/api/notifications", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/api/dicts", StringComparison.OrdinalIgnoreCase) &&
                !path.StartsWithSegments("/api/system/params", StringComparison.OrdinalIgnoreCase))
            {
                // 默认拒绝：新接口必须先登记权限码，避免“忘记加鉴权”导致裸奔。
                // /api/auth、/api/notifications、/api/dicts、/api/system/params 例外：
                // 登录后即可访问，数据范围在接口内部按当前用户/可见性收敛。
                logger.Warn("auth", $"403 {context.Request.Method} {path} 未登记权限码（默认拒绝）");
                await WriteErrorAsync(
                    context,
                    403,
                    "该接口尚未登记权限码，已按默认拒绝处理。",
                    "unmapped_endpoint");
                return;
            }

            if (required is not null &&
                !required.Codes.Any(code =>
                    principal.User.Permissions.Contains(code, StringComparer.OrdinalIgnoreCase)))
            {
                logger.Debug("auth", $"403 {context.Request.Method} {path} 需要 {required.Display}");
                await WriteErrorAsync(
                    context,
                    403,
                    $"无权限执行该操作（需要 {required.Display}）。",
                    "forbidden",
                    required.Display);
                return;
            }

            await next().ConfigureAwait(false);
        });
    }

    public static AuthPrincipal? GetPrincipal(this HttpContext context)
        => context.Items.TryGetValue(PrincipalKey, out object? value) ? value as AuthPrincipal : null;

    /// <summary>按“方法 + 路径”解析所需权限码；null 表示只需登录。</summary>
    public static PermissionRequirement? RequiredPermission(string method, PathString path)
    {
        string value = path.Value ?? string.Empty;
        bool read = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        bool post = HttpMethods.IsPost(method);

        static PermissionRequirement Any(params string[] codes) => new(codes);

        // ---------------- 菜单 / 权限树：角色编辑器与菜单管理共用一个读接口 ----------------
        if (value.StartsWith("/api/admin/menus", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/api/admin/permissions", StringComparison.OrdinalIgnoreCase))
        {
            if (read || value.StartsWith("/api/admin/permissions", StringComparison.OrdinalIgnoreCase))
            {
                return Any("roles.view", "menus.view");
            }

            if (post && value.Equals("/api/admin/menus", StringComparison.OrdinalIgnoreCase))
            {
                return Any("menus.create");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("menus.delete");
            }

            return Any("menus.edit");
        }

        // ---------------- 用户 / 角色 ----------------
        if (value.StartsWith("/api/admin/users", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("users.view");
            }

            if (value.EndsWith("/grants", StringComparison.OrdinalIgnoreCase))
            {
                return Any("users.grant");
            }

            if (value.EndsWith("/reset-password", StringComparison.OrdinalIgnoreCase))
            {
                return Any("users.reset");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("users.toggle");
            }

            return post && value.Equals("/api/admin/users", StringComparison.OrdinalIgnoreCase)
                ? Any("users.create")
                : Any("users.edit");
        }

        if (value.StartsWith("/api/admin/roles", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("roles.view");
            }

            if (value.EndsWith("/copy", StringComparison.OrdinalIgnoreCase))
            {
                return Any("roles.copy");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("roles.toggle");
            }

            if (post && value.Equals("/api/admin/roles", StringComparison.OrdinalIgnoreCase))
            {
                return Any("roles.create");
            }

            return HttpMethods.IsDelete(method) ? Any("roles.delete") : Any("roles.edit");
        }

        // ---------------- 多智能体：团队配置与运行 ----------------
        if (value.StartsWith("/api/teams", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("teams.view");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("teams.delete");
            }

            return post && value.Equals("/api/teams", StringComparison.OrdinalIgnoreCase)
                ? Any("teams.create")
                : Any("teams.edit");
        }

        if (value.StartsWith("/api/team-runs", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("teams.view");
            }

            if (value.EndsWith("/cancel", StringComparison.OrdinalIgnoreCase))
            {
                return Any("teams.cancel");
            }

            return Any("teams.run");
        }

        // ---------------- 配置中心：读=页面码，写=按钮码 ----------------
        if (value.StartsWith("/api/admin/sandbox", StringComparison.OrdinalIgnoreCase))
        {
            // 沙箱属于工具配置：查看/编辑分别复用 tools.view / tools.edit，避免额外权限码漂移。
            return read ? Any("tools.view") : Any("tools.edit");
        }

        if (value.StartsWith("/api/admin/session-events", StringComparison.OrdinalIgnoreCase))
        {
            // 事件回放属于审计；回填/迁移写库，复用 system.reseed。
            return post ? Any("system.reseed") : Any("system.audit");
        }

        if (value.StartsWith("/api/admin/agents", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("agents.view");
            }

            if (value.EndsWith("/default", StringComparison.OrdinalIgnoreCase))
            {
                return Any("agents.default");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("agents.toggle");
            }

            // 复制会新建一条档案，语义上属于创建：只授予 agents.edit 不能绕过创建权限。
            if (post && value.EndsWith("/duplicate", StringComparison.OrdinalIgnoreCase))
            {
                return Any("agents.create");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("agents.delete");
            }

            return post && value.Equals("/api/admin/agents", StringComparison.OrdinalIgnoreCase)
                ? Any("agents.create")
                : Any("agents.edit");
        }

        if (value.StartsWith("/api/admin/models", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("models.view");
            }

            if (value.EndsWith("/test", StringComparison.OrdinalIgnoreCase))
            {
                // 保存前/保存后测试连接：查看、新增、编辑权限均可触发，不写入数据库。
                return Any("models.view", "models.create", "models.edit");
            }

            if (value.EndsWith("/default", StringComparison.OrdinalIgnoreCase))
            {
                return Any("models.default");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("models.toggle");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("models.delete");
            }

            return post && value.Equals("/api/admin/models", StringComparison.OrdinalIgnoreCase)
                ? Any("models.create")
                : Any("models.edit");
        }

        if (value.StartsWith("/api/admin/tools", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("tools.view");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("tools.toggle");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("tools.delete");
            }

            return post && value.Equals("/api/admin/tools", StringComparison.OrdinalIgnoreCase)
                ? Any("tools.create")
                : Any("tools.edit");
        }

        if (value.StartsWith("/api/admin/mcp-servers", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("mcp.view");
            }

            if (value.StartsWith("/api/admin/mcp-servers/import", StringComparison.OrdinalIgnoreCase))
            {
                return Any("mcp.create");
            }

            if (value.Equals("/api/admin/mcp-servers/test", StringComparison.OrdinalIgnoreCase))
            {
                return Any("mcp.test", "mcp.debug");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("mcp.toggle");
            }

            if (value.EndsWith("/debug", StringComparison.OrdinalIgnoreCase))
            {
                // 该端点只做一次连接 + tools/list 测试；保留 mcp.debug 兼容旧角色。
                return Any("mcp.test", "mcp.debug");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("mcp.delete");
            }

            return post && value.Equals("/api/admin/mcp-servers", StringComparison.OrdinalIgnoreCase)
                ? Any("mcp.create")
                : Any("mcp.edit");
        }

        if (value.StartsWith("/api/admin/skills", StringComparison.OrdinalIgnoreCase))
        {
            if (value.StartsWith("/api/admin/skills/toggle/", StringComparison.OrdinalIgnoreCase))
            {
                return Any("skills.toggle");
            }

            if (value.StartsWith("/api/admin/skills/import", StringComparison.OrdinalIgnoreCase))
            {
                return Any("skills.import");
            }

            // 预览是只读接口，但入口属于“新增/导入”，因此与导入或新增同权，而不是跟随 edit。
            if (value.StartsWith("/api/admin/skills/preview", StringComparison.OrdinalIgnoreCase))
            {
                return Any("skills.create", "skills.import");
            }

            // 导出是 GET，但会下载完整技能包，单独用 skills.export 控制，避免 skills.view 顺带获得导出权。
            if (value.StartsWith("/api/admin/skills/", StringComparison.OrdinalIgnoreCase) &&
                value.EndsWith("/export", StringComparison.OrdinalIgnoreCase))
            {
                return Any("skills.export");
            }

            if (read)
            {
                return Any("skills.view");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("skills.delete");
            }

            return post && value.Equals("/api/admin/skills", StringComparison.OrdinalIgnoreCase)
                ? Any("skills.create")
                : Any("skills.edit");
        }

        // ---------------- 字典管理 ----------------
        if (value.StartsWith("/api/admin/dicts", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("dicts.view");
            }

            if (value.EndsWith("/toggle", StringComparison.OrdinalIgnoreCase))
            {
                return Any("dicts.toggle");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("dicts.delete");
            }

            return post &&
                   (value.Equals("/api/admin/dicts/types", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("/api/admin/dicts/items", StringComparison.OrdinalIgnoreCase))
                ? Any("dicts.create")
                : Any("dicts.edit");
        }

        // ---------------- 系统参数 ----------------
        if (value.StartsWith("/api/admin/sys-params", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("params.view");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("params.delete");
            }

            return post && value.Equals("/api/admin/sys-params", StringComparison.OrdinalIgnoreCase)
                ? Any("params.create")
                : Any("params.edit");
        }

        // ---------------- 系统维护 ----------------
        if (value.StartsWith("/api/admin/database", StringComparison.OrdinalIgnoreCase))
        {
            if (value.EndsWith("/transaction-probe", StringComparison.OrdinalIgnoreCase))
            {
                return Any("system.database.probe");
            }

            if (value.EndsWith("/reseed", StringComparison.OrdinalIgnoreCase) ||
                value.Contains("/seed", StringComparison.OrdinalIgnoreCase))
            {
                return Any("system.reseed");
            }

            return Any("system.database");
        }

        // ---------------- 日志中心：查看 / 导出 / 清理 三权分立 ----------------
        if (value.StartsWith("/api/admin/logs", StringComparison.OrdinalIgnoreCase))
        {
            if (value.EndsWith("/export", StringComparison.OrdinalIgnoreCase))
            {
                return Any("logs.export");
            }

            if (value.EndsWith("/cleanup", StringComparison.OrdinalIgnoreCase) ||
                value.EndsWith("/probe", StringComparison.OrdinalIgnoreCase))
            {
                return Any("logs.clean");
            }

            return Any("logs.view");
        }

        if (value.StartsWith("/api/admin/seed", StringComparison.OrdinalIgnoreCase))
        {
            return Any("system.reseed");
        }

        if (value.StartsWith("/api/admin/audit", StringComparison.OrdinalIgnoreCase))
        {
            return Any("system.audit");
        }

        if (value.StartsWith("/api/admin/reload", StringComparison.OrdinalIgnoreCase))
        {
            return Any("system.reload");
        }

        // 待应用配置提示：配置页可见即可查看；清理入口沿用系统维护权限。
        if (value.Equals("/api/admin/config/pending", StringComparison.OrdinalIgnoreCase))
        {
            return Any(ConfigViews);
        }

        if (value.StartsWith("/api/admin/retention", StringComparison.OrdinalIgnoreCase))
        {
            return Any("system.maintenance");
        }

        if (value.StartsWith("/api/admin/metrics", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/api/admin/multi-instance", StringComparison.OrdinalIgnoreCase))
        {
            // 性能快照/多实例诊断只读，沿用系统维护的查看权限（与数据库诊断同源）。
            return Any("system.database");
        }

        if (value.StartsWith("/api/admin/plugins", StringComparison.OrdinalIgnoreCase))
        {
            return Any(ConfigViews);
        }

        // ---------------- 站内公告管理 ----------------
        if (value.StartsWith("/api/admin/notifications", StringComparison.OrdinalIgnoreCase))
        {
            if (read)
            {
                return Any("notices.view");
            }

            if (HttpMethods.IsDelete(method))
            {
                return Any("notices.delete");
            }

            return post && value.Equals("/api/admin/notifications", StringComparison.OrdinalIgnoreCase)
                ? Any("notices.create")
                : Any("notices.edit");
        }

        if (value.StartsWith("/api/admin", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // ---------------- 认证会话：登录即可访问，权限码不参与 ----------------
        if (value.StartsWith("/api/auth", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // ---------------- 站内通知：任何登录用户只能读写自己的通知 ----------------
        if (value.StartsWith("/api/notifications", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // ---------------- 通用接口 ----------------
        if (value.Equals("/api/config", StringComparison.OrdinalIgnoreCase))
        {
            return Any(ConfigViews);
        }

        if (value.StartsWith("/api/approval-mode", StringComparison.OrdinalIgnoreCase))
        {
            return Any("approval.mode");
        }

        // 自己的审批规则：登录且可对话即可查看/撤销（global 在接口内仍要求 approval.rules）。
        if (value.StartsWith("/api/approval-rules/mine", StringComparison.OrdinalIgnoreCase))
        {
            return Any("chat.use");
        }

        if (value.StartsWith("/api/approval-rules", StringComparison.OrdinalIgnoreCase))
        {
            return Any("approval.rules");
        }

        if (value.StartsWith("/api/approvals", StringComparison.OrdinalIgnoreCase))
        {
            return Any(read ? "chat.use" : "chat.approve");
        }

        if (value.StartsWith("/api/commands", StringComparison.OrdinalIgnoreCase))
        {
            return Any("chat.use");
        }

        if (value.StartsWith("/api/hooks", StringComparison.OrdinalIgnoreCase))
        {
            return Any(ConfigViews);
        }

        if (value.StartsWith("/api/skills", StringComparison.OrdinalIgnoreCase))
        {
            return Any("skills.browse");
        }

        if (value.StartsWith("/api/mcp", StringComparison.OrdinalIgnoreCase))
        {
            return Any("mcp.debug");
        }

        if (value.StartsWith("/api/chat", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/api/sessions", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/api/background-tasks", StringComparison.OrdinalIgnoreCase))
        {
            return Any("chat.use");
        }

        if (value.StartsWith("/api/agents", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("/api/meta", StringComparison.OrdinalIgnoreCase))
        {
            return Any(["chat.use", .. ConfigViews]);
        }

        return null;
    }

    private static string ReadToken(HttpContext context)
    {
        string provided = context.Request.Headers.Authorization.ToString();
        if (provided.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            provided = provided[7..];
        }

        if (string.IsNullOrWhiteSpace(provided))
        {
            provided = context.Request.Headers["X-Harness-Token"].ToString();
        }

        return provided.Trim();
    }

    private static bool FixedTimeEquals(string provided, byte[] expected)
    {
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        byte[] actual = Encoding.UTF8.GetBytes(provided);
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static AuthPrincipal AutomationPrincipal()
    {
        IReadOnlyList<string> all = MenuCatalog.AllCodes;
        var info = new AuthUserInfo(
            "automation",
            "automation",
            "自动化令牌",
            true,
            false,
            ["automation"],
            ["automation"],
            all,
            all,
            MenuCatalog.BuildTree(null),
            null);
        return new AuthPrincipal(info, null!, IsAutomation: true);
    }

    private static async Task WriteErrorAsync(
        HttpContext context,
        int status,
        string message,
        string code,
        string? permission = null)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error = message, code, permission }).ConfigureAwait(false);
    }
}
