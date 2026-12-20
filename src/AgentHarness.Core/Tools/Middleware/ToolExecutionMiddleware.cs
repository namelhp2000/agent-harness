using System.Diagnostics;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 执行阶段：负责 tool_start / tool_completed 事件、超时、重试与异常到错误码的映射。
/// 只有这里会真正驱动下游（投影 → 沙箱 → 工具函数），因此事件成对性只需在此保证一次。
/// </summary>
public sealed class ToolExecutionMiddleware : IToolMiddleware
{
    public string Name => "execution";

    public int Order => ToolMiddlewareOrder.Execution;

    public async Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        AITool? tool = context.Tool;
        if (tool is null)
        {
            return await next(context).ConfigureAwait(false);
        }

        ToolCallEmitter.EnsureStarted(context);

        // 连续不响应取消的工具已熔断：快速失败，避免继续堆积无法回收的后台线程。
        if (ToolAbandonmentGuard.IsTripped(tool.Name))
        {
            string tripped =
                $"错误：工具 '{tool.Name}' 连续多次未响应取消令牌，已临时熔断 60 秒；" +
                "请改用其他工具或稍后重试。";
            context.Activity?.SetTag("harness.tool.error", "abandoned_circuit_open");
            context.Logger.Warn("tool", tripped);
            return ToolCallEmitter.Complete(context, ToolCallStatus.Failed, tripped, attempts: 1, truncated: false);
        }

        int maxAttempts = tool.IsParallelSafe && !tool.RequiresApproval
            ? Math.Max(1, context.Options.MaxRetries + 1)
            : 1;

        // 反问工具本身要等待用户，不能套用普通工具的短超时（默认 120s）：
        // 否则用户思考超过 2 分钟就会被工具超时打断，运行继续、卡片却还挂着。
        TimeSpan executionTimeout = context.Options.Timeout;
        if (string.Equals(tool.Category, "elicitation", StringComparison.OrdinalIgnoreCase) &&
            context.RunOptions?.Elicitation is { IsActive: true } elicitation)
        {
            executionTimeout = TimeSpan.FromSeconds(Math.Clamp(elicitation.TimeoutSeconds, 5, 3600) + 30);
        }

        for (int attempt = 1; ; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(executionTimeout);
            // 终端与下游中间件只能拿到 context，令牌放在这里传递。
            context.CancellationToken = timeoutCts.Token;

            // 工具调用可能同步阻塞（脚本/插件/第三方 SDK 不响应取消令牌）：
            // 放到线程池上执行，超时由 WaitAsync 兜底，保证单次工具调用的墙钟上限可以被强制执行，
            // 否则一个不配合的工具会把会话 Gate 永久占住，运行预算与停止按钮都失效。
            Task<FunctionResultContent> downstream = Task.Run(() => next(context), CancellationToken.None);
            try
            {
                await downstream.WaitAsync(executionTimeout, cancellationToken).ConfigureAwait(false);
                string text = context.ResultText ?? string.Empty;
                context.Activity?.SetTag("harness.tool.attempts", attempt);
                if (ToolErrorCodes.IsFailure(context.Status))
                {
                    context.Activity?.SetStatus(ActivityStatusCode.Error, "tool error text");
                    context.Logger.Warn(
                        "tool",
                        $"工具 {tool.Name} 返回错误（{context.Elapsed.TotalMilliseconds:0}ms）：{ToolCallEmitter.Preview(text)}");
                }
                else
                {
                    context.Logger.Debug(
                        "tool",
                        $"工具 {tool.Name} 成功，耗时 {context.Elapsed.TotalMilliseconds:0}ms，输出 {context.ResultChars} 字符" +
                        (context.Truncated ? "（已截断）" : string.Empty));
                }

                ToolAbandonmentGuard.Succeeded(tool.Name);
                return ToolCallEmitter.Complete(
                    context,
                    context.Status,
                    text,
                    attempt,
                    context.Truncated);
            }
            catch (TimeoutException)
            {
                // 超时后不再等待也不再重试：放弃本次调用，避免与仍在运行的上一次调用并发写同一个 context。
                string message =
                    $"错误：工具 '{tool.Name}' 执行超时（{executionTimeout.TotalSeconds:0}s，工具未响应取消令牌，已放弃等待）。";
                context.Activity?.SetTag("harness.tool.error", "timeout");
                context.Logger.Warn("tool", message);
                ToolAbandonmentGuard.Abandon(tool.Name);
                _ = downstream.ContinueWith(
                    finished =>
                    {
                        _ = finished.Exception;
                        // 后台调用最终结束：减少活跃泄漏计数（熔断状态保留到冷却结束）。
                        ToolAbandonmentGuard.Release(tool.Name);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return ToolCallEmitter.Complete(context, ToolCallStatus.TimedOut, message, attempt, truncated: false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 区分“工具级超时”（本层 CTS 到期）与“下游取消”（MCP/HTTP/脚本自身超时）。
                // 后者若仍按工具级超时文案回报，会把 5s 的远端超时误写成 120s，误导排查。
                bool ownTimeout = timeoutCts.IsCancellationRequested;
                if (ownTimeout && attempt < maxAttempts)
                {
                    context.Logger.Warn("tool", $"工具 {tool.Name} 第 {attempt} 次执行超时，准备重试。");
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                string message = ownTimeout
                    ? $"错误：工具 '{tool.Name}' 执行超时（{executionTimeout.TotalSeconds:0}s）。"
                    : $"错误：工具 '{tool.Name}' 调用被下游取消或超时（已用 {context.Elapsed.TotalSeconds:0.0}s，" +
                      $"工具级超时 {executionTimeout.TotalSeconds:0}s 未到；通常是 MCP/HTTP/脚本自身超时或断流）。";
                context.Activity?.SetTag("harness.tool.error", ownTimeout ? "timeout" : "downstream-cancelled");
                context.Logger.Warn("tool", message);
                return ToolCallEmitter.Complete(context, ToolCallStatus.TimedOut, message, attempt, truncated: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方取消（客户端断开/停机）必须向上传播，不能伪装成工具错误继续对话。
                // 同时取消本次尝试的令牌，让配合取消的下游尽快退出（已经放弃等待的阻塞调用无法被中断）。
                timeoutCts.Cancel();
                throw;
            }
            catch (Exception ex)
            {
                Exception actual = ex is System.Reflection.TargetInvocationException { InnerException: not null } tie
                    ? tie.InnerException!
                    : ex;
                if (attempt < maxAttempts && IsRetryable(actual))
                {
                    context.Logger.Warn(
                        "tool",
                        $"工具 {tool.Name} 第 {attempt} 次执行失败（{actual.GetType().Name}），准备重试：{actual.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // 参数缺失/类型不匹配由 AIFunctionFactory 抛 ArgumentException：这类错误模型可以自行修正，
                // 单独归类为 InvalidArguments，避免和工具内部异常混在一起。
                bool invalidArgs = actual is ArgumentException or JsonException;
                ToolCallStatus status = invalidArgs ? ToolCallStatus.InvalidArguments : ToolCallStatus.Failed;
                string message = invalidArgs
                    ? $"错误：工具 '{tool.Name}' 参数校验失败：{actual.Message} 请按工具 schema 修正参数后重试。"
                    : $"错误：工具 '{tool.Name}' 执行失败（{actual.GetType().Name}）：{actual.Message}";

                if (invalidArgs)
                {
                    context.Activity?.SetTag("harness.tool.error", "invalid_arguments");
                }
                else
                {
                    context.Activity?.SetTag("harness.tool.error", actual.GetType().Name);
                }

                context.Logger.Warn("tool", message, actual);
                return ToolCallEmitter.Complete(context, status, message, attempt, truncated: false);
            }
        }
    }

    private static bool IsRetryable(Exception exception)
        => exception is TimeoutException or IOException or HttpRequestException;
}
