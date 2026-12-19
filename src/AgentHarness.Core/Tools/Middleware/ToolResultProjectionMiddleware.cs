using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 结果投影阶段：把工具原始返回值格式化、按上限截断，并按「错误：」约定分类成败。
/// 放在执行阶段内层，所以每次重试都会重新投影；模型可见文本保持与历史版本一致。
/// </summary>
public sealed class ToolResultProjectionMiddleware : IToolMiddleware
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
        bool truncated = false;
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
        bool isError = ToolResultText.IsError(text);
        context.ResultText = text;
        context.Status = isError ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
        context.ResultChars = originalChars;
        context.Truncated = truncated;
        return new FunctionResultContent(context.Call.CallId, context.Call.Name, text, isError);
    }
}
