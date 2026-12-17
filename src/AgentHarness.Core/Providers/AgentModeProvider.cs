using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Core.Providers;

/// <summary>会话级计划/执行模式状态。</summary>
public sealed class AgentModeState
{
    public string Mode { get; set; } = AgentModeProvider.ExecuteMode;
}

/// <summary>
/// AgentModeProvider：跟踪 plan / execute 两种工作模式，并注入对应的行为约束。
/// plan 模式下运行时拒绝执行需要审批的有副作用工具，避免模型一边"做计划"一边改文件。
/// </summary>
public sealed class AgentModeProvider : AIContextProvider
{
    public const string StateKey = "agent_mode";
    public const string PlanMode = "plan";
    public const string ExecuteMode = "execute";

    /// <summary>只读模式：禁止一切副作用工具，但不要求输出计划（与 plan 的区别仅在提示语）。</summary>
    public const string ReadonlyMode = "readonly";

    public override IReadOnlyList<string> StateKeys => [StateKey];

    public const string DefaultInstructions = """
        ## 工作模式（Agent Mode）
        - `readonly`：只查询与阅读，禁止任何写文件/命令/脚本等副作用工具。
        - `plan`：只做分析与只读调查，输出可执行计划，不修改文件、不执行命令/脚本。
        - `execute`：按既定计划执行工具并完成任务。
        使用 `set_agent_mode` 切换模式。除非用户明确同意，否则不要自行从 plan / readonly 切换到 execute。
        """;

    public static string GetMode(AgentSession session)
    {
        if (session.StateBag.TryGetValue(StateKey, out JsonElement element) && element.ValueKind == JsonValueKind.Object)
        {
            try
            {
                AgentModeState? state = element.Deserialize<AgentModeState>(AgentJson.Options);
                if (state is not null)
                {
                    return Normalize(state.Mode) ?? ExecuteMode;
                }
            }
            catch (JsonException)
            {
                // 状态损坏时按默认模式处理。
            }
        }

        return ExecuteMode;
    }

    public static bool IsPlanMode(AgentSession session)
        => string.Equals(GetMode(session), PlanMode, StringComparison.Ordinal);

    /// <summary>受限模式：plan 与 readonly 都禁止副作用工具。</summary>
    public static bool IsRestrictedMode(AgentSession session)
        => GetMode(session) is PlanMode or ReadonlyMode;

    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        string mode = GetMode(context.Session);

        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                () => GetMode(context.Session),
                "get_agent_mode",
                "获取当前工作模式（readonly / plan / execute）。"),
            AIFunctionFactory.Create(
                (string mode) => this.SetMode(context.Session, mode),
                "set_agent_mode",
                "切换工作模式：readonly（只读）、plan（只分析、不写文件/不执行命令）或 execute（执行任务）。"),
        };

        return new ValueTask<AIContext>(new AIContext
        {
            Instructions = $"{DefaultInstructions}\n\n当前模式：{mode}",
            Tools = tools,
        });
    }

    private string SetMode(AgentSession session, string mode)
    {
        string? normalized = Normalize(mode);
        if (normalized is null)
        {
            return $"错误：未知模式 '{mode}'，可选：readonly / plan / execute。";
        }

        session.StateBag.SetValue(StateKey, new AgentModeState { Mode = normalized });
        return normalized switch
        {
            ReadonlyMode => "已切换到只读模式：只能查询与阅读，写文件/命令/脚本等副作用工具会被运行时拒绝。",
            PlanMode => "已切换到 plan 模式：只进行分析与只读操作，写文件/命令/脚本等有副作用的工具会被运行时拒绝。",
            _ => "已切换到 execute 模式：可以按计划执行有副作用的工具。",
        };
    }

    public static string? NormalizeMode(string? mode) => Normalize(mode ?? string.Empty);

    private static string? Normalize(string mode)
    {
        return mode.Trim().ToLowerInvariant() switch
        {
            "plan" or "计划" => PlanMode,
            "readonly" or "read-only" or "只读" => ReadonlyMode,
            "execute" or "exec" or "执行" => ExecuteMode,
            _ => null,
        };
    }
}
