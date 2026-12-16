using System.Diagnostics;
using System.Text;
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

    public ShellTools(string rootDirectory, ShellToolsOptions? options = null, IHarnessLogger? logger = null)
    {
        this._root = Path.GetFullPath(rootDirectory);
        this._options = options ?? new ShellToolsOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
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
                category: "shell"),
        ];
    }

    public async Task<string> RunCommand(string command, int timeoutSeconds = 0)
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

        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/bash",
            Arguments = OperatingSystem.IsWindows() ? $"/c {command}" : $"-lc \"{command.Replace("\"", "\\\"")}\"",
            WorkingDirectory = this._root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (stdout) { stdout.AppendLine(e.Data); } } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (stderr) { stderr.AppendLine(e.Data); } } };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 进程已退出。
            }

            return $"错误：命令执行超时（{timeout.TotalSeconds:0}s）已被终止。\n部分输出：\n{this.Truncate(stdout + stderr.ToString())}";
        }

        string output = this.Truncate($"exit_code={process.ExitCode}\n--- stdout ---\n{stdout}\n--- stderr ---\n{stderr}");
        return output;
    }

    private string Truncate(string text)
        => text.Length <= this._options.MaxOutputChars
            ? text
            : text[..this._options.MaxOutputChars] + "\n...[输出已截断]";
}
