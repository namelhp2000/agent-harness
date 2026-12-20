using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Commands;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Notifications;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Seed.Seeds;
using AgentHarness.Hosting.Security;
using AgentHarness.Web;
using AgentHarness.Web.Logging;
using Microsoft.AspNetCore.Http.Features;

string repoRoot = RepoLayout.FindRepoRoot();
DateTimeOffset startedAt = DateTimeOffset.UtcNow;
IHarnessLogger logger = new ConsoleHarnessLogger(
    verbose: Environment.GetEnvironmentVariable("HARNESS_VERBOSE") is "1" or "true");

HarnessConfig config;
HarnessDatabase? database = null;
HarnessPluginHost pluginHost;
string startupStage = "config";
try
{
    // 1) appsettings（含环境覆盖）→ 2) 数据库 seed/覆盖 → 3) 插件注册 → 4) 最终校验。
    config = ConfigLoader.Load(configPath: null, repoRoot, validate: false);
    if (config.Database.Enabled)
    {
        startupStage = "database";
        database = HarnessDatabase.Create(config.Database.ToOptions(), repoRoot, message => logger.Warn("db", message));
        database.Initialize();
        startupStage = "seed";
        SeedReport seedReport = await DatabaseConfigStore.SeedAsync(database, config, repoRoot);
        if (!seedReport.Executed)
        {
            logger.Info("seed", "启动种子已跳过：" + seedReport.SkippedReason);
        }

        int repaired = await DemoTeamSeedRepair.ApplyAsync(database);
        if (repaired > 0)
        {
            logger.Info("seed", $"已为 {repaired} 个内置团队成员补齐只读 toolAllow。");
        }

        await DatabaseConfigStore.ApplyAsync(database, config, repoRoot);
        ConfigLoader.ApplyDeploymentOverrides(config);
    }

    // 插件必须先于校验加载：自定义 provider / 传输 / 技能来源需要参与配置校验。
    startupStage = "plugin";
    pluginHost = HarnessPluginHost.Load(config, repoRoot, logger);

    startupStage = "config";
    ConfigLoader.ValidateOrThrow(config, repoRoot, config.Database.Enabled ? "appsettings + database" : "appsettings");
}
catch (Exception ex)
{
    // 启动失败时数据库/服务不可用，把真实异常写成本地标记，下次成功启动后转成站内告警。
    NotificationService.RecordStartupFailure(
        repoRoot,
        startupStage,
        startupStage == "seed" ? "种子/配置加载失败" : "服务启动失败",
        ex.Message);
    database?.Dispose();
    Console.Error.WriteLine($"启动失败：{ex.Message}");
    return 1;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});

builder.WebHost.UseUrls($"http://{config.Web.Host}:{config.Web.Port}");
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
// 技能 zip 导入/预览的声明上限是 200 MB；表单默认 128 MB 会先一步拒绝合法包。
builder.Services.Configure<FormOptions>(options =>
    options.MultipartBodyLengthLimit = SkillImporter.MaxArchiveBytes + 10L * 1024 * 1024);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));

if (config.Web.AllowedOrigins.Count > 0)
{
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
        .WithOrigins(config.Web.AllowedOrigins.ToArray())
        .AllowAnyHeader()
        .AllowAnyMethod()));
}

WebHostState state;
try
{
    state = await WebHostState.CreateAsync(config, repoRoot, logger, database, pluginHost, CancellationToken.None);
    await state.MigrateSkillBindingsAsync(repoRoot, CancellationToken.None);
    // 事件溯源：旧会话幂等回填为初始快照事件（已迁移的会话直接跳过）。
    await state.MigrateSessionEventsAsync(CancellationToken.None);
    await state.InitializeConfigVersionAsync(CancellationToken.None);
    // 共享目录自检：多实例部署必须确认检查点/spill/实例日志目录可写且跨实例可见。
    await state.RunStorageSelfCheckAsync(repoRoot, CancellationToken.None);
}
catch (Exception ex)
{
    NotificationService.RecordStartupFailure(repoRoot, "runtime", "运行时装配失败", ex.Message);
    database?.Dispose();
    Console.Error.WriteLine($"启动失败：{ex.Message}");
    return 1;
}

// 认证与 RBAC：数据库启用时强制登录；HARNESS_WEB_TOKEN 作为可选自动化令牌保留。
// 实例在 Build 前创建并注册，管理端点才能注入 AuthService 写配置变更审计。
SessionBranchRepository? branchRepository = database is null ? null : new SessionBranchRepository(database);
const string BranchStateKey = "web_branches";
string? webToken = Environment.GetEnvironmentVariable("HARNESS_WEB_TOKEN");
var auth = new AuthService(
    database,
    repoRoot,
    message => logger.Info("auth", message));

builder.Services.AddSingleton(state);
builder.Services.AddSingleton(auth);
WebApplication app = builder.Build();
await auth.InitializeAsync();

var instanceRegistry = new InstanceRegistry(database, logger);
await instanceRegistry.RegisterAsync();
_ = instanceRegistry.RunAsync(app.Lifetime.ApplicationStopping);
app.Lifetime.ApplicationStopping.Register(() => _ = instanceRegistry.StopAsync());

// 安全响应头：所有响应（含 API、静态资源与错误页）统一添加。
app.Use(async (context, next) =>
{
    IHeaderDictionary headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    headers["X-Permitted-Cross-Domain-Policies"] = "none";
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; " +
        "object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
    if (context.Request.IsHttps)
    {
        headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
    }

    if (context.Request.Path.StartsWithSegments("/api/auth"))
    {
        headers["Cache-Control"] = "no-store";
        headers["Pragma"] = "no-cache";
    }

    await next().ConfigureAwait(false);
});

int stopping = 0;
long startupMs = 0;
app.Lifetime.ApplicationStopping.Register(() =>
{
    Interlocked.Exchange(ref stopping, 1);
    logger.Info("web", "收到停机信号：停止接收新请求，准备 drain 日志队列。");
    try
    {
        // 停机取消所有运行中的会话，原因标记为 server_shutdown（SSE/会话记录可见）。
        int cancelled = state.Sessions.CancelAllRuns(RunTerminationReasons.ServerShutdown);
        if (cancelled > 0)
        {
            logger.Info("web", $"停机取消 {cancelled} 个运行中的会话。");
        }
    }
    catch (Exception ex)
    {
        logger.Warn("web", $"停机取消运行失败：{ex.Message}");
    }
});

if (config.Web.AllowedOrigins.Count > 0)
{
    app.UseCors();
}

// 日志中心：异常/操作日志异步落库；数据库关闭时自动降级为仅控制台。
var logCenter = new LogCenter(
    database is null ? null : new SqlSugarLogStore(database),
    config.Logs,
    logger);

app.UseHarnessRequestTrace();
app.UseHarnessRequestMetrics();
app.UseHarnessExceptionLogging(logCenter);

app.UseDefaultFiles();
app.UseStaticFiles();

// 操作日志拦截器放在认证之前：认证/授权失败（401/403）同样会被记录。
app.UseHarnessOperationLogging(logCenter);

app.UseHarnessAuth(auth, webToken, logger);
// 多实例写治理：幂等键（重复请求保护）→ 配置变更记录（自增版本）。
app.UseHarnessIdempotency(database, logger);
app.UseHarnessConfigChangeTracking(state, database, logger);

// 配置管理 API：智能体 / 工具 / MCP / 技能 CRUD + 数据库诊断。
app.MapAdminApi(state);

// 多智能体：团队 CRUD、运行调度、运行树与逐 Agent SSE。
TeamRunManager? teamRuns = database is null ? null : new TeamRunManager(state, database, logger);
if (teamRuns is not null)
{
    TeamApi.Map(app, state, teamRuns);
    _ = teamRuns.StartAsync(app.Lifetime.ApplicationStopping);
    app.Lifetime.ApplicationStopping.Register(() => _ = teamRuns.StopAsync());
}
LogEndpoints.Map(app, state, logCenter);
AuthApi.Map(app, auth);

// 站内通知：任何登录用户读取自己的公告/告警；公告管理走 notices.* 权限。
var notificationService = new NotificationService(database, repoRoot, logger);
await notificationService.FlushPendingAsync();
await RaiseStartupAlertsAsync(state, notificationService);
app.MapNotificationApi(state);

// 通知补写与启动告警完成后再启动日志后台队列/保留期清理，避免 SQLite 首次启动并发写库。
logCenter.Start();

// 字典配置 + 系统参数：登录可读的查询接口 + RBAC 管理接口（含缓存失效与热更新）。
app.MapConfigurationApi(state);

app.MapHealthEndpoints(
    state,
    database,
    startedAt,
    () => Volatile.Read(ref stopping) == 1,
    () => Volatile.Read(ref startupMs),
    notificationService);

app.MapMultiInstanceEndpoints(state, database);

app.MapGet("/api/admin/metrics", () =>
{
    // 性能计数与运行时快照：给基线/优化对比与线上排查用，不含任何配置正文或密钥。
    using var process = System.Diagnostics.Process.GetCurrentProcess();
    process.Refresh();
    return Results.Ok(new
    {
        counters = HarnessMetrics.CounterSnapshot(),
        timersMicros = HarnessMetrics.TimerSnapshot(),
        process = new
        {
            workingSetBytes = process.WorkingSet64,
            privateMemoryBytes = process.PrivateMemorySize64,
            gcHeapBytes = GC.GetTotalMemory(false),
            threadCount = process.Threads.Count,
            gen0 = GC.CollectionCount(0),
            gen1 = GC.CollectionCount(1),
            gen2 = GC.CollectionCount(2),
            uptimeSeconds = (int)(DateTimeOffset.UtcNow - startedAt).TotalSeconds,
        },
        runtime = new
        {
            configVersion = state.ConfigVersion,
            lastApply = state.LastApply,
            agents = state.Entries.Count,
            defaultAgent = state.DefaultProfile.Id,
            tools = state.Runtime.Tools.Count(state.Runtime.IsToolAllowed),
            fingerprints = state.Entries.ToDictionary(
                entry => entry.Profile.Id,
                entry => entry.Fingerprint[..Math.Min(12, entry.Fingerprint.Length)],
                StringComparer.OrdinalIgnoreCase),
        },
    });
});

app.MapGet("/api/agents", () => Results.Ok(new
{
    defaultAgent = state.DefaultProfile.Id,
    agents = state.Entries
        .OrderBy(e => e.Profile.IsDefault ? 0 : 1)
        .ThenBy(e => e.Profile.Id, StringComparer.Ordinal)
        .Select(e => new AgentProfileDto(
            e.Profile.Id,
            e.Profile.Name,
            e.Profile.Description,
            e.Profile.DisplayModel,
            e.Profile.Agent.Mode,
            e.Profile.IsDefault))
        .ToList(),
}));

// 档案必须是当前已启用的档案：与 /api/chat 保持一致，避免对已禁用/不存在的档案
// 静默回退到默认档案，让前端以为仍在使用受限档案。
app.MapGet("/api/meta", async (string? agent, CancellationToken cancellationToken) =>
    state.HasEntry(agent)
        ? Results.Ok(await state.GetMetaAsync(agent, cancellationToken))
        : Results.BadRequest(new { error = $"智能体 '{agent}' 不存在或已禁用，请重新选择档案。" }));

// 自定义斜杠命令：只返回启用项，命令正文用于前端选择与参数提示。
app.MapGet("/api/commands", () =>
{
    CommandsSettings settings = state.Config.Commands;
    if (!settings.Enabled)
    {
        return Results.Ok(new { enabled = false, items = Array.Empty<CommandDto>() });
    }

    List<CommandDto> items = settings.Items
        .Where(item => item.Enabled && !string.IsNullOrWhiteSpace(item.Name))
        .Select(item => new CommandDto(
            item.Name.Trim().TrimStart('/'),
            item.Description,
            item.Template,
            item.AllowArguments))
        .ToList();
    return Results.Ok(new { enabled = true, items });
});

// hooks 状态：只暴露开关、数量与扩展点，不返回命令正文（避免泄露管理员脚本）。
app.MapGet("/api/hooks", () =>
{
    HooksSettings settings = state.Config.Hooks;
    string[] events = settings.Items
        .Where(item => !string.IsNullOrWhiteSpace(item.Command))
        .Select(item => item.Event.Trim().ToLowerInvariant())
        .Where(eventName => new[] { "run_start", "run_end", "pre_tool", "post_tool" }.Contains(eventName))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
    return Results.Ok(new HooksInfoDto(settings.Enabled, settings.Items.Count, events));
});

app.MapGet("/api/config", async (string? agent, CancellationToken cancellationToken) =>
{
    if (!state.Config.Web.EnableConfigApi)
    {
        return Results.NotFound(new { error = "配置诊断接口已关闭（web.enableConfigApi=false）。" });
    }

    // 暴露本次运行实际生效的时间预算与来源，便于管理端/自动化断言“系统参数热覆盖”是否已生效。
    AgentRuntimeEntry configEntry = state.GetEntry(agent);
    RunTimeoutResolution runBudget = await RunTimeoutPolicy
        .ResolveAsync(state.Params, configEntry.Profile.Agent.RunTimeoutSeconds, cancellationToken)
        .ConfigureAwait(false);
    return Results.Ok(state.GetConfigSnapshot(agent, runBudget));
});

app.MapGet("/api/sessions", async (HttpContext context, CancellationToken cancellationToken) =>
{
    IReadOnlyList<SessionListItemDto> items = await state.Sessions.ListAsync(cancellationToken);
    if (!SeesAllSessions(context))
    {
        string userId = context.GetPrincipal()!.User.Id;
        items = items
            .Where(item => string.Equals(item.OwnerUserId, userId, StringComparison.Ordinal))
            .ToList();
    }

    return Results.Ok(items);
});

app.MapPost("/api/sessions", async (HttpContext context, CancellationToken cancellationToken) =>
{
    SessionEntry entry = await state.Sessions.GetOrCreateAsync(null, cancellationToken);
    StampOwner(context, entry);
    await state.Sessions.SaveAsync(entry, cancellationToken);
    return Results.Ok(BuildSessionDetail(entry));
});

app.MapGet("/api/sessions/{sessionId}", async (string sessionId, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    return CanAccessSession(context, entry)
        ? Results.Ok(BuildSessionDetail(entry))
        : Results.Json(new { error = "无权访问其他用户的会话。" }, statusCode: 403);
});

// 检查点：列出当前会话可回退的步骤（最新在前）。
app.MapGet("/api/sessions/{sessionId}/checkpoints", async (string sessionId, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanAccessSession(context, entry))
    {
        return Results.Json(new { error = "无权访问其他用户的会话。" }, statusCode: 403);
    }

    IReadOnlyList<SessionCheckpointInfo> checkpoints = await state.Sessions
        .ListCheckpointsAsync(entry, cancellationToken);
    return Results.Ok(new
    {
        sessionId,
        checkpoints = checkpoints.Reverse().ToList(),
    });
});

// 回退：把会话历史与提供器状态恢复到指定检查点，可撤销一轮错误的工具操作。
app.MapPost("/api/sessions/{sessionId}/rollback", async (string sessionId, RollbackRequest? request, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权操作其他用户的会话。" }, statusCode: 403);
    }

    if (entry.IsRunning)
    {
        return Results.Conflict(new { error = "会话正在运行，请先停止本轮运行再回退。" });
    }

    await entry.Gate.WaitAsync(cancellationToken);
    try
    {
        IReadOnlyList<SessionCheckpointInfo> checkpoints = await state.Sessions
            .ListCheckpointsAsync(entry, cancellationToken);
        // 不指定 ID 时回退“最近一个与当前历史不同的检查点”，即撤销最近一步；
        // 最新检查点通常与当前状态等价，直接用它会让“回退”看起来没有效果。
        SessionCheckpointInfo? target = string.IsNullOrWhiteSpace(request?.CheckpointId)
            ? checkpoints.LastOrDefault(item => item.MessageCount < entry.Session.ChatHistory.Count)
              ?? checkpoints.LastOrDefault()
            : checkpoints.FirstOrDefault(item => item.Id == request!.CheckpointId);
        if (target is null)
        {
            return Results.NotFound(new { error = "没有可用的检查点（会话可能尚未执行过工具步骤）。" });
        }

        FileRestoreOutcome? files = await state.Sessions.RestoreCheckpointWithFilesAsync(entry, target.Id, cancellationToken);
        if (files is null)
        {
            return Results.BadRequest(new { error = "检查点已损坏或不属于该会话，回退失败。" });
        }

        var rollback = new FileRollbackDto(
            files.Restored,
            files.Skipped,
            files.Items.Select(item => new FileRollbackItemDto(item.Path, item.Restored, item.Reason)).ToList());
        return Results.Ok(BuildSessionDetail(entry, rollback));
    }
    finally
    {
        entry.Gate.Release();
    }
});

app.MapPatch("/api/sessions/{sessionId}", async (string sessionId, RenameRequest request, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权修改其他用户的会话。" }, statusCode: 403);
    }

    string title = (request.Title ?? string.Empty).Trim();
    if (title.Length is 0 or > 80)
    {
        return Results.BadRequest(new { error = "标题长度需在 1-80 个字符之间。" });
    }

    entry.Session.StateBag.SetValue("web_title", title);
    await state.Sessions.SaveAsync(entry, cancellationToken);
    return Results.Ok(BuildSessionDetail(entry));
});

// 消息级重放：把历史截断到指定用户消息之前（含该消息），前端随后重发该消息。
// 只裁剪历史与运行统计锚点，不触碰工作区文件；与检查点回退互不影响。
app.MapPost("/api/sessions/{sessionId}/rewind", async (string sessionId, RewindRequest request, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权操作其他用户的会话。" }, statusCode: 403);
    }

    if (entry.IsRunning)
    {
        return Results.Conflict(new { error = "会话正在运行，请先停止本轮运行再重放。" });
    }

    await entry.Gate.WaitAsync(cancellationToken);
    try
    {
        int index = request.HistoryIndex;
        if (index < 0 || index >= entry.Session.ChatHistory.Count)
        {
            return Results.BadRequest(new { error = "历史下标越界，会话可能已变更，请刷新后重试。" });
        }

        ChatMessage? target = entry.Session.ChatHistory[index];
        if (target is null || target.Role != ChatRole.User)
        {
            return Results.BadRequest(new { error = "只能从用户消息处重放本轮。" });
        }

        // 截断前保存整段会话快照：编辑重发不再不可逆，用户可切回原分支。
        await SnapshotBranchAsync(
            branchRepository,
            entry,
            $"编辑前 {DateTimeOffset.Now:HH:mm:ss}",
            index,
            cancellationToken).ConfigureAwait(false);

        int removed = entry.Session.ChatHistory.Count - index;
        entry.Session.ChatHistory.RemoveRange(index, removed);
        ChatRunStore.TrimAfter(entry.Session, index);
        TrimElicitationLog(entry, index);
        entry.Session.UpdatedAt = DateTimeOffset.UtcNow;
        await state.Sessions.SaveAsync(entry, cancellationToken);
        return Results.Ok(BuildSessionDetail(entry));
    }
    finally
    {
        entry.Gate.Release();
    }
});

// 分支列表：返回可切换的历史快照（正文在服务端，避免列表接口过大）。
app.MapGet("/api/sessions/{sessionId}/branches", async (string sessionId, HttpContext context, CancellationToken cancellationToken) =>
{
    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanAccessSession(context, entry))
    {
        return Results.Json(new { error = "无权访问其他用户的会话。" }, statusCode: 403);
    }

    return Results.Ok(new { branches = ReadBranches(entry.Session) });
});

// 切换分支：先把当前历史保存为分支，再恢复目标分支；切换本身可来回进行。
app.MapPost("/api/sessions/{sessionId}/branches/{branchId}/switch", async (
    string sessionId,
    string branchId,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId) || string.IsNullOrWhiteSpace(branchId))
    {
        return Results.BadRequest(new { error = "非法的会话或分支 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权操作其他用户的会话。" }, statusCode: 403);
    }

    if (entry.IsRunning)
    {
        return Results.Conflict(new { error = "会话正在运行，请先停止本轮运行再切换分支。" });
    }

    if (branchRepository is null)
    {
        return Results.Json(new { error = "当前未启用数据库，分支不可用。" }, statusCode: 409);
    }

    await entry.Gate.WaitAsync(cancellationToken);
    try
    {
        string? payload = await branchRepository.GetPayloadAsync(sessionId, branchId, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Results.NotFound(new { error = "分支不存在或已被切换。" });
        }

        AgentSession snapshot;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            snapshot = AgentSessionSerializer.Deserialize(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Results.Json(new { error = "分支快照损坏，已保留当前会话。" }, statusCode: 409);
        }

        if (!string.Equals(snapshot.SessionId, sessionId, StringComparison.Ordinal))
        {
            return Results.BadRequest(new { error = "分支快照与会话不匹配。" });
        }

        // 切走前保存当前分支，保证“切回去”仍然可用。
        await SnapshotBranchAsync(
            branchRepository,
            entry,
            $"切换前 {DateTimeOffset.Now:HH:mm:ss}",
            0,
            cancellationToken).ConfigureAwait(false);

        IReadOnlyList<SessionBranchDto> catalog = ReadBranches(entry.Session);
        entry.Session.ChatHistory.Clear();
        foreach (ChatMessage message in snapshot.ChatHistory)
        {
            entry.Session.ChatHistory.Add(message.Clone());
        }

        // 状态袋整体恢复（运行统计/工具元数据/反问日志随分支隔离），但分支目录保留当前实例。
        entry.Session.StateBag.Clear();
        entry.Session.StateBag.SetValue(BranchStateKey, catalog);
        foreach (KeyValuePair<string, JsonElement> pair in snapshot.StateBag.Values)
        {
            if (string.Equals(pair.Key, BranchStateKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, ElicitationBroker.PendingStateKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, ElicitationBroker.ResumeStateKey, StringComparison.Ordinal))
            {
                continue;
            }

            entry.Session.StateBag.SetValue(pair.Key, pair.Value);
        }

        // 目标分支已成为当前历史：从目录与快照表中移除。
        SessionBranchDto? restored = catalog.FirstOrDefault(item =>
            string.Equals(item.Id, branchId, StringComparison.Ordinal));
        List<SessionBranchDto> remaining = catalog
            .Where(item => !string.Equals(item.Id, branchId, StringComparison.Ordinal))
            .ToList();
        entry.Session.StateBag.SetValue(BranchStateKey, remaining);
        await branchRepository.DeleteAsync(sessionId, branchId, cancellationToken).ConfigureAwait(false);

        entry.Session.UpdatedAt = DateTimeOffset.UtcNow;
        await state.Sessions.SaveAsync(entry, cancellationToken);
        return Results.Ok(new
        {
            switchedTo = restored?.Label,
            session = BuildSessionDetail(entry),
        });
    }
    finally
    {
        entry.Gate.Release();
    }
});

app.MapDelete("/api/sessions/{sessionId}", async (string sessionId, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? existing = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (existing is not null && !CanModifySession(context, existing))
    {
        return Results.Json(new { error = "无权删除其他用户的会话。" }, statusCode: 403);
    }

    if (existing is not null && existing.Gate.CurrentCount == 0)
    {
        return Results.Conflict(new { error = "会话正在运行，请先停止本轮运行再删除。" });
    }

    bool deleted = await state.Sessions.DeleteAsync(sessionId, cancellationToken);
    if (deleted && branchRepository is not null)
    {
        // 分支快照随会话删除，避免孤立快照占用存储。
        await branchRepository.DeleteAllAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    return deleted ? Results.Ok(new { deleted }) : Results.NotFound(new { error = "会话不存在。" });
});

// 运行中插话：消息进入会话队列，Agent 在下一轮模型调用前消费。
app.MapPost("/api/sessions/{sessionId}/inject", async (string sessionId, InjectRequest request, HttpContext context, CancellationToken cancellationToken) =>
{
    HarnessConfig current = state.Config;
    if (!current.MessageInjection.Enabled)
    {
        return Results.BadRequest(new { error = "运行中消息注入已关闭（messageInjection.enabled=false）。" });
    }

    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    string text = (request.Message ?? string.Empty).Trim();
    if (text.Length == 0)
    {
        return Results.BadRequest(new { error = "插话内容不能为空。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权操作其他用户的会话。" }, statusCode: 403);
    }

    if (!entry.IsRunning)
    {
        return Results.Conflict(new { error = "会话当前没有运行中的任务，无法插话。" });
    }

    bool queued = entry.EnqueueInjection(text, current.MessageInjection.MaxQueuedMessages);
    return queued
        ? Results.Ok(new { queued = true })
        : Results.Conflict(new { error = $"插话队列已满（上限 {current.MessageInjection.MaxQueuedMessages} 条）。" });
});

// 主动停止：立即取消当前运行（含等待中的审批/反问），释放会话 Gate。
// 浏览器断流时 SSE 写出失败也会走同一入口；这里让“停止”按钮不依赖 TCP 断开检测。
app.MapPost("/api/sessions/{sessionId}/cancel", async (string sessionId, HttpContext context, CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权操作其他用户的会话。" }, statusCode: 403);
    }

    if (!entry.IsRunning)
    {
        return Results.Conflict(new { error = "会话当前没有运行中的任务。" });
    }

    bool cancelled = entry.CancelRun();
    if (cancelled)
    {
        // 给运行侧一点时间走完取消收尾（保存会话、释放 Gate），便于前端立即发下一条消息。
        for (int i = 0; i < 150 && entry.IsRunning; i++)
        {
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    return Results.Ok(new { cancelled, sessionId });
});

app.MapPost("/api/chat", async (HttpContext context, ChatRequest request, CancellationToken cancellationToken) =>
{
    // 同一会话的执行闸门必须在读取会话之前获取：进程内串行 + 跨实例租约，
    // 避免并发请求各自持有旧快照导致消息/事件后写覆盖。
    SessionExecution? execution;
    try
    {
        execution = request.SessionId is null
            ? null
            : await SessionExecution.AcquireAsync(
                database,
                request.SessionId,
                HealthEndpoints.InstanceId,
                TimeSpan.FromMinutes(5),
                cancellationToken).ConfigureAwait(false);
    }
    catch (SessionLeaseUnavailableException ex)
    {
        // 存储不可用时拒绝执行：既不能当作“会话忙”（会误导用户反复重试同一实例），
        // 也不能绕开租约继续跑工具（多实例下可能重复副作用）。
        return Results.Json(new
        {
            error = "会话租约存储暂不可用，已拒绝执行以免重复运行：" + ex.Message,
            code = "session_lease_unavailable",
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    await using (execution)
    {
    if (request.SessionId is not null && execution is null)
    {
        return Results.Json(new
        {
            error = "该会话正在其他实例运行，请稍后重试或刷新会话列表。",
            code = "session_busy",
        }, statusCode: StatusCodes.Status409Conflict);
    }

    string messageText = (request.Message ?? string.Empty).Trim();
    CommandDefinition? matchedCommand = null;
    string commandArguments = string.Empty;
    if (state.Config.Commands.Enabled &&
        CommandCatalog.TryMatch(messageText, MapCommands(state.Config.Commands), out CommandDefinition? command, out string arguments))
    {
        try
        {
            messageText = CommandCatalog.Expand(command!, arguments);
            matchedCommand = command;
            commandArguments = arguments;
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    bool hasImages = request.Images is { Count: > 0 };

    // 断流续跑：回答已在回答接口里写入会话历史，这里只校验续跑令牌并跳过新消息校验。
    bool resumeElicitation = !string.IsNullOrWhiteSpace(request.ResumeElicitationId);
    SessionEntry? resumeEntry = null;
    if (resumeElicitation)
    {
        if (!state.Config.Elicitation.Enabled)
        {
            return Results.BadRequest(new { error = "反问机制已关闭（elicitation.enabled=false），无法续跑。" });
        }

        if (request.SessionId is null || !SessionManager.IsValidId(request.SessionId))
        {
            return Results.BadRequest(new { error = "续跑澄清回答必须指定有效会话。" });
        }

        // 续跑只消费已回答的历史，携带新消息会静默丢失，直接拒绝。
        if (messageText.Length > 0 || hasImages)
        {
            return Results.BadRequest(new { error = "续跑澄清回答时不能同时发送新消息或图片。" });
        }

        resumeEntry = await state.Sessions.FindAsync(request.SessionId, cancellationToken);
        if (resumeEntry is null)
        {
            return Results.NotFound(new { error = "会话不存在。" });
        }

        if (!CanModifySession(context, resumeEntry))
        {
            return Results.Json(new { error = "无权访问其他用户的会话。" }, statusCode: 403);
        }

        ElicitationResumeState? resume = resumeEntry.Session.StateBag.GetValue<ElicitationResumeState>(
            ElicitationBroker.ResumeStateKey);
        if (resume is null || !string.Equals(resume.Id, request.ResumeElicitationId, StringComparison.Ordinal))
        {
            return Results.BadRequest(new { error = "澄清回答不存在或已失效，请重新提问。" });
        }

        if (DateTimeOffset.UtcNow - resume.At > TimeSpan.FromHours(1))
        {
            resumeEntry.Session.StateBag.Remove(ElicitationBroker.ResumeStateKey);
            await state.Sessions.SaveAsync(resumeEntry, cancellationToken).ConfigureAwait(false);
            return Results.BadRequest(new { error = "澄清回答已过期（超过 1 小时），请重新提问。" });
        }

        resumeEntry.Session.StateBag.Remove(ElicitationBroker.ResumeStateKey);
        messageText = string.Empty;
    }

    if (messageText.Length == 0 && !hasImages && !resumeElicitation)
    {
        return Results.BadRequest(new { error = "消息不能为空。" });
    }

    if (request.SessionId is not null && !SessionManager.IsValidId(request.SessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    // 档案必须是当前已启用的档案：否则会静默回退到默认档案，导致用户以为在用受限档案、
    // 实际却以默认档案的工具/技能/MCP 权限运行。
    if (!state.HasEntry(request.Agent))
    {
        return Results.BadRequest(new { error = $"智能体 '{request.Agent}' 不存在或已禁用，请重新选择档案。" });
    }

    AgentRuntimeEntry entryAgent = state.GetEntry(request.Agent);

    // 多模态校验：开关 / 数量 / 单张与总量 / MIME 白名单 / 文件头嗅探 / 模型视觉能力。
    ChatImageValidation imageValidation = ChatImageValidator.Validate(
        request.Images,
        state.Config.Multimodal,
        entryAgent.SupportsVision);
    if (!imageValidation.Ok)
    {
        return Results.BadRequest(new { error = imageValidation.Error });
    }

    SessionEntry entry = resumeElicitation
        ? resumeEntry!
        : await state.Sessions.GetOrCreateAsync(request.SessionId, cancellationToken);

    // 会话归属校验：dataScope=self 的用户只能在自己创建（或尚无归属）的会话里运行。
    if (!CanClaimSession(context, entry))
    {
        return Results.Json(new { error = "无权访问其他用户的会话。" }, statusCode: 403);
    }

    StampOwner(context, entry);

    await entry.Gate.WaitAsync(cancellationToken);

    try
    {
        // 普通消息不得被当作反问回答：新消息只作废旧问题（记录 superseded 审计），
        // 回答仍必须走 /api/sessions/{id}/elicitations/{eid} 并携带问题 ID。
        if (!resumeElicitation)
        {
            await entry.StateGate.WaitAsync(cancellationToken);
            try
            {
                if (SupersedePendingElicitation(entry))
                {
                    await state.Sessions.SaveAsync(entry, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                entry.StateGate.Release();
            }
        }

        HarnessConfig current = state.Config;
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        string sessionId = entry.Session.SessionId;
        // 记录本轮档案，供审批规则按“工具 + 智能体”作用域匹配；随会话快照持久化。
        entry.Session.StateBag.SetValue(ApprovalBroker.AgentStateKey, entryAgent.Profile.Id);
        var sink = new SseEventSink(
            state.ResolveToolCategory,
            current.Web.ApprovalTimeoutSeconds,
            (toolName, category) => state.Approvals.ShouldPrompt(
                sessionId,
                toolName,
                category,
                entryAgent.Profile.Id,
                state.Approvals.ResolveMode(entry.Session)),
            entryAgent.Profile.ShowReasoning);

        // 采集运行统计与工具元数据：只观察事件，不改变 SSE 输出；结束后写入会话 StateBag。
        var recorder = new ChatRunRecorder(state.ResolveToolCategory);
        List<IAgentEventSink> sinks = [recorder, sink];
        if (state.JournalSink is not null)
        {
            sinks.Add(state.JournalSink);
        }

        if (state.Sessions.EventSourcingEnabled)
        {
            // 工具调用/结果、审批、压缩与运行结束写入会话事件表（保存时统一落库）。
            sinks.Add(new SessionEventSink(
                draft => state.Sessions.EnqueueEvent(entry, draft),
                state.ResolveToolCategory));
        }

        IAgentEventSink runSink = new CompositeEventSink([.. sinks]);

        // 客户端断流时要真正取消本轮运行：SSE 写出失败只说明浏览器已离开，
        // 若只结束写出任务，Agent 会继续占用会话 Gate（反问/审批甚至要等满超时）。
        CancellationToken runToken = entry.BeginRun(cancellationToken);
        Task writerTask = SseWriter.WriteAsync(
            context.Response,
            sink.Reader,
            // 只跟随「客户端断开」终止写出；服务端主动取消运行时要继续消费，
            // 否则 cancelled 终态事件会被直接丢掉，前端只能看到半截事件流。
            context.RequestAborted,
            () =>
            {
                // 写出失败说明浏览器已离开；调用统一的停止入口，释放会话并标记为断流。
                entry.CancelRun(RunTerminationReasons.Disconnect);
            });
        if (matchedCommand is not null)
        {
            sink.EmitRaw("command", new
            {
                name = matchedCommand.Name,
                arguments = commandArguments,
                description = matchedCommand.Description,
            });
        }

        // 文件级检查点：工具执行前后记录被写/编辑/删除的文件快照（超限文件会明确跳过）。
        FileChangeTracker? fileTracker = null;
        if (current.Sessions.FileSnapshots && current.Sessions.MaxSnapshotBytes > 0)
        {
            string workspaceRoot = Path.IsPathRooted(current.Tools.WorkspaceRoot)
                ? current.Tools.WorkspaceRoot
                : Path.Combine(repoRoot, current.Tools.WorkspaceRoot);
            fileTracker = new FileChangeTracker(new FileChangeTrackerOptions
            {
                WorkspaceRoot = workspaceRoot,
                MaxBytes = current.Sessions.MaxSnapshotBytes,
            });
            entry.Session.Services[typeof(IFileChangeTracker)] = fileTracker;
        }

        int historyBefore = entry.Session.ChatHistory.Count;
        string runStatus = "ok";
        string? runError = null;
        string? cancelReason = null;

        // 单轮墙钟预算：系统参数 agent.runTimeoutSeconds 热覆盖档案/appsettings；0 表示本轮不限制。
        RunTimeoutResolution runBudget = await RunTimeoutPolicy
            .ResolveAsync(state.Params, entryAgent.Profile.Agent.RunTimeoutSeconds, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var runOptions = new AgentRunOptions
            {
                EventSink = runSink,
                ApprovalPolicy = state.Approvals,
                // 预算只限制“两次模型调用之间”的总时长，不影响 SSE 心跳、工具内等待与反问/审批等待。
                MaxDuration = runBudget.ToDuration(),
                MessageProvider = current.MessageInjection.Enabled ? entry.DrainInjections : null,
                CheckpointAsync = current.Sessions.CheckpointEachStep
                    ? (_, ct) => state.Sessions.SaveWithCheckpointAsync(entry, "step", ct)
                    : null,
                Elicitation = current.Elicitation.Enabled
                    ? new ElicitationRunOptions
                    {
                        Broker = state.Elicitations,
                        Preflight = current.Elicitation.Preflight,
                        Rules = HarnessRuntimeBuilder.BuildElicitationRules(current),
                        TimeoutSeconds = current.Elicitation.TimeoutSeconds,
                    }
                    : null,
            };

            IReadOnlyList<ChatMessage> runMessages = resumeElicitation
                ? []
                : [BuildUserMessage(messageText, imageValidation.Images)];

            await foreach (AgentResponseUpdate update in entryAgent.Runtime.Agent
                .RunStreamingAsync(runMessages, entry.Session, runOptions, runToken)
                .ConfigureAwait(false))
            {
                // 文本增量已通过 TextDeltaEvent 进入 SSE 通道，这里只负责驱动 Agent 循环。
                _ = update;
            }

            if (recorder.TerminationReason == RunTerminationReasons.SessionPersistenceFailed)
            {
                // 落盘失败：本轮未执行任何工具，返回可识别的终态，前端可提示重试。
                runStatus = "error";
                runError = "会话持久化失败：本轮未执行任何工具，请检查数据库/磁盘后重试。";
                sink.EmitRaw("error", new
                {
                    message = runError,
                    code = RunTerminationReasons.SessionPersistenceFailed,
                    reason = RunTerminationReasons.SessionPersistenceFailed,
                    retryable = true,
                });
            }
            else
            {
                sink.EmitRaw("done", new
                {
                    sessionId = entry.Session.SessionId,
                    agent = entryAgent.Profile.Id,
                    ok = true,
                    terminationReason = recorder.TerminationReason,
                });
            }
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            runStatus = "cancelled";
            cancelReason = entry.ResolveCancelReason(context.RequestAborted.IsCancellationRequested);
            sink.EmitRaw("cancelled", new
            {
                sessionId = entry.Session.SessionId,
                message = "已停止本轮运行。",
                // 取消原因分类：user_cancel / disconnect / server_shutdown / parent_cancel；
                // 旧前端仍可只读 message 与 cancelled 事件名。
                reason = cancelReason,
                code = cancelReason,
            });
        }
        catch (Exception ex)
        {
            runStatus = "error";
            runError = ex.Message;
            bool modelError = ex.GetType().Name is "ModelHttpException" or "ModelConnectionException";
            logger.Warn("web", $"运行失败：{ex.Message}", ex);
            sink.EmitRaw("error", new
            {
                message = ex.Message,
                hint = modelError
                    ? "请检查模型服务是否启动、HARNESS_BASE_URL / HARNESS_MODEL 是否正确；" +
                      "Ollama 默认 http://localhost:11434/v1（ollama serve / ollama pull）；" +
                      "也可用 HARNESS_MODEL_PROVIDER=mock 离线体验。"
                    : null,
            });
        }
        finally
        {
            try
            {
                if (runStatus == "cancelled")
                {
                    cancelReason ??= entry.ResolveCancelReason(context.RequestAborted.IsCancellationRequested);
                    recorder.SetTerminationReason(cancelReason);

                    // 父运行取消/断流/关闭：传播到该会话派生的后台任务，避免孤儿运行继续写会话。
                    if (state.BackgroundAgents is { } background)
                    {
                        await background
                            .CancelByParentAsync(entry.Session.SessionId, RunTerminationReasons.ParentCancel)
                            .ConfigureAwait(false);
                    }

                    if (teamRuns is not null)
                    {
                        await teamRuns
                            .CancelByParentAsync(entry.Session.SessionId, RunTerminationReasons.ParentCancel, CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    state.Sessions.EnqueueEvent(
                        entry,
                        SessionEventSink.RunTerminated(recorder.Iterations, recorder.ToolCalls, cancelReason));
                }

                // 运行已终止：清掉本轮遗留的待回答反问，刷新/切换会话时不再弹出无效卡片。
                if (runStatus is "cancelled" or "failed" or "error")
                {
                    if (entry.Session.StateBag.GetValue<PendingElicitationState>(ElicitationBroker.PendingStateKey) is { } stale)
                    {
                        state.Elicitations.Drop(stale.Id);
                        entry.Session.StateBag.Remove(ElicitationBroker.PendingStateKey);
                    }
                }

                // 先落运行统计/工具元数据，再保存会话，保证刷新后统计与工具卡片可还原。
                ChatRunStore.Persist(entry.Session, recorder, runStatus, runError);
                await state.Sessions.SaveAsync(entry, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                sink.EmitRaw("warning", new { message = "会话保存失败：" + ex.Message });
            }

            if (fileTracker is not null)
            {
                entry.Session.Services.Remove(typeof(IFileChangeTracker));
            }

            sink.Complete();
            try
            {
                await writerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 客户端已断开。
            }
        }

        return Results.Empty;
    }
    finally
    {
        entry.ClearCancelReason();
        entry.EndRun();
        entry.Gate.Release();
    }
    }
});

// ---------------- 反问 / 澄清（Elicitation） ----------------

// 回答一个反问。有活等待者时唤醒本轮运行（SSE 继续）；否则把回答写入会话历史并返回 resume，
// 由前端用 /api/chat + resumeElicitationId 续跑（刷新、断流、进程重启后的恢复路径）。
app.MapPost("/api/sessions/{sessionId}/elicitations/{elicitationId}", async (
    string sessionId,
    string elicitationId,
    ElicitationAnswerRequest request,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId) ||
        string.IsNullOrWhiteSpace(elicitationId) ||
        elicitationId.Length > 128)
    {
        return Results.BadRequest(new { error = "非法的会话或问题 ID。" });
    }

    if (!state.Config.Elicitation.Enabled)
    {
        return Results.BadRequest(new { error = "反问机制已关闭（elicitation.enabled=false）。" });
    }

    string answerText = (request.Answer ?? string.Empty).Trim();
    IReadOnlyList<string> selected = ElicitationValidation.NormalizeSelected(request.Selected);
    var answer = new ElicitationAnswer(elicitationId, answerText, selected)
    {
        OtherSelected = request.OtherSelected,
        OtherText = (request.OtherText ?? string.Empty).Trim(),
        Answers = request.Answers?
            .Select(item => new ElicitationAnswerItem(
                (item.QuestionId ?? string.Empty).Trim(),
                (item.Answer ?? string.Empty).Trim(),
                ElicitationValidation.NormalizeSelected(item.Selected),
                item.OtherSelected,
                (item.OtherText ?? string.Empty).Trim()))
            .ToList(),
    };

    if (state.Elicitations.TryGetPending(elicitationId, out PendingElicitation? pending) && pending is not null)
    {
        if (!string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal))
        {
            return Results.Conflict(new { error = "该问题不属于当前会话。" });
        }

        if (!CanModifyOwner(context, pending.OwnerUserId))
        {
            return Results.Json(new { error = "无权回答其他用户会话的问题。" }, statusCode: 403);
        }

        // 唤醒运行前先按问题自带的约束校验，避免前端校验被绕过。
        if (!request.Dismissed)
        {
            string? invalid = ElicitationValidation.Validate(pending.Ticket.Request, answer);
            if (invalid is not null)
            {
                return Results.BadRequest(new { error = invalid });
            }
        }

        bool resolved = request.Dismissed
            ? state.Elicitations.TryDismiss(elicitationId)
            : state.Elicitations.TryAnswer(elicitationId, answer);
        if (resolved)
        {
            return Results.Ok(new { accepted = true, live = true, dismissed = request.Dismissed, resume = false });
        }
    }

    // 无活等待者：从会话状态判断问题是否仍然有效。
    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权访问其他用户的会话。" }, statusCode: 403);
    }

    // 同一会话的重复提交在这里串行化：只有第一份能消费 pending 并续跑，后续请求拿到 409。
    await entry.StateGate.WaitAsync(cancellationToken);
    try
    {
        PendingElicitationState? stored = ReadPendingElicitation(entry);
        if (stored is null || !string.Equals(stored.Id, elicitationId, StringComparison.Ordinal))
        {
            return Results.Conflict(new { error = "该问题已回答、已跳过或已超时。" });
        }

        if (!request.Dismissed)
        {
            string? invalid = ElicitationValidation.Validate(stored.ToRequest(), answer);
            if (invalid is not null)
            {
                return Results.BadRequest(new { error = invalid });
            }
        }

        entry.Session.StateBag.Remove(ElicitationBroker.PendingStateKey);
        if (!request.Dismissed)
        {
            // 问题已在历史中（前置路径）或工具调用参数中（ask_user 路径），这里只追加回答。
            // 选中项 / 其他内容 / 自由补充由服务端统一组合，前端不需要自己拼接文本。
            ElicitationRequest resolvedRequest = stored.ToRequest();
            string composed = ElicitationValidation.ComposeAnswerText(resolvedRequest, answer);
            int answerAnchor = entry.Session.ChatHistory.Count;
            ElicitationBroker.AppendLog(entry.Session, new ElicitationLogEntry(
                stored.Id,
                stored.Source,
                "answered",
                DateTimeOffset.UtcNow,
                stored.Title,
                resolvedRequest.EffectiveQuestions(),
                ElicitationValidation.ResolveItems(resolvedRequest, answer),
                composed)
            {
                Anchor = answerAnchor,
            });

            // 工具路径断流时，历史末尾是带 tool_calls 的助手消息；直接追加用户消息会违反
            // 「tool_calls 后必须紧跟 tool 消息」的协议约束，真实模型会直接拒绝。这里把回答补成工具结果。
            IReadOnlyList<FunctionCallContent> dangling = string.Equals(
                    stored.Source, "tool", StringComparison.Ordinal)
                ? FindDanglingToolCalls(entry.Session)
                : [];
            if (dangling.Count > 0)
            {
                foreach (FunctionCallContent call in dangling)
                {
                    var toolMessage = new ChatMessage(ChatRole.Tool);
                    toolMessage.Contents.Add(new FunctionResultContent(
                        call.CallId, call.Name, $"用户回答：{composed}"));
                    entry.Session.ChatHistory.Add(toolMessage);
                }
            }
            else
            {
                entry.Session.ChatHistory.Add(ChatMessage.User(composed));
            }

            entry.Session.StateBag.SetValue(
                ElicitationBroker.ResumeStateKey,
                new ElicitationResumeState(elicitationId, composed, DateTimeOffset.UtcNow));
        }
        else
        {
            ElicitationBroker.AppendLog(entry.Session, new ElicitationLogEntry(
                stored.Id,
                stored.Source,
                "dismissed",
                DateTimeOffset.UtcNow,
                stored.Title,
                stored.ToRequest().EffectiveQuestions(),
                [],
                string.Empty));
        }

        await state.Sessions.SaveAsync(entry, cancellationToken);
        return Results.Ok(new
        {
            accepted = true,
            live = false,
            dismissed = request.Dismissed,
            resume = !request.Dismissed,
            sessionId,
        });
    }
    finally
    {
        entry.StateGate.Release();
    }
});

// 跳过问题：清除待回答记录，结束本轮提问；不写入历史、不续跑。
app.MapPost("/api/sessions/{sessionId}/elicitations/{elicitationId}/dismiss", async (
    string sessionId,
    string elicitationId,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!SessionManager.IsValidId(sessionId))
    {
        return Results.BadRequest(new { error = "非法的会话 ID。" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifySession(context, entry))
    {
        return Results.Json(new { error = "无权跳过其他用户会话的问题。" }, statusCode: 403);
    }

    if (state.Elicitations.TryGetPending(elicitationId, out PendingElicitation? pending) && pending is not null)
    {
        if (!string.Equals(pending.SessionId, sessionId, StringComparison.Ordinal))
        {
            return Results.Conflict(new { error = "该问题不属于当前会话。" });
        }

        if (!CanModifyOwner(context, pending.OwnerUserId))
        {
            return Results.Json(new { error = "无权跳过其他用户会话的问题。" }, statusCode: 403);
        }

        if (state.Elicitations.TryDismiss(elicitationId))
        {
            return Results.Ok(new { dismissed = true, live = true });
        }
    }

    PendingElicitationState? stored;
    await entry.StateGate.WaitAsync(cancellationToken);
    try
    {
        stored = ReadPendingElicitation(entry);
        if (stored is null || !string.Equals(stored.Id, elicitationId, StringComparison.Ordinal))
        {
            return Results.Conflict(new { error = "该问题已回答、已跳过或已超时。" });
        }

        entry.Session.StateBag.Remove(ElicitationBroker.PendingStateKey);
        ElicitationBroker.AppendLog(entry.Session, new ElicitationLogEntry(
            stored.Id,
            stored.Source,
            "dismissed",
            DateTimeOffset.UtcNow,
            stored.Title,
            stored.ToRequest().EffectiveQuestions(),
            [],
            string.Empty));
        await state.Sessions.SaveAsync(entry, cancellationToken);
    }
    finally
    {
        entry.StateGate.Release();
    }

    return Results.Ok(new { dismissed = true, live = false });
});

app.MapGet("/api/approvals", (HttpContext context) => Results.Ok(state.Approvals
    .ListPending()
    .Where(p => CanAccessOwner(context, p.OwnerUserId))
    .Select(p => new PendingApprovalDto(
        p.CallId,
        p.ToolName,
        p.Category,
        p.ArgumentsJson,
        p.SessionId,
        p.CreatedAt))));

app.MapPost("/api/approvals/{callId}", async (string callId, ApprovalDecisionRequest request, HttpContext context) =>
{
    if (string.IsNullOrWhiteSpace(callId) || callId.Length > 128)
    {
        return Results.BadRequest(new { error = "非法的审批 ID。" });
    }

    state.Approvals.TryGetPending(callId, out PendingApproval? pending);
    if (pending is not null && !CanModifyOwner(context, pending.OwnerUserId))
    {
        return Results.Json(new { error = "无权处理其他用户会话的审批。" }, statusCode: 403);
    }

    string requestedScope = (request.Scope ?? "once").Trim().ToLowerInvariant();
    string effectiveScope = requestedScope switch
    {
        "session" or "always" => ApprovalScopes.Session,
        "agent" => ApprovalScopes.Agent,
        "global" => ApprovalScopes.Global,
        _ => "once",
    };
    if (effectiveScope == ApprovalScopes.Global && !HasPermission(context, "approval.rules"))
    {
        return Results.Json(new { error = "全局审批规则需要 approval.rules 权限。" }, statusCode: 403);
    }
    if (effectiveScope is ApprovalScopes.Session or ApprovalScopes.Agent &&
        pending is not null &&
        string.IsNullOrWhiteSpace(effectiveScope == ApprovalScopes.Session ? pending.SessionId : pending.AgentId))
    {
        return Results.BadRequest(new { error = "当前审批缺少会话或智能体标识，无法记住作用域规则。" });
    }

    // 先落作用域规则再唤醒等待槽：同一轮后续工具调用立即命中规则，不会因写入竞态再弹一次卡片。
    bool remember = effectiveScope != "once";
    long ruleId = 0;
    if (remember && pending is not null)
    {
        string? scopeId = effectiveScope switch
        {
            ApprovalScopes.Session => pending.SessionId,
            ApprovalScopes.Agent => pending.AgentId,
            _ => null,
        };
        AuthActor actor = ActorFor(context);
        ruleId = await state.RememberRuleAsync(
            pending.ToolName,
            request.Approved,
            effectiveScope,
            scopeId,
            TimeSpan.FromHours(24),
            actor.Name).ConfigureAwait(false);
        await auth.RecordAuditAsync(
            "approval",
            "rule.create",
            actor,
            "approval_rule",
            ruleId.ToString(),
            $"tool={pending.ToolName}; allow={request.Approved}; scope={effectiveScope}; scopeId={scopeId}").ConfigureAwait(false);
    }

    bool accepted = state.Approvals.Decide(callId, request.Approved);

    return Results.Ok(new
    {
        accepted,
        callId,
        approved = request.Approved,
        remembered = remember && pending is not null,
        scope = effectiveScope,
        ruleId,
    });
});

app.MapPost("/api/approval-mode", async (
    ApprovalModeRequest request,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (!ApprovalBroker.TryParseModeName(request.Mode, out ApprovalMode mode))
    {
        return Results.BadRequest(new { error = "未知审批模式，可选：readonly / all / deny。" });
    }

    string? sessionId = string.IsNullOrWhiteSpace(request.SessionId) ? null : request.SessionId.Trim();
    if (sessionId is null)
    {
        state.Approvals.TrySetMode(request.Mode);
        return Results.Ok(new { mode = state.Approvals.ModeName, scope = "global" });
    }

    // 会话级覆盖：只影响该会话（含团队成员子会话），不再改动其他用户/其他团队。
    SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken).ConfigureAwait(false);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    if (!CanModifyOwner(context, entry.Session.StateBag.GetValue<string>("web_owner")))
    {
        return Results.Json(new { error = "无权修改其他用户会话的审批模式。" }, statusCode: 403);
    }

    entry.Session.StateBag.SetValue(ApprovalBroker.SessionModeStateKey, ApprovalBroker.ToName(mode));
    await state.Sessions.SaveAsync(entry, cancellationToken).ConfigureAwait(false);
    state.Approvals.ResolvePendingForSession(sessionId, mode == ApprovalMode.ApproveAll);
    return Results.Ok(new
    {
        mode = ApprovalBroker.ToName(mode),
        scope = "session",
        sessionId,
    });
});

app.MapGet("/api/approval-mode", async (string? sessionId, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(sessionId))
    {
        return Results.Ok(new { mode = state.Approvals.ModeName, scope = "global" });
    }

    SessionEntry? entry = await state.Sessions.FindAsync(sessionId.Trim(), cancellationToken).ConfigureAwait(false);
    if (entry is null)
    {
        return Results.NotFound(new { error = "会话不存在。" });
    }

    return Results.Ok(new
    {
        mode = ApprovalBroker.ToName(state.Approvals.ResolveMode(entry.Session)),
        scope = "session",
        sessionId = entry.Session.SessionId,
        overridden = !string.IsNullOrWhiteSpace(entry.Session.StateBag.GetValue<string>(ApprovalBroker.SessionModeStateKey)),
    });
});

// 自己的审批规则：普通用户查看/撤销自己触发的 session/agent 规则；global 仍需 approval.rules。
app.MapGet("/api/approval-rules/mine", (HttpContext context) =>
{
    AuthActor actor = ActorFor(context);
    List<ApprovalRuleDto> rules = state.Approvals.Rules.Rules
        .Where(rule => !string.IsNullOrWhiteSpace(rule.CreatedBy) &&
                       string.Equals(rule.CreatedBy, actor.Name, StringComparison.OrdinalIgnoreCase))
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
    return Results.Ok(new { rules, count = rules.Count });
});

app.MapDelete("/api/approval-rules/mine/{id:long}", async (long id, HttpContext context) =>
{
    if (state.RuleRepository is null)
    {
        return Results.BadRequest(new { error = "数据库未启用，无法自助撤销规则。" });
    }

    ApprovalRuleEntity? entity = await state.RuleRepository.GetByIdAsync(id).ConfigureAwait(false);
    if (entity is null)
    {
        return Results.NotFound(new { error = "审批规则不存在。" });
    }

    string scope = ApprovalScopes.Normalize(entity.ScopeKind);
    AuthActor actor = ActorFor(context);
    bool admin = HasPermission(context, "approval.rules");
    if (!admin &&
        (scope == ApprovalScopes.Global ||
         !string.Equals(entity.CreatedBy, actor.Name, StringComparison.OrdinalIgnoreCase)))
    {
        return Results.Json(
            new { error = "只能撤销自己创建的会话/档案规则；全局规则需要 approval.rules 权限。" },
            statusCode: 403);
    }

    bool removed = await state.RemoveRuleByIdAsync(id).ConfigureAwait(false);
    if (removed)
    {
        await auth.RecordAuditAsync(
            "approval",
            "rule.revoke.self",
            actor,
            "approval_rule",
            id.ToString(),
            $"scope={scope}; scopeId={entity.ScopeId}; tool={entity.ToolPattern}").ConfigureAwait(false);
    }

    return removed
        ? Results.Ok(new { removed = true, id })
        : Results.NotFound(new { error = "审批规则不存在。" });
});

app.MapGet("/api/approval-rules", (HttpContext context) =>
{
    // 规则列表包含 global/agent 作用域，属于审批管理能力，避免普通用户查看或推断他人放行范围。
    if (!HasPermission(context, "approval.rules"))
    {
        return Results.Json(new { error = "查看审批规则需要 approval.rules 权限。" }, statusCode: 403);
    }

    return Results.Ok(new
{
    rules = state.Approvals.Rules.Rules.Select(rule => new ApprovalRuleDto(
        rule.ToolPattern,
        rule.Category,
        rule.DecisionName,
        rule.EffectiveScope,
        rule.ScopeId,
        rule.ExpiresAt,
        rule.CreatedBy,
        rule.Id)).ToList(),
    persisted = state.Config.Approval.PersistRules,
    storage = state.RuleRepository is null ? "file" : "database",
    path = state.RuleRepository is null && state.Config.Approval.PersistRules
        ? state.Config.Approval.RulesPath
        : null,
});
});

app.MapPost("/api/approval-rules", async (ApprovalRuleRequest request, HttpContext context) =>
{
    // 规则管理接口统一要求 approval.rules：否则调用方可以把放行规则写到任意会话/智能体上。
    // 运行期“本会话总是允许”走审批回执接口，只作用于当前 pending 的会话，不受此限制。
    if (!HasPermission(context, "approval.rules"))
    {
        return Results.Json(new { error = "管理审批规则需要 approval.rules 权限。" }, statusCode: 403);
    }

    string? tool = string.IsNullOrWhiteSpace(request.Tool) ? null : request.Tool.Trim();
    string? category = string.IsNullOrWhiteSpace(request.Category) ? null : request.Category.Trim();
    if (tool is null && category is null)
    {
        return Results.BadRequest(new { error = "tool 与 category 至少提供一个。" });
    }

    bool allow;
    switch (request.Decision?.Trim().ToLowerInvariant())
    {
        case "allow":
            allow = true;
            break;
        case "deny":
            allow = false;
            break;
        default:
            return Results.BadRequest(new { error = "decision 只能是 allow 或 deny。" });
    }

    string scope = ApprovalScopes.Normalize(request.Scope);
    string? scopeId = string.IsNullOrWhiteSpace(request.ScopeId) ? null : request.ScopeId.Trim();
    if (scope != ApprovalScopes.Global && string.IsNullOrWhiteSpace(scopeId))
    {
        return Results.BadRequest(new { error = "session/agent 作用域必须提供 scopeId。" });
    }

    DateTimeOffset expiresAt = request.ExpiresAt ?? DateTimeOffset.UtcNow.AddHours(24);
    DateTimeOffset maxExpiry = DateTimeOffset.UtcNow.AddDays(30);
    if (expiresAt > maxExpiry)
    {
        expiresAt = maxExpiry;
    }

    AuthActor actor = ActorFor(context);
    long id = await state.AddRuleAsync(tool, category, allow, scope, scopeId, expiresAt, actor.Name)
        .ConfigureAwait(false);
    await auth.RecordAuditAsync(
        "approval",
        "rule.create",
        actor,
        "approval_rule",
        id.ToString(),
        $"tool={tool}; category={category}; allow={allow}; scope={scope}; scopeId={scopeId}; expires={expiresAt:O}")
        .ConfigureAwait(false);
    return Results.Ok(new { added = true, id, scope, expiresAt, storage = state.RuleRepository is null ? "file" : "database" });
});

app.MapDelete("/api/approval-rules", async (long? id, string? tool, string? category, string? decision, HttpContext context) =>
{
    if (!HasPermission(context, "approval.rules"))
    {
        return Results.Json(new { error = "撤销审批规则需要 approval.rules 权限。" }, statusCode: 403);
    }

    bool removed;
    if (id is > 0)
    {
        removed = await state.RemoveRuleByIdAsync(id.Value).ConfigureAwait(false);
    }
    else
    {
        removed = await state.RemoveRuleAsync(tool, category, decision).ConfigureAwait(false);
    }

    if (removed)
    {
        await auth.RecordAuditAsync(
            "approval",
            "rule.revoke",
            ActorFor(context),
            "approval_rule",
            id?.ToString() ?? tool ?? category,
            $"tool={tool}; category={category}; decision={decision}").ConfigureAwait(false);
    }

    return removed ? Results.Ok(new { removed }) : Results.NotFound(new { error = "未找到匹配规则。" });
});

// 后台智能体：查询 / 回读 / 取消。任务按所属会话做数据范围隔离。
app.MapGet("/api/background-tasks", async (HttpContext context, string? session, CancellationToken cancellationToken) =>
{
    if (state.BackgroundAgents is null)
    {
        return Results.Ok(new { enabled = false, tasks = Array.Empty<object>() });
    }

    IReadOnlyList<BackgroundTaskInfo> tasks = await VisibleBackgroundTasksAsync(context, state, session, cancellationToken)
        .ConfigureAwait(false);
    return Results.Ok(new
    {
        enabled = true,
        maxConcurrent = state.Config.BackgroundAgents.MaxConcurrent,
        timeoutSeconds = state.Config.BackgroundAgents.TimeoutSeconds,
        tasks,
    });
});

app.MapGet("/api/background-tasks/{taskId}", async (string taskId, HttpContext context, CancellationToken cancellationToken) =>
{
    if (state.BackgroundAgents is null)
    {
        return Results.NotFound(new { error = "后台智能体未启用。" });
    }

    BackgroundTaskInfo? task = state.BackgroundAgents.Get(taskId);
    if (task is null)
    {
        return Results.NotFound(new { error = "后台任务不存在。" });
    }

    bool allowed = await CanAccessBackgroundTaskAsync(context, state, task, cancellationToken).ConfigureAwait(false);
    return allowed
        ? Results.Ok(task)
        : Results.Json(new { error = "无权访问其他用户的后台任务。" }, statusCode: 403);
});

app.MapPost("/api/background-tasks/{taskId}/cancel", async (string taskId, HttpContext context, CancellationToken cancellationToken) =>
{
    if (state.BackgroundAgents is null)
    {
        return Results.NotFound(new { error = "后台智能体未启用。" });
    }

    BackgroundTaskInfo? task = state.BackgroundAgents.Get(taskId);
    if (task is null)
    {
        return Results.NotFound(new { error = "后台任务不存在。" });
    }

    bool allowed = await CanAccessBackgroundTaskAsync(context, state, task, cancellationToken).ConfigureAwait(false);
    if (!allowed)
    {
        return Results.Json(new { error = "无权操作其他用户的后台任务。" }, statusCode: 403);
    }

    BackgroundTaskInfo? cancelled = await state.BackgroundAgents.CancelAsync(taskId).ConfigureAwait(false);
    return Results.Ok(new { cancelled = cancelled is not null, task = cancelled });
});

// 显式重试：仅终态任务可重试；重复点击/运行中返回 409，任务由任意实例的调度器原子认领。
app.MapPost("/api/background-tasks/{taskId}/retry", async (
    string taskId,
    HttpContext context,
    CancellationToken cancellationToken) =>
{
    if (state.BackgroundAgents is null)
    {
        return Results.NotFound(new { error = "后台智能体未启用。" });
    }

    BackgroundTaskInfo? task = await state.BackgroundAgents
        .GetAsync(taskId, cancellationToken).ConfigureAwait(false);
    if (task is null)
    {
        return Results.NotFound(new { error = "后台任务不存在。" });
    }

    bool allowed = await CanAccessBackgroundTaskAsync(context, state, task, cancellationToken).ConfigureAwait(false);
    if (!allowed)
    {
        return Results.Json(new { error = "无权操作其他用户的后台任务。" }, statusCode: 403);
    }

    BackgroundRequeueOutcome outcome = await state.BackgroundAgents
        .RetryAsync(taskId, cancellationToken).ConfigureAwait(false);
    if (!outcome.Requeued)
    {
        if (!outcome.Found)
        {
            return Results.NotFound(new { error = "后台任务不存在。" });
        }

        return Results.Conflict(new
        {
            error = outcome.Status is "queued" or "running"
                ? "任务正在排队或运行中，无需重复重试。"
                : $"当前状态不可重试：{outcome.Status}（仅 interrupted/failed/timedout/cancelled 可重试）。",
            code = "background_task_not_retryable",
            status = outcome.Status,
        });
    }

    await auth.RecordAuditAsync(
        "background",
        "task.retry",
        ActorFor(context),
        "background_task",
        taskId,
        $"ownerSession={task.OwnerSessionId}; agent={task.AgentId}").ConfigureAwait(false);
    return Results.Ok(new
    {
        retried = true,
        task = state.BackgroundAgents.Get(taskId),
        message = "任务已重新入队，将由任意可用实例认领执行。",
    });
});

app.MapGet("/api/skills/{name}", async (string name, string? agent, CancellationToken cancellationToken) =>
{
    AgentSkill? skill = await state.FindSkillEntityAsync(name, agent, cancellationToken).ConfigureAwait(false);
    return skill is null
        ? Results.NotFound(new { error = "技能不存在。" })
        : Results.Ok(new SkillDetailDto(
            skill.Name,
            skill.Description,
            state.RelativePath(skill.DirectoryPath),
            skill.Body,
            skill.Resources.ToList(),
            skill.Scripts.ToList(),
            skill.SourceType));
});

// 技能文件浏览：文件树 + 单文件内容预览。路径严格限制在技能目录内。
app.MapGet("/api/skills/{name}/tree", async (string name, string? agent, CancellationToken cancellationToken) =>
{
    AgentSkill? skill = await state.FindSkillEntityAsync(name, agent, cancellationToken).ConfigureAwait(false);
    if (skill is null)
    {
        return Results.NotFound(new { error = $"技能 '{name}' 不存在或当前智能体不可用。" });
    }

    try
    {
        return Results.Ok(SkillBrowser.BuildTree(skill));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.BadRequest(new { error = $"读取技能目录失败：{ex.Message}" });
    }
});

app.MapGet("/api/skills/{name}/file", async (string name, string? agent, string? path, CancellationToken cancellationToken) =>
{
    AgentSkill? skill = await state.FindSkillEntityAsync(name, agent, cancellationToken).ConfigureAwait(false);
    if (skill is null)
    {
        return Results.NotFound(new { error = $"技能 '{name}' 不存在或当前智能体不可用。" });
    }

    if (string.IsNullOrWhiteSpace(path))
    {
        return Results.BadRequest(new { error = "缺少 path 参数。" });
    }

    try
    {
        return Results.Ok(await SkillBrowser.ReadFileAsync(skill, path, cancellationToken: cancellationToken).ConfigureAwait(false));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (FileNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
    {
        return Results.BadRequest(new { error = $"读取文件失败：{ex.Message}" });
    }
});

app.MapPost("/api/mcp/{server}/call", async (string server, McpCallRequest request, string? agent, CancellationToken cancellationToken) =>
{
    if (!state.Config.Web.EnableMcpDebugApi)
    {
        return Results.NotFound(new { error = "MCP 调试接口已关闭（web.enableMcpDebugApi=false）。" });
    }

    if (string.IsNullOrWhiteSpace(request.Tool))
    {
        return Results.BadRequest(new { error = "缺少工具名。" });
    }

    (bool success, string text) = await state.CallMcpAsync(agent, server, request.Tool, request.Arguments, cancellationToken);
    return Results.Ok(new { ok = success, text });
});

app.MapPost("/api/mcp/{server}/resource", async (string server, McpResourceRequest request, string? agent, CancellationToken cancellationToken) =>
{
    if (!state.Config.Web.EnableMcpDebugApi)
    {
        return Results.NotFound(new { error = "MCP 调试接口已关闭（web.enableMcpDebugApi=false）。" });
    }

    if (string.IsNullOrWhiteSpace(request.Uri))
    {
        return Results.BadRequest(new { error = "缺少资源 URI。" });
    }

    (bool success, string text) = await state.ReadMcpResourceAsync(agent, server, request.Uri, cancellationToken);
    return Results.Ok(new { ok = success, text });
});

// SPA 回退：只对非 API 路由返回前端入口；API 未命中时保持 JSON 404。
app.MapFallback((HttpContext context) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        return Results.NotFound(new { error = "接口不存在。" });
    }

    string webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
    string indexPath = Path.Combine(webRoot, "index.html");
    return File.Exists(indexPath)
        ? Results.File(indexPath, "text/html; charset=utf-8")
        : Results.NotFound("前端尚未构建。请在 frontend 目录执行 npm install && npm run build。");
});

app.MapPost("/api/mcp/{server}/prompt", async (string server, McpPromptRequest request, string? agent, CancellationToken cancellationToken) =>
{
    if (!state.Config.Web.EnableMcpDebugApi)
    {
        return Results.NotFound(new { error = "MCP 调试接口已关闭（web.enableMcpDebugApi=false）。" });
    }

    if (string.IsNullOrWhiteSpace(request.Name))
    {
        return Results.BadRequest(new { error = "缺少提示词名称。" });
    }

    (bool success, string text) = await state.GetMcpPromptAsync(agent, server, request.Name, request.Arguments, cancellationToken);
    return Results.Ok(new { ok = success, text });
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    long elapsedMs = (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;
    Interlocked.Exchange(ref startupMs, elapsedMs);
    logger.Info("web", $"启动完成：{elapsedMs} ms（数据库 {(database is null ? "未启用" : database.Provider)}）。");
    string host = config.Web.Host is "0.0.0.0" or "::" ? "localhost" : config.Web.Host;
    Console.WriteLine();
    Console.WriteLine("  Agent Harness · Web");
    Console.WriteLine($"  模型    : {state.DisplayModel}");
    Console.WriteLine($"  档案    : {string.Join(", ", state.Entries.Select(e => e.Profile.Id))}");
    Console.WriteLine($"  工具    : {state.Runtime.Tools.Count}   技能: {state.Runtime.Skills.Count}   MCP: {state.Runtime.McpToolsets.Count}");
    Console.WriteLine($"  数据库  : {(database is null ? "未启用（文件存储）" : $"{database.Provider} · {database.ConnectionDisplay}")}");
    Console.WriteLine($"  审批    : {state.Approvals.ModeName}（超时 {config.Web.ApprovalTimeoutSeconds}s，规则 {state.Approvals.Rules.Rules.Count} 条）");
    Console.WriteLine($"  鉴权    : {(auth.Enabled ? "登录 + RBAC" : "未启用（数据库关闭）")}{(string.IsNullOrWhiteSpace(webToken) ? "" : " · 自动化令牌已启用")}");
    Console.WriteLine($"  日志    : {(logCenter.Enabled ? $"{logCenter.MinimumLevel} · 保留 {config.Logs.RetentionDays} 天 · 队列 {config.Logs.QueueCapacity}" : "未落库（数据库关闭）")}");
    Console.WriteLine($"  地址    : http://{host}:{config.Web.Port}/   启动: {elapsedMs} ms");
    Console.WriteLine();
});

try
{
    using var configWatchCts = new CancellationTokenSource();
    app.Lifetime.ApplicationStopping.Register(() => configWatchCts.Cancel());
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        _ = WatchExternalConfigAsync(state, database, logger, configWatchCts.Token);
        _ = RunRetentionLoopAsync(state, logger, configWatchCts.Token);
    });

    await app.RunAsync();
}
catch (IOException ex)
{
    Console.Error.WriteLine($"启动失败（端口 {config.Web.Port} 可能被占用）：{ex.Message}");
    return 1;
}
finally
{
    // 先 drain 日志队列，再释放数据库，避免停机丢失已接受的日志。
    await logCenter.DisposeAsync();
    await state.DisposeAsync();
}

return 0;

static List<CommandDefinition> MapCommands(CommandsSettings settings)
    => settings.Items
        .Where(item => item.Enabled && !string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.Template))
        .Select(item => new CommandDefinition
        {
            Name = item.Name.Trim().TrimStart('/'),
            Description = item.Description,
            Template = item.Template,
            Enabled = true,
            AllowArguments = item.AllowArguments,
        })
        .ToList();

static SessionDetailDto BuildSessionDetail(SessionEntry entry, FileRollbackDto? rollback = null)
{
    return new SessionDetailDto(
        entry.Session.SessionId,
        TimelineBuilder.DeriveTitle(entry.Session),
        entry.Session.CreatedAt,
        entry.Session.UpdatedAt,
        entry.Session.ChatHistory.Count,
        entry.Session.EstimateTokenCount(),
        TimelineBuilder.Build(
            entry.Session,
            ChatRunStore.GetRuns(entry.Session),
            ChatRunStore.GetToolMeta(entry.Session),
            entry.Session.StateBag.GetValue<List<ElicitationLogEntry>>(ElicitationBroker.LogStateKey)),
        rollback,
        ReadPendingElicitation(entry),
        ReadBranches(entry.Session));
}

/// <summary>读取会话分支目录（元数据随会话持久化，正文在 ah_session_branches）。</summary>
static IReadOnlyList<SessionBranchDto> ReadBranches(AgentSession session)
    => session.StateBag.GetValue<List<SessionBranchDto>>(BranchStateKey) ?? [];

/// <summary>
/// 把当前完整会话保存为分支快照，并在会话状态袋里登记目录。最多保留 20 个，
/// 超出时删除最旧的分支正文；同一会话切换/编辑多次仍可来回切换。
/// </summary>
static async Task SnapshotBranchAsync(
    SessionBranchRepository? repository,
    SessionEntry entry,
    string label,
    int anchor,
    CancellationToken cancellationToken)
{
    if (repository is null || entry.Session.ChatHistory.Count == 0)
    {
        return;
    }

    List<SessionBranchDto> catalog = ReadBranches(entry.Session).ToList();
    string id = "br-" + Guid.NewGuid().ToString("N")[..8];
    SessionBranchDto info = new(id, label, anchor, entry.Session.ChatHistory.Count, DateTimeOffset.UtcNow);
    string payload = AgentSessionSerializer.Serialize(entry.Session).GetRawText();
    await repository.SaveAsync(
        entry.Session.SessionId,
        new SessionBranchInfo(info.Id, info.Label, info.Anchor, info.MessageCount, info.CreatedAt),
        payload,
        cancellationToken).ConfigureAwait(false);

    catalog.Add(info);
    while (catalog.Count > 20)
    {
        SessionBranchDto oldest = catalog[0];
        catalog.RemoveAt(0);
        await repository.DeleteAsync(entry.Session.SessionId, oldest.Id, cancellationToken).ConfigureAwait(false);
    }

    entry.Session.StateBag.SetValue(BranchStateKey, catalog);
}

/// <summary>
/// 找出历史中最后一个助手消息里尚未拿到结果的工具调用。
/// 工具路径反问在断流后需要把回答补成这些调用的结果，否则历史是
/// 「assistant(tool_calls) → user」，OpenAI 兼容服务会直接拒绝。
/// </summary>
static IReadOnlyList<FunctionCallContent> FindDanglingToolCalls(AgentSession session)
{
    var answered = new HashSet<string>(StringComparer.Ordinal);
    foreach (ChatMessage message in session.ChatHistory)
    {
        foreach (FunctionResultContent result in message.FunctionResults)
        {
            answered.Add(result.CallId);
        }
    }

    for (int index = session.ChatHistory.Count - 1; index >= 0; index--)
    {
        ChatMessage message = session.ChatHistory[index];
        if (message.Role != ChatRole.Assistant)
        {
            continue;
        }

        return message.FunctionCalls.Where(call => !answered.Contains(call.CallId)).ToList();
    }

    return [];
}

/// <summary>
/// 读取会话中的待回答记录；超过问题自身超时时间的陈旧记录就地清除。
/// 断流遗留的卡片不应该在刷新后“复活”，否则用户会回答一个后端早已放弃的问题。
/// </summary>
static PendingElicitationState? ReadPendingElicitation(SessionEntry entry)
{
    PendingElicitationState? pending = entry.Session.StateBag.GetValue<PendingElicitationState>(
        ElicitationBroker.PendingStateKey);
    if (pending is null)
    {
        return null;
    }

    TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(pending.TimeoutSeconds, 5, 3600));
    if (DateTimeOffset.UtcNow - pending.CreatedAt <= timeout)
    {
        return pending;
    }

    entry.Session.StateBag.Remove(ElicitationBroker.PendingStateKey);
    return null;
}

/// <summary>
/// 消息级重放裁剪历史后，丢弃挂在被删除区间之后的问答审计记录，
/// 否则旧的「已回答」气泡会在新历史末尾回插，看起来像本轮回答。
/// </summary>
static void TrimElicitationLog(SessionEntry entry, int historyCount)
{
    List<ElicitationLogEntry>? log = entry.Session.StateBag
        .GetValue<List<ElicitationLogEntry>>(ElicitationBroker.LogStateKey);
    if (log is null)
    {
        return;
    }

    if (log.RemoveAll(item => item.Anchor > historyCount) > 0)
    {
        entry.Session.StateBag.SetValue(ElicitationBroker.LogStateKey, log);
    }
}

/// <summary>
/// 普通消息开头即作废遗留的待回答问题：卡片随会话详情消失，旧 elicitationId 回答返回 409。
/// 返回是否确实清除了记录（调用方据此决定是否落盘）。
/// </summary>
static bool SupersedePendingElicitation(SessionEntry entry)
{
    PendingElicitationState? pending = ReadPendingElicitation(entry);
    if (pending is null)
    {
        return false;
    }

    entry.Session.StateBag.Remove(ElicitationBroker.PendingStateKey);
    ElicitationBroker.AppendLog(entry.Session, new ElicitationLogEntry(
        pending.Id,
        pending.Source,
        "dismissed",
        DateTimeOffset.UtcNow,
        pending.Title,
        pending.ToRequest().EffectiveQuestions(),
        [],
        "用户发送了新的普通消息，该问题已作废（回答必须携带 elicitationId）。"));
    return true;
}

// ---------------- 会话数据范围（all / self） ----------------

static bool SeesAllSessions(HttpContext context)
{
    AuthPrincipal? principal = context.GetPrincipal();
    return principal is null ||
           principal.IsAutomation ||
           string.Equals(principal.User.DataScope, "all", StringComparison.OrdinalIgnoreCase);
}

static bool HasPermission(HttpContext context, string permission)
{
    AuthPrincipal? principal = context.GetPrincipal();
    return principal is not null &&
           (principal.IsAutomation ||
            principal.User.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase));
}

static AuthActor ActorFor(HttpContext context)
{
    AuthPrincipal? principal = context.GetPrincipal();
    return principal is null
        ? AuthActor.Unknown
        : new AuthActor(principal.User.Id, principal.User.Username);
}

static bool CanAccessSession(HttpContext context, SessionEntry entry)
{
    if (SeesAllSessions(context))
    {
        return true;
    }

    AuthPrincipal? principal = context.GetPrincipal();
    string? owner = entry.Session.StateBag.GetValue<string>("web_owner");
    return principal is not null &&
           !string.IsNullOrEmpty(owner) &&
           string.Equals(owner, principal.User.Id, StringComparison.Ordinal);
}

/// <summary>
/// 会话写操作（重放/分支切换/改名/删除/取消/回答反问）的归属判断：
/// 数据权限 all 只代表“可读”，不授予修改他人会话；自动化令牌与未认领会话除外。
/// </summary>
static bool CanModifySession(HttpContext context, SessionEntry entry)
{
    AuthPrincipal? principal = context.GetPrincipal();
    if (principal is null || principal.IsAutomation)
    {
        return true;
    }

    string? owner = entry.Session.StateBag.GetValue<string>("web_owner");
    return string.IsNullOrEmpty(owner) ||
           string.Equals(owner, principal.User.Id, StringComparison.Ordinal);
}

/// <summary>已有归属的会话：认领/续跑属于写操作，必须按 owner 严格判定，读范围（dataScope=all）不授予写权限。</summary>
static bool CanClaimSession(HttpContext context, SessionEntry entry)
{
    string? owner = entry.Session.StateBag.GetValue<string>("web_owner");
    if (string.IsNullOrEmpty(owner))
    {
        return true;
    }

    return CanModifySession(context, entry);
}

/// <summary>写操作（回答反问、审批、跳过）按 owner 严格校验；读范围不放大写权限。</summary>
static bool CanModifyOwner(HttpContext context, string? owner)
{
    if (string.IsNullOrEmpty(owner))
    {
        return true;
    }

    AuthPrincipal? principal = context.GetPrincipal();
    if (principal is null || principal.IsAutomation)
    {
        return true;
    }

    return string.Equals(owner, principal.User.Id, StringComparison.Ordinal);
}

/// <summary>审批按所属会话的 owner 隔离；历史/自动化产生的无归属审批保持可见。</summary>
static bool CanAccessOwner(HttpContext context, string? owner)
{
    if (string.IsNullOrEmpty(owner) || SeesAllSessions(context))
    {
        return true;
    }

    AuthPrincipal? principal = context.GetPrincipal();
    return principal is not null && string.Equals(owner, principal.User.Id, StringComparison.Ordinal);
}

static ChatMessage BuildUserMessage(string text, IReadOnlyList<ImageContent> images)
{
    var message = new ChatMessage(ChatRole.User);
    if (!string.IsNullOrEmpty(text))
    {
        message.Contents.Add(new TextContent(text));
    }

    foreach (ImageContent image in images)
    {
        message.Contents.Add(image);
    }

    return message;
}

static void StampOwner(HttpContext context, SessionEntry entry)
{
    AuthPrincipal? principal = context.GetPrincipal();
    if (principal is null || principal.IsAutomation)
    {
        return;
    }

    if (string.IsNullOrEmpty(entry.Session.StateBag.GetValue<string>("web_owner")))
    {
        entry.Session.StateBag.SetValue("web_owner", principal.User.Id);
    }
}

// ---------------- 后台任务数据范围 ----------------

static async Task<IReadOnlyList<BackgroundTaskInfo>> VisibleBackgroundTasksAsync(
    HttpContext context,
    WebHostState state,
    string? sessionId,
    CancellationToken cancellationToken)
{
    BackgroundAgentManager? manager = state.BackgroundAgents;
    if (manager is null)
    {
        return [];
    }

    if (!string.IsNullOrWhiteSpace(sessionId))
    {
        SessionEntry? entry = await state.Sessions.FindAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return entry is not null && CanAccessSession(context, entry)
            ? manager.List(sessionId)
            : [];
    }

    IReadOnlyList<BackgroundTaskInfo> tasks = manager.List();
    if (SeesAllSessions(context))
    {
        return tasks;
    }

    AuthPrincipal? principal = context.GetPrincipal();
    if (principal is null)
    {
        return [];
    }

    IReadOnlyList<SessionListItemDto> sessions = await state.Sessions.ListAsync(cancellationToken).ConfigureAwait(false);
    var ownSessions = new HashSet<string>(
        sessions.Where(item => string.Equals(item.OwnerUserId, principal.User.Id, StringComparison.Ordinal))
            .Select(item => item.SessionId),
        StringComparer.Ordinal);
    return tasks
        .Where(task => task.OwnerSessionId is not null && ownSessions.Contains(task.OwnerSessionId))
        .ToList();
}

static async Task<bool> CanAccessBackgroundTaskAsync(
    HttpContext context,
    WebHostState state,
    BackgroundTaskInfo task,
    CancellationToken cancellationToken)
{
    if (SeesAllSessions(context))
    {
        return true;
    }

    if (string.IsNullOrWhiteSpace(task.OwnerSessionId))
    {
        return false;
    }

    SessionEntry? entry = await state.Sessions.FindAsync(task.OwnerSessionId, cancellationToken).ConfigureAwait(false);
    return entry is not null && CanAccessSession(context, entry);
}

/// <summary>
/// 多实例配置轮询：数据库中的配置版本变化（其他实例保存过配置）且本实例没有运行中会话时，
/// 重新加载并应用配置；失败保留旧运行时，同一版本 30 秒内不重复尝试，避免日志刷屏。
/// </summary>
/// <summary>
/// 保留清理调度：启动后延迟 30s 执行一次（可配），之后按 intervalHours 周期运行。
/// 跨实例由 retention 租约串行；intervalHours=0 时只保留手动入口。
/// </summary>
static async Task RunRetentionLoopAsync(
    WebHostState state,
    IHarnessLogger logger,
    CancellationToken cancellationToken)
{
    try
    {
        if (state.Config.Retention.RunOnStartup)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            await state.Retention.RunAsync(manual: false, cancellationToken).ConfigureAwait(false);
        }

        int hours = state.Config.Retention.IntervalHours;
        if (hours <= 0)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromHours(hours), cancellationToken).ConfigureAwait(false);
            await state.Retention.RunAsync(manual: false, cancellationToken).ConfigureAwait(false);
        }
    }
    catch (OperationCanceledException)
    {
        // 停机正常退出。
    }
    catch (Exception ex)
    {
        logger.Warn("retention", "保留清理调度异常：" + ex.Message);
    }
}

static async Task WatchExternalConfigAsync(    WebHostState state,
    HarnessDatabase? database,
    IHarnessLogger logger,
    CancellationToken cancellationToken)
{
    if (database is null)
    {
        return;
    }

    long failedVersion = -1;
    DateTimeOffset failedAt = DateTimeOffset.MinValue;
    while (!cancellationToken.IsCancellationRequested)
    {
        int seconds = state.Config.Web.ConfigWatchSeconds;
        if (seconds <= 0)
        {
            return;
        }

        try
        {
            int baseSeconds = Math.Clamp(seconds, 1, 300);
            // 抖动：避免多个实例在同一毫秒同时轮询/重载。
            int jitterMs = Random.Shared.Next(0, 1000);
            await Task.Delay(TimeSpan.FromSeconds(baseSeconds) + TimeSpan.FromMilliseconds(jitterMs), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        long databaseVersion = 0;
        try
        {
            // 本实例保存过但当时有运行中会话的配置：空闲后优先应用（不等其他实例版本变化）。
            if (await state.TryApplyPendingReloadAsync(cancellationToken).ConfigureAwait(false))
            {
                logger.Info("config", "挂起配置已自动应用（运行中会话已结束）。");
            }

            databaseVersion = await database.GetConfigVersionAsync().ConfigureAwait(false);
            if (databaseVersion <= state.ConfigVersion)
            {
                continue;
            }

            if (databaseVersion == failedVersion &&
                DateTimeOffset.UtcNow - failedAt < TimeSpan.FromSeconds(30))
            {
                continue;
            }

            IReadOnlyList<ConfigChangeEntity> changes = await database
                .GetConfigChangesAfterAsync(state.ConfigVersion)
                .ConfigureAwait(false);
            bool dictChanged = changes.Any(change => change.Kind == "dict");
            bool paramChanged = changes.Any(change => change.Kind == "param");
            HashSet<string> runtimeKinds = new(StringComparer.OrdinalIgnoreCase)
            {
                "agent", "model", "tool", "mcp", "skill", "approval", "runtime", "seed",
            };
            bool runtimeChanged = changes.Any(change => runtimeKinds.Contains(change.Kind));

            // 缓存类变更随时可失效，不影响运行中会话。
            if (dictChanged)
            {
                state.Dicts.Invalidate();
            }

            if (paramChanged)
            {
                state.Params.Invalidate();
            }

            if (!runtimeChanged)
            {
                state.MarkConfigVersion(databaseVersion);
                logger.Info("config", $"检测到其他实例的缓存类配置变更（v{databaseVersion}），已失效本地缓存。");
                continue;
            }

            // 有运行中的会话时推迟运行时重建，不打断正在执行的工具调用；版本不推进，下一轮重试。
            if (state.Sessions.AnyRunning || state.BackgroundAgents?.AnyRunning == true)
            {
                continue;
            }

            // 去抖：短时间内多次保存只重载一次，避免多实例重载风暴。
            await Task.Delay(TimeSpan.FromMilliseconds(800), cancellationToken).ConfigureAwait(false);
            databaseVersion = await database.GetConfigVersionAsync().ConfigureAwait(false);

            HarnessConfig fresh = await state.ConfigReload.LoadEffectiveAsync(cancellationToken).ConfigureAwait(false);
            await state.ApplyConfigAndReloadAsync(fresh, force: false, cancellationToken).ConfigureAwait(false);
            state.MarkConfigVersion(databaseVersion);
            HarnessMetrics.Count("config.external.reload");
            logger.Info("config", $"检测到其他实例的配置变更（v{databaseVersion}），已热重载。");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            failedVersion = databaseVersion;
            failedAt = DateTimeOffset.UtcNow;
            logger.Warn("config", $"外部配置热重载失败，保留当前运行时：{ex.Message}");
        }
    }
}

/// <summary>
/// 把启动时真实发生的运行时问题转成站内告警：
/// 1) 配置了需要密钥的模型但运行时回退到 Mock；
/// 2) MCP 服务器连接失败（由 HarnessAgentFactory 捕获后带出）。
/// 同类事件使用固定 DedupKey 合并，重复启动只更新时间与次数。
/// </summary>
static async Task RaiseStartupAlertsAsync(WebHostState state, NotificationService notifications)
{
    foreach (IGrouping<string, AgentRuntimeEntry> group in state.Entries
                 .Where(entry => entry.IsMockRuntime && !entry.Profile.Model.IsMock)
                 .GroupBy(entry => $"{entry.Profile.Model.Provider}/{entry.Profile.Model.Model}"))
    {
        string provider = group.First().Profile.Model.Provider;
        string model = group.First().Profile.Model.Model;
        await notifications.RaiseAlertAsync(new AlertDraft(
            "model",
            "warning",
            "模型已回退到离线 Mock",
            $"配置的模型 {provider}/{model} 缺少密钥或 Provider 不可用，运行时已回退到离线 Mock。" +
            "请检查 model.apiKeyEnv 与对应环境变量，或在模型配置中切换到可用模型。",
            "/config/models",
            $"model-fallback:{provider}/{model}")).ConfigureAwait(false);
    }

    foreach (IGrouping<string, RuntimeIssue> group in state.Entries
                 .SelectMany(entry => entry.RuntimeIssues)
                 .GroupBy(issue => issue.DedupKey, StringComparer.OrdinalIgnoreCase))
    {
        RuntimeIssue issue = group.First();
        string title = issue.Source.Equals("mcp", StringComparison.OrdinalIgnoreCase)
            ? "MCP 服务器连接失败"
            : "运行时告警";
        await notifications.RaiseAlertAsync(new AlertDraft(
            issue.Source,
            "warning",
            title,
            issue.Message,
            "/config/mcp",
            issue.DedupKey)).ConfigureAwait(false);
    }
}
