using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools;

/// <summary>
/// 超长工具结果的落盘（spill）配置：
/// 模型侧只保留截断预览 + 引用标识，完整内容写入受工作区约束的独立文件，
/// 并提供单条/总量上限与过期清理，避免磁盘无限增长。
/// </summary>
public sealed class ToolResultSpillOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>超过该字符数的结果才落盘；小结果保持原样。</summary>
    public int ThresholdChars { get; set; } = 12000;

    /// <summary>模型可见的预览字符数。</summary>
    public int PreviewChars { get; set; } = 1200;

    /// <summary>单个 spill 文件最多保留的字符数（超出截断并标注）。</summary>
    public int MaxPerFileChars { get; set; } = 1_000_000;

    /// <summary>spill 目录总字节上限；超限时按最旧优先清理。</summary>
    public long MaxTotalBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>spill 文件数量上限；超限时按最旧优先清理。</summary>
    public int MaxFiles { get; set; } = 500;

    /// <summary>保留小时数；0 表示不按时间过期。</summary>
    public int RetentionHours { get; set; } = 24;

    /// <summary>相对工作区根目录的存放目录；绝对路径也允许，但仍会做路径逃逸校验。</summary>
    public string Directory { get; set; } = ".harness/tool-results";
}

/// <summary>
/// 工具结果 spill 存储：只接受安全的标识（字母数字/下划线/连字符），
/// 读写路径必须落在根目录内，避免通过标识做路径逃逸。
/// </summary>
public sealed class ToolResultSpillStore
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{4,80}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly string _root;
    private bool _cleanedOnce;

    public ToolResultSpillStore(ToolResultSpillOptions? options = null, string rootDirectory = ".")
    {
        this.Options = options ?? new ToolResultSpillOptions();
        string directory = string.IsNullOrWhiteSpace(this.Options.Directory)
            ? ".harness/tool-results"
            : this.Options.Directory.Trim();
        this._root = Path.GetFullPath(
            Path.IsPathRooted(directory) ? directory : Path.Combine(rootDirectory, directory));
    }

    public ToolResultSpillOptions Options { get; }

    /// <summary>spill 根目录（绝对路径，便于诊断）。</summary>
    public string RootDirectory => this._root;

    /// <summary>
    /// 保存超长结果；返回引用标识，未落盘（未启用/未超阈值/超总量）时返回 null。
    /// </summary>
    public string? Save(string toolName, string callId, string content)
    {
        if (!this.Options.Enabled || string.IsNullOrEmpty(content) ||
            content.Length <= Math.Max(1, this.Options.ThresholdChars))
        {
            return null;
        }

        int perFile = Math.Max(1, this.Options.MaxPerFileChars);
        string payload = content.Length <= perFile
            ? content
            : Text.TextTruncation.Truncate(content, perFile, "\n...[spill 文件达到单条上限，剩余内容未保存]");

        string id = "spill-" + Hash(toolName + "|" + callId + "|" + content.Length + "|" + Guid.NewGuid().ToString("N"))[..12];
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        lock (this._gate)
        {
            try
            {
                Directory.CreateDirectory(this._root);
                if (!this._cleanedOnce)
                {
                    this.CleanupCore();
                    this._cleanedOnce = true;
                }

                this.CleanupCore();

                // 单条就超过总量上限：不落盘，让调用方退回内存截断，避免突破总量约束。
                if (bytes.Length > Math.Max(1, this.Options.MaxTotalBytes))
                {
                    return null;
                }

                this.EnsureCapacity(bytes.Length);

                string? path = this.ResolvePath(id);
                if (path is null)
                {
                    return null;
                }

                File.WriteAllBytes(path, bytes);
                return id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>按标识读取 spill 内容；不存在或标识非法返回 null。</summary>
    public string? Read(string id, int offset = 0, int maxChars = 8000)
    {
        string? path = this.ResolveExisting(id);
        if (path is null)
        {
            return null;
        }

        try
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            int start = Math.Clamp(offset, 0, text.Length);
            int length = Math.Clamp(maxChars <= 0 ? 8000 : maxChars, 1, Math.Max(1, text.Length - start));
            return text.Substring(start, Math.Min(length, text.Length - start));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>删除指定标识（测试/管理用）。</summary>
    public bool Delete(string id)
    {
        string? path = this.ResolveExisting(id);
        if (path is null)
        {
            return false;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 清理过期文件，再按数量/总量上限从最旧开始淘汰。返回删除数量。
    /// </summary>
    public int Cleanup()
    {
        lock (this._gate)
        {
            return this.CleanupCore();
        }
    }

    /// <summary>暴露给模型的受控读取工具（只读，不参与写操作审批）。</summary>
    public AITool CreateReadTool()
        => AIFunctionFactory.Create(
            (string id, int offset = 0, int max_chars = 8000) => this.ReadForTool(id, offset, max_chars),
            "read_tool_result",
            "读取先前因过长被截断保存的工具结果：传入结果预览中的 spillId，可用 offset/max_chars 分段读取。",
            category: "file");

    private string ReadForTool(string id, int offset, int maxChars)
    {
        string? content = this.Read(id, offset, maxChars);
        return content is null
            ? $"错误：未找到工具结果 '{id}'（可能已过期清理或标识非法）。"
            : content;
    }

    private int CleanupCore()
    {
        if (!Directory.Exists(this._root))
        {
            return 0;
        }

        int removed = 0;
        DateTime now = DateTime.UtcNow;
        var files = new List<FileInfo>();
        foreach (string path in Directory.EnumerateFiles(this._root, "*.txt", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var info = new FileInfo(path);
                if (this.Options.RetentionHours > 0 &&
                    now - info.LastWriteTimeUtc > TimeSpan.FromHours(this.Options.RetentionHours))
                {
                    info.Delete();
                    removed++;
                    continue;
                }

                files.Add(info);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 单文件被占用/删除失败不影响其它文件清理。
            }
        }

        files.Sort((left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
        long total = files.Sum(file => file.Length);
        int maxFiles = Math.Max(1, this.Options.MaxFiles);
        int index = 0;
        while ((files.Count - index > maxFiles || total > Math.Max(1, this.Options.MaxTotalBytes)) && index < files.Count)
        {
            FileInfo oldest = files[index++];
            total -= oldest.Length;
            try
            {
                oldest.Delete();
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 忽略单个删除失败。
            }
        }

        return removed;
    }

    private void EnsureCapacity(long incomingBytes)
    {
        if (!Directory.Exists(this._root))
        {
            return;
        }

        long total = 0;
        var files = new List<FileInfo>();
        foreach (string path in Directory.EnumerateFiles(this._root, "*.txt", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var info = new FileInfo(path);
                files.Add(info);
                total += info.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 忽略无法读取的文件。
            }
        }

        files.Sort((left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
        int maxFiles = Math.Max(1, this.Options.MaxFiles);
        long maxBytes = Math.Max(1, this.Options.MaxTotalBytes);
        int index = 0;
        while ((files.Count - index >= maxFiles || total + incomingBytes > maxBytes) && index < files.Count)
        {
            FileInfo oldest = files[index++];
            total -= oldest.Length;
            try
            {
                oldest.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 忽略单个删除失败。
            }
        }
    }

    private string? ResolveExisting(string? id)
    {
        string? path = this.ResolvePath(id);
        return path is not null && File.Exists(path) ? path : null;
    }

    /// <summary>标识合法且解析后的绝对路径必须位于根目录内，否则返回 null。</summary>
    private string? ResolvePath(string? id)
    {
        string key = id?.Trim() ?? string.Empty;
        if (!IdPattern.IsMatch(key))
        {
            return null;
        }

        string root = Path.TrimEndingDirectorySeparator(this._root);
        string full = Path.GetFullPath(Path.Combine(root, key + ".txt"));
        string prefix = root + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
