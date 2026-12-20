using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

public static partial class AdminApi
{
    private static void MapDatabase(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/database", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, provider = (string?)null });
            }

            return Results.Ok(await state.Database.GetStatusAsync());
        });

        app.MapPost("/api/admin/database/transaction-probe", async () =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用。" });
            }

            return Results.Ok(await state.Database.RunTransactionProbeAsync());
        });

        app.MapGet("/api/admin/seed", async () =>
        {
            SeedReport? last = null;
            string? raw = state.Database is null ? null : await state.Database.GetMetaAsync("seed.lastReport");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    last = JsonSerializer.Deserialize<SeedReport>(raw, SeedJsonOptions);
                }
                catch (JsonException)
                {
                    last = null;
                }
            }

            return Results.Ok(new
            {
                enabled = state.Config.Seed.Enabled,
                mode = state.Config.Seed.Mode,
                profile = state.Config.Seed.Profile,
                lastRun = last,
            });
        });

        app.MapPost("/api/admin/seed/run", async (SeedRunRequest? request) =>
            await RunSeedAsync(state, request, forceOnly: false));

        app.MapPost("/api/admin/database/reseed", async (SeedRunRequest? request) =>
            await RunSeedAsync(state, request, forceOnly: false));

        app.MapPost("/api/admin/database/reseed-force", async (SeedRunRequest? request) =>
            await RunSeedAsync(state, request, forceOnly: true));

        app.MapPost("/api/admin/reload", async (AdminReloadRequest? request) =>
        {
            try
            {
                // force=true：先取消运行中的会话再重载（超长会话/运维场景）；默认挂起为待应用而不是 400。
                return Results.Ok(await state.ConfigReload.ApplyEffectiveAsync(
                    request?.Force == true ? "配置已强制重新加载（运行中会话已取消）" : "配置已重新加载",
                    null,
                    force: request?.Force == true));
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }
        });

        // 待应用配置：有运行中会话/后台任务时保存的配置会挂起，前端据此显示“待应用”。
        app.MapGet("/api/admin/config/pending", () =>
        {
            PendingReloadInfo? pending = state.PendingReload;
            return Results.Ok(new
            {
                pending = pending is not null,
                reload = pending,
                runningSessions = state.Sessions.RunningCount,
                backgroundRunning = state.BackgroundAgents?.AnyRunning == true,
                applied = pending is null,
            });
        });

        // 保留清理：GET 看最近一次结果与策略，POST 立即执行（跨实例租约串行）。
        app.MapGet("/api/admin/retention", () => Results.Ok(new
        {
            enabled = state.Config.Retention.Enabled,
            settings = state.Config.Retention,
            last = state.Retention.Last,
        }));

        app.MapPost("/api/admin/retention/run", async (CancellationToken cancellationToken) =>
        {
            RetentionReport report = await state.Retention.RunAsync(manual: true, cancellationToken)
                .ConfigureAwait(false);
            return Results.Ok(new { ran = !report.Skipped, report });
        });
    }

}
