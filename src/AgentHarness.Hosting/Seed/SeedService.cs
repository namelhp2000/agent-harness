using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed;

/// <summary>
/// 幂等种子服务：
/// - missing-only：只插入缺失的系统内置项，绝不修改已有行；
/// - force：把系统内置项重置为基线，用户新增项（IsSystem=false 且不在基线中）保留。
/// 覆盖菜单/权限、内置角色、初始管理员、模型/智能体/工具/MCP/技能/审批规则。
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

    private static readonly (string Name, string Category, string Description)[] CoreTools =
    [
        ("read_file", "file", "读取工作区文本文件"),
        ("list_directory", "file", "列出工作区目录"),
        ("search_files", "file", "按文件名搜索"),
        ("grep", "file", "按内容搜索"),
        ("write_file", "file", "写入文本文件"),
        ("create_directory", "file", "创建目录"),
        ("delete_file", "file", "删除文件"),
        ("run_command", "shell", "执行受限 shell 命令"),
        ("http_get", "http", "抓取 HTTP 页面"),
        ("now", "time", "获取当前时间"),
        ("list_skills", "skill", "列出可用技能"),
        ("load_skill", "skill", "加载技能正文"),
        ("read_skill_resource", "skill", "读取技能资源文件"),
        ("run_skill_script", "skill", "运行技能脚本"),
        ("todos_add", "todo", "添加待办"),
        ("todos_complete", "todo", "完成待办"),
        ("todos_remove", "todo", "删除待办"),
        ("todos_get_remaining", "todo", "读取未完成待办"),
        ("memory_write", "memory", "写入会话记忆"),
        ("memory_read", "memory", "读取会话记忆"),
        ("memory_list", "memory", "列出会话记忆"),
        ("get_agent_mode", "system", "读取计划/执行模式"),
        ("set_agent_mode", "system", "切换计划/执行模式"),
    ];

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
        var report = new SeedReport
        {
            Mode = effective == SeedMode.Force ? "force" : "missing-only",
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

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await this.SeedMenusAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedRolesAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedAdminAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedModelsAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedAgentsAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedToolsAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedMcpAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedSkillsAsync(report, effective, cancellationToken).ConfigureAwait(false);
            await this.SeedApprovalRulesAsync(report, effective, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            report.CompletedAt = DateTimeOffset.UtcNow;
            report.DurationMs = stopwatch.ElapsedMilliseconds;
            await this.SaveReportAsync(report).ConfigureAwait(false);

            this._logger.Info(
                "seed",
                $"种子完成（{report.Mode}）：新增 {report.Inserted}，更新 {report.Updated}，" +
                $"跳过 {report.Skipped}，删除 {report.Deleted}，标记内置 {report.MarkedSystem}，耗时 {report.DurationMs}ms。");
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

    private async Task SeedMenusAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("menus");
        var repo = new MenuRepository(this._database);
        List<MenuEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        Dictionary<string, MenuEntity> byCode = existing.ToDictionary(item => item.Code, StringComparer.OrdinalIgnoreCase);

        foreach (MenuDefinition definition in MenuCatalog.All)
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
            HashSet<string> baseline = MenuCatalog.All.Select(item => item.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (MenuEntity row in existing.Where(item => item.IsSystem && !baseline.Contains(item.Code)))
            {
                await repo.DeleteAsync(row.Code).ConfigureAwait(false);
                category.Deleted++;
            }
        }
    }

    private async Task SeedRolesAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("roles");
        var repo = new RoleRepository(this._database);
        List<RoleEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);

        foreach (MenuCatalog.BuiltinRoleDefinition definition in MenuCatalog.BuiltinRoles)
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
                // 但 admin 是超级角色：新增的系统菜单（如日志中心）必须补齐，否则升级后管理员会失去新功能入口。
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

    private async Task SeedAdminAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("admin");
        var users = new UserRepository(this._database);
        var roles = new RoleRepository(this._database);
        UserEntity? admin = await users.FindByUsernameAsync("admin").ConfigureAwait(false);
        RoleEntity adminRole = await roles.FindByNameAsync("admin").ConfigureAwait(false)
            ?? throw new InvalidOperationException("admin 角色缺失，无法创建初始管理员。");

        if (admin is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? configured = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD");
            bool generated = string.IsNullOrWhiteSpace(configured);
            string password = generated ? PasswordHasher.Generate(16) : configured!;
            (string hash, string salt, int iterations) = PasswordHasher.Create(password);
            admin = new UserEntity
            {
                Id = Guid.NewGuid().ToString("N"),
                Username = "admin",
                DisplayName = "系统管理员",
                PasswordHash = hash,
                PasswordSalt = salt,
                PasswordIterations = iterations,
                MustChangePassword = true,
                Enabled = true,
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
            if (!admin.Enabled)
            {
                admin.Enabled = true;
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

    private async Task SeedModelsAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("models");
        var repo = new ModelConfigRepository(this._database);
        List<ModelConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ModelConfigEntity> baseline = this.BuildBaselineModels();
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

    private async Task SeedAgentsAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("agents");
        var repo = new AgentConfigRepository(this._database);
        List<AgentConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        var baseline = new List<AgentConfigEntity>();

        foreach (string id in AgentProfileResolver.GetProfileIds(this._config))
        {
            ResolvedProfile profile = AgentProfileResolver.Resolve(this._config, id);
            AgentConfigEntity entity = DatabaseConfigStore.ToEntity(
                profile,
                string.Equals(id, this._config.DefaultAgent, StringComparison.OrdinalIgnoreCase));
            entity.IsSystem = true;
            baseline.Add(entity);
        }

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

    private async Task SeedToolsAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("tools");
        var repo = new ToolConfigRepository(this._database);
        List<ToolConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ToolConfigEntity> baseline = this.BuildBaselineTools();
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

    private async Task SeedMcpAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("mcp");
        var repo = new McpServerConfigRepository(this._database);
        List<McpServerConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<McpServerConfigEntity> baseline = this._config.McpServers
            .Where(server => !string.IsNullOrWhiteSpace(server.Name))
            .GroupBy(server => server.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                McpServerConfigEntity entity = DatabaseConfigStore.ToEntity(group.First());
                entity.IsSystem = true;
                return entity;
            })
            .ToList();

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

    private async Task SeedSkillsAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("skills");
        var repo = new SkillConfigRepository(this._database);
        List<SkillConfigEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        var baseline = new List<SkillConfigEntity>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> paths = this._config.Skills.Paths
            .Concat(this._config.Skills.Sources
                .Where(source => string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase) &&
                                 source.Enabled &&
                                 !string.IsNullOrWhiteSpace(source.Path))
                .Select(source => source.Path));
        foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string name = DirectoryName(this._repoRoot, path, names);
            baseline.Add(new SkillConfigEntity
            {
                Name = name,
                Kind = "directory",
                Path = RelativePath(this._repoRoot, path),
                Description = "技能目录（系统内置）",
                Enabled = true,
                IsSystem = true,
            });
        }

        foreach (InlineSkillSettings inline in this._config.Skills.Inline)
        {
            if (string.IsNullOrWhiteSpace(inline.Name) || !names.Add(inline.Name))
            {
                continue;
            }

            baseline.Add(new SkillConfigEntity
            {
                Name = inline.Name,
                Kind = "inline",
                Description = inline.Description,
                Body = inline.Body,
                Enabled = inline.Enabled,
                IsSystem = true,
            });
        }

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

    private async Task SeedApprovalRulesAsync(SeedReport report, SeedMode mode, CancellationToken cancellationToken)
    {
        SeedCategoryResult category = report.Category("approvalRules");
        var repo = new ApprovalRuleRepository(this._database);
        List<ApprovalRuleEntity> existing = await repo.GetAllAsync().ConfigureAwait(false);
        List<ApprovalRuleEntity> baseline = this._config.Approval.Rules
            .Select(rule => new ApprovalRuleEntity
            {
                ToolPattern = string.IsNullOrWhiteSpace(rule.Tool) ? null : rule.Tool,
                Category = string.IsNullOrWhiteSpace(rule.Category) ? null : rule.Category,
                Decision = string.Equals(rule.Decision, "deny", StringComparison.OrdinalIgnoreCase) ? "deny" : "allow",
                IsSystem = true,
            })
            .GroupBy(rule => RuleKey(rule.ToolPattern, rule.Category), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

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

            if (mode == SeedMode.Force && !string.Equals(row.Decision, entity.Decision, StringComparison.OrdinalIgnoreCase))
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

        if (mode == SeedMode.Force)
        {
            HashSet<string> keys = baseline.Select(row => RuleKey(row.ToolPattern, row.Category))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (ApprovalRuleEntity row in existing.Where(item => item.IsSystem && !keys.Contains(RuleKey(item.ToolPattern, item.Category))))
            {
                await this._database.Db.Deleteable<ApprovalRuleEntity>().In(row.Id).ExecuteCommandAsync().ConfigureAwait(false);
                category.Deleted++;
            }
        }
    }

    private List<ModelConfigEntity> BuildBaselineModels()
    {
        var rows = new List<ModelConfigEntity>
        {
            DatabaseConfigStore.ToEntity("default", this._config.Model, isDefault: true),
        };

        foreach ((string name, ModelSettings settings) in this._config.Models)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ModelConfigEntity entity = DatabaseConfigStore.ToEntity(name, settings, isDefault: false);
            rows.Add(entity);
        }

        foreach (ModelConfigEntity entity in rows)
        {
            entity.IsSystem = true;
        }

        return rows;
    }

    private List<ToolConfigEntity> BuildBaselineTools()
    {
        ToolsSettings tools = this._config.Tools;
        var rows = new List<ToolConfigEntity>
        {
            new()
            {
                Name = "file",
                Kind = "module",
                Category = "file",
                Enabled = tools.EnableFileTools && tools.File.Enabled,
                Description = "文件工具：读/写/删除/搜索",
                SettingsJson = JsonSerializer.Serialize(new
                {
                    enableWrite = tools.File.EnableWrite,
                    enableDelete = tools.File.EnableDelete,
                    maxReadBytes = tools.File.MaxReadBytes,
                    maxSearchResults = tools.File.MaxSearchResults,
                }, JsonOptions),
            },
            new()
            {
                Name = "shell",
                Kind = "module",
                Category = "shell",
                Enabled = tools.EnableShellTool || tools.Shell.Enabled,
                Description = "命令工具：受黑名单与超时约束",
                SettingsJson = JsonSerializer.Serialize(new
                {
                    timeoutSeconds = tools.Shell.TimeoutSeconds,
                    maxOutputChars = tools.Shell.MaxOutputChars,
                }, JsonOptions),
            },
            new()
            {
                Name = "http",
                Kind = "module",
                Category = "http",
                Enabled = tools.EnableHttpTool && tools.Http.Enabled,
                Description = "网络抓取工具：可限制字符数与主机",
                SettingsJson = JsonSerializer.Serialize(new
                {
                    maxChars = tools.Http.MaxChars,
                    timeoutSeconds = tools.Http.TimeoutSeconds,
                }, JsonOptions),
            },
            new()
            {
                Name = "time",
                Kind = "module",
                Category = "time",
                Enabled = tools.Time.Enabled,
                Description = "时间工具：返回指定时区的当前时间",
                SettingsJson = JsonSerializer.Serialize(new { defaultTimezone = tools.Time.DefaultTimezone }, JsonOptions),
            },
            new()
            {
                Name = "todo",
                Kind = "module",
                Category = "todo",
                Enabled = tools.EnableTodo,
                Description = "待办上下文提供器（计划跟踪）",
                SettingsJson = "{}",
            },
        };

        rows.AddRange(CoreTools.Select(tool => new ToolConfigEntity
        {
            Name = tool.Name,
            Kind = "tool",
            Category = tool.Category,
            Enabled = true,
            Description = tool.Description,
            SettingsJson = "{}",
        }));

        foreach (ToolConfigEntity row in rows)
        {
            row.IsSystem = true;
        }

        return rows;
    }

    /// <summary>按自然键同步：缺失即插入；force 更新系统行；系统行不在基线时删除；用户行永不触碰。</summary>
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
        CancellationToken cancellationToken)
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

        if (mode == SeedMode.Force)
        {
            foreach (T row in existing.Where(item => TryGetSystemFlag(item) && !baselineKeys.Contains(keyOfExisting(item))))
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
        UpdatedAt = DateTime.UtcNow,
    };

    private async Task SaveReportAsync(SeedReport report)
    {
        try
        {
            this._database.SetMeta("seed.lastReport", JsonSerializer.Serialize(report, JsonOptions));
            foreach (string marker in new[] { "seed.agents", "seed.models", "seed.tools", "seed.mcp", "seed.skills", "seed.approvalRules" })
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

    private static string DirectoryName(string repoRoot, string path, HashSet<string> used)
    {
        string name = RelativePath(repoRoot, path);
        if (name.StartsWith("..", StringComparison.Ordinal))
        {
            name = Path.GetFileName(path);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "skills";
        }

        string candidate = name;
        int suffix = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{name}-{suffix++}";
        }

        return candidate;
    }

    private static string RelativePath(string repoRoot, string path)
    {
        string relative = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }
}
