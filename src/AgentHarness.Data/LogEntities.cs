using SqlSugar;

namespace AgentHarness.Data;

/// <summary>
/// 异常日志：由全局异常中间件统一写入，字段覆盖排查所需的请求上下文。
/// 参数与堆栈在写入前已完成脱敏/截断，绝不保存密码、令牌等敏感原文。
/// </summary>
[SugarTable("ah_error_logs", "异常日志")]
[SugarIndex("ix_ah_error_logs_at", nameof(At), OrderByType.Desc)]
[SugarIndex("ix_ah_error_logs_trace", nameof(TraceId), OrderByType.Asc)]
[SugarIndex("ix_ah_error_logs_level_at", nameof(Level), OrderByType.Asc, nameof(At), OrderByType.Desc)]
[SugarIndex("ix_ah_error_logs_user", nameof(UserId), OrderByType.Asc)]
public sealed class ErrorLogEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(At), ColumnDescription = "发生时间（UTC）")]
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>error（未处理异常）/ warning（请求错误或客户端取消）。</summary>
    [SugarColumn(ColumnName = nameof(Level), Length = 16, DefaultValue = "'error'", ColumnDescription = "级别：error/warning")]
    public string Level { get; set; } = "error";

    /// <summary>W3C TraceId（32 位十六进制）或请求标识，用于与操作日志/前端错误关联。</summary>
    [SugarColumn(ColumnName = nameof(TraceId), Length = 64, IsNullable = true, ColumnDescription = "关联 TraceId")]
    public string? TraceId { get; set; }

    [SugarColumn(ColumnName = nameof(ExceptionType), Length = 256, DefaultValue = "''", ColumnDescription = "异常类型全名")]
    public string ExceptionType { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(Message), Length = 1000, DefaultValue = "''", ColumnDescription = "异常消息（截断）")]
    public string Message { get; set; } = string.Empty;

    /// <summary>完整堆栈（含内部异常），已按配置截断；SQL Server 下由启动迁移转为 nvarchar(max)，避免行超限。</summary>
    [SugarColumn(ColumnName = nameof(StackTrace), ColumnDataType = "TEXT", IsNullable = true, ColumnDescription = "异常堆栈（截断）")]
    public string? StackTrace { get; set; }

    [SugarColumn(ColumnName = nameof(Method), Length = 8, DefaultValue = "'GET'", ColumnDescription = "HTTP 方法")]
    public string Method { get; set; } = "GET";

    [SugarColumn(ColumnName = nameof(Path), Length = 512, DefaultValue = "''", ColumnDescription = "请求路径")]
    public string Path { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(QueryString), Length = 1024, IsNullable = true, ColumnDescription = "脱敏后的查询串")]
    public string? QueryString { get; set; }

    /// <summary>脱敏后的请求参数摘要（JSON 或表单键值）。</summary>
    [SugarColumn(ColumnName = nameof(Parameters), Length = 2000, IsNullable = true, ColumnDescription = "脱敏参数摘要")]
    public string? Parameters { get; set; }

    [SugarColumn(ColumnName = nameof(StatusCode), DefaultValue = "500", ColumnDescription = "返回状态码")]
    public int StatusCode { get; set; } = 500;

    [SugarColumn(ColumnName = nameof(DurationMs), DefaultValue = "0", ColumnDescription = "请求耗时（毫秒）")]
    public double DurationMs { get; set; }

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, IsNullable = true, ColumnDescription = "用户 ID")]
    public string? UserId { get; set; }

    [SugarColumn(ColumnName = nameof(Username), Length = 64, IsNullable = true, ColumnDescription = "用户名")]
    public string? Username { get; set; }

    [SugarColumn(ColumnName = nameof(Ip), Length = 64, IsNullable = true, ColumnDescription = "客户端 IP")]
    public string? Ip { get; set; }

    [SugarColumn(ColumnName = nameof(UserAgent), Length = 512, IsNullable = true, ColumnDescription = "客户端 User-Agent")]
    public string? UserAgent { get; set; }
}

/// <summary>
/// 操作日志：由操作日志拦截器（AOP 特性 + 中间件）采集管理与写操作，
/// 通过异步队列落库，不阻塞主流程。参数摘要已脱敏。
/// </summary>
[SugarTable("ah_operation_logs", "操作日志")]
[SugarIndex("ix_ah_operation_logs_at", nameof(At), OrderByType.Desc)]
[SugarIndex("ix_ah_operation_logs_trace", nameof(TraceId), OrderByType.Asc)]
[SugarIndex("ix_ah_operation_logs_module_action_at", nameof(Module), OrderByType.Asc, nameof(Action), OrderByType.Asc, nameof(At), OrderByType.Desc)]
[SugarIndex("ix_ah_operation_logs_user", nameof(UserId), OrderByType.Asc)]
[SugarIndex("ix_ah_operation_logs_result_at", nameof(Success), OrderByType.Asc, nameof(At), OrderByType.Desc)]
public sealed class OperationLogEntity
{
    [SugarColumn(ColumnName = nameof(Id), IsPrimaryKey = true, IsIdentity = true, ColumnDescription = "自增主键")]
    public int Id { get; set; }

    [SugarColumn(ColumnName = nameof(At), ColumnDescription = "发生时间（UTC）")]
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>info（成功）/ warning（4xx）/ error（5xx 或异常）。</summary>
    [SugarColumn(ColumnName = nameof(Level), Length = 16, DefaultValue = "'info'", ColumnDescription = "级别：info/warning/error")]
    public string Level { get; set; } = "info";

    [SugarColumn(ColumnName = nameof(TraceId), Length = 64, IsNullable = true, ColumnDescription = "关联 TraceId")]
    public string? TraceId { get; set; }

    /// <summary>模块标识（agents / models / users / logs ...），前端按字典展示中文名。</summary>
    [SugarColumn(ColumnName = nameof(Module), Length = 64, DefaultValue = "''", ColumnDescription = "业务模块")]
    public string Module { get; set; } = string.Empty;

    /// <summary>动作（create / update / delete / toggle / export / cleanup ...）。</summary>
    [SugarColumn(ColumnName = nameof(Action), Length = 64, DefaultValue = "''", ColumnDescription = "操作动作")]
    public string Action { get; set; } = string.Empty;

    /// <summary>操作目标（实体 ID、权限码、文件名等）。</summary>
    [SugarColumn(ColumnName = nameof(Target), Length = 256, IsNullable = true, ColumnDescription = "操作目标")]
    public string? Target { get; set; }

    [SugarColumn(ColumnName = nameof(Method), Length = 8, DefaultValue = "'POST'", ColumnDescription = "HTTP 方法")]
    public string Method { get; set; } = "POST";

    [SugarColumn(ColumnName = nameof(Path), Length = 512, DefaultValue = "''", ColumnDescription = "请求路径")]
    public string Path { get; set; } = string.Empty;

    [SugarColumn(ColumnName = nameof(QueryString), Length = 1024, IsNullable = true, ColumnDescription = "脱敏后的查询串")]
    public string? QueryString { get; set; }

    /// <summary>脱敏后的参数摘要。</summary>
    [SugarColumn(ColumnName = nameof(Parameters), Length = 2000, IsNullable = true, ColumnDescription = "脱敏参数摘要")]
    public string? Parameters { get; set; }

    [SugarColumn(ColumnName = nameof(StatusCode), DefaultValue = "0", ColumnDescription = "返回状态码")]
    public int StatusCode { get; set; }

    [SugarColumn(ColumnName = nameof(Success), DefaultValue = "0", ColumnDescription = "是否成功")]
    public bool Success { get; set; }

    [SugarColumn(ColumnName = nameof(DurationMs), DefaultValue = "0", ColumnDescription = "请求耗时（毫秒）")]
    public double DurationMs { get; set; }

    [SugarColumn(ColumnName = nameof(UserId), Length = 64, IsNullable = true, ColumnDescription = "用户 ID")]
    public string? UserId { get; set; }

    [SugarColumn(ColumnName = nameof(Username), Length = 64, IsNullable = true, ColumnDescription = "用户名")]
    public string? Username { get; set; }

    [SugarColumn(ColumnName = nameof(Ip), Length = 64, IsNullable = true, ColumnDescription = "客户端 IP")]
    public string? Ip { get; set; }

    [SugarColumn(ColumnName = nameof(UserAgent), Length = 512, IsNullable = true, ColumnDescription = "客户端 User-Agent")]
    public string? UserAgent { get; set; }

    [SugarColumn(ColumnName = nameof(ErrorMessage), Length = 1000, IsNullable = true, ColumnDescription = "失败错误摘要")]
    public string? ErrorMessage { get; set; }
}
