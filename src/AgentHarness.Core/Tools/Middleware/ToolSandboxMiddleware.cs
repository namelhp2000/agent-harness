using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 沙箱阶段：为本次调用注入 <see cref="IToolSandbox"/>，并对「必须在沙箱中执行」的工具做可执行性守卫。
/// 没有沙箱实现时直接拒绝（SANDBOX_UNAVAILABLE），而不是悄悄退化成不受控的 Process.Start。
/// </summary>
public sealed class ToolSandboxMiddleware : IToolMiddleware
{
    public string Name => "sandbox";

    public int Order => ToolMiddlewareOrder.Sandbox;

    public Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        IToolSandbox? sandbox = context.Options.Sandbox ?? context.Session.GetService<IToolSandbox>();
        AITool? tool = context.Tool;

        if (tool is { RequiresSandbox: true } && sandbox is null)
        {
            return Task.FromResult(ToolCallEmitter.Reject(
                context,
                ToolCallStatus.SandboxUnavailable,
                $"错误：工具 '{tool.Name}' 需要在沙箱中执行，但宿主未提供 IToolSandbox 实现，本次调用已拒绝。" +
                "请让管理员配置沙箱后重试。",
                logMessage: $"工具 {tool.Name} 需要沙箱，但未配置 IToolSandbox。"));
        }

        if (sandbox is not null)
        {
            if (context.Arguments.Services is ToolInvocationServices services)
            {
                services.Add<IToolSandbox>(sandbox);
            }

            context.Activity?.SetTag("harness.sandbox", sandbox.Name);
        }

        return next(context);
    }
}
