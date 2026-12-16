using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

/// <summary>
/// 配置管理 API（/api/admin/*）：智能体、工具、MCP、技能四类实体的增删改查。
/// 职责边界：
/// - 本层只做校验、DTO 映射与数据库写入；
/// - 配置注入与运行时重建交给 Hosting 的 DatabaseConfigStore 与 WebHostState；
/// - 前端只通过这里读写配置，不直接接触数据库。
/// </summary>
public static class AdminApi
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NamePattern = new("^[A-Za-z0-9_][A-Za-z0-9_.*-]{0,127}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> ModuleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "shell", "http", "time", "todo",
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static void MapAdminApi(this WebApplication app, WebHostState state)
    {
        MapAgents(app, state);
        MapTools(app, state);
        MapMcp(app, state);
        MapSkills(app, state);
        MapDatabase(app, state);

        ModelAdminApi.Map(app, state);
    }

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

    private static void MapTools(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/tools", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, tools = Array.Empty<AdminToolDto>() });
            }

            List<ToolConfigEntity> rows = await new ToolConfigRepository(state.Database).GetAllAsync();
            return Results.Ok(new
            {
                enabled = true,
                modules = rows.Where(row => ModuleNames.Contains(row.Name)).Select(row => row.Name).ToList(),
                tools = rows.Select(ToDto).ToList(),
            });
        });

        app.MapPost("/api/admin/tools", async (ToolUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string name = (request.Name ?? string.Empty).Trim();
            if (!NamePattern.IsMatch(name))
            {
                return Invalid("name 只能包含字母、数字、下划线、点、星号与短横线（1-128）。");
            }

            string kind = string.IsNullOrWhiteSpace(request.Kind)
                ? (ModuleNames.Contains(name) ? "module" : "tool")
                : request.Kind.Trim().ToLowerInvariant();
            if (kind is not ("module" or "tool"))
            {
                return Invalid("kind 只能是 module 或 tool。");
            }

            if (kind == "module" && !ModuleNames.Contains(name))
            {
                return Invalid($"内置工具模块只能是：{string.Join(" / ", ModuleNames)}。");
            }

            var repo = new ToolConfigRepository(state.Database);
            if (await repo.ExistsAsync(name))
            {
                return Results.Conflict(new { error = $"工具配置 '{name}' 已存在。" });
            }

            List<string> errors = ValidateTool(request, kind, name);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            ToolConfigEntity entity = BuildToolEntity(request, existing: null, name, kind);
            await repo.InsertAsync(entity);
            return await ApplyAndRespondAsync(state, "工具配置已创建", ToDto(entity));
        });

        app.MapPut("/api/admin/tools/{name}", async (string name, ToolUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ToolConfigRepository(state.Database);
            ToolConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"工具配置 '{name}' 不存在。" });
            }

            List<string> errors = ValidateTool(request, existing.Kind, name);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            ToolConfigEntity entity = BuildToolEntity(request, existing, name, existing.Kind);
            await repo.UpdateAsync(entity);
            return await ApplyAndRespondAsync(state, "工具配置已更新", ToDto(entity));
        });

        app.MapDelete("/api/admin/tools/{name}", async (string name) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ToolConfigRepository(state.Database);
            ToolConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"工具配置 '{name}' 不存在。" });
            }

            if (string.Equals(existing.Kind, "module", StringComparison.OrdinalIgnoreCase))
            {
                return Invalid("内置工具模块不能删除；如需关闭请使用禁用。");
            }

            await repo.DeleteAsync(name);
            return await ApplyAndRespondAsync(state, "工具配置已删除", new { name });
        });

        app.MapPost("/api/admin/tools/{name}/toggle", async (string name, ToggleRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ToolConfigRepository(state.Database);
            ToolConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"工具配置 '{name}' 不存在。" });
            }

            existing.Enabled = request.Enabled ?? !existing.Enabled;
            existing.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateAsync(existing);
            return await ApplyAndRespondAsync(state, existing.Enabled ? "工具已启用" : "工具已禁用", ToDto(existing));
        });
    }

    private static void MapMcp(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/mcp-servers", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, servers = Array.Empty<AdminMcpServerDto>() });
            }

            List<McpServerConfigEntity> rows = await new McpServerConfigRepository(state.Database).GetAllAsync();
            return Results.Ok(new
            {
                enabled = true,
                running = state.Runtime.McpToolsets.Select(t => t.Client.ServerName).ToList(),
                servers = rows.Select(ToDto).ToList(),
            });
        });

        app.MapPost("/api/admin/mcp-servers", async (McpServerUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string name = (request.Name ?? string.Empty).Trim();
            if (!NamePattern.IsMatch(name))
            {
                return Invalid("name 只能包含字母、数字、下划线、点、星号与短横线（1-64）。");
            }

            var repo = new McpServerConfigRepository(state.Database);
            if (await repo.ExistsAsync(name))
            {
                return Results.Conflict(new { error = $"MCP 服务器 '{name}' 已存在。" });
            }

            List<string> errors = ValidateMcp(request, existing: null, name);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            McpServerConfigEntity entity = BuildMcpEntity(request, existing: null, name);
            await repo.InsertAsync(entity);
            return await ApplyAndRespondAsync(state, "MCP 服务器已创建", ToDto(entity));
        });

        app.MapPut("/api/admin/mcp-servers/{name}", async (string name, McpServerUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new McpServerConfigRepository(state.Database);
            McpServerConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            List<string> errors = ValidateMcp(request, existing, name);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            McpServerConfigEntity entity = BuildMcpEntity(request, existing, name);
            await repo.UpdateAsync(entity);
            return await ApplyAndRespondAsync(state, "MCP 服务器已更新", ToDto(entity));
        });

        app.MapDelete("/api/admin/mcp-servers/{name}", async (string name) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new McpServerConfigRepository(state.Database);
            if (!await repo.ExistsAsync(name))
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            string? referencedBy = state.Config.Agents
                .FirstOrDefault(pair => pair.Value.McpServers?.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
                .Key;
            if (referencedBy is not null)
            {
                return Invalid($"MCP 服务器仍被智能体 '{referencedBy}' 引用，请先解除引用。");
            }

            await repo.DeleteAsync(name);
            return await ApplyAndRespondAsync(state, "MCP 服务器已删除", new { name });
        });

        app.MapPost("/api/admin/mcp-servers/{name}/toggle", async (string name, ToggleRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new McpServerConfigRepository(state.Database);
            McpServerConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            existing.Enabled = request.Enabled ?? !existing.Enabled;
            existing.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateAsync(existing);
            return await ApplyAndRespondAsync(state, existing.Enabled ? "MCP 服务器已启用" : "MCP 服务器已禁用", ToDto(existing));
        });
    }

    private static void MapSkills(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/skills", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, skills = Array.Empty<AdminSkillDto>() });
            }

            List<SkillConfigEntity> rows = await new SkillConfigRepository(state.Database).GetAllAsync();
            return Results.Ok(new
            {
                enabled = true,
                skills = rows.Select(row => ToDto(row, state)).ToList(),
            });
        });

        app.MapPost("/api/admin/skills", async (SkillUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string name = (request.Name ?? string.Empty).Trim();
            if (name.Length is 0 or > 128)
            {
                return Invalid("name 长度需在 1-128 之间。");
            }

            string kind = (request.Kind ?? "directory").Trim().ToLowerInvariant();
            var repo = new SkillConfigRepository(state.Database);
            if (await repo.ExistsAsync(name))
            {
                return Results.Conflict(new { error = $"技能配置 '{name}' 已存在。" });
            }

            List<string> errors = ValidateSkill(request, kind, state.RepoRoot, existing: null);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            SkillConfigEntity entity = BuildSkillEntity(request, existing: null, name, kind);
            await repo.InsertAsync(entity);
            return await ApplyAndRespondAsync(state, "技能配置已创建", ToDto(entity, state));
        });

        app.MapPut("/api/admin/skills/{**name}", async (string name, SkillUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new SkillConfigRepository(state.Database);
            SkillConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"技能配置 '{name}' 不存在。" });
            }

            string kind = (request.Kind ?? existing.Kind).Trim().ToLowerInvariant();
            List<string> errors = ValidateSkill(request, kind, state.RepoRoot, existing);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            SkillConfigEntity entity = BuildSkillEntity(request, existing, name, kind);
            await repo.UpdateAsync(entity);
            return await ApplyAndRespondAsync(state, "技能配置已更新", ToDto(entity, state));
        });

        app.MapDelete("/api/admin/skills/{**name}", async (string name) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new SkillConfigRepository(state.Database);
            if (!await repo.ExistsAsync(name))
            {
                return Results.NotFound(new { error = $"技能配置 '{name}' 不存在。" });
            }

            await repo.DeleteAsync(name);
            return await ApplyAndRespondAsync(state, "技能配置已删除", new { name });
        });

        app.MapPost("/api/admin/skills/toggle/{**name}", async (string name, ToggleRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new SkillConfigRepository(state.Database);
            SkillConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"技能配置 '{name}' 不存在。" });
            }

            existing.Enabled = request.Enabled ?? !existing.Enabled;
            existing.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateAsync(existing);
            return await ApplyAndRespondAsync(state, existing.Enabled ? "技能已启用" : "技能已禁用", ToDto(existing, state));
        });

        // 导入开源技能：zip 包或 Git 仓库。导入后落在 skills/imported/<name>，
        // 位于默认扫描路径下，重载运行时即可被发现与调用，无需改代码。
        app.MapPost("/api/admin/skills/import/zip", async (HttpRequest request) =>
        {
            if (!request.HasFormContentType)
            {
                return Invalid("请以 multipart/form-data 上传 zip 文件。");
            }

            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync();
            }
            catch (InvalidDataException)
            {
                return Invalid("无法解析上传的表单内容。");
            }

            IFormFile? file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
            {
                return Invalid("请选择要导入的 zip 文件。");
            }

            if (file.Length > SkillImporter.MaxArchiveBytes)
            {
                return Invalid($"zip 包不能超过 {SkillImporter.MaxArchiveBytes / 1024 / 1024} MB。");
            }

            try
            {
                await using Stream stream = file.OpenReadStream();
                SkillImportResult result = SkillImporter.ImportZip(stream, state.RepoRoot, state.Config);
                return await ApplyAndRespondAsync(state, $"已导入 {result.Imported.Count} 个技能", ImportSummary(result));
            }
            catch (InvalidDataException)
            {
                return Invalid("zip 文件损坏或格式不受支持。");
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }
        }).DisableAntiforgery();

        app.MapPost("/api/admin/skills/import/git", async (SkillGitImportRequest request, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Url))
            {
                return Invalid("url 不能为空。");
            }

            try
            {
                SkillImportResult result = await SkillImporter.ImportGitAsync(
                    request.Url.Trim(),
                    request.Path,
                    state.RepoRoot,
                    state.Config,
                    cancellationToken);
                return await ApplyAndRespondAsync(state, $"已导入 {result.Imported.Count} 个技能", ImportSummary(result));
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }
        });
    }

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
            HarnessConfig fresh = ConfigLoader.Load(null, state.RepoRoot, validate: false);
            if (state.Database is not null)
            {
                await DatabaseConfigStore.ApplyAsync(state.Database, fresh, state.RepoRoot);
            }

            try
            {
                ConfigLoader.ValidateOrThrow(fresh, state.RepoRoot, "appsettings + database");
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }

            return await ApplyConfigAsync(state, fresh, "配置已重新加载", null);
        });
    }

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
        return await ApplyConfigAsync(state, baseline, message, report);
    }

    internal static async Task<IResult> ApplyAndRespondAsync(WebHostState state, string message, object? entity)
    {
        HarnessConfig fresh = ConfigLoader.Load(null, state.RepoRoot, validate: false);
        if (state.Database is not null)
        {
            await DatabaseConfigStore.ApplyAsync(state.Database, fresh, state.RepoRoot);
        }

        try
        {
            ConfigLoader.ValidateOrThrow(fresh, state.RepoRoot, "appsettings + database");
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { error = "配置未通过最终校验，已写入数据库但未应用：" + ex.Message, saved = true, applied = false });
        }

        return await ApplyConfigAsync(state, fresh, message, entity);
    }

    private static async Task<IResult> ApplyConfigAsync(WebHostState state, HarnessConfig fresh, string message, object? entity)
    {
        try
        {
            await state.ApplyConfigAndReloadAsync(fresh);
            return Results.Ok(new AdminMutationResult(
                true,
                true,
                true,
                message,
                entity is null ? BuildRuntimeSummary(state) : entity));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return Results.Ok(new AdminMutationResult(
                true,
                true,
                false,
                message + "；配置已保存，运行期应用失败：" + ex.Message,
                entity));
        }
    }

    private static object ImportSummary(SkillImportResult result) => new
    {
        imported = result.Imported,
        skipped = result.Skipped,
        directory = result.RelativeRoot,
    };

    private static object BuildRuntimeSummary(WebHostState state) => new
    {
        agents = state.Entries.Select(e => e.Profile.Id).ToList(),
        tools = state.Runtime.Tools.Count(state.Runtime.IsToolAllowed),
        skills = state.Runtime.Skills.Count,
        mcpServers = state.Runtime.McpToolsets.Select(t => t.Client.ServerName).ToList(),
        defaultAgent = state.Config.DefaultAgent,
    };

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
        if (mode is not ("execute" or "plan"))
        {
            errors.Add("mode 只能是 execute 或 plan。");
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

    private static List<string> ValidateTool(ToolUpsertRequest request, string kind, string name)
    {
        var errors = new List<string>();
        _ = name;
        if (kind == "module" && !ModuleNames.Contains(name))
        {
            errors.Add("内置模块名只能是 file / shell / http / time / todo。");
        }

        if (request.Settings is { ValueKind: JsonValueKind.Object } settings)
        {
            if (string.Equals(name, "file", StringComparison.OrdinalIgnoreCase) && kind == "module")
            {
                CheckSettingsRange(errors, settings, "maxReadBytes", 1024, 1_000_000_000);
                CheckSettingsRange(errors, settings, "maxSearchResults", 1, 100_000);
            }
            else if (string.Equals(name, "shell", StringComparison.OrdinalIgnoreCase) && kind == "module")
            {
                CheckSettingsRange(errors, settings, "timeoutSeconds", 1, 3600);
                CheckSettingsRange(errors, settings, "maxOutputChars", 1000, 10_000_000);
            }
            else if (string.Equals(name, "http", StringComparison.OrdinalIgnoreCase) && kind == "module")
            {
                CheckSettingsRange(errors, settings, "maxChars", 100, 1_000_000);
                CheckSettingsRange(errors, settings, "timeoutSeconds", 1, 300);
            }
        }
        else if (request.Settings is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
        {
            errors.Add("settings 必须是 JSON 对象。");
        }

        return errors;
    }

    private static List<string> ValidateMcp(McpServerUpsertRequest request, McpServerConfigEntity? existing, string name)
    {
        var errors = new List<string>();
        _ = name;
        // 部分更新时沿用已有传输配置，避免仅修改超时等字段被误判为缺少 command/url。
        string transport = (request.Transport ?? existing?.Transport ?? "stdio").Trim().ToLowerInvariant();
        if (transport is not ("stdio" or "http"))
        {
            errors.Add("transport 只能是 stdio 或 http。");
        }

        if (transport == "http")
        {
            string? url = request.Url ?? existing?.Url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add("http 传输需要合法的 http/https URL。");
            }
        }
        else if (string.IsNullOrWhiteSpace(request.Command ?? existing?.Command))
        {
            errors.Add("stdio 传输需要 command。");
        }

        CheckRange(errors, "timeoutSeconds", request.TimeoutSeconds ?? existing?.TimeoutSeconds, 1, 3600);
        return errors;
    }

    private static List<string> ValidateSkill(
        SkillUpsertRequest request,
        string kind,
        string repoRoot,
        SkillConfigEntity? existing)
    {
        var errors = new List<string>();
        if (kind is not ("directory" or "inline"))
        {
            errors.Add("kind 只能是 directory 或 inline。");
            return errors;
        }

        if (kind == "directory")
        {
            string? path = request.Path ?? existing?.Path;
            if (string.IsNullOrWhiteSpace(path))
            {
                errors.Add("directory 类型需要 path。");
            }
            else
            {
                string absolute = Path.IsPathRooted(path)
                    ? Path.GetFullPath(path)
                    : Path.GetFullPath(Path.Combine(repoRoot, path));
                if (!Directory.Exists(absolute))
                {
                    errors.Add($"技能目录不存在：{path}");
                }
            }
        }
        else if (string.IsNullOrWhiteSpace(request.Body ?? existing?.Body))
        {
            errors.Add("inline 类型需要 body。");
        }

        return errors;
    }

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
            : JsonSerializer.Serialize(request.Skills, JsonOptions),
        McpServersJson = request.McpServers is null
            ? existing?.McpServersJson ?? "[]"
            : JsonSerializer.Serialize(request.McpServers, JsonOptions),
        Enabled = request.Enabled ?? existing?.Enabled ?? true,
        IsDefault = isDefault,
        UpdatedAt = DateTime.UtcNow,
    };

    private static ToolConfigEntity BuildToolEntity(ToolUpsertRequest request, ToolConfigEntity? existing, string name, string kind) => new()
    {
        Name = name,
        Kind = kind,
        Category = (request.Category ?? existing?.Category ??
                    (kind == "module" ? name : "general")).Trim().ToLowerInvariant(),
        Enabled = request.Enabled ?? existing?.Enabled ?? true,
        Description = request.Description ?? existing?.Description,
        SettingsJson = request.Settings is { ValueKind: JsonValueKind.Object } settings
            ? settings.GetRawText()
            : existing?.SettingsJson ?? "{}",
        UpdatedAt = DateTime.UtcNow,
    };

    private static McpServerConfigEntity BuildMcpEntity(McpServerUpsertRequest request, McpServerConfigEntity? existing, string name)
    {
        string transport = (request.Transport ?? existing?.Transport ?? "stdio").Trim().ToLowerInvariant();
        return new McpServerConfigEntity
        {
            Name = name,
            Transport = transport,
            Command = request.Command ?? existing?.Command ?? "dotnet",
            ArgsJson = request.Args is null ? existing?.ArgsJson ?? "[]" : JsonSerializer.Serialize(request.Args, JsonOptions),
            EnvJson = request.Env is null ? existing?.EnvJson ?? "{}" : JsonSerializer.Serialize(request.Env, JsonOptions),
            Url = request.Url ?? existing?.Url ?? string.Empty,
            HeadersJson = request.Headers is null ? existing?.HeadersJson ?? "{}" : JsonSerializer.Serialize(request.Headers, JsonOptions),
            Enabled = request.Enabled ?? existing?.Enabled ?? true,
            RequireApproval = request.RequireApproval ?? existing?.RequireApproval ?? false,
            Required = request.Required ?? existing?.Required ?? false,
            TimeoutSeconds = request.TimeoutSeconds ?? existing?.TimeoutSeconds ?? 60,
            ToolAllowJson = request.ToolAllow is null ? existing?.ToolAllowJson ?? "[]" : JsonSerializer.Serialize(request.ToolAllow, JsonOptions),
            ToolDenyJson = request.ToolDeny is null ? existing?.ToolDenyJson ?? "[]" : JsonSerializer.Serialize(request.ToolDeny, JsonOptions),
            ExposeResourcesAsTools = request.ExposeResourcesAsTools ?? existing?.ExposeResourcesAsTools ?? false,
            ExposePromptsAsTools = request.ExposePromptsAsTools ?? existing?.ExposePromptsAsTools ?? false,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private static SkillConfigEntity BuildSkillEntity(SkillUpsertRequest request, SkillConfigEntity? existing, string name, string kind) => new()
    {
        Name = name,
        Kind = kind,
        Path = kind == "directory" ? (request.Path ?? existing?.Path) : null,
        Description = request.Description ?? existing?.Description,
        Body = kind == "inline" ? (request.Body ?? existing?.Body) : null,
        Enabled = request.Enabled ?? existing?.Enabled ?? true,
        UpdatedAt = DateTime.UtcNow,
    };

    private static AdminAgentDto ToDto(AgentConfigEntity entity)
    {
        AdminToolSelectionDto tools = Deserialize(entity.ToolsJson, new AdminToolSelectionDto([], [], []));
        AdminSkillSelectionDto skills = Deserialize(entity.SkillsJson, new AdminSkillSelectionDto([], [], [], null, []));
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

    private static AdminToolDto ToDto(ToolConfigEntity entity) => new(
        entity.Name,
        entity.Kind,
        entity.Category,
        entity.Enabled,
        entity.Description,
        ParseSettings(entity.SettingsJson),
        ModuleNames.Contains(entity.Name),
        entity.UpdatedAt,
        entity.IsSystem);

    private static AdminMcpServerDto ToDto(McpServerConfigEntity entity) => new(
        entity.Name,
        entity.Transport,
        entity.Command,
        Deserialize(entity.ArgsJson, new List<string>()),
        Deserialize(entity.EnvJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        entity.Url,
        Deserialize(entity.HeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        entity.Enabled,
        entity.RequireApproval,
        entity.Required,
        entity.TimeoutSeconds,
        Deserialize(entity.ToolAllowJson, new List<string>()),
        Deserialize(entity.ToolDenyJson, new List<string>()),
        entity.ExposeResourcesAsTools,
        entity.ExposePromptsAsTools,
        entity.UpdatedAt,
        entity.IsSystem);

    private static AdminSkillDto ToDto(SkillConfigEntity entity, WebHostState state) => new(
        entity.Name,
        entity.Kind,
        entity.Path,
        entity.Description,
        entity.Body,
        entity.Enabled,
        ResolveSkills(state, entity),
        entity.UpdatedAt,
        entity.IsSystem);

    /// <summary>目录来源下实际加载到的技能名，方便在配置页核对“目录 → 技能”的映射。</summary>
    private static IReadOnlyList<string> ResolveSkills(WebHostState state, SkillConfigEntity entity)
    {
        if (!string.Equals(entity.Kind, "directory", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(entity.Path))
        {
            return [];
        }

        string root = Path.IsPathRooted(entity.Path)
            ? Path.GetFullPath(entity.Path)
            : Path.GetFullPath(Path.Combine(state.RepoRoot, entity.Path));
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return state.Runtime.Skills
            .Where(skill =>
            {
                string directory = Path.GetFullPath(skill.DirectoryPath);
                return directory.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                       directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            })
            .Select(skill => skill.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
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
