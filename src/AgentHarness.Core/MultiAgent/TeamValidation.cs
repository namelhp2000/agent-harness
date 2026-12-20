using System.Text.RegularExpressions;

namespace AgentHarness.Core.MultiAgent;

/// <summary>团队定义校验结果：错误列表为空表示通过。</summary>
public sealed record TeamValidationResult(IReadOnlyList<string> Errors)
{
    public bool Ok => this.Errors.Count == 0;

    public static readonly TeamValidationResult Success = new([]);
}

/// <summary>Agent 的有效能力：用于校验成员声明“只收窄、不放大”。</summary>
public sealed record TeamAgentCapabilities(
    IReadOnlySet<string> Tools,
    IReadOnlySet<string> Skills,
    IReadOnlySet<string> McpServers);

/// <summary>能力目录：Web 层从运行时快照提供，Core 校验不直接依赖 WebHostState。</summary>
public interface ITeamCapabilityCatalog
{
    TeamAgentCapabilities? Resolve(string agentId);
}

/// <summary>团队定义校验（保存时）与运行前预算/权限二次校验。</summary>
public static partial class TeamValidation
{
    public const int MaxMembersUpperBound = 50;

    public const int MaxConcurrencyUpperBound = 16;

    public const int MaxDepthUpperBound = 4;

    public const int MaxRetriesUpperBound = 3;

    public const int MemberIdMaxLength = 64;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    /// <summary>校验团队定义本身（不查询 Agent 运行时）。</summary>
    public static TeamValidationResult Validate(TeamDefinition team)
    {
        var errors = new List<string>();
        if (!IdPattern().IsMatch(team.Id ?? string.Empty))
        {
            errors.Add("团队 ID 只能包含字母、数字、下划线和短横线（1-64）。");
        }

        if (string.IsNullOrWhiteSpace(team.Name) || team.Name.Length > 128)
        {
            errors.Add("团队名称不能为空且不超过 128 字符。");
        }

        if (!Enum.IsDefined(team.Strategy))
        {
            errors.Add("Strategy 必须是 sequential/parallel/supervisor/groupchat/debate。");
        }

        if (!Enum.IsDefined(team.FailurePolicy))
        {
            errors.Add("FailurePolicy 必须是 fail_fast/continue。");
        }

        if (team.MaxMembers is < 1 or > MaxMembersUpperBound)
        {
            errors.Add($"MaxMembers 需在 1-{MaxMembersUpperBound} 之间。");
        }

        if (team.MaxConcurrency is < 1 or > MaxConcurrencyUpperBound)
        {
            errors.Add($"MaxConcurrency 需在 1-{MaxConcurrencyUpperBound} 之间。");
        }

        if (team.MaxDepth is < 0 or > MaxDepthUpperBound)
        {
            errors.Add($"MaxDepth 需在 0-{MaxDepthUpperBound} 之间。");
        }

        if (team.MaxTokens < 0)
        {
            errors.Add("MaxTokens 不能为负数（0 表示不限）。");
        }

        if (team.MaxWallClockSeconds < 0)
        {
            errors.Add("MaxWallClockSeconds 不能为负数（0 表示不限）。");
        }

        if (team.MaxHandoffs < 0)
        {
            errors.Add("MaxHandoffs 不能为负数（0 表示不限）。");
        }

        if (team.MaxRounds is < 0 or > TeamLimits.MaxRoundsUpperBound)
        {
            errors.Add($"MaxRounds 需在 0-{TeamLimits.MaxRoundsUpperBound} 之间。");
        }
        else if (team.Strategy is TeamStrategy.GroupChat or TeamStrategy.Debate && team.MaxRounds < 1)
        {
            errors.Add("群聊/辩论的 MaxRounds 需在 1-20 之间。");
        }

        if (team.MaxRetries is < 0 or > MaxRetriesUpperBound)
        {
            errors.Add($"MaxRetries 需在 0-{MaxRetriesUpperBound} 之间。");
        }

        IReadOnlyList<TeamMemberDefinition> members = team.Members;
        if (members.Count == 0)
        {
            errors.Add("团队至少需要一个成员。");
        }

        if (members.Count > team.MaxMembers)
        {
            errors.Add($"成员数 {members.Count} 超过 MaxMembers={team.MaxMembers}。");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TeamMemberDefinition member in members)
        {
            if (!IdPattern().IsMatch(member.MemberId ?? string.Empty) || (member.MemberId?.Length ?? 0) > MemberIdMaxLength)
            {
                errors.Add($"成员 ID '{member.MemberId}' 非法（字母、数字、下划线、短横线，1-64）。");
            }
            else if (!ids.Add(member.MemberId ?? string.Empty))
            {
                errors.Add($"成员 ID '{member.MemberId}' 重复。");
            }

            if (string.IsNullOrWhiteSpace(member.AgentId) && string.IsNullOrWhiteSpace(member.TeamId))
            {
                errors.Add($"成员 '{member.MemberId}' 必须引用 Agent 或嵌套团队之一。");
            }
            else if (!string.IsNullOrWhiteSpace(member.AgentId) && !string.IsNullOrWhiteSpace(member.TeamId))
            {
                errors.Add($"成员 '{member.MemberId}' 不能同时引用 Agent 与嵌套团队。");
            }

            if (!string.IsNullOrWhiteSpace(member.TeamId))
            {
                if (!IdPattern().IsMatch(member.TeamId) || member.TeamId.Length > MemberIdMaxLength)
                {
                    errors.Add($"成员 '{member.MemberId}' 的嵌套团队 ID '{member.TeamId}' 非法。");
                }

                if (string.Equals(member.TeamId, team.Id, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"成员 '{member.MemberId}' 不能引用团队自身（{team.Id}）。");
                }
            }

            if (string.IsNullOrWhiteSpace(member.Name) || member.Name.Length > 128)
            {
                errors.Add($"成员 '{member.MemberId}' 名称不能为空且不超过 128 字符。");
            }

            if (member.SortOrder < 0)
            {
                errors.Add($"成员 '{member.MemberId}' 的 SortOrder 不能为负数。");
            }

            if (member.Weight is < 1 or > 100)
            {
                errors.Add($"成员 '{member.MemberId}' 的 Weight 需在 1-100 之间。");
            }

            ValidateAllowList(member.ToolAllow, "工具", member.MemberId ?? string.Empty, errors);
            ValidateAllowList(member.SkillAllow, "技能", member.MemberId ?? string.Empty, errors);
            ValidateAllowList(member.McpAllow, "MCP", member.MemberId ?? string.Empty, errors);
        }

        if (team.Strategy == TeamStrategy.Supervisor)
        {
            TeamMemberDefinition? supervisor = team.ResolveSupervisor();
            if (supervisor is null)
            {
                errors.Add("监督者策略必须能解析出监督者成员。");
            }

            if (!members.Any(member => member.Enabled && member.Role != TeamMemberRole.Supervisor))
            {
                errors.Add("监督者策略至少需要一个可交接的非监督者成员。");
            }
            else if (supervisor is not null &&
                     !members.Any(member =>
                         member.Enabled &&
                         !string.Equals(member.MemberId, supervisor.MemberId, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add("监督者策略至少需要一个可交接的其他启用成员。");
            }

            if (!string.IsNullOrWhiteSpace(team.SupervisorMemberId) &&
                !members.Any(member => string.Equals(member.MemberId, team.SupervisorMemberId, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"SupervisorMemberId '{team.SupervisorMemberId}' 不在成员列表中。");
            }
        }

        if (team.Strategy == TeamStrategy.Sequential &&
            !members.Any(member => member.Enabled && member.Role != TeamMemberRole.Supervisor))
        {
            errors.Add("顺序编排至少需要一个启用的非监督者成员。");
        }

        if (team.Strategy is TeamStrategy.GroupChat or TeamStrategy.Debate)
        {
            int executable = members.Count(member => member.Enabled && member.Role != TeamMemberRole.Supervisor);
            if (executable < 2)
            {
                errors.Add($"{team.Strategy} 策略至少需要两个可执行成员。");
            }

            if (team.MaxRounds < 1)
            {
                errors.Add($"{team.Strategy} 策略的 MaxRounds 至少为 1。");
            }
        }

        if (members.Any(member => !string.IsNullOrWhiteSpace(member.TeamId)) && team.MaxDepth < 1)
        {
            errors.Add("存在嵌套团队成员时 MaxDepth 至少为 1。");
        }

        return new TeamValidationResult(errors);
    }

    /// <summary>
    /// 团队引用图校验：环、缺失团队、重复委派同一团队、超出 MaxDepth。
    /// <paramref name="graph"/> 由宿主一次性加载（保存/启动前调用）。
    /// </summary>
    public static TeamValidationResult ValidateNestedGraph(
        TeamDefinition root,
        IReadOnlyDictionary<string, TeamDefinition> graph)
    {
        var errors = new List<string>();
        var path = new List<string> { root.Id };
        Visit(root, 0, path);
        return new TeamValidationResult(errors);

        void Visit(TeamDefinition current, int depth, List<string> currentPath)
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TeamMemberDefinition member in current.Members)
            {
                if (string.IsNullOrWhiteSpace(member.TeamId))
                {
                    continue;
                }

                string childId = member.TeamId;
                if (!referenced.Add(childId))
                {
                    errors.Add($"团队 '{current.Id}' 重复委派同一个嵌套团队 '{childId}'。");
                }

                if (currentPath.Contains(childId, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"团队引用环：{string.Join(" -> ", currentPath)} -> {childId}。");
                    continue;
                }

                if (depth + 1 > current.MaxDepth)
                {
                    errors.Add($"团队 '{current.Id}' 的嵌套深度 {depth + 1} 超过 MaxDepth={current.MaxDepth}。");
                    continue;
                }

                if (!graph.TryGetValue(childId, out TeamDefinition? child))
                {
                    errors.Add($"成员 '{member.MemberId}' 引用的团队 '{childId}' 不存在。");
                    continue;
                }

                Visit(child, depth + 1, [.. currentPath, childId]);
            }
        }
    }

    /// <summary>用运行时能力目录校验成员声明的工具/技能/MCP 是否越权。</summary>
    public static TeamValidationResult ValidateCapabilities(TeamDefinition team, ITeamCapabilityCatalog catalog)
    {
        var errors = new List<string>();
        foreach (TeamMemberDefinition member in team.Members)
        {
            if (!string.IsNullOrWhiteSpace(member.TeamId))
            {
                // 嵌套团队成员的能力由子团队运行时再收窄，这里不按 Agent 档案校验。
                continue;
            }

            TeamAgentCapabilities? capabilities = catalog.Resolve(member.AgentId);
            if (capabilities is null)
            {
                errors.Add($"成员 '{member.MemberId}' 引用的 Agent '{member.AgentId}' 不存在或未启用。");
                continue;
            }

            ValidateSubset(member.ToolAllow, capabilities.Tools, "工具", member, errors);
            ValidateSubset(member.SkillAllow, capabilities.Skills, "技能", member, errors);
            ValidateSubset(member.McpAllow, capabilities.McpServers, "MCP 服务器", member, errors);
        }

        return new TeamValidationResult(errors);
    }

    /// <summary>运行前二次校验：预算/权限/启用状态；任何一条失败都不启动。</summary>
    public static TeamValidationResult ValidateBeforeRun(TeamDefinition team, int depth)
    {
        var errors = new List<string>(Validate(team).Errors);
        if (!team.Enabled)
        {
            errors.Add("团队已禁用，不能启动运行。");
        }

        if (depth > team.MaxDepth)
        {
            errors.Add($"运行深度 {depth} 超过团队 MaxDepth={team.MaxDepth}。");
        }

        if (team.ExecutableMembers.Count == 0)
        {
            errors.Add("团队没有可执行成员。");
        }

        return new TeamValidationResult(errors);
    }

    /// <summary>解析 JSON 字符串数组；null/空返回 null（表示继承），非法返回空数组并记录错误。</summary>
    public static IReadOnlyList<string>? ParseAllowList(string? json, string field, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            string[]? values = System.Text.Json.JsonSerializer.Deserialize<string[]>(json);
            if (values is null)
            {
                return null;
            }

            return values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (System.Text.Json.JsonException)
        {
            errors.Add($"{field} 不是合法的字符串数组 JSON。");
            return [];
        }
    }

    public static string? SerializeAllowList(IReadOnlyList<string>? values)
        => values is null
            ? null
            : System.Text.Json.JsonSerializer.Serialize(values.Distinct(StringComparer.OrdinalIgnoreCase).ToList());

    private static void ValidateAllowList(IReadOnlyList<string>? values, string label, string memberId, List<string> errors)
    {
        if (values is null)
        {
            return;
        }

        foreach (string value in values)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                value is "*" or ".." ||
                value.Contains("..", StringComparison.Ordinal) ||
                value.Contains('/', StringComparison.Ordinal) ||
                value.Contains('\\', StringComparison.Ordinal))
            {
                errors.Add($"成员 '{memberId}' 的{label}白名单包含非法项 '{value}'。");
            }
        }
    }

    private static void ValidateSubset(
        IReadOnlyList<string>? declared,
        IReadOnlySet<string> allowed,
        string label,
        TeamMemberDefinition member,
        List<string> errors)
    {
        if (declared is null)
        {
            return;
        }

        foreach (string value in declared)
        {
            if (!allowed.Contains(value))
            {
                errors.Add($"成员 '{member.MemberId}' 声明的{label} '{value}' 不在 Agent '{member.AgentId}' 的有效范围内。");
            }
        }
    }
}
