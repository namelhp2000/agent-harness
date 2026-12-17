using System.IO.Compression;
using System.Diagnostics;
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
    private static async Task TestToolLoopAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("now", "{}").ThenText("任务完成");
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools), logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();

        AgentResponse response = await runtime.Agent.RunAsync("现在几点", session);

        Assert(response.Text == "任务完成", $"最终文本不符合预期：'{response.Text}'");
        Assert(session.ChatHistory.Count == 4, $"历史消息数应为 4，实际 {session.ChatHistory.Count}");
        Assert(response.Messages.Any(m => m.Role == ChatRole.Tool), "应包含工具结果消息");
        Assert(client.Requests.Count == 2, $"模型应被调用 2 次，实际 {client.Requests.Count}");
    }

    private static async Task TestUnboundToolRejectedAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTool("write_file", """{"path":"unbound.txt","content":"should not exist"}""")
            .ThenText("结束");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        // 模拟档案只绑定只读工具：写工具既不进入运行时工具表，也不能被越权调用。
        options.ToolFilter = tool => !tool.Name.StartsWith("write_", StringComparison.OrdinalIgnoreCase);

        var observedToolNames = new List<string>();
        var sink = new DelegateAgentEventSink(agentEvent =>
        {
            if (agentEvent is ModelRequestEvent request)
            {
                observedToolNames.AddRange(request.ToolNames ?? []);
            }
        });

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("写文件", session, new AgentRunOptions { EventSink = sink });

        Assert(
            runtime.Tools.All(tool => !tool.Name.StartsWith("write_", StringComparison.OrdinalIgnoreCase)),
            $"被过滤的工具不应出现在运行时工具表：{string.Join(", ", runtime.Tools.Select(t => t.Name))}");
        Assert(observedToolNames.Count > 0, "应能观察到每轮模型请求的工具清单");
        Assert(
            !observedToolNames.Any(name => name.StartsWith("write_", StringComparison.OrdinalIgnoreCase)),
            $"对话实际下发的工具清单不应包含未绑定工具：{string.Join(", ", observedToolNames)}");

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is { IsError: true }, "越权调用未绑定工具应返回错误结果");
        Assert(result!.Result.Contains("不存在名为", StringComparison.Ordinal), $"错误信息应说明工具不存在，实际：{result.Result}");
        Assert(!File.Exists(Path.Combine(workRoot, "unbound.txt")), "被拒绝的写操作不应落盘");
    }

    private static async Task TestApprovalDenyAsync(string workRoot, IHarnessLogger logger)
    {
        string target = Path.Combine(workRoot, "denied.txt");
        var client = new ScriptedChatClient()
            .ThenCallTool("write_file", """{"path":"denied.txt","content":"should not exist"}""")
            .ThenText("结束");

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.DenyAll)), logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("写文件", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null && result.IsError, "工具结果应为错误");
        Assert(!File.Exists(target), "被拒绝的写操作不应产生文件");
        Assert(result!.Result.Contains("拒绝", StringComparison.Ordinal), $"错误信息应说明被拒绝，实际：{result.Result}");
    }

    private static async Task TestApprovalApproveAsync(string workRoot, IHarnessLogger logger)
    {
        string target = Path.Combine(workRoot, "approved.txt");
        var client = new ScriptedChatClient()
            .ThenCallTool("write_file", """{"path":"approved.txt","content":"hello harness"}""")
            .ThenText("写入完成");

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll)), logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        await runtime.Agent.RunAsync("写文件", session);

        Assert(File.Exists(target), "审批通过后文件应存在");
        Assert(File.ReadAllText(target) == "hello harness", "文件内容不符合预期");
    }

    private static async Task TestPathEscapeAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTool("read_file", """{"path":"../../etc/passwd"}""")
            .ThenText("结束");

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll)), logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("读取文件", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null && result.IsError, "越权读取应返回错误");
        Assert(result!.Result.Contains("工作区之外", StringComparison.Ordinal), $"应提示路径越界，实际：{result.Result}");
    }

    private static async Task TestAgentModeAsync(string workRoot, IHarnessLogger logger)
    {
        string target = Path.Combine(workRoot, "plan-denied.txt");
        var client = new ScriptedChatClient()
            .ThenCallTool("set_agent_mode", """{"mode":"plan"}""")
            .ThenCallTool("write_file", """{"path":"plan-denied.txt","content":"should not exist"}""")
            .ThenText("计划已完成");

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll)), logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("先做计划，不要改文件", session);

        List<FunctionResultContent> results = response.Messages.SelectMany(m => m.FunctionResults).ToList();
        Assert(results.Count == 2, $"应有 2 个工具结果，实际 {results.Count}");
        Assert(!results[0].IsError && results[0].Result.Contains("plan 模式", StringComparison.Ordinal), $"模式切换失败：{results[0].Result}");
        Assert(results[1].IsError && results[1].Result.Contains("plan 模式", StringComparison.Ordinal), $"plan 模式应拦截写操作：{results[1].Result}");
        Assert(!File.Exists(target), "plan 模式下不应写入文件");
        Assert(AgentModeProvider.GetMode(session) == AgentModeProvider.PlanMode, "会话状态应保持 plan 模式");
    }

    private static async Task TestToolTogglesAsync(string workRoot, IHarnessLogger logger)
    {
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableTimeTool = false;
        options.EnableFileWriteTools = false;
        options.EnableFileDeleteTools = false;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(new MockChatClient(), options, logger);
        List<string> names = runtime.Tools.Select(t => t.Name).ToList();

        Assert(names.Contains("read_file"), "应保留 read_file");
        Assert(!names.Contains("write_file"), "enableWrite=false 时不应暴露 write_file");
        Assert(!names.Contains("create_directory"), "enableWrite=false 时不应暴露 create_directory");
        Assert(!names.Contains("delete_file"), "enableDelete=false 时不应暴露 delete_file");
        Assert(!names.Contains("now"), "enableTimeTool=false 时不应暴露 now");
        Assert(!names.Contains("http_get"), "EnableHttpTool=false 时不应暴露 http_get");

        HarnessOptions filtered = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        filtered.ToolFilter = tool => tool.Name != "grep" && tool.Category != "system";
        await using HarnessRuntime runtime2 = await HarnessAgentFactory.CreateAsync(new MockChatClient(), filtered, logger);
        Assert(!runtime2.Tools.Any(t => t.Name == "grep"), "自定义过滤器应移除 grep");
        Assert(!runtime2.Tools.Any(t => t.Category == "system"), "自定义过滤器应移除 system 类别");
    }

    private static async Task TestApprovalRulesAsync(string workRoot, IHarnessLogger logger)
    {
        var fileTools = new FileSystemTools(workRoot).CreateTools();
        AITool write = fileTools.First(t => t.Name == "write_file");

        var allowRules = new ApprovalRuleSet();
        allowRules.AddAllow("write_*");
        var allowPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ReadOnly, null, allowRules);
        ToolApprovalDecision allow = await allowPolicy.EvaluateAsync(
            new ToolApprovalRequest("call_allow", write, new AIFunctionArguments(), "{}", null));
        Assert(allow == ToolApprovalDecision.Approve, "allow 规则应在只读模式下放行");

        var denyRules = new ApprovalRuleSet();
        denyRules.AddDeny("write_file");
        var denyPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll, null, denyRules);
        ToolApprovalDecision deny = await denyPolicy.EvaluateAsync(
            new ToolApprovalRequest("call_deny", write, new AIFunctionArguments(), "{}", null));
        Assert(deny == ToolApprovalDecision.Deny, "deny 规则应优先于全部放行模式");

        string rulesPath = Path.Combine(workRoot, "approval-rules.json");
        var config = new HarnessConfig();
        config.Approval.RulesPath = rulesPath;
        config.Approval.PersistRules = true;
        var persisted = new ApprovalRuleSet();
        persisted.AddAllow("run_command");
        persisted.AddDeny("delete_file");
        ApprovalRuleStore.Save(config, persisted);

        ApprovalRuleSet loaded = ApprovalRuleStore.Load(config);
        Assert(loaded.Rules.Any(r => r.Allow && r.ToolPattern == "run_command"), "允许规则应持久化并可重新加载");
        Assert(loaded.Rules.Any(r => !r.Allow && r.ToolPattern == "delete_file"), "拒绝规则应持久化并可重新加载");
    }

    private static async Task TestLoopAgentAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("bad answer").ThenText("good answer");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.LoopAgent = new LoopAgentOptions
        {
            Enabled = true,
            MaxAttempts = 2,
            SuccessContains = "good",
        };

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = await runtime.Agent.CreateSessionAsync();
        var events = new List<AgentEvent>();

        AgentResponse response = await runtime.Agent.RunAsync(
            "循环测试",
            session,
            new AgentRunOptions { EventSink = new DelegateAgentEventSink(events.Add) });

        Assert(response.Text == "good answer", $"最终回答应来自第二次尝试，实际：{response.Text}");
        Assert(!events.OfType<TextDeltaEvent>().Any(e => e.Delta.Contains("bad", StringComparison.Ordinal)), "失败尝试的增量事件应被丢弃");
        Assert(session.ChatHistory.Any(m => m.Role == ChatRole.User && m.Text.Contains("上一次回答", StringComparison.Ordinal)), "应写入重试反馈");
    }

    private static async Task TestInitialPlanModeAsync(string workRoot, IHarnessLogger logger)
    {
        string target = Path.Combine(workRoot, "initial-plan.txt");
        var client = new ScriptedChatClient()
            .ThenCallTool("write_file", """{"path":"initial-plan.txt","content":"should not exist"}""")
            .ThenText("计划完成");

        HarnessOptions options = BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll));
        options.InitialMode = AgentModeProvider.PlanMode;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("先做计划", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null && result.IsError && result.Result.Contains("plan 模式", StringComparison.Ordinal), $"初始 plan 模式应拦截写操作：{result?.Result}");
        Assert(!File.Exists(target), "初始 plan 模式下不应写文件");
        Assert(AgentModeProvider.GetMode(session) == AgentModeProvider.PlanMode, "会话应保持 plan 模式");
    }

    private static async Task TestToolGuardsAsync(string workRoot, IHarnessLogger logger)
    {
        var shell = new ShellTools(workRoot, new ShellToolsOptions
        {
            Enabled = true,
            AllowedCommands = { "echo" },
        });
        string denied = await shell.RunCommand("ls");
        Assert(denied.Contains("不在允许列表", StringComparison.Ordinal), $"未授权命令应被拒绝：{denied}");

        var http = new HttpTools(new HttpToolsOptions { AllowedHosts = ["example.com"] });
        string blocked = await http.HttpGet("http://127.0.0.1:9/");
        Assert(blocked.Contains("不在允许列表", StringComparison.Ordinal), $"未授权主机应被拒绝：{blocked}");

        var openHttp = new HttpTools(new HttpToolsOptions());
        string privateBlocked = await openHttp.HttpGet("http://127.0.0.1:9/");
        Assert(privateBlocked.Contains("SSRF", StringComparison.Ordinal), $"未配置允许列表时应拦截回环地址：{privateBlocked}");
        string metadataBlocked = await openHttp.HttpGet("http://169.254.169.254/latest/meta-data/");
        Assert(metadataBlocked.Contains("SSRF", StringComparison.Ordinal), $"应拦截云元数据地址：{metadataBlocked}");

        var time = new TimeTools(new TimeToolsOptions { DefaultTimezone = "America/New_York" });
        string now = time.Now();
        Assert(now.Contains("America/New_York", StringComparison.Ordinal), $"默认时区应生效：{now}");
    }

    private static async Task TestAgentContractsAsync(string workRoot, IHarnessLogger logger)
    {
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.ExtraTools.Add(AIFunctionFactory.Create(
            () =>
            {
                AgentRunContext? context = AIAgent.CurrentRunContext;
                return context is null
                    ? "context=null"
                    : $"context={context.Session.SessionId}|agent={context.Agent.Name}";
            },
            "probe_context",
            "读取当前运行上下文（自测用）"));

        var client = new ScriptedChatClient().ThenCallTool("probe_context").ThenText("契约完成");
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();

        IChatClient? resolved = runtime.Agent.GetService<IChatClient>();
        Assert(resolved is not null, "GetService<IChatClient> 应返回底层模型客户端。");
        Assert(runtime.CoreAgent.GetService<ChatClientAgentOptions>() is not null, "GetService<ChatClientAgentOptions> 应返回选项对象。");

        AgentResponse response = await runtime.Agent.RunAsync("探测上下文", session);
        FunctionResultContent probe = response.Messages
            .SelectMany(message => message.FunctionResults)
            .First(result => result.Name == "probe_context");
        Assert(probe.Result.Contains(session.SessionId, StringComparison.Ordinal),
            $"工具执行期间应能读到当前会话，实际：{probe.Result}");
        Assert(AIAgent.CurrentRunContext is null, "运行结束后应恢复外层运行上下文。");

        JsonElement payload = runtime.CoreAgent.SerializeSession(session);
        Assert(payload.GetProperty("schemaVersion").GetInt32() == AgentSessionSerializer.CurrentSchemaVersion,
            "会话 payload 应带当前 schemaVersion。");

        JsonElement asyncPayload = await runtime.CoreAgent.SerializeSessionAsync(session);
        AgentSession restored = await runtime.CoreAgent.DeserializeSessionAsync(asyncPayload);
        Assert(restored.ChatHistory.Count == session.ChatHistory.Count,
            $"反序列化后历史条数应一致：{restored.ChatHistory.Count} != {session.ChatHistory.Count}");

        JsonNode future = JsonNode.Parse(payload.GetRawText())!;
        future["schemaVersion"] = AgentSessionSerializer.CurrentSchemaVersion + 1;
        bool versionRejected = false;
        try
        {
            _ = runtime.CoreAgent.DeserializeSession(JsonSerializer.SerializeToElement(future));
        }
        catch (JsonException)
        {
            versionRejected = true;
        }

        Assert(versionRejected, "未来版本的会话 payload 应被拒绝，避免静默丢字段。");

        var conflictOptions = new ChatClientAgentOptions();
        conflictOptions.ContextProviders.Add(new DuplicateStateProvider());
        conflictOptions.ContextProviders.Add(new DuplicateStateProvider());
        bool conflictDetected = false;
        try
        {
            _ = new ChatClientAgent(new ScriptedChatClient(), conflictOptions);
        }
        catch (InvalidOperationException)
        {
            conflictDetected = true;
        }

        Assert(conflictDetected, "重复的上下文提供器 StateKeys 应在构造期被拒绝。");
    }

    /// <summary>后台智能体：真实并发/超时/取消/深度/会话上限，以及 provider 工具面。</summary>
    private static async Task TestBackgroundAgentsAsync(IHarnessLogger logger)
    {
        int running = 0;
        int maxRunning = 0;

        AIAgent regular = new SelfTestBackgroundAgent(async (_, _, ct) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedExchangeMax(ref maxRunning, now);
            try
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                return new AgentResponse(
                    [ChatMessage.Assistant("后台任务完成：已生成摘要。")],
                    ChatFinishReason.Stop);
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        });

        AIAgent slow = new SelfTestBackgroundAgent(async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return new AgentResponse([ChatMessage.Assistant("不应到达")], ChatFinishReason.Stop);
        });

        BackgroundAgentManager? depthManager = null;
        AIAgent nested = new SelfTestBackgroundAgent(async (_, _, ct) =>
        {
            await depthManager!.SpawnAsync(new BackgroundTaskRequest { Prompt = "孙任务" }).ConfigureAwait(false);
            return new AgentResponse([ChatMessage.Assistant("嵌套任务完成")], ChatFinishReason.Stop);
        });

        Func<string?, CancellationToken, Task<AIAgent>> resolver = (agentId, _) => Task.FromResult(
            agentId switch
            {
                "slow" => slow,
                "nested" => nested,
                _ => regular,
            });

        // 1) 基本派生 + 回读 + 会话过滤
        var manager = new BackgroundAgentManager(
            resolver,
            new BackgroundAgentOptions { MaxConcurrent = 2, TimeoutSeconds = 10, MaxTasksPerSession = 8, MaxDepth = 1 },
            logger);

        BackgroundTaskInfo info = await manager.SpawnAsync(new BackgroundTaskRequest
        {
            Prompt = "统计发布说明",
            OwnerSessionId = "session-a",
        }).ConfigureAwait(false);
        Assert(info.Status is BackgroundTaskStatus.Queued or BackgroundTaskStatus.Running,
            $"新任务应处于排队/运行态，实际 {info.Status}");

        BackgroundTaskInfo done = await manager.WaitAsync(info.Id, TimeSpan.FromSeconds(5)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("后台任务快照为空。");
        Assert(done.Status == BackgroundTaskStatus.Completed, $"任务应完成，实际 {done.Status}（{done.Error}）");
        Assert(done.Result?.Contains("后台任务完成", StringComparison.Ordinal) == true, "结果应包含子智能体回答");
        Assert(manager.List("session-a").Count == 1, "按会话过滤应只返回 1 个任务");
        Assert(manager.List("session-b").Count == 0, "其他会话不应看到该任务");

        // 2) provider 工具面：spawn -> result
        var provider = new BackgroundAgentsProvider(manager, new BackgroundAgentOptions { MaxDepth = 1 }, logger);
        AIContext context = await provider
            .InvokingAsync(new InvokingContext(regular, new AgentSession(), new AIContext()))
            .ConfigureAwait(false);
        string[] toolNames = context.Tools!.Select(tool => tool.Name).ToArray();
        foreach (string expected in new[] { "background_spawn", "background_status", "background_result", "background_cancel", "background_list" })
        {
            Assert(toolNames.Contains(expected), $"缺少后台任务工具 {expected}");
        }

        AITool spawnTool = context.Tools!.First(tool => tool.Name == "background_spawn");
        string spawnJson = await InvokeToolAsync(spawnTool, "{\"prompt\":\"后台统计\"}").ConfigureAwait(false);
        string taskId = ReadJsonString(spawnJson, "taskId");
        Assert(taskId.StartsWith("bg-", StringComparison.Ordinal), $"spawn 应返回 taskId，实际 {spawnJson}");

        AITool resultTool = context.Tools!.First(tool => tool.Name == "background_result");
        string resultJson = await InvokeToolAsync(resultTool, $"{{\"task_id\":\"{taskId}\",\"wait_seconds\":5}}")
            .ConfigureAwait(false);
        Assert(resultJson.Contains("completed", StringComparison.Ordinal), $"结果回读应完成，实际 {resultJson}");
        await manager.DisposeAsync().ConfigureAwait(false);

        // 3) 并发上限：MaxConcurrent=1 时不允许并行执行
        maxRunning = 0;
        var sequential = new BackgroundAgentManager(
            resolver,
            new BackgroundAgentOptions { MaxConcurrent = 1, TimeoutSeconds = 10, MaxTasksPerSession = 10 },
            logger);
        var concurrentTasks = new List<BackgroundTaskInfo>();
        for (int i = 0; i < 3; i++)
        {
            concurrentTasks.Add(await sequential.SpawnAsync(new BackgroundTaskRequest { Prompt = $"并发 {i}" }).ConfigureAwait(false));
        }

        foreach (BackgroundTaskInfo task in concurrentTasks)
        {
            await sequential.WaitAsync(task.Id, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }

        Assert(maxRunning == 1, $"MaxConcurrent=1 时最大并发应为 1，实际 {maxRunning}");
        await sequential.DisposeAsync().ConfigureAwait(false);

        // 4) 超时
        var timeoutManager = new BackgroundAgentManager(
            resolver,
            new BackgroundAgentOptions { MaxConcurrent = 1, TimeoutSeconds = 1, MaxTasksPerSession = 5 },
            logger);
        BackgroundTaskInfo timeoutTask = await timeoutManager
            .SpawnAsync(new BackgroundTaskRequest { Prompt = "长时间任务", AgentId = "slow" })
            .ConfigureAwait(false);
        BackgroundTaskInfo timedOut = await timeoutManager.WaitAsync(timeoutTask.Id, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false) ?? throw new InvalidOperationException("超时任务快照为空。");
        Assert(timedOut.Status == BackgroundTaskStatus.TimedOut, $"任务应超时，实际 {timedOut.Status}");
        await timeoutManager.DisposeAsync().ConfigureAwait(false);

        // 5) 取消
        var cancelManager = new BackgroundAgentManager(
            resolver,
            new BackgroundAgentOptions { MaxConcurrent = 1, TimeoutSeconds = 30, MaxTasksPerSession = 5 },
            logger);
        BackgroundTaskInfo cancelTask = await cancelManager
            .SpawnAsync(new BackgroundTaskRequest { Prompt = "可取消任务", AgentId = "slow" })
            .ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
        await cancelManager.CancelAsync(cancelTask.Id).ConfigureAwait(false);
        BackgroundTaskInfo cancelled = await cancelManager.WaitAsync(cancelTask.Id, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false) ?? throw new InvalidOperationException("取消任务快照为空。");
        Assert(cancelled.Status == BackgroundTaskStatus.Cancelled, $"任务应取消，实际 {cancelled.Status}");
        await cancelManager.DisposeAsync().ConfigureAwait(false);

        // 6) 深度限制：子任务不能再派生孙任务
        depthManager = new BackgroundAgentManager(
            resolver,
            new BackgroundAgentOptions { MaxConcurrent = 2, TimeoutSeconds = 10, MaxDepth = 1 },
            logger);
        BackgroundTaskInfo root = await depthManager
            .SpawnAsync(new BackgroundTaskRequest { Prompt = "父任务", AgentId = "nested" })
            .ConfigureAwait(false);
        BackgroundTaskInfo rootDone = await depthManager.WaitAsync(root.Id, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false) ?? throw new InvalidOperationException("嵌套任务快照为空。");
        Assert(rootDone.Status == BackgroundTaskStatus.Failed, $"嵌套派生应失败，实际 {rootDone.Status}");
        Assert(rootDone.Error?.Contains("嵌套深度", StringComparison.Ordinal) == true, $"错误应提示深度限制，实际 {rootDone.Error}");
        await depthManager.DisposeAsync().ConfigureAwait(false);

        // 7) 每会话任务上限
        var limitManager = new BackgroundAgentManager(
            resolver,
            new BackgroundAgentOptions { MaxConcurrent = 2, TimeoutSeconds = 30, MaxTasksPerSession = 1 },
            logger);
        await limitManager.SpawnAsync(new BackgroundTaskRequest
        {
            Prompt = "占位任务",
            AgentId = "slow",
            OwnerSessionId = "session-limit",
        }).ConfigureAwait(false);

        bool rejected = false;
        try
        {
            await limitManager.SpawnAsync(new BackgroundTaskRequest
            {
                Prompt = "超额任务",
                OwnerSessionId = "session-limit",
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("上限", StringComparison.Ordinal))
        {
            rejected = true;
        }

        Assert(rejected, "超过每会话任务上限时应拒绝派生");
        await limitManager.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task TestToolTimeoutAsync(string workRoot, IHarnessLogger logger)
    {
        var slow = new AIFunction(
            "slow_read",
            "自测用超时工具",
            JsonSchemaFactory.EmptyObjectSchema,
            async (_, cancellationToken) =>
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                return "too-late";
            },
            parallelSafe: true,
            category: "test");

        var client = new ScriptedChatClient().ThenCallTool("slow_read", "{}").ThenText("超时已回填");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.ToolTimeout = TimeSpan.FromMilliseconds(50);
        options.ExtraTools.Add(slow);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("调用慢工具", session);

        FunctionResultContent? result = response.Messages
            .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
            .FirstOrDefault();
        Assert(result is { IsError: true }, "超时应作为错误结果回填");
        Assert(result!.Result.Contains("超时", StringComparison.Ordinal),
            $"超时错误应包含“超时”：{result.Result}");
        Assert(response.Text == "超时已回填", $"最终文本不符合预期：'{response.Text}'");
    }

    private static async Task TestToolErrorAsync(string workRoot, IHarnessLogger logger)
    {
        var broken = new AIFunction(
            "broken_read",
            "自测用失败工具",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) => throw new InvalidOperationException("模拟工具内部错误"),
            category: "test");

        var client = new ScriptedChatClient().ThenCallTool("broken_read", "{}").ThenText("错误已处理");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.ExtraTools.Add(broken);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("调用失败工具", session);

        FunctionResultContent? result = response.Messages
            .SelectMany(message => message.Contents.OfType<FunctionResultContent>())
            .FirstOrDefault();
        Assert(result is { IsError: true }, "工具异常应作为错误结果回填");
        Assert(result!.Result.Contains("执行失败", StringComparison.Ordinal) &&
               result.Result.Contains("InvalidOperationException", StringComparison.Ordinal),
            $"错误结果应包含异常类型：{result.Result}");
        Assert(response.Text == "错误已处理", $"最终文本不符合预期：'{response.Text}'");
    }

    private static async Task TestToolParallelAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTools(("slow_a", "{}"), ("slow_b", "{}"))
            .ThenText("并行完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.MaxParallelToolCalls = 2;
        options.ExtraTools.Add(SlowTool("slow_a"));
        options.ExtraTools.Add(SlowTool("slow_b"));

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        var watch = Stopwatch.StartNew();
        AgentResponse response = await runtime.Agent.RunAsync("并行执行两个只读工具", session);
        watch.Stop();

        Assert(response.Text == "并行完成", $"最终文本不符合预期：'{response.Text}'");
        Assert(watch.Elapsed < TimeSpan.FromMilliseconds(700),
            $"两个 400ms 并行工具应在 700ms 内完成，实际 {watch.Elapsed.TotalMilliseconds:0}ms");
        Assert(response.Messages.Count(message => message.Role == ChatRole.Tool) == 2,
            "两个工具结果都应回填");
    }

    private static AIFunction SlowTool(string name) => new(
        name,
        "自测用并行只读工具",
        JsonSchemaFactory.EmptyObjectSchema,
        async (_, cancellationToken) =>
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            return name + "-ok";
        },
        parallelSafe: true,
        category: "test");

    private static async Task TestToolRetryAsync(string workRoot, IHarnessLogger logger)
    {
        int attempts = 0;
        var flaky = new AIFunction(
            "flaky_read",
            "自测用只读重试工具",
            JsonSchemaFactory.EmptyObjectSchema,
            (_, _) =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new IOException("模拟瞬时 IO 失败");
                }

                return ValueTask.FromResult<object?>("retry-ok");
            },
            parallelSafe: true,
            category: "test");

        var client = new ScriptedChatClient().ThenCallTool("flaky_read", "{}").ThenText("重试完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.ToolMaxRetries = 1;
        options.ExtraTools.Add(flaky);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("读取", session);

        Assert(attempts == 2, $"只读工具应重试一次，实际尝试 {attempts} 次");
        Assert(response.Text == "重试完成", $"最终文本不符合预期：'{response.Text}'");
        Assert(response.Messages.Any(message => message.Role == ChatRole.Tool &&
               message.Contents.OfType<FunctionResultContent>().Any(content =>
                   content.Result.Contains("retry-ok", StringComparison.Ordinal))),
            "重试成功后应回填工具结果");
    }

}
