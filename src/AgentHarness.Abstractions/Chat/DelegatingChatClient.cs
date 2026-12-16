namespace AgentHarness.Abstractions.Chat;

/// <summary>
/// 中间件式模型客户端基类：每次调用前后可插入逻辑（日志、重试、遥测、用量统计等）。
/// 这是 harness 的横切能力落点（对应 agent-framework 的 DelegatingChatClient / ChatClientBuilder）。
/// </summary>
public abstract class DelegatingChatClient : IChatClient
{
    protected DelegatingChatClient(IChatClient innerClient) => this.InnerClient = innerClient;

    protected IChatClient InnerClient { get; }

    public virtual string ProviderName => this.InnerClient.ProviderName;

    public virtual Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => this.InnerClient.GetResponseAsync(messages, options, cancellationToken);

    public virtual IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => this.InnerClient.GetStreamingResponseAsync(messages, options, cancellationToken);

    public virtual object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this)
            ? this
            : this.InnerClient.GetService(serviceType, serviceKey);

    public virtual void Dispose() => this.InnerClient.Dispose();
}

/// <summary>管道构建器：按注册顺序把中间件套在客户端外层。</summary>
public sealed class ChatClientBuilder
{
    private readonly List<Func<IChatClient, IChatClient>> _factories = [];

    public ChatClientBuilder(IChatClient innerClient) => this.InnerClient = innerClient;

    public IChatClient InnerClient { get; }

    public ChatClientBuilder Use(Func<IChatClient, IChatClient> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        this._factories.Add(factory);
        return this;
    }

    public IChatClient Build()
    {
        IChatClient client = this.InnerClient;
        for (int i = this._factories.Count - 1; i >= 0; i--)
        {
            client = this._factories[i](client);
        }

        return client;
    }
}
