using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

public static partial class AdminApi
{
    internal static readonly JsonSerializerOptions SeedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    internal static async Task<IResult> RunSeedAsync(WebHostState state, SeedRunRequest? request, bool forceOnly)
    {
        if (state.Database is null)
        {
            return Results.BadRequest(new { error = "数据库未启用。" });
        }

        string mode = (request?.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode))
        {
            mode = forceOnly ? "force" : state.Config.Seed.Mode.Trim().ToLowerInvariant();
        }

        if (mode is not ("missing-only" or "force"))
        {
            return Results.BadRequest(new { error = "mode 只能是 missing-only 或 force。" });
        }

        if (request?.Confirm != true)
        {
            return Results.BadRequest(new { error = "重新种子需要二次确认：请传 confirm=true。", code = "confirm_required" });
        }

        if (mode == "force" &&
            !string.Equals(request?.ConfirmText, "RESEED", StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new
            {
                error = "force 模式会重置系统内置配置，需要 confirmText=\"RESEED\" 二次确认。",
                code = "force_confirm_required",
            });
        }

        HarnessConfig baseline = ConfigLoader.Load(null, state.RepoRoot, validate: false);
        if (!string.IsNullOrWhiteSpace(request?.Profile))
        {
            baseline.Seed.Profile = request.Profile;
        }

        SeedReport report;
        try
        {
            report = await SeedService.RunAsync(
                state.Database,
                baseline,
                state.RepoRoot,
                mode == "force" ? SeedMode.Force : SeedMode.MissingOnly);
        }
        catch (SeedValidationException ex)
        {
            return Results.BadRequest(new
            {
                ok = false,
                error = ex.Message,
                errors = ex.Errors,
                code = "seed_validation_failed",
            });
        }

        await DatabaseConfigStore.ApplyAsync(state.Database, baseline, state.RepoRoot);

        try
        {
            ConfigLoader.ValidateOrThrow(baseline, state.RepoRoot, "appsettings + database");
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new
            {
                ok = false,
                saved = true,
                applied = false,
                error = "种子已写入数据库，但配置未通过校验：" + ex.Message,
                report,
            });
        }

        string message =
            $"种子完成（{report.Mode}）：新增 {report.Inserted}，更新 {report.Updated}，" +
            $"跳过 {report.Skipped}，删除 {report.Deleted}，标记内置 {report.MarkedSystem}。";
        return Results.Ok(await state.ConfigReload.ApplyAsync(baseline, message, report));
    }

    internal static async Task<IResult> ApplyAndRespondAsync(WebHostState state, string message, object? entity)
    {
        try
        {
            return Results.Ok(await state.ConfigReload.ApplyEffectiveAsync(message, entity));
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = "配置未通过最终校验，已写入数据库但未应用：" + ex.Message, saved = true, applied = false });
        }
    }

    private static object ImportSummary(SkillImportResult result, ImportVerification? verification = null) => new
    {
        imported = result.Imported,
        skipped = result.Skipped,
        directory = result.RelativeRoot,
        verified = verification?.Verified,
        conflicts = verification?.Conflicts ?? new List<string>(),
        filteredAgents = verification?.FilteredAgents ?? new List<string>(),
        scanPaths = verification?.ScanPaths ?? new List<string>(),
    };

    private static void CheckRange(List<string> errors, string field, int? value, int min, int max)
    {
        if (value is int number && (number < min || number > max))
        {
            errors.Add($"{field} 必须在 {min}-{max} 之间。");
        }
    }

    private static void CheckSettingsRange(List<string> errors, JsonElement settings, string field, int min, int max)
    {
        if (settings.TryGetProperty(field, out JsonElement value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int number) &&
            (number < min || number > max))
        {
            errors.Add($"{field} 必须在 {min}-{max} 之间。");
        }
    }

    private static JsonElement ParseSettings(string? json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }

    private static T Deserialize<T>(string? json, T fallback)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return fallback;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static IResult Invalid(string error)
        => Results.BadRequest(new { error });

    private static IResult Invalid(List<string> errors)
        => Results.BadRequest(new { error = string.Join("；", errors), fields = errors });
}
