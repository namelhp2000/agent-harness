using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Core.MultiAgent;

/// <summary>策略执行上下文：持有运行 ID、预算、控制、观察者与已产生的结果。</summary>
public sealed class TeamExecutionContext
{
    private readonly List<TeamAgentResult> _results = [];
    private readonly List<TeamHandoff> _handoffs = [];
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
        TeamRunControl control)
    {
        this.Team = team;
        this.RunId = runId;
        this.Goal = goal;
        this.InputJson = inputJson;
        this.Executor = executor;
        this.Observer = observer;
        this.Control = control;
        this.Budget = new TeamBudgetTracker(TeamBudgetSnapshot.From(team));
    }

    public TeamDefinition Team { get; }

    public string RunId { get; }

    public string Goal { get; }

    public string? InputJson { get; }

    public ITeamAgentExecutor Executor { get; }

    public ITeamRunObserver Observer { get; }

    public TeamRunControl Control { get; }

    public TeamBudgetTracker Budget { get; }

    public IReadOnlyList<TeamAgentResult> Results => this._results;

    public IReadOnlyList<TeamHandoff> Handoffs => this._handoffs;

    /// <summary>登记未启动的成员（fail_fast 跳过），不触发执行事件。</summary>
    public void AddSkipped(TeamAgentResult result) => this._results.Add(result);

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

        string agentRunId = $"ar-{this.RunId[(this.RunId.Length > 8 ? this.RunId.Length - 8 : 0)..]}-{++this._agentSequence:00}";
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
            await this.Observer.OnAgentFinishedAsync(result, brief, cancellationToken).ConfigureAwait(false);
            this._results.Add(result);
            return result;
        }

        int maxAttempts = Math.Max(1, this.Team.MaxRetries + 1);
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            result.Attempt = attempt;
            result.Status = TeamAgentStatus.Running;
            result.Error = null;
            await this.Observer.OnAgentStartedAsync(result, brief, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.Control.Token);
            TimeSpan? remaining = this.Budget.RemainingTime;
            if (remaining is { } budgetLeft)
            {
                timeoutCts.CancelAfter(budgetLeft <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : budgetLeft);
            }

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
                        Depth = 0,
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

            stopwatch.Stop();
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

        await this.Observer.OnAgentFinishedAsync(result, brief, cancellationToken).ConfigureAwait(false);
        this._results.Add(result);
        return result;
    }

    /// <summary>登记一次交接；连续同一对成员超过 3 次视为环，返回 false。</summary>
    public async Task<bool> RegisterHandoffAsync(
        TeamMemberDefinition from,
        TeamMemberDefinition to,
        string reason,
        string brief,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(from.MemberId, to.MemberId, StringComparison.OrdinalIgnoreCase))
        {
            await this.Observer.OnEventAsync(
                "error",
                new { runId = this.RunId, code = "handoff_self", message = $"禁止交接给自身（{from.MemberId}）。" },
                cancellationToken).ConfigureAwait(false);
            return false;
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
            return false;
        }

        var handoff = new TeamHandoff(
            $"ho-{this.RunId[(this.RunId.Length > 8 ? this.RunId.Length - 8 : 0)..]}-{++this._handoffSequence:00}",
            this.RunId,
            from.MemberId,
            to.MemberId,
            reason,
            brief,
            TeamHandoffStatus.Completed,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        this._handoffs.Add(handoff);
        await this.Observer.OnHandoffAsync(handoff, cancellationToken).ConfigureAwait(false);
        return true;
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
        builder.AppendLine("{\"action\":\"delegate\",\"memberId\":\"成员标识\",\"reason\":\"为什么选择他\",\"brief\":\"给该成员的自包含任务简报\"}");
        builder.AppendLine("或 {\"action\":\"finish\",\"summary\":\"面向用户的最终汇总\"}");
        builder.AppendLine("不确定时选择 delegate；没有合适成员或已经满足目标时选择 finish。");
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
                ReadString(root, "summary"));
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
        string? resolvedSummary = summary;
        if (string.IsNullOrWhiteSpace(resolvedSummary))
        {
            resolvedSummary = this.Team.Strategy == TeamStrategy.Sequential
                ? this._results.LastOrDefault(item => item.Status == TeamAgentStatus.Completed)?.Text
                : string.Join(
                    "\n",
                    this._results
                        .Where(item => !string.IsNullOrWhiteSpace(item.Text))
                        .Select(item => $"【{item.MemberId}】{Truncate(item.Text!, 800)}"));
        }

        return new TeamRunResult
        {
            RunId = this.RunId,
            Status = status,
            Summary = resolvedSummary,
            Error = error,
            Outputs = this._results.ToList(),
            Handoffs = this._handoffs.ToList(),
            Usage = usage,
            CancelReason = this.Control.CancelReason,
        };
    }

    /// <summary>根据成员状态与失败策略推导终态。</summary>
    public TeamRunStatus ResolveStatus(bool failFastTriggered, out string? error)
    {
        error = null;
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
            (this.Budget.WallClockExceeded && this._results.Any(item => item.Status == TeamAgentStatus.TimedOut)))
        {
            error = "团队运行超过墙钟预算。";
            return TeamRunStatus.TimedOut;
        }

        if (this.Budget.StopReason is not null &&
            this._results.Any(item => item.Status is TeamAgentStatus.BudgetExhausted or TeamAgentStatus.TimedOut))
        {
            error = $"预算耗尽（{this.Budget.StopReason}）。";
            return TeamRunStatus.BudgetExhausted;
        }

        int completed = this._results.Count(item => item.Status == TeamAgentStatus.Completed);
        int failed = this._results.Count(item =>
            item.Status is TeamAgentStatus.Failed or TeamAgentStatus.TimedOut or TeamAgentStatus.BudgetExhausted);
        if (failFastTriggered && failed > 0)
        {
            error = this._results.FirstOrDefault(item => item.Status == TeamAgentStatus.Failed)?.Error ?? "成员执行失败（fail_fast）。";
            return TeamRunStatus.Failed;
        }

        if (failed == 0 && this._results.Count > 0)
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

        var prior = new List<TeamAgentResult>();
        await context.Observer.OnEventAsync(
            "team_run_start",
            new
            {
                runId = context.RunId,
                teamId = context.Team.Id,
                strategy = context.Team.Strategy.ToString().ToLowerInvariant(),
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
        IReadOnlyList<TeamMemberDefinition> members = context.Team.ExecutableMembers
            .OrderBy(member => member.SortOrder)
            .ThenBy(member => member.MemberId, StringComparer.Ordinal)
            .ToList();
        if (members.Count == 0)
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
                concurrency = Math.Max(1, context.Budget.Budget.MaxConcurrency),
                members = members.Select(item => new { memberId = item.MemberId, agentId = item.AgentId, role = item.Role.ToString().ToLowerInvariant() }).ToList(),
            },
            cancellationToken).ConfigureAwait(false);

        using var failFastCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Control.Token);
        using var gate = new SemaphoreSlim(Math.Max(1, context.Budget.Budget.MaxConcurrency));
        int failFastTriggered = 0;

        Task[] tasks = members.Select(member => RunOneAsync(member)).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        TeamRunStatus final = context.ResolveStatus(Volatile.Read(ref failFastTriggered) == 1, out string? error);
        return context.BuildResult(final, error);

        async Task RunOneAsync(TeamMemberDefinition member)
        {
            await gate.WaitAsync(failFastCts.Token).ConfigureAwait(false);
            try
            {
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
                // fail_fast 或团队取消：RunMemberAsync 已登记取消/超时结果。
            }
            finally
            {
                gate.Release();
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
                members = context.Team.Members
                    .Where(item => item.Enabled)
                    .Select(item => new { memberId = item.MemberId, agentId = item.AgentId, role = item.Role.ToString().ToLowerInvariant() })
                    .ToList(),
            },
            cancellationToken).ConfigureAwait(false);

        var prior = new List<TeamAgentResult>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? finalSummary = null;
        TeamAgentResult? lastSupervisor = null;

        for (int round = 0; round <= Math.Max(1, context.Budget.Budget.MaxHandoffs + 1); round++)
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
            bool accepted = await context.RegisterHandoffAsync(
                    supervisor,
                    target,
                    fallbackTarget ? "监督者未选择可用成员，编排器回退选择" : decision?.Reason ?? "监督者选择",
                    brief,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!accepted)
            {
                finalSummary = BuildFallbackSummary(prior);
                break;
            }

            used.Add(target.MemberId);
            TeamAgentResult workerResult = await context.RunMemberAsync(
                target,
                brief,
                parentAgentRunId: lastSupervisor.AgentRunId,
                handoffFromMemberId: supervisor.MemberId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            prior.Add(workerResult);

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
        CancellationToken cancellationToken = default)
    {
        var context = new TeamExecutionContext(
            team,
            runId,
            goal,
            inputJson,
            executor,
            observer ?? NullTeamRunObserver.Instance,
            control);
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
