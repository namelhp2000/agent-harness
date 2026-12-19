using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Configuration;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 生成“最终生效配置”预览：把全局默认、模型档案、智能体档案与运行时装配结果
/// 以只读结构返回，并标注每个关键字段的来源层级。不包含任何密钥。
/// 工具清单直接复用 /api/meta 的探测结果（含技能/待办/记忆等提供器注入的工具），
/// 因此这里的 count 与模型实际看到的工具表一致。
/// </summary>
public static class EffectiveConfigPreview
{
    public static object Build(
        AgentRuntimeEntry entry,
        HarnessConfig config,
        MetaDto meta,
        IReadOnlyList<string> catalogSkillNames,
        RuntimeApplyStatus? apply)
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
            Source("skills.mode", agentProfile?.Skills?.Mode is null ? "global" : "profile"),
            Source("skills.names", agentProfile?.Skills?.Mode is null ? "global" : "profile"),
            Source("skills.paths", agentProfile?.Skills?.AdditionalPaths.Count > 0 ? "global+profile" : "global"),
            Source("mcp.servers", agentProfile?.McpServers is { Count: > 0 } ? "profile" : "global"),
            Source("compaction", agentProfile?.EnableCompaction is null ? "global" : "profile"),
            Source("approval", "global"),
            Source("background", agentProfile?.EnableBackgroundAgents is null ? "global" : "profile"),
        ];

        // 有效工具：meta 已按运行时过滤器 + 上下文提供器探测生成；系统工具单独标记。
        List<ToolInfoDto> effectiveTools = meta.Tools.ToList();
        Dictionary<string, AITool> toolFlags = entry.Runtime.AllTools
            .GroupBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var exposedTools = effectiveTools
            .OrderBy(tool => tool.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tool => new
            {
                name = tool.Name,
                description = tool.Description,
                category = tool.Category,
                requiresApproval = tool.RequiresApproval,
                system = tool.IsSystem,
                parallelSafe = toolFlags.TryGetValue(tool.Name, out AITool? source) && source.IsParallelSafe,
            })
            .ToList();

        // 被档案过滤器挡掉的静态工具：用于回答“为什么我绑定了却看不到”。
        var filteredTools = entry.Runtime.AllTools
            .Where(tool => !tool.IsSystem && !entry.Runtime.IsToolAllowed(tool))
            .OrderBy(tool => tool.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tool => new { name = tool.Name, category = tool.Category })
            .ToList();

        // 诊断使用的“全部已知工具” = 有效工具 + 被过滤工具 + 未进入 meta 的系统工具。
        var knownToolInfos = new List<ToolBindingInfo>();
        var seenTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ToolInfoDto tool in effectiveTools)
        {
            if (seenTools.Add(tool.Name))
            {
                knownToolInfos.Add(new ToolBindingInfo(tool.Name, tool.Category));
            }
        }

        foreach (var tool in filteredTools)
        {
            if (seenTools.Add(tool.name))
            {
                knownToolInfos.Add(new ToolBindingInfo(tool.name, tool.category));
            }
        }

        foreach (var tool in entry.Runtime.AllTools)
        {
            if (seenTools.Add(tool.Name))
            {
                knownToolInfos.Add(new ToolBindingInfo(tool.Name, tool.Category));
            }
        }

        List<string> effectiveSkillNames = entry.Runtime.Skills
            .Select(skill => skill.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        List<string> filteredSkillNames = catalogSkillNames
            .Where(name => !effectiveSkillNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var skills = entry.Runtime.Skills
            .OrderBy(skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .Select(skill => new
            {
                name = skill.Name,
                description = skill.Description,
                source = skill.SourceType,
                origin = skill.Origin,
                directory = skill.DirectoryPath,
                resources = skill.Resources,
                scripts = skill.Scripts,
            })
            .ToList();

        List<string> mcpSelection = agentProfile?.McpServers ?? baseline.McpServers;
        var mcpServers = config.McpServers
            .Where(server => mcpSelection.Count == 0 ||
                             mcpSelection.Any(name => name.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)) ||
                             mcpSelection.Contains(server.Name, StringComparer.OrdinalIgnoreCase))
            .Select(server => new
            {
                name = server.Name,
                transport = server.Transport,
                enabled = server.Enabled,
                required = server.Required,
                requiresApproval = server.RequireApproval,
                toolAllow = server.ToolAllow,
                toolDeny = server.ToolDeny,
                missingEnvironment = McpEnvironmentInspector.FindMissing(server).Select(item => item.Key).ToList(),
            })
            .ToList();

        var mcpFacts = config.McpServers
            .Select(server => new McpServerFacts(
                server.Name,
                Configured: true,
                server.Enabled,
                McpEnvironmentInspector.FindMissing(server).Select(item => item.Key).ToList()))
            .ToList();

        var diagnostics = AgentBindingDiagnostics.Analyze(new AgentBindingFacts(
            profile.Id,
            new ToolBindingFacts(
                profile.Agent.Tools.Include,
                profile.Agent.Tools.Exclude,
                profile.Agent.Tools.ExcludeCategories,
                knownToolInfos,
                filteredTools.Select(tool => tool.name).ToList()),
            new SkillBindingFacts(
                profile.Config.Skills.Enabled && profile.Agent.EnableSkills,
                profile.Agent.Skills.Mode,
                profile.Agent.Skills.Names,
                catalogSkillNames,
                profile.Agent.Skills.AdditionalPaths,
                profile.Agent.Skills.McpSources,
                profile.Agent.Skills.EnableScripts,
                profile.Config.Skills.EnableScripts),
            new McpBindingFacts(
                mcpSelection,
                mcpFacts,
                entry.RuntimeIssues.Where(issue => issue.Source.Equals("mcp", StringComparison.OrdinalIgnoreCase))
                    .Select(issue => issue.Message)
                    .ToList())));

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
                runtimeMock = entry.IsMockRuntime,
                maxRetries = profile.Model.MaxRetries,
            },
            runtime = new
            {
                mockFallback = entry.IsMockRuntime && !profile.Model.IsMock,
                issues = entry.RuntimeIssues.Select(issue => new { source = issue.Source, message = issue.Message }).ToList(),
                apply = apply is null
                    ? null
                    : new
                    {
                        applied = apply.Applied,
                        at = apply.At,
                        error = apply.Error,
                        agentCount = apply.AgentCount,
                        toolCount = apply.ToolCount,
                    },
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
                elicitation = profile.Config.Elicitation.Enabled && profile.Config.Elicitation.Tool,
                scripts = profile.Config.Skills.EnableScripts && (profile.Agent.Skills.EnableScripts ?? true),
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
                systemCount = exposedTools.Count(tool => tool.system),
                configurableCount = exposedTools.Count(tool => !tool.system),
                exposed = exposedTools,
                filtered = filteredTools,
                byCategory = exposedTools
                    .GroupBy(tool => tool.category, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
            },
            skills = new
            {
                mode = SkillBinding.NormalizeMode(profile.Agent.Skills.Mode) ?? "legacy",
                modeRaw = profile.Agent.Skills.Mode,
                names = profile.Agent.Skills.Names,
                paths = profile.SkillPaths,
                include = profile.Agent.Skills.Include,
                exclude = profile.Agent.Skills.Exclude,
                additionalPaths = profile.Agent.Skills.AdditionalPaths,
                mcpSources = profile.Agent.Skills.McpSources,
                scriptsEnabled = profile.Config.Skills.EnableScripts && (profile.Agent.Skills.EnableScripts ?? true),
                catalogCount = catalogSkillNames.Count,
                count = skills.Count,
                items = skills,
                filtered = filteredSkillNames,
            },
            mcp = new
            {
                selection = mcpSelection,
                count = mcpServers.Count(server => server.enabled),
                servers = mcpServers,
                connected = entry.Runtime.McpToolsets.Select(toolset => toolset.Client.ServerName).ToList(),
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
            diagnostics,
            diagnosticSummary = new
            {
                errors = diagnostics.Count(item => item.Level == BindingDiagnosticLevels.Error),
                warnings = diagnostics.Count(item => item.Level == BindingDiagnosticLevels.Warning),
                infos = diagnostics.Count(item => item.Level == BindingDiagnosticLevels.Info),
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
