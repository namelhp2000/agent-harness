using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Text;

namespace AgentHarness.Core.Agent;

/// <summary>压缩结果。</summary>
public sealed record CompactionOutcome(int RemovedMessages, int RemainingMessages, bool Summarized)
{
    /// <summary>
    /// 本次压缩计算出的目标 token 上限：始终不高于配置预算。
    /// 实际保留量可能因 MinRetainedMessages 下限而高于目标，但目标本身不会高于预算。
    /// </summary>
    public int TargetTokens { get; init; }
}

/// <summary>历史压缩策略（对应 agent-framework 的 CompactionStrategy 系列）。</summary>
public interface ICompactionStrategy
{
    string Name { get; }

    Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IChatClient chatClient,
        CompactionPreferences preferences,
        CancellationToken cancellationToken = default);
}

/// <summary>压缩参数。</summary>
public sealed class CompactionPreferences
{
    public int TokenBudget { get; set; } = 48000;

    public int MinRetainedMessages { get; set; } = 6;

    public int MaxSummaryChars { get; set; } = 2000;

    public string? SummaryPrompt { get; set; }

    /// <summary>工具结果压缩阈值（字符）。</summary>
    public int ToolResultThreshold { get; set; } = 2000;

    /// <summary>
    /// 强制压缩：忽略「当前 token 低于预算」的早退，并把目标降到预算的一半。
    /// 用于模型明确返回上下文超限后的恢复重试，属于一次性的兜底动作。
    /// </summary>
    public bool Force { get; set; }
}

public static class CompactionStrategies
{
    public const string Sliding = "sliding";
    public const string Summarize = "summarize";
    public const string ToolResults = "toolResults";
    public const string Pipeline = "pipeline";

    /// <summary>按名称创建策略；pipeline 按给定顺序串联多个策略（默认 toolResults → sliding）。</summary>
    public static ICompactionStrategy Create(string? name, IReadOnlyList<string>? pipeline = null)
    {
        if (string.Equals(name?.Trim(), Pipeline, StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<string> steps = pipeline is { Count: > 0 }
                ? pipeline
                : [ToolResults, Sliding];
            var strategies = steps
                .Where(step => !string.Equals(step?.Trim(), Pipeline, StringComparison.OrdinalIgnoreCase))
                .Select(step => Create(step))
                .ToList();

            return strategies.Count == 0 ? new SlidingWindowCompactionStrategy() : new PipelineCompactionStrategy(strategies);
        }

        return name?.Trim().ToLowerInvariant() switch
        {
            "summarize" or "summary" => new SummarizingCompactionStrategy(),
            "toolresults" or "tool-results" => new ToolResultCompactionStrategy(),
            _ => new SlidingWindowCompactionStrategy(),
        };
    }
}

/// <summary>组合策略：按声明顺序依次执行，适合“先压缩工具结果，再滑窗/摘要”的分层收敛。</summary>
public sealed class PipelineCompactionStrategy : ICompactionStrategy
{
    private readonly IReadOnlyList<ICompactionStrategy> _strategies;

    public PipelineCompactionStrategy(IEnumerable<ICompactionStrategy> strategies)
    {
        ArgumentNullException.ThrowIfNull(strategies);
        this._strategies = strategies.ToList();
        if (this._strategies.Count == 0)
        {
            throw new ArgumentException("Pipeline 至少需要一个压缩策略。", nameof(strategies));
        }
    }

    public string Name => "pipeline(" + string.Join("+", this._strategies.Select(strategy => strategy.Name)) + ")";

    public async Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IChatClient chatClient,
        CompactionPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        int removed = 0;
        int target = preferences.TokenBudget;
        bool summarized = false;
        foreach (ICompactionStrategy strategy in this._strategies)
        {
            CompactionOutcome outcome = await strategy
                .CompactAsync(session, chatClient, preferences, cancellationToken)
                .ConfigureAwait(false);
            removed += outcome.RemovedMessages;
            summarized |= outcome.Summarized;
            if (outcome.TargetTokens > 0)
            {
                target = Math.Min(target, outcome.TargetTokens);
            }
        }

        return new CompactionOutcome(removed, session.ChatHistory.Count, summarized)
        {
            TargetTokens = target,
        };
    }
}

/// <summary>
/// 上下文窗口策略：把 token 预算钳制到模型上下文窗口内（窗口 - 最大输出 - 安全余量），
/// 再委托给内层策略（对应 agent-framework 的 ContextWindowCompactionStrategy）。
/// </summary>
public sealed class ContextWindowCompactionStrategy : ICompactionStrategy
{
    private readonly ICompactionStrategy _inner;
    private readonly int _contextWindowTokens;
    private readonly int _maxOutputTokens;
    private readonly int _reserveTokens;

    public ContextWindowCompactionStrategy(
        ICompactionStrategy inner,
        int contextWindowTokens,
        int maxOutputTokens = 0,
        int reserveTokens = 2048)
    {
        ArgumentNullException.ThrowIfNull(inner);
        this._inner = inner;
        this._contextWindowTokens = contextWindowTokens;
        this._maxOutputTokens = Math.Max(0, maxOutputTokens);
        this._reserveTokens = Math.Max(0, reserveTokens);
    }

    public string Name => $"contextWindow({this._inner.Name})";

    /// <summary>窗口内可用于历史的预算；低于 1000 时按 1000 兜底，避免压缩到不可用。</summary>
    public int EffectiveBudget => Math.Max(
        1000,
        this._contextWindowTokens - this._maxOutputTokens - this._reserveTokens);

    public Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IChatClient chatClient,
        CompactionPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        var adjusted = new CompactionPreferences
        {
            TokenBudget = Math.Min(preferences.TokenBudget, this.EffectiveBudget),
            MinRetainedMessages = preferences.MinRetainedMessages,
            MaxSummaryChars = preferences.MaxSummaryChars,
            SummaryPrompt = preferences.SummaryPrompt,
            ToolResultThreshold = preferences.ToolResultThreshold,
            // Force 必须透传：否则窗口包装器会丢掉「溢出恢复」的强制语义，压缩空转。
            Force = preferences.Force,
        };

        return this._inner.CompactAsync(session, chatClient, adjusted, cancellationToken);
    }
}

/// <summary>滑动窗口：只移除最旧消息，保证工具调用与结果不被拆散。</summary>
public sealed class SlidingWindowCompactionStrategy : ICompactionStrategy
{
    public string Name => CompactionStrategies.Sliding;

    public Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IChatClient chatClient,
        CompactionPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        int target = preferences.Force
            ? CompactionHelper.ForceTarget(preferences.TokenBudget, session.EstimateTokenCount())
            : preferences.TokenBudget;
        int removed = CompactionHelper.RemoveOldest(
            session,
            target,
            preferences.MinRetainedMessages,
            stopAtRatio: 1.0);

        return Task.FromResult(new CompactionOutcome(
            removed,
            session.ChatHistory.Count,
            Summarized: false)
        {
            TargetTokens = target,
        });
    }
}

/// <summary>优先压缩冗长的工具结果，再按需滑窗裁剪。</summary>
public sealed class ToolResultCompactionStrategy : ICompactionStrategy
{
    public string Name => CompactionStrategies.ToolResults;

    public Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IChatClient chatClient,
        CompactionPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        int threshold = Math.Max(200, preferences.ToolResultThreshold);
        CompactionHelper.PruneToolResults(session, threshold);

        int target = preferences.Force
            ? CompactionHelper.ForceTarget(preferences.TokenBudget, session.EstimateTokenCount())
            : preferences.TokenBudget;
        int removed = session.EstimateTokenCount() > target
            ? CompactionHelper.RemoveOldest(
                session,
                target,
                preferences.MinRetainedMessages,
                stopAtRatio: 1.0)
            : 0;

        return Task.FromResult(new CompactionOutcome(
            removed,
            session.ChatHistory.Count,
            Summarized: false)
        {
            TargetTokens = target,
        });
    }
}

/// <summary>摘要压缩：移除最旧消息并用模型生成摘要，作为系统消息插入历史开头。</summary>
public sealed class SummarizingCompactionStrategy : ICompactionStrategy
{
    public const string DefaultPrompt = """
        你是一个对话压缩器。请把下面的历史对话压缩成简洁要点，保留：
        1) 用户目标与约束；2) 已完成的操作与结论；3) 仍未完成的事项；4) 关键文件路径与参数。
        只输出摘要正文，不要添加客套话。
        """;

    public string Name => CompactionStrategies.Summarize;

    public async Task<CompactionOutcome> CompactAsync(
        AgentSession session,
        IChatClient chatClient,
        CompactionPreferences preferences,
        CancellationToken cancellationToken = default)
    {
        int budget = preferences.TokenBudget;
        if (!preferences.Force && session.EstimateTokenCount() <= budget)
        {
            return new CompactionOutcome(0, session.ChatHistory.Count, Summarized: false);
        }

        // 目标压到预算的 50%，避免每轮都触发摘要。
        // 严格保证 target <= budget：预算可能被管理端调到很小，固定下限会让目标高于预算，
        // 压缩后仍超预算、下一轮立即再次压缩（抖动/死循环）。
        int target = CompactionHelper.ForceTarget(budget, session.EstimateTokenCount());

        // 上一轮生成的摘要不能被当作普通旧消息丢掉，否则多轮压缩会遗忘更早的目标。
        // 先读取摘要正文，确认确有消息可移除后再从历史中摘除，失败时回滚到原摘要。
        string previousSummary = CompactionHelper.ReadLeadingSummary(session);
        var removedMessages = new List<ChatMessage>();
        int removed = CompactionHelper.RemoveOldest(
            session,
            target,
            preferences.MinRetainedMessages,
            stopAtRatio: 1.0,
            removedMessages: removedMessages);

        if (removed == 0)
        {
            return new CompactionOutcome(0, session.ChatHistory.Count, Summarized: false)
            {
                TargetTokens = target,
            };
        }

        if (previousSummary.Length > 0)
        {
            CompactionHelper.RemoveLeadingSummary(session);
        }

        string transcript = CompactionHelper.BuildTranscript(removedMessages, maxChars: 24000);
        if (previousSummary.Length > 0)
        {
            transcript = "[上一轮摘要]\n" + previousSummary + "\n\n" + transcript;
        }

        string summary;
        bool summarized = false;

        if (!string.IsNullOrWhiteSpace(transcript))
        {
            try
            {
                ChatResponse response = await chatClient.GetResponseAsync(
                    [
                        ChatMessage.System(preferences.SummaryPrompt ?? DefaultPrompt),
                        ChatMessage.User(transcript),
                    ],
                    new ChatOptions { Temperature = 0.2f },
                    cancellationToken).ConfigureAwait(false);

                summary = response.Message.Text.Trim();
                summarized = summary.Length > 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                summary = previousSummary.Length > 0
                    ? previousSummary + $"\n[新增摘要生成失败：{ex.Message}] 共压缩 {removed} 条历史消息。"
                    : $"[摘要生成失败：{ex.Message}] 共压缩 {removed} 条历史消息。";
            }
        }
        else
        {
            summary = previousSummary.Length > 0
                ? previousSummary
                : $"共压缩 {removed} 条历史消息。";
        }

        // 摘要本身不能超过被移除内容的规模，否则压缩反而变大（dsh 的 shrink 校验）。
        if (summarized && transcript.Length > 0 && summary.Length >= transcript.Length)
        {
            summary = TextTruncation.Truncate(summary, Math.Max(200, transcript.Length / 2), "…");
        }

        int maxSummary = Math.Max(200, preferences.MaxSummaryChars);
        summary = TextTruncation.Truncate(summary, maxSummary, "…");

        session.ChatHistory.Insert(0, ChatMessage.System($"{CompactionHelper.SummaryHeader}\n{summary}"));

        return new CompactionOutcome(removed, session.ChatHistory.Count, summarized)
        {
            TargetTokens = target,
        };
    }
}

internal static class CompactionHelper
{
    /// <summary>自动摘要消息的固定前缀；用于跨轮压缩时保留并合并上一轮摘要。</summary>
    public const string SummaryHeader = "## 历史对话摘要（自动生成）";

    /// <summary>
    /// 强制压缩的目标：不超过预算的一半，同时不超过当前估算的一半。
    /// 只用「预算的一半」在估算偏低（真实已溢出）时可能仍高于当前上下文，导致压缩空转；
    /// 叠加当前值的一半才能保证一次强制压缩确实收缩。
    /// </summary>
    public static int ForceTarget(int budget, int currentTokens)
        => Math.Max(1, Math.Min(Math.Max(1, budget / 2), Math.Max(1, currentTokens / 2)));

    /// <summary>读取历史开头由本系统生成的摘要正文（不含标题）；没有时返回空串。</summary>
    public static string ReadLeadingSummary(AgentSession session)
    {
        var parts = new List<string>();
        foreach (ChatMessage message in session.ChatHistory)
        {
            if (message.Role != ChatRole.System)
            {
                break;
            }

            if (message.Text.StartsWith(SummaryHeader, StringComparison.Ordinal))
            {
                parts.Add(message.Text[SummaryHeader.Length..].Trim());
            }
        }

        return string.Join("\n", parts.Where(part => part.Length > 0));
    }

    /// <summary>移除历史开头的自动摘要消息（仅在确认会写入新摘要后调用）。</summary>
    public static int RemoveLeadingSummary(AgentSession session)
    {
        int removed = 0;
        while (session.ChatHistory.Count > 0)
        {
            ChatMessage first = session.ChatHistory[0];
            if (first.Role != ChatRole.System ||
                !first.Text.StartsWith(SummaryHeader, StringComparison.Ordinal))
            {
                break;
            }

            session.ChatHistory.RemoveAt(0);
            removed++;
        }

        return removed;
    }

    /// <summary>把超长工具结果替换为安全截断的预览；不调用模型，可单独用于溢出恢复。</summary>
    public static int PruneToolResults(AgentSession session, int thresholdChars)
    {
        int compacted = 0;
        foreach (ChatMessage message in session.ChatHistory)
        {
            for (int i = 0; i < message.Contents.Count; i++)
            {
                if (message.Contents[i] is not FunctionResultContent result || result.Result.Length <= thresholdChars)
                {
                    continue;
                }

                // 结构化压缩：JSON（如 web-search 结果）保留完整条目与 spillId，避免裸切后不可解析。
                string preview = StructuredTruncation.CompactPreview(
                    result.Result,
                    Math.Max(200, thresholdChars),
                    "compaction");
                message.Contents[i] = new FunctionResultContent(
                    result.CallId,
                    result.Name,
                    preview,
                    result.IsError);
                compacted++;
            }
        }

        return compacted;
    }

    /// <summary>
    /// 从最旧消息开始移除，直到估算 token 降到目标以下且保留消息数不少于下限。
    /// 遵守三条结构不变量：开头的系统摘要不参与移除；移除后首个非系统消息必须是 user；
    /// 当前轮（最后一条 user 及其之后的消息）不参与移除。
    /// 后两条是硬约束，优先于 minRetained：宁可少于下限，也不能产出 provider 会拒绝的历史。
    /// </summary>
    public static int RemoveOldest(
        AgentSession session,
        int targetTokens,
        int minRetained,
        double stopAtRatio,
        List<ChatMessage>? removedMessages = null,
        bool preserveTurnBoundary = true)
    {
        int target = (int)(targetTokens * stopAtRatio);
        int removed = 0;
        // 防御性上限：每轮至少移除一条，正常不会触发；避免自定义 token 估算异常造成死循环。
        int guard = session.ChatHistory.Count + 1;

        // 没有 user 消息的历史（例如工具阶段的自包含片段）不做边界裁剪：
        // 此时不存在「轮」的概念，强行裁剪会把整段历史清空。
        bool hasUser = FindLastUserIndex(session) >= 0;

        while (session.EstimateTokenCount() > target &&
               session.ChatHistory.Count > minRetained &&
               guard-- > 0)
        {
            int index = FindRemovableIndex(session);
            if (index < 0)
            {
                break;
            }

            int lastUserIndex = FindLastUserIndex(session);
            if (lastUserIndex >= 0 && index >= lastUserIndex)
            {
                // 只剩当前轮：不再按消息裁剪，交由工具结果截断/请求侧截断处理。
                break;
            }

            ChatMessage first = session.ChatHistory[index];
            session.ChatHistory.RemoveAt(index);
            removedMessages?.Add(first);
            removed++;
            RemovePairedToolResults(session, first, removedMessages, ref removed);

            if (preserveTurnBoundary && hasUser)
            {
                removed += TrimLeadingPartialTurn(session, lastUserIndex - 1, removedMessages);
            }
        }

        // 主循环可能因为达到 minRetained 而提前结束，此时仍需修复头部结构。
        if (preserveTurnBoundary && hasUser)
        {
            removed += TrimLeadingPartialTurn(session, FindLastUserIndex(session), removedMessages);
        }

        return removed;
    }

    /// <summary>
    /// 移除头部「半轮」消息（assistant/tool），直到首个非系统消息是 user。
    /// 不越过 <paramref name="lastUserIndex"/>，保证当前轮完整保留。
    /// </summary>
    private static int TrimLeadingPartialTurn(
        AgentSession session,
        int lastUserIndex,
        List<ChatMessage>? removedMessages)
    {
        int removed = 0;
        int guard = session.ChatHistory.Count + 1;
        while (guard-- > 0)
        {
            int head = FindFirstNonSystemIndex(session);
            if (head < 0 || head >= session.ChatHistory.Count)
            {
                break;
            }

            if (session.ChatHistory[head].Role == ChatRole.User)
            {
                break;
            }

            if (lastUserIndex >= 0 && head >= lastUserIndex)
            {
                break;
            }

            if (session.ChatHistory.Count <= 1)
            {
                break;
            }

            ChatMessage orphan = session.ChatHistory[head];
            session.ChatHistory.RemoveAt(head);
            removedMessages?.Add(orphan);
            removed++;
            RemovePairedToolResults(session, orphan, removedMessages, ref removed);
            if (lastUserIndex >= 0)
            {
                lastUserIndex--;
            }
        }

        return removed;
    }

    private static int FindLastUserIndex(AgentSession session)
    {
        for (int i = session.ChatHistory.Count - 1; i >= 0; i--)
        {
            if (session.ChatHistory[i].Role == ChatRole.User)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>找到可移除的下标：跳过开头的系统摘要/系统指令，保留最近消息下限。</summary>
    private static int FindRemovableIndex(AgentSession session)
    {
        for (int i = 0; i < session.ChatHistory.Count; i++)
        {
            ChatMessage message = session.ChatHistory[i];
            if (message.Role == ChatRole.System)
            {
                continue;
            }

            return i;
        }

        return -1;
    }

    private static int FindFirstNonSystemIndex(AgentSession session)
    {
        for (int i = 0; i < session.ChatHistory.Count; i++)
        {
            if (session.ChatHistory[i].Role != ChatRole.System)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// 移除与给定助手消息配对、且已无对应调用的工具结果。
    /// 只删除匹配的 content，保留同一 tool 消息里其它仍有效的调用结果。
    /// </summary>
    private static void RemovePairedToolResults(
        AgentSession session,
        ChatMessage removed,
        List<ChatMessage>? removedMessages,
        ref int removedCount)
    {
        HashSet<string> callIds = removed.FunctionCalls
            .Select(call => call.CallId)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.Ordinal);
        if (callIds.Count == 0)
        {
            return;
        }

        for (int i = session.ChatHistory.Count - 1; i >= 0; i--)
        {
            ChatMessage candidate = session.ChatHistory[i];
            if (candidate.Role != ChatRole.Tool)
            {
                continue;
            }

            var matched = candidate.FunctionResults
                .Where(result => callIds.Contains(result.CallId))
                .ToList();
            if (matched.Count == 0)
            {
                continue;
            }

            if (matched.Count == candidate.FunctionResults.Count())
            {
                session.ChatHistory.RemoveAt(i);
                removedMessages?.Add(candidate);
                removedCount++;
                continue;
            }

            for (int contentIndex = candidate.Contents.Count - 1; contentIndex >= 0; contentIndex--)
            {
                if (candidate.Contents[contentIndex] is FunctionResultContent result &&
                    callIds.Contains(result.CallId))
                {
                    candidate.Contents.RemoveAt(contentIndex);
                }
            }
        }
    }

    public static string BuildTranscript(IReadOnlyList<ChatMessage> messages, int maxChars)
    {
        var sb = new StringBuilder();
        foreach (ChatMessage message in messages)
        {
            string text = message.Text.Trim();
            if (text.Length > 0)
            {
                sb.Append('[').Append(RoleName(message.Role)).Append("] ").AppendLine(Truncate(text, 800));
            }

            foreach (FunctionCallContent call in message.FunctionCalls)
            {
                sb.AppendLine($"[tool_call] {call.Name}({Truncate(call.RawArguments, 400)})");
            }

            foreach (FunctionResultContent result in message.FunctionResults)
            {
                sb.AppendLine($"[tool_result] {result.Name}: {Truncate(result.Result, 600)}");
            }

            if (sb.Length >= maxChars)
            {
                sb.AppendLine("...(历史过长，已截断)");
                break;
            }
        }

        return sb.Length <= maxChars
            ? sb.ToString()
            : TextTruncation.Truncate(sb.ToString(), maxChars, "…");
    }

    private static string RoleName(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => "user",
    };

    private static string Truncate(string value, int max)
        => TextTruncation.Truncate(value, max, "…");
}
