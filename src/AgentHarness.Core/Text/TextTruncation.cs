namespace AgentHarness.Core.Text;

/// <summary>
/// UTF-16 安全截断：按字符数截断时避开代理对（emoji 等），
/// 否则会留下孤立代理字符，JSON 序列化或前端渲染时变成替换字符/整段丢失。
/// </summary>
public static class TextTruncation
{
    public static string Truncate(string value, int maxChars, string suffix = "")
    {
        if (string.IsNullOrEmpty(value) || maxChars <= 0 || value.Length <= maxChars)
        {
            return value;
        }

        int cut = Math.Min(maxChars, value.Length);
        if (cut < value.Length && char.IsHighSurrogate(value[cut - 1]) && char.IsLowSurrogate(value[cut]))
        {
            cut--;
        }

        return value[..cut] + suffix;
    }
}
