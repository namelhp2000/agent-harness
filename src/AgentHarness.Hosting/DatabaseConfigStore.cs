using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Hosting;

/// <summary>
/// 数据库与 appsettings 的桥接：
/// 1) 首次启动把 appsettings 中的智能体/工具/MCP/技能/审批规则写入数据库（seed，只做一次）；
/// 2) 之后以数据库为准覆盖 appsettings 的同名配置，形成“appsettings 提供默认值、数据库可编辑”的优先级。
/// 所有路径类字段在数据库中保存为相对仓库根的路径，读取时再解析为绝对路径。
/// </summary>
public static class DatabaseConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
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
        ("run_skill_script", "skill", "运行技能脚本"),
        ("get_agent_mode", "system", "读取计划/执行模式"),
        ("set_agent_mode", "system", "切换计划/执行模式"),
    ];

    /// <summary>执行种子（默认按 seed.mode）；返回可查询的新增/更新/跳过/删除统计。</summary>
    public static Task<SeedReport> SeedAsync(
        HarnessDatabase database,
        HarnessConfig config,
        string repoRoot,
        SeedMode? mode = null,
        IHarnessLogger? logger = null,
        CancellationToken cancellationToken = default)
        => SeedService.RunAsync(database, config, repoRoot, mode, logger, cancellationToken);

    public static async Task ApplyAsync(HarnessDatabase database, HarnessConfig config, string repoRoot)
    {
        await ApplyAgentsAsync(database, config).ConfigureAwait(false);
        await ApplyModelsAsync(database, config).ConfigureAwait(false);
        await ApplyToolsAsync(database, config).ConfigureAwait(false);
        await ApplyMcpAsync(database, config).ConfigureAwait(false);
        await ApplySkillsAsync(database, config, repoRoot).ConfigureAwait(false);
    }

    private static async Task SeedAgentsAsync(HarnessDatabase database, HarnessConfig config)
    {
        if (await database.HasMarkerAsync("seed.agents").ConfigureAwait(false))
        {
            return;
        }

        var rows = new List<AgentConfigEntity>();
        foreach (string id in AgentProfileResolver.GetProfileIds(config))
        {
            ResolvedProfile profile = AgentProfileResolver.Resolve(config, id);
            rows.Add(ToEntity(profile, string.Equals(id, config.DefaultAgent, StringComparison.OrdinalIgnoreCase)));
        }

        await new AgentConfigRepository(database).ReplaceAllAsync(rows).ConfigureAwait(false);
        await database.SetMarkerAsync("seed.agents").ConfigureAwait(false);
    }

    private static async Task SeedModelsAsync(HarnessDatabase database, HarnessConfig config)
    {
        if (await database.HasMarkerAsync("seed.models").ConfigureAwait(false))
        {
            return;
        }

        var rows = new List<ModelConfigEntity>
        {
            ToEntity("default", config.Model, isDefault: true),
        };

        foreach ((string name, ModelSettings settings) in config.Models)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rows.Add(ToEntity(name, settings, isDefault: false));
        }

        await new ModelConfigRepository(database).ReplaceAllAsync(rows).ConfigureAwait(false);
        await database.SetMarkerAsync("seed.models").ConfigureAwait(false);
    }

    private static async Task SeedToolsAsync(HarnessDatabase database, HarnessConfig config)
    {
        if (await database.HasMarkerAsync("seed.tools").ConfigureAwait(false))
        {
            return;
        }

        ToolsSettings tools = config.Tools;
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

        await new ToolConfigRepository(database).ReplaceAllAsync(rows).ConfigureAwait(false);
        await database.SetMarkerAsync("seed.tools").ConfigureAwait(false);
    }

    private static async Task SeedMcpAsync(HarnessDatabase database, HarnessConfig config)
    {
        if (await database.HasMarkerAsync("seed.mcp").ConfigureAwait(false))
        {
            return;
        }

        var rows = config.McpServers
            .Where(server => !string.IsNullOrWhiteSpace(server.Name))
            .GroupBy(server => server.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => ToEntity(group.First()))
            .ToList();

        await new McpServerConfigRepository(database).ReplaceAllAsync(rows).ConfigureAwait(false);
        await database.SetMarkerAsync("seed.mcp").ConfigureAwait(false);
    }

    private static async Task SeedSkillsAsync(HarnessDatabase database, HarnessConfig config, string repoRoot)
    {
        if (await database.HasMarkerAsync("seed.skills").ConfigureAwait(false))
        {
            return;
        }

        var rows = new List<SkillConfigEntity>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in config.Skills.Paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string name = DirectoryName(repoRoot, path, names);
            rows.Add(new SkillConfigEntity
            {
                Name = name,
                Kind = "directory",
                Path = RelativePath(repoRoot, path),
                Description = "技能目录",
                Enabled = true,
            });
        }

        foreach (InlineSkillSettings inline in config.Skills.Inline)
        {
            if (string.IsNullOrWhiteSpace(inline.Name) || !names.Add(inline.Name))
            {
                continue;
            }

            rows.Add(new SkillConfigEntity
            {
                Name = inline.Name,
                Kind = "inline",
                Description = inline.Description,
                Body = inline.Body,
                Enabled = inline.Enabled,
            });
        }

        await new SkillConfigRepository(database).ReplaceAllAsync(rows).ConfigureAwait(false);
        await database.SetMarkerAsync("seed.skills").ConfigureAwait(false);
    }

    private static async Task SeedApprovalRulesAsync(HarnessDatabase database, HarnessConfig config)
    {
        if (await database.HasMarkerAsync("seed.approvalRules").ConfigureAwait(false))
        {
            return;
        }

        List<AgentHarness.Abstractions.Tools.ApprovalRule> rules = config.Approval.Rules
            .Select(rule => new AgentHarness.Abstractions.Tools.ApprovalRule(
                string.IsNullOrWhiteSpace(rule.Tool) ? null : rule.Tool,
                string.IsNullOrWhiteSpace(rule.Category) ? null : rule.Category,
                !string.Equals(rule.Decision, "deny", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        await new ApprovalRuleRepository(database).ReplaceAllAsync(rules).ConfigureAwait(false);
        await database.SetMarkerAsync("seed.approvalRules").ConfigureAwait(false);
    }

    private static async Task ApplyAgentsAsync(HarnessDatabase database, HarnessConfig config)
    {
        List<AgentConfigEntity> rows = await new AgentConfigRepository(database).GetAllAsync().ConfigureAwait(false);
        bool seeded = await database.HasMarkerAsync("seed.agents").ConfigureAwait(false);
        if (rows.Count == 0)
        {
            if (!seeded)
            {
                return;
            }

            config.Agents.Clear();
            return;
        }

        var enabled = rows.Where(row => row.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return;
        }

        var agents = new Dictionary<string, AgentProfileSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentConfigEntity row in enabled)
        {
            agents[row.Id] = new AgentProfileSettings
            {
                Name = row.Name,
                Description = row.Description,
                Model = row.Model,
                Instructions = row.Instructions,
                Mode = row.Mode,
                MaxIterations = row.MaxIterations,
                MaxToolCalls = row.MaxToolCalls,
                MaxToolResultChars = row.MaxToolResultChars,
                ToolTimeoutSeconds = row.ToolTimeoutSeconds,
                Temperature = row.Temperature,
                MaxOutputTokens = row.MaxOutputTokens,
                CompactionTokenBudget = row.CompactionTokenBudget,
                EnableAgentMode = row.EnableAgentMode,
                EnableTodo = row.EnableTodo,
                EnableMemory = row.EnableMemory,
                EnableSkills = row.EnableSkills,
                EnableCompaction = row.EnableCompaction,
                Tools = Deserialize(row.ToolsJson, new ToolSelectionSettings()),
                Skills = Deserialize(row.SkillsJson, new SkillSelectionSettings()),
                McpServers = Deserialize(row.McpServersJson, new List<string>()),
            };
        }

        config.Agents = agents;
        AgentConfigEntity? defaultRow = rows.FirstOrDefault(row => row.IsDefault && row.Enabled);
        if (defaultRow is not null)
        {
            config.DefaultAgent = defaultRow.Id;
        }
    }

    private static async Task ApplyModelsAsync(HarnessDatabase database, HarnessConfig config)
    {
        List<ModelConfigEntity> rows = await new ModelConfigRepository(database).GetAllAsync().ConfigureAwait(false);
        bool seeded = await database.HasMarkerAsync("seed.models").ConfigureAwait(false);
        if (rows.Count == 0)
        {
            if (seeded)
            {
                // 所有模型档案都被删除：清空扩展档案，保留 appsettings 根模型作为兜底。
                config.Models.Clear();
            }

            return;
        }

        List<ModelConfigEntity> enabled = rows.Where(row => row.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return;
        }

        var models = new Dictionary<string, ModelSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (ModelConfigEntity row in enabled)
        {
            if (row.Name.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            models[row.Name] = ToModelSettings(row);
        }

        config.Models = models;

        ModelConfigEntity? defaultRow = enabled.FirstOrDefault(row => row.IsDefault)
                                       ?? enabled.FirstOrDefault(row => row.Name.Equals("default", StringComparison.OrdinalIgnoreCase));
        if (defaultRow is not null)
        {
            config.Model = ToModelSettings(defaultRow);
        }
    }

    internal static ModelConfigEntity ToEntity(string name, ModelSettings settings, bool isDefault) => new()
    {
        Name = name,
        Provider = settings.Provider,
        Model = settings.Model,
        BaseUrl = settings.BaseUrl,
        ApiVersion = settings.ApiVersion,
        TimeoutSeconds = settings.TimeoutSeconds,
        MaxRetries = settings.MaxRetries,
        ApiKeyEnv = settings.ApiKeyEnv,
        ExtraHeadersJson = settings.ExtraHeaders.Count == 0
            ? null
            : JsonSerializer.Serialize(settings.ExtraHeaders, JsonOptions),
        Description = settings.Description,
        Enabled = true,
        IsDefault = isDefault,
        UpdatedAt = DateTime.UtcNow,
    };

    private static ModelSettings ToModelSettings(ModelConfigEntity row) => new()
    {
        Provider = row.Provider,
        Model = row.Model,
        BaseUrl = row.BaseUrl ?? string.Empty,
        ApiVersion = row.ApiVersion ?? string.Empty,
        TimeoutSeconds = row.TimeoutSeconds,
        MaxRetries = row.MaxRetries,
        ApiKeyEnv = row.ApiKeyEnv,
        ExtraHeaders = Deserialize(row.ExtraHeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Description = row.Description,
    };

    private static async Task ApplyToolsAsync(HarnessDatabase database, HarnessConfig config)
    {
        List<ToolConfigEntity> rows = await new ToolConfigRepository(database).GetAllAsync().ConfigureAwait(false);
        bool seeded = await database.HasMarkerAsync("seed.tools").ConfigureAwait(false);
        if (rows.Count == 0 && !seeded)
        {
            return;
        }

        config.ToolExcludes.Clear();
        foreach (ToolConfigEntity row in rows)
        {
            if (string.Equals(row.Kind, "module", StringComparison.OrdinalIgnoreCase))
            {
                ApplyToolModule(config.Tools, row);
            }
            else if (!row.Enabled)
            {
                config.ToolExcludes.Add(row.Name);
            }
        }
    }

    private static void ApplyToolModule(ToolsSettings tools, ToolConfigEntity row)
    {
        JsonElement settings;
        try
        {
            using JsonDocument document = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.SettingsJson) ? "{}" : row.SettingsJson);
            settings = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            settings = JsonDocument.Parse("{}").RootElement.Clone();
        }

        switch (row.Name.ToLowerInvariant())
        {
            case "file":
                tools.EnableFileTools = row.Enabled;
                tools.File.Enabled = row.Enabled;
                tools.File.EnableWrite = GetBool(settings, "enableWrite", tools.File.EnableWrite);
                tools.File.EnableDelete = GetBool(settings, "enableDelete", tools.File.EnableDelete);
                tools.File.MaxReadBytes = GetLong(settings, "maxReadBytes", tools.File.MaxReadBytes);
                tools.File.MaxSearchResults = GetInt(settings, "maxSearchResults", tools.File.MaxSearchResults);
                break;

            case "shell":
                tools.EnableShellTool = row.Enabled;
                tools.Shell.Enabled = row.Enabled;
                tools.Shell.TimeoutSeconds = GetInt(settings, "timeoutSeconds", tools.Shell.TimeoutSeconds);
                tools.Shell.MaxOutputChars = GetInt(settings, "maxOutputChars", tools.Shell.MaxOutputChars);
                break;

            case "http":
                tools.EnableHttpTool = row.Enabled;
                tools.Http.Enabled = row.Enabled;
                tools.Http.MaxChars = GetInt(settings, "maxChars", tools.Http.MaxChars);
                tools.Http.TimeoutSeconds = GetInt(settings, "timeoutSeconds", tools.Http.TimeoutSeconds);
                break;

            case "time":
                tools.Time.Enabled = row.Enabled;
                tools.Time.DefaultTimezone = GetString(settings, "defaultTimezone") ?? tools.Time.DefaultTimezone;
                break;

            case "todo":
                tools.EnableTodo = row.Enabled;
                break;
        }
    }

    private static async Task ApplyMcpAsync(HarnessDatabase database, HarnessConfig config)
    {
        List<McpServerConfigEntity> rows = await new McpServerConfigRepository(database).GetAllAsync().ConfigureAwait(false);
        bool seeded = await database.HasMarkerAsync("seed.mcp").ConfigureAwait(false);
        if (rows.Count == 0 && !seeded)
        {
            return;
        }

        config.McpServers = rows.Select(ToServer).ToList();
    }

    private static async Task ApplySkillsAsync(HarnessDatabase database, HarnessConfig config, string repoRoot)
    {
        List<SkillConfigEntity> rows = await new SkillConfigRepository(database).GetAllAsync().ConfigureAwait(false);
        bool seeded = await database.HasMarkerAsync("seed.skills").ConfigureAwait(false);
        if (rows.Count == 0 && !seeded)
        {
            return;
        }

        List<SkillConfigEntity> directories = rows
            .Where(row => string.Equals(row.Kind, "directory", StringComparison.OrdinalIgnoreCase) && row.Enabled)
            .ToList();

        var paths = directories
            .Where(row => !string.IsNullOrWhiteSpace(row.Path))
            .Select(row => Absolute(repoRoot, row.Path!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        config.Skills.Paths = paths;

        // 数据库只管理目录与内联技能；MCP / 类技能等来源仍以 appsettings 为准，不能被覆盖清空。
        List<SkillSourceSettings> customSources = config.Skills.Sources
            .Where(source => !string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase))
            .ToList();
        config.Skills.Sources = paths
            .Select(path => new SkillSourceSettings { Type = "directory", Path = path, Enabled = true })
            .Concat(customSources)
            .ToList();
        config.Skills.Inline = rows
            .Where(row => string.Equals(row.Kind, "inline", StringComparison.OrdinalIgnoreCase) && row.Enabled)
            .Select(row => new InlineSkillSettings
            {
                Name = row.Name,
                Description = row.Description ?? string.Empty,
                Body = row.Body ?? string.Empty,
                Enabled = true,
            })
            .ToList();
    }

    internal static AgentConfigEntity ToEntity(ResolvedProfile profile, bool isDefault) => new()
    {
        Id = profile.Id,
        Name = profile.Name,
        Description = profile.Description,
        Model = profile.Agent.Model,
        Instructions = profile.Agent.Instructions,
        Mode = profile.Agent.Mode,
        MaxIterations = profile.Agent.MaxIterations,
        MaxToolCalls = profile.Agent.MaxToolCalls,
        MaxToolResultChars = profile.Agent.MaxToolResultChars,
        ToolTimeoutSeconds = profile.Agent.ToolTimeoutSeconds,
        Temperature = profile.Agent.Temperature,
        MaxOutputTokens = profile.Agent.MaxOutputTokens,
        CompactionTokenBudget = profile.Agent.CompactionTokenBudget,
        EnableAgentMode = profile.Agent.EnableAgentMode,
        EnableTodo = profile.Agent.EnableTodo,
        EnableMemory = profile.Agent.EnableMemory,
        EnableSkills = profile.Agent.EnableSkills,
        EnableCompaction = profile.Agent.EnableCompaction,
        ToolsJson = JsonSerializer.Serialize(profile.Agent.Tools, JsonOptions),
        SkillsJson = JsonSerializer.Serialize(profile.Agent.Skills, JsonOptions),
        McpServersJson = JsonSerializer.Serialize(profile.Agent.McpServers, JsonOptions),
        Enabled = true,
        IsDefault = isDefault,
        UpdatedAt = DateTime.UtcNow,
    };

    internal static McpServerConfigEntity ToEntity(McpServerConfig server) => new()
    {
        Name = server.Name,
        Transport = server.Transport,
        Command = server.Command,
        ArgsJson = JsonSerializer.Serialize(server.Args, JsonOptions),
        EnvJson = JsonSerializer.Serialize(server.Env, JsonOptions),
        Url = server.Url,
        HeadersJson = JsonSerializer.Serialize(server.Headers, JsonOptions),
        Enabled = server.Enabled,
        RequireApproval = server.RequireApproval,
        Required = server.Required,
        TimeoutSeconds = server.TimeoutSeconds,
        ToolAllowJson = JsonSerializer.Serialize(server.ToolAllow, JsonOptions),
        ToolDenyJson = JsonSerializer.Serialize(server.ToolDeny, JsonOptions),
        ExposeResourcesAsTools = server.ExposeResourcesAsTools,
        ExposePromptsAsTools = server.ExposePromptsAsTools,
        UpdatedAt = DateTime.UtcNow,
    };

    private static McpServerConfig ToServer(McpServerConfigEntity row) => new()
    {
        Name = row.Name,
        Transport = row.Transport,
        Command = row.Command ?? "dotnet",
        Args = Deserialize(row.ArgsJson, new List<string>()),
        Env = Deserialize(row.EnvJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Url = row.Url ?? string.Empty,
        Headers = Deserialize(row.HeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Enabled = row.Enabled,
        RequireApproval = row.RequireApproval,
        Required = row.Required,
        TimeoutSeconds = row.TimeoutSeconds,
        ToolAllow = Deserialize(row.ToolAllowJson, new List<string>()),
        ToolDeny = Deserialize(row.ToolDenyJson, new List<string>()),
        ExposeResourcesAsTools = row.ExposeResourcesAsTools,
        ExposePromptsAsTools = row.ExposePromptsAsTools,
    };

    internal static T Deserialize<T>(string? json, T fallback)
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

    private static bool GetBool(JsonElement element, string name, bool fallback)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out JsonElement value) &&
           value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private static int GetInt(JsonElement element, string name, int fallback)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out JsonElement value) &&
           value.TryGetInt32(out int parsed)
            ? parsed
            : fallback;

    private static long GetLong(JsonElement element, string name, long fallback)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out JsonElement value) &&
           value.TryGetInt64(out long parsed)
            ? parsed
            : fallback;

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(name, out JsonElement value) &&
           value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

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

    private static string Absolute(string repoRoot, string path)
        => Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(repoRoot, path));
}
