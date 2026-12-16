using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SqlSugar;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Cli.ConsoleUi;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Mcp;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Sessions;
using AgentHarness.Core.Skills;
using AgentHarness.Core.Tools;
using AgentHarness.Data;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Logging;
using AgentHarness.Hosting.Seed;
using AgentHarness.Hosting.Security;


namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    private static async Task<string> InvokeToolAsync(AITool tool, string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var arguments = new AIFunctionArguments { Raw = document.RootElement.Clone() };
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        object? raw = await ((AIFunction)tool).InvokeAsync(arguments).ConfigureAwait(false);
        while (raw is Task task)
        {
            await task.ConfigureAwait(false);
            raw = task.GetType().GetProperty("Result")?.GetValue(task);
        }

        return raw?.ToString() ?? string.Empty;
    }

    private static string ReadJsonString(string json, string property)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty(property, out JsonElement value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static void InterlockedExchangeMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int original = Interlocked.CompareExchange(ref target, value, current);
            if (original == current)
            {
                return;
            }

            current = original;
        }
    }

    private static string? FindDemoServer(string repoRoot)
    {
        string binPath = Path.Combine(repoRoot, "mcp-servers", "AgentHarness.DemoMcpServer", "bin");
        if (!Directory.Exists(binPath))
        {
            return null;
        }

        return Directory.EnumerateFiles(binPath, "AgentHarness.DemoMcpServer.dll", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }
}
