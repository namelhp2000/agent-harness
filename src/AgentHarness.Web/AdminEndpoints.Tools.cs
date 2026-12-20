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
    private static void MapTools(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/tools", async () =>
        {
            if (state.Database is null)
            {
                return Results.Ok(new { enabled = false, tools = Array.Empty<AdminToolDto>() });
            }

            List<ToolConfigEntity> rows = await new ToolConfigRepository(state.Database).GetAllAsync();
            // 技能工具是运行时注入的系统工具，不出现在可配置工具清单里（只能由技能模块开关控制）。
            rows = rows
                .Where(row => !string.Equals(row.Category, "skill", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return Results.Ok(new
            {
                enabled = true,
                modules = rows.Where(row => ModuleNames.Contains(row.Name)).Select(row => row.Name).ToList(),
                tools = rows.Select(ToDto).ToList(),
            });
        });

        app.MapPost("/api/admin/tools", async (ToolUpsertRequest request, AuthService auth, HttpContext context) =>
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
            IResult result = await ApplyAndRespondAsync(state, "工具配置已创建", ToDto(entity));
            await AuditConfigChangeAsync(auth, context, "tools", "tool.create", "tool", name, $"kind={kind}; category={entity.Category}");
            return result;
        });

        app.MapPut("/api/admin/tools/{name}", async (string name, ToolUpsertRequest request, AuthService auth, HttpContext context) =>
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

            int? expectedVersion = ExpectedVersion(context, request.Version);
            ToolConfigEntity entity = BuildToolEntity(request, existing, name, existing.Kind);
            if (!await repo.UpdateAsync(entity, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"工具配置 '{name}' ");
            }

            SetETag(context, entity.Version);
            IResult result = await ApplyAndRespondAsync(state, "工具配置已更新", ToDto(entity));
            await AuditConfigChangeAsync(auth, context, "tools", "tool.update", "tool", name, $"enabled={entity.Enabled}; category={entity.Category}");
            return result;
        });

        app.MapDelete("/api/admin/tools/{name}", async (string name, AuthService auth, HttpContext context) =>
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
            IResult result = await ApplyAndRespondAsync(state, "工具配置已删除", new { name });
            await AuditConfigChangeAsync(auth, context, "tools", "tool.delete", "tool", name, $"kind={existing.Kind}");
            return result;
        });

        app.MapPost("/api/admin/tools/{name}/toggle", async (string name, ToggleRequest request, AuthService auth, HttpContext context) =>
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
            int? expectedVersion = ExpectedVersion(context, null);
            if (!await repo.UpdateAsync(existing, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"工具配置 '{name}' ");
            }

            SetETag(context, existing.Version);
            IResult result = await ApplyAndRespondAsync(state, existing.Enabled ? "工具已启用" : "工具已禁用", ToDto(existing));
            await AuditConfigChangeAsync(auth, context, "tools", "tool.toggle", "tool", name, $"enabled={existing.Enabled}");
            return result;
        });
    }

    private static List<string> ValidateTool(ToolUpsertRequest request, string kind, string name)
    {
        var errors = new List<string>();
        _ = name;
        if (kind == "module" && !ModuleNames.Contains(name))
        {
            errors.Add("内置模块名只能是 file / shell / http / time / todo。");
        }

        if (string.Equals((request.Category ?? string.Empty).Trim(), "skill", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("技能工具由运行时自动注入（系统工具），不能作为用户工具维护；请使用「技能」页的开关与绑定。");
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
        Version = existing?.Version ?? 0,
        UpdatedAt = DateTime.UtcNow,
    };

    private static AdminToolDto ToDto(ToolConfigEntity entity) => new(
        entity.Name,
        entity.Kind,
        entity.Category,
        entity.Enabled,
        entity.Description,
        ParseSettings(entity.SettingsJson),
        ModuleNames.Contains(entity.Name),
        entity.UpdatedAt,
        entity.IsSystem,
        entity.Version);

}
