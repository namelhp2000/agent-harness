using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>
/// 站内通知接口：
/// - /api/notifications*：任何登录用户，只能看到发给自己的通知，只返回自己的已读状态；
/// - /api/admin/notifications*：公告管理，需要 notices.* 权限。
/// 公告正文按纯文本存储，前端用文本插值渲染；链接只允许站内路径或 http(s)。
/// </summary>
public static class NotificationApi
{
    public static void MapNotificationApi(this WebApplication app, WebHostState state)
    {
        app.MapGet("/api/notifications", async (
            HttpContext context,
            string? type,
            bool? unread,
            int? page,
            int? pageSize,
            CancellationToken cancellationToken) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || state.Database is null)
            {
                return Results.Ok(EmptyPage(page, pageSize));
            }

            var repository = new NotificationRepository(state.Database);
            // 默认每页条数来自系统参数，修改后无需重启即可生效。
            int size = Math.Clamp(
                pageSize ?? await state.Params.GetIntAsync("notifications.pageSize.default", 20, cancellationToken)
                    .ConfigureAwait(false),
                1,
                100);
            NotificationQueryResult result = await repository.QueryForUserAsync(new NotificationQuery(
                NormalizeType(type),
                unread == true,
                page ?? 1,
                size,
                principal.User.Id,
                principal.User.RoleIds,
                DateTime.UtcNow)).ConfigureAwait(false);

            return Results.Ok(new
            {
                items = result.Items.Select(item => ToDto(item, result.ReadIds.Contains(item.Id))).ToList(),
                page = result.Page,
                pageSize = result.PageSize,
                total = result.Total,
                totalPages = Math.Max(1, (int)Math.Ceiling(result.Total / (double)result.PageSize)),
                unread = result.Unread,
            });
        });

        app.MapGet("/api/notifications/unread-count", async (HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || state.Database is null)
            {
                return Results.Ok(new { unread = 0 });
            }

            var repository = new NotificationRepository(state.Database);
            int unread = await repository
                .CountUnreadAsync(principal.User.Id, principal.User.RoleIds, DateTime.UtcNow)
                .ConfigureAwait(false);
            return Results.Ok(new { unread });
        });

        app.MapPost("/api/notifications/{id:int}/read", async (int id, HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || state.Database is null)
            {
                return Results.NotFound(new { error = "通知不存在。" });
            }

            var repository = new NotificationRepository(state.Database);
            bool ok = await repository
                .MarkReadAsync(id, principal.User.Id, principal.User.RoleIds, DateTime.UtcNow)
                .ConfigureAwait(false);
            return ok
                ? Results.Ok(new { read = true })
                : Results.NotFound(new { error = "通知不存在或无权访问。" });
        });

        app.MapPost("/api/notifications/read-all", async (HttpContext context) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            if (principal is null || state.Database is null)
            {
                return Results.Ok(new { marked = 0 });
            }

            var repository = new NotificationRepository(state.Database);
            int marked = await repository
                .MarkAllReadAsync(principal.User.Id, principal.User.RoleIds, DateTime.UtcNow)
                .ConfigureAwait(false);
            return Results.Ok(new { marked });
        });

        app.MapGet("/api/admin/notifications", async (
            string? status,
            string? keyword,
            int? page,
            int? pageSize) =>
        {
            if (state.Database is null)
            {
                return Results.Ok(EmptyPage(page, pageSize));
            }

            var repository = new NotificationRepository(state.Database);
            (IReadOnlyList<NotificationEntity> items, int total) = await repository
                .ListAnnouncementsAsync(status, keyword, page ?? 1, pageSize ?? 20)
                .ConfigureAwait(false);
            return Results.Ok(new
            {
                items = items.Select(item => ToDto(item, false)).ToList(),
                page = Math.Min(Math.Max(1, page ?? 1), Math.Max(1, (int)Math.Ceiling(total / (double)Math.Clamp(pageSize ?? 20, 1, 100)))),
                pageSize = Math.Clamp(pageSize ?? 20, 1, 100),
                total,
                totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)Math.Clamp(pageSize ?? 20, 1, 100))),
            });
        });

        app.MapPost("/api/admin/notifications", async (
            AnnouncementInput input,
            HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法保存公告。" });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            NotificationEntity entity = new();
            string? error = ApplyInput(entity, input, state.Database, principal);
            if (error is not null)
            {
                return Results.BadRequest(new { error });
            }

            entity.Id = await new NotificationRepository(state.Database).CreateAsync(entity).ConfigureAwait(false);
            return Results.Ok(new { notification = ToDto(entity, false) });
        });

        app.MapPut("/api/admin/notifications/{id:int}", async (
            int id,
            AnnouncementInput input,
            HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法保存公告。" });
            }

            var repository = new NotificationRepository(state.Database);
            NotificationEntity? entity = await repository.FindAsync(id).ConfigureAwait(false);
            if (entity is null || !string.Equals(entity.Type, NotificationTypes.Announcement, StringComparison.OrdinalIgnoreCase))
            {
                return Results.NotFound(new { error = "公告不存在。" });
            }

            string? error = ApplyInput(entity, input, state.Database, context.GetPrincipal());
            if (error is not null)
            {
                return Results.BadRequest(new { error });
            }

            await repository.UpdateAsync(entity).ConfigureAwait(false);
            return Results.Ok(new { notification = ToDto(entity, false) });
        });

        app.MapPost("/api/admin/notifications/{id:int}/publish", async (int id) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法发布公告。" });
            }

            var repository = new NotificationRepository(state.Database);
            NotificationEntity? entity = await repository.FindAsync(id).ConfigureAwait(false);
            if (entity is null || !string.Equals(entity.Type, NotificationTypes.Announcement, StringComparison.OrdinalIgnoreCase))
            {
                return Results.NotFound(new { error = "公告不存在。" });
            }

            entity.Status = NotificationStatuses.Published;
            entity.PublishAt = DateTime.UtcNow;
            entity.Enabled = true;
            entity.UpdatedAt = DateTime.UtcNow;
            await repository.UpdateAsync(entity).ConfigureAwait(false);
            return Results.Ok(new { notification = ToDto(entity, false) });
        });

        app.MapPost("/api/admin/notifications/{id:int}/unpublish", async (int id) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法下架公告。" });
            }

            var repository = new NotificationRepository(state.Database);
            NotificationEntity? entity = await repository.FindAsync(id).ConfigureAwait(false);
            if (entity is null || !string.Equals(entity.Type, NotificationTypes.Announcement, StringComparison.OrdinalIgnoreCase))
            {
                return Results.NotFound(new { error = "公告不存在。" });
            }

            entity.Status = NotificationStatuses.Draft;
            entity.UpdatedAt = DateTime.UtcNow;
            await repository.UpdateAsync(entity).ConfigureAwait(false);
            return Results.Ok(new { notification = ToDto(entity, false) });
        });

        app.MapDelete("/api/admin/notifications/{id:int}", async (int id) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法删除公告。" });
            }

            var repository = new NotificationRepository(state.Database);
            NotificationEntity? entity = await repository.FindAsync(id).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = "公告不存在。" });
            }

            if (!string.Equals(entity.Type, NotificationTypes.Announcement, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "系统告警不可由普通管理操作删除。" });
            }

            await repository.DeleteAsync(id).ConfigureAwait(false);
            return Results.Ok(new { deleted = true });
        });
    }

    private static object EmptyPage(int? page, int? pageSize) => new
    {
        items = Array.Empty<object>(),
        page = Math.Max(1, page ?? 1),
        pageSize = Math.Clamp(pageSize ?? 20, 1, 100),
        total = 0,
        unread = 0,
    };

    private static string? NormalizeType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return null;
        }

        string value = type.Trim().ToLowerInvariant();
        return value is NotificationTypes.Announcement or NotificationTypes.Alert ? value : null;
    }

    private static object ToDto(NotificationEntity entity, bool read) => new
    {
        id = entity.Id,
        type = entity.Type,
        level = entity.Level,
        title = entity.Title,
        body = entity.Body,
        source = entity.Source,
        link = entity.Link,
        targetScope = entity.TargetScope,
        targetValue = entity.TargetValue,
        status = entity.Status,
        publishAt = entity.PublishAt,
        expiresAt = entity.ExpiresAt,
        enabled = entity.Enabled,
        dedupKey = entity.DedupKey,
        createdBy = entity.CreatedBy,
        createdByName = entity.CreatedByName,
        createdAt = entity.CreatedAt,
        updatedAt = entity.UpdatedAt,
        occurrences = entity.Occurrences,
        lastOccurredAt = entity.LastOccurredAt,
        read,
    };

    /// <summary>把管理端输入规范化到实体；返回 null 表示校验通过。</summary>
    private static string? ApplyInput(
        NotificationEntity entity,
        AnnouncementInput input,
        HarnessDatabase database,
        AuthPrincipal? principal)
    {
        string title = (input.Title ?? string.Empty).Trim();
        string body = (input.Body ?? string.Empty).Trim();
        if (title.Length == 0 || title.Length > 200)
        {
            return "标题不能为空且不超过 200 字。";
        }

        if (body.Length == 0 || body.Length > 8000)
        {
            return "正文不能为空且不超过 8000 字。";
        }

        string level = (input.Level ?? "info").Trim().ToLowerInvariant();
        if (level is not ("info" or "warning" or "error"))
        {
            return "级别只能是 info / warning / error。";
        }

        string link = (input.Link ?? string.Empty).Trim();
        if (link.Length > 512)
        {
            return "关联链接过长。";
        }

        if (link.Length > 0 && !NotificationLinks.IsSafe(link))
        {
            return "关联链接只允许站内路径（/ 开头）或 http(s) 地址。";
        }

        string scope = (input.TargetScope ?? NotificationScopes.All).Trim().ToLowerInvariant();
        if (scope is not (NotificationScopes.All or NotificationScopes.Role or NotificationScopes.User))
        {
            return "目标范围只能是 all / role / user。";
        }

        string? targetValue = null;
        if (scope != NotificationScopes.All)
        {
            List<string> values = (input.TargetValue ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (values.Count == 0)
            {
                return "选择角色或用户范围时必须指定目标。";
            }

            if (scope == NotificationScopes.Role)
            {
                List<string> known = database.Db.Queryable<RoleEntity>()
                    .Where(item => values.Contains(item.Id))
                    .Select(item => item.Id)
                    .ToList();
                if (known.Count != values.Count)
                {
                    return "目标角色不存在或已被删除。";
                }
            }
            else
            {
                List<string> known = database.Db.Queryable<UserEntity>()
                    .Where(item => values.Contains(item.Id))
                    .Select(item => item.Id)
                    .ToList();
                if (known.Count != values.Count)
                {
                    return "目标用户不存在或已被删除。";
                }
            }

            targetValue = string.Join(',', values);
        }

        string status = (input.Status ?? NotificationStatuses.Draft).Trim().ToLowerInvariant();
        if (status is not (NotificationStatuses.Draft or NotificationStatuses.Published))
        {
            return "状态只能是 draft / published。";
        }

        DateTime publishAt = input.PublishAt?.ToUniversalTime() ?? DateTime.UtcNow;
        DateTime? expiresAt = input.ExpiresAt?.ToUniversalTime();
        if (expiresAt is not null && expiresAt <= publishAt)
        {
            return "过期时间必须晚于发布时间。";
        }

        entity.Type = NotificationTypes.Announcement;
        entity.Title = title;
        entity.Body = body;
        entity.Level = level;
        entity.Link = link.Length == 0 ? null : link;
        entity.TargetScope = scope;
        entity.TargetValue = targetValue;
        entity.Status = status;
        entity.PublishAt = publishAt;
        entity.ExpiresAt = expiresAt;
        entity.Enabled = input.Enabled ?? true;
        entity.DedupKey = string.IsNullOrWhiteSpace(input.DedupKey) ? null : input.DedupKey.Trim()[..Math.Min(160, input.DedupKey.Trim().Length)];
        entity.UpdatedAt = DateTime.UtcNow;
        if (entity.Id == 0)
        {
            entity.CreatedAt = DateTime.UtcNow;
            entity.CreatedBy = principal?.User.Id;
            entity.CreatedByName = principal?.User.DisplayName ?? principal?.User.Username;
            entity.Occurrences = 1;
            entity.LastOccurredAt = null;
        }

        return null;
    }

    /// <summary>公告管理请求体；时间使用 ISO 8601，空值表示立即发布/永不过期。</summary>
    public sealed record AnnouncementInput(
        string? Title,
        string? Body,
        string? Level,
        string? Link,
        string? TargetScope,
        string? TargetValue,
        string? Status,
        DateTime? PublishAt,
        DateTime? ExpiresAt,
        bool? Enabled,
        string? DedupKey);
}
