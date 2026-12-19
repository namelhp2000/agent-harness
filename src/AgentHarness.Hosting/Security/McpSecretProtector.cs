using System.Security.Cryptography;
using AgentHarness.Hosting.Configuration;

namespace AgentHarness.Hosting.Security;

/// <summary>
/// MCP env / headers 的敏感值保护：
/// - 键名命中 API_KEY / TOKEN / SECRET / PASSWORD / CREDENTIAL / AUTHORIZATION 等时，落库前 AES-GCM 加密；
/// - 管理接口只返回 <c>******</c>，编辑时保留该占位符表示“不修改原值”；
/// - 运行时连接前解密，历史明文值继续兼容。
/// </summary>
public static class McpSecretProtector
{
    private static readonly string[] SensitiveMarkers =
    [
        "KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL", "AUTHORIZATION", "AUTH", "COOKIE", "SIGNATURE",
    ];

    public static bool IsSensitiveKey(string key)
    {
        string upper = key.ToUpperInvariant();
        return SensitiveMarkers.Any(marker => upper.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>DTO 输出：敏感键只返回掩码；空值保持为空，便于前端区分“未配置”。</summary>
    public static Dictionary<string, string> Mask(IReadOnlyDictionary<string, string> values)
        => values.ToDictionary(
            pair => pair.Key,
            pair => IsSensitiveKey(pair.Key) && !string.IsNullOrEmpty(pair.Value) ? SecretProtector.Mask : pair.Value,
            StringComparer.OrdinalIgnoreCase);

    /// <summary>写入前加密敏感值；已加密值不重复加密。</summary>
    public static Dictionary<string, string> Protect(
        IReadOnlyDictionary<string, string> values,
        SecretProtector protector)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in values)
        {
            result[key] = IsSensitiveKey(key) && !string.IsNullOrEmpty(value) && !protector.IsProtected(value)
                ? protector.Protect(value)
                : value;
        }

        return result;
    }

    /// <summary>运行时解密；密文损坏时返回空串，避免把密文当作真实环境变量传入子进程。</summary>
    public static Dictionary<string, string> Unprotect(IReadOnlyDictionary<string, string> values, SecretProtector protector)
        => values.ToDictionary(
            pair => pair.Key,
            pair =>
            {
                if (!protector.IsProtected(pair.Value))
                {
                    return pair.Value;
                }

                try
                {
                    return protector.Unprotect(pair.Value);
                }
                catch (Exception ex) when (ex is FormatException or CryptographicException or InvalidOperationException)
                {
                    return string.Empty;
                }
            },
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 保存时把 <c>******</c> 替换回已保存的密文；用户删除键或填入新值时按新配置处理。
    /// </summary>
    public static Dictionary<string, string> MergeMasked(
        IReadOnlyDictionary<string, string> incoming,
        IReadOnlyDictionary<string, string> existing)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in incoming)
        {
            if (value == SecretProtector.Mask &&
                existing.TryGetValue(key, out string? previous) &&
                !string.IsNullOrEmpty(previous))
            {
                result[key] = previous;
                continue;
            }

            result[key] = value;
        }

        return result;
    }
}
