using System.Diagnostics;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Tools.Middleware;

namespace AgentHarness.Core.Tools;

public sealed class ToolInvokerOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);

    public int MaxResultChars { get; set; } = 32000;

    /// <summary>只读且并行安全工具的最大重试次数；有副作用工具不会自动重试。</summary>
    public int MaxRetries { get; set; }

    public IToolApprovalPolicy? ApprovalPolicy { get; set; }

    /// <summary>工具前后 hook（默认关闭，由宿主按配置装配）。</summary>
    public HookRunner? Hooks { get; set; }

    /// <summary>文件快照跟踪器（未通过会话服务注入时的兜底）。</summary>
    public IFileChangeTracker? FileChangeTracker { get; set; }

    /// <summary>
    /// 工具沙箱：注入到工具执行期服务，并用于守卫 <see cref="AITool.RequiresSandbox"/> 工具。
    /// 为空时命令/脚本类工具按各自默认实现执行（仍走 <see cref="IToolSandbox"/> 契约）。
    /// </summary>
    public IToolSandbox? Sandbox { get; set; }

    /// <summary>超长工具结果 spill 存储；为空表示只做内存截断（旧行为）。</summary>
    public ToolResultSpillStore? SpillStore { get; set; }
}

/// <summary>
/// 工具执行器：只做管道编排，具体阶段由 <see cref="IToolMiddleware"/> 按
/// <see cref="ToolMiddlewareOrder"/> 组成：校验 → 策略 → 审批 → 快照/hook → 沙箱 → 执行 → 投影。
/// 所有工具调用都必须经过它，保证安全边界与事件契约统一。
/// </summary>
public sealed class ToolInvoker
{
    private readonly IHarnessLogger _logger;
    private readonly ToolInvokerOptions _options;
    private readonly ToolMiddlewarePipeline _pipeline;

    public ToolInvoker(
        IHarnessLogger? logger = null,
        ToolInvokerOptions? options = null,
        IEnumerable<IToolMiddleware>? middlewares = null)
    {
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._options = options ?? new ToolInvokerOptions();
        this._pipeline = new ToolMiddlewarePipeline(middlewares ?? this.CreateDefaultMiddlewares());
    }

    /// <summary>当前管道（按 Order 排序），用于诊断与顺序断言。</summary>
    public IReadOnlyList<IToolMiddleware> Middlewares => this._pipeline.Middlewares;

    public async Task<FunctionResultContent> InvokeAsync(
        FunctionCallContent call,
        IReadOnlyList<AITool> tools,
        AgentSession session,
        IAgentEventSink sink,
        IToolApprovalPolicy? policyOverride = null,
        CancellationToken cancellationToken = default,
        AgentRunOptions? runOptions = null)
    {
        using Activity? activity = HarnessDiagnostics.Source.StartActivity("tool.call");
        activity?.SetTag("gen_ai.tool.name", call.Name);
        activity?.SetTag("gen_ai.tool.call_id", call.CallId);

        var context = new ToolExecutionContext
        {
            Call = call,
            Tools = tools,
            Session = session,
            Sink = sink,
            Options = this._options,
            Logger = this._logger,
            PolicyOverride = policyOverride,
            RunOptions = runOptions,
            CancellationToken = cancellationToken,
            Activity = activity,
            StartedTimestamp = Stopwatch.GetTimestamp(),
        };

        FunctionResultContent result = await this._pipeline
            .InvokeAsync(context, InvokeTerminalAsync, cancellationToken)
            .ConfigureAwait(false);

        // 自定义中间件误返回 null 时兜底，避免把 null 传给 Agent 循环导致空引用。
        return result ?? context.Result ?? new FunctionResultContent(
            call.CallId,
            call.Name,
            "错误：工具管道未产生结果。",
            isError: true);
    }

    /// <summary>管道终点：真正调用工具函数，只负责解包，不负责格式化与状态判断。</summary>
    private static async Task<FunctionResultContent> InvokeTerminalAsync(ToolExecutionContext context)
    {
        if (context.Function is null)
        {
            return new FunctionResultContent(context.Call.CallId, context.Call.Name, "错误：工具不可执行。", isError: true);
        }

        object? raw = await context.Function.InvokeAsync(context.Arguments, context.CancellationToken).ConfigureAwait(false);
        context.RawOutput = await ToolResultFormatter.UnwrapAsync(raw).ConfigureAwait(false);
        // 占位结果：真正的文本由投影阶段写入 context.ResultText 并由执行阶段收尾。
        return new FunctionResultContent(context.Call.CallId, context.Call.Name, string.Empty, isError: false);
    }

    private IReadOnlyList<IToolMiddleware> CreateDefaultMiddlewares() =>
    [
        new ToolValidationMiddleware(),
        new ToolPolicyMiddleware(),
        new ToolApprovalMiddleware(),
        new ToolSnapshotMiddleware(),
        new ToolSandboxMiddleware(),
        new ToolExecutionMiddleware(),
        new ToolResultProjectionMiddleware(this._options.SpillStore),
    ];
}
