using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;

namespace AgentHarness.Hosting;

/// <summary>智能体档案的展示信息（用于 CLI / Web 选择器，不包含任何敏感数据）。</summary>
public sealed record AgentProfileDescriptor(
    string Id,
    string Name,
    string? Description,
    string Model,
    string Mode,
    bool IsDefault,
    bool SkillsEnabled,
    bool TodoEnabled,
    bool MemoryEnabled,
    bool AgentModeEnabled,
    bool CompactionEnabled,
    bool MessageInjectionEnabled);

/// <summary>把「默认智能体 + 档案覆盖项 + 全局模块配置」合并成一个可运行的档案。</summary>
public static class AgentProfileResolver
{
    public const string DefaultId = "default";

    /// <summary>MCP 选择中的保留值：显式声明“不使用任何 MCP 服务器”。</summary>
    public const string NoMcp = "none";

    public static IReadOnlyList<string> GetProfileIds(HarnessConfig config)
    {
        var ids = new List<string> { DefaultId };
        ids.AddRange(config.Agents.Keys.Where(k => !k.Equals(DefaultId, StringComparison.OrdinalIgnoreCase)));
        return ids;
    }

    public static IReadOnlyList<AgentProfileDescriptor> Describe(HarnessConfig config)
        => GetProfileIds(config)
            .Select(id => Resolve(config, id))
            .Select(profile => new AgentProfileDescriptor(
                profile.Id,
                profile.Name,
                profile.Description,
                profile.DisplayModel,
                profile.Agent.Mode,
                profile.IsDefault,
                profile.Config.Skills.Enabled && profile.Agent.EnableSkills && profile.SkillPaths.Count > 0,
                profile.Config.Tools.EnableTodo && profile.Agent.EnableTodo,
                profile.Config.Memory.Enabled && profile.Agent.EnableMemory,
                profile.Config.Compaction.Enabled && profile.Agent.EnableAgentMode,
                profile.EnableCompaction,
                profile.EnableMessageInjection))
            .ToList();

    public static ResolvedProfile Resolve(HarnessConfig config, string? profileId)
    {
        string id = string.IsNullOrWhiteSpace(profileId) ? config.DefaultAgent : profileId.Trim();
        bool isDefault = id.Equals(DefaultId, StringComparison.OrdinalIgnoreCase);
        config.Agents.TryGetValue(id, out AgentProfileSettings? profile);

        if (profile is null && !isDefault)
        {
            id = string.IsNullOrWhiteSpace(config.DefaultAgent) ? DefaultId : config.DefaultAgent;
            isDefault = id.Equals(DefaultId, StringComparison.OrdinalIgnoreCase);
            config.Agents.TryGetValue(id, out profile);
        }

        AgentSettings agent = MergeAgent(config.Agent, profile);
        string modelName = profile?.Model
            ?? (string.IsNullOrWhiteSpace(config.Agent.Model) ? DefaultId : config.Agent.Model);
        ModelSettings modelSettings = ConfigLoader.ResolveModelSettings(config, modelName);
        ModelConnection model = ConfigLoader.ResolveModel(modelSettings);
        string? fallbackFrom = null;
        if (!string.IsNullOrWhiteSpace(modelName) &&
            !modelName.Equals(DefaultId, StringComparison.OrdinalIgnoreCase) &&
            !config.Models.ContainsKey(modelName))
        {
            fallbackFrom = modelName;
        }

        string? instructions = ResolveInstructions(agent);
        agent.Instructions = instructions;

        SkillSelectionSettings skillSelection = CombineSkillSelection(config.Agent.Skills, profile?.Skills);
        agent.Skills = skillSelection;

        List<string> skillPaths = [.. config.Skills.Paths];
        foreach (string extra in skillSelection.AdditionalPaths)
        {
            if (!skillPaths.Contains(extra, StringComparer.OrdinalIgnoreCase))
            {
                skillPaths.Add(extra);
            }
        }

        List<McpServerConfig> mcpServers = ResolveMcpServers(config, profile?.McpServers);

        bool enableCompaction = profile?.EnableCompaction ?? config.Compaction.Enabled;
        bool checkpoint = config.Sessions.CheckpointEachStep && config.Sessions.Enabled;

        return new ResolvedProfile
        {
            Config = config,
            Id = id,
            Name = agent.Name,
            Description = agent.Description,
            Agent = agent,
            ModelSettings = modelSettings,
            Model = model,
            ModelFallbackFrom = fallbackFrom,
            McpServers = mcpServers,
            SkillPaths = skillPaths,
            EnableCompaction = enableCompaction,
            CompactionStrategy = config.Compaction.Strategy,
            MinRetainedMessages = config.Compaction.MinRetainedMessages,
            CheckpointEachStep = checkpoint,
            EnableMessageInjection = config.MessageInjection.Enabled,
            ShowReasoning = profile?.ShowReasoning ?? agent.ShowReasoning,
            SupportsVision = modelSettings.SupportsVision ?? model.IsMock,
            LoopAgent = config.LoopAgent,
            IsDefault = isDefault,
        };
    }

    private static List<McpServerConfig> ResolveMcpServers(HarnessConfig config, List<string>? selected)
    {
        List<string> selection = selected is { Count: > 0 } ? selected : config.Agent.McpServers;
        if (selection.Any(name => name.Equals(NoMcp, StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }

        return config.McpServers
            .Where(server => server.Enabled && (selection.Count == 0 ||
                                                selection.Contains(server.Name, StringComparer.OrdinalIgnoreCase)))
            .ToList();
    }

    private static AgentSettings MergeAgent(AgentSettings baseline, AgentProfileSettings? profile)
    {
        var merged = new AgentSettings
        {
            Name = baseline.Name,
            Description = baseline.Description,
            Model = baseline.Model,
            Instructions = baseline.Instructions,
            InstructionsFile = baseline.InstructionsFile,
            Mode = baseline.Mode,
            MaxIterations = baseline.MaxIterations,
            MaxToolCalls = baseline.MaxToolCalls,
            MaxToolResultChars = baseline.MaxToolResultChars,
            ToolTimeoutSeconds = baseline.ToolTimeoutSeconds,
            RunTimeoutSeconds = baseline.RunTimeoutSeconds,
            MaxParallelToolCalls = baseline.MaxParallelToolCalls,
            ToolMaxRetries = baseline.ToolMaxRetries,
            Temperature = baseline.Temperature,
            MaxOutputTokens = baseline.MaxOutputTokens,
            CompactionTokenBudget = baseline.CompactionTokenBudget,
            EnableAgentMode = baseline.EnableAgentMode,
            EnableTodo = baseline.EnableTodo,
            EnableMemory = baseline.EnableMemory,
            EnableSkills = baseline.EnableSkills,
            EnableCompaction = baseline.EnableCompaction,
            ShowReasoning = baseline.ShowReasoning,
            EnableBackgroundAgents = baseline.EnableBackgroundAgents,
            Tools = Clone(baseline.Tools),
            Skills = Clone(baseline.Skills),
            McpServers = [.. baseline.McpServers],
        };

        if (profile is null)
        {
            return merged;
        }

        merged.Name = profile.Name ?? merged.Name;
        merged.Description = profile.Description ?? merged.Description;
        merged.Model = profile.Model ?? merged.Model;
        merged.Instructions = profile.Instructions ?? merged.Instructions;
        merged.InstructionsFile = profile.InstructionsFile ?? merged.InstructionsFile;

        // 档案显式提供指令文件时，文件优先于全局的内联指令，避免“全局 Instructions 永远压住档案文件”。
        if (!string.IsNullOrWhiteSpace(profile.InstructionsFile) && string.IsNullOrWhiteSpace(profile.Instructions))
        {
            merged.Instructions = null;
        }
        merged.Mode = profile.Mode ?? merged.Mode;
        merged.MaxIterations = profile.MaxIterations ?? merged.MaxIterations;
        merged.MaxToolCalls = profile.MaxToolCalls ?? merged.MaxToolCalls;
        merged.MaxToolResultChars = profile.MaxToolResultChars ?? merged.MaxToolResultChars;
        merged.ToolTimeoutSeconds = profile.ToolTimeoutSeconds ?? merged.ToolTimeoutSeconds;
        merged.RunTimeoutSeconds = profile.RunTimeoutSeconds ?? merged.RunTimeoutSeconds;
        merged.Temperature = profile.Temperature ?? merged.Temperature;
        merged.MaxOutputTokens = profile.MaxOutputTokens ?? merged.MaxOutputTokens;
        merged.CompactionTokenBudget = profile.CompactionTokenBudget ?? merged.CompactionTokenBudget;
        merged.EnableAgentMode = profile.EnableAgentMode ?? merged.EnableAgentMode;
        merged.EnableTodo = profile.EnableTodo ?? merged.EnableTodo;
        merged.EnableMemory = profile.EnableMemory ?? merged.EnableMemory;
        merged.EnableSkills = profile.EnableSkills ?? merged.EnableSkills;
        merged.EnableCompaction = profile.EnableCompaction ?? merged.EnableCompaction;
        merged.ShowReasoning = profile.ShowReasoning ?? merged.ShowReasoning;
        merged.EnableBackgroundAgents = profile.EnableBackgroundAgents ?? merged.EnableBackgroundAgents;
        merged.Tools = MergeTools(baseline.Tools, profile.Tools);
        merged.Skills = profile.Skills is null ? merged.Skills : Clone(profile.Skills);
        merged.McpServers = profile.McpServers is null ? merged.McpServers : [.. profile.McpServers];

        return merged;
    }

    private static string? ResolveInstructions(AgentSettings agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.Instructions))
        {
            return agent.Instructions;
        }

        if (string.IsNullOrWhiteSpace(agent.InstructionsFile))
        {
            return null;
        }

        try
        {
            return File.Exists(agent.InstructionsFile)
                ? File.ReadAllText(agent.InstructionsFile)
                : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static SkillSelectionSettings CombineSkillSelection(
        SkillSelectionSettings baseline,
        SkillSelectionSettings? profile)
    {
        if (profile is null)
        {
            return Clone(baseline);
        }

        // 新绑定模型：档案显式声明 all / selected / off 时直接覆盖基线；inherit 表示沿用基线。
        string? mode = SkillBinding.NormalizeMode(profile.Mode);
        if (mode is not null)
        {
            SkillSelectionSettings merged = mode == SkillBinding.ModeInherit ? Clone(baseline) : new SkillSelectionSettings
            {
                Mode = mode,
                Names = SkillBinding.NormalizeNames(profile.Names),
            };

            merged.AdditionalPaths = Union(baseline.AdditionalPaths, profile.AdditionalPaths);
            merged.McpSources = profile.McpSources.Count > 0 ? [.. profile.McpSources] : [.. baseline.McpSources];
            merged.EnableScripts = profile.EnableScripts ?? baseline.EnableScripts;

            // selected 模式只要显式清单；inherit 保留基线自带的旧规则。
            if (mode != SkillBinding.ModeInherit)
            {
                merged.Include = [];
                merged.Exclude = [];
            }

            return merged;
        }

        // 兼容旧配置：include 非空覆盖基线，exclude 始终合并（与工具选择一致的保守策略）。
        return new SkillSelectionSettings
        {
            Mode = null,
            Names = SkillBinding.NormalizeNames(profile.Names),
            Include = profile.Include.Count > 0 ? [.. profile.Include] : [.. baseline.Include],
            Exclude = Union(baseline.Exclude, profile.Exclude),
            AdditionalPaths = Union(baseline.AdditionalPaths, profile.AdditionalPaths),
            McpSources = profile.McpSources.Count > 0 ? [.. profile.McpSources] : [.. baseline.McpSources],
            EnableScripts = profile.EnableScripts ?? baseline.EnableScripts,
        };
    }

    /// <summary>
    /// 工具选择继承：档案白名单非空时覆盖全局白名单；黑名单与类别黑名单始终与全局合并，
    /// 防止档案通过“空列表”意外放开全局安全限制。
    /// </summary>
    private static ToolSelectionSettings MergeTools(ToolSelectionSettings baseline, ToolSelectionSettings? profile)
    {
        if (profile is null)
        {
            return Clone(baseline);
        }

        return new ToolSelectionSettings
        {
            Include = profile.Include.Count > 0 ? [.. profile.Include] : [.. baseline.Include],
            Exclude = Union(baseline.Exclude, profile.Exclude),
            ExcludeCategories = Union(baseline.ExcludeCategories, profile.ExcludeCategories),
        };
    }

    private static List<string> Union(IEnumerable<string> first, IEnumerable<string> second)
    {
        var result = new List<string>();
        foreach (string item in first.Concat(second))
        {
            if (!string.IsNullOrWhiteSpace(item) &&
                !result.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static ToolSelectionSettings Clone(ToolSelectionSettings source) => new()
    {
        Include = [.. source.Include],
        Exclude = [.. source.Exclude],
        ExcludeCategories = [.. source.ExcludeCategories],
    };

    private static SkillSelectionSettings Clone(SkillSelectionSettings source) => new()
    {
        Mode = source.Mode,
        Names = [.. source.Names],
        Include = [.. source.Include],
        Exclude = [.. source.Exclude],
        AdditionalPaths = [.. source.AdditionalPaths],
        McpSources = [.. source.McpSources],
        EnableScripts = source.EnableScripts,
    };
}
