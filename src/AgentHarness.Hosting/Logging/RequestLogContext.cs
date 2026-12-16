namespace AgentHarness.Hosting.Logging;

/// <summary>
/// 单次请求的日志上下文：由 Web 中间件写入，认证审计与异常/操作日志共用，
/// 保证同一请求的 TraceId、IP、UA、用户信息在三类日志中完全一致。
/// 使用 AsyncLocal 而非全局变量，异步流程内自动流转，不污染其他请求。
/// </summary>
public sealed record RequestLogContext(
    string? TraceId,
    string? Ip,
    string? UserAgent,
    string? UserId,
    string? Username);

public static class RequestLogScope
{
    private static readonly AsyncLocal<RequestLogContext?> Holder = new();

    public static RequestLogContext? Current
    {
        get => Holder.Value;
        set => Holder.Value = value;
    }

    public static string? TraceId => Holder.Value?.TraceId;

    public static string? Ip => Holder.Value?.Ip;

    public static string? UserAgent => Holder.Value?.UserAgent;

    /// <summary>认证成功后补写用户信息，供后续审计使用。</summary>
    public static void StampUser(string? userId, string? username)
    {
        RequestLogContext? current = Holder.Value;
        if (current is null)
        {
            Holder.Value = new RequestLogContext(null, null, null, userId, username);
            return;
        }

        Holder.Value = current with { UserId = userId, Username = username };
    }
}
