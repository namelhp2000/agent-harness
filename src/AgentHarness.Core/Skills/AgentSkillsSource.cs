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

/// <summary>
/// 技能来源：从文件系统扫描 SKILL.md。实现“渐进披露”的第一层（只暴露 name/description）。
/// </summary>
public sealed class AgentSkillsSource
{
    private readonly List<AgentSkill> _skills = [];

    public IReadOnlyList<AgentSkill> Skills => this._skills;

    public void Add(AgentSkill skill)
    {
        if (this._skills.Any(s => string.Equals(s.Name, skill.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        this._skills.Add(skill);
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

        return filtered;
    }

    public static AgentSkill LoadSkill(string skillFilePath)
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
            Frontmatter = frontmatter,
        };

        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (string.Equals(relative, "SKILL.md", StringComparison.OrdinalIgnoreCase))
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
