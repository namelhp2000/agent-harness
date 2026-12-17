using System.Reflection;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Skills;

/// <summary>
/// 技能内容提供器：把“读取资源 / 执行脚本”从本地文件系统抽象出来。
/// 目录技能走文件系统，MCP 技能走远端调用，类技能走实例方法，
/// 但三者共用 <see cref="AgentSkillsProvider"/> 的工具、权限与审批流程。
/// </summary>
public interface ISkillContentProvider
{
    Task<string> ReadResourceAsync(AgentSkill skill, string path, CancellationToken cancellationToken = default);

    Task<string> RunScriptAsync(AgentSkill skill, string script, string arguments, CancellationToken cancellationToken = default);
}

/// <summary>
/// 类技能标记：插件程序集中的类实现 <see cref="IAgentClassSkill"/> 后，
/// 可用该特性声明技能名与描述（也可直接使用接口属性）。
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class AgentSkillAttribute : Attribute
{
    public string? Name { get; set; }

    public string? Description { get; set; }
}

/// <summary>
/// 用 C# 类定义的技能：正文、资源与脚本由代码提供，不需要 SKILL.md 目录。
/// 实现类放入插件程序集即可被 <see cref="ClassSkillRegistry"/> 自动发现。
/// </summary>
public interface IAgentClassSkill
{
    string Name { get; }

    string Description { get; }

    /// <summary>技能正文（等价于 SKILL.md 的 Markdown 内容）。</summary>
    string Body { get; }

    /// <summary>可读取的资源相对路径（如 references/guide.md）。</summary>
    IReadOnlyList<string> Resources => [];

    /// <summary>可执行的脚本相对路径（如 scripts/check.sh）。</summary>
    IReadOnlyList<string> Scripts => [];

    Task<string> ReadResourceAsync(string path, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"类技能 '{this.Name}' 未实现资源读取：{path}");

    Task<string> RunScriptAsync(string script, string arguments, CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"类技能 '{this.Name}' 未实现脚本执行：{script}");
}

/// <summary>类技能注册表：插件可显式注册，也可从程序集自动发现。</summary>
public static class ClassSkillRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, IAgentClassSkill> Skills = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<IAgentClassSkill> List()
    {
        lock (Gate)
        {
            return Skills.Values.OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public static void Register(IAgentClassSkill skill, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(skill);
        string name = ResolveName(skill);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("类技能名称不能为空。", nameof(skill));
        }

        lock (Gate)
        {
            if (!overwrite && Skills.ContainsKey(name))
            {
                return;
            }

            Skills[name] = skill;
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Skills.Clear();
        }
    }

    public static bool TryGet(string name, out IAgentClassSkill skill)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(name) && Skills.TryGetValue(name.Trim(), out IAgentClassSkill? found))
            {
                skill = found;
                return true;
            }
        }

        skill = null!;
        return false;
    }

    /// <summary>扫描程序集内所有可实例化的 <see cref="IAgentClassSkill"/> 实现；单个失败不影响其余类型。</summary>
    public static int RegisterFromAssembly(Assembly assembly, IHarnessLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        logger ??= new ConsoleHarnessLogger();

        int registered = 0;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(type => type is not null).Cast<Type>().ToArray();
        }

        foreach (Type type in types)
        {
            if (type is not { IsClass: true, IsAbstract: false } ||
                !typeof(IAgentClassSkill).IsAssignableFrom(type) ||
                type.GetConstructor(Type.EmptyTypes) is null)
            {
                continue;
            }

            try
            {
                var skill = (IAgentClassSkill)Activator.CreateInstance(type)!;
                Register(skill);
                registered++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warn("skill", $"类技能 {type.FullName} 初始化失败：{ex.Message}");
            }
        }

        return registered;
    }

    /// <summary>把类技能转换为统一的 <see cref="AgentSkill"/>，内容访问交给类实例。</summary>
    public static AgentSkill ToAgentSkill(IAgentClassSkill skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        string name = ResolveName(skill);
        var agentSkill = new AgentSkill
        {
            Name = name,
            Description = ResolveDescription(skill),
            Body = skill.Body ?? string.Empty,
            DirectoryPath = $"class://{name}",
            SkillFilePath = $"class://{name}/SKILL.md",
            SourceType = "class",
            Origin = "class",
            ContentProvider = new ClassSkillContentProvider(skill),
            Frontmatter = new SkillFrontmatter
            {
                Name = name,
                Description = ResolveDescription(skill),
            },
        };

        agentSkill.Resources.AddRange(skill.Resources ?? []);
        agentSkill.Scripts.AddRange(skill.Scripts ?? []);
        agentSkill.Resources.Sort(StringComparer.Ordinal);
        agentSkill.Scripts.Sort(StringComparer.Ordinal);
        return agentSkill;
    }

    /// <summary>返回注册表中全部类技能对应的统一技能定义。</summary>
    public static IReadOnlyList<AgentSkill> DiscoverAll()
        => List().Select(ToAgentSkill).ToList();

    private static string ResolveName(IAgentClassSkill skill)
    {
        AgentSkillAttribute? attribute = skill.GetType().GetCustomAttribute<AgentSkillAttribute>();
        string name = !string.IsNullOrWhiteSpace(attribute?.Name) ? attribute!.Name! : skill.Name;
        return name.Trim();
    }

    private static string ResolveDescription(IAgentClassSkill skill)
    {
        AgentSkillAttribute? attribute = skill.GetType().GetCustomAttribute<AgentSkillAttribute>();
        return !string.IsNullOrWhiteSpace(attribute?.Description) ? attribute!.Description! : skill.Description ?? string.Empty;
    }

    private sealed class ClassSkillContentProvider(IAgentClassSkill skill) : ISkillContentProvider
    {
        public Task<string> ReadResourceAsync(AgentSkill agentSkill, string path, CancellationToken cancellationToken = default)
            => skill.ReadResourceAsync(path, cancellationToken);

        public Task<string> RunScriptAsync(AgentSkill agentSkill, string script, string arguments, CancellationToken cancellationToken = default)
            => skill.RunScriptAsync(script, arguments, cancellationToken);
    }
}
