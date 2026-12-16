using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Tools;

namespace AgentHarness.Cli.ConsoleUi;

internal static class Ansi
{
    public static void Line(string text = "", ConsoleColor? color = null)
    {
        Write(text + Environment.NewLine, color);
    }

    public static void Write(string text, ConsoleColor? color = null)
    {
        ConsoleColor previous = Console.ForegroundColor;
        if (color is not null)
        {
            Console.ForegroundColor = color.Value;
        }

        Console.Write(text);
        Console.ForegroundColor = previous;
    }
}

/// <summary>把 harness 事件渲染到终端（工具调用、压缩、告警、运行摘要）。</summary>
public sealed class ConsoleEventSink : IAgentEventSink
{
    private bool _lineOpen;

    public bool Verbose { get; set; }

    public bool ShowToolCalls { get; set; } = true;

    public void Emit(AgentEvent agentEvent)
    {
        switch (agentEvent)
        {
            case RunStartedEvent started when this.Verbose:
                this.WriteLine($"▶ 运行开始（会话 {started.SessionId}，历史 {started.HistoryMessageCount} 条）", ConsoleColor.DarkGray);
                break;

            case ModelRequestEvent request when this.Verbose:
                this.WriteLine($"… 第 {request.Iteration} 次模型调用（{request.MessageCount} 条消息 / {request.ToolCount} 个工具）", ConsoleColor.DarkGray);
                break;

            case ToolCallStartedEvent tool when this.ShowToolCalls:
                this.WriteLine($"→ 调用工具 {tool.ToolName}  {Shorten(tool.ArgumentsJson, 160)}", ConsoleColor.Cyan);
                break;

            case ToolCallCompletedEvent tool when this.ShowToolCalls:
                this.WriteLine(
                    $"{(tool.IsError ? "✗" : "✓")} {tool.ToolName}  {tool.Duration.TotalMilliseconds:0}ms  {Shorten(tool.ResultPreview, 160)}",
                    tool.IsError ? ConsoleColor.Red : ConsoleColor.Green);
                break;

            case CompactionEvent compaction:
                this.WriteLine($"↺ 历史压缩：移除 {compaction.RemovedMessages} 条，剩余 {compaction.RemainingMessages} 条", ConsoleColor.DarkYellow);
                break;

            case WarningEvent warning:
                this.WriteLine($"! {warning.Message}", ConsoleColor.DarkYellow);
                break;

            case RunCompletedEvent completed when this.Verbose:
                this.WriteLine(
                    $"■ 完成：{completed.Iterations} 次模型调用，{completed.ToolCalls} 次工具调用，{completed.Duration.TotalSeconds:0.0}s，" +
                    $"tokens {completed.Usage?.InputTokens ?? 0}/{completed.Usage?.OutputTokens ?? 0}",
                    ConsoleColor.DarkGray);
                break;
        }
    }

    public void BeginStreamLine()
    {
        this._lineOpen = false;
    }

    public void StreamText(string text)
    {
        this._lineOpen = true;
        Ansi.Write(text);
    }

    public void EndStreamLine()
    {
        if (this._lineOpen)
        {
            Console.WriteLine();
            this._lineOpen = false;
        }
    }

    private void WriteLine(string text, ConsoleColor color)
    {
        this.EndStreamLine();
        Ansi.Line(text, color);
    }

    private static string Shorten(string value, int max)
    {
        string single = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }
}

/// <summary>交互式审批提示。</summary>
public sealed class ConsoleApprovalPrompt
{
    private readonly PolicyToolApprovalPolicy _policy;

    public ConsoleApprovalPrompt(PolicyToolApprovalPolicy policy) => this._policy = policy;

    public async ValueTask<bool> ConfirmAsync(ToolApprovalRequest request, CancellationToken cancellationToken)
    {
        Console.WriteLine();
        Ansi.Line($"⚠ 需要审批：{request.Tool.Name}（{request.Tool.Category}）", ConsoleColor.Yellow);
        Ansi.Line($"  参数：{Shorten(request.ArgumentsJson, 500)}", ConsoleColor.DarkGray);

        if (Console.IsInputRedirected)
        {
            Ansi.Line("  非交互环境，按拒绝处理。可用 HARNESS_APPROVAL_MODE=all 或在配置中调整审批模式。", ConsoleColor.DarkGray);
            return false;
        }

        Ansi.Write("  允许执行？[y]允许 [n]拒绝 [a]本次会话全部允许：", ConsoleColor.Yellow);
        string? answer = await Task.Run(Console.ReadLine, cancellationToken).ConfigureAwait(false);

        switch (answer?.Trim().ToLowerInvariant())
        {
            case "y":
            case "yes":
                return true;
            case "a":
            case "all":
                this._policy.Mode = ApprovalMode.ApproveAll;
                Ansi.Line("  已切换为：本次会话自动批准所有工具。", ConsoleColor.DarkGray);
                return true;
            default:
                return false;
        }
    }

    private static string Shorten(string value, int max)
    {
        string single = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }
}
