using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Abstractions.Agent;

/// <summary>注入到单次模型调用的上下文字段。</summary>
public sealed class AIContext
{
    public string? Instructions { get; set; }

    public IList<ChatMessage>? Messages { get; set; }

    public IList<AITool>? Tools { get; set; }
}

/// <summary>调用前上下文提供器的入参。</summary>
public sealed class InvokingContext
{
    public InvokingContext(AIAgent agent, AgentSession session, AIContext aiContext)
    {
        this.Agent = agent;
        this.Session = session;
        this.AIContext = aiContext;
    }

    public AIAgent Agent { get; }

    public AgentSession Session { get; }

    public AIContext AIContext { get; }
}

/// <summary>调用后上下文提供器的入参。</summary>
public sealed class InvokedContext
{
    public InvokedContext(AIAgent agent, AgentSession session, AIContext aiContext, IReadOnlyList<ChatMessage> requestMessages, AgentResponse response)
    {
        this.Agent = agent;
        this.Session = session;
        this.AIContext = aiContext;
        this.RequestMessages = requestMessages;
        this.Response = response;
    }

    public AIAgent Agent { get; }

    public AgentSession Session { get; }

    public AIContext AIContext { get; }

    public IReadOnlyList<ChatMessage> RequestMessages { get; }

    public AgentResponse Response { get; }
}

/// <summary>
/// 上下文提供器：harness 的核心扩展点（对应 agent-framework 的 AIContextProvider）。
/// 每次运行前注入指令 / 消息 / 工具，运行后可处理结果、更新自身状态。
/// </summary>
public abstract class AIContextProvider
{
    /// <summary>在会话状态袋中占用的键，用于冲突检测与诊断。</summary>
    public virtual IReadOnlyList<string> StateKeys => [this.GetType().Name];

    /// <summary>
    /// 是否为稳定上下文：稳定区放在系统提示最前面（跨轮不变，利于 provider 前缀缓存）；
    /// 动态上下文统一后置。默认 false，表示每轮可能变化的运行期上下文。
    /// </summary>
    public virtual bool IsStableContext => false;

    public ValueTask<AIContext> InvokingAsync(InvokingContext context, CancellationToken cancellationToken = default)
        => this.InvokingCoreAsync(context, cancellationToken);

    public ValueTask InvokedAsync(InvokedContext context, CancellationToken cancellationToken = default)
        => this.InvokedCoreAsync(context, cancellationToken);

    protected virtual ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
        => new(new AIContext());

    protected virtual ValueTask InvokedCoreAsync(InvokedContext context, CancellationToken cancellationToken = default)
        => default;
}
