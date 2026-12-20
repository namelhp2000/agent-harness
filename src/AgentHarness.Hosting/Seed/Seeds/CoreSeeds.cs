using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed.Seeds;

/// <summary>
/// 核心层：菜单/权限树（profile=minimal，layer=core）。
/// 菜单即权限：目录分组、页面控制路由入口、按钮控制具体操作；Code 是稳定主键与自然键。
/// 这是后端唯一的菜单定义源，<see cref="MenuCatalog"/> 也从这里装配。
/// </summary>
[SeedData(10, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class CoreMenuSeed : ISqlSugarEntitySeedData<MenuEntity>
{
    public IEnumerable<MenuEntity> HasData() => Create();

    /// <summary>每次返回一份新的基线，避免执行期修改污染静态数据。</summary>
    public static IReadOnlyList<MenuEntity> Create() =>
    [
        Menu("home", "工作台", MenuTypes.Page, route: "/home", component: "home", icon: "Grid", sort: 5,
            description: "登录后的总览：快捷入口、服务状态与最近活动"),
        Menu("chat", "对话工作台", MenuTypes.Page, route: "/chat", component: "chat", icon: "ChatDotRound", sort: 10,
            description: "进入对话、会话与审批界面"),
        Menu("chat.use", "使用对话", MenuTypes.Button, "chat", sort: 0,
            description: "创建会话、发送消息、读取历史、插话"),
        Menu("chat.approve", "处理审批", MenuTypes.Button, "chat", sort: 2,
            description: "允许或拒绝工具调用审批"),
        Menu("approval.mode", "切换审批模式", MenuTypes.Button, "chat", sort: 3,
            description: "切换 readonly / all / deny 审批模式"),
        Menu("approval.rules", "维护审批规则", MenuTypes.Button, "chat", sort: 4,
            description: "新增或删除审批白/黑名单规则"),

        Menu("multi-agent", "多智能体", MenuTypes.Directory, icon: "Share", sort: 15,
            description: "团队编排与运行监控"),
        Menu("multi-agent.teams", "团队与运行", MenuTypes.Page, "multi-agent", route: "/multi-agent",
            component: "teams", icon: "Connection", sort: 16,
            description: "定义团队、编排策略、预算与运行监控"),
        Menu("teams.view", "查看团队", MenuTypes.Button, "multi-agent.teams", sort: 0,
            description: "读取团队与运行列表、运行树与逐 Agent 输出"),
        Menu("teams.create", "新建团队", MenuTypes.Button, "multi-agent.teams", sort: 1,
            description: "创建团队与成员配置"),
        Menu("teams.edit", "编辑团队", MenuTypes.Button, "multi-agent.teams", sort: 2,
            description: "修改团队成员、策略与预算"),
        Menu("teams.delete", "删除团队", MenuTypes.Button, "multi-agent.teams", sort: 3,
            description: "删除团队（系统内置与运行中的团队受保护）"),
        Menu("teams.run", "运行团队", MenuTypes.Button, "multi-agent.teams", sort: 4,
            description: "启动、暂停与恢复团队运行"),
        Menu("teams.cancel", "取消运行", MenuTypes.Button, "multi-agent.teams", sort: 5,
            description: "取消团队运行并传播到全部子运行"),

        Menu("config", "配置中心", MenuTypes.Directory, icon: "Setting", sort: 20,
            description: "智能体、模型、工具、MCP 与技能配置"),
        Menu("config.agents", "智能体", MenuTypes.Page, "config", route: "/config/agents", component: "config",
            icon: "Cpu", sort: 21, description: "为每个智能体绑定模型、指令与能力范围"),
        Menu("agents.view", "查看智能体", MenuTypes.Button, "config.agents", sort: 0,
            description: "读取智能体列表与详情（进入页面）"),
        Menu("agents.create", "新增智能体", MenuTypes.Button, "config.agents", sort: 1, description: "创建智能体档案"),
        Menu("agents.edit", "编辑智能体", MenuTypes.Button, "config.agents", sort: 2,
            description: "修改智能体档案并保存"),
        Menu("agents.delete", "删除智能体", MenuTypes.Button, "config.agents", sort: 3, description: "删除智能体档案"),
        Menu("agents.toggle", "启停智能体", MenuTypes.Button, "config.agents", sort: 4, description: "启用或禁用智能体"),
        Menu("agents.default", "设置默认智能体", MenuTypes.Button, "config.agents", sort: 5,
            description: "把某个智能体设为默认档案"),

        Menu("config.models", "模型", MenuTypes.Page, "config", route: "/config/models", component: "config",
            icon: "Coin", sort: 22, description: "模型厂商、endpoint 与密钥环境变量"),
        Menu("models.view", "查看模型", MenuTypes.Button, "config.models", sort: 0,
            description: "读取模型档案列表（进入页面）"),
        Menu("models.create", "新增模型", MenuTypes.Button, "config.models", sort: 1, description: "创建模型档案"),
        Menu("models.edit", "编辑模型", MenuTypes.Button, "config.models", sort: 2, description: "修改模型档案并保存"),
        Menu("models.delete", "删除模型", MenuTypes.Button, "config.models", sort: 3, description: "删除模型档案"),
        Menu("models.toggle", "启停模型", MenuTypes.Button, "config.models", sort: 4, description: "启用或禁用模型"),
        Menu("models.default", "设置默认模型", MenuTypes.Button, "config.models", sort: 5,
            description: "把某个模型设为默认模型"),

        Menu("config.tools", "工具", MenuTypes.Page, "config", route: "/config/tools", component: "config",
            icon: "Tools", sort: 23, description: "内置模块参数与工具级开关"),
        Menu("tools.view", "查看工具", MenuTypes.Button, "config.tools", sort: 0,
            description: "读取工具配置列表（进入页面）"),
        Menu("tools.create", "新增工具", MenuTypes.Button, "config.tools", sort: 1, description: "创建工具配置"),
        Menu("tools.edit", "编辑工具", MenuTypes.Button, "config.tools", sort: 2, description: "修改工具配置并保存"),
        Menu("tools.delete", "删除工具", MenuTypes.Button, "config.tools", sort: 3, description: "删除自定义工具配置"),
        Menu("tools.toggle", "启停工具", MenuTypes.Button, "config.tools", sort: 4, description: "启用或禁用工具"),

        Menu("config.mcp", "MCP", MenuTypes.Page, "config", route: "/config/mcp", component: "config",
            icon: "Connection", sort: 24, description: "stdio / HTTP 服务器连接"),
        Menu("mcp.view", "查看 MCP", MenuTypes.Button, "config.mcp", sort: 0,
            description: "读取 MCP 服务器列表（进入页面）"),
        Menu("mcp.create", "新增 MCP", MenuTypes.Button, "config.mcp", sort: 1, description: "创建 MCP 服务器配置"),
        Menu("mcp.edit", "编辑 MCP", MenuTypes.Button, "config.mcp", sort: 2, description: "修改 MCP 服务器配置"),
        Menu("mcp.delete", "删除 MCP", MenuTypes.Button, "config.mcp", sort: 3, description: "删除 MCP 服务器配置"),
        Menu("mcp.toggle", "启停 MCP", MenuTypes.Button, "config.mcp", sort: 4, description: "启用或禁用 MCP 服务器"),
        Menu("mcp.test", "测试连接", MenuTypes.Button, "config.mcp", sort: 5,
            description: "保存前/保存后测试启动命令、握手与工具发现"),
        Menu("mcp.debug", "调试 MCP", MenuTypes.Button, "config.mcp", sort: 6,
            description: "直接调用 MCP 工具、资源与提示词"),

        Menu("config.skills", "技能", MenuTypes.Page, "config", route: "/config/skills", component: "config",
            icon: "MagicStick", sort: 25, description: "目录来源、文件浏览与内联技能"),
        Menu("skills.view", "查看技能", MenuTypes.Button, "config.skills", sort: 0,
            description: "读取技能配置列表（进入页面）"),
        Menu("skills.create", "新增技能", MenuTypes.Button, "config.skills", sort: 1, description: "创建技能配置"),
        Menu("skills.edit", "编辑技能", MenuTypes.Button, "config.skills", sort: 2, description: "修改技能配置并保存"),
        Menu("skills.delete", "删除技能", MenuTypes.Button, "config.skills", sort: 3, description: "删除技能配置"),
        Menu("skills.toggle", "启停技能", MenuTypes.Button, "config.skills", sort: 4, description: "启用或禁用技能"),
        Menu("skills.import", "导入技能", MenuTypes.Button, "config.skills", sort: 5,
            description: "从 zip 包或 Git 仓库导入技能"),
        Menu("skills.browse", "浏览技能文件", MenuTypes.Button, "config.skills", sort: 6,
            description: "查看技能目录树与文件内容"),
        Menu("skills.export", "导出技能", MenuTypes.Button, "config.skills", sort: 7,
            description: "把技能打包为 zip（SKILL.md / scripts / resources / manifest）"),

        Menu("config.dicts", "字典管理", MenuTypes.Page, "config", route: "/config/dicts", component: "config",
            icon: "Collection", sort: 26, description: "字典类型与字典项：树形层级、标签色、启停与内置标记"),
        Menu("dicts.view", "查看字典", MenuTypes.Button, "config.dicts", sort: 0,
            description: "读取字典类型/字典项（进入页面）"),
        Menu("dicts.create", "新增字典", MenuTypes.Button, "config.dicts", sort: 1,
            description: "新增字典类型或字典项"),
        Menu("dicts.edit", "编辑字典", MenuTypes.Button, "config.dicts", sort: 2,
            description: "修改字典类型/字典项、层级与标签色"),
        Menu("dicts.delete", "删除字典", MenuTypes.Button, "config.dicts", sort: 3,
            description: "删除自定义字典类型或字典项"),
        Menu("dicts.toggle", "启停字典", MenuTypes.Button, "config.dicts", sort: 4,
            description: "启用或禁用字典类型/字典项"),

        Menu("config.params", "系统参数", MenuTypes.Page, "config", route: "/config/params", component: "config",
            icon: "SetUp", sort: 27, description: "分组参数、值类型、敏感加密、前端可读与热更新"),
        Menu("params.view", "查看参数", MenuTypes.Button, "config.params", sort: 0,
            description: "读取系统参数列表与缓存状态（进入页面）"),
        Menu("params.create", "新增参数", MenuTypes.Button, "config.params", sort: 1,
            description: "新增自定义系统参数"),
        Menu("params.edit", "编辑参数", MenuTypes.Button, "config.params", sort: 2,
            description: "修改参数值、说明、前端可读与可编辑标记"),
        Menu("params.delete", "删除参数", MenuTypes.Button, "config.params", sort: 3,
            description: "删除自定义参数（系统内置项受保护）"),

        Menu("system", "系统管理", MenuTypes.Directory, icon: "Setting", sort: 30, description: "用户、角色与系统维护"),
        Menu("system.users", "用户管理", MenuTypes.Page, "system", route: "/system/users", component: "users",
            icon: "User", sort: 31, description: "本地账号、重置密码与启停"),
        Menu("users.view", "查看用户", MenuTypes.Button, "system.users", sort: 0,
            description: "读取用户列表（进入页面）"),
        Menu("users.create", "新建用户", MenuTypes.Button, "system.users", sort: 1, description: "创建本地账号"),
        Menu("users.edit", "编辑用户", MenuTypes.Button, "system.users", sort: 2,
            description: "修改显示名、角色与启用状态"),
        Menu("users.reset", "重置密码", MenuTypes.Button, "system.users", sort: 3,
            description: "重置用户密码并强制下次改密"),
        Menu("users.toggle", "启停用户", MenuTypes.Button, "system.users", sort: 4, description: "启用或禁用账号"),
        Menu("users.grant", "用户级授权", MenuTypes.Button, "system.users", sort: 5,
            description: "在角色之外为用户单独追加或排除菜单/按钮"),

        Menu("system.menus", "菜单管理", MenuTypes.Page, "system", route: "/system/menus", component: "menus",
            icon: "Menu", sort: 32,
            description: "目录/页面/按钮三级菜单的增删改、排序、图标、路由、显隐与启停"),
        Menu("menus.view", "查看菜单", MenuTypes.Button, "system.menus", sort: 0,
            description: "读取菜单树与管理列表（进入页面）"),
        Menu("menus.create", "新增菜单", MenuTypes.Button, "system.menus", sort: 1,
            description: "新增目录、页面或按钮节点"),
        Menu("menus.edit", "编辑菜单", MenuTypes.Button, "system.menus", sort: 2,
            description: "修改名称、排序、图标、路由、权限码与显隐/启停"),
        Menu("menus.delete", "删除菜单", MenuTypes.Button, "system.menus", sort: 3,
            description: "删除自定义菜单（系统节点与有引用时禁止）"),

        Menu("system.roles", "角色管理", MenuTypes.Page, "system", route: "/system/roles", component: "roles",
            icon: "UserFilled", sort: 33, description: "角色、菜单权限树与权限预览"),
        Menu("roles.view", "查看角色", MenuTypes.Button, "system.roles", sort: 0,
            description: "读取角色列表与权限树（进入页面）"),
        Menu("roles.create", "新建角色", MenuTypes.Button, "system.roles", sort: 1, description: "创建自定义角色"),
        Menu("roles.edit", "编辑角色", MenuTypes.Button, "system.roles", sort: 2, description: "修改角色并分配菜单/按钮"),
        Menu("roles.delete", "删除角色", MenuTypes.Button, "system.roles", sort: 3, description: "删除自定义角色"),
        Menu("roles.copy", "复制角色", MenuTypes.Button, "system.roles", sort: 4,
            description: "以现有角色的权限复制出新角色"),
        Menu("roles.toggle", "启停角色", MenuTypes.Button, "system.roles", sort: 5,
            description: "启用或禁用角色（内置 admin 角色不可禁用）"),

        Menu("system.maintenance", "系统维护", MenuTypes.Page, "system", route: "/system/maintenance",
            component: "maintenance", icon: "Monitor", sort: 34, description: "数据库诊断、重载配置与重新导入"),
        Menu("system.database", "查看数据库", MenuTypes.Button, "system.maintenance", sort: 1,
            description: "查看数据库状态与表统计"),
        Menu("system.database.probe", "事务自检", MenuTypes.Button, "system.maintenance", sort: 2,
            description: "执行事务回滚/提交探针"),
        Menu("system.reseed", "重新导入配置", MenuTypes.Button, "system.maintenance", sort: 3,
            description: "按当前 profile 重新执行代码种子"),
        Menu("system.reload", "重载配置", MenuTypes.Button, "system.maintenance", sort: 4,
            description: "重新加载配置并热更新运行时"),
        Menu("system.audit", "查看安全审计", MenuTypes.Button, "system.maintenance", sort: 5,
            description: "查询登录、锁定、登出、刷新与权限变更审计"),

        Menu("system.logs", "日志中心", MenuTypes.Page, "system", route: "/system/logs", component: "logs",
            icon: "Document", sort: 35, description: "异常、操作与登录日志的检索、详情、导出与清理"),
        Menu("logs.view", "查看日志", MenuTypes.Button, "system.logs", sort: 0,
            description: "按时间/级别/用户/模块/动作/结果/TraceId 查询日志"),
        Menu("logs.export", "导出日志", MenuTypes.Button, "system.logs", sort: 1,
            description: "按当前筛选条件导出 CSV（有行数上限）"),
        Menu("logs.clean", "清理日志", MenuTypes.Button, "system.logs", sort: 2,
            description: "按截止时间清理历史日志，需要二次确认"),

        Menu("system.notices", "公告管理", MenuTypes.Page, "system",
            route: "/system/notices", component: "notices", icon: "Bell", sort: 36,
            description: "站内公告的草稿、发布、定时、过期与目标范围"),
        Menu("notices.view", "查看公告", MenuTypes.Button, "system.notices", sort: 0,
            description: "读取公告列表与详情（进入页面）"),
        Menu("notices.create", "发布公告", MenuTypes.Button, "system.notices", sort: 1,
            description: "创建公告草稿或直接发布"),
        Menu("notices.edit", "编辑公告", MenuTypes.Button, "system.notices", sort: 2,
            description: "修改公告内容、时间与目标范围"),
        Menu("notices.delete", "下架公告", MenuTypes.Button, "system.notices", sort: 3,
            description: "下架或删除公告（普通用户不可删除告警）"),

        Menu("profile", "个人中心", MenuTypes.Page, route: "/profile", component: "profile", icon: "User", sort: 90,
            description: "查看资料、角色与修改密码"),
    ];

    private static MenuEntity Menu(
        string code,
        string name,
        string type,
        string? parent = null,
        string? route = null,
        string? component = null,
        string? icon = null,
        int sort = 0,
        string? description = null) => new()
    {
        Code = code,
        Name = name,
        Type = type,
        ParentCode = parent,
        Route = route,
        Component = component,
        Icon = icon,
        Sort = sort,
        Description = description ?? string.Empty,
        Visible = true,
        Enabled = true,
        IsSystem = true,
        UpdatedAt = DateTime.UtcNow,
    };
}

/// <summary>内置角色定义（角色行 + 菜单授权清单）。</summary>
public sealed record BuiltinRoleSeed(
    string Name,
    string DisplayName,
    string Description,
    IReadOnlyList<string> Menus);

/// <summary>
/// 核心层：内置角色 admin / operator / viewer（profile=minimal，layer=core）。
/// 角色行按 Name 幂等；菜单授权写 ah_role_menus，missing-only 不覆盖管理员改动。
/// </summary>
[SeedData(20, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core)]
public sealed class CoreRoleSeed : ISqlSugarEntitySeedData<RoleEntity>, ISeedRoleMenus, ISeedEntityHooks<RoleEntity>
{
    private static readonly string[] ConfigPages =
    [
        "config", "config.agents", "config.models", "config.tools", "config.mcp", "config.skills",
        "config.dicts", "config.params",
    ];

    private static readonly string[] AllMenuCodes = CoreMenuSeed.Create().Select(item => item.Code).ToArray();

    public static IReadOnlyList<BuiltinRoleSeed> Definitions { get; } = BuildDefinitions();

    public IEnumerable<RoleEntity> HasData() => Create();

    public static IReadOnlyList<RoleEntity> Create() => Definitions
        .Select(item => new RoleEntity
        {
            Name = item.Name,
            DisplayName = item.DisplayName,
            Description = item.Description,
            IsBuiltin = true,
            Enabled = true,
            DataScope = "all",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        })
        .ToList();

    public IReadOnlyList<string> MenusFor(string roleName)
        => Definitions.FirstOrDefault(item => string.Equals(item.Name, roleName, StringComparison.OrdinalIgnoreCase))
            ?.Menus ?? [];

    public Task<RoleEntity?> PrepareInsertAsync(
        RoleEntity baseline,
        SeedContext context,
        CancellationToken cancellationToken)
    {
        baseline.IsBuiltin = true;
        baseline.Enabled = true;
        baseline.DataScope = "all";
        baseline.CreatedAt = DateTime.UtcNow;
        baseline.UpdatedAt = DateTime.UtcNow;
        return Task.FromResult<RoleEntity?>(baseline);
    }

    public async Task AfterInsertAsync(RoleEntity inserted, SeedContext context, CancellationToken cancellationToken)
        => await new RoleRepository(context.Database)
            .SetMenuCodesAsync(inserted.Id, MenuCatalog.Expand(MenusFor(inserted.Name), out _))
            .ConfigureAwait(false);

    public async Task<SeedExistingOutcome?> OnExistingAsync(
        RoleEntity existing,
        RoleEntity baseline,
        SeedContext context,
        CancellationToken cancellationToken)
    {
        var repository = new RoleRepository(context.Database);
        bool changed = false;
        bool markedSystem = false;
        if (!existing.IsBuiltin)
        {
            existing.IsBuiltin = true;
            markedSystem = true;
        }

        IReadOnlyList<string> expected = MenuCatalog.Expand(MenusFor(existing.Name), out _);
        if (context.Mode == SeedMode.Force)
        {
            existing.DisplayName = baseline.DisplayName;
            existing.Description = baseline.Description;
            existing.Enabled = true;
            existing.DataScope = "all";
            changed = true;
            await repository.SetMenuCodesAsync(existing.Id, expected).ConfigureAwait(false);
        }
        else
        {
            // missing-only 不覆盖对内置角色的修改：只有“基本保持基线、仅缺少少量新增权限码”的角色
            // 才自动补齐（例如升级后新增 skills.export）；被大幅裁剪或自定义过的角色保持原样。
            List<string> current = await repository.GetMenuCodesAsync(existing.Id).ConfigureAwait(false);
            List<string> missing = expected.Except(current, StringComparer.OrdinalIgnoreCase).ToList();
            bool isAdmin = string.Equals(existing.Name, "admin", StringComparison.OrdinalIgnoreCase);
            bool closeToBaseline = current.Count >= expected.Count / 2;
            // 多智能体是新增功能包：只对多智能体相关权限码做追加式补齐，避免影响用户对既有权限的裁剪。
            bool additiveFeature = missing.All(code =>
                code.Equals("multi-agent", StringComparison.OrdinalIgnoreCase) ||
                code.StartsWith("multi-agent.", StringComparison.OrdinalIgnoreCase) ||
                code.StartsWith("teams.", StringComparison.OrdinalIgnoreCase));
            if (missing.Count > 0 && (isAdmin || (closeToBaseline && (missing.Count <= 3 || additiveFeature))))
            {
                await repository.SetMenuCodesAsync(existing.Id, [.. current, .. missing]).ConfigureAwait(false);
                changed = true;
            }
        }

        if (!changed && !markedSystem)
        {
            return SeedExistingOutcome.Skipped;
        }

        if (changed)
        {
            existing.UpdatedAt = DateTime.UtcNow;
            await repository.UpdateAsync(existing).ConfigureAwait(false);
        }

        return markedSystem && !changed ? SeedExistingOutcome.MarkedSystem : SeedExistingOutcome.Updated;
    }

    private static IReadOnlyList<BuiltinRoleSeed> BuildDefinitions()
    {
        var adminMenus = AllMenuCodes.ToList();
        var operatorMenus = new List<string>
        {
            "home", "chat", "chat.use", "chat.approve", "approval.mode", "approval.rules", "profile",
            "multi-agent", "multi-agent.teams", "teams.view", "teams.create", "teams.edit", "teams.run", "teams.cancel",
            "config", "config.agents", "config.models", "config.tools", "config.mcp", "config.skills",
            "agents.view", "agents.create", "agents.edit", "agents.delete", "agents.toggle", "agents.default",
            "models.view", "models.create", "models.edit", "models.delete", "models.toggle", "models.default",
            "tools.view", "tools.create", "tools.edit", "tools.delete", "tools.toggle",
            "mcp.view", "mcp.create", "mcp.edit", "mcp.delete", "mcp.toggle", "mcp.test", "mcp.debug",
            "skills.view", "skills.create", "skills.edit", "skills.delete", "skills.toggle", "skills.import",
            "skills.browse", "skills.export",
            "config.dicts", "config.params",
            "dicts.view", "dicts.create", "dicts.edit", "dicts.delete", "dicts.toggle",
            "params.view", "params.create", "params.edit", "params.delete",
        };

        var viewerMenus = new List<string>
        {
            "home", "chat", "chat.use", "profile",
            "multi-agent", "multi-agent.teams", "teams.view",
            "config", "config.agents", "config.models", "config.tools", "config.mcp", "config.skills",
            "config.dicts", "config.params",
            "agents.view", "models.view", "tools.view", "mcp.view", "skills.view", "skills.browse",
            "dicts.view", "params.view",
        };

        return
        [
            new BuiltinRoleSeed(
                "admin",
                "系统管理员",
                "拥有全部菜单与按钮权限，可管理用户与角色",
                adminMenus),
            new BuiltinRoleSeed(
                "operator",
                "运维操作员",
                "可维护智能体、模型、工具、MCP 与技能，不含用户/角色/系统维护",
                operatorMenus),
            new BuiltinRoleSeed(
                "viewer",
                "只读观察员",
                "可对话、查看配置与技能文件，不能修改任何配置",
                viewerMenus),
        ];
    }

    /// <summary>兼容旧代码引用的配置页常量列表。</summary>
    internal static IReadOnlyList<string> ConfigPageCodes => ConfigPages;
}

/// <summary>
/// 核心层：初始管理员（profile=minimal，layer=core）。
/// 密码来源优先级：环境变量（seed.adminPasswordEnv，默认 HARNESS_ADMIN_PASSWORD）→ 配置项
/// seed.adminPassword → 随机生成并写入 seed.initialPasswordFile。
/// 显式密码不生成随机密码文件；弱密码允许使用但强制首次登录改密并告警；文件写入失败直接阻断启动。
/// force 不会重置密码，也不会禁用管理员，只保证账号可用且具备 admin 角色。
/// </summary>
[SeedData(30, Profile = SeedProfiles.Minimal, Layer = SeedLayers.Core, PruneOnForce = false)]
public sealed class CoreAdminSeed : ISqlSugarEntitySeedData<UserEntity>, ISeedEntityHooks<UserEntity>
{
    public IEnumerable<UserEntity> HasData() =>
    [
        new()
        {
            Username = "admin",
            DisplayName = "系统管理员",
            Enabled = true,
            MustChangePassword = true,
        },
    ];

    public async Task<UserEntity?> PrepareInsertAsync(
        UserEntity baseline,
        SeedContext context,
        CancellationToken cancellationToken)
    {
        SeedSettings settings = context.Config.Seed;
        string envName = string.IsNullOrWhiteSpace(settings.AdminPasswordEnv)
            ? "HARNESS_ADMIN_PASSWORD"
            : settings.AdminPasswordEnv.Trim();
        string? fromEnvironment = Environment.GetEnvironmentVariable(envName);
        string? fromConfig = string.IsNullOrWhiteSpace(settings.AdminPassword) ? null : settings.AdminPassword.Trim();
        string? configured = !string.IsNullOrWhiteSpace(fromEnvironment)
            ? fromEnvironment.Trim()
            : fromConfig;
        bool generated = configured is null;
        string password = configured ?? PasswordHasher.Generate(16);
        string source = !string.IsNullOrWhiteSpace(fromEnvironment)
            ? $"环境变量 {envName}"
            : fromConfig is not null
                ? "配置项 seed.adminPassword"
                : "随机生成";

        List<string> policy = PasswordHasher.Validate(password, baseline.Username);
        if (policy.Count > 0)
        {
            // 不静默降级：允许初始化使用弱密码，但强制首登改密，并在启动日志明确警告。
            baseline.MustChangePassword = true;
            context.Logger.Warn(
                "seed",
                $"初始管理员密码不符合密码策略（{string.Join(" ", policy)}）：来源 {source}；" +
                "已写入但强制首次登录改密。生产环境请使用环境变量或留空随机生成。");
        }
        else
        {
            baseline.MustChangePassword = settings.AdminMustChangePassword;
        }

        (string hash, string salt, int iterations) = PasswordHasher.Create(password);
        baseline.Id = Guid.NewGuid().ToString("N");
        baseline.PasswordHash = hash;
        baseline.PasswordSalt = salt;
        baseline.PasswordIterations = iterations;
        baseline.Enabled = true;
        baseline.SecurityStamp = Guid.NewGuid().ToString("N");
        baseline.PasswordChangedAt = DateTime.UtcNow;
        baseline.CreatedAt = DateTime.UtcNow;
        baseline.UpdatedAt = DateTime.UtcNow;

        // 随机密码必须先落盘再插入行，避免“账号已创建但密码无从得知”。
        if (generated)
        {
            string path = this.ResolvePasswordFile(context);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, password, cancellationToken).ConfigureAwait(false);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Logger.Log(
                    HarnessLogLevel.Error,
                    "seed",
                    "初始管理员密码文件写入失败：" + ex.Message + "（路径 " + path +
                    "）。请改用 HARNESS_ADMIN_PASSWORD 或 seed.adminPassword 指定密码后重试。");
                throw new InvalidOperationException(
                    $"初始管理员密码文件写入失败：{path}（{ex.Message}）。" +
                    "请检查目录权限，或改用 HARNESS_ADMIN_PASSWORD / seed.adminPassword 指定初始密码。", ex);
            }

            // 用 Warning 级别：Web 控制台默认只显示 Warning 及以上，确保首次初始化可见。
            context.Logger.Warn(
                "seed",
                $"已创建默认管理员 {baseline.Username}：初始密码来源 {source}，已写入 {path}" +
                (baseline.MustChangePassword ? "（首次登录必须修改）。" : "。"));
        }
        else
        {
            context.Logger.Warn(
                "seed",
                $"已创建默认管理员 {baseline.Username}：初始密码来源 {source}，" +
                "显式密码不会生成随机密码文件" +
                (baseline.MustChangePassword ? "；首次登录必须修改。" : "。"));
        }

        return await Task.FromResult<UserEntity?>(baseline).ConfigureAwait(false);
    }

    public async Task AfterInsertAsync(UserEntity inserted, SeedContext context, CancellationToken cancellationToken)
    {
        var roles = new RoleRepository(context.Database);
        RoleEntity adminRole = await roles.FindByNameAsync("admin").ConfigureAwait(false)
            ?? throw new InvalidOperationException("admin 角色缺失，无法创建初始管理员。");

        await new UserRepository(context.Database).SetRolesAsync(inserted.Id, [adminRole.Id]).ConfigureAwait(false);
        await new PasswordHistoryRepository(context.Database).InsertAsync(new PasswordHistoryEntity
        {
            UserId = inserted.Id,
            PasswordHash = inserted.PasswordHash,
            PasswordSalt = inserted.PasswordSalt,
            PasswordIterations = inserted.PasswordIterations,
            CreatedAt = DateTime.UtcNow,
        }).ConfigureAwait(false);
    }

    /// <summary>初始密码文件绝对路径：相对路径基于仓库根，绝对路径原样使用。</summary>
    private string ResolvePasswordFile(SeedContext context)
    {
        string configured = string.IsNullOrWhiteSpace(context.Config.Seed.InitialPasswordFile)
            ? ".harness/initial-admin-password.txt"
            : context.Config.Seed.InitialPasswordFile.Trim();
        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(context.RepoRoot, configured.Replace('/', Path.DirectorySeparatorChar));
    }

    public async Task<SeedExistingOutcome?> OnExistingAsync(
        UserEntity existing,
        UserEntity baseline,
        SeedContext context,
        CancellationToken cancellationToken)
    {
        // 管理员已存在：绝不覆盖密码，也不再生成初始密码文件。
        if (context.Mode != SeedMode.Force)
        {
            context.Logger.Warn(
                "seed",
                $"内置管理员 {existing.Username} 已存在，跳过创建（不会生成初始密码文件）；" +
                "如需重置密码：--reset-admin-password 或管理端“重置密码”。");
            return SeedExistingOutcome.Skipped;
        }

        var roles = new RoleRepository(context.Database);
        RoleEntity adminRole = await roles.FindByNameAsync("admin").ConfigureAwait(false)
            ?? throw new InvalidOperationException("admin 角色缺失，无法修复初始管理员。");
        var users = new UserRepository(context.Database);
        List<string> roleIds = await users.GetRoleIdsAsync(existing.Id).ConfigureAwait(false);
        bool changed = false;
        if (!existing.Enabled)
        {
            existing.Enabled = true;
            changed = true;
        }

        if (!roleIds.Contains(adminRole.Id, StringComparer.OrdinalIgnoreCase))
        {
            await users.SetRolesAsync(existing.Id, [.. roleIds, adminRole.Id]).ConfigureAwait(false);
            changed = true;
        }

        if (!changed)
        {
            context.Logger.Warn(
                "seed",
                $"内置管理员 {existing.Username} 已存在且状态正常（force 不重置密码、不生成密码文件）。");
            return SeedExistingOutcome.Skipped;
        }

        existing.UpdatedAt = DateTime.UtcNow;
        await users.UpdateAsync(existing).ConfigureAwait(false);
        return SeedExistingOutcome.Updated;
    }
}
