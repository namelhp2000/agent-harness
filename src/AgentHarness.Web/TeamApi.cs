using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.MultiAgent;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

/// <summary>多智能体团队与运行 API。</summary>
public static class TeamApi
{
    private const int MaxGoalChars = 20_000;

    public static void Map(WebApplication app, WebHostState state, TeamRunManager manager)
    {
        app.MapGet("/api/teams", async (
            string? q,
            bool? enabled,
            int? page,
            int? pageSize,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, items = Array.Empty<TeamDto>(), total = 0 });
            }

            (IReadOnlyList<AgentTeamEntity> items, int total) = await manager.Teams
                .ListAsync(q, enabled, page ?? 1, pageSize ?? 20, cancellationToken)
                .ConfigureAwait(false);
            Dictionary<string, int> counts = await manager.Teams
                .CountMembersAsync(items.Select(item => item.Id), cancellationToken)
                .ConfigureAwait(false);
            Dictionary<string, TeamRunEntity> latestRuns = await manager.Runs
                .GetLatestByTeamIdsAsync(items.Select(item => item.Id).ToList(), cancellationToken)
                .ConfigureAwait(false);
            Dictionary<string, (int Agents, int Completed, int Failed, int Handoffs)> runStats = await manager.Runs
                .GetRunStatsAsync(latestRuns.Values.Select(run => run.Id).ToList(), cancellationToken)
                .ConfigureAwait(false);
            var dtos = new List<TeamDto>();
            foreach (AgentTeamEntity item in items)
            {
                IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams
                    .ListMembersAsync(item.Id, cancellationToken)
                    .ConfigureAwait(false);
                TeamDto dto = TeamDto.From(item, members);
                dto.MemberCount = counts.TryGetValue(item.Id, out int count) ? count : members.Count;
                if (latestRuns.TryGetValue(item.Id, out TeamRunEntity? latest))
                {
                    dto.LastRun = BuildRunSummary(
                        latest,
                        runStats.TryGetValue(latest.Id, out var stats) ? stats : (0, 0, 0, 0));
                }

                dtos.Add(dto);
            }

            return Results.Ok(new { enabled = true, items = dtos, total, page = page ?? 1, pageSize = pageSize ?? 20 });
        });

        app.MapGet("/api/teams/{id}", async (string id, WebHostState host, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.NotFound(new { error = "数据库未启用。" });
            }

            AgentTeamEntity? team = await manager.Teams.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (team is null)
            {
                return Results.NotFound(new { error = "团队不存在。", code = "team_not_found" });
            }

            IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams
                .ListMembersAsync(id, cancellationToken)
                .ConfigureAwait(false);
            (IReadOnlyList<TeamRunEntity> runs, _) = await manager.Runs
                .ListAsync(id, null, null, 1, 1, cancellationToken)
                .ConfigureAwait(false);
            TeamDto dto = TeamDto.From(team, members);
            TeamRunEntity? latest = runs.FirstOrDefault();
            dto.LastRun = latest is null
                ? null
                : BuildRunSummary(latest, await manager.Runs.GetRunCountsAsync(latest.Id, cancellationToken).ConfigureAwait(false));
            return Results.Ok(dto);
        });

        app.MapGet("/api/teams/{id}/options", (string id, WebHostState host) =>
        {
            var agents = host.Entries
                .OrderBy(entry => entry.Profile.IsDefault ? 0 : 1)
                .ThenBy(entry => entry.Profile.Id, StringComparer.Ordinal)
                .Select(entry => new
                {
                    id = entry.Profile.Id,
                    name = entry.Profile.Name,
                    description = entry.Profile.Description,
                    tools = entry.Runtime.Tools
                        .Where(entry.Runtime.IsToolAllowed)
                        .Select(tool => new { name = tool.Name, category = host.ResolveToolCategory(tool.Name) })
                        .OrderBy(tool => tool.name, StringComparer.Ordinal)
                        .ToList(),
                    skills = entry.Runtime.Skills.Select(skill => skill.Name).OrderBy(name => name, StringComparer.Ordinal).ToList(),
                    mcpServers = entry.Runtime.McpToolsets.Select(toolset => toolset.ServerName).OrderBy(name => name, StringComparer.Ordinal).ToList(),
                })
                .ToList();
            return Results.Ok(new { agents });
        });

        app.MapPost("/api/teams", async (
            TeamUpsertRequest request,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理团队。" });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            string? actor = principal?.User.Id;
            string id = (request.Id ?? string.Empty).Trim();
            TeamDefinition definition = BuildDefinition(id, request, existing: null);
            var errors = new List<string>(TeamValidation.Validate(definition).Errors);
            if (await manager.Teams.ExistsAsync(id, cancellationToken).ConfigureAwait(false))
            {
                errors.Add($"团队 '{id}' 已存在。");
            }

            if (errors.Count == 0)
            {
                errors.AddRange(TeamValidation.ValidateCapabilities(definition, manager.CapabilityCatalog).Errors);
                errors.AddRange((await ValidateNestedAsync(manager, definition, cancellationToken).ConfigureAwait(false)).Errors);
            }

            if (errors.Count > 0)
            {
                return Results.BadRequest(new { error = "团队配置校验失败。", code = "team_invalid", fields = errors });
            }

            AgentTeamEntity entity = TeamContracts.ToEntity(definition, actor);
            await manager.Teams.CreateAsync(entity, TeamContracts.ToMemberEntities(definition), cancellationToken)
                .ConfigureAwait(false);
            await RecordAuditAsync(state, "create", definition.Id, actor, $"创建团队 {definition.Name}（{definition.Members.Count} 名成员）")
                .ConfigureAwait(false);
            return Results.Created($"/api/teams/{definition.Id}", TeamDto.From(entity, TeamContracts.ToMemberEntities(definition)));
        });

        app.MapPut("/api/teams/{id}", async (
            string id,
            TeamUpsertRequest request,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理团队。" });
            }

            AgentTeamEntity? existing = await manager.Teams.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return Results.NotFound(new { error = "团队不存在。", code = "team_not_found" });
            }

            IReadOnlyList<AgentTeamMemberEntity> existingMembers = await manager.Teams
                .ListMembersAsync(id, cancellationToken)
                .ConfigureAwait(false);
            TeamDefinition definition = BuildDefinition(id, request, TeamContracts.ToDefinition(existing, existingMembers));
            var errors = new List<string>(TeamValidation.Validate(definition).Errors);
            if (errors.Count == 0)
            {
                errors.AddRange(TeamValidation.ValidateCapabilities(definition, manager.CapabilityCatalog).Errors);
                errors.AddRange((await ValidateNestedAsync(manager, definition, cancellationToken).ConfigureAwait(false)).Errors);
                errors.AddRange((await ValidateReferrersAsync(manager, definition, cancellationToken).ConfigureAwait(false)).Errors);
                if (existing.Enabled && !definition.Enabled)
                {
                    IReadOnlyList<string> referencing = await ListReferencingTeamIdsAsync(manager, id, cancellationToken).ConfigureAwait(false);
                    foreach (string referrer in referencing)
                    {
                        AgentTeamEntity? owner = await manager.Teams.GetAsync(referrer, cancellationToken).ConfigureAwait(false);
                        if (owner is { Enabled: true })
                        {
                            errors.Add($"团队被 '{referrer}' 引用，无法停用；请先解除嵌套引用。");
                        }
                    }
                }
            }

            if (errors.Count > 0)
            {
                return Results.BadRequest(new { error = "团队配置校验失败。", code = "team_invalid", fields = errors });
            }

            int expected = request.Version ?? ReadIfMatch(context) ?? existing.Version;
            AuthPrincipal? principal = context.GetPrincipal();
            string? actor = principal?.User.Id;
            AgentTeamEntity entity = TeamContracts.ToEntity(definition, actor, expected);
            entity.CreatedAt = existing.CreatedAt;
            entity.IsSystem = existing.IsSystem;
            entity.SeedSource = existing.SeedSource;
            bool updated = await manager.Teams
                .UpdateAsync(entity, TeamContracts.ToMemberEntities(definition), expected, cancellationToken)
                .ConfigureAwait(false);
            if (!updated)
            {
                return Results.Conflict(new { error = "团队已被其他用户修改，请刷新后重试。", code = "version_conflict" });
            }

            await RecordAuditAsync(state, "update", id, actor, $"更新团队 {definition.Name}").ConfigureAwait(false);
            AgentTeamEntity? saved = await manager.Teams.GetAsync(id, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams.ListMembersAsync(id, cancellationToken).ConfigureAwait(false);
            return Results.Ok(TeamDto.From(saved ?? entity, members));
        });

        app.MapDelete("/api/teams/{id}", async (string id, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理团队。" });
            }

            AgentTeamEntity? existing = await manager.Teams.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return Results.NotFound(new { error = "团队不存在。", code = "team_not_found" });
            }

            if (existing.IsSystem)
            {
                return Results.Conflict(new { error = "系统内置团队不能删除，可停用后保留历史。", code = "team_system" });
            }

            if (await manager.Runs.HasActiveRunsAsync(id, cancellationToken).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = "团队存在排队/运行中/暂停的运行，请先取消。", code = "team_in_use" });
            }

            IReadOnlyList<string> referencing = await ListReferencingTeamIdsAsync(manager, id, cancellationToken).ConfigureAwait(false);
            if (referencing.Count > 0)
            {
                return Results.Conflict(new
                {
                    error = $"团队被 {string.Join("、", referencing)} 引用，删除会产生悬空引用；请先解除嵌套引用。",
                    code = "team_referenced",
                    referrers = referencing,
                });
            }

            bool deleted = await manager.Teams.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            if (!deleted)
            {
                return Results.NotFound(new { error = "团队不存在。", code = "team_not_found" });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            await RecordAuditAsync(state, "delete", id, principal?.User.Id, $"删除团队 {existing.Name}").ConfigureAwait(false);
            return Results.Ok(new { deleted = true, id });
        });

        app.MapPost("/api/team-runs", async (
            TeamRunStartRequest request,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法启动团队运行。" });
            }

            string teamId = (request.TeamId ?? string.Empty).Trim();
            string goal = (request.Goal ?? string.Empty).Trim();
            if (goal.Length is < 2 or > MaxGoalChars)
            {
                return Results.BadRequest(new { error = $"goal 长度需在 2-{MaxGoalChars} 之间。", code = "team_invalid" });
            }

            AgentTeamEntity? entity = await manager.Teams.GetAsync(teamId, cancellationToken).ConfigureAwait(false);
            if (entity is null)
            {
                return Results.NotFound(new { error = "团队不存在。", code = "team_not_found" });
            }

            IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams
                .ListMembersAsync(teamId, cancellationToken)
                .ConfigureAwait(false);
            TeamDefinition definition = TeamContracts.ToDefinition(entity, members);
            TeamValidationResult validation = TeamValidation.ValidateBeforeRun(definition, 0);
            TeamValidationResult nested = await ValidateNestedAsync(manager, definition, cancellationToken).ConfigureAwait(false);
            if (!validation.Ok || !nested.Ok)
            {
                var fields = validation.Errors.Concat(nested.Errors).ToList();
                return Results.BadRequest(new { error = "团队不满足运行条件。", code = "team_invalid", fields });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            string? approvalMode = null;
            if (!string.IsNullOrWhiteSpace(request.ApprovalMode))
            {
                if (!ApprovalBroker.TryParseModeName(request.ApprovalMode, out ApprovalMode parsedMode))
                {
                    return Results.BadRequest(new { error = "未知审批模式，可选：readonly / all / deny。" });
                }

                approvalMode = ApprovalBroker.ToName(parsedMode);
            }

            TeamRunEntity run;
            try
            {
                run = await manager.StartRunAsync(
                    definition,
                    goal,
                    string.IsNullOrWhiteSpace(request.Input) ? null : request.Input!.Trim(),
                    request.SessionId,
                    request.ParentAgentId,
                    principal?.User.Id,
                    cancellationToken,
                    approvalMode).ConfigureAwait(false);
            }
            catch (TeamValidationException ex)
            {
                return Results.BadRequest(new { error = "团队不满足运行条件。", code = "team_invalid", fields = ex.Errors });
            }

            await RecordAuditAsync(
                state,
                "run",
                run.Id,
                principal?.User.Id,
                $"启动团队 {definition.Name}（{definition.Strategy}，{definition.Members.Count} 名成员）").ConfigureAwait(false);
            return Results.Accepted($"/api/team-runs/{run.Id}", BuildRunSummary(run));
        });

        app.MapGet("/api/team-runs", async (
            string? teamId,
            string? status,
            string? parentRunId,
            int? page,
            int? pageSize,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, items = Array.Empty<TeamRunSummaryDto>(), total = 0 });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            string? owner = CanSeeAllRuns(principal) ? null : principal?.User.Id;
            (IReadOnlyList<TeamRunEntity> runs, int total) = await manager.Runs
                .ListAsync(teamId, status, owner, page ?? 1, pageSize ?? 20, cancellationToken, parentRunId)
                .ConfigureAwait(false);
            Dictionary<string, (int Agents, int Completed, int Failed, int Handoffs)> stats = await manager.Runs
                .GetRunStatsAsync(runs.Select(run => run.Id).ToList(), cancellationToken)
                .ConfigureAwait(false);
            var items = runs
                .Where(run => CanAccess(run, principal))
                .Select(run => BuildRunSummary(
                    run,
                    stats.TryGetValue(run.Id, out var value) ? value : (0, 0, 0, 0)))
                .ToList();
            return Results.Ok(new { enabled = true, items, total, page = page ?? 1, pageSize = pageSize ?? 20 });
        });

        // 观测指标：恢复次数/拒绝原因/预算超支/交接失败，供审计与运维排障使用。
        app.MapGet("/api/team-runs/metrics", async (HttpContext context, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.NotFound(new { error = "数据库未启用。" });
            }

            if (!CanSeeAllRuns(context.GetPrincipal()))
            {
                return Results.Json(new { error = "无权查看团队运行指标。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            int queued = await manager.Runs.CountByStatusAsync("queued", cancellationToken).ConfigureAwait(false);
            int running = await manager.Runs.CountByStatusAsync("running", cancellationToken).ConfigureAwait(false);
            int paused = await manager.Runs.CountByStatusAsync("paused", cancellationToken).ConfigureAwait(false);
            int completed = await manager.Runs.CountByStatusAsync("completed", cancellationToken).ConfigureAwait(false);
            int failed = await manager.Runs.CountByStatusAsync("failed", cancellationToken).ConfigureAwait(false);
            int interrupted = await manager.Runs.CountByStatusAsync("interrupted", cancellationToken).ConfigureAwait(false);
            int budgetExhausted = await manager.Runs.CountByStatusAsync("budget_exhausted", cancellationToken).ConfigureAwait(false);
            int recoveries = await manager.Runs.CountEventsByTypeAsync("team_run_recovered", cancellationToken).ConfigureAwait(false);
            int recoverRejected = await manager.Runs.CountEventsByTypeAsync("team_run_recover_rejected", cancellationToken).ConfigureAwait(false);
            int checkpoints = await manager.Runs.CountEventsByTypeAsync("team_checkpoint", cancellationToken).ConfigureAwait(false);
            int budgetWarnings = await manager.Runs.CountEventsByTypeAsync("team_budget_warning", cancellationToken).ConfigureAwait(false);
            int handoffRejected = await manager.Runs.CountHandoffsByStatusAsync("rejected", cancellationToken).ConfigureAwait(false);
            int handoffPending = await manager.Runs.CountHandoffsByStatusAsync("pending", cancellationToken).ConfigureAwait(false);

            return Results.Ok(new
            {
                runs = new { queued, running, paused, completed, failed, interrupted, budgetExhausted },
                recovery = new { recovered = recoveries, rejected = recoverRejected },
                checkpoints,
                budget = new { warnings = budgetWarnings, exhaustedRuns = budgetExhausted },
                handoff = new { rejected = handoffRejected, pending = handoffPending },
                // 事件闸门数量：所有运行结束后应回落到 0（迟到事件除外），用于验证回收。
                eventGates = manager.EventGateCount,
            });
        });

        app.MapGet("/api/team-runs/{id}", async (string id, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.NotFound(new { error = "数据库未启用。" });
            }

            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            if (!CanAccess(run, principal))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            IReadOnlyList<TeamAgentRunEntity> agents = await manager.Runs.ListAgentRunsAsync(id, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<TeamHandoffEntity> handoffs = await manager.Runs.ListHandoffsAsync(id, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<TeamArtifactEntity> artifacts = await manager.Runs.ListArtifactsAsync(id, cancellationToken).ConfigureAwait(false);
            TeamRunResult? result = null;
            if (!string.IsNullOrWhiteSpace(run.ResultJson))
            {
                try
                {
                    result = JsonSerializer.Deserialize<TeamRunResult>(run.ResultJson, TeamContracts.JsonOptions);
                }
                catch (JsonException)
                {
                    result = null;
                }
            }

            return Results.Ok(new TeamRunDetailDto
            {
                Run = BuildRunSummary(run, (agents.Count, agents.Count(a => a.Status == "completed"), agents.Count(a => a.Status is "failed" or "timedout" or "budget_exhausted" or "interrupted"), handoffs.Count)),
                Budget = ParseBudget(run.BudgetJson),
                Usage = result?.Usage ?? new TeamUsage(),
                Agents = agents.Select(TeamAgentRunDto.From).ToList(),
                Handoffs = handoffs.Select(TeamHandoffDto.From).ToList(),
                Artifacts = artifacts.Select(TeamArtifactDto.From).ToList(),
                Result = result,
                HasCheckpoint = await manager.Runs.HasCheckpointAsync(id, cancellationToken).ConfigureAwait(false),
            });
        });

        app.MapPost("/api/team-runs/{id}/cancel", async (
            string id,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            AuthPrincipal? principal = context.GetPrincipal();
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            if (!CanAccess(run, principal))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            bool cancelled = await manager
                .CancelAsync(id, RunTerminationReasons.UserCancel, principal?.User.Id, cancellationToken)
                .ConfigureAwait(false);
            if (!cancelled)
            {
                return Results.Conflict(new { error = "运行已结束，无法取消。", code = "run_terminal" });
            }

            await RecordAuditAsync(state, "cancel", id, principal?.User.Id, "取消团队运行").ConfigureAwait(false);
            return Results.Ok(new { cancelled = true, id });
        });

        // 运行级审批模式：只影响该团队运行的成员子会话，不改动其他用户/其他团队。
        app.MapPost("/api/team-runs/{id}/approval-mode", async (
            string id,
            ApprovalModeRequest request,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            if (!CanAccess(run, principal))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (principal is null || !principal.User.Permissions.Contains("approval.mode", StringComparer.Ordinal))
            {
                return Results.Json(new { error = "缺少 approval.mode 权限，无法切换审批模式。", code = "mode_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (TeamContracts.IsTerminal(run.Status))
            {
                return Results.Conflict(new { error = "运行已结束，无法修改审批模式。", code = "run_terminal" });
            }

            if (!ApprovalBroker.TryParseModeName(request.Mode, out ApprovalMode mode))
            {
                return Results.BadRequest(new { error = "未知审批模式，可选：readonly / all / deny。" });
            }

            string modeName = ApprovalBroker.ToName(mode);
            if (!await manager.SetApprovalModeAsync(id, modeName, cancellationToken).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = "审批模式写入失败。", code = "run_terminal" });
            }

            await RecordAuditAsync(state, "approval-mode", id, principal.User.Id, $"团队运行审批模式切换为 {modeName}").ConfigureAwait(false);
            return Results.Ok(new { runId = id, mode = modeName, scope = "team" });
        });

        app.MapPost("/api/team-runs/{id}/pause", async (string id, HttpContext context, CancellationToken cancellationToken) =>
        {
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            if (!CanAccess(run, context.GetPrincipal()))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            bool paused = await manager.PauseAsync(id, cancellationToken).ConfigureAwait(false);
            return paused
                ? Results.Ok(new { paused = true, id })
                : Results.Conflict(new { error = "只有 running 状态可以暂停。", code = "run_not_running" });
        });

        app.MapPost("/api/team-runs/{id}/resume", async (string id, HttpContext context, CancellationToken cancellationToken) =>
        {
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            if (!CanAccess(run, context.GetPrincipal()))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            bool resumed = await manager.ResumeAsync(id, cancellationToken).ConfigureAwait(false);
            return resumed
                ? Results.Ok(new { resumed = true, id })
                : Results.Conflict(new { error = "只有 paused 状态可以恢复。", code = "run_not_paused" });
        });

        // 从最近检查点恢复 interrupted 运行：已完成成员不重复执行。
        app.MapPost("/api/team-runs/{id}/recover", async (string id, HttpContext context, CancellationToken cancellationToken) =>
        {
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            AuthPrincipal? principal = context.GetPrincipal();
            if (!CanAccess(run, principal))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (run.Status == "running" && run.LeaseUntil is { } leaseUntil && leaseUntil > DateTime.UtcNow)
            {
                await manager.PersistEventAsync(
                    id,
                    "team_run_recover_rejected",
                    new { runId = id, reason = "lease_active", leaseUntil }).ConfigureAwait(false);
                return Results.Conflict(new
                {
                    error = "运行租约仍然有效，说明实例仍在执行；请等待租约过期或先取消。",
                    code = "run_lease_active",
                });
            }

            if (run.Status != "interrupted")
            {
                await manager.PersistEventAsync(
                    id,
                    "team_run_recover_rejected",
                    new { runId = id, reason = "not_interrupted", status = run.Status }).ConfigureAwait(false);
                return Results.Conflict(new { error = "只有 interrupted 状态可以从检查点恢复。", code = "run_not_interrupted" });
            }

            if (!await manager.Runs.HasCheckpointAsync(id, cancellationToken).ConfigureAwait(false))
            {
                await manager.PersistEventAsync(
                    id,
                    "team_run_recover_rejected",
                    new { runId = id, reason = "checkpoint_missing" }).ConfigureAwait(false);
                return Results.Conflict(new { error = "该运行没有可用检查点，无法恢复。", code = "checkpoint_missing" });
            }

            bool recovered = await manager.RecoverAsync(id, cancellationToken).ConfigureAwait(false);
            if (!recovered)
            {
                return Results.Conflict(new { error = "恢复失败，运行状态已变化。", code = "run_not_interrupted" });
            }

            await RecordAuditAsync(state, "recover", id, principal?.User.Id, "从检查点恢复团队运行").ConfigureAwait(false);
            return Results.Ok(new { recovered = true, id });
        });

        app.MapGet("/api/team-runs/{id}/artifacts/{artifactId}", async (
            string id,
            string artifactId,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                return Results.NotFound(new { error = "运行不存在。", code = "run_not_found" });
            }

            if (!CanAccess(run, context.GetPrincipal()))
            {
                return Results.Json(new { error = "无权访问该团队运行。", code = "run_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
            }

            TeamArtifactEntity? artifact = await manager.Runs.GetArtifactAsync(artifactId, cancellationToken).ConfigureAwait(false);
            if (artifact is null || !string.Equals(artifact.RunId, id, StringComparison.Ordinal))
            {
                return Results.NotFound(new { error = "产物不存在。", code = "artifact_not_found" });
            }

            return Results.Ok(TeamArtifactDto.From(artifact));
        });

        app.MapGet("/api/team-runs/{id}/events", async (
            string id,
            long? afterSeq,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            TeamRunEntity? run = await manager.Runs.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (run is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = "运行不存在。", code = "run_not_found" }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!CanAccess(run, context.GetPrincipal()))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await StreamEventsAsync(state, manager, context, id, afterSeq ?? 0, cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>加载团队引用图并校验环/重复委派/深度；无嵌套成员时直接通过。</summary>
    private static async Task<TeamValidationResult> ValidateNestedAsync(
        TeamRunManager manager,
        TeamDefinition definition,
        CancellationToken cancellationToken)
    {
        if (!definition.Members.Any(member => !string.IsNullOrWhiteSpace(member.TeamId)))
        {
            return TeamValidationResult.Success;
        }

        IReadOnlyList<AgentTeamEntity> all = await manager.Teams.ListAllAsync(cancellationToken).ConfigureAwait(false);
        var graph = new Dictionary<string, TeamDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentTeamEntity entity in all)
        {
            if (string.Equals(entity.Id, definition.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams
                .ListMembersAsync(entity.Id, cancellationToken)
                .ConfigureAwait(false);
            graph[entity.Id] = TeamContracts.ToDefinition(entity, members);
        }

        graph[definition.Id] = definition;
        return TeamValidation.ValidateNestedGraph(definition, graph);
    }

    /// <summary>被修改团队的所有引用方（反查成员 NestedTeamId），用于删除/停用保护。</summary>
    private static async Task<IReadOnlyList<string>> ListReferencingTeamIdsAsync(
        TeamRunManager manager,
        string teamId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams
            .ListReferencingMembersAsync(teamId, cancellationToken)
            .ConfigureAwait(false);
        return members
            .Select(member => member.TeamId)
            .Where(id => !string.Equals(id, teamId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 修改被引用团队后，重新校验“能到达该团队”的所有引用方：
    /// 深度/环/重复委派可能因本次修改而失效，不能只校验被编辑团队自身。
    /// </summary>
    private static async Task<TeamValidationResult> ValidateReferrersAsync(
        TeamRunManager manager,
        TeamDefinition definition,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        IReadOnlyList<string> referrers = await ListReferencingTeamIdsAsync(manager, definition.Id, cancellationToken).ConfigureAwait(false);
        if (referrers.Count == 0)
        {
            return new TeamValidationResult(errors);
        }

        IReadOnlyList<AgentTeamEntity> all = await manager.Teams.ListAllAsync(cancellationToken).ConfigureAwait(false);
        var graph = new Dictionary<string, TeamDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentTeamEntity entity in all)
        {
            if (string.Equals(entity.Id, definition.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IReadOnlyList<AgentTeamMemberEntity> members = await manager.Teams
                .ListMembersAsync(entity.Id, cancellationToken)
                .ConfigureAwait(false);
            graph[entity.Id] = TeamContracts.ToDefinition(entity, members);
        }

        graph[definition.Id] = definition;
        foreach (string referrer in referrers)
        {
            if (!graph.TryGetValue(referrer, out TeamDefinition? root))
            {
                continue;
            }

            foreach (string error in TeamValidation.ValidateNestedGraph(root, graph).Errors)
            {
                errors.Add($"引用方 '{referrer}'：{error}");
            }
        }

        return new TeamValidationResult(errors);
    }

    private static TeamBudgetSnapshot? ParseBudget(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TeamBudgetSnapshot>(json, TeamContracts.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TeamRunSummaryDto BuildRunSummary(        TeamRunEntity run,
        (int Agents, int Completed, int Failed, int Handoffs) counts = default)
    {
        TeamRunSummaryDto dto = TeamRunSummaryDto.From(run, counts.Agents, counts.Completed, counts.Failed, counts.Handoffs);
        if (!string.IsNullOrWhiteSpace(run.ResultJson))
        {
            try
            {
                TeamRunResult? result = JsonSerializer.Deserialize<TeamRunResult>(run.ResultJson, TeamContracts.JsonOptions);
                dto.Summary = result?.Summary;
            }
            catch (JsonException)
            {
                // 结果损坏时保留摘要为空，不阻塞列表。
            }
        }

        return dto;
    }

    private static TeamDefinition BuildDefinition(string id, TeamUpsertRequest request, TeamDefinition? existing)
    {
        List<TeamMemberDto> memberDtos = request.Members ?? existing?.Members.Select(ToDto).ToList() ?? [];
        IReadOnlyList<TeamMemberDefinition> members = memberDtos.Select(member => new TeamMemberDefinition
        {
            MemberId = (member.MemberId ?? string.Empty).Trim(),
            AgentId = (member.AgentId ?? string.Empty).Trim(),
            TeamId = string.IsNullOrWhiteSpace(member.TeamId) ? null : member.TeamId.Trim(),
            Name = (member.Name ?? string.Empty).Trim(),
            Role = ParseRole(member.Role),
            SortOrder = member.SortOrder,
            Weight = member.Weight,
            Enabled = member.Enabled,
            ToolAllow = NormalizeList(member.ToolAllow),
            SkillAllow = NormalizeList(member.SkillAllow),
            McpAllow = NormalizeList(member.McpAllow),
            Instructions = string.IsNullOrWhiteSpace(member.Instructions) ? null : member.Instructions.Trim(),
        }).ToList();

        return new TeamDefinition
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(request.Name) ? existing?.Name ?? string.Empty : request.Name.Trim(),
            Description = request.Description ?? existing?.Description,
            Strategy = request.Strategy is null ? existing?.Strategy ?? TeamStrategy.Sequential : ParseStrategy(request.Strategy),
            FailurePolicy = request.FailurePolicy is null ? existing?.FailurePolicy ?? TeamFailurePolicy.FailFast : ParsePolicy(request.FailurePolicy),
            MaxMembers = request.MaxMembers ?? existing?.MaxMembers ?? 12,
            MaxConcurrency = request.MaxConcurrency ?? existing?.MaxConcurrency ?? 3,
            MaxDepth = request.MaxDepth ?? existing?.MaxDepth ?? 1,
            MaxTokens = request.MaxTokens ?? existing?.MaxTokens ?? 100_000,
            MaxWallClockSeconds = request.MaxWallClockSeconds ?? existing?.MaxWallClockSeconds ?? 900,
            MaxHandoffs = request.MaxHandoffs ?? existing?.MaxHandoffs ?? 12,
            MaxRounds = request.MaxRounds ?? existing?.MaxRounds ?? 3,
            MaxRetries = request.MaxRetries ?? existing?.MaxRetries ?? 0,
            SupervisorMemberId = request.SupervisorMemberId ?? existing?.SupervisorMemberId,
            Enabled = request.Enabled ?? existing?.Enabled ?? true,
            Members = members,
        };
    }

    private static TeamMemberDto ToDto(TeamMemberDefinition member) => new()
    {
        MemberId = member.MemberId,
        AgentId = member.AgentId,
        TeamId = member.TeamId,
        Name = member.Name,
        Role = TeamContracts.ToWire(member.Role),
        SortOrder = member.SortOrder,
        Weight = member.Weight,
        Enabled = member.Enabled,
        ToolAllow = member.ToolAllow,
        SkillAllow = member.SkillAllow,
        McpAllow = member.McpAllow,
        Instructions = member.Instructions,
    };

    private static IReadOnlyList<string>? NormalizeList(IReadOnlyList<string>? values)
        => values is null
            ? null
            : values.Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static TeamStrategy ParseStrategy(string value) => value.Trim().ToLowerInvariant() switch
    {
        "parallel" => TeamStrategy.Parallel,
        "supervisor" => TeamStrategy.Supervisor,
        "groupchat" or "group_chat" or "group-chat" => TeamStrategy.GroupChat,
        "debate" => TeamStrategy.Debate,
        "sequential" => TeamStrategy.Sequential,
        _ => (TeamStrategy)(-1),
    };

    private static TeamFailurePolicy ParsePolicy(string value) => value.Trim().ToLowerInvariant() switch
    {
        "continue" => TeamFailurePolicy.Continue,
        "fail_fast" or "failfast" => TeamFailurePolicy.FailFast,
        _ => (TeamFailurePolicy)(-1),
    };

    private static TeamMemberRole ParseRole(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "lead" => TeamMemberRole.Lead,
        "supervisor" => TeamMemberRole.Supervisor,
        "reviewer" => TeamMemberRole.Reviewer,
        _ => TeamMemberRole.Worker,
    };

    private static int? ReadIfMatch(HttpContext context)
    {
        string? value = context.Request.Headers.IfMatch.ToString();
        return int.TryParse(value.Trim('"'), out int version) ? version : null;
    }

    /// <summary>
    /// 只有拥有运行权限且数据范围为 all 的角色（admin/operator）能读取全部团队运行；
    /// 仅查看权限的账号（viewer）只能看到本人发起的运行，避免跨用户读取运行树与产物。
    /// </summary>
    private static bool CanSeeAllRuns(AuthPrincipal? principal)
        => principal is not null &&
           string.Equals(principal.User.DataScope, "all", StringComparison.OrdinalIgnoreCase) &&
           principal.User.Permissions.Contains("teams.run", StringComparer.Ordinal);

    private static bool CanAccess(TeamRunEntity run, AuthPrincipal? principal)
    {
        if (principal is null)
        {
            return false;
        }

        if (CanSeeAllRuns(principal))
        {
            return true;
        }

        return string.IsNullOrWhiteSpace(run.OwnerUserId) ||
               string.Equals(run.OwnerUserId, principal.User.Id, StringComparison.Ordinal);
    }

    private static async Task RecordAuditAsync(
        WebHostState state,
        string action,
        string resourceId,
        string? actor,
        string summary)
    {
        if (state.Database is null)
        {
            return;
        }

        try
        {
            await state.Database.RecordConfigChangeAsync(
                "teams",
                resourceId,
                action,
                actor,
                HealthEndpoints.InstanceId,
                summary).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            state.Logger.Warn("team", $"团队审计写入失败（{action} {resourceId}）：{ex.Message}");
        }
    }

    private static async Task StreamEventsAsync(
        WebHostState state,
        TeamRunManager manager,
        HttpContext context,
        string runId,
        long afterSeq,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

        (Guid subscriptionId, System.Threading.Channels.ChannelReader<TeamSseMessage> reader) = manager.Hub.Subscribe(runId);
        long lastSeq = afterSeq;
        DateTime lastHeartbeat = DateTime.UtcNow;
        int idlePolls = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IReadOnlyList<TeamRunEventEntity> persisted = await manager.Runs
                    .ListEventsAsync(runId, lastSeq, 200, cancellationToken)
                    .ConfigureAwait(false);
                foreach (TeamRunEventEntity item in persisted)
                {
                    await WriteFrameAsync(context, item.Seq, item.Type, item.PayloadJson, cancellationToken).ConfigureAwait(false);
                    lastSeq = item.Seq;
                    idlePolls = 0;
                }

                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task<bool> waitTask = reader.WaitToReadAsync(readCts.Token).AsTask();
                Task delayTask = Task.Delay(TimeSpan.FromMilliseconds(700), cancellationToken);
                Task finished = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
                if (finished == waitTask && await waitTask.ConfigureAwait(false))
                {
                    while (reader.TryRead(out TeamSseMessage? message))
                    {
                        if (message.Seq is { } seq)
                        {
                            if (seq <= lastSeq)
                            {
                                continue;
                            }

                            lastSeq = seq;
                        }

                        string json = JsonSerializer.Serialize(message.Data, TeamContracts.JsonOptions);
                        await WriteFrameAsync(context, message.Seq, message.Event, json, cancellationToken).ConfigureAwait(false);
                        idlePolls = 0;
                    }
                }
                else
                {
                    readCts.Cancel();
                    try
                    {
                        await waitTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 本轮没有实时事件。
                    }
                }

                if (DateTime.UtcNow - lastHeartbeat >= TimeSpan.FromSeconds(5))
                {
                    await context.Response.WriteAsync(": ping\n\n", cancellationToken).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
                    lastHeartbeat = DateTime.UtcNow;
                }

                idlePolls++;
                if (idlePolls >= 3)
                {
                    TeamRunEntity? latest = await manager.Runs.GetAsync(runId, cancellationToken).ConfigureAwait(false);
                    if (latest is not null && TeamContracts.IsTerminal(latest.Status))
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开。
        }
        catch (IOException)
        {
            // 连接关闭。
        }
        finally
        {
            manager.Hub.Unsubscribe(runId, subscriptionId);
        }
    }

    private static async Task WriteFrameAsync(
        HttpContext context,
        long? seq,
        string eventName,
        string json,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        if (seq is { } id)
        {
            builder.Append("id: ").Append(id).Append('\n');
        }

        builder.Append("event: ").Append(eventName).Append('\n')
            .Append("data: ").Append(json).Append("\n\n");
        await context.Response.WriteAsync(builder.ToString(), cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
