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
using AgentHarness.Hosting.Configuration;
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

        // 管理页依赖这次缓存的完整清单（名称 / 说明 / 参数 schema），不能只有数量。
        Assert(client.Tools.Count == tools.Count, "客户端应缓存最新 tools/list 结果。");
        McpToolInfo wordCount = client.Tools.First(tool => tool.Name == "word_count");
        Assert(!string.IsNullOrWhiteSpace(wordCount.Description), "工具应带说明。");
        Assert(wordCount.InputSchema is not null, "工具应带输入参数 schema。");
        Assert(client.ToolsFetchedAt is not null, "应记录工具清单的发现时间。");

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

    /// <summary>进程崩溃后：状态变为断开，下一次调用自动重连；释放后子进程树消失。</summary>
    private static async Task TestMcpReconnectAsync(string repoRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 DemoMcpServer 程序集。");
        var config = new McpServerConfig
        {
            Name = "reconnect-demo",
            Command = "dotnet",
            ReconnectEnabled = true,
            ReconnectBaseDelayMs = 5000,
            MaxReconnectAttempts = 3,
            TimeoutSeconds = 20,
        };
        config.Args.Add(dll);

        await using McpClient client = await McpClient.ConnectAsync(config, logger);
        int firstPid = client.ProcessId ?? throw new InvalidOperationException("stdio 客户端应暴露子进程 PID。");
        Assert(client.IsAlive, "首次连接应存活。");
        _ = await client.ListToolsAsync();

        using (var process = System.Diagnostics.Process.GetProcessById(firstPid))
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        await WaitUntilAsync(() => !client.IsAlive, TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => !string.IsNullOrWhiteSpace(client.LastError), TimeSpan.FromSeconds(3));
        Assert(!client.IsAlive, "子进程被击杀后连接应变为不可用。");
        Assert(!string.IsNullOrWhiteSpace(client.LastError), "断开后应保留最近错误/退出原因。");

        // 后台退避尚未到点，主动调用应触发一次按需重连并成功。
        IReadOnlyList<McpToolInfo> tools = await client.ListToolsAsync();
        Assert(tools.Any(tool => tool.Name == "word_count"), "重连后应重新同步 tools/list。");
        Assert(client.IsAlive, "按需重连后连接应恢复。");
        int secondPid = client.ProcessId ?? 0;
        Assert(secondPid != firstPid, "重连应拉起新的子进程。");

        McpToolResult result = await client.CallToolAsync(
            "word_count", JsonDocument.Parse("""{"text":"reconnect ok"}""").RootElement.Clone());
        Assert(!result.IsError && result.Text.Contains("\"words\":2", StringComparison.Ordinal), $"重连后工具调用失败：{result.Text}");

        await client.DisposeAsync();
        await WaitUntilAsync(() =>
        {
            try
            {
                using System.Diagnostics.Process probe = System.Diagnostics.Process.GetProcessById(secondPid);
                return probe.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }, TimeSpan.FromSeconds(5));
        Assert(!client.IsAlive, "释放后客户端应停止。");
    }

    /// <summary>stdio 安全边界：拒绝 shell 拼接、换行参数与不存在的工作目录。</summary>
    private static async Task TestMcpCommandValidationAsync(IHarnessLogger logger)
    {
        await AssertThrowsMcpAsync(
            new McpServerConfig { Name = "shell", Command = "bash", Args = ["-c", "echo pwned"] },
            "禁止通过 shell 拼接",
            logger);
        await AssertThrowsMcpAsync(
            new McpServerConfig { Name = "newline", Command = "dotnet", Args = ["a\nb"] },
            "不能包含换行",
            logger);
        await AssertThrowsMcpAsync(
            new McpServerConfig { Name = "cwd", Command = "dotnet", Args = ["--version"], Cwd = "/definitely/not/here" },
            "工作目录不存在",
            logger);
    }

    private static async Task AssertThrowsMcpAsync(McpServerConfig config, string expected, IHarnessLogger logger)
    {
        try
        {
            await McpClient.ConnectAsync(config, logger);
            throw new InvalidOperationException($"配置 '{config.Name}' 本应被拒绝。");
        }
        catch (Exception ex) when (ex is InvalidOperationException or McpConnectionException &&
                                   !ex.Message.Contains("本应被拒绝", StringComparison.Ordinal))
        {
            Assert(ex.Message.Contains(expected, StringComparison.Ordinal), $"错误信息应包含“{expected}”：{ex.Message}");
        }
    }

    /// <summary>敏感 env：落库密文、接口掩码、占位符保存不覆盖原值。</summary>
    private static Task TestMcpSecretProtectionAsync(IHarnessLogger logger)
    {
        string root = Path.Combine(Path.GetTempPath(), "harness-mcp-secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            SecretProtector protector = SecretProtector.Create(root);
            var plain = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DEMO_TOKEN"] = "super-secret",
                ["DEMO_PLAIN"] = "visible",
            };
            Dictionary<string, string> protectedValues = McpSecretProtector.Protect(plain, protector);
            Assert(!protectedValues["DEMO_TOKEN"].Contains("super-secret", StringComparison.Ordinal), "敏感值必须加密落库。");
            Assert(protectedValues["DEMO_PLAIN"] == "visible", "非敏感值应保持明文。");
            Assert(McpSecretProtector.IsSensitiveKey("DEMO_TOKEN"), "TOKEN 键应判定为敏感。");

            Dictionary<string, string> masked = McpSecretProtector.Mask(protectedValues);
            Assert(masked["DEMO_TOKEN"] == SecretProtector.Mask, "接口应只返回掩码。");
            Assert(masked["DEMO_PLAIN"] == "visible", "非敏感值可回显。");

            Dictionary<string, string> merged = McpSecretProtector.MergeMasked(masked, protectedValues);
            Assert(merged["DEMO_TOKEN"] == protectedValues["DEMO_TOKEN"], "****** 保存应保留原密文。");
            Dictionary<string, string> restored = McpSecretProtector.Unprotect(merged, protector);
            Assert(restored["DEMO_TOKEN"] == "super-secret", "运行时应还原明文。");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响断言。
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>输出上限：超大工具结果被截断并标注，避免撑爆上下文。</summary>
    private static async Task TestMcpOutputTruncationAsync(string repoRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 DemoMcpServer 程序集。");
        var config = new McpServerConfig
        {
            Name = "truncate-demo",
            Command = "dotnet",
            MaxOutputChars = 1000,
        };
        config.Args.Add(dll);
        await using McpClient client = await McpClient.ConnectAsync(config, logger);
        string bigText = string.Join(' ', Enumerable.Repeat("harness", 4000));
        McpToolResult result = await client.CallToolAsync(
            "echo_text",
            JsonDocument.Parse(JsonSerializer.Serialize(new { text = bigText })).RootElement.Clone());
        Assert(!result.IsError, $"echo_text 调用失败：{result.Text}");
        Assert(result.Text.Contains("已截断", StringComparison.Ordinal), "超限输出应带截断标记。");
        Assert(result.Text.Length < 2000, $"截断后长度应受限，实际 {result.Text.Length}");
    }

    /// <summary>共享宿主：同一配置多档案复用同一客户端，引用归零后才释放。</summary>
    private static async Task TestMcpHostSharingAsync(string repoRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 DemoMcpServer 程序集。");
        var config = new McpServerConfig { Name = "shared-demo", Command = "dotnet" };
        config.Args.Add(dll);
        await using var host = new AgentHarness.Hosting.Mcp.McpServerHost(logger);
        McpClient first = await host.AcquireAsync(config, logger, CancellationToken.None);
        McpClient second = await host.AcquireAsync(config, logger, CancellationToken.None);
        Assert(ReferenceEquals(first, second), "相同配置应复用同一 MCP 连接。");
        Assert(host.Snapshot().Count == 1, "共享宿主应只有一条连接。");
        Assert((host.Snapshot()[0].RefCount) == 2, "引用计数应为 2。");

        McpClient[] concurrent = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => host.AcquireAsync(config, logger, CancellationToken.None)));
        Assert(concurrent.All(client => ReferenceEquals(client, first)), "并发装配应复用同一次握手。");
        Assert(host.Snapshot()[0].RefCount == 5, "并发等待者应各自计入引用。");

        await host.ReleaseAsync(first);
        await host.ReleaseAsync(second);
        Assert(first.IsAlive, "仍有并发引用时连接应存活。");
        foreach (McpClient client in concurrent)
        {
            await host.ReleaseAsync(client);
        }

        Assert(!first.IsAlive, "引用归零后连接应释放。");
        Assert(host.Snapshot().Count == 0, "释放后共享宿主不应保留连接。");

        // 失败缓存：同一坏配置连续装配只启动一次，第二次直接复用错误。
        var broken = new McpServerConfig
        {
            Name = "shared-broken",
            Command = "dotnet",
            TimeoutSeconds = 5,
        };
        broken.Args.Add(Path.Combine(repoRoot, "missing-mcp-server.dll"));
        bool firstFailed = false;
        try
        {
            await host.AcquireAsync(broken, logger, CancellationToken.None);
        }
        catch (McpConnectionException ex)
        {
            firstFailed = ex.Message.Contains("连接失败", StringComparison.Ordinal);
        }

        Assert(firstFailed, "坏配置首次装配应连接失败。");
        bool cached = false;
        try
        {
            await host.AcquireAsync(broken, logger, CancellationToken.None);
        }
        catch (Exception ex) when (ex.Message.Contains("秒内不再重复尝试", StringComparison.Ordinal))
        {
            cached = true;
        }

        Assert(cached, "连续装配同一失败配置应命中失败缓存，避免重复拉起进程。");
    }

    /// <summary>
    /// Windows 命令解析：npx/npm 是 .cmd 垫片，必须按 PATHEXT 解析成 .cmd/.exe，
    /// 不能返回无扩展名的同名文件；.cmd/.bat 需经 cmd.exe 包装。
    /// 用注入的 isWindows/PATHEXT/存在性判断，任意宿主都能验证 Windows 语义。
    /// </summary>
    private static Task TestMcpCommandResolutionAsync()
    {
        // 模拟 Node 安装目录：同时存在无扩展名 npx（旧 bug 会选中它）与 npx.cmd。
        var windowsFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Program Files\nodejs\npx",
            @"C:\Program Files\nodejs\npx.cmd",
            @"C:\Program Files\nodejs\npx.ps1",
            @"C:\other\npx.bat",
        };
        bool Exists(string path) => windowsFiles.Contains(path);
        // 真实 Node 安装目录排在 PATH 前面；同一目录里 npx（无扩展名脚本）与 npx.cmd 并存。
        const string PathValue = @"C:\Program Files\nodejs;C:\other";
        const string PathExt = ".COM;.EXE;.BAT;.CMD";

        bool ok = McpCommandResolver.TryResolveOnPlatform(
            "npx", PathValue, isWindows: true, PathExt, Exists, out string? resolved);
        Assert(ok, "Windows 下应解析到 npx 的批处理垫片。");
        Assert(
            string.Equals(resolved, @"C:\Program Files\nodejs\npx.cmd", StringComparison.OrdinalIgnoreCase),
            $"应优先命中带空格目录下的 npx.cmd，实际 {resolved}");

        // 显式扩展名只认自身：npx.ps1 不是可直接执行的批处理，应按给定名字返回。
        ok = McpCommandResolver.TryResolveOnPlatform(
            @"C:\Program Files\nodejs\npx.ps1", PathValue, true, PathExt, Exists, out resolved);
        Assert(ok && resolved!.EndsWith("npx.ps1", StringComparison.OrdinalIgnoreCase),
            $"显式扩展名应原样命中，实际 {resolved}");

        // 显式路径缺扩展名时应按 PATHEXT 补齐（含空格目录）。
        ok = McpCommandResolver.TryResolveOnPlatform(
            @"C:\Program Files\nodejs\npx", PathValue, true, PathExt, Exists, out resolved);
        Assert(ok && resolved!.EndsWith("npx.cmd", StringComparison.OrdinalIgnoreCase),
            $"显式路径应补齐 .cmd，实际 {resolved}");

        // 非 Windows 只接受原样命令，不追加扩展名。
        ok = McpCommandResolver.TryResolveOnPlatform("npx", "/usr/local/bin", false, PathExt, Exists, out resolved);
        Assert(!ok, "Linux/macOS 不应把 npx 解析成 Windows 扩展名。");

        Assert(McpCommandResolver.RequiresCommandShell(@"C:\Program Files\nodejs\npx.cmd", true),
            "Windows 下 .cmd 必须经 cmd.exe 启动。");
        Assert(McpCommandResolver.RequiresCommandShell(@"C:\Program Files\nodejs\npx.bat", true), ".bat 同样需要 cmd.exe。");
        Assert(!McpCommandResolver.RequiresCommandShell(@"C:\Program Files\nodejs\npx.exe", true), ".exe 应直接启动。");
        Assert(!McpCommandResolver.RequiresCommandShell("/usr/bin/npx", false), "非 Windows 不需要命令解释器。");

        string commandLine = McpCommandResolver.BuildCommandShellArguments(
            @"C:\Program Files\nodejs\npx.cmd",
            ["-y", "@modelcontextprotocol/server-memory"]);
        Assert(
            commandLine == "/d /v:off /s /c \"\"C:\\Program Files\\nodejs\\npx.cmd\" \"-y\" \"@modelcontextprotocol/server-memory\"\"",
            $"cmd.exe 包装参数不符合预期：{commandLine}");

        // %VAR% 会被 cmd 展开、引号会终止引用段，二者必须显式拒绝而不是静默拼接。
        bool rejectedPercent = false;
        try
        {
            McpCommandResolver.BuildCommandShellArguments(@"C:\nodejs\npx.cmd", ["%PATH%"]);
        }
        catch (InvalidOperationException ex)
        {
            rejectedPercent = ex.Message.Contains("百分号", StringComparison.Ordinal);
        }

        Assert(rejectedPercent, "含百分号的参数应被拒绝。");
        bool rejectedQuote = false;
        try
        {
            McpCommandResolver.BuildCommandShellArguments(@"C:\nodejs\npx.cmd", ["say \"hi\""]);
        }
        catch (InvalidOperationException ex)
        {
            rejectedQuote = ex.Message.Contains("双引号", StringComparison.Ordinal);
        }

        Assert(rejectedQuote, "含双引号的参数应被拒绝。");
        return Task.CompletedTask;
    }

    /// <summary>缺必需 env：识别 ${VAR} 占位符，并在拉起进程前给出“缺少环境变量”的可读错误。</summary>
    private static async Task TestMcpEnvironmentGuardAsync(IHarnessLogger logger)
    {
        var config = new McpServerConfig
        {
            Name = "slack-like",
            Command = "npx",
            Args = ["-y", "@modelcontextprotocol/server-slack"],
            Env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SLACK_BOT_TOKEN"] = "${HARNESS_TEST_MISSING_SLACK_TOKEN}",
                ["SLACK_TEAM_ID"] = "${HARNESS_TEST_MISSING_SLACK_TEAM}",
            },
        };

        IReadOnlyList<McpEnvironmentInspector.MissingEnv> missing = McpEnvironmentInspector.FindMissing(config);
        Assert(missing.Count == 2, $"应识别 2 个缺失环境变量，实际 {missing.Count}");
        Assert(missing.Any(item => item.Key == "HARNESS_TEST_MISSING_SLACK_TOKEN"), "应报告缺失的 token 变量");
        string? description = McpEnvironmentInspector.DescribeMissing(config);
        Assert(description is not null && description.Contains("缺少环境变量", StringComparison.Ordinal),
            $"应给出可读的缺配置提示：{description}");

        // 变量存在时不报缺；空值仍视为待配置。
        IReadOnlyList<McpEnvironmentInspector.MissingEnv> present = McpEnvironmentInspector.FindMissing(
            config, key => key == "HARNESS_TEST_MISSING_SLACK_TOKEN" ? "xoxb-present" : null);
        Assert(present.Count == 1 && present[0].Key == "HARNESS_TEST_MISSING_SLACK_TEAM",
            "已提供的变量不应再报缺失。");

        // 真实连接路径：命令不存在也不应该走到“进程启动失败”，而是先报缺配置。
        bool readable = false;
        try
        {
            await McpClient.ConnectAsync(config, logger);
        }
        catch (McpConnectionException ex)
        {
            readable = ex.Message.Contains("缺少环境变量", StringComparison.Ordinal) &&
                       ex.Message.Contains("HARNESS_TEST_MISSING_SLACK_TOKEN", StringComparison.Ordinal);
        }

        Assert(readable, "缺 required env 时应先给出缺配置错误，而不是进程启动错误。");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }
    }

}
