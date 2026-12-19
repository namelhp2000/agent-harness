namespace AgentHarness.Core.Agent;

/// <summary>
/// 模型侧上下文超限的识别器：只在模型调用抛异常时使用。
/// 各 Provider 的报错文案不统一，这里按稳定的错误码/关键词识别，无法识别时保持原异常向上抛出，
/// 避免把限流、鉴权等其它 4xx 误判为「可以压缩后重试」。
/// </summary>
public static class ContextOverflowDetector
{
    private static readonly string[] Markers =
    [
        "context_length_exceeded",
        "maximum context length",
        "context length exceeded",
        "context window",
        "too many tokens",
        "maximum number of tokens",
        "prompt is too long",
        "input is too long",
        "reduce the length",
        "上下文长度",
        "上下文超限",
        "超出最大",
        "输入过长",
        "token 数量",
    ];

    public static bool IsContextOverflow(Exception? exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            string message = current.Message;
            foreach (string marker in Markers)
            {
                if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
