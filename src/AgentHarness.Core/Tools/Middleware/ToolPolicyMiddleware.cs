using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Providers;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>策略阶段：受限模式（plan / readonly）在运行时拒绝副作用工具，避免模型绕过模式约束。</summary>
public sealed class ToolPolicyMiddleware : IToolMiddleware
{
    public string Name => "policy";

    public int Order => ToolMiddlewareOrder.Policy;

    public Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        AITool? tool = context.Tool;
        if (tool is null || !tool.RequiresApproval || !AgentModeProvider.IsRestrictedMode(context.Session))
        {
            return next(context);
        }

        string mode = AgentModeProvider.GetMode(context.Session);
        string message = mode == AgentModeProvider.PlanMode
            ? $"错误：当前处于 plan 模式，工具 '{tool.Name}' 会被运行时拒绝。请先完成计划，并取得用户同意后调用 set_agent_mode 切换到 execute。"
            : $"错误：当前处于只读模式（readonly），工具 '{tool.Name}' 会被运行时拒绝。如确需修改，请让用户显式切换到 execute。";
        return Task.FromResult(ToolCallEmitter.Reject(context, ToolCallStatus.Rejected, message));
    }
}
