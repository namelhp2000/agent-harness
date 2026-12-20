using AgentHarness.Data;

namespace AgentHarness.Core.Tests;

/// <summary>团队运行级审批模式落库契约（schema v28），供运行中热更新与嵌套团队继承。</summary>
public sealed class TeamRunApprovalModeTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "ah-team-mode-" + Guid.NewGuid().ToString("N")[..8]);

    private HarnessDatabase CreateDatabase()
    {
        Directory.CreateDirectory(this._directory);
        HarnessDatabase database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Enabled = true,
                Provider = "sqlite",
                ConnectionString = "Data Source=" + Path.Combine(this._directory, "team.db"),
                AutoMigrate = true,
                SeedFromConfig = false,
            },
            this._directory);
        database.Initialize();
        return database;
    }

    [Fact]
    public async Task RunApprovalMode_PersistsAndCanBeCleared()
    {
        using HarnessDatabase database = this.CreateDatabase();
        var repository = new TeamRunRepository(database);
        await repository.InsertAsync(new TeamRunEntity
        {
            Id = "tr-mode-1",
            TeamId = "team-1",
            TeamName = "团队",
            Strategy = "sequential",
            FailurePolicy = "fail_fast",
            Status = "queued",
            Goal = "目标",
            CreatedAt = DateTime.UtcNow,
            CreatedBy = "user-1",
        });

        TeamRunEntity? before = await repository.GetAsync("tr-mode-1");
        Assert.NotNull(before);
        Assert.Null(before!.ApprovalMode);

        Assert.True(await repository.SetApprovalModeAsync("tr-mode-1", "deny"));
        TeamRunEntity? after = await repository.GetAsync("tr-mode-1");
        Assert.Equal("deny", after!.ApprovalMode);

        Assert.True(await repository.SetApprovalModeAsync("tr-mode-1", null));
        Assert.Null((await repository.GetAsync("tr-mode-1"))!.ApprovalMode);
        Assert.False(await repository.SetApprovalModeAsync("tr-missing", "all"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this._directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论。
        }
    }
}
