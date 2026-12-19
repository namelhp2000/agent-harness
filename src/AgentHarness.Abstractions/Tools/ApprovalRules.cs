namespace AgentHarness.Abstractions.Tools;

/// <summary>审批规则作用域：global（管理员显式配置）、agent（按智能体）、session（按会话）。</summary>
public static class ApprovalScopes
{
    public const string Global = "global";
    public const string Agent = "agent";
    public const string Session = "session";

    public static string Normalize(string? scope)
        => scope?.Trim().ToLowerInvariant() switch
        {
            Agent => Agent,
            Session => Session,
            _ => Global,
        };
}

/// <summary>
/// 一条审批规则：按工具名或类别匹配，明确允许或拒绝。
/// 运行时“总是允许/拒绝”默认落到会话作用域并带过期时间，避免一次点击永久全局放行；
/// global 仅用于管理员显式配置或带审批管理权限的显式操作。
/// </summary>
public sealed record ApprovalRule(
    string? ToolPattern,
    string? Category,
    bool Allow,
    string? ScopeKind = null,
    string? ScopeId = null,
    DateTimeOffset? ExpiresAt = null,
    string? CreatedBy = null,
    long Id = 0)
{
    public string DecisionName => this.Allow ? "allow" : "deny";

    public string EffectiveScope => ApprovalScopes.Normalize(this.ScopeKind);

    public bool IsExpired(DateTimeOffset now) => this.ExpiresAt is { } expiresAt && expiresAt <= now;

    /// <summary>作用域匹配：global 命中所有；agent/session 需要对应的标识一致。</summary>
    public bool MatchesScope(string? sessionId, string? agentId, DateTimeOffset now)
    {
        if (this.IsExpired(now))
        {
            return false;
        }

        return this.EffectiveScope switch
        {
            ApprovalScopes.Session => !string.IsNullOrWhiteSpace(this.ScopeId) &&
                                      string.Equals(this.ScopeId, sessionId, StringComparison.Ordinal),
            ApprovalScopes.Agent => !string.IsNullOrWhiteSpace(this.ScopeId) &&
                                    string.Equals(this.ScopeId, agentId, StringComparison.Ordinal),
            _ => true,
        };
    }
}

/// <summary>
/// 审批规则集合（对应 agent-framework 的审批自动规则）。
/// 规则优先级高于审批模式：显式拒绝永远拒绝，显式允许在只读模式下也会放行。
/// </summary>
public sealed class ApprovalRuleSet
{
    private readonly List<ApprovalRule> _rules = [];

    public IReadOnlyList<ApprovalRule> Rules => this._rules;

    public ApprovalRuleSet()
    {
    }

    public ApprovalRuleSet(IEnumerable<ApprovalRule> rules)
    {
        foreach (ApprovalRule rule in rules)
        {
            this.Add(rule);
        }
    }

    public void Add(ApprovalRule rule)
    {
        bool duplicate = this._rules.Any(existing =>
            string.Equals(existing.ToolPattern, rule.ToolPattern, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.Category, rule.Category, StringComparison.OrdinalIgnoreCase) &&
            existing.Allow == rule.Allow &&
            string.Equals(existing.EffectiveScope, rule.EffectiveScope, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.ScopeId, rule.ScopeId, StringComparison.Ordinal));
        if (!duplicate)
        {
            this._rules.Add(rule);
        }
    }

    public void AddAllow(string toolPattern) => this.Add(new ApprovalRule(toolPattern, null, true));

    public void AddDeny(string toolPattern) => this.Add(new ApprovalRule(toolPattern, null, false));

    public bool Remove(string? toolPattern, string? category, bool? allow = null)
        => this._rules.RemoveAll(rule =>
            string.Equals(rule.ToolPattern, toolPattern, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rule.Category, category, StringComparison.OrdinalIgnoreCase) &&
            (allow is null || rule.Allow == allow)) > 0;

    public bool RemoveById(long id)
        => id > 0 && this._rules.RemoveAll(rule => rule.Id == id) > 0;

    public void Clear() => this._rules.Clear();

    /// <summary>计算规则结论；没有规则命中时返回 null（交给审批模式）。</summary>
    public ToolApprovalDecision? Evaluate(
        AITool tool,
        string? sessionId = null,
        string? agentId = null,
        DateTimeOffset? now = null)
    {
        DateTimeOffset at = now ?? DateTimeOffset.UtcNow;

        // 拒绝规则优先，避免“允许 *”意外覆盖显式拒绝。
        if (this._rules.Any(rule => !rule.Allow && Matches(rule, tool, sessionId, agentId, at)))
        {
            return ToolApprovalDecision.Deny;
        }

        if (this._rules.Any(rule => rule.Allow && Matches(rule, tool, sessionId, agentId, at)))
        {
            return ToolApprovalDecision.Approve;
        }

        return null;
    }

    public bool HasRuleFor(
        AITool tool,
        string? sessionId = null,
        string? agentId = null,
        DateTimeOffset? now = null)
        => this._rules.Any(rule => Matches(rule, tool, sessionId, agentId, now ?? DateTimeOffset.UtcNow));

    public bool HasRuleFor(
        string toolName,
        string? category,
        string? sessionId = null,
        string? agentId = null,
        DateTimeOffset? now = null)
    {
        DateTimeOffset at = now ?? DateTimeOffset.UtcNow;
        return this._rules.Any(rule =>
        {
            if (!rule.MatchesScope(sessionId, agentId, at))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(rule.Category) &&
                !string.Equals(rule.Category, category, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(rule.ToolPattern) && !GlobMatch(toolName, rule.ToolPattern))
            {
                return false;
            }

            return true;
        });
    }

    public static bool Matches(
        ApprovalRule rule,
        AITool tool,
        string? sessionId = null,
        string? agentId = null,
        DateTimeOffset? now = null)
    {
        if (!rule.MatchesScope(sessionId, agentId, now ?? DateTimeOffset.UtcNow))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.Category) &&
            !string.Equals(rule.Category, tool.Category, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(rule.ToolPattern) && !GlobMatch(tool.Name, rule.ToolPattern))
        {
            return false;
        }

        return true;
    }

    /// <summary>简单通配（只支持 *），够用且避免引入正则注入风险。</summary>
    public static bool GlobMatch(string value, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        string[] parts = pattern.Split('*');
        int index = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0)
            {
                continue;
            }

            int found = value.IndexOf(part, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            if (i == 0 && !pattern.StartsWith('*') && found != 0)
            {
                return false;
            }

            index = found + part.Length;
        }

        return pattern.EndsWith('*') || index == value.Length;
    }
}
