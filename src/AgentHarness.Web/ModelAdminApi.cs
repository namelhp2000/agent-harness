using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;

namespace AgentHarness.Web;

/// <summary>
/// 模型档案与插件生态 API。
/// 模型档案按名称被智能体引用，每个档案独立配置 provider / model / endpoint / 密钥。
/// 密钥支持“直接填写”（AES-GCM 密文落库）与“环境变量名”两种来源；接口只返回掩码，永不回显明文。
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
            SecretProtector protector = Protector(state);
            return Results.Ok(new
            {
                enabled = true,
                providers = ModelProviderRegistry.List(),
                models = rows.Select(row => ToDto(row, protector)).ToList(),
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

            List<string> errors = Validate(request, existing: null, state.Config, Protector(state));
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            List<ModelConfigEntity> rows = await repo.GetAllAsync();
            bool makeDefault = request.IsDefault ?? rows.Count == 0;
            ModelConfigEntity entity = BuildEntity(request, existing: null, name, makeDefault, Protector(state));
            await repo.InsertAsync(entity);
            if (makeDefault)
            {
                await repo.SetDefaultAsync(name);
            }

            return await AdminApi.ApplyAndRespondAsync(state, "模型档案已创建", ToDto(entity, Protector(state)));
        });

        app.MapPut("/api/admin/models/{name}", async (string name, ModelUpsertRequest request, HttpContext context) =>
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

            List<string> errors = Validate(request, existing, state.Config, Protector(state));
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

            int? expectedVersion = AdminApi.ExpectedVersion(context, request.Version);
            ModelConfigEntity entity = BuildEntity(request, existing, name, makeDefault, Protector(state));
            if (!await repo.UpdateAsync(entity, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return AdminApi.VersionConflict(context, existing.Version, $"模型档案 '{name}' ");
            }

            if (makeDefault && !await repo.SetDefaultAsync(name, entity.Version).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return AdminApi.VersionConflict(context, entity.Version, $"模型档案 '{name}' 的默认状态");
            }

            AdminApi.SetETag(context, entity.Version);
            return await AdminApi.ApplyAndRespondAsync(state, "模型档案已更新", ToDto(entity, Protector(state)));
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
            return await AdminApi.ApplyAndRespondAsync(state, "默认模型已切换", ToDto(updated, Protector(state)));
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
            return await AdminApi.ApplyAndRespondAsync(state, enabled ? "模型档案已启用" : "模型档案已禁用", ToDto(existing, Protector(state)));
        });

        // 保存前测试连接：支持未保存草稿（可携带新填写的 Key），不写数据库。
        app.MapPost("/api/admin/models/test", async (ModelUpsertRequest request, CancellationToken cancellationToken) =>
        {
            SecretProtector protector = Protector(state);
            ModelConfigEntity? existing = null;
            if (state.Database is not null && !string.IsNullOrWhiteSpace(request.Name))
            {
                existing = await new ModelConfigRepository(state.Database).FindAsync(request.Name.Trim());
            }

            List<string> errors = Validate(request, existing, state.Config, protector);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            return await TestConnectionAsync(state, request, existing, protector, cancellationToken);
        });

        // 已保存档案的连通性测试：从数据库读取密文，在进程内解密后发起一次最小对话。
        app.MapPost("/api/admin/models/{name}/test", async (string name, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            ModelConfigEntity? existing = await new ModelConfigRepository(state.Database).FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"模型档案 '{name}' 不存在。" });
            }

            var request = new ModelUpsertRequest(
                existing.Name,
                existing.Provider,
                existing.Model,
                existing.BaseUrl,
                existing.ApiVersion,
                existing.TimeoutSeconds,
                existing.MaxRetries,
                existing.ApiKeyEnv,
                null,
                existing.Description,
                existing.Enabled,
                existing.IsDefault,
                existing.SupportsVision);
            return await TestConnectionAsync(state, request, existing, Protector(state), cancellationToken);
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

    private static List<string> Validate(
        ModelUpsertRequest request,
        ModelConfigEntity? existing,
        HarnessConfig config,
        SecretProtector protector)
    {
        var errors = new List<string>();
        // 部分更新（PUT 未传 provider）时应沿用已有档案的 provider，而不是回退到 openai。
        ModelSettings settings = BuildSettings(request, existing, protector);
        string provider = settings.Provider;
        if (!ModelProviderRegistry.IsKnown(provider))
        {
            errors.Add($"provider 非法：'{provider}'（可用：{ModelProviderRegistry.Names}）。");
        }

        if (string.IsNullOrWhiteSpace(settings.Model))
        {
            errors.Add("model 不能为空。");
        }
        else if (settings.Model.Length > 128 || settings.Model.Any(char.IsControl))
        {
            errors.Add("model 名称非法：长度需 ≤128 且不能包含控制字符。");
        }

        if (!string.IsNullOrWhiteSpace(request.ApiKey) && request.ClearApiKey == true)
        {
            errors.Add("不能同时填写 apiKey 与 clearApiKey：请只保留一种操作。");
        }

        if (!string.IsNullOrWhiteSpace(request.ApiKey))
        {
            string apiKey = request.ApiKey.Trim();
            if (apiKey.Length is < 8 or > 512)
            {
                errors.Add("apiKey 长度需在 8-512 之间。");
            }
            else if (apiKey.Any(char.IsWhiteSpace) || apiKey.Any(char.IsControl))
            {
                errors.Add("apiKey 不能包含空白或控制字符。");
            }
        }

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

        if (settings.ApiKeyEnv is { Length: > 0 } keyEnv)
        {
            if (!keyEnv.All(character => char.IsLetterOrDigit(character) || character == '_'))
            {
                errors.Add("apiKeyEnv 必须是环境变量名（字母、数字、下划线）。");
            }
            else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(keyEnv)) &&
                     string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                errors.Add($"apiKeyEnv 指向的 {keyEnv} 尚未设置，且档案内没有保存密钥；请填写 apiKey 或改用已设置的变量。");
            }
        }

        // 云端厂商在“新增”或“切换到需要鉴权的厂商”时必须有可用密钥：
        // 新填的 Key、已保存的密文、环境变量三者有其一即可。
        // 编辑既有档案不强制补 Key（兼容历史种子档案），显式清除则允许，运行时会回落并给出告警。
        // Ollama / Mock 不要求密钥，保持本地无鉴权场景可用。
        if (ModelProviderRegistry.TryGet(provider, out IModelProviderFactory factory) && factory.RequiresApiKey &&
            (existing is null || !string.Equals(provider, existing.Provider, StringComparison.OrdinalIgnoreCase)))
        {
            ModelConnection connection = ConfigLoader.ResolveModel(settings);
            if (!connection.HasCredentials)
            {
                errors.Add(
                    $"厂商 '{factory.Name}' 需要 API Key：请直接填写 apiKey、保留已保存密钥，" +
                    "或把 apiKeyEnv 指向已设置的环境变量。");
            }
        }

        _ = config;
        return errors;
    }

    /// <summary>按请求 + 既有档案组装运行时设置；密钥已解密，环境变量与回退链保持不变。</summary>
    private static ModelSettings BuildSettings(
        ModelUpsertRequest request,
        ModelConfigEntity? existing,
        SecretProtector protector)
    {
        var settings = new ModelSettings
        {
            Provider = (request.Provider ?? existing?.Provider ?? "openai").Trim().ToLowerInvariant(),
            Model = (request.Model ?? existing?.Model ?? string.Empty).Trim(),
            BaseUrl = request.BaseUrl ?? existing?.BaseUrl ?? string.Empty,
            ApiVersion = request.ApiVersion ?? existing?.ApiVersion ?? string.Empty,
            TimeoutSeconds = request.TimeoutSeconds ?? existing?.TimeoutSeconds ?? 180,
            MaxRetries = request.MaxRetries ?? existing?.MaxRetries ?? 2,
            ApiKeyEnv = NormalizeApiKeyEnv(request.ApiKeyEnv, existing?.ApiKeyEnv),
            ApiKey = EffectiveApiKey(request, existing, protector),
            ExtraHeaders = request.ExtraHeaders is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(request.ExtraHeaders, StringComparer.OrdinalIgnoreCase),
        };
        ConfigLoader.NormalizeModelSettings(settings);
        return settings;
    }

    /// <summary>PUT 未传 apiKeyEnv 时保留原值；显式传空串表示清空环境变量引用。</summary>
    private static string? NormalizeApiKeyEnv(string? requested, string? existing)
        => requested is null ? existing : (string.IsNullOrWhiteSpace(requested) ? null : requested.Trim());

    /// <summary>密钥优先级：显式清除 &gt; 新填写 &gt; 已保存密文。</summary>
    private static string? EffectiveApiKey(
        ModelUpsertRequest request,
        ModelConfigEntity? existing,
        SecretProtector protector)
    {
        if (request.ClearApiKey == true)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(request.ApiKey))
        {
            return request.ApiKey.Trim();
        }

        return existing is null ? null : UnprotectKey(existing, protector);
    }

    private static string? UnprotectKey(ModelConfigEntity entity, SecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(entity.ApiKeyCipher))
        {
            return null;
        }

        try
        {
            string value = protector.Unprotect(entity.ApiKeyCipher).Trim();
            return value.Length == 0 ? null : value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    /// <summary>只回显首尾少量字符，中间固定掩码；短密钥整体隐藏。</summary>
    private static string? MaskKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        string value = apiKey.Trim();
        return value.Length <= 8
            ? SecretProtector.Mask
            : $"{value[..4]}{SecretProtector.Mask}{value[^4..]}";
    }

    private static SecretProtector Protector(WebHostState state) => SecretProtector.Create(state.RepoRoot);

    private static async Task<IResult> TestConnectionAsync(
        WebHostState state,
        ModelUpsertRequest request,
        ModelConfigEntity? existing,
        SecretProtector protector,
        CancellationToken cancellationToken)
    {
        ModelSettings settings = BuildSettings(request, existing, protector);
        ModelConnection connection = ConfigLoader.ResolveModel(settings);
        if (!ModelProviderRegistry.TryGet(connection.Provider, out IModelProviderFactory factory))
        {
            return Invalid($"provider 非法：'{connection.Provider}'（可用：{ModelProviderRegistry.Names}）。");
        }

        if (factory.IsOffline || connection.IsMock)
        {
            return Results.Ok(new
            {
                ok = true,
                offline = true,
                provider = connection.Provider,
                model = connection.Model,
                keySource = connection.ApiKeySource,
                latencyMs = 0,
                message = "离线 Mock 模型不访问网络，无需密钥即可使用。",
            });
        }

        if (factory.RequiresApiKey && !connection.HasCredentials)
        {
            return Results.BadRequest(new
            {
                ok = false,
                error = $"厂商 '{factory.Name}' 需要 API Key：请先填写密钥，或配置 apiKeyEnv 指向已设置的环境变量。",
            });
        }

        int timeoutSeconds = Math.Clamp(settings.TimeoutSeconds, 5, 30);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            using IChatClient client = factory.Create(connection, settings, state.Logger);
            ChatResponse response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "连接测试，请只回复 OK")],
                new ChatOptions { MaxOutputTokens = 8 },
                linked.Token);
            watch.Stop();
            string text = (response.Text ?? string.Empty).Trim();
            return Results.Ok(new
            {
                ok = true,
                offline = false,
                provider = connection.Provider,
                model = connection.Model,
                keySource = connection.ApiKeySource,
                latencyMs = watch.ElapsedMilliseconds,
                message = text.Length == 0 ? "连接成功（模型返回空内容）" : "连接成功",
                sample = TrimForDisplay(text, 80),
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.BadRequest(new
            {
                ok = false,
                error = $"连接超时（>{timeoutSeconds}s）：{connection.BaseUrl}。请检查网络/代理，或调大超时时间。",
            });
        }
        catch (Exception ex)
        {
            return Results.BadRequest(new
            {
                ok = false,
                error = Sanitize(ex.Message, connection.ApiKey),
            });
        }
    }

    private static string Sanitize(string message, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "连接失败（服务未返回错误详情）。";
        }

        return string.IsNullOrWhiteSpace(apiKey)
            ? message
            : message.Replace(apiKey, SecretProtector.Mask, StringComparison.Ordinal);
    }

    private static string TrimForDisplay(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";

    private static ModelConfigEntity BuildEntity(
        ModelUpsertRequest request,
        ModelConfigEntity? existing,
        string name,
        bool isDefault,
        SecretProtector protector)
    {
        ModelSettings settings = BuildSettings(request, existing, protector);

        // 密钥：显式清除 → 置空；填写新值 → 加密覆盖；留空 → 保留原密文。
        string? cipher = existing?.ApiKeyCipher;
        if (request.ClearApiKey == true)
        {
            cipher = null;
        }

        if (!string.IsNullOrWhiteSpace(request.ApiKey))
        {
            cipher = protector.Protect(request.ApiKey.Trim());
        }

        return new ModelConfigEntity
        {
            Name = name,
            Provider = settings.Provider,
            Model = settings.Model,
            BaseUrl = settings.BaseUrl,
            ApiVersion = settings.ApiVersion,
            TimeoutSeconds = settings.TimeoutSeconds,
            MaxRetries = settings.MaxRetries,
            ApiKeyEnv = settings.ApiKeyEnv,
            ApiKeyCipher = cipher,
            ExtraHeadersJson = request.ExtraHeaders is null
                ? existing?.ExtraHeadersJson
                : (request.ExtraHeaders.Count == 0 ? null : JsonSerializer.Serialize(request.ExtraHeaders, JsonOptions)),
            Description = request.Description ?? existing?.Description,
            Enabled = request.Enabled ?? existing?.Enabled ?? true,
            IsDefault = isDefault,
            SupportsVision = request.SupportsVision ?? existing?.SupportsVision,
            Version = existing?.Version ?? 0,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    private static AdminModelDto ToDto(ModelConfigEntity entity, SecretProtector protector)
    {
        string? plainKey = UnprotectKey(entity, protector);
        var settings = new ModelSettings
        {
            Provider = entity.Provider,
            Model = entity.Model,
            BaseUrl = entity.BaseUrl ?? string.Empty,
            ApiVersion = entity.ApiVersion ?? string.Empty,
            TimeoutSeconds = entity.TimeoutSeconds,
            MaxRetries = entity.MaxRetries,
            ApiKeyEnv = entity.ApiKeyEnv,
            ApiKey = plainKey,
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
            entity.SupportsVision,
            HasApiKey: !string.IsNullOrWhiteSpace(entity.ApiKeyCipher),
            ApiKeyMasked: MaskKey(plainKey),
            Version: entity.Version);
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
