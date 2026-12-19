using System.Diagnostics;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Providers;

namespace AgentHarness.Core.Tools;

public sealed class ToolInvokerOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);

    public int MaxResultChars { get; set; } = 32000;

    /// <summary>只读且并行安全工具的最大重试次数；有副作用工具不会自动重试。</summary>
    public int MaxRetries { get; set; }

    public IToolApprovalPolicy? ApprovalPolicy { get; set; }

    /// <summary>工具前后 hook（默认关闭，由宿主按配置装配）。</summary>
    public HookRunner? Hooks { get; set; }

    /// <summary>文件快照跟踪器（未通过会话服务注入时的兜底）。</summary>
    public IFileChangeTracker? FileChangeTracker { get; set; }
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
        CancellationToken cancellationToken = default,
        AgentRunOptions? runOptions = null)
    {
        using Activity? activity = HarnessDiagnostics.Source.StartActivity("tool.call");
        activity?.SetTag("gen_ai.tool.name", call.Name);
        activity?.SetTag("gen_ai.tool.call_id", call.CallId);
        long start = Stopwatch.GetTimestamp();

        AITool? tool = tools.FirstOrDefault(t => string.Equals(t.Name, call.Name, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            string available = string.Join(", ", tools.Select(t => t.Name).Take(40));
            // 空工具名通常来自模型/网关的流式分片丢失 function.name：必须拒绝执行并给出可操作诊断，
            // 而不是当成普通未知工具静默失败（否则模型只会看到 ''，不知道如何纠正）。
            string message = string.IsNullOrWhiteSpace(call.Name)
                ? $"错误：模型返回的工具调用缺少工具名（call_id={call.CallId}），本次调用已拒绝执行。" +
                  $"请检查模型/网关的流式 tool_calls 分片是否丢失 function.name，并改用有效工具名重试。" +
                  $"可用工具：{available}"
                : $"错误：不存在名为 '{call.Name}' 的工具，本次调用已拒绝执行。可用工具：{available}。" +
                  "请改用上述有效工具名重试，不要重复调用未知工具。";
            this._logger.Warn("tool", $"拒绝工具调用（call_id={call.CallId}，name='{call.Name}'）：工具名缺失或未知。");
            // 模型可能凭空生成工具名：仍要出工具卡片，避免用户只看到模型自说自话。
            return this.Reject(call, sink, activity, ToolCallStatus.UnknownTool, message, start);
        }

        if (tool is not AIFunction function)
        {
            string message = $"错误：工具 '{call.Name}' 不支持直接调用。";
            return this.Reject(call, sink, activity, ToolCallStatus.NotInvokable, message, start);
        }

        var arguments = new AIFunctionArguments();
        foreach (KeyValuePair<string, JsonElement> pair in call.ParseArguments())
        {
            arguments[pair.Key] = pair.Value;
        }

        arguments.Raw = call.Arguments;

        // 工具执行期服务：需要与用户交互的工具（ask_user）据此拿到会话、事件流与运行参数。
        arguments.Services = ToolInvocationServices.Create(
            session,
            sink,
            runOptions,
            new ToolCallContext(call.CallId, tool.Name));

        // 1. 受限模式（plan / readonly）：运行时拒绝有副作用的工具，避免模型绕过模式约束。
        if (tool.RequiresApproval && AgentModeProvider.IsRestrictedMode(session))
        {
            string mode = AgentModeProvider.GetMode(session);
            string message = mode == AgentModeProvider.PlanMode
                ? $"错误：当前处于 plan 模式，工具 '{tool.Name}' 会被运行时拒绝。请先完成计划，并取得用户同意后调用 set_agent_mode 切换到 execute。"
                : $"错误：当前处于只读模式（readonly），工具 '{tool.Name}' 会被运行时拒绝。如确需修改，请让用户显式切换到 execute。";
            return this.Reject(call, sink, activity, ToolCallStatus.Rejected, message, start);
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
                this._logger.Info("tool", $"工具 {tool.Name} 被审批策略拒绝");
                // 拒绝同样是「一次完整的工具结果」：统一出 started/completed 两张卡片，
                // 宿主不再需要自己在 ApprovalDecided 上合成卡片（曾经导致事件与卡片语义重复）。
                return this.Reject(
                    call,
                    sink,
                    activity,
                    ToolCallStatus.Denied,
                    "错误：该工具调用需要用户审批，但被拒绝。请不要重复尝试，改为向用户说明需要授权或选择只读方案。",
                    start,
                    preview: "审批被拒绝，工具未执行。");
            }
        }

        // 3. 执行前扩展点：pre_tool hook + 文件快照（before）。
        HookRunner? hooks = this._options.Hooks is { Enabled: true } runner ? runner : null;
        IFileChangeTracker? tracker = session.GetService<IFileChangeTracker>() ?? this._options.FileChangeTracker;
        string? pathArgument = TryGetString(arguments, "path");
        bool trackFile = tracker is not null &&
                         pathArgument is not null &&
                         FileChangeTracker.IsMutatingTool(tool.Name);
        Dictionary<string, string?>? hookPayload = hooks is null
            ? null
            : CreateHookPayload(call, session);

        if (hooks is not null && hookPayload is not null)
        {
            try
            {
                await hooks.RunAsync("pre_tool", hookPayload, cancellationToken).ConfigureAwait(false);
            }
            catch (HookAbortedException ex)
            {
                return this.Reject(call, sink, activity, ToolCallStatus.HookAborted, "错误：" + ex.Message, start);
            }
        }

        if (trackFile)
        {
            try
            {
                await tracker!.CaptureBeforeAsync(tool.Name, pathArgument!, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this._logger.Warn("tool", $"记录 {tool.Name} 的文件快照失败：{ex.Message}");
            }
        }

        // 4. 执行（带超时；只读工具可按配置重试）
        sink.Emit(new ToolCallStartedEvent(call.CallId, tool.Name, call.RawArguments));
        int maxAttempts = tool.IsParallelSafe && !tool.RequiresApproval
            ? Math.Max(1, this._options.MaxRetries + 1)
            : 1;

        // 反问工具本身要等待用户，不能套用普通工具的短超时（默认 120s）：
        // 否则用户思考超过 2 分钟就会被工具超时打断，运行继续、卡片却还挂着。
        TimeSpan executionTimeout = this._options.Timeout;
        if (string.Equals(tool.Category, "elicitation", StringComparison.OrdinalIgnoreCase) &&
            runOptions?.Elicitation is { IsActive: true } elicitation)
        {
            executionTimeout = TimeSpan.FromSeconds(Math.Clamp(elicitation.TimeoutSeconds, 5, 3600) + 30);
        }

        for (int attempt = 1; ; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(executionTimeout);

            try
            {
                object? raw = await function.InvokeAsync(arguments, timeoutCts.Token).ConfigureAwait(false);
                object? unwrapped = await UnwrapAsync(raw).ConfigureAwait(false);
                string text = Format(unwrapped);
                int originalChars = text.Length;

                bool truncated = false;
                if (text.Length > this._options.MaxResultChars)
                {
                    // 截断不能切断 emoji 等代理对，否则 JSON 序列化会出现非法字符。
                    text = Text.TextTruncation.Truncate(
                        text,
                        this._options.MaxResultChars,
                        $"\n\n...[结果被截断，原始长度 {text.Length} 字符；如需完整内容请缩小查询范围]");
                    truncated = true;
                }

                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                // 工具层约定：可读错误用「错误：」文本返回而不是抛异常（文件/网络/技能等）。
                // 这里统一升级为错误结果，保证 SSE 卡片、模型上下文与日志的错误语义一致。
                bool isErrorResult = ToolResultText.IsError(text);
                ToolCallStatus status = isErrorResult ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
                activity?.SetTag("harness.tool.result_chars", originalChars);
                activity?.SetTag("harness.tool.attempts", attempt);
                activity?.SetTag("harness.tool.status", status.ToString());
                if (isErrorResult)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "tool error text");
                }

                sink.Emit(new ToolCallCompletedEvent(call.CallId, tool.Name, isErrorResult, Preview(text), elapsed)
                {
                    ResultText = text,
                    Status = status,
                    ErrorCode = ToolErrorCodes.ForStatus(status),
                    Attempts = attempt,
                    Truncated = truncated,
                    ResultChars = originalChars,
                });
                if (isErrorResult)
                {
                    this._logger.Warn("tool", $"工具 {tool.Name} 返回错误（{elapsed.TotalMilliseconds:0}ms）：{Preview(text)}");
                }
                else
                {
                    this._logger.Debug("tool", $"工具 {tool.Name} 成功，耗时 {elapsed.TotalMilliseconds:0}ms，输出 {originalChars} 字符{(truncated ? "（已截断）" : string.Empty)}");
                }

                var success = new FunctionResultContent(call.CallId, call.Name, text, isError: isErrorResult);
                await this.CompleteAsync(success, tool, pathArgument, tracker, trackFile, hooks, hookPayload, cancellationToken)
                    .ConfigureAwait(false);
                return success;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    this._logger.Warn("tool", $"工具 {tool.Name} 第 {attempt} 次执行超时，准备重试。");
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                string message = $"错误：工具 '{tool.Name}' 执行超时（{executionTimeout.TotalSeconds:0}s）。";
                FunctionResultContent timeoutResult = this.Fail(
                    call, tool, sink, activity, ToolCallStatus.TimedOut, message, start, attempt);
                await this.CompleteAsync(timeoutResult, tool, pathArgument, tracker, trackFile, hooks, hookPayload, cancellationToken)
                    .ConfigureAwait(false);
                return timeoutResult;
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

                // 参数缺失/类型不匹配由 AIFunctionFactory 抛 ArgumentException：这类错误模型可以自行修正，
                // 单独归类为 InvalidArguments，避免和工具内部异常混在一起。
                bool invalidArgs = actual is ArgumentException or JsonException;
                ToolCallStatus status = invalidArgs ? ToolCallStatus.InvalidArguments : ToolCallStatus.Failed;
                string message = invalidArgs
                    ? $"错误：工具 '{tool.Name}' 参数校验失败：{actual.Message} 请按工具 schema 修正参数后重试。"
                    : $"错误：工具 '{tool.Name}' 执行失败（{actual.GetType().Name}）：{actual.Message}";
                FunctionResultContent failed = this.Fail(
                    call, tool, sink, activity, status, message, start, attempt, actual);
                await this.CompleteAsync(failed, tool, pathArgument, tracker, trackFile, hooks, hookPayload, cancellationToken)
                    .ConfigureAwait(false);
                return failed;
            }
        }
    }

    /// <summary>
    /// 统一的失败收尾：发出 started + completed 两张卡片并返回错误结果。
    /// 所有「未真正执行到工具函数」的路径（未知工具、模式拒绝、审批拒绝、hook 中止）都经过这里，
    /// 保证调用方（SSE、运行记录、审计）看到的事件序列一致。
    /// </summary>
    private FunctionResultContent Reject(
        FunctionCallContent call,
        IAgentEventSink sink,
        Activity? activity,
        ToolCallStatus status,
        string message,
        long start,
        string? preview = null)
    {
        sink.Emit(new ToolCallStartedEvent(call.CallId, call.Name, call.RawArguments));
        activity?.SetTag("harness.tool.status", status.ToString());
        activity?.SetStatus(ActivityStatusCode.Error, status.ToString());
        sink.Emit(new ToolCallCompletedEvent(
            call.CallId,
            call.Name,
            true,
            preview ?? Preview(message),
            Stopwatch.GetElapsedTime(start))
        {
            ResultText = message,
            Status = status,
            ErrorCode = ToolErrorCodes.ForStatus(status),
            ResultChars = message.Length,
        });
        return new FunctionResultContent(call.CallId, call.Name, message, isError: true);
    }

    /// <summary>执行期失败（超时 / 异常）的统一收尾：保留已发出的 tool_start，只补 completed。</summary>
    private FunctionResultContent Fail(
        FunctionCallContent call,
        AITool tool,
        IAgentEventSink sink,
        Activity? activity,
        ToolCallStatus status,
        string message,
        long start,
        int attempts,
        Exception? error = null)
    {
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        activity?.SetTag("harness.tool.attempts", attempts);
        activity?.SetTag("harness.tool.status", status.ToString());
        if (error is not null)
        {
            activity?.SetTag("harness.tool.error", error.GetType().Name);
        }

        activity?.SetStatus(ActivityStatusCode.Error, status.ToString());
        sink.Emit(new ToolCallCompletedEvent(call.CallId, tool.Name, true, Preview(message), elapsed)
        {
            ResultText = message,
            Status = status,
            ErrorCode = ToolErrorCodes.ForStatus(status),
            Attempts = attempts,
            ResultChars = message.Length,
        });

        if (error is not null)
        {
            this._logger.Warn("tool", message, error);
        }
        else
        {
            this._logger.Warn("tool", message);
        }

        return new FunctionResultContent(call.CallId, call.Name, message, isError: true);
    }

    /// <summary>执行后收尾：记录文件快照（after）并触发 post_tool hook。</summary>
    private async Task CompleteAsync(
        FunctionResultContent result,
        AITool tool,
        string? pathArgument,
        IFileChangeTracker? tracker,
        bool trackFile,
        HookRunner? hooks,
        Dictionary<string, string?>? payload,
        CancellationToken cancellationToken)
    {
        if (trackFile && tracker is not null && pathArgument is not null)
        {
            try
            {
                await tracker.CaptureAfterAsync(tool.Name, pathArgument, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this._logger.Warn("tool", $"记录 {tool.Name} 的写后快照失败：{ex.Message}");
            }
        }

        if (hooks is null)
        {
            return;
        }

        var post = payload is null
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(payload, StringComparer.OrdinalIgnoreCase);
        post["ok"] = result.IsError ? "false" : "true";
        post["result"] = result.Result.Length <= 500 ? result.Result : result.Result[..500] + "…";
        try
        {
            await hooks.RunAsync("post_tool", post, cancellationToken).ConfigureAwait(false);
        }
        catch (HookAbortedException ex)
        {
            // 工具已经执行完毕，post 阶段无法回滚，只记录审计并提示。
            this._logger.Warn("hook", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("hook", $"post_tool hook 执行异常：{ex.Message}");
        }
    }

    private static Dictionary<string, string?> CreateHookPayload(FunctionCallContent call, AgentSession session)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["tool"] = call.Name,
            ["args"] = call.RawArguments,
            ["session_id"] = session.SessionId,
        };

    private static string? TryGetString(AIFunctionArguments arguments, string key)
    {
        if (!arguments.TryGetValue(key, out object? value) || value is null)
        {
            return null;
        }

        return value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };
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
