using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Sessions;
using AgentHarness.Data;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 团队子会话的可见性契约：子会话照常持久化（团队详情可跳转），
/// 但不得出现在普通会话列表；旧库升级时按 payload 幂等回填内部标记。
/// </summary>
public sealed class SessionInternalVisibilityTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "ah-session-internal-" + Guid.NewGuid().ToString("N")[..8]);

    private HarnessDatabase CreateDatabase()
    {
        Directory.CreateDirectory(this._directory);
        HarnessDatabase database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Enabled = true,
                Provider = "sqlite",
                ConnectionString = "Data Source=" + Path.Combine(this._directory, "sessions.db"),
                AutoMigrate = true,
                SeedFromConfig = false,
            },
            this._directory);
        database.Initialize();
        return database;
    }

    private static AgentSession Session(string id, string text, string? teamRunId = null)
    {
        var session = new AgentSession { SessionId = id };
        session.ChatHistory.Add(ChatMessage.User(text));
        session.ChatHistory.Add(ChatMessage.Assistant("收到：" + text));
        if (teamRunId is not null)
        {
            session.StateBag.SetValue("team_run_id", teamRunId);
        }

        return session;
    }

    [Fact]
    public async Task TeamChildSession_IsPersistedButHiddenFromList()
    {
        using HarnessDatabase database = this.CreateDatabase();
        var store = new SqlSugarAgentSessionStore(database);

        await store.SaveAsync(Session("s-normal", "普通会话"));
        await store.SaveAsync(Session("s-team-a", "团队任务简报 A", "tr-0001"));
        await store.SaveAsync(Session("s-team-b", "团队任务简报 B", "tr-0002"));

        IReadOnlyList<SessionSummary> list = await store.ListAsync();
        Assert.Equal(["s-normal"], list.Select(item => item.SessionId).ToArray());

        // 子会话仍可直接读取（团队详情需要跳转子会话），只是不在列表中出现。
        Assert.NotNull(await store.LoadAsync("s-team-a"));
        Assert.True(await database.Db.Queryable<SessionEntity>()
            .Where(row => row.SessionId == "s-team-a")
            .Select(row => row.IsInternal)
            .FirstAsync());
    }

    [Fact]
    public async Task UpgradeFromV26_BackfillsExistingTeamChildSessionsIdempotently()
    {
        using HarnessDatabase database = this.CreateDatabase();

        // 模拟 v26 旧库：团队子会话已存在，但没有内部标记列的值。
        database.Db.Insertable(new SessionEntity
        {
            SessionId = "s-legacy-team",
            Title = "团队任务简报（旧）",
            MessageCount = 3,
            TokenEstimate = 42,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            OwnerUserId = null,
            IsInternal = false,
            PayloadJson = "{\"stateBag\":{\"team_run_id\":\"tr-legacy\"},\"chatHistory\":[]}",
        }).ExecuteCommand();
        database.Db.Insertable(new SessionEntity
        {
            SessionId = "s-legacy-normal",
            Title = "普通旧会话",
            MessageCount = 2,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-6),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-6),
            IsInternal = false,
            PayloadJson = "{\"chatHistory\":[]}",
        }).ExecuteCommand();

        database.SetMeta("schema.version", "26");
        database.Initialize();

        Assert.True(await database.Db.Queryable<SessionEntity>()
            .Where(row => row.SessionId == "s-legacy-team")
            .Select(row => row.IsInternal)
            .FirstAsync());
        Assert.False(await database.Db.Queryable<SessionEntity>()
            .Where(row => row.SessionId == "s-legacy-normal")
            .Select(row => row.IsInternal)
            .FirstAsync());

        var store = new SqlSugarAgentSessionStore(database);
        Assert.Equal(["s-legacy-normal"], (await store.ListAsync()).Select(item => item.SessionId).ToArray());

        // 重复执行迁移不回退也不重复计数。
        database.Initialize();
        Assert.True(await database.Db.Queryable<SessionEntity>()
            .Where(row => row.SessionId == "s-legacy-team")
            .Select(row => row.IsInternal)
            .FirstAsync());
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
