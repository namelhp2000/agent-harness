using System.Text.Json;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Hosting;

/// <summary>审批规则的持久化：配置里的静态规则 + 用户运行时记住的规则。</summary>
public static class ApprovalRuleStore
{
    /// <summary>
    /// 加载规则：静态配置规则 + 持久化规则。
    /// 数据库启用时由调用方传入数据库规则；否则回退到规则文件。
    /// </summary>
    public static ApprovalRuleSet Load(HarnessConfig config, IEnumerable<ApprovalRule>? persisted = null)
    {
        var set = new ApprovalRuleSet();

        foreach (ApprovalRuleSettings rule in config.Approval.Rules)
        {
            Add(set, rule);
        }

        if (persisted is not null)
        {
            foreach (ApprovalRule rule in persisted)
            {
                set.Add(rule);
            }

            return set;
        }

        if (!config.Approval.PersistRules || !File.Exists(config.Approval.RulesPath))
        {
            return set;
        }

        try
        {
            string json = File.ReadAllText(config.Approval.RulesPath);
            List<ApprovalRuleSettings>? stored = JsonSerializer.Deserialize<List<ApprovalRuleSettings>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            foreach (ApprovalRuleSettings rule in stored ?? [])
            {
                Add(set, rule);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 规则文件损坏不影响启动；保留静态规则。
        }

        return set;
    }

    public static void Save(HarnessConfig config, ApprovalRuleSet rules)
    {
        if (!config.Approval.PersistRules)
        {
            return;
        }

        string directory = Path.GetDirectoryName(config.Approval.RulesPath) ?? ".";
        Directory.CreateDirectory(directory);

        var payload = rules.Rules
            .Select(rule => new ApprovalRuleSettings
            {
                Tool = rule.ToolPattern,
                Category = rule.Category,
                Decision = rule.Allow ? "allow" : "deny",
                ScopeKind = rule.EffectiveScope,
                ScopeId = rule.ScopeId,
                ExpiresAt = rule.ExpiresAt,
                CreatedBy = rule.CreatedBy,
            })
            .ToList();

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });

        File.WriteAllText(config.Approval.RulesPath, json);
    }

    public static void Remember(
        HarnessConfig config,
        ApprovalRuleSet rules,
        string toolPattern,
        bool allow,
        string? scopeKind = null,
        string? scopeId = null,
        DateTimeOffset? expiresAt = null,
        string? createdBy = null)
    {
        rules.Add(new ApprovalRule(toolPattern, null, allow, scopeKind, scopeId, expiresAt, createdBy));
        Save(config, rules);
    }

    private static void Add(ApprovalRuleSet set, ApprovalRuleSettings rule)
    {
        bool allow = !string.Equals(rule.Decision, "deny", StringComparison.OrdinalIgnoreCase);
        set.Add(new ApprovalRule(
            string.IsNullOrWhiteSpace(rule.Tool) ? null : rule.Tool,
            string.IsNullOrWhiteSpace(rule.Category) ? null : rule.Category,
            allow,
            rule.ScopeKind,
            rule.ScopeId,
            rule.ExpiresAt,
            rule.CreatedBy));
    }
}
