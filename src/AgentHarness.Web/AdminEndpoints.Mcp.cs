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
