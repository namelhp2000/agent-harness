namespace AgentHarness.Abstractions.Tools;

/// <summary>沙箱拒绝执行的原因分类，供中间件映射为稳定的工具错误码。</summary>
public enum ToolSandboxFailure
{
    None = 0,

    /// <summary>工作目录不在允许的根目录内（含符号链接逃逸）。</summary>
    PathEscape = 1,

    /// <summary>进程未能启动（解释器缺失、权限不足等）。</summary>
    LaunchFailed = 2,

    /// <summary>宿主显式禁用了沙箱执行。</summary>
    Disabled = 3,
}

/// <summary>
/// 一次受控进程执行请求。所有参数以数组形式传递，不允许调用方拼接 shell 命令字符串，
/// 由实现负责工作目录校验、环境变量白名单、超时与进程树清理、输出上限。
/// </summary>
public sealed class ToolSandboxRequest
{
    /// <summary>可执行文件（绝对路径或 PATH 中的名称）。</summary>
    public required string Executable { get; init; }

    /// <summary>参数数组；实现必须逐个传给子进程，不经过 shell 解析。</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>工作目录；相对路径按沙箱根目录解析，必须落在根目录内。</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>追加/覆盖的环境变量；只会与白名单合并，不会继承父进程全部环境。</summary>
    public IReadOnlyDictionary<string, string?> Environment { get; init; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>执行超时；超过后实现必须终止整棵进程树。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>stdout/stderr 各自保留的最大字符数。</summary>
    public int MaxOutputChars { get; init; } = 200_000;

    /// <summary>仅用于日志与遥测的用途标签（如 shell / skill-script）。</summary>
    public string Purpose { get; init; } = "process";
}

/// <summary>受控进程执行结果；失败信息结构化，调用方无需解析异常文本。</summary>
public sealed class ToolSandboxResult
{
    public bool Started { get; init; }

    public bool TimedOut { get; init; }

    public bool OutputTruncated { get; init; }

    public int ExitCode { get; init; } = -1;

    public string StdOut { get; init; } = string.Empty;

    public string StdErr { get; init; } = string.Empty;

    public string? Failure { get; init; }

    public ToolSandboxFailure FailureKind { get; init; }

    public TimeSpan Duration { get; init; }

    public bool Succeeded => this.Started && !this.TimedOut && this.FailureKind == ToolSandboxFailure.None;

    public static ToolSandboxResult Reject(ToolSandboxFailure kind, string failure, TimeSpan duration = default)
        => new() { FailureKind = kind, Failure = failure, Duration = duration };
}

/// <summary>
/// 可插拔工具沙箱契约。默认实现是进程级受控沙箱（工作目录约束 + 环境变量白名单 + 超时 + 进程树清理 + 输出上限）；
/// 本环境没有容器 / OS 级隔离，接口预留给真实沙箱（容器、bubblewrap、seccomp 等）实现。
/// 命令类工具与技能脚本必须通过该契约执行，不允许各自直接 Process.Start。
/// </summary>
public interface IToolSandbox
{
    /// <summary>实现名，用于日志与诊断（如 process / container）。</summary>
    string Name { get; }

    /// <summary>
    /// 实现允许的工作目录根（可选）。返回 null 表示实现自行决定边界（如容器内挂载）。
    /// 技能脚本位于技能目录时，调用方据此判断能否复用当前沙箱。
    /// </summary>
    string? RootDirectory => null;

    Task<ToolSandboxResult> ExecuteAsync(ToolSandboxRequest request, CancellationToken cancellationToken = default);
}
