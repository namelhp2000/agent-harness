using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentHarness.Hosting.Logging;

/// <summary>
/// 敏感数据脱敏：日志只保存“可排查但不可泄露”的摘要。
/// 规则分两层：
/// 1) 结构化 JSON：按字段名（包含匹配）把值替换为 ***；
/// 2) 纯文本/查询串：用正则兜底 password=xxx、Bearer xxx 等无结构场景。
/// </summary>
public static class SensitiveDataMasker
{
    public const string Mask = "***";

    private static readonly string[] DefaultKeys =
    [
        "password", "passwd", "pwd", "secret", "token", "authorization", "cookie",
        "apikey", "api_key", "credential", "privatekey", "private_key", "connectionstring",
        "accesstoken", "access_token", "refreshtoken", "refresh_token", "clientsecret", "client_secret",
        "signature", "sessionkey", "session_key",
    ];

    private static readonly Regex PairPattern = new(
        @"(?<key>\b(?:password|passwd|pwd|secret|token|api[_-]?key|authorization|cookie|client[_-]?secret)\b)\s*[:=]\s*(?<value>""[^""]*""|'[^']*'|Bearer\s+[^\s,;&}]+|[^\s,;&}]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BearerPattern = new(
        @"(?i)\b(bearer)\s+[A-Za-z0-9._~+/=-]{8,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
    };

    /// <summary>字段名是否敏感：内置名单 + 配置追加名单，均按“包含”匹配。</summary>
    public static bool IsSensitiveKey(string? key, IReadOnlyCollection<string>? extraKeys = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string normalized = key.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

        // 状态类字段虽然含 password/token 字样，但不是秘密（如 mustChangePassword、tokenBudget）。
        if (normalized.StartsWith("mustchange", StringComparison.Ordinal) ||
            normalized.EndsWith("enabled", StringComparison.Ordinal) ||
            normalized.EndsWith("flag", StringComparison.Ordinal) ||
            normalized.EndsWith("length", StringComparison.Ordinal) ||
            normalized.EndsWith("count", StringComparison.Ordinal) ||
            normalized.EndsWith("iterations", StringComparison.Ordinal) ||
            normalized.EndsWith("budget", StringComparison.Ordinal) ||
            normalized.EndsWith("limit", StringComparison.Ordinal) ||
            normalized.EndsWith("at", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string candidate in EnumerateKeys(extraKeys))
        {
            string value = candidate.Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)
                .ToLowerInvariant();
            if (value.Length > 0 && normalized.Contains(value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>脱敏并截断 JSON 文本；非法 JSON 退化为文本脱敏。maxChars≤0 表示不截断。</summary>
    public static string MaskJson(string? json, int maxChars, IReadOnlyCollection<string>? extraKeys = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            JsonNode? node = JsonNode.Parse(json);
            if (node is not null)
            {
                MaskNode(node, extraKeys);
                return Truncate(node.ToJsonString(CompactJson), maxChars);
            }
        }
        catch (JsonException)
        {
            // 非 JSON（表单、纯文本）走文本脱敏。
        }

        return MaskText(json, maxChars, extraKeys);
    }

    /// <summary>纯文本脱敏：key=value 与 Bearer 令牌。</summary>
    public static string MaskText(string? text, int maxChars, IReadOnlyCollection<string>? extraKeys = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string masked = PairPattern.Replace(text, match =>
        {
            string key = match.Groups["key"].Value;
            return IsSensitiveKey(key, extraKeys)
                ? key + "=" + Mask
                : match.Value;
        });
        masked = BearerPattern.Replace(masked, "Bearer " + Mask);
        return Truncate(masked, maxChars);
    }

    /// <summary>查询串脱敏：保持键顺序，敏感键只保留键名。</summary>
    public static string MaskQuery(string? query, int maxChars, IReadOnlyCollection<string>? extraKeys = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        string value = query.StartsWith('?') ? query[1..] : query;
        var pairs = new List<string>();
        foreach (string part in value.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = part.IndexOf('=');
            string key = index < 0 ? part : part[..index];
            string raw = index < 0 ? string.Empty : part[(index + 1)..];
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(raw);
            }
            catch (UriFormatException)
            {
                decoded = raw;
            }

            pairs.Add(IsSensitiveKey(key, extraKeys) ? key + "=" + Mask : key + "=" + decoded);
        }

        return Truncate(string.Join('&', pairs), maxChars);
    }

    public static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (maxChars <= 0 || value.Length <= maxChars)
        {
            return value;
        }

        return value[..maxChars] + "…(截断)";
    }

    private static void MaskNode(JsonNode node, IReadOnlyCollection<string>? extraKeys)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(pair => pair.Key).ToList())
                {
                    if (IsSensitiveKey(key, extraKeys))
                    {
                        obj[key] = Mask;
                    }
                    else if (obj[key] is JsonNode child)
                    {
                        MaskNode(child, extraKeys);
                    }
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    if (item is not null)
                    {
                        MaskNode(item, extraKeys);
                    }
                }

                break;
            case JsonValue value when value.TryGetValue(out string? text) && text is not null:
                string masked = BearerPattern.Replace(text, "Bearer " + Mask);
                if (value.Parent is not null && !string.Equals(masked, text, StringComparison.Ordinal))
                {
                    value.ReplaceWith(masked);
                }

                break;
        }
    }

    private static IEnumerable<string> EnumerateKeys(IReadOnlyCollection<string>? extraKeys)
    {
        foreach (string key in DefaultKeys)
        {
            yield return key;
        }

        foreach (string key in extraKeys ?? [])
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                yield return key.Trim();
            }
        }
    }
}
