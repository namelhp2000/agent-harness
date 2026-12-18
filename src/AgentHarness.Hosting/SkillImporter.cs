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

    /// <summary>zip 条目上限，避免大量小文件耗尽 inode。</summary>
    public const int MaxArchiveEntries = 10_000;

    /// <summary>单个技能复制文件数与总字节上限。</summary>
    private const int MaxCopiedFiles = 10_000;

    public const int GitCloneTimeoutSeconds = 180;

    /// <summary>
    /// 导入目录固定为第一个“已启用”的技能目录扫描路径下的 imported 子目录。
    /// 没有启用目录时直接报错：否则文件会写到一个运行时不会扫描的位置，
    /// 出现“导入成功但列表/对话里看不到”的假成功。
    /// </summary>
    public static string ResolveImportRoot(HarnessConfig config, string repoRoot)
    {
        string? first = config.Skills.Paths.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first))
        {
            first = config.Skills.Sources
                .Where(source => source.Enabled &&
                                 source.Type.Equals("directory", StringComparison.OrdinalIgnoreCase) &&
                                 !string.IsNullOrWhiteSpace(source.Path))
                .Select(source => source.Path)
                .FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(first))
        {
            throw new InvalidOperationException(
                "没有启用的技能目录扫描路径，无法导入：请先在配置中心启用或新增目录来源，再重试。");
        }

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
                throw new InvalidOperationException(
                    "zip 包中未找到 SKILL.md（Agent Skills 目录格式要求技能目录内包含 SKILL.md）。" +
                    $"包内顶层条目：{DescribeTopLevel(extracted)}。" +
                    "请确认 SKILL.md 位于技能目录内（文件名大小写已兼容），重新打包后重试。");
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
                throw new InvalidOperationException(
                    "仓库中未找到 SKILL.md（Agent Skills 目录格式要求技能目录内包含 SKILL.md）。" +
                    $"当前扫描目录顶层条目：{DescribeTopLevel(searchRoot)}。" +
                    "可用 path 指定技能子目录（如 skills/pdf），或调整仓库结构后重试。");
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

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("Git 地址不能内嵌用户名或密码，请使用凭据助手。");
        }
    }

    internal static void ExtractArchive(string archivePath, string destination)
    {
        Directory.CreateDirectory(destination);
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        long total = 0;
        int count = 0;
        string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (++count > MaxArchiveEntries)
            {
                throw new InvalidOperationException($"zip 条目数超过限制（{MaxArchiveEntries}）。");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            if (IsSymbolicLink(entry))
            {
                // zip 中的符号链接一律忽略，避免指向宿主机文件。
                continue;
            }

            string target;
            try
            {
                target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidOperationException($"zip 包含非法路径：{entry.FullName}");
            }

            if (!target.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"zip 包含非法路径：{entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream input = entry.Open();
            using FileStream output = new(target, FileMode.Create, FileAccess.Write, FileShare.None);
            total += CopyWithLimit(input, output, MaxArchiveBytes - total);
        }
    }

    private static long CopyWithLimit(Stream input, Stream output, long remaining)
    {
        if (remaining <= 0)
        {
            throw new InvalidOperationException("zip 解压后体积超过限制。");
        }

        byte[] buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            written += read;
            if (written > remaining)
            {
                throw new InvalidOperationException("zip 解压后体积超过限制。");
            }

            output.Write(buffer, 0, read);
        }

        return written;
    }

    private static bool IsSymbolicLink(ZipArchiveEntry entry)
    {
        int mode = (entry.ExternalAttributes >> 16) & 0xFFFF;
        return (mode & 0xF000) == 0xA000;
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
            skillFiles = FindSkillFiles(searchRoot);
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

    /// <summary>列出目录顶层条目，帮助用户定位“SKILL.md 不在期望层级”的问题。</summary>
    internal static string DescribeTopLevel(string root)
    {
        try
        {
            List<string> names = Directory
                .EnumerateFileSystemEntries(root)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList()!;
            return names.Count == 0 ? "（空）" : string.Join("、", names);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "（无法读取目录）";
        }
    }

    /// <summary>安全扫描 SKILL.md：跳过符号链接目录与 .git，避免遍历到宿主机其他位置。</summary>
    internal static List<string> FindSkillFiles(string searchRoot)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(searchRoot);
        int visited = 0;

        while (pending.Count > 0)
        {
            if (++visited > MaxArchiveEntries)
            {
                throw new InvalidOperationException($"技能目录数量超过限制（{MaxArchiveEntries}）。");
            }

            string directory = pending.Pop();
            results.AddRange(Directory
                .EnumerateFiles(directory)
                .Where(path => string.Equals(Path.GetFileName(path), "SKILL.md", StringComparison.OrdinalIgnoreCase)));
            foreach (string child in Directory.EnumerateDirectories(directory))
            {
                if (string.Equals(Path.GetFileName(child), ".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                pending.Push(child);
            }
        }

        return results;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        var pending = new Stack<(string Source, string Target)>();
        pending.Push((Path.GetFullPath(source), Path.GetFullPath(target)));
        int files = 0;
        long bytes = 0;

        while (pending.Count > 0)
        {
            (string sourceDir, string targetDir) = pending.Pop();
            Directory.CreateDirectory(targetDir);

            foreach (string file in Directory.EnumerateFiles(sourceDir))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    // 不复制符号链接，避免把宿主机文件带入技能目录。
                    continue;
                }

                files++;
                bytes += info.Length;
                if (files > MaxCopiedFiles || bytes > MaxArchiveBytes)
                {
                    throw new InvalidOperationException("技能文件数量或体积超过限制。");
                }

                File.Copy(file, Path.Combine(targetDir, info.Name), overwrite: true);
            }

            foreach (string child in Directory.EnumerateDirectories(sourceDir))
            {
                if (string.Equals(Path.GetFileName(child), ".git", StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                pending.Push((child, Path.Combine(targetDir, Path.GetFileName(child))));
            }
        }
    }

    internal static string SanitizeName(string name)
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
