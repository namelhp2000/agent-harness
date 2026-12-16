using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.ChatClients;

/// <summary>OpenAI 兼容接口配置。密钥只从环境变量注入，绝不写入配置文件。</summary>
public sealed class OpenAiCompatibleOptions
{
    /// <summary>openai（/v1/chat/completions）或 azure-openai（部署名 + api-version）。</summary>
    public string Provider { get; set; } = "openai";

    public string Model { get; set; } = "gpt-4o-mini";

    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    public string? ApiKey { get; set; }

    public string? ApiVersion { get; set; } = "2024-10-21";

    public string? Organization { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(3);

    public Dictionary<string, string> ExtraHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// OpenAI Chat Completions 兼容客户端：支持 OpenAI、Azure OpenAI、DeepSeek、Moonshot、Ollama 等
/// 任意提供 /v1/chat/completions 协议的服务，包含工具调用与 SSE 流式解析。
/// </summary>
public sealed class OpenAiCompatibleChatClient : IChatClient
{
    private readonly OpenAiCompatibleOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IHarnessLogger _logger;

    public OpenAiCompatibleChatClient(OpenAiCompatibleOptions options, IHarnessLogger? logger = null, HttpClient? httpClient = null)
    {
        this._options = options ?? throw new ArgumentNullException(nameof(options));
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._ownsHttpClient = httpClient is null;
        this._httpClient = httpClient ?? new HttpClient { Timeout = options.Timeout };
        this._httpClient.Timeout = options.Timeout;
    }

    public string ProviderName => $"openai-compatible({this._options.Provider}:{this._options.Model})";

    public async Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using HttpRequestMessage request = this.BuildRequest(messages, options, stream: false);
        using HttpResponseMessage response = await this.SendAsync(request, cancellationToken).ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ModelHttpException(
                $"模型服务返回 {(int)response.StatusCode} {response.ReasonPhrase}：{Truncate(body, 800)}",
                response.StatusCode);
        }

        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement root = document.RootElement;
        JsonElement choice = root.GetProperty("choices")[0];
        JsonElement message = choice.GetProperty("message");

        var result = new ChatMessage(ChatRole.Assistant);
        if (message.TryGetProperty("content", out JsonElement contentElement) && contentElement.ValueKind == JsonValueKind.String)
        {
            string? text = contentElement.GetString();
            if (!string.IsNullOrEmpty(text))
            {
                result.Contents.Add(new TextContent(text));
            }
        }

        if (message.TryGetProperty("tool_calls", out JsonElement toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement toolCall in toolCalls.EnumerateArray())
            {
                JsonElement function = toolCall.GetProperty("function");
                string callId = toolCall.TryGetProperty("id", out JsonElement id) ? id.GetString() ?? string.Empty : string.Empty;
                string name = function.TryGetProperty("name", out JsonElement nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
                string rawArgs = function.TryGetProperty("arguments", out JsonElement argsElement)
                    ? argsElement.ValueKind == JsonValueKind.String ? argsElement.GetString() ?? "{}" : argsElement.GetRawText()
                    : "{}";

                result.Contents.Add(new FunctionCallContent(callId, name, ParseArguments(rawArgs), rawArgs));
            }
        }

        string? finishText = choice.TryGetProperty("finish_reason", out JsonElement finish) && finish.ValueKind == JsonValueKind.String
            ? finish.GetString()
            : null;

        ChatFinishReason? finishReason = finishText switch
        {
            "stop" => ChatFinishReason.Stop,
            "length" => ChatFinishReason.Length,
            "tool_calls" => ChatFinishReason.ToolCalls,
            "content_filter" => ChatFinishReason.ContentFilter,
            _ => result.HasFunctionCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
        };

        UsageDetails? usage = ParseUsage(root);
        string? responseId = root.TryGetProperty("id", out JsonElement idElement) ? idElement.GetString() : null;

        this._logger.Debug("model", $"非流式响应完成，finish={finishReason}，tokens={usage?.InputTokens}/{usage?.OutputTokens}");
        return new ChatResponse(result, finishReason, usage, responseId);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using HttpRequestMessage request = this.BuildRequest(messages, options, stream: true);
        using HttpResponseMessage response = await this.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new ModelHttpException(
                $"模型服务返回 {(int)response.StatusCode} {response.ReasonPhrase}：{Truncate(errorBody, 800)}",
                response.StatusCode);
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var toolCallAccumulator = new Dictionary<int, (string Id, string Name, StringBuilder Arguments)>();
        ChatFinishReason? finishReason = null;
        UsageDetails? usage = null;
        string? responseId = null;

        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0 || line[0] == ':')
            {
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string payload = line["data:".Length..].Trim();
            if (payload.Length == 0)
            {
                continue;
            }

            if (payload == "[DONE]")
            {
                break;
            }

            // 兼容代理/Ollama 等实现偶尔发送的非 JSON 保活分片：跳过而不是中断整轮输出。
            if (!TryParseStreamChunk(payload, out JsonElement root))
            {
                this._logger.Debug("model", "忽略无法解析的流式分片。");
                continue;
            }
            responseId ??= root.TryGetProperty("id", out JsonElement idElement) ? idElement.GetString() : null;
            usage ??= ParseUsage(root);

            if (!root.TryGetProperty("choices", out JsonElement choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                continue;
            }

            JsonElement choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out JsonElement finish) && finish.ValueKind == JsonValueKind.String)
            {
                finishReason = finish.GetString() switch
                {
                    "stop" => ChatFinishReason.Stop,
                    "length" => ChatFinishReason.Length,
                    "tool_calls" => ChatFinishReason.ToolCalls,
                    "content_filter" => ChatFinishReason.ContentFilter,
                    _ => finishReason,
                };
            }

            if (!choice.TryGetProperty("delta", out JsonElement delta))
            {
                continue;
            }

            if (delta.TryGetProperty("content", out JsonElement contentElement) && contentElement.ValueKind == JsonValueKind.String)
            {
                string? text = contentElement.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    var update = new ChatResponseUpdate { FinishReason = null, ResponseId = responseId };
                    update.Contents.Add(new TextContent(text));
                    yield return update;
                }
            }

            if (delta.TryGetProperty("tool_calls", out JsonElement toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement toolCall in toolCalls.EnumerateArray())
                {
                    int index = toolCall.TryGetProperty("index", out JsonElement indexElement) ? indexElement.GetInt32() : 0;
                    if (!toolCallAccumulator.TryGetValue(index, out (string Id, string Name, StringBuilder Arguments) entry))
                    {
                        entry = (string.Empty, string.Empty, new StringBuilder());
                    }

                    if (toolCall.TryGetProperty("id", out JsonElement toolCallId) && toolCallId.ValueKind == JsonValueKind.String)
                    {
                        entry.Id = toolCallId.GetString() ?? entry.Id;
                    }

                    if (toolCall.TryGetProperty("function", out JsonElement function))
                    {
                        if (function.TryGetProperty("name", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String)
                        {
                            entry.Name = nameElement.GetString() ?? entry.Name;
                        }

                        if (function.TryGetProperty("arguments", out JsonElement argsElement) && argsElement.ValueKind == JsonValueKind.String)
                        {
                            entry.Arguments.Append(argsElement.GetString());
                        }
                    }

                    toolCallAccumulator[index] = entry;
                }
            }
        }

        if (toolCallAccumulator.Count > 0)
        {
            var finalUpdate = new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls, ResponseId = responseId, Usage = usage };
            foreach (KeyValuePair<int, (string Id, string Name, StringBuilder Arguments)> entry in toolCallAccumulator.OrderBy(kvp => kvp.Key))
            {
                string rawArguments = entry.Value.Arguments.ToString();
                finalUpdate.Contents.Add(new FunctionCallContent(
                    entry.Value.Id,
                    entry.Value.Name,
                    ParseArguments(rawArguments),
                    rawArguments));
            }

            yield return finalUpdate;
            finishReason ??= ChatFinishReason.ToolCalls;
        }
        else
        {
            yield return new ChatResponseUpdate
            {
                FinishReason = finishReason,
                Usage = usage,
                ResponseId = responseId,
            };
        }
    }

    public void Dispose()
    {
        if (this._ownsHttpClient)
        {
            this._httpClient.Dispose();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await this._httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelConnectionException(
                this.BuildConnectionError(request.RequestUri, "请求超时", "可调大 model.timeoutSeconds 或确认服务是否过载"),
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ModelConnectionException(this.BuildConnectionError(request.RequestUri, ex.Message, null), ex);
        }
    }

    private string BuildConnectionError(Uri? endpoint, string reason, string? extra)
    {
        string hint = this._options.Provider switch
        {
            "ollama" =>
                "请确认 Ollama 已启动（ollama serve）且模型已拉取（ollama pull " + this._options.Model + "）；" +
                "默认 OpenAI 兼容地址为 http://localhost:11434/v1。",
            "azure-openai" =>
                "请检查 AZURE_OPENAI_ENDPOINT、apiVersion 与部署名是否匹配。",
            "deepseek" =>
                "请检查 baseUrl 是否为 https://api.deepseek.com/v1 以及网络连通性。",
            _ =>
                "请检查 baseUrl、网络与代理设置。",
        };

        string suffix = string.IsNullOrWhiteSpace(extra) ? string.Empty : $"；{extra}";
        return $"无法连接模型服务 {endpoint}（{this._options.Provider}/{this._options.Model}）：{reason}。{hint}{suffix}";
    }

    private HttpRequestMessage BuildRequest(IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        string url = this.BuildUrl();
        var request = new HttpRequestMessage(HttpMethod.Post, url);

        if (string.Equals(this._options.Provider, "azure-openai", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("api-key", this._options.ApiKey ?? string.Empty);
        }
        else if (!string.IsNullOrEmpty(this._options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", this._options.ApiKey);
        }

        if (!string.IsNullOrEmpty(this._options.Organization))
        {
            request.Headers.TryAddWithoutValidation("OpenAI-Organization", this._options.Organization);
        }

        foreach (KeyValuePair<string, string> header in this._options.ExtraHeaders)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        JsonObject body = this.BuildBody(messages, options, stream);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        this._logger.Debug("model", $"POST {url}，messages={messages.Count}，stream={stream}");
        return request;
    }

    private string BuildUrl()
    {
        string baseUrl = this._options.BaseUrl.TrimEnd('/');
        return string.Equals(this._options.Provider, "azure-openai", StringComparison.OrdinalIgnoreCase)
            ? $"{baseUrl}/openai/deployments/{this._options.Model}/chat/completions?api-version={this._options.ApiVersion}"
            : $"{baseUrl}/chat/completions";
    }

    private JsonObject BuildBody(IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var body = new JsonObject
        {
            ["model"] = this._options.Model,
            ["messages"] = ConvertMessages(messages, options?.Instructions),
            ["stream"] = stream,
        };

        if (stream)
        {
            body["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        IList<AITool> tools = options?.Tools ?? new List<AITool>();
        if (tools.Count > 0)
        {
            var toolArray = new JsonArray();
            foreach (AITool tool in tools)
            {
                toolArray.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description ?? tool.Name,
                        ["parameters"] = JsonNode.Parse(tool.JsonSchema.GetRawText()),
                    },
                });
            }

            body["tools"] = toolArray;
            body["tool_choice"] = options?.ToolChoice ?? "auto";
        }

        if (options?.Temperature is float temperature)
        {
            body["temperature"] = temperature;
        }

        if (options?.MaxOutputTokens is int maxTokens)
        {
            body["max_tokens"] = maxTokens;
        }

        if (options?.StopSequences is { Count: > 0 } stops)
        {
            var stopArray = new JsonArray();
            foreach (string stop in stops)
            {
                stopArray.Add(stop);
            }

            body["stop"] = stopArray;
        }

        return body;
    }

    private static JsonArray ConvertMessages(IReadOnlyList<ChatMessage> messages, string? instructions)
    {
        var array = new JsonArray();

        if (!string.IsNullOrWhiteSpace(instructions))
        {
            array.Add(new JsonObject { ["role"] = "system", ["content"] = instructions });
        }

        foreach (ChatMessage message in messages)
        {
            switch (message.Role)
            {
                case ChatRole.System:
                    array.Add(new JsonObject { ["role"] = "system", ["content"] = message.Text });
                    break;

                case ChatRole.User:
                    array.Add(new JsonObject { ["role"] = "user", ["content"] = message.Text });
                    break;

                case ChatRole.Assistant:
                {
                    var node = new JsonObject { ["role"] = "assistant" };
                    string text = message.Text;
                    node["content"] = string.IsNullOrEmpty(text) ? null : text;

                    List<FunctionCallContent> calls = message.FunctionCalls.ToList();
                    if (calls.Count > 0)
                    {
                        var callArray = new JsonArray();
                        foreach (FunctionCallContent call in calls)
                        {
                            callArray.Add(new JsonObject
                            {
                                ["id"] = call.CallId,
                                ["type"] = "function",
                                ["function"] = new JsonObject
                                {
                                    ["name"] = call.Name,
                                    ["arguments"] = call.RawArguments,
                                },
                            });
                        }

                        node["tool_calls"] = callArray;
                    }

                    array.Add(node);
                    break;
                }

                case ChatRole.Tool:
                {
                    foreach (FunctionResultContent result in message.FunctionResults)
                    {
                        array.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = result.CallId,
                            ["content"] = result.Result,
                        });
                    }

                    break;
                }
            }
        }

        return array;
    }

    /// <summary>解析一个 SSE data 分片；非 JSON（保活/日志行）返回 false。</summary>
    private static bool TryParseStreamChunk(string payload, out JsonElement root)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            root = default;
            return false;
        }
    }

    private static UsageDetails? ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        long input = usage.TryGetProperty("prompt_tokens", out JsonElement prompt) ? prompt.GetInt64() : 0;
        long output = usage.TryGetProperty("completion_tokens", out JsonElement completion) ? completion.GetInt64() : 0;
        return new UsageDetails(input, output);
    }

    private static JsonElement ParseArguments(string raw)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw).RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "...";
}

/// <summary>模型服务连接失败（拒绝连接、DNS、超时等），消息内含地址与 provider 专属排查提示。</summary>
public sealed class ModelConnectionException : HttpRequestException
{
    public ModelConnectionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>模型 HTTP 错误，携带状态码以便重试中间件判定。</summary>
public sealed class ModelHttpException : Exception
{
    public ModelHttpException(string message, System.Net.HttpStatusCode statusCode)
        : base(message) => this.StatusCode = statusCode;

    public System.Net.HttpStatusCode StatusCode { get; }
}
