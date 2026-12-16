using System.Text.Json;
using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Abstractions.Agent;

/// <summary>
/// 会话状态袋：上下文提供器（todo、memory、mode 等）把自己的状态放在这里，
/// 随会话一起序列化，从而实现跨轮次、跨进程的持久化。
/// </summary>
public sealed class AgentSessionStateBag
{
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, JsonElement> Values => this._values;

    public int Count => this._values.Count;

    public bool TryGetValue(string key, out JsonElement value) => this._values.TryGetValue(key, out value);

    public void SetValue(string key, JsonElement value) => this._values[key] = value.Clone();

    public void SetValue<T>(string key, T value)
        => this._values[key] = JsonSerializer.SerializeToElement(value, AgentJson.Options);

    public T? GetValue<T>(string key)
    {
        if (this._values.TryGetValue(key, out JsonElement element))
        {
            try
            {
                return element.Deserialize<T>(AgentJson.Options);
            }
            catch (JsonException)
            {
                return default;
            }
        }

        return default;
    }

    public bool Remove(string key) => this._values.Remove(key);

    public void Clear() => this._values.Clear();

    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this._values, AgentJson.Options);

    public void LoadFrom(JsonElement element)
    {
        this._values.Clear();
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            this._values[property.Name] = property.Value.Clone();
        }
    }
}

/// <summary>会话：承载对话历史与提供器状态。一个 Agent 可以创建多个并发会话。</summary>
public sealed class AgentSession
{
    public string SessionId { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>会话 payload 结构版本；用于反序列化时拒绝未来版本，避免静默丢字段。</summary>
    public int SchemaVersion { get; set; } = AgentSessionSerializer.CurrentSchemaVersion;

    public List<ChatMessage> ChatHistory { get; } = [];

    public AgentSessionStateBag StateBag { get; } = new();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>可选的会话级服务（例如该会话绑定的审批策略、事件接收器）。</summary>
    public Dictionary<Type, object> Services { get; } = [];

    public T? GetService<T>()
        where T : class
        => this.Services.TryGetValue(typeof(T), out object? service) ? (T)service : null;

    public int EstimateTokenCount() => this.ChatHistory.Sum(m => m.EstimateTokenCount());
}
