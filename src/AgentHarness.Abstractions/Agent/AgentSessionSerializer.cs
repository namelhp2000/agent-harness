using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Abstractions.Agent;

/// <summary>统一 JSON 序列化配置，保证消息 / 状态 / 事件格式一致。</summary>
public static class AgentJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static JsonSerializerOptions Indented { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

/// <summary>会话序列化：显式映射消息内容，避免依赖多态序列化的脆弱性。</summary>
public static class AgentSessionSerializer
{
    /// <summary>当前会话 payload 结构版本。新增字段不升版本；破坏性调整需递增并保留迁移分支。</summary>
    public const int CurrentSchemaVersion = 1;

    public static JsonElement Serialize(AgentSession session)
    {
        var history = new List<object?>();
        foreach (ChatMessage message in session.ChatHistory)
        {
            history.Add(SerializeMessage(message));
        }

        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = session.SchemaVersion <= 0 ? CurrentSchemaVersion : session.SchemaVersion,
            ["sessionId"] = session.SessionId,
            ["createdAt"] = session.CreatedAt,
            ["updatedAt"] = session.UpdatedAt,
            ["history"] = history,
            ["stateBag"] = session.StateBag.Values.ToDictionary(
                kvp => kvp.Key,
                kvp => JsonSerializer.Deserialize<object>(kvp.Value.GetRawText(), AgentJson.Options)),
        };

        return JsonSerializer.SerializeToElement(payload, AgentJson.Options);
    }

    public static AgentSession Deserialize(JsonElement element)
    {
        var session = new AgentSession();
        if (element.ValueKind != JsonValueKind.Object)
        {
            return session;
        }

        if (element.TryGetProperty("schemaVersion", out JsonElement schemaVersion) &&
            schemaVersion.ValueKind == JsonValueKind.Number &&
            schemaVersion.TryGetInt32(out int version))
        {
            if (version > CurrentSchemaVersion)
            {
                throw new JsonException(
                    $"会话 payload 版本 {version} 高于当前支持的版本 {CurrentSchemaVersion}，请升级运行时后再加载。");
            }

            session.SchemaVersion = version;
        }

        if (element.TryGetProperty("sessionId", out JsonElement id) && id.ValueKind == JsonValueKind.String)
        {
            session.SessionId = id.GetString() ?? session.SessionId;
        }

        if (element.TryGetProperty("createdAt", out JsonElement created) && created.ValueKind == JsonValueKind.String)
        {
            session.CreatedAt = created.GetDateTimeOffset();
        }

        if (element.TryGetProperty("updatedAt", out JsonElement updated) && updated.ValueKind == JsonValueKind.String)
        {
            session.UpdatedAt = updated.GetDateTimeOffset();
        }

        if (element.TryGetProperty("history", out JsonElement history) && history.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in history.EnumerateArray())
            {
                ChatMessage? message = DeserializeMessage(item);
                if (message is not null)
                {
                    session.ChatHistory.Add(message);
                }
            }
        }

        if (element.TryGetProperty("stateBag", out JsonElement stateBag))
        {
            session.StateBag.LoadFrom(stateBag);
        }

        return session;
    }

    /// <summary>把单条消息序列化为与会话 payload 相同的结构（事件溯源复用，避免两套格式）。</summary>
    public static Dictionary<string, object?> SerializeMessage(ChatMessage message)
    {
        var contents = new List<object?>();
        foreach (AIContent content in message.Contents)
        {
            contents.Add(content switch
            {
                TextContent text => new Dictionary<string, object?> { ["type"] = "text", ["text"] = text.Text },
                ReasoningContent reasoning => new Dictionary<string, object?>
                {
                    ["type"] = "reasoning",
                    ["text"] = reasoning.Text,
                },
                ImageContent image => new Dictionary<string, object?>
                {
                    ["type"] = "image",
                    ["uri"] = image.Uri,
                    ["mediaType"] = image.MediaType,
                    ["name"] = image.Name,
                    ["sizeBytes"] = image.SizeBytes,
                },
                FunctionCallContent call => new Dictionary<string, object?>
                {
                    ["type"] = "functionCall",
                    ["callId"] = call.CallId,
                    ["name"] = call.Name,
                    ["arguments"] = call.RawArguments,
                },
                FunctionResultContent result => new Dictionary<string, object?>
                {
                    ["type"] = "functionResult",
                    ["callId"] = result.CallId,
                    ["name"] = result.Name,
                    ["result"] = result.Result,
                    ["isError"] = result.IsError,
                },
                _ => new Dictionary<string, object?> { ["type"] = "unknown" },
            });
        }

        return new Dictionary<string, object?>
        {
            ["role"] = message.Role.ToString().ToLowerInvariant(),
            ["authorName"] = message.AuthorName,
            ["contents"] = contents,
        };
    }

    /// <summary>从与会话 payload 相同的消息结构还原单条消息；无法识别的内容会被跳过。</summary>
    public static ChatMessage? DeserializeMessage(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string roleText = element.TryGetProperty("role", out JsonElement roleElement) ? roleElement.GetString() ?? "user" : "user";
        if (!Enum.TryParse(roleText, ignoreCase: true, out ChatRole role))
        {
            role = ChatRole.User;
        }

        var message = new ChatMessage(role);
        if (element.TryGetProperty("authorName", out JsonElement author) && author.ValueKind == JsonValueKind.String)
        {
            message.AuthorName = author.GetString();
        }

        if (!element.TryGetProperty("contents", out JsonElement contents) || contents.ValueKind != JsonValueKind.Array)
        {
            return message;
        }

        foreach (JsonElement item in contents.EnumerateArray())
        {
            string type = item.TryGetProperty("type", out JsonElement typeElement) ? typeElement.GetString() ?? string.Empty : string.Empty;
            switch (type)
            {
                case "text":
                    message.Contents.Add(new TextContent(item.GetProperty("text").GetString() ?? string.Empty));
                    break;
                case "reasoning":
                    message.Contents.Add(new ReasoningContent(
                        item.TryGetProperty("text", out JsonElement reasoningText) ? reasoningText.GetString() ?? string.Empty : string.Empty));
                    break;
                case "image":
                    message.Contents.Add(new ImageContent(
                        item.TryGetProperty("uri", out JsonElement uri) ? uri.GetString() ?? string.Empty : string.Empty,
                        item.TryGetProperty("mediaType", out JsonElement mediaType) ? mediaType.GetString() : null,
                        item.TryGetProperty("name", out JsonElement imageName) ? imageName.GetString() : null,
                        item.TryGetProperty("sizeBytes", out JsonElement size) && size.ValueKind == JsonValueKind.Number
                            ? size.GetInt32()
                            : null));
                    break;
                case "functionCall":
                    string rawArguments = item.TryGetProperty("arguments", out JsonElement args) ? args.GetString() ?? "{}" : "{}";
                    JsonElement arguments = JsonUtils.ParseSafe(rawArguments);
                    message.Contents.Add(new FunctionCallContent(
                        item.GetProperty("callId").GetString() ?? string.Empty,
                        item.GetProperty("name").GetString() ?? string.Empty,
                        arguments,
                        rawArguments));
                    break;
                case "functionResult":
                    message.Contents.Add(new FunctionResultContent(
                        item.GetProperty("callId").GetString() ?? string.Empty,
                        item.GetProperty("name").GetString() ?? string.Empty,
                        item.TryGetProperty("result", out JsonElement result) ? result.GetString() ?? string.Empty : string.Empty,
                        item.TryGetProperty("isError", out JsonElement isError) && isError.ValueKind == JsonValueKind.True));
                    break;
            }
        }

        return message;
    }
}

/// <summary>安全解析 JSON 文本。</summary>
public static class JsonUtils
{
    public static JsonElement ParseSafe(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }

        try
        {
            return JsonDocument.Parse(json).RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }
}
