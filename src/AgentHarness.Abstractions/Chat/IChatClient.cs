using System.Runtime.CompilerServices;

namespace AgentHarness.Abstractions.Chat;

/// <summary>
/// 模型客户端抽象。所有模型接入（OpenAI 兼容、Azure OpenAI、脚本化 Mock 等）都实现该接口，
/// 从而与上层 Agent / Harness 解耦（对应 agent-framework 中的 IChatClient）。
/// </summary>
public interface IChatClient : IDisposable
{
    string ProviderName { get; }

    Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>默认流式实现：退化为单次非流式调用，保证任意实现都能被流式消费。</summary>
    async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponse response = await this.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        var update = new ChatResponseUpdate
        {
            Role = response.Message.Role,
            FinishReason = response.FinishReason,
            Usage = response.Usage,
            ResponseId = response.ResponseId,
        };

        foreach (AIContent content in response.Message.Contents)
        {
            update.Contents.Add(content);
        }

        yield return update;
    }

    object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    void IDisposable.Dispose()
    {
    }
}

/// <summary>IChatClient 扩展。</summary>
public static class ChatClientExtensions
{
    public static TService? GetService<TService>(this IChatClient client)
        => (TService?)client.GetService(typeof(TService));

    /// <summary>把客户端包装进管道构建器。</summary>
    public static ChatClientBuilder AsBuilder(this IChatClient client) => new(client);
}
