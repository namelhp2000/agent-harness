using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Data;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 模型档案与插件生态 API。
/// 模型档案按名称被智能体引用，每个档案独立配置 provider / model / endpoint / 密钥环境变量；
/// 密钥本身永不入库，只保存环境变量名。
/// </summary>
internal static class ModelAdminApi
{
    private static readonly Regex NamePattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Map(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/models", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new
                {
                    enabled = false,
                    providers = ModelProviderRegistry.List(),
                    models = Array.Empty<AdminModelDto>(),
                });
            }

            List<ModelConfigEntity> rows = await new ModelConfigRepository(state.Database).GetAllAsync();
            return Results.Ok(new
            {
                enabled = true,
                providers = ModelProviderRegistry.List(),
                models = rows.Select(ToDto).ToList(),
            });
        });

        app.MapPost("/api/admin/models", async (ModelUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string name = (request.Name ?? string.Empty).Trim();
            var repo = new ModelConfigRepository(state.Database);
            if (!NamePattern.IsMatch(name))
            {
                return Invalid("name 只能包含字母、数字、下划线和短横线（1-64）。");
            }

            if (await repo.ExistsAsync(name))
            {
                return Results.Conflict(new { error = $"模型档案 '{name}' 已存在。" });
            }

            List<string> errors = Validate(request, existing: null, state.Config);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            List<ModelConfigEntity> rows = await repo.GetAllAsync();
            bool makeDefault = request.IsDefault ?? rows.Count == 0;
            ModelConfigEntity entity = BuildEntity(request, existing: null, name, makeDefault);
            await repo.InsertAsync(entity);
            if (makeDefault)
            {
                await repo.SetDefaultAsync(name);
            }

            return await AdminApi.ApplyAndRespondAsync(state, "模型档案已创建", ToDto(entity));
        });

        app.MapPut("/api/admin/models/{name}", async (string name, ModelUpsertRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ModelConfigRepository(state.Database);
            ModelConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"模型档案 '{name}' 不存在。" });
            }

            List<string> errors = Validate(request, existing, state.Config);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            bool enable = request.Enabled ?? existing.Enabled;
            bool makeDefault = request.IsDefault ?? existing.IsDefault;
            if (existing.IsDefault && (!enable || !makeDefault))
            {
                return Invalid("默认模型不能被禁用或取消默认；请先把其他档案设为默认。");
            }

            if (!enable && (await repo.GetAllAsync()).Count(row => row.Enabled && !row.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == 0)
            {
                return Invalid("至少需要保留一个启用的模型档案。");
            }

            ModelConfigEntity entity = BuildEntity(request, existing, name, makeDefault);
            await repo.UpdateAsync(entity);
            if (makeDefault)
            {
                await repo.SetDefaultAsync(name);
            }

            return await AdminApi.ApplyAndRespondAsync(state, "模型档案已更新", ToDto(entity));
        });

        app.MapDelete("/api/admin/models/{name}", async (string name) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ModelConfigRepository(state.Database);
            ModelConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"模型档案 '{name}' 不存在。" });
            }

            if (existing.IsDefault)
            {
                return Invalid("默认模型不能删除；请先把其他档案设为默认。");
            }

            List<AgentConfigEntity> agents = await new AgentConfigRepository(state.Database).GetAllAsync();
            List<string> references = agents
                .Where(agent => string.Equals(agent.Model, name, StringComparison.OrdinalIgnoreCase))
                .Select(agent => agent.Id)
                .ToList();
            if (references.Count > 0)
            {
                return Invalid($"模型档案被智能体引用：{string.Join("、", references)}；请先切换这些智能体的模型。");
            }

            if ((await repo.GetAllAsync()).Count(row => row.Enabled) <= 1)
            {
                return Invalid("至少需要保留一个启用的模型档案。");
            }

            await repo.DeleteAsync(name);
            return await AdminApi.ApplyAndRespondAsync(state, "模型档案已删除", new { name });
        });

        app.MapPost("/api/admin/models/{name}/default", async (string name) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ModelConfigRepository(state.Database);
            ModelConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"模型档案 '{name}' 不存在。" });
            }

            if (!existing.Enabled)
            {
                return Invalid("不能把已禁用的模型设为默认。");
            }

            await repo.SetDefaultAsync(name);
            ModelConfigEntity updated = await repo.FindAsync(name) ?? existing;
            return await AdminApi.ApplyAndRespondAsync(state, "默认模型已切换", ToDto(updated));
        });

        app.MapPost("/api/admin/models/{name}/toggle", async (string name, ToggleRequest request) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            var repo = new ModelConfigRepository(state.Database);
            ModelConfigEntity? existing = await repo.FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"模型档案 '{name}' 不存在。" });
            }

            bool enabled = request.Enabled ?? !existing.Enabled;
            if (existing.IsDefault && !enabled)
            {
                return Invalid("默认模型不能被禁用；请先把其他档案设为默认。");
            }

            if (!enabled)
            {
                List<ModelConfigEntity> all = await repo.GetAllAsync();
                if (all.Count(row => row.Enabled && !row.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) == 0)
                {
                    return Invalid("至少需要保留一个启用的模型档案。");
                }
            }

            existing.Enabled = enabled;
            existing.UpdatedAt = DateTime.UtcNow;
            await repo.UpdateAsync(existing);
            return await AdminApi.ApplyAndRespondAsync(state, enabled ? "模型档案已启用" : "模型档案已禁用", ToDto(existing));
        });

        app.MapGet("/api/admin/plugins", () =>
        {
            var plugins = state.Plugins?.Plugins
                .Select(item => new AdminPluginDto(item.Name, item.Description, item.Version, item.Assembly, item.Type, item.Error))
                .ToList() ?? [];
            return Results.Ok(new AdminPluginOverviewDto(
                state.Config.Plugins.Enabled,
                plugins,
                ModelProviderRegistry.List()
                    .Select(item => new AdminModelProviderDto(
                        item.Name, item.Description, item.RequiresApiKey, item.IsOffline, item.Aliases))
                    .ToList(),
                ToolPluginRegistry.List().Select(item => $"{item.Name}（{item.Category}）").ToList(),
                McpTransportRegistry.List().Select(item => $"{item.Name}（{item.Description}）").ToList(),
                SkillSourceRegistry.List().Select(item => $"{item.Type}（{item.Description}）").ToList()));
        });
    }

    private static List<string> Validate(ModelUpsertRequest request, ModelConfigEntity? existing, HarnessConfig config)
    {
        var errors = new List<string>();
        // 部分更新（PUT 未传 provider）时应沿用已有档案的 provider，而不是回退到 openai。
        string provider = (request.Provider ?? existing?.Provider ?? "openai").Trim().ToLowerInvariant();
        if (!ModelProviderRegistry.IsKnown(provider))
        {
            errors.Add($"provider 非法：'{provider}'（可用：{ModelProviderRegistry.Names}）。");
        }

        string model = request.Model ?? existing?.Model ?? string.Empty;
        if (string.IsNullOrWhiteSpace(model))
        {
            errors.Add("model 不能为空。");
        }

        var settings = new ModelSettings
        {
            Provider = provider,
            Model = model,
            BaseUrl = request.BaseUrl ?? existing?.BaseUrl ?? string.Empty,
            ApiVersion = request.ApiVersion ?? existing?.ApiVersion ?? string.Empty,
            TimeoutSeconds = request.TimeoutSeconds ?? existing?.TimeoutSeconds ?? 180,
            MaxRetries = request.MaxRetries ?? existing?.MaxRetries ?? 2,
            ExtraHeaders = request.ExtraHeaders is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(request.ExtraHeaders, StringComparer.OrdinalIgnoreCase),
        };
        ConfigLoader.NormalizeModelSettings(settings);

        bool offline = provider is "mock" or "offline";
        if (!offline)
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                errors.Add("baseUrl 不能为空（该 provider 没有可用的默认地址）。");
            }
            else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out Uri? uri) ||
                     (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add($"baseUrl 必须是 http/https 绝对地址：'{settings.BaseUrl}'。");
            }
        }

        if (settings.TimeoutSeconds is < 5 or > 3600)
        {
            errors.Add("timeoutSeconds 必须在 5-3600 之间。");
        }

        if (settings.MaxRetries is < 0 or > 10)
        {
            errors.Add("maxRetries 必须在 0-10 之间。");
        }

        if (!string.IsNullOrWhiteSpace(request.ApiKeyEnv))
        {
            string keyEnv = request.ApiKeyEnv.Trim();
            if (!keyEnv.All(character => char.IsLetterOrDigit(character) || character == '_'))
            {
                errors.Add("apiKeyEnv 必须是环境变量名（字母、数字、下划线）。");
            }
        }

        _ = config;
        return errors;
    }

    private static ModelConfigEntity BuildEntity(
        ModelUpsertRequest request,
        ModelConfigEntity? existing,
        string name,
        bool isDefault)
    {
        var settings = new ModelSettings
        {
            Provider = (request.Provider ?? existing?.Provider ?? "openai").Trim().ToLowerInvariant(),
            Model = request.Model ?? existing?.Model ?? "gpt-4o-mini",
            BaseUrl = request.BaseUrl ?? existing?.BaseUrl ?? string.Empty,
            ApiVersion = request.ApiVersion ?? existing?.ApiVersion ?? string.Empty,
            TimeoutSeconds = request.TimeoutSeconds ?? existing?.TimeoutSeconds ?? 180,
            MaxRetries = request.MaxRetries ?? existing?.MaxRetries ?? 2,
        };
        ConfigLoader.NormalizeModelSettings(settings);

        return new ModelConfigEntity
        {
            Name = name,
            Provider = settings.Provider,
            Model = settings.Model,
            BaseUrl = settings.BaseUrl,
            ApiVersion = settings.ApiVersion,
            TimeoutSeconds = settings.TimeoutSeconds,
            MaxRetries = settings.MaxRetries,
            ApiKeyEnv = request.ApiKeyEnv is null
                ? existing?.ApiKeyEnv
                : (string.IsNullOrWhiteSpace(request.ApiKeyEnv) ? null : request.ApiKeyEnv.Trim()),
            ExtraHeadersJson = request.ExtraHeaders is null
                ? existing?.ExtraHeadersJson
                : (request.ExtraHeaders.Count == 0 ? null : JsonSerializer.Serialize(request.ExtraHeaders, JsonOptions)),
            Description = request.Description ?? existing?.Description,
            Enabled = request.Enabled ?? existing?.Enabled ?? true,
            IsDefault = isDefault,
            SupportsVision = request.SupportsVision ?? existing?.SupportsVision,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private static AdminModelDto ToDto(ModelConfigEntity entity)
    {
        var settings = new ModelSettings
        {
            Provider = entity.Provider,
            Model = entity.Model,
            BaseUrl = entity.BaseUrl ?? string.Empty,
            ApiVersion = entity.ApiVersion ?? string.Empty,
            TimeoutSeconds = entity.TimeoutSeconds,
            MaxRetries = entity.MaxRetries,
            ApiKeyEnv = entity.ApiKeyEnv,
        };
        ModelConnection connection = ConfigLoader.ResolveModel(settings);

        return new AdminModelDto(
            entity.Name,
            entity.Provider,
            entity.Model,
            entity.BaseUrl,
            entity.ApiVersion,
            entity.TimeoutSeconds,
            entity.MaxRetries,
            entity.ApiKeyEnv,
            DeserializeHeaders(entity.ExtraHeadersJson),
            entity.Description,
            entity.Enabled,
            entity.IsDefault,
            connection.HasCredentials,
            connection.ApiKeySource,
            entity.UpdatedAt,
            entity.IsSystem,
            entity.SupportsVision);
    }

    private static Dictionary<string, string> DeserializeHeaders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
                   ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static IResult Invalid(string message) => Results.BadRequest(new { error = message });

    private static IResult Invalid(List<string> errors)
        => Results.BadRequest(new { error = string.Join("；", errors), fields = errors });
}
