using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Providers;

public sealed class FileMemoryProviderOptions
{
    public string RootDirectory { get; set; } = ".harness/memory";

    public string? Instructions { get; set; }

    public int MaxInjectChars { get; set; } = 4000;
}

/// <summary>
/// FileMemoryProvider：给智能体一块“可读写的便签区”，按会话隔离，用于跨轮次保存笔记与中间结论。
/// 与 agent-framework 的 FileMemoryProvider 对应。
/// </summary>
public sealed class FileMemoryProvider : AIContextProvider
{
    private readonly FileMemoryProviderOptions _options;
    private readonly IHarnessLogger _logger;

    public FileMemoryProvider(FileMemoryProviderOptions? options = null, IHarnessLogger? logger = null)
    {
        this._options = options ?? new FileMemoryProviderOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public string GetSessionDirectory(AgentSession session)
    {
        string id = session.SessionId;
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." ||
            id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            id.Contains('/') || id.Contains('\\') || id.Contains(':'))
        {
            throw new ArgumentException("会话 ID 非法，无法定位记忆目录。", nameof(session));
        }

        string root = Path.GetFullPath(this._options.RootDirectory);
        string directory = Path.GetFullPath(Path.Combine(root, id));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!directory.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("会话 ID 非法，记忆目录越界。", nameof(session));
        }

        return directory;
    }

    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        string directory = this.GetSessionDirectory(context.Session);
        Directory.CreateDirectory(directory);

        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                (string name, string content) => this.Write(context.Session, name, content),
                "memory_write",
                "把笔记写入会话记忆文件（覆盖同名文件）。适合保存阶段性结论、待办背景、重要事实。"),
            AIFunctionFactory.Create(
                (string name) => this.Read(context.Session, name),
                "memory_read",
                "读取会话记忆文件内容。"),
            AIFunctionFactory.Create(
                () => this.List(context.Session),
                "memory_list",
                "列出当前会话已有的记忆文件。"),
        };

        string instructions = this._options.Instructions ?? """
            ## 会话记忆（File Memory）
            你可以用 `memory_write` / `memory_read` / `memory_list` 管理会话级笔记：
            - 复杂任务开始前，先看看已有记忆；
            - 得到重要结论后写入记忆，避免后续轮次遗忘；
            - 记忆按会话隔离，不会影响其他会话。
            """;

        string listing = this.RenderListing(context.Session);
        if (listing.Length > 0)
        {
            instructions += "\n\n当前记忆文件：\n" + listing;
        }

        return new ValueTask<AIContext>(new AIContext
        {
            Instructions = instructions,
            Tools = tools,
        });
    }

    private string Write(AgentSession session, string name, string content)
    {
        string path = this.ResolvePath(session, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        this._logger.Debug("memory", $"写入记忆 {path}（{content.Length} 字符）");
        return $"已写入记忆 '{name}'（{content.Length} 字符）。";
    }

    private string Read(AgentSession session, string name)
    {
        string path = this.ResolvePath(session, name);
        if (!File.Exists(path))
        {
            return $"错误：记忆文件 '{name}' 不存在。可用：{string.Join(", ", this.ListNames(session))}";
        }

        string content = File.ReadAllText(path);
        return content.Length <= this._options.MaxInjectChars
            ? content
            : content[..this._options.MaxInjectChars] + "\n...[记忆内容已截断]";
    }

    private string List(AgentSession session)
    {
        List<string> names = this.ListNames(session);
        return names.Count == 0 ? "当前会话还没有记忆文件。" : "记忆文件：\n" + string.Join("\n", names.Select(n => "- " + n));
    }

    private string RenderListing(AgentSession session)
    {
        List<string> names = this.ListNames(session);
        if (names.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (string name in names.Take(20))
        {
            string path = this.ResolvePath(session, name);
            long size = new FileInfo(path).Length;
            sb.AppendLine($"- {name}（{size} 字节）");
        }

        return sb.ToString().TrimEnd();
    }

    private List<string> ListNames(AgentSession session)
    {
        string directory = this.GetSessionDirectory(session);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(directory, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .Take(200)
            .ToList();
    }

    /// <summary>限制在会话目录内，防止路径穿越。</summary>
    private string ResolvePath(AgentSession session, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("记忆文件名不能为空。");
        }

        string directory = this.GetSessionDirectory(session);
        string path = Path.GetFullPath(Path.Combine(directory, name));
        string normalizedRoot = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;

        if (!path.StartsWith(normalizedRoot, StringComparison.Ordinal) &&
            !string.Equals(path, Path.GetFullPath(directory), StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"拒绝访问会话目录之外的路径：{name}");
        }

        return path;
    }
}
