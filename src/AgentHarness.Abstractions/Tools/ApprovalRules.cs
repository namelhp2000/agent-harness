namespace AgentHarness.Abstractions.Tools;

/// <summary>一条审批规则：按工具名或类别匹配，明确允许或拒绝。</summary>
public sealed record ApprovalRule(string? ToolPattern, string? Category, bool Allow)
{
    public string DecisionName => this.Allow ? "allow" : "deny";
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
            existing.Allow == rule.Allow);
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

    public void Clear() => this._rules.Clear();

    /// <summary>计算规则结论；没有规则命中时返回 null（交给审批模式）。</summary>
    public ToolApprovalDecision? Evaluate(AITool tool)
    {
        // 拒绝规则优先，避免“允许 *”意外覆盖显式拒绝。
        if (this._rules.Any(rule => !rule.Allow && Matches(rule, tool)))
        {
            return ToolApprovalDecision.Deny;
        }

        if (this._rules.Any(rule => rule.Allow && Matches(rule, tool)))
        {
            return ToolApprovalDecision.Approve;
        }

        return null;
    }

    public bool HasRuleFor(AITool tool) => this._rules.Any(rule => Matches(rule, tool));

    public bool HasRuleFor(string toolName, string? category)
    {
        return this._rules.Any(rule =>
        {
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

    public static bool Matches(ApprovalRule rule, AITool tool)
    {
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
