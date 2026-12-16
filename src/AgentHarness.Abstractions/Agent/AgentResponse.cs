using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Abstractions.Agent;

/// <summary>一次 Agent 运行的聚合结果。</summary>
public sealed class AgentResponse
{
    public AgentResponse(
        IReadOnlyList<ChatMessage> messages,
        ChatFinishReason? finishReason = null,
        UsageDetails? usage = null,
        string? responseId = null)
    {
        this.Messages = messages;
        this.FinishReason = finishReason;
        this.Usage = usage;
        this.ResponseId = responseId;
    }

    /// <summary>本轮产生的新消息（助手消息与工具结果），不含历史。</summary>
    public IReadOnlyList<ChatMessage> Messages { get; }

    public ChatFinishReason? FinishReason { get; }

    public UsageDetails? Usage { get; }

    public string? ResponseId { get; }

    /// <summary>最后一条助手消息的文本。</summary>
    public string Text
    {
        get
        {
            for (int i = this.Messages.Count - 1; i >= 0; i--)
            {
                if (this.Messages[i].Role == ChatRole.Assistant)
                {
                    return this.Messages[i].Text;
                }
            }

            return string.Empty;
        }
    }
}

/// <summary>流式输出的增量事件。</summary>
public sealed class AgentResponseUpdate
{
    public AgentResponseUpdate(ChatRole role = ChatRole.Assistant) => this.Role = role;

    public ChatRole Role { get; }

    public List<AIContent> Contents { get; } = [];

    public UsageDetails? Usage { get; set; }

    public string Text => string.Concat(this.Contents.OfType<TextContent>().Select(c => c.Text));
}
