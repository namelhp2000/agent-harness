using System.Collections.Concurrent;
using System.Text.Json;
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

    /// <summary>会话级检查点（最新在后）；仅在启用逐步检查点时维护。</summary>
    public List<SessionCheckpointRecord> Checkpoints { get; } = [];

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

/// <summary>会话检查点：一次步骤级的历史快照（用于回退）。</summary>
public sealed record SessionCheckpointRecord(string Id, DateTimeOffset At, int MessageCount, string Reason, string Json);

/// <summary>检查点展示信息（不含正文）。</summary>
public sealed record SessionCheckpointInfo(string Id, DateTimeOffset At, int MessageCount, string Reason);

/// <summary>会话管理：内存缓存 + 文件持久化，按会话加锁。</summary>
public sealed class SessionManager : IAsyncDisposable
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, SessionEntry> _entries = new(StringComparer.Ordinal);
    private readonly IAgentSessionStore _store;
    private readonly string _repoRoot;
    private HarnessConfig _config;

    public SessionManager(IAgentSessionStore store, HarnessConfig config, string repoRoot = ".")
    {
        this._store = store;
        this._config = config;
        this._repoRoot = Path.GetFullPath(repoRoot);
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

    /// <summary>
    /// 保存会话并按需记录检查点。检查点保存的是「当时的完整会话快照」（历史 + 提供器状态），
    /// 用于把会话回退到某一工具步骤之前；数量受 sessions.maxCheckpoints 限制。
    /// </summary>
    public async Task SaveWithCheckpointAsync(
        SessionEntry entry,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await this.SaveAsync(entry, cancellationToken).ConfigureAwait(false);

        if (!this._config.Sessions.Enabled ||
            !this._config.Sessions.CheckpointEachStep ||
            entry.Session.ChatHistory.Count == 0)
        {
            return;
        }

        int max = Math.Clamp(this._config.Sessions.MaxCheckpoints, 1, 200);
        string id = DateTimeOffset.UtcNow.Ticks.ToString();
        var snapshot = new SessionCheckpointRecord(
            id,
            DateTimeOffset.UtcNow,
            entry.Session.ChatHistory.Count,
            reason,
            Serialize(entry.Session));

        lock (entry.Checkpoints)
        {
            // 同一历史条数不重复记录，避免一次工具批次写入多个等价快照。
            if (entry.Checkpoints.Count > 0 &&
                entry.Checkpoints[^1].MessageCount == snapshot.MessageCount)
            {
                return;
            }

            entry.Checkpoints.Add(snapshot);
            while (entry.Checkpoints.Count > max)
            {
                SessionCheckpointRecord removed = entry.Checkpoints[0];
                entry.Checkpoints.RemoveAt(0);
                this.DeleteCheckpointFile(entry.Session.SessionId, removed.Id);
            }
        }

        await this.WriteCheckpointFileAsync(entry.Session.SessionId, snapshot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>列出会话检查点（内存优先；进程重启后从磁盘恢复列表）。</summary>
    public async Task<IReadOnlyList<SessionCheckpointInfo>> ListCheckpointsAsync(
        SessionEntry entry,
        CancellationToken cancellationToken = default)
    {
        List<SessionCheckpointRecord> records;
        lock (entry.Checkpoints)
        {
            records = entry.Checkpoints.ToList();
        }

        if (records.Count == 0)
        {
            records = await this.ReadCheckpointFilesAsync(entry.Session.SessionId, cancellationToken).ConfigureAwait(false);
            lock (entry.Checkpoints)
            {
                entry.Checkpoints.Clear();
                entry.Checkpoints.AddRange(records);
            }
        }

        return records
            .Select(record => new SessionCheckpointInfo(record.Id, record.At, record.MessageCount, record.Reason))
            .ToList();
    }

    /// <summary>回退到指定检查点；返回是否成功。调用方需持有会话 Gate。</summary>
    public async Task<bool> RestoreCheckpointAsync(
        SessionEntry entry,
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        string? json = null;
        lock (entry.Checkpoints)
        {
            json = entry.Checkpoints.FirstOrDefault(record => record.Id == checkpointId)?.Json;
        }

        if (json is null)
        {
            string? path = this.CheckpointFilePath(entry.Session.SessionId, checkpointId);
            if (path is not null && File.Exists(path))
            {
                json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        AgentSession? snapshot;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            snapshot = AgentSessionSerializer.Deserialize(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }

        if (snapshot is null || !string.Equals(snapshot.SessionId, entry.Session.SessionId, StringComparison.Ordinal))
        {
            return false;
        }

        entry.Session.ChatHistory.Clear();
        foreach (ChatMessage message in snapshot.ChatHistory)
        {
            entry.Session.ChatHistory.Add(message.Clone());
        }

        // 提供器状态（待办/记忆/模式/运行统计）一并回退，保持界面与历史一致。
        entry.Session.StateBag.LoadFrom(snapshot.StateBag.ToJson());
        entry.Session.UpdatedAt = DateTimeOffset.UtcNow;
        await this.SaveAsync(entry, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private string? CheckpointDirectory(string sessionId)
    {
        string configured = this._config.Sessions.CheckpointDirectory;
        if (string.IsNullOrWhiteSpace(configured) || !IdPattern.IsMatch(sessionId))
        {
            return null;
        }

        string directory = Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(this._repoRoot, configured));
        return Path.Combine(directory, sessionId);
    }

    private string? CheckpointFilePath(string sessionId, string checkpointId)
    {
        string? directory = this.CheckpointDirectory(sessionId);
        return directory is null || !IdPattern.IsMatch(checkpointId)
            ? null
            : Path.Combine(directory, checkpointId + ".json");
    }

    private async Task WriteCheckpointFileAsync(
        string sessionId,
        SessionCheckpointRecord snapshot,
        CancellationToken cancellationToken)
    {
        string? path = this.CheckpointFilePath(sessionId, snapshot.Id);
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, snapshot.Json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 检查点落盘失败不影响主流程；内存快照仍可用于本进程内回退。
        }
    }

    private async Task<List<SessionCheckpointRecord>> ReadCheckpointFilesAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        var records = new List<SessionCheckpointRecord>();
        string? directory = this.CheckpointDirectory(sessionId);
        if (directory is null || !Directory.Exists(directory))
        {
            return records;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.json").OrderBy(file => file, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return records;
        }

        foreach (string file in files)
        {
            try
            {
                string json = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(json);
                AgentSession? session = AgentSessionSerializer.Deserialize(document.RootElement);
                if (session is null)
                {
                    continue;
                }

                records.Add(new SessionCheckpointRecord(
                    Path.GetFileNameWithoutExtension(file),
                    session.UpdatedAt,
                    session.ChatHistory.Count,
                    "step",
                    json));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // 跳过损坏的检查点文件。
            }
        }

        return records;
    }

    private void DeleteCheckpointFile(string sessionId, string checkpointId)
    {
        string? path = this.CheckpointFilePath(sessionId, checkpointId);
        if (path is null || !File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删除失败不影响回退能力。
        }
    }

    private static string Serialize(AgentSession session)
        => JsonSerializer.Serialize(AgentSessionSerializer.Serialize(session), AgentJson.Indented);

    public async Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken)
    {
        bool deleted = await this._store.DeleteAsync(sessionId, cancellationToken).ConfigureAwait(false);

        // 一并清理检查点目录，避免删除会话后残留快照文件。
        string? checkpointDirectory = this.CheckpointDirectory(sessionId);
        if (checkpointDirectory is not null && Directory.Exists(checkpointDirectory))
        {
            try
            {
                Directory.Delete(checkpointDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 清理失败不影响删除结果。
            }
        }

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
