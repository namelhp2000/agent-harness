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
    private static async Task TestMcpAsync(string repoRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 AgentHarness.DemoMcpServer.dll，请先执行 dotnet build。");
        var config = new McpServerConfig { Name = "demo", Command = "dotnet" };
        config.Args.Add(dll);

        await using McpClient client = await McpClient.ConnectAsync(config, logger);

        IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync();
        Assert(tools.Count >= 3, $"示例服务器应提供至少 3 个工具，实际 {tools.Count}");
        Assert(tools.Any(t => t.Name == "get_current_time"), "应包含 get_current_time 工具");

        McpToolResult result = await client.CallToolAsync(
            "word_count", JsonDocument.Parse("""{"text":"hello harness world"}""").RootElement.Clone());
        Assert(!result.IsError, $"word_count 调用失败：{result.Text}");
        Assert(result.Text.Contains("\"words\":3", StringComparison.Ordinal), $"统计结果不符合预期：{result.Text}");

        IReadOnlyList<(string Uri, string? Name, string? Description)> resources = await client.ListResourcesAsync();
        Assert(resources.Count >= 2, "应提供至少 2 个资源");

        IReadOnlyList<(string Name, string? Description)> prompts = await client.ListPromptsAsync();
        Assert(prompts.Any(p => p.Name == "code_review"), "应提供 code_review 提示词");

        string prompt = await client.GetPromptAsync("code_review", new Dictionary<string, string> { ["language"] = "C#" });
        Assert(prompt.Contains("C#", StringComparison.Ordinal), $"提示词内容不符合预期：{prompt}");
    }

    private static async Task TestMcpInAgentAsync(string repoRoot, string workRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 DemoMcpServer 程序集。");
        var client = new ScriptedChatClient()
            .ThenCallTool("demo__word_count", """{"text":"a b c d"}""")
            .ThenText("MCP 调用完成");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        var serverConfig = new McpServerConfig { Name = "demo", Command = "dotnet" };
        serverConfig.Args.Add(dll);
        options.McpServers.Add(serverConfig);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        Assert(runtime.McpToolsets.Count == 1, "应连接 1 个 MCP 服务器");
        Assert(runtime.Tools.Any(t => t.Name == "demo__word_count"), "MCP 工具应出现在工具表中");

        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("统计词数", session);
        Assert(response.Text == "MCP 调用完成", $"最终文本不符合预期：{response.Text}");

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null && result.Result.Contains("\"words\":4", StringComparison.Ordinal), $"MCP 工具结果不符合预期：{result?.Result}");
    }

    /// <summary>MCP 隔离：空列表继承全局（全部启用），none 表示该档案完全不加载 MCP。</summary>
    private static Task TestMcpIsolationAsync()
    {
        var config = new HarnessConfig
        {
            DefaultAgent = "default",
            McpServers =
            [
                new McpServerConfig { Name = "demo", Command = "dotnet", Enabled = true },
                new McpServerConfig { Name = "other", Command = "dotnet", Enabled = true },
            ],
            Agents =
            {
                ["no-mcp"] = new AgentProfileSettings { Name = "无 MCP", McpServers = ["none"] },
                ["demo-only"] = new AgentProfileSettings { Name = "仅 demo", McpServers = ["demo"] },
            },
        };

        ResolvedProfile all = AgentProfileResolver.Resolve(config, null);
        Assert(all.McpServers.Count == 2, $"默认档案应加载 2 个 MCP，实际 {all.McpServers.Count}");

        ResolvedProfile none = AgentProfileResolver.Resolve(config, "no-mcp");
        Assert(none.McpServers.Count == 0, $"none 应不加载任何 MCP，实际 {none.McpServers.Count}");

        ResolvedProfile only = AgentProfileResolver.Resolve(config, "demo-only");
        Assert(only.McpServers.Count == 1 && only.McpServers[0].Name == "demo",
            $"demo-only 应只加载 demo，实际 [{string.Join(",", only.McpServers.Select(s => s.Name))}]");
        return Task.CompletedTask;
    }

    private static async Task TestMcpSelectionAsync(string repoRoot, string workRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 DemoMcpServer 程序集。");
        var serverConfig = new McpServerConfig
        {
            Name = "demo",
            Command = "dotnet",
            ToolAllow = ["word_count"],
            ExposeResourcesAsTools = true,
            ExposePromptsAsTools = true,
        };
        serverConfig.Args.Add(dll);

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.McpServers.Add(serverConfig);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(new MockChatClient(), options, logger);
        List<string> names = runtime.Tools.Select(t => t.Name).ToList();

        Assert(names.Contains("demo__word_count"), "白名单工具应存在");
        Assert(!names.Contains("demo__get_current_time"), "白名单外工具应被过滤");
        Assert(names.Any(n => n.StartsWith("demo__resource__", StringComparison.Ordinal)), "应暴露资源工具");
        Assert(names.Contains("demo__prompt__code_review"), "应暴露提示词工具");

        var invoker = new ToolInvoker(logger, new ToolInvokerOptions());
        var approval = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll);
        var session = new AgentSession();

        FunctionResultContent resource = await invoker.InvokeAsync(
            Call("demo__resource__harness-handbook", new { }),
            runtime.Tools,
            session,
            NullAgentEventSink.Instance,
            approval);
        Assert(!resource.IsError && resource.Result.Contains("Agent Harness 速查", StringComparison.Ordinal), $"资源工具读取失败：{resource.Result}");

        FunctionResultContent prompt = await invoker.InvokeAsync(
            Call("demo__prompt__code_review", new { arguments = "{\"language\":\"C#\",\"focus\":\"可维护性\"}" }),
            runtime.Tools,
            session,
            NullAgentEventSink.Instance,
            approval);
        Assert(!prompt.IsError && prompt.Result.Contains("C#", StringComparison.Ordinal), $"提示词工具渲染失败：{prompt.Result}");
    }

    private static async Task TestMcpHttpAsync(IHarnessLogger logger)
    {
        int port = GetFreeTcpPort();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        Task server = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    break;
                }

                _ = Task.Run(() => HandleHttpMcpAsync(context));
            }
        });

        try
        {
            var config = new McpServerConfig
            {
                Name = "http-demo",
                Transport = "http",
                Url = $"http://127.0.0.1:{port}/mcp",
                TimeoutSeconds = 10,
            };

            await using McpClient client = await McpClient.ConnectAsync(config, logger);
            IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync();
            Assert(tools.Any(t => t.Name == "echo"), "HTTP MCP 应返回 echo 工具");

            McpToolResult result = await client.CallToolAsync(
                "echo",
                JsonDocument.Parse("""{"text":"hello-http"}""").RootElement.Clone());
            Assert(!result.IsError && result.Text.Contains("hello-http", StringComparison.Ordinal), $"HTTP MCP 调用失败：{result.Text}");
        }
        finally
        {
            listener.Stop();
            listener.Close();
            try
            {
                await server.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (TimeoutException)
            {
                // 服务器循环未及时退出，忽略。
            }
        }
    }

    private static async Task HandleHttpMcpAsync(HttpListenerContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            string body = await reader.ReadToEndAsync().ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            bool hasId = root.TryGetProperty("id", out JsonElement id);
            string method = root.TryGetProperty("method", out JsonElement methodElement)
                ? methodElement.GetString() ?? string.Empty
                : string.Empty;

            context.Response.Headers["Mcp-Session-Id"] = "test-session";
            context.Response.ContentType = "application/json";

            if (!hasId)
            {
                context.Response.StatusCode = 202;
                context.Response.Close();
                return;
            }

            object response = method switch
            {
                "initialize" => new
                {
                    jsonrpc = "2.0",
                    id = id.GetInt64(),
                    result = new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = "http-demo-server", version = "1.0.0" },
                    },
                },
                "tools/list" => new
                {
                    jsonrpc = "2.0",
                    id = id.GetInt64(),
                    result = new
                    {
                        tools = new[]
                        {
                            new
                            {
                                name = "echo",
                                description = "原样返回文本",
                                inputSchema = new
                                {
                                    type = "object",
                                    properties = new { text = new { type = "string" } },
                                    required = new[] { "text" },
                                },
                            },
                        },
                    },
                },
                "tools/call" => new
                {
                    jsonrpc = "2.0",
                    id = id.GetInt64(),
                    result = new
                    {
                        content = new[]
                        {
                            new
                            {
                                type = "text",
                                text = root.GetProperty("params").GetProperty("arguments").GetProperty("text").GetString(),
                            },
                        },
                        isError = false,
                    },
                },
                _ => new
                {
                    jsonrpc = "2.0",
                    id = id.GetInt64(),
                    result = new { },
                },
            };

            string json = JsonSerializer.Serialize(response);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception)
        {
            try
            {
                context.Response.StatusCode = 500;
                context.Response.Close();
            }
            catch (ObjectDisposedException)
            {
                // 连接已关闭。
            }
        }
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task TestMcpTransportRegistryAsync()
    {
        List<string> transports = McpTransportRegistry.List().Select(item => item.Name).ToList();
        Assert(transports.Contains("stdio"), "应注册 stdio 传输。");
        Assert(transports.Contains("http"), "应注册 http 传输。");

        bool rejected = false;
        try
        {
            await McpClient.ConnectAsync(new McpServerConfig { Name = "bad", Transport = "not-a-transport" });
        }
        catch (InvalidOperationException ex)
        {
            rejected = ex.Message.Contains("未知的 MCP 传输", StringComparison.Ordinal);
        }

        Assert(rejected, "未知 MCP 传输应抛出明确错误。");
    }

}
