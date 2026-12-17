namespace AgentHarness.Core.Tools;

public sealed record FileRestoreEntry(string Path, bool Restored, string? Reason);

public sealed record FileRestoreResult(int Restored, int Skipped, IReadOnlyList<FileRestoreEntry> Items);

/// <summary>
/// 文件级回退：把一个检查点内的文件快照还原到工作区。
/// 默认策略（overwriteExternal=false）只在「当前内容 == 工具写后内容」时还原，
/// 因此不会覆盖用户在工具执行后对文件做的修改；冲突会逐条报告。
/// </summary>
public static class FileSnapshotRestorer
{
    public static async Task<FileRestoreResult> RestoreAsync(
        string workspaceRoot,
        IReadOnlyList<FileSnapshotRecord> files,
        bool overwriteExternal,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        var items = new List<FileRestoreEntry>();
        if (files.Count == 0)
        {
            return new FileRestoreResult(0, 0, items);
        }

        string root;
        try
        {
            root = Path.GetFullPath(workspaceRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new FileRestoreResult(0, files.Count, [new FileRestoreEntry("", false, "工作区路径无效")]);
        }

        long limit = Math.Max(0, maxBytes);
        foreach (FileSnapshotRecord snapshot in files)
        {
            if (snapshot.Skipped)
            {
                items.Add(new FileRestoreEntry(snapshot.Path, false, snapshot.SkipReason ?? "未记录文件快照"));
                continue;
            }

            string? full = Resolve(root, snapshot.Path);
            if (full is null)
            {
                items.Add(new FileRestoreEntry(snapshot.Path, false, "路径不在工作区内，已跳过"));
                continue;
            }

            bool exists = File.Exists(full);
            string? current = null;
            try
            {
                if (exists)
                {
                    if (limit > 0 && new FileInfo(full).Length > limit)
                    {
                        items.Add(new FileRestoreEntry(snapshot.Path, false, "当前文件超过快照上限，未回退"));
                        continue;
                    }

                    current = Convert.ToBase64String(await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                items.Add(new FileRestoreEntry(snapshot.Path, false, $"读取当前文件失败：{ex.Message}"));
                continue;
            }

            if (!overwriteExternal && !string.Equals(current, snapshot.AfterBase64, StringComparison.Ordinal))
            {
                items.Add(new FileRestoreEntry(
                    snapshot.Path,
                    false,
                    "文件在工具执行后又被修改，已跳过（可用 rollbackOverwriteExternal 强制覆盖）"));
                continue;
            }

            try
            {
                if (!snapshot.Existed)
                {
                    if (exists)
                    {
                        File.Delete(full);
                    }

                    items.Add(new FileRestoreEntry(snapshot.Path, true, null));
                }
                else if (snapshot.BeforeBase64 is null)
                {
                    items.Add(new FileRestoreEntry(snapshot.Path, false, "缺少写前内容，无法还原"));
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    await File.WriteAllBytesAsync(full, Convert.FromBase64String(snapshot.BeforeBase64), cancellationToken)
                        .ConfigureAwait(false);
                    items.Add(new FileRestoreEntry(snapshot.Path, true, null));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                items.Add(new FileRestoreEntry(snapshot.Path, false, $"写入失败：{ex.Message}"));
            }
        }

        return new FileRestoreResult(
            items.Count(item => item.Restored),
            items.Count(item => !item.Restored),
            items);
    }

    private static string? Resolve(string root, string relativePath)
    {
        try
        {
            string full = Path.GetFullPath(Path.IsPathRooted(relativePath)
                ? relativePath
                : Path.Combine(root, relativePath));
            string rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
