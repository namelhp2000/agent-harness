using System.Collections;
using System.Reflection;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;

namespace AgentHarness.Hosting.Seed;

/// <summary>
/// 代码种子标记：指定执行顺序（越小越先）与可选 profile。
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
}

/// <summary>
/// 已有数据时不覆盖：missing-only 与 force 都只插入缺失项，不更新已存在的行。
/// force 也不会删除该种子类声明的系统项（代码种子本身不执行删除）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class IgnoreUpdateSeedAttribute : Attribute;

/// <summary>
/// 代码种子接口：返回该实体的基线数据集合。
/// 自然键由框架按实体类型识别（如智能体 Id、模型/工具/MCP/技能 Name、菜单 Code）。
/// </summary>
public interface ISqlSugarEntitySeedData<TEntity>
    where TEntity : class, new()
{
    IEnumerable<TEntity> HasData();
}

/// <summary>已发现的代码种子描述；Data 在加载阶段一次性求值，校验与执行使用同一份数据。</summary>
public sealed class CodeSeedDescriptor
{
    public required Type ClassType { get; init; }

    public required string ClassName { get; init; }

    public required Type EntityType { get; init; }

    public required int Order { get; init; }

    public required bool IgnoreUpdate { get; init; }

    public required string Profile { get; init; }

    public required IReadOnlyList<object> Data { get; init; }

    public required Func<object, string> KeyOf { get; init; }

    /// <summary>报告分类名，如 agents / models / mcp / skills / tools / menus。</summary>
    public required string Category { get; init; }
}

/// <summary>
/// 代码种子发现与校验：
/// - 扫描宿主程序集、已加载程序集以及 plugins 配置中的程序集；
/// - 校验 SeedData 缺失、order 冲突、实体类型重复、自然键为空/重复、profile 非法；
/// - 错误信息包含类名与条目索引。
/// </summary>
public static class SeedClassCatalog
{
    private static readonly Dictionary<Type, (Func<object, string> Key, string Category)> Keys = new()
    {
        [typeof(AgentConfigEntity)] = (item => ((AgentConfigEntity)item).Id, "agents"),
        [typeof(ModelConfigEntity)] = (item => ((ModelConfigEntity)item).Name, "models"),
        [typeof(ToolConfigEntity)] = (item => ((ToolConfigEntity)item).Name, "tools"),
        [typeof(McpServerConfigEntity)] = (item => ((McpServerConfigEntity)item).Name, "mcp"),
        [typeof(SkillConfigEntity)] = (item => ((SkillConfigEntity)item).Name, "skills"),
        [typeof(MenuEntity)] = (item => ((MenuEntity)item).Code, "menus"),
    };

    public static IReadOnlyList<CodeSeedDescriptor> Load(
        HarnessConfig config,
        string repoRoot,
        string? profile,
        IHarnessLogger? logger = null)
    {
        string activeProfile = (profile ?? SeedProfiles.Standard).Trim().ToLowerInvariant();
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
                     .Where(item => item is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false })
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

                if (string.IsNullOrWhiteSpace(keyValue))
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
                Order = attribute.Order,
                IgnoreUpdate = type.GetCustomAttribute<IgnoreUpdateSeedAttribute>() is not null,
                Profile = attributeProfile,
                Data = data,
                KeyOf = key.Key,
                Category = key.Category,
            });
        }

        ValidateDescriptors(descriptors, errors);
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

        foreach (IGrouping<string, CodeSeedDescriptor> group in descriptors.GroupBy(
                     item => item.EntityType.FullName ?? item.EntityType.Name,
                     StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
        {
            errors.Add($"实体类型重复：{group.Key} 被多个代码种子类声明（{string.Join(", ", group.Select(item => item.ClassName))}）。");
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
