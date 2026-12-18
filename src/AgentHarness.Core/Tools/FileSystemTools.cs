using System.Text;
using System.Text.RegularExpressions;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools;

public sealed class FileSystemToolsOptions
{
    /// <summary>是否暴露写操作（write_file / create_directory）。</summary>
    public bool EnableWrite { get; set; } = true;

    /// <summary>是否暴露删除操作（delete_file）。</summary>
    public bool EnableDelete { get; set; } = true;

    /// <summary>单文件读取上限。</summary>
    public long MaxReadBytes { get; set; } = 2_000_000;

    /// <summary>搜索返回上限。</summary>
    public int MaxSearchResults { get; set; } = 300;
}

/// <summary>
/// 工作目录文件工具：读、写、列目录、搜索、删除。所有路径都被限制在工作区根目录内。
/// 写操作标记为需要审批（RequiresApproval=true），由审批策略拦截。
/// </summary>
public sealed class FileSystemTools
{
    private static readonly string[] IgnoredDirectories = [".git", "bin", "obj", "node_modules", ".harness", ".uploads"];

    private readonly string _root;
    private readonly string _resolvedRoot;
    private readonly FileSystemToolsOptions _options;
    private readonly IHarnessLogger _logger;

    public FileSystemTools(string rootDirectory, IHarnessLogger? logger = null)
        : this(rootDirectory, new FileSystemToolsOptions(), logger)
    {
    }

    public FileSystemTools(string rootDirectory, FileSystemToolsOptions options, IHarnessLogger? logger = null)
    {
        this._root = Path.GetFullPath(rootDirectory);
        this._resolvedRoot = ResolveFinalPath(this._root);
        this._options = options ?? new FileSystemToolsOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
        Directory.CreateDirectory(this._root);
    }

    public string RootDirectory => this._root;

    public IReadOnlyList<AITool> CreateTools()
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                this.ListDirectory,
                "list_directory",
                "列出工作区某个目录下的文件与子目录（相对路径，默认当前目录）。",
                category: "file",
                parallelSafe: true),
            AIFunctionFactory.Create(
                this.ReadFile,
                "read_file",
                "读取工作区内某个文本文件的内容，可指定起始行 offset 与最大行数 limit。",
                category: "file",
                parallelSafe: true),
            AIFunctionFactory.Create(
                this.SearchFiles,
                "search_files",
                "按通配符（如 *.md、**/*.cs 的简单形式 *.cs）递归查找工作区中的文件。",
                category: "file",
                parallelSafe: true),
            AIFunctionFactory.Create(
                this.Grep,
                "grep",
                "在工作区文本文件中按正则搜索，返回 file:line: 内容 形式的匹配行。",
                category: "file",
                parallelSafe: true),
        };

        if (this._options.EnableWrite)
        {
            tools.Add(AIFunctionFactory.Create(
                this.WriteFile,
                "write_file",
                "把内容写入（覆盖）工作区内的文件；会自动创建父目录。",
                requiresApproval: true,
                category: "file"));
            tools.Add(AIFunctionFactory.Create(
                this.EditFile,
                "edit_file",
                "对工作区内已有文本文件做精确替换：oldString 必须在文件中唯一匹配（多处匹配需显式 replaceAll），" +
                "返回 unified diff。修改大文件时优先用它，避免整文件重写丢失内容。dryRun=true 只预览 diff。",
                requiresApproval: true,
                category: "file"));
            tools.Add(AIFunctionFactory.Create(
                this.CreateDirectory,
                "create_directory",
                "在工作区内创建目录。",
                requiresApproval: true,
                category: "file"));
        }

        if (this._options.EnableDelete)
        {
            tools.Add(AIFunctionFactory.Create(
                this.DeleteFile,
                "delete_file",
                "删除工作区内的文件。",
                requiresApproval: true,
                category: "file"));
        }

        return tools;
    }

    public string ListDirectory(string path = ".")
    {
        string full = this.Resolve(path);
        if (!Directory.Exists(full))
        {
            return $"错误：目录不存在：{path}";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"目录：{Path.GetRelativePath(this._root, full)}");

        foreach (string directory in Directory.EnumerateDirectories(full).OrderBy(d => d, StringComparer.Ordinal))
        {
            sb.AppendLine($"[dir]  {Path.GetFileName(directory)}/");
        }

        foreach (string file in Directory.EnumerateFiles(full).OrderBy(f => f, StringComparer.Ordinal).Take(200))
        {
            long size = new FileInfo(file).Length;
            sb.AppendLine($"[file] {Path.GetFileName(file)}  ({size} 字节)");
        }

        return sb.ToString();
    }

    public string ReadFile(string path, int offset = 0, int limit = 400)
    {
        string full = this.Resolve(path);
        if (!File.Exists(full))
        {
            return $"错误：文件不存在：{path}";
        }

        if (new FileInfo(full).Length > this._options.MaxReadBytes)
        {
            return $"错误：文件超过 {this._options.MaxReadBytes / 1024}KB，请使用 grep 或分段读取。";
        }

        string[] lines = File.ReadAllLines(full);
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 2000);
        IEnumerable<string> slice = lines.Skip(offset).Take(limit);

        var sb = new StringBuilder();
        int index = offset;
        foreach (string line in slice)
        {
            sb.AppendLine($"{index,5}| {line}");
            index++;
        }

        if (lines.Length > offset + limit)
        {
            sb.AppendLine($"...(还有 {lines.Length - offset - limit} 行，可用 offset={offset + limit} 继续读取)");
        }

        return sb.ToString();
    }

    public string WriteFile(string path, string content)
    {
        string full = this.Resolve(path);
        string? directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(full, content, new UTF8Encoding(false));
        this._logger.Info("file", $"写入文件 {Path.GetRelativePath(this._root, full)}（{content.Length} 字符）");
        return $"已写入 {Path.GetRelativePath(this._root, full)}（{content.Length} 字符）。";
    }

    /// <summary>
    /// 精确替换文件片段：默认要求 oldString 唯一匹配，避免“改错位置”；
    /// 返回 unified diff 作为工具结果，供模型与前端确认改动。
    /// </summary>
    public string EditFile(string path, string oldString, string newString, bool replaceAll = false, bool dryRun = false)
    {
        string full = this.Resolve(path);
        if (!File.Exists(full))
        {
            return $"错误：文件不存在：{path}";
        }

        if (string.IsNullOrEmpty(oldString))
        {
            return "错误：oldString 不能为空；如需新建文件请使用 write_file。";
        }

        string before;
        try
        {
            before = File.ReadAllText(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"错误：读取文件失败：{ex.Message}";
        }

        int occurrences = CountOccurrences(before, oldString);
        if (occurrences == 0)
        {
            return $"错误：在 {path} 中未找到 oldString 的精确匹配。请先用 read_file 确认原文（注意缩进与换行）。";
        }

        if (occurrences > 1 && !replaceAll)
        {
            return $"错误：oldString 在 {path} 中匹配 {occurrences} 处，无法确定替换位置。" +
                   "请提供更长的上下文使其唯一，或显式设置 replaceAll=true。";
        }

        string after = replaceAll
            ? before.Replace(oldString, newString, StringComparison.Ordinal)
            : ReplaceFirst(before, oldString, newString);
        string diff = BuildDiff(path, before, after);

        if (dryRun)
        {
            return $"{diff}\n预览（未写入，共 {occurrences} 处匹配）。";
        }

        File.WriteAllText(full, after, new UTF8Encoding(false));
        this._logger.Info("file", $"编辑文件 {Path.GetRelativePath(this._root, full)}（替换 {occurrences} 处）");
        return $"{diff}\n已更新 {Path.GetRelativePath(this._root, full)}（替换 {occurrences} 处）。";
    }

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        int index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0 ? text : text[..index] + newValue + text[(index + oldValue.Length)..];
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
            if (count > 100)
            {
                break;
            }
        }

        return count;
    }

    /// <summary>生成紧凑的 unified diff：只展示改动附近 3 行上下文，过长时截断。</summary>
    private static string BuildDiff(string path, string before, string after)
    {
        string[] oldLines = before.Replace("\r\n", "\n").Split('\n');
        string[] newLines = after.Replace("\r\n", "\n").Split('\n');

        int prefix = 0;
        int maxPrefix = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < maxPrefix && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int suffix = 0;
        int maxSuffix = Math.Min(oldLines.Length, newLines.Length) - prefix;
        while (suffix < maxSuffix &&
               string.Equals(oldLines[oldLines.Length - 1 - suffix], newLines[newLines.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        int context = 3;
        int start = Math.Max(0, prefix - context);
        int oldCount = oldLines.Length - suffix - start;
        int newCount = newLines.Length - suffix - start;

        var builder = new StringBuilder();
        builder.Append("--- a/").AppendLine(path);
        builder.Append("+++ b/").AppendLine(path);
        builder.Append("@@ -").Append(start + 1).Append(',').Append(Math.Max(0, oldCount))
            .Append(" +").Append(start + 1).Append(',').Append(Math.Max(0, newCount)).AppendLine(" @@");

        int lines = 0;
        for (int i = start; i < prefix; i++)
        {
            builder.Append(' ').AppendLine(oldLines[i]);
            lines++;
        }

        for (int i = prefix; i < oldLines.Length - suffix; i++)
        {
            builder.Append('-').AppendLine(oldLines[i]);
            lines++;
        }

        for (int i = prefix; i < newLines.Length - suffix; i++)
        {
            builder.Append('+').AppendLine(newLines[i]);
            lines++;
        }

        int tail = Math.Min(oldLines.Length, newLines.Length);
        for (int i = tail - suffix; i < tail; i++)
        {
            builder.Append(' ').AppendLine(oldLines[i]);
            lines++;
        }

        if (lines > 80)
        {
            builder.AppendLine("...[diff 过长已截断]");
        }

        return builder.ToString();
    }

    public string CreateDirectory(string path)
    {
        string full = this.Resolve(path);
        Directory.CreateDirectory(full);
        return $"已创建目录 {Path.GetRelativePath(this._root, full)}。";
    }

    public string DeleteFile(string path)
    {
        string full = this.Resolve(path);
        if (!File.Exists(full))
        {
            return $"错误：文件不存在：{path}";
        }

        File.Delete(full);
        this._logger.Info("file", $"删除文件 {Path.GetRelativePath(this._root, full)}");
        return $"已删除 {Path.GetRelativePath(this._root, full)}。";
    }

    public string SearchFiles(string pattern = "*")
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "错误：pattern 不能为空。";
        }

        if (pattern.Contains("..", StringComparison.Ordinal))
        {
            return "错误：pattern 非法。";
        }

        string glob = pattern.Replace("**/", string.Empty, StringComparison.Ordinal);
        var results = new List<string>();

        foreach (string file in this.EnumerateFilesSafe(this._root, glob))
        {
            string relative = Path.GetRelativePath(this._root, file);
            if (IsIgnored(relative))
            {
                continue;
            }

            results.Add(relative);
            if (results.Count >= this._options.MaxSearchResults)
            {
                break;
            }
        }

        return results.Count == 0
            ? $"没有匹配 '{pattern}' 的文件。"
            : $"匹配 {results.Count} 个文件：\n" + string.Join("\n", results.OrderBy(r => r, StringComparer.Ordinal));
    }

    public string Grep(string pattern, string path = ".", int maxResults = 50)
    {
        string full = this.Resolve(path);
        maxResults = Math.Clamp(maxResults, 1, 200);

        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }
        catch (ArgumentException ex)
        {
            return $"错误：正则表达式非法：{ex.Message}";
        }

        IEnumerable<string> files = Directory.Exists(full)
            ? this.EnumerateFilesSafe(full, "*")
            : new[] { full };

        var matches = new List<string>();
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(this._root, file);
            if (IsIgnored(relative) || new FileInfo(file).Length > 1_000_000)
            {
                continue;
            }

            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }

            for (int i = 0; i < lines.Length; i++)
            {
                if (!regex.IsMatch(lines[i]))
                {
                    continue;
                }

                matches.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                if (matches.Count >= maxResults)
                {
                    return string.Join("\n", matches) + $"\n...（已达到 {maxResults} 条上限）";
                }
            }
        }

        return matches.Count == 0 ? "没有匹配内容。" : string.Join("\n", matches);
    }

    private static bool IsIgnored(string relativePath)
        => relativePath.Split(Path.DirectorySeparatorChar, '/')
            .Any(segment => IgnoredDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase));

    /// <summary>解析并校验路径，确保不逃逸工作区（含符号链接指向的外部路径）。</summary>
    private string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            path = ".";
        }

        string combined = Path.IsPathRooted(path) ? path : Path.Combine(this._root, path);
        string full = Path.GetFullPath(combined);

        if (!IsInside(full, this._root))
        {
            throw new UnauthorizedAccessException($"拒绝访问工作区之外的路径：{path}");
        }

        // 符号链接可能把工作区内的路径指向外部，必须解析真实目标后再校验一次。
        if (!IsInside(ResolveFinalPath(full), this._resolvedRoot))
        {
            throw new UnauthorizedAccessException($"拒绝访问工作区之外的路径（符号链接）：{path}");
        }

        return full;
    }

    private static bool IsInside(string path, string root)
    {
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        return string.Equals(path, root, StringComparison.Ordinal) ||
               path.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }

    /// <summary>逐段解析符号链接；不存在的叶子节点按现有父目录解析（用于写入新文件）。</summary>
    private static string ResolveFinalPath(string path)
    {
        var segments = new Stack<string>();
        string current = path;
        while (true)
        {
            string? parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            segments.Push(Path.GetFileName(current));
            current = parent;
        }

        string resolved = current;
        while (segments.Count > 0)
        {
            resolved = ResolveLink(Path.Combine(resolved, segments.Pop()));
        }

        return resolved;
    }

    private static string ResolveLink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists)
            {
                return path;
            }

            FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target is null ? path : Path.GetFullPath(target.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    /// <summary>
    /// 安全遍历：跳过符号链接目录（避免逃逸与环）与忽略目录（.git/node_modules 等），
    /// 并对目录数量设上限，避免深层大目录拖垮工具调用。
    /// </summary>
    private IEnumerable<string> EnumerateFilesSafe(string root, string glob)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        int visited = 0;

        while (pending.Count > 0 && visited++ < 20000)
        {
            string directory = pending.Pop();
            List<string> files;
            List<string> children;
            try
            {
                files = Directory.EnumerateFiles(directory, glob).ToList();
                children = Directory.EnumerateDirectories(directory).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in files)
            {
                yield return file;
            }

            foreach (string child in children)
            {
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (IsIgnored(Path.GetRelativePath(this._root, child)))
                    {
                        continue;
                    }

                    pending.Push(child);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 权限不足或并发删除：跳过该目录。
                }
            }
        }
    }
}
