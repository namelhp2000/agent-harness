using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Data;
using AgentHarness.Hosting.Configuration;
using AgentHarness.Hosting.Security;
using AgentHarness.Hosting.Seed;

namespace AgentHarness.Hosting;

/// <summary>
/// 数据库与 appsettings 的桥接：以数据库为准覆盖 appsettings 的同名配置，
/// 形成“appsettings 提供默认值、数据库可编辑”的优先级。
/// 基线数据只由 <see cref="SeedService"/> 的代码种子写入，这里不再做任何首次播种。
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
        await ApplyModelsAsync(database, config, repoRoot).ConfigureAwait(false);
        await ApplyToolsAsync(database, config).ConfigureAwait(false);
        // 沙箱覆盖放在工具配置之后：数据库里没有覆盖时保留 appsettings 的 tools.sandbox。
        await SandboxConfigStore.ApplyAsync(database, config, repoRoot).ConfigureAwait(false);
        await ApplyMcpAsync(database, config, repoRoot).ConfigureAwait(false);
        await ApplySkillsAsync(database, config, repoRoot).ConfigureAwait(false);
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

    private static async Task ApplyModelsAsync(HarnessDatabase database, HarnessConfig config, string repoRoot)
    {
        SecretProtector? protector = null;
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

            models[row.Name] = ToModelSettings(row, protector ??= SecretProtector.Create(repoRoot));
        }

        config.Models = models;

        ModelConfigEntity? defaultRow = enabled.FirstOrDefault(row => row.IsDefault)
                                       ?? enabled.FirstOrDefault(row => row.Name.Equals("default", StringComparison.OrdinalIgnoreCase));
        if (defaultRow is not null)
        {
            config.Model = ToModelSettings(defaultRow, protector ?? SecretProtector.Create(repoRoot));
        }
    }

    private static ModelSettings ToModelSettings(ModelConfigEntity row, SecretProtector protector) => new()
    {
        Provider = row.Provider,
        Model = row.Model,
        BaseUrl = row.BaseUrl ?? string.Empty,
        ApiVersion = row.ApiVersion ?? string.Empty,
        TimeoutSeconds = row.TimeoutSeconds,
        MaxRetries = row.MaxRetries,
        ApiKeyEnv = row.ApiKeyEnv,
        ApiKey = UnprotectKey(row, protector),
        ExtraHeaders = Deserialize(row.ExtraHeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
        Description = row.Description,
        SupportsVision = row.SupportsVision,
    };

    /// <summary>
    /// 解密档案内的 API Key；密文损坏或密钥文件不匹配时返回 null（回落到环境变量），
    /// 避免单个档案的密钥问题阻断整站启动。
    /// </summary>
    private static string? UnprotectKey(ModelConfigEntity row, SecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(row.ApiKeyCipher))
        {
            return null;
        }

        try
        {
            string value = protector.Unprotect(row.ApiKeyCipher).Trim();
            return value.Length == 0 ? null : value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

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
            // 技能工具由运行时按技能可见性注入（系统工具），历史行不再参与启停。
            if (string.Equals(row.Category, "skill", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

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

    private static async Task ApplyMcpAsync(HarnessDatabase database, HarnessConfig config, string repoRoot)
    {
        List<McpServerConfigEntity> rows = await new McpServerConfigRepository(database).GetAllAsync().ConfigureAwait(false);
        bool seeded = await database.HasMarkerAsync("seed.mcp").ConfigureAwait(false);
        if (rows.Count == 0 && !seeded)
        {
            return;
        }

        // 种子里的示例服务器用仓库相对路径保存；运行期解析为绝对路径（含 Debug/Release 兜底）。
        SecretProtector? protector = null;
        config.McpServers = rows.Select(row =>
        {
            McpServerConfig server = ToServer(row, protector ??= SecretProtector.Create(repoRoot));
            server.Args = server.Args
                .Select(argument => ConfigLoader.ResolveMcpArgument(repoRoot, argument))
                .ToList();
            if (!string.IsNullOrWhiteSpace(server.Cwd))
            {
                string cwd = ConfigLoader.ExpandMcpPath(repoRoot, server.Cwd);
                server.Cwd = Path.IsPathRooted(cwd)
                    ? Path.GetFullPath(cwd)
                    : Path.GetFullPath(Path.Combine(repoRoot, cwd));
            }

            return server;
        }).ToList();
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

        // 数据库只管理目录、内联与 MCP 接入；类技能等来源仍以 appsettings 为准，不能被覆盖清空。
        List<SkillSourceSettings> customSources = config.Skills.Sources
            .Where(source => !string.Equals(source.Type, "directory", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // DB 中的 MCP 接入覆盖同名配置文件来源（含停用状态），保证页签上的启用开关真正生效。
        foreach (SkillConfigEntity row in rows.Where(row =>
                     string.Equals(row.Kind, "mcp", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(row.Path)))
        {
            string server = row.Path!.Trim();
            SkillSourceSettings? inherited = customSources.FirstOrDefault(source =>
                string.Equals(source.Type, "mcp", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(SourceServer(source), server, StringComparison.OrdinalIgnoreCase));

            // 继承配置文件中的 listTool/loadTool 等自定义参数，避免仅因“接手启停”丢配置。
            var options = inherited is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(inherited.Options, StringComparer.OrdinalIgnoreCase);
            options["server"] = server;

            customSources.RemoveAll(source =>
                string.Equals(source.Type, "mcp", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(SourceServer(source), server, StringComparison.OrdinalIgnoreCase));
            customSources.Add(new SkillSourceSettings
            {
                Type = "mcp",
                Path = string.Empty,
                Enabled = row.Enabled,
                Options = options,
            });
        }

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

    /// <summary>MCP 来源引用的服务器名：优先 options.server，兼容直接写 path。</summary>
    private static string SourceServer(SkillSourceSettings source)
        => source.Options.TryGetValue("server", out string? server) && !string.IsNullOrWhiteSpace(server)
            ? server.Trim()
            : source.Path.Trim();

    private static McpServerConfig ToServer(McpServerConfigEntity row, SecretProtector protector) => new()
    {
        Name = row.Name,
        Transport = row.Transport,
        Command = row.Command ?? "dotnet",
        Args = Deserialize(row.ArgsJson, new List<string>()),
        Env = McpSecretProtector.Unprotect(
            Deserialize(row.EnvJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
            protector),
        Cwd = row.Cwd ?? string.Empty,
        Description = row.Description,
        Url = row.Url ?? string.Empty,
        Headers = McpSecretProtector.Unprotect(
            Deserialize(row.HeadersJson, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
            protector),
        Enabled = row.Enabled,
        RequireApproval = row.RequireApproval,
        Required = row.Required,
        TimeoutSeconds = row.TimeoutSeconds,
        ReconnectEnabled = row.ReconnectEnabled,
        MaxReconnectAttempts = row.MaxReconnectAttempts,
        ReconnectBaseDelayMs = row.ReconnectBaseDelayMs,
        ReconnectMaxDelayMs = row.ReconnectMaxDelayMs,
        MaxOutputChars = row.MaxOutputChars,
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
