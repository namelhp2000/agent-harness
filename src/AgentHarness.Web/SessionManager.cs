using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Sessions;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

public sealed class SessionEntry
{
    public SessionEntry(AgentSession session) => this.Session = session;

    public AgentSession Session { get; }

    /// <summary>同一会话的多次运行串行化，避免并发写乱历史。</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>运行中插话队列（由 ChatClientAgent 每轮轮询消费）。</summary>
    public ConcurrentQueue<ChatMessage> Injections { get; } = new();

    public bool IsRunning => this.Gate.CurrentCount == 0;

    public bool EnqueueInjection(string text, int maxQueued)
    {
        if (this.Injections.Count >= maxQueued)
        {
            return false;
        }

        this.Injections.Enqueue(ChatMessage.User(text));
        return true;
    }

    public IReadOnlyList<ChatMessage> DrainInjections()
    {
        var drained = new List<ChatMessage>();
        while (this.Injections.TryDequeue(out ChatMessage? message))
        {
            drained.Add(message);
        }

        return drained;
    }
}

/// <summary>会话管理：内存缓存 + 文件持久化，按会话加锁。</summary>
public sealed class SessionManager : IAsyncDisposable
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, SessionEntry> _entries = new(StringComparer.Ordinal);
    private readonly IAgentSessionStore _store;
    private HarnessConfig _config;

    public SessionManager(IAgentSessionStore store, HarnessConfig config)
    {
        this._store = store;
        this._config = config;
    }

    /// <summary>配置热重载后同步会话开关（自动保存 / 持久化），无需重启进程。</summary>
    public void UpdateConfig(HarnessConfig config) => this._config = config;

    public static bool IsValidId(string? id) => !string.IsNullOrWhiteSpace(id) && IdPattern.IsMatch(id);

    /// <summary>是否有会话正在运行（用于安全地重载配置）。</summary>
    public bool AnyRunning => this._entries.Values.Any(entry => entry.IsRunning);

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public async Task<SessionEntry?> FindAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (this._entries.TryGetValue(sessionId, out SessionEntry? cached))
        {
            return cached;
        }

        AgentSession? loaded = await this._store.LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded is null)
        {
            return null;
        }

        return this._entries.GetOrAdd(sessionId, _ => new SessionEntry(loaded));
    }

    public async Task<SessionEntry> GetOrCreateAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (IsValidId(sessionId) && this._entries.TryGetValue(sessionId!, out SessionEntry? cached))
        {
            return cached;
        }

        string id = IsValidId(sessionId) ? sessionId! : NewId();
        AgentSession session = (IsValidId(sessionId)
            ? await this._store.LoadAsync(id, cancellationToken).ConfigureAwait(false)
            : null) ?? new AgentSession { SessionId = id };

        return this._entries.GetOrAdd(id, _ => new SessionEntry(session));
    }

    public async Task<IReadOnlyList<SessionListItemDto>> ListAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, SessionListItemDto>(StringComparer.Ordinal);

        foreach (SessionSummary summary in await this._store.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (summary.MessageCount == 0)
            {
                continue;
            }

            map[summary.SessionId] = new SessionListItemDto(
                summary.SessionId,
                summary.Title ?? "会话 " + summary.SessionId[..Math.Min(6, summary.SessionId.Length)],
                summary.MessageCount,
                summary.TokenEstimate,
                summary.UpdatedAt)
            {
                OwnerUserId = summary.OwnerUserId,
            };
        }

        foreach (SessionEntry entry in this._entries.Values)
        {
            AgentSession session = entry.Session;
            if (session.ChatHistory.Count == 0 && !map.ContainsKey(session.SessionId))
            {
                continue;
            }

            map[session.SessionId] = new SessionListItemDto(
                session.SessionId,
                TimelineBuilder.DeriveTitle(session),
                session.ChatHistory.Count,
                session.EstimateTokenCount(),
                session.UpdatedAt)
            {
                OwnerUserId = session.StateBag.GetValue<string>("web_owner"),
            };
        }

        return map.Values.OrderByDescending(s => s.UpdatedAt).ToList();
    }

    public async Task SaveAsync(SessionEntry entry, CancellationToken cancellationToken = default)
    {
        entry.Session.UpdatedAt = DateTimeOffset.UtcNow;

        // 空会话（例如连接后立即断开、尚未产生任何消息）不落盘，避免侧栏出现无意义条目。
        if (entry.Session.ChatHistory.Count == 0)
        {
            return;
        }

        if (this._config.Sessions.Enabled && this._config.Sessions.AutoSave)
        {
            await this._store.SaveAsync(entry.Session, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken)
    {
        bool deleted = await this._store.DeleteAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (this._entries.TryRemove(sessionId, out SessionEntry? entry))
        {
            entry.Gate.Dispose();
            deleted = true;
        }

        return deleted;
    }

    public ValueTask DisposeAsync()
    {
        foreach (SessionEntry entry in this._entries.Values)
        {
            entry.Gate.Dispose();
        }

        this._entries.Clear();
        return ValueTask.CompletedTask;
    }
}
