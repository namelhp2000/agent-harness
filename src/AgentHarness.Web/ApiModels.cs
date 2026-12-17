using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>聊天请求：Message 为文本，Images 为可选图片（data URL 或 http(s) 直链）。</summary>
public sealed record ChatRequest(string? SessionId, string Message, string? Agent = null, IReadOnlyList<ChatImageInput>? Images = null);

/// <summary>会话时间线中的图片（前端直接渲染缩略图）。</summary>
public sealed record ChatImageDto(string Url, string? Name, string? MediaType, int? SizeBytes);

public sealed record InjectRequest(string Message);

public sealed record ApprovalDecisionRequest(bool Approved, string? Scope);

public sealed record ApprovalModeRequest(string Mode);

public sealed record ApprovalRuleRequest(string? Tool, string? Category, string Decision);

public sealed record RenameRequest(string? Title);

public sealed record McpCallRequest(string Tool, JsonElement? Arguments);

public sealed record McpResourceRequest(string Uri);

public sealed record McpPromptRequest(string Name, Dictionary<string, string>? Arguments);

public sealed record SessionListItemDto(
    string SessionId,
    string Title,
    int MessageCount,
    long TokenEstimate,
    DateTimeOffset UpdatedAt)
{
    /// <summary>会话所属用户；null 表示历史共享会话。</summary>
    public string? OwnerUserId { get; init; }
}

/// <summary>统一的时间线条目：前端按 type 渲染气泡或工具卡片。</summary>
public sealed record TimelineItemDto(
    string Type,
    string? Text = null,
    string? CallId = null,
    string? Name = null,
    string? Arguments = null,
    string? Result = null,
    bool? IsError = null,
    string? Reasoning = null,
    IReadOnlyList<ChatImageDto>? Images = null);

public sealed record SessionDetailDto(
    string SessionId,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    long TokenEstimate,
    IReadOnlyList<TimelineItemDto> Items);

public sealed record ToolInfoDto(
    string Name,
    string Description,
    string Category,
    bool RequiresApproval,
    JsonElement? Parameters = null);

public sealed record SkillInfoDto(
    string Name,
    string Description,
    string Directory,
    IReadOnlyList<string> Resources,
    IReadOnlyList<string> Scripts,
    string SourceType = "directory");

public sealed record SkillDetailDto(
    string Name,
    string Description,
    string Directory,
    string Body,
    IReadOnlyList<string> Resources,
    IReadOnlyList<string> Scripts,
    string SourceType = "directory");

public sealed record McpResourceDto(string Uri, string? Name, string? Description);

public sealed record McpPromptDto(string Name, string? Description);

public sealed record McpServerInfoDto(
    string Name,
    string? ServerName,
    string? Version,
    string? Protocol,
    IReadOnlyList<ToolInfoDto> Tools,
    IReadOnlyList<McpResourceDto> Resources,
    IReadOnlyList<McpPromptDto> Prompts);

public sealed record AgentProfileDto(
    string Id,
    string Name,
    string? Description,
    string Model,
    string Mode,
    bool IsDefault);

public sealed record ApprovalRuleDto(string? Tool, string? Category, string Decision);

public sealed record MetaDto(
    string Title,
    string Provider,
    string Model,
    bool IsMock,
    string Workspace,
    string ApprovalMode,
    IReadOnlyList<string> ApprovalModes,
    int ApprovalTimeoutSeconds,
    bool SessionsEnabled,
    IReadOnlyList<ToolInfoDto> Tools,
    IReadOnlyList<SkillInfoDto> Skills,
    IReadOnlyList<McpServerInfoDto> Mcp,
    string AgentId,
    string AgentName,
    IReadOnlyList<AgentProfileDto> Agents,
    IReadOnlyList<ApprovalRuleDto> ApprovalRules,
    bool MessageInjectionEnabled,
    bool ShowReasoning = true,
    MultimodalInfoDto? Multimodal = null);

/// <summary>多模态能力与限制（前端据此显示图片入口与提示）。</summary>
public sealed record MultimodalInfoDto(
    bool Enabled,
    int MaxImagesPerMessage,
    long MaxImageBytes,
    long MaxTotalImageBytes,
    IReadOnlyList<string> AllowedMimeTypes,
    bool AllowRemoteUrls,
    bool VisionSupported);

public sealed record PendingApprovalDto(string CallId, string ToolName, string Category, string ArgumentsJson, string? SessionId, DateTimeOffset CreatedAt);

/// <summary>把会话历史转换成前端时间线。</summary>
public static class TimelineBuilder
{
    public static IReadOnlyList<TimelineItemDto> Build(AgentSession session)
    {
        var items = new List<TimelineItemDto>();
        var toolIndexes = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (ChatMessage message in session.ChatHistory)
        {
            switch (message.Role)
            {
                case ChatRole.User when !string.IsNullOrWhiteSpace(message.Text) || message.HasImages:
                    items.Add(new TimelineItemDto("user", Text: message.Text, Images: MapImages(message)));
                    break;

                case ChatRole.Assistant:
                {
                    string reasoning = message.Reasoning;
                    if (!string.IsNullOrWhiteSpace(message.Text) || !string.IsNullOrWhiteSpace(reasoning))
                    {
                        items.Add(new TimelineItemDto(
                            "assistant",
                            Text: message.Text,
                            Reasoning: string.IsNullOrWhiteSpace(reasoning) ? null : reasoning,
                            Images: MapImages(message)));
                    }

                    foreach (FunctionCallContent call in message.FunctionCalls)
                    {
                        toolIndexes[call.CallId] = items.Count;
                        items.Add(new TimelineItemDto(
                            "tool",
                            CallId: call.CallId,
                            Name: call.Name,
                            Arguments: call.RawArguments));
                    }

                    break;
                }

                case ChatRole.Tool:
                {
                    foreach (FunctionResultContent result in message.FunctionResults)
                    {
                        if (toolIndexes.TryGetValue(result.CallId, out int index))
                        {
                            TimelineItemDto existing = items[index];
                            items[index] = existing with { Result = result.Result, IsError = result.IsError };
                        }
                        else
                        {
                            items.Add(new TimelineItemDto(
                                "tool",
                                CallId: result.CallId,
                                Name: result.Name,
                                Result: result.Result,
                                IsError: result.IsError));
                        }
                    }

                    break;
                }
            }
        }

        return items;
    }

    /// <summary>把消息中的图片映射为前端可直接渲染的 data URL / 直链（历史恢复用）。</summary>
    private static IReadOnlyList<ChatImageDto>? MapImages(ChatMessage message)
    {
        if (!message.HasImages)
        {
            return null;
        }

        return message.Images
            .Select(image => new ChatImageDto(image.Uri, image.Name, image.InferMediaType(), image.SizeBytes))
            .ToList();
    }

    public static string DeriveTitle(AgentSession session)    {
        string? custom = session.StateBag.GetValue<string>("web_title");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return custom.Trim();
        }

        ChatMessage? first = session.ChatHistory.FirstOrDefault(m => m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Text));
        if (first is null)
        {
            return "新会话";
        }

        string text = first.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 36 ? text : text[..36] + "…";
    }
}
