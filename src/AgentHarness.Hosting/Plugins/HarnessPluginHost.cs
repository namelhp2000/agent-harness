using System.Reflection;
using System.Runtime.Loader;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;

namespace AgentHarness.Hosting;

/// <summary>已加载插件的信息（用于启动日志与诊断接口）。</summary>
public sealed record HarnessPluginDescriptor(
    string Name,
    string Description,
    string? Version,
    string Assembly,
    string Type,
    string? Error);

/// <summary>
/// harness 插件：一个入口负责把自定义模型 Provider、工具、MCP 传输、技能来源注册进对应注册表。
/// 典型实现只写 Configure，方法是幂等的（重复注册会覆盖同名实现）。
/// </summary>
public interface IHarnessPlugin
{
    string Name { get; }

    string Description { get; }

    string? Version => null;

    void Configure(HarnessPluginContext context);
}

/// <summary>插件上下文：只暴露注册入口与只读配置，避免插件直接依赖宿主实现。</summary>
public sealed class HarnessPluginContext
{
    public required HarnessConfig Config { get; init; }

    public required string RepoRoot { get; init; }

    public required IHarnessLogger Logger { get; init; }

    public void RegisterModelProvider(IModelProviderFactory factory) => ModelProviderRegistry.Register(factory);

    public void RegisterToolPlugin(IToolPlugin plugin) => ToolPluginRegistry.Register(plugin);

    /// <summary>注册自定义工具沙箱实现；配置 tools.sandbox.implementation=custom + customProvider=name 后生效。</summary>
    public void RegisterToolSandbox(string name, Func<ToolSandboxContext, IToolSandbox> factory)
        => ToolSandboxRegistry.Register(name, factory);

    public void RegisterMcpTransport(IMcpTransportFactory factory) => McpTransportRegistry.Register(factory);

    public void RegisterSkillSource(ISkillSource source) => SkillSourceRegistry.Register(source);

    /// <summary>注册一个 C# 类技能（接口 + 注册机制，与文件技能统一进技能来源体系）。</summary>
    public void RegisterClassSkill(IAgentClassSkill skill, bool overwrite = false)
        => ClassSkillRegistry.Register(skill, overwrite);

    /// <summary>扫描程序集自动发现并注册 <see cref="IAgentClassSkill"/> 实现。</summary>
    public int RegisterClassSkillsFromAssembly(Assembly assembly)
        => ClassSkillRegistry.RegisterFromAssembly(assembly, this.Logger);
}

/// <summary>
/// 插件加载器：从配置 plugins.assemblies / plugins.directories 加载程序集，
/// 发现实现 <see cref="IHarnessPlugin"/> 的类型并执行注册。单个插件失败不会阻止宿主启动。
/// </summary>
public sealed class HarnessPluginHost
{
    private static readonly object AssemblyGate = new();
    private static readonly Dictionary<string, Assembly> AssemblyCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<HarnessPluginDescriptor> _plugins = [];

    private HarnessPluginHost()
    {
    }

    public IReadOnlyList<HarnessPluginDescriptor> Plugins => this._plugins;

    /// <summary>
    /// 仅加载插件程序集，不执行 IHarnessPlugin.Configure；供代码种子发现使用。
    /// 与正式插件加载共享同一份程序集缓存，避免重复 LoadFromAssemblyPath。
    /// </summary>
    public static IReadOnlyList<Assembly> DiscoverAssemblies(
        HarnessConfig config,
        string repoRoot,
        IHarnessLogger? logger = null)
    {
        var result = new List<Assembly>();
        PluginsSettings settings = config.Plugins;
        if (!settings.Enabled)
        {
            return result;
        }

        foreach (string path in EnumerateAssemblyPaths(settings, repoRoot))
        {
            try
            {
                result.Add(LoadAssemblyCached(path));
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or FileNotFoundException or FileLoadException)
            {
                logger?.Warn("plugin", $"代码种子扫描加载程序集失败（{path}）：{ex.Message}");
            }
        }

        return result.Distinct().ToList();
    }

    private static IEnumerable<string> EnumerateAssemblyPaths(PluginsSettings settings, string repoRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in settings.Directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            string fullDirectory = ResolvePath(directory, repoRoot);
            if (!Directory.Exists(fullDirectory))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(fullDirectory, "*.dll"))
            {
                string full = Path.GetFullPath(file);
                if (seen.Add(full))
                {
                    yield return full;
                }
            }
        }

        foreach (PluginAssemblySettings item in settings.Assemblies.Where(item => item.Enabled))
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            string full = ResolvePath(item.Path, repoRoot);
            if (seen.Add(full))
            {
                yield return full;
            }
        }
    }

    private static Assembly LoadAssemblyCached(string path)
    {
        string full = Path.GetFullPath(path);
        lock (AssemblyGate)
        {
            if (AssemblyCache.TryGetValue(full, out Assembly? cached))
            {
                return cached;
            }

            AssemblyName name = AssemblyName.GetAssemblyName(full);
            Assembly? loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(item =>
                !item.IsDynamic && AssemblyName.ReferenceMatchesDefinition(item.GetName(), name));
            if (loaded is not null)
            {
                AssemblyCache[full] = loaded;
                return loaded;
            }

            try
            {
                Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(full);
                AssemblyCache[full] = assembly;
                return assembly;
            }
            catch (FileLoadException)
            {
                Assembly? byName = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(item =>
                    !item.IsDynamic && AssemblyName.ReferenceMatchesDefinition(item.GetName(), name));
                if (byName is not null)
                {
                    AssemblyCache[full] = byName;
                    return byName;
                }

                throw;
            }
        }
    }

    public static HarnessPluginHost Load(HarnessConfig config, string repoRoot, IHarnessLogger logger)
    {
        var host = new HarnessPluginHost();
        PluginsSettings settings = config.Plugins;
        if (!settings.Enabled)
        {
            logger.Info("plugin", "插件加载已关闭（plugins.enabled=false）。");
            return host;
        }

        var assemblies = new List<(string Path, List<string> Types, bool Required)>();

        foreach (string directory in settings.Directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            string fullDirectory = ResolvePath(directory, repoRoot);
            if (!Directory.Exists(fullDirectory))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(fullDirectory, "*.dll"))
            {
                assemblies.Add((file, [], false));
            }
        }

        foreach (PluginAssemblySettings item in settings.Assemblies.Where(item => item.Enabled))
        {
            if (string.IsNullOrWhiteSpace(item.Path))
            {
                continue;
            }

            assemblies.Add((ResolvePath(item.Path, repoRoot), [.. item.Types], item.Required));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string path, List<string> types, bool required) in assemblies)
        {
            if (!seen.Add(Path.GetFullPath(path)))
            {
                continue;
            }

            try
            {
                host.LoadAssembly(path, types, required, config, repoRoot, logger);
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or FileNotFoundException)
            {
                string message = $"加载插件程序集失败（{path}）：{ex.Message}";
                logger.Warn("plugin", message);
                host._plugins.Add(new HarnessPluginDescriptor(
                    Path.GetFileNameWithoutExtension(path), "加载失败", null, path, string.Empty, message));
            }
        }

        logger.Info("plugin", $"插件加载完成：{host._plugins.Count(item => item.Error is null)} 个已注册，{host._plugins.Count(item => item.Error is not null)} 个失败。");
        return host;
    }

    private void LoadAssembly(
        string path,
        List<string> typeNames,
        bool required,
        HarnessConfig config,
        string repoRoot,
        IHarnessLogger logger)
    {
        if (!File.Exists(path))
        {
            string message = $"插件程序集不存在：{path}";
            if (required)
            {
                throw new FileNotFoundException(message);
            }

            logger.Warn("plugin", message);
            this._plugins.Add(new HarnessPluginDescriptor(
                Path.GetFileNameWithoutExtension(path), "未找到程序集", null, path, string.Empty, message));
            return;
        }

        Assembly assembly = LoadAssemblyCached(path);
        Type[] candidates;
        try
        {
            candidates = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            candidates = ex.Types.Where(type => type is not null).Cast<Type>().ToArray();
        }

        var pluginTypes = candidates
            .Where(type => type is { IsAbstract: false, IsInterface: false } &&
                           typeof(IHarnessPlugin).IsAssignableFrom(type))
            .Where(type => typeNames.Count == 0 ||
                           typeNames.Any(name => string.Equals(name, type.FullName, StringComparison.Ordinal) ||
                                                 string.Equals(name, type.Name, StringComparison.Ordinal)))
            .ToList();

        // 类技能可以独立于 IHarnessPlugin 存在：程序集里只要有 IAgentClassSkill 实现就自动登记。
        int classSkills = ClassSkillRegistry.RegisterFromAssembly(assembly, logger);
        if (classSkills > 0)
        {
            logger.Info("plugin", $"从 {Path.GetFileName(path)} 发现 {classSkills} 个类技能。");
        }

        if (pluginTypes.Count == 0)
        {
            logger.Debug("plugin", $"程序集未发现 IHarnessPlugin 实现：{path}");
            return;
        }

        foreach (Type type in pluginTypes)
        {
            try
            {
                var plugin = (IHarnessPlugin)Activator.CreateInstance(type)!;
                plugin.Configure(new HarnessPluginContext
                {
                    Config = config,
                    RepoRoot = repoRoot,
                    Logger = logger,
                });

                this._plugins.Add(new HarnessPluginDescriptor(
                    plugin.Name,
                    plugin.Description,
                    plugin.Version,
                    Path.GetFileName(path),
                    type.FullName ?? type.Name,
                    null));
                logger.Info("plugin", $"已注册插件 {plugin.Name}（{type.FullName}）。");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warn("plugin", $"插件 {type.FullName} 初始化失败：{ex.Message}");
                this._plugins.Add(new HarnessPluginDescriptor(
                    type.Name, "初始化失败", null, Path.GetFileName(path), type.FullName ?? type.Name, ex.Message));
            }
        }
    }

    private static string ResolvePath(string path, string repoRoot)
        => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(repoRoot, path));
}
