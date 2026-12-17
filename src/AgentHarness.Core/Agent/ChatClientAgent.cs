using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Agent;

public sealed class ChatClientAgentOptions
{
    /// <summary>系统提示词（可与上下文提供器注入的指令合并）。</summary>
    public string? Instructions { get; set; }

    /// <summary>模型参数（temperature / max tokens / toolChoice）；工具由 <see cref="Tools"/> 与提供器提供。</summary>
    public ChatOptions ChatOptions { get; set; } = new();

    /// <summary>静态工具集（文件、命令、MCP 适配工具等）。</summary>
    public IList<AITool> Tools { get; } = new List<AITool>();

    /// <summary>上下文提供器：todo / memory / skills 等。</summary>
    public IList<AIContextProvider> ContextProviders { get; } = new List<AIContextProvider>();

    /// <summary>单次运行最多模型往返次数，防止无限工具循环。</summary>
    public int MaxIterations { get; set; } = 12;

    /// <summary>单次运行最多工具调用次数。</summary>
    public int MaxToolCalls { get; set; } = 40;

    public int MaxToolResultChars { get; set; } = 32000;

    public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>同一批工具调用的最大并行度；仅对 IsParallelSafe 且无需审批的只读工具生效。</summary>
    public int MaxParallelToolCalls { get; set; } = 1;

    /// <summary>只读工具的重试次数。</summary>
    public int ToolMaxRetries { get; set; }

    /// <summary>是否启用历史压缩。</summary>
    public bool EnableCompaction { get; set; } = true;

    /// <summary>历史压缩阈值（估算 token）。</summary>
    public int CompactionTokenBudget { get; set; } = 48000;

    /// <summary>压缩策略：sliding / summarize / toolResults。</summary>
    public string CompactionStrategy { get; set; } = CompactionStrategies.Sliding;

    /// <summary>压缩后至少保留的消息数。</summary>
    public int MinRetainedMessages { get; set; } = 6;

    public int MaxSummaryChars { get; set; } = 2000;

    public string? SummaryPrompt { get; set; }

    /// <summary>模型上下文窗口（token）。大于 0 时启用上下文窗口预算钳制。</summary>
    public int CompactionContextWindowTokens { get; set; }

    /// <summary>上下文窗口内为输出与系统开销预留的 token（默认 2048）。</summary>
    public int CompactionReserveTokens { get; set; } = 2048;

    /// <summary>当压缩策略为 pipeline 时的子策略顺序。</summary>
    public List<string> CompactionPipeline { get; } = [];

    /// <summary>统一工具过滤器（静态、技能、MCP 工具合并后生效）。</summary>
    public Func<AITool, bool>? ToolFilter { get; set; }

    /// <summary>是否接受运行中消息注入。</summary>
    public bool EnableMessageInjection { get; set; } = true;

    /// <summary>单轮最多注入消息数。</summary>
    public int MaxInjectedMessages { get; set; } = 16;

    /// <summary>初始工作模式：execute | plan。</summary>
    public string InitialMode { get; set; } = AgentModeProvider.ExecuteMode;

    public IToolApprovalPolicy? ApprovalPolicy { get; set; }
}

/// <summary>
/// 核心智能体：把「模型 + 工具 + 上下文提供器 + 会话」组装成可运行的循环
/// （对应 agent-framework 的 ChatClientAgent + FunctionInvokingChatClient 的职责组合）。
/// </summary>
public sealed class ChatClientAgent : AIAgent
{
    private readonly IChatClient _chatClient;
    private readonly ChatClientAgentOptions _options;
    private readonly ToolInvoker _toolInvoker;
    private readonly IHarnessLogger _logger;
    private readonly ICompactionStrategy _compactionStrategy;
    private readonly CompactionPreferences _compactionPreferences;

    public ChatClientAgent(IChatClient chatClient, ChatClientAgentOptions? options = null, IHarnessLogger? logger = null)
    {
        this._chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        this._options = options ?? new ChatClientAgentOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._toolInvoker = new ToolInvoker(logger, new ToolInvokerOptions
        {
            Timeout = this._options.ToolTimeout,
            MaxResultChars = this._options.MaxToolResultChars,
            MaxRetries = this._options.ToolMaxRetries,
            ApprovalPolicy = this._options.ApprovalPolicy,
        });
        ValidateProviderStateKeys(this._options.ContextProviders);

        ICompactionStrategy strategy = CompactionStrategies.Create(
            this._options.CompactionStrategy,
            this._options.CompactionPipeline);
        if (this._options.CompactionContextWindowTokens > 0)
        {
            strategy = new ContextWindowCompactionStrategy(
                strategy,
                this._options.CompactionContextWindowTokens,
                this._options.ChatOptions.MaxOutputTokens ?? 0,
                this._options.CompactionReserveTokens);
        }

        this._compactionStrategy = strategy;
        this._compactionPreferences = new CompactionPreferences
        {
            TokenBudget = this._options.CompactionTokenBudget,
            MinRetainedMessages = this._options.MinRetainedMessages,
            MaxSummaryChars = this._options.MaxSummaryChars,
            SummaryPrompt = this._options.SummaryPrompt,
        };
    }

    public IReadOnlyList<AITool> Tools => this._options.Tools.ToList();

    public IReadOnlyList<AIContextProvider> ContextProviders => this._options.ContextProviders.ToList();

    /// <summary>暴露底层模型客户端与选项，便于宿主/插件做诊断（对应 agent-framework 的 GetService&lt;IChatClient&gt;）。</summary>
    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        if (serviceKey is null && serviceType == typeof(IChatClient))
        {
            return this._chatClient;
        }

        if (serviceKey is null && serviceType == typeof(ChatClientAgentOptions))
        {
            return this._options;
        }

        return serviceKey is null
            ? this._chatClient.GetService(serviceType)
            : this._chatClient.GetService(serviceType, serviceKey);
    }

    private static void ValidateProviderStateKeys(IEnumerable<AIContextProvider> providers)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (AIContextProvider provider in providers)
        {
            foreach (string key in provider.StateKeys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (owners.TryGetValue(key, out string? existing))
                {
                    throw new InvalidOperationException(
                        $"上下文提供器状态键冲突：'{key}' 同时被 {existing} 与 {provider.GetType().Name} 声明。" +
                        "请为每个提供器使用唯一的 StateKeys，避免会话状态互相覆盖。");
                }

                owners[key] = provider.GetType().Name;
            }
        }
    }

    public override async Task<AgentResponse> RunAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        RunState state = await this.PrepareAsync(messages, session, options, cancellationToken).ConfigureAwait(false);
        using IDisposable runScope = EnterRunContext(new AgentRunContext
        {
            Agent = this,
            Session = state.Session,
            Options = options,
        });
        using Activity? runActivity = HarnessDiagnostics.Source.StartActivity("agent.run");
        runActivity?.SetTag("gen_ai.agent.name", this.Name);
        runActivity?.SetTag("gen_ai.conversation.id", state.Session.SessionId);
        ChatFinishReason? finishReason = null;

        while (state.Iterations < state.MaxIterations)
        {
            state.Iterations++;
            this.InjectMessages(state);

            state.Sink.Emit(new ModelRequestEvent(
                state.Iterations,
                state.ApiMessages.Count,
                state.Tools.Count,
                state.Tools.Select(tool => tool.Name).ToList()));
            ChatResponse response = await this._chatClient
                .GetResponseAsync(state.ApiMessages, state.ChatOptions, cancellationToken)
                .ConfigureAwait(false);

            state.Usage += response.Usage;
            ChatMessage assistant = response.Message;
            this.Append(state, assistant);
            state.ApiMessages.Add(assistant);

            List<FunctionCallContent> calls = assistant.FunctionCalls.ToList();
            await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);

            if (calls.Count == 0)
            {
                // 最后一轮模型调用期间可能又收到插话：再跑一轮让模型回应，避免消息被静默丢弃。
                int injected = state.InjectedCount;
                this.InjectMessages(state);
                if (state.InjectedCount > injected)
                {
                    finishReason = ChatFinishReason.Stop;
                    continue;
                }

                finishReason = response.FinishReason;
                break;
            }

            finishReason = ChatFinishReason.ToolCalls;
            if (!await this.HandleToolCallsAsync(state, calls, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }

        if (state.Iterations >= state.MaxIterations)
        {
            state.Sink.Emit(new WarningEvent($"达到最大模型迭代次数 {state.MaxIterations}，强制结束本轮。"));
        }

        runActivity?.SetTag("gen_ai.agent.iterations", state.Iterations);
        runActivity?.SetTag("gen_ai.agent.tool_calls", state.ToolCallCount);
        return await this.CompleteRunAsync(state, finishReason, cancellationToken).ConfigureAwait(false);
    }

    public override async IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RunState state = await this.PrepareAsync(messages, session, options, cancellationToken).ConfigureAwait(false);
        using IDisposable runScope = EnterRunContext(new AgentRunContext
        {
            Agent = this,
            Session = state.Session,
            Options = options,
        });
        using Activity? runActivity = HarnessDiagnostics.Source.StartActivity("agent.run");
        runActivity?.SetTag("gen_ai.agent.name", this.Name);
        runActivity?.SetTag("gen_ai.conversation.id", state.Session.SessionId);
        ChatFinishReason? finishReason = null;

        while (state.Iterations < state.MaxIterations)
        {
            state.Iterations++;
            this.InjectMessages(state);

            state.Sink.Emit(new ModelRequestEvent(
                state.Iterations,
                state.ApiMessages.Count,
                state.Tools.Count,
                state.Tools.Select(tool => tool.Name).ToList()));

            var updates = new List<ChatResponseUpdate>();
            var streamedText = new StringBuilder();
            var streamedReasoning = new StringBuilder();
            bool streamCompleted = false;
            try
            {
                await foreach (ChatResponseUpdate update in this._chatClient
                    .GetStreamingResponseAsync(state.ApiMessages, state.ChatOptions, cancellationToken)
                    .WithCancellation(cancellationToken)
                    .ConfigureAwait(false))
                {
                    updates.Add(update);
                    string reasoning = update.Reasoning;
                    if (reasoning.Length > 0)
                    {
                        streamedReasoning.Append(reasoning);
                        state.Sink.Emit(new ReasoningDeltaEvent(reasoning));
                        var reasoningOutput = new AgentResponseUpdate(ChatRole.Assistant);
                        reasoningOutput.Contents.Add(new ReasoningContent(reasoning));
                        yield return reasoningOutput;
                    }

                    string text = update.Text;
                    if (text.Length > 0)
                    {
                        streamedText.Append(text);
                        state.Sink.Emit(new TextDeltaEvent(text));
                        var output = new AgentResponseUpdate(ChatRole.Assistant);
                        output.Contents.Add(new TextContent(text));
                        yield return output;
                    }
                }

                streamCompleted = true;
            }
            finally
            {
                // 客户端停止/断流时把已输出的部分回复写回历史，避免界面有内容但刷新后丢失。
                if (!streamCompleted)
                {
                    this.PersistPartialAssistant(state, streamedText, streamedReasoning);
                }
            }

            ChatResponse response = ChatResponseUpdate.ToResponse(updates);
            state.Usage += response.Usage;
            ChatMessage assistant = response.Message;
            this.Append(state, assistant);
            state.ApiMessages.Add(assistant);

            List<FunctionCallContent> calls = assistant.FunctionCalls.ToList();
            await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);

            if (calls.Count == 0)
            {
                // 最后一轮模型调用期间可能又收到插话：再跑一轮让模型回应，避免消息被静默丢弃。
                int injected = state.InjectedCount;
                this.InjectMessages(state);
                if (state.InjectedCount > injected)
                {
                    finishReason = ChatFinishReason.Stop;
                    continue;
                }

                finishReason = response.FinishReason;
                break;
            }

            finishReason = ChatFinishReason.ToolCalls;
            if (!await this.HandleToolCallsAsync(state, calls, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }

        if (state.Iterations >= state.MaxIterations)
        {
            state.Sink.Emit(new WarningEvent($"达到最大模型迭代次数 {state.MaxIterations}，强制结束本轮。"));
        }

        runActivity?.SetTag("gen_ai.agent.iterations", state.Iterations);
        runActivity?.SetTag("gen_ai.agent.tool_calls", state.ToolCallCount);
        await this.CompleteRunAsync(state, finishReason, cancellationToken).ConfigureAwait(false);
        yield return new AgentResponseUpdate(ChatRole.Assistant) { Usage = state.Usage };
    }

    private async Task<RunState> PrepareAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session,
        AgentRunOptions? options,
        CancellationToken cancellationToken)
    {
        AgentSession actualSession = session ?? await this.CreateSessionAsync(cancellationToken).ConfigureAwait(false);

        // 档案配置的初始模式只在新会话（尚无模式状态）上生效，避免覆盖用户运行中的切换。
        if (string.Equals(this._options.InitialMode, AgentModeProvider.PlanMode, StringComparison.OrdinalIgnoreCase) &&
            !actualSession.StateBag.TryGetValue(AgentModeProvider.StateKey, out _))
        {
            actualSession.StateBag.SetValue(
                AgentModeProvider.StateKey,
                new AgentModeState { Mode = AgentModeProvider.PlanMode });
        }

        IAgentEventSink sink = options?.EventSink ?? NullAgentEventSink.Instance;
        var stopwatch = Stopwatch.StartNew();
        sink.Emit(new RunStartedEvent(this.Id, actualSession.SessionId, actualSession.ChatHistory.Count));

        List<ChatMessage> inputMessages = messages.Select(m => m.Clone()).ToList();

        // 输入消息立即进入会话历史：即使本轮异常/取消，用户输入也不会丢，且支持逐步持久化。
        foreach (ChatMessage input in inputMessages)
        {
            actualSession.ChatHistory.Add(input.Clone());
        }

        var context = new AIContext
        {
            Instructions = this._options.Instructions,
            Messages = actualSession.ChatHistory.Select(m => m.Clone()).ToList(),
            Tools = this._options.Tools.ToList(),
        };

        // 1. 上下文提供器依次注入指令 / 消息 / 工具
        foreach (AIContextProvider provider in this._options.ContextProviders)
        {
            try
            {
                AIContext extra = await provider
                    .InvokingAsync(new InvokingContext(this, actualSession, context), cancellationToken)
                    .ConfigureAwait(false);
                Merge(context, extra);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sink.Emit(new WarningEvent($"上下文提供器 {provider.GetType().Name} 执行失败：{ex.Message}"));
            }
        }

        // 2. 统一工具过滤（档案白名单 / 黑名单 / 类别排除）；系统工具（技能等）由模块开关控制，不参与过滤。
        if (this._options.ToolFilter is not null)
        {
            context.Tools = (context.Tools ?? [])
                .Where(tool => tool.IsSystem || this._options.ToolFilter(tool))
                .ToList();
        }

        // 3. 组装最终模型选项与去重后的工具表
        ChatOptions chatOptions = (options?.ChatOptions ?? this._options.ChatOptions).Clone();
        chatOptions.Tools.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AITool tool in context.Tools ?? new List<AITool>())
        {
            if (seen.Add(tool.Name))
            {
                chatOptions.Tools.Add(tool);
            }
            else
            {
                this._logger.Debug("agent", $"忽略重名工具：{tool.Name}");
            }
        }

        chatOptions.Instructions = CombineInstructions(chatOptions.Instructions, context.Instructions);

        return new RunState
        {
            Session = actualSession,
            Sink = sink,
            ChatOptions = chatOptions,
            Tools = chatOptions.Tools.ToList(),
            ApiMessages = context.Messages?.ToList() ?? inputMessages,
            Produced = [],
            MaxIterations = options?.MaxIterations ?? this._options.MaxIterations,
            MaxToolCalls = options?.MaxToolCalls ?? this._options.MaxToolCalls,
            ApprovalPolicy = options?.ApprovalPolicy ?? this._options.ApprovalPolicy,
            MessageProvider = this._options.EnableMessageInjection ? options?.MessageProvider : null,
            Checkpoint = options?.CheckpointAsync,
            Stopwatch = stopwatch,
        };
    }

    /// <summary>运行中消息注入：每轮模型调用前轮询宿主提供的消息源。</summary>
    private void InjectMessages(RunState state)
    {
        if (state.MessageProvider is null || state.InjectedCount >= this._options.MaxInjectedMessages)
        {
            return;
        }

        IReadOnlyList<ChatMessage>? pending;
        try
        {
            pending = state.MessageProvider();
        }
        catch (Exception ex)
        {
            state.Sink.Emit(new WarningEvent($"消息注入源异常：{ex.Message}"));
            return;
        }

        if (pending is null || pending.Count == 0)
        {
            return;
        }

        foreach (ChatMessage message in pending)
        {
            if (state.InjectedCount >= this._options.MaxInjectedMessages)
            {
                break;
            }

            ChatMessage clone = message.Clone();
            this.Append(state, clone);
            state.ApiMessages.Add(clone);
            state.InjectedCount++;
            state.Sink.Emit(new MessageInjectedEvent(clone.Text, clone.Role));
        }
    }

    private async Task<bool> HandleToolCallsAsync(RunState state, List<FunctionCallContent> calls, CancellationToken cancellationToken)
    {
        if (state.ToolCallCount + calls.Count > state.MaxToolCalls)
        {
            state.Sink.Emit(new WarningEvent($"达到工具调用上限 {state.MaxToolCalls}，本轮剩余工具调用被忽略。"));
            return false;
        }

        state.ToolCallCount += calls.Count;
        var results = new FunctionResultContent[calls.Count];
        int parallel = Math.Clamp(this._options.MaxParallelToolCalls, 1, 16);

        bool canParallel = parallel > 1 && calls.Count > 1 && calls.All(call =>
        {
            AITool? tool = state.Tools.FirstOrDefault(item =>
                string.Equals(item.Name, call.Name, StringComparison.OrdinalIgnoreCase));
            return tool is { IsParallelSafe: true, RequiresApproval: false };
        });

        if (canParallel)
        {
            using var gate = new SemaphoreSlim(parallel, parallel);
            await Task.WhenAll(calls.Select(async (call, index) =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    results[index] = await this._toolInvoker
                        .InvokeAsync(call, state.Tools, state.Session, state.Sink, state.ApprovalPolicy, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
        }
        else
        {
            for (int index = 0; index < calls.Count; index++)
            {
                results[index] = await this._toolInvoker
                    .InvokeAsync(calls[index], state.Tools, state.Session, state.Sink, state.ApprovalPolicy, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // 结果始终按模型调用顺序回填，保证工具消息与 FunctionCall 的 CallId 一一对应。
        foreach (FunctionResultContent result in results)
        {
            var toolMessage = new ChatMessage(ChatRole.Tool);
            toolMessage.Contents.Add(result);
            this.Append(state, toolMessage);
            state.ApiMessages.Add(toolMessage);
            await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>把新消息写入会话历史，保证取消/崩溃时历史仍然完整。</summary>
    private void Append(RunState state, ChatMessage message)
    {
        ChatMessage clone = message.Clone();
        state.Produced.Add(clone);
        state.Session.ChatHistory.Add(clone.Clone());
    }

    /// <summary>流式输出中断时，把已展示给用户的部分助手文本（含思考）补写进历史。</summary>
    private void PersistPartialAssistant(RunState state, StringBuilder streamedText, StringBuilder streamedReasoning)
    {
        if (streamedText.Length == 0 && streamedReasoning.Length == 0)
        {
            return;
        }

        var partial = new ChatMessage(ChatRole.Assistant);
        if (streamedReasoning.Length > 0)
        {
            partial.Contents.Add(new ReasoningContent(streamedReasoning.ToString()));
        }

        if (streamedText.Length > 0)
        {
            partial.Contents.Add(new TextContent(streamedText.ToString()));
        }

        this.Append(state, partial);
    }

    private async Task CheckpointAsync(RunState state, CancellationToken cancellationToken)
    {
        if (state.Checkpoint is null)
        {
            return;
        }

        try
        {
            state.Session.UpdatedAt = DateTimeOffset.UtcNow;
            await state.Checkpoint(state.Session, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.Sink.Emit(new WarningEvent($"会话检查点保存失败：{ex.Message}"));
        }
    }

    private async Task<AgentResponse> CompleteRunAsync(RunState state, ChatFinishReason? finishReason, CancellationToken cancellationToken)
    {
        state.Session.UpdatedAt = DateTimeOffset.UtcNow;

        // 1. 历史压缩，避免上下文无限增长
        if (this._options.EnableCompaction)
        {
            await this.CompactAsync(state.Session, state.Sink, cancellationToken).ConfigureAwait(false);
        }

        var response = new AgentResponse(state.Produced, finishReason, state.Usage);

        // 2. 回调上下文提供器，允许它们根据结果更新状态
        foreach (AIContextProvider provider in this._options.ContextProviders)
        {
            try
            {
                await provider.InvokedAsync(
                    new InvokedContext(this, state.Session, new AIContext { Instructions = state.ChatOptions.Instructions }, state.Produced, response),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state.Sink.Emit(new WarningEvent($"上下文提供器 {provider.GetType().Name} 收尾失败：{ex.Message}"));
            }
        }

        await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);

        state.Sink.Emit(new RunCompletedEvent(
            this.Id,
            state.Session.SessionId,
            state.Iterations,
            state.ToolCallCount,
            state.Stopwatch.Elapsed,
            state.Usage));

        this._logger.Debug(
            "agent",
            $"运行结束：iterations={state.Iterations} toolCalls={state.ToolCallCount} " +
            $"tokens={state.Usage.InputTokens}/{state.Usage.OutputTokens} 历史={state.Session.ChatHistory.Count} 条");

        return response;
    }

    private async Task CompactAsync(AgentSession session, IAgentEventSink sink, CancellationToken cancellationToken)
    {
        int before = session.ChatHistory.Count;
        CompactionOutcome outcome = await this._compactionStrategy
            .CompactAsync(session, this._chatClient, this._compactionPreferences, cancellationToken)
            .ConfigureAwait(false);

        if (outcome.RemovedMessages > 0)
        {
            sink.Emit(new CompactionEvent(outcome.RemovedMessages, outcome.RemainingMessages));
            this._logger.Info(
                "compaction",
                $"历史已压缩（{this._compactionStrategy.Name}）：移除 {outcome.RemovedMessages} 条，" +
                $"剩余 {outcome.RemainingMessages} 条，约 {session.EstimateTokenCount()} tokens" +
                (outcome.Summarized ? "（已生成摘要）" : string.Empty));
        }
        else if (before == 0)
        {
            this._logger.Debug("compaction", "空历史，跳过压缩。");
        }
    }

    private static void Merge(AIContext target, AIContext extra)
    {
        if (!string.IsNullOrWhiteSpace(extra.Instructions))
        {
            target.Instructions = CombineInstructions(target.Instructions, extra.Instructions);
        }

        if (extra.Messages is { Count: > 0 })
        {
            var merged = target.Messages?.ToList() ?? new List<ChatMessage>();
            merged.InsertRange(0, extra.Messages);
            target.Messages = merged;
        }

        if (extra.Tools is { Count: > 0 })
        {
            target.Tools ??= new List<AITool>();
            foreach (AITool tool in extra.Tools)
            {
                target.Tools.Add(tool);
            }
        }
    }

    private static string CombineInstructions(string? first, string? second)
    {
        bool hasFirst = !string.IsNullOrWhiteSpace(first);
        bool hasSecond = !string.IsNullOrWhiteSpace(second);
        return (hasFirst, hasSecond) switch
        {
            (true, true) => first + "\n\n" + second,
            (true, false) => first!,
            (false, true) => second!,
            _ => string.Empty,
        };
    }

    private sealed class RunState
    {
        public required AgentSession Session { get; init; }

        public required IAgentEventSink Sink { get; init; }

        public required ChatOptions ChatOptions { get; init; }

        public required List<AITool> Tools { get; init; }

        public required List<ChatMessage> ApiMessages { get; init; }

        public required List<ChatMessage> Produced { get; init; }

        public required int MaxIterations { get; init; }

        public required int MaxToolCalls { get; init; }

        public required Stopwatch Stopwatch { get; init; }

        public IToolApprovalPolicy? ApprovalPolicy { get; init; }

        public Func<IReadOnlyList<ChatMessage>>? MessageProvider { get; init; }

        public Func<AgentSession, CancellationToken, Task>? Checkpoint { get; init; }

        public UsageDetails Usage { get; set; } = new(0, 0);

        public int ToolCallCount { get; set; }

        public int Iterations { get; set; }

        public int InjectedCount { get; set; }
    }
}
