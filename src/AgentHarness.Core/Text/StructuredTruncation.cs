using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentHarness.Core.Text;

/// <summary>结构化截断结果：保留长度、条目数与原因，用于日志、事件与前端展示。</summary>
public sealed record StructuredTruncationResult(
    string Text,
    bool Truncated,
    int OriginalChars,
    int KeptChars,
    int KeptItems,
    int DroppedItems,
    string Reason,
    bool IsJson);

/// <summary>
/// 结构化截断：优先按 JSON 结构保留完整条目（URL/标题优先，snippet 按字段截断），
/// 解析失败时回退到 UTF-16 安全截断。所有结果都带元数据（原长度/保留长度/原因/spillId）。
/// </summary>
public static class StructuredTruncation
{
    /// <summary>单个 snippet 字段默认保留字符数。</summary>
    public const int DefaultSnippetChars = 200;

    /// <summary>标题字段保留上限：足够识别，又不会挤占其它条目。</summary>
    public const int TitleChars = 300;

    /// <summary>URL 保留上限：几乎不截断，避免链接不可用。</summary>
    public const int UrlChars = 1000;

    /// <summary>为截断元数据预留的字符预算。</summary>
    private const int MetadataReserve = 320;

    public static StructuredTruncationResult Truncate(
        string text,
        int maxChars,
        string reason = "result_limit",
        string? spillId = null,
        int snippetChars = DefaultSnippetChars)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new StructuredTruncationResult(text, false, 0, 0, 0, 0, reason, false);
        }

        if (maxChars <= 0 || text.Length <= maxChars)
        {
            return new StructuredTruncationResult(text, false, text.Length, text.Length, 0, 0, reason, false);
        }

        // 技能脚本结果通常包裹为 exit_code/stdout/stderr；先定位 JSON 正文再按结构截断。
        if (TryTruncateSkillEnvelope(text, maxChars, reason, spillId, snippetChars, out StructuredTruncationResult envelope))
        {
            return envelope;
        }

        if (TryTruncateJson(text, maxChars, reason, spillId, snippetChars, out StructuredTruncationResult json))
        {
            return json;
        }

        int budget = Math.Max(1, maxChars);
        string cut = TextTruncation.Truncate(text, budget, string.Empty);
        string marker = BuildTextMarker(text.Length, cut.Length, reason, spillId);
        return new StructuredTruncationResult(
            cut + marker,
            true,
            text.Length,
            cut.Length,
            0,
            0,
            reason,
            false);
    }

    /// <summary>把已有结果压缩成 500 字左右的预览（压缩策略使用），尽量保持 JSON 可解析。</summary>
    public static string CompactPreview(string text, int maxChars = 700, string reason = "compaction")
        => Truncate(text, maxChars, reason).Text;

    /// <summary>
    /// 技能脚本结果信封：exit_code=0 / --- stdout --- / JSON / --- stderr ---。
    /// 定位 stdout 的 JSON 正文并按结构截断，再原样拼回信封，保证外层诊断信息不丢失。
    /// </summary>
    private static bool TryTruncateSkillEnvelope(
        string text,
        int maxChars,
        string reason,
        string? spillId,
        int snippetChars,
        out StructuredTruncationResult result)
    {
        result = default!;
        Match match = SkillEnvelopePattern.Match(text);
        if (!match.Success)
        {
            return false;
        }

        string stdout = match.Groups["out"].Value;
        string trimmed = stdout.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return false;
        }

        int stdoutIndex = match.Groups["out"].Index;
        string prefix = text[..stdoutIndex];
        string suffix = text[(stdoutIndex + stdout.Length)..];
        int innerBudget = maxChars - prefix.Length - suffix.Length;
        if (innerBudget < 300)
        {
            return false;
        }

        StructuredTruncationResult inner = Truncate(stdout, innerBudget, reason, spillId, snippetChars);
        if (!inner.Truncated)
        {
            return false;
        }

        result = new StructuredTruncationResult(
            prefix + inner.Text + suffix,
            true,
            text.Length,
            prefix.Length + inner.KeptChars + suffix.Length,
            inner.KeptItems,
            inner.DroppedItems,
            reason,
            true);
        return true;
    }

    private static readonly Regex SkillEnvelopePattern = new(
        @"^exit_code=(?<code>-?\d+)\r?\n--- stdout ---\r?\n(?<out>[\s\S]*?)\r?\n--- stderr ---\r?\n(?<err>[\s\S]*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool TryTruncateJson(
        string text,
        int maxChars,
        string reason,
        string? spillId,
        int snippetChars,
        out StructuredTruncationResult result)
    {
        result = default!;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is JsonObject root && root["results"] is JsonArray results)
        {
            return TryTruncateSearchPayload(root, results, text, maxChars, reason, spillId, snippetChars, out result);
        }

        if (node is JsonArray array && array.Count > 0 && array.All(item => item is JsonObject))
        {
            return TryTruncateArray(array, text, maxChars, reason, spillId, snippetChars, out result);
        }

        return false;
    }

    /// <summary>
    /// web-search 契约（{query,count,elapsed_ms,sources,results[]}）：
    /// 保留顶层标量字段，results 按完整条目保留；单个条目的 snippet 先截断，再按预算丢弃尾部条目。
    /// </summary>
    private static bool TryTruncateSearchPayload(
        JsonObject root,
        JsonArray results,
        string text,
        int maxChars,
        string reason,
        string? spillId,
        int snippetChars,
        out StructuredTruncationResult result)
    {
        string? inheritedSpill = ReadSpillId(root["truncation"]);
        int budget = Math.Max(200, maxChars - MetadataReserve);

        // 优先保证「条目数」：先尝试完整 snippet，放不下就逐步收缩每个 snippet，
        // 最后才丢弃尾部条目。避免 5 条结果只剩 1 条完整摘要。
        List<JsonObject> kept = [];
        int keptChars = 0;
        int chosenSnippetChars = snippetChars;
        foreach (int candidate in new[] { snippetChars, 160, 120, 80, 50, 30, 20 })
        {
            (kept, keptChars) = BuildItems(results, candidate, budget);
            chosenSnippetChars = candidate;
            if (kept.Count == results.Count && keptChars <= budget)
            {
                break;
            }
        }

        if (kept.Count == 0 && results.Count > 0 && results[0] is JsonObject first)
        {
            // 单条就超预算：仍然保留一条（字段已按上限收缩），避免“什么都没返回”。
            kept.Add(CompactItem(first, 20));
        }

        var output = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> property in root)
        {
            if (property.Key is "results" or "truncation")
            {
                continue;
            }

            output[property.Key] = property.Value?.DeepClone();
        }

        var trimmed = new JsonArray();
        foreach (JsonObject item in kept)
        {
            trimmed.Add(item);
        }

        output["results"] = trimmed;
        output["count"] = kept.Count;
        output["truncation"] = BuildTruncationNode(
            text.Length,
            keptChars,
            kept.Count,
            Math.Max(0, results.Count - kept.Count),
            reason,
            spillId ?? inheritedSpill,
            chosenSnippetChars);

        string serialized = output.ToJsonString(JsonOptions);
        if (serialized.Length > maxChars && trimmed.Count > 1)
        {
            // 元数据/转义导致略超预算：保守地再丢一条末尾结果。
            trimmed.RemoveAt(trimmed.Count - 1);
            output["results"] = trimmed;
            output["count"] = trimmed.Count;
            output["truncation"] = BuildTruncationNode(
                text.Length,
                Math.Max(0, keptChars - 400),
                trimmed.Count,
                Math.Max(0, results.Count - trimmed.Count),
                reason,
                spillId ?? inheritedSpill,
                chosenSnippetChars);
            serialized = output.ToJsonString(JsonOptions);
        }

        result = new StructuredTruncationResult(
            serialized,
            true,
            text.Length,
            serialized.Length,
            trimmed.Count,
            Math.Max(0, results.Count - trimmed.Count),
            reason,
            true);
        return true;
    }

    /// <summary>按给定 snippet 预算构建完整条目；超预算时从尾部丢弃。</summary>
    private static (List<JsonObject> Items, int Chars) BuildItems(JsonArray results, int snippetChars, int budget)
    {
        var kept = new List<JsonObject>();
        int total = 0;
        foreach (JsonNode? item in results)
        {
            if (item is not JsonObject source)
            {
                continue;
            }

            JsonObject compact = CompactItem(source, snippetChars);
            int size = compact.ToJsonString(JsonOptions).Length + 2;
            if (kept.Count > 0 && total + size > budget)
            {
                break;
            }

            kept.Add(compact);
            total += size;
        }

        return (kept, total);
    }

    private static bool TryTruncateArray(
        JsonArray array,
        string text,
        int maxChars,
        string reason,
        string? spillId,
        int snippetChars,
        out StructuredTruncationResult result)
    {
        var kept = new JsonArray();
        int budget = Math.Max(200, maxChars - MetadataReserve);
        int keptChars = 0;
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject source)
            {
                continue;
            }

            JsonObject compact = CompactItem(source, snippetChars);
            int size = compact.ToJsonString(JsonOptions).Length + 2;
            if (kept.Count > 0 && keptChars + size > budget)
            {
                break;
            }

            kept.Add(compact);
            keptChars += size;
        }

        if (kept.Count == 0)
        {
            result = default!;
            return false;
        }

        var output = new JsonObject
        {
            ["items"] = kept,
            ["count"] = kept.Count,
            ["truncation"] = BuildTruncationNode(
                text.Length,
                keptChars,
                kept.Count,
                Math.Max(0, array.Count - kept.Count),
                reason,
                spillId),
        };

        string serialized = output.ToJsonString(JsonOptions);
        result = new StructuredTruncationResult(
            serialized,
            true,
            text.Length,
            serialized.Length,
            kept.Count,
            Math.Max(0, array.Count - kept.Count),
            reason,
            true);
        return true;
    }

    /// <summary>条目压缩：URL 与标题优先保留，snippet 按字段截断，其余标量原样。</summary>
    private static JsonObject CompactItem(JsonObject source, int snippetChars)
    {
        var item = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> property in source)
        {
            switch (property.Key)
            {
                case "snippet":
                case "description":
                case "summary":
                case "content":
                {
                    string value = AsString(property.Value);
                    string cut = TextTruncation.Truncate(value, Math.Max(20, snippetChars), "…");
                    item[property.Key] = cut;
                    if (cut.Length < value.Length)
                    {
                        item[property.Key + "Truncated"] = true;
                    }

                    break;
                }

                case "title":
                {
                    item[property.Key] = TextTruncation.Truncate(AsString(property.Value), TitleChars, "…");
                    break;
                }

                case "url":
                case "link":
                case "href":
                {
                    item[property.Key] = TextTruncation.Truncate(AsString(property.Value), UrlChars, string.Empty);
                    break;
                }

                default:
                    item[property.Key] = property.Value?.DeepClone();
                    break;
            }
        }

        return item;
    }

    private static JsonObject BuildTruncationNode(
        int originalChars,
        int keptChars,
        int keptItems,
        int droppedItems,
        string reason,
        string? spillId,
        int? snippetChars = null)
    {
        var node = new JsonObject
        {
            ["originalChars"] = originalChars,
            ["keptChars"] = keptChars,
            ["keptItems"] = keptItems,
            ["droppedItems"] = droppedItems,
            ["reason"] = reason,
        };

        if (snippetChars is int value)
        {
            node["snippetChars"] = value;
        }

        if (!string.IsNullOrWhiteSpace(spillId))
        {
            node["spillId"] = spillId;
            node["recoverable"] = true;
            node["readWith"] = "read_tool_result";
        }

        return node;
    }

    private static string? ReadSpillId(JsonNode? truncation)
        => truncation is JsonObject node
            ? AsString(node["spillId"])
            : null;

    private static string AsString(JsonNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        return node is JsonValue value && value.TryGetValue(out string? text)
            ? text ?? string.Empty
            : node.ToJsonString();
    }

    private static string BuildTextMarker(int originalChars, int keptChars, string reason, string? spillId)
    {
        var builder = new StringBuilder();
        builder.Append("\n\n[结果被截断：原始 ")
            .Append(originalChars)
            .Append(" 字符，保留 ")
            .Append(keptChars)
            .Append(" 字符，原因 ")
            .Append(reason);
        if (reason == "compaction")
        {
            builder.Append("（工具结果已压缩）");
        }
        if (!string.IsNullOrWhiteSpace(spillId))
        {
            builder.Append("；完整内容已落盘 spillId=")
                .Append(spillId)
                .Append("，可用 read_tool_result 读取");
        }

        builder.Append(']');
        return builder.ToString();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
