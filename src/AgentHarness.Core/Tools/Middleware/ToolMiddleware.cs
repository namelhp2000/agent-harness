using System.Diagnostics;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Providers;

namespace AgentHarness.Core.Tools.Middleware;

/// <summary>
/// 工具执行中间件顺序表。顺序本身是契约：数字越小越靠外，可短路后续阶段。
/// 新增横切能力时在这里登记一个区间，而不是把逻辑塞回 <see cref="ToolInvoker"/>。
/// </summary>
public static class ToolMiddlewareOrder
{
    /// <summary>工具查找与参数归一化。</summary>
    public const int Validation = 100;

    /// <summary>运行模式（plan / readonly）与策略拒绝。</summary>
    public const int Policy = 200;

    /// <summary>人工/策略审批。</summary>
    public const int Approval = 300;

    /// <summary>pre_tool hook 与文件快照（before/after）。</summary>
    public const int Snapshot = 400;

    /// <summary>事件、超时、重试、异常到错误码的映射。</summary>
    public const int Execution = 500;

    /// <summary>结果格式化、截断与「错误：」文本分类。</summary>
    public const int Projection = 600;

    /// <summary>沙箱注入与「必须沙箱」守卫；位于执行之前，守卫拒绝时只产生一对事件。</summary>
    public const int Sandbox = 450;
}

/// <summary>工具执行中间件：可短路、可替换、可单测。</summary>
public interface IToolMiddleware
{
    /// <summary>中间件名，用于诊断与顺序断言。</summary>
    string Name { get; }

    /// <summary>执行顺序，见 <see cref="ToolMiddlewareOrder"/>。</summary>
    int Order { get; }

    Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate next,
        CancellationToken cancellationToken);
}

public delegate Task<FunctionResultContent> ToolMiddlewareDelegate(ToolExecutionContext context);

/// <summary>一次工具调用在管道中的可变状态；各阶段只读写自己负责的部分。</summary>
public sealed class ToolExecutionContext
{
    public required FunctionCallContent Call { get; init; }

    public required IReadOnlyList<AITool> Tools { get; init; }

    public required AgentSession Session { get; init; }

    public required IAgentEventSink Sink { get; init; }

    public required ToolInvokerOptions Options { get; init; }

    public required IHarnessLogger Logger { get; init; }

    public IToolApprovalPolicy? PolicyOverride { get; init; }

    public AgentRunOptions? RunOptions { get; init; }

    /// <summary>执行阶段会替换为「调用方取消 + 本次尝试超时」的链接令牌，下游统一使用它。</summary>
    public CancellationToken CancellationToken { get; set; }

    public Activity? Activity { get; init; }

    public long StartedTimestamp { get; init; }

    public AITool? Tool { get; set; }

    public AIFunction? Function { get; set; }

    public AIFunctionArguments Arguments { get; set; } = new();

    public string? PathArgument { get; set; }

    public HookRunner? Hooks { get; set; }

    public IFileChangeTracker? Tracker { get; set; }

    public bool TrackFile { get; set; }

    public Dictionary<string, string?>? HookPayload { get; set; }

    /// <summary>是否已经发出 tool_start；拒绝路径与执行路径都依赖它保证事件成对。</summary>
    public bool StartedEmitted { get; set; }

    public int Attempts { get; set; }

    /// <summary>终态结果的模型可见文本（已格式化、截断）。</summary>
    public string? ResultText { get; set; }

    public ToolCallStatus Status { get; set; } = ToolCallStatus.Succeeded;

    public bool Truncated { get; set; }

    public int ResultChars { get; set; }

    /// <summary>截断后模型实际看到的字符数（未截断时等于 ResultChars）。</summary>
    public int KeptChars { get; set; }

    /// <summary>截断原因：spill / result_limit / tool_capture / compaction；未截断为 null。</summary>
    public string? TruncationReason { get; set; }

    /// <summary>超长结果落盘后的引用标识（未落盘为 null），用于按标识回读。</summary>
    public string? SpillId { get; set; }

    /// <summary>工具函数的原始返回值，供投影阶段格式化。</summary>
    public object? RawOutput { get; set; }

    public FunctionResultContent? Result { get; set; }

    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(this.StartedTimestamp);
}

/// <summary>按 <see cref="IToolMiddleware.Order"/> 串成洋葱模型；短路由中间件自己返回结果完成。</summary>
public sealed class ToolMiddlewarePipeline
{
    private readonly IReadOnlyList<IToolMiddleware> _middlewares;

    public ToolMiddlewarePipeline(IEnumerable<IToolMiddleware> middlewares)
    {
        ArgumentNullException.ThrowIfNull(middlewares);
        this._middlewares = middlewares
            .OrderBy(middleware => middleware.Order)
            .ThenBy(middleware => middleware.Name, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<IToolMiddleware> Middlewares => this._middlewares;

    public Task<FunctionResultContent> InvokeAsync(
        ToolExecutionContext context,
        ToolMiddlewareDelegate terminal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(terminal);
        return this.InvokeAtAsync(0, context, terminal, cancellationToken);
    }

    private Task<FunctionResultContent> InvokeAtAsync(
        int index,
        ToolExecutionContext context,
        ToolMiddlewareDelegate terminal,
        CancellationToken cancellationToken)
    {
        if (index >= this._middlewares.Count)
        {
            return terminal(context);
        }

        return this._middlewares[index].InvokeAsync(
            context,
            nextContext => this.InvokeAtAsync(index + 1, nextContext, terminal, cancellationToken),
            cancellationToken);
    }
}
