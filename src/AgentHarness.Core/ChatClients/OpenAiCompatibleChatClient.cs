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

        // 兼容直接代理 Anthropic Messages（顶层 content 数组）的网关：无 choices 时按内容块解析。
        if (!root.TryGetProperty("choices", out JsonElement choicesArray) ||
            choicesArray.ValueKind != JsonValueKind.Array ||
            choicesArray.GetArrayLength() == 0)
        {
            if (root.TryGetProperty("content", out JsonElement anthropicContent) && anthropicContent.ValueKind == JsonValueKind.Array)
            {
                var anthropicMessage = new ChatMessage(ChatRole.Assistant);
                AppendContentParts(anthropicMessage, anthropicContent);
                string? anthropicId = root.TryGetProperty("id", out JsonElement anthropicIdElement) ? anthropicIdElement.GetString() : null;
                ChatFinishReason anthropicFinish = root.TryGetProperty("stop_reason", out JsonElement stopReason) &&
                                                   stopReason.ValueKind == JsonValueKind.String
                    ? MapAnthropicStopReason(stopReason.GetString())
                    : anthropicMessage.HasFunctionCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
                this._logger.Debug("model", $"非流式响应（Anthropic 内容块）完成，finish={anthropicFinish}");
                return new ChatResponse(anthropicMessage, anthropicFinish, ParseUsage(root), anthropicId);
            }

            throw new ModelHttpException(
                $"模型服务返回了无法识别的响应结构：{Truncate(body, 300)}",
                System.Net.HttpStatusCode.BadGateway);
        }

        JsonElement choice = choicesArray[0];
        JsonElement message = choice.GetProperty("message");

        var result = new ChatMessage(ChatRole.Assistant);

        // 1) 正文：content 可能是字符串，也可能是多模态/思考内容块数组。
        if (message.TryGetProperty("content", out JsonElement contentElement))
        {
            if (contentElement.ValueKind == JsonValueKind.String)
            {
                string? text = contentElement.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    result.Contents.Add(new TextContent(text));
                }
            }
            else if (contentElement.ValueKind == JsonValueKind.Array)
            {
                AppendContentParts(result, contentElement);
            }
        }

        // 2) 思考过程：DeepSeek 用 reasoning_content；OpenRouter/vLLM 等用 reasoning。
        foreach (string reasoningField in new[] { "reasoning_content", "reasoning" })
        {
            if (message.TryGetProperty(reasoningField, out JsonElement reasoningElement) &&
                reasoningElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrEmpty(reasoningElement.GetString()))
            {
                result.Contents.Insert(0, new ReasoningContent(reasoningElement.GetString()!));
                break;
            }
        }

        if (message.TryGetProperty("tool_calls", out JsonElement toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement toolCall in toolCalls.EnumerateArray())
            {
                if (toolCall.ValueKind != JsonValueKind.Object ||
                    !toolCall.TryGetProperty("function", out JsonElement function) ||
                    function.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string callId = ReadString(toolCall, "id");
                // name 可能缺失或为空：原样交给工具运行时拒绝，并给出结构化诊断，便于定位模型/网关问题。
                string name = MergeToolName(string.Empty, ReadToolName(toolCall, function));
                string rawArgs = ReadToolArguments(function);

                result.Contents.Add(new FunctionCallContent(callId, name, ParseArguments(rawArgs), rawArgs));
            }
        }

        // 旧版 function_call（部分本地模型 / 代理仍在使用）：与 tool_calls 二选一，避免重复执行。
        if (!result.HasFunctionCalls &&
            message.TryGetProperty("function_call", out JsonElement legacyFunction) &&
            legacyFunction.ValueKind == JsonValueKind.Object)
        {
            string name = ReadToolName(default, legacyFunction);
            string rawArgs = ReadToolArguments(legacyFunction);
            result.Contents.Add(new FunctionCallContent(string.Empty, name, ParseArguments(rawArgs), rawArgs));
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
        // 旧版 function_call 通常没有 index：单独累加后再并入批次，兼容 Ollama/老代理的流式输出。
        string legacyFunctionId = string.Empty;
        string legacyFunctionName = string.Empty;
        var legacyFunctionArguments = new StringBuilder();
        bool sawLegacyFunctionCall = false;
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

            // Anthropic Messages 原生流式事件（经网关透传时）：thinking_delta / text_delta。
            if (TryReadAnthropicStreamChunk(root, out string? anthropicReasoning, out string? anthropicText, out ChatFinishReason? anthropicFinish))
            {
                if (!string.IsNullOrEmpty(anthropicReasoning))
                {
                    var reasoningUpdate = new ChatResponseUpdate { FinishReason = null, ResponseId = responseId };
                    reasoningUpdate.Contents.Add(new ReasoningContent(anthropicReasoning));
                    yield return reasoningUpdate;
                }

                if (!string.IsNullOrEmpty(anthropicText))
                {
                    var textUpdate = new ChatResponseUpdate { FinishReason = null, ResponseId = responseId };
                    textUpdate.Contents.Add(new TextContent(anthropicText));
                    yield return textUpdate;
                }

                if (anthropicFinish is not null)
                {
                    finishReason = anthropicFinish;
                }

                continue;
            }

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

            // 思考过程增量：DeepSeek reasoning_content / OpenAI 兼容 reasoning。
            foreach (string reasoningField in new[] { "reasoning_content", "reasoning" })
            {
                if (delta.TryGetProperty(reasoningField, out JsonElement reasoningElement) &&
                    reasoningElement.ValueKind == JsonValueKind.String)
                {
                    string? reasoningText = reasoningElement.GetString();
                    if (!string.IsNullOrEmpty(reasoningText))
                    {
                        var reasoningUpdate = new ChatResponseUpdate { FinishReason = null, ResponseId = responseId };
                        reasoningUpdate.Contents.Add(new ReasoningContent(reasoningText));
                        yield return reasoningUpdate;
                    }

                    break;
                }
            }

            if (delta.TryGetProperty("content", out JsonElement contentElement))
            {
                if (contentElement.ValueKind == JsonValueKind.String)
                {
                    string? text = contentElement.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        var update = new ChatResponseUpdate { FinishReason = null, ResponseId = responseId };
                        update.Contents.Add(new TextContent(text));
                        yield return update;
                    }
                }
                else if (contentElement.ValueKind == JsonValueKind.Array)
                {
                    // 少数网关流式也返回内容块数组（text / thinking 混排）。
                    var parts = new ChatMessage(ChatRole.Assistant);
                    AppendContentParts(parts, contentElement);
                    foreach (AIContent part in parts.Contents)
                    {
                        var update = new ChatResponseUpdate { FinishReason = null, ResponseId = responseId };
                        update.Contents.Add(part);
                        yield return update;
                    }
                }
            }

            if (delta.TryGetProperty("tool_calls", out JsonElement toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement toolCall in toolCalls.EnumerateArray())
                {
                    if (toolCall.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    int index = ReadToolCallIndex(toolCall);
                    if (!toolCallAccumulator.TryGetValue(index, out (string Id, string Name, StringBuilder Arguments) entry))
                    {
                        entry = (string.Empty, string.Empty, new StringBuilder());
                    }

                    string callId = ReadString(toolCall, "id");
                    if (callId.Length > 0)
                    {
                        entry.Id = callId;
                    }

                    // 兼容两种分片形态：标准 function.name，以及少数网关把 name 提到 tool_call 顶层。
                    if (toolCall.TryGetProperty("function", out JsonElement function) && function.ValueKind == JsonValueKind.Object)
                    {
                        entry.Name = MergeToolName(entry.Name, ReadToolName(toolCall, function));
                        AppendToolArguments(entry.Arguments, function);
                    }
                    else
                    {
                        entry.Name = MergeToolName(entry.Name, ReadString(toolCall, "name"));
                        AppendToolArguments(entry.Arguments, toolCall);
                    }

                    toolCallAccumulator[index] = entry;
                }
            }

            // 旧版 function_call 增量：只有 name/arguments，没有 index/id。
            if (delta.TryGetProperty("function_call", out JsonElement legacyDelta) && legacyDelta.ValueKind == JsonValueKind.Object)
            {
                sawLegacyFunctionCall = true;
                string legacyId = ReadString(delta, "id");
                if (legacyId.Length > 0)
                {
                    legacyFunctionId = legacyId;
                }

                legacyFunctionName = MergeToolName(legacyFunctionName, ReadToolName(default, legacyDelta));
                AppendToolArguments(legacyFunctionArguments, legacyDelta);
            }
        }

        var calls = new List<FunctionCallContent>();
        foreach (KeyValuePair<int, (string Id, string Name, StringBuilder Arguments)> entry in toolCallAccumulator.OrderBy(kvp => kvp.Key))
        {
            string rawArguments = entry.Value.Arguments.ToString();
            calls.Add(new FunctionCallContent(
                entry.Value.Id,
                entry.Value.Name,
                ParseArguments(rawArguments),
                rawArguments));
        }

        if (sawLegacyFunctionCall)
        {
            string rawArguments = legacyFunctionArguments.ToString();
            calls.Add(new FunctionCallContent(
                legacyFunctionId,
                legacyFunctionName,
                ParseArguments(rawArguments),
                rawArguments));
        }

        if (calls.Count > 0)
        {
            foreach (FunctionCallContent call in calls.Where(call => string.IsNullOrWhiteSpace(call.Name)))
            {
                this._logger.Warn(
                    "model",
                    $"模型返回的工具调用缺少 function.name（call_id={call.CallId}），将交由工具运行时拒绝；" +
                    "请检查模型/网关的流式 tool_calls 分片是否丢失 name 字段。");
            }

            var finalUpdate = new ChatResponseUpdate { FinishReason = ChatFinishReason.ToolCalls, ResponseId = responseId, Usage = usage };
            finalUpdate.Contents.AddRange(calls);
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

        // 前缀缓存标记：仅当宿主显式启用时下发，未知字段由兼容服务端忽略。
        if (!string.IsNullOrWhiteSpace(options?.PromptCacheKey))
        {
            body["prompt_cache_key"] = options.PromptCacheKey;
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
                    // 含图片时按 OpenAI content array 发送（text + image_url），否则保持纯字符串兼容老服务。
                    array.Add(message.HasImages
                        ? new JsonObject { ["role"] = "user", ["content"] = BuildUserContent(message) }
                        : new JsonObject { ["role"] = "user", ["content"] = message.Text });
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

    /// <summary>把用户消息的文本与图片拼成 content array；图片以 data URL 或 http(s) 直链原样发送。</summary>
    private static JsonArray BuildUserContent(ChatMessage message)
    {
        var parts = new JsonArray();
        if (!string.IsNullOrEmpty(message.Text))
        {
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = message.Text });
        }

        foreach (ImageContent image in message.Images)
        {
            if (string.IsNullOrWhiteSpace(image.Uri))
            {
                continue;
            }

            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = image.Uri },
            });
        }

        if (parts.Count == 0)
        {
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = string.Empty });
        }

        return parts;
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

        long input = usage.TryGetProperty("prompt_tokens", out JsonElement prompt)
            ? prompt.GetInt64()
            : usage.TryGetProperty("input_tokens", out JsonElement anthropicInput) ? anthropicInput.GetInt64() : 0;
        long output = usage.TryGetProperty("completion_tokens", out JsonElement completion)
            ? completion.GetInt64()
            : usage.TryGetProperty("output_tokens", out JsonElement anthropicOutput) ? anthropicOutput.GetInt64() : 0;
        return new UsageDetails(input, output);
    }

    /// <summary>
    /// 解析内容块数组：兼容 OpenAI content parts（text / image_url / input_image）与
    /// Anthropic 块（text / thinking / image）。
    /// </summary>
    private static void AppendContentParts(ChatMessage message, JsonElement parts)
    {
        foreach (JsonElement part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("type", out JsonElement typeElement) ||
                typeElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            switch (typeElement.GetString())
            {
                case "text" or "output_text":
                    if (part.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                    {
                        string? value = text.GetString();
                        if (!string.IsNullOrEmpty(value))
                        {
                            message.Contents.Add(new TextContent(value));
                        }
                    }

                    break;

                case "thinking":
                {
                    string? thinking = part.TryGetProperty("thinking", out JsonElement thinkingElement)
                        ? thinkingElement.GetString()
                        : part.TryGetProperty("text", out JsonElement thinkingText) ? thinkingText.GetString() : null;
                    if (!string.IsNullOrEmpty(thinking))
                    {
                        message.Contents.Add(new ReasoningContent(thinking));
                    }

                    break;
                }

                case "image_url" or "input_image":
                {
                    string? url = ReadImageUrl(part);
                    if (!string.IsNullOrEmpty(url))
                    {
                        message.Contents.Add(new ImageContent(url));
                    }

                    break;
                }

                case "image":
                {
                    // Anthropic: { source: { type: base64, media_type, data } } 或 { type: url, url }
                    if (part.TryGetProperty("source", out JsonElement source) && source.ValueKind == JsonValueKind.Object)
                    {
                        string? mediaType = source.TryGetProperty("media_type", out JsonElement media) ? media.GetString() : null;
                        if (source.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.String)
                        {
                            message.Contents.Add(new ImageContent($"data:{mediaType ?? "image/png"};base64,{data.GetString()}", mediaType));
                        }
                        else if (source.TryGetProperty("url", out JsonElement sourceUrl) && sourceUrl.ValueKind == JsonValueKind.String)
                        {
                            message.Contents.Add(new ImageContent(sourceUrl.GetString() ?? string.Empty, mediaType));
                        }
                    }

                    break;
                }
            }
        }
    }

    private static string? ReadImageUrl(JsonElement part)
    {
        if (!part.TryGetProperty("image_url", out JsonElement imageUrl))
        {
            return null;
        }

        return imageUrl.ValueKind == JsonValueKind.String
            ? imageUrl.GetString()
            : imageUrl.ValueKind == JsonValueKind.Object && imageUrl.TryGetProperty("url", out JsonElement url)
                ? url.GetString()
                : null;
    }

    /// <summary>识别 Anthropic Messages 原生流式事件；命中后由调用方决定如何处理。</summary>
    private static bool TryReadAnthropicStreamChunk(
        JsonElement root,
        out string? reasoning,
        out string? text,
        out ChatFinishReason? finishReason)
    {
        reasoning = null;
        text = null;
        finishReason = null;

        if (!root.TryGetProperty("type", out JsonElement typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        switch (typeElement.GetString())
        {
            case "content_block_delta":
                if (root.TryGetProperty("delta", out JsonElement delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    string deltaType = delta.TryGetProperty("type", out JsonElement deltaTypeElement) ? deltaTypeElement.GetString() ?? string.Empty : string.Empty;
                    if (deltaType == "thinking_delta" && delta.TryGetProperty("thinking", out JsonElement thinking))
                    {
                        reasoning = thinking.GetString();
                    }
                    else if (deltaType == "text_delta" && delta.TryGetProperty("text", out JsonElement deltaText))
                    {
                        text = deltaText.GetString();
                    }
                }

                return true;

            case "message_delta":
                if (root.TryGetProperty("delta", out JsonElement messageDelta) &&
                    messageDelta.ValueKind == JsonValueKind.Object &&
                    messageDelta.TryGetProperty("stop_reason", out JsonElement stopReason) &&
                    stopReason.ValueKind == JsonValueKind.String)
                {
                    finishReason = MapAnthropicStopReason(stopReason.GetString());
                }

                return true;

            case "content_block_start" or "content_block_stop" or "message_start" or "message_stop" or "ping":
                return true;

            default:
                return false;
        }
    }

    private static ChatFinishReason MapAnthropicStopReason(string? stopReason) => stopReason switch
    {
        "max_tokens" => ChatFinishReason.Length,
        "tool_use" => ChatFinishReason.ToolCalls,
        "refusal" or "content_filter" => ChatFinishReason.ContentFilter,
        _ => ChatFinishReason.Stop,
    };

    private static string ReadString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(propertyName, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        return value.GetString() ?? string.Empty;
    }

    private static int ReadToolCallIndex(JsonElement toolCall)
    {
        if (!toolCall.TryGetProperty("index", out JsonElement index))
        {
            return 0;
        }

        return index.ValueKind switch
        {
            JsonValueKind.Number when index.TryGetInt32(out int value) => value,
            JsonValueKind.String when int.TryParse(index.GetString(), out int parsed) => parsed,
            _ => 0,
        };
    }

    /// <summary>读取工具名：优先 function.name，回退到 tool_call 顶层的 name（部分网关如此）。</summary>
    private static string ReadToolName(JsonElement toolCall, JsonElement function)
    {
        string name = ReadString(function, "name");
        return name.Length > 0 ? name : ReadString(toolCall, "name");
    }

    /// <summary>读取 arguments：字符串原样返回；少数实现直接给对象，转成 JSON 文本。</summary>
    private static string ReadToolArguments(JsonElement container)
    {
        if (container.ValueKind != JsonValueKind.Object ||
            !container.TryGetProperty("arguments", out JsonElement arguments))
        {
            return "{}";
        }

        return arguments.ValueKind switch
        {
            JsonValueKind.String => arguments.GetString() ?? "{}",
            JsonValueKind.Object or JsonValueKind.Array => arguments.GetRawText(),
            JsonValueKind.Null or JsonValueKind.Undefined => "{}",
            _ => arguments.GetRawText(),
        };
    }

    private static void AppendToolArguments(StringBuilder builder, JsonElement container)
    {
        if (container.ValueKind != JsonValueKind.Object ||
            !container.TryGetProperty("arguments", out JsonElement arguments))
        {
            return;
        }

        if (arguments.ValueKind == JsonValueKind.String)
        {
            builder.Append(arguments.GetString());
        }
        else if (arguments.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            builder.Append(arguments.GetRawText());
        }
    }

    /// <summary>
    /// 合并流式 name 分片：空值绝不覆盖已有名称；重复整名去重，累积前缀取更长者，其余按分片拼接。
    /// 这样既能修复“name 后到分片”，也能兼容少见的 name 逐字符流式输出。
    /// </summary>
    private static string MergeToolName(string current, string? incoming)
    {
        if (string.IsNullOrWhiteSpace(incoming))
        {
            return current;
        }

        string next = incoming.Trim();
        if (current.Length == 0)
        {
            return next;
        }

        if (string.Equals(current, next, StringComparison.Ordinal) || current.EndsWith(next, StringComparison.Ordinal))
        {
            return current;
        }

        if (next.StartsWith(current, StringComparison.Ordinal))
        {
            return next;
        }

        return current + next;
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
