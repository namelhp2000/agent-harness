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
            Assert.NotNull(await context.RegisterHandoffAsync(from, to, "1", "brief"));
            // 同一目标重复委派会被拒绝（重复目标优先于交接环判定）。
            Assert.Null(await context.RegisterHandoffAsync(from, to, "2", "brief"));
            Assert.Null(await context.RegisterHandoffAsync(to, to, "self", "brief"));
        }
        finally
        {
            context.Control.Dispose();
        }
    }

    [Fact]
    public async Task Handoff_PayloadAndBriefLimitsAreEnforced()
    {
        var context = new TeamExecutionContext(
            Team(TeamStrategy.Supervisor, Member("lead", "supervisor"), Member("worker-a", sort: 10)),
            "tr-handoff-limits",
            "limits",
            null,
            new FakeExecutor((ctx, _) => Task.FromResult(Completed(ctx, "ok"))),
            NullTeamRunObserver.Instance,
            new TeamRunControl());
        try
        {
            TeamMemberDefinition supervisor = context.Team.Members[0];
            TeamMemberDefinition worker = context.Team.Members[1];
            Assert.Null(await context.RegisterHandoffAsync(
                supervisor, worker, "payload", "brief", new string('x', TeamLimits.MaxHandoffPayloadChars + 1)));
            Assert.Empty(context.Handoffs);

            TeamHandoff? truncated = await context.RegisterHandoffAsync(
                supervisor, worker, "long-brief", new string('y', TeamLimits.MaxHandoffBriefChars + 50));
            Assert.NotNull(truncated);
            Assert.True(truncated!.Brief.Length <= TeamLimits.MaxHandoffBriefChars + 1);
            Assert.Equal(TeamHandoffStatus.Pending, truncated.Status);

            TeamHandoff accepted = await context.AcceptHandoffAsync(truncated);
            await context.CompleteHandoffAsync(accepted, TeamHandoffStatus.Rejected);
            TeamHandoff rejected = Assert.Single(context.Handoffs);
            Assert.Equal(TeamHandoffStatus.Rejected, rejected.Status);
            Assert.NotNull(rejected.CompletedAt);

            Assert.Null(await context.RegisterHandoffAsync(worker, supervisor, "回流", "brief"));
        }
        finally
        {
            context.Control.Dispose();
        }
    }

    [Fact]
    public void Validation_RequiresBoundedRoundsForGroupChatAndDebate()
    {
        TeamDefinition group = new()
        {
            Id = "team-group",
            Name = "群聊",
            Strategy = TeamStrategy.GroupChat,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 1000,
            MaxWallClockSeconds = 30,
            MaxRounds = 0,
            Members = [Member("a"), Member("b", sort: 10)],
        };
        Assert.Contains(
            TeamValidation.Validate(group).Errors,
            error => error.Contains("MaxRounds", StringComparison.Ordinal));

        TeamDefinition debate = new()
        {
            Id = "team-debate",
            Name = "辩论",
            Strategy = TeamStrategy.Debate,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 1000,
            MaxWallClockSeconds = 30,
            MaxRounds = 21,
            Members = [Member("a"), Member("b", sort: 10)],
        };
        Assert.Contains(
            TeamValidation.Validate(debate).Errors,
            error => error.Contains("MaxRounds", StringComparison.Ordinal));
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

    [Fact]
    public async Task GroupChat_TerminatesOnMarkerWithinBoundedRounds()
    {
        var executor = new FakeExecutor((context, _) => Task.FromResult(
            Completed(context, context.Member.MemberId == "a" ? "结论已明确：采用方案 A" : "补充观点")));
        TeamDefinition team = new()
        {
            Id = "team-chat",
            Name = "群聊",
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 0,
            MaxRounds = 5,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-chat", "讨论方案", null, executor, NullTeamRunObserver.Instance, control);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Single(executor.Started);
        Assert.Contains("方案 A", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GroupChat_StopsAfterTwoInvalidSpeeches()
    {
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "   ")));
        TeamDefinition team = new()
        {
            Id = "team-chat",
            Name = "群聊",
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 0,
            MaxRounds = 4,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-chat", "讨论方案", null, executor, NullTeamRunObserver.Instance, control);

        Assert.Equal(TeamRunStatus.Partial, result.Status);
        Assert.Contains("无效发言", result.Error, StringComparison.Ordinal);
        Assert.Equal(2, executor.Started.Count);
    }

    [Fact]
    public async Task Debate_AlternatesSidesThenJudgeSummarizes()
    {
        var executor = new FakeExecutor((context, _) => Task.FromResult(
            context.Member.Role == TeamMemberRole.Reviewer
                ? Completed(context, "最终裁决 [[FINAL]]")
                : Completed(context, "发言-" + context.Member.MemberId)));
        TeamDefinition team = new()
        {
            Id = "team-debate",
            Name = "辩论",
            Strategy = TeamStrategy.Debate,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 0,
            MaxRounds = 2,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10), Member("judge", "reviewer", sort: 20)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-debate", "辩论方案", null, executor, NullTeamRunObserver.Instance, control);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(new[] { "a", "b", "judge" }, executor.Started);
        Assert.Contains("最终裁决", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resume_SkipsCompletedMembersAndRestoresPriorResults()
    {
        TeamDefinition team = Team(
            TeamStrategy.Sequential,
            Member("a", sort: 0),
            Member("b", sort: 10),
            Member("c", sort: 20));
        var restored = new TeamCheckpointState
        {
            Strategy = "sequential",
            StartedAt = DateTimeOffset.UtcNow,
            AgentRuns = 1,
            InputTokens = 10,
            OutputTokens = 10,
            Members =
            [
                new TeamCheckpointMember
                {
                    MemberId = "a",
                    AgentRunId = "ar-resume-01",
                    AgentId = "agent-a",
                    Status = "completed",
                    Text = "done-a",
                    SortOrder = 0,
                },
            ],
        };
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "done-" + context.Member.MemberId)));
        using var control = new TeamRunControl();

        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team,
            "tr-resume",
            "恢复",
            null,
            executor,
            NullTeamRunObserver.Instance,
            control,
            CancellationToken.None,
            restored,
            checkpointSink: null,
            depth: 0);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(new[] { "b", "c" }, executor.Started);
        Assert.Equal(3, result.Outputs.Count);
        Assert.Contains(result.Outputs, item => item.MemberId == "a" && item.Text == "done-a");
    }

    [Fact]
    public async Task Handoff_RejectsSelfAndOversizedPayloadThenTruncatesBrief()
    {
        TeamDefinition team = Team(
            TeamStrategy.Supervisor,
            Member("lead", "supervisor", sort: 0),
            Member("worker", sort: 10));
        var context = new TeamExecutionContext(
            team,
            "tr-handoff",
            "handoff",
            null,
            new FakeExecutor((ctx, _) => Task.FromResult(Completed(ctx, "ok"))),
            NullTeamRunObserver.Instance,
            new TeamRunControl());
        try
        {
            TeamMemberDefinition lead = team.Members[0];
            TeamMemberDefinition worker = team.Members[1];
            Assert.Null(await context.RegisterHandoffAsync(lead, lead, "self", "brief"));
            Assert.Null(await context.RegisterHandoffAsync(
                lead,
                worker,
                "too-large",
                new string('x', 9_000),
                new string('y', TeamLimits.MaxHandoffPayloadChars + 1)));
            TeamHandoff? handoff = await context.RegisterHandoffAsync(lead, worker, "long", new string('x', 9_000));
            Assert.NotNull(handoff);
            Assert.Equal(TeamHandoffStatus.Pending, handoff!.Status);
            Assert.True(handoff.Brief.Length <= TeamLimits.MaxHandoffBriefChars + 1);
        }
        finally
        {
            context.Control.Dispose();
        }
    }

    [Fact]
    public void NestedGraph_DetectsCycleDuplicateAndDepth()
    {
        TeamDefinition cycleA = new()
        {
            Id = "team-a",
            Name = "A",
            MaxDepth = 2,
            Members = [NestedMember("nested-b", "team-b")],
        };
        TeamDefinition cycleB = new()
        {
            Id = "team-b",
            Name = "B",
            MaxDepth = 2,
            Members = [NestedMember("nested-a", "team-a")],
        };
        var graph = new Dictionary<string, TeamDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["team-a"] = cycleA,
            ["team-b"] = cycleB,
        };

        TeamValidationResult cycle = TeamValidation.ValidateNestedGraph(cycleA, graph);
        Assert.Contains(cycle.Errors, error => error.Contains("引用环", StringComparison.Ordinal));

        TeamDefinition duplicate = new()
        {
            Id = "team-dup",
            Name = "Dup",
            MaxDepth = 2,
            Members = [NestedMember("n1", "team-b"), NestedMember("n2", "team-b")],
        };
        var duplicateGraph = new Dictionary<string, TeamDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["team-dup"] = duplicate,
            ["team-b"] = cycleB,
        };
        Assert.Contains(
            TeamValidation.ValidateNestedGraph(duplicate, duplicateGraph).Errors,
            error => error.Contains("重复委派", StringComparison.Ordinal));

        TeamDefinition shallow = new()
        {
            Id = "team-shallow",
            Name = "Shallow",
            MaxDepth = 0,
            Members = [NestedMember("n1", "team-b")],
        };
        Assert.Contains(TeamValidation.Validate(shallow).Errors, error => error.Contains("MaxDepth", StringComparison.Ordinal));
        Assert.Contains(
            TeamValidation.ValidateNestedGraph(shallow, new Dictionary<string, TeamDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["team-shallow"] = shallow,
                ["team-b"] = cycleB,
            }).Errors,
            error => error.Contains("嵌套深度", StringComparison.Ordinal));
    }

    private static TeamMemberDefinition NestedMember(string memberId, string teamId) => new()
    {
        MemberId = memberId,
        TeamId = teamId,
        Name = memberId,
        Role = TeamMemberRole.Worker,
        SortOrder = 0,
    };

    [Fact]
    public void TeamFingerprint_ChangesWithStrategyAndMembers()
    {
        TeamDefinition sequential = Team(TeamStrategy.Sequential, Member("a"), Member("b", sort: 10));
        TeamDefinition parallel = Team(TeamStrategy.Parallel, Member("a"), Member("b", sort: 10));
        TeamDefinition replaced = Team(TeamStrategy.Sequential, Member("a"), Member("c", sort: 10));

        string baseline = TeamFingerprint.Compute(sequential);
        Assert.StartsWith("sha256:", baseline, StringComparison.Ordinal);
        Assert.Equal(baseline, TeamFingerprint.Compute(sequential));
        Assert.NotEqual(baseline, TeamFingerprint.Compute(parallel));
        Assert.NotEqual(baseline, TeamFingerprint.Compute(replaced));
    }

    [Fact]
    public async Task Checkpoint_CarriesFingerprintAndRoundStep()
    {
        var sink = new RecordingCheckpointSink();
        TeamDefinition team = Team(TeamStrategy.GroupChat, Member("a"), Member("b", sort: 10));
        team = new TeamDefinition
        {
            Id = team.Id,
            Name = team.Name,
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = team.FailurePolicy,
            MaxMembers = team.MaxMembers,
            MaxConcurrency = team.MaxConcurrency,
            MaxDepth = team.MaxDepth,
            MaxTokens = team.MaxTokens,
            MaxWallClockSeconds = team.MaxWallClockSeconds,
            MaxHandoffs = team.MaxHandoffs,
            MaxRounds = 2,
            Enabled = true,
            Members = team.Members,
        };
        int spoken = 0;
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "发言-" + context.Member.MemberId + "-" + Interlocked.Increment(ref spoken))));
        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-fingerprint", "指纹", null, executor, NullTeamRunObserver.Instance, control,
            CancellationToken.None, null, sink);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.NotEmpty(sink.States);
        TeamCheckpointState last = sink.States.Last();
        Assert.Equal(TeamFingerprint.Compute(team), last.TeamFingerprint);
        Assert.Equal(2, last.Round);
        Assert.Equal(0, last.RoundStep);
        Assert.Equal(4, last.Members.Count);
    }

    [Fact]
    public async Task GroupChat_StopsAtRoundBudgetBoundary()
    {
        var observer = new RecordingObserver();
        var executor = new FakeExecutor((context, _) => Task.FromResult(
            Completed(context, "观点-" + Guid.NewGuid().ToString("N"), tokens: 30)));
        TeamDefinition team = new()
        {
            Id = "team-chat",
            Name = "群聊预算",
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 100,
            MaxWallClockSeconds = 30,
            MaxRounds = 5,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-chat", "预算", null, executor, observer, control);

        Assert.Equal(TeamRunStatus.BudgetExhausted, result.Status);
        Assert.Equal(2, executor.Started.Count);
        Assert.Contains(observer.Events, item => item.Type == "team_round_budget");
        Assert.Contains("预算耗尽", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GroupChat_RotatesSpeakerOrderAcrossRounds()
    {
        var executor = new FakeExecutor((context, _) => Task.FromResult(
            Completed(context, $"第{context.Attempt}次观点-{context.Member.MemberId}-{Guid.NewGuid():N}")));
        TeamDefinition team = new()
        {
            Id = "team-chat",
            Name = "群聊",
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxRounds = 2,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-chat", "轮转", null, executor, NullTeamRunObserver.Instance, control);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Equal(new[] { "a", "b", "b", "a" }, executor.Started);
    }

    [Fact]
    public async Task GroupChat_StopsOnRepeatedUtterances()
    {
        var observer = new RecordingObserver();
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "完全相同的观点，没有任何新增信息。")));
        TeamDefinition team = new()
        {
            Id = "team-chat",
            Name = "群聊",
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxRounds = 6,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-chat", "重复", null, executor, observer, control);

        Assert.Equal(TeamRunStatus.Partial, result.Status);
        Assert.Contains("重复发言", result.Error, StringComparison.Ordinal);
        Assert.Contains(observer.Events, item => item.Type == "team_repeat_detected");
        // 第 1 轮（2 次发言）+ 第 2 轮（a 重复 1 次、b 触发熔断）= 4 次，而不是跑满 6 轮。
        Assert.Equal(4, executor.Started.Count);
    }

    [Fact]
    public async Task GroupChat_ResumesAtNextSpeakerWithinRound()
    {
        var restored = new TeamCheckpointState
        {
            Strategy = "groupchat",
            Round = 1,
            RoundStep = 1,
            StartedAt = DateTimeOffset.UtcNow,
            Members =
            [
                new TeamCheckpointMember { MemberId = "a", AgentRunId = "ar-x-01", AgentId = "agent-a", Status = "completed", Text = "r0-a" },
                new TeamCheckpointMember { MemberId = "b", AgentRunId = "ar-x-02", AgentId = "agent-b", Status = "completed", Text = "r0-b" },
                new TeamCheckpointMember { MemberId = "b", AgentRunId = "ar-x-03", AgentId = "agent-b", Status = "completed", Text = "r1-b" },
            ],
            Transcript =
            [
                new TeamCheckpointMessage { MemberId = "a", Text = "r0-a" },
                new TeamCheckpointMessage { MemberId = "b", Text = "r0-b" },
                new TeamCheckpointMessage { MemberId = "b", Text = "r1-b" },
            ],
        };
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "新发言-" + Guid.NewGuid().ToString("N"))));
        TeamDefinition team = new()
        {
            Id = "team-chat",
            Name = "群聊",
            Strategy = TeamStrategy.GroupChat,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxRounds = 2,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-chat", "恢复", null, executor, NullTeamRunObserver.Instance, control,
            CancellationToken.None, restored);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        // 第 1 轮偏移 1：顺序为 b,a；RoundStep=1 跳过已完成的 b，只补 a。
        Assert.Equal(new[] { "a" }, executor.Started);
    }

    [Fact]
    public async Task Debate_DoesNotRepeatJudgeAfterVerdictCheckpoint()
    {
        var restored = new TeamCheckpointState
        {
            Strategy = "debate",
            Round = 2,
            RoundStep = 1,
            StartedAt = DateTimeOffset.UtcNow,
            Members =
            [
                new TeamCheckpointMember { MemberId = "a", AgentRunId = "ar-x-01", AgentId = "agent-a", Status = "completed", Text = "正方发言" },
                new TeamCheckpointMember { MemberId = "b", AgentRunId = "ar-x-02", AgentId = "agent-b", Status = "completed", Text = "反方发言" },
                new TeamCheckpointMember { MemberId = "judge", AgentRunId = "ar-x-03", AgentId = "agent-judge", Status = "completed", Text = "最终裁决 [[FINAL]]" },
            ],
        };
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "不应发生")));
        TeamDefinition team = new()
        {
            Id = "team-debate",
            Name = "辩论",
            Strategy = TeamStrategy.Debate,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 4,
            MaxConcurrency = 1,
            MaxDepth = 1,
            MaxTokens = 10_000,
            MaxWallClockSeconds = 30,
            MaxRounds = 2,
            Enabled = true,
            Members = [Member("a", sort: 0), Member("b", sort: 10), Member("judge", "reviewer", sort: 20)],
        };

        using var control = new TeamRunControl();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-debate", "恢复裁决", null, executor, NullTeamRunObserver.Instance, control,
            CancellationToken.None, restored);

        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Empty(executor.Started);
        Assert.Contains("最终裁决", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Budget_ReservationPreventsParallelOverspend()
    {
        var tracker = new TeamBudgetTracker(new TeamBudgetSnapshot(4, 2, 1, 100, 60, 2, 0, 3));
        Assert.Equal(100, tracker.AvailableTokens);

        Assert.True(tracker.TryReserveTokens(60, out long first));
        Assert.Equal(60, first);
        Assert.Equal(40, tracker.AvailableTokens);

        Assert.True(tracker.TryReserveTokens(60, out long second));
        Assert.Equal(40, second);
        Assert.Equal(0, tracker.AvailableTokens);

        Assert.False(tracker.TryReserveTokens(1, out long third));
        Assert.Equal(0, third);

        tracker.ReleaseReservation(first);
        Assert.Equal(60, tracker.AvailableTokens);
        tracker.AddUsage(10, 10);
        Assert.Equal(40, tracker.AvailableTokens);
        tracker.ReleaseReservation(second);
        Assert.Equal(80, tracker.AvailableTokens);
    }

    [Fact]
    public void Context_DepthCeilingTakesMinimumOfChain()
    {
        TeamDefinition team = Team(TeamStrategy.Sequential, Member("a"));
        team = new TeamDefinition
        {
            Id = team.Id,
            Name = team.Name,
            Strategy = team.Strategy,
            FailurePolicy = team.FailurePolicy,
            MaxMembers = team.MaxMembers,
            MaxConcurrency = team.MaxConcurrency,
            MaxDepth = 3,
            MaxTokens = team.MaxTokens,
            MaxWallClockSeconds = team.MaxWallClockSeconds,
            MaxHandoffs = team.MaxHandoffs,
            Enabled = true,
            Members = team.Members,
        };
        using var control = new TeamRunControl();
        var executor = new FakeExecutor((context, _) => Task.FromResult(Completed(context, "ok")));
        var narrowed = new TeamExecutionContext(team, "tr-depth", "深度", null, executor, NullTeamRunObserver.Instance, control, depth: 2, depthCeiling: 2);
        Assert.Equal(2, narrowed.DepthCeiling);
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

    private sealed class RecordingCheckpointSink : ITeamCheckpointSink
    {
        public List<TeamCheckpointState> States { get; } = [];

        public Task SaveAsync(TeamCheckpointState state, CancellationToken cancellationToken = default)
        {
            lock (this.States)
            {
                this.States.Add(state);
            }

            return Task.CompletedTask;
        }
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
