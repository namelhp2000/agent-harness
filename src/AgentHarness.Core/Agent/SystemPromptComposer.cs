using System.Security.Cryptography;
using System.Text;

namespace AgentHarness.Core.Agent;

/// <summary>系统提示组装结果：Text 为最终指令，PrefixHash 只覆盖稳定前缀。</summary>
public sealed record SystemPromptComposition(
    string Text,
    string PrefixHash,
    int StableChars,
    int DynamicChars,
    IReadOnlyList<string> DynamicSections);

/// <summary>
/// 系统提示组装器：稳定区（基础指令 + 项目规则）固定在最前面，动态上下文统一后置。
/// 这样每轮变化的内容不会破坏前缀，provider 支持缓存标记时可复用前缀。
/// </summary>
public static class SystemPromptComposer
{
    /// <summary>动态区标记：便于排查与提示工程，不参与前缀哈希。</summary>
    public const string DynamicMarker = "<!-- harness:dynamic-context -->";

    public static SystemPromptComposition Compose(
        IEnumerable<string> stableSections,
        IEnumerable<(string Name, string Text)> dynamicSections,
        bool enabled = true)
    {
        var stable = stableSections
            .Where(section => !string.IsNullOrWhiteSpace(section))
            .Select(section => section.Trim())
            .ToList();
        var dynamic = dynamicSections
            .Where(section => !string.IsNullOrWhiteSpace(section.Text))
            .Select(section => (section.Name, Text: section.Text.Trim()))
            .ToList();

        string head = string.Join("\n\n", stable);
        if (!enabled)
        {
            string legacy = string.Join("\n\n", stable.Concat(dynamic.Select(section => section.Text)));
            return new SystemPromptComposition(legacy, Hash(legacy), legacy.Length, 0, []);
        }

        var builder = new StringBuilder(head);
        int dynamicChars = 0;
        var names = new List<string>();
        if (dynamic.Count > 0)
        {
            if (builder.Length > 0)
            {
                builder.Append("\n\n");
            }

            builder.Append(DynamicMarker)
                .Append("\n## 动态上下文（每轮可能变化；稳定前缀保持不变）\n");
            foreach ((string name, string text) in dynamic)
            {
                builder.Append("\n### ").Append(name).Append('\n').Append(text).Append('\n');
                dynamicChars += text.Length;
                names.Add(name);
            }
        }

        return new SystemPromptComposition(
            builder.ToString(),
            Hash(head),
            head.Length,
            dynamicChars,
            names);
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..12];
}
