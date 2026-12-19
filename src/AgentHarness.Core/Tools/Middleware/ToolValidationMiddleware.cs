using System.Text.Json;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 第一阶段：工具查找与参数归一化。未知工具、不可执行工具、空工具名都在这里短路，
/// 下游（策略、审批、沙箱、执行）不会被调用。
/// </summary>
public sealed class ToolValidationMiddleware : IToolMiddleware
{
    public string Name => "validation";

    public int Order => ToolMiddlewareOrder.Validation;

    public Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        AITool? tool = context.Tools.FirstOrDefault(
            candidate => string.Equals(candidate.Name, context.Call.Name, StringComparison.OrdinalIgnoreCase));
        if (tool is null)
        {
            string available = string.Join(", ", context.Tools.Select(candidate => candidate.Name).Take(40));
            // 空工具名通常来自模型/网关的流式分片丢失 function.name：必须拒绝执行并给出可操作诊断，
            // 而不是当成普通未知工具静默失败（否则模型只会看到 ''，不知道如何纠正）。
            string message = string.IsNullOrWhiteSpace(context.Call.Name)
                ? $"错误：模型返回的工具调用缺少工具名（call_id={context.Call.CallId}），本次调用已拒绝执行。" +
                  $"请检查模型/网关的流式 tool_calls 分片是否丢失 function.name，并改用有效工具名重试。" +
                  $"可用工具：{available}"
                : $"错误：不存在名为 '{context.Call.Name}' 的工具，本次调用已拒绝执行。可用工具：{available}。" +
                  "请改用上述有效工具名重试，不要重复调用未知工具。";
            return Task.FromResult(ToolCallEmitter.Reject(
                context,
                ToolCallStatus.UnknownTool,
                message,
                logMessage: $"拒绝工具调用（call_id={context.Call.CallId}，name='{context.Call.Name}'）：工具名缺失或未知。"));
        }

        if (tool is not AIFunction function)
        {
            return Task.FromResult(ToolCallEmitter.Reject(
                context,
                ToolCallStatus.NotInvokable,
                $"错误：工具 '{context.Call.Name}' 不支持直接调用。"));
        }

        var arguments = new AIFunctionArguments();
        foreach (KeyValuePair<string, JsonElement> pair in context.Call.ParseArguments())
        {
            arguments[pair.Key] = pair.Value;
        }

        arguments.Raw = context.Call.Arguments;

        // 工具执行期服务：需要与用户交互的工具（ask_user）据此拿到会话、事件流与运行参数。
        arguments.Services = ToolInvocationServices.Create(
            context.Session,
            context.Sink,
            context.RunOptions,
            new ToolCallContext(context.Call.CallId, tool.Name));

        context.Tool = tool;
        context.Function = function;
        context.Arguments = arguments;
        context.PathArgument = ToolResultFormatter.TryGetString(arguments, "path");
        return next(context);
    }
}
