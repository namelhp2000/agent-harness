using System.Runtime.CompilerServices;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Agent;

/// <summary>
/// 评测循环装饰器（对应 agent-framework 的 LoopAgent）：
/// 未满足成功条件时，把失败原因作为反馈重新运行，直到成功或达到最大次数。
/// 为保证“失败的回答不展示给用户”，每次尝试的事件与流式增量都会先缓冲，成功后才放行。
/// </summary>
public sealed class LoopAgent : DelegatingAIAgent
{
    private readonly LoopAgentOptions _options;
    private readonly IHarnessLogger _logger;

    public LoopAgent(AIAgent innerAgent, LoopAgentOptions options, IHarnessLogger? logger = null)
        : base(innerAgent)
    {
        this._options = options;
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public override async Task<AgentResponse> RunAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ChatMessage> current = messages;
        AgentResponse? last = null;

        for (int attempt = 1; attempt <= Math.Max(1, this._options.MaxAttempts); attempt++)
        {
            var buffer = new BufferingEventSink(options?.EventSink ?? NullAgentEventSink.Instance);
            AgentResponse response = await base.RunAsync(
                    current,
                    session,
                    Clone(options, buffer),
                    cancellationToken)
                .ConfigureAwait(false);

            last = response;
            string text = response.Text;
            if (this.IsSuccess(text, out string? reason))
            {
                buffer.Flush();
                return response;
            }

            buffer.Discard();
            this._logger.Warn("loop", $"第 {attempt} 次尝试未满足条件：{reason}");
            if (attempt < this._options.MaxAttempts)
            {
                current = [ChatMessage.User(this.BuildFeedback(reason))];
            }
        }

        return last ?? new AgentResponse([], ChatFinishReason.Stop, new UsageDetails(0, 0));
    }

    public override async IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ChatMessage> current = messages;
        List<AgentResponseUpdate> finalUpdates = [];
        BufferingEventSink? finalBuffer = null;

        for (int attempt = 1; attempt <= Math.Max(1, this._options.MaxAttempts); attempt++)
        {
            var buffer = new BufferingEventSink(options?.EventSink ?? NullAgentEventSink.Instance);
            var updates = new List<AgentResponseUpdate>();

            await foreach (AgentResponseUpdate update in base.RunStreamingAsync(
                current,
                session,
                Clone(options, buffer),
                cancellationToken).ConfigureAwait(false))
            {
                updates.Add(update);
            }

            string text = string.Concat(updates.Select(u => u.Text));
            if (this.IsSuccess(text, out string? reason))
            {
                finalUpdates = updates;
                finalBuffer = buffer;
                break;
            }

            buffer.Discard();
            this._logger.Warn("loop", $"第 {attempt} 次流式尝试未满足条件：{reason}");
            if (attempt < this._options.MaxAttempts)
            {
                current = [ChatMessage.User(this.BuildFeedback(reason))];
            }
        }

        finalBuffer?.Flush();
        foreach (AgentResponseUpdate update in finalUpdates)
        {
            yield return update;
        }
    }

    private bool IsSuccess(string text, out string? reason)
    {
        if (!string.IsNullOrWhiteSpace(this._options.SuccessContains) &&
            !text.Contains(this._options.SuccessContains, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"最终回答未包含预期内容 '{this._options.SuccessContains}'。";
            return false;
        }

        reason = null;
        return true;
    }

    private string BuildFeedback(string? reason)
        => string.IsNullOrWhiteSpace(reason)
            ? this._options.RetryPrompt
            : $"{this._options.RetryPrompt}\n{reason}";

    private static AgentRunOptions Clone(AgentRunOptions? source, IAgentEventSink sink) => new()
    {
        MaxIterations = source?.MaxIterations,
        MaxToolCalls = source?.MaxToolCalls,
        ChatOptions = source?.ChatOptions,
        EventSink = sink,
        ApprovalPolicy = source?.ApprovalPolicy,
        MessageProvider = source?.MessageProvider,
        CheckpointAsync = source?.CheckpointAsync,
    };

    /// <summary>缓冲事件：成功时按序放行，失败时直接丢弃（只保留一条警告）。</summary>
    private sealed class BufferingEventSink : IAgentEventSink
    {
        private readonly IAgentEventSink _inner;
        private readonly List<AgentEvent> _events = [];

        public BufferingEventSink(IAgentEventSink inner) => this._inner = inner;

        public void Emit(AgentEvent agentEvent) => this._events.Add(agentEvent);

        public void Flush()
        {
            foreach (AgentEvent agentEvent in this._events)
            {
                this._inner.Emit(agentEvent);
            }

            this._events.Clear();
        }

        public void Discard() => this._events.Clear();
    }
}
