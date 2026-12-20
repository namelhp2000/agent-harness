using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;

namespace AgentHarness.Web;

/// <summary>沙箱配置保存请求；危险配置需要 confirm=true 且 confirmText=SANDBOX。</summary>
public sealed record SandboxUpdateRequest(
    string? Implementation,
    string? CustomProvider,
    string? WorkspaceRoot,
    List<string>? EnvironmentWhitelist,
    int? MaxStdoutChars,
    int? MaxStderrChars,
    int? DefaultTimeoutSeconds,
    int? MaxTimeoutSeconds,
    bool? Confirm,
    string? ConfirmText);

public static partial class AdminApi
{
    /// <summary>
    /// 管理端沙箱配置：读取生效值（数据库覆盖优先）、保存前校验、危险项二次确认、热生效与失败回滚。
    /// 操作日志由请求日志中间件统一记录（PUT /api/admin/sandbox）。
    /// </summary>
    private static void MapSandbox(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/sandbox", async (CancellationToken cancellationToken) =>
        {
            SandboxSettings current = state.Config.Tools.Sandbox;
            bool persisted = state.Database is not null &&
                             await SandboxConfigStore.LoadAsync(state.Database, cancellationToken).ConfigureAwait(false) is not null;
            return Results.Ok(new
            {
                enabled = state.Database is not null,
                source = persisted ? "database" : "appsettings",
                config = SandboxConfigStore.ToView(current, state.RepoRoot),
                implementations = ToolSandboxRegistry.Names,
                defaults = new SandboxSettings(),
            });
        });

        app.MapPut("/api/admin/sandbox", async (
            SandboxUpdateRequest request,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，沙箱配置不可写。" });
            }

            SandboxSettings current = state.Config.Tools.Sandbox;
            var settings = new SandboxSettings
            {
                Implementation = string.IsNullOrWhiteSpace(request.Implementation)
                    ? current.Implementation
                    : request.Implementation.Trim().ToLowerInvariant(),
                CustomProvider = request.CustomProvider?.Trim() ?? current.CustomProvider,
                WorkspaceRoot = request.WorkspaceRoot is null
                    ? SandboxRootOrEmpty(current, state.RepoRoot)
                    : request.WorkspaceRoot.Trim(),
                EnvironmentWhitelist = request.EnvironmentWhitelist is null
                    ? current.EnvironmentWhitelist.ToList()
                    : request.EnvironmentWhitelist
                        .Select(name => name.Trim())
                        .Where(name => name.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                MaxStdoutChars = request.MaxStdoutChars ?? current.MaxStdoutChars,
                MaxStderrChars = request.MaxStderrChars ?? current.MaxStderrChars,
                DefaultTimeoutSeconds = request.DefaultTimeoutSeconds ?? current.DefaultTimeoutSeconds,
                MaxTimeoutSeconds = request.MaxTimeoutSeconds ?? current.MaxTimeoutSeconds,
            };

            List<string> errors = SandboxConfigStore.Validate(settings, state.RepoRoot);
            if (errors.Count > 0)
            {
                return Results.BadRequest(new { error = string.Join("；", errors), fields = errors, code = "sandbox_invalid" });
            }

            bool dangerous = SandboxConfigStore.IsDangerous(settings, state.RepoRoot);
            if (dangerous)
            {
                if (request.Confirm != true)
                {
                    return Results.BadRequest(new
                    {
                        error = "该沙箱配置属于危险变更（仓库外根目录 / 敏感环境变量 / 超大限额 / 自定义实现），需要二次确认：confirm=true。",
                        code = "confirm_required",
                        dangerous = true,
                    });
                }

                if (!string.Equals(request.ConfirmText, "SANDBOX", StringComparison.OrdinalIgnoreCase))
                {
                    return Results.BadRequest(new
                    {
                        error = "危险沙箱配置需要 confirmText=\"SANDBOX\" 二次确认。",
                        code = "confirm_text_required",
                        dangerous = true,
                    });
                }
            }

            SandboxSettings? previous = await SandboxConfigStore.LoadAsync(state.Database, cancellationToken)
                .ConfigureAwait(false);

            // 库内路径统一为「仓库内相对 / 仓库外绝对」，换机器后相对路径仍可用。
            settings.WorkspaceRoot = SandboxConfigStore.NormalizeStoredRoot(settings.WorkspaceRoot, state.RepoRoot);
            await SandboxConfigStore.SaveAsync(state.Database, settings, cancellationToken).ConfigureAwait(false);

            AdminMutationResult result;
            try
            {
                result = await state.ConfigReload.ApplyEffectiveAsync("沙箱配置已保存并热生效", null, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                await RollbackSandboxAsync(state, previous, cancellationToken).ConfigureAwait(false);
                return Results.BadRequest(new
                {
                    error = "沙箱配置未通过最终校验，已回滚：" + ex.Message,
                    saved = false,
                    applied = false,
                    rolledBack = true,
                });
            }

            if (result.Queued)
            {
                return Results.Ok(new
                {
                    updated = true,
                    dangerous,
                    queued = true,
                    applied = false,
                    config = SandboxConfigStore.ToView(state.Config.Tools.Sandbox, state.RepoRoot),
                    message = result.Message,
                });
            }

            if (!result.Applied)
            {
                bool rolledBack = await RollbackSandboxAsync(state, previous, cancellationToken).ConfigureAwait(false);
                return Results.BadRequest(new
                {
                    error = "沙箱配置已写入，但运行期应用失败，已回滚：" + result.Message,
                    saved = false,
                    applied = false,
                    rolledBack,
                    code = "sandbox_apply_failed",
                });
            }

            return Results.Ok(new
            {
                updated = true,
                dangerous,
                config = SandboxConfigStore.ToView(state.Config.Tools.Sandbox, state.RepoRoot),
                message = result.Message,
            });
        });

        // 恢复 appsettings 默认：删除数据库覆盖并热重载。
        app.MapPost("/api/admin/sandbox/reset", async (CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，沙箱配置不可重置。" });
            }

            SandboxSettings? previous = await SandboxConfigStore.LoadAsync(state.Database, cancellationToken)
                .ConfigureAwait(false);
            await SandboxConfigStore.ResetAsync(state.Database, cancellationToken).ConfigureAwait(false);
            try
            {
                AdminMutationResult result = await state.ConfigReload
                    .ApplyEffectiveAsync("沙箱配置已恢复默认", null, cancellationToken)
                    .ConfigureAwait(false);
                return Results.Ok(new
                {
                    reset = true,
                    applied = result.Applied,
                    queued = result.Queued,
                    config = SandboxConfigStore.ToView(state.Config.Tools.Sandbox, state.RepoRoot),
                });
            }
            catch (InvalidOperationException ex)
            {
                await RollbackSandboxAsync(state, previous, cancellationToken).ConfigureAwait(false);
                return Results.BadRequest(new { error = "恢复默认失败，已回滚：" + ex.Message, saved = false });
            }
        });
    }

    private static async Task<bool> RollbackSandboxAsync(
        WebHostState state,
        SandboxSettings? previous,
        CancellationToken cancellationToken)
    {
        if (state.Database is null)
        {
            return false;
        }

        try
        {
            if (previous is null)
            {
                await SandboxConfigStore.ResetAsync(state.Database, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SandboxConfigStore.SaveAsync(state.Database, previous, cancellationToken).ConfigureAwait(false);
            }

            // 恢复运行期配置（即使再次失败也返回 false，交由调用方提示）。
            await state.ConfigReload.ApplyEffectiveAsync("沙箱配置已回滚", null, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state.Logger.Warn("sandbox", "沙箱配置回滚失败：" + ex.Message);
            return false;
        }
    }

    private static string SandboxRootOrEmpty(SandboxSettings settings, string repoRoot)
        => string.IsNullOrWhiteSpace(settings.WorkspaceRoot)
            ? string.Empty
            : SandboxConfigStore.NormalizeStoredRoot(settings.WorkspaceRoot, repoRoot);

    /// <summary>事件回放摘要与原始事件（管理端诊断 / 回归脚本使用）。</summary>
    private static void MapSessionEvents(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/session-events/{sessionId}", async (
            string sessionId,
            long? afterSeq,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            if (!SessionManager.IsValidId(sessionId))
            {
                return Results.BadRequest(new { error = "非法的会话 ID。" });
            }

            if (state.Events is null)
            {
                return Results.BadRequest(new { error = "事件存储未启用（需要 database 会话存储）。" });
            }

            SessionEventStats stats = await state.Events.GetStatsAsync(sessionId, cancellationToken).ConfigureAwait(false);
            SessionSnapshotRecord? snapshot = await state.Events
                .ReadLatestSnapshotAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<SessionEventRecord> events = await state.Events
                .ReadAsync(sessionId, Math.Max(0, afterSeq ?? 0), Math.Clamp(limit ?? 200, 1, 1000), cancellationToken)
                .ConfigureAwait(false);
            IReadOnlyList<SessionEventRecord> replayEvents = await state.Events
                .ReadAsync(sessionId, snapshot?.Seq ?? 0, 10_000, cancellationToken)
                .ConfigureAwait(false);
            SessionReplayResult replay = SessionEventProjector.Rebuild(sessionId, snapshot, replayEvents);

            return Results.Ok(new
            {
                sessionId,
                stats,
                snapshot = snapshot is null
                    ? null
                    : new
                    {
                        seq = snapshot.Seq,
                        messageCount = snapshot.MessageCount,
                        reason = snapshot.Reason,
                        createdAt = snapshot.CreatedAt,
                        payloadChars = snapshot.PayloadJson.Length,
                    },
                events = events.Select(item => new
                {
                    seq = item.Seq,
                    type = item.Type,
                    at = item.At,
                    idempotencyKey = item.IdempotencyKey,
                    actor = item.Actor,
                    payload = Preview(item.PayloadJson, 2000),
                    payloadChars = item.PayloadJson.Length,
                }).ToList(),
                replay = new
                {
                    baseSeq = replay.BaseSeq,
                    messageCount = replay.Session?.ChatHistory.Count ?? 0,
                    applied = replay.Applied,
                    skipped = replay.Skipped,
                    warnings = replay.Warnings,
                },
            });
        });

        app.MapPost("/api/admin/session-events/migrate", async (CancellationToken cancellationToken) =>
        {
            if (state.Database is null || state.Events is null)
            {
                return Results.BadRequest(new { error = "事件存储未启用（需要 database 会话存储）。" });
            }

            SessionEventMigrationReport? report = await state.MigrateSessionEventsAsync(cancellationToken)
                .ConfigureAwait(false);
            return report is null
                ? Results.BadRequest(new { error = "事件溯源已关闭（sessions.enableEventSourcing=false）。" })
                : Results.Ok(new { migrated = true, report });
        });
    }

    private static string Preview(string payload, int max)
        => payload.Length <= max ? payload : payload[..max] + "…";
}
