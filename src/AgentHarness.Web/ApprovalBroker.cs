using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Web;

/// <summary>等待用户审批的工具调用。</summary>
public sealed class PendingApproval
{
    public PendingApproval(string callId, string toolName, string category, string argumentsJson, string? sessionId, int timeoutSeconds, string? ownerUserId = null, string? agentId = null)
    {
        this.CallId = callId;
        this.ToolName = toolName;
        this.Category = category;
        this.ArgumentsJson = argumentsJson;
        this.SessionId = sessionId;
        this.TimeoutSeconds = timeoutSeconds;
        this.OwnerUserId = ownerUserId;
        this.AgentId = agentId;
        this.CreatedAt = DateTimeOffset.UtcNow;
    }

    public string CallId { get; }

    public string ToolName { get; }

    public string Category { get; }

    public string ArgumentsJson { get; }

    public string? SessionId { get; }

    /// <summary>会话所有者（web_owner）；用于审批的跨用户隔离。</summary>
    public string? OwnerUserId { get; }

    /// <summary>发起本次运行的智能体档案 ID；用于按智能体作用域的审批规则。</summary>
    public string? AgentId { get; }

    public int TimeoutSeconds { get; }

    public DateTimeOffset CreatedAt { get; }

    public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Web 审批策略：把「需要人工确认」的工具调用挂起，等待浏览器回执。
/// 关键点：
/// - 先注册等待槽再等待，避免审批事件与用户点击之间的竞态；
/// - 支持「本会话全部允许」；
/// - 超时按拒绝处理，避免请求永久悬挂；
/// - 与 SSE 事件流配合：ToolInvoker 会发出 ApprovalRequested/ApprovalDecided 事件。
/// </summary>
public sealed class ApprovalBroker : IToolApprovalPolicy
{
    /// <summary>当前运行使用的智能体档案 ID（会话 StateBag 键），供审批规则作用域匹配。</summary>
    public const string AgentStateKey = "web_agent";

    /// <summary>会话级审批模式覆盖（会话 StateBag 键，随会话持久化）。</summary>
    public const string SessionModeStateKey = "web_approval_mode";

    private readonly object _gate = new();
    private readonly Dictionary<string, PendingApproval> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _earlyDecisions = new(StringComparer.Ordinal);
    private int _timeoutSeconds;
    private ApprovalMode _mode;
    private readonly ApprovalRuleSet _rules;

    public ApprovalBroker(ApprovalMode mode, int timeoutSeconds, ApprovalRuleSet? rules = null)
    {
        this._mode = mode;
        this._timeoutSeconds = Math.Clamp(timeoutSeconds, 5, 3600);
        this._rules = rules ?? new ApprovalRuleSet();
    }

    public ApprovalMode Mode => this._mode;

    public ApprovalRuleSet Rules => this._rules;

    /// <summary>配置热重载后同步新的审批超时；已在等待中的审批仍按创建时的超时。</summary>
    public void UpdateTimeout(int timeoutSeconds)
        => this._timeoutSeconds = Math.Clamp(timeoutSeconds, 5, 3600);

    /// <summary>用一组新规则替换内存规则（配置重载 / 重新 seed 后调用）。</summary>
    public void ResetRules(ApprovalRuleSet rules)
    {
        lock (this._gate)
        {
            this._rules.Clear();
            foreach (ApprovalRule rule in rules.Rules)
            {
                this._rules.Add(rule);
            }
        }
    }

    public string ModeName => ToName(this._mode);

    public static string ToName(ApprovalMode mode) => mode switch
    {
        ApprovalMode.ApproveAll => "all",
        ApprovalMode.DenyAll => "deny",
        _ => "readonly",
    };

    public bool TrySetMode(string? name)
    {
        if (!TryParseModeName(name, out ApprovalMode mode))
        {
            return false;
        }

        this._mode = mode;

        // 模式切换后立即了结挂起的审批，避免弹窗一直等到超时。
        if (mode is ApprovalMode.ApproveAll or ApprovalMode.DenyAll)
        {
            List<PendingApproval> pending;
            lock (this._gate)
            {
                pending = this._pending.Values.ToList();
            }

            foreach (PendingApproval approval in pending)
            {
                approval.Completion.TrySetResult(mode == ApprovalMode.ApproveAll);
            }
        }

        return true;
    }

    /// <summary>解析审批模式名称；未知名称返回 false（不改变任何状态）。</summary>
    public static bool TryParseModeName(string? name, out ApprovalMode mode)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "all" or "approveall" or "auto":
                mode = ApprovalMode.ApproveAll;
                return true;
            case "deny" or "denyall" or "strict":
                mode = ApprovalMode.DenyAll;
                return true;
            case "readonly" or "read-only":
                mode = ApprovalMode.ReadOnly;
                return true;
            default:
                mode = ApprovalMode.ReadOnly;
                return false;
        }
    }

    /// <summary>
    /// 解析某会话实际生效的审批模式：会话 StateBag 覆盖优先，否则回退进程级默认。
    /// 团队子会话由运行级模式写入该键，因此团队/会话可以各自独立，不再互相影响。
    /// </summary>
    public ApprovalMode ResolveMode(AgentSession? session)
        => TryParseModeName(session?.StateBag.GetValue<string>(SessionModeStateKey), out ApprovalMode mode)
            ? mode
            : this._mode;

    /// <summary>会话模式切换后立即了结该会话挂起的审批；返回受影响数量。</summary>
    public int ResolvePendingForSession(string sessionId, bool approved)
    {
        List<PendingApproval> matched;
        lock (this._gate)
        {
            matched = this._pending.Values
                .Where(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal))
                .ToList();
        }

        foreach (PendingApproval approval in matched)
        {
            approval.Completion.TrySetResult(approved);
        }

        return matched.Count;
    }

    /// <summary>当前模式下，该会话 / 工具调用是否真的需要弹窗确认。</summary>
    public bool ShouldPrompt(
        string? sessionId,
        string? toolName = null,
        string? category = null,
        string? agentId = null,
        ApprovalMode? modeOverride = null)
    {
        ApprovalMode mode = modeOverride ?? this._mode;
        if (mode != ApprovalMode.ReadOnly)
        {
            return false;
        }

        if (toolName is not null && this._rules.HasRuleFor(toolName, category, sessionId, agentId))
        {
            return false;
        }

        // 持久化作用域规则是唯一的“自动放行”来源：可查看、可撤销、默认 24h 过期；
        // 不再维护进程内会话集合，避免撤销规则后仍然被内存状态放行。
        return true;
    }

    public bool TryGetPending(string callId, out PendingApproval? pending)
    {
        lock (this._gate)
        {
            return this._pending.TryGetValue(callId, out pending);
        }
    }

    public IReadOnlyList<PendingApproval> ListPending()
    {
        lock (this._gate)
        {
            return this._pending.Values.OrderBy(p => p.CreatedAt).ToList();
        }
    }

    public async ValueTask<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.Tool.RequiresApproval)
        {
            return ToolApprovalDecision.Approve;
        }

        string? sessionId = request.Session?.SessionId;
        string? agentId = request.Session?.StateBag.GetValue<string>(AgentStateKey);
        ToolApprovalDecision? ruleDecision = this._rules.Evaluate(request.Tool, sessionId, agentId);
        if (ruleDecision is not null)
        {
            return ruleDecision.Value;
        }

        ApprovalMode mode = this.ResolveMode(request.Session);
        if (mode == ApprovalMode.ApproveAll)
        {
            return ToolApprovalDecision.Approve;
        }

        if (mode == ApprovalMode.DenyAll)
        {
            return ToolApprovalDecision.Deny;
        }

        PendingApproval pending;

        lock (this._gate)
        {
            if (this._earlyDecisions.Remove(request.CallId, out bool early))
            {
                return early ? ToolApprovalDecision.Approve : ToolApprovalDecision.Deny;
            }

            pending = new PendingApproval(
                request.CallId,
                request.Tool.Name,
                request.Tool.Category,
                request.ArgumentsJson,
                sessionId,
                this._timeoutSeconds,
                request.Session?.StateBag.GetValue<string>("web_owner"),
                agentId);
            this._pending[request.CallId] = pending;
        }

        try
        {
            bool approved = await pending.Completion.Task
                .WaitAsync(TimeSpan.FromSeconds(this._timeoutSeconds), cancellationToken)
                .ConfigureAwait(false);
            return approved ? ToolApprovalDecision.Approve : ToolApprovalDecision.Deny;
        }
        catch (TimeoutException)
        {
            return ToolApprovalDecision.Deny;
        }
        finally
        {
            lock (this._gate)
            {
                this._pending.Remove(request.CallId);
            }
        }
    }

    /// <summary>
    /// 浏览器回执。返回该 callId 是否被接受（可能先于等待槽到达）。
    /// 会话/智能体/全局作用域由宿主写入可撤销的规则表，进程内不再保留“总是允许”状态。
    /// </summary>
    public bool Decide(string callId, bool approved)
    {
        PendingApproval? pending;

        lock (this._gate)
        {
            if (!this._pending.TryGetValue(callId, out pending))
            {
                // 用户点击早于等待槽注册：记下决定，EvaluateAsync 会立即消费。
                this._earlyDecisions[callId] = approved;
                PruneEarlyDecisions();
                return true;
            }
        }

        pending.Completion.TrySetResult(approved);
        return true;
    }

    private void PruneEarlyDecisions()
    {
        while (this._earlyDecisions.Count > 64)
        {
            string oldest = this._earlyDecisions.Keys.First();
            this._earlyDecisions.Remove(oldest);
        }
    }
}

/// <summary>SSE 事件载荷。</summary>
public sealed record SseMessage(string Event, object Data);

/// <summary>把 AgentEvent 翻译成浏览器可消费的 SSE 事件，写入有界通道（慢客户端不会无限占用内存）。</summary>
public sealed class SseEventSink : IAgentEventSink
{
    private readonly System.Threading.Channels.Channel<SseMessage> _channel =
        System.Threading.Channels.Channel.CreateBounded<SseMessage>(new System.Threading.Channels.BoundedChannelOptions(8192)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
        });

    private readonly Func<string, string> _categoryResolver;
    private readonly int _approvalTimeoutSeconds;
    private readonly Func<string, string, bool> _shouldPrompt;
    private readonly bool _showReasoning;

    public SseEventSink(
        Func<string, string> categoryResolver,
        int approvalTimeoutSeconds,
        Func<string, string, bool> shouldPrompt,
        bool showReasoning = true)
    {
        this._categoryResolver = categoryResolver;
        this._approvalTimeoutSeconds = approvalTimeoutSeconds;
        this._shouldPrompt = shouldPrompt;
        this._showReasoning = showReasoning;
    }

    public System.Threading.Channels.ChannelReader<SseMessage> Reader => this._channel.Reader;

    public void Emit(AgentEvent agentEvent)
    {
        // 事件到 SSE 的映射保持无状态：拒绝/超时等结果由 ToolCallCompletedEvent.Status 表达，
        // 这里不再缓存待审批事件或合成卡片，避免同一调用出现两张结果卡片。
        SseMessage? message = this.Map(agentEvent);
        if (message is not null)
        {
            this._channel.Writer.TryWrite(message);
        }
    }

    public void EmitRaw(string eventName, object data) => this._channel.Writer.TryWrite(new SseMessage(eventName, data));

    public void Complete() => this._channel.Writer.TryComplete();

    private SseMessage? Map(AgentEvent agentEvent) => agentEvent switch
    {
        RunStartedEvent e => new SseMessage("run_start", new
        {
            agentId = e.AgentId,
            sessionId = e.SessionId,
            historyCount = e.HistoryMessageCount,
        }),
        ModelRequestEvent e => new SseMessage("model_request", new
        {
            iteration = e.Iteration,
            messageCount = e.MessageCount,
            toolCount = e.ToolCount,
            // 实际下发给模型的工具名（含系统技能工具与 MCP 工具），用于前端诊断与端到端校验。
            toolNames = e.ToolNames ?? Array.Empty<string>(),
            // 上下文预算明细：消息 / 指令 / 工具 schema，便于解释「为什么会被压缩」。
            estimatedTokens = e.EstimatedTokens,
            contextBudget = e.ContextBudget,
            messageTokens = e.MessageTokens,
            instructionsTokens = e.InstructionsTokens,
            toolTokens = e.ToolTokens,
            attempt = e.Attempt,
            graceCall = e.GraceCall,
        }),
        TextDeltaEvent e => new SseMessage("delta", new { text = e.Delta }),
        // agent.showReasoning=false 时后端不向前端推送思考内容（会话历史仍会持久化）。
        ReasoningDeltaEvent e when this._showReasoning => new SseMessage("reasoning_delta", new { text = e.Delta }),
        ToolCallStartedEvent e => new SseMessage("tool_start", new
        {
            callId = e.CallId,
            name = e.ToolName,
            argumentsJson = e.ArgumentsJson,
            category = this._categoryResolver(e.ToolName),
        }),
        ToolCallCompletedEvent e => new SseMessage("tool_end", new
        {
            callId = e.CallId,
            name = e.ToolName,
            category = this._categoryResolver(e.ToolName),
            isError = e.IsError,
            // 统一契约：审批拒绝由 Status 表达（前端沿用 denied 字段渲染）。
            denied = e.Status == ToolCallStatus.Denied,
            status = e.Status.ToString(),
            errorCode = e.ErrorCode,
            attempts = e.Attempts,
            truncated = e.Truncated,
            resultChars = e.ResultChars,
            keptChars = e.KeptChars,
            truncationReason = e.TruncationReason,
            spillId = e.SpillId,
            preview = e.ResultPreview,
            result = e.ResultText ?? e.ResultPreview,
            durationMs = Math.Round(e.Duration.TotalMilliseconds, 1),
        }),
        ApprovalRequestedEvent e => this._shouldPrompt(e.ToolName, this._categoryResolver(e.ToolName))
            ? new SseMessage("approval_required", new
            {
                callId = e.CallId,
                name = e.ToolName,
                category = this._categoryResolver(e.ToolName),
                argumentsJson = e.ArgumentsJson,
                timeoutSeconds = this._approvalTimeoutSeconds,
            })
            : null,
        ApprovalDecidedEvent e => new SseMessage("approval_decided", new
        {
            name = e.ToolName,
            approved = e.Approved,
        }),
        UserInputRequestedEvent e => new SseMessage("user_input_required", new
        {
            id = e.Id,
            title = e.Title,
            source = e.Source,
            reason = e.Reason,
            callId = e.CallId,
            timeoutSeconds = e.TimeoutSeconds,
            createdAt = e.CreatedAt,
            questions = e.Questions.Select(question => new
            {
                id = question.Id,
                question = question.Question,
                type = question.Type,
                options = question.Options.Select(option => new
                {
                    value = option.Value,
                    label = option.Label,
                    description = option.Description,
                }),
                required = question.Required,
                defaultValue = question.DefaultValue,
                placeholder = question.Placeholder,
                minSelections = question.MinSelections,
                maxSelections = question.MaxSelections,
                minLength = question.MinLength,
                maxLength = question.MaxLength,
                allowOther = question.AllowOther,
                otherLabel = question.OtherLabel,
                allowFreeText = question.AllowFreeText,
            }),
            // 单题兼容视图：旧客户端仍按这些字段渲染；新前端以 questions 为准。
            question = e.Question,
            options = e.Options.Select(option => new
            {
                value = option.Value,
                label = option.Label,
                description = option.Description,
            }),
            allowFreeText = e.AllowFreeText,
            multiple = e.Multiple,
            required = e.Required,
            minSelections = e.MinSelections,
            maxSelections = e.MaxSelections,
            minLength = e.MinLength,
            maxLength = e.MaxLength,
            defaultValue = e.DefaultValue,
            placeholder = e.Placeholder,
            allowOther = e.AllowOther,
            otherLabel = e.OtherLabel,
        }),
        UserInputResolvedEvent e => new SseMessage("user_input_resolved", new
        {
            id = e.Id,
            answer = e.Answer,
            source = e.Source,
            answers = e.Answers.Select(item => new
            {
                questionId = item.QuestionId,
                text = item.Text,
                selected = item.Selected ?? Array.Empty<string>(),
                otherSelected = item.OtherSelected,
                otherText = item.OtherText,
            }),
            selected = e.Selected ?? Array.Empty<string>(),
            otherSelected = e.OtherSelected,
            otherText = e.OtherText,
        }),
        UserInputCancelledEvent e => new SseMessage("user_input_cancelled", new
        {
            id = e.Id,
            reason = e.Reason,
        }),
        MessageInjectedEvent e => new SseMessage("message_injected", new
        {
            role = e.Role.ToString().ToLowerInvariant(),
            text = e.Text,
        }),        CompactionEvent e => new SseMessage("compaction", new
        {
            removedMessages = e.RemovedMessages,
            remainingMessages = e.RemainingMessages,
            reason = e.Reason,
            beforeTokens = e.BeforeTokens,
            afterTokens = e.AfterTokens,
            targetTokens = e.TargetTokens,
            forced = e.Forced,
        }),
        WarningEvent e => new SseMessage("warning", new { message = e.Message }),
        SystemPromptEvent e => new SseMessage("system_prompt", new
        {
            prefixHash = e.PrefixHash,
            prefixChanged = e.PrefixChanged,
            stableChars = e.StableChars,
            dynamicChars = e.DynamicChars,
            dynamicSections = e.DynamicSections,
        }),
        SessionPersistenceFailedEvent e => new SseMessage("session_persistence_failed", new
        {
            message = e.Message,
            code = RunTerminationReasons.SessionPersistenceFailed,
            operation = e.Operation,
            pendingToolCalls = e.PendingToolCalls,
        }),
        RunCompletedEvent e => new SseMessage("run_complete", new
        {
            agentId = e.AgentId,
            sessionId = e.SessionId,
            iterations = e.Iterations,
            toolCalls = e.ToolCalls,
            durationMs = Math.Round(e.Duration.TotalMilliseconds, 1),
            contextTokens = e.ContextTokens,
            contextBudget = e.ContextBudget,
            timedOut = e.TimedOut,
            toolStatusCounts = e.ToolStatusCounts,
            overflowRecovered = e.OverflowRecovered,
            compactions = e.Compactions,
            terminationReason = e.TerminationReason,
            succeeded = e.Succeeded,
            usage = new
            {
                input = e.Usage?.InputTokens ?? 0,
                output = e.Usage?.OutputTokens ?? 0,
                total = e.Usage?.TotalTokens ?? 0,
            },
        }),
        _ => null,
    };
}

/// <summary>SSE 写出器：带 15 秒心跳，避免长审批被代理断开。</summary>
public static class SseWriter
{
    private static readonly JsonSerializerOptions JsonOptions = AgentJson.Options;

    public static async Task WriteAsync(
        HttpResponse response,
        System.Threading.Channels.ChannelReader<SseMessage> reader,
        CancellationToken cancellationToken,
        Action? onDisconnected = null)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 每轮使用独立的取消源：心跳超时需要取消「本次等待读」，
                // 否则上一轮的 WaitToReadAsync 仍挂起，下一轮并发读会让 Channel 直接抛异常并终止写出循环。
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task<bool> waitTask = reader.WaitToReadAsync(readCts.Token).AsTask();
                // 5 秒心跳：既能让代理保持连接，也能在浏览器断流后尽快触发取消，
                // 避免 Agent 在无人接收的事件流上继续占用会话。
                Task delayTask = Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                Task finished = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);

                if (finished == delayTask)
                {
                    readCts.Cancel();
                    try
                    {
                        await waitTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 本轮没有可读事件，正常走心跳。
                    }

                    await WriteRawAsync(response, ": ping\n\n", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!await waitTask.ConfigureAwait(false))
                {
                    break;
                }

                // 一次取出当前所有待发事件合并写出：模型快速产出时减少 write/flush 系统调用，
                // 同时不引入额外等待（没有更多事件就立刻 flush）。
                var batch = new StringBuilder();
                while (reader.TryRead(out SseMessage? message))
                {
                    string json = JsonSerializer.Serialize(message.Data, JsonOptions);
                    batch.Append("event: ").Append(message.Event).Append("\ndata: ").Append(json).Append("\n\n");
                    HarnessMetrics.Count("sse.frame");
                }

                if (batch.Length > 0)
                {
                    HarnessMetrics.Count("sse.batch");
                    await WriteRawAsync(response, batch.ToString(), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开或服务停止。
        }
        catch (ObjectDisposedException)
        {
            // 响应已结束；通知运行侧取消，避免继续占用会话。
            onDisconnected?.Invoke();
        }
        catch (IOException)
        {
            // 连接被对端关闭；通知运行侧取消。
            onDisconnected?.Invoke();
        }
    }

    private static async Task WriteRawAsync(HttpResponse response, string text, CancellationToken cancellationToken)
    {
        HarnessMetrics.Count("sse.flush");
        HarnessMetrics.Count("sse.bytes", Encoding.UTF8.GetByteCount(text));
        await response.WriteAsync(text, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
