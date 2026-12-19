namespace AgentHarness.Abstractions.Agent;

/// <summary>
/// 运行结束原因（对外契约，稳定字符串）：
/// - completed：正常完成；
/// - user_cancel：用户点击停止；
/// - disconnect：客户端断流/连接中断；
/// - timeout：运行时间预算耗尽；
/// - parent_cancel：父运行取消导致（后台子任务）；
/// - server_shutdown：宿主/进程关闭；
/// - session_persistence_failed：工具执行前持久化失败，本轮主动中止。
/// 旧消费者可继续只看 ok/timedOut 等既有字段。
/// </summary>
public static class RunTerminationReasons
{
    public const string Completed = "completed";
    public const string UserCancel = "user_cancel";
    public const string Disconnect = "disconnect";
    public const string Timeout = "timeout";
    public const string ParentCancel = "parent_cancel";
    public const string ServerShutdown = "server_shutdown";
    public const string SessionPersistenceFailed = "session_persistence_failed";

    /// <summary>是否为取消类原因（非正常完成、非失败）。</summary>
    public static bool IsCancellation(string? reason) => reason switch
    {
        UserCancel or Disconnect or ParentCancel or ServerShutdown => true,
        _ => false,
    };

    /// <summary>把任意取消来源归一为契约值；未知输入回退到 user_cancel。</summary>
    public static string Normalize(string? reason) => reason switch
    {
        UserCancel or Disconnect or ParentCancel or ServerShutdown or Timeout or SessionPersistenceFailed => reason,
        _ => UserCancel,
    };
}
