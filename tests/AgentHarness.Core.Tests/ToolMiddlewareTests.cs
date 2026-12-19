using System.Diagnostics;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;
using AgentHarness.Core.Tools.Middleware;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 工具中间件管道：顺序、短路、可替换，以及「必须沙箱」守卫。
/// 这些断言把中间件顺序变成可回归的契约，而不是只写在文档里。
/// </summary>
public sealed class ToolMiddlewareTests
{
    private static ToolExecutionContext CreateContext(
        string toolName = "echo",
        IReadOnlyList<AITool>? tools = null,
        ToolInvokerOptions? options = null,
        RecordingSink? sink = null)
        => new()
        {
            Call = TestTools.Call(toolName),
            Tools = tools ?? [TestTools.Echo()],
            Session = new AgentSession(),
            Sink = sink ?? new RecordingSink(),
            Options = options ?? new ToolInvokerOptions { ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools },
            Logger = new SilentLogger(),
            StartedTimestamp = Stopwatch.GetTimestamp(),
        };

    [Fact]
    public async Task Pipeline_RunsMiddlewareInOrderRegardlessOfRegistrationOrder()
    {
        var order = new List<string>();
        var pipeline = new ToolMiddlewarePipeline(
        [
            new RecordingMiddleware("third", 300, order),
            new RecordingMiddleware("first", 100, order),
            new RecordingMiddleware("second", 200, order),
        ]);

        await pipeline.InvokeAsync(CreateContext(), context =>
        {
            order.Add("terminal");
            return Task.FromResult(new FunctionResultContent(context.Call.CallId, context.Call.Name, "done", false));
        });

        Assert.Equal(["first", "second", "third", "terminal"], order);
    }

    [Fact]
    public async Task Pipeline_ShortCircuit_SkipsLaterStages()
    {
        var order = new List<string>();
        var pipeline = new ToolMiddlewarePipeline(
        [
            new RecordingMiddleware("outer", 100, order),
            new RecordingMiddleware("guard", 200, order, shortCircuit: true),
            new RecordingMiddleware("inner", 300, order),
        ]);

        FunctionResultContent result = await pipeline.InvokeAsync(CreateContext(), context =>
        {
            order.Add("terminal");
            return Task.FromResult(new FunctionResultContent(context.Call.CallId, context.Call.Name, "done", false));
        });

        Assert.Equal(["outer", "guard"], order);
        Assert.Equal("guard-short-circuit", result.Result);
    }

    [Fact]
    public void DefaultPipeline_MatchesDocumentedOrder()
    {
        var invoker = new ToolInvoker(new SilentLogger(), new ToolInvokerOptions());

        Assert.Equal(
            ["validation", "policy", "approval", "snapshot", "sandbox", "execution", "projection"],
            invoker.Middlewares.Select(middleware => middleware.Name));
    }

    [Fact]
    public async Task UnknownTool_SkipsApprovalAndExecution()
    {
        AIFunction tool = TestTools.Echo();
        var sink = new RecordingSink();
        var invoker = new ToolInvoker(new SilentLogger(), new ToolInvokerOptions
        {
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
        });

        FunctionResultContent result = await invoker.InvokeAsync(
            TestTools.Call("does_not_exist"),
            [tool],
            new AgentSession(),
            sink);

        Assert.True(result.IsError);
        Assert.Empty(sink.OfType<ApprovalRequestedEvent>());
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.UnknownTool, completed.Status);
    }

    [Fact]
    public async Task ApprovalDenied_DoesNotReachSandboxOrFunction()
    {
        var sandbox = new CountingSandbox();
        var functionCalls = 0;
        AIFunction tool = new(
            "sandboxed_write",
            "需要沙箱的写操作",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                functionCalls++;
                return new ValueTask<object?>("written");
            },
            requiresApproval: true,
            category: "shell",
            requiresSandbox: true);

        var sink = new RecordingSink();
        var invoker = new ToolInvoker(new SilentLogger(), new ToolInvokerOptions
        {
            ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools,
            Sandbox = sandbox,
        });

        FunctionResultContent result = await invoker.InvokeAsync(
            TestTools.Call("sandboxed_write"),
            [tool],
            new AgentSession(),
            sink);

        Assert.True(result.IsError);
        Assert.Equal(0, functionCalls);
        Assert.Equal(0, sandbox.Calls);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.Denied, completed.Status);
    }

    [Fact]
    public async Task SandboxTool_WithoutSandbox_IsRejectedWithStableCode()
    {
        var sink = new RecordingSink();
        var functionCalls = 0;
        AIFunction tool = new(
            "sandboxed_tool",
            "必须沙箱",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                functionCalls++;
                return new ValueTask<object?>("ok");
            },
            category: "shell",
            requiresSandbox: true);

        var invoker = new ToolInvoker(new SilentLogger(), new ToolInvokerOptions
        {
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
        });

        FunctionResultContent result = await invoker.InvokeAsync(
            TestTools.Call("sandboxed_tool"),
            [tool],
            new AgentSession(),
            sink);

        Assert.True(result.IsError);
        Assert.Contains("沙箱", result.Result, StringComparison.Ordinal);
        Assert.Equal(0, functionCalls);
        ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
        Assert.Equal(ToolCallStatus.SandboxUnavailable, completed.Status);
        Assert.Equal(ToolErrorCodes.SandboxUnavailable, completed.ErrorCode);
    }

    [Fact]
    public async Task Sandbox_IsInjectedIntoToolServices()
    {
        var sandbox = new CountingSandbox();
        IToolSandbox? seen = null;
        AIFunction tool = new(
            "sandboxed_tool",
            "读取沙箱服务",
            JsonSchemaFactory.EmptyObjectSchema,
            (arguments, _) =>
            {
                seen = arguments.Services?.GetService(typeof(IToolSandbox)) as IToolSandbox;
                return new ValueTask<object?>("ok");
            },
            category: "shell",
            requiresSandbox: true);

        var invoker = new ToolInvoker(new SilentLogger(), new ToolInvokerOptions
        {
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
            Sandbox = sandbox,
        });

        FunctionResultContent result = await invoker.InvokeAsync(
            TestTools.Call("sandboxed_tool"),
            [tool],
            new AgentSession(),
            new RecordingSink());

        Assert.False(result.IsError);
        Assert.Same(sandbox, seen);
    }

    [Fact]
    public async Task ConcurrentInvocations_ProducePairedEvents()
    {
        var sink = new RecordingSink();
        var invoker = new ToolInvoker(new SilentLogger(), new ToolInvokerOptions
        {
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
        });

        FunctionResultContent[] results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            invoker.InvokeAsync(TestTools.Call("echo"), [TestTools.Echo()], new AgentSession(), sink)));

        Assert.All(results, result => Assert.False(result.IsError));
        Assert.Equal(20, sink.OfType<ToolCallStartedEvent>().Count);
        Assert.Equal(20, sink.OfType<ToolCallCompletedEvent>().Count);
        Assert.All(sink.OfType<ToolCallCompletedEvent>(), completed => Assert.Equal(ToolErrorCodes.None, completed.ErrorCode));
    }

    private sealed class RecordingMiddleware : IToolMiddleware
    {
        private readonly List<string> _order;
        private readonly bool _shortCircuit;

        public RecordingMiddleware(string name, int order, List<string> order_, bool shortCircuit = false)
        {
            this.Name = name;
            this.Order = order;
            this._order = order_;
            this._shortCircuit = shortCircuit;
        }

        public string Name { get; }

        public int Order { get; }

        public Task<FunctionResultContent> InvokeAsync(
            ToolExecutionContext context,
            ToolMiddlewareDelegate next,
            CancellationToken cancellationToken)
        {
            this._order.Add(this.Name);
            if (this._shortCircuit)
            {
                return Task.FromResult(new FunctionResultContent(
                    context.Call.CallId,
                    context.Call.Name,
                    "guard-short-circuit",
                    isError: false));
            }

            return next(context);
        }
    }

    private sealed class CountingSandbox : IToolSandbox
    {
        private int _calls;

        public string Name => "counting";

        public int Calls => this._calls;

        public Task<ToolSandboxResult> ExecuteAsync(ToolSandboxRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref this._calls);
            return Task.FromResult(new ToolSandboxResult { Started = true, ExitCode = 0 });
        }
    }
}
