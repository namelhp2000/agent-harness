using AgentHarness.Data;

namespace AgentHarness.Web;

/// <summary>readiness 判定结果：状态码与数据库检查结果（null 表示未启用数据库）。</summary>
public sealed record ReadinessResult(string Status, int StatusCode, bool? Database);

/// <summary>
/// 健康检查端点：
/// - /api/health 保留原有详细诊断字段（模型、档案、数据库、审批），供人工与旧脚本使用；
/// - /api/health/live 只表示进程存活；
/// - /api/health/ready 表示可以接收业务流量：停机中或数据库探活失败返回 503。
/// 所有端点都无需登录，便于负载均衡/编排系统探活。
/// </summary>
public static class HealthEndpoints
{
    public static string InstanceId { get; } =
        Environment.GetEnvironmentVariable("HARNESS_INSTANCE_ID") is { Length: > 0 } configured
            ? configured
            : $"{Environment.MachineName}-{Environment.ProcessId}";

    public static void MapHealthEndpoints(
        this WebApplication app,
        WebHostState state,
        HarnessDatabase? database,
        DateTimeOffset startedAt,
        Func<bool> isStopping,
        Func<long> startupMs)
    {
        app.MapGet("/api/health", () => Results.Ok(new
        {
            status = "ok",
            time = DateTimeOffset.UtcNow,
            instance = InstanceId,
            startedAt,
            startupMs = startupMs(),
            uptimeSeconds = UptimeSeconds(startedAt),
            provider = state.DefaultProfile.Model.Provider,
            model = state.DefaultProfile.Model.Model,
            mock = state.DefaultProfile.Model.IsMock,
            approvalMode = state.Approvals.ModeName,
            profiles = state.Entries.Select(e => e.Profile.Id).ToList(),
            database = database is null ? null : new
            {
                provider = database.Provider,
                connection = database.ConnectionDisplay,
                sqlitePath = database.SqlitePath,
                schemaVersion = HarnessDatabase.SchemaVersion,
            },
        }));

        app.MapGet("/api/health/live", () => Results.Ok(new
        {
            status = isStopping() ? "stopping" : "alive",
            time = DateTimeOffset.UtcNow,
            instance = InstanceId,
            uptimeSeconds = UptimeSeconds(startedAt),
        }));

        app.MapGet("/api/health/ready", async (CancellationToken cancellationToken) =>
        {
            ReadinessResult result = await EvaluateReadinessAsync(isStopping(), database, cancellationToken)
                .ConfigureAwait(false);
            return Results.Json(new
            {
                status = result.Status,
                time = DateTimeOffset.UtcNow,
                instance = InstanceId,
                uptimeSeconds = UptimeSeconds(startedAt),
                checks = new
                {
                    database = result.Database is null ? "skipped" : result.Database.Value ? "ok" : "failed",
                },
                database = database is null
                    ? null
                    : new
                    {
                        provider = database.Provider,
                        schemaVersion = HarnessDatabase.SchemaVersion,
                    },
            }, statusCode: result.StatusCode);
        });
    }

    /// <summary>
    /// readiness 核心判定，独立暴露便于测试：
    /// 停机中 → 503；数据库未启用 → 200；数据库探活失败/超时 → 503。
    /// </summary>
    public static async Task<ReadinessResult> EvaluateReadinessAsync(
        bool stopping,
        HarnessDatabase? database,
        CancellationToken cancellationToken = default)
    {
        if (stopping)
        {
            return new ReadinessResult("stopping", StatusCodes.Status503ServiceUnavailable, null);
        }

        if (database is null)
        {
            return new ReadinessResult("ready", StatusCodes.Status200OK, null);
        }

        bool reachable = await database.PingAsync(cancellationToken).ConfigureAwait(false);
        return reachable
            ? new ReadinessResult("ready", StatusCodes.Status200OK, true)
            : new ReadinessResult("unready", StatusCodes.Status503ServiceUnavailable, false);
    }

    private static long UptimeSeconds(DateTimeOffset startedAt)
        => Math.Max(0, (long)(DateTimeOffset.UtcNow - startedAt).TotalSeconds);
}
