using System.Text;
using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;

namespace AgentHarness.Core.Skills;

/// <summary>
/// MCP 技能来源：从 MCP 服务器发现“技能列表 / 正文 / 资源 / 脚本”，并转换为统一 <see cref="AgentSkill"/>。
/// <para>
/// 约定（工具名可用 options 覆盖）：
/// <list type="bullet">
/// <item><c>skills_list</c>：返回技能数组，元素包含 name / description / body? / resources[] / scripts[]；</item>
/// <item><c>skills_load</c>：入参 name，返回技能正文（Markdown）；</item>
/// <item><c>skills_resource</c>：入参 name + path，返回资源内容；</item>
/// <item><c>skills_script</c>：入参 name + script + arguments，执行脚本并返回输出。</item>
/// </list>
/// 若服务器未提供 skills_list，则回退到 MCP 资源约定：<c>skill://&lt;name&gt;/SKILL.md</c> 及同名目录下的资源/脚本。
/// </para>
/// </summary>
public sealed class McpSkillSource : ISkillSource
{
    private const string DefaultListTool = "skills_list";
    private const string DefaultLoadTool = "skills_load";
    private const string DefaultResourceTool = "skills_resource";
    private const string DefaultScriptTool = "skills_script";

    public string Type => "mcp";

    public string Description => "从 MCP 服务器发现技能（skills_list / skills_load / skills_resource / skills_script）";

    public async Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default)
    {
        string server = ResolveServer(context.Request);
        if (string.IsNullOrWhiteSpace(server))
        {
            context.Logger.Warn("skills", "MCP 技能来源缺少 options.server，已跳过。");
            return [];
        }

        if (context.McpClients is null || !context.McpClients.TryGet(server, out McpClient client))
        {
            // 连接/配置缺失已由装配阶段统一 WARN 一次；这里降为 DEBUG，避免多档案重复刷屏。
            context.Logger.Debug("skills", $"MCP 技能来源引用的服务器 '{server}' 未连接，已跳过。");
            return [];
        }

        try
        {
            IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            var toolNames = new HashSet<string>(tools.Select(tool => tool.Name), StringComparer.OrdinalIgnoreCase);

            string listTool = Option(context, "listTool") ?? DefaultListTool;
            if (toolNames.Contains(listTool))
            {
                return await LoadFromToolsAsync(context, client, server, toolNames, listTool, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await LoadFromResourcesAsync(context, client, server, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or JsonException)
        {
            context.Logger.Warn("skills", $"MCP 技能来源 '{server}' 加载失败，已降级跳过：{ex.Message}");
            return [];
        }
    }

    private static async Task<IReadOnlyList<AgentSkill>> LoadFromToolsAsync(
        SkillSourceContext context,
        McpClient client,
        string server,
        HashSet<string> toolNames,
        string listTool,
        CancellationToken cancellationToken)
    {
        McpToolResult listResult = await client
            .CallToolAsync(listTool, JsonSerializer.SerializeToElement(new { }), cancellationToken)
            .ConfigureAwait(false);

        if (listResult.IsError)
        {
            context.Logger.Warn("skills", $"MCP 技能列表返回错误（{server}）：{listResult.Text}");
            return [];
        }

        string loadTool = Option(context, "loadTool") ?? DefaultLoadTool;
        string resourceTool = Option(context, "resourceTool") ?? DefaultResourceTool;
        string scriptTool = Option(context, "scriptTool") ?? DefaultScriptTool;

        var skills = new List<AgentSkill>();
        foreach (RemoteSkillDescriptor descriptor in ParseSkillList(listResult.Text))
        {
            string body = descriptor.Body ?? string.Empty;
            if (string.IsNullOrWhiteSpace(body))
            {
                body = await TryLoadBodyAsync(client, toolNames, loadTool, descriptor.Name, cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                context.Logger.Warn("skills", $"MCP 技能 '{descriptor.Name}' 正文为空，已跳过。");
                continue;
            }

            string name = descriptor.Name;
            var created = new AgentSkill
            {
                Name = name,
                Description = descriptor.Description,
                Body = body,
                DirectoryPath = $"mcp://{server}/{name}",
                SkillFilePath = $"mcp://{server}/{name}/SKILL.md",
                SourceType = "mcp",
                Origin = "mcp",
                ContentProvider = new McpSkillContentProvider(client, server, name, resourceTool, scriptTool),
                Frontmatter = new SkillFrontmatter
                {
                    Name = name,
                    Description = descriptor.Description,
                },
            };

            created.Resources.AddRange(descriptor.Resources);
            created.Scripts.AddRange(descriptor.Scripts);
            created.Resources.Sort(StringComparer.Ordinal);
            created.Scripts.Sort(StringComparer.Ordinal);
            skills.Add(created);
        }

        context.Logger.Info("skills", $"MCP 技能来源 '{server}' 加载 {skills.Count} 个技能（{string.Join(", ", skills.Select(skill => skill.Name))}）");
        return skills;
    }

    private static async Task<string> TryLoadBodyAsync(
        McpClient client,
        HashSet<string> toolNames,
        string loadTool,
        string name,
        CancellationToken cancellationToken)
    {
        if (!toolNames.Contains(loadTool))
        {
            return string.Empty;
        }

        try
        {
            McpToolResult result = await client
                .CallToolAsync(loadTool, JsonSerializer.SerializeToElement(new { name }), cancellationToken)
                .ConfigureAwait(false);
            return result.IsError ? string.Empty : result.Text;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>资源回退：skill://&lt;name&gt;/SKILL.md 与同目录资源、脚本。</summary>
    private static async Task<IReadOnlyList<AgentSkill>> LoadFromResourcesAsync(
        SkillSourceContext context,
        McpClient client,
        string server,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Uri, string? Name, string? Description)> resources = await client
            .ListResourcesAsync(cancellationToken)
            .ConfigureAwait(false);

        var groups = new Dictionary<string, List<(string Uri, string Relative)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            if (!TryParseSkillUri(resource.Uri, out string name, out string relative))
            {
                continue;
            }

            if (!groups.TryGetValue(name, out List<(string Uri, string Relative)>? entries))
            {
                entries = [];
                groups[name] = entries;
            }

            entries.Add((resource.Uri, relative));
        }

        var skills = new List<AgentSkill>();
        foreach ((string name, List<(string Uri, string Relative)> entries) in groups)
        {
            (string Uri, string Relative)? entry = entries.FirstOrDefault(item =>
                item.Relative.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                continue;
            }

            string body;
            try
            {
                body = await client.ReadResourceAsync(entry.Value.Uri, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                context.Logger.Warn("skills", $"MCP 技能 '{name}' 正文读取失败，已跳过：{ex.Message}");
                continue;
            }

            string? description = resources
                .FirstOrDefault(item => string.Equals(item.Uri, entry.Value.Uri, StringComparison.OrdinalIgnoreCase))
                .Description;

            var skill = new AgentSkill
            {
                Name = name,
                Description = description ?? string.Empty,
                Body = body,
                DirectoryPath = $"mcp://{server}/{name}",
                SkillFilePath = entry.Value.Uri,
                SourceType = "mcp",
                Origin = "mcp",
                ContentProvider = new McpSkillContentProvider(client, server, name, resourceTool: null, scriptTool: null),
                Frontmatter = new SkillFrontmatter { Name = name, Description = description ?? string.Empty },
            };

            foreach ((string uri, string relative) in entries)
            {
                if (relative.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (relative.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
                {
                    skill.Scripts.Add(relative);
                }
                else
                {
                    skill.Resources.Add(relative);
                }
            }

            skill.Resources.Sort(StringComparer.Ordinal);
            skill.Scripts.Sort(StringComparer.Ordinal);
            skills.Add(skill);
        }

        context.Logger.Info("skills", $"MCP 技能来源 '{server}'（资源回退）加载 {skills.Count} 个技能");
        return skills;
    }

    private static bool TryParseSkillUri(string uri, out string name, out string relative)
    {
        name = string.Empty;
        relative = string.Empty;

        const string skillScheme = "skill://";
        const string skillsScheme = "skills://";
        string remainder;
        if (uri.StartsWith(skillScheme, StringComparison.OrdinalIgnoreCase))
        {
            remainder = uri[skillScheme.Length..];
        }
        else if (uri.StartsWith(skillsScheme, StringComparison.OrdinalIgnoreCase))
        {
            remainder = uri[skillsScheme.Length..];
        }
        else
        {
            return false;
        }

        int slash = remainder.IndexOf('/');
        if (slash <= 0 || slash == remainder.Length - 1)
        {
            return false;
        }

        name = remainder[..slash];
        relative = remainder[(slash + 1)..];
        return name.Length > 0 && relative.Length > 0;
    }

    private static IEnumerable<RemoteSkillDescriptor> ParseSkillList(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            yield break;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            JsonElement array = root.ValueKind switch
            {
                JsonValueKind.Array => root,
                JsonValueKind.Object when root.TryGetProperty("skills", out JsonElement skills) &&
                                          skills.ValueKind == JsonValueKind.Array => skills,
                JsonValueKind.Object when root.TryGetProperty("name", out _) => default,
                _ => default,
            };

            if (array.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in array.EnumerateArray())
                {
                    RemoteSkillDescriptor? descriptor = ParseDescriptor(item);
                    if (descriptor is not null)
                    {
                        yield return descriptor;
                    }
                }

                yield break;
            }

            RemoteSkillDescriptor? single = ParseDescriptor(root);
            if (single is not null)
            {
                yield return single;
            }
        }
    }

    private static RemoteSkillDescriptor? ParseDescriptor(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            string? textName = item.GetString();
            return string.IsNullOrWhiteSpace(textName)
                ? null
                : new RemoteSkillDescriptor(textName.Trim(), string.Empty, null, [], []);
        }

        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out JsonElement nameElement))
        {
            return null;
        }

        string? name = nameElement.GetString();
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string description = item.TryGetProperty("description", out JsonElement descriptionElement) &&
                             descriptionElement.ValueKind == JsonValueKind.String
            ? descriptionElement.GetString() ?? string.Empty
            : string.Empty;

        string? body = item.TryGetProperty("body", out JsonElement bodyElement) &&
                       bodyElement.ValueKind == JsonValueKind.String
            ? bodyElement.GetString()
            : null;

        return new RemoteSkillDescriptor(
            name.Trim(),
            description,
            body,
            ReadStringArray(item, "resources"),
            ReadStringArray(item, "scripts"));
    }

    private static List<string> ReadStringArray(JsonElement item, string property)
    {
        var values = new List<string>();
        if (!item.TryGetProperty(property, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return values;
        }

        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
            {
                values.Add(entry.GetString()!.Trim());
            }
        }

        return values;
    }

    private static string ResolveServer(SkillSourceRequest request)
    {
        if (request.Options.TryGetValue("server", out string? server) && !string.IsNullOrWhiteSpace(server))
        {
            return server.Trim();
        }

        return string.IsNullOrWhiteSpace(request.Root) ? string.Empty : request.Root.Trim();
    }

    private static string? Option(SkillSourceContext context, string key)
        => context.Request.Options.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private sealed record RemoteSkillDescriptor(
        string Name,
        string Description,
        string? Body,
        List<string> Resources,
        List<string> Scripts);

    /// <summary>MCP 技能内容访问：优先走专用工具，资源回退模式走 resources/read。</summary>
    private sealed class McpSkillContentProvider(
        McpClient client,
        string server,
        string skillName,
        string? resourceTool,
        string? scriptTool) : ISkillContentProvider
    {
        public async Task<string> ReadResourceAsync(AgentSkill skill, string path, CancellationToken cancellationToken = default)
        {
            if (!IsSafeRelativePath(path))
            {
                return $"错误：拒绝访问技能目录之外的路径：{path}";
            }

            if (string.IsNullOrWhiteSpace(resourceTool))
            {
                return await this.ReadResourceFallbackAsync(server, skillName, path, cancellationToken).ConfigureAwait(false);
            }

            return await this.CallAsync(resourceTool, new { name = skillName, path }, "读取资源", cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<string> RunScriptAsync(AgentSkill skill, string script, string arguments, CancellationToken cancellationToken = default)
        {
            if (!IsSafeRelativePath(script))
            {
                return $"错误：拒绝访问技能目录之外的路径：{script}";
            }

            if (string.IsNullOrWhiteSpace(scriptTool))
            {
                return await this.ReadResourceFallbackAsync(server, skillName, script, cancellationToken).ConfigureAwait(false);
            }

            return await this.CallAsync(
                    scriptTool,
                    new { name = skillName, script, arguments = arguments ?? string.Empty },
                    "执行脚本",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task<string> ReadResourceFallbackAsync(string serverName, string name, string relative, CancellationToken cancellationToken)
        {
            string uri = $"skill://{serverName}/{name}/{relative}";
            try
            {
                return await client.ReadResourceAsync(uri, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                return $"错误：读取 MCP 技能资源失败（{uri}）：{ex.Message}";
            }
        }

        private async Task<string> CallAsync(string tool, object arguments, string action, CancellationToken cancellationToken)
        {
            try
            {
                McpToolResult result = await client
                    .CallToolAsync(tool, JsonSerializer.SerializeToElement(arguments), cancellationToken)
                    .ConfigureAwait(false);
                return result.IsError ? $"错误：MCP 技能{action}失败：{result.Text}" : result.Text;
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                return $"错误：MCP 技能{action}失败：{ex.Message}";
            }
        }

        private static bool IsSafeRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains(':'))
            {
                return false;
            }

            return path.Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .All(segment => segment is not (".." or "."));
        }
    }
}
