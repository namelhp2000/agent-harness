using System.Diagnostics;
using System.Text.Json;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Security;
using Microsoft.AspNetCore.Http.Features;

namespace AgentHarness.Web.Logging;

/// <summary>
/// 操作日志特性：在端点上声明模块/动作，优先于按路径推导。
/// 用法：app.MapPost("/api/admin/logs/cleanup", ...).WithMetadata(new OperationLogAttribute("logs", "cleanup"));
/// 这样新增接口只需加一个特性即可纳入统一采集，无需改中间件。
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
public sealed class OperationLogAttribute : Attribute
{
    public OperationLogAttribute(string? module = null, string? action = null)
    {
        this.Module = module;
        this.Action = action;
    }

    public string? Module { get; }

    public string? Action { get; }
}

/// <summary>
/// HTTP 日志适配层：TraceId、异常捕获、操作采集。
/// 放在 Web 项目而不是 Hosting，是为了让 Hosting 保持与 ASP.NET Core 无关，
/// 便于 CLI/Worker 复用 LogCenter 而无需引入 Web 框架。
/// </summary>
public static class LogMiddlewares
{
    private const string TraceItemKey = "harness.traceId";

    private static readonly HashSet<string> VerbSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "toggle", "default", "copy", "run", "import", "export", "cleanup", "reset-password",
        "revoke", "probe", "transaction-probe", "reload", "inject", "cancel", "tree", "file",
    };

    private static readonly Dictionary<string, string> ModuleAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mcp-servers"] = "mcp",
        ["background-tasks"] = "background",
        ["approval-mode"] = "approval",
        ["approval-rules"] = "approval",
        ["approvals"] = "approval",
        ["database"] = "database",
        ["seed"] = "seed",
        ["logs"] = "logs",
    };

    /// <summary>为每个请求分配 TraceId，写入响应头与 AsyncLocal 上下文（供认证审计复用）。</summary>
    public static IApplicationBuilder UseHarnessRequestTrace(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            string traceId = ResolveTraceId(context);
            context.TraceIdentifier = traceId;
            context.Items[TraceItemKey] = traceId;
            context.Response.Headers["X-Trace-Id"] = traceId;
            RequestLogScope.Current = new RequestLogContext(
                traceId,
                context.Connection.RemoteIpAddress?.ToString(),
                Truncate(context.Request.Headers.UserAgent.ToString(), 512),
                null,
                null);

            await next().ConfigureAwait(false);
        });
    }

    /// <summary>请求级耗时计数：区分“服务端处理慢”与“客户端/网络慢”，供性能基线与 /api/admin/metrics 使用。</summary>
    public static IApplicationBuilder UseHarnessRequestMetrics(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                await next().ConfigureAwait(false);
            }
            finally
            {
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    AgentHarness.Core.Diagnostics.HarnessMetrics.Count("http.request");
                    AgentHarness.Core.Diagnostics.HarnessMetrics.AddMicros(
                        "http.ms",
                        (long)(Stopwatch.GetElapsedTime(started).TotalMicroseconds));
                }
            }
        });
    }

    /// <summary>
    /// 全局异常处理：捕获未处理异常 → 写异常日志（脱敏参数/堆栈/耗时/IP/UA/用户）
    /// → 对外返回带 TraceId 的标准错误体。客户端断开与已开始响应的场景只记录不重写响应。
    /// </summary>
    public static IApplicationBuilder UseHarnessExceptionLogging(this IApplicationBuilder app, LogCenter logs)
    {
        return app.Use(async (context, next) =>
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await next().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // 客户端主动断开：不写错误响应，避免噪音。
            }
            catch (BadHttpRequestException ex)
            {
                stopwatch.Stop();
                await WriteErrorAsync(context, logs, ex, 400, "bad_request", "请求格式不正确。", stopwatch.Elapsed.TotalMilliseconds)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                await WriteErrorAsync(context, logs, ex, 500, "internal_error", "服务器内部错误，请稍后重试。", stopwatch.Elapsed.TotalMilliseconds)
                    .ConfigureAwait(false);
            }
        });
    }

    /// <summary>
    /// 操作日志拦截器：采集所有 /api 写操作（POST/PUT/PATCH/DELETE）与导出动作。
    /// 请求线程只做入队；数据库写入由 LogCenter 后台批量完成。
    /// </summary>
    public static IApplicationBuilder UseHarnessOperationLogging(this IApplicationBuilder app, LogCenter logs)
    {
        return app.Use(async (context, next) =>
        {
            if (!ShouldLog(context, logs.Settings))
            {
                await next().ConfigureAwait(false);
                return;
            }

            if (logs.Settings.CaptureRequestBody && context.Request.ContentLength is > 0 and <= 128 * 1024)
            {
                context.Request.EnableBuffering();
            }

            var stopwatch = Stopwatch.StartNew();
            OperationDescriptor descriptor = await ResolveDescriptorAsync(context).ConfigureAwait(false);
            string parameters = await ReadParametersAsync(context, logs.Settings).ConfigureAwait(false);
            bool success = true;
            int statusCode = 0;
            string? error = null;

            try
            {
                await next().ConfigureAwait(false);
                statusCode = context.Response.StatusCode;
                success = statusCode < 400;
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                stopwatch.Stop();
                TryWrite(
                    logs,
                    context,
                    descriptor,
                    parameters,
                    false,
                    499,
                    stopwatch.Elapsed.TotalMilliseconds,
                    null,
                    LogLevels.Warn);
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                success = false;
                statusCode = 500;
                error = ex.GetType().Name + ": " + ex.Message;
                TryWrite(logs, context, descriptor, parameters, success, statusCode, stopwatch.Elapsed.TotalMilliseconds, error, "error");
                throw;
            }

            stopwatch.Stop();
            TryWrite(
                logs,
                context,
                descriptor,
                parameters,
                success,
                statusCode,
                stopwatch.Elapsed.TotalMilliseconds,
                error,
                LogLevels.FromStatus(statusCode));
        });
    }

    /// <summary>读取并重置请求体位置；调用方需先 EnableBuffering。</summary>
    public static async Task<string> ReadBodyAsync(HttpContext context, int maxChars)
    {
        if (!context.Request.Body.CanSeek)
        {
            return string.Empty;
        }

        long position = context.Request.Body.Position;
        context.Request.Body.Position = 0;
        using var reader = new StreamReader(
            context.Request.Body,
            context.Request.ContentType?.Contains("charset=utf-8", StringComparison.OrdinalIgnoreCase) == true
                ? System.Text.Encoding.UTF8
                : System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        char[] buffer = new char[Math.Min(Math.Max(maxChars, 256), 16 * 1024)];
        int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), context.RequestAborted).ConfigureAwait(false);
        context.Request.Body.Position = position;
        return new string(buffer, 0, read);
    }

    public static string? TraceId(this HttpContext context)
        => context.Items.TryGetValue(TraceItemKey, out object? value) ? value as string : context.TraceIdentifier;

    private static async Task WriteErrorAsync(
        HttpContext context,
        LogCenter logs,
        Exception exception,
        int statusCode,
        string code,
        string message,
        double durationMs)
    {
        string traceId = context.TraceId() ?? string.Empty;
        string parameters = await ReadParametersAsync(context, logs.Settings).ConfigureAwait(false);
        AuthPrincipal? principal = context.GetPrincipal();

        var entry = new ErrorLogEntity
        {
            At = DateTime.UtcNow,
            Level = statusCode >= 500 ? LogLevels.Error : LogLevels.Warn,
            TraceId = traceId,
            ExceptionType = Truncate(exception.GetType().FullName ?? exception.GetType().Name, 256),
            Message = Truncate(exception.Message, 1000),
            StackTrace = Truncate(exception.ToString(), logs.Settings.MaxStackChars),
            Method = context.Request.Method,
            Path = Truncate(context.Request.Path.Value ?? string.Empty, 512),
            QueryString = SensitiveDataMasker.MaskQuery(
                context.Request.QueryString.Value,
                Math.Min(logs.Settings.MaxParameterChars, 1024),
                logs.Settings.SensitiveKeys),
            Parameters = parameters,
            StatusCode = statusCode,
            DurationMs = Math.Round(durationMs, 2),
            UserId = principal?.User.Id ?? RequestLogScope.Current?.UserId,
            Username = principal?.User.Username ?? RequestLogScope.Current?.Username,
            Ip = context.Connection.RemoteIpAddress?.ToString() ?? RequestLogScope.Current?.Ip,
            UserAgent = Truncate(context.Request.Headers.UserAgent.ToString(), 512),
        };
        logs.TryWriteError(entry);

        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["X-Trace-Id"] = traceId;
        await context.Response.WriteAsJsonAsync(new
        {
            error = message,
            code,
            traceId,
            path = context.Request.Path.Value,
            timestamp = DateTimeOffset.UtcNow,
        }).ConfigureAwait(false);
    }

    private static void TryWrite(
        LogCenter logs,
        HttpContext context,
        OperationDescriptor descriptor,
        string parameters,
        bool success,
        int statusCode,
        double durationMs,
        string? error,
        string level)
    {
        AuthPrincipal? principal = context.GetPrincipal();
        logs.TryWriteOperation(new OperationLogEntity
        {
            At = DateTime.UtcNow,
            Level = level,
            TraceId = context.TraceId(),
            Module = Truncate(descriptor.Module, 64),
            Action = Truncate(descriptor.Action, 64),
            Target = Truncate(descriptor.Target, 256),
            Method = context.Request.Method,
            Path = Truncate(context.Request.Path.Value ?? string.Empty, 512),
            QueryString = SensitiveDataMasker.MaskQuery(
                context.Request.QueryString.Value,
                1024,
                logs.Settings.SensitiveKeys),
            Parameters = parameters,
            StatusCode = statusCode,
            Success = success,
            DurationMs = Math.Round(durationMs, 2),
            UserId = principal?.User.Id ?? RequestLogScope.Current?.UserId,
            Username = principal?.User.Username ?? RequestLogScope.Current?.Username,
            Ip = context.Connection.RemoteIpAddress?.ToString() ?? RequestLogScope.Current?.Ip,
            UserAgent = Truncate(context.Request.Headers.UserAgent.ToString(), 512),
            ErrorMessage = Truncate(error, 1000),
        });
    }

    private static async Task<string> ReadParametersAsync(HttpContext context, LogSettings settings)
    {
        int maxChars = Math.Max(128, settings.MaxParameterChars);
        if (!settings.CaptureRequestBody)
        {
            return SensitiveDataMasker.MaskQuery(context.Request.QueryString.Value, maxChars, settings.SensitiveKeys);
        }

        string contentType = context.Request.ContentType ?? string.Empty;
        string body;
        if (contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            body = $"[multipart/form-data, {context.Request.ContentLength ?? 0} bytes]";
        }
        else
        {
            body = await ReadBodyAsync(context, maxChars * 2).ConfigureAwait(false);
        }

        string masked = contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            ? SensitiveDataMasker.MaskJson(body, maxChars, settings.SensitiveKeys)
            : SensitiveDataMasker.MaskText(body, maxChars, settings.SensitiveKeys);
        if (masked.Length > 0)
        {
            return masked;
        }

        return SensitiveDataMasker.MaskQuery(context.Request.QueryString.Value, maxChars, settings.SensitiveKeys);
    }

    private static bool ShouldLog(HttpContext context, LogSettings settings)
    {
        string path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string ignored in settings.IgnoredPaths)
        {
            if (!string.IsNullOrWhiteSpace(ignored) &&
                path.StartsWith(ignored, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (context.GetEndpoint()?.Metadata.GetMetadata<OperationLogAttribute>() is not null)
        {
            return true;
        }

        bool read = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
        if (read)
        {
            return path.EndsWith("/export", StringComparison.OrdinalIgnoreCase);
        }

        return !HttpMethods.IsOptions(context.Request.Method);
    }

    private static async Task<OperationDescriptor> ResolveDescriptorAsync(HttpContext context)
    {
        OperationLogAttribute? attribute = context.GetEndpoint()?.Metadata.GetMetadata<OperationLogAttribute>();
        string path = context.Request.Path.Value ?? string.Empty;
        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int start = 0;
        if (segments.Length >= 2 && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            start = segments[1].Equals("admin", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        }

        string module = segments.Length > start ? segments[start].ToLowerInvariant() : "api";
        if (ModuleAliases.TryGetValue(module, out string? alias))
        {
            module = alias;
        }

        string? targetSegment = null;
        string? verb = null;
        for (int index = start + 1; index < segments.Length; index++)
        {
            string segment = segments[index];
            if (VerbSegments.Contains(segment))
            {
                verb = segment.ToLowerInvariant();
                continue;
            }

            targetSegment ??= segment;
        }

        string action = attribute?.Action
            ?? verb
            ?? DeriveAction(context.Request.Method, context.Request.Path.Value ?? string.Empty);
        string moduleValue = attribute?.Module ?? module;

        string? target = targetSegment;
        if (string.IsNullOrWhiteSpace(target))
        {
            target = await ExtractTargetFromBodyAsync(context).ConfigureAwait(false);
        }

        return new OperationDescriptor(moduleValue, action, target);
    }

    private static string DeriveAction(string method, string path)
    {
        if (HttpMethods.IsDelete(method))
        {
            return "delete";
        }

        if (HttpMethods.IsPut(method) || HttpMethods.IsPatch(method))
        {
            return "update";
        }

        if (HttpMethods.IsPost(method))
        {
            if (path.Contains("/api/approvals/", StringComparison.OrdinalIgnoreCase))
            {
                return "decide";
            }

            return "create";
        }

        return "query";
    }

    /// <summary>从请求体提取目标 ID/名称；不保存原文，只返回短标识。</summary>
    private static async Task<string?> ExtractTargetFromBodyAsync(HttpContext context)
    {
        if (!context.Request.Body.CanSeek)
        {
            return null;
        }

        string body = await ReadBodyAsync(context, 8192).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (string key in new[] { "id", "name", "username", "code", "tool", "sessionId", "server" })
            {
                if (document.RootElement.TryGetProperty(key, out JsonElement value) &&
                    value.ValueKind == JsonValueKind.String)
                {
                    return Truncate(value.GetString(), 256);
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static string ResolveTraceId(HttpContext context)
    {
        Activity? activity = Activity.Current;
        if (activity is not null && activity.TraceId != default)
        {
            return activity.TraceId.ToString();
        }

        return Guid.NewGuid().ToString("N");
    }

    private static string Truncate(string? value, int maxChars)
        => SensitiveDataMasker.Truncate(value, maxChars);

    private sealed record OperationDescriptor(string Module, string Action, string? Target);
}
