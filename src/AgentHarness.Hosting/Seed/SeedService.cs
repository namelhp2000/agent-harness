using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed;

/// <summary>
/// 分层、声明式种子服务：
/// - 数据来自 seed/ 下的 JSON 文件，按 core / platform / content / demo 分层；
/// - seed.profile 选择加载到哪一层，manifest 声明依赖与顺序；
/// - missing-only 只补缺失，force 只重置系统内置项，用户新增项始终保留；
/// - 执行前统一校验字段、引用与版本，错误包含文件名与条目位置。
/// </summary>
public sealed class SeedService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly HarnessDatabase _database;
    private readonly HarnessConfig _config;
    private readonly string _repoRoot;
    private readonly IHarnessLogger _logger;

    public SeedService(HarnessDatabase database, HarnessConfig config, string repoRoot, IHarnessLogger? logger = null)
    {
        this._database = database;
        this._config = config;
        this._repoRoot = repoRoot;
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public static async Task<SeedReport> RunAsync(
        HarnessDatabase database,
        HarnessConfig config,
        string repoRoot,
        SeedMode? mode = null,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default)
        => await new SeedService(database, config, repoRoot, logger)
            .RunAsync(mode, cancellationToken)
            .ConfigureAwait(false);

    public async Task<SeedReport> RunAsync(SeedMode? mode = null, CancellationToken cancellationToken = default)
    {
        SeedMode effective = mode ?? this._config.Seed.ToMode();
        string profile = string.IsNullOrWhiteSpace(this._config.Seed.Profile)
            ? SeedProfiles.Standard
            : this._config.Seed.Profile.Trim().ToLowerInvariant();
        var report = new SeedReport
        {
            Mode = effective == SeedMode.Force ? "force" : "missing-only",
            Profile = profile,
            StartedAt = DateTimeOffset.UtcNow,
        };

        if (!this._config.Seed.Enabled)
        {
            report.Executed = false;
            report.SkippedReason = "seed.enabled=false";
            report.CompletedAt = DateTimeOffset.UtcNow;
            await this.SaveReportAsync(report).ConfigureAwait(false);
            this._logger.Info("seed", "种子已禁用（seed.enabled=false），跳过。");
            return report;
        }

        SeedCatalog catalog;
        IReadOnlyList<CodeSeedDescriptor> codeSeeds;
        try
        {
            catalog = SeedCatalog.Load(this._repoRoot, profile);
            codeSeeds = SeedClassCatalog.Load(this._config, this._repoRoot, profile, this._logger);
        }
        catch (SeedValidationException ex)
        {
            this._logger.Log(HarnessLogLevel.Error, "seed", ex.Message);
            throw;
        }

        MenuCatalog.InitializeFrom(catalog.Menus, catalog.Roles);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            foreach (SeedLayer layer in catalog.Layers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await this.SeedLayerAsync(report, layer, effective, cancellationToken).ConfigureAwait(false);
            }

            // 代码种子在 JSON 分层之后按 order 执行；按实体自然键与既有行（含 JSON 种子）去重。
            foreach (CodeSeedDescriptor descriptor in codeSeeds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await this.SeedCodeSeedAsync(report, descriptor, effective, cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();
            report.CompletedAt = DateTimeOffset.UtcNow;
            report.DurationMs = stopwatch.ElapsedMilliseconds;
            await this.SaveReportAsync(report).ConfigureAwait(false);

            string layerSummary = string.Join(
                "；",
                report.Layers.Select(layer =>
                    $"{layer.Name} 新增 {layer.Inserted}/更新 {layer.Updated}/跳过 {layer.Skipped}/删除 {layer.Deleted}"));
            this._logger.Info(
                "seed",
                $"种子完成（profile={profile}，{report.Mode}）：新增 {report.Inserted}，更新 {report.Updated}，" +
                $"跳过 {report.Skipped}，删除 {report.Deleted}，标记内置 {report.MarkedSystem}，耗时 {report.DurationMs}ms。" +
                (layerSummary.Length > 0 ? " 分层：" + layerSummary : string.Empty));
            return report;
        }
        catch
        {
            stopwatch.Stop();
            report.Executed = false;
            report.SkippedReason = "种子执行失败，详见日志。";
            report.CompletedAt = DateTimeOffset.UtcNow;
            report.DurationMs = stopwatch.ElapsedMilliseconds;
            await this.SaveReportAsync(report).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SeedLayerAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        if (layer.Menus.Count > 0)
        {
            await this.SeedMenusAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Roles.Count > 0)
        {
            await this.SeedRolesAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Admin is not null)
        {
            await this.SeedAdminAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Models.Count > 0)
        {
            await this.SeedModelsAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Agents.Count > 0)
        {
            await this.SeedAgentsAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Tools.Count > 0)
        {
            await this.SeedToolsAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.McpServers.Count > 0)
        {
            await this.SeedMcpAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Skills.Count > 0)
        {
            await this.SeedSkillsAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Rules.Count > 0)
        {
            await this.SeedApprovalRulesAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Demo.Models.Count > 0 || layer.Demo.Agents.Count > 0 ||
            layer.Demo.Skills.Count > 0 || layer.Demo.Rules.Count > 0)
        {
            await this.SeedDemoAsync(report, layer, mode, cancellationToken).ConfigureAwait(false);
        }

        if (layer.Menus.Count == 0 && layer.Roles.Count == 0 && layer.Admin is null &&
            layer.Models.Count == 0 && layer.Agents.Count == 0 && layer.Tools.Count == 0 &&
            layer.McpServers.Count == 0 && layer.Skills.Count == 0 && layer.Rules.Count == 0 &&
            layer.Demo.Models.Count == 0 && layer.Demo.Agents.Count == 0 &&
            layer.Demo.Skills.Count == 0 && layer.Demo.Rules.Count == 0)
        {
            report.Category("empty", layer.Name).Messages.Add("该层没有可执行的数据");
        }
    }

    private async Task SeedMenusAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("menus", layer.Name);
        var repo = new MenuRepository(this._database);
        List<MenuEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        Dictionary<string, MenuEntity> byCode = existing.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);

        foreach (MenuDefinition definition in layer.Menus)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!byCode.TryGetValue(definition.Code, out MenuEntity? row))
            {
                await repo.InsertAsync(ToMenuEntity(definition)).ConfigureAwait(false);
                category.Inserted++;
                continue;
            }

            bool changed = false;
            if (!row.IsSystem)
            {
                row.IsSystem = true;
                changed = true;
                category.MarkedSystem++;
            }

            if (!string.Equals(row.SeedSource, "json", StringComparison.OrdinalIgnoreCase))
            {
                row.SeedSource = "json";
                changed = true;
            }

            if (mode == SeedMode.Force)
            {
                row.Name = definition.Name;
                row.Type = definition.Type;
                row.ParentCode = definition.ParentCode;
                row.Route = definition.Route;
                row.Component = definition.Component;
                row.Icon = definition.Icon;
                row.Sort = definition.Sort;
                row.Description = definition.Description;
                row.Visible = true;
                row.Enabled = true;
                changed = true;
                category.Updated++;
            }
            else
            {
                category.Skipped++;
            }

            if (changed)
            {
                row.UpdatedAt = DateTime.UtcNow;
                await repo.UpdateAsync(row).ConfigureAwait(false);
            }
        }

        if (mode == SeedMode.Force)
        {
            HashSet<string> baseline = layer.Menus.Select(item => item.Code)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (MenuEntity row in existing.Where(item =>
                         item.IsSystem && IsJsonSeedSource(item) && !baseline.Contains(item.Code)))
            {
                await repo.DeleteAsync(row.Code).ConfigureAwait(false);
                category.Deleted++;
            }
        }
    }

    private async Task SeedRolesAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("roles", layer.Name);
        var repo = new RoleRepository(this._database);
        List<RoleEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);

        foreach (SeedRoleDefinition definition in layer.Roles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RoleEntity? role = existing.FirstOrDefault(item =>
                string.Equals(item.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<string> expected = MenuCatalog.Expand(definition.Menus, out _);

            if (role is null)
            {
                role = new RoleEntity
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = definition.Name,
                    DisplayName = definition.DisplayName,
                    Description = definition.Description,
                    IsBuiltin = true,
                    Enabled = true,
                    DataScope = "all",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                };
                await repo.InsertAsync(role).ConfigureAwait(false);
                await repo.SetMenuCodesAsync(role.Id, expected).ConfigureAwait(false);
                category.Inserted++;
                continue;
            }

            bool changed = false;
            if (!role.IsBuiltin)
            {
                role.IsBuiltin = true;
                changed = true;
                category.MarkedSystem++;
            }

            if (mode == SeedMode.Force)
            {
                role.DisplayName = definition.DisplayName;
                role.Description = definition.Description;
                role.Enabled = true;
                role.DataScope = "all";
                changed = true;
                await repo.SetMenuCodesAsync(role.Id, expected).ConfigureAwait(false);
                category.Updated++;
            }
            else
            {
                // missing-only 不覆盖管理员对内置角色权限/名称的任何修改；
                // 但 admin 是超级角色：新增的系统菜单必须补齐，否则升级后管理员会失去新功能入口。
                if (string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase))
                {
                    List<string> current = await repo.GetMenuCodesAsync(role.Id).ConfigureAwait(false);
                    List<string> missing = expected
                        .Except(current, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (missing.Count > 0)
                    {
                        await repo.SetMenuCodesAsync(role.Id, [.. current, .. missing]).ConfigureAwait(false);
                        category.Updated++;
                        changed = true;
                    }
                    else
                    {
                        category.Skipped++;
                    }
                }
                else
                {
                    category.Skipped++;
                }
            }

            if (changed)
            {
                role.UpdatedAt = DateTime.UtcNow;
                await repo.UpdateAsync(role).ConfigureAwait(false);
            }
        }
    }

    private async Task SeedAdminAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("admin", layer.Name);
        SeedAdminDefinition definition = layer.Admin!;
        var users = new UserRepository(this._database);
        var roles = new RoleRepository(this._database);
        UserEntity? admin = await users.FindByUsernameAsync(definition.Username).ConfigureAwait(false);
        RoleEntity adminRole = await roles.FindByNameAsync("admin").ConfigureAwait(false)
            ?? throw new InvalidOperationException("admin 角色缺失，无法创建初始管理员。");

        if (admin is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? configured = string.IsNullOrWhiteSpace(definition.PasswordEnv)
                ? null
                : Environment.GetEnvironmentVariable(definition.PasswordEnv);
            bool generated = string.IsNullOrWhiteSpace(configured);
            string password = generated ? PasswordHasher.Generate(16) : configured!;
            (string hash, string salt, int iterations) = PasswordHasher.Create(password);
            admin = new UserEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                Username = definition.Username,
                DisplayName = definition.DisplayName,
                PasswordHash = hash,
                PasswordSalt = salt,
                PasswordIterations = iterations,
                MustChangePassword = definition.MustChangePassword,
                Enabled = definition.Enabled,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                PasswordChangedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            };

            await users.InsertAsync(admin).ConfigureAwait(false);
            await users.SetRolesAsync(admin.Id, [adminRole.Id]).ConfigureAwait(false);
            await new PasswordHistoryRepository(this._database).InsertAsync(new PasswordHistoryEntity
            {
                UserId = admin.Id,
                PasswordHash = hash,
                PasswordSalt = salt,
                PasswordIterations = iterations,
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);

            if (generated)
            {
                await this.WriteInitialPasswordAsync(password).ConfigureAwait(false);
            }

            category.Inserted++;
            return;
        }

        // force 只保证内置管理员可用与角色正确，不重置密码（避免把现有管理员锁在门外）。
        if (mode == SeedMode.Force)
        {
            List<string> roleIds = await users.GetRoleIdsAsync(admin.Id).ConfigureAwait(false);
            bool changed = false;
            if (admin.Enabled != definition.Enabled)
            {
                admin.Enabled = definition.Enabled;
                changed = true;
            }

            if (!roleIds.Contains(adminRole.Id, StringComparer.OrdinalIgnoreCase))
            {
                await users.SetRolesAsync(admin.Id, [.. roleIds, adminRole.Id]).ConfigureAwait(false);
                changed = true;
            }

            if (changed)
            {
                admin.UpdatedAt = DateTime.UtcNow;
                await users.UpdateAsync(admin).ConfigureAwait(false);
                category.Updated++;
            }
            else
            {
                category.Skipped++;
            }
        }
        else
        {
            category.Skipped++;
        }
    }

    private async Task SeedModelsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("models", layer.Name);
        var repo = new ModelConfigRepository(this._database);
        List<ModelConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ModelConfigEntity> baseline = layer.Models.Select(item => new ModelConfigEntity
        {
            Name = item.Name,
            Provider = item.Provider,
            Model = item.Model,
            BaseUrl = item.BaseUrl,
            ApiVersion = item.ApiVersion,
            TimeoutSeconds = item.TimeoutSeconds,
            MaxRetries = item.MaxRetries,
            ApiKeyEnv = item.ApiKeyEnv,
            ExtraHeadersJson = item.ExtraHeaders is { Count: > 0 }
                ? JsonSerializer.Serialize(item.ExtraHeaders, JsonOptions)
                : null,
            Description = item.Description,
            Enabled = item.Enabled,
            IsDefault = item.IsDefault,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();

        await SyncAsync(
            existing,
            baseline,
            row => row.Name,
            entity => entity.Name,
            "model",
            mode,
            category,
            repo.InsertAsync,
            repo.UpdateAsync,
            repo.DeleteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedAgentsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("agents", layer.Name);
        var repo = new AgentConfigRepository(this._database);
        List<AgentConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<AgentConfigEntity> baseline = layer.Agents.Select(item => new AgentConfigEntity
        {
            Id = item.Id,
            Name = item.Name,
            Description = item.Description,
            Model = item.Model,
            Instructions = item.Instructions,
            Mode = item.Mode,
            MaxIterations = item.MaxIterations,
            MaxToolCalls = item.MaxToolCalls,
            MaxToolResultChars = item.MaxToolResultChars,
            ToolTimeoutSeconds = item.ToolTimeoutSeconds,
            Temperature = item.Temperature,
            MaxOutputTokens = item.MaxOutputTokens,
            CompactionTokenBudget = item.CompactionTokenBudget,
            EnableAgentMode = item.EnableAgentMode,
            EnableTodo = item.EnableTodo,
            EnableMemory = item.EnableMemory,
            EnableSkills = item.EnableSkills,
            EnableCompaction = item.EnableCompaction,
            ToolsJson = item.Tools is { } tools ? JsonSerializer.Serialize(tools, JsonOptions) : null,
            SkillsJson = item.Skills is { } skills ? JsonSerializer.Serialize(skills, JsonOptions) : null,
            McpServersJson = item.McpServers is { Count: > 0 }
                ? JsonSerializer.Serialize(item.McpServers, JsonOptions)
                : null,
            Enabled = item.Enabled,
            IsDefault = item.IsDefault,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();

        await SyncAsync(
            existing,
            baseline,
            row => row.Id,
            entity => entity.Id,
            "agent",
            mode,
            category,
            repo.InsertAsync,
            repo.UpdateAsync,
            repo.DeleteAsync,
            cancellationToken).ConfigureAwait(false);

        if (mode == SeedMode.Force)
        {
            AgentConfigEntity? defaultAgent = baseline.FirstOrDefault(item => item.IsDefault) ?? baseline.FirstOrDefault();
            if (defaultAgent is not null)
            {
                await repo.SetDefaultAsync(defaultAgent.Id).ConfigureAwait(false);
            }
        }
    }

    private async Task SeedToolsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("tools", layer.Name);
        var repo = new ToolConfigRepository(this._database);
        List<ToolConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ToolConfigEntity> baseline = layer.Tools.Select(item => new ToolConfigEntity
        {
            Name = item.Name,
            Kind = item.Kind,
            Category = item.Category,
            Enabled = item.Enabled,
            Description = item.Description,
            SettingsJson = item.Settings is { } settings
                ? JsonSerializer.Serialize(settings, JsonOptions)
                : "{}",
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();

        await SyncAsync(
            existing,
            baseline,
            row => row.Name,
            entity => entity.Name,
            "tool",
            mode,
            category,
            repo.InsertAsync,
            repo.UpdateAsync,
            repo.DeleteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedMcpAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("mcp", layer.Name);
        var repo = new McpServerConfigRepository(this._database);
        List<McpServerConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<McpServerConfigEntity> baseline = layer.McpServers.Select(item => new McpServerConfigEntity
        {
            Name = item.Name,
            Transport = item.Transport,
            Command = item.Command,
            ArgsJson = item.Args.Count > 0 ? JsonSerializer.Serialize(item.Args, JsonOptions) : null,
            EnvJson = item.Env.Count > 0 ? JsonSerializer.Serialize(item.Env, JsonOptions) : null,
            Url = item.Url,
            HeadersJson = item.Headers.Count > 0 ? JsonSerializer.Serialize(item.Headers, JsonOptions) : null,
            Enabled = item.Enabled,
            RequireApproval = item.RequireApproval,
            Required = item.Required,
            TimeoutSeconds = item.TimeoutSeconds,
            ToolAllowJson = item.ToolAllow.Count > 0 ? JsonSerializer.Serialize(item.ToolAllow, JsonOptions) : null,
            ToolDenyJson = item.ToolDeny.Count > 0 ? JsonSerializer.Serialize(item.ToolDeny, JsonOptions) : null,
            ExposeResourcesAsTools = item.ExposeResourcesAsTools,
            ExposePromptsAsTools = item.ExposePromptsAsTools,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();

        await SyncAsync(
            existing,
            baseline,
            row => row.Name,
            entity => entity.Name,
            "mcp",
            mode,
            category,
            repo.InsertAsync,
            repo.UpdateAsync,
            repo.DeleteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedSkillsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("skills", layer.Name);
        var repo = new SkillConfigRepository(this._database);
        List<SkillConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<SkillConfigEntity> baseline = layer.Skills.Select(item => new SkillConfigEntity
        {
            Name = item.Name,
            Kind = item.Kind,
            Path = item.Path,
            Description = item.Description,
            Body = item.Body,
            Enabled = item.Enabled,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();

        await SyncAsync(
            existing,
            baseline,
            row => row.Name,
            entity => entity.Name,
            "skill",
            mode,
            category,
            repo.InsertAsync,
            repo.UpdateAsync,
            repo.DeleteAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedApprovalRulesAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("approvalRules", layer.Name);
        var repo = new ApprovalRuleRepository(this._database);
        List<ApprovalRuleEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ApprovalRuleEntity> baseline = layer.Rules.Select(item => new ApprovalRuleEntity
        {
            ToolPattern = string.IsNullOrWhiteSpace(item.Tool) ? null : item.Tool,
            Category = string.IsNullOrWhiteSpace(item.Category) ? null : item.Category,
            Decision = string.Equals(item.Decision, "deny", StringComparison.OrdinalIgnoreCase) ? "deny" : "allow",
            IsSystem = true,
            CreatedAt = DateTime.UtcNow,
        }).ToList();

        await SyncRulesAsync(existing, baseline, mode, category, cancellationToken).ConfigureAwait(false);
    }

    private async Task SeedDemoAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("demo", layer.Name);
        if (layer.Demo.Models.Count > 0)
        {
            await this.SeedModelsAsync(report, layer, mode, cancellationToken, layer.Demo.Models, category, prune: false)
                .ConfigureAwait(false);
        }

        if (layer.Demo.Agents.Count > 0)
        {
            await this.SeedAgentsAsync(report, layer, mode, cancellationToken, layer.Demo.Agents, category, prune: false)
                .ConfigureAwait(false);
        }

        if (layer.Demo.Skills.Count > 0)
        {
            await this.SeedSkillsAsync(report, layer, mode, cancellationToken, layer.Demo.Skills, category, prune: false)
                .ConfigureAwait(false);
        }

        if (layer.Demo.Rules.Count > 0)
        {
            var repo = new ApprovalRuleRepository(this._database);
            List<ApprovalRuleEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
            List<ApprovalRuleEntity> baseline = layer.Demo.Rules.Select(item => new ApprovalRuleEntity
            {
                ToolPattern = string.IsNullOrWhiteSpace(item.Tool) ? null : item.Tool,
                Category = string.IsNullOrWhiteSpace(item.Category) ? null : item.Category,
                Decision = string.Equals(item.Decision, "deny", StringComparison.OrdinalIgnoreCase) ? "deny" : "allow",
                IsSystem = true,
                CreatedAt = DateTime.UtcNow,
            }).ToList();
            await SyncRulesAsync(existing, baseline, mode, category, cancellationToken, prune: false).ConfigureAwait(false);
        }
    }

    private async Task SeedModelsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken,
        IReadOnlyList<SeedModelDefinition> models,
        SeedCategoryResult category,
        bool prune = true)
    {
        var repo = new ModelConfigRepository(this._database);
        List<ModelConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ModelConfigEntity> baseline = models.Select(item => new ModelConfigEntity
        {
            Name = item.Name,
            Provider = item.Provider,
            Model = item.Model,
            BaseUrl = item.BaseUrl,
            ApiVersion = item.ApiVersion,
            TimeoutSeconds = item.TimeoutSeconds,
            MaxRetries = item.MaxRetries,
            ApiKeyEnv = item.ApiKeyEnv,
            ExtraHeadersJson = item.ExtraHeaders is { Count: > 0 }
                ? JsonSerializer.Serialize(item.ExtraHeaders, JsonOptions)
                : null,
            Description = item.Description,
            Enabled = item.Enabled,
            IsDefault = item.IsDefault,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();
        await SyncAsync(existing, baseline, row => row.Name, entity => entity.Name, "model", mode, category,
            repo.InsertAsync, repo.UpdateAsync, repo.DeleteAsync, cancellationToken, prune).ConfigureAwait(false);
    }

    private async Task SeedAgentsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken,
        IReadOnlyList<SeedAgentDefinition> agents,
        SeedCategoryResult category,
        bool prune = true)
    {
        var repo = new AgentConfigRepository(this._database);
        List<AgentConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<AgentConfigEntity> baseline = agents.Select(item => new AgentConfigEntity
        {
            Id = item.Id,
            Name = item.Name,
            Description = item.Description,
            Model = item.Model,
            Instructions = item.Instructions,
            Mode = item.Mode,
            MaxIterations = item.MaxIterations,
            MaxToolCalls = item.MaxToolCalls,
            MaxToolResultChars = item.MaxToolResultChars,
            ToolTimeoutSeconds = item.ToolTimeoutSeconds,
            Temperature = item.Temperature,
            MaxOutputTokens = item.MaxOutputTokens,
            CompactionTokenBudget = item.CompactionTokenBudget,
            EnableAgentMode = item.EnableAgentMode,
            EnableTodo = item.EnableTodo,
            EnableMemory = item.EnableMemory,
            EnableSkills = item.EnableSkills,
            EnableCompaction = item.EnableCompaction,
            ToolsJson = item.Tools is { } tools ? JsonSerializer.Serialize(tools, JsonOptions) : null,
            SkillsJson = item.Skills is { } skills ? JsonSerializer.Serialize(skills, JsonOptions) : null,
            McpServersJson = item.McpServers is { Count: > 0 }
                ? JsonSerializer.Serialize(item.McpServers, JsonOptions)
                : null,
            Enabled = item.Enabled,
            IsDefault = item.IsDefault,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();
        await SyncAsync(existing, baseline, row => row.Id, entity => entity.Id, "agent", mode, category,
            repo.InsertAsync, repo.UpdateAsync, repo.DeleteAsync, cancellationToken, prune).ConfigureAwait(false);
    }

    private async Task SeedSkillsAsync(
        SeedReport report,
        SeedLayer layer,
        SeedMode mode,
        CancellationToken cancellationToken,
        IReadOnlyList<SeedSkillDefinition> skills,
        SeedCategoryResult category,
        bool prune = true)
    {
        var repo = new SkillConfigRepository(this._database);
        List<SkillConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<SkillConfigEntity> baseline = skills.Select(item => new SkillConfigEntity
        {
            Name = item.Name,
            Kind = item.Kind,
            Path = item.Path,
            Description = item.Description,
            Body = item.Body,
            Enabled = item.Enabled,
            IsSystem = true,
            SeedSource = "json",
            UpdatedAt = DateTime.UtcNow,
        }).ToList();
        await SyncAsync(existing, baseline, row => row.Name, entity => entity.Name, "skill", mode, category,
            repo.InsertAsync, repo.UpdateAsync, repo.DeleteAsync, cancellationToken, prune).ConfigureAwait(false);
    }

    private async Task SyncRulesAsync(
        IReadOnlyList<ApprovalRuleEntity> existing,
        IReadOnlyList<ApprovalRuleEntity> baseline,
        SeedMode mode,
        SeedCategoryResult category,
        CancellationToken cancellationToken,
        bool prune = true)
    {
        foreach (ApprovalRuleEntity entity in baseline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApprovalRuleEntity? row = existing.FirstOrDefault(item =>
                string.Equals(item.ToolPattern, entity.ToolPattern, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Category, entity.Category, StringComparison.OrdinalIgnoreCase));
            if (row is null)
            {
                await this._database.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
                category.Inserted++;
                continue;
            }

            bool changed = false;
            if (!row.IsSystem)
            {
                row.IsSystem = true;
                changed = true;
                category.MarkedSystem++;
            }

            if (mode == SeedMode.Force &&
                !string.Equals(row.Decision, entity.Decision, StringComparison.OrdinalIgnoreCase))
            {
                row.Decision = entity.Decision;
                changed = true;
                category.Updated++;
            }
            else
            {
                category.Skipped++;
            }

            if (changed)
            {
                await this._database.Db.Updateable(row).ExecuteCommandAsync().ConfigureAwait(false);
            }
        }

        if (mode == SeedMode.Force && prune)
        {
            HashSet<string> keys = baseline.Select(row => RuleKey(row.ToolPattern, row.Category))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (ApprovalRuleEntity row in existing.Where(item =>
                         item.IsSystem && !keys.Contains(RuleKey(item.ToolPattern, item.Category))))
            {
                await this._database.Db.Deleteable<ApprovalRuleEntity>().In(row.Id)
                    .ExecuteCommandAsync().ConfigureAwait(false);
                category.Deleted++;
            }
        }
    }

    private async Task SeedCodeSeedAsync(
        SeedReport report,
        CodeSeedDescriptor descriptor,
        SeedMode mode,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(SeedService)
            .GetMethod(nameof(SeedCodeEntitiesAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(descriptor.EntityType);
        try
        {
            await ((Task)method.Invoke(this, [report, descriptor, mode, cancellationToken])!).ConfigureAwait(false);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new InvalidOperationException(
                $"代码种子 {descriptor.ClassName} 执行失败：{ex.InnerException.Message}", ex.InnerException);
        }
    }

    private async Task SeedCodeEntitiesAsync<TEntity>(
        SeedReport report,
        CodeSeedDescriptor descriptor,
        SeedMode mode,
        CancellationToken cancellationToken)
        where TEntity : class, new()
    {
        SeedCategoryResult category = report.Category(
            descriptor.Category,
            "code",
            "code:" + descriptor.ClassName);
        string codeSource = "code:" + descriptor.ClassName;

        List<TEntity> existing = await this._database.Db.Queryable<TEntity>().ToListAsync().ConfigureAwait(false);
        var byKey = new Dictionary<string, TEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (TEntity row in existing)
        {
            string key = descriptor.KeyOf(row).Trim();
            if (key.Length > 0)
            {
                byKey.TryAdd(key, row);
            }
        }

        foreach (object item in descriptor.Data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entity = (TEntity)item;
            string key = descriptor.KeyOf(entity).Trim();
            if (!byKey.TryGetValue(key, out TEntity? current))
            {
                MarkSystem(entity);
                SetSeedSource(entity, codeSource);
                await this._database.Db.Insertable(entity).ExecuteCommandAsync().ConfigureAwait(false);
                byKey[key] = entity;
                category.Inserted++;
                continue;
            }

            // 已存在（JSON 基线、用户新增或其他代码种子）时按自然键去重：
            // 只有当前类拥有的行才允许在 force 下更新；IgnoreUpdateSeed 始终不覆盖。
            string? source = GetSeedSource(current);
            if (string.IsNullOrWhiteSpace(source) ||
                string.Equals(source, "json", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(source, codeSource, StringComparison.OrdinalIgnoreCase))
            {
                category.Skipped++;
                continue;
            }

            if (mode == SeedMode.Force && !descriptor.IgnoreUpdate)
            {
                MarkSystem(entity);
                SetSeedSource(entity, codeSource);
                await this._database.Db.Updateable(entity).ExecuteCommandAsync().ConfigureAwait(false);
                category.Updated++;
            }
            else
            {
                category.Skipped++;
            }
        }
    }

    private static string? GetSeedSource<TEntity>(TEntity entity)
    {
        PropertyInfo? property = typeof(TEntity).GetProperty("SeedSource");
        return property?.GetValue(entity) as string;
    }

    private static void SetSeedSource<TEntity>(TEntity entity, string source)
    {
        PropertyInfo? property = typeof(TEntity).GetProperty("SeedSource");
        if (property is { CanWrite: true } && property.PropertyType == typeof(string))
        {
            property.SetValue(entity, source);
        }
    }

    private static void MarkSystem<TEntity>(TEntity entity)
    {
        PropertyInfo? property = typeof(TEntity).GetProperty("IsSystem");
        if (property is { CanWrite: true } && property.PropertyType == typeof(bool))
        {
            property.SetValue(entity, true);
        }
    }

    /// <summary>
    /// 按自然键同步：缺失即插入；force 更新系统行；force 且 prune=true 时删除不在基线的 JSON 系统行；
    /// 用户行与代码种子行永不在此处删除。demo 层是增量层，prune=false，避免误删其他层数据。
    /// </summary>
    private static async Task SyncAsync<T>(
        IReadOnlyList<T> existing,
        IReadOnlyList<T> baseline,
        Func<T, string> keyOfExisting,
        Func<T, string> keyOfBaseline,
        string label,
        SeedMode mode,
        SeedCategoryResult category,
        Func<T, Task> insert,
        Func<T, Task> update,
        Func<string, Task> delete,
        CancellationToken cancellationToken,
        bool prune = true)
    {
        var existingByKey = existing.ToDictionary(keyOfExisting, StringComparer.OrdinalIgnoreCase);
        var baselineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (T entity in baseline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = keyOfBaseline(entity);
            baselineKeys.Add(key);
            if (!existingByKey.TryGetValue(key, out T? row))
            {
                await insert(entity).ConfigureAwait(false);
                category.Inserted++;
                continue;
            }

            if (mode == SeedMode.Force)
            {
                await update(entity).ConfigureAwait(false);
                category.Updated++;
            }
            else
            {
                if (TrySetSystemFlag(row, true, out bool newlyMarked))
                {
                    await update(row).ConfigureAwait(false);
                    if (newlyMarked)
                    {
                        category.MarkedSystem++;
                    }
                }

                category.Skipped++;
            }
        }

        if (mode == SeedMode.Force && prune)
        {
            foreach (T row in existing.Where(item =>
                         TryGetSystemFlag(item) && IsJsonSeedSource(item) && !baselineKeys.Contains(keyOfExisting(item))))
            {
                await delete(keyOfExisting(row)).ConfigureAwait(false);
                category.Deleted++;
            }
        }
    }

    private static bool TryGetSystemFlag<T>(T entity)
        => entity switch
        {
            AgentConfigEntity row => row.IsSystem,
            ModelConfigEntity row => row.IsSystem,
            ToolConfigEntity row => row.IsSystem,
            McpServerConfigEntity row => row.IsSystem,
            SkillConfigEntity row => row.IsSystem,
            _ => false,
        };

    /// <summary>空来源（旧数据）视为 JSON 基线；代码种子行归各自类，force 时不被 JSON 删除。</summary>
    private static bool IsJsonSeedSource<T>(T entity)
    {
        string? source = entity switch
        {
            AgentConfigEntity row => row.SeedSource,
            ModelConfigEntity row => row.SeedSource,
            ToolConfigEntity row => row.SeedSource,
            McpServerConfigEntity row => row.SeedSource,
            SkillConfigEntity row => row.SeedSource,
            MenuEntity row => row.SeedSource,
            _ => "json",
        };
        return string.IsNullOrWhiteSpace(source) ||
               string.Equals(source, "json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySetSystemFlag<T>(T entity, bool value)
        => TrySetSystemFlag(entity, value, out _);

    private static bool TrySetSystemFlag<T>(T entity, bool value, out bool changed)
    {
        changed = false;
        switch (entity)
        {
            case AgentConfigEntity row when row.IsSystem != value:
                row.IsSystem = value;
                changed = true;
                return true;
            case ModelConfigEntity row when row.IsSystem != value:
                row.IsSystem = value;
                changed = true;
                return true;
            case ToolConfigEntity row when row.IsSystem != value:
                row.IsSystem = value;
                changed = true;
                return true;
            case McpServerConfigEntity row when row.IsSystem != value:
                row.IsSystem = value;
                changed = true;
                return true;
            case SkillConfigEntity row when row.IsSystem != value:
                row.IsSystem = value;
                changed = true;
                return true;
            default:
                return false;
        }
    }

    private static MenuEntity ToMenuEntity(MenuDefinition definition) => new()
    {
        Code = definition.Code,
        Name = definition.Name,
        Type = definition.Type,
        ParentCode = definition.ParentCode,
        Route = definition.Route,
        Component = definition.Component,
        Icon = definition.Icon,
        Sort = definition.Sort,
        Description = definition.Description,
        Visible = true,
        Enabled = true,
        IsSystem = true,
        SeedSource = "json",
        UpdatedAt = DateTime.UtcNow,
    };

    private async Task SaveReportAsync(SeedReport report)
    {
        try
        {
            this._database.SetMeta("seed.lastReport", JsonSerializer.Serialize(report, JsonOptions));
            foreach (string marker in new[]
                     {
                         "seed.menus", "seed.roles", "seed.admin", "seed.agents", "seed.models",
                         "seed.tools", "seed.mcp", "seed.skills", "seed.approvalRules", "seed.demo",
                     })
            {
                if (report.Executed)
                {
                    await this._database.SetMarkerAsync(marker).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            this._logger.Warn("seed", "种子结果写入 meta 失败：" + ex.Message);
        }
    }

    private async Task WriteInitialPasswordAsync(string password)
    {
        string path = Path.Combine(this._repoRoot, ".harness", "initial-admin-password.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, password).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            this._logger.Info("seed", $"已创建默认管理员 admin，初始密码见 {path}（首次登录必须修改）。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this._logger.Warn("seed", "初始管理员密码文件写入失败：" + ex.Message);
        }
    }

    private static string RuleKey(string? tool, string? category)
        => $"{tool ?? "*"}|{category ?? "*"}";
}
