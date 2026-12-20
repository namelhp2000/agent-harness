using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed;

/// <summary>
/// 代码种子标记：指定执行顺序（越小越先）、最低 profile 与报告分层。
/// 只对实现 <see cref="ISqlSugarEntitySeedData{TEntity}"/> 的类生效。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SeedDataAttribute : Attribute
{
    public SeedDataAttribute(int order)
    {
        this.Order = order;
    }

    public int Order { get; }

    /// <summary>最低 profile：minimal / standard / demo，默认 standard。</summary>
    public string Profile { get; set; } = SeedProfiles.Standard;

    /// <summary>报告分层：core / platform / content / demo；留空时按 Profile 推导。</summary>
    public string Layer { get; set; } = string.Empty;

    /// <summary>force 时是否删除本类基线之外、由本类创建的系统行；默认 true。</summary>
    public bool PruneOnForce { get; set; } = true;
}

/// <summary>
/// 已有数据时不覆盖：missing-only 与 force 都只插入缺失项，不更新已存在的行。
/// force 也不会删除该种子类声明的系统项。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class IgnoreUpdateSeedAttribute : Attribute;

/// <summary>
/// 代码种子接口：返回该实体的基线数据集合。
/// 自然键由框架按实体类型识别（如智能体 Id、模型/工具/MCP/技能/角色/用户 Name/Username、菜单 Code、审批规则 tool|category）。
/// </summary>
public interface ISqlSugarEntitySeedData<TEntity>
    where TEntity : class, new()
{
    IEnumerable<TEntity> HasData();
}

/// <summary>一次种子执行的上下文，供需要维护关联数据的种子类使用（角色-菜单、用户-角色、初始密码文件）。</summary>
public sealed class SeedContext
{
    public required HarnessDatabase Database { get; init; }

    public required HarnessConfig Config { get; init; }

    public required string RepoRoot { get; init; }

    public required IHarnessLogger Logger { get; init; }

    /// <summary>种子类完整名，用于 SeedSource 与日志。</summary>
    public required string ClassName { get; init; }

    /// <summary>写入行的 SeedSource，固定为 <c>code:完整类名</c>。</summary>
    public required string Source { get; init; }

    public required SeedMode Mode { get; init; }

    public required string Profile { get; init; }
}

/// <summary>角色种子类实现：提供“角色名 → 菜单授权码”，用于校验与写入 ah_role_menus。</summary>
public interface ISeedRoleMenus
{
    IReadOnlyList<string> MenusFor(string roleName);
}

/// <summary>已存在行的自定义处理结果；返回 null 表示交给默认逻辑。</summary>
public enum SeedExistingOutcome
{
    Skipped,
    Updated,
    MarkedSystem,
}

/// <summary>
/// 可选钩子：种子类需要写关联表或自定义密码哈希时实现。
/// 默认插入/更新由框架按自然键完成，只有声明了钩子的类才会走自定义路径。
/// </summary>
public interface ISeedEntityHooks<TEntity>
    where TEntity : class, new()
{
    /// <summary>插入前加工（例如生成密码哈希）；返回 null 表示本次跳过。</summary>
    Task<TEntity?> PrepareInsertAsync(TEntity baseline, SeedContext context, CancellationToken cancellationToken)
        => Task.FromResult<TEntity?>(baseline);

    /// <summary>插入后维护关联数据（角色-菜单、用户-角色、密码历史等）。</summary>
    Task AfterInsertAsync(TEntity inserted, SeedContext context, CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary>已存在时的自定义处理；返回 null 表示走默认的 missing-only / force 逻辑。</summary>
    Task<SeedExistingOutcome?> OnExistingAsync(
        TEntity existing,
        TEntity baseline,
        SeedContext context,
        CancellationToken cancellationToken)
        => Task.FromResult<SeedExistingOutcome?>(null);
}

/// <summary>已发现的代码种子描述；Data 在加载阶段一次性求值，校验与执行使用同一份数据。</summary>
public sealed class CodeSeedDescriptor
{
    public required Type ClassType { get; init; }

    public required string ClassName { get; init; }

    public required Type EntityType { get; init; }

    /// <summary>已创建的实例；实现 <see cref="ISeedEntityHooks{TEntity}"/> 时用于回调。</summary>
    public required object Instance { get; init; }

    public required int Order { get; init; }

    public required bool IgnoreUpdate { get; init; }

    public required bool PruneOnForce { get; init; }

    public required string Profile { get; init; }

    public required string Layer { get; init; }

    public required IReadOnlyList<object> Data { get; init; }

    public required Func<object, string> KeyOf { get; init; }

    /// <summary>报告分类名，如 menus / roles / admin / agents / models / tools / mcp / skills / approvalRules。</summary>
    public required string Category { get; init; }
}

/// <summary>种子报告分层。</summary>
public static class SeedLayers
{
    public const string Core = "core";
    public const string Platform = "platform";
    public const string Content = "content";
    public const string Demo = "demo";

    public static bool IsValid(string? layer)
        => layer is not null && (layer.Trim().ToLowerInvariant() is Core or Platform or Content or Demo);

    /// <summary>profile 缺省分层：minimal→core、standard→platform；显式 Layer 优先。</summary>
    public static string FromProfile(string profile) => SeedProfiles.Rank(profile) switch
    {
        1 => Core,
        3 => Demo,
        _ => Platform,
    };
}

/// <summary>
/// 代码种子发现与校验：
/// - 扫描宿主程序集、已加载程序集以及 plugins 配置中的程序集；
/// - 校验 SeedData 缺失、order 冲突、实体类型重复、自然键为空/重复、profile/layer 非法；
/// - 校验跨实体引用：角色引用的菜单必须存在、admin 角色必须覆盖全部菜单、智能体引用的模型/MCP 必须存在、目录技能必须真实存在；
/// - 错误信息包含类名与条目索引，启动时直接阻断。
/// </summary>
public static class SeedClassCatalog
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);

    private static readonly HashSet<string> Components = new(StringComparer.OrdinalIgnoreCase)
    {
        "home", "chat", "config", "users", "menus", "roles", "maintenance", "logs", "notices", "profile", "teams",
    };

    private static readonly Dictionary<Type, (Func<object, string> Key, string Category)> Keys = new()
    {
        [typeof(MenuEntity)] = (item => ((MenuEntity)item).Code, "menus"),
        [typeof(RoleEntity)] = (item => ((RoleEntity)item).Name, "roles"),
        [typeof(UserEntity)] = (item => ((UserEntity)item).Username, "admin"),
        [typeof(ModelConfigEntity)] = (item => ((ModelConfigEntity)item).Name, "models"),
        [typeof(AgentConfigEntity)] = (item => ((AgentConfigEntity)item).Id, "agents"),
        [typeof(ToolConfigEntity)] = (item => ((ToolConfigEntity)item).Name, "tools"),
        [typeof(McpServerConfigEntity)] = (item => ((McpServerConfigEntity)item).Name, "mcp"),
        [typeof(SkillConfigEntity)] = (item => ((SkillConfigEntity)item).Name, "skills"),
        [typeof(ApprovalRuleEntity)] = (item => ApprovalRuleKey(
            ((ApprovalRuleEntity)item).ToolPattern,
            ((ApprovalRuleEntity)item).Category), "approvalRules"),
        [typeof(DictTypeEntity)] = (item => ((DictTypeEntity)item).Code, "dictTypes"),
        [typeof(DictItemEntity)] = (item => ((DictItemEntity)item).TypeCode + "|" + ((DictItemEntity)item).Value,
            "dictItems"),
        [typeof(SystemParameterEntity)] = (item => ((SystemParameterEntity)item).Key, "sysParams"),
        // 公告/告警用 DedupKey 作为稳定自然键；种子示例必须有值，运行时告警可空（不参与种子）。
        [typeof(NotificationEntity)] = (item => ((NotificationEntity)item).DedupKey ?? string.Empty, "notifications"),
        [typeof(AgentTeamEntity)] = (item => ((AgentTeamEntity)item).Id, "teams"),
        [typeof(AgentTeamMemberEntity)] = (item => TeamMemberSeedKey(item), "teamMembers"),
    };

    public static IReadOnlyList<CodeSeedDescriptor> Load(
        HarnessConfig config,
        string repoRoot,
        string? profile,
        IHarnessLogger? logger = null)
    {
        string activeProfile = (profile ?? SeedProfiles.Standard).Trim().ToLowerInvariant();
        if (!SeedProfiles.IsValid(activeProfile))
        {
            throw new SeedValidationException([$"seed.profile 非法：'{profile}'（可选 minimal / standard / demo）。"]);
        }

        var assemblies = new List<Assembly> { typeof(SeedDataAttribute).Assembly };
        assemblies.AddRange(AppDomain.CurrentDomain.GetAssemblies().Where(item => !item.IsDynamic));
        foreach (Assembly plugin in HarnessPluginHost.DiscoverAssemblies(config, repoRoot, logger))
        {
            assemblies.Add(plugin);
        }

        var errors = new List<string>();
        var descriptors = new List<CodeSeedDescriptor>();
        foreach (Type type in assemblies
                     .Distinct()
                     .SelectMany(SafeTypes)
                     .Where(item => item is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false } &&
                                    item.IsVisible)
                     .Distinct())
        {
            Type[] interfaces = type.GetInterfaces()
                .Where(item => item.IsGenericType &&
                               item.GetGenericTypeDefinition() == typeof(ISqlSugarEntitySeedData<>))
                .ToArray();
            if (interfaces.Length == 0)
            {
                continue;
            }

            if (interfaces.Length > 1)
            {
                errors.Add($"{type.FullName}: 一个代码种子类只能实现一个 ISqlSugarEntitySeedData<TEntity>。");
                continue;
            }

            SeedDataAttribute? attribute = type.GetCustomAttribute<SeedDataAttribute>();
            if (attribute is null)
            {
                errors.Add($"{type.FullName}: 缺少 [SeedData(order)]。");
                continue;
            }

            if (attribute.Order <= 0)
            {
                errors.Add($"{type.FullName}: [SeedData] order 必须大于 0。");
            }

            string attributeProfile = (attribute.Profile ?? string.Empty).Trim().ToLowerInvariant();
            if (!SeedProfiles.IsValid(attributeProfile))
            {
                errors.Add($"{type.FullName}: [SeedData] Profile 非法：'{attribute.Profile}'。");
                continue;
            }

            string layer = string.IsNullOrWhiteSpace(attribute.Layer)
                ? SeedLayers.FromProfile(attributeProfile)
                : attribute.Layer.Trim().ToLowerInvariant();
            if (!SeedLayers.IsValid(layer))
            {
                errors.Add($"{type.FullName}: [SeedData] Layer 非法：'{attribute.Layer}'（可选 core / platform / content / demo）。");
                continue;
            }

            Type entityType = interfaces[0].GetGenericArguments()[0];
            if (!Keys.TryGetValue(entityType, out (Func<object, string> Key, string Category) key))
            {
                errors.Add(MissingKeyMessage(entityType, type.FullName ?? type.Name));
                continue;
            }

            object instance;
            try
            {
                instance = Activator.CreateInstance(type)
                    ?? throw new InvalidOperationException("无法创建实例。");
            }
            catch (Exception ex)
            {
                errors.Add($"{type.FullName}: 必须提供无参构造函数（{ex.Message}）。");
                continue;
            }

            IReadOnlyList<object> data;
            try
            {
                var method = interfaces[0].GetMethod(nameof(ISqlSugarEntitySeedData<object>.HasData))!;
                var result = method.Invoke(instance, null) as IEnumerable
                    ?? throw new InvalidOperationException("HasData() 返回 null。");
                data = result.Cast<object>().ToList();
            }
            catch (Exception ex)
            {
                errors.Add($"{type.FullName}: HasData() 执行失败：{ex.Message}");
                continue;
            }

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < data.Count; index++)
            {
                string keyValue;
                try
                {
                    keyValue = key.Key(data[index])?.Trim() ?? string.Empty;
                }
                catch (Exception ex)
                {
                    errors.Add($"{type.FullName}: data[{index}] 读取自然键失败：{ex.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(keyValue) || keyValue == "*|*")
                {
                    errors.Add($"{type.FullName}: data[{index}] {entityType.Name} 的自然键为空。");
                }
                else if (!seenKeys.Add(keyValue))
                {
                    errors.Add($"{type.FullName}: data[{index}] 自然键重复：'{keyValue}'。");
                }
            }

            descriptors.Add(new CodeSeedDescriptor
            {
                ClassType = type,
                ClassName = type.FullName ?? type.Name,
                EntityType = entityType,
                Instance = instance,
                Order = attribute.Order,
                IgnoreUpdate = type.GetCustomAttribute<IgnoreUpdateSeedAttribute>() is not null,
                PruneOnForce = attribute.PruneOnForce,
                Profile = attributeProfile,
                Layer = layer,
                Data = data,
                KeyOf = key.Key,
                Category = key.Category,
            });
        }

        ValidateDescriptors(descriptors, errors);
        ValidateEntityData(descriptors, repoRoot, errors);
        if (errors.Count > 0)
        {
            throw new SeedValidationException(errors);
        }

        return descriptors
            .Where(item => SeedProfiles.Rank(activeProfile) >= SeedProfiles.Rank(item.Profile))
            .OrderBy(item => item.Order)
            .ThenBy(item => item.ClassName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>自然键缺失时的统一错误文案；独立暴露便于测试与诊断。</summary>
    public static string MissingKeyMessage(Type entityType, string className)
        => $"{className}: 实体 {entityType.Name} 未定义自然键/主键，无法幂等 seed。";

    /// <summary>
    /// 校验单个类型能否作为代码种子：必须实现接口、标注 [SeedData] 且 order/profile/layer 合法、
    /// 实体必须有自然键。独立暴露便于测试与插件诊断。
    /// </summary>
    public static void ValidateSeedType(Type type, List<string> errors)
    {
        Type[] interfaces = type.GetInterfaces()
            .Where(item => item.IsGenericType &&
                           item.GetGenericTypeDefinition() == typeof(ISqlSugarEntitySeedData<>))
            .ToArray();
        if (interfaces.Length == 0)
        {
            errors.Add($"{type.FullName}: 未实现 ISqlSugarEntitySeedData<TEntity>。");
            return;
        }

        if (interfaces.Length > 1)
        {
            errors.Add($"{type.FullName}: 一个代码种子类只能实现一个 ISqlSugarEntitySeedData<TEntity>。");
            return;
        }

        SeedDataAttribute? attribute = type.GetCustomAttribute<SeedDataAttribute>();
        if (attribute is null)
        {
            errors.Add($"{type.FullName}: 缺少 [SeedData(order)]。");
            return;
        }

        if (attribute.Order <= 0)
        {
            errors.Add($"{type.FullName}: [SeedData] order 必须大于 0。");
        }

        if (!SeedProfiles.IsValid(attribute.Profile))
        {
            errors.Add($"{type.FullName}: [SeedData] Profile 非法：'{attribute.Profile}'。");
        }

        if (!string.IsNullOrWhiteSpace(attribute.Layer) && !SeedLayers.IsValid(attribute.Layer))
        {
            errors.Add($"{type.FullName}: [SeedData] Layer 非法：'{attribute.Layer}'。");
        }

        Type entityType = interfaces[0].GetGenericArguments()[0];
        if (!Keys.ContainsKey(entityType))
        {
            errors.Add(MissingKeyMessage(entityType, type.FullName ?? type.Name));
        }
    }

    /// <summary>审批规则自然键：tool|category（缺省用 *）。</summary>
    public static string ApprovalRuleKey(string? tool, string? category)
        => $"{Normalize(tool)}|{Normalize(category)}";

    /// <summary>团队成员的自然键：团队 ID + 成员 ID。</summary>
    public static string TeamMemberKey(string? teamId, string? memberId)
        => $"{Normalize(teamId)}|{Normalize(memberId)}";

    private static string TeamMemberSeedKey(object item)
    {
        var member = (AgentTeamMemberEntity)item;
        return TeamMemberKey(member.TeamId, member.MemberId);
    }

    private static string Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? "*" : value.Trim();

    /// <summary>对描述符做跨类校验；独立暴露便于测试与诊断。</summary>
    public static void ValidateDescriptors(
        IReadOnlyList<CodeSeedDescriptor> descriptors,
        List<string>? errors = null)
    {
        errors ??= [];
        foreach (IGrouping<int, CodeSeedDescriptor> group in descriptors.GroupBy(item => item.Order)
                     .Where(group => group.Count() > 1))
        {
            errors.Add($"SeedData order 冲突：{group.Key} 被多个类使用（{string.Join(", ", group.Select(item => item.ClassName))}）。");
        }

        // 同一实体允许按 profile 分层由多个类声明（core/platform/content/demo、插件），
        // 但自然键不能跨类重复，否则无法判断某一行归谁重置。
        foreach (IGrouping<string, CodeSeedDescriptor> entityGroup in descriptors.GroupBy(
                     item => item.EntityType.FullName ?? item.EntityType.Name,
                     StringComparer.OrdinalIgnoreCase))
        {
            var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (CodeSeedDescriptor descriptor in entityGroup)
            {
                foreach (object item in descriptor.Data)
                {
                    string key;
                    try
                    {
                        key = descriptor.KeyOf(item)?.Trim() ?? string.Empty;
                    }
                    catch
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(key) || key == "*|*")
                    {
                        continue;
                    }

                    if (owners.TryGetValue(key, out string? owner) &&
                        !string.Equals(owner, descriptor.ClassName, StringComparison.Ordinal))
                    {
                        errors.Add(
                            $"自然键跨类重复：{entityGroup.Key} '{key}' 同时被 {owner} 与 {descriptor.ClassName} 声明。");
                    }
                    else
                    {
                        owners[key] = descriptor.ClassName;
                    }
                }
            }
        }
    }

    /// <summary>逐实体校验字段与跨实体引用；错误信息带类名与 data 索引。</summary>
    public static void ValidateEntityData(
        IReadOnlyList<CodeSeedDescriptor> descriptors,
        string repoRoot,
        List<string> errors)
    {
        List<MenuEntity> menus = Items<MenuEntity>(descriptors);
        List<RoleEntity> roles = Items<RoleEntity>(descriptors);
        List<UserEntity> users = Items<UserEntity>(descriptors);
        List<ModelConfigEntity> models = Items<ModelConfigEntity>(descriptors);
        List<AgentConfigEntity> agents = Items<AgentConfigEntity>(descriptors);
        List<McpServerConfigEntity> mcpServers = Items<McpServerConfigEntity>(descriptors);

        var menuCodes = menus.Select(item => item.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((MenuEntity menu, int index) in menus.Select((item, i) => (item, i)))
        {
            string prefix = $"menus[{index}] '{menu.Code}'";
            if (!IdPattern.IsMatch(menu.Code ?? string.Empty))
            {
                errors.Add($"{prefix}: code 非法（只允许字母数字与 . _ -，且以字母数字开头）。");
            }

            if (string.IsNullOrWhiteSpace(menu.Name))
            {
                errors.Add($"{prefix}: name 不能为空。");
            }

            if (menu.Type is not (MenuTypes.Directory or MenuTypes.Page or MenuTypes.Button))
            {
                errors.Add($"{prefix}: type 非法：'{menu.Type}'（目录 directory / 页面 page / 按钮 button）。");
            }

            if (menu.Type == MenuTypes.Page)
            {
                if (string.IsNullOrWhiteSpace(menu.Route) || !menu.Route.StartsWith('/'))
                {
                    errors.Add($"{prefix}: 页面路由必须以 / 开头。");
                }

                if (string.IsNullOrWhiteSpace(menu.Component) || !Components.Contains(menu.Component))
                {
                    errors.Add($"{prefix}: component 非法：'{menu.Component}'。");
                }
            }

            if (menu.Type == MenuTypes.Button && string.IsNullOrWhiteSpace(menu.ParentCode))
            {
                errors.Add($"{prefix}: 按钮必须指定父页面。");
            }

            if (!string.IsNullOrWhiteSpace(menu.ParentCode) && !menuCodes.Contains(menu.ParentCode))
            {
                errors.Add($"{prefix}: parentCode 引用了不存在的节点 '{menu.ParentCode}'。");
            }
        }

        var roleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var adminRoleMenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawAdminRole = false;
        foreach (CodeSeedDescriptor descriptor in descriptors.Where(item => item.EntityType == typeof(RoleEntity)))
        {
            foreach ((RoleEntity role, int index) in descriptor.Data.Cast<RoleEntity>().Select((item, i) => (item, i)))
            {
                string prefix = $"roles[{index}] '{role.Name}'";
                if (!IdPattern.IsMatch(role.Name ?? string.Empty))
                {
                    errors.Add($"{prefix}: name 非法。");
                }

                if (!roleNames.Add(role.Name ?? string.Empty))
                {
                    errors.Add($"{prefix}: name 重复。");
                }

                if (string.IsNullOrWhiteSpace(role.DisplayName))
                {
                    errors.Add($"{prefix}: displayName 不能为空。");
                }

                IReadOnlyList<string> granted = RoleMenus(descriptor, role);
                if (granted.Count == 0)
                {
                    errors.Add($"{prefix}: menus 不能为空。");
                }

                foreach (string code in granted.Where(code => !menuCodes.Contains(code)))
                {
                    errors.Add($"{prefix}: 引用了不存在的菜单 '{code}'。");
                }

                if (string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase))
                {
                    sawAdminRole = true;
                    adminRoleMenus.UnionWith(granted);
                }
            }
        }

        if (roles.Count > 0 && !sawAdminRole)
        {
            errors.Add("roles: 缺少内置 admin 角色。");
        }
        else if (sawAdminRole && !adminRoleMenus.SetEquals(menuCodes))
        {
            errors.Add("roles 'admin' 必须包含菜单种子里的全部权限码。");
        }

        if (users.Count > 1)
        {
            errors.Add("admin: 只允许一个 UserEntity 代码种子类（初始管理员）。");
        }

        foreach ((UserEntity user, int index) in users.Select((item, i) => (item, i)))
        {
            string prefix = $"admin[{index}] '{user.Username}'";
            if (!IdPattern.IsMatch(user.Username ?? string.Empty))
            {
                errors.Add($"{prefix}: username 非法。");
            }

            if (string.IsNullOrWhiteSpace(user.DisplayName))
            {
                errors.Add($"{prefix}: displayName 不能为空。");
            }
        }

        var modelNames = models.Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((ModelConfigEntity model, int index) in models.Select((item, i) => (item, i)))
        {
            string prefix = $"models[{index}] '{model.Name}'";
            if (!IdPattern.IsMatch(model.Name ?? string.Empty))
            {
                errors.Add($"{prefix}: name 非法。");
            }

            if (string.IsNullOrWhiteSpace(model.Provider) || string.IsNullOrWhiteSpace(model.Model))
            {
                errors.Add($"{prefix}: provider / model 不能为空。");
            }

            if (model.TimeoutSeconds is < 1 or > 3600)
            {
                errors.Add($"{prefix}: timeoutSeconds 必须在 1-3600 之间。");
            }

            if (model.MaxRetries is < 0 or > 10)
            {
                errors.Add($"{prefix}: maxRetries 必须在 0-10 之间。");
            }
        }

        var mcpNames = mcpServers.Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((McpServerConfigEntity server, int index) in mcpServers.Select((item, i) => (item, i)))
        {
            string prefix = $"mcpServers[{index}] '{server.Name}'";
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                errors.Add($"{prefix}: name 不能为空。");
            }

            if (server.Transport is not ("stdio" or "http"))
            {
                errors.Add($"{prefix}: transport 非法：'{server.Transport}'（stdio / http）。");
            }
            else if (server.Transport == "stdio" && string.IsNullOrWhiteSpace(server.Command))
            {
                errors.Add($"{prefix}: stdio 传输必须配置命令。");
            }
            else if (server.Transport == "http" && string.IsNullOrWhiteSpace(server.Url))
            {
                errors.Add($"{prefix}: http 传输必须配置地址。");
            }
        }

        foreach ((AgentConfigEntity agent, int index) in agents.Select((item, i) => (item, i)))
        {
            string prefix = $"agents[{index}] '{agent.Id}'";
            if (!IdPattern.IsMatch(agent.Id ?? string.Empty))
            {
                errors.Add($"{prefix}: id 非法。");
            }

            if (string.IsNullOrWhiteSpace(agent.Name))
            {
                errors.Add($"{prefix}: name 不能为空。");
            }

            if (string.IsNullOrWhiteSpace(agent.Model))
            {
                errors.Add($"{prefix}: model 不能为空。");
            }
            else if (models.Count > 0 && !modelNames.Contains(agent.Model) &&
                     !string.Equals(agent.Model, "default", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{prefix}: 引用了不存在的模型 '{agent.Model}'。");
            }

            if (agent.MaxIterations is < 1 or > 100)
            {
                errors.Add($"{prefix}: maxIterations 必须在 1-100 之间。");
            }

            if (agent.ToolTimeoutSeconds is < 1 or > 3600)
            {
                errors.Add($"{prefix}: toolTimeoutSeconds 必须在 1-3600 之间。");
            }

            if (agent.Temperature is < 0 or > 2)
            {
                errors.Add($"{prefix}: temperature 必须在 0-2 之间。");
            }

            foreach (string server in ReadStringList(agent.McpServersJson))
            {
                if (!mcpNames.Contains(server))
                {
                    errors.Add($"{prefix}: 引用了不存在的 MCP 服务器 '{server}'。");
                }
            }
        }

        foreach ((SkillConfigEntity skill, int index) in Items<SkillConfigEntity>(descriptors)
                     .Select((item, i) => (item, i)))
        {
            string prefix = $"skills[{index}] '{skill.Name}'";
            if (string.IsNullOrWhiteSpace(skill.Name))
            {
                errors.Add($"{prefix}: name 不能为空。");
            }

            if (skill.Kind == "directory")
            {
                if (string.IsNullOrWhiteSpace(skill.Path))
                {
                    errors.Add($"{prefix}: directory 技能必须配置路径。");
                }
                else
                {
                    string path = Path.IsPathRooted(skill.Path)
                        ? skill.Path
                        : Path.Combine(repoRoot, skill.Path.Replace('/', Path.DirectorySeparatorChar));
                    if (!Directory.Exists(path))
                    {
                        errors.Add($"{prefix}: 技能目录不存在：{skill.Path}。");
                    }
                }
            }
            else if (skill.Kind == "inline")
            {
                if (string.IsNullOrWhiteSpace(skill.Body))
                {
                    errors.Add($"{prefix}: inline 技能必须配置正文。");
                }
            }
            else
            {
                errors.Add($"{prefix}: kind 非法：'{skill.Kind}'（directory / inline）。");
            }
        }

        foreach ((ApprovalRuleEntity rule, int index) in Items<ApprovalRuleEntity>(descriptors)
                     .Select((item, i) => (item, i)))
        {
            string prefix = $"rules[{index}]";
            if (string.IsNullOrWhiteSpace(rule.ToolPattern) && string.IsNullOrWhiteSpace(rule.Category))
            {
                errors.Add($"{prefix}: 必须配置 tool 或 category。");
            }

            if (rule.Decision is not ("allow" or "deny"))
            {
                errors.Add($"{prefix}: decision 非法：'{rule.Decision}'（allow / deny）。");
            }
        }

        if (menus.Count > 0 && roles.Count == 0)
        {
            errors.Add("roles: 已声明菜单种子但缺少角色种子。");
        }

        if (roles.Count > 0 && users.Count == 0)
        {
            errors.Add("admin: 已声明角色种子但缺少初始管理员种子。");
        }
    }

    /// <summary>角色种子携带的菜单授权码；由角色种子类实现的 <see cref="ISeedRoleMenus"/> 提供。</summary>
    public static IReadOnlyList<string> RoleMenus(CodeSeedDescriptor descriptor, RoleEntity role)
        => descriptor.Instance is ISeedRoleMenus provider
            ? provider.MenusFor(role.Name)
            : [];

    /// <summary>按实体类型取基线数据（保持声明顺序）。</summary>
    public static List<TEntity> Items<TEntity>(IReadOnlyList<CodeSeedDescriptor> descriptors)
        where TEntity : class, new()
        => descriptors
            .Where(item => item.EntityType == typeof(TEntity))
            .SelectMany(item => item.Data.Cast<TEntity>())
            .ToList();

    private static IReadOnlyList<string> ReadStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(item => item is not null).Cast<Type>();
        }
        catch
        {
            return [];
        }
    }
}
