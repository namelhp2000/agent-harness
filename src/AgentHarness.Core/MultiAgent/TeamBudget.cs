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
    private int _handoffs;
    private long _inputTokens;
    private long _outputTokens;
    private long _reservedTokens;
    private string? _stopReason;

    public TeamBudgetTracker(TeamBudgetSnapshot budget, DateTimeOffset? startedAt = null)
    {
        this.Budget = budget;
        this._startedAt = startedAt ?? DateTimeOffset.UtcNow;
        this.Deadline = budget.MaxWallClockSeconds > 0
            ? this._startedAt.AddSeconds(budget.MaxWallClockSeconds)
            : (DateTimeOffset?)null;
    }

    public TeamBudgetSnapshot Budget { get; }

    public DateTimeOffset StartedAt => this._startedAt;

    public DateTimeOffset? Deadline { get; }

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

    public bool WallClockExceeded => this.Deadline is { } deadline && DateTimeOffset.UtcNow >= deadline;

    /// <summary>剩余墙钟；未配置上限时为 null。</summary>
    public TimeSpan? RemainingTime
    {
        get
        {
            if (this.Deadline is not { } deadline)
            {
                return null;
            }

            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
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
                WallClockMs = (long)(DateTimeOffset.UtcNow - this._startedAt).TotalMilliseconds,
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
            this.Deadline is { } deadline &&
            DateTimeOffset.UtcNow >= deadline)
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
