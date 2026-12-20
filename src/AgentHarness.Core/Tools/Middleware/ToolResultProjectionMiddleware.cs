using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Text;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 结果投影阶段：把工具原始返回值格式化、按上限截断，并按「错误：」约定分类成败。
/// 放在执行阶段内层，所以每次重试都会重新投影；模型可见文本保持与历史版本一致。
/// 超长结果先落盘为独立文件（spill），模型只看到结构化预览 + 引用标识：
/// - JSON（web-search 等）：保留完整条目，URL/标题优先，snippet 按字段截断；
/// - 非 JSON：UTF-16 安全截断，并标注原长度/保留长度/原因/spillId。
/// </summary>
public sealed class ToolResultProjectionMiddleware(ToolResultSpillStore? spill = null) : IToolMiddleware
{
    public string Name => "projection";

    public int Order => ToolMiddlewareOrder.Projection;

    public async Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        await next(context).ConfigureAwait(false);

        string text = ToolResultFormatter.Format(context.RawOutput);
        int originalChars = text.Length;
        bool isError = ToolResultText.IsError(text);
        bool truncated = false;
        int keptChars = originalChars;

        // 先尝试落盘：超过阈值才写文件，小结果保持原样，不改变旧行为。
        // read_tool_result 自身的结果不再落盘：否则“读 spill”会生成新的 spill，形成套娃与无谓磁盘写入。
        bool isSpillRead = string.Equals(
            context.Call.Name,
            ToolResultSpillStore.ReadToolName,
            StringComparison.OrdinalIgnoreCase);
        if (spill is not null && !isError && !isSpillRead && originalChars > spill.Options.ThresholdChars)
        {
            string? spillId = spill.Save(context.Call.Name, context.Call.CallId, text);
            if (spillId is not null)
            {
                context.SpillId = spillId;
                context.TruncationReason = "spill";
                int budget = Math.Clamp(
                    spill.Options.PreviewChars,
                    400,
                    Math.Max(400, context.Options.MaxResultChars));
                StructuredTruncationResult preview = StructuredTruncation.Truncate(
                    text,
                    budget,
                    "spill",
                    spillId);
                text = preview.Text;
                keptChars = preview.KeptChars;
                truncated = true;
                context.Logger.Debug(
                    "tool",
                    $"工具 {context.Call.Name} 结果 {originalChars} 字符超过 spill 阈值 " +
                    $"{spill.Options.ThresholdChars}，已落盘 {spillId}，预览保留 {keptChars} 字符（json={preview.IsJson}）。");
            }
            else
            {
                context.Logger.Warn(
                    "tool",
                    $"工具 {context.Call.Name} 结果 {originalChars} 字符超过 spill 阈值，但落盘失败（目录/总量/权限），回退为内存截断。");
            }
        }

        if (text.Length > context.Options.MaxResultChars)
        {
            string reason = context.SpillId is null ? "result_limit" : "spill";
            StructuredTruncationResult limited = StructuredTruncation.Truncate(
                text,
                context.Options.MaxResultChars,
                reason,
                context.SpillId);
            text = limited.Text;
            keptChars = limited.KeptChars;
            truncated = true;
            context.TruncationReason ??= "result_limit";
        }

        // 工具层约定：可读错误用「错误：」文本返回而不是抛异常（文件/网络/技能等）。
        // 这里统一升级为错误结果，保证 SSE 卡片、模型上下文与日志的错误语义一致。
        context.ResultText = text;
        context.Status = isError ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
        context.ResultChars = originalChars;
        context.KeptChars = keptChars;
        context.Truncated = truncated;
        return new FunctionResultContent(context.Call.CallId, context.Call.Name, text, isError);
    }
}
