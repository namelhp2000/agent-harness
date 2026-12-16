using System.Diagnostics;

namespace AgentHarness.Core.Diagnostics;

/// <summary>
/// 运行时诊断入口：所有 span 使用同一个 ActivitySource 名称，便于 OpenTelemetry / OTLP 导出器按名称订阅。
/// 零依赖：无监听器时 StartActivity 返回 null，不产生额外开销。
/// </summary>
public static class HarnessDiagnostics
{
    public const string SourceName = "AgentHarness";

    public static ActivitySource Source { get; } = new(SourceName, "1.0.0");
}
