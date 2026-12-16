using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AgentHarness.Core.Diagnostics;

public enum HarnessLogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// 轻量日志抽象：项目零 NuGet 依赖，因此不引入 Microsoft.Extensions.Logging，
/// 但仍保留分级日志与结构化 output 能力。
/// </summary>
public interface IHarnessLogger
{
    bool IsEnabled(HarnessLogLevel level);

    void Log(HarnessLogLevel level, string category, string message, Exception? exception = null);
}

public static class HarnessLoggerExtensions
{
    public static void Debug(this IHarnessLogger logger, string category, string message)
        => logger.Log(HarnessLogLevel.Debug, category, message);

    public static void Info(this IHarnessLogger logger, string category, string message)
        => logger.Log(HarnessLogLevel.Info, category, message);

    public static void Warn(this IHarnessLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(HarnessLogLevel.Warning, category, message, exception);

    public static void Error(this IHarnessLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(HarnessLogLevel.Error, category, message, exception);
}

/// <summary>控制台日志；stderr 输出避免污染交互界面。</summary>
public sealed class ConsoleHarnessLogger : IHarnessLogger
{
    private readonly bool _verbose;
    private readonly object _gate = new();

    public ConsoleHarnessLogger(bool verbose = false) => this._verbose = verbose;

    public bool IsEnabled(HarnessLogLevel level) => this._verbose || level >= HarnessLogLevel.Warning;

    public void Log(HarnessLogLevel level, string category, string message, Exception? exception = null)
    {
        if (!this.IsEnabled(level))
        {
            return;
        }

        string prefix = level switch
        {
            HarnessLogLevel.Debug => "DBG",
            HarnessLogLevel.Info => "INF",
            HarnessLogLevel.Warning => "WRN",
            _ => "ERR",
        };

        lock (this._gate)
        {
            Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{prefix}] {category}: {message}");
            if (exception is not null)
            {
                Console.Error.WriteLine(exception.ToString());
            }
        }
    }
}

/// <summary>把运行事件写入 JSONL 文件，便于事后审计（harness 的“可追溯”能力）。</summary>
public sealed class EventJournal : IDisposable
{
    private readonly StreamWriter? _writer;
    private readonly object _gate = new();

    public EventJournal(string path)
    {
        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            this._writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
            this.JournalPath = Path.GetFullPath(path);
        }
        catch (IOException)
        {
            this._writer = null;
        }
        catch (UnauthorizedAccessException)
        {
            this._writer = null;
        }
    }

    public string? JournalPath { get; }

    public void Write(string kind, object payload)
    {
        if (this._writer is null)
        {
            return;
        }

        string line = JsonSerializer.Serialize(new
        {
            ts = DateTimeOffset.UtcNow,
            kind,
            payload,
        }, AgentHarness.Abstractions.Agent.AgentJson.Options);

        lock (this._gate)
        {
            this._writer.WriteLine(line);
            this._writer.Flush();
        }
    }

    public void Dispose()
    {
        lock (this._gate)
        {
            this._writer?.Dispose();
        }
    }
}

/// <summary>把事件同时分发到多个接收器。</summary>
public sealed class CompositeEventSink : Abstractions.Agent.IAgentEventSink
{
    private readonly List<Abstractions.Agent.IAgentEventSink> _sinks;

    public CompositeEventSink(params Abstractions.Agent.IAgentEventSink[] sinks) => this._sinks = [.. sinks];

    public void Emit(Abstractions.Agent.AgentEvent agentEvent)
    {
        foreach (Abstractions.Agent.IAgentEventSink sink in this._sinks)
        {
            try
            {
                sink.Emit(agentEvent);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                Debug.WriteLine(ex.Message);
            }
        }
    }
}
