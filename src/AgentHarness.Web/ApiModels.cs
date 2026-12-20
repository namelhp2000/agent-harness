using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>聊天请求：Message 为文本，Images 为可选图片（data URL 或 http(s) 直链）。</summary>
public sealed record ChatRequest(
    string? SessionId,
    string Message,
    string? Agent = null,
    IReadOnlyList<ChatImageInput>? Images = null,
    string? ResumeElicitationId = null);

/// <summary>多题回答中的一道题；单题请求可继续使用 ElicitationAnswerRequest 的顶层字段。</summary>
public sealed record UserInputAnswerInput(
    string? QuestionId,
    string? Answer = null,
    IReadOnlyList<string>? Selected = null,
    bool OtherSelected = false,
    string? OtherText = null);

/// <summary>
/// 回答一个反问；dismissed=true 表示跳过（不回答，结束本轮）。
/// 顶层 Answer/Selected/OtherSelected/OtherText 是单题兼容字段，Answers 是多题逐题答案；
/// 服务端按问题定义统一校验并组合后写回模型。
/// </summary>
public sealed record ElicitationAnswerRequest(
    string? Answer,
    IReadOnlyList<string>? Selected = null,
    bool Dismissed = false,
    bool OtherSelected = false,
    string? OtherText = null,
    IReadOnlyList<UserInputAnswerInput>? Answers = null);

/// <summary>会话时间线中的图片（前端直接渲染缩略图）。</summary>
public sealed record ChatImageDto(string Url, string? Name, string? MediaType, int? SizeBytes);

public sealed record InjectRequest(string Message);

public sealed record ApprovalDecisionRequest(bool Approved, string? Scope);

/// <summary>审批模式切换：sessionId 为空时切换进程级默认，否则只覆盖指定会话。</summary>
public sealed record ApprovalModeRequest(string Mode, string? SessionId = null);

public sealed record ApprovalRuleRequest(
    string? Tool,
    string? Category,
    string Decision,
    string? Scope = null,
    string? ScopeId = null,
    DateTimeOffset? ExpiresAt = null);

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

/// <summary>统一的时间线条目：前端按 type 渲染气泡、工具卡片或运行统计。</summary>
public sealed record TimelineItemDto(
    string Type,
    string? Text = null,
    string? CallId = null,
    string? Name = null,
    string? Arguments = null,
    string? Result = null,
    bool? IsError = null,
    string? Reasoning = null,
    IReadOnlyList<ChatImageDto>? Images = null)
{
    /// <summary>工具类别（来自工具注册表，历史恢复时由 web_tool_meta 提供）。</summary>
    public string? Category { get; init; }

    /// <summary>工具耗时（毫秒），历史恢复时由 web_tool_meta 提供。</summary>
    public double? DurationMs { get; init; }

    /// <summary>工具状态：running / done / error / cancelled / denied。</summary>
    public string? Status { get; init; }

    /// <summary>是否因审批被拒绝而跳过执行。</summary>
    public bool? Denied { get; init; }

    /// <summary>type=run 时的单轮运行统计。</summary>
    public RunStatsDto? Run { get; init; }

    /// <summary>用户消息在会话历史中的下标；该轮重放（rewind）时回传，实时流式消息为空。</summary>
    public int? Index { get; init; }
}

/// <summary>单轮运行统计（流式结束时实时下发，结束后随会话持久化）。</summary>
public sealed record RunStatsDto(
    int Iterations,
    int ToolCalls,
    double DurationMs,
    long InputTokens,
    long OutputTokens,
    string Status,
    string? Error,
    DateTimeOffset At,
    int ContextTokens = 0,
    int ContextBudget = 0,
    string? TerminationReason = null);

/// <summary>对话页展示开关（默认值保守，无数据时不渲染对应区域）。</summary>
public sealed record ChatUiInfoDto(
    bool ShowTokenUsage,
    bool ShowRunStats,
    bool CollapseToolDetails,
    bool ApprovalKeyboardShortcuts = true,
    int StreamIdleTimeoutSeconds = 45);

public sealed record SessionDetailDto(
    string SessionId,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    long TokenEstimate,
    IReadOnlyList<TimelineItemDto> Items,
    FileRollbackDto? Rollback = null,
    PendingElicitationState? PendingElicitation = null,
    IReadOnlyList<SessionBranchDto>? Branches = null);

/// <summary>会话分支：编辑重发/切换时保存的历史快照（只含元数据，正文在服务端）。</summary>
public sealed record SessionBranchDto(
    string Id,
    string Label,
    int Anchor,
    int MessageCount,
    DateTimeOffset CreatedAt);

public sealed record ToolInfoDto(
    string Name,
    string Description,
    string Category,
    bool RequiresApproval,
    JsonElement? Parameters = null,
    bool IsSystem = false);

public sealed record SkillInfoDto(
    string Name,
    string Description,
    string Directory,
    IReadOnlyList<string> Resources,
    IReadOnlyList<string> Scripts,
    string SourceType = "directory",
    string Origin = "external");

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

public sealed record ApprovalRuleDto(
    string? Tool,
    string? Category,
    string Decision,
    string? Scope = "global",
    string? ScopeId = null,
    DateTimeOffset? ExpiresAt = null,
    string? CreatedBy = null,
    long Id = 0);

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
    MultimodalInfoDto? Multimodal = null,
    ChatUiInfoDto? ChatUi = null,
    IReadOnlyList<ProjectRuleDto>? ProjectRules = null,
    RepoMapDto? RepoMap = null,
    HooksInfoDto? Hooks = null,
    ElicitationInfoDto? Elicitation = null);

/// <summary>反问 / 澄清能力开关（前端据此显示提示与倒计时）。</summary>
public sealed record ElicitationInfoDto(bool Enabled, bool Preflight, bool Tool, int TimeoutSeconds);

/// <summary>仓库地图摘要（不含正文）：文件/目录数量、语言分布与生成时间。</summary>
public sealed record RepoMapDto(
    int Files,
    int Directories,
    bool Truncated,
    int Chars,
    DateTimeOffset BuiltAt,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> TopDirectories);

/// <summary>hooks 开关状态与配置的扩展点数量（不暴露命令正文）。</summary>
public sealed record HooksInfoDto(bool Enabled, int Count, IReadOnlyList<string> Events);

/// <summary>自定义斜杠命令的展示信息。</summary>
public sealed record CommandDto(string Name, string Description, string Template, bool AllowArguments);

/// <summary>文件级回退结果：恢复/跳过的文件与原因。</summary>
public sealed record FileRollbackDto(int Restored, int Skipped, IReadOnlyList<FileRollbackItemDto> Items);

public sealed record FileRollbackItemDto(string Path, bool Restored, string? Reason);

/// <summary>已注入的项目规则文件（只含来源与长度，避免把规则正文暴露给所有查看者）。</summary>
public sealed record ProjectRuleDto(string Path, string Scope, int Chars);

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

/// <summary>会话回退请求：CheckpointId 为空时回退到最近一个检查点。</summary>
public sealed record RollbackRequest(string? CheckpointId);

/// <summary>消息级重放请求：把历史截断到该用户消息之前（含该消息），随后可重新发送。</summary>
public sealed record RewindRequest(int HistoryIndex);

/// <summary>把会话历史转换成前端时间线。</summary>
public static class TimelineBuilder
{
    /// <summary>
    /// 构建时间线：历史消息 + 工具元数据（耗时/类别/状态）+ 单轮运行统计。
    /// 运行统计按锚点（运行结束时的历史条数）插回对应轮次末尾，刷新后可还原。
    /// </summary>
    public static IReadOnlyList<TimelineItemDto> Build(
        AgentSession session,
        IReadOnlyList<RunStatsRecord>? runs = null,
        IReadOnlyDictionary<string, ToolMetaRecord>? toolMeta = null,
        IReadOnlyList<ElicitationLogEntry>? inputLog = null)
    {
        var items = new List<TimelineItemDto>();
        var toolIndexes = new Dictionary<string, int>(StringComparer.Ordinal);

        // 工具路径的回答不是历史消息（在 tool result 里），刷新后单独插回时间线，
        // 让用户看到与实时一致的「已回答」气泡；前置路径本身已有 user 消息，不重复插入。
        var answersByAnchor = (inputLog ?? [])
            .Where(entry => entry.Status == "answered" &&
                            string.Equals(entry.Source, "tool", StringComparison.Ordinal) &&
                            !string.IsNullOrWhiteSpace(entry.Composed))
            .GroupBy(entry => entry.Anchor)
            .ToDictionary(group => group.Key, group => group.ToList());
        var runsByAnchor = new Dictionary<int, List<RunStatsRecord>>();
        foreach (RunStatsRecord run in runs ?? [])
        {
            if (!runsByAnchor.TryGetValue(run.Anchor, out List<RunStatsRecord>? bucket))
            {
                bucket = [];
                runsByAnchor[run.Anchor] = bucket;
            }

            bucket.Add(run);
        }

        for (int i = 0; i < session.ChatHistory.Count; i++)
        {
            ChatMessage message = session.ChatHistory[i];
            switch (message.Role)
            {
                case ChatRole.User when !string.IsNullOrWhiteSpace(message.Text) || message.HasImages:
                    items.Add(WithMeta(
                        new TimelineItemDto("user", Text: message.Text, Images: MapImages(message)) { Index = i },
                        toolMeta));
                    break;

                case ChatRole.Assistant:
                {
                    string reasoning = message.Reasoning;
                    if (!string.IsNullOrWhiteSpace(message.Text) || !string.IsNullOrWhiteSpace(reasoning))
                    {
                        items.Add(WithMeta(
                            new TimelineItemDto(
                                "assistant",
                                Text: message.Text,
                                Reasoning: string.IsNullOrWhiteSpace(reasoning) ? null : reasoning,
                                Images: MapImages(message)),
                            toolMeta));
                    }

                    foreach (FunctionCallContent call in message.FunctionCalls)
                    {
                        toolIndexes[call.CallId] = items.Count;
                        items.Add(WithMeta(
                            new TimelineItemDto(
                                "tool",
                                CallId: call.CallId,
                                Name: call.Name,
                                Arguments: call.RawArguments),
                            toolMeta));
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
                            items[index] = WithMeta(
                                existing with { Result = result.Result, IsError = result.IsError },
                                toolMeta);
                        }
                        else
                        {
                            items.Add(WithMeta(
                                new TimelineItemDto(
                                    "tool",
                                    CallId: result.CallId,
                                    Name: result.Name,
                                    Result: result.Result,
                                    IsError: result.IsError),
                                toolMeta));
                        }
                    }

                    break;
                }
            }

            // 工具路径的用户回答：插在对应 tool result 之后（Anchor 记录回答时的历史条数）。
            if (answersByAnchor.TryGetValue(i, out List<ElicitationLogEntry>? anchorAnswers))
            {
                foreach (ElicitationLogEntry entry in anchorAnswers)
                {
                    items.Add(new TimelineItemDto("user", Text: entry.Composed));
                }
            }

            // 该轮运行在结束时记录的历史条数；命中则在本条消息之后插入统计卡片。
            if (runsByAnchor.TryGetValue(i + 1, out List<RunStatsRecord>? anchorRuns))
            {
                foreach (RunStatsRecord run in anchorRuns)
                {
                    items.Add(ToRunItem(run));
                }
            }
        }

        // 回答锚点在历史末尾之后（没有 tool result 可依附）：追加到末尾。
        foreach ((int _, List<ElicitationLogEntry> anchorAnswers) in answersByAnchor
                     .Where(pair => pair.Key >= session.ChatHistory.Count))
        {
            foreach (ElicitationLogEntry entry in anchorAnswers)
            {
                items.Add(new TimelineItemDto("user", Text: entry.Composed));
            }
        }

        // 历史被压缩/裁剪导致锚点越界时，统计仍追加到末尾，避免丢数据。
        foreach (RunStatsRecord run in (runs ?? []).Where(r => r.Anchor > session.ChatHistory.Count))
        {
            if (!items.Any(item => item.Type == "run" && item.Run?.At == run.At))
            {
                items.Add(ToRunItem(run));
            }
        }

        return items;
    }

    private static TimelineItemDto ToRunItem(RunStatsRecord run) => new("run")
    {
        Run = new RunStatsDto(
            run.Iterations,
            run.ToolCalls,
            run.DurationMs,
            run.InputTokens,
            run.OutputTokens,
            run.Status,
            run.Error,
            run.At,
            run.ContextTokens,
            run.ContextBudget,
            run.TerminationReason),
    };

    /// <summary>合并工具元数据：历史恢复时补齐类别、耗时、状态与审批拒绝标记。</summary>
    private static TimelineItemDto WithMeta(
        TimelineItemDto item,
        IReadOnlyDictionary<string, ToolMetaRecord>? toolMeta)
    {
        if (item.Type != "tool" || string.IsNullOrEmpty(item.CallId) || toolMeta is null ||
            !toolMeta.TryGetValue(item.CallId, out ToolMetaRecord? meta))
        {
            return item;
        }

        bool denied = string.Equals(meta.Status, "denied", StringComparison.OrdinalIgnoreCase);
        string? status = denied
            ? "denied"
            : item.IsError == true
                ? "error"
                : meta.Status;
        return item with
        {
            Category = meta.Category ?? item.Category,
            DurationMs = meta.DurationMs ?? item.DurationMs,
            Status = string.IsNullOrEmpty(status) ? item.Status : status,
            Denied = denied ? true : item.Denied,
        };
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
