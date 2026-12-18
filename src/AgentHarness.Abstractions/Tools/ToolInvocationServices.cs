using AgentHarness.Abstractions.Agent;

namespace AgentHarness.Abstractions.Tools;

/// <summary>
/// 工具执行期可用的服务容器：由 ToolInvoker 在调用工具前注入会话、事件接收器与运行参数，
/// 让需要「和用户交互」的工具（如 ask_user）拿到运行上下文，而不是依赖全局状态。
/// </summary>
public sealed class ToolInvocationServices : IServiceProvider
{
    private readonly Dictionary<Type, object> _services = [];

    public ToolInvocationServices Add(Type type, object instance)
    {
        this._services[type] = instance;
        return this;
    }

    public ToolInvocationServices Add<T>(T instance)
        where T : class
        => this.Add(typeof(T), instance);

    public object? GetService(Type serviceType)
    {
        foreach ((Type type, object instance) in this._services)
        {
            if (serviceType.IsInstanceOfType(instance))
            {
                return instance;
            }
        }

        return null;
    }

    /// <summary>用当前会话与运行参数构造服务容器；未启用的服务不注册。</summary>
    public static ToolInvocationServices Create(
        AgentSession session,
        IAgentEventSink sink,
        AgentRunOptions? runOptions)
    {
        var services = new ToolInvocationServices()
            .Add(session)
            .Add(sink);

        if (runOptions?.Elicitation?.Broker is { } broker)
        {
            services.Add<IElicitationBroker>(broker);
        }

        if (runOptions?.Elicitation is { } elicitation)
        {
            services.Add(elicitation);
        }

        return services;
    }
}
