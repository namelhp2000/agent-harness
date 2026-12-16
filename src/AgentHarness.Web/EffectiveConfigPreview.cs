using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 生成“最终生效配置”预览：把全局默认、模型档案、智能体档案与运行时装配结果
/// 以只读结构返回，并标注每个关键字段的来源层级。不包含任何密钥。
/// </summary>
public static class EffectiveConfigPreview
{
    public static object Build(AgentRuntimeEntry entry, HarnessConfig config)
    {
        ResolvedProfile profile = entry.Profile;
        config.Agents.TryGetValue(profile.Id, out AgentProfileSettings? agentProfile);
        AgentSettings baseline = config.Agent;

        string instructionsSource = !string.IsNullOrWhiteSpace(agentProfile?.Instructions)
            ? "profile"
            : !string.IsNullOrWhiteSpace(agentProfile?.InstructionsFile)
                ? "profileFile"
                : !string.IsNullOrWhiteSpace(baseline.Instructions)
                    ? "global"
                    : !string.IsNullOrWhiteSpace(baseline.InstructionsFile)
                        ? "globalFile"
                        : "none";

        bool profileTools = agentProfile?.Tools is not null;
        bool profileToolInclude = agentProfile?.Tools?.Include.Count > 0;
        bool profileToolExclude = agentProfile?.Tools?.Exclude.Count > 0;
        bool profileToolCategories = agentProfile?.Tools?.ExcludeCategories.Count > 0;

        List<object> sources =
        [
            Source("instructions", instructionsSource),
            Source("model", agentProfile?.Model is null ? "global" : "profile"),
            Source("limits", "global+profile"),
            Source("tools.include", profileToolInclude ? "profile" : "global"),
            Source("tools.exclude", profileToolExclude ? "global+profile" : "global"),
            Source("tools.excludeCategories", profileToolCategories ? "global+profile" : "global"),
            Source("skills.include", agentProfile?.Skills?.Include.Count > 0 ? "profile" : "global"),
            Source("skills.exclude", agentProfile?.Skills is not null ? "global+profile" : "global"),
            Source("skills.paths", agentProfile?.Skills?.AdditionalPaths.Count > 0 ? "global+profile" : "global"),
            Source("mcp.servers", agentProfile?.McpServers is { Count: > 0 } ? "profile" : "global"),
            Source("compaction", agentProfile?.EnableCompaction is null ? "global" : "profile"),
            Source("approval", "global"),
            Source("background", agentProfile?.EnableBackgroundAgents is null ? "global" : "profile"),
        ];

        var exposedTools = entry.Runtime.Tools
            .Where(entry.Runtime.IsToolAllowed)
            .OrderBy(tool => tool.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tool => new
            {
                name = tool.Name,
                description = tool.Description,
                category = tool.Category,
                requiresApproval = tool.RequiresApproval,
                parallelSafe = tool.IsParallelSafe,
            })
            .ToList();

        var skills = entry.Runtime.Skills
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .Select(skill => new
            {
                name = skill.Name,
                description = skill.Description,
                source = skill.SourceType,
                directory = skill.DirectoryPath,
                resources = skill.Resources,
                scripts = skill.Scripts,
            })
            .ToList();

        var mcp = profile.McpServers.Select(server => new
        {
            name = server.Name,
            transport = server.Transport,
            enabled = server.Enabled,
        }).ToList();

        return new
        {
            agent = new
            {
                id = profile.Id,
                name = profile.Name,
                description = profile.Description,
                isDefault = profile.IsDefault,
                mode = profile.Agent.Mode,
            },
            layers = new
            {
                global = "config.agent（appsettings / 环境变量）",
                modelProfile = agentProfile?.Model ?? baseline.Model ?? "default",
                agentProfile = profile.Id,
                runtime = "ResolvedProfile + HarnessRuntimeBuilder",
            },
            sources,
            instructions = new
            {
                source = instructionsSource,
                length = profile.Agent.Instructions?.Length ?? 0,
                preview = Truncate(profile.Agent.Instructions, 240),
            },
            model = new
            {
                profile = agentProfile?.Model ?? baseline.Model ?? "default",
                provider = profile.Model.Provider,
                model = profile.Model.Model,
                baseUrl = profile.Model.BaseUrl,
                apiKeyEnv = profile.ModelSettings.ApiKeyEnv,
                apiKeySource = profile.Model.ApiKeySource,
                hasCredentials = profile.Model.HasCredentials,
                isMock = profile.Model.IsMock,
                maxRetries = profile.Model.MaxRetries,
            },
            limits = new
            {
                maxIterations = profile.Agent.MaxIterations,
                maxToolCalls = profile.Agent.MaxToolCalls,
                maxToolResultChars = profile.Agent.MaxToolResultChars,
                toolTimeoutSeconds = profile.Agent.ToolTimeoutSeconds,
                maxParallelToolCalls = profile.Agent.MaxParallelToolCalls,
                toolMaxRetries = profile.Agent.ToolMaxRetries,
                temperature = profile.Agent.Temperature,
                maxOutputTokens = profile.Agent.MaxOutputTokens,
                compactionTokenBudget = profile.Agent.CompactionTokenBudget,
            },
            capabilities = new
            {
                todo = profile.Config.Tools.EnableTodo && profile.Agent.EnableTodo,
                memory = profile.Config.Memory.Enabled && profile.Agent.EnableMemory,
                skills = profile.Config.Skills.Enabled && profile.Agent.EnableSkills,
                agentMode = profile.Agent.EnableAgentMode,
                compaction = profile.EnableCompaction && profile.Agent.EnableCompaction,
                messageInjection = profile.EnableMessageInjection,
                checkpointEachStep = profile.CheckpointEachStep,
                backgroundAgents = profile.Config.BackgroundAgents.Enabled && profile.Agent.EnableBackgroundAgents,
            },
            tools = new
            {
                selection = new
                {
                    include = profile.Agent.Tools.Include,
                    exclude = profile.Agent.Tools.Exclude,
                    excludeCategories = profile.Agent.Tools.ExcludeCategories,
                },
                filterActive = profile.Agent.Tools.Include.Count > 0 ||
                               profile.Agent.Tools.Exclude.Count > 0 ||
                               profile.Agent.Tools.ExcludeCategories.Count > 0 ||
                               profile.Config.ToolExcludes.Count > 0,
                count = exposedTools.Count,
                exposed = exposedTools,
                byCategory = exposedTools
                    .GroupBy(tool => tool.category, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
            },
            skills = new
            {
                paths = profile.SkillPaths,
                include = profile.Agent.Skills.Include,
                exclude = profile.Agent.Skills.Exclude,
                additionalPaths = profile.Agent.Skills.AdditionalPaths,
                mcpSources = profile.Agent.Skills.McpSources,
                scriptsEnabled = profile.Config.Skills.EnableScripts && (profile.Agent.Skills.EnableScripts ?? true),
                count = skills.Count,
                items = skills,
            },
            mcp = new
            {
                selection = agentProfile?.McpServers ?? baseline.McpServers,
                count = mcp.Count,
                servers = mcp,
            },
            compaction = new
            {
                enabled = profile.EnableCompaction && profile.Agent.EnableCompaction,
                strategy = profile.CompactionStrategy,
                minRetainedMessages = profile.MinRetainedMessages,
                tokenBudget = profile.Agent.CompactionTokenBudget,
                contextWindowTokens = profile.Config.Compaction.ContextWindowTokens,
                pipeline = profile.Config.Compaction.Pipeline,
            },
            approval = new
            {
                mode = profile.Config.Approval.Mode,
                timeoutSeconds = profile.Config.Web.ApprovalTimeoutSeconds,
                rules = profile.Config.Approval.Rules.Count,
            },
            background = new
            {
                enabled = profile.Config.BackgroundAgents.Enabled && profile.Agent.EnableBackgroundAgents,
                maxConcurrent = profile.Config.BackgroundAgents.MaxConcurrent,
                timeoutSeconds = profile.Config.BackgroundAgents.TimeoutSeconds,
                maxTasksPerSession = profile.Config.BackgroundAgents.MaxTasksPerSession,
                maxDepth = profile.Config.BackgroundAgents.MaxDepth,
                approvalMode = profile.Config.BackgroundAgents.ApprovalMode,
            },
        };
    }

    private static object Source(string field, string source) => new
    {
        field,
        source,
        inherited = !source.Equals("profile", StringComparison.OrdinalIgnoreCase) &&
                    !source.Equals("profileFile", StringComparison.OrdinalIgnoreCase),
    };

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
        {
            return value;
        }

        return value[..max] + "…";
    }
}
