using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Hosting.Seed;

/// <summary>种子校验失败（JSON 文件或代码种子类）：消息中包含文件/类与条目定位，启动时直接阻断。</summary>
public sealed class SeedValidationException : Exception
{
    public SeedValidationException(IReadOnlyList<string> errors)
        : base("种子校验失败：" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(item => "  - " + item)))
    {
        this.Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>种子 profile：决定加载到哪一层。</summary>
public static class SeedProfiles
{
    public const string Minimal = "minimal";
    public const string Standard = "standard";
    public const string Demo = "demo";

    public static int Rank(string? profile) => (profile ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Minimal => 1,
        Standard => 2,
        Demo => 3,
        _ => 2,
    };

    public static bool IsValid(string? profile)
        => profile is not null && (profile.Trim().ToLowerInvariant() is Minimal or Standard or Demo);
}

/// <summary>一层种子数据及其来源文件；层之间通过 dependsOn 声明依赖。</summary>
public sealed class SeedLayer
{
    public required string Name { get; init; }

    public required string Profile { get; init; }

    public int Order { get; init; }

    public List<string> DependsOn { get; init; } = [];

    public List<string> Files { get; init; } = [];

    public List<MenuDefinition> Menus { get; } = [];

    public List<SeedRoleDefinition> Roles { get; } = [];

    public SeedAdminDefinition? Admin { get; set; }

    public List<SeedModelDefinition> Models { get; } = [];

    public List<SeedAgentDefinition> Agents { get; } = [];

    public List<SeedToolDefinition> Tools { get; } = [];

    public List<SeedMcpDefinition> McpServers { get; } = [];

    public List<SeedSkillDefinition> Skills { get; } = [];

    public List<SeedApprovalRuleDefinition> Rules { get; } = [];

    public SeedDemoData Demo { get; } = new();
}

public sealed class SeedDemoData
{
    public List<SeedModelDefinition> Models { get; } = [];
    public List<SeedAgentDefinition> Agents { get; } = [];
    public List<SeedSkillDefinition> Skills { get; } = [];
    public List<SeedApprovalRuleDefinition> Rules { get; } = [];
}

/// <summary>
/// 声明式种子目录：读取 seed/manifest.json 与分层文件，校验字段、引用与版本后返回内存模型。
/// 加载顺序：manifest.order + dependsOn；profile 只决定选择哪些层，不改变层内顺序。
/// </summary>
public sealed class SeedCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly Regex IdPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
    private static readonly HashSet<string> Components = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat", "config", "users", "menus", "roles", "maintenance", "logs", "profile",
    };

    private SeedCatalog(string profile)
    {
        this.Profile = profile;
    }

    public string Profile { get; }

    public List<SeedLayer> Layers { get; } = [];

    public List<MenuDefinition> Menus { get; } = [];

    public List<SeedRoleDefinition> Roles { get; } = [];

    public SeedAdminDefinition? Admin { get; set; }

    public List<SeedModelDefinition> Models { get; } = [];

    public List<SeedAgentDefinition> Agents { get; } = [];

    public List<SeedToolDefinition> Tools { get; } = [];

    public List<SeedMcpDefinition> McpServers { get; } = [];

    public List<SeedSkillDefinition> Skills { get; } = [];

    public List<SeedApprovalRuleDefinition> Rules { get; } = [];

    public SeedDemoData Demo { get; } = new();

    public static SeedCatalog Load(string repoRoot, string? profile)
    {
        string normalized = (profile ?? SeedProfiles.Standard).Trim().ToLowerInvariant();
        if (!SeedProfiles.IsValid(normalized))
        {
            throw new SeedValidationException([$"seed.profile 非法：'{profile}'（可选 minimal / standard / demo）。"]);
        }

        var catalog = new SeedCatalog(normalized);
        var errors = new List<string>();
        string seedRoot = Path.Combine(repoRoot, "seed");
        string manifestPath = Path.Combine(seedRoot, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new SeedValidationException(["seed/manifest.json 不存在。"]);
        }

        SeedManifest manifest = ReadJson<SeedManifest>(manifestPath, "seed/manifest.json", errors)
            ?? new SeedManifest();
        ValidateManifest(manifest, errors);
        if (errors.Count > 0)
        {
            throw new SeedValidationException(errors);
        }

        int profileRank = SeedProfiles.Rank(normalized);
        Dictionary<string, SeedLayerDefinition> byName = manifest.Layers.ToDictionary(
            layer => layer.Name,
            StringComparer.OrdinalIgnoreCase);
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SeedLayerDefinition layer in manifest.Layers.Where(item =>
                     SeedProfiles.Rank(item.Profile) <= profileRank))
        {
            SelectWithDependencies(layer.Name, byName, selected);
        }

        foreach (SeedLayerDefinition definition in manifest.Layers
                     .Where(item => selected.Contains(item.Name))
                     .OrderBy(item => item.Order))
        {
            var layer = new SeedLayer
            {
                Name = definition.Name,
                Profile = definition.Profile,
                Order = definition.Order,
                DependsOn = definition.DependsOn,
                Files = definition.Files,
            };
            foreach (string relative in definition.Files)
            {
                string path = Path.Combine(seedRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                string display = "seed/" + relative.Replace('\\', '/');
                if (!File.Exists(path))
                {
                    errors.Add($"{display}: 文件不存在");
                    continue;
                }

                LoadLayerFile(layer, path, display, errors);
            }

            catalog.Layers.Add(layer);
            catalog.Menus.AddRange(layer.Menus);
            catalog.Roles.AddRange(layer.Roles);
            catalog.Models.AddRange(layer.Models);
            catalog.Agents.AddRange(layer.Agents);
            catalog.Tools.AddRange(layer.Tools);
            catalog.McpServers.AddRange(layer.McpServers);
            catalog.Skills.AddRange(layer.Skills);
            catalog.Rules.AddRange(layer.Rules);
            catalog.Demo.Models.AddRange(layer.Demo.Models);
            catalog.Demo.Agents.AddRange(layer.Demo.Agents);
            catalog.Demo.Skills.AddRange(layer.Demo.Skills);
            catalog.Demo.Rules.AddRange(layer.Demo.Rules);
            if (layer.Admin is not null)
            {
                if (catalog.Admin is not null)
                {
                    errors.Add($"seed/{layer.Name}: 只能有一个 admin 定义");
                }

                catalog.Admin = layer.Admin;
            }
        }

        ValidateCatalog(catalog, repoRoot, errors);
        if (errors.Count > 0)
        {
            throw new SeedValidationException(errors);
        }

        return catalog;
    }

    private static void SelectWithDependencies(
        string name,
        IReadOnlyDictionary<string, SeedLayerDefinition> byName,
        HashSet<string> selected)
    {
        if (!selected.Add(name))
        {
            return;
        }

        foreach (string dependency in byName[name].DependsOn)
        {
            SelectWithDependencies(dependency, byName, selected);
        }
    }

    private static void ValidateManifest(SeedManifest manifest, List<string> errors)
    {
        if (manifest.Version != 1)
        {
            errors.Add($"seed/manifest.json: 不支持的版本 {manifest.Version}（当前支持 1）");
        }

        if (manifest.Layers.Count == 0)
        {
            errors.Add("seed/manifest.json: layers 不能为空");
            return;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orders = new HashSet<int>();
        foreach ((SeedLayerDefinition layer, int index) in manifest.Layers.Select((item, i) => (item, i)))
        {
            string prefix = $"seed/manifest.json: layers[{index}]";
            if (string.IsNullOrWhiteSpace(layer.Name) || !IdPattern.IsMatch(layer.Name))
            {
                errors.Add($"{prefix}.name 非法：'{layer.Name}'");
            }
            else if (!names.Add(layer.Name))
            {
                errors.Add($"{prefix}.name 重复：'{layer.Name}'");
            }

            if (!SeedProfiles.IsValid(layer.Profile))
            {
                errors.Add($"{prefix}.profile 非法：'{layer.Profile}'");
            }

            if (!orders.Add(layer.Order))
            {
                errors.Add($"{prefix}.order 重复：{layer.Order}");
            }

            if (layer.Files.Count == 0)
            {
                errors.Add($"{prefix}.files 不能为空");
            }

            foreach (string file in layer.Files)
            {
                if (file.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(file))
                {
                    errors.Add($"{prefix}.files 不允许越界路径：'{file}'");
                }
            }
        }

        foreach ((SeedLayerDefinition layer, int index) in manifest.Layers.Select((item, i) => (item, i)))
        {
            foreach (string dependency in layer.DependsOn)
            {
                if (!names.Contains(dependency))
                {
                    errors.Add($"seed/manifest.json: layers[{index}].dependsOn 引用了不存在的层 '{dependency}'");
                }
                else if (string.Equals(dependency, layer.Name, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"seed/manifest.json: layers[{index}] 不能依赖自身");
                }
            }
        }

        foreach (SeedLayerDefinition layer in manifest.Layers)
        {
            foreach (string dependency in layer.DependsOn)
            {
                SeedLayerDefinition? target = manifest.Layers.FirstOrDefault(item =>
                    string.Equals(item.Name, dependency, StringComparison.OrdinalIgnoreCase));
                if (target is not null && target.Order >= layer.Order)
                {
                    errors.Add($"seed/manifest.json: 层 '{layer.Name}' 的依赖 '{dependency}' 必须先加载（order 应更小）");
                }
            }
        }
    }

    private static void LoadLayerFile(SeedLayer layer, string path, string display, List<string> errors)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{display}: 读取失败：{ex.Message}");
            return;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException ex)
        {
            errors.Add($"{display}: JSON 解析失败：{ex.Message}");
            return;
        }

        if (node is not JsonObject root)
        {
            errors.Add($"{display}: 根节点必须是对象");
            return;
        }

        int version = root["version"]?.GetValue<int>() ?? 0;
        if (version != 1)
        {
            errors.Add($"{display}: 不支持的 version={version}（当前支持 1）");
        }

        if (root.ContainsKey("menus"))
        {
            SeedMenuFile? file = Deserialize<SeedMenuFile>(root, display, errors);
            if (file is not null)
            {
                layer.Menus.AddRange(file.Menus);
                ValidateMenus(file.Menus, display, errors);
            }
        }

        if (root.ContainsKey("roles"))
        {
            SeedRoleFile? file = Deserialize<SeedRoleFile>(root, display, errors);
            if (file is not null)
            {
                layer.Roles.AddRange(file.Roles);
                ValidateRoles(file.Roles, display, errors);
            }
        }

        if (root.ContainsKey("admin"))
        {
            SeedAdminFile? file = Deserialize<SeedAdminFile>(root, display, errors);
            if (file?.Admin is not null)
            {
                layer.Admin = file.Admin;
                ValidateAdmin(file.Admin, display, errors);
            }
        }

        bool isDemo = string.Equals(layer.Name, "demo", StringComparison.OrdinalIgnoreCase);
        if (root.ContainsKey("models"))
        {
            SeedModelFile? file = Deserialize<SeedModelFile>(root, display, errors);
            if (file is not null)
            {
                (isDemo ? layer.Demo.Models : layer.Models).AddRange(file.Models);
                ValidateModels(file.Models, display, errors);
            }
        }

        if (root.ContainsKey("agents"))
        {
            SeedAgentFile? file = Deserialize<SeedAgentFile>(root, display, errors);
            if (file is not null)
            {
                (isDemo ? layer.Demo.Agents : layer.Agents).AddRange(file.Agents);
                ValidateAgents(file.Agents, display, errors);
            }
        }

        if (root.ContainsKey("tools"))
        {
            SeedToolFile? file = Deserialize<SeedToolFile>(root, display, errors);
            if (file is not null)
            {
                layer.Tools.AddRange(file.Tools);
                ValidateTools(file.Tools, display, errors);
            }
        }

        if (root.ContainsKey("mcpServers"))
        {
            SeedMcpFile? file = Deserialize<SeedMcpFile>(root, display, errors);
            if (file is not null)
            {
                layer.McpServers.AddRange(file.McpServers);
                ValidateMcp(file.McpServers, display, errors);
            }
        }

        if (root.ContainsKey("skills"))
        {
            SeedSkillFile? file = Deserialize<SeedSkillFile>(root, display, errors);
            if (file is not null)
            {
                (isDemo ? layer.Demo.Skills : layer.Skills).AddRange(file.Skills);
                ValidateSkills(file.Skills, display, errors);
            }
        }

        if (root.ContainsKey("rules"))
        {
            SeedRuleFile? file = Deserialize<SeedRuleFile>(root, display, errors);
            if (file is not null)
            {
                (isDemo ? layer.Demo.Rules : layer.Rules).AddRange(file.Rules);
                ValidateRules(file.Rules, display, errors);
            }
        }
    }

    private static T? Deserialize<T>(JsonObject root, string display, List<string> errors)
        where T : class
    {
        try
        {
            return root.Deserialize<T>(JsonOptions);
        }
        catch (JsonException ex)
        {
            errors.Add($"{display}: 字段格式错误：{ex.Message}");
            return null;
        }
    }

    private static T? ReadJson<T>(string path, string display, List<string> errors)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            errors.Add($"{display}: 读取或解析失败：{ex.Message}");
            return null;
        }
    }

    private static void ValidateMenus(IReadOnlyList<MenuDefinition> menus, string file, List<string> errors)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < menus.Count; index++)
        {
            MenuDefinition menu = menus[index];
            string prefix = $"{file}: menus[{index}]";
            if (string.IsNullOrWhiteSpace(menu.Code))
            {
                errors.Add($"{prefix}.code 不能为空");
            }
            else if (!codes.Add(menu.Code))
            {
                errors.Add($"{prefix}.code 重复：'{menu.Code}'");
            }

            if (string.IsNullOrWhiteSpace(menu.Name))
            {
                errors.Add($"{prefix}.name 不能为空");
            }

            if (menu.Type is not (MenuTypes.Directory or MenuTypes.Page or MenuTypes.Button))
            {
                errors.Add($"{prefix}.type 非法：'{menu.Type}'（目录 directory / 页面 page / 按钮 button）");
            }

            if (menu.Type == MenuTypes.Page)
            {
                if (string.IsNullOrWhiteSpace(menu.Route) || !menu.Route.StartsWith('/'))
                {
                    errors.Add($"{prefix}.route 页面路由必须以 / 开头");
                }

                if (string.IsNullOrWhiteSpace(menu.Component) || !Components.Contains(menu.Component))
                {
                    errors.Add($"{prefix}.component 非法：'{menu.Component}'");
                }
            }

            if (menu.Type == MenuTypes.Button && string.IsNullOrWhiteSpace(menu.ParentCode))
            {
                errors.Add($"{prefix}.parentCode 按钮必须指定父页面");
            }
        }

        foreach ((MenuDefinition menu, int index) in menus.Select((item, i) => (item, i)))
        {
            if (!string.IsNullOrWhiteSpace(menu.ParentCode) && !codes.Contains(menu.ParentCode))
            {
                errors.Add($"{file}: menus[{index}].parentCode 引用了不存在的节点 '{menu.ParentCode}'");
            }
        }
    }

    private static void ValidateRoles(IReadOnlyList<SeedRoleDefinition> roles, string file, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < roles.Count; index++)
        {
            SeedRoleDefinition role = roles[index];
            string prefix = $"{file}: roles[{index}]";
            if (string.IsNullOrWhiteSpace(role.Name) || !IdPattern.IsMatch(role.Name))
            {
                errors.Add($"{prefix}.name 非法：'{role.Name}'");
            }
            else if (!names.Add(role.Name))
            {
                errors.Add($"{prefix}.name 重复：'{role.Name}'");
            }

            if (string.IsNullOrWhiteSpace(role.DisplayName))
            {
                errors.Add($"{prefix}.displayName 不能为空");
            }

            if (role.Menus.Count == 0)
            {
                errors.Add($"{prefix}.menus 不能为空");
            }
        }
    }

    private static void ValidateAdmin(SeedAdminDefinition admin, string file, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(admin.Username) || !IdPattern.IsMatch(admin.Username))
        {
            errors.Add($"{file}: admin.username 非法：'{admin.Username}'");
        }

        if (string.IsNullOrWhiteSpace(admin.DisplayName))
        {
            errors.Add($"{file}: admin.displayName 不能为空");
        }

        if (!string.IsNullOrWhiteSpace(admin.PasswordEnv) && !IdPattern.IsMatch(admin.PasswordEnv))
        {
            errors.Add($"{file}: admin.passwordEnv 非法：'{admin.PasswordEnv}'");
        }
    }

    private static void ValidateModels(IReadOnlyList<SeedModelDefinition> models, string file, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < models.Count; index++)
        {
            SeedModelDefinition model = models[index];
            string prefix = $"{file}: models[{index}]";
            if (string.IsNullOrWhiteSpace(model.Name) || !IdPattern.IsMatch(model.Name))
            {
                errors.Add($"{prefix}.name 非法：'{model.Name}'");
            }
            else if (!names.Add(model.Name))
            {
                errors.Add($"{prefix}.name 重复：'{model.Name}'");
            }

            if (string.IsNullOrWhiteSpace(model.Provider))
            {
                errors.Add($"{prefix}.provider 不能为空");
            }

            if (string.IsNullOrWhiteSpace(model.Model))
            {
                errors.Add($"{prefix}.model 不能为空");
            }

            if (model.TimeoutSeconds is < 1 or > 3600)
            {
                errors.Add($"{prefix}.timeoutSeconds 必须在 1-3600 之间");
            }

            if (model.MaxRetries is < 0 or > 10)
            {
                errors.Add($"{prefix}.maxRetries 必须在 0-10 之间");
            }
        }
    }

    private static void ValidateAgents(IReadOnlyList<SeedAgentDefinition> agents, string file, List<string> errors)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < agents.Count; index++)
        {
            SeedAgentDefinition agent = agents[index];
            string prefix = $"{file}: agents[{index}]";
            if (string.IsNullOrWhiteSpace(agent.Id) || !IdPattern.IsMatch(agent.Id))
            {
                errors.Add($"{prefix}.id 非法：'{agent.Id}'");
            }
            else if (!ids.Add(agent.Id))
            {
                errors.Add($"{prefix}.id 重复：'{agent.Id}'");
            }

            if (string.IsNullOrWhiteSpace(agent.Name))
            {
                errors.Add($"{prefix}.name 不能为空");
            }

            if (string.IsNullOrWhiteSpace(agent.Model))
            {
                errors.Add($"{prefix}.model 不能为空");
            }

            if (agent.MaxIterations is < 1 or > 100)
            {
                errors.Add($"{prefix}.maxIterations 必须在 1-100 之间");
            }

            if (agent.ToolTimeoutSeconds is < 1 or > 3600)
            {
                errors.Add($"{prefix}.toolTimeoutSeconds 必须在 1-3600 之间");
            }

            if (agent.Temperature is < 0 or > 2)
            {
                errors.Add($"{prefix}.temperature 必须在 0-2 之间");
            }
        }
    }

    private static void ValidateTools(IReadOnlyList<SeedToolDefinition> tools, string file, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < tools.Count; index++)
        {
            SeedToolDefinition tool = tools[index];
            string prefix = $"{file}: tools[{index}]";
            if (string.IsNullOrWhiteSpace(tool.Name))
            {
                errors.Add($"{prefix}.name 不能为空");
            }
            else if (!names.Add(tool.Name))
            {
                errors.Add($"{prefix}.name 重复：'{tool.Name}'");
            }

            if (tool.Kind is not ("module" or "tool"))
            {
                errors.Add($"{prefix}.kind 非法：'{tool.Kind}'（module / tool）");
            }

            if (string.IsNullOrWhiteSpace(tool.Category))
            {
                errors.Add($"{prefix}.category 不能为空");
            }
        }
    }

    private static void ValidateMcp(IReadOnlyList<SeedMcpDefinition> servers, string file, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < servers.Count; index++)
        {
            SeedMcpDefinition server = servers[index];
            string prefix = $"{file}: mcpServers[{index}]";
            if (string.IsNullOrWhiteSpace(server.Name))
            {
                errors.Add($"{prefix}.name 不能为空");
            }
            else if (!names.Add(server.Name))
            {
                errors.Add($"{prefix}.name 重复：'{server.Name}'");
            }

            if (server.Transport is not ("stdio" or "http"))
            {
                errors.Add($"{prefix}.transport 非法：'{server.Transport}'（stdio / http）");
            }
            else if (server.Transport == "stdio" && string.IsNullOrWhiteSpace(server.Command))
            {
                errors.Add($"{prefix}.command stdio 传输必须配置命令");
            }
            else if (server.Transport == "http" && string.IsNullOrWhiteSpace(server.Url))
            {
                errors.Add($"{prefix}.url http 传输必须配置地址");
            }

            if (server.TimeoutSeconds is < 1 or > 3600)
            {
                errors.Add($"{prefix}.timeoutSeconds 必须在 1-3600 之间");
            }
        }
    }

    private static void ValidateSkills(IReadOnlyList<SeedSkillDefinition> skills, string file, List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < skills.Count; index++)
        {
            SeedSkillDefinition skill = skills[index];
            string prefix = $"{file}: skills[{index}]";
            if (string.IsNullOrWhiteSpace(skill.Name))
            {
                errors.Add($"{prefix}.name 不能为空");
            }
            else if (!names.Add(skill.Name))
            {
                errors.Add($"{prefix}.name 重复：'{skill.Name}'");
            }

            if (skill.Kind == "directory" && string.IsNullOrWhiteSpace(skill.Path))
            {
                errors.Add($"{prefix}.path directory 技能必须配置路径");
            }
            else if (skill.Kind == "inline" && string.IsNullOrWhiteSpace(skill.Body))
            {
                errors.Add($"{prefix}.body inline 技能必须配置正文");
            }
            else if (skill.Kind is not ("directory" or "inline"))
            {
                errors.Add($"{prefix}.kind 非法：'{skill.Kind}'（directory / inline）");
            }
        }
    }

    private static void ValidateRules(IReadOnlyList<SeedApprovalRuleDefinition> rules, string file, List<string> errors)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < rules.Count; index++)
        {
            SeedApprovalRuleDefinition rule = rules[index];
            string prefix = $"{file}: rules[{index}]";
            if (string.IsNullOrWhiteSpace(rule.Tool) && string.IsNullOrWhiteSpace(rule.Category))
            {
                errors.Add($"{prefix} 必须配置 tool 或 category");
            }

            if (rule.Decision is not ("allow" or "deny"))
            {
                errors.Add($"{prefix}.decision 非法：'{rule.Decision}'（allow / deny）");
            }

            string key = (rule.Tool ?? "*") + "|" + (rule.Category ?? "*");
            if (!keys.Add(key))
            {
                errors.Add($"{prefix} 重复规则：{key}");
            }
        }
    }

    private static void ValidateCatalog(SeedCatalog catalog, string repoRoot, List<string> errors)
    {
        if (catalog.Admin is null)
        {
            errors.Add("seed 核心层缺少 admin 定义（seed/core/30-admin.json）。");
        }

        if (!catalog.Roles.Any(role => string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add("seed 核心层缺少 admin 内置角色。");
        }

        var menuCodes = catalog.Menus.Select(item => item.Code)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((SeedRoleDefinition role, int index) in catalog.Roles.Select((item, i) => (item, i)))
        {
            foreach (string code in role.Menus)
            {
                if (!menuCodes.Contains(code))
                {
                    errors.Add($"roles[{index}] '{role.Name}' 引用了不存在的菜单 '{code}'");
                }
            }
        }

        SeedRoleDefinition? adminRole = catalog.Roles.FirstOrDefault(role =>
            string.Equals(role.Name, "admin", StringComparison.OrdinalIgnoreCase));
        if (adminRole is not null &&
            !adminRole.Menus.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(menuCodes))
        {
            errors.Add("roles 'admin' 必须包含菜单文件的全部权限码。");
        }

        var modelNames = catalog.Models.Select(item => item.Name)
            .Concat(catalog.Demo.Models.Select(item => item.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((SeedAgentDefinition agent, int index) in catalog.Agents.Select((item, i) => (item, i)))
        {
            if (!modelNames.Contains(agent.Model))
            {
                errors.Add($"agents[{index}] '{agent.Id}' 引用了不存在的模型 '{agent.Model}'");
            }
        }

        foreach ((SeedAgentDefinition agent, int index) in catalog.Demo.Agents.Select((item, i) => (item, i)))
        {
            if (!modelNames.Contains(agent.Model))
            {
                errors.Add($"demo agents[{index}] '{agent.Id}' 引用了不存在的模型 '{agent.Model}'");
            }
        }

        var mcpNames = catalog.McpServers.Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach ((SeedAgentDefinition agent, int index) in catalog.Agents.Select((item, i) => (item, i)))
        {
            foreach (string server in agent.McpServers ?? [])
            {
                if (!mcpNames.Contains(server))
                {
                    errors.Add($"agents[{index}] '{agent.Id}' 引用了不存在的 MCP 服务器 '{server}'");
                }
            }
        }

        foreach ((SeedSkillDefinition skill, int index) in catalog.Skills.Select((item, i) => (item, i)))
        {
            if (skill.Kind == "directory" && !string.IsNullOrWhiteSpace(skill.Path))
            {
                string path = Path.IsPathRooted(skill.Path)
                    ? skill.Path
                    : Path.Combine(repoRoot, skill.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(path))
                {
                    errors.Add($"skills[{index}] '{skill.Name}' 的目录不存在：{skill.Path}");
                }
            }
        }

        foreach ((SeedModelDefinition model, int index) in catalog.Demo.Models.Select((item, i) => (item, i)))
        {
            if (catalog.Models.Any(item => string.Equals(item.Name, model.Name, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"demo models[{index}] 名称与平台层重复：'{model.Name}'");
            }
        }
    }
}

public sealed class SeedManifest
{
    public int Version { get; set; }

    public List<SeedLayerDefinition> Layers { get; set; } = [];
}

public sealed class SeedLayerDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Profile { get; set; } = SeedProfiles.Standard;
    public int Order { get; set; }
    public List<string> DependsOn { get; set; } = [];
    public List<string> Files { get; set; } = [];
}

public sealed class SeedMenuFile
{
    public int Version { get; set; } = 1;
    public List<MenuDefinition> Menus { get; set; } = [];
}

public sealed class SeedRoleDefinition
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Menus { get; set; } = [];
}

public sealed class SeedRoleFile
{
    public int Version { get; set; } = 1;
    public List<SeedRoleDefinition> Roles { get; set; } = [];
}

public sealed class SeedAdminDefinition
{
    public string Username { get; set; } = "admin";
    public string DisplayName { get; set; } = "系统管理员";
    public string PasswordEnv { get; set; } = "HARNESS_ADMIN_PASSWORD";
    public bool MustChangePassword { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed class SeedAdminFile
{
    public int Version { get; set; } = 1;
    public SeedAdminDefinition? Admin { get; set; }
}

public sealed class SeedModelDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = "openai";
    public string Model { get; set; } = "gpt-4o-mini";
    public string? BaseUrl { get; set; }
    public string? ApiVersion { get; set; }
    public int TimeoutSeconds { get; set; } = 180;
    public int MaxRetries { get; set; } = 2;
    public string? ApiKeyEnv { get; set; }
    public Dictionary<string, string>? ExtraHeaders { get; set; }
    public string? Description { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsDefault { get; set; }
}

public sealed class SeedModelFile
{
    public int Version { get; set; } = 1;
    public List<SeedModelDefinition> Models { get; set; } = [];
}

public sealed class SeedAgentDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Model { get; set; } = "default";
    public string? Instructions { get; set; }
    public string Mode { get; set; } = "execute";
    public int MaxIterations { get; set; } = 12;
    public int MaxToolCalls { get; set; } = 40;
    public int MaxToolResultChars { get; set; } = 32000;
    public int ToolTimeoutSeconds { get; set; } = 120;
    public double? Temperature { get; set; } = 0.3;
    public int? MaxOutputTokens { get; set; }
    public int CompactionTokenBudget { get; set; } = 48000;
    public bool EnableAgentMode { get; set; } = true;
    public bool EnableTodo { get; set; } = true;
    public bool EnableMemory { get; set; } = true;
    public bool EnableSkills { get; set; } = true;
    public bool EnableCompaction { get; set; } = true;
    public JsonElement? Tools { get; set; }
    public JsonElement? Skills { get; set; }
    public List<string>? McpServers { get; set; }
    public bool Enabled { get; set; } = true;
    public bool IsDefault { get; set; }
}

public sealed class SeedAgentFile
{
    public int Version { get; set; } = 1;
    public List<SeedAgentDefinition> Agents { get; set; } = [];
}

public sealed class SeedToolDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "module";
    public string Category { get; set; } = "general";
    public bool Enabled { get; set; } = true;
    public string? Description { get; set; }
    public JsonElement? Settings { get; set; }
}

public sealed class SeedToolFile
{
    public int Version { get; set; } = 1;
    public List<SeedToolDefinition> Tools { get; set; } = [];
}

public sealed class SeedMcpDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Transport { get; set; } = "stdio";
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Enabled { get; set; } = true;
    public bool RequireApproval { get; set; }
    public bool Required { get; set; }
    public int TimeoutSeconds { get; set; } = 60;
    public List<string> ToolAllow { get; set; } = [];
    public List<string> ToolDeny { get; set; } = [];
    public bool ExposeResourcesAsTools { get; set; }
    public bool ExposePromptsAsTools { get; set; }
}

public sealed class SeedMcpFile
{
    public int Version { get; set; } = 1;
    public List<SeedMcpDefinition> McpServers { get; set; } = [];
}

public sealed class SeedSkillDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "directory";
    public string? Path { get; set; }
    public string? Description { get; set; }
    public string? Body { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class SeedSkillFile
{
    public int Version { get; set; } = 1;
    public List<SeedSkillDefinition> Skills { get; set; } = [];
}

public sealed class SeedApprovalRuleDefinition
{
    public string? Tool { get; set; }
    public string? Category { get; set; }
    public string Decision { get; set; } = "allow";
}

public sealed class SeedRuleFile
{
    public int Version { get; set; } = 1;
    public List<SeedApprovalRuleDefinition> Rules { get; set; } = [];
}
