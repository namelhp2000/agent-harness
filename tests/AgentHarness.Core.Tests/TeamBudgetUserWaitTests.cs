using System.Diagnostics;
using AgentHarness.Core.MultiAgent;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 团队墙钟语义：用户回答反问/审批的等待时间不计入墙钟预算；
/// 但并行成员仍在计算时不能暂停（否则会把其他成员的计算时间也一起豁免）。
/// </summary>
public sealed class TeamBudgetUserWaitTests
{
    private static TeamBudgetTracker Budget(int wallClockSeconds = 2)
        => new(new TeamBudgetSnapshot(
            MaxMembers: 4,
            MaxConcurrency: 4,
            MaxDepth: 1,
            MaxTokens: 100_000,
            MaxWallClockSeconds: wallClockSeconds,
            MaxHandoffs: 4,
            MaxRetries: 0));

    [Fact]
    public async Task WallClock_PausesWhileAllActiveAgentsWaitForUser()
    {
        TeamBudgetTracker budget = Budget();
        using IDisposable active = budget.EnterActiveAgent();

        await Task.Delay(200);
        using (budget.BeginUserWait())
        {
            await Task.Delay(700);
            // 真实时间已过 900ms，但等待期间不应消耗预算：剩余仍应明显大于 1.0s。
            Assert.True(
                budget.RemainingTime > TimeSpan.FromMilliseconds(900),
                $"等待期间剩余墙钟不应减少，实际 {budget.RemainingTime?.TotalMilliseconds:0}ms");
            Assert.False(budget.WallClockExceeded);
        }

        Assert.True(budget.PausedTotal >= TimeSpan.FromMilliseconds(600));
        TimeSpan afterResume = budget.RemainingTime!.Value;
        await Task.Delay(300);
        Assert.True(
            budget.RemainingTime < afterResume,
            $"恢复后墙钟应继续走：恢复时 {afterResume.TotalMilliseconds:0}ms，现在 {budget.RemainingTime?.TotalMilliseconds:0}ms");
    }

    [Fact]
    public async Task WallClock_DoesNotPauseWhileOtherAgentsAreStillComputing()
    {
        TeamBudgetTracker budget = Budget();
        using IDisposable first = budget.EnterActiveAgent();
        using IDisposable second = budget.EnterActiveAgent();
        using IDisposable wait = budget.BeginUserWait();

        TimeSpan before = budget.RemainingTime!.Value;
        await Task.Delay(350);
        Assert.True(
            budget.RemainingTime < before - TimeSpan.FromMilliseconds(150),
            "仍有其他活跃成员时不应暂停墙钟");

        second.Dispose();
        TimeSpan paused = budget.RemainingTime!.Value;
        await Task.Delay(350);
        Assert.True(
            budget.RemainingTime > paused - TimeSpan.FromMilliseconds(120),
            $"最后一名活跃成员也在等待时应暂停墙钟：{paused.TotalMilliseconds:0}ms → {budget.RemainingTime?.TotalMilliseconds:0}ms");
    }

    [Fact]
    public async Task Orchestrator_MemberWaitingForUser_IsNotTimedOutByWallClock()
    {
        TeamMemberDefinition member = new()
        {
            MemberId = "m1",
            AgentId = "agent-m1",
            Name = "m1",
            SortOrder = 0,
        };
        var team = new TeamDefinition
        {
            Id = "team-wait",
            Name = "等待反问",
            Strategy = TeamStrategy.Sequential,
            FailurePolicy = TeamFailurePolicy.FailFast,
            MaxMembers = 2,
            MaxConcurrency = 2,
            MaxDepth = 1,
            MaxTokens = 100_000,
            MaxWallClockSeconds = 1,
            MaxHandoffs = 1,
            MaxRetries = 0,
            Enabled = true,
            Members = [member],
        };

        var waited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new WaitingExecutor(async context =>
        {
            waited.TrySetResult(true);
            using (context.Budget.BeginUserWait())
            {
                await Task.Delay(1400).ConfigureAwait(false);
            }

            TeamAgentResult result = TeamAgentResult.Create(context);
            result.Status = TeamAgentStatus.Completed;
            result.Text = "已回答";
            return result;
        });

        Stopwatch stopwatch = Stopwatch.StartNew();
        TeamRunResult result = await new TeamOrchestrator().RunAsync(
            team,
            "tr-wait",
            "目标",
            null,
            executor,
            NullTeamRunObserver.Instance,
            new TeamRunControl());
        stopwatch.Stop();

        Assert.True(waited.Task.IsCompleted);
        Assert.Equal(TeamRunStatus.Completed, result.Status);
        Assert.Single(result.Outputs);
        Assert.Equal(TeamAgentStatus.Completed, result.Outputs[0].Status);
        Assert.True(
            result.Usage.WallClockMs < 800,
            $"wallClockMs 应排除 1.4s 等待，实际 {result.Usage.WallClockMs}ms（真实耗时 {stopwatch.ElapsedMilliseconds}ms）");
    }

    private sealed class WaitingExecutor(Func<TeamAgentExecutionContext, Task<TeamAgentResult>> handler) : ITeamAgentExecutor
    {
        public Task<TeamAgentResult> ExecuteAsync(TeamAgentExecutionContext context, CancellationToken cancellationToken = default)
            => handler(context);
    }
}
