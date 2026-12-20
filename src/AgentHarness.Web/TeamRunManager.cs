using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Concurrency;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.MultiAgent;
using AgentHarness.Data;

namespace AgentHarness.Web;

/// <summary>
/// TeamRun 运行宿主：租约调度、暂停/恢复/取消、事件落库、SSE 广播与启动恢复。
/// 编排逻辑在 Core 的 <see cref="TeamOrchestrator"/>；这里只负责持久化与生命周期。
/// </summary>
public sealed class TeamRunManager : IAsyncDisposable
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);

    /// <summary>每个运行保留的检查点数量；轮内检查点会产生多条，需要上限。</summary>
    private const int CheckpointRetention = 24;
    private readonly WebHostState _state;
    private readonly TeamRepository _teams;
    private readonly TeamRunRepository _runs;
    private readonly TeamRuntimeFactory _runtimeFactory;
    private readonly IHarnessLogger _logger;
    private readonly string _instanceId;
    private readonly ConcurrentDictionary<string, ActiveRun> _active = new(StringComparer.Ordinal);
    private readonly KeyedSemaphoreGate _eventGates = new();
    private readonly ConcurrentDictionary<string, string> _runApprovalModes = new(StringComparer.Ordinal);
    private CancellationToken _stopping = CancellationToken.None;
    private Task? _reaper;
    private int _disposed;

    public TeamRunManager(WebHostState state, HarnessDatabase database, IHarnessLogger logger)
    {
        this._state = state;
        this._logger = logger;
        this._teams = new TeamRepository(database);
        this._runs = new TeamRunRepository(database);
        this._runtimeFactory = new TeamRuntimeFactory(state);
        this._instanceId = HealthEndpoints.InstanceId;
        this.Hub = new TeamRunHub();
    }

    public TeamRunHub Hub { get; }

    /// <summary>当前保留的事件闸门数量；运行结束后应回落，用于观测是否泄漏。</summary>
    public int EventGateCount => this._eventGates.Count;

    public TeamRepository Teams => this._teams;

    public TeamRunRepository Runs => this._runs;

    public ITeamCapabilityCatalog CapabilityCatalog => this._runtimeFactory.Catalog;

    /// <summary>启动恢复：回收过期租约，拉起 queued；已开始的子运行不会被重放。</summary>
    public async Task StartAsync(CancellationToken stoppingToken)
    {
        this._stopping = stoppingToken;
        try
        {
            TeamReclaimOutcome reclaimed = await this._runs.ReclaimExpiredAsync(DateTime.UtcNow).ConfigureAwait(false);
            TeamReclaimOutcome paused = await this._runs.ReclaimOrphanPausedAsync(DateTime.UtcNow).ConfigureAwait(false);
            if (reclaimed.Count + paused.Count > 0)
            {
                this._logger.Warn("team", $"启动恢复：{reclaimed.Interrupted.Count + paused.Interrupted.Count} 个运行标记 interrupted，{reclaimed.Requeued.Count + paused.Requeued.Count} 个从检查点重新排队。");
                await this.PublishInterruptedAsync(reclaimed.Interrupted, "运行所在实例离线，租约过期。").ConfigureAwait(false);
                await this.PublishInterruptedAsync(paused.Interrupted, "运行已暂停且所在实例离线。").ConfigureAwait(false);
                await this.PublishRecoveredAsync(reclaimed.Requeued.Concat(paused.Requeued).ToList()).ConfigureAwait(false);
            }

            IReadOnlyList<TeamRunEntity> queued = await this._runs.ListByStatusAsync("queued").ConfigureAwait(false);
            foreach (TeamRunEntity run in queued)
            {
                _ = Task.Run(() => this.DispatchAsync(run.Id), CancellationToken.None);
            }

            if (queued.Count > 0)
            {
                this._logger.Info("team", $"启动恢复：已重新调度 {queued.Count} 个 queued 团队运行。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("team", $"团队运行启动恢复失败：{ex.Message}");
        }

        this._reaper = Task.Run(() => this.ReaperLoopAsync(stoppingToken), CancellationToken.None);
    }

    /// <summary>
    /// 周期回收：重启发生在租约到期前时，启动瞬间的回收不会命中；
    /// 由后台循环在租约过期后补做回收，避免运行永久停留在 running。
    /// 多实例同时执行时以条件 UPDATE 保证只有一个实例生效。
    /// </summary>
    private async Task ReaperLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                TeamReclaimOutcome reclaimed = await this._runs.ReclaimExpiredAsync(DateTime.UtcNow).ConfigureAwait(false);
                TeamReclaimOutcome paused = await this._runs.ReclaimOrphanPausedAsync(DateTime.UtcNow).ConfigureAwait(false);
                if (reclaimed.Count + paused.Count > 0)
                {
                    this._logger.Warn("team", $"租约回收：{reclaimed.Interrupted.Count + paused.Interrupted.Count} 个运行标记 interrupted，{reclaimed.Requeued.Count + paused.Requeued.Count} 个从检查点重新排队。");
                    await this.PublishInterruptedAsync(reclaimed.Interrupted, "运行所在实例离线，租约过期。").ConfigureAwait(false);
                    await this.PublishInterruptedAsync(paused.Interrupted, "运行已暂停且所在实例离线。").ConfigureAwait(false);
                    IReadOnlyList<string> requeued = reclaimed.Requeued.Concat(paused.Requeued).ToList();
                    await this.PublishRecoveredAsync(requeued).ConfigureAwait(false);
                    foreach (string runId in requeued)
                    {
                        _ = Task.Run(() => this.DispatchAsync(runId), CancellationToken.None);
                    }
                }

                IReadOnlyList<TeamRunEntity> queued = await this._runs.ListByStatusAsync("queued").ConfigureAwait(false);
                foreach (TeamRunEntity run in queued)
                {
                    if (!this._active.ContainsKey(run.Id))
                    {
                        _ = Task.Run(() => this.DispatchAsync(run.Id), CancellationToken.None);
                    }
                }

                // 兜底回收：终态运行即便有迟到事件重新创建过闸门，也会在下一轮巡检中被清掉。
                await this.SweepEventGatesAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                this._logger.Warn("team", $"团队运行租约回收失败：{ex.Message}");
            }
        }
    }

    /// <summary>回收终态运行的残留事件闸门（租约回收循环每 10 秒调用一次）。</summary>
    private async Task SweepEventGatesAsync()
    {
        foreach (string runId in this._eventGates.SnapshotKeys())
        {
            if (this._active.ContainsKey(runId))
            {
                continue;
            }

            TeamRunEntity? run = await this._runs.GetAsync(runId, CancellationToken.None).ConfigureAwait(false);
            if (run is null || TeamContracts.IsTerminal(run.Status))
            {
                this._eventGates.Retire(runId);
            }
        }
    }

    /// <summary>创建并立即排队运行；返回 queued 实体。</summary>
    public async Task<TeamRunEntity> StartRunAsync(
        TeamDefinition team,
        string goal,
        string? inputJson,
        string? ownerSessionId,
        string? parentAgentId,
        string? userId,
        CancellationToken cancellationToken = default,
        string? approvalMode = null)
    {
        TeamValidationResult validation = TeamValidation.ValidateBeforeRun(team, 0);
        if (!validation.Ok)
        {
            throw new TeamValidationException(validation.Errors);
        }

        DateTime now = DateTime.UtcNow;
        string runId = $"tr-{now:yyyyMMddHHmmss}-{RandomSuffix()}";
        TeamBudgetSnapshot budget = TeamBudgetSnapshot.From(team);
        var entity = new TeamRunEntity
        {
            Id = runId,
            TeamId = team.Id,
            TeamName = team.Name,
            Strategy = TeamContracts.ToWire(team.Strategy),
            FailurePolicy = TeamContracts.ToWire(team.FailurePolicy),
            Status = "queued",
            Goal = goal,
            InputJson = inputJson,
            BudgetJson = JsonSerializer.Serialize(budget, TeamContracts.JsonOptions),
            OwnerUserId = userId,
            OwnerSessionId = ownerSessionId,
            ParentAgentId = parentAgentId,
            Depth = 0,
            CreatedBy = userId,
            ApprovalMode = approvalMode,
            CreatedAt = now,
            Version = 0,
            TeamSnapshotJson = TeamContracts.SerializeDefinition(team),
        };
        await this._runs.InsertAsync(entity, cancellationToken).ConfigureAwait(false);
        await this.PersistEventAsync(
            runId,
            "team_run_queued",
            new { runId, teamId = team.Id, strategy = entity.Strategy, goal, ownerUserId = userId },
            cancellationToken).ConfigureAwait(false);

        _ = Task.Run(() => this.DispatchAsync(runId), CancellationToken.None);
        return entity;
    }

    public ActiveRun? GetActive(string runId)
        => this._active.TryGetValue(runId, out ActiveRun? active) ? active : null;

    /// <summary>运行级审批模式：数据库快照 + 运行中热更新缓存；未设置时回退进程默认。</summary>
    public ApprovalMode? ResolveApprovalMode(TeamRunEntity run)
    {
        string? name = this._runApprovalModes.TryGetValue(run.Id, out string? cached)
            ? cached
            : run.ApprovalMode;
        return ApprovalBroker.TryParseModeName(name, out ApprovalMode mode) ? mode : null;
    }

    /// <summary>修改运行级审批模式；对同一运行后续启动的成员立即生效。</summary>
    public async Task<bool> SetApprovalModeAsync(
        string runId,
        string modeName,
        CancellationToken cancellationToken = default)
    {
        bool saved = await this._runs.SetApprovalModeAsync(runId, modeName, cancellationToken).ConfigureAwait(false);
        if (saved)
        {
            this._runApprovalModes[runId] = modeName;
        }

        return saved;
    }

    public async Task<bool> PauseAsync(string runId, CancellationToken cancellationToken = default)
    {
        bool paused = await this._runs.PauseAsync(runId, cancellationToken).ConfigureAwait(false);
        if (!paused)
        {
            return false;
        }

        ActiveRun? active = this.GetActive(runId);
        active?.Control.Pause();
        await this.PersistEventAsync(runId, "team_run_paused", new { runId }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> ResumeAsync(string runId, CancellationToken cancellationToken = default)
    {
        bool resumed = await this._runs
            .ResumeAsync(runId, DateTime.UtcNow, LeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        if (!resumed)
        {
            return false;
        }

        ActiveRun? active = this.GetActive(runId);
        active?.Control.Resume();
        await this.PersistEventAsync(runId, "team_run_resumed", new { runId }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> CancelAsync(
        string runId,
        string reason,
        string? actor,
        CancellationToken cancellationToken = default)
    {
        TeamRunEntity? run = await this._runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run is null || TeamContracts.IsTerminal(run.Status))
        {
            return false;
        }

        ActiveRun? active = this.GetActive(runId);
        // 先以条件 UPDATE 抢占终态，再取消执行令牌：避免编排器先完成导致 cancel 返回 409，
        // 但运行实际上已经被取消的竞态。
        bool cancelled = await this._runs.CancelAsync(runId, reason, DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
        if (cancelled)
        {
            active?.Control.Cancel(reason);
        }

        await this._runs
            .CancelPendingAgentRunsAsync(runId, "团队运行已取消。", DateTime.UtcNow, cancellationToken)
            .ConfigureAwait(false);
        if (cancelled)
        {
            await this.PersistEventAsync(
                runId,
                "run_complete",
                new
                {
                    runId,
                    status = "cancelled",
                    partial = false,
                    cancelReason = reason,
                    actor,
                },
                cancellationToken).ConfigureAwait(false);
            if (active is null)
            {
                // queued 运行被取消时没有执行器收尾，这里负责回收事件闸门。
                this._eventGates.Retire(runId);
            }
        }

        return cancelled;
    }

    /// <summary>父会话取消时传播到该会话发起的全部团队运行。</summary>
    public async Task<int> CancelByParentAsync(string sessionId, string reason, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TeamRunEntity> runs = await this._runs
            .ListActiveByOwnerSessionAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        int count = 0;
        foreach (TeamRunEntity run in runs)
        {
            if (await this.CancelAsync(run.Id, reason, "parent", cancellationToken).ConfigureAwait(false))
            {
                count++;
            }
        }

        return count;
    }

    public async Task StopAsync()
    {
        foreach (ActiveRun active in this._active.Values)
        {
            active.Control.Cancel(RunTerminationReasons.ServerShutdown);
        }

        // 给编排器一个短暂的收尾窗口，把 cancelled/interrupted 落库。
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (this._active.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100).ConfigureAwait(false);
        }

        if (this._reaper is not null)
        {
            try
            {
                await this._reaper.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止。
            }
        }
    }

    internal async Task PersistEventAsync(
        string runId,
        string type,
        object payload,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string json = JsonSerializer.Serialize(payload, TeamContracts.JsonOptions);
            // 运行已不在本实例活跃表：写完后顺手回收闸门，覆盖运行结束后的迟到 fire-and-forget 事件。
            bool retireAfterWrite = !this._active.ContainsKey(runId);
            using IDisposable gate = await this._eventGates
                .AcquireAsync(runId, cancellationToken)
                .ConfigureAwait(false);
            long seq = await this._runs.AppendEventAsync(runId, type, json, cancellationToken).ConfigureAwait(false);
            this.Hub.Publish(runId, type, payload, seq);
            if (retireAfterWrite)
            {
                this._eventGates.Retire(runId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("team", $"团队事件写入失败（{type}，{runId}）：{ex.Message}");
            this.Hub.Publish(runId, type, payload);
        }
    }

    internal void PublishTransient(string runId, string type, object payload)
        => this.Hub.Publish(runId, type, payload);

    /// <summary>回收器把运行标记 interrupted 后补发终态事件，保证订阅方不会永久等待。</summary>
    private async Task PublishInterruptedAsync(IReadOnlyList<string> runIds, string message)
    {
        foreach (string runId in runIds)
        {
            await this.PersistEventAsync(
                runId,
                "run_complete",
                new
                {
                    runId,
                    status = "interrupted",
                    partial = false,
                    error = message,
                    cancelReason = "lease_expired",
                },
                CancellationToken.None).ConfigureAwait(false);
            this._eventGates.Retire(runId);
        }
    }

    /// <summary>从检查点重新排队后补发事件，便于客户端区分“明确失败”和“将恢复”。</summary>
    private async Task PublishRecoveredAsync(IReadOnlyList<string> runIds)
    {
        foreach (string runId in runIds)
        {
            await this.PersistEventAsync(
                runId,
                "team_run_recovered",
                new { runId, resumedFromCheckpoint = true },
                CancellationToken.None).ConfigureAwait(false);
            this._eventGates.Retire(runId);
        }
    }

    internal async Task SaveArtifactAsync(
        string runId,
        string? agentRunId,
        string? memberId,
        string name,
        string content,
        CancellationToken cancellationToken = default)
    {
        try
        {
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
            await this._runs.AddArtifactAsync(
                new TeamArtifactEntity
                {
                    Id = "ta-" + Guid.NewGuid().ToString("N")[..12],
                    RunId = runId,
                    AgentRunId = agentRunId,
                    MemberId = memberId,
                    Name = name,
                    Kind = "text",
                    Content = Truncate(content, 200_000),
                    ContentHash = hash,
                    SizeChars = content.Length,
                    CreatedAt = DateTime.UtcNow,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("team", $"团队产物写入失败（{runId}）：{ex.Message}");
        }
    }

    private async Task DispatchAsync(string runId)
    {
        TeamRunEntity? run = await this._runs.GetAsync(runId).ConfigureAwait(false);
        if (run is null || run.Status != "queued")
        {
            return;
        }

        if (!await this._runs.TryClaimAsync(runId, this._instanceId, DateTime.UtcNow, LeaseDuration).ConfigureAwait(false))
        {
            return;
        }

        run = await this._runs.GetAsync(runId).ConfigureAwait(false);
        if (run is null)
        {
            return;
        }

        TeamDefinition? team = TeamContracts.DeserializeDefinition(run.TeamSnapshotJson);
        if (team is null)
        {
            await this.FailWithoutTeamAsync(runId, "团队定义快照缺失或损坏，运行已明确失败。", "invalid_snapshot").ConfigureAwait(false);
            return;
        }

        await this.ExecuteClaimedAsync(run, team, this._stopping, team.MaxDepth).ConfigureAwait(false);
    }

    private async Task FailWithoutTeamAsync(string runId, string error, string reason)
    {
        await this._runs.CompleteAsync(
            runId,
            this._instanceId,
            "failed",
            null,
            null,
            error,
            reason,
            DateTime.UtcNow).ConfigureAwait(false);
        await this.PersistEventAsync(runId, "run_complete", new { runId, status = "failed", error })
            .ConfigureAwait(false);
        this._eventGates.Retire(runId);
    }

    /// <summary>
    /// 执行已认领的运行：加载检查点、构建观察者/执行器、编排、落终态。
    /// 嵌套团队与顶层运行共用此方法，保证事件与状态语义一致。
    /// </summary>
    private async Task<TeamRunResult> ExecuteClaimedAsync(
        TeamRunEntity run,
        TeamDefinition team,
        CancellationToken parentToken,
        int depthCeiling,
        IReadOnlyList<TeamBudgetTracker>? ancestorBudgets = null)
    {
        string runId = run.Id;
        using var control = new TeamRunControl(parentToken);
        var active = new ActiveRun(runId, control);
        this._active[runId] = active;
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken, control.Token);
        Task heartbeat = this.HeartbeatAsync(runId, control, heartbeatCts.Token);
        TeamRunResult result = TeamRunResult.Empty(runId);
        try
        {
            TeamCheckpointState? restored = null;
            if (run.ResumeFromCheckpoint)
            {
                TeamCheckpointEntity? checkpoint = await this._runs
                    .GetLatestCheckpointAsync(runId, CancellationToken.None)
                    .ConfigureAwait(false);
                if (checkpoint is not null)
                {
                    try
                    {
                        restored = JsonSerializer.Deserialize<TeamCheckpointState>(checkpoint.PayloadJson, TeamContracts.JsonOptions);
                    }
                    catch (JsonException)
                    {
                        restored = null;
                    }
                }

                if (restored is null)
                {
                    result = new TeamRunResult
                    {
                        RunId = runId,
                        Status = TeamRunStatus.Failed,
                        Error = "检查点损坏或缺失，无法安全恢复；已明确失败。",
                    };
                    await this._runs.CompleteAsync(
                        runId,
                        this._instanceId,
                        "failed",
                        null,
                        null,
                        result.Error,
                        "checkpoint_invalid",
                        DateTime.UtcNow).ConfigureAwait(false);
                    await this.PersistEventAsync(runId, "run_complete", new { runId, status = "failed", error = result.Error })
                        .ConfigureAwait(false);
                    return result;
                }

                // 配置指纹：检查点记录的是“产生它时的团队快照”，与本次快照不一致时拒绝恢复，
                // 避免用新策略/新成员重放旧进度导致语义错乱。
                string fingerprint = TeamFingerprint.Compute(team);
                if (!string.IsNullOrWhiteSpace(restored.TeamFingerprint) &&
                    !string.Equals(restored.TeamFingerprint, fingerprint, StringComparison.Ordinal))
                {
                    const string mismatch = "团队配置指纹与检查点不一致，已拒绝恢复（请重新发起运行）。";
                    await this.PersistEventAsync(
                        runId,
                        "team_run_recover_rejected",
                        new
                        {
                            runId,
                            reason = "config_fingerprint_mismatch",
                            checkpoint = restored.TeamFingerprint,
                            current = fingerprint,
                        }).ConfigureAwait(false);
                    await this._runs.CompleteAsync(
                        runId,
                        this._instanceId,
                        "failed",
                        null,
                        null,
                        mismatch,
                        "checkpoint_config_mismatch",
                        DateTime.UtcNow).ConfigureAwait(false);
                    await this.PersistEventAsync(runId, "run_complete", new { runId, status = "failed", error = mismatch })
                        .ConfigureAwait(false);
                    return new TeamRunResult { RunId = runId, Status = TeamRunStatus.Failed, Error = mismatch };
                }

                if (string.IsNullOrWhiteSpace(restored.TeamFingerprint))
                {
                    await this.PersistEventAsync(
                        runId,
                        "team_checkpoint_fingerprint_missing",
                        new { runId, note = "旧版检查点无指纹，按快照继续恢复。" }).ConfigureAwait(false);
                }

                // 崩溃实例中的嵌套子运行不会随父恢复继续：先统一标记 interrupted，
                // 父成员重放时创建新的子运行，避免同一子团队被并发执行两次。
                int superseded = await this._runs
                    .InterruptDescendantsAsync(
                        runId,
                        DateTime.UtcNow,
                        "父运行已从检查点恢复，旧的嵌套子运行被终止以避免重复副作用。")
                    .ConfigureAwait(false);
                if (superseded > 0)
                {
                    await this.PersistEventAsync(
                        runId,
                        "team_descendants_superseded",
                        new { runId, count = superseded, note = "父恢复时终止了未完成的旧嵌套子运行。" }).ConfigureAwait(false);
                }
            }

            var observer = new PersistingTeamObserver(this, runId, run.OwnerUserId);
            var executor = new TeamMemberAgentExecutor(
                this,
                this._state,
                this._runtimeFactory,
                runId,
                run.OwnerUserId,
                run.ParentAgentId,
                ancestorBudgets,
                this.ResolveApprovalMode(run));
            var orchestrator = new TeamOrchestrator();
            var sink = new RepositoryCheckpointSink(this, runId);
            await this.PersistEventAsync(
                runId,
                "team_run_started",
                new
                {
                    runId,
                    teamId = team.Id,
                    strategy = run.Strategy,
                    attempt = run.Attempt,
                    depth = run.Depth,
                    resumed = restored is not null,
                }).ConfigureAwait(false);

            result = await orchestrator.RunAsync(
                team,
                runId,
                run.Goal,
                run.InputJson,
                executor,
                observer,
                control,
                control.Token,
                restored,
                sink,
                run.Depth,
                depthCeiling).ConfigureAwait(false);

            TeamRunStatus status = result.Status;
            if (status is TeamRunStatus.Queued or TeamRunStatus.Running or TeamRunStatus.Paused)
            {
                status = TeamRunStatus.Failed;
                result.Error ??= "编排器未返回终态。";
            }

            string statusWire = TeamContracts.ToWire(status);
            string resultJson = JsonSerializer.Serialize(result, TeamContracts.JsonOptions);
            string usageJson = JsonSerializer.Serialize(result.Usage, TeamContracts.JsonOptions);
            bool completed = await this._runs.CompleteAsync(
                runId,
                this._instanceId,
                statusWire,
                resultJson,
                usageJson,
                result.Error,
                result.CancelReason,
                DateTime.UtcNow).ConfigureAwait(false);
            if (!completed)
            {
                // 取消请求会先用条件 UPDATE 写入 cancelled，再取消执行令牌；此时编排器收尾写入失败属于预期。
                TeamRunEntity? current = await this._runs.GetAsync(runId, CancellationToken.None).ConfigureAwait(false);
                if (current is not null && TeamContracts.IsTerminal(current.Status))
                {
                    this._logger.Info("team", $"团队运行 {runId} 已由 {current.Status} 终态写入，忽略本实例收尾结果。");
                    return result;
                }

                // 租约已失效或被其他实例接管：终态由回收器写成 interrupted 并补发 run_complete，
                // 这里不能再用本实例的计算结果广播终态，避免 SSE 与数据库状态冲突。
                this._logger.Warn("team", $"团队运行 {runId} 终态未写入：租约已失效，等待回收器写入 interrupted。");
                return result;
            }

            await this.PersistEventAsync(
                runId,
                "run_complete",
                new
                {
                    runId,
                    status = statusWire,
                    partial = status == TeamRunStatus.Partial,
                    usage = result.Usage,
                    error = result.Error,
                    cancelReason = result.CancelReason,
                    outputs = result.Outputs.Select(item => new
                    {
                        item.MemberId,
                        item.AgentRunId,
                        status = TeamContracts.ToWire(item.Status),
                    }),
                }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("team", $"团队运行 {runId} 异常：{ex.Message}");
            result = new TeamRunResult
            {
                RunId = runId,
                Status = TeamRunStatus.Failed,
                Error = ex.Message,
            };
            await this._runs.CompleteAsync(
                runId,
                this._instanceId,
                "failed",
                null,
                null,
                ex.Message,
                "exception",
                DateTime.UtcNow).ConfigureAwait(false);
            await this.PersistEventAsync(runId, "run_complete", new { runId, status = "failed", error = ex.Message })
                .ConfigureAwait(false);
        }
        finally
        {
            heartbeatCts.Cancel();
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常停止。
            }

            this._active.TryRemove(runId, out _);
            // 运行终态已落库：回收事件闸门，避免长期运行的单实例按 runId 无界增长。
            this._eventGates.Retire(runId);
        }

        return result;
    }

    /// <summary>手动从检查点恢复 interrupted 运行。</summary>
    public async Task<bool> RecoverAsync(string runId, CancellationToken cancellationToken = default)
    {
        bool requeued = await this._runs.RequeueInterruptedAsync(runId, cancellationToken).ConfigureAwait(false);
        if (!requeued)
        {
            return false;
        }

        await this.PersistEventAsync(
            runId,
            "team_run_recovered",
            new { runId, resumedFromCheckpoint = true, trigger = "manual" },
            cancellationToken).ConfigureAwait(false);
        _ = Task.Run(() => this.DispatchAsync(runId), CancellationToken.None);
        return true;
    }

    /// <summary>
    /// 同步执行一个嵌套团队（成员引用 TeamId）：独立 TeamRun、独立预算上限、共享父取消令牌。
    /// 子团队用量计入子运行，同时由父成员结果汇总回父预算。
    /// </summary>
    public async Task<TeamRunResult> RunNestedAsync(
        string teamId,
        string goal,
        string? inputJson,
        string parentRunId,
        string? parentAgentId,
        int depth,
        string? ownerUserId,
        long? tokenCeiling,
        CancellationToken cancellationToken = default,
        int depthCeiling = 0,
        IReadOnlyList<TeamBudgetTracker>? ancestorBudgets = null)
    {
        if (depth < 1 || depth > TeamValidation.MaxDepthUpperBound)
        {
            return NestedFailure($"嵌套深度 {depth} 超出允许范围 1-{TeamValidation.MaxDepthUpperBound}。");
        }

        AgentTeamEntity? entity = await this._teams.GetAsync(teamId, cancellationToken).ConfigureAwait(false);
        if (entity is null)
        {
            return NestedFailure($"嵌套团队 '{teamId}' 不存在。");
        }

        IReadOnlyList<AgentTeamMemberEntity> members = await this._teams
            .ListMembersAsync(teamId, cancellationToken)
            .ConfigureAwait(false);
        TeamDefinition definition = TeamContracts.ToDefinition(entity, members);
        if (tokenCeiling is { } ceiling)
        {
            definition = CapTokens(definition, ceiling);
        }

        // 深度上限沿链传递：根团队 MaxDepth 与当前团队 MaxDepth 取小，避免子团队放大嵌套深度。
        int effectiveCeiling = depthCeiling > 0
            ? Math.Min(depthCeiling, definition.MaxDepth)
            : definition.MaxDepth;
        if (depth > effectiveCeiling)
        {
            return NestedFailure($"嵌套深度 {depth} 超过允许上限 {effectiveCeiling}（父链与当前团队 MaxDepth 取小）。");
        }

        TeamValidationResult validation = TeamValidation.ValidateBeforeRun(definition, depth);
        if (!validation.Ok)
        {
            return NestedFailure($"嵌套团队 '{teamId}' 不满足运行条件：{string.Join("；", validation.Errors)}");
        }

        DateTime now = DateTime.UtcNow;
        string runId = $"tr-{now:yyyyMMddHHmmss}-{RandomSuffix()}";
        // 子团队继承父运行的审批模式（未设置则继续回退进程默认），保证嵌套团队权限口径一致。
        string? inheritedApprovalMode = (await this._runs.GetAsync(parentRunId, cancellationToken).ConfigureAwait(false))?.ApprovalMode;
        var child = new TeamRunEntity
        {
            Id = runId,
            TeamId = definition.Id,
            TeamName = definition.Name,
            Strategy = TeamContracts.ToWire(definition.Strategy),
            FailurePolicy = TeamContracts.ToWire(definition.FailurePolicy),
            Status = "queued",
            Goal = goal,
            InputJson = inputJson,
            BudgetJson = JsonSerializer.Serialize(TeamBudgetSnapshot.From(definition), TeamContracts.JsonOptions),
            TeamSnapshotJson = TeamContracts.SerializeDefinition(definition),
            OwnerUserId = ownerUserId,
            ParentAgentId = parentAgentId,
            ParentRunId = parentRunId,
            ApprovalMode = inheritedApprovalMode,
            Depth = depth,
            CreatedBy = ownerUserId,
            CreatedAt = now,
        };
        await this._runs.InsertAsync(child, cancellationToken).ConfigureAwait(false);
        await this.PersistEventAsync(
            runId,
            "team_run_queued",
            new { runId, teamId = definition.Id, strategy = child.Strategy, parentRunId, depth },
            cancellationToken).ConfigureAwait(false);

        if (!await this._runs
                .TryClaimAsync(runId, this._instanceId, DateTime.UtcNow, LeaseDuration, cancellationToken)
                .ConfigureAwait(false))
        {
            return NestedFailure("嵌套团队运行认领失败。");
        }

        TeamRunEntity? claimed = await this._runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
        return claimed is null
            ? NestedFailure("嵌套团队运行创建后不可读。")
            : await this.ExecuteClaimedAsync(claimed, definition, cancellationToken, effectiveCeiling, ancestorBudgets).ConfigureAwait(false);
    }

    private static TeamRunResult NestedFailure(string error) => new()
    {
        RunId = string.Empty,
        Status = TeamRunStatus.Failed,
        Error = error,
    };

    /// <summary>用父团队剩余 token 约束子团队预算；子团队自身更小则保持原值。</summary>
    private static TeamDefinition CapTokens(TeamDefinition team, long ceiling)
    {
        int cap = (int)Math.Clamp(ceiling, 0, int.MaxValue);
        if (team.MaxTokens > 0 && team.MaxTokens <= cap)
        {
            return team;
        }

        return new TeamDefinition
        {
            Id = team.Id,
            Name = team.Name,
            Description = team.Description,
            Strategy = team.Strategy,
            FailurePolicy = team.FailurePolicy,
            MaxMembers = team.MaxMembers,
            MaxConcurrency = team.MaxConcurrency,
            MaxDepth = team.MaxDepth,
            MaxTokens = cap,
            MaxWallClockSeconds = team.MaxWallClockSeconds,
            MaxHandoffs = team.MaxHandoffs,
            MaxRounds = team.MaxRounds,
            MaxRetries = team.MaxRetries,
            SupervisorMemberId = team.SupervisorMemberId,
            Enabled = team.Enabled,
            Members = team.Members,
        };
    }

    private async Task HeartbeatAsync(string runId, TeamRunControl control, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HeartbeatInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                bool renewed = await this._runs
                    .RenewLeaseAsync(runId, this._instanceId, DateTime.UtcNow, LeaseDuration, cancellationToken)
                    .ConfigureAwait(false);
                if (!renewed)
                {
                    control.Cancel("lease_expired");
                    return;
                }

                TeamRunEntity? run = await this._runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
                if (run is null)
                {
                    control.Cancel("lease_expired");
                    return;
                }

                if (run.Status == "cancelled")
                {
                    control.Cancel(run.CancelReason ?? RunTerminationReasons.UserCancel);
                    return;
                }

                if (run.Status == "paused" && !control.IsPaused)
                {
                    control.Pause();
                }
                else if (run.Status == "running" && control.IsPaused)
                {
                    control.Resume();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                this._logger.Warn("team", $"团队运行心跳失败（{runId}）：{ex.Message}");
            }
        }
    }

    private static string RandomSuffix()
    {
        Span<byte> bytes = stackalloc byte[4];
        Random.Shared.NextBytes(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..maxChars] + "…";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) == 1)
        {
            return;
        }

        await this.StopAsync().ConfigureAwait(false);
    }

    public sealed class ActiveRun
    {
        public ActiveRun(string runId, TeamRunControl control)
        {
            this.RunId = runId;
            this.Control = control;
        }

        public string RunId { get; }

        public TeamRunControl Control { get; }
    }

    /// <summary>检查点写入端：序列化策略进度并追加到检查点表，同时发里程碑事件。</summary>
    private sealed class RepositoryCheckpointSink : ITeamCheckpointSink
    {
        private readonly TeamRunManager _manager;
        private readonly string _runId;

        public RepositoryCheckpointSink(TeamRunManager manager, string runId)
        {
            this._manager = manager;
            this._runId = runId;
        }

        public async Task SaveAsync(TeamCheckpointState state, CancellationToken cancellationToken = default)
        {
            string json = JsonSerializer.Serialize(state, TeamContracts.JsonOptions);
            var payload = new
            {
                runId = this._runId,
                strategy = state.Strategy,
                round = state.Round,
                roundStep = state.RoundStep,
                members = state.Members.Count,
                used = state.UsedMembers.Count,
                inputTokens = state.InputTokens,
                outputTokens = state.OutputTokens,
                fingerprint = state.TeamFingerprint,
            };
            string eventJson = JsonSerializer.Serialize(payload, TeamContracts.JsonOptions);

            // 检查点与 team_checkpoint 事件在同一事务内写入：不会出现“事件可见但检查点丢失”。
            long seq = await this._manager._runs
                .AppendCheckpointAndEventAsync(
                    this._runId,
                    state.Strategy,
                    json,
                    "team_checkpoint",
                    eventJson,
                    CheckpointRetention,
                    cancellationToken)
                .ConfigureAwait(false);
            this._manager.Hub.Publish(this._runId, "team_checkpoint", payload, seq);
        }
    }

    /// <summary>编排观察者：把子运行、交接、产物、里程碑写入数据库并广播。</summary>
    private sealed class PersistingTeamObserver : ITeamRunObserver
    {
        private readonly TeamRunManager _manager;
        private readonly string _runId;
        private readonly string? _ownerUserId;

        public PersistingTeamObserver(TeamRunManager manager, string runId, string? ownerUserId)
        {
            this._manager = manager;
            this._runId = runId;
            this._ownerUserId = ownerUserId;
        }

        public async Task OnAgentQueuedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
        {
            await this._manager._runs.UpsertAgentRunAsync(new TeamAgentRunEntity
            {
                Id = result.AgentRunId,
                RunId = this._runId,
                MemberId = result.MemberId,
                AgentId = result.AgentId,
                Role = TeamContracts.ToWire(result.Role),
                Status = "pending",
                TaskBrief = brief,
                ParentAgentRunId = result.ParentAgentRunId,
                HandoffFromMemberId = result.HandoffFromMemberId,
                Attempt = result.Attempt,
                SortOrder = result.SortOrder,
                CreatedAt = DateTime.UtcNow,
            }, cancellationToken).ConfigureAwait(false);
        }

        public async Task OnAgentStartedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
        {
            await this._manager._runs.UpsertAgentRunAsync(new TeamAgentRunEntity
            {
                Id = result.AgentRunId,
                RunId = this._runId,
                MemberId = result.MemberId,
                AgentId = result.AgentId,
                Role = TeamContracts.ToWire(result.Role),
                Status = "running",
                TaskBrief = brief,
                ChildSessionId = result.ChildSessionId,
                ParentAgentRunId = result.ParentAgentRunId,
                HandoffFromMemberId = result.HandoffFromMemberId,
                Attempt = result.Attempt,
                SortOrder = result.SortOrder,
                CreatedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow,
            }, cancellationToken).ConfigureAwait(false);

            await this._manager.PersistEventAsync(
                this._runId,
                "team_agent_start",
                new
                {
                    runId = this._runId,
                    agentRunId = result.AgentRunId,
                    memberId = result.MemberId,
                    agentId = result.AgentId,
                    role = TeamContracts.ToWire(result.Role),
                    attempt = result.Attempt,
                    briefPreview = TeamRunManager.Truncate(brief, 800),
                },
                cancellationToken).ConfigureAwait(false);
        }

        public async Task OnAgentFinishedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
        {
            DateTime now = DateTime.UtcNow;
            await this._manager._runs.UpsertAgentRunAsync(new TeamAgentRunEntity
            {
                Id = result.AgentRunId,
                RunId = this._runId,
                MemberId = result.MemberId,
                AgentId = result.AgentId,
                Role = TeamContracts.ToWire(result.Role),
                Status = TeamContracts.ToWire(result.Status),
                TaskBrief = brief,
                OutputText = result.Text is null ? null : TeamRunManager.Truncate(result.Text, 100_000),
                Error = result.Error,
                ChildSessionId = result.ChildSessionId,
                ParentAgentRunId = result.ParentAgentRunId,
                HandoffFromMemberId = result.HandoffFromMemberId,
                Attempt = result.Attempt,
                SortOrder = result.SortOrder,
                InputTokens = result.InputTokens,
                OutputTokens = result.OutputTokens,
                DurationMs = result.DurationMs,
                CreatedAt = now,
                StartedAt = now.AddMilliseconds(-result.DurationMs),
                CompletedAt = now,
            }, cancellationToken).ConfigureAwait(false);

            await this._manager.PersistEventAsync(
                this._runId,
                "task_complete",
                new
                {
                    runId = this._runId,
                    agentRunId = result.AgentRunId,
                    memberId = result.MemberId,
                    agentId = result.AgentId,
                    status = TeamContracts.ToWire(result.Status),
                    durationMs = result.DurationMs,
                    inputTokens = result.InputTokens,
                    outputTokens = result.OutputTokens,
                    error = result.Error,
                    textPreview = result.Text is null ? null : TeamRunManager.Truncate(result.Text, 1200),
                },
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                await this._manager.SaveArtifactAsync(
                    this._runId,
                    result.AgentRunId,
                    result.MemberId,
                    $"{result.MemberId}-{result.AgentRunId}.md",
                    result.Text!,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task OnHandoffAsync(TeamHandoff handoff, CancellationToken cancellationToken = default)
        {
            await this._manager._runs.UpsertHandoffAsync(new TeamHandoffEntity
            {
                Id = handoff.Id,
                RunId = this._runId,
                FromMemberId = handoff.FromMemberId,
                ToMemberId = handoff.ToMemberId,
                Reason = handoff.Reason,
                Brief = TeamRunManager.Truncate(handoff.Brief, 20_000),
                PayloadJson = handoff.PayloadJson,
                Status = handoff.Status.ToString().ToLowerInvariant(),
                CreatedAt = handoff.CreatedAt.UtcDateTime,
                CompletedAt = handoff.CompletedAt?.UtcDateTime,
            }, cancellationToken).ConfigureAwait(false);

            await this._manager.PersistEventAsync(
                this._runId,
                "handoff",
                new
                {
                    runId = this._runId,
                    handoffId = handoff.Id,
                    fromMemberId = handoff.FromMemberId,
                    toMemberId = handoff.ToMemberId,
                    reason = handoff.Reason,
                    status = handoff.Status.ToString().ToLowerInvariant(),
                    hasPayload = !string.IsNullOrWhiteSpace(handoff.PayloadJson),
                    briefPreview = TeamRunManager.Truncate(handoff.Brief, 600),
                },
                cancellationToken).ConfigureAwait(false);
        }

        public Task OnEventAsync(string type, object payload, CancellationToken cancellationToken = default)
            => this._manager.PersistEventAsync(this._runId, type, payload, cancellationToken);

        public override string ToString() => $"observer:{this._runId}:{this._ownerUserId}";
    }
}

/// <summary>团队定义校验失败（API 映射为 400）。</summary>
public sealed class TeamValidationException : Exception
{
    public TeamValidationException(IReadOnlyList<string> errors)
        : base(string.Join("；", errors))
        => this.Errors = errors;

    public IReadOnlyList<string> Errors { get; }
}
