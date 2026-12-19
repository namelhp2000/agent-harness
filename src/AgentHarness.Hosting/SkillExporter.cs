using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AgentHarness.Core.Skills;

namespace AgentHarness.Hosting;

/// <summary>导出结果：zip 内容、下载文件名与统计信息。</summary>
public sealed class SkillExportResult
{
    public required string FileName { get; init; }

    public required byte[] Content { get; init; }

    public string Name { get; init; } = string.Empty;

    public string? Version { get; init; }

    public int FileCount { get; init; }

    public long TotalBytes { get; init; }

    /// <summary>内联技能没有磁盘目录，导出时合成 SKILL.md。</summary>
    public bool Synthesized { get; init; }

    public List<string> Warnings { get; } = [];
}

/// <summary>
/// 技能导出：把技能目录（或内联正文）打包为可再次导入的 zip。
/// 包内结构保持 Agent Skills 约定（技能目录内容 + SKILL.md），并附 manifest.json 记录来源与版本；
/// 同时复用导入侧的体积/条目上限与路径逃逸校验，保证“导出的包一定能被导入”。
/// </summary>
public static class SkillExporter
{
    public const long MaxExportBytes = SkillImporter.MaxArchiveBytes;

    public const int MaxExportFiles = SkillImporter.MaxArchiveEntries;

    /// <summary>导出时跳过的缓存/临时目录与文件后缀。</summary>
    private static readonly string[] SkippedDirectories = [".git", "__pycache__", "node_modules", ".venv", "venv"];

    private static readonly string[] SkippedSuffixes = [".pyc", ".pyo", ".tmp"];

    public static SkillExportResult Export(AgentSkill skill)
    {
        ArgumentNullException.ThrowIfNull(skill);

        var files = new List<(string Relative, string FullPath)>();
        bool synthesized = skill.IsInline || !Directory.Exists(skill.DirectoryPath);
        byte[]? synthesizedContent = null;
        if (synthesized)
        {
            synthesizedContent = Encoding.UTF8.GetBytes(BuildSkillMarkdown(skill));
        }
        else
        {
            files.AddRange(EnumerateFiles(skill.DirectoryPath));
        }

        string? version = ReadVersion(skill.Frontmatter);
        var manifest = new
        {
            name = skill.Name,
            description = skill.Description,
            version,
            origin = skill.Origin,
            sourceType = skill.SourceType,
            exportedAt = DateTime.UtcNow.ToString("O"),
            files = synthesized
                ? new List<string> { "SKILL.md" }
                : files.Select(item => item.Relative).OrderBy(item => item, StringComparer.Ordinal).ToList(),
        };

        using var buffer = new MemoryStream();
        long totalBytes = 0;
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (synthesized)
            {
                ZipArchiveEntry entry = archive.CreateEntry("SKILL.md", CompressionLevel.Optimal);
                entry.LastWriteTime = DateTimeOffset.Now;
                using Stream output = entry.Open();
                output.Write(synthesizedContent!);
                totalBytes += synthesizedContent!.Length;
            }
            else
            {
                foreach ((string relative, string fullPath) in files)
                {
                    var info = new FileInfo(fullPath);
                    totalBytes += info.Length;
                    if (totalBytes > MaxExportBytes)
                    {
                        throw new InvalidOperationException(
                            $"技能体积超过导出上限（{MaxExportBytes / 1024 / 1024} MB），已中止导出。");
                    }

                    ZipArchiveEntry entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
                    entry.LastWriteTime = info.LastWriteTime;
                    using Stream input = File.OpenRead(fullPath);
                    using Stream output = entry.Open();
                    input.CopyTo(output);
                }
            }

            ZipArchiveEntry manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
            manifestEntry.LastWriteTime = DateTimeOffset.Now;
            using (Stream output = manifestEntry.Open())
            {
                JsonSerializer.Serialize(output, manifest, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                });
            }
        }

        var result = new SkillExportResult
        {
            FileName = BuildFileName(skill.Name, version),
            Content = buffer.ToArray(),
            Name = skill.Name,
            Version = version,
            FileCount = (synthesized ? 1 : files.Count) + 1,
            TotalBytes = totalBytes,
            Synthesized = synthesized,
        };

        if (synthesized)
        {
            result.Warnings.Add("内联技能没有磁盘目录，已按当前正文合成 SKILL.md 后导出。");
        }

        return result;
    }

    /// <summary>遍历技能目录：跳过符号链接、缓存目录与临时文件，并校验所有路径仍在技能目录内。</summary>
    private static List<(string Relative, string FullPath)> EnumerateFiles(string root)
    {
        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException($"技能目录路径非法：{root}");
        }

        string prefix = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                        Path.DirectorySeparatorChar;
        var results = new List<(string Relative, string FullPath)>();
        var pending = new Stack<string>();
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"读取技能目录失败：{ex.Message}");
            }

            foreach (string entryPath in entries)
            {
                string name = Path.GetFileName(entryPath);
                if (ShouldSkipName(name))
                {
                    continue;
                }

                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    // 符号链接可能指向技能目录之外，一律不导出。
                    continue;
                }

                string full = Path.GetFullPath(entryPath);
                if (!full.StartsWith(prefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"技能目录包含越界路径，已中止导出：{Path.GetRelativePath(fullRoot, full)}");
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(full);
                    continue;
                }

                if (results.Count + 1 > MaxExportFiles)
                {
                    throw new InvalidOperationException($"技能文件数超过导出上限（{MaxExportFiles}）。");
                }

                results.Add((Path.GetRelativePath(fullRoot, full).Replace('\\', '/'), full));
            }
        }

        results.Sort((a, b) => string.CompareOrdinal(a.Relative, b.Relative));
        if (results.Count == 0)
        {
            throw new InvalidOperationException("技能目录为空，没有可导出的文件。");
        }

        return results;
    }

    private static bool ShouldSkipName(string name)
    {
        if (name.StartsWith(".tmp-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (SkippedDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return SkippedSuffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>内联技能合成 SKILL.md：frontmatter + 正文，保证导出包可被再次导入。</summary>
    private static string BuildSkillMarkdown(AgentSkill skill)
    {
        string description = (skill.Description ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        string? version = ReadVersion(skill.Frontmatter);
        var builder = new StringBuilder();
        builder.Append("---\n");
        builder.Append("name: ").Append(skill.Name).Append('\n');
        builder.Append("description: ").Append(string.IsNullOrWhiteSpace(description) ? skill.Name : description).Append('\n');
        if (!string.IsNullOrWhiteSpace(version))
        {
            builder.Append("metadata:\n");
            builder.Append("  version: \"").Append(version).Append("\"\n");
        }

        builder.Append("---\n\n");
        builder.Append(string.IsNullOrWhiteSpace(skill.Body) ? "## 技能说明\n" : skill.Body.TrimEnd());
        builder.Append('\n');
        return builder.ToString();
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

    /// <summary>下载文件名：名称 + 版本（无版本时用导出日期），并去掉路径分隔符等不安全字符。</summary>
    private static string BuildFileName(string name, string? version)
    {
        string safeName = Sanitize(name, "skill");
        string safeVersion = Sanitize(version ?? DateTime.UtcNow.ToString("yyyyMMdd"), "unversioned");
        return $"{safeName}-{safeVersion}.zip";
    }

    private static string Sanitize(string? value, string fallback)
    {
        var builder = new StringBuilder();
        foreach (char ch in (value ?? string.Empty).Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
            else if (ch is ' ' or '/' or '\\')
            {
                builder.Append('-');
            }
        }

        string result = builder.ToString().Trim('-', '.');
        return string.IsNullOrWhiteSpace(result) ? fallback : result;
    }
}
