using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Tools;
using AgentHarness.Data;

namespace AgentHarness.Hosting.Configuration;

/// <summary>沙箱配置视图（管理端读接口使用，路径已解析为绝对路径）。</summary>
public sealed record SandboxConfigView(
    string Implementation,
    string CustomProvider,
    string WorkspaceRoot,
    string EffectiveRoot,
    IReadOnlyList<string> EnvironmentWhitelist,
    int MaxStdoutChars,
    int MaxStderrChars,
    int DefaultTimeoutSeconds,
    int MaxTimeoutSeconds,
    IReadOnlyList<string> AvailableImplementations,
    bool Dangerous);

/// <summary>
/// 沙箱配置的持久化与校验：存放在 ah_meta（key=tools.sandbox），与 appsettings 的
/// tools.sandbox 同构；数据库值优先。保存前校验路径与限额，保存后调用配置热重载生效。
/// </summary>
public static class SandboxConfigStore
{
    public const string MetaKey = "tools.sandbox";

    private static readonly Regex EnvNamePattern = new(
        "^[A-Za-z_][A-Za-z0-9_]{0,63}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[] SensitiveMarkers =
    [
        "KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL", "PRIVATE", "AUTH",
    ];

    /// <summary>读取数据库中的沙箱配置；不存在或损坏时返回 null（沿用 appsettings）。</summary>
    public static async Task<SandboxSettings?> LoadAsync(HarnessDatabase database, CancellationToken cancellationToken = default)
    {
        string? raw = await database.GetMetaAsync(MetaKey).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Deserialize(raw);
    }

    public static SandboxSettings? Deserialize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SandboxSettings>(raw, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>写库（调用方负责先校验）；返回写入的 JSON，便于操作日志记录摘要。</summary>
    public static async Task<string> SaveAsync(
        HarnessDatabase database,
        SandboxSettings settings,
        CancellationToken cancellationToken = default)
    {
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        database.SetMeta(MetaKey, json);
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        return json;
    }

    /// <summary>恢复为 appsettings 默认（删除数据库覆盖）。</summary>
    public static async Task ResetAsync(HarnessDatabase database, CancellationToken cancellationToken = default)
    {
        database.SetMeta(MetaKey, null);
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>把数据库覆盖应用到生效配置：相对路径按仓库根解析，保证运行期始终是绝对路径。</summary>
    public static async Task ApplyAsync(
        HarnessDatabase database,
        HarnessConfig config,
        string repoRoot,
        CancellationToken cancellationToken = default)
    {
        SandboxSettings? stored = await LoadAsync(database, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(stored.WorkspaceRoot))
        {
            stored.WorkspaceRoot = Path.IsPathRooted(stored.WorkspaceRoot)
                ? Path.GetFullPath(stored.WorkspaceRoot)
                : Path.GetFullPath(Path.Combine(repoRoot, stored.WorkspaceRoot));
        }

        config.Tools.Sandbox = stored;
    }

    /// <summary>保存前校验：路径存在性、限额范围、实现注册、环境变量名合法。</summary>
    public static List<string> Validate(SandboxSettings settings, string repoRoot)
    {
        var errors = new List<string>();
        string implementation = (settings.Implementation ?? string.Empty).Trim().ToLowerInvariant();
        if (implementation is not ("process" or "custom"))
        {
            errors.Add("implementation 只能是 process 或 custom。");
        }
        else if (implementation == "custom")
        {
            if (string.IsNullOrWhiteSpace(settings.CustomProvider))
            {
                errors.Add("implementation=custom 时必须填写 customProvider。");
            }
            else if (!ToolSandboxRegistry.IsRegistered(settings.CustomProvider))
            {
                errors.Add(
                    $"customProvider '{settings.CustomProvider}' 未注册；可用实现：{string.Join(" / ", ToolSandboxRegistry.Names)}。");
            }
        }

        if (settings.MaxStdoutChars is < 1024 or > 10_000_000)
        {
            errors.Add("maxStdoutChars 需在 1024-10000000 之间。");
        }

        if (settings.MaxStderrChars is < 1024 or > 10_000_000)
        {
            errors.Add("maxStderrChars 需在 1024-10000000 之间。");
        }

        if (settings.DefaultTimeoutSeconds is < 1 or > 3600)
        {
            errors.Add("defaultTimeoutSeconds 需在 1-3600 之间。");
        }

        if (settings.MaxTimeoutSeconds is < 1 or > 3600)
        {
            errors.Add("maxTimeoutSeconds 需在 1-3600 之间。");
        }
        else if (settings.MaxTimeoutSeconds < settings.DefaultTimeoutSeconds)
        {
            errors.Add("maxTimeoutSeconds 不能小于 defaultTimeoutSeconds。");
        }

        if (settings.EnvironmentWhitelist.Count > 64)
        {
            errors.Add("environmentWhitelist 最多 64 项。");
        }

        foreach (string name in settings.EnvironmentWhitelist)
        {
            if (!EnvNamePattern.IsMatch(name.Trim()))
            {
                errors.Add($"环境变量名非法：'{name}'（仅允许字母、数字、下划线，且不能以数字开头）。");
            }
        }

        string root;
        try
        {
            root = ResolveRoot(settings, repoRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            errors.Add("workspaceRoot 路径非法：" + ex.Message);
            return errors;
        }

        if (!Directory.Exists(root))
        {
            errors.Add($"workspaceRoot 不存在或不是目录：{root}");
        }

        return errors;
    }

    /// <summary>危险配置：根目录在仓库外、放宽到敏感环境变量、超大输出/超长默认超时或自定义实现。</summary>
    public static bool IsDangerous(SandboxSettings settings, string repoRoot)
    {
        if (string.Equals(settings.Implementation, "custom", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string root = ResolveRoot(settings, repoRoot);
        if (IsOutsideRepo(root, repoRoot))
        {
            return true;
        }

        foreach (string name in settings.EnvironmentWhitelist)
        {
            string upper = name.ToUpperInvariant();
            if (SensitiveMarkers.Any(marker => upper.Contains(marker, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return settings.MaxStdoutChars > 1_000_000 ||
               settings.MaxStderrChars > 1_000_000 ||
               settings.DefaultTimeoutSeconds > 600 ||
               settings.MaxTimeoutSeconds > 1800;
    }

    public static string ResolveRoot(SandboxSettings settings, string repoRoot)
    {
        string configured = string.IsNullOrWhiteSpace(settings.WorkspaceRoot)
            ? Path.Combine(repoRoot, "workspace")
            : settings.WorkspaceRoot;
        string full = Path.GetFullPath(Path.IsPathRooted(configured) ? configured : Path.Combine(repoRoot, configured));
        return full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    public static bool IsOutsideRepo(string root, string repoRoot)
    {
        string full = Path.GetFullPath(root);
        string basePath = Path.GetFullPath(repoRoot);
        string prefix = basePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return !full.Equals(basePath, StringComparison.OrdinalIgnoreCase) &&
               !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static SandboxConfigView ToView(SandboxSettings settings, string repoRoot, bool? dangerous = null)
    {
        string root = ResolveRoot(settings, repoRoot);
        return new SandboxConfigView(
            settings.Implementation,
            settings.CustomProvider,
            root,
            root,
            settings.EnvironmentWhitelist,
            settings.MaxStdoutChars,
            settings.MaxStderrChars,
            settings.DefaultTimeoutSeconds,
            settings.MaxTimeoutSeconds,
            ToolSandboxRegistry.Names,
            dangerous ?? IsDangerous(settings, repoRoot));
    }

    /// <summary>把管理端提交的路径转为库内存储形式：仓库内用相对路径，仓库外保留绝对路径。</summary>
    public static string NormalizeStoredRoot(string root, string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return string.Empty;
        }

        string full = Path.GetFullPath(root);
        return IsOutsideRepo(full, repoRoot) ? full : Path.GetRelativePath(repoRoot, full).Replace('\\', '/');
    }
}
