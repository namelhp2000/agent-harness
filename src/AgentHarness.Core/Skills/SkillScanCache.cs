using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace AgentHarness.Core.Skills;

/// <summary>
/// 技能目录扫描缓存：以「SKILL.md 路径 + 修改时间 + 字节数」以及技能目录/scripts 目录的
/// 修改时间生成签名；签名不变时直接复用已解析的技能对象。
/// 目的：配置保存 / 多档案装配时，同一个技能目录只真正读盘一次，
/// 而不是每个档案各读一遍正文并递归枚举资源与脚本。
/// 新增或删除技能、改写 SKILL.md、增删 scripts 内的文件都会让签名变化并重新加载。
/// </summary>
public static class SkillScanCache
{
    private const int MaxEntries = 64;
    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.Ordinal);
    private static long _hits;
    private static long _misses;
    private static long _invalidations;

    /// <summary>缓存命中次数（供 /api/admin/metrics 观察）。</summary>
    public static long Hits => Interlocked.Read(ref _hits);

    /// <summary>缓存未命中次数。</summary>
    public static long Misses => Interlocked.Read(ref _misses);

    /// <summary>签名不匹配导致的失效次数。</summary>
    public static long Invalidations => Interlocked.Read(ref _invalidations);

    /// <summary>列出目录下的 SKILL.md（大小写不敏感，排序稳定）。目录不存在时返回空。</summary>
    public static List<string> EnumerateSkillFiles(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return [];
        }

        try
        {
            return Directory
                .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>按已知的 SKILL.md 文件清单计算签名（避免重复枚举目录）。</summary>
    public static string ComputeSignature(string root, IReadOnlyList<string> skillFiles)
    {
        var builder = new StringBuilder(skillFiles.Count * 64);
        foreach (string file in skillFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string relative;
            try
            {
                relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            }
            catch (ArgumentException)
            {
                relative = file;
            }

            builder.Append(relative).Append('|');
            try
            {
                var info = new FileInfo(file);
                builder.Append(info.LastWriteTimeUtc.Ticks).Append('|').Append(info.Length);
            }
            catch (IOException)
            {
                builder.Append("missing");
            }

            builder.Append('\n');
            string? directory = Path.GetDirectoryName(file);
            if (directory is null)
            {
                continue;
            }

            builder.Append("d:").Append(DirectoryTicks(directory)).Append('\n');
            builder.Append("s:").Append(DirectoryTicks(Path.Combine(directory, "scripts"))).Append('\n');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary>只按目录名计算签名（供装配前快速判断；不读 SKILL.md 正文）。</summary>
    public static string Signature(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return "missing";
        }

        List<string> files = EnumerateSkillFiles(root);
        return ComputeSignature(root, files);
    }

    /// <summary>签名一致时返回缓存技能；否则返回 false 并清理旧条目。</summary>
    public static bool TryGet(string root, string origin, string signature, out IReadOnlyList<AgentSkill> skills)
    {
        skills = [];
        string key = Key(root, origin);
        if (!Cache.TryGetValue(key, out Entry? entry))
        {
            Interlocked.Increment(ref _misses);
            return false;
        }

        if (!string.Equals(entry.Signature, signature, StringComparison.Ordinal))
        {
            Cache.TryRemove(key, out _);
            Interlocked.Increment(ref _invalidations);
            Interlocked.Increment(ref _misses);
            return false;
        }

        Interlocked.Increment(ref _hits);
        skills = entry.Skills;
        return true;
    }

    /// <summary>写入（或替换）某个目录的技能缓存。</summary>
    public static void Store(string root, string origin, string signature, IReadOnlyList<AgentSkill> skills)
    {
        if (Cache.Count >= MaxEntries)
        {
            // 简单容量保护：条目数超限时整体清空，避免无限增长（技能目录数量通常 <10）。
            Cache.Clear();
        }

        Cache[Key(root, origin)] = new Entry(signature, skills);
    }

    /// <summary>清空缓存（测试与运维“强制重扫技能”使用）。</summary>
    public static void Clear() => Cache.Clear();

    private static string Key(string root, string origin)
    {
        string full;
        try
        {
            full = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = root;
        }

        return full + "|" + origin;
    }

    private static long DirectoryTicks(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? new DirectoryInfo(directory).LastWriteTimeUtc.Ticks : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private sealed record Entry(string Signature, IReadOnlyList<AgentSkill> Skills);
}
