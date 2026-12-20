using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;

namespace AgentHarness.Core.Skills;

/// <summary>
/// 技能来源请求：对应配置中的 skills.sources[] 或档案追加目录。
/// Type 用于在 <see cref="SkillSourceRegistry"/> 中查找加载器，Options 传递给具体实现。
/// </summary>
public sealed class SkillSourceRequest
{
    public string Type { get; init; } = "directory";

    /// <summary>目录来源的绝对路径（MCP 来源可用 options.server 代替）。</summary>
    public string Root { get; init; } = string.Empty;

    /// <summary>实现自定义加载参数（内联技能使用 name / description / body）。</summary>
    public Dictionary<string, string> Options { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static SkillSourceRequest Directory(string path) => new() { Type = "directory", Root = path };
}

public sealed class SkillSourceContext
{
    public required SkillSourceRequest Request { get; init; }

    public required IHarnessLogger Logger { get; init; }

    /// <summary>运行时的 MCP 连接（MCP 技能来源用它复用已连接服务器，避免重复拉起进程）。</summary>
    public IMcpClientProvider? McpClients { get; init; }
}

/// <summary>
/// 技能来源接口：从目录、压缩包、Git 仓库、远程注册表等位置产出 AgentSkill。
/// 插件实现该接口并注册到 <see cref="SkillSourceRegistry"/>，配置里写 type 即可启用。
/// </summary>
public interface ISkillSource
{
    string Type { get; }

    string Description { get; }

    Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default);
}

/// <summary>技能来源注册表：内置 directory / inline / mcp / class，支持插件扩展。</summary>
public static class SkillSourceRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ISkillSource> Sources = new(StringComparer.OrdinalIgnoreCase);

    static SkillSourceRegistry()
    {
        Register(new DirectorySkillSource());
        Register(new InlineSkillSource());
        Register(new McpSkillSource());
        Register(new ClassSkillsSource());
    }

    public static IReadOnlyList<ISkillSource> List()
    {
        lock (Gate)
        {
            return Sources.Values.OrderBy(source => source.Type, StringComparer.Ordinal).ToList();
        }
    }

    public static void Register(ISkillSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(source.Type))
        {
            throw new ArgumentException("技能来源类型不能为空。", nameof(source));
        }

        lock (Gate)
        {
            Sources[source.Type.Trim()] = source;
        }
    }

    public static bool TryGet(string? type, out ISkillSource source)
    {
        lock (Gate)
        {
            if (!string.IsNullOrWhiteSpace(type) && Sources.TryGetValue(type.Trim(), out ISkillSource? found))
            {
                source = found;
                return true;
            }
        }

        source = null!;
        return false;
    }
}

/// <summary>目录来源：扫描 root 下的 **/SKILL.md（agentskills.io 目录格式）。</summary>
public sealed class DirectorySkillSource : ISkillSource
{
    public string Type => "directory";

    public string Description => "递归扫描目录下的 SKILL.md";

    public Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default)
    {
        HarnessMetrics.Count("skills.scan");
        using HarnessMetrics.Scope scanScope = HarnessMetrics.Measure("skills.scan.ms");
        var skills = new List<AgentSkill>();
        string root = context.Request.Root;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            context.Logger.Debug("skills", $"技能目录不存在，跳过：{root}");
            return Task.FromResult<IReadOnlyList<AgentSkill>>(skills);
        }

        List<string> files;
        try
        {
            // Linux 下文件名大小写敏感；按文件名过滤，兼容 skill.md / Skill.md 等写法。
            // 排序保证同一目录内重名技能的结果稳定，不受文件系统枚举顺序影响。
            files = Directory
                .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException ex)
        {
            context.Logger.Warn("skills", $"扫描技能目录失败：{ex.Message}");
            return Task.FromResult<IReadOnlyList<AgentSkill>>(skills);
        }

        string configuredOrigin = context.Request.Options.TryGetValue("origin", out string? origin) &&
                                  !string.IsNullOrWhiteSpace(origin)
            ? origin.Trim()
            : "external";

        // 同一目录在多个档案 / 多次配置保存中被反复扫描：签名（路径+修改时间+大小+目录 mtime）不变
        // 就直接复用已解析技能，跳过读取全部 SKILL.md 正文与递归枚举资源/脚本文件。
        string signature = SkillScanCache.ComputeSignature(root, files);
        if (SkillScanCache.TryGet(root, configuredOrigin, signature, out IReadOnlyList<AgentSkill> cached))
        {
            HarnessMetrics.Count("skills.cache.hit");
            return Task.FromResult(cached);
        }

        HarnessMetrics.Count("skills.load");
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                string skillOrigin = relative.StartsWith("imported/", StringComparison.OrdinalIgnoreCase) ||
                                     relative.Contains("/imported/", StringComparison.OrdinalIgnoreCase)
                    ? "imported"
                    : configuredOrigin;
                AgentSkill skill = AgentSkillsSource.LoadSkill(file, skillOrigin);
                skills.Add(skill);
                context.Logger.Debug("skills", $"加载技能 {skill.Name}（{skillOrigin}：{file}）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                context.Logger.Warn("skills", $"技能加载失败（{file}）：{ex.Message}");
            }
        }

        SkillScanCache.Store(root, configuredOrigin, signature, skills);
        return Task.FromResult<IReadOnlyList<AgentSkill>>(skills);
    }
}

/// <summary>内联来源：正文直接来自配置，不需要文件系统。</summary>
public sealed class InlineSkillSource : ISkillSource
{
    public string Type => "inline";

    public string Description => "配置内联的 Markdown 技能正文";

    public Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default)
    {
        context.Request.Options.TryGetValue("name", out string? name);
        context.Request.Options.TryGetValue("description", out string? description);
        context.Request.Options.TryGetValue("body", out string? body);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(body))
        {
            return Task.FromResult<IReadOnlyList<AgentSkill>>([]);
        }

        AgentSkill skill = AgentSkillsSource.CreateInlineSkill(new InlineSkillDefinition
        {
            Name = name,
            Description = description ?? string.Empty,
            Body = body,
        });

        return Task.FromResult<IReadOnlyList<AgentSkill>>([skill]);
    }
}
