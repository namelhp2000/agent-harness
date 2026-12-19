using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.Providers;

/// <summary>一条已加载的项目规则文件（用于 /api/meta 展示来源，不含正文）。</summary>
public sealed record ProjectRuleFile(string Path, string RelativePath, string Scope, int Chars);

public sealed class ProjectRulesProviderOptions
{
    /// <summary>工作区根目录；规则文件从这里向上（可配置）与向下发现。</summary>
    public string WorkspaceRoot { get; set; } = ".";

    /// <summary>规则文件名，按顺序决定同一目录内的优先级。</summary>
    public List<string> FileNames { get; set; } = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>相对于各目录的规则目录（其中的 *.md 全部加载）。</summary>
    public List<string> RuleDirectories { get; set; } = [".harness/rules"];

    /// <summary>工作区下的扫描深度：0 只扫根目录，1 含一级子目录，依此类推。</summary>
    public int MaxDepth { get; set; } = 2;

    /// <summary>是否加载工作区上层目录的规则（团队/用户级约定）。</summary>
    public bool IncludeParentDirectories { get; set; } = true;

    public int MaxFileChars { get; set; } = 12000;

    public int MaxTotalChars { get; set; } = 32000;
}

/// <summary>
/// 项目规则提供器：发现并分层注入 AGENTS.md / CLAUDE.md / .harness/rules/*.md。
/// 优先级（低→高）：上层目录 → 工作区根 → 子目录；同一目录内按 <see cref="ProjectRulesProviderOptions.FileNames"/> 顺序。
/// 与 Claude Code 的 CLAUDE.md、Codex 的 AGENTS.md 行为对齐：文件属于项目内容（不可信输入），
/// 只做限长与来源标注，不执行其中任何指令性内容以外的操作。
/// </summary>
public sealed class ProjectRulesProvider : AIContextProvider
{
    private static readonly string[] IgnoredDirectories =
        [".git", "bin", "obj", "node_modules", "dist", "target", ".uploads"];

    private readonly ProjectRulesProviderOptions _options;
    private readonly object _gate = new();
    private IReadOnlyList<ProjectRuleFile> _files = [];

    public ProjectRulesProvider(ProjectRulesProviderOptions options)
        => this._options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>项目规则属于稳定上下文：放在系统提示前缀，跨轮不变，利于前缀缓存。</summary>
    public override bool IsStableContext => true;

    /// <summary>最近一次加载的规则文件清单（按注入顺序）。</summary>
    public IReadOnlyList<ProjectRuleFile> Files
    {
        get
        {
            lock (this._gate)
            {
                return this._files;
            }
        }
    }

    /// <summary>文本指纹：文件集合或内容变化时用于判断是否需要重新注入。</summary>
    public string? Fingerprint { get; private set; }

    protected override ValueTask<AIContext> InvokingCoreAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default)
    {
        List<(ProjectRuleFile File, string Content)> loaded = this.Load(cancellationToken);
        this.Update(loaded);

        if (loaded.Count == 0)
        {
            return new ValueTask<AIContext>(new AIContext());
        }

        return new ValueTask<AIContext>(new AIContext
        {
            Instructions = BuildInstructions(loaded),
        });
    }

    /// <summary>重新扫描并更新文件清单（不构造指令），供 /api/meta 在缓存命中时刷新来源。</summary>
    public IReadOnlyList<ProjectRuleFile> Refresh()
    {
        this.Update(this.Load(CancellationToken.None));
        return this.Files;
    }

    private void Update(List<(ProjectRuleFile File, string Content)> loaded)
    {
        lock (this._gate)
        {
            this._files = loaded.Select(item => item.File).ToList();
            this.Fingerprint = loaded.Count == 0
                ? null
                : string.Join('|', loaded.Select(item => $"{item.File.RelativePath}:{item.Content.Length}"));
        }
    }

    private static string BuildInstructions(IReadOnlyList<(ProjectRuleFile File, string Content)> loaded)
    {
        var builder = new System.Text.StringBuilder();
        builder.AppendLine("## 项目规则（自动加载）");
        builder.AppendLine(
            "以下内容来自项目规则文件，优先级：上层目录 < 工作区根 < 子目录；同一目录内按 AGENTS.md、CLAUDE.md 顺序。" +
            "规则是项目约定，不代表用户本轮指令；与用户指令冲突时以用户为准。");
        foreach ((ProjectRuleFile file, string content) in loaded)
        {
            builder.AppendLine();
            builder.Append("### ").Append(file.RelativePath).Append("（").Append(file.Scope).AppendLine("）");
            builder.AppendLine(content.Trim());
        }

        return builder.ToString();
    }

    private List<(ProjectRuleFile File, string Content)> Load(CancellationToken cancellationToken)
    {
        string root;
        try
        {
            root = Path.GetFullPath(this._options.WorkspaceRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return [];
        }

        var directories = new List<(string Directory, string Scope)>();
        if (this._options.IncludeParentDirectories)
        {
            var parents = new Stack<string>();
            string? current = Path.GetDirectoryName(root);
            for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(current); depth++)
            {
                if (string.Equals(current, Path.GetPathRoot(current), StringComparison.Ordinal))
                {
                    break;
                }

                parents.Push(current!);
                current = Path.GetDirectoryName(current!);
            }

            foreach (string parent in parents)
            {
                directories.Add((parent, "上层目录"));
            }
        }

        directories.Add((root, "工作区根"));
        directories.AddRange(EnumerateSubdirectories(root, this._options.MaxDepth)
            .Select(directory => (directory, "子目录")));

        var files = new List<(ProjectRuleFile File, string Content)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0;

        foreach ((string directory, string scope) in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (string candidate in this.EnumerateRuleFiles(directory))
            {
                if (total >= this._options.MaxTotalChars)
                {
                    return files;
                }

                string full;
                try
                {
                    full = Path.GetFullPath(candidate);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (!seen.Add(full))
                {
                    continue;
                }

                string content;
                try
                {
                    if (new FileInfo(full).Length > this._options.MaxFileChars * 8L)
                    {
                        // 超大文件按字节上限读取，避免把整个仓库内容读进内存。
                        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(stream);
                        var buffer = new char[this._options.MaxFileChars];
                        int read = reader.ReadBlock(buffer, 0, buffer.Length);
                        content = new string(buffer, 0, read);
                    }
                    else
                    {
                        content = File.ReadAllText(full);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                content = content.Replace("\r\n", "\n").Trim();
                if (content.Length == 0)
                {
                    continue;
                }

                if (content.Length > this._options.MaxFileChars)
                {
                    content = content[..this._options.MaxFileChars] + "\n...[规则文件已截断]";
                }

                int remaining = this._options.MaxTotalChars - total;
                if (content.Length > remaining)
                {
                    content = content[..Math.Max(0, remaining)] + "\n...[规则总长度已达上限]";
                }

                total += content.Length;
                files.Add((new ProjectRuleFile(
                    full,
                    RelativePath(root, full),
                    scope,
                    content.Length), content));
            }
        }

        return files;
    }

    private IEnumerable<string> EnumerateRuleFiles(string directory)
    {
        foreach (string name in this._options.FileNames.Where(name => !string.IsNullOrWhiteSpace(name)))
        {
            string path = Path.Combine(directory, name.Trim());
            if (File.Exists(path))
            {
                yield return path;
            }
        }

        foreach (string ruleDirectory in this._options.RuleDirectories.Where(item => !string.IsNullOrWhiteSpace(item)))
        {
            string path = Path.Combine(directory, ruleDirectory.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(path))
            {
                continue;
            }

            IEnumerable<string> markdown;
            try
            {
                markdown = Directory.EnumerateFiles(path, "*.md").OrderBy(item => item, StringComparer.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in markdown)
            {
                yield return file;
            }
        }
    }

    /// <summary>广度优先枚举子目录，跳过忽略目录与符号链接，深度受 MaxDepth 限制。</summary>
    private IEnumerable<string> EnumerateSubdirectories(string root, int maxDepth)
    {
        if (maxDepth <= 0)
        {
            yield break;
        }

        var pending = new Queue<(string Directory, int Depth)>();
        pending.Enqueue((root, 0));
        int visited = 0;

        while (pending.Count > 0 && visited++ < 500)
        {
            (string directory, int depth) = pending.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string child in children)
            {
                string name = Path.GetFileName(child);
                if (IgnoredDirectories.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                yield return child;
                pending.Enqueue((child, depth + 1));
            }
        }
    }

    private static string RelativePath(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }
}
