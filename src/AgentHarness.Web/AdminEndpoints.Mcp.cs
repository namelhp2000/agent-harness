using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

public static partial class AdminApi
{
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

        // 删除 MCP 服务器：先从数据库智能体的白名单移除，再删配置并热重载，
        // 保证连接与工具在运行时立即消失；系统内置服务器只允许停用。
        app.MapDelete("/api/admin/mcp-servers/{name}", async (string name) =>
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

            if (existing.IsSystem)
            {
                return Invalid($"「{name}」是内置演示 MCP 服务器，不允许删除；需要从运行时移除请改用停用。");
            }

            var agentRepo = new AgentConfigRepository(state.Database);
            var databaseAgentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unbound = new List<string>();
            foreach (AgentConfigEntity row in await agentRepo.GetAllAsync())
            {
                databaseAgentIds.Add(row.Id);
                List<string> servers = Deserialize(row.McpServersJson, new List<string>());
                int removed = servers.RemoveAll(item =>
                    string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                {
                    continue;
                }

                row.McpServersJson = JsonSerializer.Serialize(servers, JsonOptions);
                await agentRepo.UpdateAsync(row);
                unbound.Add($"{row.Name}({row.Id})");
            }

            // appsettings 智能体无法在页面修改，保留拒绝语义并给出明确指引。
            List<string> configOnly = state.Config.Agents
                .Where(pair => !databaseAgentIds.Contains(pair.Key) &&
                               pair.Value.McpServers?.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
                .Select(pair => string.IsNullOrWhiteSpace(pair.Value.Name) ? pair.Key : pair.Value.Name)
                .ToList();
            if (configOnly.Count > 0)
            {
                return Invalid(
                    $"MCP 服务器仍被 appsettings 智能体 {string.Join("、", configOnly)} 引用，请先在配置文件中解除引用后重试。");
            }

            await repo.DeleteAsync(name);
            string message = unbound.Count > 0
                ? $"MCP 服务器已删除，并解除 {unbound.Count} 个智能体绑定"
                : "MCP 服务器已删除";
            return await ApplyAndRespondAsync(state, message, new { name, unboundAgents = unbound });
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

        // 测试连接：直接建立一次 MCP 连接并拉取工具清单，用于保存前后确认配置可用。
        // 失败返回 4xx，操作日志会按失败结果记录。
        app.MapPost("/api/admin/mcp-servers/{name}/debug", async (string name, CancellationToken cancellationToken) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法测试连接。" });
            }

            McpServerConfigEntity? existing = await new McpServerConfigRepository(state.Database).FindAsync(name);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"MCP 服务器 '{name}' 不存在。" });
            }

            // 优先复用运行时配置：其中的相对 dll 参数已按仓库根解析为绝对路径，
            // 与真正建立连接的代码路径保持一致；配置尚未重载时回退到数据库实体。
            McpServerConfig config = state.Config.McpServers.FirstOrDefault(item =>
                string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)) ?? ToClientConfig(existing);
            int timeoutSeconds = Math.Clamp(config.TimeoutSeconds, 1, 3600);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await using McpClient client = await McpClient.ConnectAsync(config, state.Logger, timeout.Token);
                IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync(timeout.Token);
                stopwatch.Stop();
                return Results.Ok(new
                {
                    ok = true,
                    server = name,
                    transport = config.Transport,
                    durationMs = (int)stopwatch.ElapsedMilliseconds,
                    toolCount = tools.Count,
                    tools = tools.Select(tool => tool.Name)
                        .OrderBy(tool => tool, StringComparer.OrdinalIgnoreCase)
                        .Take(50)
                        .ToList(),
                    serverName = client.ServerNameFromServer,
                    serverVersion = client.ServerVersion,
                    protocolVersion = client.ProtocolVersion,
                });
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                return Results.Json(new
                {
                    ok = false,
                    error = $"连接或读取工具超时（{timeoutSeconds}s）。",
                    durationMs = (int)stopwatch.ElapsedMilliseconds,
                }, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stopwatch.Stop();
                return Results.Json(new
                {
                    ok = false,
                    error = ex.Message,
                    durationMs = (int)stopwatch.ElapsedMilliseconds,
                }, statusCode: StatusCodes.Status400BadRequest);
            }
        });
    }

    /// <summary>数据库实体 → MCP 客户端配置（与运行时加载口径一致，含工具白/黑名单）。</summary>
    private static McpServerConfig ToClientConfig(McpServerConfigEntity entity) => new()
    {
        Name = entity.Name,
        Transport = entity.Transport,
        Command = entity.Command ?? "dotnet",
        Args = Deserialize(entity.ArgsJson, new List<string>()),
        Env = Deserialize(entity.EnvJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Url = entity.Url ?? string.Empty,
        Headers = Deserialize(entity.HeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Enabled = entity.Enabled,
        RequireApproval = entity.RequireApproval,
        Required = entity.Required,
        TimeoutSeconds = entity.TimeoutSeconds,
        ToolAllow = Deserialize(entity.ToolAllowJson, new List<string>()),
        ToolDeny = Deserialize(entity.ToolDenyJson, new List<string>()),
        ExposeResourcesAsTools = entity.ExposeResourcesAsTools,
        ExposePromptsAsTools = entity.ExposePromptsAsTools,
    };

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

}
