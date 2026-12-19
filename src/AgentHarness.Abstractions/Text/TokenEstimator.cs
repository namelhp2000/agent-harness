namespace AgentHarness.Abstractions.Text;

/// <summary>
/// 统一的 token 粗估器：压缩阈值、运行中预算与可观测性共用一套算法，
/// 避免同一段历史在不同调用点算出不同规模。
/// 经验值：ASCII 约 4 字符/token，CJK / 假名 / 全角约 1.5 字符/token。
/// </summary>
public static class TokenEstimator
{
    public const double AsciiCharsPerToken = 4.0;

    public const double WideCharsPerToken = 1.5;

    /// <summary>单条消息的协议开销（角色、分隔符、tool_call_id 等）。</summary>
    public const int MessageOverheadTokens = 4;

    /// <summary>估算文本 token；空文本返回 0。</summary>
    public static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int ascii = 0;
        int wide = 0;
        foreach (char c in text)
        {
            if (c < 0x80)
            {
                ascii++;
            }
            else
            {
                // 非 ASCII 统一按宽字符处理：CJK、假名、全角标点与 emoji 代理对都更接近 1.5 字符/token。
                wide++;
            }
        }

        double tokens = (ascii / AsciiCharsPerToken) + (wide / WideCharsPerToken);
        return Math.Max(1, (int)Math.Ceiling(tokens));
    }
}
