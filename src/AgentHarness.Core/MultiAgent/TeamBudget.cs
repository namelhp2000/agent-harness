using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.MultiAgent;

/// <summary>预算停止原因（稳定字符串，写入事件与结果）。</summary>
public static class TeamBudgetReasons
{
    public const string Tokens = "tokens";
    public const string WallClock = "wallclock";
    public const string Handoffs = "handoffs";
    public const string Members = "members";
}

/// <summary>
/// 团队预算跟踪：成员数/并发/深度在启动前校验，token/墙钟/交接在运行中单调消耗。
/// 所有读写加锁，允许并行 fan-out 的多个子运行同时记账。
/// </summary>
public sealed class TeamBudgetTracker
{
    private readonly object _gate = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private int _agentRuns;
    private int _activeAgents;
    private int _userWaiters;
    private DateTimeOffset? _pausedAt;
    private TimeSpan _pausedTotal;
    private int _handoffs;
    private long _inputTokens;
    private long _outputTokens;
    private long _reservedTokens;
    private string? _stopReason;

    public TeamBudgetTracker(TeamBudgetSnapshot budget, DateTimeOffset? startedAt = null)
    {
        this.Budget = budget;
        this._startedAt = startedAt ?? DateTimeOffset.UtcNow;
    }

    public TeamBudgetSnapshot Budget { get; }

    public DateTimeOffset StartedAt => this._startedAt;

    /// <summary>当前活跃成员数（已启动、尚未结束）。用于判断是否“全部成员都在等用户”。</summary>
    public int ActiveAgents
    {
        get { lock (this._gate) { return this._activeAgents; } }
    }

    /// <summary>用户等待累计时长（反问/审批），不计入墙钟预算。</summary>
    public TimeSpan PausedTotal
    {
        get { lock (this._gate) { return this._pausedTotal; } }
    }

    public int AgentRuns
    {
        get { lock (this._gate) { return this._agentRuns; } }
    }

    public int Handoffs
    {
        get { lock (this._gate) { return this._handoffs; } }
    }

    public long InputTokens
    {
        get { lock (this._gate) { return this._inputTokens; } }
    }

    public long OutputTokens
    {
        get { lock (this._gate) { return this._outputTokens; } }
    }

    public long TotalTokens
    {
        get { lock (this._gate) { return this._inputTokens + this._outputTokens; } }
    }

    /// <summary>已触发的停止原因；null 表示预算仍可用。</summary>
    public string? StopReason
    {
        get { lock (this._gate) { return this._stopReason; } }
    }

    public bool WallClockExceeded
    {
        get
        {
            if (this.Budget.MaxWallClockSeconds <= 0)
            {
                return false;
            }

            lock (this._gate)
            {
                return this.EffectiveElapsedLocked(DateTimeOffset.UtcNow) >=
                       TimeSpan.FromSeconds(this.Budget.MaxWallClockSeconds);
            }
        }
    }

    /// <summary>剩余墙钟；未配置上限时为 null。等待用户期间墙钟暂停，剩余时间不会继续减少。</summary>
    public TimeSpan? RemainingTime
    {
        get
        {
            if (this.Budget.MaxWallClockSeconds <= 0)
            {
                return null;
            }

            lock (this._gate)
            {
                TimeSpan remaining = TimeSpan.FromSeconds(this.Budget.MaxWallClockSeconds) -
                                     this.EffectiveElapsedLocked(DateTimeOffset.UtcNow);
                return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
            }
        }
    }

    /// <summary>剩余 token 预算；未配置上限时为 null。嵌套团队用它约束子团队预算。</summary>
    public long? RemainingTokens
    {
        get
        {
            lock (this._gate)
            {
                if (this.Budget.MaxTokens <= 0)
                {
                    return null;
                }

                return Math.Max(0, this.Budget.MaxTokens - (this._inputTokens + this._outputTokens));
            }
        }
    }

    /// <summary>可分配 token：扣除已用和已被并发子运行预留的部分，避免并行嵌套超支。</summary>
    public long? AvailableTokens
    {
        get
        {
            lock (this._gate)
            {
                if (this.Budget.MaxTokens <= 0)
                {
                    return null;
                }

                return Math.Max(0, this.Budget.MaxTokens - this._inputTokens - this._outputTokens - this._reservedTokens);
            }
        }
    }

    /// <summary>当前已预留但未结算的 token 数。</summary>
    public long ReservedTokens
    {
        get { lock (this._gate) { return this._reservedTokens; } }
    }

    /// <summary>轮次/步骤边界的前置预算检查；返回 null 表示仍可继续。</summary>
    public string? CheckBudget()
    {
        lock (this._gate)
        {
            return this.CheckLocked();
        }
    }

    /// <summary>
    /// 为嵌套子运行预留 token：granted 是本次可用上限，结算时调用 <see cref="ReleaseReservation"/> 归还。
    /// 无上限（MaxTokens=0）时返回 false，调用方按“不限”处理。
    /// </summary>
    public bool TryReserveTokens(long requested, out long granted)
    {
        lock (this._gate)
        {
            if (this.Budget.MaxTokens <= 0)
            {
                granted = 0;
                return false;
            }

            long available = Math.Max(0, this.Budget.MaxTokens - this._inputTokens - this._outputTokens - this._reservedTokens);
            if (available <= 0)
            {
                this._stopReason ??= TeamBudgetReasons.Tokens;
                granted = 0;
                return false;
            }

            granted = Math.Min(Math.Max(1, requested), available);
            this._reservedTokens += granted;
            return true;
        }
    }

    /// <summary>结算预留：仅释放预留额度；实际消耗仍由 <see cref="AddUsage"/> 记账。</summary>
    public void ReleaseReservation(long reserved)
    {
        lock (this._gate)
        {
            this._reservedTokens = Math.Max(0, this._reservedTokens - Math.Max(0, reserved));
        }
    }

    /// <summary>从检查点恢复用量计数；不重算墙钟起点（由调用方传入）。</summary>
    public void RestoreUsage(int agentRuns, int handoffs, long inputTokens, long outputTokens)
    {
        lock (this._gate)
        {
            this._agentRuns = Math.Max(this._agentRuns, agentRuns);
            this._handoffs = Math.Max(this._handoffs, handoffs);
            this._inputTokens = Math.Max(this._inputTokens, inputTokens);
            this._outputTokens = Math.Max(this._outputTokens, outputTokens);
        }
    }

    /// <summary>启动一个子运行前的预算检查；返回 false 时 <paramref name="reason"/> 为停止原因。</summary>
    public bool TryBeginAgent(out string? reason)
    {
        lock (this._gate)
        {
            reason = this.CheckLocked();
            if (reason is not null)
            {
                return false;
            }

            this._agentRuns++;
            return true;
        }
    }

    /// <summary>
    /// 登记一个活跃成员（成员启动后到结束前）；Dispose 时注销。
    /// 用于判断墙钟是否应暂停：只有“所有活跃成员都在等用户”时才暂停，
    /// 并行 fan-out 中其他成员仍在计算时不暂停，避免把他们的计算时间也一起豁免。
    /// </summary>
    public IDisposable EnterActiveAgent()
    {
        lock (this._gate)
        {
            this._activeAgents++;
            this.UpdatePauseLocked(DateTimeOffset.UtcNow);
        }

        return new ActiveAgentScope(this);
    }

    /// <summary>
    /// 开始一段用户等待（反问/审批）。等待时长不计入团队墙钟；
    /// 返回的 scope 释放时结束等待。可嵌套/并行调用，按计数配对。
    /// </summary>
    public IDisposable BeginUserWait()
    {
        lock (this._gate)
        {
            this._userWaiters++;
            this.UpdatePauseLocked(DateTimeOffset.UtcNow);
        }

        return new UserWaitScope(this);
    }

    private void EndActiveAgent()
    {
        lock (this._gate)
        {
            this._activeAgents = Math.Max(0, this._activeAgents - 1);
            this.UpdatePauseLocked(DateTimeOffset.UtcNow);
        }
    }

    private void EndUserWait()
    {
        lock (this._gate)
        {
            this._userWaiters = Math.Max(0, this._userWaiters - 1);
            this.UpdatePauseLocked(DateTimeOffset.UtcNow);
        }
    }

    /// <summary>暂停条件：有等待者，且所有活跃成员都在等待（没有成员能继续推进）。</summary>
    private void UpdatePauseLocked(DateTimeOffset now)
    {
        bool paused = this._userWaiters > 0 && this._userWaiters >= Math.Max(1, this._activeAgents);
        if (paused)
        {
            this._pausedAt ??= now;
        }
        else if (this._pausedAt is { } since)
        {
            this._pausedTotal += now - since;
            this._pausedAt = null;
        }
    }

    /// <summary>有效墙钟 = 真实经过时间 - 已完成等待 - 当前等待中已过去的时长。</summary>
    private TimeSpan EffectiveElapsedLocked(DateTimeOffset now)
    {
        TimeSpan elapsed = now - this._startedAt - this._pausedTotal;
        if (this._pausedAt is { } since)
        {
            elapsed -= now - since;
        }

        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    /// <summary>交接前的预算检查（交接本身不消耗 token，但受 maxHandoffs 限制）。</summary>
    public bool TryBeginHandoff(out string? reason)
    {
        lock (this._gate)
        {
            reason = this.CheckLocked();
            if (reason is not null)
            {
                return false;
            }

            if (this.Budget.MaxHandoffs > 0 && this._handoffs >= this.Budget.MaxHandoffs)
            {
                this._stopReason ??= TeamBudgetReasons.Handoffs;
                reason = this._stopReason;
                return false;
            }

            this._handoffs++;
            return true;
        }
    }

    /// <summary>记录一次模型用量；超过 token 预算后设置停止原因。</summary>
    public void AddUsage(long inputTokens, long outputTokens)
    {
        lock (this._gate)
        {
            this._inputTokens += Math.Max(0, inputTokens);
            this._outputTokens += Math.Max(0, outputTokens);
            if (this.Budget.MaxTokens > 0 && this._inputTokens + this._outputTokens >= this.Budget.MaxTokens)
            {
                this._stopReason ??= TeamBudgetReasons.Tokens;
            }
        }
    }

    public TeamUsage Snapshot()
    {
        lock (this._gate)
        {
            return new TeamUsage
            {
                AgentRuns = this._agentRuns,
                Handoffs = this._handoffs,
                InputTokens = this._inputTokens,
                OutputTokens = this._outputTokens,
                // 墙钟口径 = 有效处理时间，不含用户回答反问/审批的等待。
                WallClockMs = (long)this.EffectiveElapsedLocked(DateTimeOffset.UtcNow).TotalMilliseconds,
            };
        }
    }

    private string? CheckLocked()
    {
        if (this._stopReason is not null)
        {
            return this._stopReason;
        }

        if (this.Budget.MaxWallClockSeconds > 0 &&
            this.EffectiveElapsedLocked(DateTimeOffset.UtcNow) >= TimeSpan.FromSeconds(this.Budget.MaxWallClockSeconds))
        {
            this._stopReason = TeamBudgetReasons.WallClock;
            return this._stopReason;
        }

        if (this.Budget.MaxTokens > 0 && this._inputTokens + this._outputTokens >= this.Budget.MaxTokens)
        {
            this._stopReason = TeamBudgetReasons.Tokens;
            return this._stopReason;
        }

        return null;
    }

    private sealed class ActiveAgentScope : IDisposable
    {
        private TeamBudgetTracker? _owner;

        public ActiveAgentScope(TeamBudgetTracker owner) => this._owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref this._owner, null)?.EndActiveAgent();
    }

    private sealed class UserWaitScope : IDisposable
    {
        private TeamBudgetTracker? _owner;

        public UserWaitScope(TeamBudgetTracker owner) => this._owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref this._owner, null)?.EndUserWait();
    }
}

/// <summary>
/// 运行控制：取消树 + 暂停/恢复。TeamRun 的令牌是全部子运行令牌的父令牌；
/// 暂停只阻止“启动新的子运行”，不强制中断正在执行的子运行。
/// </summary>
public sealed class TeamRunControl : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts;
    private TaskCompletionSource<bool> _resume = CompletedSignal();
    private bool _paused;
    private string? _cancelReason;
    private bool _disposed;

    public TeamRunControl(CancellationToken parentToken = default)
    {
        this._cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
    }

    public CancellationToken Token => this._cts.Token;

    public bool IsPaused
    {
        get { lock (this._gate) { return this._paused; } }
    }

    public string? CancelReason
    {
        get { lock (this._gate) { return this._cancelReason; } }
    }

    public bool IsCancellationRequested => this._cts.IsCancellationRequested;

    public void Cancel(string reason = RunTerminationReasons.UserCancel)
    {
        lock (this._gate)
        {
            this._cancelReason ??= RunTerminationReasons.Normalize(reason);
        }

        try
        {
            this._cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 运行刚好结束：忽略。
        }
    }

    /// <summary>暂停调度；重复调用幂等。</summary>
    public bool Pause()
    {
        lock (this._gate)
        {
            if (this._paused || this._cts.IsCancellationRequested)
            {
                return false;
            }

            this._paused = true;
            this._resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    /// <summary>恢复调度；重复调用幂等。</summary>
    public bool Resume()
    {
        TaskCompletionSource<bool>? resume = null;
        lock (this._gate)
        {
            if (!this._paused)
            {
                return false;
            }

            this._paused = false;
            resume = this._resume;
            this._resume = CompletedSignal();
        }

        resume.TrySetResult(true);
        return true;
    }

    /// <summary>在启动下一个子运行前等待暂停解除；取消时抛出 <see cref="OperationCanceledException"/>。</summary>
    public async Task WaitWhilePausedAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (this._gate)
            {
                if (!this._paused)
                {
                    return;
                }

                wait = this._resume.Task;
            }

            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (this._disposed)
        {
            return;
        }

        this._disposed = true;
        this._cts.Dispose();
        lock (this._gate)
        {
            this._resume.TrySetResult(true);
        }
    }

    private static TaskCompletionSource<bool> CompletedSignal()
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult(true);
        return signal;
    }
}
