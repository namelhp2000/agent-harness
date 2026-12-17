using System.Text.Json;

namespace AgentHarness.Core.Tools;

/// <summary>一个检查点内被修改文件的快照（Base64 保存原始字节，避免破坏二进制文件）。</summary>
public sealed record FileSnapshotRecord(
    string Path,
    bool Existed,
    string? BeforeBase64,
    string? AfterBase64,
    bool Skipped,
    string? SkipReason);

/// <summary>
/// 文件变更跟踪接口：工具执行前后各调用一次，由会话检查点收集。
/// 只在 <see cref="FileChangeTracker"/> 明确支持的写工具上生效，不尝试跟踪 shell 的任意副作用。
/// </summary>
public interface IFileChangeTracker
{
    Task CaptureBeforeAsync(string toolName, string path, CancellationToken cancellationToken = default);

    Task CaptureAfterAsync(string toolName, string path, CancellationToken cancellationToken = default);

    /// <summary>取走本步骤的文件快照并清空（由检查点保存调用）。</summary>
    IReadOnlyList<FileSnapshotRecord> Drain();
}

public sealed class FileChangeTrackerOptions
{
    public string WorkspaceRoot { get; set; } = ".";

    /// <summary>单文件快照上限；超过则不记录（回退时明确提示无法还原）。</summary>
    public long MaxBytes { get; set; } = 512 * 1024;
}

/// <summary>
/// 默认文件快照收集器：记录写/编辑/删除前的原始内容与执行后的内容。
/// 同一路径在一个步骤内多次修改只保留第一次的 before，保证回退到步骤开始前。
/// </summary>
public sealed class FileChangeTracker : IFileChangeTracker
{
    private static readonly HashSet<string> MutatingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file",
        "edit_file",
        "delete_file",
    };

    private readonly FileChangeTrackerOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<string, PendingFile> _pending = new(StringComparer.Ordinal);
    private readonly List<FileSnapshotRecord> _skipped = [];
    private readonly string? _root;

    public FileChangeTracker(FileChangeTrackerOptions options)
    {
        this._options = options ?? throw new ArgumentNullException(nameof(options));
        try
        {
            this._root = Path.GetFullPath(options.WorkspaceRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            this._root = null;
        }
    }

    public static bool IsMutatingTool(string toolName) => MutatingTools.Contains(toolName);

    public Task CaptureBeforeAsync(string toolName, string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsMutatingTool(toolName))
        {
            return Task.CompletedTask;
        }

        string? fullPath = this.Resolve(path);
        if (fullPath is null)
        {
            return Task.CompletedTask;
        }

        lock (this._gate)
        {
            if (this._pending.ContainsKey(fullPath))
            {
                return Task.CompletedTask;
            }
        }

        bool exists = File.Exists(fullPath);
        byte[]? before = null;
        string? skipReason = null;
        if (exists)
        {
            try
            {
                long size = new FileInfo(fullPath).Length;
                if (size > this._options.MaxBytes)
                {
                    skipReason = $"文件 {size} 字节，超过快照上限 {this._options.MaxBytes} 字节";
                }
                else
                {
                    before = File.ReadAllBytes(fullPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipReason = $"读取失败：{ex.Message}";
            }
        }

        lock (this._gate)
        {
            this._pending[fullPath] = new PendingFile(exists, before, skipReason);
            if (skipReason is not null)
            {
                this._skipped.Add(new FileSnapshotRecord(this.Relative(fullPath), exists, null, null, true, skipReason));
            }
        }

        return Task.CompletedTask;
    }

    public Task CaptureAfterAsync(string toolName, string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsMutatingTool(toolName))
        {
            return Task.CompletedTask;
        }

        string? fullPath = this.Resolve(path);
        if (fullPath is null)
        {
            return Task.CompletedTask;
        }

        byte[]? after = null;
        string? skipReason = null;
        try
        {
            if (File.Exists(fullPath))
            {
                long size = new FileInfo(fullPath).Length;
                if (size > this._options.MaxBytes)
                {
                    skipReason = $"文件 {size} 字节，超过快照上限 {this._options.MaxBytes} 字节";
                }
                else
                {
                    after = File.ReadAllBytes(fullPath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipReason = $"读取失败：{ex.Message}";
        }

        lock (this._gate)
        {
            if (!this._pending.TryGetValue(fullPath, out PendingFile? pending))
            {
                return Task.CompletedTask;
            }

            this._pending.Remove(fullPath);
            if (pending.SkipReason is not null || skipReason is not null)
            {
                return Task.CompletedTask;
            }

            bool same = pending.Existed == (after is not null) &&
                        (pending.Before is null || after is null || pending.Before.AsSpan().SequenceEqual(after));
            if (same)
            {
                return Task.CompletedTask;
            }

            // 跳过集合里可能已有同路径的“超大”记录，此时不再重复添加正常记录。
            this._skipped.RemoveAll(item => item.Path == this.Relative(fullPath));
            this._skipped.Add(new FileSnapshotRecord(
                this.Relative(fullPath),
                pending.Existed,
                pending.Before is null ? null : Convert.ToBase64String(pending.Before),
                after is null ? null : Convert.ToBase64String(after),
                false,
                null));
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<FileSnapshotRecord> Drain()
    {
        lock (this._gate)
        {
            List<FileSnapshotRecord> records = this._skipped.ToList();
            this._skipped.Clear();
            foreach ((string path, PendingFile pending) in this._pending)
            {
                // 工具执行途中异常退出：before 与 after 都不完整，标记为无法回退。
                records.Add(new FileSnapshotRecord(this.Relative(path), pending.Existed, null, null, true, "工具执行未完成，未能记录写后状态"));
            }

            this._pending.Clear();
            return records;
        }
    }

    private string? Resolve(string path)
    {
        if (this._root is null || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(this._root, path));
            string rootWithSeparator = this._root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(full, this._root, StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private string Relative(string fullPath)
    {
        string relative = this._root is null ? fullPath : Path.GetRelativePath(this._root, fullPath);
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private sealed record PendingFile(bool Existed, byte[]? Before, string? SkipReason);
}
