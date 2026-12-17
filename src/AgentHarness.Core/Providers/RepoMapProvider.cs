using System.Text;
using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.Providers;

public sealed class RepoMapOptions
{
    public string WorkspaceRoot { get; set; } = ".";

    public bool Enabled { get; set; } = true;

    /// <summary>向下扫描的目录深度（0 只统计根目录直接子项）。</summary>
    public int MaxDepth { get; set; } = 3;

    /// <summary>最多检查的文件/目录条目数，避免大仓库拖慢启动。</summary>
    public int MaxEntries { get; set; } = 400;

    /// <summary>注入摘要的最大字符数。</summary>
    public int MaxChars { get; set; } = 6000;

    /// <summary>缓存有效期；期间文件变化最多延迟这么久才反映。</summary>
    public int RefreshSeconds { get; set; } = 60;
}

/// <summary>仓库地图的可观测信息（不含摘要正文）。</summary>
public sealed record RepoMapStats(
    int Files,
    int Directories,
    bool Truncated,
    int Chars,
    DateTimeOffset BuiltAt,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> TopDirectories);

/// <summary>
/// 仓库地图：惰性扫描工作区，生成「目录、关键文件、语言/工程特征」摘要并注入上下文。
/// 与 Aider 的 repo map 目标一致，但刻意保持轻量：限制深度/条目/字符数，按 TTL 缓存，
/// 不做语法解析，也不在启动时全量扫描。
/// </summary>
public sealed class RepoMapProvider : AIContextProvider
{
    private static readonly string[] IgnoredDirectories =
        [".git", "bin", "obj", "node_modules", "dist", "target", ".uploads", ".harness", ".idea", ".vs"];

    private static readonly string[] KeyFiles =
        ["README.md", "AGENTS.md", "CLAUDE.md", "package.json", "pyproject.toml", "go.mod", "Cargo.toml",
         "Dockerfile", "docker-compose.yml", "compose.yaml", "Makefile", "AgentHarness.sln"];

    private readonly RepoMapOptions _options;
    private readonly object _gate = new();
    private string? _summary;
    private RepoMapStats? _stats;
    private DateTimeOffset _builtAt = DateTimeOffset.MinValue;

    public RepoMapProvider(RepoMapOptions options)
        => this._options = options ?? throw new ArgumentNullException(nameof(options));

    public bool Enabled => this._options.Enabled;

    protected override ValueTask<AIContext> InvokingCoreAsync(
        InvokingContext context,
        CancellationToken cancellationToken = default)
    {
        string? summary = this.GetSummary();
        return new ValueTask<AIContext>(summary is null
            ? new AIContext()
            : new AIContext { Instructions = summary });
    }

    /// <summary>返回摘要；缓存过期或 <paramref name="refresh"/> 为 true 时重新扫描。</summary>
    public string? GetSummary(bool refresh = false)
    {
        if (!this._options.Enabled)
        {
            return null;
        }

        lock (this._gate)
        {
            bool expired = DateTimeOffset.UtcNow - this._builtAt >
                           TimeSpan.FromSeconds(Math.Clamp(this._options.RefreshSeconds, 1, 3600));
            if (!refresh && !expired && this._summary is not null)
            {
                return this._summary;
            }

            (string? summary, RepoMapStats? stats) = this.Build();
            this._summary = summary;
            this._stats = stats;
            this._builtAt = DateTimeOffset.UtcNow;
            return summary;
        }
    }

    public RepoMapStats? Snapshot(bool refresh = false)
    {
        this.GetSummary(refresh);
        lock (this._gate)
        {
            return this._stats;
        }
    }

    private (string? Summary, RepoMapStats? Stats) Build()
    {
        string root;
        try
        {
            root = Path.GetFullPath(this._options.WorkspaceRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, null);
        }

        if (!Directory.Exists(root))
        {
            return (null, null);
        }

        int maxEntries = Math.Clamp(this._options.MaxEntries, 20, 20000);
        int maxDepth = Math.Clamp(this._options.MaxDepth, 0, 8);
        int inspected = 0;
        int files = 0;
        int directories = 0;
        bool truncated = false;
        var languageCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var topDirectories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keyFiles = new List<string>();
        var queue = new Queue<(string Directory, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0 && !truncated)
        {
            (string directory, int depth) = queue.Dequeue();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(directory).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string entry in entries.OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
            {
                if (inspected++ >= maxEntries)
                {
                    truncated = true;
                    break;
                }

                bool isDirectory;
                try
                {
                    isDirectory = Directory.Exists(entry);
                    if (isDirectory && new DirectoryInfo(entry).LinkTarget is not null)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                string name = Path.GetFileName(entry);
                if (isDirectory)
                {
                    if (IgnoredDirectories.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith('.'))
                    {
                        continue;
                    }

                    directories++;
                    if (depth == 0)
                    {
                        topDirectories[name] = 0;
                    }

                    if (depth + 1 <= maxDepth)
                    {
                        queue.Enqueue((entry, depth + 1));
                    }
                }
                else
                {
                    files++;
                    string extension = Path.GetExtension(name);
                    string key = string.IsNullOrWhiteSpace(extension) ? "(无扩展名)" : extension.ToLowerInvariant();
                    languageCounts[key] = languageCounts.GetValueOrDefault(key) + 1;
                    if (depth <= 1 && KeyFiles.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        keyFiles.Add(Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/'));
                    }

                    string top = Path.GetRelativePath(root, entry).Split(Path.DirectorySeparatorChar)[0];
                    if (depth > 0)
                    {
                        topDirectories[top] = topDirectories.GetValueOrDefault(top) + 1;
                    }
                }
            }
        }

        List<string> languages = languageCounts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .Select(pair => $"{pair.Key} × {pair.Value}")
            .ToList();
        List<string> topDirs = topDirectories
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .Select(pair => $"{pair.Key}/ ({pair.Value})")
            .ToList();

        var builder = new StringBuilder();
        builder.AppendLine("## 工作区结构（自动生成，可能不完整）");
        builder.AppendLine(
            $"扫描根目录：{Path.GetFileName(root)}；文件 {files} 个、目录 {directories} 个" +
            (truncated ? $"（达到 {maxEntries} 条目上限，结果已截断）" : string.Empty) + "。");
        if (languages.Count > 0)
        {
            builder.AppendLine("文件类型：" + string.Join("，", languages));
        }

        if (topDirs.Count > 0)
        {
            builder.AppendLine("主要目录（括号内为文件数）：" + string.Join("，", topDirs));
        }

        if (keyFiles.Count > 0)
        {
            builder.AppendLine("关键文件：" + string.Join("，", keyFiles.Take(20)));
        }

        builder.AppendLine("需要精确内容时使用 list_directory / search_files / grep，不要假设未列出的文件不存在。");
        string summary = builder.ToString().Trim();
        int maxChars = Math.Clamp(this._options.MaxChars, 200, 64000);
        if (summary.Length > maxChars)
        {
            summary = summary[..maxChars] + "\n…（仓库地图已按 maxChars 截断）";
            truncated = true;
        }

        return (summary, new RepoMapStats(files, directories, truncated, summary.Length, DateTimeOffset.UtcNow, languages, topDirs));
    }
}
