using AgentHarness.Data;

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
    public static IReadOnlyList<MenuDefinition> All { get; } =
    [
        // ---------------- 页面：对话 ----------------
        new("chat", "对话工作台", MenuTypes.Page, null, "/chat", "chat", "ChatDotRound", 10,
            "进入对话、会话与审批界面"),
        new("chat.use", "使用对话", MenuTypes.Button, "chat", null, null, null, 0,
            "创建会话、发送消息、读取历史、插话"),
        new("chat.approve", "处理审批", MenuTypes.Button, "chat", null, null, null, 2,
            "允许或拒绝工具调用审批"),
        new("approval.mode", "切换审批模式", MenuTypes.Button, "chat", null, null, null, 3,
            "切换 readonly / all / deny 审批模式"),
        new("approval.rules", "维护审批规则", MenuTypes.Button, "chat", null, null, null, 4,
            "新增或删除审批白/黑名单规则"),

        // ---------------- 目录：配置中心 ----------------
        new("config", "配置中心", MenuTypes.Directory, null, null, null, "Setting", 20,
            "智能体、模型、工具、MCP 与技能配置"),
        new("config.agents", "智能体", MenuTypes.Page, "config", "/config/agents", "config", "Cpu", 21,
            "为每个智能体绑定模型、指令与能力范围"),
        new("agents.view", "查看智能体", MenuTypes.Button, "config.agents", null, null, null, 0,
            "读取智能体列表与详情（进入页面）"),
        new("agents.create", "新增智能体", MenuTypes.Button, "config.agents", null, null, null, 1,
            "创建智能体档案"),
        new("agents.edit", "编辑智能体", MenuTypes.Button, "config.agents", null, null, null, 2,
            "修改智能体档案并保存"),
        new("agents.delete", "删除智能体", MenuTypes.Button, "config.agents", null, null, null, 3,
            "删除智能体档案"),
        new("agents.toggle", "启停智能体", MenuTypes.Button, "config.agents", null, null, null, 4,
            "启用或禁用智能体"),
        new("agents.default", "设置默认智能体", MenuTypes.Button, "config.agents", null, null, null, 5,
            "把某个智能体设为默认档案"),

        new("config.models", "模型", MenuTypes.Page, "config", "/config/models", "config", "Coin", 22,
            "模型厂商、endpoint 与密钥环境变量"),
        new("models.view", "查看模型", MenuTypes.Button, "config.models", null, null, null, 0,
            "读取模型档案列表（进入页面）"),
        new("models.create", "新增模型", MenuTypes.Button, "config.models", null, null, null, 1,
            "创建模型档案"),
        new("models.edit", "编辑模型", MenuTypes.Button, "config.models", null, null, null, 2,
            "修改模型档案并保存"),
        new("models.delete", "删除模型", MenuTypes.Button, "config.models", null, null, null, 3,
            "删除模型档案"),
        new("models.toggle", "启停模型", MenuTypes.Button, "config.models", null, null, null, 4,
            "启用或禁用模型"),
        new("models.default", "设置默认模型", MenuTypes.Button, "config.models", null, null, null, 5,
            "把某个模型设为默认模型"),

        new("config.tools", "工具", MenuTypes.Page, "config", "/config/tools", "config", "Tools", 23,
            "内置模块参数与工具级开关"),
        new("tools.view", "查看工具", MenuTypes.Button, "config.tools", null, null, null, 0,
            "读取工具配置列表（进入页面）"),
        new("tools.create", "新增工具", MenuTypes.Button, "config.tools", null, null, null, 1,
            "创建工具配置"),
        new("tools.edit", "编辑工具", MenuTypes.Button, "config.tools", null, null, null, 2,
            "修改工具配置并保存"),
        new("tools.delete", "删除工具", MenuTypes.Button, "config.tools", null, null, null, 3,
            "删除自定义工具配置"),
        new("tools.toggle", "启停工具", MenuTypes.Button, "config.tools", null, null, null, 4,
            "启用或禁用工具"),

        new("config.mcp", "MCP", MenuTypes.Page, "config", "/config/mcp", "config", "Connection", 24,
            "stdio / HTTP 服务器连接"),
        new("mcp.view", "查看 MCP", MenuTypes.Button, "config.mcp", null, null, null, 0,
            "读取 MCP 服务器列表（进入页面）"),
        new("mcp.create", "新增 MCP", MenuTypes.Button, "config.mcp", null, null, null, 1,
            "创建 MCP 服务器配置"),
        new("mcp.edit", "编辑 MCP", MenuTypes.Button, "config.mcp", null, null, null, 2,
            "修改 MCP 服务器配置"),
        new("mcp.delete", "删除 MCP", MenuTypes.Button, "config.mcp", null, null, null, 3,
            "删除 MCP 服务器配置"),
        new("mcp.toggle", "启停 MCP", MenuTypes.Button, "config.mcp", null, null, null, 4,
            "启用或禁用 MCP 服务器"),
        new("mcp.debug", "调试 MCP", MenuTypes.Button, "config.mcp", null, null, null, 5,
            "直接调用 MCP 工具、资源与提示词"),

        new("config.skills", "技能", MenuTypes.Page, "config", "/config/skills", "config", "MagicStick", 25,
            "目录来源、文件浏览与内联技能"),
        new("skills.view", "查看技能", MenuTypes.Button, "config.skills", null, null, null, 0,
            "读取技能配置列表（进入页面）"),
        new("skills.create", "新增技能", MenuTypes.Button, "config.skills", null, null, null, 1,
            "创建技能配置"),
        new("skills.edit", "编辑技能", MenuTypes.Button, "config.skills", null, null, null, 2,
            "修改技能配置并保存"),
        new("skills.delete", "删除技能", MenuTypes.Button, "config.skills", null, null, null, 3,
            "删除技能配置"),
        new("skills.toggle", "启停技能", MenuTypes.Button, "config.skills", null, null, null, 4,
            "启用或禁用技能"),
        new("skills.import", "导入技能", MenuTypes.Button, "config.skills", null, null, null, 5,
            "从 zip 包或 Git 仓库导入技能"),
        new("skills.browse", "浏览技能文件", MenuTypes.Button, "config.skills", null, null, null, 6,
            "查看技能目录树与文件内容"),

        // ---------------- 目录：系统管理 ----------------
        new("system", "系统管理", MenuTypes.Directory, null, null, null, "Setting", 30,
            "用户、角色与系统维护"),
        new("system.users", "用户管理", MenuTypes.Page, "system", "/system/users", "users", "User", 31,
            "本地账号、重置密码与启停"),
        new("users.view", "查看用户", MenuTypes.Button, "system.users", null, null, null, 0,
            "读取用户列表（进入页面）"),
        new("users.create", "新建用户", MenuTypes.Button, "system.users", null, null, null, 1,
            "创建本地账号"),
        new("users.edit", "编辑用户", MenuTypes.Button, "system.users", null, null, null, 2,
            "修改显示名、角色与启用状态"),
        new("users.reset", "重置密码", MenuTypes.Button, "system.users", null, null, null, 3,
            "重置用户密码并强制下次改密"),
        new("users.toggle", "启停用户", MenuTypes.Button, "system.users", null, null, null, 4,
            "启用或禁用账号"),
        new("users.grant", "用户级授权", MenuTypes.Button, "system.users", null, null, null, 5,
            "在角色之外为用户单独追加或排除菜单/按钮"),

        new("system.menus", "菜单管理", MenuTypes.Page, "system", "/system/menus", "menus", "Menu", 32,
            "目录/页面/按钮三级菜单的增删改、排序、图标、路由、显隐与启停"),
        new("menus.view", "查看菜单", MenuTypes.Button, "system.menus", null, null, null, 0,
            "读取菜单树与管理列表（进入页面）"),
        new("menus.create", "新增菜单", MenuTypes.Button, "system.menus", null, null, null, 1,
            "新增目录、页面或按钮节点"),
        new("menus.edit", "编辑菜单", MenuTypes.Button, "system.menus", null, null, null, 2,
            "修改名称、排序、图标、路由、权限码与显隐/启停"),
        new("menus.delete", "删除菜单", MenuTypes.Button, "system.menus", null, null, null, 3,
            "删除自定义菜单（系统节点与有引用时禁止）"),

        new("system.roles", "角色管理", MenuTypes.Page, "system", "/system/roles", "roles", "UserFilled", 33,
            "角色、菜单权限树与权限预览"),
        new("roles.view", "查看角色", MenuTypes.Button, "system.roles", null, null, null, 0,
            "读取角色列表与权限树（进入页面）"),
        new("roles.create", "新建角色", MenuTypes.Button, "system.roles", null, null, null, 1,
            "创建自定义角色"),
        new("roles.edit", "编辑角色", MenuTypes.Button, "system.roles", null, null, null, 2,
            "修改角色并分配菜单/按钮"),
        new("roles.delete", "删除角色", MenuTypes.Button, "system.roles", null, null, null, 3,
            "删除自定义角色"),
        new("roles.copy", "复制角色", MenuTypes.Button, "system.roles", null, null, null, 4,
            "以现有角色的权限复制出新角色"),
        new("roles.toggle", "启停角色", MenuTypes.Button, "system.roles", null, null, null, 5,
            "启用或禁用角色（内置 admin 角色不可禁用）"),

        new("system.maintenance", "系统维护", MenuTypes.Page, "system", "/system/maintenance", "maintenance", "Monitor", 34,
            "数据库诊断、重载配置与重新导入"),
        new("system.database", "查看数据库", MenuTypes.Button, "system.maintenance", null, null, null, 1,
            "查看数据库状态与表统计"),
        new("system.database.probe", "事务自检", MenuTypes.Button, "system.maintenance", null, null, null, 2,
            "执行事务回滚/提交探针"),
        new("system.reseed", "重新导入配置", MenuTypes.Button, "system.maintenance", null, null, null, 3,
            "清空 seed 标记并从 appsettings 重新导入"),
        new("system.reload", "重载配置", MenuTypes.Button, "system.maintenance", null, null, null, 4,
            "重新加载配置并热更新运行时"),
        new("system.audit", "查看安全审计", MenuTypes.Button, "system.maintenance", null, null, null, 5,
            "查询登录、锁定、登出、刷新与权限变更审计"),

        new("system.logs", "日志中心", MenuTypes.Page, "system", "/system/logs", "logs", "Document", 35,
            "异常、操作与登录日志的检索、详情、导出与清理"),
        new("logs.view", "查看日志", MenuTypes.Button, "system.logs", null, null, null, 0,
            "按时间/级别/用户/模块/动作/结果/TraceId 查询日志"),
        new("logs.export", "导出日志", MenuTypes.Button, "system.logs", null, null, null, 1,
            "按当前筛选条件导出 CSV（有行数上限）"),
        new("logs.clean", "清理日志", MenuTypes.Button, "system.logs", null, null, null, 2,
            "按截止时间清理历史日志，需要二次确认"),

        // ---------------- 页面：个人中心 ----------------
        new("profile", "个人中心", MenuTypes.Page, null, "/profile", "profile", "User", 90,
            "查看资料、角色与修改密码"),
    ];

    private static readonly Dictionary<string, MenuDefinition> ByCode =
        All.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string code) => ByCode.ContainsKey(code);

    public static MenuDefinition? Find(string code)
        => ByCode.TryGetValue(code, out MenuDefinition? definition) ? definition : null;

    public static bool IsPage(string code) => Find(code)?.Type == MenuTypes.Page;

    /// <summary>页面节点（用于动态路由生成）。</summary>
    public static IReadOnlyList<MenuDefinition> Pages { get; } =
        All.Where(item => item.Type == MenuTypes.Page).ToList();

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

    public static IReadOnlyList<string> AllCodes { get; } = All.Select(item => item.Code).ToList();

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
        ["config", "config.agents", "config.models", "config.tools", "config.mcp", "config.skills"];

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
            ["system.users"] = "users.view",
            ["system.menus"] = "menus.view",
            ["system.roles"] = "roles.view",
            ["system.maintenance"] = "system.database",
            ["system.logs"] = "logs.view",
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

    private static IReadOnlyList<string> OperatorMenus() =>
    [
        "chat", "chat.use", "chat.approve", "approval.mode", "approval.rules",
        "profile",
        .. ConfigPages,
        "agents.view", "agents.create", "agents.edit", "agents.delete", "agents.toggle", "agents.default",
        "models.view", "models.create", "models.edit", "models.delete", "models.toggle", "models.default",
        "tools.view", "tools.create", "tools.edit", "tools.delete", "tools.toggle",
        "mcp.view", "mcp.create", "mcp.edit", "mcp.delete", "mcp.toggle", "mcp.debug",
        "skills.view", "skills.create", "skills.edit", "skills.delete", "skills.toggle", "skills.import", "skills.browse",
    ];

    private static IReadOnlyList<string> ViewerMenus() =>
    [
        "chat", "chat.use", "profile",
        .. ConfigPages,
        "agents.view", "models.view", "tools.view", "mcp.view", "skills.view", "skills.browse",
    ];

    public static IReadOnlyList<BuiltinRoleDefinition> BuiltinRoles { get; } =
    [
        new("admin", "系统管理员", "拥有全部菜单与按钮权限，可管理用户与角色", AllCodes),
        new("operator", "运维操作员", "可维护智能体、模型、工具、MCP 与技能，不含用户/角色/系统维护", OperatorMenus()),
        new("viewer", "只读观察员", "可对话、查看配置与技能文件，不能修改任何配置", ViewerMenus()),
    ];

    /// <summary>内置角色的菜单集合；未知角色返回空集合。</summary>
    public static IReadOnlyList<string> BuiltinMenus(string roleName)
        => BuiltinRoles.FirstOrDefault(item =>
                string.Equals(item.Name, roleName, StringComparison.OrdinalIgnoreCase))?.Menus ?? [];

    /// <summary>旧版权限码 → 新菜单码，用于升级既有数据库中的自定义角色。</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> LegacyMap { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["menu.chat"] = ["chat", "chat.use"],
            ["menu.config"] = [.. ConfigPages, "agents.view", "models.view", "tools.view", "mcp.view", "skills.view"],
            ["menu.profile"] = ["profile"],
            ["menu.users"] = ["system", "system.users", "users.view"],
            ["menu.roles"] = ["system", "system.roles", "roles.view"],
            ["chat.use"] = ["chat.use"],
            ["chat.approve"] = ["chat.approve"],
            ["config.view"] = [.. ConfigPages, "agents.view", "models.view", "tools.view", "mcp.view", "skills.view"],
            ["agents.manage"] = ["agents.view", "agents.create", "agents.edit", "agents.delete", "agents.toggle", "agents.default"],
            ["models.manage"] = ["models.view", "models.create", "models.edit", "models.delete", "models.toggle", "models.default"],
            ["tools.manage"] = ["tools.view", "tools.create", "tools.edit", "tools.delete", "tools.toggle"],
            ["mcp.manage"] = ["mcp.view", "mcp.create", "mcp.edit", "mcp.delete", "mcp.toggle"],
            ["mcp.debug"] = ["mcp.debug"],
            ["skills.manage"] = ["skills.view", "skills.create", "skills.edit", "skills.delete", "skills.toggle", "skills.import"],
            ["skills.browse"] = ["skills.browse"],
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
