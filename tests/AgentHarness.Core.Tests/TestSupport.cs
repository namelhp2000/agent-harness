using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tests;

/// <summary>按脚本返回模型的假客户端：每次调用弹出一个预置响应，便于确定性测试循环。</summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<Func<ChatResponse>> _script = new();

    public string ProviderName => "scripted";

    public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

    public List<ChatOptions?> RequestOptions { get; } = [];

    public int CallCount { get; private set; }

    public ScriptedChatClient ThenText(string text)
    {
        this._script.Enqueue(() => new ChatResponse(ChatMessage.Assistant(text), ChatFinishReason.Stop));
        return this;
    }

    public ScriptedChatClient ThenError(Exception error)
    {
        this._script.Enqueue(() => throw error);
        return this;
    }

    public ScriptedChatClient ThenToolCalls(params (string CallId, string Name, string Args)[] calls)
    {
        this._script.Enqueue(() =>
        {
            var message = new ChatMessage(ChatRole.Assistant);
            foreach ((string callId, string name, string args) in calls)
            {
                message.Contents.Add(new FunctionCallContent(
                    callId,
                    name,
                    JsonDocument.Parse(args).RootElement.Clone(),
                    args));
            }

            return new ChatResponse(message, ChatFinishReason.ToolCalls);
        });
        return this;
    }

    public Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.CallCount++;
        this.Requests.Add(messages.Select(message => message.Clone()).ToList());
        this.RequestOptions.Add(options);
        Func<ChatResponse> next = this._script.Count > 0
            ? this._script.Dequeue()
            : () => new ChatResponse(ChatMessage.Assistant("（脚本已用尽）"), ChatFinishReason.Stop);
        return Task.FromResult(next());
    }

    public void Dispose()
    {
    }
}

/// <summary>收集事件，供断言事件契约。</summary>
internal sealed class RecordingSink : IAgentEventSink
{
    private readonly List<AgentEvent> _events = [];

    public IReadOnlyList<AgentEvent> Events
    {
        get
        {
            lock (this._events)
            {
                return this._events.ToList();
            }
        }
    }

    public void Emit(AgentEvent agentEvent)
    {
        lock (this._events)
        {
            this._events.Add(agentEvent);
        }
    }

    public IReadOnlyList<T> OfType<T>()
        where T : AgentEvent => this.Events.OfType<T>().ToList();
}

/// <summary>静默日志：避免契约测试向 stderr 打印预期内的错误日志。</summary>
internal sealed class SilentLogger : IHarnessLogger
{
    public bool IsEnabled(HarnessLogLevel level) => false;

    public void Log(HarnessLogLevel level, string category, string message, Exception? exception = null)
    {
    }
}

/// <summary>测试用工具集与辅助方法。</summary>
internal static class TestTools
{
    public static FunctionCallContent Call(string name, string args = "{}", string? callId = null)
        => new(
            callId ?? "call_" + Guid.NewGuid().ToString("N")[..8],
            name,
            JsonDocument.Parse(args).RootElement.Clone(),
            args);

    public static AIFunction Echo(long delayMs = 0, string result = "ok")
        => new(
            "echo",
            "回显",
            JsonSchemaFactory.EmptyObjectSchema,
            async (_, cancellationToken) =>
            {
                if (delayMs > 0)
                {
                    await Task.Delay((int)delayMs, cancellationToken).ConfigureAwait(false);
                }

                return result;
            },
            parallelSafe: true,
            category: "test");

    public static AIFunction RequiresPath()
        => AIFunctionFactory.Create(
            (string path) => path,
            "needs_path",
            "需要 path 参数",
            category: "test");

    public static AIFunction Writer()
        => new(
            "write_note",
            "需要审批的写操作",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => new ValueTask<object?>("written"),
            requiresApproval: true,
            category: "file");

    public static AIFunction Throws(string message = "boom")
        => new(
            "broken",
            "抛异常",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => throw new InvalidOperationException(message),
            category: "test");

    public static AIFunction JsonFailure(string payload = "{\"ok\":false,\"error\":\"未找到后台任务 'x'。\"}")
        => new(
            "json_failure",
            "返回结构化失败",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => new ValueTask<object?>(payload),
            category: "test");

    public static AIFunction Slow(long delayMs)
        => new(
            "slow",
            "慢工具",
            JsonSchemaFactory.EmptyObjectSchema,
            async (_, cancellationToken) =>
            {
                await Task.Delay((int)delayMs, cancellationToken).ConfigureAwait(false);
                return "late";
            },
            parallelSafe: true,
            category: "test");
}
