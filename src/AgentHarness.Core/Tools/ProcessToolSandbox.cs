using System.Diagnostics;
using System.Text;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools;

public sealed class ProcessToolSandboxOptions
{
    /// <summary>沙箱根目录：所有工作目录必须落在其中（含符号链接真实目标）。</summary>
    public required string RootDirectory { get; init; }

    /// <summary>默认超时；请求未指定时使用。</summary>
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>单次执行允许的最长超时，防止调用方传入无限等待。</summary>
    public TimeSpan MaxTimeout { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>stdout/stderr 各自默认保留的字符数（旧字段；未单独配置时两者共用）。</summary>
    public int MaxOutputChars { get; init; } = 200_000;

    /// <summary>stdout 上限；0 表示沿用 <see cref="MaxOutputChars"/>。</summary>
    public int MaxStdoutChars { get; init; }

    /// <summary>stderr 上限；0 表示沿用 <see cref="MaxOutputChars"/>。</summary>
    public int MaxStderrChars { get; init; }

    /// <summary>
    /// 唯一允许继承的父进程环境变量。刻意不继承全部环境，避免 API Key、数据库口令等
    /// 通过子进程输出或崩溃转储泄漏给模型。
    /// </summary>
    public HashSet<string> EnvironmentWhitelist { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "HOME",
        "USER",
        "LOGNAME",
        "SHELL",
        "TERM",
        "LANG",
        "LC_ALL",
        "LC_CTYPE",
        "TZ",
        "TMPDIR",
        "TMP",
        "TEMP",
        "SystemRoot",
        "SystemDrive",
        "windir",
        "PATHEXT",
        "COMSPEC",
        "APPDATA",
        "LOCALAPPDATA",
        "USERPROFILE",
        "PROGRAMDATA",
        "PROGRAMFILES",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
        // 代理配置不是密钥，但技能脚本（web-search 等）依赖它访问外网；
        // 不继承会导致“本地能跑、沙箱里超时”的隐蔽故障。
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "http_proxy",
        "https_proxy",
        "all_proxy",
        "no_proxy",
        "HOMEDRIVE",
        "HOMEPATH",
    };

    /// <summary>是否把沙箱根目录设为子进程 HOME（避免读取真实用户目录）。默认关闭，保持既有行为。</summary>
    public bool IsolateHome { get; init; }
}

/// <summary>
/// 默认工具沙箱：受控子进程执行器。
/// 保证：工作目录不逃逸根目录（含符号链接）、参数数组直传不经 shell 拼接、
/// 环境变量按白名单重建、超时终止整棵进程树、输出按字符上限截断。
/// 注意：本实现是进程级约束，不是容器 / OS 级隔离；需要更强隔离时替换 <see cref="IToolSandbox"/> 实现即可。
/// </summary>
public sealed class ProcessToolSandbox : IToolSandbox
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly ProcessToolSandboxOptions _options;
    private readonly string _root;
    private readonly string _resolvedRoot;

    public ProcessToolSandbox(ProcessToolSandboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootDirectory))
        {
            throw new ArgumentException("沙箱根目录不能为空。", nameof(options));
        }

        this._options = options;
        this._root = Path.GetFullPath(options.RootDirectory);
        this._resolvedRoot = WorkspacePathGuard.ResolveFinalPath(this._root);
    }

    public string Name => "process";

    public string RootDirectory => this._root;

    public async Task<ToolSandboxResult> ExecuteAsync(
        ToolSandboxRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        long started = Stopwatch.GetTimestamp();

        if (string.IsNullOrWhiteSpace(request.Executable))
        {
            return ToolSandboxResult.Reject(
                ToolSandboxFailure.LaunchFailed,
                "错误：沙箱执行缺少可执行文件名。",
                Stopwatch.GetElapsedTime(started));
        }

        string workingDirectory;
        try
        {
            workingDirectory = WorkspacePathGuard.Resolve(this._root, this._resolvedRoot, request.WorkingDirectory);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ToolSandboxResult.Reject(ToolSandboxFailure.PathEscape, ex.Message, Stopwatch.GetElapsedTime(started));
        }

        if (!Directory.Exists(workingDirectory))
        {
            return ToolSandboxResult.Reject(
                ToolSandboxFailure.PathEscape,
                $"错误：沙箱工作目录不存在或不可访问：{request.WorkingDirectory}",
                Stopwatch.GetElapsedTime(started));
        }

        TimeSpan timeout = request.Timeout <= TimeSpan.Zero ? this._options.DefaultTimeout : request.Timeout;
        if (timeout > this._options.MaxTimeout)
        {
            timeout = this._options.MaxTimeout;
        }

        int maxChars = request.MaxOutputChars > 0 ? request.MaxOutputChars : this._options.MaxOutputChars;
        int maxStdout = request.MaxOutputChars > 0
            ? request.MaxOutputChars
            : this._options.MaxStdoutChars > 0 ? this._options.MaxStdoutChars : maxChars;
        int maxStderr = request.MaxOutputChars > 0
            ? request.MaxOutputChars
            : this._options.MaxStderrChars > 0 ? this._options.MaxStderrChars : maxChars;

        var startInfo = new ProcessStartInfo
        {
            FileName = request.Executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };

        // 环境变量白名单重建：不继承父进程全部环境（避免密钥泄漏给脚本/命令）。
        startInfo.Environment.Clear();
        foreach (string name in this._options.EnvironmentWhitelist)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (value is not null)
            {
                startInfo.Environment[name] = value;
            }
        }

        if (this._options.IsolateHome)
        {
            startInfo.Environment["HOME"] = workingDirectory;
            startInfo.Environment["USERPROFILE"] = workingDirectory;
        }

        foreach ((string name, string? value) in request.Environment)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (value is null)
            {
                startInfo.Environment.Remove(name);
            }
            else
            {
                startInfo.Environment[name] = value;
            }
        }

        // 参数逐个直传，不拼进命令行字符串：`;`、`$()`、引号都只是普通字符。
        foreach (string argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var stdout = new CappedOutput(maxStdout);
        var stderr = new CappedOutput(maxStderr);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => stdout.Append(e.Data);
            process.ErrorDataReceived += (_, e) => stderr.Append(e.Data);

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 宿主取消：先清理进程树再向上传播，避免后台子进程继续写盘/联网。
                KillTree(process);
                throw;
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                return Build(process, stdout, stderr, started, timedOut: true);
            }

            // 异步输出事件可能在 WaitForExitAsync 返回后才排空，再同步等待一次保证尾部完整。
            process.WaitForExit();
            ToolSandboxResult result = Build(process, stdout, stderr, started, timedOut: false);
            HarnessDiagnostics.Source.StartActivity("tool.sandbox")
                ?.SetTag("harness.sandbox.purpose", request.Purpose)
                ?.SetTag("harness.sandbox.exit_code", result.ExitCode);
            return result;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return ToolSandboxResult.Reject(
                ToolSandboxFailure.LaunchFailed,
                $"错误：无法启动进程 {request.Executable}：{ex.Message}",
                Stopwatch.GetElapsedTime(started));
        }
    }

    private static ToolSandboxResult Build(
        Process process,
        CappedOutput stdout,
        CappedOutput stderr,
        long started,
        bool timedOut)
    {
        int exitCode = -1;
        try
        {
            exitCode = process.HasExited ? process.ExitCode : -1;
        }
        catch (InvalidOperationException)
        {
            // 进程未启动或已释放。
        }

        return new ToolSandboxResult
        {
            Started = true,
            TimedOut = timedOut,
            OutputTruncated = stdout.Truncated || stderr.Truncated,
            ExitCode = exitCode,
            StdOut = stdout.Text,
            StdErr = stderr.Text,
            Failure = null,
            FailureKind = ToolSandboxFailure.None,
            Duration = Stopwatch.GetElapsedTime(started),
        };
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // 进程已退出或平台不支持进程树终止：尽力而为。
        }
    }

    /// <summary>带上限的输出收集器：行回调可能并发，统一加锁并限制累计字符数。</summary>
    private sealed class CappedOutput
    {
        private readonly int _maxChars;
        private readonly StringBuilder _builder = new();

        public CappedOutput(int maxChars)
        {
            this._maxChars = maxChars;
        }

        public bool Truncated { get; private set; }

        public string Text
        {
            get
            {
                lock (this._builder)
                {
                    return this._builder.ToString();
                }
            }
        }

        public void Append(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (this._builder)
            {
                if (this._builder.Length >= this._maxChars)
                {
                    this.Truncated = true;
                    return;
                }

                int room = this._maxChars - this._builder.Length;
                if (line.Length + 1 <= room)
                {
                    this._builder.AppendLine(line);
                }
                else
                {
                    this._builder.Append(line.AsSpan(0, Math.Max(0, room)));
                    this.Truncated = true;
                }
            }
        }
    }
}
