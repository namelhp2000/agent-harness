using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Agent;

/// <summary>装配阶段捕获的运行时问题：Source 用于告警分类，DedupKey 用于同类事件合并。</summary>
public sealed record RuntimeIssue(string Source, string Message, string DedupKey);

/// <summary>评测循环（LoopAgent）参数。</summary>
public sealed class LoopAgentOptions
{
    public bool Enabled { get; set; }

    public int MaxAttempts { get; set; } = 2;

    /// <summary>成功条件：最终回答必须包含该文本（空表示只要无异常即成功）。</summary>
    public string? SuccessContains { get; set; }

    public string RetryPrompt { get; set; } = "上一次回答未满足要求，请根据以下反馈继续改进：";
}

/// <summary>harness 组装参数（对应 agent-framework 的 HarnessAgentOptions）。</summary>
public sealed class HarnessOptions
{
    public string AgentName { get; set; } = "HarnessAgent";

    /// <summary>装配阶段捕获的真实运行时问题（当前用于 MCP 连接失败告警），不会中断启动。</summary>
    public List<RuntimeIssue> RuntimeIssues { get; } = [];

    public string? Instructions { get; set; }

    public string WorkspaceRoot { get; set; } = "workspace";

    public int MaxIterations { get; set; } = 12;

    public int MaxToolCalls { get; set; } = 40;

    public int MaxToolResultChars { get; set; } = 32000;

    /// <summary>超长工具结果 spill（落盘 + 预览 + 按标识回读）；默认开启。</summary>
    public ToolResultSpillOptions ResultSpill { get; set; } = new();

    /// <summary>稳定 system head：稳定前缀在前，动态上下文后置（默认开启）。</summary>
    public bool EnableStableSystemPrompt { get; set; } = true;

    /// <summary>是否下发 prompt cache key（仅 provider 支持时生效）。</summary>
    public bool EnablePromptCacheKey { get; set; }

    public string? PromptCacheKeyPrefix { get; set; }

    public TimeSpan ToolTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>单轮运行墙钟预算；<see cref="TimeSpan.Zero"/> 表示不限制。</summary>
    public TimeSpan MaxRunDuration { get; set; } = TimeSpan.Zero;

    /// <summary>同一批只读工具调用的最大并行度；1 表示串行。</summary>
    public int MaxParallelToolCalls { get; set; } = 1;

    /// <summary>只读且并行安全工具的最大重试次数。</summary>
    public int ToolMaxRetries { get; set; }

    public float? Temperature { get; set; } = 0.3f;

    public int? MaxOutputTokens { get; set; }

    public bool EnableCompaction { get; set; } = true;

    public int CompactionTokenBudget { get; set; } = 48000;

    public int MinRetainedMessages { get; set; } = 6;

    public string CompactionStrategy { get; set; } = CompactionStrategies.Sliding;

    /// <summary>模型上下文窗口（token），0 表示不按窗口钳制预算。</summary>
    public int CompactionContextWindowTokens { get; set; }

    /// <summary>窗口内为输出与系统开销预留的 token。</summary>
    public int CompactionReserveTokens { get; set; } = 2048;

    /// <summary>pipeline 策略的子策略顺序。</summary>
    public List<string> CompactionPipeline { get; } = [];

    public int MaxSummaryChars { get; set; } = 2000;

    public string? SummaryPrompt { get; set; }

    public int MaxRetries { get; set; } = 2;

    /// <summary>初始工作模式：execute | plan（plan 下运行时拦截副作用工具）。</summary>
    public string InitialMode { get; set; } = "execute";

    public bool EnableFileTools { get; set; } = true;

    public bool EnableFileWriteTools { get; set; } = true;

    public bool EnableFileDeleteTools { get; set; } = true;

    public long MaxFileReadBytes { get; set; } = 2_000_000;

    public int MaxSearchResults { get; set; } = 300;

    /// <summary>命令执行默认关闭（高风险能力），需要显式开启。</summary>
    public bool EnableShellTool { get; set; }

    public TimeSpan ShellTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public int ShellMaxOutputChars { get; set; } = 20000;

    public List<string> ShellDeniedPatterns { get; } = [];

    public List<string> ShellAllowedCommands { get; } = [];

    public bool EnableHttpTool { get; set; } = true;

    public int HttpMaxChars { get; set; } = 12000;

    public int HttpTimeoutSeconds { get; set; } = 25;

    public List<string> HttpAllowedHosts { get; } = [];

    public bool EnableTimeTool { get; set; } = true;

    public string DefaultTimezone { get; set; } = string.Empty;

    public bool EnableTodo { get; set; } = true;

    /// <summary>计划 / 执行模式跟踪（AgentModeProvider）。</summary>
    public bool EnableAgentMode { get; set; } = true;

    public bool EnableMemory { get; set; } = true;

    /// <summary>项目规则文件（AGENTS.md / CLAUDE.md）是否注入（对应 Claude Code / Codex 的项目规则）。</summary>
    public bool EnableProjectRules { get; set; } = true;

    public ProjectRulesProviderOptions ProjectRules { get; set; } = new();

    /// <summary>仓库地图（工作区结构摘要）是否注入。</summary>
    public bool EnableRepoMap { get; set; } = true;

    public RepoMapOptions RepoMap { get; set; } = new();

    /// <summary>运行/工具扩展点（默认关闭）。</summary>
    public HookOptions Hooks { get; set; } = new();

    public string MemoryDirectory { get; set; } = ".harness/memory";

    public bool EnableSkills { get; set; } = true;

    /// <summary>内置技能是否默认对档案可见；false 时 include 为空的档案不再自动获得内置技能。</summary>
    public bool BuiltinSkillsVisibleToAgents { get; set; } = true;

    /// <summary>仓库内置技能根目录（由宿主按配置识别，通常为名为 skills 的目录）。</summary>
    public List<string> BuiltinSkillRoots { get; } = [];

    public List<string> SkillPaths { get; } = [];

    public List<InlineSkillDefinition> InlineSkills { get; } = [];

    /// <summary>非目录技能来源（插件扩展：Git、远程注册表等）。</summary>
    public List<SkillSourceRequest> SkillSources { get; } = [];

    public List<string> SkillInclude { get; } = [];

    public List<string> SkillExclude { get; } = [];

    /// <summary>技能绑定模式（inherit / all / selected / off）；为空表示按 include/exclude 旧语义。</summary>
    public string? SkillMode { get; set; }

    /// <summary>selected 模式下启用的技能名。</summary>
    public List<string> SkillNames { get; } = [];

    public bool EnableSkillScripts { get; set; } = true;

    public bool RequireApprovalForSkillScripts { get; set; } = true;

    /// <summary>工具沙箱实现；为空时按工作区/技能目录创建默认进程沙箱。</summary>
    public IToolSandbox? Sandbox { get; set; }

    public int MaxSkillBodyChars { get; set; } = 24000;

    public TimeSpan SkillScriptTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public List<McpServerConfig> McpServers { get; } = [];

    /// <summary>全部已配置的 MCP 服务器：MCP 技能来源可引用档案范围之外的服务器。</summary>
    public List<McpServerConfig> AllMcpServers { get; } = [];

    /// <summary>
    /// 可选的 MCP 连接工厂：Web 宿主用它让多个档案共享同一服务器进程；
    /// 为空时每个工具集独占连接（CLI / 自测默认行为）。
    /// </summary>
    public IMcpClientFactory? McpClientFactory { get; set; }

    /// <summary>
    /// 跨档案共享的“已告警服务器”集合：同一个 MCP 失败在多档案装配时只记录一次 WARN，
    /// 仍为每个运行时写入 RuntimeIssue 以便通知合并。
    /// </summary>
    public ISet<string>? McpWarnings { get; set; }

    public List<AITool> ExtraTools { get; } = [];

    /// <summary>后台智能体能力开关（全局 && 档案）。</summary>
    public bool EnableBackgroundAgents { get; set; }

    /// <summary>后台任务宿主；Web/CLI 宿主负责生命周期。</summary>
    public IBackgroundAgentHost? BackgroundAgentHost { get; set; }

    public BackgroundAgentOptions BackgroundAgentOptions { get; set; } = new();

    public IToolApprovalPolicy? ApprovalPolicy { get; set; }

    /// <summary>运行中消息注入（由宿主在 AgentRunOptions 中提供消息源）。</summary>
    public bool EnableMessageInjection { get; set; } = true;

    /// <summary>是否暴露内置 ask_user 工具（反问 / 澄清）。</summary>
    public bool EnableElicitationTool { get; set; }

    /// <summary>统一工具过滤器：在静态工具、技能工具、MCP 工具合并后生效。</summary>
    public Func<AITool, bool>? ToolFilter { get; set; }

    public LoopAgentOptions LoopAgent { get; set; } = new();
}

/// <summary>运行中的 harness 资产：Agent、工具表、技能、MCP 连接（需要释放）。</summary>
public sealed class HarnessRuntime : IAsyncDisposable
{
    public required AIAgent Agent { get; init; }

    public required ChatClientAgent CoreAgent { get; init; }

    public required IReadOnlyList<AITool> Tools { get; init; }

    /// <summary>过滤前的全部静态/MCP/插件工具（含被档案白名单/类别排除的），用于生效配置诊断。</summary>
    public IReadOnlyList<AITool> AllTools { get; init; } = [];

    public required IReadOnlyList<AIContextProvider> ContextProviders { get; init; }

    public required IReadOnlyList<AgentSkill> Skills { get; init; }

    /// <summary>加载时的同名冲突记录（谁生效、谁被忽略），用于配置页诊断。</summary>
    public IReadOnlyList<SkillConflict> SkillConflicts { get; init; } = [];

    public required IReadOnlyList<McpToolset> McpToolsets { get; init; }

    /// <summary>运行时 MCP 连接表（含仅为技能源建立的连接）；技能来源与诊断使用。</summary>
    public McpClientProvider? McpClients { get; init; }

    /// <summary>后台任务宿主（与宿主同生命周期，不由本对象释放）。</summary>
    public IBackgroundAgentHost? BackgroundAgents { get; init; }

    public Func<AITool, bool>? ToolFilter { get; init; }

    public bool IsToolAllowed(AITool tool) => this.ToolFilter?.Invoke(tool) ?? true;

    public async ValueTask DisposeAsync()
    {
        foreach (McpToolset toolset in this.McpToolsets)
        {
            await toolset.DisposeAsync().ConfigureAwait(false);
        }

        if (this.McpClients is not null)
        {
            await this.McpClients.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Harness 组装器：把模型管道、工具、上下文提供器、装饰器按固定顺序装配成可运行 Agent。
/// 结构对照 agent-framework 的 HarnessAgent.BuildAgent。
/// </summary>
public static class HarnessAgentFactory
{
    public const string DefaultInstructions = """
        你是一个可靠的智能体，通过工具完成用户任务。

        ## 工作方式
        - 先理解任务再行动；复杂任务先拆解成待办，再逐步执行。
        - 主动使用工具获取事实，不要凭记忆猜测文件内容、时间或外部信息。
        - 调用工具前用一句话说明目的；连续工具调用不要超过 4 次而不向用户解释。
        - 工具失败时先分析原因，调整方案，不要重复完全相同的调用。
        - 涉及写入文件、执行命令、运行脚本等有副作用的操作前，先说明将要做什么。
        - 任务完成后给出简洁的结论与产出位置。

        ## 回答要求
        - 使用中文回答（除非用户使用其他语言）。
        - 引用文件时给出相对路径。
        - 不确定的信息要明确说明不确定性。
        """;

    /// <summary>
    /// 判断目录是否属于仓库内置技能目录。宿主传入的 builtinRoots 优先；
    /// 兼容旧调用时回退到「工作区/skills」与「进程当前目录/skills」。
    /// </summary>
    public static bool IsBuiltinSkillDirectory(string directory, IEnumerable<string> builtinRoots)
    {
        string full;
        try
        {
            full = Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        char separator = Path.DirectorySeparatorChar;
        foreach (string root in builtinRoots.Where(root => !string.IsNullOrWhiteSpace(root)))
        {
            string normalized;
            try
            {
                normalized = Path.GetFullPath(root).TrimEnd(separator, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (full.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(normalized + separator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> BuiltinRoots(HarnessOptions options)
    {
        yield return Path.Combine(options.WorkspaceRoot, "skills");
        yield return "skills";
        foreach (string root in options.BuiltinSkillRoots)
        {
            yield return root;
        }
    }

    public static async Task<HarnessRuntime> CreateAsync(
        IChatClient chatClient,
        HarnessOptions options,
        IHarnessLogger? logger = null,        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(options);
        logger ??= new ConsoleHarnessLogger();
        HarnessMetrics.Count("factory.build");
        using HarnessMetrics.Scope factoryScope = HarnessMetrics.Measure("factory.build.ms");

        // 1. 模型管道：重试 -> 日志 -> 遥测（由内向外包装）
        IChatClient pipeline = chatClient.AsBuilder()
            .Use(inner => new RetryingChatClient(inner, options.MaxRetries, logger: logger))
            .Use(inner => new LoggingChatClient(inner, logger))
            .Use(inner => new TelemetryChatClient(inner))
            .Build();

        // 2. 静态工具
        var tools = new List<AITool>();
        // 命令/脚本类工具共用的沙箱实例：默认是工作区受限的进程沙箱，宿主可通过 HarnessOptions.Sandbox 替换。
        IToolSandbox sandbox = options.Sandbox ?? new ProcessToolSandbox(new ProcessToolSandboxOptions
        {
            RootDirectory = options.WorkspaceRoot,
            MaxOutputChars = ToolOutputBudget.FullCapture(options.ShellMaxOutputChars, options.ResultSpill),
        });

        // 超长结果 spill：完整内容写工作区内独立文件，模型只看到预览 + spillId，并暴露受控读取工具。
        ToolResultSpillStore? spillStore = null;
        if (options.ResultSpill.Enabled)
        {
            spillStore = new ToolResultSpillStore(options.ResultSpill, options.WorkspaceRoot);
            tools.Add(spillStore.CreateReadTool());
        }

        // 统一工具捕获上限：spill 启用时工具层捕获全文，由投影层负责结构化预览与落盘。

        if (options.EnableFileTools)
        {
            var fileTools = new FileSystemTools(options.WorkspaceRoot, new FileSystemToolsOptions
            {
                EnableWrite = options.EnableFileWriteTools,
                EnableDelete = options.EnableFileDeleteTools,
                MaxReadBytes = options.MaxFileReadBytes,
                MaxSearchResults = options.MaxSearchResults,
            }, logger);
            tools.AddRange(fileTools.CreateTools());
        }

        if (options.EnableTimeTool)
        {
            tools.AddRange(new TimeTools(new TimeToolsOptions { DefaultTimezone = options.DefaultTimezone }).CreateTools());
        }

        if (options.EnableHttpTool)
        {
            // spill 启用时 http_get 捕获全文（仍受 MaxResponseBytes 约束），由投影层落盘+预览。
            int httpCapture = options.ResultSpill.Enabled
                ? ToolOutputBudget.CaptureChars(options.HttpMaxChars, options.ResultSpill)
                : options.HttpMaxChars;
            var httpTools = new HttpTools(new HttpToolsOptions
            {
                MaxChars = httpCapture,
                CaptureFull = options.ResultSpill.Enabled,
                MinCaptureChars = ToolOutputBudget.RequestFloor(options.ResultSpill),
                TimeoutSeconds = options.HttpTimeoutSeconds,
                AllowedHosts = [.. options.HttpAllowedHosts],
            });
            tools.AddRange(httpTools.CreateTools());
        }

        if (options.EnableShellTool)
        {
            var shellOptions = new ShellToolsOptions
            {
                Enabled = true,
                Timeout = options.ShellTimeout,
                MaxOutputChars = ToolOutputBudget.FullCapture(options.ShellMaxOutputChars, options.ResultSpill),
            };
            if (options.ShellDeniedPatterns.Count > 0)
            {
                shellOptions.DeniedPatterns.Clear();
                shellOptions.DeniedPatterns.AddRange(options.ShellDeniedPatterns);
            }

            shellOptions.AllowedCommands.AddRange(options.ShellAllowedCommands);
            var shellTools = new ShellTools(options.WorkspaceRoot, shellOptions, logger, sandbox);
            tools.AddRange(shellTools.CreateTools());
        }

        if (options.EnableElicitationTool)
        {
            tools.Add(ElicitationTools.CreateAskUserTool());
        }

        tools.AddRange(options.ExtraTools);

        // 3. MCP：并行连接服务器并发现工具（同一档案内多个服务器互不依赖，串行会叠加远程握手时延）
        var toolsets = new List<McpToolset>();
        var mcpClients = new McpClientProvider(options.McpClientFactory);
        var toolNames = new HashSet<string>(tools.Select(tool => tool.Name), StringComparer.OrdinalIgnoreCase);
        List<McpServerConfig> mcpServers = options.McpServers.Where(c => c.Enabled).ToList();
        if (mcpServers.Count > 0)
        {
            var results = new (McpServerConfig Config, McpToolset? Toolset, Exception? Error)[mcpServers.Count];
            var loads = new Task[mcpServers.Count];
            for (int index = 0; index < mcpServers.Count; index++)
            {
                int slot = index;
                McpServerConfig serverConfig = mcpServers[index];
                loads[index] = Task.Run(async () =>
                {
                    try
                    {
                        HarnessMetrics.Count("mcp.server.load");
                        McpToolset toolset;
                        using (HarnessMetrics.Measure("mcp.load.ms"))
                        {
                            toolset = await McpToolLoader
                                .LoadAsync(serverConfig, logger, cancellationToken, options.McpClientFactory)
                                .ConfigureAwait(false);
                        }

                        results[slot] = (serverConfig, toolset, null);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        results[slot] = (serverConfig, null, ex);
                    }
                }, CancellationToken.None);
            }

            await Task.WhenAll(loads).ConfigureAwait(false);

            var loadedToolsets = new List<McpToolset>();
            try
            {
                // 结果按配置顺序合并，保证工具表稳定、可复现。
                foreach ((McpServerConfig serverConfig, McpToolset? toolset, Exception? error) in results)
                {
                    if (error is not null)
                    {
                        if (serverConfig.Required)
                        {
                            throw error;
                        }

                        if (options.McpWarnings?.Add($"connect:{serverConfig.Name}") != false)
                        {
                            logger.Warn("mcp", $"MCP 服务器 '{serverConfig.Name}' 连接失败，已跳过：{error.Message}");
                        }

                        options.RuntimeIssues.Add(new RuntimeIssue(
                            "mcp",
                            $"MCP 服务器 '{serverConfig.Name}' 连接失败：{error.Message}",
                            $"mcp-failure:{serverConfig.Name}"));
                        continue;
                    }

                    McpToolset current = toolset!;
                    loadedToolsets.Add(current);
                    toolsets.Add(current);
                    foreach (AITool tool in current.Tools)
                    {
                        // 跨服务器命名空间冲突时只保留第一个，避免同名工具互相覆盖。
                        if (toolNames.Add(tool.Name))
                        {
                            tools.Add(tool);
                        }
                        else
                        {
                            logger.Warn("mcp", $"MCP 工具名 '{tool.Name}' 与已有工具冲突，已跳过（服务器 '{serverConfig.Name}'）。");
                        }
                    }

                    mcpClients.Register(serverConfig.Name, current.Client);
                }
            }
            catch
            {
                // 必需服务器失败时，已加载的连接必须释放，否则会残留子进程与引用计数。
                foreach (McpToolset loaded in loadedToolsets)
                {
                    await loaded.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
        }

        // 3.1 MCP 技能来源：复用已连接服务器；档案未包含的服务器按需连接（仅用于技能内容，不暴露其工具）。
        await EnsureSkillSourceServersAsync(options, mcpClients, logger, cancellationToken).ConfigureAwait(false);

        // 4. 上下文提供器
        var providers = new List<AIContextProvider>();

        // 项目规则优先注入：它是“项目约定”，应排在 todo/记忆等运行期上下文之前。
        if (options.EnableProjectRules)
        {
            options.ProjectRules.WorkspaceRoot = options.WorkspaceRoot;
            providers.Add(new ProjectRulesProvider(options.ProjectRules));
        }

        // 仓库地图：工作区结构摘要，惰性构建 + TTL 缓存，不参与工具过滤。
        if (options.EnableRepoMap)
        {
            options.RepoMap.WorkspaceRoot = options.WorkspaceRoot;
            providers.Add(new RepoMapProvider(options.RepoMap));
        }

        if (options.EnableTodo)
        {
            providers.Add(new TodoProvider());
        }

        if (options.EnableAgentMode)
        {
            providers.Add(new AgentModeProvider());
        }

        if (options.EnableMemory)
        {
            providers.Add(new FileMemoryProvider(
                new FileMemoryProviderOptions { RootDirectory = options.MemoryDirectory },
                logger));
        }

        IReadOnlyList<AgentSkill> skills = [];
        IReadOnlyList<SkillConflict> skillConflicts = [];
        if (options.EnableSkills)
        {
            List<string> directories = options.SkillPaths.Count > 0
                ? options.SkillPaths
                : [Path.Combine(options.WorkspaceRoot, "skills"), "skills"];

            var requests = directories
                .Select(directory => new SkillSourceRequest
                {
                    Type = "directory",
                    Root = directory,
                    Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["origin"] = IsBuiltinSkillDirectory(directory, BuiltinRoots(options)) ? "builtin" : "external",
                    },
                })
                .ToList();
            requests.AddRange(options.SkillSources);

            AgentSkillsSource source = await AgentSkillsSource
                .BuildFromRequestsAsync(requests, logger, cancellationToken, mcpClients)
                .ConfigureAwait(false);

            foreach (InlineSkillDefinition definition in options.InlineSkills)
            {
                if (string.IsNullOrWhiteSpace(definition.Name) || string.IsNullOrWhiteSpace(definition.Body))
                {
                    continue;
                }

                source.Add(AgentSkillsSource.CreateInlineSkill(definition));
            }

            // 绑定只决定“启用哪些技能”：显式清单 / 全部 / 关闭；旧配置仍按 include/exclude 通配处理。
            source = SkillBinding.Apply(
                source,
                options.SkillMode,
                options.SkillNames,
                options.SkillInclude,
                options.SkillExclude);

            // 内置技能默认对全部档案可见；关闭后，只有显式选中（selected）或旧 include 白名单才会包含内置技能。
            bool explicitSelection = SkillBinding.NormalizeMode(options.SkillMode) == SkillBinding.ModeSelected ||
                                     (options.SkillMode is null && options.SkillInclude.Count > 0);
            if (!options.BuiltinSkillsVisibleToAgents && !explicitSelection)
            {
                source = source.WithoutOrigin("builtin");
            }

            skills = source.Skills;
            skillConflicts = source.Conflicts;

            if (source.Skills.Count > 0)
            {
                providers.Add(new AgentSkillsProvider(
                    source,
                    new AgentSkillsProviderOptions
                    {
                        EnableScripts = options.EnableSkillScripts,
                        RequireApprovalForScripts = options.RequireApprovalForSkillScripts,
                        MaxSkillBodyChars = options.MaxSkillBodyChars,
                        MaxScriptResultChars = ToolOutputBudget.FullCapture(20_000, options.ResultSpill),
                        ScriptTimeout = options.SkillScriptTimeout,
                        Sandbox = options.Sandbox,
                    },
                    logger));
            }
            else
            {
                logger.Debug("skills", $"未发现技能（查找路径：{string.Join(", ", directories)}）");
            }
        }

        // 4.1 后台智能体：把派生 / 状态 / 结果 / 取消工具注入上下文
        if (options.EnableBackgroundAgents && options.BackgroundAgentHost is not null)
        {
            providers.Add(new BackgroundAgentsProvider(options.BackgroundAgentHost, options.BackgroundAgentOptions, logger));
        }

        // 5. 核心 Agent
        var coreOptions = new ChatClientAgentOptions
        {
            Instructions = options.Instructions ?? DefaultInstructions,
            ChatOptions = new ChatOptions
            {
                Temperature = options.Temperature,
                MaxOutputTokens = options.MaxOutputTokens,
            },
            MaxIterations = options.MaxIterations,
            MaxToolCalls = options.MaxToolCalls,
            MaxToolResultChars = options.MaxToolResultChars,
            ToolTimeout = options.ToolTimeout,
            MaxRunDuration = options.MaxRunDuration,
            EnableCompaction = options.EnableCompaction,
            CompactionTokenBudget = options.CompactionTokenBudget,
            CompactionStrategy = options.CompactionStrategy,
            MinRetainedMessages = options.MinRetainedMessages,
            MaxSummaryChars = options.MaxSummaryChars,
            SummaryPrompt = options.SummaryPrompt,
            CompactionContextWindowTokens = options.CompactionContextWindowTokens,
            CompactionReserveTokens = options.CompactionReserveTokens,
            ApprovalPolicy = options.ApprovalPolicy,
            ToolFilter = options.ToolFilter,
            MaxParallelToolCalls = options.MaxParallelToolCalls,
            ToolMaxRetries = options.ToolMaxRetries,
            Sandbox = sandbox,
            EnableMessageInjection = options.EnableMessageInjection,
            InitialMode = options.InitialMode,
            Hooks = options.Hooks.Enabled ? new HookRunner(options.Hooks, logger) : null,
            ResultSpillStore = spillStore,
            EnableStableSystemPrompt = options.EnableStableSystemPrompt,
            EnablePromptCacheKey = options.EnablePromptCacheKey,
            PromptCacheKeyPrefix = options.PromptCacheKeyPrefix,
        };

        foreach (AITool tool in tools)
        {
            if (tool.IsSystem || options.ToolFilter is null || options.ToolFilter(tool))
            {
                coreOptions.Tools.Add(tool);
            }
        }

        IReadOnlyList<AITool> effectiveTools = coreOptions.Tools.ToList();

        foreach (AIContextProvider provider in providers)
        {
            coreOptions.ContextProviders.Add(provider);
        }

        coreOptions.CompactionPipeline.AddRange(options.CompactionPipeline);

        var coreAgent = new ChatClientAgent(pipeline, coreOptions, logger)
        {
            Name = options.AgentName,
            Description = "通用智能体 harness（工具 + 技能 + MCP + 会话）",
        };

        // 6. 外层装饰器：统一记录运行边界；可选评测循环
        AIAgent agent = new LoggingAgent(coreAgent, logger);
        if (options.LoopAgent.Enabled)
        {
            agent = new LoopAgent(agent, options.LoopAgent, logger);
        }

        logger.Info("harness", $"已装配：{tools.Count} 个工具、{providers.Count} 个上下文提供器、{skills.Count} 个技能、{toolsets.Count} 个 MCP 服务器");

        return new HarnessRuntime
        {
            Agent = agent,
            CoreAgent = coreAgent,
            Tools = effectiveTools,
            AllTools = tools,
            ContextProviders = providers,
            Skills = skills,
            SkillConflicts = skillConflicts,
            McpToolsets = toolsets,
            McpClients = mcpClients,
            BackgroundAgents = options.BackgroundAgentHost,
            ToolFilter = options.ToolFilter,
        };
    }

    /// <summary>确保 MCP 技能来源引用的服务器已连接（仅技能用途，不把其工具暴露给模型）。</summary>
    private static async Task EnsureSkillSourceServersAsync(
        HarnessOptions options,
        McpClientProvider mcpClients,
        IHarnessLogger logger,
        CancellationToken cancellationToken)
    {
        foreach (SkillSourceRequest request in options.SkillSources
                     .Where(request => string.Equals(request.Type, "mcp", StringComparison.OrdinalIgnoreCase)))
        {
            string serverName = request.Options.TryGetValue("server", out string? configured) && !string.IsNullOrWhiteSpace(configured)
                ? configured.Trim()
                : request.Root.Trim();
            if (string.IsNullOrWhiteSpace(serverName) || mcpClients.TryGet(serverName, out _))
            {
                continue;
            }

            McpServerConfig? config = options.AllMcpServers.FirstOrDefault(server =>
                server.Enabled && string.Equals(server.Name, serverName, StringComparison.OrdinalIgnoreCase));
            if (config is null)
            {
                if (options.McpWarnings?.Add($"skills-missing:{serverName}") != false)
                {
                    logger.Warn("skills", $"MCP 技能来源引用的服务器 '{serverName}' 不存在或已禁用。");
                }

                continue;
            }

            try
            {
                McpClient client = options.McpClientFactory is null
                    ? await McpClient.ConnectAsync(config, logger, cancellationToken).ConfigureAwait(false)
                    : await options.McpClientFactory.AcquireAsync(config, logger, cancellationToken).ConfigureAwait(false);
                mcpClients.RegisterOwned(serverName, client);
                if (options.McpWarnings?.Add($"skills-ok:{serverName}") != false)
                {
                    logger.Info("skills", $"已为 MCP 技能来源连接服务器 '{serverName}'（不暴露其工具）。");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (options.McpWarnings?.Add($"skills-fail:{serverName}") != false)
                {
                    logger.Warn("skills", $"MCP 技能来源服务器 '{serverName}' 连接失败，相关技能将跳过：{ex.Message}");
                }
            }
        }
    }
}

/// <summary>运行日志装饰器：记录每次运行的起止、耗时与 token。</summary>
public sealed class LoggingAgent : DelegatingAIAgent
{
    private readonly IHarnessLogger _logger;
    private int _counter;

    public LoggingAgent(AIAgent innerAgent, IHarnessLogger? logger = null)
        : base(innerAgent) => this._logger = logger ?? new ConsoleHarnessLogger();

    public override async Task<AgentResponse> RunAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int runId = Interlocked.Increment(ref this._counter);
        this._logger.Debug("run", $"#{runId} 开始，输入 {messages.Count} 条消息，会话 {session?.SessionId ?? "(new)"}");

        try
        {
            AgentResponse response = await base.RunAsync(messages, session, options, cancellationToken).ConfigureAwait(false);
            this._logger.Info(
                "run",
                $"#{runId} 完成：{response.Messages.Count} 条新消息，tokens {response.Usage?.InputTokens}/{response.Usage?.OutputTokens}");
            return response;
        }
        catch (OperationCanceledException)
        {
            this._logger.Warn("run", $"#{runId} 被取消");
            throw;
        }
        catch (Exception ex)
        {
            this._logger.Error("run", $"#{runId} 失败：{ex.Message}", ex);
            throw;
        }
    }
}
