using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Tools;

public sealed class ShellToolsOptions
{
    /// <summary>是否启用命令执行工具（默认关闭，属于高风险能力）。</summary>
    public bool Enabled { get; set; }

    /// <summary>命令执行超时。</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>输出上限。</summary>
    public int MaxOutputChars { get; set; } = 20000;

    /// <summary>禁止的命令片段（大小写不敏感）。</summary>
    public List<string> DeniedPatterns { get; } =
    [
        "rm -rf /",
        "mkfs",
        "shutdown",
        "reboot",
        "dd if=",
        ":(){",
        "chmod 777 /",
    ];

    /// <summary>允许的命令前缀；为空表示除黑名单外都允许。</summary>
    public List<string> AllowedCommands { get; } = [];
}

/// <summary>在受控工作目录中执行 shell 命令（需要审批 + 配置显式开启）。</summary>
public sealed class ShellTools
{
    private readonly string _root;
    private readonly ShellToolsOptions _options;
    private readonly IHarnessLogger _logger;
    private readonly IToolSandbox _sandbox;

    public ShellTools(
        string rootDirectory,
        ShellToolsOptions? options = null,
        IHarnessLogger? logger = null,
        IToolSandbox? sandbox = null)
    {
        this._root = Path.GetFullPath(rootDirectory);
        this._options = options ?? new ShellToolsOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
        // 命令类工具与技能脚本共用同一沙箱契约；宿主可注入更强隔离的实现替换默认进程沙箱。
        this._sandbox = sandbox ?? new ProcessToolSandbox(new ProcessToolSandboxOptions
        {
            RootDirectory = this._root,
            DefaultTimeout = this._options.Timeout,
            MaxOutputChars = this._options.MaxOutputChars,
        });
    }

    public IReadOnlyList<AITool> CreateTools()
    {
        if (!this._options.Enabled)
        {
            return [];
        }

        return
        [
            AIFunctionFactory.Create(
                this.RunCommand,
                "run_command",
                "在工作区根目录执行 shell 命令并返回 stdout/stderr。仅在确有必要时使用。",
                requiresApproval: true,
                category: "shell",
                requiresSandbox: true),
        ];
    }

    public async Task<string> RunCommand(string command, int timeoutSeconds = 0, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return "错误：命令为空。";
        }

        foreach (string denied in this._options.DeniedPatterns)
        {
            if (command.Contains(denied, StringComparison.OrdinalIgnoreCase))
            {
                return $"错误：命令包含被禁止的片段 '{denied}'，已拒绝执行。";
            }
        }

        if (this._options.AllowedCommands.Count > 0 &&
            !this._options.AllowedCommands.Any(prefix =>
                command.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return $"错误：命令不在允许列表中（{string.Join(", ", this._options.AllowedCommands)}），已拒绝执行。";
        }

        TimeSpan timeout = timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : this._options.Timeout;
        this._logger.Info("shell", $"执行命令：{command}（超时 {timeout.TotalSeconds:0}s）");

        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/bash",
            // 命令整体作为单个参数传给 shell，不再手工拼接/转义命令行字符串。
            Arguments = OperatingSystem.IsWindows() ? ["/c", command] : ["-lc", command],
            WorkingDirectory = this._root,
            Timeout = timeout,
            MaxOutputChars = this._options.MaxOutputChars,
            Purpose = "shell",
        }, cancellationToken).ConfigureAwait(false);

        if (result.FailureKind == ToolSandboxFailure.PathEscape)
        {
            return "错误：" + result.Failure;
        }

        if (result.FailureKind == ToolSandboxFailure.LaunchFailed)
        {
            return "错误：无法执行命令：" + result.Failure;
        }

        if (result.TimedOut)
        {
            return $"错误：命令执行超时（{timeout.TotalSeconds:0}s）已被终止。\n部分输出：\n{this.Truncate(result.StdOut + result.StdErr)}";
        }

        return this.Truncate($"exit_code={result.ExitCode}\n--- stdout ---\n{result.StdOut}\n--- stderr ---\n{result.StdErr}");
    }

    private string Truncate(string text)
        => text.Length <= this._options.MaxOutputChars
            ? text
            : text[..this._options.MaxOutputChars] + "\n...[输出已截断]";
}
