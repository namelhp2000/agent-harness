using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Web;

public static partial class AdminApi
{
    private static void MapAgents(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/agents", async (CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, agents = Array.Empty<AdminAgentDto>() });
            }

            List<AgentConfigEntity> rows = await new AgentConfigRepository(state.Database).GetAllAsync();
            return Results.Ok(new
            {
                enabled = true,
                defaultAgent = state.Config.DefaultAgent,
                profiles = state.Entries.Select(e => e.Profile.Id).ToList(),
                agents = rows.Select(ToDto).ToList(),
                runtime = state.LastApply,
                runtimeAgents = state.Entries.Select(e => e.Profile.Id).ToList(),
            });
        });

        app.MapGet("/api/admin/agents/{id}/effective", async (string id, CancellationToken cancellationToken) =>
        {
            bool exists = string.Equals(id, AgentProfileResolver.DefaultId, StringComparison.OrdinalIgnoreCase) ||
                          state.Config.Agents.ContainsKey(id) ||
                          string.Equals(id, state.Config.DefaultAgent, StringComparison.OrdinalIgnoreCase);
            if (!exists)
            {
                return Results.NotFound(new { error = $"智能体 '{id}' 不存在。" });
            }

            return Results.Ok(await state.GetEffectiveConfigAsync(id, cancellationToken).ConfigureAwait(false));
        });

        app.MapPost("/api/admin/agents", async (AgentUpsertRequest request, AuthService auth, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string id = (request.Id ?? string.Empty).Trim();
            var repo = new AgentConfigRepository(state.Database);
            if (!IdPattern.IsMatch(id))
            {
                return Invalid("id 只能包含字母、数字、下划线和短横线（1-64）。");
            }

            if (await repo.ExistsAsync(id))
            {
                return Results.Conflict(new { error = $"智能体 '{id}' 已存在。" });
            }

            List<string> errors = ValidateAgent(request, existing: null, id, state.Config);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            bool makeDefault = request.IsDefault ?? false;
            if (!makeDefault && !(await repo.GetAllAsync()).Any())
            {
                makeDefault = true;
            }

            AgentConfigEntity entity = BuildAgentEntity(request, existing: null, id, makeDefault);
            await repo.InsertAsync(entity);
            if (makeDefault)
            {
                await repo.SetDefaultAsync(id);
            }

            IResult result = await ApplyWithRollbackAsync(
                state,
                "智能体已创建",
                ToDto(entity),
                async () =>
                {
                    await repo.DeleteAsync(id);
                    if (makeDefault)
                    {
                        List<AgentConfigEntity> remaining = await repo.GetAllAsync();
                        string? previousDefault = remaining
                            .Where(row => row.IsDefault && !string.Equals(row.Id, id, StringComparison.OrdinalIgnoreCase))
                            .Select(row => row.Id)
                            .FirstOrDefault();
                        if (previousDefault is not null)
                        {
                            await repo.SetDefaultAsync(previousDefault);
                        }
                    }
                });
            await AuditConfigChangeAsync(
                auth,
                context,
                "agents",
                "agent.create",
                "agent",
                id,
                $"name={entity.Name}; model={entity.Model}; default={makeDefault}; " +
                $"tools={entity.ToolsJson}; skills={entity.SkillsJson}; mcp={entity.McpServersJson}");
            return result;
        });

        app.MapPut("/api/admin/agents/{id}", async (string id, AgentUpsertRequest request, AuthService auth, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new AgentConfigRepository(state.Database);
            AgentConfigEntity? existing = await repo.FindAsync(id);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"智能体 '{id}' 不存在。" });
            }

            List<string> errors = ValidateAgent(request, existing, id, state.Config);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            bool makeDefault = request.IsDefault ?? existing.IsDefault;
            bool enable = request.Enabled ?? existing.Enabled;
            if (existing.IsDefault && (!enable || !makeDefault))
            {
                return Invalid("默认智能体不能被禁用或取消默认；请先把其他档案设为默认。");
            }

            int? expectedVersion = ExpectedVersion(context, request.Version);
            AgentConfigEntity snapshot = CloneEntity(existing);
            AgentConfigEntity entity = BuildAgentEntity(request, existing, id, makeDefault);
            using (HarnessMetrics.Measure("agent.put.dbwrite.ms"))
            {
                bool updated = await repo.UpdateAsync(entity, expectedVersion);
                if (!updated)
                {
                    HarnessMetrics.Count("config.version.conflict");
                    AgentConfigEntity? latest = await repo.FindAsync(id);
                    return VersionConflict(context, latest?.Version ?? existing.Version, $"智能体 '{id}' ");
                }

                // 仅在“默认档案真的发生变化”时执行事务式双重写；对已是默认的档案重复保存
                // 每次都跑 SetDefaultAsync 只会白白多一次事务与 fsync。
                if (makeDefault && !existing.IsDefault &&
                    !await repo.SetDefaultAsync(id, entity.Version).ConfigureAwait(false))
                {
                    HarnessMetrics.Count("config.version.conflict");
                    return VersionConflict(context, entity.Version, $"智能体 '{id}' 的默认状态");
                }
            }

            SetETag(context, entity.Version);
            IResult result = await ApplyWithRollbackAsync(
                state,
                "智能体已更新",
                ToDto(entity),
                async () =>
                {
                    // 回滚也走版本条件：若其他实例已写入更高版本，不覆盖新值。
                    await repo.UpdateAsync(snapshot, entity.Version);
                    if (snapshot.IsDefault)
                    {
                        await repo.SetDefaultAsync(snapshot.Id);
                    }
                });
            await AuditConfigChangeAsync(
                auth,
                context,
                "agents",
                "agent.update",
                "agent",
                id,
                $"name={entity.Name}; model={entity.Model}; enabled={entity.Enabled}; default={makeDefault}; " +
                $"tools={entity.ToolsJson}; skills={entity.SkillsJson}; mcp={entity.McpServersJson}");
            return result;
        });

        app.MapPost("/api/admin/agents/{sourceId}/duplicate", async (string sourceId, AgentDuplicateRequest request, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new AgentConfigRepository(state.Database);
            AgentConfigEntity? source = await repo.FindAsync(sourceId);
            if (source is null)
            {
                return Results.NotFound(new { error = $"智能体 '{sourceId}' 不存在。" });
            }

            string id = (request.Id ?? string.Empty).Trim();
            if (!IdPattern.IsMatch(id))
            {
                return Invalid("id 只能包含字母、数字、下划线和短横线（1-64）。");
            }

            if (await repo.ExistsAsync(id))
            {
                return Results.Conflict(new { error = $"智能体 '{id}' 已存在。" });
            }

            string sourceName = string.IsNullOrWhiteSpace(source.Name) ? source.Id : source.Name.Trim();
            string name = string.IsNullOrWhiteSpace(request.Name) ? $"{sourceName} 副本" : request.Name.Trim();
            AgentUpsertRequest upsert = ToDuplicateRequest(source, id, name);
            List<string> errors = ValidateAgent(upsert, existing: null, id, state.Config);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            // 复制品一律不是默认档案：避免把“默认”语义隐式带到新档案上。
            AgentConfigEntity entity = BuildAgentEntity(upsert, existing: null, id, isDefault: false);
            await repo.InsertAsync(entity);
            IResult result = await ApplyWithRollbackAsync(
                state,
                "智能体已复制",
                ToDto(entity),
                async () => await repo.DeleteAsync(id));
            await AuditConfigChangeAsync(
                auth,
                context,
                "agents",
                "agent.duplicate",
                "agent",
                id,
                $"source={sourceId}; name={entity.Name}; model={entity.Model}; enabled={entity.Enabled}; " +
                $"tools={entity.ToolsJson}; skills={entity.SkillsJson}; mcp={entity.McpServersJson}; secrets=not-copied");
            return result;
        });

        app.MapDelete("/api/admin/agents/{id}", async (string id, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new AgentConfigRepository(state.Database);
            AgentConfigEntity? existing = await repo.FindAsync(id);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"智能体 '{id}' 不存在。" });
            }

            if (existing.IsDefault)
            {
                return Invalid("默认智能体不能删除；请先把其他档案设为默认。");
            }

            List<AgentConfigEntity> all = await repo.GetAllAsync();
            if (all.Count(row => row.Enabled) <= 1)
            {
                return Invalid("至少需要保留一个启用的智能体。");
            }

            await repo.DeleteAsync(id);
            IResult result = await ApplyAndRespondAsync(state, "智能体已删除", new { id });
            await AuditConfigChangeAsync(auth, context, "agents", "agent.delete", "agent", id, $"name={existing.Name}");
            return result;
        });

        app.MapPost("/api/admin/agents/{id}/default", async (string id, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new AgentConfigRepository(state.Database);
            AgentConfigEntity? existing = await repo.FindAsync(id);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"智能体 '{id}' 不存在。" });
            }

            if (!existing.Enabled)
            {
                return Invalid("不能把已禁用或未启用的智能体设为默认。");
            }

            int? expectedVersion = ExpectedVersion(context, null);
            if (!await repo.SetDefaultAsync(id, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"智能体 '{id}' ");
            }

            AgentConfigEntity updated = await repo.FindAsync(id) ?? existing;
            SetETag(context, updated.Version);
            IResult result = await ApplyAndRespondAsync(state, "默认智能体已切换", ToDto(updated));
            await AuditConfigChangeAsync(auth, context, "agents", "agent.default", "agent", id, $"previous=default");
            return result;
        });

        // 启停是独立权限（agents.toggle），与编辑（agents.edit）分离。
        app.MapPost("/api/admin/agents/{id}/toggle", async (string id, ToggleRequest request, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new AgentConfigRepository(state.Database);
            AgentConfigEntity? existing = await repo.FindAsync(id);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"智能体 '{id}' 不存在。" });
            }

            bool enabled = request.Enabled ?? !existing.Enabled;
            if (existing.IsDefault && !enabled)
            {
                return Invalid("默认智能体不能被禁用；请先把其他档案设为默认。");
            }

            bool previousEnabled = existing.Enabled;
            int? expectedVersion = ExpectedVersion(context, null);
            existing.Enabled = enabled;
            if (!await repo.UpdateAsync(existing, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"智能体 '{id}' ");
            }

            SetETag(context, existing.Version);
            IResult result = await ApplyWithRollbackAsync(
                state,
                enabled ? "智能体已启用" : "智能体已禁用",
                ToDto(existing),
                async () =>
                {
                    existing.Enabled = previousEnabled;
                    await repo.UpdateAsync(existing, existing.Version);
                });
            await AuditConfigChangeAsync(auth, context, "agents", "agent.toggle", "agent", id, $"enabled={enabled}");
            return result;
        });
    }

    private static List<string> ValidateAgent(AgentUpsertRequest request, AgentConfigEntity? existing, string id, HarnessConfig config)
    {
        var errors = new List<string>();
        // 部分更新（PUT 只传部分字段）时按“请求值 -> 已有值”合并后再校验，避免误报必填错误。
        string? name = request.Name ?? existing?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            errors.Add("name 不能为空。");
        }
        else if (name.Trim().Length > 128)
        {
            errors.Add("name 长度不能超过 128。");
        }

        string model = (request.Model ?? existing?.Model ?? "default").Trim();
        if (!model.Equals("default", StringComparison.OrdinalIgnoreCase) &&
            !config.Models.ContainsKey(model))
        {
            errors.Add($"model 引用了不存在的模型档案 '{model}'。");
        }

        string mode = (request.Mode ?? existing?.Mode ?? "execute").Trim().ToLowerInvariant();
        if (mode is not ("execute" or "plan" or "readonly"))
        {
            errors.Add("mode 只能是 execute、plan 或 readonly。");
        }

        CheckRange(errors, "maxIterations", request.MaxIterations ?? existing?.MaxIterations, 1, 100);
        CheckRange(errors, "maxToolCalls", request.MaxToolCalls ?? existing?.MaxToolCalls, 1, 1000);
        CheckRange(errors, "maxToolResultChars", request.MaxToolResultChars ?? existing?.MaxToolResultChars, 1000, 10_000_000);
        CheckRange(errors, "toolTimeoutSeconds", request.ToolTimeoutSeconds ?? existing?.ToolTimeoutSeconds, 1, 3600);
        CheckRange(errors, "maxOutputTokens", request.MaxOutputTokens ?? existing?.MaxOutputTokens, 1, 2_000_000);
        CheckRange(errors, "compactionTokenBudget", request.CompactionTokenBudget ?? existing?.CompactionTokenBudget, 1000, 2_000_000);
        double? temperature = request.Temperature ?? existing?.Temperature;
        if (temperature is < 0 or > 2)
        {
            errors.Add("temperature 必须在 0-2 之间。");
        }

        List<string>? servers = request.McpServers ?? ParseMcpServers(existing?.McpServersJson);
        if (servers is { Count: > 0 })
        {
            CheckListEntries(errors, "mcpServers", servers, 64);
            bool noMcp = servers.Any(server => server.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase));
            if (noMcp && servers.Count > 1)
            {
                errors.Add($"mcpServers 中的 '{AgentProfileResolver.NoMcp}' 必须单独使用。");
            }

            foreach (string server in servers.Where(server => !server.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)))
            {
                if (!config.McpServers.Any(s => string.Equals(s.Name, server, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"mcpServers 引用了不存在的服务器 '{server}'。");
                }
            }
        }

        string? skillMode = request.Skills?.Mode;
        if (!string.IsNullOrWhiteSpace(skillMode) && !SkillBinding.IsKnownMode(skillMode))
        {
            errors.Add("skills.mode 只能是 inherit / all / selected / off。");
        }

        // 工具绑定：去重、长度、none 互斥；白名单为空表示不限制，不能靠空列表“放开”全局黑名单。
        AdminToolSelectionDto? toolSelection = request.Tools;
        if (toolSelection is not null)
        {
            CheckListEntries(errors, "tools.include", toolSelection.Include, 128);
            CheckListEntries(errors, "tools.exclude", toolSelection.Exclude, 128);
            CheckListEntries(errors, "tools.excludeCategories", toolSelection.ExcludeCategories, 64);
            bool noTools = toolSelection.Include?.Any(item =>
                item.Equals("none", StringComparison.OrdinalIgnoreCase)) == true;
            if (noTools && (toolSelection.Include?.Count ?? 0) > 1)
            {
                errors.Add("tools.include 中的 none 必须单独使用。");
            }
        }

        AdminSkillSelectionDto? skillSelection = request.Skills;
        if (skillSelection is not null)
        {
            CheckListEntries(errors, "skills.names", skillSelection.Names, 128);
            CheckListEntries(errors, "skills.additionalPaths", skillSelection.AdditionalPaths ?? [], 512);
            CheckListEntries(errors, "skills.mcpSources", skillSelection.McpSources, 64);

            if (SkillBinding.NormalizeMode(skillSelection.Mode) == SkillBinding.ModeSelected &&
                (skillSelection.Names is null || skillSelection.Names.Count == 0))
            {
                errors.Add("skills.mode=selected 时至少需要选择一个技能；如需关闭请使用 off。");
            }
        }

        IReadOnlyList<string>? mcpSkillSources = skillSelection?.McpSources;
        if (mcpSkillSources is { Count: > 0 })
        {
            bool noMcpSkills = mcpSkillSources.Any(item =>
                item.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase));
            if (noMcpSkills && mcpSkillSources.Count > 1)
            {
                errors.Add($"skills.mcpSources 中的 '{AgentProfileResolver.NoMcp}' 必须单独使用。");
            }

            foreach (string source in mcpSkillSources.Where(item =>
                         !item.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase)))
            {
                if (!config.McpServers.Any(server => string.Equals(server.Name, source, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"skills.mcpSources 引用了不存在的 MCP 服务器 '{source}'。");
                }
            }
        }

        _ = id;
        return errors;
    }

    /// <summary>把已有档案转换成“新增请求”，用于复制：绑定与运行参数原样带过去，默认标记不带。</summary>
    private static AgentUpsertRequest ToDuplicateRequest(AgentConfigEntity source, string id, string name) => new(
        id,
        name,
        source.Description,
        source.Model,
        source.Instructions,
        source.Mode,
        source.MaxIterations,
        source.MaxToolCalls,
        source.MaxToolResultChars,
        source.ToolTimeoutSeconds,
        source.Temperature,
        source.MaxOutputTokens,
        source.CompactionTokenBudget,
        source.EnableAgentMode,
        source.EnableTodo,
        source.EnableMemory,
        source.EnableSkills,
        source.EnableCompaction,
        Deserialize(source.ToolsJson, new AdminToolSelectionDto([], [], [])),
        Deserialize(source.SkillsJson, new AdminSkillSelectionDto([], [], [], null, [], null, [])),
        Deserialize(source.McpServersJson, new List<string>()),
        source.Enabled,
        IsDefault: false);

    private static List<string>? ParseMcpServers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AgentConfigEntity BuildAgentEntity(AgentUpsertRequest request, AgentConfigEntity? existing, string id, bool isDefault) => new()
    {
        Id = id,
        Name = (request.Name ?? existing?.Name ?? id).Trim(),
        Description = request.Description ?? existing?.Description,
        Model = string.IsNullOrWhiteSpace(request.Model) ? existing?.Model ?? "default" : request.Model.Trim(),
        Instructions = request.Instructions ?? existing?.Instructions,
        Mode = (request.Mode ?? existing?.Mode ?? "execute").Trim().ToLowerInvariant(),
        MaxIterations = request.MaxIterations ?? existing?.MaxIterations ?? 12,
        MaxToolCalls = request.MaxToolCalls ?? existing?.MaxToolCalls ?? 40,
        MaxToolResultChars = request.MaxToolResultChars ?? existing?.MaxToolResultChars ?? 32000,
        ToolTimeoutSeconds = request.ToolTimeoutSeconds ?? existing?.ToolTimeoutSeconds ?? 120,
        Temperature = request.Temperature ?? existing?.Temperature ?? 0.3,
        MaxOutputTokens = request.MaxOutputTokens ?? existing?.MaxOutputTokens,
        CompactionTokenBudget = request.CompactionTokenBudget ?? existing?.CompactionTokenBudget ?? 48000,
        EnableAgentMode = request.EnableAgentMode ?? existing?.EnableAgentMode ?? true,
        EnableTodo = request.EnableTodo ?? existing?.EnableTodo ?? true,
        EnableMemory = request.EnableMemory ?? existing?.EnableMemory ?? true,
        EnableSkills = request.EnableSkills ?? existing?.EnableSkills ?? true,
        EnableCompaction = request.EnableCompaction ?? existing?.EnableCompaction ?? true,
        ToolsJson = request.Tools is null
            ? existing?.ToolsJson ?? "{}"
            : JsonSerializer.Serialize(NormalizeToolSelection(request.Tools), JsonOptions),
        SkillsJson = request.Skills is null
            ? existing?.SkillsJson ?? "{}"
            : JsonSerializer.Serialize(NormalizeSkillSelection(request.Skills), JsonOptions),
        McpServersJson = request.McpServers is null
            ? existing?.McpServersJson ?? "[]"
            : JsonSerializer.Serialize(request.McpServers, JsonOptions),
        Enabled = request.Enabled ?? existing?.Enabled ?? true,
        IsDefault = isDefault,
        Version = existing?.Version ?? 0,
        UpdatedAt = DateTime.UtcNow,
    };

    /// <summary>工具选择字段容忍 JSON 显式 null（旧客户端），统一落成空数组。</summary>
    private static AdminToolSelectionDto NormalizeToolSelection(AdminToolSelectionDto tools) => new(
        tools.Include ?? [],
        tools.Exclude ?? [],
        tools.ExcludeCategories ?? []);

    /// <summary>
    /// 规范化技能绑定：显式模式（all/selected/off/inherit）优先，旧的 include/exclude 只在模式为空时保留，
    /// 避免同一个档案里同时存在两套互相冲突的规则。
    /// </summary>
    private static AdminSkillSelectionDto NormalizeSkillSelection(AdminSkillSelectionDto skills)    {
        string? mode = SkillBinding.NormalizeMode(skills.Mode);
        bool legacy = mode is null;
        return new AdminSkillSelectionDto(
            legacy ? skills.Include : [],
            legacy ? skills.Exclude : [],
            skills.AdditionalPaths ?? [],
            skills.EnableScripts,
            skills.McpSources,
            mode,
            mode == SkillBinding.ModeSelected ? SkillBinding.NormalizeNames(skills.Names) : []);
    }

    private static AdminAgentDto ToDto(AgentConfigEntity entity)
    {
        AdminToolSelectionDto tools = Deserialize(entity.ToolsJson, new AdminToolSelectionDto([], [], []));
        AdminSkillSelectionDto skills = Deserialize(entity.SkillsJson, new AdminSkillSelectionDto([], [], [], null, [], null, []));
        return new AdminAgentDto(
            entity.Id,
            entity.Name,
            entity.Description,
            entity.Model,
            entity.Instructions,
            entity.Mode,
            entity.MaxIterations,
            entity.MaxToolCalls,
            entity.MaxToolResultChars,
            entity.ToolTimeoutSeconds,
            entity.Temperature,
            entity.MaxOutputTokens,
            entity.CompactionTokenBudget,
            entity.EnableAgentMode,
            entity.EnableTodo,
            entity.EnableMemory,
            entity.EnableSkills,
            entity.EnableCompaction,
            tools,
            skills,
            Deserialize(entity.McpServersJson, new List<string>()),
            entity.Enabled,
            entity.IsDefault,
            entity.UpdatedAt,
            entity.IsSystem,
            entity.Version);
    }

}
