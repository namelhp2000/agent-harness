using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Abstractions.Chat;

/// <summary>单次模型调用选项。</summary>
public sealed class ChatOptions
{
    /// <summary>系统提示词（instructions）。</summary>
    public string? Instructions { get; set; }

    /// <summary>可用工具集合。</summary>
    public IList<AITool> Tools { get; } = new List<AITool>();

    /// <summary>auto / none / required。</summary>
    public string ToolChoice { get; set; } = "auto";

    public float? Temperature { get; set; }

    public int? MaxOutputTokens { get; set; }

    /// <summary>停止词。</summary>
    public IList<string> StopSequences { get; } = new List<string>();

    /// <summary>
    /// 前缀缓存键（可选）：provider 支持时用于复用稳定 system 前缀；
    /// 不支持该字段的服务端会忽略，不影响请求语义。
    /// </summary>
    public string? PromptCacheKey { get; set; }

    public ChatOptions Clone()
    {
        var clone = new ChatOptions
        {
            Instructions = this.Instructions,
            ToolChoice = this.ToolChoice,
            Temperature = this.Temperature,
            MaxOutputTokens = this.MaxOutputTokens,
            PromptCacheKey = this.PromptCacheKey,
        };

        foreach (AITool tool in this.Tools)
        {
            clone.Tools.Add(tool);
        }

        foreach (string stop in this.StopSequences)
        {
            clone.StopSequences.Add(stop);
        }

        return clone;
    }
}
