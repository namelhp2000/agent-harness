using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Skills;

/// <summary>技能的前置元数据（agentskills.io 规范中的 YAML frontmatter）。</summary>
public sealed class SkillFrontmatter
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string? License { get; set; }

    public string? Compatibility { get; set; }

    public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>一个技能：SKILL.md 正文 + 资源文件 + 脚本。</summary>
public sealed class AgentSkill
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    public required string Body { get; init; }

    public required string DirectoryPath { get; init; }

    public required string SkillFilePath { get; init; }

    /// <summary>来源类型（directory / inline / 插件自定义）。</summary>
    public string SourceType { get; init; } = "directory";

    /// <summary>
    /// 来源归类：builtin（仓库内置）/ imported（zip/Git 导入）/ external（额外目录、插件）/
    /// inline（配置内联）/ mcp / class。用于列表分组与重名优先级。
    /// </summary>
    public string Origin { get; init; } = "external";

    /// <summary>内联技能没有真实目录，浏览时只展示 SKILL.md 虚拟文件。</summary>
    public bool IsInline => string.Equals(this.SourceType, "inline", StringComparison.OrdinalIgnoreCase);

    /// <summary>非文件系统技能（内联 / MCP / 类技能）：内容通过 <see cref="ContentProvider"/> 或正文获取。</summary>
    public bool IsVirtual => string.Equals(this.SourceType, "inline", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(this.SourceType, "mcp", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(this.SourceType, "class", StringComparison.OrdinalIgnoreCase);

    /// <summary>资源读取与脚本执行的内容提供器；为 null 时按本地目录处理。</summary>
    public ISkillContentProvider? ContentProvider { get; init; }

    public SkillFrontmatter Frontmatter { get; init; } = new();

    public List<string> Resources { get; } = [];

    public List<string> Scripts { get; } = [];
}

/// <summary>内联技能定义（来自配置，不需要文件系统）。</summary>
public sealed class InlineSkillDefinition
{
    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;
}

/// <summary>同名技能冲突：记录最终生效的版本与被忽略的版本，避免静默覆盖。</summary>
public sealed class SkillConflict
{
    public required string Name { get; init; }

    public required string KeptOrigin { get; init; }

    public required string KeptPath { get; init; }

    public required string IgnoredOrigin { get; init; }

    public required string IgnoredPath { get; init; }
}

/// <summary>
/// 技能来源：从文件系统扫描 SKILL.md。实现“渐进披露”的第一层（只暴露 name/description）。
/// </summary>
public sealed class AgentSkillsSource
{
    private readonly List<AgentSkill> _skills = [];
    private readonly List<SkillConflict> _conflicts = [];

    public IReadOnlyList<AgentSkill> Skills => this._skills;

    /// <summary>加载过程中被同名技能覆盖的记录（用于配置页与导入结果提示）。</summary>
    public IReadOnlyList<SkillConflict> Conflicts => this._conflicts;

    /// <summary>
    /// 重名优先级：数字越小越优先。显式配置 &gt; 用户导入 &gt; 额外目录 &gt; 仓库内置 &gt; MCP &gt; 类技能。
    /// </summary>
    public static int OriginRank(string? origin) => origin?.Trim().ToLowerInvariant() switch
    {
        "inline" => 0,
        "imported" => 1,
        "external" => 2,
        "builtin" => 3,
        "mcp" => 4,
        "class" => 5,
        _ => 6,
    };

    public void Add(AgentSkill skill)
    {
        int index = this._skills.FindIndex(item =>
            string.Equals(item.Name, skill.Name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            this._skills.Add(skill);
            return;
        }

        AgentSkill existing = this._skills[index];
        bool sameLocation = string.Equals(existing.DirectoryPath, skill.DirectoryPath, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(existing.Origin, skill.Origin, StringComparison.OrdinalIgnoreCase);
        if (sameLocation)
        {
            // 多档案共用同一份扫描结果时会出现完全相同的一条，重复加入不算冲突。
            return;
        }

        int newRank = OriginRank(skill.Origin);
        int oldRank = OriginRank(existing.Origin);
        bool replace = newRank < oldRank ||
                       (newRank == oldRank && string.Compare(
                           skill.DirectoryPath, existing.DirectoryPath, StringComparison.OrdinalIgnoreCase) < 0);
        if (replace)
        {
            this._skills[index] = skill;
            this._conflicts.Add(new SkillConflict
            {
                Name = skill.Name,
                KeptOrigin = skill.Origin,
                KeptPath = skill.DirectoryPath,
                IgnoredOrigin = existing.Origin,
                IgnoredPath = existing.DirectoryPath,
            });
            return;
        }

        this._conflicts.Add(new SkillConflict
        {
            Name = skill.Name,
            KeptOrigin = existing.Origin,
            KeptPath = existing.DirectoryPath,
            IgnoredOrigin = skill.Origin,
            IgnoredPath = skill.DirectoryPath,
        });
    }

    public AgentSkill? Find(string name)
        => this._skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>按名称通配符过滤技能（include 为空表示不限制；exclude 优先）。</summary>
    public static bool IsSelected(string name, IReadOnlyList<string> include, IReadOnlyList<string> exclude)
    {
        if (exclude.Any(pattern => GlobMatch(name, pattern)))
        {
            return false;
        }

        return include.Count == 0 || include.Any(pattern => GlobMatch(name, pattern));
    }

    public static bool GlobMatch(string value, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        string[] parts = pattern.Split('*');
        int index = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            int found = value.IndexOf(part, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            if (i == 0 && !pattern.StartsWith('*') && found != 0)
            {
                return false;
            }

            index = found + part.Length;
        }

        return pattern.EndsWith('*') || index == value.Length;
    }

    public static AgentSkill CreateInlineSkill(InlineSkillDefinition definition)
    {
        string name = string.IsNullOrWhiteSpace(definition.Name) ? "inline-skill" : definition.Name.Trim();
        string directory = Path.Combine(Path.GetTempPath(), "agent-harness-inline-skills", name);
        return new AgentSkill
        {
            Name = name,
            Description = definition.Description ?? string.Empty,
            Body = definition.Body ?? string.Empty,
            DirectoryPath = directory,
            SkillFilePath = Path.Combine(directory, "SKILL.md"),
            SourceType = "inline",
            Origin = "inline",
            Frontmatter = new SkillFrontmatter
            {
                Name = name,
                Description = definition.Description ?? string.Empty,
            },
        };
    }

    /// <summary>扫描多个根目录下的 **/SKILL.md（走技能来源注册表，内置 directory 实现）。</summary>
    public static AgentSkillsSource FromDirectories(IEnumerable<string> directories, IHarnessLogger? logger = null)
        => BuildFromRequests(directories.Select(SkillSourceRequest.Directory).ToList(), logger);

    /// <summary>按来源请求加载技能；未知来源类型记录告警并跳过。</summary>
    public static AgentSkillsSource BuildFromRequests(
        IReadOnlyList<SkillSourceRequest> requests,
        IHarnessLogger? logger = null)
        => BuildFromRequestsAsync(requests, logger).ConfigureAwait(false).GetAwaiter().GetResult();

    public static async Task<AgentSkillsSource> BuildFromRequestsAsync(
        IReadOnlyList<SkillSourceRequest> requests,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default,
        Mcp.IMcpClientProvider? mcpClients = null)
    {
        logger ??= new ConsoleHarnessLogger();
        var source = new AgentSkillsSource();

        foreach (SkillSourceRequest request in requests)
        {
            if (!SkillSourceRegistry.TryGet(request.Type, out ISkillSource loader))
            {
                string available = string.Join(" / ", SkillSourceRegistry.List().Select(item => item.Type));
                logger.Warn("skills", $"未知技能来源类型 '{request.Type}'（可用：{available}），已跳过。");
                continue;
            }

            IReadOnlyList<AgentSkill> loaded = await loader
                .LoadAsync(new SkillSourceContext { Request = request, Logger = logger, McpClients = mcpClients }, cancellationToken)
                .ConfigureAwait(false);

            foreach (AgentSkill skill in loaded)
            {
                source.Add(skill);
            }
        }

        return source;
    }

    /// <summary>组合文件系统技能与内联技能，并应用 include / exclude 过滤。</summary>
    public static AgentSkillsSource Build(
        IEnumerable<string> directories,
        IEnumerable<InlineSkillDefinition> inlineSkills,
        IReadOnlyList<string> include,
        IReadOnlyList<string> exclude,
        IHarnessLogger? logger = null)
        => BuildAsync(directories, inlineSkills, include, exclude, logger).ConfigureAwait(false).GetAwaiter().GetResult();

    public static async Task<AgentSkillsSource> BuildAsync(
        IEnumerable<string> directories,
        IEnumerable<InlineSkillDefinition> inlineSkills,
        IReadOnlyList<string> include,
        IReadOnlyList<string> exclude,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        logger ??= new ConsoleHarnessLogger();
        var requests = directories.Select(SkillSourceRequest.Directory).ToList();

        foreach (InlineSkillDefinition definition in inlineSkills)
        {
            if (string.IsNullOrWhiteSpace(definition.Name) || string.IsNullOrWhiteSpace(definition.Body))
            {
                continue;
            }

            requests.Add(new SkillSourceRequest
            {
                Type = "inline",
                Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["name"] = definition.Name,
                    ["description"] = definition.Description ?? string.Empty,
                    ["body"] = definition.Body,
                },
            });
        }

        AgentSkillsSource source = await BuildFromRequestsAsync(requests, logger, cancellationToken).ConfigureAwait(false);
        return source.Filter(include, exclude);
    }

    /// <summary>返回过滤后的新来源（不修改原对象，便于多档案共用基础扫描结果）。</summary>
    public AgentSkillsSource Filter(IReadOnlyList<string> include, IReadOnlyList<string> exclude)
    {
        if (include.Count == 0 && exclude.Count == 0)
        {
            return this;
        }

        var filtered = new AgentSkillsSource();
        foreach (AgentSkill skill in this._skills.Where(s => IsSelected(s.Name, include, exclude)))
        {
            filtered.Add(skill);
        }

        filtered._conflicts.AddRange(this._conflicts);
        return filtered;
    }

    /// <summary>返回只含指定名称的新来源（绑定为显式清单时使用）。</summary>
    public AgentSkillsSource FilterNames(IReadOnlyList<string> names)
    {
        var allowed = new HashSet<string>(
            (names ?? []).Select(name => (name ?? string.Empty).Trim()).Where(name => name.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        var filtered = new AgentSkillsSource();
        foreach (AgentSkill skill in this._skills.Where(s => allowed.Contains(s.Name)))
        {
            filtered.Add(skill);
        }

        filtered._conflicts.AddRange(this._conflicts);
        return filtered;
    }

    /// <summary>剔除某个来源归类的技能（用于“内置技能默认不可见”的规则）。</summary>
    public AgentSkillsSource WithoutOrigin(string origin)
    {
        var filtered = new AgentSkillsSource();
        foreach (AgentSkill skill in this._skills.Where(s =>
                     !string.Equals(s.Origin, origin, StringComparison.OrdinalIgnoreCase)))
        {
            filtered.Add(skill);
        }

        filtered._conflicts.AddRange(this._conflicts);
        return filtered;
    }

    public static AgentSkill LoadSkill(string skillFilePath, string? origin = null)
    {
        string fullPath = Path.GetFullPath(skillFilePath);
        string content = File.ReadAllText(fullPath);
        (SkillFrontmatter frontmatter, string body) = ParseFrontmatter(content);

        string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        string name = !string.IsNullOrWhiteSpace(frontmatter.Name)
            ? frontmatter.Name
            : Path.GetFileName(directory);

        var skill = new AgentSkill
        {
            Name = name,
            Description = frontmatter.Description,
            Body = body,
            DirectoryPath = directory,
            SkillFilePath = fullPath,
            Origin = string.IsNullOrWhiteSpace(origin) ? "external" : origin,
            Frontmatter = frontmatter,
        };

        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (string.Equals(relative, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 跳过 Python/构建缓存，避免 __pycache__/*.pyc 被当成可执行脚本暴露给模型。
            if (relative.Contains("/__pycache__/", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("__pycache__/", StringComparison.OrdinalIgnoreCase) ||
                relative.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".pyo", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (relative.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
            {
                skill.Scripts.Add(relative);
            }
            else if (!Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal))
            {
                skill.Resources.Add(relative);
            }
        }

        skill.Resources.Sort(StringComparer.Ordinal);
        skill.Scripts.Sort(StringComparer.Ordinal);
        return skill;
    }

    /// <summary>极简 YAML frontmatter 解析（只支持本规范用到的 key: value 与一层嵌套）。</summary>
    public static (SkillFrontmatter Frontmatter, string Body) ParseFrontmatter(string content)
    {
        var frontmatter = new SkillFrontmatter();
        string normalized = content.Replace("\r\n", "\n");

        if (!normalized.StartsWith("---", StringComparison.Ordinal))
        {
            return (frontmatter, content);
        }

        int end = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return (frontmatter, content);
        }

        string yaml = normalized[3..end].Trim('\n');
        string body = normalized[(end + 4)..].TrimStart('\n');
        string? currentSection = null;

        foreach (string rawLine in yaml.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.TrimStart().StartsWith('#'))
            {
                continue;
            }

            bool nested = rawLine.StartsWith("  ", StringComparison.Ordinal) || rawLine.StartsWith('\t');
            string line = rawLine.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string key = line[..colon].Trim();
            string value = Unquote(line[(colon + 1)..].Trim());

            if (nested && currentSection is not null)
            {
                frontmatter.Metadata[$"{currentSection}.{key}"] = value;
                continue;
            }

            if (string.IsNullOrEmpty(value))
            {
                currentSection = key;
                continue;
            }

            currentSection = null;
            switch (key.ToLowerInvariant())
            {
                case "name":
                    frontmatter.Name = value;
                    break;
                case "description":
                    frontmatter.Description = value;
                    break;
                case "license":
                    frontmatter.License = value;
                    break;
                case "compatibility":
                    frontmatter.Compatibility = value;
                    break;
                default:
                    frontmatter.Metadata[key] = value;
                    break;
            }
        }

        return (frontmatter, body);
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            value = value[1..^1];
        }

        return Regex.Replace(value, @"\s+#.*$", string.Empty).Trim();
    }
}
