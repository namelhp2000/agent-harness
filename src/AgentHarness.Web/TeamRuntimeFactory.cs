using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.MultiAgent;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>
/// 团队成员运行时工厂：在既有 Agent 运行时之上构建“收窄”的临时运行时。
/// 收窄发生在三处：工具 ToolFilter、技能 SkillNames、MCP 服务器列表。
/// 运行结束后由调用方释放；共享 ChatClient 与 McpServerHost，不重复建立模型连接。
/// </summary>
public sealed class TeamRuntimeFactory
{
    private readonly WebHostState _state;
    private readonly ITeamCapabilityCatalog _catalog;

    public TeamRuntimeFactory(WebHostState state)
    {
        this._state = state;
        this._catalog = new SnapshotCatalog(state);
    }

    public ITeamCapabilityCatalog Catalog => this._catalog;

    /// <summary>把成员声明解析为运行时过滤集合；null 表示继承档案。</summary>
    public MemberToolScope ResolveScope(TeamMemberDefinition member, AgentRuntimeEntry entry)
    {
        IReadOnlyList<AITool> runtimeTools = entry.Runtime.Tools.Where(entry.Runtime.IsToolAllowed).ToList();
        HashSet<string>? declared = member.ToolAllow is null
            ? null
            : new HashSet<string>(member.ToolAllow, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string>? allowedMcpServers = member.McpAllow is null
            ? null
            : member.McpAllow.ToList();
        HashSet<string> mcpTools = new(StringComparer.OrdinalIgnoreCase);
        foreach (McpToolset toolset in entry.Runtime.McpToolsets)
        {
            if (allowedMcpServers is not null &&
                !allowedMcpServers.Contains(toolset.ServerName, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (AITool tool in toolset.Tools)
            {
                mcpTools.Add(tool.Name);
            }
        }

        HashSet<string>? skills = member.SkillAllow is null
            ? null
            : new HashSet<string>(member.SkillAllow, StringComparer.OrdinalIgnoreCase);
        HashSet<string> effective = new(StringComparer.OrdinalIgnoreCase);
        foreach (AITool tool in runtimeTools)
        {
            if (declared is not null && !declared.Contains(tool.Name))
            {
                // 声明了 toolAllow 时，MCP 工具不得“顺带继承”：MCP 工具名会出现在 runtime.Tools 里，
                // 若不额外要求显式 mcpAllow（或显式点名），只声明 read_file 的成员仍能调用继承来的
                // MCP 写工具，等于成员白名单被静默放大。
                if (!mcpTools.Contains(tool.Name) || allowedMcpServers is null)
                {
                    continue;
                }
            }

            // 声明了技能（或继承技能）时，技能系统工具随技能一起放行，避免要求用户逐一声明内部工具名。
            if ((skills is null || skills.Count > 0) && IsSkillSystemTool(tool.Name))
            {
                effective.Add(tool.Name);
                continue;
            }

            effective.Add(tool.Name);
        }

        return new MemberToolScope(declared, skills, allowedMcpServers, effective);
    }

    /// <summary>为一次成员执行构建收窄运行时；调用方负责 DisposeAsync。</summary>
    public async Task<HarnessRuntime> CreateRuntimeAsync(
        TeamMemberDefinition member,
        AgentRuntimeEntry entry,
        CancellationToken cancellationToken)
    {
        HarnessOptions options = HarnessRuntimeBuilder.BuildOptions(entry.Profile, null, this._state.Logger);
        MemberToolScope scope = this.ResolveScope(member, entry);

        Func<AITool, bool>? baseFilter = options.ToolFilter;
        options.ToolFilter = tool =>
            (baseFilter?.Invoke(tool) ?? true) &&
            (scope.DeclaredTools is null || scope.EffectiveToolNames.Contains(tool.Name));

        if (member.SkillAllow is not null)
        {
            options.SkillMode = "selected";
            options.SkillNames.Clear();
            foreach (string skill in member.SkillAllow)
            {
                options.SkillNames.Add(skill);
            }
        }

        if (member.McpAllow is not null)
        {
            List<McpServerConfig> allowed = options.McpServers
                .Where(server => member.McpAllow.Contains(server.Name, StringComparer.OrdinalIgnoreCase))
                .ToList();
            options.McpServers.Clear();
            options.McpServers.AddRange(allowed);
        }

        options.McpClientFactory = this._state.McpHost;
        return await HarnessAgentFactory
            .CreateAsync(entry.ChatClient, options, this._state.Logger, cancellationToken)
            .ConfigureAwait(false);
    }

    public static bool IsSkillSystemTool(string toolName)
        => toolName is "list_skills" or "load_skill" or "read_skill_resource" or "run_skill_script";

    private sealed class SnapshotCatalog : ITeamCapabilityCatalog
    {
        private readonly WebHostState _state;

        public SnapshotCatalog(WebHostState state) => this._state = state;

        public TeamAgentCapabilities? Resolve(string agentId)
        {
            if (!this._state.HasEntry(agentId) || string.IsNullOrWhiteSpace(agentId))
            {
                return null;
            }

            AgentRuntimeEntry entry = this._state.GetEntry(agentId);
            return new TeamAgentCapabilities(
                new HashSet<string>(
                    entry.Runtime.Tools.Where(entry.Runtime.IsToolAllowed).Select(tool => tool.Name),
                    StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(entry.Runtime.Skills.Select(skill => skill.Name), StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(entry.Runtime.McpToolsets.Select(toolset => toolset.ServerName), StringComparer.OrdinalIgnoreCase));
        }
    }
}

/// <summary>成员工具范围解析结果。</summary>
public sealed record MemberToolScope(
    IReadOnlySet<string>? DeclaredTools,
    IReadOnlySet<string>? DeclaredSkills,
    IReadOnlyList<string>? DeclaredMcpServers,
    IReadOnlySet<string> EffectiveToolNames);

/// <summary>
/// 执行期工具边界：即使运行时未被 ToolFilter 移除（系统工具会绕过过滤器），
/// 也会在 ToolInvoker 的审批阶段拒绝未声明工具，确保子级权限绝不放大。
/// </summary>
public sealed class TeamToolBoundaryPolicy : IToolApprovalPolicy
{
    private readonly IToolApprovalPolicy _inner;
    private readonly IReadOnlySet<string>? _allowed;

    public TeamToolBoundaryPolicy(IToolApprovalPolicy inner, IReadOnlySet<string>? allowed)
    {
        this._inner = inner;
        this._allowed = allowed;
    }

    public async ValueTask<ToolApprovalDecision> EvaluateAsync(
        ToolApprovalRequest request,
        CancellationToken cancellationToken = default)
    {
        if (this._allowed is not null && !this._allowed.Contains(request.Tool.Name))
        {
            return ToolApprovalDecision.Deny;
        }

        return await this._inner.EvaluateAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

