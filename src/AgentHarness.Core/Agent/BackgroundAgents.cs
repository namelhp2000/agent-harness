using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Agent;

/// <summary>后台任务状态。</summary>
[JsonConverter(typeof(BackgroundTaskStatusConverter))]
public enum BackgroundTaskStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled,
    TimedOut,

    /// <summary>进程重启时仍未结束的任务；持久化状态标记为中断，避免“消失”。</summary>
    Interrupted,
}

/// <summary>后台任务状态（JSON 使用小写字符串，便于前端与工具结果直接消费）。</summary>
public sealed class BackgroundTaskStatusConverter : JsonConverter<BackgroundTaskStatus>
{
    public override BackgroundTaskStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        return Enum.TryParse(value, ignoreCase: true, out BackgroundTaskStatus status)
            ? status
            : throw new JsonException($"未知后台任务状态：{value}");
    }

    public override void Write(Utf8JsonWriter writer, BackgroundTaskStatus value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString().ToLowerInvariant());
}

/// <summary>后台智能体限制（并发、超时、深度、每个会话任务数）。</summary>
public sealed class BackgroundAgentOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>同时运行的后台任务上限。</summary>
    public int MaxConcurrent { get; set; } = 2;

    /// <summary>单个后台任务的总超时（含排队时间）。</summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>同一父会话最多派生的任务数。</summary>
    public int MaxTasksPerSession { get; set; } = 8;

    /// <summary>保留的已完成任务数（超出后清理最旧的）。</summary>
    public int MaxRetainedTasks { get; set; } = 100;

    /// <summary>回读结果的最大字符数。</summary>
    public int MaxResultChars { get; set; } = 8000;

    /// <summary>允许的派生深度：1 表示只允许父智能体派生一层。</summary>
    public int MaxDepth { get; set; } = 1;

    /// <summary>派生工具是否需要人工审批。</summary>
    public bool RequireApproval { get; set; }

    /// <summary>后台任务的审批策略：inherit（继承父运行）/ deny（全部拒绝）/ all（全部放行）。</summary>
    public string ApprovalMode { get; set; } = "inherit";

    /// <summary>允许派生的智能体档案；为空表示不限制。</summary>
    public List<string> AllowedAgents { get; } = [];
}

public sealed class BackgroundTaskRequest
{
    public string Prompt { get; set; } = string.Empty;

    public string? AgentId { get; set; }

    public string? Title { get; set; }

    /// <summary>发起任务的父会话 ID，用于按会话隔离查询。</summary>
    public string? OwnerSessionId { get; set; }
}

/// <summary>后台任务快照（序列化给模型 / Web API）。</summary>
public sealed class BackgroundTaskInfo
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required string Prompt { get; init; }

    public string? AgentId { get; init; }

    public string? OwnerSessionId { get; init; }

    public BackgroundTaskStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>子任务使用的独立会话 ID。</summary>
    public string? ChildSessionId { get; set; }

    public string? Result { get; set; }

    public string? Error { get; set; }

    public int Depth { get; init; }

    /// <summary>认领/执行次数；租约过期回收时递增，用于审计“是否重复执行”。</summary>
    public int Attempt { get; set; }

    /// <summary>当前租约持有者实例 ID。</summary>
    public string? LeaseOwner { get; set; }

    /// <summary>租约到期时间（UTC）。</summary>
    public DateTimeOffset? LeaseUntil { get; set; }

    /// <summary>最近一次心跳时间（UTC）。</summary>
    public DateTimeOffset? HeartbeatAt { get; set; }

    /// <summary>
    /// 取消原因（见 <see cref="RunTerminationReasons"/>）：user_cancel / parent_cancel /
    /// server_shutdown / timeout；未取消为 null。旧消费者可继续只看 Status。
    /// </summary>
    public string? CancelReason { get; set; }

    public long DurationMs => this.StartedAt is { } started
        ? (long)((this.CompletedAt ?? DateTimeOffset.UtcNow) - started).TotalMilliseconds
        : 0;

    public BackgroundTaskInfo Snapshot() => (BackgroundTaskInfo)this.MemberwiseClone();
}

/// <summary>后台智能体宿主：派生子任务、查询状态、回读结果、取消。</summary>
public interface IBackgroundAgentHost
{
    Task<BackgroundTaskInfo> SpawnAsync(BackgroundTaskRequest request, CancellationToken cancellationToken = default);

    IReadOnlyList<BackgroundTaskInfo> List(string? ownerSessionId = null);

    BackgroundTaskInfo? Get(string id);

    Task<BackgroundTaskInfo?> CancelAsync(string id);

    /// <summary>
    /// 父运行取消/断流/关闭时批量传播取消到该会话派生的后台任务；
    /// 任务落库为 cancelled 并记录原因，避免孤儿运行继续写会话。
    /// </summary>
    Task<int> CancelByParentAsync(string ownerSessionId, string reason = RunTerminationReasons.ParentCancel);

    Task<BackgroundTaskInfo?> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// 后台任务重试结果：Found=false 表示任务不存在；Requeued=false 且 Found=true 表示当前状态不可重试。
/// </summary>
public sealed record BackgroundRequeueOutcome(bool Requeued, bool Found, string? Status);

/// <summary>
/// 后台任务持久化：落库任务状态（排队/运行/完成/失败/中断），
/// 进程重启后仍可查询；运行中的任务在启动时标记为 Interrupted。
/// </summary>
public interface IBackgroundTaskStore
{
    Task<IReadOnlyList<BackgroundTaskInfo>> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>按 ID 读取持久化任务（其他实例刚插入、本进程缓存尚未加载时使用）。</summary>
    Task<BackgroundTaskInfo?> GetAsync(string id, CancellationToken cancellationToken = default)
        => Task.FromResult<BackgroundTaskInfo?>(null);

    Task SaveAsync(BackgroundTaskInfo info, CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// 原子认领：仅当任务仍为 queued 时把状态改为 running 并写入租约，返回 true 表示本实例获得执行权。
    /// 默认实现返回 false（内存存储不支持跨实例租约）。
    /// </summary>
    Task<bool> TryClaimAsync(
        string id,
        string owner,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>续租：仅租约持有者且任务仍 running 时成功。</summary>
    Task<bool> RenewLeaseAsync(
        string id,
        string owner,
        DateTimeOffset leaseUntil,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>列出可认领的排队任务（不含租约未过期的 running）。</summary>
    Task<IReadOnlyList<BackgroundTaskInfo>> ListClaimableAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<BackgroundTaskInfo>>([]);

    /// <summary>租约过期回收：把 running 且租约过期的任务标记为 interrupted，绝不重复执行。</summary>
    Task<int> ReclaimExpiredAsync(
        DateTimeOffset now,
        string reason,
        CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    /// <summary>
    /// 显式重试：仅允许把终态（interrupted/failed/timedout/cancelled）任务原子地改回 queued，
    /// 由调度器重新认领；同一任务重复点击只有第一次成功（条件 UPDATE）。
    /// </summary>
    Task<BackgroundRequeueOutcome> TryRequeueAsync(
        string id,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new BackgroundRequeueOutcome(false, false, null));

    /// <summary>带租约条件的状态回写：非持有者写入返回 false，避免覆盖其他实例的任务。</summary>
    async Task<bool> UpdateLeasedAsync(
        BackgroundTaskInfo info,
        string owner,
        CancellationToken cancellationToken = default)
    {
        await this.SaveAsync(info, cancellationToken).ConfigureAwait(false);
        return true;
    }
}

/// <summary>
/// 后台智能体管理器（对应 agent-framework 的 BackgroundAgentsProvider 语义）：
/// 父智能体派生子任务 → 后台并发执行 → 状态查询 → 结果回读 → 取消，
/// 并受并发、超时、深度与“每个会话任务数”限制。
/// </summary>
public sealed class BackgroundAgentManager : IBackgroundAgentHost, IAsyncDisposable
{
    private static readonly AsyncLocal<int> Depth = new();

    private readonly Func<string?, CancellationToken, Task<AIAgent>> _agentResolver;
    private readonly BackgroundAgentOptions _options;
    private readonly IHarnessLogger _logger;
    private readonly Func<IToolApprovalPolicy?>? _approvalProvider;
    private readonly IBackgroundTaskStore? _store;
    private readonly ConcurrentDictionary<string, BackgroundTaskState> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BackgroundTaskInfo> _persisted = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly string _instanceId;
    private readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(30);
    private Task? _dispatcher;
    private bool _disposed;

    public BackgroundAgentManager(
        Func<string?, CancellationToken, Task<AIAgent>> agentResolver,
        BackgroundAgentOptions? options = null,
        IHarnessLogger? logger = null,
        Func<IToolApprovalPolicy?>? approvalProvider = null,
        IBackgroundTaskStore? store = null)
    {
        this._agentResolver = agentResolver ?? throw new ArgumentNullException(nameof(agentResolver));
        this._options = options ?? new BackgroundAgentOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._approvalProvider = approvalProvider;
        this._store = store;
        this._gate = new SemaphoreSlim(Math.Max(1, this._options.MaxConcurrent), Math.Max(1, this._options.MaxConcurrent));
        this._instanceId = Environment.GetEnvironmentVariable("HARNESS_INSTANCE_ID") is { Length: > 0 } configured
            ? configured
            : $"{Environment.MachineName}-{Environment.ProcessId}";
        if (store is not null)
        {
            this._dispatcher = Task.Run(this.DispatchLoopAsync);
        }
    }

    public BackgroundAgentOptions Options => this._options;

    /// <summary>
    /// 启动时加载持久化任务：不再把其他实例的 running 任务一律标记中断，
    /// 只回收“租约已过期”的孤儿任务；queued 任务由调度循环原子认领。
    /// </summary>
    public async Task LoadPersistedAsync(CancellationToken cancellationToken = default)
    {
        if (this._store is null)
        {
            return;
        }

        await this._store.ReclaimExpiredAsync(DateTimeOffset.UtcNow, "租约过期，任务已回收（未重复执行）。", cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<BackgroundTaskInfo> rows = await this._store.LoadAsync(cancellationToken).ConfigureAwait(false);
        foreach (BackgroundTaskInfo row in rows)
        {
            this._persisted[row.Id] = row;
        }
    }

    private async Task PersistAsync(BackgroundTaskInfo info, CancellationToken cancellationToken = default)
    {
        if (this._store is null)
        {
            return;
        }

        try
        {
            await this._store.UpdateLeasedAsync(info.Snapshot(), this._instanceId, cancellationToken).ConfigureAwait(false);
            this._persisted[info.Id] = info.Snapshot();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("background", $"后台任务 {info.Id} 状态持久化失败：{ex.Message}");
        }
    }

    private void PersistInBackground(BackgroundTaskInfo info)
    {
        if (this._store is null)
        {
            return;
        }

        _ = Task.Run(() => this.PersistAsync(info), CancellationToken.None);
    }

    /// <summary>当前执行链条的深度（根智能体为 0）。</summary>
    public static int CurrentDepth => Depth.Value;

    public async Task<BackgroundTaskInfo> SpawnAsync(BackgroundTaskRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(this._disposed, this);
        if (!this._options.Enabled)
        {
            throw new InvalidOperationException("后台智能体能力已禁用（backgroundAgents.enabled=false）。");
        }

        string prompt = (request.Prompt ?? string.Empty).Trim();
        if (prompt.Length is 0 or > 20000)
        {
            throw new ArgumentException("后台任务 prompt 长度需在 1-20000 字符之间。", nameof(request));
        }

        int childDepth = Depth.Value + 1;
        if (this._options.MaxDepth <= 0 || childDepth > this._options.MaxDepth)
        {
            throw new InvalidOperationException(
                $"后台任务嵌套深度已达上限（maxDepth={this._options.MaxDepth}），拒绝继续派生。");
        }

        string? agentId = string.IsNullOrWhiteSpace(request.AgentId) ? null : request.AgentId.Trim();
        if (agentId is not null &&
            this._options.AllowedAgents.Count > 0 &&
            !this._options.AllowedAgents.Contains(agentId, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"智能体 '{agentId}' 不在后台任务允许列表中（{string.Join(", ", this._options.AllowedAgents)}）。");
        }

        string? owner = string.IsNullOrWhiteSpace(request.OwnerSessionId) ? null : request.OwnerSessionId.Trim();
        int active = this._tasks.Values.Count(task =>
            string.Equals(task.Info.OwnerSessionId, owner, StringComparison.Ordinal) &&
            task.Info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running);
        if (active >= this._options.MaxTasksPerSession)
        {
            throw new InvalidOperationException(
                $"当前会话的后台任务已达上限（{this._options.MaxTasksPerSession} 个），请等待完成或取消后再派生。");
        }

        // 全局唯一 ID：时间戳 + 随机后缀，避免两个实例同时生成 bg-0001 撞主键。
        string id = "bg-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6];
        var info = new BackgroundTaskInfo
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(request.Title) ? BuildTitle(prompt) : request.Title.Trim(),
            Prompt = prompt,
            AgentId = agentId,
            OwnerSessionId = owner,
            Status = BackgroundTaskStatus.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
            Depth = childDepth,
        };

        // 先落“排队”状态；任何实例都可以认领，进程在启动前退出也不会丢任务。
        if (this._store is not null)
        {
            await this._store.SaveAsync(info.Snapshot(), cancellationToken).ConfigureAwait(false);
            this._persisted[id] = info.Snapshot();
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(this._disposeCts.Token);
        if (this._options.TimeoutSeconds > 0)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(this._options.TimeoutSeconds));
        }

        if (await this.TryClaimAsync(info, cts, cancellationToken).ConfigureAwait(false))
        {
            this._logger.Info("background", $"已派生并认领后台任务 {id}（深度 {childDepth}）：{info.Title}");
        }
        else
        {
            cts.Dispose();
            this._logger.Info("background", $"后台任务 {id} 已入队，等待任意实例认领：{info.Title}");
        }

        return info.Snapshot();
    }

    /// <summary>原子认领并启动任务；返回 false 表示其他实例已先认领。</summary>
    private async Task<bool> TryClaimAsync(
        BackgroundTaskInfo info,
        CancellationTokenSource cts,
        CancellationToken cancellationToken)
    {
        if (this._store is not null)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool claimed = await this._store
                .TryClaimAsync(info.Id, this._instanceId, now, this._leaseDuration, cancellationToken)
                .ConfigureAwait(false);
            if (!claimed)
            {
                return false;
            }

            info.Status = BackgroundTaskStatus.Running;
            info.StartedAt = now;
            info.LeaseOwner = this._instanceId;
            info.LeaseUntil = now + this._leaseDuration;
            info.HeartbeatAt = now;
            info.Attempt += 1;
        }
        else
        {
            info.Status = BackgroundTaskStatus.Running;
            info.StartedAt = DateTimeOffset.UtcNow;
        }

        var state = new BackgroundTaskState(info, cts, this.ResolveApprovalPolicy());
        this._tasks[info.Id] = state;
        this._persisted[info.Id] = info.Snapshot();
        state.RunTask = Task.Run(() => this.RunAsync(state), CancellationToken.None);
        return true;
    }

    /// <summary>后台调度：周期性回收过期租约、认领排队任务。多实例各自运行，认领由条件 UPDATE 保证唯一。</summary>
    private async Task DispatchLoopAsync()
    {
        while (!this._disposed && !this._disposeCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), this._disposeCts.Token).ConfigureAwait(false);
                if (this._store is null)
                {
                    continue;
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;
                int reclaimed = await this._store
                    .ReclaimExpiredAsync(now, "租约过期，任务已回收（未重复执行）。", this._disposeCts.Token)
                    .ConfigureAwait(false);
                if (reclaimed > 0)
                {
                    AgentHarness.Core.Diagnostics.HarnessMetrics.Count("background.lease.reclaim", reclaimed);
                    this._logger.Warn("background", $"回收 {reclaimed} 个租约过期的后台任务（标记 interrupted，不重复执行）。");
                }

                int active = this._tasks.Values.Count(task =>
                    task.Info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running);
                int capacity = Math.Max(0, this._options.MaxConcurrent - active);
                IReadOnlyList<BackgroundTaskInfo> rows = await this._store
                    .ListClaimableAsync(now, Math.Max(1, capacity), this._disposeCts.Token)
                    .ConfigureAwait(false);
                foreach (BackgroundTaskInfo row in rows.Take(capacity))
                {
                    if (this._tasks.ContainsKey(row.Id))
                    {
                        continue;
                    }

                    var cts = CancellationTokenSource.CreateLinkedTokenSource(this._disposeCts.Token);
                    if (this._options.TimeoutSeconds > 0)
                    {
                        cts.CancelAfter(TimeSpan.FromSeconds(this._options.TimeoutSeconds));
                    }

                    if (await this.TryClaimAsync(row, cts, this._disposeCts.Token).ConfigureAwait(false))
                    {
                        this._logger.Info("background", $"调度器认领后台任务 {row.Id}：{row.Title}");
                    }
                    else
                    {
                        cts.Dispose();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                this._logger.Warn("background", $"后台任务调度循环异常：{ex.Message}");
            }
        }
    }

    /// <summary>是否有排队/运行中的后台任务（配置热重载前检查，避免释放仍被任务使用的运行时）。</summary>
    public bool AnyRunning => this._tasks.Values.Any(task =>
        task.Info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running);

    public IReadOnlyList<BackgroundTaskInfo> List(string? ownerSessionId = null)
    {
        Dictionary<string, BackgroundTaskInfo> merged = new(StringComparer.OrdinalIgnoreCase);
        foreach (BackgroundTaskState task in this._tasks.Values)
        {
            merged[task.Info.Id] = task.Snapshot();
        }

        foreach ((string id, BackgroundTaskInfo info) in this._persisted)
        {
            merged.TryAdd(id, info.Snapshot());
        }

        return merged.Values
            .Where(task => ownerSessionId is null ||
                           string.Equals(task.OwnerSessionId, ownerSessionId, StringComparison.Ordinal))
            .OrderByDescending(task => task.CreatedAt)
            .Select(task => task.Snapshot())
            .ToList();
    }

    public BackgroundTaskInfo? Get(string id)
    {
        if (this._tasks.TryGetValue(id ?? string.Empty, out BackgroundTaskState? state))
        {
            return state.Snapshot();
        }

        return this._persisted.TryGetValue(id ?? string.Empty, out BackgroundTaskInfo? info)
            ? info.Snapshot()
            : null;
    }

    public Task<BackgroundTaskInfo?> CancelAsync(string id)
    {
        string key = id ?? string.Empty;
        if (!this._tasks.TryGetValue(key, out BackgroundTaskState? state))
        {
            return Task.FromResult(this.Get(key));
        }

        if (state.Info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running)
        {
            state.CancelReason = RunTerminationReasons.UserCancel;
            state.Cts.Cancel();
        }

        return Task.FromResult<BackgroundTaskInfo?>(state.Snapshot());
    }

    /// <summary>
    /// 读取任务详情：优先本进程缓存，未命中时回源数据库（其他实例创建的任务）。
    /// </summary>
    public async Task<BackgroundTaskInfo?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        BackgroundTaskInfo? local = this.Get(id);
        if (local is not null || this._store is null || string.IsNullOrWhiteSpace(id))
        {
            return local;
        }

        BackgroundTaskInfo? persisted = await this._store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (persisted is not null)
        {
            this._persisted[id] = persisted;
        }

        return persisted;
    }

    /// <summary>
    /// 显式重试终态任务：原子改回 queued，由任意实例的调度器重新认领。
    /// 重复点击、运行中/排队中的任务都返回不可重试，保证同一 Attempt 至多执行一次。
    /// </summary>
    public async Task<BackgroundRequeueOutcome> RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        string key = id ?? string.Empty;
        if (this._tasks.TryGetValue(key, out BackgroundTaskState? state) &&
            state.Info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running)
        {
            return new BackgroundRequeueOutcome(false, true, state.Info.Status.ToString().ToLowerInvariant());
        }

        if (this._store is null)
        {
            return new BackgroundRequeueOutcome(
                false,
                this._persisted.ContainsKey(key),
                "store_disabled");
        }

        BackgroundRequeueOutcome outcome = await this._store
            .TryRequeueAsync(key, DateTimeOffset.UtcNow, cancellationToken)
            .ConfigureAwait(false);
        if (!outcome.Requeued)
        {
            return outcome;
        }

        if (this._persisted.TryGetValue(key, out BackgroundTaskInfo? persisted))
        {
            persisted.Status = BackgroundTaskStatus.Queued;
            persisted.Error = null;
            persisted.Result = null;
            persisted.ChildSessionId = null;
            persisted.CompletedAt = null;
            persisted.LeaseOwner = null;
            persisted.LeaseUntil = null;
            persisted.HeartbeatAt = null;
        }

        HarnessMetrics.Count("background.retry");
        this._logger.Info("background", $"后台任务 {key} 已重试入队（Attempt 将在认领时 +1）。");
        return new BackgroundRequeueOutcome(true, true, "queued");
    }

    /// <summary>
    /// 父运行取消传播：只取消该会话未结束的后台任务，返回实际发出取消的任务数。
    /// 取消是协作式的，任务会在下一个可取消点结束并落库 cancelled + 原因。
    /// </summary>
    public Task<int> CancelByParentAsync(string ownerSessionId, string reason = RunTerminationReasons.ParentCancel)
    {
        string owner = ownerSessionId ?? string.Empty;
        string normalized = RunTerminationReasons.Normalize(reason);
        int cancelled = 0;
        foreach (BackgroundTaskState state in this._tasks.Values)
        {
            if (!string.Equals(state.Info.OwnerSessionId, owner, StringComparison.Ordinal) ||
                state.Info.Status is not (BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running))
            {
                continue;
            }

            state.CancelReason = normalized;
            try
            {
                state.Cts.Cancel();
                cancelled++;
            }
            catch (ObjectDisposedException)
            {
                // 任务刚好结束：忽略。
            }
        }

        if (cancelled > 0)
        {
            this._logger.Info("background", $"父运行取消传播：会话 {owner} 的 {cancelled} 个后台任务已请求取消（{normalized}）。");
        }

        return Task.FromResult(cancelled);
    }

    public async Task<BackgroundTaskInfo?> WaitAsync(string id, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        string key = id ?? string.Empty;
        if (!this._tasks.TryGetValue(key, out BackgroundTaskState? state))
        {
            return this.Get(key);
        }

        try
        {
            await Task.WhenAny(state.Completion.Task, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 调用方取消等待：返回当前快照。
        }

        return state.Snapshot();
    }

    private async Task RunAsync(BackgroundTaskState state)
    {
        BackgroundTaskInfo info = state.Info;
        // 心跳必须在等待本地并发槽之前启动：否则高并发认领后排队超过租约时长，
        // 会被其他实例误判为孤儿任务回收。
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(state.Cts.Token, this._disposeCts.Token);
        Task? heartbeat = this._store is null
            ? null
            : Task.Run(() => this.HeartbeatAsync(state, heartbeatCts.Token), CancellationToken.None);
        try
        {
            await this._gate.WaitAsync(state.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            heartbeatCts.Cancel();
            if (heartbeat is not null)
            {
                try
                {
                    await heartbeat.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常停止心跳。
                }
            }

            await this.GateWaitCancelledAsync(state).ConfigureAwait(false);
            return;
        }

        try
        {
            info.Status = BackgroundTaskStatus.Running;
            info.StartedAt ??= DateTimeOffset.UtcNow;
            await this.PersistAsync(info, state.Cts.Token).ConfigureAwait(false);

            AIAgent agent = await this._agentResolver(info.AgentId, state.Cts.Token).ConfigureAwait(false);
            AgentSession session = await agent.CreateSessionAsync(state.Cts.Token).ConfigureAwait(false);
            info.ChildSessionId = session.SessionId;
            await this.PersistAsync(info, state.Cts.Token).ConfigureAwait(false);

            var runOptions = new AgentRunOptions
            {
                ApprovalPolicy = state.ApprovalPolicy,
                EventSink = new DelegateAgentEventSink(agentEvent =>
                {
                    if (agentEvent is WarningEvent warning)
                    {
                        this._logger.Warn("background", $"[{info.Id}] {warning.Message}");
                    }
                }),
            };

            int previousDepth = Depth.Value;
            Depth.Value = info.Depth;
            AgentResponse response;
            try
            {
                response = await agent
                    .RunAsync([ChatMessage.User(info.Prompt)], session, runOptions, state.Cts.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                Depth.Value = previousDepth;
            }

            string text = response.Text;
            if (string.IsNullOrWhiteSpace(text))
            {
                text = string.Join(
                    "\n",
                    response.Messages
                        .Where(message => message.Role == ChatRole.Assistant)
                        .Select(message => message.Text)
                        .Where(value => !string.IsNullOrWhiteSpace(value)));
            }

            info.Result = Truncate(text, this._options.MaxResultChars);
            await this.CompleteAsync(state, BackgroundTaskStatus.Completed);
        }
        catch (OperationCanceledException)
        {
            await this.GateWaitCancelledAsync(state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            info.Error = ex.Message;
            await this.CompleteAsync(state, BackgroundTaskStatus.Failed);
            this._logger.Warn("background", $"后台任务 {state.Info.Id} 失败：{ex.Message}");
        }
        finally
        {
            heartbeatCts.Cancel();
            if (heartbeat is not null)
            {
                try
                {
                    await heartbeat.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常停止心跳。
                }
            }

            this._gate.Release();
            this.Trim();
        }
    }

    /// <summary>租约心跳：续租失败说明其他实例已回收，本实例立即取消执行，避免双写。</summary>
    private async Task HeartbeatAsync(BackgroundTaskState state, CancellationToken cancellationToken)
    {
        if (this._store is null)
        {
            return;
        }

        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(2, this._leaseDuration.TotalSeconds / 3));
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                bool renewed = await this._store
                    .RenewLeaseAsync(state.Info.Id, this._instanceId, now + this._leaseDuration, cancellationToken)
                    .ConfigureAwait(false);
                if (!renewed)
                {
                    AgentHarness.Core.Diagnostics.HarnessMetrics.Count("background.lease.lost");
                    this._logger.Warn("background", $"后台任务 {state.Info.Id} 租约已失效，停止本地执行。");
                    state.CancelReason ??= RunTerminationReasons.ParentCancel;
                    state.Cts.Cancel();
                    return;
                }

                state.Info.HeartbeatAt = now;
                state.Info.LeaseUntil = now + this._leaseDuration;
                state.Info.LeaseOwner = this._instanceId;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                this._logger.Warn("background", $"后台任务 {state.Info.Id} 心跳失败：{ex.Message}");
            }
        }
    }

    /// <summary>排队/运行阶段被取消：按显式原因落库为 cancelled 或 timed out。</summary>
    private async Task GateWaitCancelledAsync(BackgroundTaskState state)
    {
        string reason = this.ResolveCancelReason(state);
        BackgroundTaskStatus status = reason == RunTerminationReasons.Timeout
            ? BackgroundTaskStatus.TimedOut
            : BackgroundTaskStatus.Cancelled;
        await this.CompleteAsync(state, status, reason).ConfigureAwait(false);
    }

    /// <summary>取消原因优先级：显式传播（父取消/关闭/用户）> 关闭令牌 > 超时。</summary>
    private string ResolveCancelReason(BackgroundTaskState state)
    {
        if (!string.IsNullOrWhiteSpace(state.CancelReason))
        {
            return state.CancelReason!;
        }

        if (this._disposeCts.IsCancellationRequested)
        {
            return RunTerminationReasons.ServerShutdown;
        }

        return RunTerminationReasons.Timeout;
    }

    private async Task CompleteAsync(BackgroundTaskState state, BackgroundTaskStatus status, string? cancelReason = null)
    {
        BackgroundTaskInfo info = state.Info;
        info.Status = status;
        info.CompletedAt = DateTimeOffset.UtcNow;
        info.CancelReason = cancelReason ?? info.CancelReason;

        if (status == BackgroundTaskStatus.Cancelled && string.IsNullOrEmpty(info.Error))
        {
            info.Error = info.CancelReason switch
            {
                RunTerminationReasons.ParentCancel => "父运行已取消，任务随之终止。",
                RunTerminationReasons.ServerShutdown => "服务关闭，任务已终止。",
                RunTerminationReasons.Timeout => "任务超时。",
                _ => "任务已取消。",
            };
        }
        else if (status == BackgroundTaskStatus.TimedOut)
        {
            info.CancelReason ??= RunTerminationReasons.Timeout;
            info.Error = $"任务超时（{this._options.TimeoutSeconds}s）。";
        }

        this._logger.Info(
            "background",
            $"后台任务 {info.Id} 结束：{status}" +
            (info.CancelReason is null ? string.Empty : $"（{info.CancelReason}）") +
            $"，耗时 {info.DurationMs}ms" +
            (status == BackgroundTaskStatus.Completed ? $"，结果 {info.Result?.Length ?? 0} 字符" : $"（{info.Error}）"));

        await this.PersistAsync(info, CancellationToken.None).ConfigureAwait(false);
        state.Completion.TrySetResult(true);
        state.Cts.Dispose();
    }

    private IToolApprovalPolicy? ResolveApprovalPolicy()
    {
        string mode = (this._options.ApprovalMode ?? "inherit").Trim().ToLowerInvariant();
        if (mode is "all" or "approveall" or "auto")
        {
            return new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll);
        }

        if (mode is "deny" or "denyall" or "strict")
        {
            return PolicyToolApprovalPolicy.DenyAllTools;
        }

        return AIAgent.CurrentRunContext?.Options?.ApprovalPolicy
            ?? this._approvalProvider?.Invoke()
            ?? PolicyToolApprovalPolicy.DenyAllTools;
    }

    private void Trim()
    {
        if (this._options.MaxRetainedTasks <= 0)
        {
            return;
        }

        List<BackgroundTaskInfo> finished = this.List()
            .Where(task => task.Status is BackgroundTaskStatus.Completed
                or BackgroundTaskStatus.Failed
                or BackgroundTaskStatus.Cancelled
                or BackgroundTaskStatus.TimedOut
                or BackgroundTaskStatus.Interrupted)
            .OrderBy(task => task.CompletedAt)
            .ToList();

        int excess = finished.Count - this._options.MaxRetainedTasks;
        for (int i = 0; i < excess; i++)
        {
            string id = finished[i].Id;
            this._tasks.TryRemove(id, out _);
            this._persisted.TryRemove(id, out _);
            if (this._store is not null)
            {
                _ = Task.Run(() => this._store.DeleteAsync(id), CancellationToken.None);
            }
        }
    }

    private static string BuildTitle(string prompt)
    {
        string singleLine = prompt.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return Text.TextTruncation.Truncate(singleLine, 40, "…");
    }

    private static string Truncate(string value, int maxChars)
        => Text.TextTruncation.Truncate(value, maxChars, "\n...[后台任务结果已截断]");

    public async ValueTask DisposeAsync()
    {
        if (this._disposed)
        {
            return;
        }

        this._disposed = true;
        foreach (BackgroundTaskState task in this._tasks.Values)
        {
            if (task.Info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running)
            {
                task.CancelReason ??= RunTerminationReasons.ServerShutdown;
            }
        }

        this._disposeCts.Cancel();

        if (this._dispatcher is not null)
        {
            try
            {
                await this._dispatcher.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // 调度循环未及时退出：进程退出即可。
            }
        }

        try
        {
            await Task.WhenAll(this._tasks.Values.Select(task => task.RunTask))
                .WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // 关闭时有任务未及时结束：进程退出即可，避免阻塞宿主。
        }

        this._disposeCts.Dispose();
        this._gate.Dispose();
    }

    private sealed class BackgroundTaskState(BackgroundTaskInfo info, CancellationTokenSource cts, IToolApprovalPolicy? approvalPolicy)
    {
        public BackgroundTaskInfo Info { get; } = info;

        public CancellationTokenSource Cts { get; } = cts;

        public IToolApprovalPolicy? ApprovalPolicy { get; } = approvalPolicy;

        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunTask { get; set; } = Task.CompletedTask;

        /// <summary>取消原因（user_cancel / parent_cancel / server_shutdown / timeout）。</summary>
        public volatile string? CancelReason;

        public BackgroundTaskInfo Snapshot() => this.Info.Snapshot();
    }
}

/// <summary>
/// 后台智能体上下文提供器：把 spawn / status / result / cancel / list 暴露为工具，
/// 并在系统提示词中说明“先派生、稍后回读”的协作方式。
/// </summary>
public sealed class BackgroundAgentsProvider : AIContextProvider
{
    private readonly IBackgroundAgentHost _host;
    private readonly BackgroundAgentOptions _options;
    private readonly IHarnessLogger _logger;

    public BackgroundAgentsProvider(
        IBackgroundAgentHost host,
        BackgroundAgentOptions? options = null,
        IHarnessLogger? logger = null)
    {
        this._host = host ?? throw new ArgumentNullException(nameof(host));
        this._options = options ?? new BackgroundAgentOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public override IReadOnlyList<string> StateKeys => ["background_agents"];

    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                this.SpawnAsync,
                "background_spawn",
                "派生一个后台子智能体执行独立任务，立即返回任务 ID；稍后用 background_result 回读结果。",
                requiresApproval: this._options.RequireApproval,
                category: "background"),
            AIFunctionFactory.Create(
                (string? task_id = null) => this.Status(task_id),
                "background_status",
                "查询后台任务状态；task_id 为空时列出当前会话的全部后台任务。",
                category: "background"),
            AIFunctionFactory.Create(
                (string task_id, int wait_seconds = 0) => this.ResultAsync(task_id, wait_seconds),
                "background_result",
                "回读后台任务结果；wait_seconds 大于 0 时最多等待该秒数直到任务结束。",
                category: "background"),
            AIFunctionFactory.Create(
                (string task_id) => this.CancelAsync(task_id),
                "background_cancel",
                "请求取消一个后台任务。",
                category: "background"),
            AIFunctionFactory.Create(
                () => this.ListJson(),
                "background_list",
                "列出当前会话派生的全部后台任务。",
                category: "background"),
        };

        string instructions = $"""
            ## 后台智能体（Background Agents）
            你可以把耗时且独立的工作交给后台子智能体，自己继续与用户交互：
            1. 用 `background_spawn` 派生任务（prompt 必须自包含，子任务看不到本会话历史）；
            2. 立即继续其他工作，稍后用 `background_status` / `background_result` 查看进度与结果；
            3. 不再需要的任务可用 `background_cancel` 取消；
            4. 限制：最多 {this._options.MaxConcurrent} 个并发、单任务超时 {this._options.TimeoutSeconds}s、派生深度 {this._options.MaxDepth}。
            """.Trim();

        return new ValueTask<AIContext>(new AIContext { Instructions = instructions, Tools = tools });
    }

    private async Task<string> SpawnAsync(string prompt, string? agent = null, string? title = null)
    {
        string? owner = AIAgent.CurrentRunContext?.Session.SessionId;
        try
        {
            BackgroundTaskInfo info = await this._host
                .SpawnAsync(new BackgroundTaskRequest
                {
                    Prompt = prompt,
                    AgentId = agent,
                    Title = title,
                    OwnerSessionId = owner,
                })
                .ConfigureAwait(false);

            return Serialize(new
            {
                ok = true,
                taskId = info.Id,
                status = info.Status.ToString().ToLowerInvariant(),
                agent = info.AgentId,
                title = info.Title,
                message = "任务已在后台启动，继续当前工作即可；需要结果时调用 background_result。",
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            return Serialize(new { ok = false, error = ex.Message });
        }
    }

    private string Status(string? taskId)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            BackgroundTaskInfo? info = this._host.Get(taskId.Trim());
            return info is null
                ? Serialize(new { ok = false, error = $"未找到后台任务 '{taskId}'。" })
                : Serialize(new { ok = true, task = info });
        }

        return this.ListJson();
    }

    private async Task<string> ResultAsync(string taskId, int waitSeconds)
    {
        int wait = Math.Clamp(waitSeconds, 0, 60);
        BackgroundTaskInfo? info = wait > 0
            ? await this._host.WaitAsync(taskId.Trim(), TimeSpan.FromSeconds(wait)).ConfigureAwait(false)
            : this._host.Get(taskId.Trim());

        if (info is null)
        {
            return Serialize(new { ok = false, error = $"未找到后台任务 '{taskId}'。" });
        }

        return info.Status == BackgroundTaskStatus.Completed
            ? Serialize(new { ok = true, taskId = info.Id, status = "completed", result = info.Result })
            : Serialize(new
            {
                ok = false,
                taskId = info.Id,
                status = info.Status.ToString().ToLowerInvariant(),
                error = info.Error,
                hint = "任务尚未完成；稍后再调用 background_result，或先用 background_status 查看进度。",
            });
    }

    private async Task<string> CancelAsync(string taskId)
    {
        BackgroundTaskInfo? info = await this._host.CancelAsync(taskId.Trim()).ConfigureAwait(false);
        return info is null
            ? Serialize(new { ok = false, error = $"未找到后台任务 '{taskId}'。" })
            : Serialize(new
            {
                ok = true,
                taskId = info.Id,
                status = info.Status.ToString().ToLowerInvariant(),
                message = info.Status is BackgroundTaskStatus.Completed or BackgroundTaskStatus.Failed
                    ? "任务已结束，取消请求未生效。"
                    : "已请求取消，任务会在下一个可取消点终止。",
            });
    }

    private string ListJson()
    {
        string? owner = AIAgent.CurrentRunContext?.Session.SessionId;
        IReadOnlyList<BackgroundTaskInfo> tasks = this._host.List(owner);
        return Serialize(new { ok = true, count = tasks.Count, tasks });
    }

    private string Serialize(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value, AgentJson.Indented);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException)
        {
            this._logger.Warn("background", $"序列化后台任务结果失败：{ex.Message}");
            return "{\"ok\":false,\"error\":\"后台任务结果序列化失败。\"}";
        }
    }
}
