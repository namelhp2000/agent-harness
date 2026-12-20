using AgentHarness.Core.MultiAgent;
using AgentHarness.Data;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Seed.Seeds;

namespace AgentHarness.Core.Tests;

/// <summary>多智能体内置团队种子的结构、自然键与编排约束测试。</summary>
public sealed class TeamSeedTests
{
    private static readonly IReadOnlyList<AgentTeamEntity> Teams = new DemoTeamSeed().HasData().ToList();

    private static readonly IReadOnlyList<AgentTeamMemberEntity> Members =
        new DemoTeamMemberSeed().HasData().ToList();

    [Fact]
    public void Seed_Contains_ThreeBuiltInTeams()
    {
        Assert.Equal(3, Teams.Count);
        Assert.Equal(
            new[] { DemoTeamSeed.ParallelTeamId, DemoTeamSeed.SequentialTeamId, DemoTeamSeed.SupervisorTeamId },
            Teams.Select(team => team.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.All(Teams, team =>
        {
            Assert.True(team.Enabled);
            Assert.True(team.IsSystem);
            Assert.Equal("seed", team.CreatedBy);
            Assert.False(string.IsNullOrWhiteSpace(team.Description));
        });
        Assert.Equal(
            new[] { "parallel", "sequential", "supervisor" },
            Teams.Select(team => team.Strategy).OrderBy(value => value, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Seed_NaturalKeys_AreStableAndUnique()
    {
        Assert.Equal(Teams.Count, Teams.Select(team => team.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        string[] memberKeys = Members
            .Select(member => SeedClassCatalog.TeamMemberKey(member.TeamId, member.MemberId))
            .ToArray();
        Assert.Equal(Members.Count, memberKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(Members, member => Assert.Contains(Teams, team => team.Id == member.TeamId));
    }

    [Fact]
    public void Seed_Members_ReferenceExistingBuiltInAgents()
    {
        HashSet<string> agentIds = PlatformAgentSeed.Create()
            .Select(agent => agent.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(Members, member =>
        {
            Assert.Contains(member.AgentId, agentIds);
            Assert.True(member.Enabled);
            Assert.True(member.Weight is >= 1 and <= 100);
            Assert.False(string.IsNullOrWhiteSpace(member.ToolAllowJson));
            var errors = new List<string>();
            IReadOnlyList<string>? tools = TeamValidation.ParseAllowList(member.ToolAllowJson, "工具", errors);
            Assert.NotNull(tools);
            Assert.Empty(errors);
            Assert.All(tools!, tool => Assert.Contains(tool, DemoTeamMemberSeed.ReadOnlyTools));
            Assert.DoesNotContain("write_file", tools!);
            Assert.DoesNotContain("run_command", tools!);
            Assert.DoesNotContain("edit_file", tools!);
            Assert.Null(member.SkillAllowJson);
            Assert.Null(member.McpAllowJson);
        });
        Assert.Equal(9, Members.Count);
        Assert.Equal(3, Members.Count(member => member.TeamId == DemoTeamSeed.SequentialTeamId));
        Assert.Equal(3, Members.Count(member => member.TeamId == DemoTeamSeed.ParallelTeamId));
        Assert.Equal(3, Members.Count(member => member.TeamId == DemoTeamSeed.SupervisorTeamId));
    }

    [Fact]
    public void Seed_AllTeams_PassDefinitionValidation()
    {
        foreach (AgentTeamEntity entity in Teams)
        {
            TeamValidationResult result = TeamValidation.Validate(ToDefinition(entity));
            Assert.True(result.Ok, $"{entity.Id}: {string.Join("; ", result.Errors)}");
        }
    }

    [Fact]
    public void Seed_Sequential_FlowsResearchThenWriterThenReviewer()
    {
        TeamDefinition team = ToDefinition(Teams.Single(item => item.Id == DemoTeamSeed.SequentialTeamId));
        TeamMemberDefinition[] ordered = team.Members.OrderBy(member => member.SortOrder).ToArray();
        Assert.Equal(new[] { "research", "writer", "reviewer" }, ordered.Select(member => member.MemberId).ToArray());
        Assert.Equal(new[] { "researcher", "default", "coder" }, ordered.Select(member => member.AgentId).ToArray());
        Assert.Equal(TeamMemberRole.Reviewer, ordered[^1].Role);
        Assert.Equal(1, team.MaxConcurrency);
    }

    [Fact]
    public void Seed_Parallel_UsesThreeWorkersWithinConcurrencyBudget()
    {
        TeamDefinition team = ToDefinition(Teams.Single(item => item.Id == DemoTeamSeed.ParallelTeamId));
        Assert.Equal(TeamStrategy.Parallel, team.Strategy);
        Assert.Equal(3, team.ExecutableMembers.Count);
        Assert.Equal(team.ExecutableMembers.Count, team.MaxConcurrency);
        Assert.All(team.ExecutableMembers, member => Assert.Equal("researcher", member.AgentId));
    }

    [Fact]
    public void Seed_Supervisor_ResolvesLeadAndHasHandoffWorker()
    {
        TeamDefinition team = ToDefinition(Teams.Single(item => item.Id == DemoTeamSeed.SupervisorTeamId));
        Assert.Equal(TeamStrategy.Supervisor, team.Strategy);
        Assert.Equal("lead", team.ResolveSupervisor()?.MemberId);
        Assert.Contains(team.Members, member => member.Enabled && member.Role == TeamMemberRole.Worker);
        Assert.True(team.MaxHandoffs > 0);
    }

    private static TeamDefinition ToDefinition(AgentTeamEntity entity) => new()
    {
        Id = entity.Id,
        Name = entity.Name,
        Description = entity.Description,
        Strategy = Enum.Parse<TeamStrategy>(entity.Strategy, ignoreCase: true),
        FailurePolicy = Enum.Parse<TeamFailurePolicy>(entity.FailurePolicy, ignoreCase: true),
        MaxMembers = entity.MaxMembers,
        MaxConcurrency = entity.MaxConcurrency,
        MaxDepth = entity.MaxDepth,
        MaxTokens = entity.MaxTokens,
        MaxWallClockSeconds = entity.MaxWallClockSeconds,
        MaxHandoffs = entity.MaxHandoffs,
        MaxRetries = entity.MaxRetries,
        SupervisorMemberId = entity.SupervisorMemberId,
        Enabled = entity.Enabled,
        Members = Members
            .Where(member => member.TeamId == entity.Id)
            .OrderBy(member => member.SortOrder)
            .Select(member =>
            {
                var errors = new List<string>();
                return new TeamMemberDefinition
                {
                    MemberId = member.MemberId,
                    AgentId = member.AgentId,
                    Name = member.Name,
                    Role = Enum.Parse<TeamMemberRole>(member.Role, ignoreCase: true),
                    SortOrder = member.SortOrder,
                    Weight = member.Weight,
                    Enabled = member.Enabled,
                    ToolAllow = TeamValidation.ParseAllowList(member.ToolAllowJson, "工具", errors),
                    Instructions = member.Instructions,
                };
            })
            .ToList(),
    };
}
