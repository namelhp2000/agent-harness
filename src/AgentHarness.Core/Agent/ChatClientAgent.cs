using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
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

    /// <summary>
    /// 单轮运行的墙钟预算；&gt; 0 时在每次模型调用与工具批次之间做协作式检查，
    /// 超时后正常收尾并保留已产生的消息与检查点。0 表示不限制。
    /// </summary>
    public TimeSpan MaxRunDuration { get; set; } = TimeSpan.Zero;

    /// <summary>只读工具的重试次数。</summary>
    public int ToolMaxRetries { get; set; }

    /// <summary>工具沙箱实现；为空时命令/脚本类工具使用各自的默认进程沙箱。</summary>
    public IToolSandbox? Sandbox { get; set; }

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

    /// <summary>运行/工具扩展点（默认关闭，由宿主配置显式启用）。</summary>
    public HookRunner? Hooks { get; set; }

    /// <summary>文件快照跟踪器兜底（Web 宿主按会话注入，CLI 可直接设置）。</summary>
    public IFileChangeTracker? FileChangeTracker { get; set; }

    /// <summary>超长工具结果 spill 存储；为空表示只做内存截断（旧行为）。</summary>
    public ToolResultSpillStore? ResultSpillStore { get; set; }

    /// <summary>
    /// 稳定 system head：稳定指令/项目规则放前缀，动态上下文（时间、仓库地图、技能清单等）后置。
    /// 默认开启；关闭时退回“按提供器顺序拼接”的旧行为。
    /// </summary>
    public bool EnableStableSystemPrompt { get; set; } = true;

    /// <summary>是否在模型请求中携带 prompt cache key（仅 provider 支持时生效）。</summary>
    public bool EnablePromptCacheKey { get; set; }

    /// <summary>prompt cache key 前缀；为空时使用 <c>harness-{agentName}</c>。</summary>
    public string? PromptCacheKeyPrefix { get; set; }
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

    /// <summary>每次模型调用前实际生效的上下文预算（已按模型窗口钳制）。</summary>
    private readonly int _contextBudget;

    /// <summary>上一次稳定前缀的哈希：用于观测前缀是否变化（缓存友好性）。</summary>
    private string? _lastPromptPrefixHash;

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
            Hooks = this._options.Hooks,
            FileChangeTracker = this._options.FileChangeTracker,
            Sandbox = this._options.Sandbox,
            SpillStore = this._options.ResultSpillStore,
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

        this._contextBudget = this._options.CompactionTokenBudget;
        if (this._options.CompactionContextWindowTokens > 0)
        {
            int window = Math.Max(
                1000,
                this._options.CompactionContextWindowTokens -
                (this._options.ChatOptions.MaxOutputTokens ?? 0) -
                this._options.CompactionReserveTokens);
            this._contextBudget = Math.Min(this._contextBudget, window);
        }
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

        while (state.Iterations < state.MaxIterations || this.ShouldRunGraceCall(state, finishReason))
        {
            bool graceCall = state.Iterations >= state.MaxIterations;
            if (graceCall)
            {
                state.GraceCallUsed = true;
                state.Sink.Emit(new WarningEvent(
                    $"达到最大模型迭代次数 {state.MaxIterations}，追加一次不调用工具的收尾请求。"));
                // 收尾请求只让模型总结已有结果，不再开放工具，避免继续扩大副作用。
                state.ChatOptions.Tools.Clear();
                state.Tools.Clear();
            }

            // 运行级时间预算：在模型调用与工具批次之间协作式检查，超时后正常收尾（保留历史与检查点）。
            if (this.IsRunBudgetExceeded(state, options?.MaxDuration))
            {
                finishReason = ChatFinishReason.Error;
                break;
            }

            // 反问前置闸门：只在新输入的第一轮、且规则命中时执行；命中后本轮不调用模型。
            if (state.Iterations == 0 &&
                await this.RunPreflightElicitationAsync(state, cancellationToken).ConfigureAwait(false))
            {
                finishReason = ChatFinishReason.Stop;
                break;
            }

            state.Iterations++;
            this.InjectMessages(state);
            await this.EnsureContextBudgetAsync(state, cancellationToken).ConfigureAwait(false);

            ChatResponse response;
            for (int attempt = 1; ; attempt++)
            {
                this.EmitModelRequest(state, attempt, graceCall);
                try
                {
                    response = await this._chatClient
                        .GetResponseAsync(state.ApiMessages, state.ChatOptions, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (!await this.TryRecoverFromContextOverflowAsync(state, ex, cancellationToken).ConfigureAwait(false))
                    {
                        throw;
                    }
                }
            }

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
            // 强制 persist-before-execute：先落盘含 tool_calls 的助手消息，再执行工具。
            if (!await this.PersistBeforeToolExecutionAsync(state, calls, cancellationToken).ConfigureAwait(false))
            {
                finishReason = ChatFinishReason.Error;
                break;
            }

            if (!await this.HandleToolCallsAsync(state, calls, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }

        if (state.Iterations >= state.MaxIterations && !state.GraceCallUsed)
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

        while (state.Iterations < state.MaxIterations || this.ShouldRunGraceCall(state, finishReason))
        {
            bool graceCall = state.Iterations >= state.MaxIterations;
            if (graceCall)
            {
                state.GraceCallUsed = true;
                state.Sink.Emit(new WarningEvent(
                    $"达到最大模型迭代次数 {state.MaxIterations}，追加一次不调用工具的收尾请求。"));
                state.ChatOptions.Tools.Clear();
                state.Tools.Clear();
            }

            // 运行级时间预算：在模型调用与工具批次之间协作式检查，超时后正常收尾（保留历史与检查点）。
            if (this.IsRunBudgetExceeded(state, options?.MaxDuration))
            {
                finishReason = ChatFinishReason.Error;
                break;
            }

            // 反问前置闸门：只在新输入的第一轮、且规则命中时执行；命中后本轮不调用模型。
            if (state.Iterations == 0 &&
                await this.RunPreflightElicitationAsync(state, cancellationToken).ConfigureAwait(false))
            {
                finishReason = ChatFinishReason.Stop;
                break;
            }

            state.Iterations++;
            this.InjectMessages(state);
            await this.EnsureContextBudgetAsync(state, cancellationToken).ConfigureAwait(false);

            var updates = new List<ChatResponseUpdate>();
            var streamedText = new StringBuilder();
            var streamedReasoning = new StringBuilder();
            bool interrupted = false;
            int attempt = 0;
            while (true)
            {
                attempt++;
                updates.Clear();
                streamedText.Clear();
                streamedReasoning.Clear();
                bool streamCompleted = false;
                bool incompleteStream = false;
                bool sawFinishReason = false;
                bool retry = false;
                this.EmitModelRequest(state, attempt, graceCall);

                // C# 不允许在带 catch 的 try 中 yield：手动推进枚举器，
                // 只把 MoveNext 放进 try，产出增量放在 catch 之外。
                try
                {
                    await using (var enumerator = this._chatClient
                        .GetStreamingResponseAsync(state.ApiMessages, state.ChatOptions, cancellationToken)
                        .WithCancellation(cancellationToken)
                        .GetAsyncEnumerator())
                    {
                        while (true)
                        {
                            ChatResponseUpdate update;
                            try
                            {
                                if (!await enumerator.MoveNextAsync())
                                {
                                    // 只有收到 finish_reason 才算正常结束；EOF 而没有结束标记说明连接中断，
                                    // 否则半截回答会被当作成功结果写回历史，用户无法察觉内容缺失。
                                    if (!sawFinishReason && updates.Count > 0)
                                    {
                                        incompleteStream = true;
                                    }

                                    streamCompleted = !incompleteStream;
                                    break;
                                }

                                update = enumerator.Current;
                                sawFinishReason |= update.FinishReason is not null;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                // 已经向前端产出内容后不能再重试，否则会出现重复文本；只处理「尚未产出」的超限。
                                bool canRecover = updates.Count == 0 &&
                                                  streamedText.Length == 0 &&
                                                  streamedReasoning.Length == 0;
                                if (!canRecover ||
                                    !await this.TryRecoverFromContextOverflowAsync(state, ex, cancellationToken).ConfigureAwait(false))
                                {
                                    throw;
                                }

                                retry = true;
                                break;
                            }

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
                    }
                }
                finally
                {
                    // 客户端停止/断流时把已输出的部分回复写回历史，避免界面有内容但刷新后丢失。
                    if (!streamCompleted)
                    {
                        this.PersistPartialAssistant(state, streamedText, streamedReasoning);
                    }
                }

                if (streamCompleted)
                {
                    break;
                }

                if (retry)
                {
                    continue;
                }

                interrupted = incompleteStream;
                break;
            }

            if (interrupted)
            {
                string message = "模型流式响应在收到结束标记前中断（连接可能已断开），已保留部分输出。";
                state.Sink.Emit(new WarningEvent(message));
                throw new InvalidOperationException(message);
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
            // 强制 persist-before-execute：先落盘含 tool_calls 的助手消息，再执行工具。
            if (!await this.PersistBeforeToolExecutionAsync(state, calls, cancellationToken).ConfigureAwait(false))
            {
                finishReason = ChatFinishReason.Error;
                break;
            }

            if (!await this.HandleToolCallsAsync(state, calls, cancellationToken).ConfigureAwait(false))
            {
                break;
            }
        }

        if (state.Iterations >= state.MaxIterations && !state.GraceCallUsed)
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
        string? initialMode = AgentModeProvider.NormalizeMode(this._options.InitialMode);
        if (initialMode is not null &&
            !string.Equals(initialMode, AgentModeProvider.ExecuteMode, StringComparison.Ordinal) &&
            !actualSession.StateBag.TryGetValue(AgentModeProvider.StateKey, out _))
        {
            actualSession.StateBag.SetValue(
                AgentModeProvider.StateKey,
                new AgentModeState { Mode = initialMode });
        }

        // 事件旁路计数：统一在一条链路上统计工具状态，避免每个调用点自己维护计数。
        var counter = new ToolStatusCounter();
        IAgentEventSink sink = new CountingEventSink(options?.EventSink ?? NullAgentEventSink.Instance, counter);
        var stopwatch = Stopwatch.StartNew();
        sink.Emit(new RunStartedEvent(this.Id, actualSession.SessionId, actualSession.ChatHistory.Count));

        // run_start hook：失败策略为 abort 时直接终止本次运行（默认 ignore，仅审计）。
        if (this._options.Hooks is { Enabled: true } startHooks)
        {
            try
            {
                await startHooks.RunAsync(
                        "run_start",
                        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["agent"] = this.Id,
                            ["session_id"] = actualSession.SessionId,
                            ["history"] = actualSession.ChatHistory.Count.ToString(),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HookAbortedException ex)
            {
                sink.Emit(new WarningEvent(ex.Message));
                throw new InvalidOperationException(ex.Message, ex);
            }
        }

        List<ChatMessage> inputMessages = messages.Select(m => m.Clone()).ToList();

        // 输入消息立即进入会话历史：即使本轮异常/取消，用户输入也不会丢，且支持逐步持久化。
        foreach (ChatMessage input in inputMessages)
        {
            actualSession.ChatHistory.Add(input.Clone());
        }

        // 历史修复：上一轮可能因工具调用超限/取消/进程退出留下「有调用无结果」的助手消息，
        // 这类历史会被 OpenAI 兼容接口整体拒绝，必须在装配前补齐，保证会话可重放。
        int repaired = SessionHistoryRepair.Repair(actualSession.ChatHistory);
        if (repaired > 0)
        {
            sink.Emit(new WarningEvent($"已为 {repaired} 个未回填的工具调用补写错误结果，保证历史可重放。"));
            this._logger.Warn("agent", $"会话 {actualSession.SessionId} 补齐 {repaired} 个悬空工具调用结果");
        }

        var context = new AIContext
        {
            Messages = actualSession.ChatHistory.Select(m => m.Clone()).ToList(),
            Tools = this._options.Tools.ToList(),
        };

        // 1. 上下文提供器依次注入指令 / 消息 / 工具。
        //    稳定提供器（项目规则等）进入前缀，动态提供器统一后置，避免每轮改动 system 前缀。
        var stableSections = new List<string>();
        if (!string.IsNullOrWhiteSpace(this._options.Instructions))
        {
            stableSections.Add(this._options.Instructions);
        }

        var dynamicSections = new List<(string Name, string Text)>();
        foreach (AIContextProvider provider in this._options.ContextProviders)
        {
            try
            {
                AIContext extra = await provider
                    .InvokingAsync(new InvokingContext(this, actualSession, context), cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(extra.Instructions))
                {
                    if (provider.IsStableContext)
                    {
                        stableSections.Add(extra.Instructions);
                    }
                    else
                    {
                        dynamicSections.Add((DisplayName(provider), extra.Instructions));
                    }

                    // 指令已单独收集，避免 Merge 再按旧顺序拼接。
                    extra.Instructions = null;
                }

                Merge(context, extra);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sink.Emit(new WarningEvent($"上下文提供器 {provider.GetType().Name} 执行失败：{ex.Message}"));
            }
        }

        SystemPromptComposition composition = SystemPromptComposer.Compose(
            stableSections,
            dynamicSections,
            this._options.EnableStableSystemPrompt);
        context.Instructions = composition.Text;
        bool prefixChanged = !string.Equals(this._lastPromptPrefixHash, composition.PrefixHash, StringComparison.Ordinal);
        this._lastPromptPrefixHash = composition.PrefixHash;
        sink.Emit(new SystemPromptEvent(
            composition.PrefixHash,
            prefixChanged,
            composition.StableChars,
            composition.DynamicChars,
            composition.DynamicSections));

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
        if (this._options.EnablePromptCacheKey && string.IsNullOrWhiteSpace(chatOptions.PromptCacheKey))
        {
            string prefix = string.IsNullOrWhiteSpace(this._options.PromptCacheKeyPrefix)
                ? "harness-" + this.Name
                : this._options.PromptCacheKeyPrefix.Trim();
            chatOptions.PromptCacheKey = prefix + "-" + composition.PrefixHash;
        }

        // 用户等待时钟挂到会话服务上，ask_user 与审批中间件都能拿到同一个实例并暂停预算。
        var userWait = new UserWaitClock();
        actualSession.Services[typeof(UserWaitClock)] = userWait;

        var runState = new RunState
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
            RunOptions = options,
            Elicitation = options?.Elicitation,
            InputText = string.Join("\n", inputMessages
                .Where(message => !string.IsNullOrWhiteSpace(message.Text))
                .Select(message => message.Text.Trim())),
            InputMessageCount = inputMessages.Count(message => !string.IsNullOrWhiteSpace(message.Text)),
            Stopwatch = stopwatch,
            Counter = counter,
            UserWait = userWait,
            RequirePersistenceBeforeTools = options?.RequirePersistenceBeforeToolExecution ?? true,
        };

        // 工具路径（ask_user）在挂起前需要主动落一次检查点：把宿主提供的持久化回调交给反问问选项。
        if (runState.Elicitation is { } runElicitation)
        {
            runElicitation.CheckpointAsync = ct => this.CheckpointAsync(runState, ct);
        }

        return runState;
    }

    /// <summary>
    /// 前置反问：用确定性规则判断「动作明确但对象缺失」，命中时把问题写入会话并挂起等待。
    /// 返回值表示本轮是否应直接结束（未回答 / 超时 / 跳过）。
    /// </summary>
    private async Task<bool> RunPreflightElicitationAsync(RunState state, CancellationToken cancellationToken)
    {
        if (state.PreflightChecked)
        {
            return false;
        }

        state.PreflightChecked = true;
        ElicitationRunOptions? elicitation = state.Elicitation;
        if (elicitation is not { Preflight: true } ||
            !elicitation.IsActive ||
            state.InputMessageCount == 0 ||
            string.IsNullOrWhiteSpace(state.InputText))
        {
            return false;
        }

        ElicitationRequest? request = ElicitationDetector.Detect(
            state.InputText,
            elicitation.Rules,
            elicitation.TimeoutSeconds);
        if (request is null)
        {
            return false;
        }

        // 问题先进入历史：即使等待中被取消/刷新，用户重新打开会话仍能看到问过什么。
        ChatMessage question = ChatMessage.Assistant(request.Question);
        this.Append(state, question);
        state.ApiMessages.Add(question.Clone());
        state.Sink.Emit(new TextDeltaEvent(request.Question));
        await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);

        ElicitationTicket ticket = elicitation.Broker!.Begin(request, state.Session, state.Sink);

        // pending 记录写入 StateBag 后再落一次检查点，保证进程异常时仍可恢复。
        await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);

        ElicitationAnswer? answer;
        using (state.UserWait.Pause())
        {
            answer = await elicitation.Broker
                .WaitAsync(ticket, cancellationToken)
                .ConfigureAwait(false);
        }

        if (answer is null)
        {
            state.Sink.Emit(new WarningEvent("未收到澄清回答，已结束本轮；可直接回复补充信息继续。"));
            return true;
        }

        ChatMessage answerMessage = ChatMessage.User(
            ElicitationValidation.ComposeAnswerText(request, answer));
        this.Append(state, answerMessage);
        state.ApiMessages.Add(answerMessage.Clone());
        await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);
        return false;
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
            // 超限时必须为每个调用补一条错误结果：助手消息已携带 FunctionCalls 写入历史，
            // 若缺少 tool 消息，下一次请求会被模型服务以「tool_calls 后缺少 tool 消息」拒绝。
            string message = $"错误：达到本轮工具调用上限 {state.MaxToolCalls}，该调用未执行。请缩小任务范围或直接总结当前结果。";
            state.Sink.Emit(new WarningEvent($"达到工具调用上限 {state.MaxToolCalls}，本批 {calls.Count} 个调用未执行。"));
            foreach (FunctionCallContent call in calls)
            {
                state.Sink.Emit(new ToolCallCompletedEvent(call.CallId, call.Name, true, message, TimeSpan.Zero)
                {
                    ResultText = message,
                    Status = ToolCallStatus.LimitExceeded,
                    ErrorCode = ToolErrorCodes.ToolCallLimit,
                    ResultChars = message.Length,
                });
                var toolMessage = new ChatMessage(ChatRole.Tool);
                toolMessage.Contents.Add(new FunctionResultContent(call.CallId, call.Name, message, isError: true));
                this.Append(state, toolMessage);
                state.ApiMessages.Add(toolMessage);
            }

            await this.CheckpointAsync(state, cancellationToken).ConfigureAwait(false);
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
            await this.InvokeBatchAsync(state, calls, results, parallel, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            for (int index = 0; index < calls.Count; index++)
            {
                results[index] = await this._toolInvoker
                    .InvokeAsync(calls[index], state.Tools, state.Session, state.Sink, state.ApprovalPolicy, cancellationToken, state.RunOptions)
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

    /// <summary>
    /// 并行批次：限制并发度，并在调用方取消时等待所有在途调用结算后再向上抛出，
    /// 避免「已取消但仍后台写会话」的任务泄漏。
    /// </summary>
    private async Task InvokeBatchAsync(
        RunState state,
        List<FunctionCallContent> calls,
        FunctionResultContent[] results,
        int parallel,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(parallel, parallel);
        Task[] tasks = calls.Select(async (call, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await this._toolInvoker
                    .InvokeAsync(call, state.Tools, state.Session, state.Sink, state.ApprovalPolicy, cancellationToken, state.RunOptions)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 取消是预期路径：结果留给历史修复兜底，这里只保证任务正常结束。
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ToolInvoker 已把工具异常转成结果；这里兜底防止单个任务异常导致整批结果丢失。
            await Task.WhenAll(tasks.Where(task => !task.IsCompleted)).ConfigureAwait(false);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        for (int index = 0; index < results.Length; index++)
        {
            if (results[index] is not null)
            {
                continue;
            }

            FunctionCallContent call = calls[index];
            const string message = "错误：工具调用未产生结果（并发批次被中断），请重试。";
            state.Sink.Emit(new ToolCallCompletedEvent(call.CallId, call.Name, true, message, TimeSpan.Zero)
            {
                ResultText = message,
                Status = ToolCallStatus.Failed,
                ErrorCode = ToolErrorCodes.ToolError,
                ResultChars = message.Length,
            });
            results[index] = new FunctionResultContent(call.CallId, call.Name, message, isError: true);
        }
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

    private async Task<bool> CheckpointAsync(RunState state, CancellationToken cancellationToken, bool strict = false)
    {
        if (state.Checkpoint is null)
        {
            return true;
        }

        try
        {
            state.Session.UpdatedAt = DateTimeOffset.UtcNow;
            await state.Checkpoint(state.Session, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.Sink.Emit(new WarningEvent(
                strict
                    ? $"会话持久化失败（强制模式）：{ex.Message}"
                    : $"会话检查点保存失败：{ex.Message}"));
            return false;
        }
    }

    /// <summary>
    /// 工具执行前的强制持久化：助手消息（含 tool_calls）必须先落盘；
    /// 失败时本轮不再执行任何工具，并为每个调用补错误结果，保证历史可重放。
    /// </summary>
    private async Task<bool> PersistBeforeToolExecutionAsync(
        RunState state,
        IReadOnlyList<FunctionCallContent> calls,
        CancellationToken cancellationToken)
    {
        if (!state.RequirePersistenceBeforeTools || state.Checkpoint is null)
        {
            return true;
        }

        // 用 None 而不是运行令牌：取消不能成为“跳过持久化再执行工具”的理由。
        bool saved = await this.CheckpointAsync(state, CancellationToken.None, strict: true).ConfigureAwait(false);
        if (saved)
        {
            return true;
        }

        state.PersistenceFailed = true;
        state.TerminationReason = RunTerminationReasons.SessionPersistenceFailed;
        this._logger.Warn(
            "agent",
            $"会话 {state.Session.SessionId} 工具执行前持久化失败，本轮中止（{calls.Count} 个调用未执行）。");
        state.Sink.Emit(new SessionPersistenceFailedEvent(
            this.Id,
            state.Session.SessionId,
            "会话持久化失败：已中止本轮，未执行任何工具。请检查数据库/磁盘后重试。",
            "checkpoint_before_tool",
            calls.Count));

        const string message = "错误：会话持久化失败，本次工具调用未执行。";
        foreach (FunctionCallContent call in calls)
        {
            state.Sink.Emit(new ToolCallCompletedEvent(call.CallId, call.Name, true, message, TimeSpan.Zero)
            {
                ResultText = message,
                Status = ToolCallStatus.Failed,
                ErrorCode = ToolErrorCodes.ToolError,
                ResultChars = message.Length,
            });
            var toolMessage = new ChatMessage(ChatRole.Tool);
            toolMessage.Contents.Add(new FunctionResultContent(call.CallId, call.Name, message, isError: true));
            this.Append(state, toolMessage);
            state.ApiMessages.Add(toolMessage);
        }

        return false;
    }

    private async Task<AgentResponse> CompleteRunAsync(RunState state, ChatFinishReason? finishReason, CancellationToken cancellationToken)
    {
        state.Session.UpdatedAt = DateTimeOffset.UtcNow;

        // 1. 历史压缩，避免上下文无限增长
        if (this._options.EnableCompaction)
        {
            await this.CompactAsync(state.Session, state.Sink, "run_end", cancellationToken, state: state).ConfigureAwait(false);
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

        // run_end hook：运行已结束，失败只记录审计，不再影响结果。
        if (this._options.Hooks is { Enabled: true } endHooks)
        {
            try
            {
                await endHooks.RunAsync(
                        "run_end",
                        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["agent"] = this.Id,
                            ["session_id"] = state.Session.SessionId,
                            ["iterations"] = state.Iterations.ToString(),
                            ["tool_calls"] = state.ToolCallCount.ToString(),
                            ["ok"] = "true",
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state.Sink.Emit(new WarningEvent($"run_end hook 执行失败：{ex.Message}"));
            }
        }

        state.Sink.Emit(new RunCompletedEvent(
            this.Id,
            state.Session.SessionId,
            state.Iterations,
            state.ToolCallCount,
            state.Stopwatch.Elapsed,
            state.Usage)
        {
            ContextTokens = state.Session.EstimateTokenCount(),
            ContextBudget = this._contextBudget,
            TimedOut = state.TimedOut,
            ToolStatusCounts = state.Counter.Snapshot(),
            OverflowRecovered = state.OverflowRecovered,
            Compactions = state.Compactions,
            TerminationReason = state.PersistenceFailed
                ? RunTerminationReasons.SessionPersistenceFailed
                : state.TimedOut
                    ? RunTerminationReasons.Timeout
                    : RunTerminationReasons.Completed,
            Succeeded = !state.PersistenceFailed && !state.TimedOut,
        });

        this._logger.Debug(
            "agent",
            $"运行结束：iterations={state.Iterations} toolCalls={state.ToolCallCount} " +
            $"tokens={state.Usage.InputTokens}/{state.Usage.OutputTokens} 历史={state.Session.ChatHistory.Count} 条" +
            (state.TimedOut ? "（已达运行时间预算）" : string.Empty));

        return response;
    }

    /// <summary>
    /// 运行级时间预算检查：只做协作式判断（发生在两次模型调用之间），
    /// 不强行取消在途工具——单次调用的上限由工具超时与模型客户端超时负责。
    /// </summary>
    private bool IsRunBudgetExceeded(RunState state, TimeSpan? overrideDuration)
    {
        // 运行选项显式给出预算时以它为准（含 0/负值 = 本轮不限制），
        // 只有完全未提供时才回退到智能体自身的 MaxRunDuration。
        TimeSpan budget = overrideDuration ?? this._options.MaxRunDuration;
        // 等待用户（反问/审批）期间暂停计时：1 小时预算只覆盖真正的处理时间。
        TimeSpan elapsed = state.Stopwatch.Elapsed - state.UserWait.Waited;
        if (budget <= TimeSpan.Zero || elapsed < budget)
        {
            return false;
        }

        state.TimedOut = true;
        string budgetText = FormatDuration(budget);
        state.Sink.Emit(new WarningEvent(
            $"本轮运行已超过时间预算 {budgetText}，已停止继续调用模型；" +
            "已产生的消息与检查点保留，可发送新消息继续。"));
        this._logger.Warn("agent", $"会话 {state.Session.SessionId} 达到运行时间预算 {budgetText}，提前收尾。");
        return true;
    }

    private static string FormatDuration(TimeSpan value)
        => value.TotalSeconds >= 1 ? $"{value.TotalSeconds:0}s" : $"{value.TotalMilliseconds:0}ms";

    /// <summary>本轮请求的估算 token 明细：消息 + 系统指令 + 工具描述与 schema。</summary>
    private ContextUsage MeasureRequest(RunState state)
    {
        int messages = state.ApiMessages.Sum(message => message.EstimateTokenCount());
        int instructions = Abstractions.Text.TokenEstimator.Estimate(state.ChatOptions.Instructions);
        int tools = 0;
        foreach (AITool tool in state.Tools)
        {
            tools += Abstractions.Text.TokenEstimator.Estimate(tool.Description) +
                     Abstractions.Text.TokenEstimator.Estimate(tool.JsonSchema.GetRawText());
        }

        return new ContextUsage(messages, instructions, tools);
    }

    /// <summary>发出模型请求事件，并附带本轮上下文预算明细（前端与审计据此展示占用）。</summary>
    private void EmitModelRequest(RunState state, int attempt = 1, bool graceCall = false)
    {
        ContextUsage usage = this.MeasureRequest(state);
        state.Sink.Emit(new ModelRequestEvent(
            state.Iterations,
            state.ApiMessages.Count,
            state.Tools.Count,
            state.Tools.Select(tool => tool.Name).ToList())
        {
            EstimatedTokens = usage.Total,
            ContextBudget = this._contextBudget,
            MessageTokens = usage.Messages,
            InstructionsTokens = usage.Instructions,
            ToolTokens = usage.Tools,
            Attempt = attempt,
            GraceCall = graceCall,
        });
    }

    /// <summary>
    /// 迭代上限后的唯一一次收尾调用：只有在上一轮确实产生了工具调用时才需要，
    /// 让模型有机会基于已有工具结果给出最终答案（对应 hermes 的 one-turn grace call）。
    /// </summary>
    private bool ShouldRunGraceCall(RunState state, ChatFinishReason? finishReason)
        => !state.GraceCallUsed &&
           state.Iterations >= state.MaxIterations &&
           finishReason == ChatFinishReason.ToolCalls;

    /// <summary>
    /// 模型明确返回上下文超限时：强制压缩一次并允许当前请求重试一次。
    /// 只在可识别错误且压缩确实减少了上下文时返回 true，否则保留原异常向上抛出。
    /// </summary>
    private async Task<bool> TryRecoverFromContextOverflowAsync(
        RunState state,
        Exception error,
        CancellationToken cancellationToken)
    {
        if (state.OverflowRecoveryUsed ||
            !this._options.EnableCompaction ||
            this._contextBudget <= 0 ||
            !ContextOverflowDetector.IsContextOverflow(error))
        {
            return false;
        }

        state.OverflowRecoveryUsed = true;
        int before = state.Session.EstimateTokenCount();
        state.Sink.Emit(new WarningEvent(
            $"模型报告上下文超限（约 {before} tokens），正在强制压缩历史并重试一次。"));

        CompactionOutcome outcome = await this.CompactAsync(
            state.Session,
            state.Sink,
            "context_overflow",
            cancellationToken,
            force: true,
            state: state).ConfigureAwait(false);

        if (state.Session.EstimateTokenCount() >= before && outcome.RemovedMessages == 0)
        {
            state.Sink.Emit(new WarningEvent("强制压缩未能缩减上下文，已放弃重试并返回原始模型错误。"));
            return false;
        }

        state.OverflowRecovered = true;
        // 请求视图必须与压缩后的持久化历史一致，避免重试再次发送旧消息。
        state.ApiMessages = state.Session.ChatHistory.Select(message => message.Clone()).ToList();
        state.Sink.Emit(new WarningEvent(
            $"上下文已压缩到约 {state.Session.EstimateTokenCount()} tokens，正在重试模型请求。"));
        return true;
    }

    /// <summary>
    /// 运行中上下文保护：每次模型调用前检查预算，超限先压缩会话历史再重建本轮请求消息。
    /// 只依赖整轮结束压缩时，单轮内的大量工具输出会直接击穿模型窗口，导致本轮请求失败且结果丢失。
    /// </summary>
    private async Task EnsureContextBudgetAsync(RunState state, CancellationToken cancellationToken)
    {
        if (!this._options.EnableCompaction || this._contextBudget <= 0)
        {
            return;
        }

        int estimate = this.MeasureRequest(state).Total;
        if (estimate <= this._contextBudget)
        {
            return;
        }

        int before = state.Session.ChatHistory.Count;
        state.Sink.Emit(new WarningEvent(
            $"上下文估算约 {estimate} tokens，超过预算 {this._contextBudget}，本次模型调用前先压缩历史。"));
        await this.CompactAsync(state.Session, state.Sink, "context_budget", cancellationToken, state: state).ConfigureAwait(false);

        if (state.Session.ChatHistory.Count != before)
        {
            // 历史已变更：用压缩后的会话历史重建本轮请求，保证请求与持久化状态一致。
            state.ApiMessages = state.Session.ChatHistory.Select(message => message.Clone()).ToList();
        }

        if (this.MeasureRequest(state).Total > this._contextBudget)
        {
            // 压缩后仍超预算（例如单条工具结果过大）：只截断本次请求，不改写会话历史。
            int trimmed = TrimOversizedToolResults(state.ApiMessages, Math.Max(2000, this._contextBudget / 8));
            if (trimmed > 0)
            {
                state.Sink.Emit(new WarningEvent($"仍有 {trimmed} 条工具结果过大，已在本次请求中截断。"));
            }
        }
    }

    /// <summary>仅在请求副本上截断超长工具结果，避免改写会话历史。</summary>
    private static int TrimOversizedToolResults(List<ChatMessage> messages, int perResultChars)
    {
        int trimmed = 0;
        foreach (ChatMessage message in messages)
        {
            for (int index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is not FunctionResultContent result ||
                    result.Result.Length <= perResultChars)
                {
                    continue;
                }

                message.Contents[index] = new FunctionResultContent(
                    result.CallId,
                    result.Name,
                    Text.StructuredTruncation.CompactPreview(result.Result, perResultChars, "request_trim"),
                    result.IsError);
                trimmed++;
            }
        }

        return trimmed;
    }

    private async Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IAgentEventSink sink,
        string reason,
        CancellationToken cancellationToken,
        bool force = false,
        RunState? state = null)
    {
        int beforeMessages = session.ChatHistory.Count;
        int beforeTokens = session.EstimateTokenCount();

        // 超限恢复先做一次不调用模型的工具结果裁剪，尽量用零成本方式把请求压回窗口。
        if (force)
        {
            int pruned = CompactionHelper.PruneToolResults(
                session,
                Math.Max(500, this._contextBudget / 8));
            if (pruned > 0)
            {
                sink.Emit(new WarningEvent($"已先压缩 {pruned} 条超长工具结果（未调用模型）。"));
            }
        }

        CompactionPreferences preferences = force
            ? new CompactionPreferences
            {
                TokenBudget = this._compactionPreferences.TokenBudget,
                MinRetainedMessages = force
                    ? Math.Min(2, this._compactionPreferences.MinRetainedMessages)
                    : this._compactionPreferences.MinRetainedMessages,
                MaxSummaryChars = this._compactionPreferences.MaxSummaryChars,
                SummaryPrompt = this._compactionPreferences.SummaryPrompt,
                ToolResultThreshold = this._compactionPreferences.ToolResultThreshold,
                Force = true,
            }
            : this._compactionPreferences;

        CompactionOutcome outcome = await this._compactionStrategy
            .CompactAsync(session, this._chatClient, preferences, cancellationToken)
            .ConfigureAwait(false);

        if (outcome.RemovedMessages > 0)
        {
            if (state is not null)
            {
                state.Compactions++;
            }

            sink.Emit(new CompactionEvent(outcome.RemovedMessages, outcome.RemainingMessages)
            {
                Reason = reason,
                BeforeTokens = beforeTokens,
                AfterTokens = session.EstimateTokenCount(),
                TargetTokens = outcome.TargetTokens,
                Forced = force,
            });
            this._logger.Info(
                "compaction",
                $"历史已压缩（{this._compactionStrategy.Name}/{reason}）：移除 {outcome.RemovedMessages} 条，" +
                $"剩余 {outcome.RemainingMessages} 条，约 {session.EstimateTokenCount()} tokens" +
                (outcome.Summarized ? "（已生成摘要）" : string.Empty));
        }
        else if (beforeMessages == 0)
        {
            this._logger.Debug("compaction", "空历史，跳过压缩。");
        }

        return outcome;
    }

    /// <summary>上下文预算明细（token）。</summary>
    private readonly record struct ContextUsage(int Messages, int Instructions, int Tools)
    {
        public int Total => this.Messages + this.Instructions + this.Tools;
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

    /// <summary>动态上下文的小节名：去掉 Provider 后缀，便于阅读。</summary>
    private static string DisplayName(AIContextProvider provider)
    {
        string name = provider.GetType().Name;
        return name.EndsWith("Provider", StringComparison.Ordinal) ? name[..^8] : name;
    }

    private sealed class RunState
    {
        public required AgentSession Session { get; init; }

        public required IAgentEventSink Sink { get; init; }

        public required ChatOptions ChatOptions { get; init; }

        public required List<AITool> Tools { get; init; }

        public required List<ChatMessage> ApiMessages { get; set; }

        public required List<ChatMessage> Produced { get; init; }

        public required int MaxIterations { get; init; }

        public required int MaxToolCalls { get; init; }

        public required Stopwatch Stopwatch { get; init; }

        public IToolApprovalPolicy? ApprovalPolicy { get; init; }

        /// <summary>本 run 的等待用户时钟：反问/审批等待不计入墙钟预算。</summary>
        public required UserWaitClock UserWait { get; init; }

        public Func<IReadOnlyList<ChatMessage>>? MessageProvider { get; init; }

        public Func<AgentSession, CancellationToken, Task>? Checkpoint { get; init; }

        public AgentRunOptions? RunOptions { get; init; }

        public ElicitationRunOptions? Elicitation { get; init; }

        public string InputText { get; init; } = string.Empty;

        public int InputMessageCount { get; init; }

        public bool PreflightChecked { get; set; }

        public UsageDetails Usage { get; set; } = new(0, 0);

        public int ToolCallCount { get; set; }

        public int Iterations { get; set; }

        public int InjectedCount { get; set; }

        /// <summary>是否因运行级时间预算提前收尾。</summary>
        public bool TimedOut { get; set; }

        /// <summary>是否已经做过一次「上下文超限 → 强制压缩 → 重试」。</summary>
        public bool OverflowRecoveryUsed { get; set; }

        /// <summary>本次运行是否实际完成了超限恢复。</summary>
        public bool OverflowRecovered { get; set; }

        /// <summary>是否已经使用过迭代上限后的收尾调用。</summary>
        public bool GraceCallUsed { get; set; }

        /// <summary>本次运行实际执行的压缩次数。</summary>
        public int Compactions { get; set; }

        /// <summary>工具执行前强制持久化（落盘失败即中止本轮）。</summary>
        public bool RequirePersistenceBeforeTools { get; init; } = true;

        /// <summary>是否发生过工具执行前持久化失败。</summary>
        public bool PersistenceFailed { get; set; }

        /// <summary>运行终止原因（见 <see cref="RunTerminationReasons"/>）。</summary>
        public string? TerminationReason { get; set; }

        /// <summary>工具状态计数（由 <see cref="CountingEventSink"/> 旁路统计）。</summary>
        public required ToolStatusCounter Counter { get; init; }
    }

    /// <summary>工具状态计数器：线程安全，供并行工具批次并发写入。</summary>
    private sealed class ToolStatusCounter
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public void Record(ToolCallStatus status)
            => this._counts.AddOrUpdate(status.ToString(), 1, (_, current) => current + 1);

        public IReadOnlyDictionary<string, int> Snapshot()
            => new Dictionary<string, int>(this._counts, StringComparer.Ordinal);
    }

    /// <summary>在向下游转发事件的同时旁路统计工具状态，避免调用点各自维护计数。</summary>
    private sealed class CountingEventSink(IAgentEventSink inner, ToolStatusCounter counter) : IAgentEventSink
    {
        public void Emit(AgentEvent agentEvent)
        {
            if (agentEvent is ToolCallCompletedEvent completed)
            {
                counter.Record(completed.Status);
            }

            inner.Emit(agentEvent);
        }
    }
}
