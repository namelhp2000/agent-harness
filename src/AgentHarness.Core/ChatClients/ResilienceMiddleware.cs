using System.Diagnostics;
using System.Runtime.CompilerServices;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.ChatClients;

/// <summary>
/// 重试中间件：对 408/429/5xx 与超时做指数退避重试。这是 harness 稳定性能力的一部分。
/// 流式响应不做中途重试（已经输出给用户的内容无法撤回），只在建立连接阶段失败时重试。
/// </summary>
public sealed class RetryingChatClient : DelegatingChatClient
{
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly IHarnessLogger _logger;

    public RetryingChatClient(IChatClient innerClient, int maxRetries = 3, TimeSpan? baseDelay = null, IHarnessLogger? logger = null)
        : base(innerClient)
    {
        this._maxRetries = maxRetries;
        this._baseDelay = baseDelay ?? TimeSpan.FromSeconds(1);
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await this.InnerClient.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < this._maxRetries && IsTransient(ex, cancellationToken))
            {
                TimeSpan delay = TimeSpan.FromMilliseconds(this._baseDelay.TotalMilliseconds * Math.Pow(2, attempt));
                this._logger.Warn("retry", $"模型调用失败（第 {attempt + 1} 次），{delay.TotalSeconds:0.#}s 后重试：{ex.Message}");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        (IAsyncEnumerator<ChatResponseUpdate>? Enumerator, ChatResponseUpdate? First) start =
            await this.StartStreamWithRetryAsync(messages, options, cancellationToken).ConfigureAwait(false);

        if (start.Enumerator is null)
        {
            yield break;
        }

        IAsyncEnumerator<ChatResponseUpdate> enumerator = start.Enumerator;
        try
        {
            if (start.First is not null)
            {
                yield return start.First;
            }

            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<(IAsyncEnumerator<ChatResponseUpdate>? Enumerator, ChatResponseUpdate? First)> StartStreamWithRetryAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
            try
            {
                enumerator = this.InnerClient
                    .GetStreamingResponseAsync(messages, options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);

                bool hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
                if (!hasFirst)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                    return (null, null);
                }

                return (enumerator, enumerator.Current);
            }
            catch (Exception ex) when (attempt < this._maxRetries && IsTransient(ex, cancellationToken))
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                TimeSpan delay = TimeSpan.FromMilliseconds(this._baseDelay.TotalMilliseconds * Math.Pow(2, attempt));
                this._logger.Warn("retry", $"模型流式调用失败（第 {attempt + 1} 次），{delay.TotalSeconds:0.#}s 后重试：{ex.Message}");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
        }
    }

    private static bool IsTransient(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        return exception switch
        {
            ModelHttpException http => (int)http.StatusCode is 408 or 409 or 425 or 429 or >= 500,
            HttpRequestException => true,
            TaskCanceledException => true,
            IOException => true,
            _ => false,
        };
    }
}

/// <summary>日志中间件：记录每次模型调用的耗时、消息数、finish reason 与 token 消耗。</summary>
public sealed class LoggingChatClient : DelegatingChatClient
{
    private readonly IHarnessLogger _logger;

    public LoggingChatClient(IChatClient innerClient, IHarnessLogger? logger = null)
        : base(innerClient) => this._logger = logger ?? new ConsoleHarnessLogger();

    public override async Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        long start = Stopwatch.GetTimestamp();
        ChatResponse response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);

        this._logger.Debug(
            "chat",
            $"调用完成：messages={messages.Count} tools={options?.Tools.Count ?? 0} " +
            $"finish={response.FinishReason} tokens={response.Usage?.InputTokens}/{response.Usage?.OutputTokens} 耗时={elapsed.TotalMilliseconds:0}ms");

        return response;
    }
}

/// <summary>遥测中间件：生成 Activity，供 OpenTelemetry 等导出器消费（零依赖，仅 BCL）。</summary>
public sealed class TelemetryChatClient : DelegatingChatClient
{
    public static ActivitySource ActivitySource => HarnessDiagnostics.Source;

    private readonly string _providerName;

    public TelemetryChatClient(IChatClient innerClient)
        : base(innerClient) => this._providerName = innerClient.ProviderName;

    public override async Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using Activity? activity = ActivitySource.StartActivity("chat.completion", ActivityKind.Client);
        activity?.SetTag("gen_ai.system", this._providerName);
        activity?.SetTag("gen_ai.request.model", this._providerName);
        activity?.SetTag("gen_ai.request.message_count", messages.Count);
        activity?.SetTag("gen_ai.request.tool_count", options?.Tools.Count ?? 0);

        try
        {
            ChatResponse response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("gen_ai.response.finish_reason", response.FinishReason?.ToString());
            activity?.SetTag("gen_ai.usage.input_tokens", response.Usage?.InputTokens);
            activity?.SetTag("gen_ai.usage.output_tokens", response.Usage?.OutputTokens);
            return response;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }
}
