using System.Text.Json;
using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Abstractions.Agent;

/// <summary>
/// 智能体抽象基类：所有 Agent（ChatClientAgent、装饰器、组合 Agent）都实现它。
/// 对应 agent-framework 的 AIAgent：统一 Run / RunStreaming / 会话创建与序列化入口。
/// </summary>
public abstract class AIAgent
{
    public virtual string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public virtual string? Name { get; set; }

    public virtual string? Description { get; set; }

    /// <summary>非流式运行。</summary>
    public abstract Task<AgentResponse> RunAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>流式运行。</summary>
    public abstract IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>创建新会话；同一 Agent 可创建多个会话以支持并发用户。</summary>
    public virtual ValueTask<AgentSession> CreateSessionAsync(CancellationToken cancellationToken = default)
        => new(new AgentSession());

    /// <summary>当前异步流程中的运行上下文（对应 agent-framework 的 <c>AIAgent.CurrentRunContext</c>）。</summary>
    private static readonly AsyncLocal<AgentRunContext?> CurrentContext = new();

    public static AgentRunContext? CurrentRunContext
    {
        get => CurrentContext.Value;
        protected set => CurrentContext.Value = value;
    }

    public virtual JsonElement SerializeSession(AgentSession session)
        => AgentSessionSerializer.Serialize(session);

    public virtual AgentSession DeserializeSession(JsonElement state)
        => AgentSessionSerializer.Deserialize(state);

    /// <summary>异步序列化入口：与 agent-framework 的 <c>SerializeSessionAsync</c> 对齐，便于存储层异步落盘。</summary>
    public virtual ValueTask<JsonElement> SerializeSessionAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<JsonElement>(this.SerializeSession(session));
    }

    /// <summary>异步反序列化入口；payload 版本高于当前实现时抛出 <see cref="JsonException"/>，避免静默丢字段。</summary>
    public virtual ValueTask<AgentSession> DeserializeSessionAsync(
        JsonElement state,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<AgentSession>(this.DeserializeSession(state));
    }

    public virtual object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>
    /// 建立一次运行的上下文作用域；释放时恢复外层上下文，支持嵌套运行（例如工具内部再次调用 Agent）。
    /// 派生类在 RunAsync / RunStreamingAsync 开始时调用。
    /// </summary>
    protected static IDisposable EnterRunContext(AgentRunContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        AgentRunContext? previous = CurrentContext.Value;
        CurrentContext.Value = context;
        return new RunContextScope(previous);
    }

    private sealed class RunContextScope(AgentRunContext? previous) : IDisposable
    {
        private AgentRunContext? _previous = previous;
        private bool _disposed;

        public void Dispose()
        {
            if (this._disposed)
            {
                return;
            }

            this._disposed = true;
            CurrentContext.Value = this._previous;
            this._previous = null;
        }
    }

    public TService? GetService<TService>(object? serviceKey = null)
        => (TService?)this.GetService(typeof(TService), serviceKey);

    /// <summary>便捷入口：单条用户文本。</summary>
    public Task<AgentResponse> RunAsync(string userText, AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default)
        => this.RunAsync([ChatMessage.User(userText)], session, options, cancellationToken);
}

/// <summary>装饰器基类：在不修改内部 Agent 的前提下叠加横切能力（日志、遥测、限流等）。</summary>
public abstract class DelegatingAIAgent : AIAgent
{
    protected DelegatingAIAgent(AIAgent innerAgent) => this.InnerAgent = innerAgent;

    protected AIAgent InnerAgent { get; }

    public override string Id
    {
        get => base.Id;
        set => base.Id = value;
    }

    public override string? Name
    {
        get => this.InnerAgent.Name;
        set => this.InnerAgent.Name = value;
    }

    public override Task<AgentResponse> RunAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
        => this.InnerAgent.RunAsync(messages, session, options, cancellationToken);

    public override IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
        => this.InnerAgent.RunStreamingAsync(messages, session, options, cancellationToken);

    public override ValueTask<AgentSession> CreateSessionAsync(CancellationToken cancellationToken = default)
        => this.InnerAgent.CreateSessionAsync(cancellationToken);

    public override JsonElement SerializeSession(AgentSession session) => this.InnerAgent.SerializeSession(session);

    public override AgentSession DeserializeSession(JsonElement state) => this.InnerAgent.DeserializeSession(state);

    public override object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this)
            ? this
            : this.InnerAgent.GetService(serviceType, serviceKey);

    public override ValueTask<JsonElement> SerializeSessionAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
        => this.InnerAgent.SerializeSessionAsync(session, jsonSerializerOptions, cancellationToken);

    public override ValueTask<AgentSession> DeserializeSessionAsync(
        JsonElement state,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
        => this.InnerAgent.DeserializeSessionAsync(state, jsonSerializerOptions, cancellationToken);
}

/// <summary>
/// 单次运行的上下文：工具与上下文提供器可通过 <see cref="AIAgent.CurrentRunContext"/> 读取当前会话/选项，
/// 无需把会话显式传给每个工具（对应 agent-framework 的 <c>AgentRunContext</c>）。
/// </summary>
public sealed class AgentRunContext
{
    public required AIAgent Agent { get; init; }

    public required AgentSession Session { get; init; }

    public AgentRunOptions? Options { get; init; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>运行级扩展数据，供中间件/工具传递诊断信息（不持久化）。</summary>
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>();
}

/// <summary>Agent 装饰器管道构建器。</summary>
public sealed class AIAgentBuilder
{
    private readonly List<Func<AIAgent, AIAgent>> _factories = [];

    public AIAgentBuilder(AIAgent innerAgent) => this.InnerAgent = innerAgent;

    public AIAgent InnerAgent { get; }

    public AIAgentBuilder Use(Func<AIAgent, AIAgent> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        this._factories.Add(factory);
        return this;
    }

    public AIAgent Build()
    {
        AIAgent agent = this.InnerAgent;
        for (int i = this._factories.Count - 1; i >= 0; i--)
        {
            agent = this._factories[i](agent);
        }

        return agent;
    }
}
