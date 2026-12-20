using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;

namespace AgentHarness.Hosting;

/// <summary>
/// 把配置翻译成 harness 运行时所需对象。CLI 与 Web 共用同一套装配逻辑，
/// 避免两个宿主对配置项的理解出现偏差（例如工具白名单、审批规则、压缩策略）。
/// </summary>
public static class HarnessRuntimeBuilder
{
    public static HarnessOptions BuildOptions(HarnessConfig config, IToolApprovalPolicy? approval = null)
        => BuildOptions(AgentProfileResolver.Resolve(config, null), approval);

    public static HarnessOptions BuildOptions(
        ResolvedProfile profile,
        IToolApprovalPolicy? approval = null,
        IHarnessLogger? logger = null)
    {
        HarnessConfig config = profile.Config;
        AgentSettings agent = profile.Agent;
        logger ??= new ConsoleHarnessLogger();
        if (profile.ModelFallbackFrom is { Length: > 0 } requestedModel)
        {
            logger.Warn(
                "model",
                $"档案 '{profile.Id}' 绑定的模型 '{requestedModel}' 不存在（可用：{string.Join(", ", config.Models.Keys)}），" +
                $"已回退默认模型 '{profile.Model.Model}'。请在配置中心修正模型绑定。");
        }

        var options = new HarnessOptions
        {
            AgentName = agent.Name,
            Instructions = agent.Instructions,
            WorkspaceRoot = config.Tools.WorkspaceRoot,
            MaxIterations = agent.MaxIterations,
            MaxToolCalls = agent.MaxToolCalls,
            MaxToolResultChars = agent.MaxToolResultChars,
            ToolTimeout = TimeSpan.FromSeconds(agent.ToolTimeoutSeconds),
            MaxRunDuration = TimeSpan.FromSeconds(Math.Max(0, agent.RunTimeoutSeconds)),
            MaxParallelToolCalls = agent.MaxParallelToolCalls,
            ToolMaxRetries = agent.ToolMaxRetries,
            Temperature = agent.Temperature is double temperature ? (float)temperature : null,
            MaxOutputTokens = agent.MaxOutputTokens,
            EnableCompaction = profile.EnableCompaction && agent.EnableCompaction,
            CompactionTokenBudget = agent.CompactionTokenBudget,
            CompactionStrategy = config.Compaction.Strategy,
            MinRetainedMessages = config.Compaction.MinRetainedMessages,
            MaxSummaryChars = config.Compaction.MaxSummaryChars,
            SummaryPrompt = config.Compaction.SummaryPrompt,
            CompactionContextWindowTokens = config.Compaction.ContextWindowTokens,
            CompactionReserveTokens = config.Compaction.ReserveTokens,
            MaxRetries = profile.Model.MaxRetries,
            InitialMode = agent.Mode,
            EnableFileTools = config.Tools.EnableFileTools && config.Tools.File.Enabled,
            EnableFileWriteTools = config.Tools.File.EnableWrite,
            EnableFileDeleteTools = config.Tools.File.EnableDelete,
            MaxFileReadBytes = config.Tools.File.MaxReadBytes,
            MaxSearchResults = config.Tools.File.MaxSearchResults,
            EnableShellTool = config.Tools.EnableShellTool || config.Tools.Shell.Enabled,
            ShellTimeout = TimeSpan.FromSeconds(config.Tools.Shell.TimeoutSeconds),
            ShellMaxOutputChars = config.Tools.Shell.MaxOutputChars,
            EnableHttpTool = config.Tools.EnableHttpTool && config.Tools.Http.Enabled,
            HttpMaxChars = config.Tools.Http.MaxChars,
            HttpTimeoutSeconds = config.Tools.Http.TimeoutSeconds,
            EnableTimeTool = config.Tools.Time.Enabled,
            DefaultTimezone = config.Tools.Time.DefaultTimezone,
            EnableTodo = config.Tools.EnableTodo && agent.EnableTodo,
            EnableAgentMode = agent.EnableAgentMode,
            EnableMemory = config.Memory.Enabled && agent.EnableMemory,
            MemoryDirectory = config.Memory.Directory,
            EnableProjectRules = config.ProjectRules.Enabled,
            ProjectRules = new ProjectRulesProviderOptions
            {
                WorkspaceRoot = config.Tools.WorkspaceRoot,
                FileNames = [.. config.ProjectRules.FileNames],
                RuleDirectories = [.. config.ProjectRules.Directories],
                MaxDepth = config.ProjectRules.MaxDepth,
                IncludeParentDirectories = config.ProjectRules.IncludeParentDirectories,
                MaxFileChars = config.ProjectRules.MaxFileChars,
                MaxTotalChars = config.ProjectRules.MaxTotalChars,
            },
            EnableRepoMap = config.RepoMap.Enabled,
            RepoMap = new RepoMapOptions
            {
                WorkspaceRoot = config.Tools.WorkspaceRoot,
                Enabled = config.RepoMap.Enabled,
                MaxDepth = config.RepoMap.MaxDepth,
                MaxEntries = config.RepoMap.MaxEntries,
                MaxChars = config.RepoMap.MaxChars,
                RefreshSeconds = config.RepoMap.RefreshSeconds,
            },
            Hooks = BuildHookOptions(config),
            EnableSkills = config.Skills.Enabled && agent.EnableSkills,
            BuiltinSkillsVisibleToAgents = config.Skills.BuiltinVisibleToAgents,
            EnableSkillScripts = config.Skills.EnableScripts && (agent.Skills.EnableScripts ?? true),
            RequireApprovalForSkillScripts = config.Skills.RequireApprovalForScripts,
            EnableBackgroundAgents = config.BackgroundAgents.Enabled && agent.EnableBackgroundAgents,
            MaxSkillBodyChars = config.Skills.MaxBodyChars,
            SkillScriptTimeout = TimeSpan.FromSeconds(config.Skills.ScriptTimeoutSeconds),
            ApprovalPolicy = approval,
            EnableMessageInjection = profile.EnableMessageInjection,
            EnableElicitationTool = config.Elicitation.Enabled && config.Elicitation.Tool,
            ToolFilter = CombineToolFilters(
                BuildToolFilter(agent.Tools),
                BuildToolFilter(new ToolSelectionSettings { Exclude = [.. config.ToolExcludes] })),
            EnableStableSystemPrompt = config.SystemPrompt.StableHead,
            EnablePromptCacheKey = config.SystemPrompt.EnablePromptCacheKey,
            PromptCacheKeyPrefix = config.SystemPrompt.PromptCacheKeyPrefix,
            LoopAgent = new LoopAgentOptions
            {
                Enabled = profile.LoopAgent.Enabled,
                MaxAttempts = profile.LoopAgent.MaxAttempts,
                SuccessContains = profile.LoopAgent.SuccessContains,
                RetryPrompt = profile.LoopAgent.RetryPrompt,
            },
        };

        options.ShellDeniedPatterns.AddRange(config.Tools.Shell.DeniedPatterns);
        options.ShellAllowedCommands.AddRange(config.Tools.Shell.AllowedCommands);
        options.CompactionPipeline.AddRange(config.Compaction.Pipeline);
        options.HttpAllowedHosts.AddRange(config.Tools.Http.AllowedHosts);
        options.SkillPaths.AddRange(profile.SkillPaths);

        // 超长工具结果 spill：阈值/预览/单条与总量上限/过期清理全部来自配置。
        options.ResultSpill.Enabled = config.Tools.ResultSpill.Enabled;
        options.ResultSpill.ThresholdChars = config.Tools.ResultSpill.ThresholdChars;
        options.ResultSpill.PreviewChars = config.Tools.ResultSpill.PreviewChars;
        options.ResultSpill.MaxPerFileChars = config.Tools.ResultSpill.MaxPerFileChars;
        options.ResultSpill.MaxTotalBytes = config.Tools.ResultSpill.MaxTotalBytes;
        options.ResultSpill.MaxFiles = config.Tools.ResultSpill.MaxFiles;
        options.ResultSpill.RetentionHours = config.Tools.ResultSpill.RetentionHours;
        options.ResultSpill.Directory = config.Tools.ResultSpill.Directory;

        // 工具沙箱：命令/脚本类工具共用同一实例；custom 未注册时留空，
        // 由配置校验阻断保存（运行时沙箱中间件会拒绝必须沙箱的工具，不会静默降级）。
        SandboxSettings sandbox = config.Tools.Sandbox;
        ToolSandboxContext sandboxContext = BuildSandboxContext(config, sandbox);
        options.Sandbox = ToolSandboxRegistry.Create(sandbox.Implementation, sandbox.CustomProvider, sandboxContext);
        // 仓库内置技能根目录：配置里名为 skills 的目录（宿主不依赖当前工作目录判断）。
        options.BuiltinSkillRoots.AddRange(config.Skills.Paths
            .Where(path => !string.IsNullOrWhiteSpace(path) &&
                           Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                               .Equals("skills", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        options.AllMcpServers.AddRange(config.McpServers.Where(server => server.Enabled));
        options.BackgroundAgentOptions.MaxConcurrent = config.BackgroundAgents.MaxConcurrent;
        options.BackgroundAgentOptions.TimeoutSeconds = config.BackgroundAgents.TimeoutSeconds;
        options.BackgroundAgentOptions.MaxTasksPerSession = config.BackgroundAgents.MaxTasksPerSession;
        options.BackgroundAgentOptions.MaxRetainedTasks = config.BackgroundAgents.MaxRetainedTasks;
        options.BackgroundAgentOptions.MaxResultChars = config.BackgroundAgents.MaxResultChars;
        options.BackgroundAgentOptions.MaxDepth = config.BackgroundAgents.MaxDepth;
        options.BackgroundAgentOptions.RequireApproval = config.BackgroundAgents.RequireApproval;
        options.BackgroundAgentOptions.ApprovalMode = config.BackgroundAgents.ApprovalMode;
        options.BackgroundAgentOptions.AllowedAgents.AddRange(config.BackgroundAgents.AllowedAgents);

        List<string> mcpSkillSelection = agent.Skills.McpSources;
        bool noMcpSkills = mcpSkillSelection.Any(item =>
            item.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase));

        foreach (SkillSourceSettings source in config.Skills.Sources.Where(source =>
                     source.Enabled && !string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase)))
        {
            var request = new SkillSourceRequest
            {
                Type = source.Type,
                Root = source.Path,
                Options = new Dictionary<string, string>(source.Options, StringComparer.OrdinalIgnoreCase),
            };

            if (string.Equals(source.Type, "mcp", StringComparison.OrdinalIgnoreCase))
            {
                if (noMcpSkills)
                {
                    continue;
                }

                string server = request.Options.TryGetValue("server", out string? configured) && !string.IsNullOrWhiteSpace(configured)
                    ? configured.Trim()
                    : request.Root.Trim();
                if (mcpSkillSelection.Count > 0 &&
                    !mcpSkillSelection.Contains(server, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 技能源必须服从该档案实际选中的 MCP 服务器，避免“档案禁用 MCP 仍暴露其技能”。
                if (!profile.McpServers.Any(item => string.Equals(item.Name, server, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            options.SkillSources.Add(request);
        }

        options.SkillInclude.AddRange(profile.Agent.Skills.Include);
        options.SkillExclude.AddRange(profile.Agent.Skills.Exclude);
        options.SkillMode = profile.Agent.Skills.Mode;
        options.SkillNames.AddRange(SkillBinding.NormalizeNames(profile.Agent.Skills.Names));
        options.InlineSkills.AddRange(config.Skills.Inline
            .Where(s => s.Enabled)
            .Select(s => new InlineSkillDefinition
            {
                Name = s.Name,
                Description = s.Description,
                Body = s.Body,
            }));
        options.McpServers.AddRange(profile.McpServers);

        // 插件工具：与内置工具统一参与档案过滤、审批与计划模式拦截。
        options.ExtraTools.AddRange(ToolPluginRegistry.CreateTools(new ToolPluginContext
        {
            Config = config,
            Agent = agent,
            Profile = profile,
            WorkspaceRoot = config.Tools.WorkspaceRoot,
            Logger = logger,
        }));

        return options;
    }

    /// <summary>把配置翻译为沙箱创建参数；根目录未单独配置时沿用 tools.workspaceRoot。</summary>
    public static ToolSandboxContext BuildSandboxContext(HarnessConfig config, SandboxSettings? sandbox = null)
    {
        sandbox ??= config.Tools.Sandbox;
        string root = sandbox.ResolveRoot(config.Tools.WorkspaceRoot);
        return new ToolSandboxContext(
            root,
            sandbox.EnvironmentWhitelist.Count > 0
                ? sandbox.EnvironmentWhitelist.ToList()
                : new ProcessToolSandboxOptions { RootDirectory = root }.EnvironmentWhitelist.ToList(),
            Math.Max(1, sandbox.MaxStdoutChars),
            Math.Max(1, sandbox.MaxStderrChars),
            TimeSpan.FromSeconds(Math.Clamp(sandbox.DefaultTimeoutSeconds, 1, 3600)),
            TimeSpan.FromSeconds(Math.Clamp(sandbox.MaxTimeoutSeconds, 1, 3600)));
    }

    /// <summary>把配置规则翻译成运行期规则；为空时由 Core 使用内置规则。</summary>
    public static IReadOnlyList<ElicitationRule> BuildElicitationRules(HarnessConfig config)
        => config.Elicitation.Rules
            .Where(rule => !string.IsNullOrWhiteSpace(rule.Question) && rule.Keywords.Count > 0)
            .Select(rule => new ElicitationRule(
                string.IsNullOrWhiteSpace(rule.Id) ? "rule" : rule.Id,
                [.. rule.Keywords],
                [.. rule.RequireAny],
                rule.Question,
                [.. rule.Options],
                rule.AllowFreeText,
                rule.MaxLength))
            .ToList();

    /// <summary>把配置翻译为 hook 运行时参数（默认关闭；命令仅来自管理员配置）。</summary>
    public static HookOptions BuildHookOptions(HarnessConfig config)
    {
        var options = new HookOptions
        {
            Enabled = config.Hooks.Enabled,
            WorkspaceRoot = config.Tools.WorkspaceRoot,
            MaxOutputChars = Math.Clamp(config.Hooks.MaxOutputChars, 256, 64000),
        };

        if (!config.Hooks.Enabled)
        {
            return options;
        }

        foreach (HookSettings item in config.Hooks.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Command))
            {
                continue;
            }

            options.Items.Add(new HookDefinition
            {
                Event = item.Event.Trim().ToLowerInvariant(),
                Command = item.Command,
                Match = string.IsNullOrWhiteSpace(item.Match) ? "*" : item.Match,
                TimeoutSeconds = Math.Clamp(item.TimeoutSeconds, 1, 120),
                FailurePolicy = item.FailurePolicy.Equals("abort", StringComparison.OrdinalIgnoreCase) ? "abort" : "ignore",
            });
        }

        return options;
    }

    /// <summary>把档案的工具选择规则编译成运行时过滤器（静态工具、技能工具、MCP 工具统一生效）。</summary>
    public static Func<AITool, bool>? BuildToolFilter(ToolSelectionSettings selection)
    {
        bool hasInclude = selection.Include.Count > 0;
        bool hasExclude = selection.Exclude.Count > 0;
        bool hasCategories = selection.ExcludeCategories.Count > 0;
        if (!hasInclude && !hasExclude && !hasCategories)
        {
            return null;
        }

        return tool =>
        {
            if (hasCategories &&
                selection.ExcludeCategories.Any(category =>
                    string.Equals(category, tool.Category, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (hasExclude && selection.Exclude.Any(pattern => ApprovalRuleSet.GlobMatch(tool.Name, pattern)))
            {
                return false;
            }

            return !hasInclude || selection.Include.Any(pattern => ApprovalRuleSet.GlobMatch(tool.Name, pattern));
        };
    }

    public static IChatClient CreateChatClient(ResolvedProfile profile, IHarnessLogger logger)
        => CreateChatClient(profile.Model, profile.ModelSettings, logger);

    public static IChatClient CreateChatClient(ModelConnection model, HarnessConfig config, IHarnessLogger logger)
        => CreateChatClient(model, config.Model, logger);

    public static IChatClient CreateChatClient(ModelConnection model, ModelSettings settings, IHarnessLogger logger)
    {
        if (!ModelProviderRegistry.TryGet(model.Provider, out IModelProviderFactory factory))
        {
            logger.Warn(
                "model",
                $"未知模型 Provider '{model.Provider}'（可用：{ModelProviderRegistry.Names}），已回退到离线 Mock 模型。");
            return new MockChatClient();
        }

        // 需要鉴权的厂商缺少密钥时回退 Mock，避免静默 401；Ollama / Mock 无需密钥。
        if (factory.RequiresApiKey && !model.HasCredentials)
        {
            logger.Warn(
                "model",
                $"模型 '{model.Provider}/{model.Model}' 未找到密钥（model.apiKeyEnv 或 HARNESS_API_KEY / OPENAI_API_KEY / " +
                "DEEPSEEK_API_KEY / AZURE_OPENAI_API_KEY），已回退到离线 Mock 模型。");
            return new MockChatClient();
        }

        if (factory.Name == "ollama" && !model.HasCredentials)
        {
            logger.Info("model", $"Ollama 未配置密钥，使用无鉴权连接（{model.BaseUrl}）。");
        }

        return factory.Create(model, settings, logger);
    }

    /// <summary>合并档案级过滤与数据库全局工具开关：任一排除即不暴露。</summary>
    public static Func<AITool, bool>? CombineToolFilters(Func<AITool, bool>? first, Func<AITool, bool>? second)
    {
        if (first is null)
        {
            return second;
        }

        if (second is null)
        {
            return first;
        }

        return tool => first(tool) && second(tool);
    }

    public static IAgentSessionStore CreateSessionStore(
        HarnessConfig config,
        HarnessDatabase? database,
        ISessionEventStore? events = null)
    {
        if (!config.Sessions.Enabled || config.Sessions.Store.Equals("memory", StringComparison.OrdinalIgnoreCase))
        {
            return new InMemoryAgentSessionStore();
        }

        bool wantsDatabase = config.Sessions.Store.Equals("database", StringComparison.OrdinalIgnoreCase) ||
                             config.Sessions.Store.Equals("db", StringComparison.OrdinalIgnoreCase) ||
                             config.Sessions.Store.Equals("sqlite", StringComparison.OrdinalIgnoreCase);
        if (wantsDatabase && database is not null)
        {
            return new SqlSugarAgentSessionStore(database, events);
        }

        return new FileAgentSessionStore(config.Sessions.Directory);
    }
}
