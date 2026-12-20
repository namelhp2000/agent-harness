using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Security;
using SqlSugar;

namespace AgentHarness.Web;

/// <summary>
/// 多实例写治理中间件：
/// 1) Idempotency-Key：同一用户 + 方法 + 路径 + 键只执行一次，重放已完成响应；
/// 2) 配置变更记录：成功的管理端写操作写入 ah_config_changes，自增 Id 作为全局版本号。
/// </summary>
public static class MultiInstanceMiddlewares
{
    private const string IdempotencyHeader = "Idempotency-Key";
    private const int MaxResponseBytes = 256 * 1024;

    public static IApplicationBuilder UseHarnessIdempotency(
        this IApplicationBuilder app,
        HarnessDatabase? database,
        IHarnessLogger logger)
    {
        if (database is null)
        {
            return app;
        }

        return app.Use(async (context, next) =>
        {
            string? rawKey = context.Request.Headers[IdempotencyHeader].ToString();
            if (string.IsNullOrWhiteSpace(rawKey) ||
                context.Request.Method is not ("POST" or "PUT" or "PATCH" or "DELETE") ||
                context.Request.Path.StartsWithSegments("/api/chat") ||
                context.Request.Path.StartsWithSegments("/api/notifications/stream"))
            {
                await next().ConfigureAwait(false);
                return;
            }

            string scope = ResolveScope(context);
            string key = Hash($"{scope}|{context.Request.Method}|{context.Request.Path}|{rawKey.Trim()}");
            string requestHash = await HashRequestBodyAsync(context).ConfigureAwait(false);

            IdempotencyKeyEntity? existing = await FindAsync(database, key).ConfigureAwait(false);
            if (existing is not null && existing.ExpiresAt <= DateTime.UtcNow)
            {
                await DeleteAsync(database, key).ConfigureAwait(false);
                existing = null;
            }

            if (existing is not null)
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        error = "相同 Idempotency-Key 携带了不同请求体，已拒绝以避免误重放。",
                        code = "idempotency_key_reused",
                    }).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(existing.State, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    HarnessMetrics.Count("idempotency.replay");
                    context.Response.StatusCode = existing.StatusCode ?? StatusCodes.Status200OK;
                    context.Response.ContentType = existing.ContentType ?? "application/json; charset=utf-8";
                    context.Response.Headers["X-Idempotent-Replay"] = "true";
                    await context.Response.WriteAsync(existing.ResponseBody ?? string.Empty).ConfigureAwait(false);
                    return;
                }

                HarnessMetrics.Count("idempotency.inflight");
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                context.Response.Headers.RetryAfter = "1";
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "相同幂等键的请求正在处理中，请稍后重试。",
                    code = "idempotency_in_progress",
                }).ConfigureAwait(false);
                return;
            }

            var reserved = new IdempotencyKeyEntity
            {
                Key = key,
                Scope = scope,
                Method = context.Request.Method,
                Path = context.Request.Path.Value ?? string.Empty,
                RequestHash = requestHash,
                State = "in-progress",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            };
            try
            {
                await database.Db.Insertable(reserved).ExecuteCommandAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 并发同键：让后到者按 409 处理，不重复执行。
                HarnessMetrics.Count("idempotency.conflict");
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "相同幂等键的请求已被其他请求占用，请稍后重试。",
                    code = "idempotency_conflict",
                }).ConfigureAwait(false);
                return;
            }

            Stream originalBody = context.Response.Body;
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            try
            {
                await next().ConfigureAwait(false);
            }
            catch
            {
                context.Response.Body = originalBody;
                await DeleteAsync(database, key).ConfigureAwait(false);
                throw;
            }

            byte[] bytes = buffer.ToArray();
            context.Response.Body = originalBody;
            bool persist = context.Response.StatusCode < 500 && bytes.Length <= MaxResponseBytes;
            if (persist)
            {
                reserved.State = "completed";
                reserved.StatusCode = context.Response.StatusCode;
                reserved.ContentType = context.Response.ContentType;
                reserved.ResponseBody = Encoding.UTF8.GetString(bytes);
                reserved.ExpiresAt = DateTime.UtcNow.AddHours(24);
                try
                {
                    await database.Db.Updateable(reserved).WhereColumns(row => row.Key)
                        .ExecuteCommandAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.Warn("idempotency", $"幂等键完成态写入失败：{ex.Message}");
                }
            }
            else
            {
                await DeleteAsync(database, key).ConfigureAwait(false);
            }

            context.Response.Headers["X-Idempotent-Key"] = rawKey.Trim();
            if (bytes.Length > 0)
            {
                await originalBody.WriteAsync(bytes).ConfigureAwait(false);
            }
        });
    }

    /// <summary>管理端写操作成功后记录配置变更（自增 Id 即公开版本号）。</summary>
    public static IApplicationBuilder UseHarnessConfigChangeTracking(
        this IApplicationBuilder app,
        WebHostState state,
        HarnessDatabase? database,
        IHarnessLogger logger)
    {
        if (database is null)
        {
            return app;
        }

        return app.Use(async (context, next) =>
        {
            await next().ConfigureAwait(false);
            if (context.Response.StatusCode >= 400 ||
                context.Request.Method is not ("POST" or "PUT" or "PATCH" or "DELETE") ||
                !TryResolveConfigChange(context.Request.Path.Value, out string kind, out string? resourceId))
            {
                return;
            }

            try
            {
                AuthPrincipal? principal = context.GetPrincipal();
                long version = await database.RecordConfigChangeAsync(
                        kind,
                        resourceId,
                        context.Request.Method.ToLowerInvariant(),
                        principal?.User.Username,
                        HealthEndpoints.InstanceId,
                        $"{context.Request.Method} {context.Request.Path}")
                    .ConfigureAwait(false);
                // 本实例已经完成写后应用，不需要再被自己的轮询重载一次。
                state.MarkConfigVersion(version);
                HarnessMetrics.Count("config.change");
                logger.Info("config", $"配置变更已记录：kind={kind} id={resourceId} v={version}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warn("config", $"配置变更记录失败（其他实例可能延迟发现）：{ex.Message}");
            }
        });
    }

    private static bool TryResolveConfigChange(string? path, out string kind, out string? resourceId)
    {
        kind = string.Empty;
        resourceId = null;
        if (string.IsNullOrWhiteSpace(path) ||
            !path.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
        {
            return false;
        }

        kind = segments[2].ToLowerInvariant() switch
        {
            "agents" => "agent",
            "models" => "model",
            "tools" => "tool",
            "mcp-servers" => "mcp",
            "skills" => "skill",
            "dicts" => "dict",
            "sys-params" => "param",
            "approval-rules" => "approval",
            "users" or "roles" or "menus" => "rbac",
            "notifications" => "notice",
            "seed" => "seed",
            _ => string.Empty,
        };
        if (string.IsNullOrEmpty(kind))
        {
            if (segments.Length >= 4 && segments[2].Equals("database", StringComparison.OrdinalIgnoreCase) &&
                segments[3].Equals("reseed", StringComparison.OrdinalIgnoreCase))
            {
                kind = "seed";
            }
            else
            {
                return false;
            }
        }

        string[] actions = ["toggle", "default", "duplicate", "bindings", "items", "types", "probe", "reseed"];
        if (segments.Length > 3 && !actions.Contains(segments[3], StringComparer.OrdinalIgnoreCase))
        {
            resourceId = Uri.UnescapeDataString(segments[3]);
        }

        return true;
    }

    private static string ResolveScope(HttpContext context)
    {
        AuthPrincipal? principal = context.GetPrincipal();
        if (principal is not null)
        {
            return "user:" + principal.User.Username;
        }

        string authorization = context.Request.Headers.Authorization.ToString();
        return authorization.Length == 0
            ? "anonymous"
            : "token:" + Hash(authorization)[..16];
    }

    private static async Task<string> HashRequestBodyAsync(HttpContext context)
    {
        if (context.Request.ContentLength is null or 0)
        {
            return Hash(string.Empty);
        }

        if (context.Request.ContentLength > 1024 * 1024)
        {
            return Hash("oversize:" + context.Request.ContentLength);
        }

        context.Request.EnableBuffering();
        using var reader = new StreamReader(
            context.Request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        char[] buffer = new char[16 * 1024];
        int read;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(buffer, 0, read);
            hash.AppendData(bytes);
        }

        context.Request.Body.Position = 0;
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static Task<IdempotencyKeyEntity?> FindAsync(HarnessDatabase database, string key)
        => database.Db.Queryable<IdempotencyKeyEntity>().Where(row => row.Key == key).FirstAsync()!;

    private static async Task DeleteAsync(HarnessDatabase database, string key)
    {
        try
        {
            await database.Db.Deleteable<IdempotencyKeyEntity>().Where(row => row.Key == key)
                .ExecuteCommandAsync().ConfigureAwait(false);
        }
        catch
        {
            // 清理失败交给过期时间兜底。
        }
    }
}

/// <summary>实例注册与心跳：让管理端看到当前有哪些实例、何时最后活跃。</summary>
public sealed class InstanceRegistry
{
    private readonly HarnessDatabase? _database;
    private readonly IHarnessLogger _logger;

    public InstanceRegistry(HarnessDatabase? database, IHarnessLogger logger)
    {
        this._database = database;
        this._logger = logger;
    }

    public async Task RegisterAsync(CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            return;
        }

        var entity = new InstanceEntity
        {
            InstanceId = HealthEndpoints.InstanceId,
            ProcessId = Environment.ProcessId,
            Machine = Environment.MachineName,
            Provider = this._database.Provider,
            StartedAt = DateTime.UtcNow,
            LastSeenAt = DateTime.UtcNow,
            Status = "running",
        };
        try
        {
            await this._database.Db.Storageable(entity)
                .WhereColumns(row => row.InstanceId)
                .ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
            this._logger.Info("instance", $"实例已注册：{entity.InstanceId}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("instance", $"实例注册失败：{ex.Message}");
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (this._database is null)
        {
            return;
        }

        int ticks = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                DateTime now = DateTime.UtcNow;
                using SqlSugarClient db = this._database.CreateIsolatedClient();
                await DbRetry.ExecuteAsync(
                        () => db.Updateable<InstanceEntity>()
                            .SetColumns(row => new InstanceEntity { LastSeenAt = now, Status = "running" })
                            .Where(row => row.InstanceId == HealthEndpoints.InstanceId)
                            .ExecuteCommandAsync(),
                        "instance.heartbeat")
                    .ConfigureAwait(false);

                if (++ticks % 12 == 0)
                {
                    DateTime cutoff = now.AddSeconds(-60);
                    await db.Deleteable<InstanceEntity>()
                        .Where(row => row.InstanceId != HealthEndpoints.InstanceId && row.LastSeenAt < cutoff)
                        .ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                this._logger.Warn("instance", $"实例心跳失败：{ex.Message}");
            }
        }
    }

    public async Task StopAsync()
    {
        if (this._database is null)
        {
            return;
        }

        try
        {
            await this._database.Db.Updateable<InstanceEntity>()
                .SetColumns(row => new InstanceEntity { Status = "stopped", LastSeenAt = DateTime.UtcNow })
                .Where(row => row.InstanceId == HealthEndpoints.InstanceId)
                .ExecuteCommandAsync().ConfigureAwait(false);
        }
        catch
        {
            // 停机路径不再抛异常。
        }
    }
}

/// <summary>
/// 会话运行租约：跨实例保证同一会话同一时刻只有一个执行者。
/// 抢不到时调用方返回 409（可重试），而不是让两个实例各自跑一遍并互相覆盖 payload。
/// </summary>
public sealed class SessionRunLease : IAsyncDisposable
{
    private readonly HarnessDatabase _database;
    private readonly string _sessionId;
    private readonly string _owner;
    private readonly TimeSpan _duration;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _renewTask;

    private SessionRunLease(
        HarnessDatabase database,
        string sessionId,
        string owner,
        TimeSpan duration)
    {
        this._database = database;
        this._sessionId = sessionId;
        this._owner = owner;
        this._duration = duration;
        this._renewTask = Task.Run(this.RenewLoopAsync);
    }

    public static async Task<SessionRunLease?> TryAcquireAsync(
        HarnessDatabase database,
        string sessionId,
        string owner,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        DateTime now = DateTime.UtcNow;
        DateTime until = now + duration;
        using SqlSugarClient db = database.CreateIsolatedClient();
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await db.Insertable(new SessionLeaseEntity
                {
                    SessionId = sessionId,
                    Owner = owner,
                    LeaseUntil = until,
                    UpdatedAt = now,
                }).ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
                HarnessMetrics.Count("session.lease.acquired");
                return new SessionRunLease(database, sessionId, owner, duration);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && DbRetry.IsTransient(ex))
            {
                HarnessMetrics.Count("db.lock.wait");
                if (attempt == 5)
                {
                    HarnessMetrics.Count("session.lease.busy");
                    return null;
                }

                await Task.Delay(DbRetry.Backoff(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                break;
            }
        }

        {
            int rows;
            try
            {
                rows = await DbRetry.ExecuteAsync(
                        () => db.Updateable<SessionLeaseEntity>()
                            .SetColumns(row => new SessionLeaseEntity
                            {
                                Owner = owner,
                                LeaseUntil = until,
                                UpdatedAt = now,
                            })
                            .Where(row => row.SessionId == sessionId &&
                                          (row.Owner == owner || row.LeaseUntil < now))
                            .ExecuteCommandAsync(),
                        "session.lease.acquire")
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 存储不可用（只读库/磁盘故障）时不能当作“会话忙”返回 409，
                // 更不能绕过租约继续执行；明确告知调用方稍后重试。
                HarnessMetrics.Count("session.lease.unavailable");
                throw new SessionLeaseUnavailableException(
                    "会话租约存储不可用：" + ex.Message, ex);
            }

            if (rows > 0)
            {
                HarnessMetrics.Count("session.lease.acquired");
                return new SessionRunLease(database, sessionId, owner, duration);
            }

            HarnessMetrics.Count("session.lease.busy");
            return null;
        }
    }

    private async Task RenewLoopAsync()
    {
        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(5, this._duration.TotalSeconds / 4));
        while (!this._cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, this._cts.Token).ConfigureAwait(false);
                DateTime until = DateTime.UtcNow + this._duration;
                using SqlSugarClient db = this._database.CreateIsolatedClient();
                bool renewed = await DbRetry.ExecuteAsync(
                        () => db.Updateable<SessionLeaseEntity>()
                            .SetColumns(row => new SessionLeaseEntity
                            {
                                LeaseUntil = until,
                                UpdatedAt = DateTime.UtcNow,
                            })
                            .Where(row => row.SessionId == this._sessionId && row.Owner == this._owner)
                            .ExecuteCommandAsync(),
                        "session.lease.renew")
                    .ConfigureAwait(false) > 0;
                if (!renewed)
                {
                    HarnessMetrics.Count("session.lease.lost");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                // 续租失败下一轮再试；租约到期后其他实例可接管。
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        this._cts.Cancel();
        try
        {
            await this._renewTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停止。
        }

        using SqlSugarClient db = this._database.CreateIsolatedClient();
        try
        {
            await DbRetry.ExecuteAsync(
                    () => db.Deleteable<SessionLeaseEntity>()
                        .Where(row => row.SessionId == this._sessionId && row.Owner == this._owner)
                        .ExecuteCommandAsync(),
                    "session.lease.release")
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 释放也写库：库只读/磁盘故障时释放会失败。此时不能把异常抛给运行收尾
            // （会跳过进程内锁释放），租约按 LeaseUntil 自然过期即可。
            HarnessMetrics.Count("session.lease.release.failed");
        }
        finally
        {
            this._cts.Dispose();
        }
    }
}

/// <summary>
/// 会话执行闸门：进程内按会话串行 + 跨实例数据库租约。
/// 必须在“加载会话”之前获取，否则并发请求会各自持有旧快照，后写覆盖先写。
/// </summary>
public sealed class SessionExecution : IAsyncDisposable
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> LocalLocks =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _local;
    private readonly SessionRunLease? _lease;

    private SessionExecution(SemaphoreSlim local, SessionRunLease? lease)
    {
        this._local = local;
        this._lease = lease;
    }

    public static async Task<SessionExecution?> AcquireAsync(
        HarnessDatabase? database,
        string sessionId,
        string owner,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        SemaphoreSlim local = LocalLocks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await local.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (database is null)
        {
            return new SessionExecution(local, null);
        }

        SessionRunLease? lease;
        try
        {
            lease = await SessionRunLease
                .TryAcquireAsync(database, sessionId, owner, duration, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // 租约存储不可用时也必须释放进程内锁，否则同一会话会被永久阻塞。
            local.Release();
            throw;
        }

        if (lease is null)
        {
            local.Release();
            return null;
        }

        return new SessionExecution(local, lease);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (this._lease is not null)
            {
                await this._lease.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            // 无论租约释放是否成功，进程内锁必须释放，否则该会话在本地被永久阻塞。
            this._local.Release();
        }
    }
}

/// <summary>
/// 会话租约存储不可用（只读库、磁盘故障等）：既不是“会话忙”，也不能绕开租约执行，
/// 由端点转成 503，提示稍后重试。
/// </summary>
public sealed class SessionLeaseUnavailableException : Exception
{
    public SessionLeaseUnavailableException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>多实例诊断端点：实例心跳、租约、事件序号重复、配置变更与写治理指标。</summary>
public static class MultiInstanceEndpoints
{
    public static void MapMultiInstanceEndpoints(this WebApplication app, WebHostState state, HarnessDatabase? database)
    {
        app.MapGet("/api/admin/multi-instance", async (CancellationToken cancellationToken) =>
        {
            if (database is null)
            {
                return Results.Ok(new { enabled = false });
            }

            var db = database.Db;
            List<InstanceEntity> instances;
            List<BackgroundStatusCount> tasks;
            try
            {
                instances = await db.Queryable<InstanceEntity>()
                    .OrderBy(row => row.StartedAt).ToListAsync().ConfigureAwait(false);
                tasks = await db.Queryable<BackgroundTaskEntity>()
                    .GroupBy(row => row.Status)
                    .Select(row => new BackgroundStatusCount
                    {
                        Status = row.Status,
                        Count = SqlFunc.AggregateCount(row.Id),
                    })
                    .ToListAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Json(new { enabled = true, error = ex.Message }, statusCode: 503);
            }

            int duplicateSeq = await CountScalarAsync(db,
                "SELECT COUNT(*) FROM (SELECT SessionId, Seq FROM ah_session_events GROUP BY SessionId, Seq HAVING COUNT(*) > 1) t")
                .ConfigureAwait(false);
            int duplicatedDedup = await CountScalarAsync(db,
                "SELECT COUNT(*) FROM (SELECT DedupKey FROM ah_notifications WHERE DedupKey IS NOT NULL AND DedupKey <> '' GROUP BY DedupKey HAVING COUNT(*) > 1) t")
                .ConfigureAwait(false);
            int expiredLeases = await db.Queryable<BackgroundTaskEntity>()
                .Where(row => row.Status == "running" &&
                              (row.LeaseUntil == null || row.LeaseUntil < DateTime.UtcNow))
                .CountAsync().ConfigureAwait(false);
            int idempotency = await db.Queryable<IdempotencyKeyEntity>().CountAsync().ConfigureAwait(false);
            long configVersion = await database.GetConfigVersionAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            return Results.Ok(new
            {
                enabled = true,
                provider = database.Provider,
                sqlite = database.IsSqlite,
                instance = new
                {
                    id = HealthEndpoints.InstanceId,
                    processId = Environment.ProcessId,
                    startedAt = instances.FirstOrDefault(row => row.InstanceId == HealthEndpoints.InstanceId)?.StartedAt,
                    configVersion = state.ConfigVersion,
                },
                instances = instances.Select(row => new
                {
                    id = row.InstanceId,
                    processId = row.ProcessId,
                    machine = row.Machine,
                    provider = row.Provider,
                    status = row.Status,
                    startedAt = row.StartedAt,
                    lastSeenAt = row.LastSeenAt,
                    alive = (DateTime.UtcNow - row.LastSeenAt).TotalSeconds < 30,
                }).ToList(),
                backgroundTasks = new
                {
                    byStatus = tasks.ToDictionary(row => row.Status, row => row.Count, StringComparer.OrdinalIgnoreCase),
                    expiredLeases,
                    attempts = await db.Queryable<BackgroundTaskEntity>().MaxAsync(row => row.Attempt)
                        .ConfigureAwait(false),
                },
                integrity = new
                {
                    duplicateSessionSeq = duplicateSeq,
                    duplicateNotificationDedup = duplicatedDedup,
                    idempotencyKeys = idempotency,
                    configVersion,
                },
                pendingReload = state.PendingReload,
                storage = state.StorageReport is { } report
                    ? new
                    {
                        ok = report.Ok,
                        instance = report.InstanceId,
                        at = report.At,
                        checks = report.Checks,
                    }
                    : null,
                counters = HarnessMetrics.CounterSnapshot(),
            });
        });
    }

    private static async Task<int> CountScalarAsync(SqlSugar.SqlSugarScope db, string sql)
    {
        try
        {
            return await db.Ado.GetIntAsync(sql, new { }).ConfigureAwait(false);
        }
        catch
        {
            return -1;
        }
    }

    private sealed class BackgroundStatusCount
    {
        public string Status { get; set; } = string.Empty;

        public int Count { get; set; }
    }
}
