using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Web;

public static partial class AdminApi
{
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

}
