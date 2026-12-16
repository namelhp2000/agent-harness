using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Abstractions.Tools;

/// <summary>审批请求。</summary>
public sealed record ToolApprovalRequest(
    string CallId,
    AITool Tool,
    AIFunctionArguments Arguments,
    string ArgumentsJson,
    AgentSession? Session);

public enum ToolApprovalDecision
{
    Approve,
    Deny,
}

/// <summary>工具审批策略：harness 的安全边界（写文件、执行命令、运行技能脚本等都会被拦在这里）。</summary>
public interface IToolApprovalPolicy
{
    ValueTask<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default);
}

/// <summary>审批模式。</summary>
public enum ApprovalMode
{
    /// <summary>只读工具自动放行，有副作用的工具需要确认（默认）。</summary>
    ReadOnly,

    /// <summary>全部放行（无人值守）。</summary>
    ApproveAll,

    /// <summary>只允许只读工具，其余直接拒绝（严格模式）。</summary>
    DenyAll,
}

/// <summary>基于模式的审批策略；交互式确认通过 <see cref="ConfirmationCallback"/> 注入。</summary>
public sealed class PolicyToolApprovalPolicy : IToolApprovalPolicy
{
    private readonly Func<ToolApprovalRequest, CancellationToken, ValueTask<bool>>? _confirmationCallback;

    public PolicyToolApprovalPolicy(
        ApprovalMode mode = ApprovalMode.ReadOnly,
        Func<ToolApprovalRequest, CancellationToken, ValueTask<bool>>? confirmationCallback = null,
        ApprovalRuleSet? rules = null)
    {
        this.Mode = mode;
        this._confirmationCallback = confirmationCallback;
        this.Rules = rules ?? new ApprovalRuleSet();
    }

    public ApprovalMode Mode { get; set; }

    public ApprovalRuleSet Rules { get; }

    public async ValueTask<ToolApprovalDecision> EvaluateAsync(ToolApprovalRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.Tool.RequiresApproval)
        {
            return ToolApprovalDecision.Approve;
        }

        ToolApprovalDecision? ruleDecision = this.Rules.Evaluate(request.Tool);
        if (ruleDecision is not null)
        {
            return ruleDecision.Value;
        }

        switch (this.Mode)
        {
            case ApprovalMode.ApproveAll:
                return ToolApprovalDecision.Approve;
            case ApprovalMode.DenyAll:
                return ToolApprovalDecision.Deny;
            default:
                if (this._confirmationCallback is null)
                {
                    return ToolApprovalDecision.Deny;
                }

                bool approved = await this._confirmationCallback(request, cancellationToken).ConfigureAwait(false);
                return approved ? ToolApprovalDecision.Approve : ToolApprovalDecision.Deny;
        }
    }

    public static PolicyToolApprovalPolicy DenyAllTools { get; } = new(ApprovalMode.DenyAll);
}
