using System.Runtime.CompilerServices;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Agent;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 流完整性回归：SSE 在收到 finish_reason 前断开时，必须报错并保留部分输出，
/// 不能把半截回答当作成功结果写回历史。
/// </summary>
public sealed class StreamIntegrityRegressionTests
{
    [Fact]
    public async Task StreamingWithoutFinishReason_ThrowsAndKeepsPartialText()
    {
        var sink = new RecordingSink();
        var agent = new ChatClientAgent(new TruncatedStreamClient(), new ChatClientAgentOptions
        {
            EnableCompaction = false,
            MaxIterations = 2,
        });
        var session = new AgentSession { SessionId = "stream" };

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(
                [ChatMessage.User("给我一个较长回答")], session, new AgentRunOptions { EventSink = sink }))
            {
            }
        });

        Assert.Contains(sink.OfType<WarningEvent>(), item => item.Message.Contains("结束标记", StringComparison.Ordinal));
        ChatMessage? partial = session.ChatHistory.LastOrDefault(message => message.Role == ChatRole.Assistant);
        Assert.NotNull(partial);
        Assert.Contains("半截回答", partial!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingWithFinishReason_CompletesNormally()
    {
        var sink = new RecordingSink();
        var agent = new ChatClientAgent(new FinishedStreamClient(), new ChatClientAgentOptions
        {
            EnableCompaction = false,
            MaxIterations = 2,
        });
        var session = new AgentSession { SessionId = "stream-ok" };

        await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(
            [ChatMessage.User("你好")], session, new AgentRunOptions { EventSink = sink }))
        {
        }

        Assert.DoesNotContain(sink.OfType<WarningEvent>(), item => item.Message.Contains("结束标记", StringComparison.Ordinal));
        Assert.Contains(session.ChatHistory, message => message.Role == ChatRole.Assistant && message.Text.Contains("正常回答"));
    }

    private sealed class TruncatedStreamClient : IChatClient
    {
        public string ProviderName => "truncated";

        public Task<ChatResponse> GetResponseAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var update = new ChatResponseUpdate { Role = ChatRole.Assistant };
            update.Contents.Add(new TextContent("半截回答"));
            yield return update;
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FinishedStreamClient : IChatClient
    {
        public string ProviderName => "finished";

        public Task<ChatResponse> GetResponseAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var update = new ChatResponseUpdate { Role = ChatRole.Assistant };
            update.Contents.Add(new TextContent("正常回答"));
            update.FinishReason = ChatFinishReason.Stop;
            yield return update;
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
