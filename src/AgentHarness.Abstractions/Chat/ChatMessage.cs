using System.Text;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Text;

namespace AgentHarness.Abstractions.Chat;

/// <summary>对话消息，是可序列化的最小单元。</summary>
public sealed class ChatMessage
{
    public ChatMessage(ChatRole role) => this.Role = role;

    public ChatMessage(ChatRole role, string text)
        : this(role) => this.Contents.Add(new TextContent(text));

    public ChatMessage(ChatRole role, IEnumerable<AIContent> contents)
        : this(role) => this.Contents.AddRange(contents);

    public ChatRole Role { get; set; }

    /// <summary>可选的作者名，用于多智能体场景区分来源。</summary>
    public string? AuthorName { get; set; }

    public List<AIContent> Contents { get; } = [];

    public string Text => string.Concat(this.Contents.OfType<TextContent>().Select(c => c.Text));

    /// <summary>模型思考过程（与正文分开），仅展示与持久化，不回传模型。</summary>
    public string Reasoning => string.Concat(this.Contents.OfType<ReasoningContent>().Select(c => c.Text));

    public IEnumerable<ImageContent> Images => this.Contents.OfType<ImageContent>();

    public bool HasImages => this.Contents.Exists(c => c is ImageContent);

    public IEnumerable<FunctionCallContent> FunctionCalls => this.Contents.OfType<FunctionCallContent>();

    public IEnumerable<FunctionResultContent> FunctionResults => this.Contents.OfType<FunctionResultContent>();

    public bool HasFunctionCalls => this.Contents.Exists(c => c is FunctionCallContent);

    public static ChatMessage System(string text) => new(ChatRole.System, text);

    public static ChatMessage User(string text) => new(ChatRole.User, text);

    public static ChatMessage Assistant(string text) => new(ChatRole.Assistant, text);

    /// <summary>深拷贝：避免历史记录被后续处理逻辑意外修改。</summary>
    public ChatMessage Clone()
    {
        var clone = new ChatMessage(this.Role) { AuthorName = this.AuthorName };
        foreach (AIContent content in this.Contents)
        {
            clone.Contents.Add(content switch
            {
                TextContent t => new TextContent(t.Text),
                ReasoningContent r => new ReasoningContent(r.Text),
                ImageContent i => new ImageContent(i.Uri, i.MediaType, i.Name, i.SizeBytes),
                FunctionCallContent f => new FunctionCallContent(f.CallId, f.Name, f.Arguments, f.RawArguments),
                FunctionResultContent r => new FunctionResultContent(r.CallId, r.Name, r.Result, r.IsError),
                UsageContent u => new UsageContent(u.Details),
                _ => content,
            });
        }

        return clone;
    }

    /// <summary>
    /// 历史记录裁剪时用于粗算 token：统一走 <see cref="Text.TokenEstimator"/>（ASCII 4 字符/token、
    /// CJK 1.5 字符/token），并计入每条消息的协议开销与图片的固定开销。
    /// </summary>
    public int EstimateTokenCount()
    {
        int tokens = TokenEstimator.MessageOverheadTokens;
        foreach (AIContent content in this.Contents)
        {
            tokens += content switch
            {
                TextContent t => TokenEstimator.Estimate(t.Text),
                FunctionCallContent f => TokenEstimator.Estimate(f.Name) + TokenEstimator.Estimate(f.RawArguments) + 8,
                FunctionResultContent r => TokenEstimator.Estimate(r.Result),
                // 图片按固定下限估算：没有尺寸信息时宁可可观测地高估，也不要让多模态会话突破窗口。
                ImageContent => 256,
                _ => 0,
            };
        }

        return Math.Max(1, tokens);
    }

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(this.Role).Append(']');
        if (!string.IsNullOrEmpty(this.AuthorName))
        {
            sb.Append('(').Append(this.AuthorName).Append(')');
        }

        sb.Append(' ').Append(this.Text);
        foreach (FunctionCallContent call in this.FunctionCalls)
        {
            sb.Append(" -> ").Append(call);
        }

        return sb.ToString();
    }
}
