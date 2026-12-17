using System.Diagnostics;
using System.Text;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Hooks;

/// <summary>单个 hook：在固定扩展点执行一条本地命令。</summary>
public sealed class HookDefinition
{
    /// <summary>run_start | run_end | pre_tool | post_tool。</summary>
    public string Event { get; set; } = "pre_tool";

    /// <summary>通过 <c>/bin/sh -c</c>（Windows 为 cmd /c）执行的命令。</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>仅对工具事件生效的工具名通配（如 <c>write_file</c>、<c>demo__*</c>）。</summary>
    public string Match { get; set; } = "*";

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>ignore（默认，失败只审计）| abort（pre_tool/run_start 失败即中止本次运行）。</summary>
    public string FailurePolicy { get; set; } = "ignore";
}

public sealed class HookOptions
{
    /// <summary>默认关闭：hook 会执行任意本地命令，必须由管理员显式开启。</summary>
    public bool Enabled { get; set; }

    public string WorkspaceRoot { get; set; } = ".";

    public int MaxOutputChars { get; set; } = 4000;

    public List<HookDefinition> Items { get; } = [];
}

/// <summary>一次 hook 执行的结果（用于审计与 /api/hooks 展示）。</summary>
public sealed record HookOutcome(
    string Event,
    string Command,
    bool Ok,
    int ExitCode,
    string Output,
    TimeSpan Duration);

/// <summary>失败策略为 abort 且 hook 失败时抛出，由运行循环转成用户可见错误。</summary>
public sealed class HookAbortedException(string hookEvent, string message) : Exception(message)
{
    public string HookEvent { get; } = hookEvent;
}

/// <summary>
/// 固定扩展点执行器：run_start / run_end / pre_tool / post_tool。
/// 安全边界：默认关闭；命令来自管理员配置（不是模型生成）；每次执行有超时与输出上限；
/// 所有执行结果写入审计日志（模块 hook），stdout/stderr 只保留截断后的前若干字符。
/// </summary>
public sealed class HookRunner
{
    public static readonly string[] KnownEvents = ["run_start", "run_end", "pre_tool", "post_tool"];

    private readonly HookOptions _options;
    private readonly IHarnessLogger _logger;

    public HookRunner(HookOptions options, IHarnessLogger? logger = null)
    {
        this._options = options ?? throw new ArgumentNullException(nameof(options));
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public bool Enabled => this._options.Enabled && this._options.Items.Count > 0;

    public int Count => this._options.Items.Count;

    public IReadOnlyList<string> ActiveEvents => this._options.Items
        .Select(item => item.Event.ToLowerInvariant())
        .Where(eventName => KnownEvents.Contains(eventName, StringComparer.OrdinalIgnoreCase))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public IReadOnlyList<HookDefinition> Definitions => this._options.Items;

    public async Task<IReadOnlyList<HookOutcome>> RunAsync(
        string hookEvent,
        IReadOnlyDictionary<string, string?> payload,
        CancellationToken cancellationToken)
    {
        if (!this.Enabled)
        {
            return [];
        }

        var outcomes = new List<HookOutcome>();
        foreach (HookDefinition item in this._options.Items.Where(item =>
                     item.Event.Equals(hookEvent, StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(item.Command)))
        {
            if (payload.TryGetValue("tool", out string? tool) &&
                !string.IsNullOrWhiteSpace(tool) &&
                !ApprovalRuleSet.GlobMatch(tool, string.IsNullOrWhiteSpace(item.Match) ? "*" : item.Match))
            {
                continue;
            }

            HookOutcome outcome = await this.ExecuteAsync(item, hookEvent, payload, cancellationToken)
                .ConfigureAwait(false);
            outcomes.Add(outcome);

            if (!outcome.Ok && item.FailurePolicy.Equals("abort", StringComparison.OrdinalIgnoreCase))
            {
                throw new HookAbortedException(
                    hookEvent,
                    $"Hook '{hookEvent}' 执行失败（退出码 {outcome.ExitCode}），按失败策略已中止本次运行。");
            }
        }

        return outcomes;
    }

    private async Task<HookOutcome> ExecuteAsync(
        HookDefinition item,
        string hookEvent,
        IReadOnlyDictionary<string, string?> payload,
        CancellationToken cancellationToken)
    {
        int timeoutSeconds = Math.Clamp(item.TimeoutSeconds, 1, 120);
        var stopwatch = Stopwatch.StartNew();
        var output = new StringBuilder();
        int exitCode = -1;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd" : "/bin/sh",
                WorkingDirectory = Path.GetFullPath(this._options.WorkspaceRoot),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (OperatingSystem.IsWindows())
            {
                startInfo.ArgumentList.Add("/c");
            }
            else
            {
                startInfo.ArgumentList.Add("-c");
            }

            startInfo.ArgumentList.Add(item.Command);
            startInfo.Environment["HARNESS_EVENT"] = hookEvent;
            foreach (KeyValuePair<string, string?> pair in payload)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                {
                    startInfo.Environment["HARNESS_" + pair.Key.ToUpperInvariant()] = pair.Value;
                }
            }

            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, args) => Append(output, args.Data, this._options.MaxOutputChars);
            process.ErrorDataReceived += (_, args) => Append(output, args.Data, this._options.MaxOutputChars);
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                exitCode = -1;
                output.AppendLine($"[hook 超时：超过 {timeoutSeconds}s 已终止]");
            }

            if (!process.HasExited)
            {
                TryKill(process);
            }
            else
            {
                exitCode = process.ExitCode;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            output.AppendLine($"[hook 启动失败：{ex.Message}]");
            exitCode = -1;
        }

        TimeSpan duration = stopwatch.Elapsed;
        string text = output.ToString().Trim();
        bool ok = exitCode == 0;
        this._logger.Info(
            "hook",
            $"event={hookEvent} command={item.Command} exit={exitCode} ok={ok} duration={duration.TotalMilliseconds:0}ms" +
            (text.Length == 0 ? string.Empty : $" output={Truncate(text, 300)}"));

        return new HookOutcome(hookEvent, item.Command, ok, exitCode, text, duration);
    }

    private static void Append(StringBuilder builder, string? line, int maxChars)
    {
        if (line is null || builder.Length >= maxChars)
        {
            return;
        }

        int remaining = maxChars - builder.Length;
        builder.AppendLine(line.Length <= remaining ? line : line[..remaining]);
    }

    private static string Truncate(string text, int maxChars)
        => text.Length <= maxChars ? text : text[..maxChars] + "…";

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // 进程已退出或无权限终止：保持审计记录即可。
        }
    }
}
