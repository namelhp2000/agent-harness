using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Data;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 本轮未完善项回归：分支快照持久化、配置版本号（多实例轮询依据）、
/// 分支目录随会话序列化（切换会话后仍可恢复）。
/// </summary>
public sealed class GapRegressionTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "ah-gap-" + Guid.NewGuid().ToString("N")[..8]);

    private HarnessDatabase CreateDatabase()
    {
        Directory.CreateDirectory(this._directory);
        HarnessDatabase database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Enabled = true,
                Provider = "sqlite",
                ConnectionString = "Data Source=" + Path.Combine(this._directory, "gap.db"),
                AutoMigrate = true,
                SeedFromConfig = false,
            },
            this._directory);
        database.Initialize();
        return database;
    }

    [Fact]
    public async Task BranchRepository_SaveListGetDelete()
    {
        using HarnessDatabase database = this.CreateDatabase();
        var repository = new SessionBranchRepository(database);
        var info = new SessionBranchInfo("br-0001", "编辑前 10:00", 2, 5, DateTimeOffset.UtcNow);

        await repository.SaveAsync("session-a", info, "{\"history\":[]}");
        await repository.SaveAsync("session-b", new SessionBranchInfo("br-0002", "另一个会话", 0, 1, DateTimeOffset.UtcNow), "{}");

        IReadOnlyList<SessionBranchInfo> list = await repository.ListAsync("session-a");
        Assert.Single(list);
        Assert.Equal("编辑前 10:00", list[0].Label);
        Assert.Equal(5, list[0].MessageCount);
        Assert.Equal("{\"history\":[]}", await repository.GetPayloadAsync("session-a", "br-0001"));

        // 会话隔离：不能读到其他会话的分支正文。
        Assert.Null(await repository.GetPayloadAsync("session-b", "br-0001"));

        await repository.DeleteAsync("session-a", "br-0001");
        Assert.Empty(await repository.ListAsync("session-a"));

        await repository.DeleteAllAsync("session-b");
        Assert.Empty(await repository.ListAsync("session-b"));
    }

    [Fact]
    public async Task ConfigVersion_IsMonotonicAndPersisted()
    {
        using HarnessDatabase database = this.CreateDatabase();
        Assert.Equal(0, await database.GetConfigVersionAsync());

        long first = await database.BumpConfigVersionAsync();
        long second = await database.BumpConfigVersionAsync();
        Assert.Equal(1, first);
        Assert.Equal(2, second);
        Assert.Equal(2, await database.GetConfigVersionAsync());
    }

    [Fact]
    public void BranchCatalog_SurvivesSessionSerialization()
    {
        var session = new AgentSession { SessionId = "session-x" };
        session.ChatHistory.Add(ChatMessage.User("第一轮"));
        session.StateBag.SetValue("web_branches", new List<object>
        {
            new { Id = "br-1", Label = "编辑前", Anchor = 0, MessageCount = 1, CreatedAt = DateTimeOffset.UtcNow },
        });

        AgentSession restored = AgentSessionSerializer.Deserialize(AgentSessionSerializer.Serialize(session));
        Assert.Equal("session-x", restored.SessionId);
        Assert.Single(restored.ChatHistory);
        Assert.NotNull(restored.StateBag.GetValue<List<object>>("web_branches"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(this._directory)) Directory.Delete(this._directory, recursive: true);
        }
        catch
        {
            // 测试清理失败不影响结论。
        }
    }
}
