using AgentHarness.Core.MultiAgent;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 并行 fan-out 在 fail_fast 下的终态契约：同批成员失败应判定 failed（而不是 cancelled），
/// 未启动的成员必须在结果里出现，不能被静默丢弃。
/// </summary>
public sealed class TeamParallelFailFastTests
{
    private static TeamMemberDefinition Member(string id, int sort)
        => new()
        {
            MemberId = id,
            AgentId = "agent-" + id,
            Name = id,
            SortOrder = sort,
        };

    private sealed class DelayedExecutor(Func<TeamAgentExecutionContext, Task<TeamAgentResult>> handler) : ITeamAgentExecutor
    {
        public Task<TeamAgentResult> ExecuteAsync(TeamAgentExecutionContext context, CancellationToken cancellationToken = default)
            => handler(context);
    }

    [Fact]
    public async Task Parallel_FailFast_ReportsFailedAndRegistersUnstartedMembers()
    {
        var team = new TeamDefinition
        {
            Id = "team-parallel-failfast",
            Name = "并行快速失败",
            Strategy = TeamStrategy.Parallel,
            FailurePolicy = TeamFailurePolicy.FailFast,
            MaxMembers = 8,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 100_000,
            MaxWallClockSeconds = 30,
            MaxHandoffs = 4,
            MaxRetries = 0,
            Enabled = true,
            Members = [Member("a", 0), Member("b", 1), Member("c", 2), Member("d", 3)],
        };

        var executor = new DelayedExecutor(async context =>
        {
            if (context.Member.MemberId == "a")
            {
                TeamAgentResult failed = TeamAgentResult.Create(context);
                failed.Status = TeamAgentStatus.Failed;
                failed.Error = "boom";
                return failed;
            }

            await Task.Delay(500).ConfigureAwait(false);
            TeamAgentResult late = TeamAgentResult.Create(context);
            late.Status = TeamAgentStatus.Completed;
            late.Text = "late";
            return late;
        });

        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team, "tr-parallel-failfast", "目标", null, executor, NullTeamRunObserver.Instance, new TeamRunControl());

        Assert.Equal(TeamRunStatus.Failed, result.Status);
        Assert.Equal(4, result.Outputs.Count);
        Assert.Contains(result.Outputs, item => item.MemberId == "a" && item.Status == TeamAgentStatus.Failed);
        Assert.All(
            result.Outputs.Where(item => item.MemberId != "a"),
            item => Assert.NotEqual(TeamAgentStatus.Completed, item.Status));
    }
}
