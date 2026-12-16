using SqlSugar;

namespace AgentHarness.Data;

/// <summary>日志类别：异常 / 操作 / 登录（认证审计）。</summary>
public enum LogKind
{
    Error,
    Operation,
    Login,
}

/// <summary>
/// 统一日志查询条件。所有字段都可空，空值表示不过滤；
/// Page/PageSize 在仓储内统一收敛，避免超大分页拖垮数据库。
/// </summary>
public sealed class LogQuery
{
    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    public string? Level { get; set; }

    public string? UserId { get; set; }

    public string? Module { get; set; }

    public string? Action { get; set; }

    /// <summary>success / failure / denied（操作日志）；登录日志复用 success / failure。</summary>
    public string? Result { get; set; }

    public string? TraceId { get; set; }

    /// <summary>关键字：异常消息/堆栈/路径，操作摘要/目标，登录详情/用户名。</summary>
    public string? Keyword { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 50;

    public int SafePage => Math.Max(1, this.Page);

    public int SafePageSize => Math.Clamp(this.PageSize, 1, 500);
}

public sealed record LogPage<T>(IReadOnlyList<T> Items, long Total, int Page, int PageSize)
{
    public int TotalPages => this.PageSize <= 0 ? 0 : (int)Math.Ceiling(this.Total / (double)this.PageSize);
}

public sealed record LogStoreStats(
    long ErrorCount,
    long OperationCount,
    long LoginCount,
    DateTime? ErrorOldest,
    DateTime? OperationOldest,
    DateTime? LoginOldest);

/// <summary>
/// 日志存储抽象：Web 层只依赖该接口，后续可替换为 ElasticSearch / ClickHouse 等实现，
/// 而不改动异常中间件、操作拦截器和查询 API。
/// </summary>
public interface ILogStore
{
    Task InsertErrorsAsync(IReadOnlyList<ErrorLogEntity> entries, CancellationToken cancellationToken = default);

    Task InsertOperationsAsync(IReadOnlyList<OperationLogEntity> entries, CancellationToken cancellationToken = default);

    Task<LogPage<ErrorLogEntity>> QueryErrorsAsync(LogQuery query);

    Task<LogPage<OperationLogEntity>> QueryOperationsAsync(LogQuery query);

    Task<LogPage<AuthAuditEntity>> QueryLoginAsync(LogQuery query);

    Task<LogStoreStats> GetStatsAsync();

    Task<int> DeleteBeforeAsync(DateTime before, LogKind kind);
}

/// <summary>SqlSugar 日志存储实现：三张表统一分页、过滤与按时间清理。</summary>
public sealed class SqlSugarLogStore : ILogStore
{
    private readonly HarnessDatabase _database;

    /// <summary>
    /// SQLite 对同一连接上的并发语句较敏感（保留期清理、队列落库、API 查询可能同时发生），
    /// 日志库统一串行化，代价很小但能避免 “sqlite3_stmt 已释放” 的竞态。
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SqlSugarLogStore(HarnessDatabase database) => this._database = database;

    private SqlSugarScope Db => this._database.Db;

    public Task InsertErrorsAsync(
        IReadOnlyList<ErrorLogEntity> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0 || cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        return this.WithGateAsync(() => Db.Insertable(entries.ToList()).ExecuteCommandAsync());
    }

    public Task InsertOperationsAsync(
        IReadOnlyList<OperationLogEntity> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0 || cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        return this.WithGateAsync(() => Db.Insertable(entries.ToList()).ExecuteCommandAsync());
    }

    public Task<LogPage<ErrorLogEntity>> QueryErrorsAsync(LogQuery query)
        => this.WithGateAsync(() => this.QueryErrorsCoreAsync(query));

    private async Task<LogPage<ErrorLogEntity>> QueryErrorsCoreAsync(LogQuery query)
    {
        (DateTime? from, DateTime? to, string? keyword) = Normalize(query);
        int page = query.SafePage;
        int pageSize = query.SafePageSize;
        DateTime start = from ?? DateTime.MinValue;
        DateTime end = to ?? DateTime.MaxValue;

        ISugarQueryable<ErrorLogEntity> baseQuery = Db.Queryable<ErrorLogEntity>()
            .WhereIF(from is not null, row => row.At >= start)
            .WhereIF(to is not null, row => row.At <= end)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Level), row => row.Level == query.Level)
            .WhereIF(!string.IsNullOrWhiteSpace(query.UserId),
                row => row.UserId == query.UserId || row.Username == query.UserId)
            .WhereIF(!string.IsNullOrWhiteSpace(query.TraceId), row => row.TraceId == query.TraceId)
            .WhereIF(keyword is not null,
                row => row.Message.Contains(keyword!) ||
                       row.ExceptionType.Contains(keyword!) ||
                       row.Path.Contains(keyword!) ||
                       (row.StackTrace != null && row.StackTrace.Contains(keyword!)));

        long total = await baseQuery.CountAsync();
        List<ErrorLogEntity> items = await baseQuery
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        return new LogPage<ErrorLogEntity>(items, total, page, pageSize);
    }

    public Task<LogPage<OperationLogEntity>> QueryOperationsAsync(LogQuery query)
        => this.WithGateAsync(() => this.QueryOperationsCoreAsync(query));

    private async Task<LogPage<OperationLogEntity>> QueryOperationsCoreAsync(LogQuery query)
    {
        (DateTime? from, DateTime? to, string? keyword) = Normalize(query);
        int page = query.SafePage;
        int pageSize = query.SafePageSize;
        bool? success = ParseSuccess(query.Result);
        DateTime start = from ?? DateTime.MinValue;
        DateTime end = to ?? DateTime.MaxValue;

        ISugarQueryable<OperationLogEntity> baseQuery = Db.Queryable<OperationLogEntity>()
            .WhereIF(from is not null, row => row.At >= start)
            .WhereIF(to is not null, row => row.At <= end)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Level), row => row.Level == query.Level)
            .WhereIF(!string.IsNullOrWhiteSpace(query.UserId),
                row => row.UserId == query.UserId || row.Username == query.UserId)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Module), row => row.Module == query.Module)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Action), row => row.Action == query.Action)
            .WhereIF(success is not null, row => row.Success == success)
            .WhereIF(!string.IsNullOrWhiteSpace(query.TraceId), row => row.TraceId == query.TraceId)
            .WhereIF(keyword is not null,
                row => (row.Target != null && row.Target.Contains(keyword!)) ||
                       (row.Parameters != null && row.Parameters.Contains(keyword!)) ||
                       row.Path.Contains(keyword!) ||
                       (row.ErrorMessage != null && row.ErrorMessage.Contains(keyword!)));

        long total = await baseQuery.CountAsync();
        List<OperationLogEntity> items = await baseQuery
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        return new LogPage<OperationLogEntity>(items, total, page, pageSize);
    }

    public Task<LogPage<AuthAuditEntity>> QueryLoginAsync(LogQuery query)
        => this.WithGateAsync(() => this.QueryLoginCoreAsync(query));

    private async Task<LogPage<AuthAuditEntity>> QueryLoginCoreAsync(LogQuery query)
    {
        (DateTime? from, DateTime? to, string? keyword) = Normalize(query);
        int page = query.SafePage;
        int pageSize = query.SafePageSize;
        bool? success = ParseSuccess(query.Result);
        DateTime start = from ?? DateTime.MinValue;
        DateTime end = to ?? DateTime.MaxValue;

        ISugarQueryable<AuthAuditEntity> baseQuery = Db.Queryable<AuthAuditEntity>()
            .Where(row => row.Category == "auth")
            .WhereIF(from is not null, row => row.At >= start)
            .WhereIF(to is not null, row => row.At <= end)
            .WhereIF(!string.IsNullOrWhiteSpace(query.UserId),
                row => row.UserId == query.UserId ||
                       row.ActorId == query.UserId ||
                       row.Username == query.UserId)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Action), row => row.Action.Contains(query.Action!))
            .WhereIF(success is not null, row => row.Success == success)
            .WhereIF(!string.IsNullOrWhiteSpace(query.TraceId), row => row.TraceId == query.TraceId)
            .WhereIF(keyword is not null,
                row => (row.Detail != null && row.Detail.Contains(keyword!)) ||
                       (row.Username != null && row.Username.Contains(keyword!)) ||
                       (row.Ip != null && row.Ip.Contains(keyword!)));

        long total = await baseQuery.CountAsync();
        List<AuthAuditEntity> items = await baseQuery
            .OrderBy(row => row.Id, OrderByType.Desc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        return new LogPage<AuthAuditEntity>(items, total, page, pageSize);
    }

    public Task<LogStoreStats> GetStatsAsync() => this.WithGateAsync(this.GetStatsCoreAsync);

    private async Task<LogStoreStats> GetStatsCoreAsync()
    {
        long errors = await Db.Queryable<ErrorLogEntity>().CountAsync();
        long operations = await Db.Queryable<OperationLogEntity>().CountAsync();
        long logins = await Db.Queryable<AuthAuditEntity>().Where(row => row.Category == "auth").CountAsync();

        List<ErrorLogEntity> oldestErrors = await Db.Queryable<ErrorLogEntity>()
            .OrderBy(row => row.At, OrderByType.Asc)
            .Take(1)
            .ToListAsync();
        List<OperationLogEntity> oldestOperations = await Db.Queryable<OperationLogEntity>()
            .OrderBy(row => row.At, OrderByType.Asc)
            .Take(1)
            .ToListAsync();
        List<AuthAuditEntity> oldestLogins = await Db.Queryable<AuthAuditEntity>()
            .Where(row => row.Category == "auth")
            .OrderBy(row => row.At, OrderByType.Asc)
            .Take(1)
            .ToListAsync();

        return new LogStoreStats(
            errors,
            operations,
            logins,
            oldestErrors.Count == 0 ? null : oldestErrors[0].At,
            oldestOperations.Count == 0 ? null : oldestOperations[0].At,
            oldestLogins.Count == 0 ? null : oldestLogins[0].At);
    }

    public Task<int> DeleteBeforeAsync(DateTime before, LogKind kind)
        => this.WithGateAsync(() => kind switch
        {
            LogKind.Error => Db.Deleteable<ErrorLogEntity>().Where(row => row.At < before).ExecuteCommandAsync(),
            LogKind.Operation => Db.Deleteable<OperationLogEntity>().Where(row => row.At < before).ExecuteCommandAsync(),
            _ => Db.Deleteable<AuthAuditEntity>()
                .Where(row => row.Category == "auth" && row.At < before)
                .ExecuteCommandAsync(),
        });

    private async Task<T> WithGateAsync<T>(Func<Task<T>> action)
    {
        await this._gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            this._gate.Release();
        }
    }

    private async Task WithGateAsync(Func<Task> action)
    {
        await this._gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            this._gate.Release();
        }
    }

    private static (DateTime? From, DateTime? To, string? Keyword) Normalize(LogQuery query)
    {
        string? keyword = string.IsNullOrWhiteSpace(query.Keyword) ? null : query.Keyword.Trim();
        if (keyword is { Length: > 128 })
        {
            keyword = keyword[..128];
        }

        return (query.From?.ToUniversalTime(), query.To?.ToUniversalTime(), keyword);
    }

    private static bool? ParseSuccess(string? result) => (result ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "success" or "ok" => true,
        "failure" or "failed" or "denied" => false,
        _ => null,
    };
}
