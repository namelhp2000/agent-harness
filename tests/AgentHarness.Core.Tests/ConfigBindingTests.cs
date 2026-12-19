using AgentHarness.Core.Configuration;
using AgentHarness.Core.Mcp;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 智能体绑定诊断：白名单/黑名单冲突、技能选择、MCP 绑定与环境变量的显式提示。
/// 这些规则是管理端“生效配置”与保存校验的共同依据，必须保持纯函数、可断言。
/// </summary>
public sealed class ConfigBindingTests
{
    private static AgentBindingFacts Facts(
        IReadOnlyList<string>? include = null,
        IReadOnlyList<string>? exclude = null,
        IReadOnlyList<string>? categories = null,
        IReadOnlyList<ToolBindingInfo>? tools = null,
        string? skillMode = null,
        IReadOnlyList<string>? skillNames = null,
        IReadOnlyList<string>? catalog = null,
        IReadOnlyList<string>? mcpSources = null,
        IReadOnlyList<string>? mcpSelection = null,
        IReadOnlyList<McpServerFacts>? servers = null,
        IReadOnlyList<string>? runtimeIssues = null,
        bool skillsEnabled = true,
        bool? enableScripts = null,
        bool globalScripts = true,
        IReadOnlyList<string>? filtered = null)
        => new(
            "test",
            new ToolBindingFacts(
                include ?? [],
                exclude ?? [],
                categories ?? [],
                tools ?? [],
                filtered ?? []),
            new SkillBindingFacts(
                skillsEnabled,
                skillMode,
                skillNames ?? [],
                catalog ?? [],
                [],
                mcpSources ?? [],
                enableScripts,
                globalScripts),
            new McpBindingFacts(
                mcpSelection ?? [],
                servers ?? [],
                runtimeIssues ?? []));

    private static bool Has(IReadOnlyList<BindingDiagnostic> items, string code)
        => items.Any(item => item.Code == code);

    [Fact]
    public void EmptyFacts_ProduceNoDiagnostics()
    {
        Assert.Empty(AgentBindingDiagnostics.Analyze(Facts()));
    }

    [Fact]
    public void IncludePatternWithoutMatch_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            include: ["read_*", "missing_tool"],
            tools: [new("read_file", "file"), new("write_file", "file")]));

        Assert.True(Has(diagnostics, "tools.include.unmatched"));
        BindingDiagnostic item = diagnostics.First(d => d.Code == "tools.include.unmatched");
        Assert.Contains("missing_tool", item.Message);
        Assert.Equal(BindingDiagnosticLevels.Warning, item.Level);
    }

    [Fact]
    public void IncludeNoneMustBeAlone()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(include: ["none", "read_file"]));
        Assert.True(Has(diagnostics, "tools.include.none-mixed"));
        Assert.Equal(BindingDiagnosticLevels.Error,
            diagnostics.First(d => d.Code == "tools.include.none-mixed").Level);
    }

    [Fact]
    public void IncludeNoneAlone_IsInformational()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(include: ["none"]));
        Assert.True(Has(diagnostics, "tools.include.none"));
        Assert.Equal(BindingDiagnosticLevels.Info,
            diagnostics.First(d => d.Code == "tools.include.none").Level);
    }

    [Fact]
    public void ExcludeShadowsInclude_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            include: ["read_*"],
            exclude: ["read_file"],
            tools: [new("read_file", "file"), new("read_dir", "file")]));

        Assert.True(Has(diagnostics, "tools.exclude.shadows-include"));
        Assert.Contains("read_file", diagnostics.First(d => d.Code == "tools.exclude.shadows-include").Message);
    }

    [Fact]
    public void CategoryShadowsInclude_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            include: ["http_get"],
            categories: ["network"],
            tools: [new("http_get", "network")]));

        Assert.True(Has(diagnostics, "tools.category.shadows-include"));
    }

    [Fact]
    public void SystemTools_AreNotReportedAsCategoryShadowed()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            include: ["read_*"],
            categories: ["skill"],
            tools: [new("read_file", "file"), new("read_skill_resource", "skill")]));

        Assert.False(Has(diagnostics, "tools.category.shadows-include"));
        Assert.True(Has(diagnostics, "tools.category.system-ignored"));
    }

    [Fact]
    public void SystemCategory_IsReportedAsIneffective()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(categories: ["skill"]));
        Assert.True(Has(diagnostics, "tools.category.system-ignored"));
    }

    [Fact]
    public void UnknownCategory_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            categories: ["netwrok"],
            tools: [new("http_get", "network")]));
        Assert.True(Has(diagnostics, "tools.category.unknown"));
    }

    [Fact]
    public void SelectedSkills_EmptyIsError_MissingIsWarning()
    {
        var empty = AgentBindingDiagnostics.Analyze(Facts(skillMode: "selected", catalog: ["web-search"]));
        Assert.True(Has(empty, "skills.selected.empty"));
        Assert.Equal(BindingDiagnosticLevels.Error, empty.First(d => d.Code == "skills.selected.empty").Level);

        var missing = AgentBindingDiagnostics.Analyze(Facts(
            skillMode: "selected",
            skillNames: ["web-search", "ghost"],
            catalog: ["web-search"]));
        Assert.True(Has(missing, "skills.selected.missing"));
        Assert.Contains("ghost", missing.First(d => d.Code == "skills.selected.missing").Message);
    }

    [Fact]
    public void OffModeWithResidualSelection_IsInformational()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            skillMode: "off",
            skillNames: ["web-search"],
            catalog: ["web-search"]));
        Assert.True(Has(diagnostics, "skills.off-with-selection"));
    }

    [Fact]
    public void SkillsModuleDisabled_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(skillMode: "all", skillsEnabled: false));
        Assert.True(Has(diagnostics, "skills.module-disabled"));
    }

    [Fact]
    public void ScriptsRequestedWhileGlobalOff_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            skillMode: "all",
            enableScripts: true,
            globalScripts: false));
        Assert.True(Has(diagnostics, "skills.scripts.global-off"));
    }

    [Fact]
    public void McpSourceOutsideBinding_Warns()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            skillMode: "all",
            mcpSources: ["demo"],
            mcpSelection: ["other"],
            servers: [new("demo", true, true, []), new("other", true, true, [])]));
        Assert.True(Has(diagnostics, "skills.mcpSources.unbound"));
    }

    [Fact]
    public void McpSelection_MissingDisabledAndEnvAreReported()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            mcpSelection: ["ghost", "sleepy", "needs-key"],
            servers:
            [
                new("sleepy", true, false, []),
                new("needs-key", true, true, ["API_KEY"]),
            ]));

        Assert.True(Has(diagnostics, "mcp.binding.missing"));
        Assert.True(Has(diagnostics, "mcp.binding.disabled"));
        Assert.True(Has(diagnostics, "mcp.env.missing"));
        Assert.Contains("API_KEY", diagnostics.First(d => d.Code == "mcp.env.missing").Message);
    }

    [Fact]
    public void McpRuntimeIssue_IsError()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(
            mcpSelection: ["demo"],
            servers: [new("demo", true, true, [])],
            runtimeIssues: ["MCP 服务器 'demo' 连接失败：npx 不存在"]));

        Assert.True(Has(diagnostics, "mcp.runtime.failed"));
        Assert.Equal(BindingDiagnosticLevels.Error,
            diagnostics.First(d => d.Code == "mcp.runtime.failed").Level);
    }

    [Fact]
    public void McpNoneMixed_IsError()
    {
        var diagnostics = AgentBindingDiagnostics.Analyze(Facts(mcpSelection: ["none", "demo"]));
        Assert.True(Has(diagnostics, "mcp.selection.none-mixed"));
    }

    [Fact]
    public void EnvironmentInspector_FindsMissingUrlAndHeaderVariables()
    {
        var config = new McpServerConfig
        {
            Name = "remote",
            Transport = "http",
            Url = "https://${MCP_HOST}/mcp",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = "Bearer ${MCP_TOKEN}",
                ["X-Present"] = "${MCP_PRESENT}",
            },
            Env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["STDIO_KEY"] = "${MCP_STDIO_KEY}",
            },
        };

        IReadOnlyList<McpEnvironmentInspector.MissingEnv> missing = McpEnvironmentInspector.FindMissing(
            config,
            name => name == "MCP_PRESENT" ? "ok" : null);

        List<string> keys = missing.Select(item => item.Key).ToList();
        Assert.Contains("MCP_HOST", keys);
        Assert.Contains("MCP_TOKEN", keys);
        Assert.Contains("MCP_STDIO_KEY", keys);
        Assert.DoesNotContain("MCP_PRESENT", keys);

        string message = McpEnvironmentInspector.DescribeMissing(config, name => name == "MCP_PRESENT" ? "ok" : null)!;
        Assert.Contains("MCP_HOST", message);
        Assert.Contains("MCP_TOKEN", message);
    }

    [Fact]
    public void EnvironmentInspector_ExpandsKnownVariables_AndBlanksUnknown()
    {
        Assert.Equal("https://host/mcp", McpEnvironmentInspector.Expand("https://${HOST}/mcp", name => name == "HOST" ? "host" : null));
        Assert.Equal("Bearer ", McpEnvironmentInspector.Expand("Bearer ${TOKEN}", _ => null));
        Assert.Equal("literal", McpEnvironmentInspector.Expand("literal", _ => null));
    }
}
