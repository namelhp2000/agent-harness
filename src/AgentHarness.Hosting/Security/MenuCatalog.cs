using AgentHarness.Data;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Seed.Seeds;

namespace AgentHarness.Hosting.Security;

/// <summary>菜单节点类型：目录（分组）/ 页面（可路由）/ 按钮（操作权限）。</summary>
public static class MenuTypes
{
    public const string Directory = "directory";
    public const string Page = "page";
    public const string Button = "button";
}

/// <summary>
/// 菜单定义。菜单即权限：页面码控制“能否进入页面”，按钮码控制“能否执行操作”，
/// 目录码仅用于分组与树形结构（授予子节点时自动补齐祖先）。
/// </summary>
public sealed record MenuDefinition(
    string Code,
    string Name,
    string Type,
    string? ParentCode,
    string? Route,
    string? Component,
    string? Icon,
    int Sort,
    string Description)
{
    public bool Visible => this.Type != MenuTypes.Button;
}

/// <summary>下发给前端的菜单树节点（只包含当前用户被授予的节点）。</summary>
public sealed record MenuNode(
    string Code,
    string Name,
    string Type,
    string? Route,
    string? Component,
    string? Icon,
    int Sort,
    string? ParentCode,
    string Description,
    IReadOnlyList<MenuNode> Children,
    bool Visible = true,
    bool Enabled = true,
    bool IsSystem = true);

/// <summary>
/// 菜单/权限目录：后端唯一定义源，启动时同步到 ah_menus 表，角色通过 ah_role_menus 关联。
/// 借鉴若依（RuoYi）的 sys_menu + sys_role_menu 模型：目录/菜单/按钮三级，
/// 以及 vue-element-admin 的“权限码 → 动态路由 + 侧边栏 + 按钮显隐”模式。
/// 与若依不同的是：这里不做“按钮也建一条路由”，页面码与按钮码共用同一命名空间，
/// 后端中间件按“方法 + 路径”映射到按钮码，前端按同一份码渲染。
/// </summary>
public static class MenuCatalog
{
    private static readonly object Gate = new();
    private static IReadOnlyList<MenuDefinition> _all = [];
    private static IReadOnlyList<BuiltinRoleDefinition> _roles = [];
    private static Dictionary<string, MenuDefinition> _byCode =
        new(StringComparer.OrdinalIgnoreCase);
    private static bool _initialized;

    /// <summary>
    /// 从核心层代码种子（<see cref="CoreMenuSeed"/> / <see cref="CoreRoleSeed"/>）装配菜单与内置角色。
    /// 菜单/角色只有这一份定义源，种子执行器与登录初始化都调用它。
    /// </summary>
    public static void Initialize()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            Apply(CoreMenuSeed.Create(), CoreRoleSeed.Definitions);
        }
    }

    /// <summary>使用已加载的代码种子数据装配菜单目录，避免重复构造。</summary>
    public static void InitializeFrom(
        IReadOnlyList<MenuEntity> menus,
        IReadOnlyList<BuiltinRoleSeed> roles)
    {
        lock (Gate)
        {
            Apply(menus, roles);
        }
    }

    private static void Apply(
        IReadOnlyList<MenuEntity> menus,
        IReadOnlyList<BuiltinRoleSeed> roles)
    {
        _all = menus
            .Select(item => new MenuDefinition(
                item.Code,
                item.Name,
                item.Type,
                item.ParentCode,
                item.Route,
                item.Component,
                item.Icon,
                item.Sort,
                item.Description ?? string.Empty))
            .OrderBy(item => item.Sort)
            .ThenBy(item => item.Code, StringComparer.Ordinal)
            .ToList();
        _byCode = _all.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
        _initialized = true;
        _roles = roles
            .Select(item => new BuiltinRoleDefinition(
                item.Name,
                item.DisplayName,
                item.Description,
                Expand(item.Menus, out _)))
            .ToList();
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        Initialize();
    }

    public static IReadOnlyList<MenuDefinition> All
    {
        get
        {
            EnsureInitialized();
            return _all;
        }
    }

    public static bool IsKnown(string code) => _byCode.ContainsKey(code);

    public static MenuDefinition? Find(string code)
        => _byCode.TryGetValue(code, out MenuDefinition? definition) ? definition : null;

    public static bool IsPage(string code) => Find(code)?.Type == MenuTypes.Page;

    /// <summary>页面节点（用于动态路由生成）。</summary>
    public static IReadOnlyList<MenuDefinition> Pages
        => All.Where(item => item.Type == MenuTypes.Page).ToList();

    /// <summary>某节点的祖先链（由近到远）。</summary>
    public static IReadOnlyList<string> Ancestors(string code)
    {
        var result = new List<string>();
        string? current = Find(code)?.ParentCode;
        while (!string.IsNullOrEmpty(current) && !result.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(current);
            current = Find(current)?.ParentCode;
        }

        return result;
    }

    /// <summary>
    /// 规范化一组权限码：去掉未知码，并自动补齐所有祖先目录/页面，
    /// 保证“授予按钮 ⇒ 页面与目录必然可见”，与前端 el-tree 的半选语义一致。
    /// </summary>
    public static IReadOnlyList<string> Expand(IEnumerable<string>? codes, out IReadOnlyList<string>? unknown)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();
        foreach (string code in codes ?? [])
        {
            string value = (code ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (!IsKnown(value))
            {
                if (!invalid.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    invalid.Add(value);
                }

                continue;
            }

            result.Add(value);
            foreach (string ancestor in Ancestors(value))
            {
                result.Add(ancestor);
            }

            // 能操作必能查看：授予任一按钮时自动补上同页面的读取码。
            string? read = ReadCodeFor(value);
            if (read is not null)
            {
                result.Add(read);
            }
        }

        unknown = invalid.Count == 0 ? null : invalid;
        return All.Where(item => result.Contains(item.Code)).Select(item => item.Code).ToList();
    }

    /// <summary>
    /// 生成菜单树。granted 为 null 表示全量（管理端权限树预览）；
    /// 否则只保留被授予的节点，且父节点因 Expand 已在集合中。
    /// </summary>
    public static IReadOnlyList<MenuNode> BuildTree(IEnumerable<string>? granted)
    {
        HashSet<string>? allowed = granted is null
            ? null
            : new HashSet<string>(Expand(granted, out _), StringComparer.OrdinalIgnoreCase);

        List<MenuDefinition> nodes = All
            .Where(item => allowed is null || allowed.Contains(item.Code))
            .OrderBy(item => item.Sort)
            .ToList();
        var byCode = nodes.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);

        MenuNode Build(MenuDefinition definition)
        {
            List<MenuNode> children = nodes
                .Where(item => string.Equals(item.ParentCode, definition.Code, StringComparison.OrdinalIgnoreCase))
                .Select(Build)
                .ToList();
            return new MenuNode(
                definition.Code,
                definition.Name,
                definition.Type,
                definition.Route,
                definition.Component,
                definition.Icon,
                definition.Sort,
                definition.ParentCode,
                definition.Description,
                children);
        }

        return nodes
            .Where(item => string.IsNullOrEmpty(item.ParentCode) || !byCode.ContainsKey(item.ParentCode))
            .Select(Build)
            .ToList();
    }

    public static IReadOnlyList<string> AllCodes
        => All.Select(item => item.Code).ToList();

    /// <summary>
    /// 用数据库中的菜单行构造菜单树（数据库是权威来源，因此改名/排序/显隐都以表为准）。
    /// allowed 为 null 表示全量；否则只保留集合内的节点。
    /// </summary>
    public static IReadOnlyList<MenuNode> BuildTreeFromEntities(
        IReadOnlyList<MenuEntity> menus,
        IReadOnlyCollection<string>? allowed = null)
    {
        HashSet<string>? filter = allowed is null
            ? null
            : new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        List<MenuEntity> nodes = menus
            .Where(item => filter is null || filter.Contains(item.Code))
            .OrderBy(item => item.Sort)
            .ThenBy(item => item.Code, StringComparer.Ordinal)
            .ToList();
        var byCode = nodes.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);

        MenuNode Build(MenuEntity entity)
        {
            List<MenuNode> children = nodes
                .Where(item => string.Equals(item.ParentCode, entity.Code, StringComparison.OrdinalIgnoreCase))
                .Select(Build)
                .ToList();
            return new MenuNode(
                entity.Code,
                entity.Name,
                entity.Type,
                entity.Route,
                entity.Component,
                entity.Icon,
                entity.Sort,
                entity.ParentCode,
                entity.Description ?? string.Empty,
                children,
                entity.Visible,
                entity.Enabled,
                entity.IsSystem);
        }

        return nodes
            .Where(item => string.IsNullOrEmpty(item.ParentCode) || !byCode.ContainsKey(item.ParentCode))
            .Select(Build)
            .ToList();
    }

    /// <summary>
    /// 以数据库菜单为准做规范化：补齐祖先、按页面补读取码、剔除未知码。
    /// 与 <see cref="Expand"/> 的区别是允许菜单管理里新建的自定义节点参与授权。
    /// </summary>
    public static IReadOnlyList<string> ExpandWithEntities(
        IReadOnlyList<MenuEntity> menus,
        IEnumerable<string>? codes,
        out IReadOnlyList<string>? unknown)
    {
        var byCode = menus.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();

        foreach (string raw in codes ?? [])
        {
            string value = (raw ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (!byCode.TryGetValue(value, out MenuEntity? entity))
            {
                if (!invalid.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    invalid.Add(value);
                }

                continue;
            }

            result.Add(entity.Code);
            string? parent = entity.ParentCode;
            int guard = 0;
            while (!string.IsNullOrEmpty(parent) && guard++ < 32)
            {
                if (!byCode.TryGetValue(parent, out MenuEntity? parentEntity))
                {
                    break;
                }

                result.Add(parentEntity.Code);
                parent = parentEntity.ParentCode;
            }

            // 能操作必能查看：授予按钮时补同页面的读取码（仅当该页配置了读取码）。
            string? buttonParent = entity.ParentCode;
            if (entity.Type == MenuTypes.Button &&
                !string.IsNullOrEmpty(buttonParent) &&
                PageReadCodes.TryGetValue(buttonParent, out string? read) &&
                read is not null &&
                byCode.ContainsKey(read))
            {
                result.Add(read);
            }
        }

        unknown = invalid.Count == 0 ? null : invalid;
        return menus
            .Where(item => result.Contains(item.Code))
            .OrderBy(item => item.Sort)
            .ThenBy(item => item.Code, StringComparer.Ordinal)
            .Select(item => item.Code)
            .ToList();
    }

    // ---------------- 内置角色 ----------------

    public sealed record BuiltinRoleDefinition(
        string Name, string DisplayName, string Description, IReadOnlyList<string> Menus);

    private static readonly string[] ConfigPages =
    [
        "config", "config.agents", "config.models", "config.tools", "config.mcp", "config.skills",
        "config.dicts", "config.params",
    ];

    /// <summary>页面码 → 读取（查看）按钮码。用于“能操作必能查看”的自动补齐。</summary>
    public static IReadOnlyDictionary<string, string> PageReadCodes { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["chat"] = "chat.use",
            ["config.agents"] = "agents.view",
            ["config.models"] = "models.view",
            ["config.tools"] = "tools.view",
            ["config.mcp"] = "mcp.view",
            ["config.skills"] = "skills.view",
            ["config.dicts"] = "dicts.view",
            ["config.params"] = "params.view",
            ["system.users"] = "users.view",
            ["system.menus"] = "menus.view",
            ["system.roles"] = "roles.view",
            ["system.maintenance"] = "system.database",
            ["system.logs"] = "logs.view",
            ["system.notices"] = "notices.view",
        };

    /// <summary>某个按钮对应的读取码；非按钮或页面无读取码时返回 null。</summary>
    public static string? ReadCodeFor(string code)
    {
        MenuDefinition? definition = Find(code);
        if (definition is null || definition.Type != MenuTypes.Button || string.IsNullOrEmpty(definition.ParentCode))
        {
            return null;
        }

        return PageReadCodes.TryGetValue(definition.ParentCode, out string? read) &&
               !string.Equals(read, code, StringComparison.OrdinalIgnoreCase)
            ? read
            : null;
    }

    public static IReadOnlyList<BuiltinRoleDefinition> BuiltinRoles
    {
        get
        {
            EnsureInitialized();
            return _roles;
        }
    }

    /// <summary>内置角色的菜单集合；未知角色返回空集合。</summary>
    public static IReadOnlyList<string> BuiltinMenus(string roleName)
        => BuiltinRoles.FirstOrDefault(item =>
                string.Equals(item.Name, roleName, StringComparison.OrdinalIgnoreCase))?.Menus ?? [];

    /// <summary>旧版权限码 → 新菜单码，用于升级既有数据库中的自定义角色。</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> LegacyMap { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["menu.chat"] = ["chat", "chat.use"],
            ["menu.config"] = [.. ConfigPages, "agents.view", "models.view", "tools.view", "mcp.view", "skills.view", "dicts.view", "params.view"],
            ["menu.profile"] = ["profile"],
            ["menu.users"] = ["system", "system.users", "users.view"],
            ["menu.roles"] = ["system", "system.roles", "roles.view"],
            ["chat.use"] = ["chat.use"],
            ["chat.approve"] = ["chat.approve"],
            ["config.view"] = [.. ConfigPages, "agents.view", "models.view", "tools.view", "mcp.view", "skills.view", "dicts.view", "params.view"],
            ["agents.manage"] = ["agents.view", "agents.create", "agents.edit", "agents.delete", "agents.toggle", "agents.default"],
            ["models.manage"] = ["models.view", "models.create", "models.edit", "models.delete", "models.toggle", "models.default"],
            ["tools.manage"] = ["tools.view", "tools.create", "tools.edit", "tools.delete", "tools.toggle"],
            ["mcp.manage"] = ["mcp.view", "mcp.create", "mcp.edit", "mcp.delete", "mcp.toggle"],
            ["mcp.debug"] = ["mcp.debug"],
            ["skills.manage"] = ["skills.view", "skills.create", "skills.edit", "skills.delete", "skills.toggle", "skills.import", "skills.export"],
            ["skills.browse"] = ["skills.browse"],
            ["skills.export"] = ["skills.export"],
            ["approval.manage"] = ["approval.mode", "approval.rules"],
            ["users.manage"] = ["system", "system.users", "users.view", "users.create", "users.edit", "users.reset", "users.toggle"],
            ["roles.manage"] = ["system", "system.roles", "roles.view", "roles.create", "roles.edit", "roles.delete", "roles.copy"],
            ["system.manage"] =
            [
                "system", "system.maintenance",
                "system.database", "system.database.probe", "system.reseed", "system.reload", "system.audit",
            ],
        };
}
