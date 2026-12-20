using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Tools;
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

    /// <summary>
    /// 会话状态的短临界区（回答反问、跳过等）。与 <see cref="Gate"/> 分开：
    /// 运行期间 Gate 被整轮占用，回答接口若复用它会在等待反问时死锁。
    /// </summary>
    public SemaphoreSlim StateGate { get; } = new(1, 1);

    /// <summary>运行中插话队列（由 ChatClientAgent 每轮轮询消费）。</summary>
    public ConcurrentQueue<ChatMessage> Injections { get; } = new();

    /// <summary>事件写入串行化：与运行 Gate 分开，避免保存事件时阻塞回答反问。</summary>
    public SemaphoreSlim EventGate { get; } = new(1, 1);

    /// <summary>待写入的事件（工具/审批等审计事件，由 <see cref="SessionEventSink"/> 入队）。</summary>
    public List<SessionEventDraft> PendingEvents { get; } = [];

    public object PendingLock { get; } = new();

    /// <summary>已写入的最后事件序号；保存时据此检测序号冲突。</summary>
    public long LastEventSeq { get; set; }

    /// <summary>已写入事件的历史条数，用于增量生成消息事件。</summary>
    public int LastEventMessageCount { get; set; }

    /// <summary>是否已写过快照（进程内缓存，避免每次保存都查库）。</summary>
    public bool HasEventSnapshot { get; set; }

    /// <summary>事件游标是否已初始化（进程内只做一次）。</summary>
    public bool EventInitialized { get; set; }

    private readonly object _runLock = new();
    private CancellationTokenSource? _runCts;
    private string? _cancelReason;

    public bool IsRunning => this.Gate.CurrentCount == 0;

    /// <summary>登记本轮运行的取消源（与请求断开令牌联动），供停止接口立即取消。</summary>
    public CancellationToken BeginRun(CancellationToken requestAborted)
    {
        lock (this._runLock)
        {
            this._runCts?.Dispose();
            this._cancelReason = null;
            this._runCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            return this._runCts.Token;
        }
    }

    /// <summary>运行结束：清理取消源，避免后续取消请求误伤下一轮。</summary>
    public void EndRun()
    {
        lock (this._runLock)
        {
            this._runCts?.Dispose();
            this._runCts = null;
        }
    }

    /// <summary>主动停止当前运行（浏览器“停止”按钮 / 断流兜底）。返回是否有运行中的任务被取消。</summary>
    public bool CancelRun(string reason = RunTerminationReasons.UserCancel)
    {
        lock (this._runLock)
        {
            if (this._runCts is null)
            {
                return false;
            }

            try
            {
                this._cancelReason = RunTerminationReasons.Normalize(reason);
                this._runCts.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 解析本轮取消原因：显式停止优先，其次请求断流，最后回退到 user_cancel。
    /// 只读取不清理，宿主在收尾时按需调用 <see cref="ClearCancelReason"/>。
    /// </summary>
    public string ResolveCancelReason(bool requestAborted)
    {
        lock (this._runLock)
        {
            if (!string.IsNullOrWhiteSpace(this._cancelReason))
            {
                return this._cancelReason!;
            }

            return requestAborted ? RunTerminationReasons.Disconnect : RunTerminationReasons.UserCancel;
        }
    }

    public void ClearCancelReason()
    {
        lock (this._runLock)
        {
            this._cancelReason = null;
        }
    }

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
public sealed record SessionCheckpointRecord(string Id, DateTimeOffset At, int MessageCount, string Reason, string Json)
{
    /// <summary>本步骤内被写/编辑/删除的文件快照（用于文件级回退）。</summary>
    public IReadOnlyList<FileSnapshotRecord> Files { get; init; } = [];
}

/// <summary>文件级回退结果。</summary>
public sealed record FileRestoreOutcome(int Restored, int Skipped, IReadOnlyList<FileRestoreItem> Items);

public sealed record FileRestoreItem(string Path, bool Restored, string? Reason);

/// <summary>检查点展示信息（不含正文）。</summary>
public sealed record SessionCheckpointInfo(string Id, DateTimeOffset At, int MessageCount, string Reason, int FileCount = 0);

/// <summary>会话管理：内存缓存 + 文件持久化，按会话加锁。</summary>
public sealed class SessionManager : IAsyncDisposable
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ConcurrentDictionary<string, SessionEntry> _entries = new(StringComparer.Ordinal);
    private readonly IAgentSessionStore _store;
    private readonly ISessionEventStore? _events;
    private readonly string _repoRoot;
    private HarnessConfig _config;

    public SessionManager(
        IAgentSessionStore store,
        HarnessConfig config,
        string repoRoot = ".",
        ISessionEventStore? events = null)
    {
        this._store = store;
        this._config = config;
        this._repoRoot = Path.GetFullPath(repoRoot);
        this._events = events;
    }

    /// <summary>事件存储（数据库未启用时为 null）。</summary>
    public ISessionEventStore? Events => this._events;

    /// <summary>事件溯源是否生效（需要数据库事件存储 + sessions.enableEventSourcing）。</summary>
    public bool EventSourcingEnabled => this._events is not null && this._config.Sessions.EnableEventSourcing;

    /// <summary>配置热重载后同步会话开关（自动保存 / 持久化），无需重启进程。</summary>
    public void UpdateConfig(HarnessConfig config) => this._config = config;

    public static bool IsValidId(string? id) => !string.IsNullOrWhiteSpace(id) && IdPattern.IsMatch(id);

    /// <summary>是否有会话正在运行（用于安全地重载配置）。</summary>
    public bool AnyRunning => this._entries.Values.Any(entry => entry.IsRunning);

    /// <summary>当前运行中的会话数（用于配置挂起提示）。</summary>
    public int RunningCount => this._entries.Values.Count(entry => entry.IsRunning);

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

        SessionEntry entry = this._entries.GetOrAdd(sessionId, _ => new SessionEntry(loaded));
        await this.EnsureEventsInitializedAsync(entry, cancellationToken).ConfigureAwait(false);
        return entry;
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

        SessionEntry entry = this._entries.GetOrAdd(id, _ => new SessionEntry(session));
        await this.EnsureEventsInitializedAsync(entry, cancellationToken).ConfigureAwait(false);
        return entry;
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
            // 团队子会话属于内部会话：保留在内存与数据库中（团队详情会跳转），但不进入普通列表。
            if (!string.IsNullOrWhiteSpace(session.StateBag.GetValue<string>("team_run_id")) ||
                session.StateBag.GetValue<bool>("web_internal"))
            {
                continue;
            }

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

    /// <summary>停机/宿主关闭：取消所有运行中的会话（原因 server_shutdown），返回取消数量。</summary>
    public int CancelAllRuns(string reason = RunTerminationReasons.ServerShutdown)
    {
        int cancelled = 0;
        foreach (SessionEntry entry in this._entries.Values)
        {
            if (entry.CancelRun(reason))
            {
                cancelled++;
            }
        }

        return cancelled;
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
            await this.RecordEventsAsync(entry, cancellationToken).ConfigureAwait(false);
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
        IReadOnlyList<FileSnapshotRecord> files = this._config.Sessions.FileSnapshots
            ? entry.Session.GetService<IFileChangeTracker>()?.Drain() ?? []
            : [];
        var snapshot = new SessionCheckpointRecord(
            id,
            DateTimeOffset.UtcNow,
            entry.Session.ChatHistory.Count,
            reason,
            Serialize(entry.Session))
        {
            Files = files,
        };

        bool merged = false;
        lock (entry.Checkpoints)
        {
            // 同一历史条数不重复记录，避免一次工具批次写入多个等价快照；
            // 但本步骤产生的文件快照必须并入上一条，否则文件级回退会丢步骤。
            if (entry.Checkpoints.Count > 0 &&
                entry.Checkpoints[^1].MessageCount == snapshot.MessageCount)
            {
                if (files.Count > 0)
                {
                    SessionCheckpointRecord last = entry.Checkpoints[^1];
                    entry.Checkpoints[^1] = last with
                    {
                        Files = last.Files
                            .Concat(files)
                            .GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                            .Select(group => group.First())
                            .ToList(),
                    };
                    merged = true;
                }
                else
                {
                    return;
                }
            }
            else
            {
                entry.Checkpoints.Add(snapshot);
                while (entry.Checkpoints.Count > max)
                {
                    SessionCheckpointRecord removed = entry.Checkpoints[0];
                    entry.Checkpoints.RemoveAt(0);
                    this.DeleteCheckpointFile(entry.Session.SessionId, removed.Id);
                }
            }
        }

        await this.WriteCheckpointFileAsync(entry.Session.SessionId, snapshot, cancellationToken).ConfigureAwait(false);
        if (merged)
        {
            SessionCheckpointRecord last;
            lock (entry.Checkpoints)
            {
                last = entry.Checkpoints[^1];
            }

            await this.WriteCheckpointFilesAsync(entry.Session.SessionId, last.Id, last.Files, cancellationToken)
                .ConfigureAwait(false);
        }

        string checkpointId = merged ? entry.Checkpoints[^1].Id : snapshot.Id;
        await this.AppendEventAsync(
                entry,
                new SessionEventDraft(
                    SessionEventTypes.Checkpoint,
                    JsonSerializer.Serialize(
                        new Dictionary<string, object?>
                        {
                            ["checkpointId"] = checkpointId,
                            ["reason"] = reason,
                            ["messageCount"] = entry.Session.ChatHistory.Count,
                            ["fileCount"] = snapshot.Files.Count,
                        },
                        AgentJson.Options),
                    "checkpoint:" + checkpointId),
                "checkpoint",
                cancellationToken)
            .ConfigureAwait(false);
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
            .Select(record => new SessionCheckpointInfo(
                record.Id, record.At, record.MessageCount, record.Reason, record.Files.Count))
            .ToList();
    }

    /// <summary>回退到指定检查点（仅会话状态）；返回是否成功。调用方需持有会话 Gate。</summary>
    public async Task<bool> RestoreCheckpointAsync(
        SessionEntry entry,
        string checkpointId,
        CancellationToken cancellationToken = default)
        => await this.RestoreCheckpointWithFilesAsync(entry, checkpointId, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>
    /// 回退到指定检查点：历史、提供器状态与（可选的）文件快照。
    /// 文件回退默认不覆盖“与工具写后状态不一致”的文件，避免抹掉用户的外部修改。
    /// </summary>
    public async Task<FileRestoreOutcome?> RestoreCheckpointWithFilesAsync(
        SessionEntry entry,
        string checkpointId,
        CancellationToken cancellationToken = default)
    {
        string? json = null;
        IReadOnlyList<FileSnapshotRecord> files = [];
        // 记录「目标检查点及之后所有检查点」见过的文件写后状态。
        // 跨多步回滚时，当前内容通常等于某个更晚检查点的 AfterBase64：
        // 说明文件只被智能体改过，应当允许覆盖；只有不在集合中才视为外部修改。
        var knownAfter = new Dictionary<string, HashSet<string?>>(StringComparer.Ordinal);
        lock (entry.Checkpoints)
        {
            int targetIndex = entry.Checkpoints.FindIndex(item => item.Id == checkpointId);
            SessionCheckpointRecord? record = targetIndex >= 0 ? entry.Checkpoints[targetIndex] : null;
            json = record?.Json;
            files = record?.Files ?? [];
            if (targetIndex >= 0)
            {
                for (int i = targetIndex; i < entry.Checkpoints.Count; i++)
                {
                    foreach (FileSnapshotRecord item in entry.Checkpoints[i].Files)
                    {
                        if (!knownAfter.TryGetValue(item.Path, out HashSet<string?>? values))
                        {
                            values = new HashSet<string?>(StringComparer.Ordinal);
                            knownAfter[item.Path] = values;
                        }

                        values.Add(item.AfterBase64);
                    }
                }
            }
        }

        if (json is null)
        {
            string? path = this.CheckpointFilePath(entry.Session.SessionId, checkpointId);
            if (path is not null && File.Exists(path))
            {
                json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                files = await this.ReadCheckpointFilesAsync(entry.Session.SessionId, checkpointId, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        AgentSession? snapshot;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            snapshot = AgentSessionSerializer.Deserialize(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }

        if (snapshot is null || !string.Equals(snapshot.SessionId, entry.Session.SessionId, StringComparison.Ordinal))
        {
            return null;
        }

        // 回滚是“时间线裁剪”而不是新增分支：先把目标检查点之后的事件/快照全部截断，
        // 再移除后续检查点及其文件。否则用户可以再次回滚到“未来”状态，历史与文件会错乱。
        long? checkpointSeq = await this.FindCheckpointEventSeqAsync(entry.Session.SessionId, checkpointId, cancellationToken)
            .ConfigureAwait(false);
        if (this._events is not null && checkpointSeq is { } cutoff)
        {
            await this._events.TruncateAfterAsync(entry.Session.SessionId, cutoff, cancellationToken).ConfigureAwait(false);
            entry.LastEventSeq = cutoff;
            entry.LastEventMessageCount = snapshot.ChatHistory.Count;
            entry.EventInitialized = true;
            entry.HasEventSnapshot = true;
        }

        List<SessionCheckpointRecord> stale = [];
        lock (entry.Checkpoints)
        {
            int index = entry.Checkpoints.FindIndex(item => item.Id == checkpointId);
            if (index >= 0 && index < entry.Checkpoints.Count - 1)
            {
                stale = entry.Checkpoints.Skip(index + 1).ToList();
                entry.Checkpoints.RemoveRange(index + 1, entry.Checkpoints.Count - index - 1);
            }
        }

        foreach (SessionCheckpointRecord record in stale)
        {
            this.DeleteCheckpointFile(entry.Session.SessionId, record.Id);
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
        await this.AppendEventAsync(
                entry,
                new SessionEventDraft(
                    SessionEventTypes.Restore,
                    JsonSerializer.Serialize(
                        new Dictionary<string, object?>
                        {
                            ["checkpointId"] = checkpointId,
                            ["messageCount"] = entry.Session.ChatHistory.Count,
                        },
                        AgentJson.Options),
                    $"restore:{checkpointId}:{DateTimeOffset.UtcNow.Ticks}"),
                "restore",
                cancellationToken)
            .ConfigureAwait(false);

        return this._config.Sessions.FileSnapshots
            ? await this.RestoreFilesAsync(files, knownAfter, cancellationToken).ConfigureAwait(false)
            : new FileRestoreOutcome(0, 0, []);
    }

    /// <summary>找到检查点事件对应的 Seq；用于回滚时精确截断之后的事件与快照。</summary>
    private async Task<long?> FindCheckpointEventSeqAsync(
        string sessionId,
        string checkpointId,
        CancellationToken cancellationToken)
    {
        if (this._events is null)
        {
            return null;
        }

        long after = 0;
        while (true)
        {
            IReadOnlyList<SessionEventRecord> rows = await this._events
                .ReadAsync(sessionId, after, 500, cancellationToken)
                .ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return null;
            }

            foreach (SessionEventRecord row in rows)
            {
                if (!string.Equals(row.Type, SessionEventTypes.Checkpoint, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    using JsonDocument document = JsonDocument.Parse(row.PayloadJson);
                    if (document.RootElement.TryGetProperty("checkpointId", out JsonElement value) &&
                        string.Equals(value.GetString(), checkpointId, StringComparison.Ordinal))
                    {
                        return row.Seq;
                    }
                }
                catch (JsonException)
                {
                    // 损坏的审计事件不影响回滚，继续扫描。
                }
            }

            after = rows[^1].Seq;
            if (rows.Count < 500)
            {
                return null;
            }
        }
    }

    private async Task<FileRestoreOutcome> RestoreFilesAsync(
        IReadOnlyList<FileSnapshotRecord> files,
        IReadOnlyDictionary<string, HashSet<string?>> knownAfter,
        CancellationToken cancellationToken)
    {
        var items = new List<FileRestoreItem>();
        if (files.Count == 0)
        {
            return new FileRestoreOutcome(0, 0, items);
        }

        string root;
        try
        {
            string configured = this._config.Tools.WorkspaceRoot;
            root = Path.GetFullPath(Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(this._repoRoot, configured));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new FileRestoreOutcome(0, files.Count, [new FileRestoreItem("", false, "工作区路径无效")]);
        }

        long maxBytes = Math.Max(0, this._config.Sessions.MaxSnapshotBytes);
        foreach (FileSnapshotRecord snapshot in files)
        {
            if (snapshot.Skipped)
            {
                items.Add(new FileRestoreItem(snapshot.Path, false, snapshot.SkipReason ?? "未记录文件快照"));
                continue;
            }

            string? full = ResolveWorkspacePath(root, snapshot.Path);
            if (full is null)
            {
                items.Add(new FileRestoreItem(snapshot.Path, false, "路径不在工作区内，已跳过"));
                continue;
            }

            bool exists = File.Exists(full);
            string? current = null;
            try
            {
                if (exists)
                {
                    if (maxBytes > 0 && new FileInfo(full).Length > maxBytes)
                    {
                        items.Add(new FileRestoreItem(snapshot.Path, false, "当前文件超过快照上限，未回退"));
                        continue;
                    }

                    current = Convert.ToBase64String(await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                items.Add(new FileRestoreItem(snapshot.Path, false, $"读取当前文件失败：{ex.Message}"));
                continue;
            }

            bool sameAsAfter = string.Equals(current, snapshot.AfterBase64, StringComparison.Ordinal)
                || (knownAfter.TryGetValue(snapshot.Path, out HashSet<string?>? seen) && seen.Contains(current));
            if (!sameAsAfter && !this._config.Sessions.RollbackOverwriteExternal)
            {
                items.Add(new FileRestoreItem(snapshot.Path, false, "文件在工具执行后又被修改，已跳过（可用 rollbackOverwriteExternal 强制覆盖）"));
                continue;
            }

            try
            {
                if (!snapshot.Existed)
                {
                    if (exists)
                    {
                        File.Delete(full);
                    }

                    items.Add(new FileRestoreItem(snapshot.Path, true, null));
                }
                else if (snapshot.BeforeBase64 is null)
                {
                    items.Add(new FileRestoreItem(snapshot.Path, false, "缺少写前内容，无法还原"));
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    await File.WriteAllBytesAsync(full, Convert.FromBase64String(snapshot.BeforeBase64), cancellationToken)
                        .ConfigureAwait(false);
                    items.Add(new FileRestoreItem(snapshot.Path, true, null));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                items.Add(new FileRestoreItem(snapshot.Path, false, $"写入失败：{ex.Message}"));
            }
        }

        return new FileRestoreOutcome(
            items.Count(item => item.Restored),
            items.Count(item => !item.Restored),
            items);
    }

    private static string? ResolveWorkspacePath(string root, string relativePath)
    {
        try
        {
            string full = Path.GetFullPath(Path.IsPathRooted(relativePath)
                ? relativePath
                : Path.Combine(root, relativePath));
            string rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)
                ? full
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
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
            await this.WriteCheckpointFilesAsync(sessionId, snapshot.Id, snapshot.Files, cancellationToken)
                .ConfigureAwait(false);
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
            files = Directory.EnumerateFiles(directory, "*.json")
                .Where(file => !file.EndsWith(".files.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => file, StringComparer.Ordinal);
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

                string checkpointId = Path.GetFileNameWithoutExtension(file);
                IReadOnlyList<FileSnapshotRecord> snapshots = await this
                    .ReadCheckpointFilesAsync(sessionId, checkpointId, cancellationToken)
                    .ConfigureAwait(false);
                records.Add(new SessionCheckpointRecord(
                    checkpointId,
                    session.UpdatedAt,
                    session.ChatHistory.Count,
                    "step",
                    json)
                {
                    Files = snapshots,
                });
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
        string? filesPath = this.CheckpointFilesPath(sessionId, checkpointId);
        foreach (string? target in new[] { path, filesPath })
        {
            if (target is null || !File.Exists(target))
            {
                continue;
            }

            try
            {
                File.Delete(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 删除失败不影响回退能力。
            }
        }
    }

    private string? CheckpointFilesPath(string sessionId, string checkpointId)
    {
        string? directory = this.CheckpointDirectory(sessionId);
        return directory is null || !IdPattern.IsMatch(checkpointId)
            ? null
            : Path.Combine(directory, checkpointId + ".files.json");
    }

    private async Task WriteCheckpointFilesAsync(
        string sessionId,
        string checkpointId,
        IReadOnlyList<FileSnapshotRecord> files,
        CancellationToken cancellationToken)
    {
        string? path = this.CheckpointFilesPath(sessionId, checkpointId);
        if (path is null)
        {
            return;
        }

        try
        {
            if (files.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(
                    path,
                    JsonSerializer.Serialize(files, AgentJson.Indented),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件快照落盘失败不影响会话回退；内存快照仍可用。
        }
    }

    private async Task<IReadOnlyList<FileSnapshotRecord>> ReadCheckpointFilesAsync(
        string sessionId,
        string checkpointId,
        CancellationToken cancellationToken)
    {
        string? path = this.CheckpointFilesPath(sessionId, checkpointId);
        if (path is null || !File.Exists(path))
        {
            return [];
        }

        try
        {
            string json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<FileSnapshotRecord>>(json) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Serialize(AgentSession session)
        => JsonSerializer.Serialize(AgentSessionSerializer.Serialize(session), AgentJson.Indented);

    /// <summary>
    /// 初始化事件游标：读取最后序号、是否存在快照，并把当前历史条数作为增量起点。
    /// 事件表不可用时静默降级（会话仍按投影正常读写）。
    /// </summary>
    private async Task EnsureEventsInitializedAsync(SessionEntry entry, CancellationToken cancellationToken)
    {
        if (!this.EventSourcingEnabled || entry.EventInitialized)
        {
            return;
        }

        await entry.EventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (entry.EventInitialized)
            {
                return;
            }

            string sessionId = entry.Session.SessionId;
            entry.LastEventSeq = await this._events!.GetLastSeqAsync(sessionId, cancellationToken).ConfigureAwait(false);
            entry.HasEventSnapshot = await this._events.ReadLatestSnapshotAsync(sessionId, cancellationToken)
                .ConfigureAwait(false) is not null;
            entry.LastEventMessageCount = entry.Session.ChatHistory.Count;
            entry.EventInitialized = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 事件存储故障不应阻断会话读取；下次保存时再尝试。
        }
        finally
        {
            entry.EventGate.Release();
        }
    }

    /// <summary>把一次运行产生的工具/审批等审计事件放入待写队列（由下一次保存统一落库）。</summary>
    public void EnqueueEvent(SessionEntry entry, SessionEventDraft draft)
    {
        if (!this.EventSourcingEnabled)
        {
            return;
        }

        lock (entry.PendingLock)
        {
            // 防失控：超长运行最多保留 2000 条审计事件，超出丢弃并保留最后一条计数提示。
            if (entry.PendingEvents.Count >= 2000)
            {
                return;
            }

            entry.PendingEvents.Add(draft);
        }
    }

    /// <summary>
    /// 把新增消息、历史替换与待写审计事件追加到事件表；按需写快照。
    /// 序号冲突时重同步一次（幂等键保证重试不产生重复事件），失败则把事件放回队列。
    /// </summary>
    private async Task RecordEventsAsync(SessionEntry entry, CancellationToken cancellationToken)
    {
        if (!this.EventSourcingEnabled)
        {
            return;
        }

        await entry.EventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int count = entry.Session.ChatHistory.Count;
            var drafts = new List<SessionEventDraft>();
            lock (entry.PendingLock)
            {
                drafts.AddRange(entry.PendingEvents);
                entry.PendingEvents.Clear();
            }

            bool replaced = count < entry.LastEventMessageCount;
            if (replaced)
            {
                drafts.Add(new SessionEventDraft(
                    SessionEventTypes.HistoryReplaced,
                    SessionEventPayloads.StateChange(entry.LastEventMessageCount, count, "history_shrunk"),
                    $"replace:{entry.LastEventSeq}:{count}"));
            }
            else
            {
                for (int index = entry.LastEventMessageCount; index < count; index++)
                {
                    ChatMessage message = entry.Session.ChatHistory[index];
                    drafts.Add(new SessionEventDraft(
                        message.Role == ChatRole.User
                            ? SessionEventTypes.UserMessage
                            : SessionEventTypes.AssistantMessage,
                        SessionEventPayloads.Message(message),
                        SessionEventPayloads.MessageKey(index, message)));
                }
            }

            if (drafts.Count == 0)
            {
                return;
            }

            SessionEventAppendResult result = await this._events!
                .AppendAsync(entry.Session.SessionId, entry.LastEventSeq, drafts, "web", cancellationToken)
                .ConfigureAwait(false);
            if (!result.Ok && result.Conflict)
            {
                // 其他进程/连接已写入：以实际序号为准重试一次。
                entry.LastEventSeq = result.ActualSeq ?? result.LastSeq;
                result = await this._events
                    .AppendAsync(entry.Session.SessionId, entry.LastEventSeq, drafts, "web", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!result.Ok)
            {
                lock (entry.PendingLock)
                {
                    entry.PendingEvents.InsertRange(0, drafts);
                }

                return;
            }

            entry.LastEventSeq = result.LastSeq;
            entry.LastEventMessageCount = count;

            int threshold = Math.Max(5, this._config.Sessions.EventSnapshotEvery);
            if (!entry.HasEventSnapshot || replaced || result.Appended >= threshold)
            {
                await this.SaveEventSnapshotAsync(entry, replaced ? "replace" : "auto", cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 事件落库失败不影响会话主流程；下次保存会补写（幂等键防重复）。
        }
        finally
        {
            entry.EventGate.Release();
        }
    }

    /// <summary>追加一条审计事件（检查点/回滚），并可选写快照。</summary>
    private async Task AppendEventAsync(
        SessionEntry entry,
        SessionEventDraft draft,
        string? snapshotReason,
        CancellationToken cancellationToken)
    {
        if (!this.EventSourcingEnabled)
        {
            return;
        }

        await entry.EventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SessionEventAppendResult result = await this._events!
                .AppendAsync(entry.Session.SessionId, entry.LastEventSeq, [draft], "web", cancellationToken)
                .ConfigureAwait(false);
            if (!result.Ok && result.Conflict)
            {
                entry.LastEventSeq = result.ActualSeq ?? result.LastSeq;
                result = await this._events
                    .AppendAsync(entry.Session.SessionId, entry.LastEventSeq, [draft], "web", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!result.Ok)
            {
                return;
            }

            entry.LastEventSeq = result.LastSeq;
            entry.LastEventMessageCount = entry.Session.ChatHistory.Count;
            if (!string.IsNullOrWhiteSpace(snapshotReason))
            {
                await this.SaveEventSnapshotAsync(entry, snapshotReason, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 审计事件失败不影响主流程。
        }
        finally
        {
            entry.EventGate.Release();
        }
    }

    private async Task SaveEventSnapshotAsync(SessionEntry entry, string reason, CancellationToken cancellationToken)
    {
        if (!this.EventSourcingEnabled)
        {
            return;
        }

        if (entry.Session.ChatHistory.Count == 0)
        {
            return;
        }

        await this._events!.SaveSnapshotAsync(
                entry.Session.SessionId,
                entry.LastEventSeq,
                Serialize(entry.Session),
                entry.Session.ChatHistory.Count,
                reason,
                cancellationToken)
            .ConfigureAwait(false);
        entry.HasEventSnapshot = true;
    }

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
