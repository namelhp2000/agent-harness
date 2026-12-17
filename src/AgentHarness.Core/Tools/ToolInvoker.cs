using System.Diagnostics;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Providers;

namespace AgentHarness.Core.Tools;

public sealed class ToolInvokerOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);

    public int MaxResultChars { get; set; } = 32000;

    /// <summary>只读且并行安全工具的最大重试次数；有副作用工具不会自动重试。</summary>
    public int MaxRetries { get; set; }

    public IToolApprovalPolicy? ApprovalPolicy { get; set; }
}

/// <summary>
/// 工具执行器：负责工具查找、参数校验、审批、超时、异常捕获与结果截断。
/// 这是 harness 的“工具运行时”，所有工具调用都必须经过它，保证安全边界统一。
/// </summary>
public sealed class ToolInvoker
{
    private readonly IHarnessLogger _logger;
    private readonly ToolInvokerOptions _options;

    public ToolInvoker(IHarnessLogger? logger = null, ToolInvokerOptions? options = null)
    {
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._options = options ?? new ToolInvokerOptions();
    }

    public async Task<FunctionResultContent> InvokeAsync(
        FunctionCallContent call,
        IReadOnlyList<AITool> tools,
        AgentSession session,
        IAgentEventSink sink,
        IToolApprovalPolicy? policyOverride = null,
        CancellationToken cancellationToken = default)
    {
        using Activity? activity = HarnessDiagnostics.Source.StartActivity("tool.call");
        activity?.SetTag("gen_ai.tool.name", call.Name);
        activity?.SetTag("gen_ai.tool.call_id", call.CallId);

        AITool? tool = tools.FirstOrDefault(t => string.Equals(t.Name, call.Name, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "unknown tool");
            string available = string.Join(", ", tools.Select(t => t.Name).Take(40));
            return new FunctionResultContent(
                call.CallId,
                call.Name,
                $"错误：不存在名为 '{call.Name}' 的工具。可用工具：{available}",
                isError: true);
        }

        if (tool is not AIFunction function)
        {
            return new FunctionResultContent(call.CallId, call.Name, $"错误：工具 '{call.Name}' 不支持直接调用。", isError: true);
        }

        var arguments = new AIFunctionArguments();
        foreach (KeyValuePair<string, JsonElement> pair in call.ParseArguments())
        {
            arguments[pair.Key] = pair.Value;
        }

        arguments.Raw = call.Arguments;

        // 1. 受限模式（plan / readonly）：运行时拒绝有副作用的工具，避免模型绕过模式约束。
        if (tool.RequiresApproval && AgentModeProvider.IsRestrictedMode(session))
        {
            string mode = AgentModeProvider.GetMode(session);
            string message = mode == AgentModeProvider.PlanMode
                ? $"错误：当前处于 plan 模式，工具 '{tool.Name}' 会被运行时拒绝。请先完成计划，并取得用户同意后调用 set_agent_mode 切换到 execute。"
                : $"错误：当前处于只读模式（readonly），工具 '{tool.Name}' 会被运行时拒绝。如确需修改，请让用户显式切换到 execute。";
            sink.Emit(new ToolCallStartedEvent(call.CallId, tool.Name, call.RawArguments));
            sink.Emit(new ToolCallCompletedEvent(call.CallId, tool.Name, true, message, TimeSpan.Zero) { ResultText = message });
            return new FunctionResultContent(call.CallId, call.Name, message, isError: true);
        }

        // 2. 审批（写操作 / 命令执行 / 技能脚本默认需要）
        if (tool.RequiresApproval)
        {
            IToolApprovalPolicy policy = policyOverride
                ?? session.GetService<IToolApprovalPolicy>()
                ?? this._options.ApprovalPolicy
                ?? PolicyToolApprovalPolicy.DenyAllTools;

            sink.Emit(new ApprovalRequestedEvent(call.CallId, tool.Name, call.RawArguments));
            ToolApprovalDecision decision;
            try
            {
                decision = await policy
                    .EvaluateAsync(new ToolApprovalRequest(call.CallId, tool, arguments, call.RawArguments, session), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                decision = ToolApprovalDecision.Deny;
                this._logger.Warn("tool", $"审批策略异常，按拒绝处理：{ex.Message}");
            }

            sink.Emit(new ApprovalDecidedEvent(tool.Name, decision == ToolApprovalDecision.Approve));
            activity?.SetTag("harness.approval.decision", decision.ToString());
            if (decision != ToolApprovalDecision.Approve)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "approval denied");
                this._logger.Info("tool", $"工具 {tool.Name} 被审批策略拒绝");
                return new FunctionResultContent(
                    call.CallId,
                    call.Name,
                    "错误：该工具调用需要用户审批，但被拒绝。请不要重复尝试，改为向用户说明需要授权或选择只读方案。",
                    isError: true);
            }
        }

        // 3. 执行（带超时；只读工具可按配置重试）
        sink.Emit(new ToolCallStartedEvent(call.CallId, tool.Name, call.RawArguments));
        long start = Stopwatch.GetTimestamp();
        int maxAttempts = tool.IsParallelSafe && !tool.RequiresApproval
            ? Math.Max(1, this._options.MaxRetries + 1)
            : 1;

        for (int attempt = 1; ; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(this._options.Timeout);

            try
            {
                object? raw = await function.InvokeAsync(arguments, timeoutCts.Token).ConfigureAwait(false);
                object? unwrapped = await UnwrapAsync(raw).ConfigureAwait(false);
                string text = Format(unwrapped);

                bool truncated = false;
                if (text.Length > this._options.MaxResultChars)
                {
                    text = text[..this._options.MaxResultChars] +
                           $"\n\n...[结果被截断，原始长度 {text.Length} 字符；如需完整内容请缩小查询范围]";
                    truncated = true;
                }

                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                activity?.SetTag("harness.tool.result_chars", text.Length);
                activity?.SetTag("harness.tool.attempts", attempt);
                sink.Emit(new ToolCallCompletedEvent(call.CallId, tool.Name, false, Preview(text), elapsed) { ResultText = text });
                this._logger.Debug("tool", $"工具 {tool.Name} 成功，耗时 {elapsed.TotalMilliseconds:0}ms，输出 {text.Length} 字符{(truncated ? "（已截断）" : string.Empty)}");
                return new FunctionResultContent(call.CallId, call.Name, text);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    this._logger.Warn("tool", $"工具 {tool.Name} 第 {attempt} 次执行超时，准备重试。");
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                string message = $"错误：工具 '{tool.Name}' 执行超时（{this._options.Timeout.TotalSeconds:0}s）。";
                activity?.SetTag("harness.tool.attempts", attempt);
                activity?.SetStatus(ActivityStatusCode.Error, "timeout");
                sink.Emit(new ToolCallCompletedEvent(call.CallId, tool.Name, true, message, elapsed) { ResultText = message });
                return new FunctionResultContent(call.CallId, call.Name, message, isError: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方取消（客户端断开/停机）必须向上传播，不能伪装成工具错误继续对话。
                throw;
            }
            catch (Exception ex)
            {
                Exception actual = ex is System.Reflection.TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;
                if (attempt < maxAttempts && IsRetryable(actual))
                {
                    this._logger.Warn("tool", $"工具 {tool.Name} 第 {attempt} 次执行失败（{actual.GetType().Name}），准备重试：{actual.Message}");
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                string message = $"错误：工具 '{tool.Name}' 执行失败（{actual.GetType().Name}）：{actual.Message}";
                activity?.SetTag("harness.tool.attempts", attempt);
                activity?.SetTag("harness.tool.error", actual.GetType().Name);
                activity?.SetStatus(ActivityStatusCode.Error, actual.Message);
                sink.Emit(new ToolCallCompletedEvent(call.CallId, tool.Name, true, message, elapsed) { ResultText = message });
                this._logger.Warn("tool", message, actual);
                return new FunctionResultContent(call.CallId, call.Name, message, isError: true);
            }
        }
    }

    private static bool IsRetryable(Exception exception)
        => exception is TimeoutException or IOException or HttpRequestException;

    private static async Task<object?> UnwrapAsync(object? result)
    {
        switch (result)
        {
            case null:
                return null;
            case Task task:
                await task.ConfigureAwait(false);
                return task.GetType().GetProperty("Result")?.GetValue(task);
            case ValueTask valueTask:
                await valueTask.ConfigureAwait(false);
                return null;
            default:
                return result;
        }
    }

    private static string Format(object? value)
    {
        return value switch
        {
            null => "(工具执行成功，无返回内容)",
            string text => text,
            JsonElement element => element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText(),
            _ => JsonSerializer.Serialize(value, AgentJson.Indented),
        };
    }

    private static string Preview(string text)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= 160 ? singleLine : singleLine[..160] + "…";
    }
}
