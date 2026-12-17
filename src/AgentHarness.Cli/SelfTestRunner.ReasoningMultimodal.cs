using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Hosting;

namespace AgentHarness.Cli;

/// <summary>思考过程与多模态链路的离线自测。</summary>
internal static partial class SelfTestRunner
{
    /// <summary>最小 PNG 文件头（仅用于 MIME 嗅探与多模态校验）。</summary>
    private static readonly byte[] PngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];

    private static string PngDataUrl(byte[]? bytes = null)
        => "data:image/png;base64," + Convert.ToBase64String(bytes ?? PngHeader);

    /// <summary>构造指定体积的合法 PNG 负载（文件头 + 填充），用于大小上限校验。</summary>
    private static byte[] PngBytes(int size)
    {
        byte[] bytes = new byte[Math.Max(size, PngHeader.Length)];
        Buffer.BlockCopy(PngHeader, 0, bytes, 0, PngHeader.Length);
        return bytes;
    }

    /// <summary>
    /// 非流式解析：OpenAI 兼容 reasoning_content / reasoning、Anthropic thinking 内容块、正文分离。
    /// </summary>
    private static async Task TestReasoningParsingAsync()
    {
        var handler = new StubHttpMessageHandler()
            .Then("""
                  {"id":"c1","choices":[{"message":{"role":"assistant","content":"最终回答","reasoning_content":"先分析问题"},"finish_reason":"stop"}],
                   "usage":{"prompt_tokens":3,"completion_tokens":4}}
                  """)
            .Then("""{"id":"c2","choices":[{"message":{"content":"答案二","reasoning":"reasoning 字段"},"finish_reason":"stop"}]}""")
            .Then("""
                  {"id":"c3","type":"message","role":"assistant","stop_reason":"end_turn",
                   "content":[{"type":"thinking","thinking":"Anthropic 思考"},{"type":"text","text":"Anthropic 回答"}]}
                  """);

        using var client = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "test", BaseUrl = "https://stub.local/v1", ApiKey = "k" },
            httpClient: new HttpClient(handler));

        ChatResponse first = await client.GetResponseAsync([ChatMessage.User("问题")]);
        Assert(first.Message.Text == "最终回答", $"DeepSeek 正文解析错误：{first.Message.Text}");
        Assert(first.Message.Reasoning == "先分析问题", $"reasoning_content 未保留：'{first.Message.Reasoning}'");
        Assert(first.Usage is { InputTokens: 3, OutputTokens: 4 }, "usage 解析错误。");

        ChatResponse second = await client.GetResponseAsync([ChatMessage.User("问题")]);
        Assert(second.Message.Reasoning == "reasoning 字段", $"reasoning 字段未保留：'{second.Message.Reasoning}'");
        Assert(second.Message.Text == "答案二", "reasoning 字段场景正文解析错误。");

        ChatResponse third = await client.GetResponseAsync([ChatMessage.User("问题")]);
        Assert(third.Message.Reasoning == "Anthropic 思考", $"Anthropic thinking 块未保留：'{third.Message.Reasoning}'");
        Assert(third.Message.Text == "Anthropic 回答", "Anthropic text 块解析错误。");
        Assert(!third.Message.Contents.OfType<TextContent>().Any(c => c.Text.Contains("思考", StringComparison.Ordinal)),
            "思考内容不应混入正文。");
    }

    /// <summary>流式解析：reasoning_delta 先于正文、聚合后思考与正文分离；Anthropic 原生流式事件兼容。</summary>
    private static async Task TestReasoningStreamingAsync()
    {
        var handler = new StubHttpMessageHandler()
            .Then("""
                  data: {"id":"s1","choices":[{"delta":{"reasoning_content":"思考一"}}]}

                  data: {"id":"s1","choices":[{"delta":{"reasoning_content":"，思考二"}}]}

                  data: {"id":"s1","choices":[{"delta":{"content":"回答正文"}}]}

                  data: {"id":"s1","choices":[{"delta":{},"finish_reason":"stop"}]}

                  data: [DONE]

                  """, "text/event-stream")
            .Then("""
                  data: {"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"A 思考"}}

                  data: {"type":"content_block_delta","delta":{"type":"text_delta","text":"A 正文"}}

                  data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}

                  """, "text/event-stream");

        using var client = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "test", BaseUrl = "https://stub.local/v1" },
            httpClient: new HttpClient(handler));

        var updates = new List<ChatResponseUpdate>();
        await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync([ChatMessage.User("问题")]))
        {
            updates.Add(update);
        }

        ChatResponse aggregated = ChatResponseUpdate.ToResponse(updates);
        Assert(aggregated.Message.Reasoning == "思考一，思考二", $"流式思考聚合错误：'{aggregated.Message.Reasoning}'");
        Assert(aggregated.Message.Text == "回答正文", $"流式正文聚合错误：'{aggregated.Message.Text}'");
        Assert(updates[0].Reasoning.Length > 0 && updates[1].Text.Length == 0, "思考增量应排在正文之前。");

        var anthropicUpdates = new List<ChatResponseUpdate>();
        await foreach (ChatResponseUpdate update in client.GetStreamingResponseAsync([ChatMessage.User("问题")]))
        {
            anthropicUpdates.Add(update);
        }

        ChatResponse anthropic = ChatResponseUpdate.ToResponse(anthropicUpdates);
        Assert(anthropic.Message.Reasoning == "A 思考", $"Anthropic thinking_delta 解析错误：'{anthropic.Message.Reasoning}'");
        Assert(anthropic.Message.Text == "A 正文", $"Anthropic text_delta 解析错误：'{anthropic.Message.Text}'");
    }

    /// <summary>Agent 事件顺序：ReasoningDeltaEvent 先于 TextDeltaEvent，且思考写入会话历史。</summary>
    private static async Task TestReasoningEventsAsync()
    {
        var client = new ReasoningStreamChatClient();
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions { EnableCompaction = false });
        var events = new List<AgentEvent>();
        var session = await agent.CreateSessionAsync();

        await foreach (AgentResponseUpdate _ in agent.RunStreamingAsync(
            [ChatMessage.User("讲讲思路")],
            session,
            new AgentRunOptions { EventSink = new DelegateAgentEventSink(events.Add) }))
        {
        }

        int reasoningIndex = events.FindIndex(e => e is ReasoningDeltaEvent);
        int textIndex = events.FindIndex(e => e is TextDeltaEvent);
        Assert(reasoningIndex >= 0, "未发出 ReasoningDeltaEvent。");
        Assert(textIndex > reasoningIndex, "思考事件应在正文事件之前。");
        Assert(string.Concat(events.OfType<ReasoningDeltaEvent>().Select(e => e.Delta)) == "思考内容",
            "思考事件内容不完整。");

        ChatMessage assistant = session.ChatHistory.Last(m => m.Role == ChatRole.Assistant);
        Assert(assistant.Reasoning == "思考内容", $"会话历史未保留思考：'{assistant.Reasoning}'");
        Assert(assistant.Text == "正文答案", $"会话历史正文错误：'{assistant.Text}'");
        Assert(!assistant.Text.Contains("思考", StringComparison.Ordinal), "思考内容不应进入正文。");
        Assert(!client.LastRequestText.Contains("思考内容", StringComparison.Ordinal),
            "思考内容不应回传给模型（第二轮回填）。");
    }

    /// <summary>开关：agent.showReasoning 全局默认 + 档案覆盖 + 启动校验。</summary>
    private static void TestReasoningConfig()
    {
        var config = new HarnessConfig();
        config.Model.Provider = "mock";
        Assert(AgentProfileResolver.Resolve(config, "default").ShowReasoning, "默认应展示思考过程。");
        Assert(AgentProfileResolver.Resolve(config, "default").SupportsVision, "Mock 模型应支持图片输入。");

        config.Agent.ShowReasoning = false;
        Assert(!AgentProfileResolver.Resolve(config, "default").ShowReasoning, "agent.showReasoning=false 未生效。");

        config.Agents["quiet"] = new AgentProfileSettings { ShowReasoning = true, Model = "default" };
        Assert(AgentProfileResolver.Resolve(config, "quiet").ShowReasoning, "档案级 showReasoning=true 未覆盖全局。");

        config.Agent.ShowReasoning = true;
        config.Agents["silent"] = new AgentProfileSettings { ShowReasoning = false, Model = "default" };
        Assert(!AgentProfileResolver.Resolve(config, "silent").ShowReasoning, "档案级 showReasoning=false 未覆盖全局。");

        var bad = new HarnessConfig();
        bad.Multimodal.MaxImagesPerMessage = 0;
        bad.Multimodal.MaxImageBytes = 1024;
        bad.Multimodal.AllowedMimeTypes = ["text/plain"];
        ConfigValidationResult result = ConfigValidator.Validate(bad, Path.GetTempPath());
        Assert(result.Errors.Any(e => e.Contains("maxImagesPerMessage", StringComparison.Ordinal)),
            "非法图片数量上限未被校验拦截。");
        Assert(result.Errors.Any(e => e.Contains("maxImageBytes", StringComparison.Ordinal)),
            "非法单张大小上限未被校验拦截。");
        Assert(result.Errors.Any(e => e.Contains("allowedMimeTypes", StringComparison.Ordinal)),
            "非法 MIME 白名单未被校验拦截。");
    }

    /// <summary>持久化：思考与图片随会话序列化/反序列化恢复，Clone 保持内容。</summary>
    private static void TestReasoningPersistence()
    {
        var session = new AgentSession { SessionId = "reason-persist" };
        var user = new ChatMessage(ChatRole.User, "看看这张图");
        user.Contents.Add(new ImageContent(PngDataUrl(), "image/png", "demo.png", PngHeader.Length));
        session.ChatHistory.Add(user);

        var assistant = new ChatMessage(ChatRole.Assistant);
        assistant.Contents.Add(new ReasoningContent("这里是思考"));
        assistant.Contents.Add(new TextContent("这里是回答"));
        session.ChatHistory.Add(assistant);

        ChatMessage cloned = assistant.Clone();
        Assert(cloned.Reasoning == "这里是思考" && cloned.Text == "这里是回答", "Clone 未保留思考/正文。");

        JsonElement payload = AgentSessionSerializer.Serialize(session);
        AgentSession restored = AgentSessionSerializer.Deserialize(payload);

        Assert(restored.ChatHistory.Count == 2, "会话恢复消息数错误。");
        ImageContent image = restored.ChatHistory[0].Images.Single();
        Assert(image.Uri.StartsWith("data:image/png", StringComparison.Ordinal), "图片 data URL 未恢复。");
        Assert(image.MediaType == "image/png" && image.Name == "demo.png", "图片元数据未恢复。");
        Assert(restored.ChatHistory[1].Reasoning == "这里是思考", "思考内容未恢复。");
        Assert(restored.ChatHistory[1].Text == "这里是回答", "正文未恢复。");
    }

    /// <summary>多模态校验：数量 / 单张 / 总量 / MIME / 文件头 / 开关 / 视觉能力 / 远端地址。</summary>
    private static void TestMultimodalValidation()
    {
        var settings = new MultimodalSettings();
        string dataUrl = PngDataUrl();

        ChatImageValidation ok = ChatImageValidator.Validate([new ChatImageInput(dataUrl, "image/png", "a.png")], settings, true);
        Assert(ok.Ok && ok.Images.Count == 1, $"合法图片被拒绝：{ok.Error}");
        Assert(ok.Images[0].SizeBytes == PngHeader.Length && ok.Images[0].MediaType == "image/png", "图片元数据解析错误。");
        Assert(ok.Images[0].IsDataUrl, "data URL 标记错误。");

        Assert(!ChatImageValidator.Validate([new ChatImageInput("")], settings, true).Ok, "空地址应被拒绝。");

        ChatImageValidation disabled = ChatImageValidator.Validate([new ChatImageInput(dataUrl)], new MultimodalSettings { Enabled = false }, true);
        Assert(!disabled.Ok && disabled.Error!.Contains("已关闭", StringComparison.Ordinal), "多模态关闭时应明确报错。");

        ChatImageValidation noVision = ChatImageValidator.Validate([new ChatImageInput(dataUrl)], settings, false);
        Assert(!noVision.Ok && noVision.Error!.Contains("不支持图片", StringComparison.Ordinal), "非视觉模型应明确报错。");

        ChatImageValidation tooMany = ChatImageValidator.Validate(
            [new ChatImageInput(dataUrl), new ChatImageInput(dataUrl)],
            new MultimodalSettings { MaxImagesPerMessage = 1 },
            true);
        Assert(!tooMany.Ok && tooMany.Error!.Contains("最多 1 张", StringComparison.Ordinal), "数量上限未生效。");

        ChatImageValidation tooLarge = ChatImageValidator.Validate(
            [new ChatImageInput(PngDataUrl(PngBytes(4096)))],
            new MultimodalSettings { MaxImageBytes = 1024 },
            true);
        Assert(!tooLarge.Ok && tooLarge.Error!.Contains("超过单张上限", StringComparison.Ordinal), "单张大小上限未生效。");

        ChatImageValidation total = ChatImageValidator.Validate(
            [new ChatImageInput(PngDataUrl(PngBytes(800))), new ChatImageInput(PngDataUrl(PngBytes(800)))],
            new MultimodalSettings { MaxImageBytes = 4096, MaxTotalImageBytes = 1200 },
            true);
        Assert(!total.Ok && total.Error!.Contains("总大小", StringComparison.Ordinal), "总大小上限未生效。");

        ChatImageValidation wrongMime = ChatImageValidator.Validate(
            [new ChatImageInput("data:image/gif;base64," + Convert.ToBase64String(PngHeader))],
            settings,
            true);
        Assert(!wrongMime.Ok && wrongMime.Error!.Contains("实际内容", StringComparison.Ordinal), "MIME 与文件头不一致应被拒绝。");

        ChatImageValidation bmp = ChatImageValidator.Validate(
            [new ChatImageInput("data:image/bmp;base64," + Convert.ToBase64String(PngHeader))],
            settings,
            true);
        Assert(!bmp.Ok && bmp.Error!.Contains("不允许", StringComparison.Ordinal), "非白名单 MIME 应被拒绝。");

        ChatImageValidation broken = ChatImageValidator.Validate([new ChatImageInput("data:image/png;base64,!!!!")], settings, true);
        Assert(!broken.Ok && broken.Error!.Contains("base64", StringComparison.OrdinalIgnoreCase), "损坏的 base64 应被拒绝。");

        ChatImageValidation remote = ChatImageValidator.Validate(
            [new ChatImageInput("https://example.com/cat.png", "image/png", "cat.png")],
            settings,
            true);
        Assert(remote.Ok && remote.Images[0].IsDataUrl == false && remote.Images[0].SizeBytes is null, "远端图片地址应通过。");

        ChatImageValidation remoteBlocked = ChatImageValidator.Validate(
            [new ChatImageInput("https://example.com/cat.png")],
            new MultimodalSettings { AllowRemoteUrls = false },
            true);
        Assert(!remoteBlocked.Ok && remoteBlocked.Error!.Contains("直链", StringComparison.Ordinal), "禁止直链未生效。");

        ChatImageValidation scheme = ChatImageValidator.Validate([new ChatImageInput("file:///etc/passwd")], settings, true);
        Assert(!scheme.Ok && scheme.Error!.Contains("非法", StringComparison.Ordinal), "非 http(s) 协议应被拒绝。");
    }

    /// <summary>请求构造：用户消息按 content array 发送 text + image_url，思考内容不回传模型。</summary>
    private static async Task TestMultimodalRequestAsync()
    {
        var handler = new StubHttpMessageHandler()
            .Then("""{"id":"r1","choices":[{"message":{"content":"收到"},"finish_reason":"stop"}]}""");

        using var client = new OpenAiCompatibleChatClient(
            new OpenAiCompatibleOptions { Provider = "openai", Model = "test", BaseUrl = "https://stub.local/v1" },
            httpClient: new HttpClient(handler));

        var assistant = new ChatMessage(ChatRole.Assistant);
        assistant.Contents.Add(new ReasoningContent("思考不应发送"));
        assistant.Contents.Add(new TextContent("历史回答"));

        var user = new ChatMessage(ChatRole.User, "这张图是什么");
        user.Contents.Add(new ImageContent(PngDataUrl(), "image/png", "a.png", PngHeader.Length));

        await client.GetResponseAsync([assistant, user]);

        using JsonDocument document = JsonDocument.Parse(handler.Requests.Single());
        JsonElement messages = document.RootElement.GetProperty("messages");
        JsonElement assistantNode = messages[0];
        Assert(assistantNode.GetProperty("content").ValueKind == JsonValueKind.String, "纯文本历史不应变成 content array。");
        Assert(assistantNode.GetProperty("content").GetString() == "历史回答", "历史正文发送错误。");
        Assert(!handler.Requests[0].Contains("思考不应发送", StringComparison.Ordinal), "思考内容不得进入模型请求。");

        JsonElement userContent = messages[1].GetProperty("content");
        Assert(userContent.ValueKind == JsonValueKind.Array, "含图片的用户消息应按 content array 发送。");
        List<JsonElement> parts = userContent.EnumerateArray().ToList();
        Assert(parts.Count == 2, $"content parts 数量错误：{parts.Count}");
        Assert(parts[0].GetProperty("type").GetString() == "text" && parts[0].GetProperty("text").GetString() == "这张图是什么",
            "text part 构造错误。");
        Assert(parts[1].GetProperty("type").GetString() == "image_url", "image part 类型错误。");
        Assert(parts[1].GetProperty("image_url").GetProperty("url").GetString()!.StartsWith("data:image/png", StringComparison.Ordinal),
            "image_url 未透传 data URL。");
    }

    /// <summary>Mock 演示：收到图片时给出计数说明与思考过程。</summary>
    private static async Task TestMockMultimodalAsync()
    {
        var mock = new MockChatClient();
        var message = new ChatMessage(ChatRole.User, string.Empty);
        message.Contents.Add(new ImageContent(PngDataUrl(), "image/png", "demo.png", PngHeader.Length));

        ChatResponse response = await mock.GetResponseAsync([message]);
        Assert(response.Message.Text.Contains("已收到 1 张图片", StringComparison.Ordinal),
            $"Mock 未识别图片：{response.Message.Text}");
        Assert(response.Message.Text.Contains("image/png", StringComparison.Ordinal), "Mock 回答未包含图片类型。");
        Assert(response.Message.Reasoning.Length > 0, "Mock 回答应包含思考过程用于演示。");
    }
}

/// <summary>按顺序返回预设响应的 HTTP 桩，并记录请求体。</summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<(HttpStatusCode Status, string Body, string ContentType)> _responses = new();

    public List<string> Requests { get; } = [];

    public StubHttpMessageHandler Then(string body, string contentType = "application/json")
    {
        this._responses.Enqueue((HttpStatusCode.OK, body, contentType));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        this.Requests.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
        if (this._responses.Count == 0)
        {
            throw new InvalidOperationException("HTTP 桩响应已耗尽。");
        }

        (HttpStatusCode status, string body, string contentType) = this._responses.Dequeue();
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };
    }
}

/// <summary>先输出思考、再输出正文的流式客户端，并记录最近一次请求的消息快照。</summary>
internal sealed class ReasoningStreamChatClient : IChatClient
{
    public string ProviderName => "reasoning-stream";

    public string LastRequestText { get; private set; } = string.Empty;

    public Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var message = new ChatMessage(ChatRole.Assistant);
        message.Contents.Add(new ReasoningContent("思考内容"));
        message.Contents.Add(new TextContent("正文答案"));
        return Task.FromResult(new ChatResponse(message, ChatFinishReason.Stop));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        this.LastRequestText = string.Join("\n", messages.Select(m => m.Text));
        foreach (string delta in new[] { "思考", "内容" })
        {
            var update = new ChatResponseUpdate();
            update.Contents.Add(new ReasoningContent(delta));
            yield return update;
            await Task.Yield();
        }

        foreach (string delta in new[] { "正文", "答案" })
        {
            var update = new ChatResponseUpdate();
            update.Contents.Add(new TextContent(delta));
            yield return update;
            await Task.Yield();
        }

        yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
    }

    public void Dispose()
    {
    }
}
