using AgentHarness.Core.MultiAgent;
using System.Text.Json;

namespace AgentHarness.Core.Tests;

/// <summary>多智能体编排的边界契约：校验、拓扑、预算、取消、交接与部分失败。</summary>
public sealed class MultiAgentTests
{
    private static TeamMemberDefinition Member(
        string id,
        string role = "worker",
        int sort = 0,
        int weight = 1,
        bool enabled = true,
        IReadOnlyList<string>? tools = null)
        => new()
        {
            MemberId = id,
            AgentId = "agent-" + id,
            Name = id,
            Role = role switch
            {
                "supervisor" => TeamMemberRole.Supervisor,
                "lead" => TeamMemberRole.Lead,
                "reviewer" => TeamMemberRole.Reviewer,
                _ => TeamMemberRole.Worker,
            },
            SortOrder = sort,
            Weight = weight,
            Enabled = enabled,
            ToolAllow = tools,
        };

    private static TeamDefinition Team(
        TeamStrategy strategy,
        params TeamMemberDefinition[] members)
        => new()
        {
            Id = "team-test",
            Name = "测试团队",
            Strategy = strategy,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 8,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 100_000,
            MaxWallClockSeconds = 60,
            MaxHandoffs = 6,
            MaxRetries = 0,
            Enabled = true,
            Members = members,
        };

    private static async Task<TeamRunResult> RunAsync(
        TeamDefinition team,
        ITeamAgentExecutor executor,
        TeamRunControl? control = null,
        ITeamRunObserver? observer = null,
        string? inputJson = null)
    {
        control ??= new TeamRunControl();
        try
        {
            return await new TeamOrchestrator().RunAsync(
                team, "tr-test", "完成测试目标", inputJson, executor, observer, control);
        }
        finally
        {
            control.Dispose();
        }
    }

    [Fact]
    public void Validation_RejectsDuplicateMembersAndInvalidBudgets()
    {
        TeamDefinition team = Team(
            TeamStrategy.Sequential,
            Member("a", sort: 0),
            Member("a", sort: 10));
        team = new TeamDefinition
        {
            Id = team.Id,
            Name = team.Name,
            Strategy = team.Strategy,
            FailurePolicy = team.FailurePolicy,
            MaxMembers = 0,
            MaxConcurrency = 99,
            MaxDepth = -1,
            MaxTokens = -1,
            MaxWallClockSeconds = -1,
            MaxHandoffs = -1,
            MaxRetries = 9,
            Members = team.Members,
        };

        TeamValidationResult result = TeamValidation.Validate(team);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, error => error.Contains("重复", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("MaxMembers", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("MaxConcurrency", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("MaxRetries", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_RejectsCapabilityEscalation()
    {
        TeamDefinition team = Team(
            TeamStrategy.Sequential,
            Member("a", tools: ["read_file", "shell"]));
        var catalog = new FixedCatalog(new TeamAgentCapabilities(
            new HashSet<string>(["read_file"]),
            new HashSet<string>(["demo-skill"]),
            new HashSet<string>(["mcp-a"])));

        TeamValidationResult result = TeamValidation.ValidateCapabilities(team, catalog);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, error => error.Contains("shell", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_SupervisorNeedsWorkerAndResolvableSupervisor()
    {
        TeamDefinition team = new()
        {
            Id = "team-sup",
            Name = "监督者",
            Strategy = TeamStrategy.Supervisor,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 1000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 2,
            MaxRetries = 0,
            SupervisorMemberId = "ghost",
            Enabled = true,
            Members = [Member("lead", "supervisor")],
        };

        TeamValidationResult result = TeamValidation.Validate(team);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, error => error.Contains("ghost", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("可交接", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_SupervisorMustNotBeTheOnlyMember()
    {
        // 显式把唯一成员指定为监督者时，团队没有任何可交接成员，必须在保存阶段拒绝。
        TeamDefinition team = new()
        {
            Id = "team-sup-only",
            Name = "只有监督者",
            Strategy = TeamStrategy.Supervisor,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 1000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 2,
            MaxRetries = 0,
            SupervisorMemberId = "lead",
            Enabled = true,
            Members = [Member("lead", "worker")],
        };

        TeamValidationResult result = TeamValidation.Validate(team);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, error => error.Contains("可交接的其他启用成员", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_RejectsInvalidMemberWeight()
    {
        TeamDefinition team = Team(TeamStrategy.Sequential, Member("a", weight: 0));

        TeamValidationResult result = TeamValidation.Validate(team);

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, error => error.Contains("Weight", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sequential_PropagatesPriorResultsAndAggregatesOutputs()
    {
        var executor = new FakeExecutor(async (context, _) =>
        {
            await Task.Yield();
            return context.Member.MemberId == "b" && !context.Brief.Contains("first result", StringComparison.Ordinal)
                ? Failed(context, "缺少前序结果")
                : Completed(context, context.Member.MemberId == "a" ? "first result" : "second result", tokens: 10);
        });
        TeamDefinition team = Team(
            TeamStrategy.Sequential,
            Member("a", sort: 0),
            Member("b", sort: 10));

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(2, result.Outputs.Count);
        Assert.Contains("second result", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sequential_FailFastSkipsRemainingMembers()
    {
        var executor = new FakeExecutor((context, _) =>
            Task.FromResult(context.Member.MemberId == "a"
                ? Failed(context, "boom")
                : Completed(context, "should-not-run")));
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "顺序",
            Strategy = TeamStrategy.Sequential,
            FailurePolicy = TeamFailurePolicy.FailFast,
            MaxMembers = 8,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 1000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 3,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Failed, result.Status);
        Assert.Contains(result.Outputs, item => item.MemberId == "b" && item.Status == TeamAgentStatus.Skipped);
        Assert.DoesNotContain(result.Outputs, item => item.MemberId == "b" && item.Status == TeamAgentStatus.Completed);
    }

    [Fact]
    public async Task Parallel_RespectsConcurrencyAndKeepsPartialResults()
    {
        int concurrent = 0;
        int peak = 0;
        var gate = new object();
        var executor = new FakeExecutor(async (context, token) =>
        {
            lock (gate)
            {
                concurrent++;
                peak = Math.Max(peak, concurrent);
            }

            try
            {
                await Task.Delay(60, token);
                return context.Member.MemberId == "c"
                    ? Failed(context, "c failed")
                    : Completed(context, "ok-" + context.Member.MemberId);
            }
            finally
            {
                lock (gate) { concurrent--; }
            }
        });
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "并行",
            Strategy = TeamStrategy.Parallel,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 8,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 3,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("a"), Member("b"), Member("c")],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Partial, result.Status);
        Assert.True(peak <= 2, $"并发峰值 {peak} 超过上限 2");
        Assert.Equal(2, result.Outputs.Count(item => item.Status == TeamAgentStatus.Completed));
    }

    [Fact]
    public async Task Budget_TokenExhaustionStopsNewMembers()
    {
        var executor = new FakeExecutor((context, _) =>
            Task.FromResult(Completed(context, "done", tokens: 60)));
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "预算",
            Strategy = TeamStrategy.Sequential,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 100,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 3,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.BudgetExhausted, result.Status);
        Assert.Contains(result.Outputs, item => item.MemberId == "b" && item.Status == TeamAgentStatus.BudgetExhausted);
    }

    [Fact]
    public async Task Budget_WallClockExhaustionReturnsTimedOut()
    {
        var executor = new FakeExecutor(async (context, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Completed(context, "late");
        });
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "墙钟",
            Strategy = TeamStrategy.Sequential,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 100_000,
            MaxWallClockSeconds = 1,
            MaxHandoffs = 3,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.TimedOut, result.Status);
        Assert.Contains(result.Outputs, item => item.Status == TeamAgentStatus.TimedOut);
        Assert.DoesNotContain(result.Outputs, item => item.Status == TeamAgentStatus.Completed);
    }

    [Fact]
    public async Task Cancel_PropagatesToRunningMember()
    {
        using var control = new TeamRunControl();
        var executor = new FakeExecutor(async (context, token) =>
        {
            control.Cancel("user_cancel");
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Completed(context, "late");
        });
        TeamDefinition team = Team(
            TeamStrategy.Sequential,
            Member("a"),
            Member("b", sort: 10));

        TeamRunResult result = await RunAsync(team, executor, control);

        Assert.Equal(TeamRunStatus.Cancelled, result.Status);
        Assert.NotNull(result.CancelReason);
        Assert.All(result.Outputs, item => Assert.NotEqual(TeamAgentStatus.Completed, item.Status));
    }

    [Fact]
    public async Task Pause_BlocksNextMemberUntilResume()
    {
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, context.Member.MemberId)));
        TeamDefinition team = Team(
            TeamStrategy.Sequential,
            Member("a", sort: 0),
            Member("b", sort: 10));
        using var control = new TeamRunControl();
        Task<TeamRunResult> running = RunAsync(team, executor, control);

        await Task.Delay(20);
        control.Pause();
        await Task.Delay(120);
        int startedBeforeResume = executor.Started.Count;
        control.Resume();
        TeamRunResult result = await running;

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(2, executor.Started.Count);
        Assert.True(startedBeforeResume <= 2);
    }

    [Fact]
    public async Task Supervisor_FallsBackToDeterministicHandoffs()
    {
        var executor = new FakeExecutor((context, _) =>
        {
            if (context.Member.Role == TeamMemberRole.Supervisor)
            {
                return Task.FromResult(Completed(context, "我建议先做研究，但输出不是 JSON。"));
            }

            return Task.FromResult(Completed(context, "worker-" + context.Member.MemberId));
        });
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "监督者",
            Strategy = TeamStrategy.Supervisor,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 3,
            MaxRetries = 0,
            SupervisorMemberId = "lead",
            Enabled = true,
            Members =
            [
                Member("lead", "supervisor", sort: 0),
                Member("worker-a", sort: 10),
                Member("worker-b", sort: 20),
            ],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(2, result.Handoffs.Count);
        Assert.Contains(result.Handoffs, item => item.ToMemberId == "worker-a");
        Assert.Contains(result.Handoffs, item => item.ToMemberId == "worker-b");
        Assert.Contains("worker-worker-a", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Supervisor_DoesNotRepeatHandoffToUsedWorker()
    {
        var executor = new FakeExecutor((context, _) =>
        {
            if (context.Member.Role == TeamMemberRole.Supervisor)
            {
                return Task.FromResult(Completed(
                    context,
                    """{"action":"delegate","memberId":"worker-a","reason":"总是选 A","brief":"继续"}"""));
            }

            return Task.FromResult(Completed(context, "worker-" + context.Member.MemberId));
        });
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "重复交接",
            Strategy = TeamStrategy.Supervisor,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 3,
            MaxRetries = 0,
            SupervisorMemberId = "lead",
            Enabled = true,
            Members =
            [
                Member("lead", "supervisor", sort: 0),
                Member("worker-a", sort: 10),
                Member("worker-b", sort: 20),
            ],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(2, result.Handoffs.Count);
        Assert.Equal(2, result.Handoffs.Select(item => item.ToMemberId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(result.Handoffs, item => item.ToMemberId == "worker-b");
    }

    [Fact]
    public async Task Supervisor_InvalidJsonEmitsObservableFallbackEvent()
    {
        var observer = new RecordingObserver();
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(
            context,
            context.Member.Role == TeamMemberRole.Supervisor ? "不是 JSON 的建议" : "worker-result")));
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "无效决策",
            Strategy = TeamStrategy.Supervisor,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 3,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 2,
            MaxRetries = 0,
            SupervisorMemberId = "lead",
            Enabled = true,
            Members = [Member("lead", "supervisor", sort: 0), Member("worker-a", sort: 10)],
        };

        TeamRunResult result = await RunAsync(team, executor, observer: observer);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Contains(observer.Events, item => item.Type == "error" && item.Payload.Contains("supervisor_decision_invalid"));
        Assert.Contains(result.Handoffs, item => item.Reason.Contains("回退", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Supervisor_ParsesJsonDecisionAndFinishes()
    {
        int supervisorRuns = 0;
        var executor = new FakeExecutor((context, _) =>
        {
            if (context.Member.Role != TeamMemberRole.Supervisor)
            {
                return Task.FromResult(Completed(context, "research complete"));
            }

            supervisorRuns++;
            string text = supervisorRuns == 1
                ? """{"action":"delegate","memberId":"worker-a","reason":"先研究","brief":"研究 X"}"""
                : """{"action":"finish","summary":"最终汇总"}""";
            return Task.FromResult(Completed(context, text));
        });
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "监督者",
            Strategy = TeamStrategy.Supervisor,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 3,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("lead", "supervisor"), Member("worker-a", sort: 10), Member("worker-b", sort: 20)],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal("最终汇总", result.Summary);
        Assert.Single(result.Handoffs);
        Assert.Equal("worker-a", result.Handoffs[0].ToMemberId);
    }

    [Fact]
    public async Task Handoff_LoopIsRejectedByPairGuard()
    {
        var context = new TeamExecutionContext(
            Team(TeamStrategy.Supervisor, Member("lead", "supervisor"), Member("worker-a", sort: 10)),
            "tr-loop",
            "loop",
            null,
            new FakeExecutor((ctx, _) => Task.FromResult(Completed(ctx, "ok"))),
            NullTeamRunObserver.Instance,
            new TeamRunControl());
        try
        {
            TeamMemberDefinition from = context.Team.Members[0];
            TeamMemberDefinition to = context.Team.Members[1];
            Assert.True(await context.RegisterHandoffAsync(from, to, "1", "brief"));
            Assert.True(await context.RegisterHandoffAsync(from, to, "2", "brief"));
            Assert.True(await context.RegisterHandoffAsync(from, to, "3", "brief"));
            Assert.False(await context.RegisterHandoffAsync(from, to, "4", "brief"));
            Assert.False(await context.RegisterHandoffAsync(to, to, "self", "brief"));
        }
        finally
        {
            context.Control.Dispose();
        }
    }

    [Fact]
    public async Task Retry_RetriesFailedMemberUpToConfiguredCount()
    {
        int attempts = 0;
        var executor = new FakeExecutor((context, _) =>
        {
            attempts++;
            return Task.FromResult(attempts < 3
                ? Failed(context, "transient")
                : Completed(context, "recovered"));
        });
        TeamDefinition team = new()
        {
            Id = "team-test",
            Name = "重试",
            Strategy = TeamStrategy.Sequential,
            FailurePolicy = TeamFailurePolicy.FailFast,
            MaxMembers = 2,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 1000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 1,
            MaxRetries = 2,
            Enabled = true,
            Members = [Member("a")],
        };

        TeamRunResult result = await RunAsync(team, executor);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(3, attempts);
    }

    private static TeamAgentResult Completed(TeamAgentExecutionContext context, string text, int tokens = 5)
    {
        TeamAgentResult result = TeamAgentResult.Create(context);
        result.Status = TeamAgentStatus.Completed;
        result.Text = text;
        result.InputTokens = tokens;
        result.OutputTokens = tokens;
        result.DurationMs = 1;
        return result;
    }

    private static TeamAgentResult Failed(TeamAgentExecutionContext context, string error)
    {
        TeamAgentResult result = TeamAgentResult.Create(context);
        result.Status = TeamAgentStatus.Failed;
        result.Error = error;
        result.DurationMs = 1;
        return result;
    }

    private sealed class FakeExecutor : ITeamAgentExecutor
    {
        private readonly Func<TeamAgentExecutionContext, CancellationToken, Task<TeamAgentResult>> _handler;
        private readonly object _gate = new();

        public FakeExecutor(Func<TeamAgentExecutionContext, CancellationToken, Task<TeamAgentResult>> handler)
            => this._handler = handler;

        public List<string> Started { get; } = [];

        public Task<TeamAgentResult> ExecuteAsync(TeamAgentExecutionContext context, CancellationToken cancellationToken = default)
        {
            lock (this._gate) { this.Started.Add(context.Member.MemberId); }
            return this._handler(context, cancellationToken);
        }
    }

    private sealed class RecordingObserver : ITeamRunObserver
    {
        public List<(string Type, string Payload)> Events { get; } = [];

        public Task OnAgentQueuedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task OnAgentStartedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task OnAgentFinishedAsync(TeamAgentResult result, string brief, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task OnHandoffAsync(TeamHandoff handoff, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task OnEventAsync(string type, object payload, CancellationToken cancellationToken = default)
        {
            this.Events.Add((type, JsonSerializer.Serialize(payload)));
            return Task.CompletedTask;
        }
    }

    private sealed class FixedCatalog : ITeamCapabilityCatalog
    {
        private readonly TeamAgentCapabilities _capabilities;

        public FixedCatalog(TeamAgentCapabilities capabilities) => this._capabilities = capabilities;

        public TeamAgentCapabilities? Resolve(string agentId) => this._capabilities;
    }
}
