using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Core.MultiAgent;
using AgentHarness.Data;

namespace AgentHarness.Web;

/// <summary>团队接口 DTO 与实体映射。</summary>
public static class TeamContracts
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static TeamMemberDto ToDto(AgentTeamMemberEntity entity)
    {
        var errors = new List<string>();
        return new TeamMemberDto
        {
            MemberId = entity.MemberId,
            AgentId = entity.AgentId,
            TeamId = entity.NestedTeamId,
            Name = entity.Name,
            Role = entity.Role,
            SortOrder = entity.SortOrder,
            Weight = entity.Weight,
            Enabled = entity.Enabled,
            ToolAllow = TeamValidation.ParseAllowList(entity.ToolAllowJson, "工具", errors),
            SkillAllow = TeamValidation.ParseAllowList(entity.SkillAllowJson, "技能", errors),
            McpAllow = TeamValidation.ParseAllowList(entity.McpAllowJson, "MCP", errors),
            Instructions = entity.Instructions,
        };
    }

    public static TeamDefinition ToDefinition(AgentTeamEntity entity, IReadOnlyList<AgentTeamMemberEntity> members)
        => new()
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            Strategy = ParseStrategy(entity.Strategy),
            FailurePolicy = string.Equals(entity.FailurePolicy, "continue", StringComparison.OrdinalIgnoreCase)
                ? TeamFailurePolicy.Continue
                : TeamFailurePolicy.FailFast,
            MaxMembers = entity.MaxMembers,
            MaxConcurrency = entity.MaxConcurrency,
            MaxDepth = entity.MaxDepth,
            MaxTokens = entity.MaxTokens,
            MaxWallClockSeconds = entity.MaxWallClockSeconds,
            MaxHandoffs = entity.MaxHandoffs,
            MaxRounds = entity.MaxRounds,
            MaxRetries = entity.MaxRetries,
            SupervisorMemberId = entity.SupervisorMemberId,
            Enabled = entity.Enabled,
            Members = members.Select(ToDefinition).ToList(),
        };

    public static TeamMemberDefinition ToDefinition(AgentTeamMemberEntity entity)
    {
        var errors = new List<string>();
        return new TeamMemberDefinition
        {
            MemberId = entity.MemberId,
            AgentId = entity.AgentId,
            TeamId = entity.NestedTeamId,
            Name = entity.Name,
            Role = ParseRole(entity.Role),
            SortOrder = entity.SortOrder,
            Weight = entity.Weight,
            Enabled = entity.Enabled,
            ToolAllow = TeamValidation.ParseAllowList(entity.ToolAllowJson, "工具", errors),
            SkillAllow = TeamValidation.ParseAllowList(entity.SkillAllowJson, "技能", errors),
            McpAllow = TeamValidation.ParseAllowList(entity.McpAllowJson, "MCP", errors),
            Instructions = entity.Instructions,
        };
    }

    public static AgentTeamEntity ToEntity(TeamDefinition team, string? actor, int version = 0)
    {
        DateTime now = DateTime.UtcNow;
        return new AgentTeamEntity
        {
            Id = team.Id,
            Name = team.Name.Trim(),
            Description = string.IsNullOrWhiteSpace(team.Description) ? null : team.Description.Trim(),
            Strategy = ToWire(team.Strategy),
            FailurePolicy = ToWire(team.FailurePolicy),
            MaxMembers = team.MaxMembers,
            MaxConcurrency = team.MaxConcurrency,
            MaxDepth = team.MaxDepth,
            MaxTokens = team.MaxTokens,
            MaxWallClockSeconds = team.MaxWallClockSeconds,
            MaxHandoffs = team.MaxHandoffs,
            MaxRounds = team.MaxRounds,
            MaxRetries = team.MaxRetries,
            SupervisorMemberId = string.IsNullOrWhiteSpace(team.SupervisorMemberId) ? null : team.SupervisorMemberId,
            Enabled = team.Enabled,
            Version = version,
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    public static List<AgentTeamMemberEntity> ToMemberEntities(TeamDefinition team)
    {
        DateTime now = DateTime.UtcNow;
        return team.Members.Select(member => new AgentTeamMemberEntity
        {
            TeamId = team.Id,
            MemberId = member.MemberId,
            AgentId = member.AgentId,
            NestedTeamId = member.TeamId,
            Name = member.Name.Trim(),
            Role = ToWire(member.Role),
            SortOrder = member.SortOrder,
            Weight = member.Weight,
            Enabled = member.Enabled,
            ToolAllowJson = TeamValidation.SerializeAllowList(member.ToolAllow),
            SkillAllowJson = TeamValidation.SerializeAllowList(member.SkillAllow),
            McpAllowJson = TeamValidation.SerializeAllowList(member.McpAllow),
            Instructions = string.IsNullOrWhiteSpace(member.Instructions) ? null : member.Instructions,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();
    }

    public static string SerializeDefinition(TeamDefinition team) => JsonSerializer.Serialize(team, JsonOptions);

    public static TeamDefinition? DeserializeDefinition(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TeamDefinition>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string ToWire(TeamStrategy strategy) => strategy switch
    {
        TeamStrategy.Parallel => "parallel",
        TeamStrategy.Supervisor => "supervisor",
        TeamStrategy.GroupChat => "groupchat",
        TeamStrategy.Debate => "debate",
        _ => "sequential",
    };

    public static string ToWire(TeamFailurePolicy policy) => policy == TeamFailurePolicy.Continue ? "continue" : "fail_fast";

    public static string ToWire(TeamMemberRole role) => role switch
    {
        TeamMemberRole.Lead => "lead",
        TeamMemberRole.Supervisor => "supervisor",
        TeamMemberRole.Reviewer => "reviewer",
        _ => "worker",
    };

    public static string ToWire(TeamRunStatus status) => status switch
    {
        TeamRunStatus.Queued => "queued",
        TeamRunStatus.Running => "running",
        TeamRunStatus.Paused => "paused",
        TeamRunStatus.Completed => "completed",
        TeamRunStatus.Partial => "partial",
        TeamRunStatus.Failed => "failed",
        TeamRunStatus.Cancelled => "cancelled",
        TeamRunStatus.TimedOut => "timedout",
        TeamRunStatus.BudgetExhausted => "budget_exhausted",
        TeamRunStatus.Interrupted => "interrupted",
        _ => "unknown",
    };

    public static string ToWire(TeamAgentStatus status) => status switch
    {
        TeamAgentStatus.Pending => "pending",
        TeamAgentStatus.Running => "running",
        TeamAgentStatus.Completed => "completed",
        TeamAgentStatus.Failed => "failed",
        TeamAgentStatus.Cancelled => "cancelled",
        TeamAgentStatus.Skipped => "skipped",
        TeamAgentStatus.TimedOut => "timedout",
        TeamAgentStatus.BudgetExhausted => "budget_exhausted",
        TeamAgentStatus.Interrupted => "interrupted",
        _ => "unknown",
    };

    public static bool IsTerminal(string status)
        => status is "completed" or "partial" or "failed" or "cancelled" or "timedout" or "budget_exhausted" or "interrupted";

    private static TeamStrategy ParseStrategy(string value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "parallel" => TeamStrategy.Parallel,
            "supervisor" => TeamStrategy.Supervisor,
            "groupchat" or "group_chat" or "group-chat" => TeamStrategy.GroupChat,
            "debate" => TeamStrategy.Debate,
            _ => TeamStrategy.Sequential,
        };

    private static TeamMemberRole ParseRole(string value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "lead" => TeamMemberRole.Lead,
            "supervisor" => TeamMemberRole.Supervisor,
            "reviewer" => TeamMemberRole.Reviewer,
            _ => TeamMemberRole.Worker,
        };
}

public sealed class TeamMemberDto
{
    public string MemberId { get; set; } = string.Empty;

    public string AgentId { get; set; } = string.Empty;

    /// <summary>嵌套团队 ID；非空时该成员执行另一个团队。</summary>
    public string? TeamId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Role { get; set; } = "worker";

    public int SortOrder { get; set; }

    public int Weight { get; set; } = 1;

    public bool Enabled { get; set; } = true;

    public IReadOnlyList<string>? ToolAllow { get; set; }

    public IReadOnlyList<string>? SkillAllow { get; set; }

    public IReadOnlyList<string>? McpAllow { get; set; }

    public string? Instructions { get; set; }
}

public sealed class TeamDto
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public string Strategy { get; set; } = "sequential";

    public string FailurePolicy { get; set; } = "fail_fast";

    public int MaxMembers { get; set; }

    public int MaxConcurrency { get; set; }

    public int MaxDepth { get; set; }

    public int MaxTokens { get; set; }

    public int MaxWallClockSeconds { get; set; }

    public int MaxHandoffs { get; set; }

    public int MaxRounds { get; set; }

    public int MaxRetries { get; set; }

    public string? SupervisorMemberId { get; set; }

    public bool Enabled { get; set; }

    public bool IsSystem { get; set; }

    public int Version { get; set; }

    public string? CreatedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public int MemberCount { get; set; }

    public IReadOnlyList<TeamMemberDto> Members { get; set; } = [];

    public TeamRunSummaryDto? LastRun { get; set; }

    public static TeamDto From(AgentTeamEntity entity, IReadOnlyList<AgentTeamMemberEntity> members)
    {
        return new TeamDto
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            Strategy = entity.Strategy,
            FailurePolicy = entity.FailurePolicy,
            MaxMembers = entity.MaxMembers,
            MaxConcurrency = entity.MaxConcurrency,
            MaxDepth = entity.MaxDepth,
            MaxTokens = entity.MaxTokens,
            MaxWallClockSeconds = entity.MaxWallClockSeconds,
            MaxHandoffs = entity.MaxHandoffs,
            MaxRounds = entity.MaxRounds,
            MaxRetries = entity.MaxRetries,
            SupervisorMemberId = entity.SupervisorMemberId,
            Enabled = entity.Enabled,
            IsSystem = entity.IsSystem,
            Version = entity.Version,
            CreatedBy = entity.CreatedBy,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt,
            MemberCount = members.Count,
            Members = members.Select(TeamContracts.ToDto).ToList(),
            LastRun = null,
        };
    }
}

public sealed class TeamUpsertRequest
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    public string? Strategy { get; set; }

    public string? FailurePolicy { get; set; }

    public int? MaxMembers { get; set; }

    public int? MaxConcurrency { get; set; }

    public int? MaxDepth { get; set; }

    public int? MaxTokens { get; set; }

    public int? MaxWallClockSeconds { get; set; }

    public int? MaxHandoffs { get; set; }

    public int? MaxRounds { get; set; }

    public int? MaxRetries { get; set; }

    public string? SupervisorMemberId { get; set; }

    public bool? Enabled { get; set; }

    public int? Version { get; set; }

    public List<TeamMemberDto>? Members { get; set; }
}

public sealed class TeamRunStartRequest
{
    public string? TeamId { get; set; }

    public string? Goal { get; set; }

    public string? Input { get; set; }

    public string? SessionId { get; set; }

    public string? ParentAgentId { get; set; }

    /// <summary>可选：运行级审批模式（readonly/all/deny）；为空沿用进程默认。</summary>
    public string? ApprovalMode { get; set; }
}

public sealed class TeamRunSummaryDto
{
    public string Id { get; set; } = string.Empty;

    public string TeamId { get; set; } = string.Empty;

    public string TeamName { get; set; } = string.Empty;

    public string Strategy { get; set; } = string.Empty;

    public string FailurePolicy { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string Goal { get; set; } = string.Empty;

    public string? Error { get; set; }

    public string? Summary { get; set; }

    public string? OwnerUserId { get; set; }

    public string? CreatedBy { get; set; }

    public string? ParentRunId { get; set; }

    public int Depth { get; set; }

    public bool ResumeFromCheckpoint { get; set; }

    /// <summary>运行级审批模式覆盖；null 表示沿用进程默认。</summary>
    public string? ApprovalMode { get; set; }

    public int AgentCount { get; set; }

    public int CompletedCount { get; set; }

    public int FailedCount { get; set; }

    public int HandoffCount { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long DurationMs { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public static TeamRunSummaryDto From(
        TeamRunEntity entity,
        int agentCount = 0,
        int completed = 0,
        int failed = 0,
        int handoffs = 0)
    {
        TeamUsage? usage = null;
        if (!string.IsNullOrWhiteSpace(entity.UsageJson))
        {
            try
            {
                usage = JsonSerializer.Deserialize<TeamUsage>(entity.UsageJson, TeamContracts.JsonOptions);
            }
            catch (JsonException)
            {
                usage = null;
            }
        }

        return new TeamRunSummaryDto
        {
            Id = entity.Id,
            TeamId = entity.TeamId,
            TeamName = entity.TeamName,
            Strategy = entity.Strategy,
            FailurePolicy = entity.FailurePolicy,
            Status = entity.Status,
            Goal = entity.Goal,
            Error = entity.Error,
            Summary = null,
            OwnerUserId = entity.OwnerUserId,
            CreatedBy = entity.CreatedBy,
            ParentRunId = entity.ParentRunId,
            Depth = entity.Depth,
            ResumeFromCheckpoint = entity.ResumeFromCheckpoint,
            ApprovalMode = entity.ApprovalMode,
            AgentCount = agentCount,
            CompletedCount = completed,
            FailedCount = failed,
            HandoffCount = handoffs,
            InputTokens = usage?.InputTokens ?? 0,
            OutputTokens = usage?.OutputTokens ?? 0,
            DurationMs = entity.StartedAt is { } started
                ? (long)((entity.CompletedAt ?? DateTime.UtcNow) - started).TotalMilliseconds
                : 0,
            CreatedAt = entity.CreatedAt,
            StartedAt = entity.StartedAt,
            CompletedAt = entity.CompletedAt,
        };
    }
}

public sealed class TeamRunDetailDto
{
    public TeamRunSummaryDto Run { get; set; } = new();

    public TeamBudgetSnapshot? Budget { get; set; }

    public TeamUsage Usage { get; set; } = new();

    public IReadOnlyList<TeamAgentRunDto> Agents { get; set; } = [];

    public IReadOnlyList<TeamHandoffDto> Handoffs { get; set; } = [];

    public IReadOnlyList<TeamArtifactDto> Artifacts { get; set; } = [];

    public TeamRunResult? Result { get; set; }

    /// <summary>是否存在可恢复检查点。</summary>
    public bool HasCheckpoint { get; set; }
}

public sealed class TeamAgentRunDto
{
    public string Id { get; set; } = string.Empty;

    public string MemberId { get; set; } = string.Empty;

    public string AgentId { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string? TaskBrief { get; set; }

    public string? OutputText { get; set; }

    public string? Error { get; set; }

    public string? ChildSessionId { get; set; }

    public string? ParentAgentRunId { get; set; }

    public string? HandoffFromMemberId { get; set; }

    public int Attempt { get; set; }

    public int SortOrder { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long DurationMs { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public static TeamAgentRunDto From(TeamAgentRunEntity entity) => new()
    {
        Id = entity.Id,
        MemberId = entity.MemberId,
        AgentId = entity.AgentId,
        Role = entity.Role,
        Status = entity.Status,
        TaskBrief = entity.TaskBrief,
        OutputText = entity.OutputText,
        Error = entity.Error,
        ChildSessionId = entity.ChildSessionId,
        ParentAgentRunId = entity.ParentAgentRunId,
        HandoffFromMemberId = entity.HandoffFromMemberId,
        Attempt = entity.Attempt,
        SortOrder = entity.SortOrder,
        InputTokens = entity.InputTokens,
        OutputTokens = entity.OutputTokens,
        DurationMs = entity.DurationMs,
        CreatedAt = entity.CreatedAt,
        StartedAt = entity.StartedAt,
        CompletedAt = entity.CompletedAt,
    };
}

public sealed class TeamHandoffDto
{
    public string Id { get; set; } = string.Empty;

    public string FromMemberId { get; set; } = string.Empty;

    public string ToMemberId { get; set; } = string.Empty;

    public string? Reason { get; set; }

    public string? Brief { get; set; }

    public string? PayloadJson { get; set; }

    public string Status { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    public static TeamHandoffDto From(TeamHandoffEntity entity) => new()
    {
        Id = entity.Id,
        FromMemberId = entity.FromMemberId,
        ToMemberId = entity.ToMemberId,
        Reason = entity.Reason,
        Brief = entity.Brief,
        PayloadJson = entity.PayloadJson,
        Status = entity.Status,
        CreatedAt = entity.CreatedAt,
    };
}

public sealed class TeamArtifactDto
{
    public string Id { get; set; } = string.Empty;

    public string? AgentRunId { get; set; }

    public string? MemberId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public int SizeChars { get; set; }

    public DateTime CreatedAt { get; set; }

    public static TeamArtifactDto From(TeamArtifactEntity entity) => new()
    {
        Id = entity.Id,
        AgentRunId = entity.AgentRunId,
        MemberId = entity.MemberId,
        Name = entity.Name,
        Kind = entity.Kind,
        Content = entity.Content,
        SizeChars = entity.SizeChars,
        CreatedAt = entity.CreatedAt,
    };
}
