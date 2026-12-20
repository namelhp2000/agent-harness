using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;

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
        ConfigLoader.ApplyDeploymentOverrides(baseline);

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
        AdminMutationResult result = await state.ConfigReload.ApplyEffectiveAsync(message, entity);
        if (result.Queued)
        {
            // 运行中会话/后台任务导致挂起：200 + queued=true，避免前端把“已保存待应用”误判为失败。
            return Results.Ok(result);
        }

        return result.Applied
            ? Results.Ok(result)
            : Results.BadRequest(new
            {
                error = "配置已保存，但运行期应用失败：" + result.Message,
                saved = true,
                applied = false,
                entity,
            });
    }

    /// <summary>
    /// 写入后应用；若运行期构建失败则执行 rollback 恢复数据库中的上一版本并重新应用。
    /// 适用于可能让整个运行时启动失败的配置（如 required MCP、绑定 required MCP 的智能体）。
    /// </summary>
    internal static async Task<IResult> ApplyWithRollbackAsync(
        WebHostState state,
        string message,
        object? entity,
        Func<Task> rollback)
    {
        AdminMutationResult result;
        try
        {
            result = await state.ConfigReload.ApplyEffectiveAsync(message, entity);
        }
        catch (ConfigReloadPendingException ex)
        {
            // 挂起不是失败：不回滚数据库，直接返回“已保存待应用”。
            result = new AdminMutationResult(true, true, false, message + "；" + ex.Message, entity, Queued: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new AdminMutationResult(true, true, false, message + "；" + ex.Message, entity);
        }

        if (result.Queued)
        {
            return Results.Ok(result);
        }

        if (result.Applied)
        {
            return Results.Ok(result);
        }

        string applyError = result.Message ?? message;
        try
        {
            await rollback();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Results.Json(new
            {
                error = "运行期应用失败，且自动回滚失败：" + applyError + "；回滚错误：" + ex.Message,
                saved = true,
                applied = false,
                rolledBack = false,
            }, statusCode: StatusCodes.Status500InternalServerError);
        }

        string rollbackState = "数据库已恢复到上一版本";
        try
        {
            AdminMutationResult reapplied = await state.ConfigReload.ApplyEffectiveAsync(
                "配置已回滚",
                new { rolledBack = true },
                CancellationToken.None);
            rollbackState = reapplied.Applied
                ? "数据库已恢复到上一版本，旧运行时继续服务"
                : "数据库已恢复，但旧配置重新应用失败：" + reapplied.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            rollbackState = "数据库已恢复，但旧配置重新应用失败：" + ex.Message;
        }

        return Results.BadRequest(new
        {
            error = "运行期应用失败，已自动回滚：" + applyError,
            saved = false,
            applied = false,
            rolledBack = true,
            message = rollbackState,
        });
    }

    /// <summary>
    /// 记录配置变更审计。审计失败不能反过来阻断已经落库的配置变更，因此只吞掉审计异常；
    /// 配置本身的可追溯性由数据库行 + 优化日志保证。
    /// </summary>
    internal static async Task AuditConfigChangeAsync(
        AuthService auth,
        HttpContext context,
        string category,
        string action,
        string targetType,
        string targetId,
        string? detail)
    {
        using HarnessMetrics.Scope scope = HarnessMetrics.Measure("audit.config.ms");
        try
        {
            AuthPrincipal? principal = context.GetPrincipal();
            AuthActor actor = principal is null
                ? AuthActor.Unknown
                : new AuthActor(principal.User.Id, principal.User.Username);
            await auth.RecordAuditAsync(category, action, actor, targetType, targetId, detail)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ = ex;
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

    /// <summary>实体快照：用于热重载失败时恢复数据库中的上一版本（浅层 JSON 足够，实体均为扁平结构）。</summary>
    internal static T CloneEntity<T>(T entity)
        => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(entity))
           ?? throw new InvalidOperationException("无法克隆配置实体。");

    /// <summary>列表字段的空值、重复项与超长校验；绑定是集合语义，重复项会让界面与实际生效不一致。</summary>
    internal static void CheckListEntries(List<string> errors, string field, IReadOnlyList<string>? values, int maxLength)
    {
        if (values is null)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in values)
        {
            string item = (raw ?? string.Empty).Trim();
            if (item.Length == 0)
            {
                errors.Add($"{field} 不能包含空值。");
                continue;
            }

            if (item.Length > maxLength)
            {
                string preview = item.Length > 32 ? item[..32] + "…" : item;
                errors.Add($"{field} 的条目过长（最多 {maxLength} 字符）：{preview}");
            }

            if (!seen.Add(item))
            {
                errors.Add($"{field} 存在重复项 '{item}'。");
            }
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

    /// <summary>读取期望版本：优先请求体 version，其次 If-Match（支持 "3" / 3 / W/"3"）。</summary>
    internal static int? ExpectedVersion(HttpContext context, int? bodyVersion)
    {
        if (bodyVersion is not null)
        {
            return bodyVersion;
        }

        string ifMatch = context.Request.Headers.IfMatch.ToString().Trim();
        if (ifMatch.Length == 0)
        {
            return null;
        }

        if (ifMatch.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            ifMatch = ifMatch[2..];
        }

        ifMatch = ifMatch.Trim('"');
        return int.TryParse(ifMatch, out int version) && version >= 0 ? version : null;
    }

    internal static void SetETag(HttpContext context, int version)
        => context.Response.Headers.ETag = $"\"{version}\"";

    internal static IResult VersionConflict(HttpContext context, int currentVersion, string resource)
    {
        SetETag(context, currentVersion);
        return Results.Json(new
        {
            error = $"{resource}已被其他实例修改（版本冲突），请刷新后重试。",
            code = "config_version_conflict",
            currentVersion,
        }, statusCode: StatusCodes.Status409Conflict);
    }

    internal static int CurrentVersionOf(object entity)
        => entity switch
        {
            AgentConfigEntity item => item.Version,
            ModelConfigEntity item => item.Version,
            ToolConfigEntity item => item.Version,
            McpServerConfigEntity item => item.Version,
            SkillConfigEntity item => item.Version,
            _ => 0,
        };
}
