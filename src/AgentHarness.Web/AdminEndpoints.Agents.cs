using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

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
            });
        });

        app.MapGet("/api/admin/agents/{id}/effective", (string id) =>
        {
            bool exists = string.Equals(id, AgentProfileResolver.DefaultId, StringComparison.OrdinalIgnoreCase) ||
                          state.Config.Agents.ContainsKey(id) ||
                          string.Equals(id, state.Config.DefaultAgent, StringComparison.OrdinalIgnoreCase);
            if (!exists)
            {
                return Results.NotFound(new { error = $"智能体 '{id}' 不存在。" });
            }

            return Results.Ok(state.GetEffectiveConfig(id));
        });

        app.MapPost("/api/admin/agents", async (AgentUpsertRequest request, CancellationToken cancellationToken) =>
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

            return await ApplyAndRespondAsync(state, "智能体已创建", ToDto(entity));
        });

        app.MapPut("/api/admin/agents/{id}", async (string id, AgentUpsertRequest request, CancellationToken cancellationToken) =>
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

            AgentConfigEntity entity = BuildAgentEntity(request, existing, id, makeDefault);
            await repo.UpdateAsync(entity);
            if (makeDefault)
            {
                await repo.SetDefaultAsync(id);
            }

            return await ApplyAndRespondAsync(state, "智能体已更新", ToDto(entity));
        });

        app.MapDelete("/api/admin/agents/{id}", async (string id) =>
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
            return await ApplyAndRespondAsync(state, "智能体已删除", new { id });
        });

        app.MapPost("/api/admin/agents/{id}/default", async (string id) =>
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

            await repo.SetDefaultAsync(id);
            AgentConfigEntity updated = await repo.FindAsync(id) ?? existing;
            return await ApplyAndRespondAsync(state, "默认智能体已切换", ToDto(updated));
        });

        // 启停是独立权限（agents.toggle），与编辑（agents.edit）分离。
        app.MapPost("/api/admin/agents/{id}/toggle", async (string id, ToggleRequest request) =>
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

            existing.Enabled = enabled;
            existing.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateAsync(existing);
            return await ApplyAndRespondAsync(state, enabled ? "智能体已启用" : "智能体已禁用", ToDto(existing));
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

        IReadOnlyList<string>? mcpSkillSources = request.Skills?.McpSources;        if (mcpSkillSources is { Count: > 0 })
        {
            bool noMcpSkills = mcpSkillSources.Any(item =>
                item.Equals(AgentProfileResolver.NoMcp, StringComparison.OrdinalIgnoreCase));
            if (noMcpSkills && mcpSkillSources.Count > 1)
            {
                errors.Add($"skills.mcpSources 中的 '{AgentProfileResolver.NoMcp}' 必须单独使用。");
            }
        }

        _ = id;
        return errors;
    }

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
            : JsonSerializer.Serialize(request.Tools, JsonOptions),
        SkillsJson = request.Skills is null
            ? existing?.SkillsJson ?? "{}"
            : JsonSerializer.Serialize(NormalizeSkillSelection(request.Skills), JsonOptions),
        McpServersJson = request.McpServers is null
            ? existing?.McpServersJson ?? "[]"
            : JsonSerializer.Serialize(request.McpServers, JsonOptions),
        Enabled = request.Enabled ?? existing?.Enabled ?? true,
        IsDefault = isDefault,
        UpdatedAt = DateTime.UtcNow,
    };

    /// <summary>
    /// 规范化技能绑定：显式模式（all/selected/off/inherit）优先，旧的 include/exclude 只在模式为空时保留，
    /// 避免同一个档案里同时存在两套互相冲突的规则。
    /// </summary>
    private static AdminSkillSelectionDto NormalizeSkillSelection(AdminSkillSelectionDto skills)
    {
        string? mode = SkillBinding.NormalizeMode(skills.Mode);
        bool legacy = mode is null;
        return new AdminSkillSelectionDto(
            legacy ? skills.Include : [],
            legacy ? skills.Exclude : [],
            skills.AdditionalPaths ?? [],
            skills.EnableScripts,
            skills.McpSources,
            mode,
            SkillBinding.NormalizeNames(skills.Names));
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
            entity.IsSystem);
    }

}
