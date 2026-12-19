namespace AgentHarness.Abstractions.Tools;

/// <summary>
/// 工作区路径守卫：把「路径必须落在根目录内」的判定集中到一处。
/// 同时解析符号链接的最终目标，防止 workspace/link -&gt; /etc 这类逃逸。
/// 文件工具与进程沙箱共用同一实现，避免两套判定逐渐漂移。
/// </summary>
public static class WorkspacePathGuard
{
    /// <summary>
    /// 解析路径并校验其真实目标位于根目录内；越界时抛 <see cref="UnauthorizedAccessException"/>。
    /// 相对路径按根目录拼接，空路径视为根目录本身。
    /// </summary>
    public static string Resolve(string rootDirectory, string? path)
    {
        string root = Path.GetFullPath(rootDirectory);
        string resolvedRoot = ResolveFinalPath(root);
        return Resolve(root, resolvedRoot, path);
    }

    /// <summary>根目录已经解析过真实路径时使用，避免每次调用重复解析根目录。</summary>
    public static string Resolve(string root, string resolvedRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            path = ".";
        }

        string combined = Path.IsPathRooted(path) ? path : Path.Combine(root, path);
        string full = Path.GetFullPath(combined);

        if (!IsInside(full, root))
        {
            throw new UnauthorizedAccessException($"拒绝访问工作区之外的路径：{path}");
        }

        // 符号链接可能把工作区内的路径指向外部，必须解析真实目标后再校验一次。
        if (!IsInside(ResolveFinalPath(full), resolvedRoot))
        {
            throw new UnauthorizedAccessException($"拒绝访问工作区之外的路径（符号链接）：{path}");
        }

        return full;
    }

    public static bool IsInside(string path, string root)
    {
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        return string.Equals(path, root, StringComparison.Ordinal) ||
               path.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }

    /// <summary>逐段解析符号链接；不存在的叶子节点按现有父目录解析（用于写入新文件）。</summary>
    public static string ResolveFinalPath(string path)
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
}
