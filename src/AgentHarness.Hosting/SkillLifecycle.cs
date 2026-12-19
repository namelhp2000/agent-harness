using AgentHarness.Core.Skills;

namespace AgentHarness.Hosting;

/// <summary>技能删除归类：决定页面允许的操作与提示。</summary>
public enum SkillRemovalKind
{
    /// <summary>仓库内置技能（skills/ 目录），禁止页面物理删除。</summary>
    Builtin,

    /// <summary>MCP / 类技能：由服务器或代码提供，页面不管理。</summary>
    Managed,

    /// <summary>内联技能：删除数据库元数据即可。</summary>
    Inline,

    /// <summary>导入技能：位于 &lt;扫描目录&gt;/imported 下，可安全物理删除。</summary>
    Imported,

    /// <summary>外部目录技能：用户自己的目录，页面不删除文件。</summary>
    External,
}

/// <summary>删除前的计划：包含能否删除、原因与影响面（文件数/体积/嵌套技能）。</summary>
public sealed class SkillRemovalPlan
{
    public required AgentSkill Skill { get; init; }

    public required SkillRemovalKind Kind { get; init; }

    public required string Directory { get; init; }

    public int FileCount { get; init; }

    public long TotalBytes { get; init; }

    /// <summary>删除该目录会一并移除的嵌套技能（子目录中的 SKILL.md）。</summary>
    public List<string> NestedSkills { get; } = [];

    /// <summary>不能删除时的原因；为空表示可删除。</summary>
    public string? BlockedReason { get; init; }

    public bool CanDelete => this.BlockedReason is null;

    public string KindLabel => this.Kind switch
    {
        SkillRemovalKind.Builtin => "builtin",
        SkillRemovalKind.Managed => "managed",
        SkillRemovalKind.Inline => "inline",
        SkillRemovalKind.Imported => "imported",
        _ => "external",
    };
}

/// <summary>删除执行结果：删除的文件数、目录与告警，用于写操作日志与前端提示。</summary>
public sealed class SkillRemovalResult
{
    public required string Name { get; init; }

    public required string Kind { get; init; }

    public int DeletedFiles { get; init; }

    public long DeletedBytes { get; init; }

    public string? DeletedDirectory { get; init; }

    public List<string> NestedSkills { get; } = [];

    public List<string> Warnings { get; } = [];
}

/// <summary>
/// 技能生命周期：判定技能能否删除，并只对“平台自己管理”的目录做物理删除。
/// 规则与来源归类（builtin / imported / external / inline / mcp / class）保持一一对应，
/// 避免把用户目录或内置能力误删。
/// </summary>
public static class SkillLifecycle
{
    public static SkillRemovalPlan Plan(
        AgentSkill skill,
        HarnessConfig config,
        IReadOnlyList<AgentSkill> catalog)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(config);

        string origin = (skill.Origin ?? string.Empty).Trim().ToLowerInvariant();
        string directory = skill.DirectoryPath ?? string.Empty;

        if (origin == "builtin")
        {
            (int files, long bytes) = CountFiles(directory);
            return new SkillRemovalPlan
            {
                Skill = skill,
                Kind = SkillRemovalKind.Builtin,
                Directory = directory,
                FileCount = files,
                TotalBytes = bytes,
                BlockedReason =
                    $"「{skill.Name}」是仓库内置技能（skills/ 目录），禁止在页面物理删除，以免破坏内置能力。" +
                    "如需调整，请修改仓库中的技能文件后重新加载。",
            };
        }

        if (origin is "mcp" or "class")
        {
            return new SkillRemovalPlan
            {
                Skill = skill,
                Kind = SkillRemovalKind.Managed,
                Directory = directory,
                BlockedReason = origin == "mcp"
                    ? $"「{skill.Name}」来自 MCP 服务器接入，请在「MCP」页签停用或删除对应服务器。"
                    : $"「{skill.Name}」是代码/插件提供的类技能，无法在页面删除。",
            };
        }

        if (skill.IsInline || origin == "inline")
        {
            return new SkillRemovalPlan
            {
                Skill = skill,
                Kind = SkillRemovalKind.Inline,
                Directory = directory,
                FileCount = 0,
                TotalBytes = 0,
            };
        }

        if (!Directory.Exists(directory))
        {
            return new SkillRemovalPlan
            {
                Skill = skill,
                Kind = SkillRemovalKind.External,
                Directory = directory,
                BlockedReason = $"技能目录已不存在：{directory}。请刷新列表；如需清理记录请联系管理员。",
            };
        }

        if (IsUnderImported(skill, config))
        {
            (int files, long bytes) = CountFiles(directory);
            var plan = new SkillRemovalPlan
            {
                Skill = skill,
                Kind = SkillRemovalKind.Imported,
                Directory = directory,
                FileCount = files,
                TotalBytes = bytes,
            };

            string prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) +
                            Path.DirectorySeparatorChar;
            foreach (AgentSkill other in catalog)
            {
                if (ReferenceEquals(other, skill))
                {
                    continue;
                }

                string otherDirectory = other.DirectoryPath ?? string.Empty;
                if (otherDirectory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    plan.NestedSkills.Add(other.Name);
                }
            }

            return plan;
        }

        (int externalFiles, long externalBytes) = CountFiles(directory);
        return new SkillRemovalPlan
        {
            Skill = skill,
            Kind = SkillRemovalKind.External,
            Directory = directory,
            FileCount = externalFiles,
            TotalBytes = externalBytes,
            BlockedReason =
                $"「{skill.Name}」位于外部目录来源（{skill.SourceType}），本页不会删除用户目录。" +
                "请在磁盘上删除该技能目录后刷新，或改用「添加技能 → 上传 zip」导入后再删除。",
        };
    }

    /// <summary>执行删除：目前只对 imported 目录做物理删除；内联技能由 Web 层删除元数据。</summary>
    public static SkillRemovalResult Remove(SkillRemovalPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.CanDelete)
        {
            throw new InvalidOperationException(plan.BlockedReason ?? "该技能不允许删除。");
        }

        if (plan.Kind != SkillRemovalKind.Imported)
        {
            return new SkillRemovalResult
            {
                Name = plan.Skill.Name,
                Kind = plan.KindLabel,
                DeletedFiles = 0,
                DeletedBytes = 0,
            };
        }

        string directory = Path.GetFullPath(plan.Directory);
        if (Path.GetPathRoot(directory)?.Equals(
                directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new InvalidOperationException("拒绝删除磁盘根目录。");
        }

        var info = new DirectoryInfo(directory);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException("技能目录是符号链接，已拒绝删除以避免影响链接目标。");
        }

        try
        {
            info.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"删除技能目录失败：{ex.Message}");
        }

        var result = new SkillRemovalResult
        {
            Name = plan.Skill.Name,
            Kind = plan.KindLabel,
            DeletedFiles = plan.FileCount,
            DeletedBytes = plan.TotalBytes,
            DeletedDirectory = directory,
        };
        result.NestedSkills.AddRange(plan.NestedSkills);
        if (plan.NestedSkills.Count > 0)
        {
            result.Warnings.Add($"同时删除了 {plan.NestedSkills.Count} 个嵌套技能：{string.Join("、", plan.NestedSkills)}");
        }

        return result;
    }

    /// <summary>导入技能必须位于某个扫描目录下的 imported/ 子目录；否则按外部目录处理，不做物理删除。</summary>
    private static bool IsUnderImported(AgentSkill skill, HarnessConfig config)
    {
        string directory;
        try
        {
            directory = Path.GetFullPath(skill.DirectoryPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        foreach (string path in config.Skills.Paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            string scanRoot;
            try
            {
                scanRoot = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            string importedRoot = Path.Combine(scanRoot, "imported")
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (directory.StartsWith(importedRoot, StringComparison.OrdinalIgnoreCase) &&
                !directory.Equals(
                    importedRoot.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static (int Files, long Bytes) CountFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return (0, 0);
        }

        int files = 0;
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(directory);
        int visited = 0;
        while (pending.Count > 0 && visited++ < 10_000)
        {
            string current = pending.Pop();
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                foreach (string file in Directory.EnumerateFiles(current))
                {
                    var info = new FileInfo(file);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    files++;
                    bytes += info.Length;
                }

                foreach (string child in Directory.EnumerateDirectories(current))
                {
                    pending.Push(child);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 目录不可读时按已统计部分返回，删除阶段会给出具体错误。
            }
        }

        return (files, bytes);
    }
}
