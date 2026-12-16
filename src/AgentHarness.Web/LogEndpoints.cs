using System.Globalization;
using System.Text;
using AgentHarness.Data;
using AgentHarness.Hosting.Logging;
using AgentHarness.Web.Logging;

namespace AgentHarness.Web;

/// <summary>
/// 日志中心 API：异常 / 操作 / 登录日志的查询、统计、导出与清理。
/// 只读接口用 logs.view，导出用 logs.export，清理用 logs.clean，三权分立；
/// 所有写操作由操作日志拦截器自动记录，这里不重复写业务日志。
/// </summary>
internal static class LogEndpoints
{
    public static void Map(WebApplication app, WebHostState state, LogCenter logs)
    {
        app.MapGet("/api/admin/logs/errors", async (HttpContext context) =>
        {
            if (!logs.Enabled)
            {
                return DbDisabled();
            }

            LogPage<ErrorLogEntity> page = await logs.QueryErrorsAsync(ParseQuery(context));
            return Results.Ok(new
            {
                items = page.Items,
                total = page.Total,
                page = page.Page,
                pageSize = page.PageSize,
                totalPages = page.TotalPages,
            });
        });

        app.MapGet("/api/admin/logs/operations", async (HttpContext context) =>
        {
            if (!logs.Enabled)
            {
                return DbDisabled();
            }

            LogPage<OperationLogEntity> page = await logs.QueryOperationsAsync(ParseQuery(context));
            return Results.Ok(new
            {
                items = page.Items,
                total = page.Total,
                page = page.Page,
                pageSize = page.PageSize,
                totalPages = page.TotalPages,
            });
        });

        app.MapGet("/api/admin/logs/login", async (HttpContext context) =>
        {
            if (!logs.Enabled)
            {
                return DbDisabled();
            }

            LogPage<AuthAuditEntity> page = await logs.QueryLoginAsync(ParseQuery(context));
            return Results.Ok(new
            {
                items = page.Items,
                total = page.Total,
                page = page.Page,
                pageSize = page.PageSize,
                totalPages = page.TotalPages,
            });
        });

        app.MapGet("/api/admin/logs/stats", async () =>
        {
            LogCenterStatus status = await logs.GetStatusAsync();
            LogRuntimeStats runtime = status.Runtime;
            return Results.Ok(new
            {
                enabled = logs.Enabled,
                runtime,
                store = status.Store,
                config = new
                {
                    logs.Settings.MinimumLevel,
                    logs.Settings.OperationEnabled,
                    logs.Settings.ErrorEnabled,
                    logs.Settings.RetentionDays,
                    logs.Settings.QueueCapacity,
                    logs.Settings.BatchSize,
                    logs.Settings.ExportMaxRows,
                    logs.Settings.CaptureRequestBody,
                },
            });
        });

        app.MapGet("/api/admin/logs/export", async (HttpContext context) =>
        {
            if (!logs.Enabled)
            {
                return DbDisabled();
            }

            string kind = context.Request.Query["kind"].ToString();
            kind = string.IsNullOrWhiteSpace(kind) ? "error" : kind.Trim().ToLowerInvariant();
            LogQuery query = ParseQuery(context);
            int maxRows = Math.Clamp(logs.Settings.ExportMaxRows, 1, 100_000);
            query.Page = 1;
            query.PageSize = maxRows;
            (string content, string fileName) = kind switch
            {
                "error" => (ExportErrors((await logs.QueryErrorsAsync(query)).Items), "error-logs"),
                "operation" => (ExportOperations((await logs.QueryOperationsAsync(query)).Items), "operation-logs"),
                "login" => (ExportLogin((await logs.QueryLoginAsync(query)).Items), "login-logs"),
                _ => (string.Empty, string.Empty),
            };

            if (fileName.Length == 0)
            {
                return Results.BadRequest(new { error = "kind 只能是 error / operation / login。" });
            }

            byte[] payload = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(content))
                .ToArray();
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            return Results.File(payload, "text/csv; charset=utf-8", $"{fileName}-{stamp}.csv");
        })
        .WithMetadata(new OperationLogAttribute("logs", "export"));

        // 日志链路自检：主动抛出受控异常，用于验证“异常捕获 → 脱敏 → 落库 → TraceId 返回”整条链路。
        // 与数据库事务探针同一设计思路：只对具备 logs.clean 的管理员开放，不参与业务。
        app.MapPost("/api/admin/logs/probe", () =>
        {
            throw new InvalidOperationException(
                "日志管道自检：这是一条受控异常，用于验证异常捕获、TraceId 与脱敏链路。");
        })
        .WithMetadata(new OperationLogAttribute("logs", "probe"));

        app.MapPost("/api/admin/logs/cleanup", async (LogCleanupRequest? request) =>
        {
            if (!logs.Enabled)
            {
                return DbDisabled();
            }

            if (request?.Confirm != true)
            {
                return Results.BadRequest(new
                {
                    error = "清理日志需要二次确认：请传 confirm=true。",
                    code = "confirm_required",
                });
            }

            if (!string.Equals(request.ConfirmText, "CLEAN", StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new
                {
                    error = "清理日志不可恢复，请传 confirmText=\"CLEAN\" 二次确认。",
                    code = "clean_confirm_required",
                });
            }

            DateTime? before = ParseDate(request.Before);
            if (before is null && request.Days is int days)
            {
                if (days < 1)
                {
                    return Results.BadRequest(new { error = "days 必须大于 0。" });
                }

                before = DateTime.UtcNow.AddDays(-days);
            }

            if (before is null)
            {
                return Results.BadRequest(new { error = "请提供 before（ISO 时间）或 days（保留最近 N 天）。" });
            }

            if (before.Value > DateTime.UtcNow.AddDays(-1))
            {
                return Results.BadRequest(new { error = "为避免误删，清理截止时间必须早于当前时间 1 天。" });
            }

            string kind = (request.Kind ?? "all").Trim().ToLowerInvariant();
            var deleted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            if (kind is "all" or "error")
            {
                int count = await logs.DeleteBeforeAsync(before.Value, LogKind.Error);
                deleted["error"] = count;
                total += count;
            }

            if (kind is "all" or "operation")
            {
                int count = await logs.DeleteBeforeAsync(before.Value, LogKind.Operation);
                deleted["operation"] = count;
                total += count;
            }

            if (kind is "all" or "login")
            {
                int count = await logs.DeleteBeforeAsync(before.Value, LogKind.Login);
                deleted["login"] = count;
                total += count;
            }

            if (deleted.Count == 0)
            {
                return Results.BadRequest(new { error = "kind 只能是 all / error / operation / login。" });
            }

            return Results.Ok(new
            {
                deleted = total,
                detail = deleted,
                before = before.Value,
                kind,
            });
        })
        .WithMetadata(new OperationLogAttribute("logs", "cleanup"));
    }

    private static IResult DbDisabled()
        => Results.BadRequest(new { error = "数据库未启用，日志中心不可用。", code = "database_disabled" });

    private static LogQuery ParseQuery(HttpContext context)
    {
        IQueryCollection query = context.Request.Query;
        return new LogQuery
        {
            From = ParseDate(query["from"].ToString()),
            To = ParseDate(query["to"].ToString()),
            Level = EmptyToNull(query["level"].ToString()),
            UserId = EmptyToNull(query["userId"].ToString()),
            Module = EmptyToNull(query["module"].ToString()),
            Action = EmptyToNull(query["action"].ToString()),
            Result = EmptyToNull(query["result"].ToString()),
            TraceId = EmptyToNull(query["traceId"].ToString()),
            Keyword = EmptyToNull(query["keyword"].ToString()),
            Page = ParseInt(query["page"].ToString(), 1),
            PageSize = ParseInt(query["pageSize"].ToString(), 50),
        };
    }

    private static string? EmptyToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int ParseInt(string? value, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;

    private static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset offset))
        {
            return offset.UtcDateTime;
        }

        if (DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTime parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string ExportErrors(IReadOnlyList<ErrorLogEntity> items)
    {
        var builder = new StringBuilder();
        builder.AppendLine("时间,TraceId,级别,异常类型,消息,方法,路径,参数,状态码,耗时ms,用户ID,用户名,IP,UA,堆栈");
        foreach (ErrorLogEntity item in items)
        {
            builder.AppendLine(string.Join(',',
                Csv(item.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                Csv(item.TraceId),
                Csv(item.Level),
                Csv(item.ExceptionType),
                Csv(item.Message),
                Csv(item.Method),
                Csv(item.Path),
                Csv(item.Parameters),
                Csv(item.StatusCode.ToString(CultureInfo.InvariantCulture)),
                Csv(item.DurationMs.ToString("0.##", CultureInfo.InvariantCulture)),
                Csv(item.UserId),
                Csv(item.Username),
                Csv(item.Ip),
                Csv(item.UserAgent),
                Csv(item.StackTrace)));
        }

        return builder.ToString();
    }

    private static string ExportOperations(IReadOnlyList<OperationLogEntity> items)
    {
        var builder = new StringBuilder();
        builder.AppendLine("时间,TraceId,级别,模块,动作,目标,方法,路径,参数,状态码,结果,耗时ms,用户ID,用户名,IP,UA,错误");
        foreach (OperationLogEntity item in items)
        {
            builder.AppendLine(string.Join(',',
                Csv(item.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                Csv(item.TraceId),
                Csv(item.Level),
                Csv(item.Module),
                Csv(item.Action),
                Csv(item.Target),
                Csv(item.Method),
                Csv(item.Path),
                Csv(item.Parameters),
                Csv(item.StatusCode.ToString(CultureInfo.InvariantCulture)),
                Csv(item.Success ? "success" : "failure"),
                Csv(item.DurationMs.ToString("0.##", CultureInfo.InvariantCulture)),
                Csv(item.UserId),
                Csv(item.Username),
                Csv(item.Ip),
                Csv(item.UserAgent),
                Csv(item.ErrorMessage)));
        }

        return builder.ToString();
    }

    private static string ExportLogin(IReadOnlyList<AuthAuditEntity> items)
    {
        var builder = new StringBuilder();
        builder.AppendLine("时间,TraceId,事件,结果,失败原因,用户名,操作者,目标类型,目标ID,IP,UA,详情");
        foreach (AuthAuditEntity item in items)
        {
            builder.AppendLine(string.Join(',',
                Csv(item.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                Csv(item.TraceId),
                Csv(item.Action),
                Csv(item.Success ? "success" : "failure"),
                Csv(item.Reason),
                Csv(item.Username),
                Csv(item.ActorName),
                Csv(item.TargetType),
                Csv(item.TargetId),
                Csv(item.Ip),
                Csv(item.UserAgent),
                Csv(item.Detail)));
        }

        return builder.ToString();
    }

    private static string Csv(string? value)
    {
        string text = (value ?? string.Empty)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " | ", StringComparison.Ordinal);

        // 防 CSV 公式注入：Excel 会把 = + - @ 开头的单元格当公式执行。
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t')
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

/// <summary>清理日志请求：confirm + confirmText 双重确认，before 与 days 二选一。</summary>
public sealed class LogCleanupRequest
{
    /// <summary>all / error / operation / login。</summary>
    public string? Kind { get; set; }

    /// <summary>ISO 时间；与 days 二选一。</summary>
    public string? Before { get; set; }

    public int? Days { get; set; }

    public bool? Confirm { get; set; }

    public string? ConfirmText { get; set; }
}
