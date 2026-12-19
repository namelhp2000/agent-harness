using System.Text.RegularExpressions;

namespace AgentHarness.Core.Mcp;

/// <summary>
/// MCP 配置的环境变量体检。
/// 种子与手动配置常用 ${VAR} 占位符引用宿主环境变量；占位符对应的变量不存在时，
/// 直接启动子进程只会得到一段与根因无关的 stderr（Slack 会报 "missing token"）。
/// 这里在拉起进程前先检查，给出“缺少环境变量 X”的可读错误，管理页也用它标记“待配置”。
/// </summary>
public static partial class McpEnvironmentInspector
{
    /// <summary>一条缺失的环境变量：Key 为变量名，Placeholder 为配置里出现的原始占位符。</summary>
    public sealed record MissingEnv(string Key, string Placeholder);

    /// <summary>
    /// 找出配置中引用但宿主进程未提供的环境变量（去重，按出现顺序）。
    /// 只把形如 ${VAR} 的整段占位符视为“需要环境变量”；其他字面量（含默认值写法）不拦截。
    /// </summary>
    public static IReadOnlyList<MissingEnv> FindMissing(
        McpServerConfig config,
        Func<string, string?>? readEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        readEnvironment ??= Environment.GetEnvironmentVariable;

        var missing = new List<MissingEnv>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> variable in config.Env)
        {
            if (string.IsNullOrWhiteSpace(variable.Value))
            {
                // 空值通常是“先建配置、稍后填密钥”，同样视为待配置。
                AddKey(missing, seen, variable.Key, string.Empty);
                continue;
            }

            AddPlaceholders(missing, seen, variable.Value, readEnvironment);
        }

        // 远程 MCP 的 URL / headers 也支持 ${VAR}。不检查会把“变量未设置”
        // 变成远端 401/404，错误信息与根因无关（hermes-agent 同样按失败关闭处理）。
        AddPlaceholders(missing, seen, config.Url, readEnvironment);
        foreach (KeyValuePair<string, string> header in config.Headers)
        {
            AddPlaceholders(missing, seen, header.Value, readEnvironment);
        }

        return missing;
    }

    private static void AddPlaceholders(
        List<MissingEnv> missing,
        HashSet<string> seen,
        string? value,
        Func<string, string?> readEnvironment)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("${", StringComparison.Ordinal))
        {
            return;
        }

        foreach (Match match in PlaceholderPattern().Matches(value))
        {
            string key = match.Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(readEnvironment(key)))
            {
                continue;
            }

            AddKey(missing, seen, key, match.Value);
        }
    }

    private static void AddKey(List<MissingEnv> missing, HashSet<string> seen, string key, string placeholder)
    {
        if (!string.IsNullOrWhiteSpace(key) && seen.Add(key))
        {
            missing.Add(new MissingEnv(key, placeholder));
        }
    }

    /// <summary>读取并展开 ${VAR}；变量缺失时保留空串（与原运行时行为一致）。</summary>
    public static string Expand(string value, Func<string, string?>? readEnvironment = null)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains("${", StringComparison.Ordinal))
        {
            return value;
        }

        readEnvironment ??= Environment.GetEnvironmentVariable;
        return PlaceholderPattern().Replace(value, match =>
            readEnvironment(match.Groups[1].Value) ?? string.Empty);
    }

    /// <summary>
    /// 可读的缺失提示；没有缺失时返回 null。
    /// 例：缺少环境变量 SLACK_BOT_TOKEN、SLACK_TEAM_ID（服务器 'slack' 需要）。
    /// </summary>
    public static string? DescribeMissing(McpServerConfig config, Func<string, string?>? readEnvironment = null)
    {
        IReadOnlyList<MissingEnv> missing = FindMissing(config, readEnvironment);
        if (missing.Count == 0)
        {
            return null;
        }

        string keys = string.Join(
            "、",
            missing.Select(item => string.IsNullOrWhiteSpace(item.Placeholder)
                ? item.Key
                : $"{item.Key}（占位符 {item.Placeholder}）"));
        return $"缺少环境变量 {keys}：服务器 '{config.Name}' 需要这些变量才能连接或启动，" +
               "请在服务器环境变量中填写实际值，或先在宿主环境变量中提供后再启用。";
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();
}
