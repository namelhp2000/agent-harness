using System.Text.Json;

namespace AgentHarness.Abstractions.Chat;

/// <summary>消息角色，对应 OpenAI chat 协议的 system / user / assistant / tool。</summary>
public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

/// <summary>模型一侧的结束原因。</summary>
public enum ChatFinishReason
{
    Stop,
    Length,
    ToolCalls,
    ContentFilter,
    Error,
}

/// <summary>Token 用量。</summary>
public sealed record UsageDetails(long InputTokens, long OutputTokens)
{
    public long TotalTokens => InputTokens + OutputTokens;

    public static UsageDetails operator +(UsageDetails? left, UsageDetails? right) => new(
        (left?.InputTokens ?? 0) + (right?.InputTokens ?? 0),
        (left?.OutputTokens ?? 0) + (right?.OutputTokens ?? 0));
}

/// <summary>消息内容基类。一条消息可以包含多段内容（文本 + 工具调用等）。</summary>
public abstract class AIContent
{
    public virtual string ContentType => GetType().Name;
}

/// <summary>纯文本内容。</summary>
public sealed class TextContent : AIContent
{
    public TextContent(string text) => this.Text = text;

    public string Text { get; }

    public override string ToString() => this.Text;
}

/// <summary>
/// 模型返回的思考过程（OpenAI 兼容 reasoning/reasoning_content、DeepSeek reasoning_content、
/// Anthropic thinking 块）。只用于展示与审计，不回传给模型，也不进入工具调用参数。
/// </summary>
public sealed class ReasoningContent : AIContent
{
    public ReasoningContent(string text) => this.Text = text;

    public string Text { get; }

    public override string ToString() => this.Text;
}

/// <summary>
/// 图片内容。Uri 支持 data URL（data:image/png;base64,...）或 http(s) 直链；
/// 用户消息中的图片会按 OpenAI content array 的 image_url 发送给模型，
/// 工具结果里的图片仅用于前端展示，默认不回传模型。
/// </summary>
public sealed class ImageContent : AIContent
{
    public ImageContent(string uri, string? mediaType = null, string? name = null, int? sizeBytes = null)
    {
        this.Uri = uri ?? string.Empty;
        this.MediaType = mediaType;
        this.Name = name;
        this.SizeBytes = sizeBytes;
    }

    /// <summary>data URL 或 http(s) 图片地址。</summary>
    public string Uri { get; }

    /// <summary>MIME，例如 image/png；data URL 未显式提供时由前缀推断。</summary>
    public string? MediaType { get; }

    /// <summary>原始文件名（仅用于展示）。</summary>
    public string? Name { get; }

    /// <summary>解码后的字节数（远端 URL 未知时为 null）。</summary>
    public int? SizeBytes { get; }

    public bool IsDataUrl => this.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    /// <summary>推断 MIME：优先显式值，其次 data URL 前缀。</summary>
    public string InferMediaType()
    {
        if (!string.IsNullOrWhiteSpace(this.MediaType))
        {
            return this.MediaType;
        }

        if (this.IsDataUrl)
        {
            int end = this.Uri.IndexOf(';', StringComparison.Ordinal);
            if (end > 5)
            {
                return this.Uri[5..end];
            }
        }

        return "application/octet-stream";
    }

    public override string ToString() => $"image[{this.InferMediaType()}]{this.Name ?? string.Empty}";
}

/// <summary>模型发起的工具/函数调用。</summary>
public sealed class FunctionCallContent : AIContent
{
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    public FunctionCallContent(string callId, string name, JsonElement? arguments = null, string? rawArguments = null)
    {
        this.CallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N") : callId;
        this.Name = name;
        this.Arguments = arguments?.Clone() ?? EmptyObject;
        this.RawArguments = rawArguments ?? (this.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : this.Arguments.GetRawText());
    }

    /// <summary>协议层调用 ID，用于把结果配对回调用。</summary>
    public string CallId { get; }

    public string Name { get; }

    /// <summary>参数（保证是 JSON 对象）。</summary>
    public JsonElement Arguments { get; }

    /// <summary>模型返回的原始参数文本，用于诊断（可能是非法 JSON）。</summary>
    public string RawArguments { get; }

    /// <summary>把参数解析为字典；解析失败返回空字典。</summary>
    public IReadOnlyDictionary<string, JsonElement> ParseArguments()
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (this.Arguments.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (JsonProperty property in this.Arguments.EnumerateObject())
        {
            result[property.Name] = property.Value;
        }

        return result;
    }

    public override string ToString() => $"{this.Name}({this.RawArguments})";
}

/// <summary>工具执行结果。</summary>
public sealed class FunctionResultContent : AIContent
{
    public FunctionResultContent(string callId, string name, string result, bool isError = false)
    {
        this.CallId = callId;
        this.Name = name;
        this.Result = result;
        this.IsError = isError;
    }

    public string CallId { get; }

    public string Name { get; }

    public string Result { get; }

    public bool IsError { get; }

    public override string ToString() => this.Result;
}

/// <summary>一次模型调用的用量内容，便于在消息流中追踪消耗。</summary>
public sealed class UsageContent : AIContent
{
    public UsageContent(UsageDetails details) => this.Details = details;

    public UsageDetails Details { get; }
}
