using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting.Security;
using AgentHarness.Hosting.Seed.Seeds;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// 站内通知离线自测：公告/告警读写、目标范围、过期与定时发布过滤、分页、
    /// 已读隔离、告警去重合并，以及公告管理权限只授予 admin。
    /// </summary>
    private static async Task TestNotificationsAsync(string workRoot, IHarnessLogger logger)
    {
        string dbPath = Path.Combine(workRoot, "notify-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        using var database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Provider = "sqlite",
                ConnectionString = $"Data Source={dbPath}",
                AutoMigrate = true,
                SeedFromConfig = false,
            },
            workRoot,
            message => logger.Debug("test", message));
        database.Initialize();
        var repository = new NotificationRepository(database);
        DateTime now = DateTime.UtcNow;

        async Task<int> AddAsync(NotificationEntity entity)
        {
            entity.CreatedAt = now;
            entity.UpdatedAt = now;
            return await repository.CreateAsync(entity);
        }

        int allId = await AddAsync(Notification(
            "全员公告", "all", NotificationScopes.All, null,
            NotificationStatuses.Published, now.AddMinutes(-5), null, NotificationTypes.Announcement));
        int roleAId = await AddAsync(Notification(
            "角色 A 公告", "role", NotificationScopes.Role, "role-a",
            NotificationStatuses.Published, now.AddMinutes(-4), null, NotificationTypes.Announcement));
        int roleBId = await AddAsync(Notification(
            "角色 B 公告", "role", NotificationScopes.Role, "role-b",
            NotificationStatuses.Published, now.AddMinutes(-3), null, NotificationTypes.Announcement));
        int userAId = await AddAsync(Notification(
            "用户 A 公告", "user", NotificationScopes.User, "user-a",
            NotificationStatuses.Published, now.AddMinutes(-2), null, NotificationTypes.Announcement));
        int userBId = await AddAsync(Notification(
            "用户 B 公告", "user", NotificationScopes.User, "user-b",
            NotificationStatuses.Published, now.AddMinutes(-1), null, NotificationTypes.Announcement));
        int draftId = await AddAsync(Notification(
            "草稿不应可见", "draft", NotificationScopes.All, null,
            NotificationStatuses.Draft, now.AddMinutes(-30), null, NotificationTypes.Announcement));
        int expiredId = await AddAsync(Notification(
            "已过期不应可见", "expired", NotificationScopes.All, null,
            NotificationStatuses.Published, now.AddHours(-2), now.AddMinutes(-1), NotificationTypes.Announcement));
        int scheduledId = await AddAsync(Notification(
            "定时未到不应可见", "scheduled", NotificationScopes.All, null,
            NotificationStatuses.Published, now.AddHours(2), null, NotificationTypes.Announcement));

        var userA = new NotificationQuery(null, false, 1, 20, "user-a", ["role-a"], now);
        NotificationQueryResult result = await repository.QueryForUserAsync(userA);
        List<int> visible = result.Items.Select(item => item.Id).ToList();
        Assert(result.Total == 3, $"user-a 应看到 3 条通知，实际 {result.Total}。");
        Assert(visible.Contains(allId) && visible.Contains(roleAId) && visible.Contains(userAId),
            "全员/角色 A/用户 A 公告应可见。");
        Assert(!visible.Contains(roleBId) && !visible.Contains(userBId),
            "角色 B 与用户 B 的公告不应泄露给 user-a。");
        Assert(!visible.Contains(draftId) && !visible.Contains(expiredId) && !visible.Contains(scheduledId),
            "草稿、已过期与未到发布时间的公告不应可见。");

        NotificationQueryResult page1 = await repository.QueryForUserAsync(
            new NotificationQuery(null, false, 1, 1, "user-a", ["role-a"], now));
        NotificationQueryResult page2 = await repository.QueryForUserAsync(
            new NotificationQuery(null, false, 2, 1, "user-a", ["role-a"], now));
        Assert(page1.Items.Count == 1 && page2.Items.Count == 1 && page1.Items[0].Id != page2.Items[0].Id,
            "分页应正确切分且不重复。");

        int unreadBefore = await repository.CountUnreadAsync("user-a", ["role-a"], now);
        Assert(unreadBefore == 3, $"初始未读应为 3，实际 {unreadBefore}。");
        Assert(await repository.MarkReadAsync(allId, "user-a", ["role-a"], now), "标记已读应成功。");
        Assert(!await repository.MarkReadAsync(roleBId, "user-a", ["role-a"], now),
            "不可标记无权限的通知为已读。");
        NotificationQueryResult afterRead = await repository.QueryForUserAsync(userA);
        Assert(afterRead.Unread == 2 && afterRead.ReadIds.Contains(allId), "标记后未读应减一。");

        NotificationQueryResult userB = await repository.QueryForUserAsync(
            new NotificationQuery(null, false, 1, 20, "user-b", ["role-b"], now));
        Assert(!userB.ReadIds.Contains(allId), "其他用户不应继承 user-a 的已读状态。");

        int marked = await repository.MarkAllReadAsync("user-a", ["role-a"], now);
        Assert(marked == 2, $"全部已读应新增 2 条，实际 {marked}。");
        Assert(await repository.CountUnreadAsync("user-a", ["role-a"], now) == 0, "全部已读后未读应为 0。");

        NotificationQueryResult unreadOnly = await repository.QueryForUserAsync(
            new NotificationQuery(null, true, 1, 20, "user-a", ["role-a"], now));
        Assert(unreadOnly.Total == 0, "未读筛选应返回空列表。");

        // 告警去重：同 DedupKey 合并次数与内容，不同键各保留一行。
        await repository.RaiseAlertAsync(new AlertDraft("mcp", "warning", "MCP 连接失败", "第一次", "/config/mcp", "mcp-failure:test"));
        await repository.RaiseAlertAsync(new AlertDraft("mcp", "error", "MCP 连接失败", "第二次", "/config/mcp", "mcp-failure:test"));
        await repository.RaiseAlertAsync(new AlertDraft("model", "warning", "模型回退", "Mock", "/config/models", "model-fallback:test"));
        // 告警写入时间晚于上面的 now，用稍后的查询时刻确保可见。
        DateTime alertNow = DateTime.UtcNow.AddSeconds(5);
        NotificationQueryResult alerts = await repository.QueryForUserAsync(
            new NotificationQuery(NotificationTypes.Alert, false, 1, 20, "user-a", ["role-a"], alertNow));
        Assert(alerts.Total == 2, $"同类告警应合并为 1 条 + 另一类 1 条，实际 {alerts.Total}。");
        NotificationEntity merged = alerts.Items.First(item => item.DedupKey == "mcp-failure:test");
        Assert(merged.Occurrences == 2, $"重复告警应累计 2 次，实际 {merged.Occurrences}。");
        Assert(merged.Level == "error" && merged.Body == "第二次", "合并应更新级别与最新内容。");

        // 管理员公告列表包含草稿与过期项，状态筛选生效。
        (IReadOnlyList<NotificationEntity> allAnnouncements, int allTotal) =
            await repository.ListAnnouncementsAsync(null, null, 1, 20);
        Assert(allTotal == 8, $"公告管理应看到 8 条（含草稿/过期），实际 {allTotal}。");
        (IReadOnlyList<NotificationEntity> drafts, int draftTotal) =
            await repository.ListAnnouncementsAsync(NotificationStatuses.Draft, null, 1, 20);
        Assert(draftTotal == 1 && drafts[0].Id == draftId, "草稿筛选应只返回草稿。");

        // 删除公告会级联清理已读记录；告警删除由接口层禁止，这里只验证仓储清理。
        await repository.DeleteAsync(allId);
        Assert(await repository.FindAsync(allId) is null, "公告删除后应查不到。");
        Assert(await repository.CountUnreadAsync("user-a", ["role-a"], alertNow) == 2,
            "删除已读公告不应影响其他通知的未读计数。");

        // 链接白名单：站内单斜杠或 http(s)，拒绝 // 与 javascript:。
        Assert(NotificationLinks.IsSafe("/chat"), "站内路径应允许。");
        Assert(NotificationLinks.IsSafe("https://example.com/a"), "https 应允许。");
        Assert(!NotificationLinks.IsSafe("//evil.example.com"), "协议相对地址应拒绝。");
        Assert(!NotificationLinks.IsSafe("javascript:alert(1)"), "javascript 伪协议应拒绝。");

        // 权限矩阵：公告管理只授予 admin；工作台首页授予所有内置角色。
        IReadOnlyList<string> adminMenus = CoreRoleSeed.Definitions.First(item => item.Name == "admin").Menus;
        IReadOnlyList<string> operatorMenus = CoreRoleSeed.Definitions.First(item => item.Name == "operator").Menus;
        IReadOnlyList<string> viewerMenus = CoreRoleSeed.Definitions.First(item => item.Name == "viewer").Menus;
        Assert(adminMenus.Contains("notices.view") && adminMenus.Contains("notices.create") &&
               adminMenus.Contains("notices.edit") && adminMenus.Contains("notices.delete"),
            "admin 应拥有公告管理全部权限。");
        Assert(!operatorMenus.Any(code => code.StartsWith("notices.")), "operator 不应拥有公告管理权限。");
        Assert(!viewerMenus.Any(code => code.StartsWith("notices.")), "viewer 不应拥有公告管理权限。");
        Assert(adminMenus.Contains("home") && operatorMenus.Contains("home") && viewerMenus.Contains("home"),
            "内置角色都应能进入工作台首页。");
    }

    private static NotificationEntity Notification(
        string title,
        string body,
        string scope,
        string? target,
        string status,
        DateTime publishAt,
        DateTime? expiresAt,
        string type) => new()
    {
        Type = type,
        Level = "info",
        Title = title,
        Body = body,
        Source = "manual",
        TargetScope = scope,
        TargetValue = target,
        Status = status,
        PublishAt = publishAt,
        ExpiresAt = expiresAt,
        Enabled = true,
        CreatedBy = "test",
        CreatedByName = "测试",
        Occurrences = 1,
    };
}
