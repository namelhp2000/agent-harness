using AgentHarness.Core.MultiAgent;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 并行 fan-out 的并发契约：多成员同时结束时结果不得丢失，AgentRunId 必须唯一。
/// 这两点直接决定运行树/事件表能否按 agentRunId 正确归属。
/// </summary>
public sealed class TeamParallelConcurrencyTests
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
    public async Task Parallel_ConcurrentCompletion_KeepsAllResultsAndUniqueAgentRunIds()
    {
        TeamMemberDefinition[] members = Enumerable.Range(0, 8)
            .Select(index => Member("m" + index, index))
            .ToArray();
        var team = new TeamDefinition
        {
            Id = "team-parallel-stress",
            Name = "并行并发",
            Strategy = TeamStrategy.Parallel,
            FailurePolicy = TeamFailurePolicy.Continue,
            MaxMembers = 8,
            MaxConcurrency = 8,
            MaxDepth = 1,
            MaxTokens = 100_000,
            MaxWallClockSeconds = 60,
            MaxHandoffs = 4,
            MaxRetries = 0,
            Enabled = true,
            Members = members,
        };

        for (int round = 0; round < 30; round++)
        {
            var executor = new DelayedExecutor(async context =>
            {
                await Task.Delay(5).ConfigureAwait(false);
                TeamAgentResult result = TeamAgentResult.Create(context);
                result.Status = TeamAgentStatus.Completed;
                result.Text = context.Member.MemberId;
                return result;
            });

            TeamRunResult result = await new TeamOrchestrator().RunAsync(
                team, "tr-parallel", "目标", null, executor, NullTeamRunObserver.Instance, new TeamRunControl());

            Assert.True(
                result.Outputs.Count == members.Length,
                $"第 {round} 轮结果缺失：{result.Outputs.Count}/{members.Length}");
            Assert.True(
                result.Outputs.Select(item => item.AgentRunId).Distinct(StringComparer.Ordinal).Count() == members.Length,
                $"第 {round} 轮 AgentRunId 重复：{string.Join(",", result.Outputs.Select(item => item.AgentRunId))}");
        }
    }
}
