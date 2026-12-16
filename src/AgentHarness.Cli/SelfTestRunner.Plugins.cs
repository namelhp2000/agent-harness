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
    private static async Task TestPluginLoadingAsync(string workRoot, IHarnessLogger logger)
    {
        string assemblyPath = typeof(SelfTestRunner).Assembly.Location;
        Assert(!string.IsNullOrWhiteSpace(assemblyPath), "无法定位 CLI 程序集路径。");

        var config = new HarnessConfig();
        config.Plugins.Assemblies.Add(new PluginAssemblySettings
        {
            Path = assemblyPath,
            Types = [typeof(SelfTestHarnessPlugin).FullName!],
            Enabled = true,
        });

        HarnessPluginHost host = HarnessPluginHost.Load(config, workRoot, logger);
        Assert(host.Plugins.Any(item => item.Name == "selftest-plugin" && item.Error is null),
            "插件应被加载并注册。");
        Assert(ModelProviderRegistry.IsKnown("selftest-provider"), "插件注册的模型 Provider 应可发现。");
        Assert(McpTransportRegistry.TryGet("selftest-transport", out _), "插件注册的 MCP 传输应可发现。");
        Assert(SkillSourceRegistry.TryGet("selftest-skill", out _), "插件注册的技能来源应可发现。");
        Assert(ToolPluginRegistry.List().Any(item => item.Name == "selftest-tools"), "插件注册的工具应可发现。");

        var pluginConfig = new HarnessConfig();
        ResolvedProfile profile = AgentProfileResolver.Resolve(pluginConfig, null);
        HarnessOptions options = HarnessRuntimeBuilder.BuildOptions(profile, null, logger);
        Assert(options.ExtraTools.Any(tool => tool.Name == "selftest_tool"), "插件工具应进入运行时工具表。");

        await using (HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(new MockChatClient(), options, logger))
        {
            Assert(runtime.Tools.Any(tool => tool.Name == "selftest_tool"), "无过滤时插件工具应可用。");
        }

        var restrictedConfig = new HarnessConfig();
        restrictedConfig.Agent.Tools.Include = ["now"];
        HarnessOptions restricted = HarnessRuntimeBuilder.BuildOptions(
            AgentProfileResolver.Resolve(restrictedConfig, null),
            null,
            logger);
        await using (HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(new MockChatClient(), restricted, logger))
        {
            Assert(runtime.Tools.Any(tool => tool.Name == "now"), "白名单内工具应保留。");
            Assert(!runtime.Tools.Any(tool => tool.Name == "selftest_tool"), "插件工具必须服从档案白名单过滤。");
        }
    }

}
