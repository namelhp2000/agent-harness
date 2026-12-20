using System.Text.Json;

namespace AgentHarness.Abstractions.Tools;

/// <summary>
/// 一次工具调用的最终状态。事件、SSE 与审计日志统一用它表达结果，
/// 避免下游靠解析中文错误文本判断「超时 / 拒绝 / 参数错误」。
/// </summary>
public enum ToolCallStatus
{
    /// <summary>执行成功且工具未返回可读错误。</summary>
    Succeeded = 0,

    /// <summary>工具执行完毕但返回错误（异常或「错误：」文本）。</summary>
    Failed = 1,

    /// <summary>审批策略拒绝（含审批超时）。</summary>
    Denied = 2,

    /// <summary>运行模式（plan / readonly）在运行时拒绝副作用工具。</summary>
    Rejected = 3,

    /// <summary>参数缺失或无法转换为声明类型。</summary>
    InvalidArguments = 4,

    /// <summary>模型调用了不存在的工具（含工具名为空）。</summary>
    UnknownTool = 5,

    /// <summary>找到同名工具但不是可执行函数。</summary>
    NotInvokable = 6,

    /// <summary>超过工具超时时间。</summary>
    TimedOut = 7,

    /// <summary>达到本轮工具调用上限，未执行。</summary>
    LimitExceeded = 8,

    /// <summary>pre_tool hook 以 abort 策略中止。</summary>
    HookAborted = 9,

    /// <summary>调用方取消；不写入工具结果（会话由历史修复兜底）。</summary>
    Cancelled = 10,

    /// <summary>沙箱拒绝执行（工作目录越界、符号链接逃逸、禁止的进程等）。</summary>
    SandboxViolation = 11,

    /// <summary>工具声明必须经沙箱执行，但宿主没有提供 <see cref="IToolSandbox"/> 实现。</summary>
    SandboxUnavailable = 12,
}

/// <summary>稳定的机器可读错误码：与 <see cref="ToolCallStatus"/> 一一对应，可安全用于日志聚合与前端分支。</summary>
public static class ToolErrorCodes
{
    public const string None = "OK";
    public const string ToolError = "TOOL_ERROR";
    public const string ApprovalDenied = "APPROVAL_DENIED";
    public const string ModeRestricted = "MODE_RESTRICTED";
    public const string InvalidArgs = "INVALID_ARGS";
    public const string UnknownTool = "UNKNOWN_TOOL";
    public const string NotInvokable = "NOT_INVOKABLE";
    public const string Timeout = "TIMEOUT";
    public const string ToolCallLimit = "TOOL_CALL_LIMIT";
    public const string HookAborted = "HOOK_ABORTED";
    public const string Cancelled = "CANCELLED";

    /// <summary>沙箱拒绝执行（路径越界 / 符号链接逃逸 / 启动被禁止）。</summary>
    public const string SandboxViolation = "SANDBOX_VIOLATION";

    /// <summary>工具需要沙箱但宿主未提供实现。</summary>
    public const string SandboxUnavailable = "SANDBOX_UNAVAILABLE";

    /// <summary>状态对应的错误码；成功返回 <see cref="None"/>。</summary>
    public static string ForStatus(ToolCallStatus status) => status switch
    {
        ToolCallStatus.Succeeded => None,
        ToolCallStatus.Denied => ApprovalDenied,
        ToolCallStatus.Rejected => ModeRestricted,
        ToolCallStatus.InvalidArguments => InvalidArgs,
        ToolCallStatus.UnknownTool => UnknownTool,
        ToolCallStatus.NotInvokable => NotInvokable,
        ToolCallStatus.TimedOut => Timeout,
        ToolCallStatus.LimitExceeded => ToolCallLimit,
        ToolCallStatus.HookAborted => HookAborted,
        ToolCallStatus.Cancelled => Cancelled,
        ToolCallStatus.SandboxViolation => SandboxViolation,
        ToolCallStatus.SandboxUnavailable => SandboxUnavailable,
        _ => ToolError,
    };

    /// <summary>是否为失败态（成功以外都算失败）。</summary>
    public static bool IsFailure(ToolCallStatus status) => status != ToolCallStatus.Succeeded;
}

/// <summary>
/// 工具结果文本的语义判定。工具层约定：可读错误用「错误：」文本返回而不是抛异常；
/// 该约定同时被 Agent 循环（升级为错误结果）和 MCP 调试接口（决定 ok 字段）使用，
/// 集中在一处避免两套判定漂移。
/// </summary>
public static class ToolResultText
{
    public static bool IsError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.TrimStart();
        if (trimmed.StartsWith("错误：", StringComparison.Ordinal) ||
            trimmed.StartsWith("错误:", StringComparison.Ordinal))
        {
            return true;
        }

        // 结构化失败：部分工具（后台任务等）用 {"ok":false,"error":...} 表达失败。
        // 若只认「错误：」前缀，这类结果会被当作成功卡片，模型也会误判操作已生效。
        if (trimmed.StartsWith('{') && trimmed.Contains("\"ok\"", StringComparison.Ordinal))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(trimmed);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("ok", out JsonElement ok) &&
                    ok.ValueKind == JsonValueKind.False)
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // 截断/非法 JSON 按普通文本处理，不影响原有判定。
            }
        }

        return false;
    }
}
