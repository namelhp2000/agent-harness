using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AgentHarness.Core.MultiAgent;

/// <summary>团队编排策略。新增策略只需实现 <see cref="ITeamStrategy"/> 并注册。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TeamStrategy>))]
public enum TeamStrategy
{
    Sequential,
    Parallel,
    Supervisor,
    GroupChat,
    Debate,
}

/// <summary>失败策略：快速失败会取消其余成员；继续则允许部分成功。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TeamFailurePolicy>))]
public enum TeamFailurePolicy
{
    FailFast,
    Continue,
}

/// <summary>TeamRun 状态机（终态不可再迁移）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TeamRunStatus>))]
public enum TeamRunStatus
{
    Queued,
    Running,
    Paused,
    Completed,
    Partial,
    Failed,
    Cancelled,
    TimedOut,
    BudgetExhausted,
    Interrupted,
}

/// <summary>单个子智能体运行状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TeamAgentStatus>))]
public enum TeamAgentStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
    Skipped,
    TimedOut,
    BudgetExhausted,
    Interrupted,
}

/// <summary>团队成员角色；supervisor 只负责选择与汇总，不参与普通顺序编排的执行。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TeamMemberRole>))]
public enum TeamMemberRole
{
    Lead,
    Worker,
    Supervisor,
    Reviewer,
}

[JsonConverter(typeof(JsonStringEnumConverter<TeamHandoffStatus>))]
public enum TeamHandoffStatus
{
    Pending,
    Accepted,
    Completed,
    Rejected,
}

/// <summary>团队成员定义：只引用现有 Agent 档案，声明可收窄的能力范围。</summary>
public sealed class TeamMemberDefinition
{
    public required string MemberId { get; init; }

    /// <summary>引用的 Agent 档案；与 <see cref="TeamId"/> 二选一。</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>嵌套团队引用；非空时该成员实际执行另一个团队（受 MaxDepth 约束）。</summary>
    public string? TeamId { get; init; }

    public required string Name { get; init; }

    public TeamMemberRole Role { get; init; } = TeamMemberRole.Worker;

    public int SortOrder { get; init; }

    public int Weight { get; init; } = 1;

    public bool Enabled { get; init; } = true;

    /// <summary>工具白名单；null 表示继承 Agent 档案。</summary>
    public IReadOnlyList<string>? ToolAllow { get; init; }

    /// <summary>技能白名单；null 表示继承 Agent 档案。</summary>
    public IReadOnlyList<string>? SkillAllow { get; init; }

    /// <summary>MCP 服务器白名单；null 表示继承 Agent 档案。</summary>
    public IReadOnlyList<string>? McpAllow { get; init; }

    public string? Instructions { get; init; }
}

/// <summary>团队定义（持久化实体与运行时共享的领域模型）。</summary>
public sealed class TeamDefinition
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public TeamStrategy Strategy { get; init; } = TeamStrategy.Sequential;

    public TeamFailurePolicy FailurePolicy { get; init; } = TeamFailurePolicy.FailFast;

    public int MaxMembers { get; init; } = 12;

    public int MaxConcurrency { get; init; } = 3;

    public int MaxDepth { get; init; } = 1;

    public int MaxTokens { get; init; } = 100_000;

    public int MaxWallClockSeconds { get; init; } = 900;

    public int MaxHandoffs { get; init; } = 12;

    /// <summary>群聊/辩论的最大轮次（有界，避免无界循环）。</summary>
    public int MaxRounds { get; init; } = 3;

    public int MaxRetries { get; init; }

    public string? SupervisorMemberId { get; init; }

    public bool Enabled { get; init; } = true;

    public IReadOnlyList<TeamMemberDefinition> Members { get; init; } = [];

    /// <summary>可参与实际执行的成员（跳过禁用与监督者）。</summary>
    public IReadOnlyList<TeamMemberDefinition> ExecutableMembers => this.Strategy == TeamStrategy.Supervisor
        ? this.Members.Where(member => member.Enabled && member.Role != TeamMemberRole.Supervisor).ToList()
        : this.Members.Where(member => member.Enabled).ToList();

    /// <summary>监督者成员：显式配置优先，否则 Role=Supervisor，最后回退首个启用成员。</summary>
    public TeamMemberDefinition? ResolveSupervisor()
    {
        if (!string.IsNullOrWhiteSpace(this.SupervisorMemberId))
        {
            return this.Members.FirstOrDefault(member =>
                string.Equals(member.MemberId, this.SupervisorMemberId, StringComparison.OrdinalIgnoreCase));
        }

        return this.Members.FirstOrDefault(member => member.Enabled && member.Role == TeamMemberRole.Supervisor)
            ?? this.Members.FirstOrDefault(member => member.Enabled);
    }
}

/// <summary>预算快照：创建 run 时固化，运行中不可被配置热更新改变。</summary>
public sealed record TeamBudgetSnapshot(
    int MaxMembers,
    int MaxConcurrency,
    int MaxDepth,
    int MaxTokens,
    int MaxWallClockSeconds,
    int MaxHandoffs,
    int MaxRetries,
    int MaxRounds = 0)
{
    public static TeamBudgetSnapshot From(TeamDefinition team) => new(
        team.MaxMembers,
        team.MaxConcurrency,
        team.MaxDepth,
        team.MaxTokens,
        team.MaxWallClockSeconds,
        team.MaxHandoffs,
        team.MaxRetries,
        team.MaxRounds);
}

/// <summary>一次成员执行的上下文（Core 不依赖 Web/DB）。</summary>
public sealed class TeamAgentExecutionContext
{
    public required TeamDefinition Team { get; init; }

    public required TeamMemberDefinition Member { get; init; }

    public required string RunId { get; init; }

    public required string AgentRunId { get; init; }

    public required string Brief { get; init; }

    public required TeamBudgetTracker Budget { get; init; }

    public string? ParentAgentRunId { get; init; }

    public string? HandoffFromMemberId { get; init; }

    public int Attempt { get; init; }

    public int Depth { get; init; }

    /// <summary>嵌套链上允许的最大绝对深度（根团队 MaxDepth 与各级团队 MaxDepth 取小）。</summary>
    public int MaxDepthCeiling { get; init; } = int.MaxValue;

    /// <summary>同批可能并发执行的嵌套团队成员数量；用于把剩余 token 公平预留，避免并行超支。</summary>
    public int NestedSiblingCount { get; init; } = 1;
}

/// <summary>成员执行结果（结构化，聚合与部分失败的基础）。</summary>
public sealed class TeamAgentResult
{
    public required string AgentRunId { get; init; }

    public required string MemberId { get; init; }

    public required string AgentId { get; init; }

    public TeamMemberRole Role { get; init; }

    public TeamAgentStatus Status { get; set; }

    public string? Text { get; set; }

    public string? Error { get; set; }

    public string? ChildSessionId { get; set; }

    /// <summary>嵌套团队成员的子 TeamRun ID。</summary>
    public string? ChildTeamRunId { get; set; }

    public string? ParentAgentRunId { get; init; }

    public string? HandoffFromMemberId { get; init; }

    public int Attempt { get; set; }

    public int SortOrder { get; init; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long DurationMs { get; set; }

    public IReadOnlyList<TeamArtifact> Artifacts { get; set; } = [];

    public static TeamAgentResult Create(TeamAgentExecutionContext context) => new()
    {
        AgentRunId = context.AgentRunId,
        MemberId = context.Member.MemberId,
        AgentId = context.Member.AgentId,
        Role = context.Member.Role,
        Status = TeamAgentStatus.Pending,
        ParentAgentRunId = context.ParentAgentRunId,
        HandoffFromMemberId = context.HandoffFromMemberId,
        Attempt = context.Attempt,
        SortOrder = context.Member.SortOrder,
    };
}

/// <summary>文本/JSON 产物；子运行之间只通过显式产物引用传递。</summary>
public sealed record TeamArtifact(
    string Id,
    string RunId,
    string? AgentRunId,
    string? MemberId,
    string Name,
    string Kind,
    string Content,
    string ContentHash,
    int SizeChars);

/// <summary>交接记录。</summary>
public sealed record TeamHandoff(
    string Id,
    string RunId,
    string FromMemberId,
    string ToMemberId,
    string Reason,
    string Brief,
    TeamHandoffStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt = null,
    string? PayloadJson = null);

/// <summary>用量汇总。</summary>
public sealed class TeamUsage
{
    public int AgentRuns { get; set; }

    public int Handoffs { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long WallClockMs { get; set; }

    public long TotalTokens => this.InputTokens + this.OutputTokens;
}

/// <summary>TeamRun 聚合结果。</summary>
public sealed class TeamRunResult
{
    public required string RunId { get; init; }

    public required TeamRunStatus Status { get; set; }

    public string? Summary { get; set; }

    public string? Error { get; set; }

    public IReadOnlyList<TeamAgentResult> Outputs { get; set; } = [];

    public IReadOnlyList<TeamHandoff> Handoffs { get; set; } = [];

    public TeamUsage Usage { get; set; } = new();

    public string? CancelReason { get; set; }

    public bool Partial => this.Status == TeamRunStatus.Partial;

    public static TeamRunResult Empty(string runId) => new() { RunId = runId, Status = TeamRunStatus.Queued };
}

/// <summary>监督者决策：delegate 或 finish。解析失败时由编排器回退到确定性选择。</summary>
public sealed record SupervisorDecision(
    string Action,
    string? MemberId,
    string? Reason,
    string? Brief,
    string? Summary,
    string? ContextJson = null)
{
    public bool IsFinish => string.Equals(this.Action, "finish", StringComparison.OrdinalIgnoreCase);
}

/// <summary>编排器观察者：Web 层用它落库、发 SSE、审计，不把持久化细节带进 Core。</summary>
public interface ITeamRunObserver
{
    Task OnAgentQueuedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default);

    Task OnAgentStartedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default);

    Task OnAgentFinishedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default);

    Task OnHandoffAsync(TeamHandoff handoff, CancellationToken cancellationToken = default);

    Task OnEventAsync(string type, object payload, CancellationToken cancellationToken = default);
}

/// <summary>成员执行器：由宿主注入（构建收窄运行时、创建独立子会话、运行 Agent）。</summary>
public interface ITeamAgentExecutor
{
    Task<TeamAgentResult> ExecuteAsync(TeamAgentExecutionContext context, CancellationToken cancellationToken = default);
}

/// <summary>空观察者：单测/CLI 可直接使用。</summary>
public sealed class NullTeamRunObserver : ITeamRunObserver
{
    public static readonly NullTeamRunObserver Instance = new();

    public Task OnAgentQueuedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task OnAgentStartedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task OnAgentFinishedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task OnHandoffAsync(TeamHandoff handoff, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task OnEventAsync(string type, object payload, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

/// <summary>多智能体的硬边界：上下文包、简报与群聊转录都不得无界增长。</summary>
public static class TeamLimits
{
    /// <summary>单次交接简报最大字符数，超出截断并记录事件。</summary>
    public const int MaxHandoffBriefChars = 8_000;

    /// <summary>结构化上下文包（JSON）最大字符数，超出拒绝交接。</summary>
    public const int MaxHandoffPayloadChars = 16_000;

    /// <summary>群聊/辩论共享转录的最大字符数，保留最近内容。</summary>
    public const int MaxTranscriptChars = 6_000;

    /// <summary>群聊/辩论轮次上限。</summary>
    public const int MaxRoundsUpperBound = 20;

    /// <summary>终止标记：任一发言包含即结束群聊/辩论。</summary>
    public static readonly string[] TerminationMarkers = ["[[FINAL]]", "FINAL:", "已达成共识", "结论已明确"];
}

/// <summary>检查点中的成员结果：恢复时用于跳过已完成成员、重建前序上下文。</summary>
public sealed class TeamCheckpointMember
{
    public string MemberId { get; set; } = string.Empty;

    public string AgentRunId { get; set; } = string.Empty;

    public string AgentId { get; set; } = string.Empty;

    public string Status { get; set; } = "completed";

    public string? Text { get; set; }

    public string? Error { get; set; }

    public string? ChildTeamRunId { get; set; }

    public int SortOrder { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }
}

/// <summary>群聊/辩论的一条发言。</summary>
public sealed class TeamCheckpointMessage
{
    public string MemberId { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// 策略检查点：在成员边界持久化，重启后从最近检查点继续。
/// 已完成成员不会重跑；失败成员允许重试。
/// </summary>
public sealed class TeamCheckpointState
{
    public string Strategy { get; set; } = "sequential";

    public int Round { get; set; }

    /// <summary>轮内进度：当前轮已完成的发言/步骤数；恢复时从下一步继续，避免重复副作用。</summary>
    public int RoundStep { get; set; }

    /// <summary>团队配置指纹；恢复时与运行快照比对，不一致拒绝恢复。</summary>
    public string? TeamFingerprint { get; set; }

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    public int AgentRuns { get; set; }

    public int Handoffs { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public List<TeamCheckpointMember> Members { get; set; } = [];

    public List<TeamCheckpointMessage> Transcript { get; set; } = [];

    public List<string> UsedMembers { get; set; } = [];
}

/// <summary>检查点写入端：Web 层落库，Core 不依赖数据库。</summary>
public interface ITeamCheckpointSink
{
    Task SaveAsync(TeamCheckpointState state, CancellationToken cancellationToken = default);
}

/// <summary>
/// 团队配置指纹：策略、预算硬边界、成员引用与能力白名单的规范化摘要。
/// 运行快照不可变，恢复时用指纹确认“检查点与当前快照同一配置”，不同则拒绝恢复。
/// </summary>
public static class TeamFingerprint
{
    public static string Compute(TeamDefinition team)
    {
        var builder = new StringBuilder();
        builder.Append(team.Id).Append('|')
            .Append(team.Strategy.ToString().ToLowerInvariant()).Append('|')
            .Append(team.FailurePolicy.ToString().ToLowerInvariant()).Append('|')
            .Append(team.MaxMembers).Append('|')
            .Append(team.MaxConcurrency).Append('|')
            .Append(team.MaxDepth).Append('|')
            .Append(team.MaxTokens).Append('|')
            .Append(team.MaxWallClockSeconds).Append('|')
            .Append(team.MaxHandoffs).Append('|')
            .Append(team.MaxRounds).Append('|')
            .Append(team.MaxRetries).Append('|')
            .Append(team.SupervisorMemberId ?? string.Empty).AppendLine();
        foreach (TeamMemberDefinition member in team.Members.OrderBy(item => item.MemberId, StringComparer.Ordinal))
        {
            builder.Append(member.MemberId).Append('|')
                .Append(member.AgentId ?? string.Empty).Append('|')
                .Append(member.TeamId ?? string.Empty).Append('|')
                .Append(member.Role.ToString().ToLowerInvariant()).Append('|')
                .Append(member.SortOrder).Append('|')
                .Append(member.Weight).Append('|')
                .Append(member.Enabled ? '1' : '0').Append('|')
                .Append(JoinAllow(member.ToolAllow)).Append('|')
                .Append(JoinAllow(member.SkillAllow)).Append('|')
                .Append(JoinAllow(member.McpAllow)).Append('|')
                .Append(member.Instructions ?? string.Empty)
                .AppendLine();
        }

        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string JoinAllow(IReadOnlyList<string>? values)
        => values is null
            ? "-"
            : string.Join(",", values.OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
}
