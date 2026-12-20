using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 审批阶段：为需要审批的工具发起 approval_required / approval_decided 事件，
/// 拒绝时走统一收尾（而不是让宿主自己合成卡片）。
/// </summary>
public sealed class ToolApprovalMiddleware : IToolMiddleware
{
    public string Name => "approval";

    public int Order => ToolMiddlewareOrder.Approval;

    public async Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        AITool? tool = context.Tool;
        if (tool is null || !tool.RequiresApproval)
        {
            return await next(context).ConfigureAwait(false);
        }

        IToolApprovalPolicy policy = context.PolicyOverride
            ?? context.Session.GetService<IToolApprovalPolicy>()
            ?? context.Options.ApprovalPolicy
            ?? PolicyToolApprovalPolicy.DenyAllTools;

        context.Sink.Emit(new ApprovalRequestedEvent(context.Call.CallId, tool.Name, context.Call.RawArguments));
        ToolApprovalDecision decision;
        // 等待人工审批期间暂停运行预算：审批耗时属于“等用户”，不应吃掉单轮处理时间。
        IDisposable? waitScope = context.Session.GetService<UserWaitClock>()?.Pause();
        try
        {
            decision = await policy
                .EvaluateAsync(
                    new ToolApprovalRequest(context.Call.CallId, tool, context.Arguments, context.Call.RawArguments, context.Session),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            decision = ToolApprovalDecision.Deny;
            context.Logger.Warn("tool", $"审批策略异常，按拒绝处理：{ex.Message}");
        }
        finally
        {
            waitScope?.Dispose();
        }

        context.Sink.Emit(new ApprovalDecidedEvent(tool.Name, decision == ToolApprovalDecision.Approve));
        context.Activity?.SetTag("harness.approval.decision", decision.ToString());
        if (decision == ToolApprovalDecision.Approve)
        {
            return await next(context).ConfigureAwait(false);
        }

        context.Logger.Info("tool", $"工具 {tool.Name} 被审批策略拒绝");
        // 拒绝同样是「一次完整的工具结果」：统一出 started/completed 两张卡片，
        // 宿主不再需要自己在 ApprovalDecided 上合成卡片（曾经导致事件与卡片语义重复）。
        return ToolCallEmitter.Reject(
            context,
            ToolCallStatus.Denied,
            "错误：该工具调用需要用户审批，但被拒绝。请不要重复尝试，改为向用户说明需要授权或选择只读方案。",
            preview: "审批被拒绝，工具未执行。");
    }
}
