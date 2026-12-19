using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;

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
        bool summarized = false;
        foreach (ICompactionStrategy strategy in this._strategies)
        {
            CompactionOutcome outcome = await strategy
                .CompactAsync(session, chatClient, preferences, cancellationToken)
                .ConfigureAwait(false);
            removed += outcome.RemovedMessages;
            summarized |= outcome.Summarized;
        }

        return new CompactionOutcome(removed, session.ChatHistory.Count, summarized)
        {
            TargetTokens = preferences.TokenBudget,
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
        int removed = CompactionHelper.RemoveOldest(
            session,
            preferences.TokenBudget,
            preferences.MinRetainedMessages,
            stopAtRatio: 1.0);

        return Task.FromResult(new CompactionOutcome(
            removed,
            session.ChatHistory.Count,
            Summarized: false)
        {
            TargetTokens = preferences.TokenBudget,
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
        int compacted = 0;

        foreach (ChatMessage message in session.ChatHistory)
        {
            for (int i = 0; i < message.Contents.Count; i++)
            {
                if (message.Contents[i] is not FunctionResultContent result || result.Result.Length <= threshold)
                {
                    continue;
                }

                string preview = result.Result[..Math.Min(500, result.Result.Length)];
                message.Contents[i] = new FunctionResultContent(
                    result.CallId,
                    result.Name,
                    $"{preview}\n...[工具结果已压缩，原始长度 {result.Result.Length} 字符]",
                    result.IsError);
                compacted++;
            }
        }

        int removed = session.EstimateTokenCount() > preferences.TokenBudget
            ? CompactionHelper.RemoveOldest(
                session,
                preferences.TokenBudget,
                preferences.MinRetainedMessages,
                stopAtRatio: 1.0)
            : 0;

        return Task.FromResult(new CompactionOutcome(
            removed,
            session.ChatHistory.Count,
            Summarized: false)
        {
            TargetTokens = preferences.TokenBudget,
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
        if (session.EstimateTokenCount() <= budget)
        {
            return new CompactionOutcome(0, session.ChatHistory.Count, Summarized: false);
        }

        // 目标压到预算的 50%，避免每轮都触发摘要。
        // 严格保证 target <= budget：预算可能被管理端调到很小，固定下限会让目标高于预算，
        // 压缩后仍超预算、下一轮立即再次压缩（抖动/死循环）。
        int target = budget <= 2 ? budget : Math.Max(1, Math.Min(budget / 2, budget - 1));
        var removedMessages = new List<ChatMessage>();
        int removed = CompactionHelper.RemoveOldest(
            session,
            target,
            preferences.MinRetainedMessages,
            stopAtRatio: 1.0,
            removedMessages: removedMessages);

        if (removed == 0)
        {
            return new CompactionOutcome(0, session.ChatHistory.Count, Summarized: false);
        }

        string transcript = CompactionHelper.BuildTranscript(removedMessages, maxChars: 24000);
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
                summary = $"[摘要生成失败：{ex.Message}] 共压缩 {removed} 条历史消息。";
            }
        }
        else
        {
            summary = $"共压缩 {removed} 条历史消息。";
        }

        int maxSummary = Math.Max(200, preferences.MaxSummaryChars);
        if (summary.Length > maxSummary)
        {
            summary = summary[..maxSummary] + "…";
        }

        session.ChatHistory.Insert(0, ChatMessage.System($"## 历史对话摘要（自动生成）\n{summary}"));

        return new CompactionOutcome(removed, session.ChatHistory.Count, summarized)
        {
            TargetTokens = target,
        };
    }
}

internal static class CompactionHelper
{
    /// <summary>从最旧消息开始移除，直到估算 token 降到目标以下且保留消息数不少于下限。</summary>
    public static int RemoveOldest(
        AgentSession session,
        int targetTokens,
        int minRetained,
        double stopAtRatio,
        List<ChatMessage>? removedMessages = null)
    {
        int target = (int)(targetTokens * stopAtRatio);
        int removed = 0;
        // 防御性上限：每轮至少移除一条，正常不会触发；避免自定义 token 估算异常造成死循环。
        int guard = session.ChatHistory.Count + 1;

        while (session.EstimateTokenCount() > target &&
               session.ChatHistory.Count > minRetained &&
               guard-- > 0)
        {
            ChatMessage first = session.ChatHistory[0];
            session.ChatHistory.RemoveAt(0);
            removedMessages?.Add(first);
            removed++;

            HashSet<string> callIds = first.FunctionCalls.Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
            if (callIds.Count > 0)
            {
                for (int i = session.ChatHistory.Count - 1; i >= 0; i--)
                {
                    ChatMessage candidate = session.ChatHistory[i];
                    if (candidate.Role == ChatRole.Tool &&
                        candidate.FunctionResults.Any(r => callIds.Contains(r.CallId)))
                    {
                        session.ChatHistory.RemoveAt(i);
                        removedMessages?.Add(candidate);
                        removed++;
                    }
                }
            }
        }

        return removed;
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

        return sb.Length <= maxChars ? sb.ToString() : sb.ToString(0, maxChars);
    }

    private static string RoleName(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => "user",
    };

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";
}
