using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 结果投影阶段：把工具原始返回值格式化、按上限截断，并按「错误：」约定分类成败。
/// 放在执行阶段内层，所以每次重试都会重新投影；模型可见文本保持与历史版本一致。
/// 超长结果先落盘为独立文件（spill），模型只看到截断预览 + 引用标识。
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

        // 先尝试落盘：超过阈值才写文件，小结果保持原样，不改变旧行为。
        if (spill is not null && !isError && originalChars > spill.Options.ThresholdChars)
        {
            string? spillId = spill.Save(context.Call.Name, context.Call.CallId, text);
            if (spillId is not null)
            {
                context.SpillId = spillId;
                int previewChars = Math.Clamp(spill.Options.PreviewChars, 200, Math.Max(200, originalChars));
                string preview = Text.TextTruncation.Truncate(
                    text,
                    previewChars,
                    $"\n\n...[结果过长，已保存为 {spillId}（共 {originalChars} 字符）；" +
                    $"如需完整内容请调用 read_tool_result(id=\"{spillId}\") 分段读取]");
                text = preview + $"\n\nspillId: {spillId}";
                truncated = true;
            }
        }

        if (text.Length > context.Options.MaxResultChars)
        {
            // 截断不能切断 emoji 等代理对，否则 JSON 序列化会出现非法字符。
            text = Text.TextTruncation.Truncate(
                text,
                context.Options.MaxResultChars,
                $"\n\n...[结果被截断，原始长度 {originalChars} 字符；如需完整内容请缩小查询范围]");
            truncated = true;
        }

        // 工具层约定：可读错误用「错误：」文本返回而不是抛异常（文件/网络/技能等）。
        // 这里统一升级为错误结果，保证 SSE 卡片、模型上下文与日志的错误语义一致。
        context.ResultText = text;
        context.Status = isError ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
        context.ResultChars = originalChars;
        context.Truncated = truncated;
        return new FunctionResultContent(context.Call.CallId, context.Call.Name, text, isError);
    }
}
