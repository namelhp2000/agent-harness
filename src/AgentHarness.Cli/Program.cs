using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Cli.ConsoleUi;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Sessions;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Security;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Cli;

internal sealed record CliArguments
{
    public string? ConfigPath { get; init; }

    public string? Prompt { get; init; }

    public string? SessionId { get; init; }

    public string? Agent { get; init; }

    public string? EvalFile { get; init; }

    public bool SelfTest { get; init; }

    public bool ListAgents { get; init; }

    public bool PrintConfig { get; init; }

    public bool ApproveAll { get; init; }

    public bool Verbose { get; init; }

    public bool ShowHelp { get; init; }

    /// <summary>--seed：只补缺失后退出。</summary>
    public bool Seed { get; init; }

    /// <summary>--seed-force：重置系统内置项后退出。</summary>
    public bool SeedForce { get; init; }

    /// <summary>--reset-admin-password：重置内置管理员密码后退出。</summary>
    public bool ResetAdminPassword { get; init; }

    /// <summary>--emit-sqlserver-schema &lt;path&gt;：从实体注解生成 SQL Server 静态 DDL 快照后退出。</summary>
    public string? EmitSqlServerSchema { get; init; }

    public static CliArguments Parse(string[] args)
    {
        string? configPath = null;
        string? prompt = null;
        string? sessionId = null;
        string? agent = null;
        string? evalFile = null;
        bool selfTest = false;
        bool listAgents = false;
        bool printConfig = false;
        bool approveAll = false;
        bool verbose = false;
        bool help = false;
        bool seed = false;
        bool seedForce = false;
        bool resetAdminPassword = false;
        string? emitSqlServerSchema = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" or "-c":
                    configPath = RequireValue(args, ref i);
                    break;
                case "--prompt" or "-p":
                    prompt = RequireValue(args, ref i);
                    break;
                case "--session" or "-s":
                    sessionId = RequireValue(args, ref i);
                    break;
                case "--agent" or "-a":
                    agent = RequireValue(args, ref i);
                    break;
                case "--eval":
                    evalFile = RequireValue(args, ref i);
                    break;
                case "--self-test":
                    selfTest = true;
                    break;
                case "--seed":
                    seed = true;
                    break;
                case "--seed-force":
                    seedForce = true;
                    break;
                case "--reset-admin-password":
                    resetAdminPassword = true;
                    break;
                case "--emit-sqlserver-schema":
                    emitSqlServerSchema = RequireValue(args, ref i);
                    break;
                case "--list-agents":
                    listAgents = true;
                    break;
                case "--print-config":
                    printConfig = true;
                    break;
                case "--yes" or "-y":
                    approveAll = true;
                    break;
                case "--verbose" or "-v":
                    verbose = true;
                    break;
                case "--help" or "-h":
                    help = true;
                    break;
                default:
                    throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        if (seed && seedForce)
        {
            throw new ArgumentException("--seed 与 --seed-force 不能同时使用。");
        }

        return new CliArguments
        {
            ConfigPath = configPath,
            Prompt = prompt,
            SessionId = sessionId,
            Agent = agent,
            EvalFile = evalFile,
            SelfTest = selfTest,
            ListAgents = listAgents,
            PrintConfig = printConfig,
            ApproveAll = approveAll,
            Verbose = verbose,
            ShowHelp = help,
            Seed = seed,
            SeedForce = seedForce,
            ResetAdminPassword = resetAdminPassword,
            EmitSqlServerSchema = emitSqlServerSchema,
        };
    }

    private static string RequireValue(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"参数 {args[index]} 缺少取值。");
        }

        return args[++index];
    }
}

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        CliArguments cli;
        try
        {
            cli = CliArguments.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("参数错误：" + ex.Message);
            Console.Error.WriteLine("使用 --help 查看用法。");
            return 2;
        }

        if (cli.ShowHelp)
        {
            PrintHelp();
            return 0;
        }

        string repoRoot = RepoLayout.FindRepoRoot();
        IHarnessLogger logger = new ConsoleHarnessLogger(cli.Verbose);

        if (cli.SelfTest)
        {
            return await SelfTestRunner.RunAsync(repoRoot, logger).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(cli.EmitSqlServerSchema))
        {
            return SqlServerSchemaEmitter.Emit(repoRoot, cli.EmitSqlServerSchema);
        }

        HarnessConfig config;
        HarnessDatabase? database = null;
        SeedReport? seedReport = null;
        SeedMode? cliSeedMode = cli.SeedForce ? SeedMode.Force : cli.Seed ? SeedMode.MissingOnly : null;
        try
        {
            config = ConfigLoader.Load(cli.ConfigPath, repoRoot, validate: false);
            if (config.Database.Enabled)
            {
                database = HarnessDatabase.Create(config.Database.ToOptions(), repoRoot, message => logger.Warn("db", message));
                database.Initialize();
                seedReport = await DatabaseConfigStore
                    .SeedAsync(database, config, repoRoot, cliSeedMode, logger)
                    .ConfigureAwait(false);
                await DatabaseConfigStore.ApplyAsync(database, config, repoRoot).ConfigureAwait(false);
                ConfigLoader.ApplyDeploymentOverrides(config);
            }

            HarnessPluginHost.Load(config, repoRoot, logger);
            ConfigLoader.ValidateOrThrow(config, repoRoot, config.Database.Enabled ? "appsettings + database" : "appsettings");
        }
        catch (SeedValidationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 4;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        if (cli.ResetAdminPassword)
        {
            if (database is null)
            {
                Console.Error.WriteLine("数据库未启用，无法重置管理员密码。");
                return 2;
            }

            return await ResetAdminPasswordAsync(database, config, repoRoot, logger).ConfigureAwait(false);
        }

        if (cliSeedMode is not null)
        {
            if (seedReport is null)
            {
                Console.Error.WriteLine("数据库未启用，无法执行种子。");
                return 2;
            }

            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(seedReport, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            }));
            return seedReport.Executed ? 0 : 3;
        }

        if (cli.ListAgents)
        {
            PrintAgents(config);
            return 0;
        }

        if (cli.PrintConfig)
        {
            PrintConfig(config, cli.Agent);
            return 0;
        }

        ResolvedProfile profile = AgentProfileResolver.Resolve(config, cli.Agent);
        IChatClient chatClient = HarnessRuntimeBuilder.CreateChatClient(profile, logger);

        ApprovalMode mode = cli.ApproveAll ? ApprovalMode.ApproveAll : config.Approval.ToMode();
        ApprovalRuleSet rules = database is null
            ? ApprovalRuleStore.Load(config)
            : ApprovalRuleStore.Load(
                config,
                (await new ApprovalRuleRepository(database).GetAllAsync().ConfigureAwait(false))
                    .Select(ApprovalRuleRepository.ToRule));
        var approval = new PolicyToolApprovalPolicy(mode);
        var approvalPrompt = new ConsoleApprovalPrompt(approval);
        approval = new PolicyToolApprovalPolicy(mode, approvalPrompt.ConfirmAsync, rules);

        var consoleSink = new ConsoleEventSink { Verbose = cli.Verbose };
        EventJournal? journal = null;
        OtlpTelemetryExporter? otlp = null;
        IAgentEventSink runSink = consoleSink;

        if (config.Telemetry.Enabled)
        {
            journal = new EventJournal(config.Telemetry.JournalPath);
            runSink = new CompositeEventSink(consoleSink, new DelegateAgentEventSink(agentEvent => journal.Write("agent_event", agentEvent)));

            if (!string.IsNullOrWhiteSpace(config.Telemetry.OtlpEndpoint))
            {
                try
                {
                    otlp = new OtlpTelemetryExporter(
                        config.Telemetry.OtlpEndpoint,
                        config.Telemetry.ServiceName,
                        config.Telemetry.ExportTimeoutSeconds,
                        logger);
                }
                catch (Exception ex) when (ex is UriFormatException or ArgumentException)
                {
                    logger.Warn("telemetry", $"OTLP 端点非法，已跳过导出：{ex.Message}");
                }
            }
        }

        BackgroundAgentManager? backgroundAgents = null;
        try
        {
            HarnessOptions harnessOptions = HarnessRuntimeBuilder.BuildOptions(profile, approval, logger);
            AIAgent? backgroundAgent = null;
            if (harnessOptions.EnableBackgroundAgents)
            {
                backgroundAgents = new BackgroundAgentManager(
                    (_, _) => backgroundAgent is null
                        ? throw new InvalidOperationException("后台智能体尚未就绪。")
                        : Task.FromResult(backgroundAgent),
                    harnessOptions.BackgroundAgentOptions,
                    logger);
                harnessOptions.BackgroundAgentHost = backgroundAgents;
            }

            HarnessRuntime runtime = await HarnessAgentFactory
                .CreateAsync(chatClient, harnessOptions, logger)
                .ConfigureAwait(false);
            backgroundAgent = runtime.Agent;

            if (cli.EvalFile is not null)
            {
                int code;
                try
                {
                    code = await EvaluationRunner
                        .RunAsync(cli.EvalFile, runtime, logger, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await runtime.DisposeAsync().ConfigureAwait(false);
                }

                return code;
            }

            IAgentSessionStore store = HarnessRuntimeBuilder.CreateSessionStore(config, database);

            AgentSession session = cli.SessionId is null
                ? await runtime.Agent.CreateSessionAsync().ConfigureAwait(false)
                : await store.LoadAsync(cli.SessionId).ConfigureAwait(false) ?? new AgentSession { SessionId = cli.SessionId };

            await using var host = new AgentHost(
                runtime,
                config,
                profile,
                store,
                consoleSink,
                runSink,
                approval,
                logger,
                session);

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cts.Cancel();
            };

            if (cli.Prompt is not null)
            {
                await host.RunOnceAsync(cli.Prompt, cts.Token).ConfigureAwait(false);
                return 0;
            }

            return await host.RunReplAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException)
        {
            Console.Error.WriteLine($"启动失败：{ex.Message}");
            return 1;
        }
        finally
        {
            if (backgroundAgents is not null)
            {
                await backgroundAgents.DisposeAsync().ConfigureAwait(false);
            }

            otlp?.Dispose();
            journal?.Dispose();
            database?.Dispose();
        }
    }

    private static void PrintAgents(HarnessConfig config)
    {
        Console.WriteLine($"智能体档案（默认：{config.DefaultAgent}）：");
        foreach (AgentProfileDescriptor profile in AgentProfileResolver.Describe(config))
        {
            Console.WriteLine(
                $"  {(profile.IsDefault ? "*" : " ")} {profile.Id,-16} {profile.Name,-20} 模型={profile.Model} 模式={profile.Mode}");
            if (!string.IsNullOrWhiteSpace(profile.Description))
            {
                Console.WriteLine($"      {profile.Description}");
            }
        }
    }

    private static void PrintConfig(HarnessConfig config, string? agentId)
    {
        Console.WriteLine("== 生效配置（密钥不在配置中，仅从环境变量注入）==");
        Console.WriteLine(ConfigLoader.ToJson(config));

        ResolvedProfile profile = AgentProfileResolver.Resolve(config, agentId);
        Console.WriteLine();
        Console.WriteLine("== 解析后的智能体档案 ==");
        Console.WriteLine($"  id            : {profile.Id}{(profile.IsDefault ? "（默认）" : string.Empty)}");
        Console.WriteLine($"  name          : {profile.Name}");
        Console.WriteLine($"  模型          : {profile.DisplayModel}");
        Console.WriteLine($"  密钥          : {(profile.Model.HasCredentials ? "已从环境变量注入" : "未设置（将使用离线 Mock）")}");
        Console.WriteLine($"  模式          : {profile.Agent.Mode}");
        Console.WriteLine($"  工具选择      : include=[{string.Join(", ", profile.Agent.Tools.Include)}] exclude=[{string.Join(", ", profile.Agent.Tools.Exclude)}] 排除类别=[{string.Join(", ", profile.Agent.Tools.ExcludeCategories)}]");
        Console.WriteLine($"  技能目录      : {string.Join(", ", profile.SkillPaths)}");
        Console.WriteLine($"  MCP 服务器    : {string.Join(", ", profile.McpServers.Select(s => s.Name))}");
        Console.WriteLine($"  压缩          : {profile.EnableCompaction} / {profile.CompactionStrategy}");
        Console.WriteLine($"  消息注入      : {profile.EnableMessageInjection}");
        Console.WriteLine($"  逐步持久化    : {profile.CheckpointEachStep}");
        Console.WriteLine($"  会话存储      : {config.Sessions.Store} → {config.Sessions.Directory}");
        Console.WriteLine($"  审批规则      : {string.Join(", ", config.Approval.Rules.Select(r => $"{r.Tool ?? r.Category}={r.Decision}"))}");
    }

    /// <summary>重置内置 admin 密码：环境变量优先，未设置时随机生成并写入初始密码文件。</summary>
    private static async Task<int> ResetAdminPasswordAsync(
        HarnessDatabase database,
        HarnessConfig config,
        string repoRoot,
        IHarnessLogger logger)
    {
        var users = new UserRepository(database);
        UserEntity? admin = await users.FindByUsernameAsync("admin").ConfigureAwait(false);
        if (admin is null)
        {
            Console.Error.WriteLine("未找到内置 admin 账号：请先执行 --seed 初始化数据。");
            return 2;
        }

        string envName = string.IsNullOrWhiteSpace(config.Seed.AdminPasswordEnv)
            ? "HARNESS_ADMIN_PASSWORD"
            : config.Seed.AdminPasswordEnv.Trim();
        string? fromEnvironment = Environment.GetEnvironmentVariable(envName);
        string? fromConfig = string.IsNullOrWhiteSpace(config.Seed.AdminPassword) ? null : config.Seed.AdminPassword.Trim();
        string? configured = string.IsNullOrWhiteSpace(fromEnvironment) ? fromConfig : fromEnvironment.Trim();
        bool generated = configured is null;
        string password = generated ? PasswordHasher.Generate(16) : configured!;
        string source = !string.IsNullOrWhiteSpace(fromEnvironment)
            ? $"环境变量 {envName}"
            : fromConfig is not null
                ? "配置项 seed.adminPassword"
                : "随机生成";
        List<string> policy = PasswordHasher.Validate(password, admin.Username);
        bool weak = policy.Count > 0;
        if (weak)
        {
            Console.WriteLine(
                "警告：新密码不符合密码策略（" + string.Join(" ", policy) + "），将强制下次登录改密。");
        }

        (string hash, string salt, int iterations) = PasswordHasher.Create(password);

        admin.PasswordHash = hash;
        admin.PasswordSalt = salt;
        admin.PasswordIterations = iterations;
        admin.MustChangePassword = config.Seed.AdminMustChangePassword || weak;
        admin.Enabled = true;
        admin.FailedCount = 0;
        admin.LockoutUntil = null;
        admin.SecurityStamp = Guid.NewGuid().ToString("N");
        admin.PasswordChangedAt = DateTime.UtcNow;
        admin.UpdatedAt = DateTime.UtcNow;
        await users.UpdateAsync(admin).ConfigureAwait(false);
        await new PasswordHistoryRepository(database).InsertAsync(new PasswordHistoryEntity
        {
            UserId = admin.Id,
            PasswordHash = hash,
            PasswordSalt = salt,
            PasswordIterations = iterations,
            CreatedAt = DateTime.UtcNow,
        }).ConfigureAwait(false);

        if (generated)
        {
            string relative = string.IsNullOrWhiteSpace(config.Seed.InitialPasswordFile)
                ? ".harness/initial-admin-password.txt"
                : config.Seed.InitialPasswordFile;
            string path = Path.Combine(repoRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, password).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            Console.WriteLine($"已重置 admin 密码（随机生成），初始密码见 {path}");
        }
        else
        {
            Console.WriteLine($"已重置 admin 密码，来源 {source}。");
        }

        if (admin.MustChangePassword)
        {
            Console.WriteLine("下次登录强制修改密码（seed.adminMustChangePassword=true）。");
        }

        logger.Info("auth", "内置 admin 密码已通过 CLI 重置。");
        return 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            Agent Harness · C# 智能体运行时

            用法：
              dotnet run --project src/AgentHarness.Cli -- [选项]

            选项：
              -c, --config <path>    配置文件路径（默认 appsettings.json）
              -p, --prompt <text>    单轮模式：执行一次后退出
              -s, --session <id>     加载指定会话（不存在则以该 id 新建）
              -a, --agent <id>       选择智能体档案（默认 default 或配置的 defaultAgent）
              --eval <file>          运行评测套件（JSON：{ "cases": [...] }）
              --self-test            运行离线自测（不需要模型密钥）
              --list-agents          列出配置中的智能体档案
              --print-config         打印生效配置与解析后的档案（密钥只显示是否注入）
              --seed                 只补缺失的系统内置数据，打印种子报告后退出
              --seed-force           把系统内置数据重置为基线（保留用户新增项），打印报告后退出
              --reset-admin-password 重置内置 admin 密码（取 HARNESS_ADMIN_PASSWORD，未设置则随机生成并写入
                                     seed.initialPasswordFile），重置后强制下次登录改密
              -y, --yes              自动批准所有需要审批的工具
              -v, --verbose          输出详细日志
              -h, --help             显示帮助

            模型接入（只通过环境变量配置，密钥不落盘）：
              HARNESS_MODEL_PROVIDER  openai | azure-openai | deepseek | openai-compatible | mock
              HARNESS_MODEL           模型名，例如 gpt-4o-mini / deepseek-chat
              HARNESS_BASE_URL        OpenAI 兼容端点，例如 https://api.openai.com/v1
              HARNESS_API_KEY         密钥
              HARNESS_API_VERSION     Azure OpenAI 的 api-version

            其他可选环境变量：
              HARNESS_CONFIG / HARNESS_AGENT / HARNESS_APPROVAL_MODE / HARNESS_APPROVAL_RULES
              HARNESS_MAX_ITERATIONS / HARNESS_MAX_TOOL_CALLS / HARNESS_MAX_OUTPUT_TOKENS
              HARNESS_TEMPERATURE / HARNESS_WORKSPACE / HARNESS_SKILLS_PATHS
              HARNESS_ENABLE_SHELL / HARNESS_ENABLE_HTTP / HARNESS_ENABLE_TODO / HARNESS_ENABLE_AGENT_MODE
              HARNESS_ENABLE_COMPACTION / HARNESS_COMPACTION_STRATEGY / HARNESS_CHECKPOINT
              HARNESS_ENABLE_MESSAGE_INJECTION / HARNESS_JOURNAL_PATH / HARNESS_WEB_TOKEN
              HARNESS_SEED_ENABLED / HARNESS_SEED_MODE（missing-only | force）/ HARNESS_SEED_PROFILE

            初始管理员密码：
              优先读取 seed.adminPasswordEnv（默认 HARNESS_ADMIN_PASSWORD）；未设置时随机生成 16 位并写入
              seed.initialPasswordFile（默认 .harness/initial-admin-password.txt）。
              是否强制首次登录改密由 seed.adminMustChangePassword 控制（默认 true）。

            示例：
              HARNESS_MODEL_PROVIDER=mock dotnet run --project src/AgentHarness.Cli
              dotnet run --project src/AgentHarness.Cli -- --list-agents
              dotnet run --project src/AgentHarness.Cli -- --agent assistant --prompt "你好"
              dotnet run --project src/AgentHarness.Cli -- --eval evals/smoke.json
            """);
    }
}
