using SqlSugar;

namespace AgentHarness.Data;

/// <summary>通知列表查询条件；分页与过期过滤都在仓储内完成。</summary>
public sealed record NotificationQuery(
    string? Type,
    bool UnreadOnly,
    int Page,
    int PageSize,
    string UserId,
    IReadOnlyList<string> RoleIds,
    DateTime NowUtc);

/// <summary>通知分页结果；ReadIds 只对当前用户计算，不泄露其他用户已读状态。</summary>
public sealed record NotificationQueryResult(
    IReadOnlyList<NotificationEntity> Items,
    int Total,
    int Page,
    int PageSize,
    int Unread,
    IReadOnlySet<int> ReadIds);

/// <summary>系统告警写入参数；同 DedupKey 的事件会合并到一行。</summary>
public sealed record AlertDraft(
    string Source,
    string Level,
    string Title,
    string Body,
    string? Link,
    string DedupKey);

/// <summary>
/// 站内通知仓储：公告 CRUD、当前用户可见列表、未读与已读、告警去重合并。
/// 目标范围（全员/角色/用户）在内存中判定，避免不同数据库对逗号列表表达式的差异。
/// </summary>
public sealed class NotificationRepository
{
    public NotificationRepository(HarnessDatabase database)
    {
        this.Database = database;
        this.Db = database.Db;
    }

    public HarnessDatabase Database { get; }

    public SqlSugarScope Db { get; }

    public Task<int> CreateAsync(NotificationEntity entity)
        => this.Db.Insertable(entity).ExecuteReturnIdentityAsync();

    public async Task<NotificationEntity?> FindAsync(int id)
        => await this.Db.Queryable<NotificationEntity>().Where(item => item.Id == id).FirstAsync()
            .ConfigureAwait(false);

    public Task UpdateAsync(NotificationEntity entity)
        => this.Db.Updateable(entity).ExecuteCommandAsync();

    public async Task DeleteAsync(int id)
    {
        await this.Db.Deleteable<NotificationReadEntity>()
            .Where(item => item.NotificationId == id)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
        await this.Db.Deleteable<NotificationEntity>()
            .Where(item => item.Id == id)
            .ExecuteCommandAsync()
            .ConfigureAwait(false);
    }

    /// <summary>管理员公告列表：包含草稿与已过期记录，按创建时间倒序。</summary>
    public async Task<(IReadOnlyList<NotificationEntity> Items, int Total)> ListAnnouncementsAsync(
        string? status,
        string? keyword,
        int page,
        int pageSize)
    {
        int safePage = Math.Max(1, page);
        int safeSize = Math.Clamp(pageSize, 1, 100);
        var query = this.Db.Queryable<NotificationEntity>()
            .Where(item => item.Type == NotificationTypes.Announcement);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(item => item.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            string value = keyword.Trim();
            query = query.Where(item => item.Title.Contains(value) || item.Body.Contains(value));
        }

        int total = await query.CountAsync().ConfigureAwait(false);
        int totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)safeSize));
        safePage = Math.Min(safePage, totalPages);
        List<NotificationEntity> items = await query
            .OrderBy(item => item.CreatedAt, OrderByType.Desc)
            .Skip((safePage - 1) * safeSize)
            .Take(safeSize)
            .ToListAsync()
            .ConfigureAwait(false);
        return (items, total);
    }

    /// <summary>当前用户可见通知：已发布、启用、已到发布时间且未过期，再按目标范围过滤。</summary>
    public async Task<NotificationQueryResult> QueryForUserAsync(NotificationQuery query)
    {
        int safePage = Math.Max(1, query.Page);
        int safeSize = Math.Clamp(query.PageSize, 1, 100);
        DateTime now = query.NowUtc;

        var dbQuery = this.Db.Queryable<NotificationEntity>()
            .Where(item => item.Status == NotificationStatuses.Published &&
                           item.Enabled &&
                           item.PublishAt <= now &&
                           (item.ExpiresAt == null || item.ExpiresAt > now));
        if (!string.IsNullOrWhiteSpace(query.Type))
        {
            dbQuery = dbQuery.Where(item => item.Type == query.Type);
        }

        List<NotificationEntity> all = await dbQuery.ToListAsync().ConfigureAwait(false);
        List<NotificationEntity> visible = all
            .Where(item => IsVisibleTo(item, query.UserId, query.RoleIds))
            .OrderByDescending(item => item.LastOccurredAt ?? item.PublishAt)
            .ThenByDescending(item => item.Id)
            .ToList();

        HashSet<int> readIds = await this.GetReadIdsAsync(query.UserId, visible.Select(item => item.Id).ToList())
            .ConfigureAwait(false);
        int unread = visible.Count(item => !readIds.Contains(item.Id));
        IEnumerable<NotificationEntity> filtered = query.UnreadOnly
            ? visible.Where(item => !readIds.Contains(item.Id))
            : visible;
        List<NotificationEntity> filteredItems = filtered.ToList();
        int total = filteredItems.Count;
        int totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)safeSize));
        safePage = Math.Min(safePage, totalPages);
        List<NotificationEntity> pageItems = filteredItems
            .Skip((safePage - 1) * safeSize)
            .Take(safeSize)
            .ToList();

        return new NotificationQueryResult(
            pageItems,
            total,
            safePage,
            safeSize,
            unread,
            readIds);
    }

    public async Task<int> CountUnreadAsync(
        string userId,
        IReadOnlyList<string> roleIds,
        DateTime nowUtc)
    {
        NotificationQueryResult result = await this.QueryForUserAsync(
            new NotificationQuery(null, false, 1, 1, userId, roleIds, nowUtc)).ConfigureAwait(false);
        return result.Unread;
    }

    /// <summary>标记单条已读；仅当通知对当前用户可见时才写入。</summary>
    public async Task<bool> MarkReadAsync(
        int id,
        string userId,
        IReadOnlyList<string> roleIds,
        DateTime nowUtc)
    {
        NotificationEntity? entity = await this.FindAsync(id).ConfigureAwait(false);
        if (entity is null || !IsVisibleTo(entity, userId, roleIds, nowUtc))
        {
            return false;
        }

        bool exists = await this.Db.Queryable<NotificationReadEntity>()
            .AnyAsync(item => item.NotificationId == id && item.UserId == userId)
            .ConfigureAwait(false);
        if (exists)
        {
            return true;
        }

        try
        {
            await this.Db.Insertable(new NotificationReadEntity
            {
                NotificationId = id,
                UserId = userId,
                ReadAt = DateTime.UtcNow,
            }).ExecuteCommandAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 并发下唯一索引冲突等价于已读，忽略即可。
            if (!await this.Db.Queryable<NotificationReadEntity>()
                    .AnyAsync(item => item.NotificationId == id && item.UserId == userId)
                    .ConfigureAwait(false))
            {
                throw;
            }
        }

        return true;
    }

    /// <summary>全部已读：只处理当前用户可见的通知，返回本次新增的已读行数。</summary>
    public async Task<int> MarkAllReadAsync(
        string userId,
        IReadOnlyList<string> roleIds,
        DateTime nowUtc)
    {
        NotificationQueryResult result = await this.QueryForUserAsync(
            new NotificationQuery(null, true, 1, 100, userId, roleIds, nowUtc)).ConfigureAwait(false);

        // 单页最多 100 条；循环直到没有未读，避免一次只读一部分。
        int inserted = 0;
        while (result.Items.Count > 0)
        {
            List<NotificationReadEntity> rows = result.Items
                .Select(item => new NotificationReadEntity
                {
                    NotificationId = item.Id,
                    UserId = userId,
                    ReadAt = DateTime.UtcNow,
                })
                .ToList();
            try
            {
                inserted += await this.Db.Insertable(rows).ExecuteCommandAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 并发插入冲突：逐条重试，已存在的跳过。
                foreach (NotificationReadEntity row in rows)
                {
                    if (await this.MarkReadAsync(row.NotificationId, userId, roleIds, nowUtc)
                            .ConfigureAwait(false))
                    {
                        inserted += 1;
                    }
                }
            }

            result = await this.QueryForUserAsync(
                new NotificationQuery(null, true, 1, 100, userId, roleIds, nowUtc)).ConfigureAwait(false);
        }

        return inserted;
    }

    /// <summary>
    /// 写入系统告警：DedupKey 已存在时合并（累加次数、刷新时间与内容），否则新增。
    /// 返回 true 表示新建，false 表示合并到已有告警。
    /// </summary>
    public async Task<bool> RaiseAlertAsync(AlertDraft draft)
    {
        // 命名锁事务：把 check-then-insert 串行化，避免多实例并发产生重复告警行。
        return await this.Database.InNamedLockTransactionAsync("notify:" + draft.DedupKey, async () =>
        {
            DateTime now = DateTime.UtcNow;
            NotificationEntity? existing = await this.Db.Queryable<NotificationEntity>()
                .Where(item => item.DedupKey == draft.DedupKey)
                .FirstAsync()
                .ConfigureAwait(false);
            if (existing is not null)
            {
            existing.Level = draft.Level;
            existing.Title = draft.Title;
            existing.Body = draft.Body;
            existing.Source = draft.Source;
            existing.Link = draft.Link;
            existing.Occurrences += 1;
            existing.LastOccurredAt = now;
            existing.UpdatedAt = now;
                existing.Enabled = true;
                existing.Status = NotificationStatuses.Published;
                await this.Db.Updateable(existing).ExecuteCommandAsync().ConfigureAwait(false);
                return false;
            }

            await this.Db.Insertable(new NotificationEntity
            {
                Type = NotificationTypes.Alert,
                Level = draft.Level,
                Title = Truncate(draft.Title, 200),
                Body = Truncate(draft.Body, 8000),
                Source = Truncate(draft.Source, 32),
                Link = draft.Link,
                TargetScope = NotificationScopes.All,
                TargetValue = null,
                Status = NotificationStatuses.Published,
                PublishAt = now,
                Enabled = true,
                DedupKey = Truncate(draft.DedupKey, 160),
                CreatedBy = "system",
                CreatedByName = "系统",
                CreatedAt = now,
                UpdatedAt = now,
                Occurrences = 1,
                LastOccurredAt = now,
            }).ExecuteCommandAsync().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>目标范围判定：全员 / 角色交集 / 指定用户。</summary>
    public static bool IsVisibleTo(
        NotificationEntity entity,
        string userId,
        IReadOnlyList<string> roleIds,
        DateTime? nowUtc = null)
    {
        if (!entity.Enabled ||
            !string.Equals(entity.Status, NotificationStatuses.Published, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        DateTime now = nowUtc ?? DateTime.UtcNow;
        if (entity.PublishAt > now || (entity.ExpiresAt is not null && entity.ExpiresAt <= now))
        {
            return false;
        }

        string scope = (entity.TargetScope ?? NotificationScopes.All).Trim();
        if (scope.Equals(NotificationScopes.All, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        HashSet<string> targets = SplitTargets(entity.TargetValue);
        if (targets.Count == 0)
        {
            return false;
        }

        if (scope.Equals(NotificationScopes.User, StringComparison.OrdinalIgnoreCase))
        {
            return targets.Contains(userId);
        }

        if (scope.Equals(NotificationScopes.Role, StringComparison.OrdinalIgnoreCase))
        {
            return roleIds.Any(targets.Contains);
        }

        return false;
    }

    private async Task<HashSet<int>> GetReadIdsAsync(string userId, IReadOnlyList<int> notificationIds)
    {
        if (notificationIds.Count == 0)
        {
            return [];
        }

        List<NotificationReadEntity> rows = await this.Db.Queryable<NotificationReadEntity>()
            .Where(item => item.UserId == userId && notificationIds.Contains(item.NotificationId))
            .ToListAsync()
            .ConfigureAwait(false);
        return rows.Select(item => item.NotificationId).ToHashSet();
    }

    private static HashSet<string> SplitTargets(string? value)
        => (value ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

    private static string Truncate(string value, int max)
        => string.IsNullOrEmpty(value) || value.Length <= max ? value : value[..max];
}

/// <summary>通知类型常量。</summary>
public static class NotificationTypes
{
    public const string Announcement = "announcement";
    public const string Alert = "alert";
}

/// <summary>发布状态常量。</summary>
public static class NotificationStatuses
{
    public const string Draft = "draft";
    public const string Published = "published";
}

/// <summary>目标范围常量。</summary>
public static class NotificationScopes
{
    public const string All = "all";
    public const string Role = "role";
    public const string User = "user";
}

/// <summary>通知链接安全校验：只允许站内路径（单个 / 开头）或 http(s) 绝对地址。</summary>
public static class NotificationLinks
{
    public static bool IsSafe(string link)
    {
        if (link.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (link.StartsWith('/'))
        {
            return true;
        }

        return Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
