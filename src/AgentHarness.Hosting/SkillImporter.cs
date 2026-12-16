using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using AgentHarness.Core.Skills;

namespace AgentHarness.Hosting;

/// <summary>技能导入结果：导入根目录、成功导入的技能名与跳过项。</summary>
public sealed class SkillImportResult
{
    public required string ImportRoot { get; init; }

    public required string RelativeRoot { get; init; }

    public List<string> Imported { get; } = [];

    public List<string> Skipped { get; } = [];
}

/// <summary>
/// 开源技能导入：支持 zip 包与 Git 仓库地址。
/// 导入后技能落在 <c>skills/imported/&lt;name&gt;</c>，位于默认扫描路径 <c>skills</c> 下，
/// 无需改代码即可被 AgentSkillsSource 发现；调用方负责重载运行时。
/// </summary>
public static class SkillImporter
{
    public const long MaxArchiveBytes = 200L * 1024 * 1024;

    public const int GitCloneTimeoutSeconds = 180;

    /// <summary>导入目录固定为第一个技能扫描路径下的 imported 子目录。</summary>
    public static string ResolveImportRoot(HarnessConfig config, string repoRoot)
    {
        string first = config.Skills.Paths.FirstOrDefault()
            ?? config.Skills.Sources
                .Where(source => source.Enabled &&
                                 source.Type.Equals("directory", StringComparison.OrdinalIgnoreCase))
                .Select(source => source.Path)
                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path))
            ?? "skills";

        string absolute = Path.GetFullPath(Path.IsPathRooted(first) ? first : Path.Combine(repoRoot, first));
        return Path.Combine(absolute, "imported");
    }

    public static SkillImportResult ImportZip(Stream zipStream, string repoRoot, HarnessConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        string importRoot = ResolveImportRoot(config, repoRoot);
        Directory.CreateDirectory(importRoot);

        string temp = Path.Combine(importRoot, ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            string archivePath = Path.Combine(temp, "archive.zip");
            using (var target = File.Create(archivePath))
            {
                zipStream.CopyTo(target);
            }

            if (new FileInfo(archivePath).Length > MaxArchiveBytes)
            {
                throw new InvalidOperationException($"zip 包超过 {MaxArchiveBytes / 1024 / 1024} MB 限制。");
            }

            string extracted = Path.Combine(temp, "content");
            ExtractArchive(archivePath, extracted);
            SkillImportResult result = CopySkills(extracted, importRoot, repoRoot);
            if (result.Imported.Count == 0)
            {
                throw new InvalidOperationException("zip 包中未找到 SKILL.md（需为 Agent Skills 目录格式）。");
            }

            return result;
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    public static async Task<SkillImportResult> ImportGitAsync(
        string url,
        string? subPath,
        string repoRoot,
        HarnessConfig config,
        CancellationToken cancellationToken = default)
    {
        ValidateGitUrl(url);
        string importRoot = ResolveImportRoot(config, repoRoot);
        Directory.CreateDirectory(importRoot);

        string temp = Path.Combine(Path.GetTempPath(), "agent-harness-skill-git-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            string clonePath = Path.Combine(temp, "repo");
            await RunGitCloneAsync(url, clonePath, cancellationToken).ConfigureAwait(false);

            string searchRoot = clonePath;
            if (!string.IsNullOrWhiteSpace(subPath))
            {
                string relative = subPath.Trim().Replace('\\', '/').Trim('/');
                if (relative.Split('/').Any(part => part == ".."))
                {
                    throw new InvalidOperationException("path 不能包含 '..'。");
                }

                searchRoot = Path.GetFullPath(Path.Combine(clonePath, relative));
                string cloneFull = Path.GetFullPath(clonePath) + Path.DirectorySeparatorChar;
                if (!searchRoot.StartsWith(cloneFull, StringComparison.Ordinal) && !searchRoot.Equals(Path.GetFullPath(clonePath), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("path 必须是仓库内的相对路径。");
                }

                if (!Directory.Exists(searchRoot))
                {
                    throw new InvalidOperationException($"仓库中不存在路径 '{subPath}'。");
                }
            }

            SkillImportResult result = CopySkills(searchRoot, importRoot, repoRoot);
            if (result.Imported.Count == 0)
            {
                throw new InvalidOperationException("仓库中未找到 SKILL.md（可用 path 指定技能子目录）。");
            }

            return result;
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    public static void ValidateGitUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("Git 地址必须是 http/https 绝对地址。");
        }
    }

    private static void ExtractArchive(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        long total = 0;
        string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            total += entry.Length;
            if (total > MaxArchiveBytes)
            {
                throw new InvalidOperationException("zip 解压后体积超过限制。");
            }

            string target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"zip 包含非法路径：{entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static SkillImportResult CopySkills(string searchRoot, string importRoot, string repoRoot)
    {
        var result = new SkillImportResult
        {
            ImportRoot = importRoot,
            RelativeRoot = RelativePath(repoRoot, importRoot),
        };

        List<string> skillFiles;
        try
        {
            skillFiles = Directory.EnumerateFiles(searchRoot, "SKILL.md", SearchOption.AllDirectories)
                .Where(file => !file.Replace('\\', '/').Contains("/.git/", StringComparison.Ordinal))
                .ToList();
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"扫描技能文件失败：{ex.Message}");
        }

        foreach (string skillFile in skillFiles)
        {
            AgentSkill skill;
            try
            {
                skill = AgentSkillsSource.LoadSkill(skillFile);
            }
            catch (Exception ex) when (ex is IOException or FormatException)
            {
                result.Skipped.Add($"{RelativePath(searchRoot, skillFile)}（{ex.Message}）");
                continue;
            }

            string name = SanitizeName(skill.Name);
            string source = Path.GetDirectoryName(skillFile)!;
            string target = Path.Combine(importRoot, name);
            string importFull = Path.GetFullPath(importRoot) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(target).StartsWith(importFull, StringComparison.Ordinal))
            {
                result.Skipped.Add($"{skill.Name}（名称非法）");
                continue;
            }

            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            CopyDirectory(source, target);
            result.Imported.Add(name);
        }

        result.Imported.Sort(StringComparer.OrdinalIgnoreCase);
        result.Skipped.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static string SanitizeName(string name)
    {
        var builder = new StringBuilder();
        foreach (char ch in name.Trim())
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '-');
        }

        string value = builder.ToString().Trim('-', '.');
        return string.IsNullOrWhiteSpace(value) ? "imported-skill" : value;
    }

    private static async Task RunGitCloneAsync(string url, string target, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("clone");
        startInfo.ArgumentList.Add("--depth");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("--single-branch");
        startInfo.ArgumentList.Add(url);
        startInfo.ArgumentList.Add(target);
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.Start();
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(GitCloneTimeoutSeconds));
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // 进程已退出。
                }

                throw new InvalidOperationException($"git clone 超时（{GitCloneTimeoutSeconds}s）。");
            }

            string error = await stderr.ConfigureAwait(false);
            _ = await stdout.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"git clone 失败：{error.Trim()}");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"无法启动 git：{ex.Message}");
        }
    }

    private static string RelativePath(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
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
            // 临时目录清理失败不影响导入结果。
        }
    }
}
