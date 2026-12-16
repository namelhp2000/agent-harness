namespace AgentHarness.Abstractions.Chat;

/// <summary>一次模型调用的完整响应。</summary>
public sealed class ChatResponse
{
    public ChatResponse(ChatMessage message, ChatFinishReason? finishReason = null, UsageDetails? usage = null, string? responseId = null)
    {
        this.Message = message;
        this.FinishReason = finishReason;
        this.Usage = usage;
        this.ResponseId = responseId;
    }

    public ChatMessage Message { get; }

    public ChatFinishReason? FinishReason { get; }

    public UsageDetails? Usage { get; }

    public string? ResponseId { get; }

    public string Text => this.Message.Text;
}

/// <summary>流式响应中的单个增量。</summary>
public sealed class ChatResponseUpdate
{
    public ChatRole Role { get; set; } = ChatRole.Assistant;

    public List<AIContent> Contents { get; } = [];

    public ChatFinishReason? FinishReason { get; set; }

    public UsageDetails? Usage { get; set; }

    public string? ResponseId { get; set; }

    public string Text => string.Concat(this.Contents.OfType<TextContent>().Select(c => c.Text));

    /// <summary>把流式增量聚合为完整响应（工具调用按 CallId 合并）。</summary>
    public static ChatResponse ToResponse(IEnumerable<ChatResponseUpdate> updates)
    {
        var message = new ChatMessage(ChatRole.Assistant);
        var builder = new System.Text.StringBuilder();
        ChatFinishReason? finishReason = null;
        UsageDetails? usage = null;
        string? responseId = null;

        foreach (ChatResponseUpdate update in updates)
        {
            finishReason ??= update.FinishReason;
            usage += update.Usage;
            responseId ??= update.ResponseId;

            foreach (AIContent content in update.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                        builder.Append(text.Text);
                        break;
                    case FunctionCallContent call:
                        message.Contents.Add(call);
                        break;
                    case UsageContent usageContent:
                        usage += usageContent.Details;
                        break;
                }
            }
        }

        if (builder.Length > 0)
        {
            message.Contents.Insert(0, new TextContent(builder.ToString()));
        }

        return new ChatResponse(message, finishReason, usage, responseId);
    }
}
