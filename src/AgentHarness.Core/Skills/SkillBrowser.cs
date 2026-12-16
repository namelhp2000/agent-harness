using System.Text;

namespace AgentHarness.Core.Skills;

/// <summary>技能目录树节点（用于配置中心的文件树展示）。</summary>
public sealed class SkillFileNode
{
    public required string Name { get; init; }

    /// <summary>相对技能根目录的路径，使用 / 分隔；根节点为空字符串。</summary>
    public required string Path { get; init; }

    /// <summary>directory | file。</summary>
    public required string Type { get; init; }

    public long Size { get; init; }

    public bool Truncated { get; init; }

    public List<SkillFileNode> Children { get; init; } = [];
}

/// <summary>技能文件内容预览结果。</summary>
public sealed class SkillFileContent
{
    public required string Path { get; init; }

    public required string Content { get; init; }

    public long Size { get; init; }

    public bool Truncated { get; init; }

    public bool IsBinary { get; init; }

    public string Language { get; init; } = "text";
}

/// <summary>
/// 技能文件浏览：构建文件树与读取单个文件。
/// 安全约束：所有路径必须位于技能目录内（阻止 ../、绝对路径与符号链接逃逸），限制文件大小与节点数量。
/// </summary>
public static class SkillBrowser
{
    public const int MaxPreviewBytes = 512 * 1024;

    private const int MaxNodes = 600;

    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".md"] = "markdown",
        [".markdown"] = "markdown",
        [".json"] = "json",
        [".yml"] = "yaml",
        [".yaml"] = "yaml",
        [".sh"] = "bash",
        [".bash"] = "bash",
        [".ps1"] = "powershell",
        [".py"] = "python",
        [".js"] = "javascript",
        [".mjs"] = "javascript",
        [".ts"] = "typescript",
        [".cs"] = "csharp",
        [".sql"] = "sql",
        [".xml"] = "xml",
        [".html"] = "html",
        [".css"] = "css",
        [".txt"] = "text",
    };

    public static SkillFileNode BuildTree(AgentSkill skill)
    {
        ArgumentNullException.ThrowIfNull(skill);

        // 虚拟技能（内联 / MCP / 类技能）没有真实目录：按正文 + 资源/脚本清单构造文件树。
        if (skill.IsVirtual || !Directory.Exists(skill.DirectoryPath))
        {
            return BuildVirtualTree(skill);
        }

        int budget = MaxNodes;
        bool truncated = false;
        List<SkillFileNode> children = BuildDirectory(skill.DirectoryPath, string.Empty, ref budget, ref truncated);

        return new SkillFileNode
        {
            Name = skill.Name,
            Path = string.Empty,
            Type = "directory",
            Truncated = truncated,
            Children = children,
        };
    }

    /// <summary>读取技能文件；虚拟技能（MCP / 类技能）通过 <see cref="ISkillContentProvider"/> 获取内容。</summary>
    public static SkillFileContent ReadFile(AgentSkill skill, string relativePath, int maxBytes = MaxPreviewBytes)
        => ReadFileAsync(skill, relativePath, maxBytes).ConfigureAwait(false).GetAwaiter().GetResult();

    public static async Task<SkillFileContent> ReadFileAsync(
        AgentSkill skill,
        string relativePath,
        int maxBytes = MaxPreviewBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        string relative = NormalizeRelativePath(relativePath);

        if (skill.IsVirtual || !Directory.Exists(skill.DirectoryPath))
        {
            return await ReadVirtualFileAsync(skill, relative, maxBytes, cancellationToken).ConfigureAwait(false);
        }

        string fullPath = ResolveRealPath(skill.DirectoryPath, relative);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"技能文件不存在：{relative}");
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new ArgumentException("不允许读取符号链接文件。");
        }

        long size = info.Length;
        int readLength = (int)Math.Min(size, maxBytes);
        byte[] buffer = new byte[readLength];
        int read;
        using (FileStream stream = File.OpenRead(fullPath))
        {
            read = stream.Read(buffer, 0, readLength);
        }

        bool isBinary = Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
        string language = Languages.TryGetValue(Path.GetExtension(fullPath), out string? lang) ? lang : "text";

        return new SkillFileContent
        {
            Path = relative,
            Content = isBinary ? string.Empty : Encoding.UTF8.GetString(buffer, 0, read),
            Size = size,
            Truncated = size > readLength,
            IsBinary = isBinary,
            Language = language,
        };
    }

    private static SkillFileNode BuildVirtualTree(AgentSkill skill)
    {
        var root = new SkillFileNode
        {
            Name = skill.Name,
            Path = string.Empty,
            Type = "directory",
        };

        root.Children.Add(new SkillFileNode
        {
            Name = "SKILL.md",
            Path = "SKILL.md",
            Type = "file",
            Size = Encoding.UTF8.GetByteCount(skill.Body),
        });

        foreach (string path in skill.Resources.Concat(skill.Scripts).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            AddVirtualPath(root, path.Replace('\\', '/'));
        }

        SortNodes(root.Children);
        return root;
    }

    private static void AddVirtualPath(SkillFileNode root, string relative)
    {
        string[] segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return;
        }

        SkillFileNode current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            bool isFile = i == segments.Length - 1;
            string path = string.Join('/', segments[..(i + 1)]);
            SkillFileNode? node = current.Children.FirstOrDefault(child =>
                string.Equals(child.Name, segments[i], StringComparison.OrdinalIgnoreCase));

            if (node is null)
            {
                node = new SkillFileNode
                {
                    Name = segments[i],
                    Path = path,
                    Type = isFile ? "file" : "directory",
                };
                current.Children.Add(node);
            }

            current = node;
        }
    }

    private static void SortNodes(List<SkillFileNode> nodes)
    {
        nodes.Sort((left, right) =>
        {
            int type = string.Compare(right.Type, left.Type, StringComparison.Ordinal);
            return type != 0 ? type : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        });

        foreach (SkillFileNode node in nodes)
        {
            SortNodes(node.Children);
        }
    }

    private static async Task<SkillFileContent> ReadVirtualFileAsync(
        AgentSkill skill,
        string relative,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (relative.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            return new SkillFileContent
            {
                Path = "SKILL.md",
                Content = skill.Body,
                Size = Encoding.UTF8.GetByteCount(skill.Body),
                Truncated = false,
                IsBinary = false,
                Language = "markdown",
            };
        }

        bool known = skill.Resources.Concat(skill.Scripts)
            .Any(path => string.Equals(path.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase));
        if (!known)
        {
            throw new FileNotFoundException($"技能 '{skill.Name}' 中未找到文件 '{relative}'。");
        }

        if (skill.ContentProvider is null)
        {
            throw new FileNotFoundException($"虚拟技能 '{skill.Name}' 没有内容提供器，无法读取 '{relative}'。");
        }

        string content = await skill.ContentProvider
            .ReadResourceAsync(skill, relative, cancellationToken)
            .ConfigureAwait(false);

        bool truncated = Encoding.UTF8.GetByteCount(content) > maxBytes;
        string language = Languages.TryGetValue(Path.GetExtension(relative), out string? lang) ? lang : "text";
        return new SkillFileContent
        {
            Path = relative,
            Content = truncated ? content[..Math.Min(content.Length, maxBytes)] : content,
            Size = Encoding.UTF8.GetByteCount(content),
            Truncated = truncated,
            IsBinary = false,
            Language = language,
        };
    }

    /// <summary>把相对路径解析到技能根目录内；越界、绝对路径与 .. 一律拒绝。</summary>
    public static string ResolveInside(string rootDirectory, string relativePath)
    {
        string relative = NormalizeRelativePath(relativePath);
        string root = Path.GetFullPath(rootDirectory);
        string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

        string prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison))
        {
            throw new ArgumentException("非法路径：不允许访问技能目录之外的文件。");
        }

        return full;
    }

    /// <summary>
    /// 解析路径中的每一段符号链接，确保最终真实路径仍在技能根目录内。
    /// 仅检查叶子节点不够：中间目录也可能是指向技能目录外部的链接。
    /// </summary>
    private static string ResolveRealPath(string rootDirectory, string relativePath)
    {
        string root = Path.GetFullPath(rootDirectory);
        string rootReal = ResolveLink(root);
        string current = rootReal;

        foreach (string segment in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists)
            {
                break;
            }

            FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                current = Path.GetFullPath(target.FullName);
                if (!IsInside(current, rootReal))
                {
                    throw new ArgumentException("非法路径：符号链接指向技能目录之外。");
                }
            }
        }

        if (!IsInside(current, rootReal))
        {
            throw new ArgumentException("非法路径：不允许访问技能目录之外的文件。");
        }

        return current;
    }

    private static string ResolveLink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            FileSystemInfo? target = info.Exists ? info.ResolveLinkTarget(returnFinalTarget: true) : null;
            return target is null ? Path.GetFullPath(path) : Path.GetFullPath(target.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static bool IsInside(string path, string root)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return string.Equals(path, root, comparison) || path.StartsWith(prefix, comparison);
    }

    public static string NormalizeRelativePath(string relativePath)    {
        string original = (relativePath ?? string.Empty).Trim().Replace('\\', '/');
        if (original.Length == 0)
        {
            throw new ArgumentException("path 不能为空。");
        }

        // 先检查原始输入：绝对路径不允许（否则 Trim('/') 会把 /etc/passwd 变成相对路径）。
        if (original.StartsWith('/') || original.Contains(':'))
        {
            throw new ArgumentException("path 必须是相对技能目录的路径。");
        }

        string value = original;
        while (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        value = value.Trim('/');
        if (value.Length == 0)
        {
            throw new ArgumentException("path 不能为空。");
        }

        if (Path.IsPathRooted(value))
        {
            throw new ArgumentException("path 必须是相对技能目录的路径。");
        }

        foreach (string segment in value.Split('/'))
        {
            if (segment is ".." or ".")
            {
                throw new ArgumentException("path 不允许包含 . 或 .. 片段。");
            }
        }

        return value;
    }

    private static List<SkillFileNode> BuildDirectory(string directory, string relative, ref int budget, ref bool truncated)
    {
        var nodes = new List<SkillFileNode>();

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(directory)
                .OrderBy(path => File.Exists(path) ? 1 : 0)
                .ThenBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return nodes;
        }

        foreach (string entry in entries)
        {
            if (budget <= 0)
            {
                truncated = true;
                break;
            }

            string name = Path.GetFileName(entry);
            if (name.StartsWith('.', StringComparison.Ordinal))
            {
                continue;
            }

            // 符号链接（目录或文件）一律不进入文件树，避免通过链接读取技能目录之外的内容。
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            string childRelative = string.IsNullOrEmpty(relative) ? name : $"{relative}/{name}";
            budget--;

            if ((attributes & FileAttributes.Directory) != 0)
            {
                nodes.Add(new SkillFileNode
                {
                    Name = name,
                    Path = childRelative,
                    Type = "directory",
                    Children = BuildDirectory(entry, childRelative, ref budget, ref truncated),
                });
            }
            else
            {
                long size = 0;
                try
                {
                    size = new FileInfo(entry).Length;
                }
                catch (IOException)
                {
                    // 大小读取失败时保持 0，不影响浏览。
                }

                nodes.Add(new SkillFileNode
                {
                    Name = name,
                    Path = childRelative,
                    Type = "file",
                    Size = size,
                });
            }
        }

        return nodes;
    }
}
