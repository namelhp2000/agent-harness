using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Skills;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;
using Microsoft.AspNetCore.Http.Features;

namespace AgentHarness.Web;

public static partial class AdminApi
{
    private static void MapSkills(WebApplication app, WebHostState state)
    {
        app.MapGet("/api/admin/skills", async (CancellationToken cancellationToken) =>
        {
            List<string> scanPaths = state.Config.Skills.Paths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (state.Database is null)
            {
                return Results.Ok(new
                {
                    enabled = false,
                    skills = Array.Empty<AdminSkillDto>(),
                    catalog = Array.Empty<SkillCatalogDto>(),
                    conflicts = Array.Empty<SkillConflictDto>(),
                    builtinVisibleToAgents = state.Config.Skills.BuiltinVisibleToAgents,
                    scanPaths,
                    scannedAt = (DateTime?)null,
                    integrations = Array.Empty<AdminSkillIntegrationDto>(),
                });
            }

            List<SkillConfigEntity> rows = await new SkillConfigRepository(state.Database).GetAllAsync();
            (IReadOnlyList<AgentSkill> catalogSkills, IReadOnlyList<SkillConflict> conflicts) =
                await state.BuildSkillCatalogAsync(cancellationToken);

            // DB 管理的 MCP 接入会覆盖同名配置文件来源，这里用于在只读接入列表中排重。
            HashSet<string> managedMcp = rows
                .Where(row => string.Equals(row.Kind, "mcp", StringComparison.OrdinalIgnoreCase) &&
                              !string.IsNullOrWhiteSpace(row.Path))
                .Select(row => row.Path!.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<AdminSkillIntegrationDto> integrations = BuildIntegrations(state, catalogSkills, managedMcp);

            List<SkillCatalogDto> catalog = catalogSkills
                .Select(skill => new SkillCatalogDto(
                    skill.Name,
                    skill.Description,
                    skill.Origin,
                    skill.SourceType,
                    skill.DirectoryPath.Contains("://", StringComparison.Ordinal)
                        ? skill.DirectoryPath
                        : state.RelativePath(skill.DirectoryPath),
                    skill.Resources.ToList(),
                    skill.Scripts.ToList(),
                    state.Entries
                        .Where(entry => entry.Runtime.Skills.Any(item =>
                            string.Equals(item.Name, skill.Name, StringComparison.OrdinalIgnoreCase)))
                        .Select(entry => entry.Profile.Id)
                        .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    AgentSkillsSource.IsSelected(
                        skill.Name,
                        state.Config.Skills.Include,
                        state.Config.Skills.Exclude) &&
                    (state.Config.Skills.BuiltinVisibleToAgents ||
                     !string.Equals(skill.Origin, "builtin", StringComparison.OrdinalIgnoreCase)),
                    ReadSkillVersion(skill),
                    ReadSkillUpdatedAt(skill)))
                .OrderBy(item => item.Origin, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Ok(new
            {
                enabled = true,
                skills = rows.Select(row => ToDto(row, state, catalogSkills)).ToList(),
                catalog,
                conflicts = conflicts
                    .Select(item => new SkillConflictDto(
                        item.Name, item.KeptOrigin, item.KeptPath, item.IgnoredOrigin, item.IgnoredPath))
                    .ToList(),
                builtinVisibleToAgents = state.Config.Skills.BuiltinVisibleToAgents,
                scanPaths,
                scannedAt = state.LastSkillScanAt,
                integrations,
                bindings = BuildAgentBindings(state, await new AgentConfigRepository(state.Database).GetAllAsync()),
                migration = state.SkillBindingMigration,
            });
        });

        app.MapPost("/api/admin/skills", async (SkillUpsertRequest request, AuthService auth, HttpContext context) =>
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

            List<string> errors = ValidateSkill(request, kind, state, existing: null);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            SkillConfigEntity entity = BuildSkillEntity(request, existing: null, name, kind);
            await repo.InsertAsync(entity);
            IResult result = await ApplyAndRespondAsync(state, "技能配置已创建", ToDto(entity, state));
            await AuditConfigChangeAsync(auth, context, "skills", "skill.create", "skill", name, $"kind={kind}; enabled={entity.Enabled}");
            return result;
        });

        app.MapPut("/api/admin/skills/{**name}", async (string name, SkillUpsertRequest request, AuthService auth, HttpContext context) =>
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
            List<string> errors = ValidateSkill(request, kind, state, existing);
            if (errors.Count > 0)
            {
                return Invalid(errors);
            }

            int? expectedVersion = ExpectedVersion(context, request.Version);
            SkillConfigEntity entity = BuildSkillEntity(request, existing, name, kind);
            if (!await repo.UpdateAsync(entity, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"技能配置 '{name}' ");
            }

            SetETag(context, entity.Version);
            IResult result = await ApplyAndRespondAsync(state, "技能配置已更新", ToDto(entity, state));
            await AuditConfigChangeAsync(auth, context, "skills", "skill.update", "skill", name, $"kind={kind}; enabled={entity.Enabled}");
            return result;
        });

        // 删除技能：内置 / MCP / 类技能受保护；导入技能删目录，内联技能删元数据；
        // 同一次操作里解除智能体绑定并热重载，保证运行时立即失效。
        app.MapDelete("/api/admin/skills/{**name}", async (string name, AuthService auth, HttpContext context, CancellationToken cancellationToken) =>
        {
            string target = (name ?? string.Empty).Trim().Trim('/');
            if (target.Length == 0)
            {
                return Invalid("技能名不能为空。");
            }

            (IReadOnlyList<AgentSkill> catalog, _) = await state.BuildSkillCatalogAsync(cancellationToken);
            AgentSkill? skill = catalog.FirstOrDefault(item =>
                string.Equals(item.Name, target, StringComparison.OrdinalIgnoreCase));

            // 兼容只存在于配置表的来源行（历史数据/手工写入）：默认拒绝，避免误删目录来源。
            if (skill is null)
            {
                if (state.Database is null)
                {
                    return Results.NotFound(new { error = $"技能 '{target}' 不存在。" });
                }

                var legacyRepo = new SkillConfigRepository(state.Database);
                SkillConfigEntity? legacy = await legacyRepo.FindAsync(target);
                if (legacy is null)
                {
                    return Results.NotFound(new { error = $"技能 '{target}' 不存在。" });
                }

                if (!legacy.IsSystem)
                {
                    await legacyRepo.DeleteAsync(target);
                    return await ApplyAndRespondAsync(state, $"配置「{target}」已删除", new { name = target });
                }

                return Invalid($"「{target}」是内置配置，禁止删除。");
            }

            SkillRemovalPlan plan = SkillLifecycle.Plan(skill, state.Config, catalog);
            if (!plan.CanDelete)
            {
                return Invalid(plan.BlockedReason!);
            }

            SkillRemovalResult removal;
            try
            {
                removal = SkillLifecycle.Remove(plan);
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }

            SkillDetachResult detach = await DetachSkillAsync(state, target);
            string message = plan.Kind == SkillRemovalKind.Inline
                ? $"内联技能「{target}」已删除"
                : $"技能「{target}」已删除（{removal.DeletedFiles} 个文件）";
            if (detach.Agents.Count > 0)
            {
                message += $"，已解除 {detach.Agents.Count} 个智能体绑定";
            }

            message += "，运行时已重新加载";
            if (detach.Warnings.Count > 0)
            {
                message += "；" + string.Join("；", detach.Warnings);
            }

            IResult result = await ApplyAndRespondAsync(state, message, new
            {
                name = target,
                kind = plan.KindLabel,
                fileCount = plan.FileCount,
                totalBytes = plan.TotalBytes,
                deleted = removal,
                detach,
                warnings = removal.Warnings.Concat(detach.Warnings).ToList(),
            });
            await AuditConfigChangeAsync(
                auth,
                context,
                "skills",
                "skill.delete",
                "skill",
                target,
                $"kind={plan.KindLabel}; files={removal.DeletedFiles}; detached={detach.Agents.Count}");
            return result;
        });
        // 导出技能：zip 内含 SKILL.md / scripts / resources / manifest.json，
        // 文件名带名称与版本；体积与路径校验复用导入侧限制。
        app.MapGet("/api/admin/skills/{name}/export", async (string name, CancellationToken cancellationToken) =>
        {
            string target = (name ?? string.Empty).Trim();
            if (target.Length == 0)
            {
                return Invalid("技能名不能为空。");
            }

            (IReadOnlyList<AgentSkill> catalog, _) = await state.BuildSkillCatalogAsync(cancellationToken);
            AgentSkill? skill = catalog.FirstOrDefault(item =>
                string.Equals(item.Name, target, StringComparison.OrdinalIgnoreCase));
            if (skill is null)
            {
                return Results.NotFound(new { error = $"技能 '{target}' 不存在，无法导出。" });
            }

            try
            {
                SkillExportResult export = SkillExporter.Export(skill);
                return Results.File(export.Content, "application/zip", export.FileName);
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }
        });

        app.MapPost("/api/admin/skills/toggle/{**name}", async (string name, ToggleRequest request, AuthService auth, HttpContext context) =>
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
            int? expectedVersion = ExpectedVersion(context, null);
            if (!await repo.UpdateAsync(existing, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"技能配置 '{name}' ");
            }

            SetETag(context, existing.Version);
            IResult result = await ApplyAndRespondAsync(state, existing.Enabled ? "技能已启用" : "技能已禁用", ToDto(existing, state));
            await AuditConfigChangeAsync(auth, context, "skills", "skill.toggle", "skill", name, $"enabled={existing.Enabled}");
            return result;
        });

        // 技能页直接维护“某智能体启用哪些技能”，不经过完整智能体表单。
        app.MapPut("/api/admin/skills/bindings/{agentId}", async (string agentId, SkillBindingRequest request, AuthService auth, HttpContext context) =>
        {
            if (state.Database is null)
            {
                return Results.BadRequest(new { error = "数据库未启用，无法管理配置。" });
            }

            string? mode = SkillBinding.NormalizeMode(request.Mode);
            if (mode is null)
            {
                return Invalid("mode 只能是 inherit / all / selected / off。");
            }

            List<string> names = SkillBinding.NormalizeNames(request.Names);
            if (mode == SkillBinding.ModeSelected && names.Count == 0)
            {
                return Invalid("selected 模式至少需要选择一个技能；如需关闭请使用 off。");
            }

            var repo = new AgentConfigRepository(state.Database);
            AgentConfigEntity? existing = await repo.FindAsync(agentId);
            if (existing is null)
            {
                return Results.NotFound(new { error = $"智能体 '{agentId}' 不存在。" });
            }

            SkillSelectionSettings selection = Deserialize(existing.SkillsJson, new SkillSelectionSettings());
            selection.Mode = mode;
            selection.Names = names;
            selection.Include = [];
            selection.Exclude = [];
            if (request.EnableScripts is bool enableScripts)
            {
                selection.EnableScripts = enableScripts;
            }

            existing.SkillsJson = JsonSerializer.Serialize(selection, JsonOptions);
            int? expectedVersion = ExpectedVersion(context, null);
            if (!await repo.UpdateAsync(existing, expectedVersion).ConfigureAwait(false))
            {
                HarnessMetrics.Count("config.version.conflict");
                return VersionConflict(context, existing.Version, $"智能体 '{agentId}' 的技能绑定");
            }

            SetETag(context, existing.Version);
            IResult result = await ApplyAndRespondAsync(state, "技能绑定已更新", new
            {
                agentId,
                mode,
                names = selection.Names,
                enableScripts = selection.EnableScripts,
            });
            await AuditConfigChangeAsync(
                auth,
                context,
                "skills",
                "binding.update",
                "agent",
                agentId,
                $"mode={mode}; names={string.Join(",", selection.Names)}; scripts={selection.EnableScripts}");
            return result;
        });

        // 导入开源技能：zip 包或 Git 仓库。导入后落在 skills/imported/<name>，
        // 位于默认扫描路径下，重载运行时即可被发现与调用，无需改代码。
        app.MapPost("/api/admin/skills/import/zip", async (HttpRequest request) =>
        {
            if (!request.HasFormContentType)
            {
                return Invalid("请以 multipart/form-data 上传 zip 文件。");
            }

            AllowSkillZipUpload(request);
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
                return await ApplyImportAsync(state, result);
            }
            catch (InvalidDataException)
            {
                return Invalid("zip 文件损坏或格式不受支持。请重新打包为标准 zip（不支持分卷或加密压缩包）后重试。");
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
                return await ApplyImportAsync(state, result);
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }
        });

        // 只读预览：解析 zip / 目录 / 内联正文，返回元数据、冲突与错误，不落库、不触发重载。
        app.MapPost("/api/admin/skills/preview/zip", async (HttpRequest request, CancellationToken cancellationToken) =>
        {
            if (!request.HasFormContentType)
            {
                return Invalid("请以 multipart/form-data 上传 zip 文件。");
            }

            AllowSkillZipUpload(request);
            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(cancellationToken);
            }
            catch (InvalidDataException)
            {
                return Invalid("无法解析上传的表单内容。");
            }

            IFormFile? file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
            {
                return Invalid("请选择要预览的 zip 文件。");
            }

            if (file.Length > SkillImporter.MaxArchiveBytes)
            {
                return Invalid($"zip 包不能超过 {SkillImporter.MaxArchiveBytes / 1024 / 1024} MB。");
            }

            try
            {
                await using Stream stream = file.OpenReadStream();
                SkillPreviewResult preview = SkillPreviewService.PreviewZip(
                    stream,
                    state.RepoRoot,
                    state.Config,
                    await ExistingSkillNamesAsync(state, cancellationToken),
                    cancellationToken);
                return Results.Ok(preview);
            }
            catch (InvalidDataException)
            {
                return Invalid("zip 文件损坏或格式不受支持。请重新打包为标准 zip 后重试。");
            }
            catch (InvalidOperationException ex)
            {
                return Invalid(ex.Message);
            }
        }).DisableAntiforgery();

        app.MapPost("/api/admin/skills/preview", async (SkillPreviewRequest request, CancellationToken cancellationToken) =>
        {
            string kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();
            HashSet<string> names = await ExistingSkillNamesAsync(state, cancellationToken);
            if (kind == "directory")
            {
                return Results.Ok(SkillPreviewService.PreviewDirectory(request.Path ?? string.Empty, state.RepoRoot, names));
            }

            if (kind == "inline")
            {
                return Results.Ok(SkillPreviewService.PreviewInline(
                    request.Name ?? string.Empty,
                    request.Description ?? string.Empty,
                    request.Body ?? string.Empty,
                    names));
            }

            return Invalid("kind 只能是 directory 或 inline。");
        });
    }

    /// <summary>
    /// 技能 zip 上传体积上限与 <see cref="SkillImporter.MaxArchiveBytes"/> 对齐：
    /// Kestrel 默认 30 MB、表单默认 128 MB，不放开会让 200 MB 的承诺在到达体积校验前就被 413 拒绝。
    /// 仅对导入/预览两个端点生效，其余接口保持默认限制。
    /// </summary>
    private static void AllowSkillZipUpload(HttpRequest request)
    {
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = SkillImporter.MaxArchiveBytes + 10L * 1024 * 1024;
        }
    }

    private static async Task<HashSet<string>> ExistingSkillNamesAsync(WebHostState state, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (IReadOnlyList<AgentSkill> catalog, _) = await state.BuildSkillCatalogAsync(cancellationToken);
        foreach (AgentSkill skill in catalog)
        {
            names.Add(skill.Name);
        }

        if (state.Database is not null)
        {
            foreach (SkillConfigEntity row in await new SkillConfigRepository(state.Database).GetAllAsync())
            {
                names.Add(row.Name);
            }
        }

        return names;
    }

    /// <summary>
    /// 导入后验证运行时是否真的加载到这些技能：
    /// 文件写入成功但目录未被扫描、同名技能抢先加载、被智能体过滤，都会给出明确结论而不是假成功。
    /// </summary>
    private static async Task<IResult> ApplyImportAsync(WebHostState state, SkillImportResult result)
    {
        AdminMutationResult mutation = await state.ConfigReload.ApplyEffectiveAsync(
            $"已导入 {result.Imported.Count} 个技能", ImportSummary(result));
        if (!mutation.Applied)
        {
            return Results.Ok(mutation);
        }

        ImportVerification verification = VerifyImport(state, result);
        object entity = ImportSummary(result, verification);
        if (!verification.Verified)
        {
            return Results.Json(new
            {
                ok = false,
                saved = true,
                applied = true,
                error = verification.Message,
                entity,
            }, statusCode: StatusCodes.Status409Conflict);
        }

        string message = $"已导入 {result.Imported.Count} 个技能，运行时已加载";
        if (verification.FilteredAgents.Count > 0)
        {
            message += $"；但 {string.Join("、", verification.FilteredAgents)} 的技能过滤规则未包含这些技能。" +
                       "可在「配置中心 → 智能体」中把技能名加入该智能体的技能 include，或切换到其他档案后使用。";
        }

        return Results.Ok(new AdminMutationResult(true, true, true, message, entity));
    }

    private sealed record ImportVerification(
        bool Verified,
        string? Message,
        List<string> Conflicts,
        List<string> Missing,
        List<string> FilteredAgents,
        List<string> ScanPaths);

    private static ImportVerification VerifyImport(WebHostState state, SkillImportResult result)
    {
        string importRoot = Path.GetFullPath(result.ImportRoot);
        string prefix = importRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool UnderImportRoot(string directory)
        {
            string full = Path.GetFullPath(directory);
            return full.Equals(importRoot, StringComparison.OrdinalIgnoreCase) ||
                   full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        List<string> scanPaths = state.Config.Skills.Paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentRuntimeEntry entry in state.Entries)
        {
            foreach (string name in result.Imported)
            {
                AgentSkill? match = entry.Runtime.Skills.FirstOrDefault(
                    skill => string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    continue;
                }

                if (UnderImportRoot(match.DirectoryPath))
                {
                    loaded.Add(name);
                }
                else
                {
                    conflicts[name] = $"{name} ← {match.SourceType}（{match.DirectoryPath}）";
                }
            }
        }

        List<string> missing = result.Imported.Where(name => !loaded.Contains(name)).ToList();
        var filteredAgents = new List<string>();
        foreach (AgentRuntimeEntry entry in state.Entries)
        {
            bool filtered = result.Imported.Any(name =>
                loaded.Contains(name) &&
                !entry.Runtime.Skills.Any(skill => string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase)));
            if (filtered)
            {
                filteredAgents.Add($"{entry.Profile.Name}({entry.Profile.Id})");
            }
        }

        if (missing.Count == 0)
        {
            return new ImportVerification(true, null, conflicts.Values.ToList(), [], filteredAgents, scanPaths);
        }

        bool covered = scanPaths.Any(path =>
            importRoot.Equals(path, StringComparison.OrdinalIgnoreCase) ||
            importRoot.StartsWith(
                path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
        string reason;
        if (!covered)
        {
            reason = "导入目录不在当前启用的技能扫描路径内。请到「配置中心 → 技能」启用或新增目录来源后重试";
        }
        else if (missing.Any(conflicts.ContainsKey))
        {
            reason = "同名技能已存在且优先加载：" +
                     string.Join("；", missing.Where(conflicts.ContainsKey).Select(name => conflicts[name])) +
                     "。请删除或重命名同名技能后重试";
        }
        else
        {
            reason = "运行时未加载到该技能。请检查 SKILL.md 是否包含合法 frontmatter、文件是否可读，" +
                     "以及全局 skills.include/exclude 是否排除了该技能";
        }

        return new ImportVerification(
            false,
            $"技能已写入 {result.RelativeRoot}，但未生效：{reason}。未生效：{string.Join("、", missing)}",
            conflicts.Values.ToList(),
            missing,
            filteredAgents,
            scanPaths);
    }

    /// <summary>技能版本：取 frontmatter 的 version / metadata.version，仅用于展示与导出文件名。</summary>
    private static string? ReadSkillVersion(AgentSkill skill)
    {
        foreach (string key in new[] { "version", "metadata.version" })
        {
            if (skill.Frontmatter.Metadata.TryGetValue(key, out string? value) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static DateTime? ReadSkillUpdatedAt(AgentSkill skill)
    {
        if (skill.IsInline || string.IsNullOrWhiteSpace(skill.SkillFilePath))
        {
            return null;
        }

        try
        {
            return File.Exists(skill.SkillFilePath)
                ? File.GetLastWriteTimeUtc(skill.SkillFilePath)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record SkillDetachResult(
        List<string> Agents,
        int ConfigRows,
        List<string> Warnings);

    /// <summary>
    /// 删除技能后的元数据清理：从每个智能体的显式技能清单与旧 include/exclude 中移除该名称，
    /// 并删除同名内联技能配置行；appsettings 中的智能体无法修改，改为返回告警。
    /// </summary>
    private static async Task<SkillDetachResult> DetachSkillAsync(WebHostState state, string name)
    {
        var agents = new List<string>();
        var warnings = new List<string>();
        int configRows = 0;
        var databaseAgentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (state.Database is not null)
        {
            var agentRepo = new AgentConfigRepository(state.Database);
            foreach (AgentConfigEntity row in await agentRepo.GetAllAsync())
            {
                databaseAgentIds.Add(row.Id);
                SkillSelectionSettings selection = Deserialize(row.SkillsJson, new SkillSelectionSettings());
                selection.Names ??= [];
                selection.Include ??= [];
                selection.Exclude ??= [];
                bool changed = selection.Names.RemoveAll(item =>
                    string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) > 0;
                changed |= selection.Include.RemoveAll(item =>
                    string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) > 0;
                changed |= selection.Exclude.RemoveAll(item =>
                    string.Equals(item, name, StringComparison.OrdinalIgnoreCase)) > 0;
                if (!changed)
                {
                    continue;
                }

                row.SkillsJson = JsonSerializer.Serialize(selection, JsonOptions);
                await agentRepo.UpdateAsync(row);
                agents.Add($"{row.Name}({row.Id})");
            }

            var skillRepo = new SkillConfigRepository(state.Database);
            foreach (SkillConfigEntity configRow in await skillRepo.GetAllAsync())
            {
                if (!string.Equals(configRow.Kind, "inline", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(configRow.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                await skillRepo.DeleteAsync(configRow.Name);
                configRows++;
                if (configRow.IsSystem)
                {
                    warnings.Add($"「{name}」是种子内联技能，已删除；执行 force 重新种子会恢复");
                }
            }
        }

        // 仅存在于 appsettings 的智能体（数据库中没有对应行）无法在页面修改，给出明确告警。
        foreach ((string id, AgentProfileSettings profile) in state.Config.Agents)
        {
            if (databaseAgentIds.Contains(id))
            {
                continue;
            }

            List<string> include = profile.Skills?.Include ?? [];
            if (include.Any(item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add($"appsettings 智能体「{profile.Name ?? id}」的技能 include 仍引用「{name}」，请手动调整配置文件");
            }
        }

        return new SkillDetachResult(agents, configRows, warnings);
    }

    private static List<string> ValidateSkill(
        SkillUpsertRequest request,
        string kind,
        WebHostState state,
        SkillConfigEntity? existing)
    {
        var errors = new List<string>();
        if (kind is not ("directory" or "inline" or "mcp"))
        {
            errors.Add("kind 只能是 directory、inline 或 mcp。");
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
                    : Path.GetFullPath(Path.Combine(state.RepoRoot, path));
                if (!Directory.Exists(absolute))
                {
                    errors.Add($"技能目录不存在：{path}");
                }
            }
        }
        else if (kind == "mcp")
        {
            string? server = request.Path ?? existing?.Path;
            if (string.IsNullOrWhiteSpace(server))
            {
                errors.Add("mcp 类型需要 path（MCP 服务器名称）。");
            }
            else if (!state.Config.McpServers.Any(item =>
                         string.Equals(item.Name, server.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"MCP 服务器 '{server}' 未配置，请先在「MCP」页签创建并保存。");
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
        Path = kind is "directory" or "mcp" ? (request.Path ?? existing?.Path)?.Trim() : null,
        Description = request.Description ?? existing?.Description,
        Body = kind == "inline" ? (request.Body ?? existing?.Body) : null,
        Enabled = request.Enabled ?? existing?.Enabled ?? true,
        Version = existing?.Version ?? 0,
        UpdatedAt = DateTime.UtcNow,
    };

    private static AdminSkillDto ToDto(
        SkillConfigEntity entity,
        WebHostState state,
        IReadOnlyList<AgentSkill>? catalog = null)
    {
        IReadOnlyList<string> resolved = ResolveSkills(state, entity, catalog);
        (string status, string? issue) = ResolveSourceStatus(state, entity, resolved);
        return new AdminSkillDto(
            entity.Name,
            entity.Kind,
            entity.Path,
            entity.Description,
            entity.Body,
            entity.Enabled,
            resolved,
            entity.UpdatedAt,
            entity.IsSystem,
            ResolvePathExists(state, entity),
            status,
            issue,
            entity.Version);
    }

    /// <summary>
    /// 来源状态：目录是否存在、MCP 服务器是否配置/启用、内联正文是否为空。
    /// 只看“来源本身能否产出技能”，技能是否被某个档案引用不在这一层判断。
    /// </summary>
    private static (string Status, string? Issue) ResolveSourceStatus(
        WebHostState state,
        SkillConfigEntity entity,
        IReadOnlyList<string> resolved)
    {
        string kind = (entity.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (!entity.Enabled)
        {
            return ("disabled", "已停用：保存后不再参与扫描与加载");
        }

        if (kind == "directory")
        {
            bool? exists = ResolvePathExists(state, entity);
            if (exists == false)
            {
                return ("missing", $"目录不存在：{entity.Path}。请修正路径或恢复目录后重新扫描");
            }

            return resolved.Count == 0
                ? ("empty", "目录存在，但未找到 SKILL.md。请按 agentskills.io 约定放置 <技能名>/SKILL.md")
                : ("ok", null);
        }

        if (kind == "mcp")
        {
            string server = (entity.Path ?? string.Empty).Trim();
            McpServerConfig? config = state.Config.McpServers.FirstOrDefault(item =>
                string.Equals(item.Name, server, StringComparison.OrdinalIgnoreCase));
            if (config is null)
            {
                return ("missing", $"MCP 服务器 '{server}' 未配置，请先在「MCP」页签创建");
            }

            if (!config.Enabled)
            {
                return ("disabled", $"MCP 服务器 '{server}' 已停用，重载后不会加载其技能");
            }

            return resolved.Count == 0
                ? ("empty", "服务器已配置，但当前未加载到技能：需提供 skills_list 工具或 skill:// 资源，并确保服务器在某个智能体的 MCP 范围内")
                : ("ok", null);
        }

        if (kind == "inline")
        {
            return string.IsNullOrWhiteSpace(entity.Body)
                ? ("invalid", "内联技能正文为空，保存后不会加载")
                : ("ok", null);
        }

        return ("ok", null);
    }

    /// <summary>
    /// 配置文件里的非目录来源（MCP / 类技能 / 插件来源）：只读展示，便于解释“技能从哪里来”。
    /// DB 已接管的同名 MCP 服务器不再重复展示。
    /// </summary>
    private static List<AdminSkillIntegrationDto> BuildIntegrations(
        WebHostState state,
        IReadOnlyList<AgentSkill> catalog,
        HashSet<string> managedMcp)
    {
        var result = new List<AdminSkillIntegrationDto>();
        foreach (SkillSourceSettings source in state.Config.Skills.Sources.Where(source =>
                     !string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase)))
        {
            string type = (source.Type ?? string.Empty).Trim().ToLowerInvariant();
            string target = source.Options.TryGetValue("server", out string? server) &&
                            !string.IsNullOrWhiteSpace(server)
                ? server.Trim()
                : source.Path;

            if (type == "mcp" && managedMcp.Contains(target))
            {
                continue;
            }

            List<string> skills = catalog
                .Where(skill => type switch
                {
                    "mcp" => skill.DirectoryPath.StartsWith($"mcp://{target}/", StringComparison.OrdinalIgnoreCase),
                    "class" => string.Equals(skill.SourceType, "class", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(skill.Origin, "class", StringComparison.OrdinalIgnoreCase),
                    _ => string.Equals(skill.SourceType, type, StringComparison.OrdinalIgnoreCase),
                })
                .Select(skill => skill.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string status = !source.Enabled
                ? "disabled"
                : skills.Count > 0 ? "ok" : "empty";
            string? issue = status switch
            {
                "disabled" => "配置文件已停用",
                "empty" => type == "mcp"
                    ? "未发现技能：需 skills_list 工具或 skill:// 资源约定"
                    : "未发现技能",
                _ => null,
            };
            result.Add(new AdminSkillIntegrationDto(type, target, source.Enabled, skills, status, issue));
        }

        return result;
    }

    /// <summary>来源下实际加载到的技能名，方便在配置页核对“来源 → 技能”的映射。</summary>
    private static IReadOnlyList<string> ResolveSkills(
        WebHostState state,
        SkillConfigEntity entity,
        IReadOnlyList<AgentSkill>? catalog = null)
    {
        // 目录 → 技能的映射必须基于全量目录，而不是默认档案的过滤结果，
        // 否则某个档案加了 include 后，技能页会误报“0 个已加载”。
        IReadOnlyList<AgentSkill> skills = catalog ?? state.Runtime.Skills;

        if (string.Equals(entity.Kind, "mcp", StringComparison.OrdinalIgnoreCase))
        {
            string server = (entity.Path ?? string.Empty).Trim();
            if (server.Length == 0)
            {
                return [];
            }

            string prefix = $"mcp://{server}/";
            return skills
                .Where(skill => skill.DirectoryPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(skill => skill.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        if (!string.Equals(entity.Kind, "directory", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(entity.Path))
        {
            return [];
        }

        string root = Path.IsPathRooted(entity.Path)
            ? Path.GetFullPath(entity.Path)
            : Path.GetFullPath(Path.Combine(state.RepoRoot, entity.Path));
        string rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        return skills
            .Where(skill =>
            {
                string directory = Path.GetFullPath(skill.DirectoryPath);
                return directory.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                       directory.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
            })
            .Select(skill => skill.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool? ResolvePathExists(WebHostState state, SkillConfigEntity entity)
    {
        if (!string.Equals(entity.Kind, "directory", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(entity.Path))
        {
            return null;
        }

        string absolute = Path.IsPathRooted(entity.Path)
            ? Path.GetFullPath(entity.Path)
            : Path.GetFullPath(Path.Combine(state.RepoRoot, entity.Path));
        return Directory.Exists(absolute);
    }

    /// <summary>
    /// 技能页的“智能体绑定”：只读展示每个档案当前启用哪些技能。
    /// Mode 为空表示仍在使用旧 include/exclude 规则（Legacy=true），保存后会转换为显式清单。
    /// </summary>
    private static List<AgentSkillBindingDto> BuildAgentBindings(
        WebHostState state,
        IReadOnlyList<AgentConfigEntity> rows)
    {
        var result = new List<AgentSkillBindingDto>();
        foreach (AgentConfigEntity row in rows.OrderBy(row => row.IsDefault ? 0 : 1)
                     .ThenBy(row => row.Id, StringComparer.OrdinalIgnoreCase))
        {
            SkillSelectionSettings selection = Deserialize(row.SkillsJson, new SkillSelectionSettings());
            string? mode = SkillBinding.NormalizeMode(selection.Mode);
            AgentRuntimeEntry? entry = state.Entries.FirstOrDefault(item =>
                string.Equals(item.Profile.Id, row.Id, StringComparison.OrdinalIgnoreCase));
            result.Add(new AgentSkillBindingDto(
                row.Id,
                row.Name,
                row.Enabled,
                row.EnableSkills,
                mode ?? SkillBinding.ModeInherit,
                SkillBinding.NormalizeNames(selection.Names),
                selection.EnableScripts,
                entry?.Runtime.Skills
                    .Select(skill => skill.Name)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? [],
                Legacy: mode is null));
        }

        return result;
    }
}
