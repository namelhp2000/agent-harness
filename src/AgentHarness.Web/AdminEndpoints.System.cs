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
                // force=true：先取消运行中的会话再重载（超长会话/运维场景）；默认仍拒绝。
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
    }

}
