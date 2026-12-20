namespace AgentHarness.Core.Tools;

/// <summary>
/// 工具输出预算：统一「工具捕获上限」与「模型可见上限」的关系。
/// spill 启用时，工具捕获上限必须高于 spill 阈值，否则结果会在进入投影前被裸切，
/// 既无法落盘也无法结构化截断（本轮 web-search/http_get 问题的根因）。
/// </summary>
public static class ToolOutputBudget
{
    /// <summary>
    /// 单次工具调用允许捕获的硬上限（防止内存放大）。
    /// 24M 字符可覆盖 20MB 级文本输出（ASCII 20MB ≈ 20M 字符），
    /// 超过仍会被裸切；峰值内存由捕获上限 + 落盘字节数共同决定，测试见 docs/agent-unverified-closure.md。
    /// </summary>
    public const int HardCaptureChars = 24_000_000;

    /// <summary>spill 启用时的全量捕获建议值：足够覆盖常见脚本/命令输出，又不会失控。</summary>
    public const int FullCaptureChars = 200_000;

    /// <summary>
    /// spill 启用时把捕获上限抬到「全量捕获」档位；关闭时保持原配置。
    /// 用于 shell / 技能脚本这类“上游本来就有输出上限”的工具。
    /// </summary>
    public static int FullCapture(int configured, ToolResultSpillOptions spill)
        => spill.Enabled
            ? Math.Clamp(Math.Max(configured, FullCaptureChars), 1000, HardCaptureChars)
            : Math.Clamp(configured <= 0 ? 1000 : configured, 1000, HardCaptureChars);

    /// <summary>
    /// 计算工具层捕获上限：默认不低于 spill 阈值 + 预览预算，最高不超过硬上限。
    /// </summary>
    public static int CaptureChars(int configured, ToolResultSpillOptions spill)
    {
        int configuredValue = configured > 0 ? configured : 0;
        int floor = spill.Enabled
            ? spill.ThresholdChars + Math.Max(4000, spill.PreviewChars)
            : configuredValue;
        int value = Math.Max(configuredValue, floor);
        return Math.Clamp(value <= 0 ? 1000 : value, 1000, HardCaptureChars);
    }

    /// <summary>
    /// 工具参数（如 http_get 的 max_chars）允许收缩到的最小值：
    /// spill 启用时不允许低于阈值的下限，避免“模型要 8000，结果永远进不了 spill”。
    /// </summary>
    public static int RequestFloor(ToolResultSpillOptions spill)
        => spill.Enabled
            ? Math.Min(HardCaptureChars, spill.ThresholdChars + Math.Max(2000, spill.PreviewChars))
            : 0;
}
