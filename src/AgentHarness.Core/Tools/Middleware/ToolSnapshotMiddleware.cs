using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 快照与 hook 阶段：执行前触发 pre_tool 并记录文件快照（before），执行后记录快照（after）并触发 post_tool。
/// hook 中止会短路后续阶段；执行阶段抛出的异常（含取消）不会触发 post_tool。
/// </summary>
public sealed class ToolSnapshotMiddleware : IToolMiddleware
{
    public string Name => "snapshot";

    public int Order => ToolMiddlewareOrder.Snapshot;

    public async Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken)
    {
        AITool? tool = context.Tool;
        if (tool is null)
        {
            return await next(context).ConfigureAwait(false);
        }

        HookRunner? hooks = context.Options.Hooks is { Enabled: true } runner ? runner : null;
        IFileChangeTracker? tracker = context.Session.GetService<IFileChangeTracker>() ?? context.Options.FileChangeTracker;
        bool trackFile = tracker is not null &&
                         context.PathArgument is not null &&
                         FileChangeTracker.IsMutatingTool(tool.Name);
        Dictionary<string, string?>? payload = hooks is null
            ? null
            : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["tool"] = context.Call.Name,
                ["args"] = context.Call.RawArguments,
                ["session_id"] = context.Session.SessionId,
            };

        context.Hooks = hooks;
        context.Tracker = tracker;
        context.TrackFile = trackFile;
        context.HookPayload = payload;

        if (hooks is not null && payload is not null)
        {
            try
            {
                await hooks.RunAsync("pre_tool", payload, cancellationToken).ConfigureAwait(false);
            }
            catch (HookAbortedException ex)
            {
                return ToolCallEmitter.Reject(context, ToolCallStatus.HookAborted, "错误：" + ex.Message);
            }
        }

        if (trackFile)
        {
            try
            {
                await tracker!.CaptureBeforeAsync(tool.Name, context.PathArgument!, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Logger.Warn("tool", $"记录 {tool.Name} 的文件快照失败：{ex.Message}");
            }
        }

        FunctionResultContent result = await next(context).ConfigureAwait(false);
        await this.CompleteAsync(context, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>执行后收尾：记录文件快照（after）并触发 post_tool hook。</summary>
    private async Task CompleteAsync(
        ToolExecutionContext context,
        FunctionResultContent result,
        CancellationToken cancellationToken)
    {
        AITool? tool = context.Tool;
        if (tool is null)
        {
            return;
        }

        if (context.TrackFile && context.Tracker is not null && context.PathArgument is not null)
        {
            try
            {
                await context.Tracker
                    .CaptureAfterAsync(tool.Name, context.PathArgument, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.Logger.Warn("tool", $"记录 {tool.Name} 的写后快照失败：{ex.Message}");
            }
        }

        if (context.Hooks is null)
        {
            return;
        }

        var post = context.HookPayload is null
            ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string?>(context.HookPayload, StringComparer.OrdinalIgnoreCase);
        post["ok"] = result.IsError ? "false" : "true";
        post["result"] = result.Result.Length <= 500 ? result.Result : result.Result[..500] + "…";
        try
        {
            await context.Hooks.RunAsync("post_tool", post, cancellationToken).ConfigureAwait(false);
        }
        catch (HookAbortedException ex)
        {
            // 工具已经执行完毕，post 阶段无法回滚，只记录审计并提示。
            context.Logger.Warn("hook", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warn("hook", $"post_tool hook 执行异常：{ex.Message}");
        }
    }
}
