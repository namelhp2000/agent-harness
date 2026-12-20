using System.Collections.Concurrent;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Mcp;

namespace AgentHarness.Web;

/// <summary>运行时装配：按配置构建智能体运行时、后台任务与遥测导出器，供 WebHostState 调用。</summary>
internal static class WebRuntimeComposer
{
    internal static BackgroundAgentOptions BuildBackgroundOptions(HarnessConfig config)
    {
        var options = new BackgroundAgentOptions
        {
            Enabled = config.BackgroundAgents.Enabled,
            MaxConcurrent = config.BackgroundAgents.MaxConcurrent,
            TimeoutSeconds = config.BackgroundAgents.TimeoutSeconds,
            MaxTasksPerSession = config.BackgroundAgents.MaxTasksPerSession,
            MaxRetainedTasks = config.BackgroundAgents.MaxRetainedTasks,
            MaxResultChars = config.BackgroundAgents.MaxResultChars,
            MaxDepth = config.BackgroundAgents.MaxDepth,
            RequireApproval = config.BackgroundAgents.RequireApproval,
            ApprovalMode = config.BackgroundAgents.ApprovalMode,
        };

        options.AllowedAgents.AddRange(config.BackgroundAgents.AllowedAgents);
        return options;
    }

    /// <summary>后台任务解析智能体：未知 ID 回退到默认档案，保证任务不会因档案改名而静默失败。</summary>
    internal static AIAgent ResolveBackgroundAgent(
        Dictionary<string, AgentRuntimeEntry> entries,
        string defaultId,
        string? agentId)
    {
        if (!string.IsNullOrWhiteSpace(agentId) &&
            entries.TryGetValue(agentId.Trim(), out AgentRuntimeEntry? entry))
        {
            return entry.Runtime.Agent;
        }

        if (entries.TryGetValue(defaultId, out AgentRuntimeEntry? fallback))
        {
            return fallback.Runtime.Agent;
        }

        return entries.Values.First().Runtime.Agent;
    }

    internal static async Task<(Dictionary<string, AgentRuntimeEntry> Entries, AgentRuntimeEntry Default)> BuildEntriesAsync(
        HarnessConfig config,
        IHarnessLogger logger,
        BackgroundAgentManager? backgroundAgents,
        McpServerHost mcpHost,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, AgentRuntimeEntry>? previous = null)
    {
        var entries = new Dictionary<string, AgentRuntimeEntry>(StringComparer.OrdinalIgnoreCase);
        // 只记录本次新建的条目：构建失败时只能释放新建的运行时，
        // 复用的旧运行时仍被当前 WebHostState 使用，误释放会让正在服务的请求崩溃。
        var built = new List<AgentRuntimeEntry>();
        var mcpWarnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string globalFingerprint = ConfigFingerprint.Global(config, logger);
        var skillSignatures = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            foreach (string id in AgentProfileResolver.GetProfileIds(config))
            {
                ResolvedProfile profile = AgentProfileResolver.Resolve(config, id);
                HarnessOptions options = HarnessRuntimeBuilder.BuildOptions(profile, null, logger);
                string fingerprint = ConfigFingerprint.Profile(profile, options, globalFingerprint, skillSignatures, logger);

                // 精确失效：只有“全局配置 / 该档案设置 / 该档案技能目录内容”变化时才重建这个档案。
                if (previous is not null &&
                    fingerprint.Length > 0 &&
                    previous.TryGetValue(profile.Id, out AgentRuntimeEntry? reusable) &&
                    ReferenceEquals(reusable.BackgroundAgentHost, backgroundAgents) &&
                    string.Equals(reusable.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    entries[profile.Id] = reusable;
                    HarnessMetrics.Count("runtime.profile.reused");
                    logger.Debug("runtime", $"复用档案 '{profile.Id}' 的运行时（配置与技能目录未变）。");
                    continue;
                }

                logger.Debug(
                    "runtime",
                    $"重建档案 '{profile.Id}' 的运行时（指纹 {fingerprint[..Math.Min(12, fingerprint.Length)]}）。");

                IChatClient chatClient = HarnessRuntimeBuilder.CreateChatClient(profile, logger);
                options.BackgroundAgentHost = backgroundAgents;
                options.McpClientFactory = mcpHost;
                options.McpWarnings = mcpWarnings;
                HarnessRuntime runtime = await HarnessAgentFactory
                    .CreateAsync(chatClient, options, logger, cancellationToken)
                    .ConfigureAwait(false);

                entries[profile.Id] = new AgentRuntimeEntry
                {
                    Profile = profile,
                    ChatClient = chatClient,
                    Runtime = runtime,
                    RuntimeIssues = options.RuntimeIssues.ToList(),
                    Fingerprint = fingerprint,
                    BackgroundAgentHost = backgroundAgents,
                };
                built.Add(entries[profile.Id]);
                HarnessMetrics.Count("runtime.profile.built");
            }
        }
        catch
        {
            await DisposeEntriesAsync(built).ConfigureAwait(false);
            throw;
        }

        string defaultId = config.DefaultAgent;
        if (!entries.TryGetValue(defaultId, out AgentRuntimeEntry? defaultEntry))
        {
            defaultEntry = entries.Values.First();
        }

        return (entries, defaultEntry);
    }

    internal static async Task DisposeEntriesAsync(IEnumerable<AgentRuntimeEntry> entries)
    {
        foreach (AgentRuntimeEntry entry in entries)
        {
            await entry.Runtime.DisposeAsync().ConfigureAwait(false);
            entry.ChatClient.Dispose();
        }
    }

    /// <summary>按配置创建 OTLP 导出器；端点为空或遥测关闭时返回 null。</summary>
    internal static OtlpTelemetryExporter? CreateOtlpExporter(HarnessConfig config, IHarnessLogger logger)
    {
        if (!config.Telemetry.Enabled || string.IsNullOrWhiteSpace(config.Telemetry.OtlpEndpoint))
        {
            return null;
        }

        try
        {
            var exporter = new OtlpTelemetryExporter(
                config.Telemetry.OtlpEndpoint,
                config.Telemetry.ServiceName,
                config.Telemetry.ExportTimeoutSeconds,
                logger);
            logger.Info("telemetry", $"OTLP 导出已启用：{exporter.Endpoint}");
            return exporter;
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            logger.Warn("telemetry", $"OTLP 端点非法，已跳过导出：{ex.Message}");
            return null;
        }
    }

}
