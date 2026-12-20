using System.Collections.Concurrent;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;
using AgentHarness.Hosting.Mcp;

namespace AgentHarness.Web;

/// <summary>最近一次配置应用到运行时的结果，用于解释“数据库已保存但运行期未生效”。</summary>
public sealed record RuntimeApplyStatus(
    bool Applied,
    DateTimeOffset At,
    string? Error,
    int AgentCount,
    int ToolCount);

/// <summary>一个智能体档案对应的运行时资产。</summary>
public sealed class AgentRuntimeEntry
{
    public required ResolvedProfile Profile { get; init; }

    public required IChatClient ChatClient { get; init; }

    public required HarnessRuntime Runtime { get; init; }

    /// <summary>装配阶段捕获的真实问题（如 MCP 连接失败），启动后转成系统告警。</summary>
    public IReadOnlyList<RuntimeIssue> RuntimeIssues { get; init; } = [];

    /// <summary>
    /// 装配指纹：全局配置 + 档案设置 + 技能目录签名的哈希。
    /// 配置保存时指纹未变的档案直接复用旧运行时，避免每次都重建全部档案。
    /// 空字符串表示无法判定（一律重建）。
    /// </summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>
    /// 创建该运行时使用的后台智能体宿主。宿主每次热重载都会新建并在切换后释放旧实例，
    /// 指纹相同也不能复用旧运行时，否则旧 Provider 会持有已释放的 Manager。
    /// </summary>
    public object? BackgroundAgentHost { get; init; }

    /// <summary>
    /// 是否接受图片输入：配置声明了视觉能力，或实际客户端是离线 Mock
    /// （缺少密钥时会回退 Mock，此时仍允许演示多模态链路）。
    /// </summary>
    public bool SupportsVision =>
        this.Profile.SupportsVision ||
        this.ChatClient.ProviderName.Contains("mock", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 运行期是否真的走离线 Mock：配置写了 mock，或缺少密钥时 CreateChatClient 回退到了 MockChatClient。
    /// 仅看配置会漏掉回退场景，导致 /api/health 与 /api/meta 报告 mock=false 却实际返回 Mock 回复。
    /// </summary>
    public bool IsMockRuntime =>
        this.Profile.Model.IsMock ||
        this.ChatClient.ProviderName.Contains("mock", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Web 宿主持有的全部运行时资产（与进程同生命周期）。</summary>
public sealed class WebHostState : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _metaGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<ProjectRuleDto>? Rules)> _projectRuleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _toolCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MetaDto> _metaByAgent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HarnessDatabase? _database;
    private readonly ISessionEventStore? _events;
    private readonly ApprovalRuleRepository? _ruleRepository;
    private readonly McpServerHost _mcpHost;
    private Dictionary<string, AgentRuntimeEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private AgentRuntimeEntry _defaultEntry;
    private HarnessConfig _config;
    private BackgroundAgentManager? _backgroundAgents;
    private RuntimeApplyStatus? _lastApply;
    private long _configVersion;
    private HarnessConfig? _pendingConfig;
    private PendingReloadInfo? _pendingReload;

    /// <summary>最近一次配置应用到运行时的结果；从未应用时为 null（启动加载不算一次显式应用）。</summary>
    public RuntimeApplyStatus? LastApply => Volatile.Read(ref this._lastApply);

    /// <summary>本实例已知的配置版本号；多实例轮询用它与数据库比较。</summary>
    public long ConfigVersion => Interlocked.Read(ref this._configVersion);

    /// <summary>有运行中会话/后台任务而尚未应用的配置；为空表示没有待应用项。</summary>
    public PendingReloadInfo? PendingReload => Volatile.Read(ref this._pendingReload);

    /// <summary>最近一次启动共享存储自检结果（管理端展示目录可写/跨实例可见性）。</summary>
    public SharedStorageReport? StorageReport { get; private set; }

    /// <summary>会话事件/分支/检查点保留清理（跨实例租约串行）。</summary>
    public RetentionService Retention { get; }

    /// <summary>启动时执行共享目录自检，并把结果暴露给 /api/admin/multi-instance。</summary>
    public async Task RunStorageSelfCheckAsync(string repoRoot, CancellationToken cancellationToken = default)
    {
        this.StorageReport = await SharedStorageSelfCheck
            .RunAsync(this._config, repoRoot, this.Logger, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>启动时读取数据库中的配置版本（无数据库时为 0）。</summary>
    public async Task InitializeConfigVersionAsync(CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return;
        }

        Interlocked.Exchange(ref this._configVersion, await this._database.GetConfigVersionAsync().ConfigureAwait(false));
    }

    /// <summary>配置写操作成功后递增数据库版本，供其他实例轮询发现。</summary>
    public async Task<long> BumpConfigVersionAsync(CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return 0;
        }

        long version = await this._database.BumpConfigVersionAsync().ConfigureAwait(false);
        Interlocked.Exchange(ref this._configVersion, version);
        return version;
    }

    /// <summary>外部实例写入的版本已在本地应用：只更新已知版本，不再回写数据库。</summary>
    public void MarkConfigVersion(long version) => Interlocked.Exchange(ref this._configVersion, version);

    private WebHostState(
        HarnessConfig config,
        string repoRoot,
        Dictionary<string, AgentRuntimeEntry> entries,
        AgentRuntimeEntry defaultEntry,
        IAgentSessionStore store,
        ISessionEventStore? events,
        ApprovalBroker approvals,
        ElicitationBroker elicitations,
        HarnessDatabase? database,
        EventJournal? journal,
        OtlpTelemetryExporter? otlp,
        IHarnessLogger logger,
        HarnessPluginHost? plugins = null,
        BackgroundAgentManager? backgroundAgents = null,
        McpServerHost? mcpHost = null)
    {
        this._config = config;
        this.RepoRoot = repoRoot;
        this._entries = entries;
        this._defaultEntry = defaultEntry;
        this.Store = store;
        this.Journal = journal;
        this.Otlp = otlp;
        this.Logger = logger;
        this.Plugins = plugins;
        this._database = database;
        this._events = events;
        this._backgroundAgents = backgroundAgents;
        this._mcpHost = mcpHost ?? new McpServerHost(logger);
        this._ruleRepository = database is null ? null : new ApprovalRuleRepository(database);
        this.Approvals = approvals;
        this.Elicitations = elicitations;
        this.Sessions = new SessionManager(store, config, repoRoot, events);
        this.ConfigReload = new ConfigReloadService(this);
        this.Retention = new RetentionService(
            database,
            config,
            repoRoot,
            logger,
            () => this.Sessions.AnyRunning || this.BackgroundAgents?.AnyRunning == true);
        this.Dicts = new DictionaryService(database, logger);
        this.Params = new SystemParameterService(database, SecretProtector.Create(repoRoot), logger);
        this.Params.Changed += key =>
        {
            // 参数变更后清掉元信息缓存，下一次请求即按新值重建（不重启进程）。
            this._metaByAgent.Clear();
            this._projectRuleCache.Clear();
            logger.Debug("params", $"系统参数已热更新：{key}");
        };
        this.JournalSink = journal is null
            ? null
            : new DelegateAgentEventSink(agentEvent =>
            {
                // 思考内容不写日志明文：审计只记录事件类型与长度，避免推理细节落盘。
                if (agentEvent is ReasoningDeltaEvent reasoning)
                {
                    journal.Write("agent_event", new { type = nameof(ReasoningDeltaEvent), length = reasoning.Delta.Length });
                    return;
                }

                journal.Write("agent_event", agentEvent);
            });

        foreach (AgentRuntimeEntry entry in entries.Values)
        {
            foreach (AITool tool in entry.Runtime.Tools)
            {
                this._toolCategories[tool.Name] = tool.Category;
            }
        }
    }

    public HarnessConfig Config => this._config;

    /// <summary>配置加载、校验与热重载协调器（管理端点使用）。</summary>
    public ConfigReloadService ConfigReload { get; }

    /// <summary>共享 MCP 连接宿主（跨智能体复用、热重载按引用计数释放）。</summary>
    public McpServerHost McpHost => this._mcpHost;

    /// <summary>MCP 工具清单展示缓存（连接/测试成功后写入，管理页读取）。</summary>
    public McpToolCache McpTools { get; } = new();

    /// <summary>默认档案的模型连接（兼容旧调用方）。</summary>
    public ModelConnection Model => this._defaultEntry.Profile.Model;

    public string RepoRoot { get; }

    public HarnessRuntime Runtime => this._defaultEntry.Runtime;

    public IChatClient ChatClient => this._defaultEntry.ChatClient;

    public ResolvedProfile DefaultProfile => this._defaultEntry.Profile;

    /// <summary>默认档案的运行时条目（含实际 chat client，可用于判断是否回退到 Mock）。</summary>
    public AgentRuntimeEntry DefaultEntry => this._defaultEntry;

    public HarnessDatabase? Database => this._database;

    /// <summary>会话事件存储（数据库未启用时为 null）。</summary>
    public ISessionEventStore? Events => this._events;

    /// <summary>上次旧会话事件回填报告（启动时执行，可重复执行且幂等）。</summary>
    public SessionEventMigrationReport? EventMigration { get; private set; }

    /// <summary>字典服务（登录用户读取 + 管理端维护，带缓存失效）。</summary>
    public DictionaryService Dicts { get; }

    /// <summary>系统参数服务（加密存储 / 掩码读取 / 修改后热生效）。</summary>
    public SystemParameterService Params { get; }

    public ApprovalRuleRepository? RuleRepository => this._ruleRepository;

    public IAgentSessionStore Store { get; }

    public SessionManager Sessions { get; }

    public ApprovalBroker Approvals { get; }

    /// <summary>反问 / 澄清 broker（问题卡片、回答与断流续跑）。</summary>
    public ElicitationBroker Elicitations { get; }

    /// <summary>后台智能体宿主（未启用时为 null）。</summary>
    public BackgroundAgentManager? BackgroundAgents => this._backgroundAgents;

    public EventJournal? Journal { get; }

    /// <summary>可选的 OTLP 导出器（telemetry.otlpEndpoint 配置后启用）。</summary>
    public OtlpTelemetryExporter? Otlp { get; }

    public IAgentEventSink? JournalSink { get; }

    public IHarnessLogger Logger { get; }

    /// <summary>已加载的插件（用于诊断接口；未启用插件时为 null）。</summary>
    public HarnessPluginHost? Plugins { get; }

    /// <summary>最近一次全量技能目录扫描完成时间（配置页展示“最近扫描”）。</summary>
    public DateTime? LastSkillScanAt { get; private set; }

    /// <summary>旧技能绑定迁移报告（仅在首次迁移时非空，用于配置页显式提示）。</summary>
    public SkillBindingMigrationReport SkillBindingMigration { get; set; } = SkillBindingMigrationReport.None;

    public IReadOnlyList<AgentRuntimeEntry> Entries => this._entries.Values.ToList();

    /// <summary>
    /// 全量技能目录：按全局配置扫描目录/内联/类技能，再并入各档案运行时加载到的技能
    /// （补齐 MCP 等需要活连接的来源）。不做档案过滤，用于配置页展示“全局可用”清单与冲突。
    /// </summary>
    public async Task<(IReadOnlyList<AgentSkill> Skills, IReadOnlyList<SkillConflict> Conflicts)> BuildSkillCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        var requests = new List<SkillSourceRequest>();
        string[] builtinRoots = BuiltinSkillRoots();
        foreach (string path in this.Config.Skills.Paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            requests.Add(new SkillSourceRequest
            {
                Type = "directory",
                Root = path,
                Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["origin"] = HarnessAgentFactory.IsBuiltinSkillDirectory(path, builtinRoots)
                        ? "builtin"
                        : "external",
                },
            });
        }

        // MCP 来源需要活连接，目录扫描阶段跳过，由下方各档案运行时补齐。
        foreach (SkillSourceSettings source in this.Config.Skills.Sources.Where(source =>
                     source.Enabled &&
                     !source.Type.Equals("directory", StringComparison.OrdinalIgnoreCase) &&
                     !source.Type.Equals("mcp", StringComparison.OrdinalIgnoreCase)))
        {
            requests.Add(new SkillSourceRequest
            {
                Type = source.Type,
                Root = source.Path,
                Options = new Dictionary<string, string>(source.Options, StringComparer.OrdinalIgnoreCase),
            });
        }

        foreach (InlineSkillSettings inline in this.Config.Skills.Inline.Where(item => item.Enabled))
        {
            if (string.IsNullOrWhiteSpace(inline.Name) || string.IsNullOrWhiteSpace(inline.Body))
            {
                continue;
            }

            requests.Add(new SkillSourceRequest
            {
                Type = "inline",
                Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["name"] = inline.Name,
                    ["description"] = inline.Description ?? string.Empty,
                    ["body"] = inline.Body,
                },
            });
        }

        AgentSkillsSource catalog = await AgentSkillsSource
            .BuildFromRequestsAsync(requests, this.Logger, cancellationToken)
            .ConfigureAwait(false);

        foreach (AgentRuntimeEntry entry in this.Entries)
        {
            foreach (AgentSkill skill in entry.Runtime.Skills)
            {
                // 运行时快照可能包含磁盘上已删除的技能（删除后尚未热重载），
                // 目录类技能以扫描结果为准；MCP 技能没有本地目录，才从运行时补齐。
                if (!string.Equals(skill.Origin, "mcp", StringComparison.OrdinalIgnoreCase) &&
                    !Directory.Exists(skill.DirectoryPath))
                {
                    continue;
                }

                catalog.Add(skill);
            }
        }

        this.LastSkillScanAt = DateTime.UtcNow;
        return (catalog.Skills, catalog.Conflicts);
    }

    /// <summary>仓库内置技能根目录：配置里名为 skills 的目录，按实际路径识别。</summary>
    private string[] BuiltinSkillRoots() => this.Config.Skills.Paths
        .Where(path => !string.IsNullOrWhiteSpace(path) &&
                       Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                           .Equals("skills", StringComparison.OrdinalIgnoreCase))
        .Select(Path.GetFullPath)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public string DisplayModel => this._defaultEntry.Profile.DisplayModel;

    public static async Task<WebHostState> CreateAsync(
        HarnessConfig config,
        string repoRoot,
        IHarnessLogger logger,
        HarnessDatabase? database,
        HarnessPluginHost? plugins,
        CancellationToken cancellationToken)
    {
        ApprovalRuleSet rules;
        if (database is not null)
        {
            List<ApprovalRuleEntity> stored = await new ApprovalRuleRepository(database)
                .GetAllAsync()
                .ConfigureAwait(false);
            rules = ApprovalRuleStore.Load(config, stored.Select(ApprovalRuleRepository.ToRule));
        }
        else
        {
            rules = ApprovalRuleStore.Load(config);
        }

        var approvals = new ApprovalBroker(config.Approval.ToMode(), config.Web.ApprovalTimeoutSeconds, rules);
        var elicitations = new ElicitationBroker(config.Elicitation.Enabled, logger);
        var mcpHost = new McpServerHost(logger);
        BackgroundAgentManager? backgroundAgents = null;
        var entries = new Dictionary<string, AgentRuntimeEntry>(StringComparer.OrdinalIgnoreCase);

        if (config.BackgroundAgents.Enabled)
        {
            backgroundAgents = new BackgroundAgentManager(
                (agentId, _) => Task.FromResult(WebRuntimeComposer.ResolveBackgroundAgent(entries, config.DefaultAgent, agentId)),
                WebRuntimeComposer.BuildBackgroundOptions(config),
                logger,
                () => approvals,
                database is null ? null : new BackgroundTaskRepository(database));

            // 加载历史任务：排队/运行中的任务标记为中断，避免重启后“消失”。
            await backgroundAgents.LoadPersistedAsync(cancellationToken).ConfigureAwait(false);
        }

        (Dictionary<string, AgentRuntimeEntry> built, AgentRuntimeEntry defaultEntry) =
            await WebRuntimeComposer.BuildEntriesAsync(config, logger, backgroundAgents, mcpHost, cancellationToken).ConfigureAwait(false);
        entries = built;

        ISessionEventStore? eventStore = database is null ? null : new SqlSugarSessionEventStore(database);
        IAgentSessionStore store = HarnessRuntimeBuilder.CreateSessionStore(config, database, eventStore);
        var state = new WebHostState(
            config,
            repoRoot,
            entries,
            defaultEntry,
            store,
            eventStore,
            approvals,
            elicitations,
            database,
            config.Telemetry.Enabled ? new EventJournal(config.Telemetry.JournalPath) : null,
            WebRuntimeComposer.CreateOtlpExporter(config, logger),
            logger,
            plugins,
            backgroundAgents,
            mcpHost);

        // 历史明文敏感参数就地加密（幂等）；密钥来自环境变量或 .harness/param-secret.key。
        await state.Params.EnsureEncryptedAsync(cancellationToken).ConfigureAwait(false);
        return state;
    }

    /// <summary>
    /// 旧会话事件回填（幂等）：把 ah_sessions 的 payload 写成初始快照事件；已有事件的会话跳过。
    /// 单行损坏只告警，不阻塞启动。
    /// </summary>
    public async Task<SessionEventMigrationReport?> MigrateSessionEventsAsync(CancellationToken cancellationToken = default)
    {
        if (this._database is null || this._events is null || !this.Config.Sessions.EnableEventSourcing)
        {
            return null;
        }

        try
        {
            this.EventMigration = await SessionEventMigration
                .RunAsync(this._database, this._events, message => this.Logger.Info("sessions", message), cancellationToken)
                .ConfigureAwait(false);
            if (this.EventMigration.Failed > 0)
            {
                this.Logger.Warn(
                    "sessions",
                    $"会话事件回填有 {this.EventMigration.Failed} 个会话失败：" +
                    string.Join("；", this.EventMigration.Warnings.Take(3)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.Logger.Warn("sessions", "会话事件回填失败，已跳过（旧投影仍可读取）：" + ex.Message);
        }

        return this.EventMigration;
    }

    /// <summary>
    /// 启动时将旧技能绑定（include/exclude 通配、none）迁移为显式清单。
    /// 迁移只执行一次；有变更时重新应用数据库配置并重建运行时，保证迁移结果立刻生效。
    /// </summary>
    public async Task MigrateSkillBindingsAsync(string repoRoot, CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return;
        }

        try
        {
            (IReadOnlyList<AgentSkill> catalog, _) = await this.BuildSkillCatalogAsync(cancellationToken).ConfigureAwait(false);
            List<string> catalogNames = catalog
                .Select(skill => skill.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            SkillBindingMigrationReport report = await SkillBindingMigrator
                .RunAsync(this._database, catalogNames, this.Logger, cancellationToken)
                .ConfigureAwait(false);
            this.SkillBindingMigration = report;

            // 旧 planner 档案把工具按 plan 模式静态裁掉，切换 execute 后仍缺 run_skill_script 等能力。
            int plannerConverted = await PlannerCapabilityMigrator
                .RunAsync(this._database, this.Logger, cancellationToken)
                .ConfigureAwait(false);
            if (report.Converted == 0 && plannerConverted == 0)
            {
                return;
            }

            await DatabaseConfigStore.ApplyAsync(this._database, this._config, repoRoot).ConfigureAwait(false);
            ConfigLoader.ApplyDeploymentOverrides(this._config);
            await this.ReloadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.Logger.Warn("skills", $"技能绑定迁移失败，已按旧语义继续运行：{ex.Message}");
        }
    }




    /// <summary>
    /// 按当前内存配置重建全部智能体运行时（管理 API 保存配置后调用）。
    /// 有运行中的会话时拒绝重载，避免中断正在进行的工具调用。
    /// </summary>
    public Task ReloadAsync(CancellationToken cancellationToken = default)
        => this.ApplyConfigAndReloadAsync(this._config, force: false, cancellationToken);


    /// <summary>
    /// 应用一份新的生效配置并重建运行时；重建失败时保留旧配置与运行时。
    /// force=true 时先取消运行中的会话（等待其释放，最多 5 秒），用于超长会话/运维强制重载。
    /// </summary>
    public async Task ApplyConfigAndReloadAsync(
        HarnessConfig config,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        await this._reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            HarnessMetrics.Count("config.apply");
            using HarnessMetrics.Scope applyScope = HarnessMetrics.Measure("config.apply.ms");
            bool backgroundBusy = this.BackgroundAgents?.AnyRunning == true;
            if (force && this.Sessions.AnyRunning)
            {
                this.Sessions.CancelAllRuns(RunTerminationReasons.UserCancel);
                for (int i = 0; i < 50 && this.Sessions.AnyRunning; i++)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }

            if (this.Sessions.AnyRunning || backgroundBusy)
            {
                if (force)
                {
                    throw new InvalidOperationException("存在运行中的会话或后台任务，请停止后再应用配置。");
                }

                // 不直接拒绝：挂起为待应用配置，运行结束后由后台轮询自动应用。
                this.QueuePendingReload(config, "存在运行中的会话或后台任务，配置已挂起，空闲后自动应用。");
                throw new ConfigReloadPendingException(
                    "存在运行中的会话或后台任务，配置已保存并挂起，空闲后自动应用。",
                    this.Sessions.RunningCount);
            }

            var newEntries = new Dictionary<string, AgentRuntimeEntry>(StringComparer.OrdinalIgnoreCase);
            BackgroundAgentManager? newBackground = null;
            Dictionary<string, AgentRuntimeEntry> entries;
            AgentRuntimeEntry defaultEntry;

            try
            {
                if (config.BackgroundAgents.Enabled)
                {
                    newBackground = new BackgroundAgentManager(
                        (agentId, _) => Task.FromResult(WebRuntimeComposer.ResolveBackgroundAgent(newEntries, config.DefaultAgent, agentId)),
                        WebRuntimeComposer.BuildBackgroundOptions(config),
                        this.Logger,
                        () => this.Approvals,
                        this._database is null ? null : new BackgroundTaskRepository(this._database));

                    await newBackground.LoadPersistedAsync(cancellationToken).ConfigureAwait(false);
                }

                (entries, defaultEntry) = await WebRuntimeComposer
                    .BuildEntriesAsync(config, this.Logger, newBackground, this._mcpHost, cancellationToken, this._entries)
                    .ConfigureAwait(false);
                newEntries = entries;
            }
            catch
            {
                if (newBackground is not null)
                {
                    await newBackground.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }

            // 构建期间可能启动了新会话；重新检查，避免销毁正在使用的运行时。
            if (this.Sessions.AnyRunning || this.BackgroundAgents?.AnyRunning == true)
            {
                await WebRuntimeComposer.DisposeEntriesAsync(entries.Values).ConfigureAwait(false);
                if (newBackground is not null)
                {
                    await newBackground.DisposeAsync().ConfigureAwait(false);
                }

                if (force)
                {
                    throw new InvalidOperationException("存在运行中的会话，请停止后再应用配置。");
                }

                this.QueuePendingReload(config, "配置构建期间出现新的运行中会话，已挂起，空闲后自动应用。");
                throw new ConfigReloadPendingException(
                    "配置构建期间出现新的运行中会话，已保存并挂起，空闲后自动应用。",
                    this.Sessions.RunningCount);
            }

            Dictionary<string, AgentRuntimeEntry> previous = this._entries;
            BackgroundAgentManager? previousBackground = this._backgroundAgents;
            this._config = config;
            this._entries = entries;
            this._defaultEntry = defaultEntry;
            this._backgroundAgents = newBackground;

            this._metaByAgent.Clear();
            this._projectRuleCache.Clear();
            this._toolCategories.Clear();
            this.Sessions.UpdateConfig(config);
            this.Retention.UpdateConfig(config);
            this.Approvals.UpdateTimeout(config.Web.ApprovalTimeoutSeconds);
            this.Elicitations.UpdateConfig(config);
            foreach (AgentRuntimeEntry entry in entries.Values)
            {
                foreach (AITool tool in entry.Runtime.Tools)
                {
                    this._toolCategories[tool.Name] = tool.Category;
                }
            }

            // 先停止旧的后台任务，再释放旧运行时，避免任务持有已释放的资源。
            if (previousBackground is not null)
            {
                await previousBackground.DisposeAsync().ConfigureAwait(false);
            }

            foreach (AgentRuntimeEntry entry in previous.Values)
            {
                if (entries.Values.Any(current => ReferenceEquals(current, entry)))
                {
                    continue;
                }

                await entry.Runtime.DisposeAsync().ConfigureAwait(false);
                entry.ChatClient.Dispose();
            }

            this.Approvals.ResetRules(ApprovalRuleStore.Load(
                this._config,
                this._ruleRepository is null
                    ? null
                    : (await this._ruleRepository.GetAllAsync().ConfigureAwait(false))
                        .Select(ApprovalRuleRepository.ToRule)));

            int builtTools = entries.Values.Sum(entry => entry.Runtime.Tools.Count(entry.Runtime.IsToolAllowed));
            HarnessMetrics.Count("runtime.tool.built", builtTools);
            Volatile.Write(ref this._lastApply, new RuntimeApplyStatus(
                Applied: true,
                At: DateTimeOffset.UtcNow,
                Error: null,
                AgentCount: entries.Count,
                ToolCount: builtTools));
        }
        catch (Exception ex)
        {
            // 运行时构建失败时旧运行时仍然保留；这里只记录失败事实，供管理端明确提示
            // “数据库已保存、运行期未应用”，而不是让用户从一次 toast 里猜。
            Volatile.Write(ref this._lastApply, new RuntimeApplyStatus(
                Applied: false,
                At: DateTimeOffset.UtcNow,
                Error: ex.Message,
                AgentCount: this._entries.Count,
                ToolCount: this._entries.Values.Sum(entry => entry.Runtime.Tools.Count(entry.Runtime.IsToolAllowed))));
            throw;
        }
        finally
        {
            this._reloadGate.Release();
        }
    }

    /// <summary>记录待应用配置（后写覆盖先写，只应用最后一次）。</summary>
    private void QueuePendingReload(HarnessConfig config, string message)
    {
        Volatile.Write(ref this._pendingConfig, config);
        Volatile.Write(ref this._pendingReload, new PendingReloadInfo(
            Message: message,
            RequestedAt: DateTimeOffset.UtcNow,
            WaitingRuns: this.Sessions.RunningCount,
            ConfigVersion: this.ConfigVersion));
        HarnessMetrics.Count("config.reload.queued");
        this.Logger.Info("config", "配置已挂起：" + message);
    }

    /// <summary>
    /// 空闲时应用挂起的配置：由后台轮询器周期调用。返回 true 表示本次真正应用成功。
    /// 应用失败时保留挂起状态与旧运行时，等下一轮重试。
    /// </summary>
    public async Task<bool> TryApplyPendingReloadAsync(CancellationToken cancellationToken = default)
    {
        HarnessConfig? pending = Volatile.Read(ref this._pendingConfig);
        if (pending is null || this.Sessions.AnyRunning || this.BackgroundAgents?.AnyRunning == true)
        {
            return false;
        }

        try
        {
            await this.ApplyConfigAndReloadAsync(pending, force: false, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref this._pendingConfig, null);
            Volatile.Write(ref this._pendingReload, null);
            HarnessMetrics.Count("config.reload.pending.applied");
            this.Logger.Info("config", "运行中会话已结束，挂起的配置已自动应用。");
            return true;
        }
        catch (ConfigReloadPendingException)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.Logger.Warn("config", "挂起配置自动应用失败，保留旧运行时并继续重试：" + ex.Message);
            return false;
        }
    }

    /// <summary>按 ID 取运行时；未知 ID 回退到默认档案。</summary>
    public AgentRuntimeEntry GetEntry(string? agentId)
    {
        if (!string.IsNullOrWhiteSpace(agentId) &&
            this._entries.TryGetValue(agentId.Trim(), out AgentRuntimeEntry? entry))
        {
            return entry;
        }

        return this._defaultEntry;
    }

    /// <summary>档案是否存在且已启用（对话入口据此拒绝无效档案，避免静默回退到默认档案）。</summary>
    public bool HasEntry(string? agentId)
        => string.IsNullOrWhiteSpace(agentId) || this._entries.ContainsKey(agentId.Trim());

    /// <summary>工具分类：用于前端给工具卡片打标签。</summary>
    public string ResolveToolCategory(string toolName)
    {
        // 空工具名：模型流式分片丢失 function.name 时会走到这里，前端据此显示“未知工具”，
        // 绝不能回退成 general/generic 之类看似正常的分类。
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return "unknown";
        }

        if (this._toolCategories.TryGetValue(toolName, out string? category))
        {
            return category;
        }

        if (toolName.Contains("__", StringComparison.Ordinal))
        {
            return "mcp";
        }

        if (toolName.StartsWith("todos_", StringComparison.OrdinalIgnoreCase))
        {
            return "todo";
        }

        if (toolName.StartsWith("memory_", StringComparison.OrdinalIgnoreCase))
        {
            return "memory";
        }

        if (toolName.Contains("skill", StringComparison.OrdinalIgnoreCase) &&
            !toolName.Contains("__", StringComparison.Ordinal))
        {
            return "skill";
        }

        // 上下文提供器注入的工具在 /api/meta 探测前不在 _toolCategories 中：
        // 这些名字是确定的系统工具，不能误标成 unknown。
        if (toolName.Equals(ElicitationTools.AskUserToolName, StringComparison.OrdinalIgnoreCase))
        {
            return "elicitation";
        }

        if (toolName is "get_agent_mode" or "set_agent_mode" ||
            toolName.StartsWith("background_", StringComparison.OrdinalIgnoreCase))
        {
            return "general";
        }

        // 不在当前工具表中的名字（模型幻觉 / 旧会话里已移除的工具）统一标记 unknown，
        // 让前端明确提示“未知工具”，而不是伪装成普通工具分类。
        return "unknown";
    }

    public async Task<MetaDto> GetMetaAsync(string? agentId, CancellationToken cancellationToken)
    {
        AgentRuntimeEntry entry = this.GetEntry(agentId);
        string key = entry.Profile.Id;
        HarnessMetrics.Count("meta.request");

        if (this._metaByAgent.TryGetValue(key, out MetaDto? cached))
        {
            HarnessMetrics.Count("meta.cache.hit");
            return this.WithDynamicApproval(cached) with { ProjectRules = this.DescribeProjectRules(entry) };
        }

        // 每个档案一把锁：不同档案的冷构建可以并行；同一档案的并发请求只构建一次。
        SemaphoreSlim gate = this._metaGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (this._metaByAgent.TryGetValue(key, out cached))
            {
                HarnessMetrics.Count("meta.cache.hit");
                return this.WithDynamicApproval(cached) with { ProjectRules = this.DescribeProjectRules(entry) };
            }

            HarnessMetrics.Count("meta.build");
            using HarnessMetrics.Scope buildScope = HarnessMetrics.Measure("meta.build.ms");
            var tools = new List<ToolInfoDto>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddTool(AITool tool)
            {
                // 系统工具（技能）由模块可见性决定，不受档案/全局工具白名单影响。
                if (!tool.IsSystem && !entry.Runtime.IsToolAllowed(tool))
                {
                    return;
                }

                this._toolCategories[tool.Name] = tool.Category;
                if (!seen.Add(tool.Name))
                {
                    return;
                }

                tools.Add(new ToolInfoDto(
                    tool.Name,
                    tool.Description ?? string.Empty,
                    tool.Category,
                    tool.RequiresApproval,
                    tool.JsonSchema.Clone(),
                    tool.IsSystem));
            }

            foreach (AITool tool in entry.Runtime.Tools)
            {
                AddTool(tool);
            }

            // 上下文提供器在运行时才注入工具，这里用一次性会话探测，让前端看到完整工具表。
            var probeSession = new AgentSession { SessionId = "meta-probe-" + entry.Profile.Id };
            foreach (AIContextProvider provider in entry.Runtime.ContextProviders)
            {
                try
                {
                    AIContext context = await provider
                        .InvokingAsync(new InvokingContext(entry.Runtime.CoreAgent, probeSession, new AIContext()), cancellationToken)
                        .ConfigureAwait(false);
                    foreach (AITool tool in context.Tools ?? [])
                    {
                        AddTool(tool);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.Logger.Debug("web", $"探测上下文提供器 {provider.GetType().Name} 的工具失败：{ex.Message}");
                }
            }

            this.CleanupProbeSession(probeSession);

            var skills = entry.Runtime.Skills
                .Select(skill => new SkillInfoDto(
                    skill.Name,
                    skill.Description,
                    skill.DirectoryPath.Contains("://", StringComparison.Ordinal)
                        ? skill.DirectoryPath
                        : this.RelativePath(skill.DirectoryPath),
                    skill.Resources.ToList(),
                    skill.Scripts.ToList(),
                    skill.SourceType,
                    skill.Origin))
                .ToList();

            var mcp = new List<McpServerInfoDto>();
            foreach (McpToolset toolset in entry.Runtime.McpToolsets)
            {
                mcp.Add(await this.DescribeMcpAsync(toolset, entry, cancellationToken).ConfigureAwait(false));
            }

            // 项目规则在提供器探测阶段已经加载，这里只回传来源清单（不暴露正文）。
            List<ProjectRuleDto>? projectRules = this.DescribeProjectRules(entry)?.ToList();

            // 仓库地图：使用提供器缓存（TTL 内不重复扫描），只回传统计信息。
            RepoMapStats? repoMapStats = entry.Runtime.ContextProviders
                .OfType<RepoMapProvider>()
                .FirstOrDefault()
                ?.Snapshot();
            RepoMapDto? repoMap = repoMapStats is null
                ? null
                : new RepoMapDto(
                    repoMapStats.Files,
                    repoMapStats.Directories,
                    repoMapStats.Truncated,
                    repoMapStats.Chars,
                    repoMapStats.BuiltAt,
                    repoMapStats.Languages,
                    repoMapStats.TopDirectories);

            string[] hookEvents = this.Config.Hooks.Items
                .Where(item => !string.IsNullOrWhiteSpace(item.Command))
                .Select(item => item.Event.Trim().ToLowerInvariant())
                .Where(eventName => HookRunner.KnownEvents.Contains(eventName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var hooksInfo = new HooksInfoDto(this.Config.Hooks.Enabled, this.Config.Hooks.Items.Count, hookEvents);

            var meta = new MetaDto(
                this.Config.Web.Title,
                entry.Profile.Model.Provider,
                entry.Profile.Model.Model,
                entry.IsMockRuntime,
                this.RelativePath(this.Config.Tools.WorkspaceRoot),
                this.Approvals.ModeName,
                ["readonly", "all", "deny"],
                this.Config.Web.ApprovalTimeoutSeconds,
                this.Config.Sessions.Enabled,
                tools.OrderBy(t => t.Category, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal).ToList(),
                skills,
                mcp,
                entry.Profile.Id,
                entry.Profile.Name,
                this.DescribeAgents(),
                this.DescribeRules(),
                entry.Profile.EnableMessageInjection,
                entry.Profile.ShowReasoning,
                new MultimodalInfoDto(
                    this.Config.Multimodal.Enabled,
                    this.Config.Multimodal.MaxImagesPerMessage,
                    this.Config.Multimodal.MaxImageBytes,
                    this.Config.Multimodal.MaxTotalImageBytes,
                    this.Config.Multimodal.AllowedMimeTypes,
                    this.Config.Multimodal.AllowRemoteUrls,
                    entry.SupportsVision),
                new ChatUiInfoDto(
                    this.Config.Web.Chat.ShowTokenUsage,
                    this.Config.Web.Chat.ShowRunStats,
                    this.Config.Web.Chat.CollapseToolDetails,
                    this.Config.Web.Chat.ApprovalKeyboardShortcuts,
                    this.Config.Web.Chat.StreamIdleTimeoutSeconds),
                projectRules is { Count: > 0 } ? projectRules : null,
                repoMap,
                hooksInfo,
                new ElicitationInfoDto(
                    this.Config.Elicitation.Enabled,
                    this.Config.Elicitation.Preflight,
                    this.Config.Elicitation.Tool,
                    this.Config.Elicitation.TimeoutSeconds));

            this._metaByAgent[key] = meta;
            return meta;
        }
        finally
        {
            gate.Release();
        }
    }

    private MetaDto WithDynamicApproval(MetaDto meta) => meta with
    {
        ApprovalMode = this.Approvals.ModeName,
        ApprovalRules = this.DescribeRules(),
    };

    /// <summary>刷新并返回项目规则来源清单（文件变化无需重启即可在 /api/meta 看到）。</summary>
    private IReadOnlyList<ProjectRuleDto>? DescribeProjectRules(AgentRuntimeEntry entry)
    {
        // /api/meta 热路径每个请求都会走到这里；Refresh 会读规则文件做内容比对，
        // 2 秒内复用同一结果，既能让前端快速看到文件变化，又不至于每次请求都读盘。
        string cacheKey = entry.Profile.Id;
        if (this._projectRuleCache.TryGetValue(cacheKey, out (DateTimeOffset At, IReadOnlyList<ProjectRuleDto>? Rules) hit) &&
            DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(2))
        {
            HarnessMetrics.Count("rules.cache.hit");
            return hit.Rules;
        }

        ProjectRulesProvider? provider = entry.Runtime.ContextProviders
            .OfType<ProjectRulesProvider>()
            .FirstOrDefault();
        if (provider is null)
        {
            return null;
        }

        List<ProjectRuleFile> files = provider.Refresh().ToList();
        HarnessMetrics.Count("rules.refresh");
        IReadOnlyList<ProjectRuleDto>? rules = files.Count == 0
            ? null
            : files.Select(file => new ProjectRuleDto(file.RelativePath, file.Scope, file.Chars)).ToList();
        this._projectRuleCache[cacheKey] = (DateTimeOffset.UtcNow, rules);
        return rules;
    }

    private IReadOnlyList<AgentProfileDto> DescribeAgents()
        => this._entries.Values
            .OrderBy(e => e.Profile.IsDefault ? 0 : 1)
            .ThenBy(e => e.Profile.Id, StringComparer.Ordinal)
            .Select(e => new AgentProfileDto(
                e.Profile.Id,
                e.Profile.Name,
                e.Profile.Description,
                e.Profile.DisplayModel,
                e.Profile.Agent.Mode,
                e.Profile.IsDefault))
            .ToList();

    private IReadOnlyList<ApprovalRuleDto> DescribeRules()
        => this.Approvals.Rules.Rules
            .Select(rule => new ApprovalRuleDto(
                rule.ToolPattern,
                rule.Category,
                rule.DecisionName,
                rule.EffectiveScope,
                rule.ScopeId,
                rule.ExpiresAt,
                rule.CreatedBy,
                rule.Id))
            .ToList();

    public SkillDetailDto? FindSkill(string name, string? agentId)
    {
        AgentSkill? skill = this.FindSkillEntity(name, agentId);
        return skill is null
            ? null
            : new SkillDetailDto(
                skill.Name,
                skill.Description,
                this.RelativePath(skill.DirectoryPath),
                skill.Body,
                skill.Resources.ToList(),
                skill.Scripts.ToList(),
                skill.SourceType);
    }

    /// <summary>在指定智能体（或全部智能体）中查找技能实体，用于文件浏览。</summary>
    public AgentSkill? FindSkillEntity(string name, string? agentId = null)
    {
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            return this.GetEntry(agentId).Runtime.Skills.FirstOrDefault(skill =>
                string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        foreach (AgentRuntimeEntry entry in this._entries.Values)
        {
            AgentSkill? skill = entry.Runtime.Skills.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (skill is not null)
            {
                return skill;
            }
        }

        return null;
    }

    /// <summary>技能实体查找：先查档案运行时，再回退到全量目录扫描（覆盖未被任何档案引用的技能）。</summary>
    public async Task<AgentSkill?> FindSkillEntityAsync(
        string name,
        string? agentId,
        CancellationToken cancellationToken = default)
    {
        AgentSkill? skill = this.FindSkillEntity(name, agentId);
        if (skill is not null || !string.IsNullOrWhiteSpace(agentId))
        {
            return skill;
        }

        (IReadOnlyList<AgentSkill> catalog, _) = await this.BuildSkillCatalogAsync(cancellationToken)
            .ConfigureAwait(false);
        return catalog.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<(bool Success, string Text)> CallMcpAsync(
        string? agentId,
        string serverName,
        string toolName,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpToolset? toolset = this.FindMcpServer(this.GetEntry(agentId), serverName);
        if (toolset is null)
        {
            return (false, $"未找到 MCP 服务器 '{serverName}'。");
        }

        JsonElement payload = arguments is { ValueKind: JsonValueKind.Object } value
            ? value
            : JsonDocument.Parse("{}").RootElement.Clone();

        try
        {
            McpToolResult result = await toolset.Client
                .CallToolAsync(toolset.RemoteToolName(toolName), payload, cancellationToken)
                .ConfigureAwait(false);
            // 与服务端 Agent 路径同一判定：MCP 服务器未置 isError 但返回「错误：」文本时也视为失败，
            // 避免调试接口报 ok=true 而模型看到的是错误。
            return (!result.IsError && !ToolResultText.IsError(result.Text), result.Text);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string Text)> ReadMcpResourceAsync(
        string? agentId,
        string serverName,
        string uri,
        CancellationToken cancellationToken)
    {
        McpToolset? toolset = this.FindMcpServer(this.GetEntry(agentId), serverName);
        if (toolset is null)
        {
            return (false, $"未找到 MCP 服务器 '{serverName}'。");
        }

        try
        {
            string text = await toolset.Client.ReadResourceAsync(uri, cancellationToken).ConfigureAwait(false);
            return (true, text);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or ArgumentException)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string Text)> GetMcpPromptAsync(
        string? agentId,
        string serverName,
        string promptName,
        Dictionary<string, string>? arguments,
        CancellationToken cancellationToken)
    {
        McpToolset? toolset = this.FindMcpServer(this.GetEntry(agentId), serverName);
        if (toolset is null)
        {
            return (false, $"未找到 MCP 服务器 '{serverName}'。");
        }

        try
        {
            string text = await toolset.Client
                .GetPromptAsync(promptName, arguments, cancellationToken)
                .ConfigureAwait(false);
            return (true, text);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or ArgumentException)
        {
            return (false, ex.Message);
        }
    }

    private McpToolset? FindMcpServer(AgentRuntimeEntry entry, string serverName)
        => entry.Runtime.McpToolsets.FirstOrDefault(t =>
            string.Equals(t.Client.ServerName, serverName, StringComparison.OrdinalIgnoreCase));

    public string RelativePath(string path)
    {
        string relative = Path.GetRelativePath(this.RepoRoot, path).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    /// <summary>最终生效配置预览：标注各字段来源层级，供配置页只读查看。</summary>
    /// <summary>
    /// 生效配置 + 绑定诊断。工具清单复用 /api/meta 的运行时探测结果（含技能/待办/记忆等
    /// 上下文提供器注入的工具），保证“预览数量”和“模型实际看到的能力”一致。
    /// </summary>
    public async Task<object> GetEffectiveConfigAsync(string? agentId, CancellationToken cancellationToken = default)
    {
        AgentRuntimeEntry entry = this.GetEntry(agentId);
        MetaDto meta = await this.GetMetaAsync(entry.Profile.Id, cancellationToken).ConfigureAwait(false);
        (IReadOnlyList<AgentSkill> catalog, _) = await this.BuildSkillCatalogAsync(cancellationToken).ConfigureAwait(false);
        List<string> catalogNames = catalog
            .Select(skill => skill.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return EffectiveConfigPreview.Build(entry, this.Config, meta, catalogNames, this.LastApply);
    }

    /// <summary>生效配置 + 运行时诊断（不含密钥，只报告是否已从环境变量注入）。</summary>
    public object GetConfigSnapshot(string? agentId, RunTimeoutResolution? runTimeout = null)
    {
        AgentRuntimeEntry entry = this.GetEntry(agentId);
        JsonElement configJson = JsonSerializer.Deserialize<JsonElement>(ConfigLoader.ToJson(this.Config));

        return new
        {
            agent = new
            {
                id = entry.Profile.Id,
                name = entry.Profile.Name,
                description = entry.Profile.Description,
                mode = entry.Profile.Agent.Mode,
                // 实际生效的单轮墙钟预算与来源：env（测试覆盖）/ system-parameter（热覆盖）/ config（档案或 appsettings）。
                runTimeoutSeconds = runTimeout?.Seconds ?? entry.Profile.Agent.RunTimeoutSeconds,
                runTimeoutSource = runTimeout?.Source ?? RunTimeoutPolicy.SourceConfig,
                runTimeoutParamKey = RunTimeoutPolicy.ParameterKey,
                runTimeoutRange = RunTimeoutPolicy.RangeText,
            },
            profiles = this.DescribeAgents(),
            modelProviders = ModelProviderRegistry.List(),
            model = new
            {
                provider = entry.Profile.Model.Provider,
                model = entry.Profile.Model.Model,
                baseUrl = entry.Profile.Model.BaseUrl,
                hasCredentials = entry.Profile.Model.HasCredentials,
                apiKeySource = entry.Profile.Model.ApiKeySource,
                isMock = entry.Profile.Model.IsMock,
            },
            runtime = new
            {
                tools = entry.Runtime.Tools.Count(t => entry.Runtime.IsToolAllowed(t)),
                skills = entry.Runtime.Skills.Count,
                skillsBySource = entry.Runtime.Skills
                    .GroupBy(skill => skill.SourceType, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase),
                mcpServers = entry.Runtime.McpToolsets.Count,
                contextProviders = entry.Runtime.ContextProviders.Count,
                backgroundTasks = this._backgroundAgents?.List().Count ?? 0,
            },
            backgroundAgents = new
            {
                enabled = entry.Runtime.BackgroundAgents is not null,
                maxConcurrent = this.Config.BackgroundAgents.MaxConcurrent,
                timeoutSeconds = this.Config.BackgroundAgents.TimeoutSeconds,
                maxTasksPerSession = this.Config.BackgroundAgents.MaxTasksPerSession,
                maxDepth = this.Config.BackgroundAgents.MaxDepth,
                approvalMode = this.Config.BackgroundAgents.ApprovalMode,
                active = this._backgroundAgents?.List().Count(task =>
                    task.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running) ?? 0,
            },
            capabilities = new
            {
                toolFilter = entry.Profile.Agent.Tools.Include.Count > 0 ||
                              entry.Profile.Agent.Tools.Exclude.Count > 0 ||
                              entry.Profile.Agent.Tools.ExcludeCategories.Count > 0,
                compaction = entry.Profile.EnableCompaction,
                compactionStrategy = entry.Profile.CompactionStrategy,
                compactionContextWindowTokens = this.Config.Compaction.ContextWindowTokens,
                compactionPipeline = this.Config.Compaction.Pipeline,
                messageInjection = entry.Profile.EnableMessageInjection,
                checkpointEachStep = entry.Profile.CheckpointEachStep,
                loopAgent = entry.Profile.LoopAgent.Enabled,
                sessionsStore = this.Config.Sessions.Store,
                otlpEnabled = this.Otlp is not null,
                webAuth = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HARNESS_WEB_TOKEN")),
            },
            approval = new
            {
                mode = this.Approvals.ModeName,
                rules = this.DescribeRules(),
                storage = this._database is null ? "file" : "database",
            },
            database = this._database is null
                ? null
                : new
                {
                    provider = this._database.Provider,
                    connection = this._database.ConnectionDisplay,
                    sqlitePath = this._database.SqlitePath,
                    schemaVersion = HarnessDatabase.SchemaVersion,
                },
            config = configJson,
        };
    }

    /// <summary>
    /// 记住一次“总是允许/拒绝”。默认落到会话作用域并带 24h 过期；
    /// agent 作用域需显式指定，global 仅允许带审批管理权限的调用方使用。
    /// </summary>
    public async Task<long> RememberRuleAsync(
        string toolName,
        bool allow,
        string? scopeKind = null,
        string? scopeId = null,
        TimeSpan? ttl = null,
        string? createdBy = null,
        CancellationToken cancellationToken = default)
    {
        string scope = ApprovalScopes.Normalize(scopeKind);
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow.Add(ttl ?? TimeSpan.FromHours(24));
        ApprovalRule rule = new(toolName, null, allow, scope, scope == ApprovalScopes.Global ? null : scopeId, expiresAt, createdBy);
        long id = 0;
        if (this._ruleRepository is not null)
        {
            id = await this._ruleRepository.AddAsync(toolName, null, allow, scope, rule.ScopeId, expiresAt, createdBy)
                .ConfigureAwait(false);
        }

        this.Approvals.Rules.Add(id > 0 ? rule with { Id = id } : rule);
        if (this._ruleRepository is null)
        {
            ApprovalRuleStore.Save(this.Config, this.Approvals.Rules);
        }

        return id;
    }

    public async Task<long> AddRuleAsync(
        string? tool,
        string? category,
        bool allow,
        string? scopeKind = null,
        string? scopeId = null,
        DateTimeOffset? expiresAt = null,
        string? createdBy = null,
        CancellationToken cancellationToken = default)
    {
        string scope = ApprovalScopes.Normalize(scopeKind);
        ApprovalRule rule = new(tool, category, allow, scope, scope == ApprovalScopes.Global ? null : scopeId, expiresAt, createdBy);
        long id = 0;
        if (this._ruleRepository is not null)
        {
            id = await this._ruleRepository.AddAsync(tool, category, allow, scope, rule.ScopeId, expiresAt, createdBy)
                .ConfigureAwait(false);
        }

        this.Approvals.Rules.Add(id > 0 ? rule with { Id = id } : rule);
        if (this._ruleRepository is null)
        {
            ApprovalRuleStore.Save(this.Config, this.Approvals.Rules);
        }

        return id;
    }

    public async Task<bool> RemoveRuleAsync(string? tool, string? category, string? decision, CancellationToken cancellationToken = default)
    {
        bool? allow = decision is null
            ? null
            : decision.Equals("allow", StringComparison.OrdinalIgnoreCase);
        bool removed = this.Approvals.Rules.Remove(tool, category, allow);
        if (!removed)
        {
            return false;
        }

        if (this._ruleRepository is not null)
        {
            await this._ruleRepository.RemoveAsync(tool, category, allow).ConfigureAwait(false);
        }
        else
        {
            ApprovalRuleStore.Save(this.Config, this.Approvals.Rules);
        }

        return true;
    }

    /// <summary>按数据库 ID 撤销规则；文件模式返回 false，调用方改用 tool/category 删除。</summary>
    public async Task<bool> RemoveRuleByIdAsync(long id, CancellationToken cancellationToken = default)
    {
        if (id <= 0)
        {
            return false;
        }

        bool removed = this.Approvals.Rules.RemoveById(id);
        if (this._ruleRepository is not null)
        {
            removed |= await this._ruleRepository.RemoveByIdAsync(id).ConfigureAwait(false);
        }

        if (removed && this._ruleRepository is null)
        {
            ApprovalRuleStore.Save(this.Config, this.Approvals.Rules);
        }

        return removed;
    }

    private async Task<McpServerInfoDto> DescribeMcpAsync(McpToolset toolset, AgentRuntimeEntry entry, CancellationToken cancellationToken)
    {
        McpClient client = toolset.Client;
        var resources = new List<McpResourceDto>();
        var prompts = new List<McpPromptDto>();

        try
        {
            foreach ((string uri, string? name, string? description) in await client
                .ListResourcesAsync(cancellationToken)
                .ConfigureAwait(false))
            {
                resources.Add(new McpResourceDto(uri, name, description));
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            this.Logger.Debug("web", $"读取 MCP 资源失败（{client.ServerName}）：{ex.Message}");
        }

        try
        {
            foreach ((string name, string? description) in await client
                .ListPromptsAsync(cancellationToken)
                .ConfigureAwait(false))
            {
                prompts.Add(new McpPromptDto(name, description));
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            this.Logger.Debug("web", $"读取 MCP 提示词失败（{client.ServerName}）：{ex.Message}");
        }

        return new McpServerInfoDto(
            client.ServerName,
            client.ServerNameFromServer,
            client.ServerVersion,
            client.ProtocolVersion,
            toolset.Tools
                .Where(tool => entry.Runtime.IsToolAllowed(tool))
                .Select(t => new ToolInfoDto(t.Name, t.Description ?? string.Empty, t.Category, t.RequiresApproval))
                .ToList(),
            resources,
            prompts);
    }

    private void CleanupProbeSession(AgentSession probeSession)
    {
        try
        {
            string directory = Path.Combine(this.Config.Memory.Directory, probeSession.SessionId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 探测目录清理失败不影响主流程。
        }
    }


    public async ValueTask DisposeAsync()
    {
        if (this._backgroundAgents is not null)
        {
            await this._backgroundAgents.DisposeAsync().ConfigureAwait(false);
        }

        this.Otlp?.Dispose();
        this.Journal?.Dispose();
        await this.Sessions.DisposeAsync().ConfigureAwait(false);
        foreach (AgentRuntimeEntry entry in this._entries.Values)
        {
            await entry.Runtime.DisposeAsync().ConfigureAwait(false);
            entry.ChatClient.Dispose();
        }

        // 运行时释放后再释放共享连接宿主，确保引用计数归零的连接被彻底结束进程树。
        await this._mcpHost.DisposeAsync().ConfigureAwait(false);

        foreach (SemaphoreSlim gate in this._metaGates.Values)
        {
            gate.Dispose();
        }

        this._reloadGate.Dispose();
        this._database?.Dispose();
    }
}

/// <summary>待应用的配置：因存在运行中会话/后台任务而挂起，空闲后由轮询器自动应用。</summary>
public sealed record PendingReloadInfo(
    string Message,
    DateTimeOffset RequestedAt,
    int WaitingRuns,
    long ConfigVersion);

/// <summary>配置已保存但因运行中会话/后台任务被挂起；调用方应返回“排队中”而不是 400。</summary>
public sealed class ConfigReloadPendingException : Exception
{
    public ConfigReloadPendingException(string message, int waitingRuns)
        : base(message)
        => this.WaitingRuns = waitingRuns;

    public int WaitingRuns { get; }
}
