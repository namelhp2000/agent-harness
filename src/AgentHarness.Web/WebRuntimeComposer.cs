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
        CancellationToken cancellationToken)
    {
        var entries = new Dictionary<string, AgentRuntimeEntry>(StringComparer.OrdinalIgnoreCase);
        var mcpWarnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (string id in AgentProfileResolver.GetProfileIds(config))
            {
                ResolvedProfile profile = AgentProfileResolver.Resolve(config, id);
                IChatClient chatClient = HarnessRuntimeBuilder.CreateChatClient(profile, logger);
                HarnessOptions options = HarnessRuntimeBuilder.BuildOptions(profile, null, logger);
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
                };
            }
        }
        catch
        {
            await DisposeEntriesAsync(entries.Values).ConfigureAwait(false);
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
