using System.IO.Compression;
using AgentHarness.Core.Skills;

namespace AgentHarness.Hosting;

/// <summary>单个待导入技能的只读预览。</summary>
public sealed class SkillPreviewItem
{
    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    public string? Version { get; init; }

    public string Directory { get; init; } = string.Empty;

    public int FileCount { get; init; }

    public long TotalBytes { get; init; }

    public List<string> Scripts { get; init; } = [];

    public List<string> Resources { get; init; } = [];

    public List<string> Warnings { get; init; } = [];

    public bool Conflict { get; init; }
}

/// <summary>预览与校验结果：不落库、不改导入语义，仅做只读解析。</summary>
public sealed class SkillPreviewResult
{
    public bool Ok { get; init; }

    public string Kind { get; init; } = string.Empty;

    public string? ImportRoot { get; init; }

    public List<SkillPreviewItem> Skills { get; init; } = [];

    public List<string> Conflicts { get; init; } = [];

    public List<string> Errors { get; init; } = [];

    public int TotalFiles { get; init; }

    public long TotalBytes { get; init; }
}

/// <summary>
/// 技能导入前的只读预览：zip 在系统临时目录解压后解析，目录直接扫描，内联解析 frontmatter。
/// 复用 <see cref="SkillImporter"/> 的路径逃逸、条目数与体积限制，保证预览与导入判定一致。
/// </summary>
public static class SkillPreviewService
{
    public static SkillPreviewResult PreviewZip(
        Stream zipStream,
        string repoRoot,
        HarnessConfig config,
        IReadOnlyCollection<string> existingNames,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        string importRoot = SkillImporter.ResolveImportRoot(config, repoRoot);
        string temp = Path.Combine(Path.GetTempPath(), "agent-harness-preview-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            string archivePath = Path.Combine(temp, "archive.zip");
            using (var target = File.Create(archivePath))
            {
                zipStream.CopyTo(target);
            }

            if (new FileInfo(archivePath).Length > SkillImporter.MaxArchiveBytes)
            {
                throw new InvalidOperationException(
                    $"zip 包超过 {SkillImporter.MaxArchiveBytes / 1024 / 1024} MB 限制。");
            }

            string extracted = Path.Combine(temp, "content");
            SkillImporter.ExtractArchive(archivePath, extracted);
            return Build(extracted, "zip", repoRoot, importRoot, existingNames);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    public static SkillPreviewResult PreviewDirectory(
        string path,
        string repoRoot,
        IReadOnlyCollection<string> existingNames)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new SkillPreviewResult
            {
                Ok = false,
                Kind = "directory",
                Errors = ["目录路径不能为空。"],
            };
        }

        string absolute = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(repoRoot, path));
        if (!Directory.Exists(absolute))
        {
            return new SkillPreviewResult
            {
                Ok = false,
                Kind = "directory",
                Errors = [$"技能目录不存在：{path}"],
            };
        }

        SkillPreviewResult result = Build(absolute, "directory", repoRoot, null, existingNames);
        return new SkillPreviewResult
        {
            Ok = result.Ok,
            Kind = "directory",
            ImportRoot = path,
            Skills = result.Skills,
            Conflicts = result.Conflicts,
            Errors = result.Errors,
            TotalFiles = result.TotalFiles,
            TotalBytes = result.TotalBytes,
        };
    }

    public static SkillPreviewResult PreviewInline(
        string name,
        string description,
        string body,
        IReadOnlyCollection<string> existingNames)
    {
        string trimmedName = (name ?? string.Empty).Trim();
        string trimmedBody = body ?? string.Empty;
        var errors = new List<string>();
        if (trimmedName.Length is 0 or > 128)
        {
            errors.Add("技能名称长度需在 1-128 之间。");
        }

        if (string.IsNullOrWhiteSpace(trimmedBody))
        {
            errors.Add("内联技能正文不能为空。");
        }

        (SkillFrontmatter frontmatter, string parsedBody) = AgentSkillsSource.ParseFrontmatter(trimmedBody);
        // 内联技能的保存接口以表单 name/description 为准（body 只是 Markdown 正文），
        // 因此预览也用表单值判定，避免与真实落库结果不一致。
        string effectiveName = trimmedName;
        string effectiveDescription = string.IsNullOrWhiteSpace(description)
            ? (frontmatter.Description ?? string.Empty).Trim()
            : description.Trim();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(effectiveDescription))
        {
            warnings.Add("description 为空：模型只能看到技能名，建议补充一句话说明。");
        }

        if (!string.IsNullOrWhiteSpace(frontmatter.Name) &&
            !string.Equals(frontmatter.Name.Trim(), effectiveName, StringComparison.Ordinal))
        {
            warnings.Add(
                $"SKILL.md frontmatter 的 name「{frontmatter.Name.Trim()}」与表单名称不一致：保存后以表单名称「{effectiveName}」为准。");
        }

        bool conflict = existingNames.Contains(effectiveName, StringComparer.OrdinalIgnoreCase);
        if (conflict)
        {
            errors.Add($"同名技能已存在：{effectiveName}");
        }

        var item = new SkillPreviewItem
        {
            Name = effectiveName,
            Description = effectiveDescription,
            Version = ReadVersion(frontmatter),
            Directory = "（内联，无目录）",
            FileCount = 1,
            TotalBytes = System.Text.Encoding.UTF8.GetByteCount(parsedBody),
            Warnings = warnings,
            Conflict = conflict,
        };

        return new SkillPreviewResult
        {
            Ok = errors.Count == 0,
            Kind = "inline",
            Skills = errors.Count == 0 || effectiveName.Length > 0 ? [item] : [],
            Conflicts = conflict ? [effectiveName] : [],
            Errors = errors,
            TotalFiles = 1,
            TotalBytes = item.TotalBytes,
        };
    }

    private static SkillPreviewResult Build(
        string searchRoot,
        string kind,
        string repoRoot,
        string? importRoot,
        IReadOnlyCollection<string> existingNames)
    {
        List<string> skillFiles;
        try
        {
            skillFiles = SkillImporter.FindSkillFiles(searchRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new SkillPreviewResult
            {
                Ok = false,
                Kind = kind,
                Errors = [$"扫描技能文件失败：{ex.Message}"],
            };
        }

        if (skillFiles.Count == 0)
        {
            return new SkillPreviewResult
            {
                Ok = false,
                Kind = kind,
                ImportRoot = importRoot,
                Errors =
                [
                    "未找到 SKILL.md（Agent Skills 目录格式要求技能目录内包含 SKILL.md）。" +
                    $"当前顶层条目：{SkillImporter.DescribeTopLevel(searchRoot)}。",
                ],
            };
        }

        var items = new List<SkillPreviewItem>();
        var conflicts = new List<string>();
        var errors = new List<string>();
        int totalFiles = 0;
        long totalBytes = 0;

        foreach (string skillFile in skillFiles)
        {
            AgentSkill skill;
            try
            {
                skill = AgentSkillsSource.LoadSkill(skillFile);
            }
            catch (Exception ex) when (ex is IOException or FormatException)
            {
                errors.Add($"{Path.GetRelativePath(searchRoot, skillFile)}：{ex.Message}");
                continue;
            }

            string name = SkillImporter.SanitizeName(skill.Name);
            (int files, long bytes) = CountFiles(Path.GetDirectoryName(skillFile)!);
            totalFiles += files;
            totalBytes += bytes;
            bool conflict = existingNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                            (importRoot is not null && Directory.Exists(Path.Combine(importRoot, name)));
            if (conflict)
            {
                conflicts.Add(name);
            }

            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(skill.Description))
            {
                warnings.Add("description 为空：模型只能看到技能名，建议补充一句话说明。");
            }

            items.Add(new SkillPreviewItem
            {
                Name = name,
                Description = skill.Description,
                Version = ReadVersion(skill.Frontmatter),
                Directory = Path.GetRelativePath(searchRoot, Path.GetDirectoryName(skillFile)!).Replace('\\', '/'),
                FileCount = files,
                TotalBytes = bytes,
                Scripts = skill.Scripts.ToList(),
                Resources = skill.Resources.ToList(),
                Warnings = warnings,
                Conflict = conflict,
            });
        }

        items.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        List<string> distinctConflicts = conflicts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToList();
        if (distinctConflicts.Count > 0)
        {
            errors.Add($"同名技能已存在：{string.Join("、", distinctConflicts)}。请重命名或先删除同名技能，预览阶段不会覆盖。");
        }

        return new SkillPreviewResult
        {
            Ok = errors.Count == 0 && items.Count > 0,
            Kind = kind,
            ImportRoot = importRoot is null ? null : Path.GetRelativePath(repoRoot, importRoot),
            Skills = items,
            Conflicts = distinctConflicts,
            Errors = errors,
            TotalFiles = totalFiles,
            TotalBytes = totalBytes,
        };
    }

    private static string? ReadVersion(SkillFrontmatter frontmatter)
    {
        foreach (string key in new[] { "version", "metadata.version" })
        {
            if (frontmatter.Metadata.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static (int Files, long Bytes) CountFiles(string directory)
    {
        int files = 0;
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (relative.Contains("/__pycache__/", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("__pycache__/", StringComparison.OrdinalIgnoreCase) ||
                relative.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            files++;
            bytes += new FileInfo(file).Length;
        }

        return (files, bytes);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // 预览临时目录清理失败不影响结果。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}
