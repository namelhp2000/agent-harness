using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.MultiAgent;

/// <summary>策略执行上下文：持有运行 ID、预算、控制、观察者与已产生的结果。</summary>
public sealed class TeamExecutionContext
{
    private readonly List<TeamAgentResult> _results = [];
    private readonly object _resultsGate = new();
    private readonly List<TeamHandoff> _handoffs = [];
    private readonly List<TeamCheckpointMessage> _transcript = [];
    private readonly HashSet<string> _usedMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private int _agentSequence;
    private int _handoffSequence;
    private int _lastHandoffPairCount;
    private string? _lastHandoffPair;

    public TeamExecutionContext(
        TeamDefinition team,
        string runId,
        string goal,
        string? inputJson,
        ITeamAgentExecutor executor,
        ITeamRunObserver observer,
        TeamRunControl control,
        TeamCheckpointState? restored = null,
        ITeamCheckpointSink? checkpointSink = null,
        int depth = 0,
        int depthCeiling = 0)
    {
        this.Team = team;
        this.RunId = runId;
        this.Goal = goal;
        this.InputJson = inputJson;
        this.Executor = executor;
        this.Observer = observer;
        this.Control = control;
        this.Restored = restored;
        this.CheckpointSink = checkpointSink;
        this.Depth = depth;
        this.DepthCeiling = depthCeiling > 0 ? Math.Min(depthCeiling, team.MaxDepth) : team.MaxDepth;
        this.Budget = new TeamBudgetTracker(TeamBudgetSnapshot.From(team), restored?.StartedAt);
        this.Round = restored?.Round ?? 0;
        this.RoundStep = restored?.RoundStep ?? 0;
        if (restored is not null)
        {
            foreach (TeamCheckpointMember member in restored.Members)
            {
                var result = new TeamAgentResult
                {
                    AgentRunId = member.AgentRunId,
                    MemberId = member.MemberId,
                    AgentId = member.AgentId,
                    Status = Enum.TryParse(member.Status, ignoreCase: true, out TeamAgentStatus status)
                        ? status
                        : TeamAgentStatus.Completed,
                    Text = member.Text,
                    Error = member.Error,
                    ChildTeamRunId = member.ChildTeamRunId,
                    SortOrder = member.SortOrder,
                    InputTokens = member.InputTokens,
                    OutputTokens = member.OutputTokens,
                };
                this._results.Add(result);
                this._agentSequence = Math.Max(this._agentSequence, ParseSequence(member.AgentRunId));
            }

            this._handoffSequence = restored.Handoffs;
            this._transcript.AddRange(restored.Transcript);
            foreach (string memberId in restored.UsedMembers)
            {
                this._usedMembers.Add(memberId);
            }

            this.Budget.RestoreUsage(restored.AgentRuns, restored.Handoffs, restored.InputTokens, restored.OutputTokens);
            this.RestoredResults = this._results.ToList();
        }
    }

    public TeamDefinition Team { get; }

    public string RunId { get; }

    public string Goal { get; }

    public string? InputJson { get; }

    public ITeamAgentExecutor Executor { get; }

    public ITeamRunObserver Observer { get; }

    public TeamRunControl Control { get; }

    public TeamBudgetTracker Budget { get; }

    /// <summary>恢复来源；null 表示全新运行。</summary>
    public TeamCheckpointState? Restored { get; }

    /// <summary>检查点写入端；null 表示不落检查点（单测/CLI）。</summary>
    public ITeamCheckpointSink? CheckpointSink { get; }

    /// <summary>当前团队在嵌套链中的深度（顶层为 0）。</summary>
    public int Depth { get; }

    /// <summary>嵌套链上允许的最大绝对深度（根与各级 MaxDepth 取小）。</summary>
    public int DepthCeiling { get; }

    /// <summary>群聊/辩论当前轮次（0 基）。</summary>
    public int Round { get; set; }

    /// <summary>当前轮内已完成的发言/步骤数；轮内检查点恢复时从下一步继续。</summary>
    public int RoundStep { get; set; }

    /// <summary>成员结束后是否自动写检查点；群聊/辩论按轮次写，避免半轮重复。</summary>
    public bool AutoCheckpoint { get; set; } = true;

    public IReadOnlyList<TeamAgentResult> Results
    {
        get
        {
            lock (this._resultsGate)
            {
                return this._results.ToList();
            }
        }
    }

    public IReadOnlyList<TeamHandoff> Handoffs => this._handoffs;

    public IReadOnlyList<TeamCheckpointMessage> Transcript => this._transcript;

    public IReadOnlySet<string> UsedMembers => this._usedMembers;

    /// <summary>运行开始前恢复出来的成员结果快照。</summary>
    public IReadOnlyList<TeamAgentResult> RestoredResults { get; private set; } = [];

    public bool IsResumed => this.Restored is not null;

    /// <summary>登记成员结果；并行 fan-out 的多个子运行会并发写，必须串行化。</summary>
    public void AddResult(TeamAgentResult result)
    {
        lock (this._resultsGate)
        {
            this._results.Add(result);
        }
    }

    /// <summary>该成员是否已经登记过结果（并行批次补记未启动成员前用于去重）。</summary>
    public bool HasResultFor(string memberId)
    {
        lock (this._resultsGate)
        {
            return this._results.Any(item => string.Equals(item.MemberId, memberId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>登记未启动的成员（fail_fast / 团队取消），不触发执行事件。</summary>
    public void AddSkipped(TeamAgentResult result) => this.AddResult(result);

    /// <summary>把成员标记为已交接，重启恢复后不再重复委派。</summary>
    public void MarkUsed(string memberId) => this._usedMembers.Add(memberId);

    /// <summary>追加一条群聊/辩论发言，按总字符上限裁剪最旧内容。</summary>
    public void AddTranscript(string memberId, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        this._transcript.Add(new TeamCheckpointMessage { MemberId = memberId, Text = text });
        int total = this._transcript.Sum(item => item.Text.Length);
        while (total > TeamLimits.MaxTranscriptChars && this._transcript.Count > 1)
        {
            total -= this._transcript[0].Text.Length;
            this._transcript.RemoveAt(0);
        }
    }

    /// <summary>把当前进度写入检查点；并发 fan-out 时串行化，避免交错覆盖。</summary>
    public async Task SaveCheckpointAsync(CancellationToken cancellationToken = default)
    {
        if (this.CheckpointSink is null)
        {
            return;
        }

        await this._checkpointGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = new TeamCheckpointState
            {
                Strategy = this.Team.Strategy.ToString().ToLowerInvariant(),
                Round = this.Round,
                RoundStep = this.RoundStep,
                TeamFingerprint = TeamFingerprint.Compute(this.Team),
                StartedAt = this.Budget.StartedAt,
                AgentRuns = this.Budget.AgentRuns,
                Handoffs = this.Budget.Handoffs,
                InputTokens = this.Budget.InputTokens,
                OutputTokens = this.Budget.OutputTokens,
                Members = this.Results.Select(result => new TeamCheckpointMember
                {
                    MemberId = result.MemberId,
                    AgentRunId = result.AgentRunId,
                    AgentId = result.AgentId,
                    Status = result.Status.ToString().ToLowerInvariant(),
                    Text = result.Text,
                    Error = result.Error,
                    ChildTeamRunId = result.ChildTeamRunId,
                    SortOrder = result.SortOrder,
                    InputTokens = result.InputTokens,
                    OutputTokens = result.OutputTokens,
                }).ToList(),
                Transcript = this._transcript.ToList(),
                UsedMembers = this._usedMembers.ToList(),
            };
            await this.CheckpointSink.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this._checkpointGate.Release();
        }
    }

    /// <summary>成员边界自动检查点：失败不阻塞编排，只记录事件。</summary>
    private async Task TryCheckpointAsync(CancellationToken cancellationToken)
    {
        if (!this.AutoCheckpoint)
        {
            return;
        }

        try
        {
            await this.SaveCheckpointAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await this.Observer.OnEventAsync(
                "team_checkpoint_failed",
                new { runId = this.RunId, error = ex.Message },
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static int ParseSequence(string? agentRunId)
    {
        if (string.IsNullOrWhiteSpace(agentRunId))
        {
            return 0;
        }

        int index = agentRunId.LastIndexOf('-');
        return index >= 0 && int.TryParse(agentRunId[(index + 1)..], out int value) ? value : 0;
    }

    /// <summary>运行一个成员：预算检查、暂停等待、重试、超时、事件与结果登记。</summary>
    public async Task<TeamAgentResult> RunMemberAsync(
        TeamMemberDefinition member,
        string brief,
        string? parentAgentRunId = null,
        string? handoffFromMemberId = null,
        CancellationToken cancellationToken = default)
    {
        await this.Control.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        string agentRunId = $"ar-{this.RunId[(this.RunId.Length > 8 ? this.RunId.Length - 8 : 0)..]}-{Interlocked.Increment(ref this._agentSequence):00}";
        var result = new TeamAgentResult
        {
            AgentRunId = agentRunId,
            MemberId = member.MemberId,
            AgentId = member.AgentId,
            Role = member.Role,
            Status = TeamAgentStatus.Pending,
            ParentAgentRunId = parentAgentRunId,
            HandoffFromMemberId = handoffFromMemberId,
            SortOrder = member.SortOrder,
        };

        await this.Observer.OnAgentQueuedAsync(result, brief, cancellationToken).ConfigureAwait(false);

        if (!this.Budget.TryBeginAgent(out string? budgetReason))
        {
            bool wallClock = budgetReason == TeamBudgetReasons.WallClock || this.Budget.WallClockExceeded;
            result.Status = wallClock ? TeamAgentStatus.TimedOut : TeamAgentStatus.BudgetExhausted;
            result.Error = wallClock
                ? "墙钟预算已耗尽，成员未启动。"
                : $"预算已耗尽（{budgetReason}），成员未启动。";
            await this.Observer.OnEventAsync(
                "team_budget_warning",
                new { runId = this.RunId, kind = budgetReason, used = this.Budget.TotalTokens, limit = this.Budget.Budget.MaxTokens },
                cancellationToken).ConfigureAwait(false);
            // 终态事件不随取消令牌丢弃：取消/超时同样需要在运行树与审计里留下成员结果。
            await this.Observer.OnAgentFinishedAsync(result, brief, CancellationToken.None).ConfigureAwait(false);
            this.AddResult(result);
            await this.TryCheckpointAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }

        // 活跃成员登记：墙钟暂停只在“所有活跃成员都在等用户”时生效。
        using IDisposable activeAgent = this.Budget.EnterActiveAgent();
        int maxAttempts = Math.Max(1, this.Team.MaxRetries + 1);
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            result.Attempt = attempt;
            result.Status = TeamAgentStatus.Running;
            result.Error = null;
            await this.Observer.OnAgentStartedAsync(result, brief, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.Control.Token);
            // 成员超时不再用一次性 CancelAfter：等待用户期间团队墙钟会暂停，
            // 由看门狗按“有效墙钟”动态判断，避免用户思考时间把成员提前判超时。
            using var watchStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task budgetWatch = this.WatchWallClockAsync(timeoutCts, watchStop.Token);

            var stopwatch = Stopwatch.StartNew();
            TeamAgentResult executed;
            try
            {
                executed = await this.Executor.ExecuteAsync(
                    new TeamAgentExecutionContext
                    {
                        Team = this.Team,
                        Member = member,
                        RunId = this.RunId,
                        AgentRunId = agentRunId,
                        Brief = brief,
                        Budget = this.Budget,
                        ParentAgentRunId = parentAgentRunId,
                        HandoffFromMemberId = handoffFromMemberId,
                        Attempt = attempt,
                        Depth = this.Depth,
                        MaxDepthCeiling = this.DepthCeiling,
                        NestedSiblingCount = Math.Max(1, this.Team.Members.Count(item => item.Enabled && !string.IsNullOrWhiteSpace(item.TeamId))),
                    },
                    timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (this.Control.IsCancellationRequested)
            {
                stopwatch.Stop();
                executed = new TeamAgentResult
                {
                    AgentRunId = agentRunId,
                    MemberId = member.MemberId,
                    AgentId = member.AgentId,
                    Role = member.Role,
                    Status = this.Control.CancelReason == RunTerminationReasons.Timeout
                        ? TeamAgentStatus.TimedOut
                        : TeamAgentStatus.Cancelled,
                    ParentAgentRunId = parentAgentRunId,
                    HandoffFromMemberId = handoffFromMemberId,
                    Attempt = attempt,
                    SortOrder = member.SortOrder,
                };
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                executed = new TeamAgentResult
                {
                    AgentRunId = agentRunId,
                    MemberId = member.MemberId,
                    AgentId = member.AgentId,
                    Role = member.Role,
                    Status = this.Budget.WallClockExceeded ? TeamAgentStatus.TimedOut : TeamAgentStatus.Cancelled,
                    ParentAgentRunId = parentAgentRunId,
                    HandoffFromMemberId = handoffFromMemberId,
                    Attempt = attempt,
                    SortOrder = member.SortOrder,
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stopwatch.Stop();
                executed = new TeamAgentResult
                {
                    AgentRunId = agentRunId,
                    MemberId = member.MemberId,
                    AgentId = member.AgentId,
                    Role = member.Role,
                    Status = TeamAgentStatus.Failed,
                    Error = ex.Message,
                    ParentAgentRunId = parentAgentRunId,
                    HandoffFromMemberId = handoffFromMemberId,
                    Attempt = attempt,
                    SortOrder = member.SortOrder,
                };
            }
            finally
            {
                watchStop.Cancel();
                try
                {
                    await budgetWatch.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 成员已结束或运行被取消：看门狗正常退出。
                }
            }

            stopwatch.Stop();
            // 执行器可能不响应取消令牌：批次已取消后返回的“完成”不能当成成功结果，
            // 否则 fail_fast / 团队取消的运行树会出现误导性的 Completed。
            if (cancellationToken.IsCancellationRequested && executed.Status == TeamAgentStatus.Completed)
            {
                executed.Status = this.Control.IsCancellationRequested
                    ? (this.Control.CancelReason == RunTerminationReasons.Timeout
                        ? TeamAgentStatus.TimedOut
                        : TeamAgentStatus.Cancelled)
                    : TeamAgentStatus.Cancelled;
                executed.Error ??= this.Control.IsCancellationRequested
                    ? "团队运行已取消，成员结果未被采纳。"
                    : "同批成员失败（fail_fast），本成员结果未被采纳。";
            }

            executed.Attempt = attempt;
            executed.DurationMs = (long)stopwatch.Elapsed.TotalMilliseconds;
            this.Budget.AddUsage(executed.InputTokens, executed.OutputTokens);

            bool retryable = executed.Status == TeamAgentStatus.Failed &&
                             attempt + 1 < maxAttempts &&
                             !this.Control.IsCancellationRequested &&
                             this.Budget.StopReason is null;
            if (retryable)
            {
                await this.Observer.OnEventAsync(
                    "team_agent_retry",
                    new { runId = this.RunId, agentRunId, memberId = member.MemberId, attempt = attempt + 1, error = executed.Error },
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            result = executed;
            break;
        }

        // 终态事件不随取消令牌丢弃：取消/超时同样需要在运行树与审计里留下成员结果。
        await this.Observer.OnAgentFinishedAsync(result, brief, CancellationToken.None).ConfigureAwait(false);
        this.AddResult(result);
        await this.TryCheckpointAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// 墙钟看门狗：按“有效墙钟”轮询，等待用户期间不取消成员。
    /// 替代一次性 CancelAfter，避免用户思考 6 秒就让 5 秒预算的成员超时。
    /// </summary>
    private async Task WatchWallClockAsync(CancellationTokenSource timeoutCts, CancellationToken stopToken)
    {
        if (this.Budget.RemainingTime is null)
        {
            return;
        }

        TimeSpan poll = TimeSpan.FromMilliseconds(200);
        while (!timeoutCts.IsCancellationRequested && !stopToken.IsCancellationRequested)
        {
            TimeSpan? remaining = this.Budget.RemainingTime;
            if (remaining is null)
            {
                return;
            }

            if (remaining <= TimeSpan.Zero)
            {
                timeoutCts.Cancel();
                return;
            }

            TimeSpan delay = remaining < poll ? remaining.Value : poll;
            try
            {
                await Task.Delay(delay, stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 登记一次交接：校验自交、监督者回流、重复目标、交接环与载荷大小；
    /// 通过后状态为 Pending，等待接受/拒绝。
    /// </summary>
    public async Task<TeamHandoff?> RegisterHandoffAsync(
        TeamMemberDefinition from,
        TeamMemberDefinition to,
        string reason,
        string brief,
        string? payloadJson = null,
        CancellationToken cancellationToken = default)
    {
        TeamMemberDefinition? supervisor = this.Team.ResolveSupervisor();
        if (string.Equals(from.MemberId, to.MemberId, StringComparison.OrdinalIgnoreCase) ||
            (supervisor is not null && string.Equals(to.MemberId, supervisor.MemberId, StringComparison.OrdinalIgnoreCase)))
        {
            await this.Observer.OnEventAsync(
                "error",
                new { runId = this.RunId, code = "handoff_self", message = $"禁止交接给自身或监督者（{to.MemberId}）。" },
                cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(payloadJson) && payloadJson.Length > TeamLimits.MaxHandoffPayloadChars)
        {
            await this.Observer.OnEventAsync(
                "error",
                new
                {
                    runId = this.RunId,
                    code = "handoff_payload_too_large",
                    message = $"交接上下文包 {payloadJson.Length} 字符，超过上限 {TeamLimits.MaxHandoffPayloadChars}。",
                },
                cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (this._handoffs.Any(item =>
                item.Status != TeamHandoffStatus.Rejected &&
                string.Equals(item.ToMemberId, to.MemberId, StringComparison.OrdinalIgnoreCase)))
        {
            await this.Observer.OnEventAsync(
                "error",
                new { runId = this.RunId, code = "handoff_duplicate_target", message = $"成员 {to.MemberId} 已接受过交接，禁止重复委派。" },
                cancellationToken).ConfigureAwait(false);
            return null;
        }

        string pair = from.MemberId + "->" + to.MemberId;
        if (string.Equals(pair, this._lastHandoffPair, StringComparison.OrdinalIgnoreCase))
        {
            this._lastHandoffPairCount++;
        }
        else
        {
            this._lastHandoffPair = pair;
            this._lastHandoffPairCount = 1;
        }

        if (this._lastHandoffPairCount > 3)
        {
            await this.Observer.OnEventAsync(
                "error",
                new { runId = this.RunId, code = "handoff_loop", message = $"检测到交接环：{pair} 连续 {this._lastHandoffPairCount} 次。" },
                cancellationToken).ConfigureAwait(false);
            return null;
        }

        string resolvedBrief = brief;
        if (resolvedBrief.Length > TeamLimits.MaxHandoffBriefChars)
        {
            resolvedBrief = resolvedBrief[..TeamLimits.MaxHandoffBriefChars] + "…";
            await this.Observer.OnEventAsync(
                "team_handoff_truncated",
                new { runId = this.RunId, from = from.MemberId, to = to.MemberId, limit = TeamLimits.MaxHandoffBriefChars },
                cancellationToken).ConfigureAwait(false);
        }

        var handoff = new TeamHandoff(
            $"ho-{this.RunId[(this.RunId.Length > 8 ? this.RunId.Length - 8 : 0)..]}-{++this._handoffSequence:00}",
            this.RunId,
            from.MemberId,
            to.MemberId,
            reason,
            resolvedBrief,
            TeamHandoffStatus.Pending,
            DateTimeOffset.UtcNow,
            null,
            payloadJson);
        this._handoffs.Add(handoff);
        await this.Observer.OnHandoffAsync(handoff, cancellationToken).ConfigureAwait(false);
        return handoff;
    }

    /// <summary>接受交接：接受后才启动目标成员，拒绝时由策略回退。</summary>
    public async Task<TeamHandoff> AcceptHandoffAsync(TeamHandoff handoff, CancellationToken cancellationToken = default)
    {
        TeamHandoff accepted = handoff with { Status = TeamHandoffStatus.Accepted };
        this.ReplaceHandoff(accepted);
        await this.Observer.OnHandoffAsync(accepted, cancellationToken).ConfigureAwait(false);
        return accepted;
    }

    /// <summary>交接终态：目标成员完成后标记 Completed，失败/取消标记 Rejected。</summary>
    public async Task CompleteHandoffAsync(
        TeamHandoff handoff,
        TeamHandoffStatus status,
        CancellationToken cancellationToken = default)
    {
        TeamHandoff completed = handoff with { Status = status, CompletedAt = DateTimeOffset.UtcNow };
        this.ReplaceHandoff(completed);
        await this.Observer.OnHandoffAsync(completed, cancellationToken).ConfigureAwait(false);
    }

    private void ReplaceHandoff(TeamHandoff handoff)
    {
        int index = this._handoffs.FindIndex(item => string.Equals(item.Id, handoff.Id, StringComparison.Ordinal));
        if (index >= 0)
        {
            this._handoffs[index] = handoff;
        }
        else
        {
            this._handoffs.Add(handoff);
        }
    }

    /// <summary>构造隔离简报：只包含目标、显式输入、前序结果摘要，不回灌父会话全文。</summary>
    public string BuildBrief(TeamMemberDefinition member, IEnumerable<TeamAgentResult>? prior = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## 团队任务简报");
        builder.Append("目标：").AppendLine(this.Goal);
        builder.Append("你的成员标识：").Append(member.MemberId)
            .Append("；Agent：").Append(member.AgentId)
            .Append("；角色：").Append(member.Role.ToString().ToLowerInvariant()).AppendLine();
        if (!string.IsNullOrWhiteSpace(member.Instructions))
        {
            builder.AppendLine("成员附加要求：");
            builder.AppendLine(member.Instructions);
        }

        if (!string.IsNullOrWhiteSpace(this.InputJson))
        {
            builder.AppendLine("显式输入（仅这些内容对你可见）：");
            builder.AppendLine(this.InputJson);
        }

        if (prior is not null)
        {
            var items = prior.Where(item => item.Status == TeamAgentStatus.Completed && !string.IsNullOrWhiteSpace(item.Text)).ToList();
            if (items.Count > 0)
            {
                builder.AppendLine("前序成员结果摘要（不是完整对话）：");
                foreach (TeamAgentResult item in items)
                {
                    builder.Append("- ").Append(item.MemberId).Append("：")
                        .AppendLine(Truncate(item.Text!, 1200));
                }
            }
        }

        builder.AppendLine("## 输出要求");
        builder.AppendLine("只输出你负责的最终结果，不要复述团队历史；不要假设你看到了其他成员的工具调用或父会话内容。");
        builder.AppendLine("如果需要其他成员继续，请在结论中明确写出建议的下一步（由编排器决定是否交接）。");
        return builder.ToString();
    }

    /// <summary>监督者决策简报：包含成员名册与已产生结果，要求输出严格 JSON。</summary>
    public string BuildSupervisorBrief(TeamMemberDefinition supervisor, IReadOnlyList<TeamAgentResult> prior, int handoffsLeft)
    {
        var builder = new StringBuilder();
        builder.AppendLine("## 你是团队监督者");
        builder.Append("团队目标：").AppendLine(this.Goal);
        builder.AppendLine("可用成员（只能选择这些 memberId）：");
        foreach (TeamMemberDefinition member in this.Team.Members.Where(item => item.Enabled))
        {
            builder.Append("- ").Append(member.MemberId)
                .Append(" | ").Append(member.Name)
                .Append(" | agent=").Append(member.AgentId)
                .Append(" | role=").Append(member.Role.ToString().ToLowerInvariant())
                .AppendLine();
        }

        builder.Append("剩余交接次数：").AppendLine(Math.Max(0, handoffsLeft).ToString());
        if (prior.Count > 0)
        {
            builder.AppendLine("已产生结果：");
            foreach (TeamAgentResult item in prior)
            {
                builder.Append("- ").Append(item.MemberId).Append("（").Append(item.Status.ToString().ToLowerInvariant()).Append("）：")
                    .AppendLine(Truncate(item.Text ?? item.Error ?? "(无输出)", 800));
            }
        }

        builder.AppendLine("## 输出格式（必须是单个 JSON 对象，不要 Markdown 代码块）");
        builder.AppendLine("{\"action\":\"delegate\",\"memberId\":\"成员标识\",\"reason\":\"为什么选择他\",\"brief\":\"给该成员的自包含任务简报\",\"context\":{\"可选\":\"结构化上下文\"}}");
        builder.AppendLine("或 {\"action\":\"finish\",\"summary\":\"面向用户的最终汇总\"}");
        builder.AppendLine("不确定时选择 delegate；没有合适成员或已经满足目标时选择 finish。");
        return builder.ToString();
    }

    /// <summary>群聊/辩论简报：共享转录有界，只要求当前发言者输出本轮观点。</summary>
    public string BuildChatBrief(
        TeamMemberDefinition member,
        int round,
        int maxRounds,
        string? stance = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine(this.Team.Strategy == TeamStrategy.Debate ? "## 团队辩论" : "## 团队群聊");
        builder.Append("团队目标：").AppendLine(this.Goal);
        builder.Append("当前轮次：").Append(round + 1).Append('/').AppendLine(Math.Max(1, maxRounds).ToString());
        builder.Append("你的成员标识：").Append(member.MemberId)
            .Append("；角色：").Append(member.Role.ToString().ToLowerInvariant()).AppendLine();
        if (!string.IsNullOrWhiteSpace(stance))
        {
            builder.Append("你的立场：").AppendLine(stance);
        }

        if (!string.IsNullOrWhiteSpace(member.Instructions))
        {
            builder.AppendLine("成员附加要求：");
            builder.AppendLine(member.Instructions);
        }

        if (!string.IsNullOrWhiteSpace(this.InputJson))
        {
            builder.AppendLine("显式输入（仅这些内容对你可见）：");
            builder.AppendLine(this.InputJson);
        }

        if (this._transcript.Count > 0)
        {
            builder.AppendLine("已有发言（按时间顺序，已按长度裁剪）：");
            foreach (TeamCheckpointMessage message in this._transcript)
            {
                builder.Append("- ").Append(message.MemberId).Append("：").AppendLine(Truncate(message.Text, 1200));
            }
        }
        else
        {
            builder.AppendLine("你首先发言。");
        }

        builder.AppendLine("## 输出要求");
        builder.AppendLine("只输出本轮发言，不要复述完整历史；给出明确观点、理由与可执行的下一步。");
        builder.AppendLine("如果团队已经达成最终结论，请在最后一行写 [[FINAL]] 并给出结论。");
        return builder.ToString();
    }

    /// <summary>解析监督者输出；无法解析返回 null，由策略回退确定性选择。</summary>
    public static SupervisorDecision? ParseSupervisorDecision(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int start = text.IndexOf('{', StringComparison.Ordinal);
        int end = text.LastIndexOf('}', StringComparison.Ordinal);
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(text[start..(end + 1)]);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("action", out JsonElement actionElement) ||
                actionElement.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string action = (actionElement.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            string? memberId = null;
            if (root.TryGetProperty("memberId", out JsonElement memberElement) && memberElement.ValueKind == JsonValueKind.String)
            {
                memberId = memberElement.GetString();
            }
            else if (root.TryGetProperty("member_id", out JsonElement snakeElement) && snakeElement.ValueKind == JsonValueKind.String)
            {
                memberId = snakeElement.GetString();
            }

            return new SupervisorDecision(
                action,
                memberId,
                ReadString(root, "reason"),
                ReadString(root, "brief"),
                ReadString(root, "summary"),
                ReadRawObject(root, "context") ?? ReadRawObject(root, "payload"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>汇总为结构化结果；状态由策略给出。</summary>
    public TeamRunResult BuildResult(TeamRunStatus status, string? error = null, string? summary = null)
    {
        TeamUsage usage = this.Budget.Snapshot();
        IReadOnlyList<TeamAgentResult> results = this.Results;
        string? resolvedSummary = summary;
        if (string.IsNullOrWhiteSpace(resolvedSummary))
        {
            resolvedSummary = this.Team.Strategy == TeamStrategy.Sequential
                ? results.LastOrDefault(item => item.Status == TeamAgentStatus.Completed)?.Text
                : string.Join(
                    "\n",
                    results
                        .Where(item => !string.IsNullOrWhiteSpace(item.Text))
                        .Select(item => $"【{item.MemberId}】{Truncate(item.Text!, 800)}"));
        }

        return new TeamRunResult
        {
            RunId = this.RunId,
            Status = status,
            Summary = resolvedSummary,
            Error = error,
            Outputs = results,
            Handoffs = this._handoffs.ToList(),
            Usage = usage,
            CancelReason = this.Control.CancelReason,
        };
    }

    /// <summary>根据成员状态与失败策略推导终态。</summary>
    public TeamRunStatus ResolveStatus(bool failFastTriggered, out string? error)
    {
        error = null;
        IReadOnlyList<TeamAgentResult> results = this.Results;
        if (this.Control.IsCancellationRequested)
        {
            if (this.Control.CancelReason == RunTerminationReasons.Timeout || this.Budget.WallClockExceeded)
            {
                error = "团队运行超过墙钟预算。";
                return TeamRunStatus.TimedOut;
            }

            error = "团队运行已取消。";
            return TeamRunStatus.Cancelled;
        }

        if (this.Budget.StopReason == TeamBudgetReasons.WallClock ||
            (this.Budget.WallClockExceeded && results.Any(item => item.Status == TeamAgentStatus.TimedOut)))
        {
            error = "团队运行超过墙钟预算。";
            return TeamRunStatus.TimedOut;
        }

        if (this.Budget.StopReason is not null &&
            results.Any(item => item.Status is TeamAgentStatus.BudgetExhausted or TeamAgentStatus.TimedOut))
        {
            error = $"预算耗尽（{this.Budget.StopReason}）。";
            return TeamRunStatus.BudgetExhausted;
        }

        int completed = results.Count(item => item.Status == TeamAgentStatus.Completed);
        int failed = results.Count(item =>
            item.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut or TeamAgentStatus.BudgetExhausted);
        if (failFastTriggered && failed > 0)
        {
            error = results.FirstOrDefault(item => item.Status == TeamAgentStatus.Failed)?.Error ?? "成员执行失败（fail_fast）。";
            return TeamRunStatus.Failed;
        }

        if (failed == 0 && results.Count > 0)
        {
            return TeamRunStatus.Completed;
        }

        if (completed > 0)
        {
            error = $"{failed} 个成员失败，已按 continue 策略保留部分结果。";
            return TeamRunStatus.Partial;
        }

        error ??= "全部成员失败。";
        return TeamRunStatus.Failed;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static string? ReadRawObject(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement element) &&
           element.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String
            ? element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText()
            : null;

    private static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..maxChars] + "…";
}

/// <summary>编排策略接口：新增群聊/辩论只需实现并注册，不改运行模型。</summary>
public interface ITeamStrategy
{
    TeamStrategy Strategy { get; }

    Task<TeamRunResult> ExecuteAsync(TeamExecutionContext context, CancellationToken cancellationToken = default);
}

/// <summary>策略注册表：默认三种，可按名称覆盖/扩展。</summary>
public sealed class TeamStrategyRegistry
{
    private readonly Dictionary<TeamStrategy, ITeamStrategy> _strategies = [];

    public TeamStrategyRegistry()
    {
        this.Register(new SequentialTeamStrategy());
        this.Register(new ParallelTeamStrategy());
        this.Register(new SupervisorTeamStrategy());
        this.Register(new GroupChatTeamStrategy());
        this.Register(new DebateTeamStrategy());
    }

    public void Register(ITeamStrategy strategy) => this._strategies[strategy.Strategy] = strategy;

    public ITeamStrategy Resolve(TeamStrategy strategy)
        => this._strategies.TryGetValue(strategy, out ITeamStrategy? registered)
            ? registered
            : throw new InvalidOperationException($"未注册的团队策略：{strategy}。");
}

/// <summary>顺序管线：按 SortOrder 依次执行，前一成员结果作为后一成员的显式摘要。</summary>
public sealed class SequentialTeamStrategy : ITeamStrategy
{
    public TeamStrategy Strategy => TeamStrategy.Sequential;

    public async Task<TeamRunResult> ExecuteAsync(TeamExecutionContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TeamMemberDefinition> members = context.Team.ExecutableMembers
            .OrderBy(member => member.SortOrder)
            .ThenBy(member => member.MemberId, StringComparer.Ordinal)
            .ToList();
        if (members.Count == 0)
        {
            return context.BuildResult(TeamRunStatus.Failed, "团队没有可执行成员。");
        }

        var prior = new List<TeamAgentResult>(context.RestoredResults);
        HashSet<string> completedMembers = context.RestoredResults
            .Where(item => item.Status == TeamAgentStatus.Completed)
            .Select(item => item.MemberId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        await context.Observer.OnEventAsync(
            "team_run_start",
            new
            {
                runId = context.RunId,
                teamId = context.Team.Id,
                strategy = context.Team.Strategy.ToString().ToLowerInvariant(),
                resumed = context.IsResumed,
                restored = completedMembers.Count,
                members = members.Select(item => new { memberId = item.MemberId, agentId = item.AgentId, role = item.Role.ToString().ToLowerInvariant() }).ToList(),
            },
            cancellationToken).ConfigureAwait(false);

        foreach (TeamMemberDefinition member in members)
        {
            await context.Control.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
            if (context.Control.IsCancellationRequested)
            {
                break;
            }

            if (completedMembers.Contains(member.MemberId))
            {
                // 已完成的成员有副作用，恢复时不得重复执行。
                continue;
            }

            string brief = context.BuildBrief(member, prior);
            TeamAgentResult result = await context.RunMemberAsync(member, brief, cancellationToken: cancellationToken).ConfigureAwait(false);
            prior.Add(result);

            if (result.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut &&
                context.Team.FailurePolicy == TeamFailurePolicy.FailFast)
            {
                MarkRemainingSkipped(context, members, member);
                TeamRunStatus status = context.ResolveStatus(failFastTriggered: true, out string? error);
                return context.BuildResult(status, error);
            }

            if (result.Status == TeamAgentStatus.BudgetExhausted)
            {
                break;
            }
        }

        TeamRunStatus final = context.ResolveStatus(failFastTriggered: false, out string? failure);
        return context.BuildResult(final, failure);
    }

    private static void MarkRemainingSkipped(
        TeamExecutionContext context,
        IReadOnlyList<TeamMemberDefinition> members,
        TeamMemberDefinition failed)
    {
        int index = members.ToList().FindIndex(item => string.Equals(item.MemberId, failed.MemberId, StringComparison.OrdinalIgnoreCase));
        for (int i = index + 1; i < members.Count; i++)
        {
            var skipped = new TeamAgentResult
            {
                AgentRunId = $"ar-skipped-{i:00}",
                MemberId = members[i].MemberId,
                AgentId = members[i].AgentId,
                Role = members[i].Role,
                Status = TeamAgentStatus.Skipped,
                Error = "前序成员失败（fail_fast），本成员未启动。",
                SortOrder = members[i].SortOrder,
            };
            context.AddSkipped(skipped);
        }
    }
}

/// <summary>并行 fan-out/fan-in：受 MaxConcurrency 限制；fail_fast 时取消同批其余成员。</summary>
public sealed class ParallelTeamStrategy : ITeamStrategy
{
    public TeamStrategy Strategy => TeamStrategy.Parallel;

    public async Task<TeamRunResult> ExecuteAsync(TeamExecutionContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TeamMemberDefinition> allMembers = context.Team.ExecutableMembers
            .OrderBy(member => member.SortOrder)
            .ThenBy(member => member.MemberId, StringComparer.Ordinal)
            .ToList();
        HashSet<string> completedMembers = context.RestoredResults
            .Where(item => item.Status == TeamAgentStatus.Completed)
            .Select(item => item.MemberId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<TeamMemberDefinition> members = allMembers
            .Where(member => !completedMembers.Contains(member.MemberId))
            .ToList();
        if (allMembers.Count == 0)
        {
            return context.BuildResult(TeamRunStatus.Failed, "团队没有可执行成员。");
        }

        await context.Observer.OnEventAsync(
            "team_run_start",
            new
            {
                runId = context.RunId,
                teamId = context.Team.Id,
                strategy = "parallel",
                resumed = context.IsResumed,
                restored = completedMembers.Count,
                concurrency = Math.Max(1, context.Budget.Budget.MaxConcurrency),
                members = allMembers.Select(item => new { memberId = item.MemberId, agentId = item.AgentId, role = item.Role.ToString().ToLowerInvariant() }).ToList(),
            },
            cancellationToken).ConfigureAwait(false);

        using var failFastCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Control.Token);
        using var gate = new SemaphoreSlim(Math.Max(1, context.Budget.Budget.MaxConcurrency));
        int failFastTriggered = 0;

        Task[] tasks = members.Select(member => RunOneAsync(member)).ToArray();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 调度层取消（fail_fast / 团队取消）：成员结果已由 RunMemberAsync 或补记逻辑登记，
            // 这里不再让取消异常冒泡，否则终态会被误判为 cancelled 并丢失 fail_fast 语义。
        }

        TeamRunStatus final = context.ResolveStatus(Volatile.Read(ref failFastTriggered) == 1, out string? error);
        return context.BuildResult(final, error);

        async Task RunOneAsync(TeamMemberDefinition member)
        {
            bool acquired = false;
            try
            {
                await gate.WaitAsync(failFastCts.Token).ConfigureAwait(false);
                acquired = true;
                await context.Control.WaitWhilePausedAsync(failFastCts.Token).ConfigureAwait(false);
                string brief = context.BuildBrief(member);
                TeamAgentResult result = await context.RunMemberAsync(member, brief, cancellationToken: failFastCts.Token).ConfigureAwait(false);
                if (result.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut &&
                    context.Team.FailurePolicy == TeamFailurePolicy.FailFast)
                {
                    Interlocked.Exchange(ref failFastTriggered, 1);
                    failFastCts.Cancel();
                }
            }
            catch (OperationCanceledException)
            {
                // fail_fast 或团队取消：未启动的成员必须补记结果，否则运行树里会凭空少成员。
                if (!context.HasResultFor(member.MemberId))
                {
                    bool cancelled = context.Control.IsCancellationRequested;
                    context.AddSkipped(new TeamAgentResult
                    {
                        AgentRunId = $"ar-skipped-{member.MemberId}",
                        MemberId = member.MemberId,
                        AgentId = member.AgentId,
                        Role = member.Role,
                        Status = cancelled ? TeamAgentStatus.Cancelled : TeamAgentStatus.Skipped,
                        Error = cancelled
                            ? "团队运行已取消，成员未启动。"
                            : "同批成员失败（fail_fast），本成员未启动。",
                        SortOrder = member.SortOrder,
                    });
                }
            }
            finally
            {
                if (acquired)
                {
                    gate.Release();
                }
            }
        }
    }
}

/// <summary>
/// 监督者 + 交接：监督者每轮输出结构化决策（delegate/finish），策略执行成员并把结果回传给监督者。
/// 解析失败时回退到确定性成员选择，保证 mock/离线环境也能完整跑通。
/// </summary>
public sealed class SupervisorTeamStrategy : ITeamStrategy
{
    public TeamStrategy Strategy => TeamStrategy.Supervisor;

    public async Task<TeamRunResult> ExecuteAsync(TeamExecutionContext context, CancellationToken cancellationToken = default)
    {
        TeamMemberDefinition? supervisor = context.Team.ResolveSupervisor();
        if (supervisor is null)
        {
            return context.BuildResult(TeamRunStatus.Failed, "监督者策略缺少可用成员。");
        }

        IReadOnlyList<TeamMemberDefinition> workers = context.Team.Members
            .Where(member => member.Enabled && !string.Equals(member.MemberId, supervisor.MemberId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(member => member.SortOrder)
            .ThenBy(member => member.MemberId, StringComparer.Ordinal)
            .ToList();
        if (workers.Count == 0)
        {
            return context.BuildResult(TeamRunStatus.Failed, "监督者策略没有可交接的 worker 成员。");
        }

        await context.Observer.OnEventAsync(
            "team_run_start",
            new
            {
                runId = context.RunId,
                teamId = context.Team.Id,
                strategy = "supervisor",
                supervisor = supervisor.MemberId,
                resumed = context.IsResumed,
                restored = context.RestoredResults.Count,
                members = context.Team.Members
                    .Where(item => item.Enabled)
                    .Select(item => new { memberId = item.MemberId, agentId = item.AgentId, role = item.Role.ToString().ToLowerInvariant() })
                    .ToList(),
            },
            cancellationToken).ConfigureAwait(false);

        var prior = new List<TeamAgentResult>(context.RestoredResults);
        var used = new HashSet<string>(context.UsedMembers, StringComparer.OrdinalIgnoreCase);
        foreach (TeamAgentResult restored in context.RestoredResults.Where(item => item.Status == TeamAgentStatus.Completed))
        {
            used.Add(restored.MemberId);
        }

        string? finalSummary = null;
        TeamAgentResult? lastSupervisor = null;

        for (int round = context.Round; round <= Math.Max(1, context.Budget.Budget.MaxHandoffs + 1); round++)
        {
            await context.Control.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
            if (context.Control.IsCancellationRequested || context.Budget.StopReason is not null)
            {
                break;
            }

            int handoffsLeft = context.Budget.Budget.MaxHandoffs <= 0
                ? int.MaxValue
                : Math.Max(0, context.Budget.Budget.MaxHandoffs - context.Budget.Handoffs);
            string supervisorBrief = context.BuildSupervisorBrief(supervisor, prior, handoffsLeft);
            lastSupervisor = await context.RunMemberAsync(
                supervisor,
                supervisorBrief,
                parentAgentRunId: prior.LastOrDefault()?.AgentRunId,
                handoffFromMemberId: prior.LastOrDefault()?.MemberId,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (lastSupervisor.Status != TeamAgentStatus.Completed)
            {
                if (context.Team.FailurePolicy == TeamFailurePolicy.FailFast)
                {
                    TeamRunStatus failed = context.ResolveStatus(failFastTriggered: true, out string? error);
                    return context.BuildResult(failed, error);
                }

                break;
            }

            SupervisorDecision? decision = TeamExecutionContext.ParseSupervisorDecision(lastSupervisor.Text);
            TeamMemberDefinition? target = ResolveTarget(decision, workers, used);
            bool wantsDelegate = decision is not null && !decision.IsFinish;
            bool fallbackTarget = false;

            if (decision is { IsFinish: true })
            {
                finalSummary = decision.Summary;
                break;
            }

            if (decision is null)
            {
                await context.Observer.OnEventAsync(
                    "error",
                    new
                    {
                        runId = context.RunId,
                        code = "supervisor_decision_invalid",
                        message = "监督者输出不是合法 JSON 决策，已回退到确定性成员选择。",
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            // 解析失败或指定成员不可用：回退到尚未使用的成员；全部用过则结束。
            if (target is null)
            {
                fallbackTarget = true;
                if (wantsDelegate)
                {
                    await context.Observer.OnEventAsync(
                        "error",
                        new
                        {
                            runId = context.RunId,
                            code = "handoff_target_invalid",
                            message = $"监督者选择了不可用成员 '{decision?.MemberId}'，已回退到确定性选择。",
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                target = workers.FirstOrDefault(member => !used.Contains(member.MemberId));
                if (target is null)
                {
                    finalSummary = BuildFallbackSummary(prior);
                    break;
                }
            }

            if (!context.Budget.TryBeginHandoff(out string? handoffBudget))
            {
                finalSummary = BuildFallbackSummary(prior);
                TeamRunStatus budgetStatus = context.Budget.StopReason == TeamBudgetReasons.Handoffs
                    ? TeamRunStatus.BudgetExhausted
                    : context.ResolveStatus(failFastTriggered: false, out _);
                return context.BuildResult(budgetStatus, $"交接预算耗尽（{handoffBudget}）。", finalSummary);
            }

            string brief = string.IsNullOrWhiteSpace(decision?.Brief)
                ? context.BuildBrief(target, prior)
                : decision!.Brief!;
            TeamHandoff? handoff = await context.RegisterHandoffAsync(
                    supervisor,
                    target,
                    fallbackTarget ? "监督者未选择可用成员，编排器回退选择" : decision?.Reason ?? "监督者选择",
                    brief,
                    decision?.ContextJson,
                    cancellationToken)
                .ConfigureAwait(false);
            if (handoff is null)
            {
                finalSummary = BuildFallbackSummary(prior);
                break;
            }

            TeamHandoff accepted = await context.AcceptHandoffAsync(handoff, cancellationToken).ConfigureAwait(false);
            used.Add(target.MemberId);
            context.MarkUsed(target.MemberId);
            context.Round = round + 1;
            TeamAgentResult workerResult = await context.RunMemberAsync(
                target,
                brief,
                parentAgentRunId: lastSupervisor.AgentRunId,
                handoffFromMemberId: supervisor.MemberId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            prior.Add(workerResult);
            await context.CompleteHandoffAsync(
                accepted,
                workerResult.Status == TeamAgentStatus.Completed ? TeamHandoffStatus.Completed : TeamHandoffStatus.Rejected,
                CancellationToken.None).ConfigureAwait(false);

            if (workerResult.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut &&
                context.Team.FailurePolicy == TeamFailurePolicy.FailFast)
            {
                TeamRunStatus failed = context.ResolveStatus(failFastTriggered: true, out string? error);
                return context.BuildResult(failed, error);
            }
        }

        finalSummary ??= BuildFallbackSummary(prior);
        TeamRunStatus status = context.ResolveStatus(failFastTriggered: false, out string? failure);
        if (status == TeamRunStatus.Completed && context.Budget.StopReason == TeamBudgetReasons.Handoffs)
        {
            status = TeamRunStatus.BudgetExhausted;
            failure = "交接次数达到上限。";
        }

        return context.BuildResult(status, failure, finalSummary);
    }

    private static TeamMemberDefinition? ResolveTarget(
        SupervisorDecision? decision,
        IReadOnlyList<TeamMemberDefinition> workers,
        HashSet<string> used)
    {
        string? memberId = decision?.MemberId;
        if (string.IsNullOrWhiteSpace(memberId))
        {
            return null;
        }

        TeamMemberDefinition? target = workers.FirstOrDefault(member =>
            string.Equals(member.MemberId, memberId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(member.AgentId, memberId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(member.Name, memberId, StringComparison.OrdinalIgnoreCase));

        // 已交接过的成员不再接受显式选择，交由编排器回退到未使用成员，避免重复交接消耗预算。
        return target is not null && !used.Contains(target.MemberId) ? target : null;
    }

    private static string BuildFallbackSummary(IReadOnlyList<TeamAgentResult> prior)
        => string.Join(
            "\n",
            prior.Where(item => !string.IsNullOrWhiteSpace(item.Text))
                .Select(item => $"【{item.MemberId}】{Truncate(item.Text!, 800)}"));

    private static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..maxChars] + "…";
}

/// <summary>群聊/辩论共用的小工具：轮次边界、终止标记与转录汇总。</summary>
internal static class TeamChatSupport
{
    public static int ClampRounds(int configured)
        => Math.Clamp(configured <= 0 ? 3 : configured, 1, TeamLimits.MaxRoundsUpperBound);

    public static bool IsTermination(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // 只看最后一行：成员简报/提示词可能被模型回显，不能在全文里误判终止标记。
        string lastLine = text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? string.Empty;
        return lastLine.EndsWith("[[FINAL]]", StringComparison.OrdinalIgnoreCase) ||
               lastLine.StartsWith("FINAL:", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("已达成共识", StringComparison.OrdinalIgnoreCase) ||
               lastLine.Contains("结论已明确", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildSummary(IReadOnlyList<TeamCheckpointMessage> transcript, int maxChars = 1600)
    {
        if (transcript.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (TeamCheckpointMessage message in transcript)
        {
            builder.Append("【").Append(message.MemberId).Append("】").AppendLine(message.Text);
            if (builder.Length >= maxChars)
            {
                break;
            }
        }

        return builder.Length <= maxChars ? builder.ToString() : builder.ToString(0, maxChars) + "…";
    }

    /// <summary>把发言规范化为可比较的摘要：忽略空白与标点，避免格式差异掩盖重复内容。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
            }
        }

        string normalized = builder.ToString();
        return normalized.Length <= 512
            ? normalized
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    /// <summary>轮内/轮次边界写检查点；失败只记录事件，不阻塞群聊/辩论继续。</summary>
    public static async Task SaveCheckpointSafeAsync(TeamExecutionContext context)
    {
        try
        {
            await context.SaveCheckpointAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Observer.OnEventAsync(
                "team_checkpoint_failed",
                new { runId = context.RunId, error = ex.Message },
                CancellationToken.None).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// 群聊：有界轮次 + 确定性发言者选择（按 SortOrder 轮转）+ 终止标记。
/// 共享转录按长度裁剪；每轮结束写检查点，恢复时不会重复已完成轮次。
/// </summary>
public sealed class GroupChatTeamStrategy : ITeamStrategy
{
    public TeamStrategy Strategy => TeamStrategy.GroupChat;

    public async Task<TeamRunResult> ExecuteAsync(TeamExecutionContext context, CancellationToken cancellationToken = default)
    {
        context.AutoCheckpoint = false;
        IReadOnlyList<TeamMemberDefinition> members = context.Team.ExecutableMembers
            .OrderBy(member => member.SortOrder)
            .ThenBy(member => member.MemberId, StringComparer.Ordinal)
            .ToList();
        if (members.Count < 2)
        {
            return context.BuildResult(TeamRunStatus.Failed, "群聊策略至少需要两个可执行成员。");
        }

        int maxRounds = TeamChatSupport.ClampRounds(context.Team.MaxRounds);
        int startRound = Math.Clamp(context.Round, 0, maxRounds);
        int startStep = startRound == context.Round ? Math.Clamp(context.RoundStep, 0, members.Count) : 0;
        var prior = new List<TeamAgentResult>(context.RestoredResults);
        await context.Observer.OnEventAsync(
            "team_run_start",
            new
            {
                runId = context.RunId,
                teamId = context.Team.Id,
                strategy = "groupchat",
                maxRounds,
                startRound,
                startStep,
                resumed = context.IsResumed,
                members = members.Select(item => new { memberId = item.MemberId, agentId = item.AgentId, role = item.Role.ToString().ToLowerInvariant() }).ToList(),
            },
            cancellationToken).ConfigureAwait(false);

        bool terminated = false;
        bool budgetStopped = false;
        int invalidStreak = 0;
        int repeatStreak = 0;
        string? terminalReason = null;
        var lastUtterance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (TeamCheckpointMessage message in context.Transcript)
        {
            lastUtterance[message.MemberId] = TeamChatSupport.Normalize(message.Text);
        }

        for (int round = startRound; round < maxRounds; round++)
        {
            await context.Control.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
            if (context.Control.IsCancellationRequested)
            {
                break;
            }

            // 轮次边界前置预算检查：避免“已经开始一轮”才发现预算耗尽。
            string? roundBudget = context.Budget.CheckBudget();
            if (roundBudget is not null)
            {
                budgetStopped = true;
                await context.Observer.OnEventAsync(
                    "team_round_budget",
                    new
                    {
                        runId = context.RunId,
                        round,
                        reason = roundBudget,
                        used = context.Budget.TotalTokens,
                        limit = context.Budget.Budget.MaxTokens,
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            context.Round = round;
            // 发言顺序按轮次轮转，避免固定首位成员长期占用话语权。
            int offset = members.Count == 0 ? 0 : round % members.Count;
            for (int step = 0; step < members.Count; step++)
            {
                if (round == startRound && step < startStep)
                {
                    // 恢复：同一轮内已完成的发言不再重复执行，避免重复副作用。
                    continue;
                }

                await context.Control.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
                if (context.Control.IsCancellationRequested || context.Budget.StopReason is not null)
                {
                    break;
                }

                TeamMemberDefinition member = members[(offset + step) % members.Count];
                string brief = context.BuildChatBrief(member, round, maxRounds);
                TeamAgentResult result = await context.RunMemberAsync(member, brief, cancellationToken: cancellationToken).ConfigureAwait(false);
                prior.Add(result);

                if (result.Status == TeamAgentStatus.Completed && !string.IsNullOrWhiteSpace(result.Text))
                {
                    invalidStreak = 0;
                    string normalized = TeamChatSupport.Normalize(result.Text);
                    bool repeated = normalized.Length > 0 &&
                                    lastUtterance.TryGetValue(member.MemberId, out string? previous) &&
                                    string.Equals(previous, normalized, StringComparison.Ordinal);
                    repeatStreak = repeated ? repeatStreak + 1 : 0;
                    lastUtterance[member.MemberId] = normalized;
                    context.AddTranscript(member.MemberId, result.Text!);
                    context.RoundStep = step + 1;
                    await context.Observer.OnEventAsync(
                        "team_message",
                        new
                        {
                            runId = context.RunId,
                            round,
                            roundStep = step + 1,
                            memberId = member.MemberId,
                            agentRunId = result.AgentRunId,
                            repeated,
                            textPreview = Truncate(result.Text!, 800),
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (TeamChatSupport.IsTermination(result.Text))
                    {
                        terminated = true;
                    }
                    else if (repeated)
                    {
                        await context.Observer.OnEventAsync(
                            "team_repeat_detected",
                            new { runId = context.RunId, round, memberId = member.MemberId, streak = repeatStreak },
                            cancellationToken).ConfigureAwait(false);
                        if (repeatStreak >= 2)
                        {
                            terminalReason = $"成员 {member.MemberId} 连续重复发言，群聊已终止。";
                            terminated = true;
                        }
                    }

                    // 轮内检查点：崩溃/租约过期后从下一位发言者继续，不重复已产生的副作用。
                    await TeamChatSupport.SaveCheckpointSafeAsync(context).ConfigureAwait(false);
                    if (terminated)
                    {
                        break;
                    }

                    continue;
                }

                invalidStreak++;
                await context.Observer.OnEventAsync(
                    "team_message_invalid",
                    new
                    {
                        runId = context.RunId,
                        round,
                        memberId = member.MemberId,
                        agentRunId = result.AgentRunId,
                        status = result.Status.ToString().ToLowerInvariant(),
                        error = result.Error,
                    },
                    cancellationToken).ConfigureAwait(false);

                if (invalidStreak >= 2)
                {
                    terminalReason = "连续两次无效发言，群聊已终止。";
                    break;
                }

                if (result.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut &&
                    context.Team.FailurePolicy == TeamFailurePolicy.FailFast)
                {
                    TeamRunStatus failed = context.ResolveStatus(failFastTriggered: true, out string? error);
                    return context.BuildResult(failed, error);
                }

                if (result.Status is TeamAgentStatus.BudgetExhausted or TeamAgentStatus.TimedOut)
                {
                    break;
                }
            }

            context.Round = round + 1;
            context.RoundStep = 0;
            await TeamChatSupport.SaveCheckpointSafeAsync(context).ConfigureAwait(false);

            if (terminated || terminalReason is not null)
            {
                break;
            }
        }

        string summary = TeamChatSupport.BuildSummary(context.Transcript);
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = BuildFallback(prior);
        }

        TeamRunStatus status = context.ResolveStatus(failFastTriggered: false, out string? failure);
        if (terminalReason is not null && status == TeamRunStatus.Completed)
        {
            status = TeamRunStatus.Partial;
            failure = terminalReason;
        }

        // 预算在轮次边界中止时不能报 completed：明确写 budget_exhausted，UI/审计可区分“跑完”和“被预算截断”。
        if (!terminated && budgetStopped && status == TeamRunStatus.Completed)
        {
            status = context.Budget.StopReason == TeamBudgetReasons.WallClock
                ? TeamRunStatus.TimedOut
                : TeamRunStatus.BudgetExhausted;
            failure = $"第 {context.Round + 1} 轮前预算耗尽（{context.Budget.StopReason}），群聊提前结束。";
        }

        return context.BuildResult(status, failure, summary);
    }

    private static string BuildFallback(IReadOnlyList<TeamAgentResult> prior)
        => string.Join(
            "\n",
            prior.Where(item => !string.IsNullOrWhiteSpace(item.Text))
                .Select(item => $"【{item.MemberId}】{Truncate(item.Text!, 800)}"));

    private static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..maxChars] + "…";
}

/// <summary>
/// 辩论：两方交替发言（有界轮次），可选评审成员做最终裁决。
/// 与群聊共享转录与检查点语义，终止标记可提前结束。
/// </summary>
public sealed class DebateTeamStrategy : ITeamStrategy
{
    public TeamStrategy Strategy => TeamStrategy.Debate;

    public async Task<TeamRunResult> ExecuteAsync(TeamExecutionContext context, CancellationToken cancellationToken = default)
    {
        context.AutoCheckpoint = false;
        IReadOnlyList<TeamMemberDefinition> members = context.Team.ExecutableMembers
            .OrderBy(member => member.SortOrder)
            .ThenBy(member => member.MemberId, StringComparer.Ordinal)
            .ToList();
        if (members.Count < 2)
        {
            return context.BuildResult(TeamRunStatus.Failed, "辩论策略至少需要两个可执行成员。");
        }

        IReadOnlyList<TeamMemberDefinition> sides = members.Take(2).ToList();
        TeamMemberDefinition? judge = members.Skip(2).FirstOrDefault(member => member.Role is TeamMemberRole.Reviewer or TeamMemberRole.Lead)
            ?? members.Skip(2).FirstOrDefault();
        int maxRounds = TeamChatSupport.ClampRounds(context.Team.MaxRounds);
        int startRound = Math.Clamp(context.Round, 0, maxRounds);
        var prior = new List<TeamAgentResult>(context.RestoredResults);
        await context.Observer.OnEventAsync(
            "team_run_start",
            new
            {
                runId = context.RunId,
                teamId = context.Team.Id,
                strategy = "debate",
                maxRounds,
                startRound,
                sides = sides.Select(item => item.MemberId).ToList(),
                judge = judge?.MemberId,
                resumed = context.IsResumed,
            },
            cancellationToken).ConfigureAwait(false);

        bool terminated = false;
        bool budgetStopped = false;
        for (int round = startRound; round < maxRounds; round++)
        {
            await context.Control.WaitWhilePausedAsync(cancellationToken).ConfigureAwait(false);
            if (context.Control.IsCancellationRequested)
            {
                break;
            }

            string? roundBudget = context.Budget.CheckBudget();
            if (roundBudget is not null)
            {
                budgetStopped = true;
                await context.Observer.OnEventAsync(
                    "team_round_budget",
                    new
                    {
                        runId = context.RunId,
                        round,
                        reason = roundBudget,
                        used = context.Budget.TotalTokens,
                        limit = context.Budget.Budget.MaxTokens,
                    },
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            context.Round = round;
            TeamMemberDefinition speaker = sides[round % sides.Count];
            string stance = round % 2 == 0 ? "正方：支持方案并给出证据" : "反方：指出风险并提出替代方案";
            string brief = context.BuildChatBrief(speaker, round, maxRounds, stance) + "\n请针对上一轮观点提出反驳或改进。\n";
            TeamAgentResult result = await context.RunMemberAsync(speaker, brief, cancellationToken: cancellationToken).ConfigureAwait(false);
            prior.Add(result);

            if (result.Status == TeamAgentStatus.Completed && !string.IsNullOrWhiteSpace(result.Text))
            {
                context.AddTranscript(speaker.MemberId, result.Text!);
                await context.Observer.OnEventAsync(
                    "team_message",
                    new
                    {
                        runId = context.RunId,
                        round,
                        memberId = speaker.MemberId,
                        agentRunId = result.AgentRunId,
                        textPreview = Truncate(result.Text!, 800),
                    },
                    cancellationToken).ConfigureAwait(false);
                if (TeamChatSupport.IsTermination(result.Text))
                {
                    terminated = true;
                }
            }
            else if (result.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut &&
                     context.Team.FailurePolicy == TeamFailurePolicy.FailFast)
            {
                TeamRunStatus failed = context.ResolveStatus(failFastTriggered: true, out string? error);
                return context.BuildResult(failed, error);
            }

            // 本轮发言完成后再推进轮次并落检查点，恢复时不会重放同一轮发言。
            context.Round = round + 1;
            context.RoundStep = 0;
            await TeamChatSupport.SaveCheckpointSafeAsync(context).ConfigureAwait(false);

            if (terminated || context.Budget.StopReason is not null)
            {
                break;
            }
        }

        string summary = string.Empty;
        // RoundStep=1 表示恢复前已完成裁决，评审不再重复执行。
        bool judgeDone = context.RoundStep >= 1;
        if (judgeDone)
        {
            summary = context.RestoredResults.LastOrDefault()?.Text ?? string.Empty;
        }

        if (!judgeDone && judge is not null && !context.Control.IsCancellationRequested && context.Budget.StopReason is null)
        {
            string judgeBrief = context.BuildChatBrief(judge, Math.Max(0, context.Round - 1), maxRounds, "评审：综合双方观点")
                               + "\n请给出最终裁决、理由与可执行结论，并在最后一行写 [[FINAL]]。\n";
            TeamAgentResult verdict = await context.RunMemberAsync(judge, judgeBrief, cancellationToken: cancellationToken).ConfigureAwait(false);
            prior.Add(verdict);
            if (verdict.Status == TeamAgentStatus.Completed && !string.IsNullOrWhiteSpace(verdict.Text))
            {
                context.AddTranscript(judge.MemberId, verdict.Text!);
                await context.Observer.OnEventAsync(
                    "team_message",
                    new
                    {
                        runId = context.RunId,
                        round = Math.Max(0, context.Round - 1),
                        memberId = judge.MemberId,
                        agentRunId = verdict.AgentRunId,
                        textPreview = Truncate(verdict.Text!, 800),
                    },
                    cancellationToken).ConfigureAwait(false);
                summary = verdict.Text!;
            }

            context.RoundStep = 1;
            await TeamChatSupport.SaveCheckpointSafeAsync(context).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = TeamChatSupport.BuildSummary(context.Transcript);
        }

        TeamRunStatus status = context.ResolveStatus(failFastTriggered: false, out string? failure);
        if (!terminated && budgetStopped && status == TeamRunStatus.Completed)
        {
            status = context.Budget.StopReason == TeamBudgetReasons.WallClock
                ? TeamRunStatus.TimedOut
                : TeamRunStatus.BudgetExhausted;
            failure = $"第 {context.Round + 1} 轮前预算耗尽（{context.Budget.StopReason}），辩论提前结束。";
        }

        return context.BuildResult(status, failure, summary);
    }

    private static string Truncate(string value, int maxChars)
        => value.Length <= maxChars ? value : value[..maxChars] + "…";
}

/// <summary>团队编排器：选择策略并统一处理暂停/取消/预算后的终态。</summary>
public sealed class TeamOrchestrator
{
    private readonly TeamStrategyRegistry _registry;

    public TeamOrchestrator(TeamStrategyRegistry? registry = null)
        => this._registry = registry ?? new TeamStrategyRegistry();

    public async Task<TeamRunResult> RunAsync(
        TeamDefinition team,
        string runId,
        string goal,
        string? inputJson,
        ITeamAgentExecutor executor,
        ITeamRunObserver? observer,
        TeamRunControl control,
        CancellationToken cancellationToken = default,
        TeamCheckpointState? restored = null,
        ITeamCheckpointSink? checkpointSink = null,
        int depth = 0,
        int depthCeiling = 0)
    {
        var context = new TeamExecutionContext(
            team,
            runId,
            goal,
            inputJson,
            executor,
            observer ?? NullTeamRunObserver.Instance,
            control,
            restored,
            checkpointSink,
            depth,
            depthCeiling);
        try
        {
            ITeamStrategy strategy = this._registry.Resolve(team.Strategy);
            return await strategy.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TeamRunStatus status = control.CancelReason == RunTerminationReasons.Timeout || context.Budget.WallClockExceeded
                ? TeamRunStatus.TimedOut
                : TeamRunStatus.Cancelled;
            return context.BuildResult(status, status == TeamRunStatus.TimedOut ? "团队运行超时。" : "团队运行已取消。");
        }
        catch (Exception ex)
        {
            return context.BuildResult(TeamRunStatus.Failed, ex.Message);
        }
    }
}
