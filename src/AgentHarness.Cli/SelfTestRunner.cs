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

/// <summary>离线自测：覆盖工具循环、审批、路径安全、技能、MCP、会话持久化、压缩、流式。</summary>
internal static class SelfTestRunner
{
    private static readonly List<(string Name, bool Passed, string Detail)> Results = [];

    public static async Task<int> RunAsync(string repoRoot, IHarnessLogger logger)
    {
        Ansi.Line("== Agent Harness 自测（离线，无需模型密钥）==", ConsoleColor.Cyan);
        string workRoot = Path.Combine(Path.GetTempPath(), "agent-harness-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workRoot);
        Ansi.Line($"临时工作区：{workRoot}", ConsoleColor.DarkGray);

        try
        {
            await RunTestAsync("工具循环：模型 -> 工具 -> 结果回填 -> 最终回答", () => TestToolLoopAsync(workRoot, logger));
            await RunTestAsync("审批拒绝：写文件被策略拦截", () => TestApprovalDenyAsync(workRoot, logger));
            await RunTestAsync("审批允许：写文件成功落盘", () => TestApprovalApproveAsync(workRoot, logger));
            await RunTestAsync("路径安全：阻止逃逸工作区", () => TestPathEscapeAsync(workRoot, logger));
            await RunTestAsync("技能：渐进披露 + 资源读取 + 脚本执行", () => TestSkillsAsync(repoRoot, logger));
            await RunTestAsync("MCP：连接 / 工具 / 资源 / 提示词", () => TestMcpAsync(repoRoot, logger));
            await RunTestAsync("MCP 工具接入 Agent 循环", () => TestMcpInAgentAsync(repoRoot, workRoot, logger));
            await RunTestAsync("会话持久化：历史与待办状态恢复", () => TestSessionPersistenceAsync(workRoot, logger));
            await RunTestAsync("TodoProvider：Mock 驱动待办创建与状态注入", () => TestTodoAsync(workRoot, logger));
            await RunTestAsync("异步工具：run_skill_script 结果回填", () => TestAsyncToolAsync(repoRoot, workRoot, logger));
            await RunTestAsync("AgentModeProvider：plan 模式拦截写操作", () => TestAgentModeAsync(workRoot, logger));
            await RunTestAsync("历史压缩：超阈值自动裁剪", () => TestCompactionAsync(workRoot, logger));
            await RunTestAsync("流式输出：增量文本聚合", () => TestStreamingAsync(workRoot, logger));
            await RunTestAsync("运行中插话：末轮响应后到达仍追加一轮", () => TestInjectionAfterRoundAsync(workRoot, logger));
            await RunTestAsync("流式取消：已输出的部分回复写回历史", () => TestPartialStreamAsync(workRoot, logger));
            await RunTestAsync("配置 v2：多模型 / 多档案 / 工具过滤解析", () => TestConfigV2Async(workRoot, logger));
            await RunTestAsync("配置校验：非法 provider / 未知模型被拦截", () => TestConfigValidationAsync());
            await RunTestAsync("工具开关与过滤：写/删/时间/HTTP 可配置", () => TestToolTogglesAsync(workRoot, logger));
            await RunTestAsync("内联技能与技能白名单", () => TestInlineSkillsAsync(workRoot, logger));
            await RunTestAsync("技能导入：zip 包 -> 发现 -> 资源/脚本", () => TestSkillImportAsync(workRoot));
            await RunTestAsync("多智能体隔离：MCP none 与按档案选择", TestMcpIsolationAsync);
            await RunTestAsync("MCP 工具白/黑名单 + 资源/提示词工具化", () => TestMcpSelectionAsync(repoRoot, workRoot, logger));
            await RunTestAsync("MCP Streamable HTTP 传输", () => TestMcpHttpAsync(logger));
            await RunTestAsync("摘要压缩：移除旧消息并插入摘要", () => TestSummarizingCompactionAsync(workRoot, logger));
            await RunTestAsync("工具结果压缩：优先裁剪冗长结果", () => TestToolResultCompactionAsync(workRoot, logger));
            await RunTestAsync("运行中消息注入 + 事件", () => TestMessageInjectionAsync(workRoot, logger));
            await RunTestAsync("逐步检查点：每个步骤回调持久化", () => TestCheckpointAsync(workRoot, logger));
            await RunTestAsync("审批规则：允许/拒绝优先于模式 + 持久化", () => TestApprovalRulesAsync(workRoot, logger));
            await RunTestAsync("评测循环 LoopAgent：失败重试后放行", () => TestLoopAgentAsync(workRoot, logger));
            await RunTestAsync("档案初始 plan 模式：运行时拦截写操作", () => TestInitialPlanModeAsync(workRoot, logger));
            await RunTestAsync("Shell 允许命令 / HTTP 允许主机限制", () => TestToolGuardsAsync(workRoot, logger));
            await RunTestAsync("会话存储：file / memory 可配置", () => TestSessionStoreSelectionAsync(workRoot));
            await RunTestAsync("配置诊断 JSON：包含 agents 且无密钥", () => TestConfigJsonAsync());
            await RunTestAsync("数据库：建表 / 实体 CRUD / 事务 / 配置覆盖", () => TestDatabaseAsync(workRoot, repoRoot));
            await RunTestAsync("数据库：会话 store=database 写入与恢复", () => TestDatabaseSessionStoreAsync(workRoot));
            await RunTestAsync("配置：环境变量与 appsettings.{环境}.json 覆盖", () => TestConfigOverlayAsync(repoRoot));
            await RunTestAsync("配置：Ollama provider 默认模型 / baseUrl / 环境变量", TestOllamaConfigAsync);
            await RunTestAsync("模型 Provider 注册表：内置厂商 / 别名 / apiKeyEnv 密钥引用", TestModelProviderRegistryAsync);
            await RunTestAsync("插件加载：模型 / 工具 / MCP 传输 / 技能来源四类扩展点", () => TestPluginLoadingAsync(workRoot, logger));
            await RunTestAsync("技能文件浏览：文件树 / 内容预览 / 路径逃逸防护", () => TestSkillBrowserAsync(workRoot, logger));
            await RunTestAsync("MCP 传输注册表：内置 stdio/http 与未知传输拒绝", TestMcpTransportRegistryAsync);
            await RunTestAsync("模型档案入库：seed / 更新 / 默认切换 / Apply", () => TestModelDatabaseAsync(workRoot, repoRoot));
            await RunTestAsync("可观测性：运行事件写入 JSONL 审计日志", () => TestObservabilityAsync(workRoot, logger));
            await RunTestAsync("抽象契约：GetService / RunContext / 会话版本 / 状态键冲突", () => TestAgentContractsAsync(workRoot, logger));
            await RunTestAsync("压缩策略：上下文窗口钳制 + pipeline 组合", TestCompactionPipelineAsync);
            await RunTestAsync("遥测：OTLP/HTTP 批量导出 span", TestOtlpExportAsync);
            await RunTestAsync("认证与 RBAC：默认 admin / 强制改密 / 令牌失效 / 角色权限", () => TestAuthAsync(workRoot));
            await RunTestAsync("后台智能体：派生 / 并发 / 超时 / 取消 / 深度限制", () => TestBackgroundAgentsAsync(logger));
            await RunTestAsync("MCP 技能源：列表 / 正文 / 资源 / 脚本 / 降级", () => TestMcpSkillSourceAsync(repoRoot, logger));
            await RunTestAsync("类技能：注册 / 发现 / 插件程序集 / 审批一致", () => TestClassSkillsAsync(repoRoot, logger));
            await RunTestAsync("新功能配置校验：后台限制与 MCP 技能源", TestNewFeatureConfigAsync);
            await RunTestAsync("种子数据：空库 / 幂等 / 保留用户修改 / force 重置", () => TestSeedAsync(workRoot, repoRoot, logger));
            await RunTestAsync("种子分层：minimal / standard / demo / 损坏文件报错", () => TestSeedProfilesAsync(workRoot, repoRoot, logger));
            await RunTestAsync("代码种子：发现 / 幂等 / force / IgnoreUpdateSeed / 校验", () => TestCodeSeedsAsync(workRoot, repoRoot, logger));
            await RunTestAsync("SQL Server 映射静态审计：文本列/默认值/索引宽度", TestSqlServerMappingAsync);
            await RunTestAsync("SQL Server DDL 静态审计：默认值/对象名/约束名", TestSqlServerDdlAsync);
            await RunTestAsync("日志脱敏：JSON / 文本 / 查询串与截断", TestLogMaskingAsync);
            await RunTestAsync("日志中心：异步落库 / 过滤 / 分页 / 清理", () => TestLogStoreAsync(workRoot, logger));
            await RunTestAsync("日志配置：级别 / 队列 / 保留天数校验与覆盖", () => TestLogConfigAsync(repoRoot));
        }
        finally
        {
            try
            {
                Directory.Delete(workRoot, true);
            }
            catch (IOException)
            {
                // 临时目录清理失败可忽略。
            }
        }

        int passed = Results.Count(r => r.Passed);
        Ansi.Line($"\n结果：{passed}/{Results.Count} 通过", passed == Results.Count ? ConsoleColor.Green : ConsoleColor.Red);
        return passed == Results.Count ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
            Results.Add((name, true, string.Empty));
            Ansi.Line($"  ✓ {name}", ConsoleColor.Green);
        }
        catch (Exception ex)
        {
            Results.Add((name, false, ex.Message));
            Ansi.Line($"  ✗ {name}", ConsoleColor.Red);
            Ansi.Line($"    {ex.GetType().Name}: {ex.Message}", ConsoleColor.DarkRed);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static HarnessOptions BaseOptions(string workRoot, IToolApprovalPolicy approval, bool skills = false)
        => new()
        {
            WorkspaceRoot = workRoot,
            EnableSkills = skills,
            EnableMemory = false,
            EnableTodo = false,
            EnableHttpTool = false,
            EnableShellTool = false,
            ApprovalPolicy = approval,
        };

    private static FunctionCallContent Call(string toolName, object arguments)
    {
        string json = JsonSerializer.Serialize(arguments);
        return new FunctionCallContent("call_" + Guid.NewGuid().ToString("N")[..8], toolName, JsonDocument.Parse(json).RootElement.Clone(), json);
    }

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

    private static async Task TestSkillsAsync(string repoRoot, IHarnessLogger logger)
    {
        string skillsRoot = Path.Combine(repoRoot, "skills");
        AgentSkillsSource source = AgentSkillsSource.FromDirectories([skillsRoot], logger);
        Assert(source.Skills.Count > 0, $"未在 {skillsRoot} 发现技能");

        AgentSkill skill = source.Skills[0];
        var provider = new AgentSkillsProvider(source, new AgentSkillsProviderOptions { EnableScripts = true }, logger);
        var dummyAgent = new ChatClientAgent(new MockChatClient());
        var session = new AgentSession();

        AIContext context = await provider.InvokingAsync(new InvokingContext(dummyAgent, session, new AIContext()));
        List<AITool> tools = context.Tools?.ToList() ?? [];
        Assert(tools.Any(t => t.Name == "load_skill"), "应暴露 load_skill 工具");
        Assert(tools.Any(t => t.Name == "run_skill_script"), "应暴露 run_skill_script 工具");
        Assert(context.Instructions?.Contains(skill.Name, StringComparison.Ordinal) == true, "指令中应广告技能名");

        var invoker = new ToolInvoker(logger, new ToolInvokerOptions());
        var approval = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll);

        FunctionResultContent loaded = await invoker.InvokeAsync(
            Call("load_skill", new { name = skill.Name }), tools, session, NullAgentEventSink.Instance, approval);
        Assert(!loaded.IsError && loaded.Result.Contains("<skill", StringComparison.Ordinal), $"加载技能失败：{loaded.Result}");

        if (skill.Resources.Count > 0)
        {
            FunctionResultContent resource = await invoker.InvokeAsync(
                Call("read_skill_resource", new { skill = skill.Name, path = skill.Resources[0] }),
                tools, session, NullAgentEventSink.Instance, approval);
            Assert(!resource.IsError && resource.Result.Length > 0, "读取技能资源失败");
        }

        if (skill.Scripts.Count > 0 && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            FunctionResultContent script = await invoker.InvokeAsync(
                Call("run_skill_script", new { skill = skill.Name, script = skill.Scripts[0] }),
                tools, session, NullAgentEventSink.Instance, approval);
            Assert(!script.IsError, $"技能脚本执行失败：{script.Result}");
            Assert(script.Result.Contains("exit_code=0", StringComparison.Ordinal), $"脚本应成功退出：{script.Result}");
        }
    }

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

    private static async Task TestSessionPersistenceAsync(string workRoot, IHarnessLogger logger)
    {
        var store = new FileAgentSessionStore(Path.Combine(workRoot, "sessions"));
        var client = new ScriptedChatClient()
            .ThenCallTool("todos_add", """{"items":["整理需求","实现功能"]}""")
            .ThenText("已记录待办");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableTodo = true;

        AgentSession session;
        await using (HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger))
        {
            session = await runtime.Agent.CreateSessionAsync();
            await runtime.Agent.RunAsync("列个待办", session);
        }

        var provider = new TodoProvider();
        Assert(provider.GetItems(session).Count == 2, "待办应有 2 条");
        await store.SaveAsync(session);

        AgentSession? loaded = await store.LoadAsync(session.SessionId);
        Assert(loaded is not null, "会话应能重新加载");
        Assert(loaded!.ChatHistory.Count == session.ChatHistory.Count, "历史消息数应一致");
        Assert(provider.GetItems(loaded).Count == 2, "待办状态应随会话恢复");

        IReadOnlyList<SessionSummary> list = await store.ListAsync();
        Assert(list.Any(s => s.SessionId == session.SessionId), "会话列表应包含刚保存的会话");
    }

    private static async Task TestTodoAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new MockChatClient();
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableTodo = true;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("帮我列个待办", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null, "应产生工具结果");
        Assert(!result!.IsError, $"待办工具不应失败：{result.Result}");
        Assert(result.Result.Contains("分析需求", StringComparison.Ordinal), $"待办内容缺失：{result.Result}");
        Assert(new TodoProvider().GetItems(session).Count == 2, "会话状态应记录 2 条待办");
    }

    private static async Task TestAsyncToolAsync(string repoRoot, string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTool(
                "run_skill_script",
                JsonSerializer.Serialize(new
                {
                    skill = "workspace-inspector",
                    script = "scripts/smoke.sh",
                    arguments = workRoot,
                }))
            .ThenText("脚本完成");

        HarnessOptions options = BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll), skills: true);
        options.SkillPaths.Add(Path.Combine(repoRoot, "skills"));

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("运行技能脚本", session);

        FunctionResultContent? result = response.Messages.SelectMany(m => m.FunctionResults).FirstOrDefault();
        Assert(result is not null && !result.IsError, $"脚本工具执行失败：{result?.Result}");
        Assert(result!.Result.Contains("OK workspace-inspector", StringComparison.Ordinal), $"脚本输出缺失：{result.Result}");
        Assert(!result.Result.Contains("Task`1", StringComparison.Ordinal), "异步工具结果未被等待：" + result.Result);
        Assert(response.Text == "脚本完成", $"最终文本不符合预期：{response.Text}");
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

    private static async Task TestCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var session = new AgentSession();
        for (int i = 0; i < 24; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('x', 400)));
        }

        int initialTokens = session.EstimateTokenCount();
        var client = new ScriptedChatClient().ThenText("完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionTokenBudget = 800;
        options.EnableSkills = false;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        await runtime.Agent.RunAsync("继续", session);

        Assert(session.EstimateTokenCount() < initialTokens, "压缩后 token 估算应下降");
        Assert(session.ChatHistory.Count < 26, $"压缩后消息数应下降，实际 {session.ChatHistory.Count}");
    }

    private static async Task TestStreamingAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("流式增量输出");
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools), logger);

        AgentSession session = await runtime.Agent.CreateSessionAsync();
        var sb = new StringBuilder();
        await foreach (AgentResponseUpdate update in runtime.Agent.RunStreamingAsync([ChatMessage.User("你好")], session))
        {
            sb.Append(update.Text);
        }

        Assert(sb.ToString().Contains("流式增量输出", StringComparison.Ordinal), $"流式输出不符合预期：{sb}");
        Assert(session.ChatHistory.Count == 2, $"流式运行后历史应为 2 条，实际 {session.ChatHistory.Count}");
    }

    private static async Task TestInjectionAfterRoundAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenText("第一段").ThenText("已回应插话");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableSkills = false;
        options.EnableCompaction = false;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = new AgentSession { SessionId = "inject-after-round" };
        int polls = 0;
        var runOptions = new AgentRunOptions
        {
            // 第一次轮询为空；末轮模型响应后再轮询时注入一条消息。
            MessageProvider = () => ++polls == 2 ? [ChatMessage.User("迟到的插话")] : [],
        };

        await runtime.Agent.RunAsync("开始", session, runOptions);

        Assert(client.Requests.Count == 2, $"末轮插话应追加一轮模型调用，实际 {client.Requests.Count} 次");
        Assert(session.ChatHistory.Any(m =>
                m.Role == ChatRole.User && m.Text.Contains("迟到的插话", StringComparison.Ordinal)),
            "插话消息应写入会话历史");
        Assert(session.ChatHistory.Any(m =>
                m.Role == ChatRole.Assistant && m.Text.Contains("已回应插话", StringComparison.Ordinal)),
            "第二轮模型回复应写入会话历史");
    }

    private static async Task TestPartialStreamAsync(string workRoot, IHarnessLogger logger)
    {
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            new PartialStreamingChatClient(), BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools), logger);

        var session = new AgentSession { SessionId = "partial-stream" };
        using var cts = new CancellationTokenSource();
        bool cancelled = false;
        try
        {
            await foreach (AgentResponseUpdate update in runtime.Agent
                .RunStreamingAsync([ChatMessage.User("打个招呼")], session, null, cts.Token))
            {
                if (update.Text.Length > 0)
                {
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Assert(cancelled, "取消应向上传播，而不是被吞掉");
        Assert(session.ChatHistory.Any(m =>
                m.Role == ChatRole.Assistant && m.Text.Contains("部分回复", StringComparison.Ordinal)),
            "取消后应保留已输出的部分回复");
    }

    private static async Task TestConfigV2Async(string workRoot, IHarnessLogger logger)    {
        string directory = Path.Combine(workRoot, "cfg-v2");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "appsettings.json");

        await File.WriteAllTextAsync(file, """
            {
              "version": 2,
              "model": { "provider": "mock", "model": "mock-default" },
              "models": {
                "alt": { "provider": "mock", "model": "mock-alt", "description": "备用模型" }
              },
              "agent": { "name": "Base", "maxIterations": 5, "tools": { "include": [], "exclude": [] } },
              "defaultAgent": "default",
              "agents": {
                "reader": {
                  "name": "Reader",
                  "model": "alt",
                  "mode": "plan",
                  "maxToolCalls": 7,
                  "tools": { "include": ["read_file", "now"], "exclude": ["write_file"], "excludeCategories": ["shell"] }
                }
              },
              "tools": {
                "workspaceRoot": "ws",
                "file": { "enabled": true, "enableWrite": false, "enableDelete": false }
              },
              "sessions": { "store": "memory" },
              "mcpServers": []
            }
            """);

        HarnessConfig config = ConfigLoader.Load(file, directory);
        Assert(config.Version == 2, "配置版本应为 2");
        Assert(config.Models.ContainsKey("alt"), "应解析出备用模型档案");

        ResolvedProfile reader = AgentProfileResolver.Resolve(config, "reader");
        Assert(reader.Id == "reader", "应解析 reader 档案");
        Assert(reader.Agent.Name == "Reader", $"档案名称应为 Reader，实际 {reader.Agent.Name}");
        Assert(reader.Model.Model == "mock-alt", $"档案应引用 alt 模型，实际 {reader.Model.Model}");
        Assert(reader.Agent.Mode == "plan", "档案模式应为 plan");
        Assert(reader.Agent.MaxToolCalls == 7, "档案应覆盖 maxToolCalls");

        HarnessOptions options = HarnessRuntimeBuilder.BuildOptions(reader);
        Assert(!options.EnableFileWriteTools, "全局 file.enableWrite=false 应生效");
        Assert(!options.EnableFileDeleteTools, "全局 file.enableDelete=false 应生效");
        Assert(options.ToolFilter is not null, "档案工具白名单应生成过滤器");

        var fileTools = new FileSystemTools(workRoot).CreateTools();
        AITool write = fileTools.First(t => t.Name == "write_file");
        AITool read = fileTools.First(t => t.Name == "read_file");
        AITool listDir = fileTools.First(t => t.Name == "list_directory");
        Assert(!options.ToolFilter!(write), "write_file 应被档案过滤");
        Assert(options.ToolFilter!(read), "read_file 应在白名单内");
        Assert(!options.ToolFilter!(listDir), "list_directory 不在白名单内应被过滤");

        ResolvedProfile defaultProfile = AgentProfileResolver.Resolve(config, null);
        Assert(defaultProfile.Id == "default", "未指定档案时应使用 default");
        Assert(defaultProfile.Model.Model == "mock-default", "default 档案应使用根模型配置");
    }

    private static Task TestConfigValidationAsync()
    {
        var badProvider = new HarnessConfig();
        badProvider.Model.Provider = "bogus";
        badProvider.Model.BaseUrl = "not-a-url";
        ConfigValidationResult result = ConfigValidator.Validate(badProvider, Directory.GetCurrentDirectory());
        Assert(result.Errors.Any(e => e.Contains("provider", StringComparison.Ordinal)), "应报告非法 provider");
        Assert(result.Errors.Any(e => e.Contains("baseUrl", StringComparison.Ordinal)), "应报告非法 baseUrl");

        var missingModel = new HarnessConfig();
        missingModel.Agents["x"] = new AgentProfileSettings { Model = "missing" };
        ConfigValidationResult result2 = ConfigValidator.Validate(missingModel, Directory.GetCurrentDirectory());
        Assert(result2.Errors.Any(e => e.Contains("不存在的模型档案", StringComparison.Ordinal)), "应报告未知模型引用");

        var badCompaction = new HarnessConfig();
        badCompaction.Compaction.Strategy = "pipeline";
        badCompaction.Compaction.Pipeline.Add("bogus");
        badCompaction.Compaction.ContextWindowTokens = 100;
        badCompaction.Compaction.ReserveTokens = 2048;
        ConfigValidationResult result3 = ConfigValidator.Validate(badCompaction, Directory.GetCurrentDirectory());
        Assert(result3.Errors.Any(e => e.Contains("compaction.pipeline", StringComparison.Ordinal)), "应报告非法 pipeline 子策略");
        Assert(result3.Errors.Any(e => e.Contains("contextWindowTokens", StringComparison.Ordinal)), "应报告上下文窗口预算不足");

        return Task.CompletedTask;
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

    private static async Task TestInlineSkillsAsync(string workRoot, IHarnessLogger logger)
    {
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools, skills: true);
        options.SkillPaths.Add(Path.Combine(workRoot, "no-skills"));
        options.InlineSkills.Add(new InlineSkillDefinition
        {
            Name = "inline-note",
            Description = "内联技能测试",
            Body = "这是来自配置的内联技能正文。",
        });
        options.InlineSkills.Add(new InlineSkillDefinition
        {
            Name = "other-skill",
            Description = "应被白名单排除",
            Body = "不会出现。",
        });
        options.SkillInclude.Add("inline-*");

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(new MockChatClient(), options, logger);
        Assert(runtime.Skills.Count == 1, $"白名单后应只有 1 个技能，实际 {runtime.Skills.Count}");
        Assert(runtime.Skills[0].Name == "inline-note", $"技能名称应为 inline-note，实际 {runtime.Skills[0].Name}");
        Assert(runtime.Skills[0].Body.Contains("内联技能正文", StringComparison.Ordinal), "内联技能正文应保留");
    }

    /// <summary>zip 导入开源技能格式：解压到 skills/imported 后可被扫描发现，资源与脚本分类正确。</summary>
    private static Task TestSkillImportAsync(string workRoot)
    {
        string fixtureRoot = Path.Combine(workRoot, "skill-fixture");
        string skillDir = Path.Combine(fixtureRoot, "demo-skill");
        Directory.CreateDirectory(Path.Combine(skillDir, "scripts"));
        Directory.CreateDirectory(Path.Combine(skillDir, "references"));
        File.WriteAllText(
            Path.Combine(skillDir, "SKILL.md"),
            "---\nname: imported-demo\ndescription: 导入链路测试技能\nlicense: MIT\n---\n\n# Imported Demo\n\n正文。\n");
        File.WriteAllText(Path.Combine(skillDir, "references", "note.md"), "# 参考\n\n资源内容。\n");
        File.WriteAllText(Path.Combine(skillDir, "scripts", "hello.py"), "print('hello from skill')\n");

        string zipPath = Path.Combine(workRoot, "skill-package.zip");
        ZipFile.CreateFromDirectory(fixtureRoot, zipPath, CompressionLevel.Fastest, includeBaseDirectory: false);

        var config = new HarnessConfig
        {
            Skills = new SkillsSettings { Paths = [Path.Combine(workRoot, "skills-root")] },
        };

        using (FileStream stream = File.OpenRead(zipPath))
        {
            SkillImportResult result = SkillImporter.ImportZip(stream, workRoot, config);
            Assert(result.Imported.Count == 1 && result.Imported[0] == "imported-demo",
                $"应导入 imported-demo，实际 [{string.Join(",", result.Imported)}]");
        }

        string importRoot = SkillImporter.ResolveImportRoot(config, workRoot);
        Assert(File.Exists(Path.Combine(importRoot, "imported-demo", "SKILL.md")), "导入后应存在 SKILL.md");

        AgentSkillsSource source = AgentSkillsSource.FromDirectories([Path.Combine(workRoot, "skills-root")]);
        AgentSkill? skill = source.Find("imported-demo");
        Assert(skill is not null, "导入的技能应被扫描发现");
        Assert(skill!.Resources.Contains("references/note.md"), $"资源列表不正确：{string.Join(",", skill.Resources)}");
        Assert(skill.Scripts.Contains("scripts/hello.py"), $"脚本列表不正确：{string.Join(",", skill.Scripts)}");

        // zip 路径逃逸必须被拒绝。
        string evilZip = Path.Combine(workRoot, "evil.zip");
        using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            using StreamWriter writer = new(archive.CreateEntry("../evil.txt").Open());
            writer.Write("evil");
        }

        bool rejected = false;
        try
        {
            using FileStream stream = File.OpenRead(evilZip);
            SkillImporter.ImportZip(stream, workRoot, config);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }

        Assert(rejected, "包含 ../ 的 zip 应被拒绝");
        return Task.CompletedTask;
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

    private static async Task TestSummarizingCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var session = new AgentSession();
        for (int i = 0; i < 30; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('y', 400)));
        }

        var client = new ScriptedChatClient().ThenText("完成").ThenText("摘要：用户正在进行压缩测试。");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionStrategy = CompactionStrategies.Summarize;
        options.CompactionTokenBudget = 800;
        options.MinRetainedMessages = 4;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        await runtime.Agent.RunAsync("继续", session);

        Assert(session.ChatHistory.Count > 0, "压缩后历史不应为空");
        Assert(session.ChatHistory[0].Role == ChatRole.System, "摘要应以 system 消息插入开头");
        Assert(session.ChatHistory[0].Text.Contains("摘要", StringComparison.Ordinal), $"摘要内容缺失：{session.ChatHistory[0].Text}");
        Assert(session.ChatHistory.Count <= 10, $"摘要压缩后消息数应明显下降，实际 {session.ChatHistory.Count}");
    }

    private static async Task TestToolResultCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var session = new AgentSession();
        session.ChatHistory.Add(ChatMessage.User("查看长结果"));
        var toolMessage = new ChatMessage(ChatRole.Tool);
        toolMessage.Contents.Add(new FunctionResultContent("call_long", "read_file", new string('z', 5000)));
        session.ChatHistory.Add(toolMessage);

        var client = new ScriptedChatClient().ThenText("完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.CompactionStrategy = CompactionStrategies.ToolResults;
        options.CompactionTokenBudget = 2000;
        options.MinRetainedMessages = 2;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        await runtime.Agent.RunAsync("继续", session);

        bool compacted = session.ChatHistory
            .SelectMany(m => m.FunctionResults)
            .Any(r => r.Result.Contains("工具结果已压缩", StringComparison.Ordinal));
        Assert(compacted, "冗长工具结果应被压缩并留下标记");
    }

    private static async Task TestMessageInjectionAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("now", "{}").ThenText("时间已获取");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableMessageInjection = true;

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = await runtime.Agent.CreateSessionAsync();

        bool served = false;
        var events = new List<AgentEvent>();
        var runOptions = new AgentRunOptions
        {
            EventSink = new DelegateAgentEventSink(events.Add),
            MessageProvider = () =>
            {
                if (served)
                {
                    return [];
                }

                served = true;
                return [ChatMessage.User("补充：只需要时间")];
            },
        };

        await runtime.Agent.RunAsync([ChatMessage.User("现在几点")], session, runOptions);

        Assert(events.OfType<MessageInjectedEvent>().Any(e => e.Text.Contains("补充", StringComparison.Ordinal)), "应发出 MessageInjectedEvent");
        Assert(session.ChatHistory.Any(m => m.Role == ChatRole.User && m.Text.Contains("补充", StringComparison.Ordinal)), "注入消息应写入会话历史");
    }

    private static async Task TestCheckpointAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient().ThenCallTool("now", "{}").ThenText("完成");
        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        var session = await runtime.Agent.CreateSessionAsync();

        int checkpoints = 0;
        var runOptions = new AgentRunOptions
        {
            CheckpointAsync = (_, _) =>
            {
                checkpoints++;
                return Task.CompletedTask;
            },
        };

        await runtime.Agent.RunAsync("检查点测试", session, runOptions);
        Assert(checkpoints >= 3, $"应至少触发 3 次检查点，实际 {checkpoints}");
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

        var time = new TimeTools(new TimeToolsOptions { DefaultTimezone = "America/New_York" });
        string now = time.Now();
        Assert(now.Contains("America/New_York", StringComparison.Ordinal), $"默认时区应生效：{now}");
    }

    private static Task TestSessionStoreSelectionAsync(string workRoot)
    {
        var config = new HarnessConfig();
        config.Sessions.Store = "memory";
        Assert(HarnessRuntimeBuilder.CreateSessionStore(config, null) is InMemoryAgentSessionStore, "store=memory 应使用内存存储");

        config.Sessions.Store = "file";
        config.Sessions.Directory = Path.Combine(workRoot, "store-file");
        Assert(HarnessRuntimeBuilder.CreateSessionStore(config, null) is FileAgentSessionStore, "store=file 应使用文件存储");

        return Task.CompletedTask;
    }

    private static Task TestConfigJsonAsync()
    {
        var config = new HarnessConfig();
        config.Agents["demo"] = new AgentProfileSettings { Name = "Demo" };
        config.Model.Provider = "mock";

        string json = ConfigLoader.ToJson(config);
        Assert(json.Contains("\"agents\"", StringComparison.Ordinal), "诊断 JSON 应包含 agents");
        Assert(json.Contains("\"provider\"", StringComparison.Ordinal), "诊断 JSON 应包含模型 provider");
        Assert(!json.Contains("apiKey", StringComparison.OrdinalIgnoreCase), "诊断 JSON 不应包含密钥字段");
        return Task.CompletedTask;
    }

    private static async Task TestDatabaseAsync(string workRoot, string repoRoot)
    {
        string directory = Path.Combine(workRoot, "db-config");
        Directory.CreateDirectory(directory);
        var options = new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = "Data Source=config-test.db",
            AutoMigrate = true,
            SeedFromConfig = true,
        };

        using HarnessDatabase database = HarnessDatabase.Create(options, directory);
        database.Initialize();

        var agents = new AgentConfigRepository(database);
        var tools = new ToolConfigRepository(database);

        var agent = new AgentConfigEntity
        {
            Id = "db-test",
            Name = "数据库测试",
            Model = "default",
            Mode = "execute",
            ToolsJson = "{}",
            SkillsJson = "{}",
            McpServersJson = "[]",
        };
        await agents.InsertAsync(agent);
        Assert(await agents.ExistsAsync("db-test"), "插入智能体后应能查询到");
        agent.Name = "数据库测试（已改名）";
        await agents.UpdateAsync(agent);
        Assert((await agents.FindAsync("db-test"))?.Name == "数据库测试（已改名）", "更新智能体应生效");

        await tools.InsertAsync(new ToolConfigEntity
        {
            Name = "db-tool",
            Kind = "tool",
            Category = "general",
            Enabled = false,
            SettingsJson = "{}",
        });
        Assert((await tools.FindAsync("db-tool"))?.Enabled == false, "插入工具开关应可读取");

        TransactionProbeResult probe = await database.RunTransactionProbeAsync();
        Assert(probe.RolledBack, "事务回滚后不应留下数据");
        Assert(probe.Committed, "事务提交后应能读到数据");

        HarnessConfig source = ConfigLoader.Load(null, repoRoot, validate: false);
        source.Tools.EnableShellTool = true;
        source.Tools.Shell.Enabled = true;
        await DatabaseConfigStore.SeedAsync(database, source, repoRoot);
        Assert(await agents.CountAsync() >= 4, "seed 应写入默认与命名智能体");

        ToolConfigEntity? shell = await tools.FindAsync("shell");
        Assert(shell is not null, "seed 应写入 shell 模块");
        shell!.Enabled = false;
        await tools.UpdateAsync(shell);

        HarnessConfig target = ConfigLoader.Load(null, repoRoot, validate: false);
        target.Tools.EnableShellTool = true;
        await DatabaseConfigStore.ApplyAsync(database, target, repoRoot);
        Assert(!target.Tools.Shell.Enabled && !target.Tools.EnableShellTool, "数据库中的工具开关应覆盖 appsettings");
        Assert(target.Agents.Count >= 4, "数据库中的智能体应覆盖 appsettings");

        await agents.DeleteAsync("db-test");
        Assert(!await agents.ExistsAsync("db-test"), "删除智能体后不应再查询到");
    }

    private static async Task TestDatabaseSessionStoreAsync(string workRoot)
    {
        string directory = Path.Combine(workRoot, "db-session");
        Directory.CreateDirectory(directory);
        using HarnessDatabase database = HarnessDatabase.Create(new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = "Data Source=session-test.db",
            AutoMigrate = true,
        }, directory);
        database.Initialize();

        var store = new SqlSugarAgentSessionStore(database);
        var session = new AgentSession { SessionId = "db-session-test" };
        session.ChatHistory.Add(ChatMessage.User("数据库会话持久化测试"));
        await store.SaveAsync(session);

        AgentSession? loaded = await store.LoadAsync("db-session-test");
        Assert(loaded is not null && loaded.ChatHistory.Count == 1, "会话应能从数据库恢复");
        Assert(loaded!.ChatHistory[0].Text.Contains("数据库会话", StringComparison.Ordinal), "会话内容应保持一致");

        IReadOnlyList<SessionSummary> list = await store.ListAsync();
        Assert(list.Any(item => item.SessionId == "db-session-test"), "会话列表应包含数据库中的会话");

        Assert(await store.DeleteAsync("db-session-test"), "删除会话应返回 true");
        Assert(await store.LoadAsync("db-session-test") is null, "删除后不应再读到会话");
    }

    private static Task TestConfigOverlayAsync(string repoRoot)
    {
        string? oldTitle = Environment.GetEnvironmentVariable("HARNESS_CFG__Web__Title");
        string? oldEnvironment = Environment.GetEnvironmentVariable("HARNESS_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("HARNESS_CFG__Web__Title", "环境变量覆盖标题");
            HarnessConfig envConfig = ConfigLoader.Load(null, repoRoot, validate: false);
            Assert(envConfig.Web.Title == "环境变量覆盖标题", "HARNESS_CFG__* 应覆盖 appsettings 标量");

            Environment.SetEnvironmentVariable("HARNESS_CFG__Web__Title", null);
            Environment.SetEnvironmentVariable("HARNESS_ENVIRONMENT", "Development");
            HarnessConfig devConfig = ConfigLoader.Load(null, repoRoot, validate: false);
            Assert(devConfig.Web.Title.Contains("Development", StringComparison.Ordinal),
                "appsettings.{环境}.json 应覆盖基础配置");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_CFG__Web__Title", oldTitle);
            Environment.SetEnvironmentVariable("HARNESS_ENVIRONMENT", oldEnvironment);
        }

        return Task.CompletedTask;
    }

    private static Task TestOllamaConfigAsync()
    {
        string[] names =
        [
            "HARNESS_MODEL_PROVIDER", "HARNESS_MODEL", "HARNESS_BASE_URL",
            "HARNESS_OLLAMA_MODEL", "HARNESS_OLLAMA_BASE_URL",
            "OLLAMA_MODEL", "OLLAMA_BASE_URL", "OLLAMA_HOST", "OLLAMA_API_KEY",
            "HARNESS_API_KEY", "OPENAI_API_KEY", "DEEPSEEK_API_KEY", "AZURE_OPENAI_API_KEY",
        ];
        Dictionary<string, string?> previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);

        try
        {
            foreach (string name in names)
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            var settings = new ModelSettings
            {
                Provider = "ollama",
                Model = "gpt-4o-mini",
                BaseUrl = "https://api.openai.com/v1",
            };

            ModelConnection local = ConfigLoader.ResolveModel(settings);
            Assert(local.Provider == "ollama", "provider 应归一化为 ollama");
            Assert(local.Model == "llama3.2", $"Ollama 默认模型应为 llama3.2，实际 {local.Model}");
            Assert(local.BaseUrl == "http://localhost:11434/v1", $"Ollama 默认地址错误：{local.BaseUrl}");
            Assert(!local.HasCredentials, "Ollama 默认不应要求 API Key");
            Assert(settings.BaseUrl.Contains("api.openai.com", StringComparison.Ordinal),
                "ResolveModel 不应修改调用方的配置对象");

            Environment.SetEnvironmentVariable("OLLAMA_HOST", "192.168.1.50:11434");
            ModelConnection remote = ConfigLoader.ResolveModel(new ModelSettings { Provider = "ollama" });
            Assert(remote.BaseUrl == "http://192.168.1.50:11434/v1", $"OLLAMA_HOST 解析错误：{remote.BaseUrl}");

            Environment.SetEnvironmentVariable("OLLAMA_HOST", null);
            Environment.SetEnvironmentVariable("HARNESS_OLLAMA_MODEL", "qwen2.5:7b");
            Environment.SetEnvironmentVariable("HARNESS_OLLAMA_BASE_URL", "http://127.0.0.1:11435");
            ModelConnection overridden = ConfigLoader.ResolveModel(new ModelSettings { Provider = "ollama" });
            Assert(overridden.Model == "qwen2.5:7b", $"HARNESS_OLLAMA_MODEL 未生效：{overridden.Model}");
            Assert(overridden.BaseUrl == "http://127.0.0.1:11435/v1", $"HARNESS_OLLAMA_BASE_URL 未补 /v1：{overridden.BaseUrl}");

            var config = new HarnessConfig
            {
                Model = new ModelSettings
                {
                    Provider = "ollama",
                    Model = "llama3.2",
                    BaseUrl = "http://localhost:11434/v1",
                },
            };
            ConfigValidationResult validation = ConfigValidator.Validate(config, Directory.GetCurrentDirectory());
            Assert(!validation.Errors.Any(error => error.Contains("provider", StringComparison.OrdinalIgnoreCase)),
                "ollama 应被识别为合法 provider");
        }
        finally
        {
            foreach ((string name, string? value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        return Task.CompletedTask;
    }

    private static Task TestModelProviderRegistryAsync()
    {
        List<string> names = ModelProviderRegistry.List().Select(item => item.Name).ToList();
        foreach (string expected in new[] { "openai", "azure-openai", "deepseek", "ollama", "mock" })
        {
            Assert(names.Contains(expected), $"内置 provider 缺少 {expected}。");
        }

        Assert(ModelProviderRegistry.IsKnown("openai-compatible"), "别名 openai-compatible 应可用。");
        Assert(ModelProviderRegistry.TryGet("azure", out IModelProviderFactory azure) && azure.Name == "azure-openai",
            "别名 azure 应映射到 azure-openai。");

        string envName = "HARNESS_SELFTEST_KEY_" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        string? previous = Environment.GetEnvironmentVariable(envName);
        Environment.SetEnvironmentVariable(envName, "sk-selftest");
        try
        {
            var settings = new ModelSettings
            {
                Provider = "deepseek",
                Model = "deepseek-chat",
                BaseUrl = "https://api.openai.com/v1",
                ApiKeyEnv = envName,
            };
            ModelConnection connection = ConfigLoader.ResolveModel(settings);
            Assert(connection.ApiKey == "sk-selftest", "apiKeyEnv 应解析到对应环境变量。");
            Assert(connection.ApiKeySource == envName, $"密钥来源应为 {envName}，实际 {connection.ApiKeySource}。");
            Assert(connection.BaseUrl == "https://api.deepseek.com/v1", $"DeepSeek BaseUrl 应被规范化，实际 {connection.BaseUrl}。");

            var invalid = new HarnessConfig();
            invalid.Model.Provider = "not-a-provider";
            ConfigValidationResult result = ConfigValidator.Validate(invalid, Path.GetTempPath());
            Assert(result.Errors.Any(error => error.Contains("provider", StringComparison.OrdinalIgnoreCase)),
                "未知 provider 应被配置校验拦截。");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, previous);
        }

        return Task.CompletedTask;
    }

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

    private static async Task TestSkillBrowserAsync(string workRoot, IHarnessLogger logger)
    {
        string root = Path.Combine(workRoot, "browse-skill");
        Directory.CreateDirectory(Path.Combine(root, "references"));
        Directory.CreateDirectory(Path.Combine(root, "scripts"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "SKILL.md"),
            "---\nname: browse-skill\ndescription: 浏览测试\n---\n# 正文\n");
        await File.WriteAllTextAsync(Path.Combine(root, "references", "checklist.md"), "# 检查清单\n- A\n");
        await File.WriteAllTextAsync(Path.Combine(root, "scripts", "run.sh"), "echo hi\n");
        await File.WriteAllTextAsync(Path.Combine(workRoot, "secret.txt"), "TOP SECRET");

        AgentSkill skill = AgentSkillsSource.LoadSkill(Path.Combine(root, "SKILL.md"));
        SkillFileNode tree = SkillBrowser.BuildTree(skill);
        Assert(tree.Children.Any(node => node.Name == "SKILL.md" && node.Type == "file"), "文件树应包含 SKILL.md。");
        SkillFileNode references = tree.Children.Single(node => node.Name == "references");
        Assert(references.Children.Any(node => node.Path == "references/checklist.md"), "文件树应包含 references/checklist.md。");
        Assert(tree.Children.Any(node => node.Name == "scripts" && node.Type == "directory"), "文件树应包含 scripts 目录。");

        SkillFileContent content = SkillBrowser.ReadFile(skill, "references/checklist.md");
        Assert(content.Content.Contains("检查清单"), "文件内容应可读取。");
        Assert(content.Language == "markdown", $"语言识别错误：{content.Language}。");

        foreach (string invalidPath in new[] { "../secret.txt", "references/../../secret.txt", "/etc/passwd" })
        {
            bool rejected = false;
            try
            {
                SkillBrowser.ReadFile(skill, invalidPath);
            }
            catch (ArgumentException)
            {
                rejected = true;
            }

            Assert(rejected, $"路径 '{invalidPath}' 应被拒绝。");
        }

        AgentSkill inline = AgentSkillsSource.CreateInlineSkill(new InlineSkillDefinition
        {
            Name = "inline-browse",
            Description = "内联",
            Body = "# 内联正文",
        });
        SkillFileContent inlineContent = SkillBrowser.ReadFile(inline, "SKILL.md");
        Assert(inlineContent.Content == "# 内联正文", "内联技能应返回配置正文。");
        Assert(SkillBrowser.BuildTree(inline).Children.Single().Path == "SKILL.md", "内联技能应只有虚拟 SKILL.md。");

        // 符号链接防护：指向技能目录之外的目录/文件不能出现在文件树中，读取链接文件也必须被拒绝。
        bool symlinkSupported = true;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "linked-outside"), workRoot);
            File.CreateSymbolicLink(Path.Combine(root, "secret-link.txt"), Path.Combine(workRoot, "secret.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            symlinkSupported = false;
        }

        if (symlinkSupported)
        {
            SkillFileNode linkedTree = SkillBrowser.BuildTree(skill);
            Assert(
                linkedTree.Children.All(node => node.Name != "linked-outside" && node.Name != "secret-link.txt"),
                "符号链接不应出现在技能文件树中。");

            bool linkReadRejected = false;
            try
            {
                SkillBrowser.ReadFile(skill, "secret-link.txt");
            }
            catch (ArgumentException)
            {
                linkReadRejected = true;
            }

            Assert(linkReadRejected, "读取符号链接文件应被拒绝。");
        }

        _ = logger;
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

    private static async Task TestModelDatabaseAsync(string workRoot, string repoRoot)
    {
        string dbPath = Path.Combine(workRoot, "models-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        using var database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Provider = "sqlite",
                ConnectionString = $"Data Source={dbPath}",
                AutoMigrate = true,
                SeedFromConfig = true,
            },
            workRoot,
            message => Console.Error.WriteLine(message));
        database.Initialize();

        var config = new HarnessConfig
        {
            Model = new ModelSettings
            {
                Provider = "openai",
                Model = "gpt-4o-mini",
                BaseUrl = "https://api.openai.com/v1",
                ApiKeyEnv = "TEST_OPENAI_KEY",
            },
        };
        config.Models["local"] = new ModelSettings
        {
            Provider = "ollama",
            Model = "llama3.2",
            BaseUrl = "http://localhost:11434/v1",
        };

        await DatabaseConfigStore.SeedAsync(database, config, repoRoot);
        var repo = new ModelConfigRepository(database);
        ModelConfigEntity? defaultRow = await repo.FindAsync("default");
        Assert(defaultRow is not null && defaultRow.IsDefault, "default 模型档案应被 seed 并标记默认。");
        Assert(defaultRow!.ApiKeyEnv == "OPENAI_API_KEY", "apiKeyEnv 应随声明式种子文件入库。");
        Assert(await repo.FindAsync("ollama") is { Provider: "ollama" }, "平台层模型档案应被 seed。");

        defaultRow.Provider = "deepseek";
        defaultRow.Model = "deepseek-chat";
        defaultRow.BaseUrl = "https://api.deepseek.com/v1";
        defaultRow.ApiKeyEnv = "TEST_DEEPSEEK_KEY";
        await repo.UpdateAsync(defaultRow);

        var applied = new HarnessConfig();
        await DatabaseConfigStore.ApplyAsync(database, applied, workRoot);
        Assert(applied.Model.Provider == "deepseek", "数据库应覆盖根模型。");
        Assert(applied.Model.ApiKeyEnv == "TEST_DEEPSEEK_KEY", "数据库应覆盖密钥引用。");
        Assert(applied.Models.ContainsKey("ollama") && !applied.Models.ContainsKey("default"), "模型档案映射错误。");

        await repo.SetDefaultAsync("ollama");
        var applied2 = new HarnessConfig();
        await DatabaseConfigStore.ApplyAsync(database, applied2, workRoot);
        Assert(applied2.Model.Provider == "ollama", "切换默认后根模型应指向 ollama。");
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

    private static async Task TestCompactionPipelineAsync()
    {
        var session = new AgentSession();
        for (int i = 0; i < 30; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('x', 300)));
        }

        var contextWindow = new ContextWindowCompactionStrategy(
            new SlidingWindowCompactionStrategy(),
            contextWindowTokens: 3000,
            maxOutputTokens: 500,
            reserveTokens: 500);
        Assert(contextWindow.EffectiveBudget == 2000,
            $"窗口预算应为 3000-500-500=2000，实际 {contextWindow.EffectiveBudget}");

        CompactionOutcome outcome = await contextWindow.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences { TokenBudget = 1_000_000, MinRetainedMessages = 4 });
        Assert(outcome.RemovedMessages > 0, "配置预算很大时，上下文窗口仍应触发压缩。");
        Assert(session.EstimateTokenCount() <= 2000,
            $"压缩后 token 应落在窗口预算内，实际 {session.EstimateTokenCount()}");

        var toolSession = new AgentSession();
        var callMessage = new ChatMessage(ChatRole.Assistant);
        callMessage.Contents.Add(new FunctionCallContent("call_big", "big_tool", JsonUtils.ParseSafe("{}"), "{}"));
        var resultMessage = new ChatMessage(ChatRole.Tool);
        resultMessage.Contents.Add(new FunctionResultContent("call_big", "big_tool", new string('y', 5000)));
        toolSession.ChatHistory.Add(callMessage);
        toolSession.ChatHistory.Add(resultMessage);

        ICompactionStrategy pipeline = CompactionStrategies.Create("pipeline", ["toolResults", "sliding"]);
        Assert(pipeline.Name.Contains("pipeline", StringComparison.Ordinal) && pipeline.Name.Contains("toolResults", StringComparison.Ordinal),
            $"pipeline 名称应包含子策略，实际 {pipeline.Name}");

        await pipeline.CompactAsync(
            toolSession,
            new ScriptedChatClient(),
            new CompactionPreferences
            {
                TokenBudget = 1_000_000,
                ToolResultThreshold = 300,
                MinRetainedMessages = 2,
            });

        FunctionResultContent compacted = toolSession.ChatHistory.SelectMany(message => message.FunctionResults).First();
        Assert(compacted.Result.Length < 2000, $"工具结果应被压缩，实际长度 {compacted.Result.Length}");
        Assert(compacted.Result.Contains("已压缩", StringComparison.Ordinal), "工具结果应带压缩标记。");
    }

    private static async Task TestOtlpExportAsync()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                HttpListenerContext context = await http.GetContextAsync().ConfigureAwait(false);
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                string body = await reader.ReadToEndAsync().ConfigureAwait(false);
                context.Response.StatusCode = 200;
                context.Response.Close();
                received.TrySetResult(body);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
            {
                received.TrySetException(ex);
            }
        });

        using var exporter = new OtlpTelemetryExporter($"http://127.0.0.1:{port}", "selftest-service", 5);
        using (System.Diagnostics.Activity? span = HarnessDiagnostics.Source.StartActivity("selftest.span"))
        {
            span?.SetTag("test.key", "value");
            span?.SetTag("test.count", 3);
        }

        Task completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(8)));
        Assert(completed == received.Task, "8 秒内未收到 OTLP 导出请求。");
        string payload = await received.Task;
        Assert(payload.Contains("resourceSpans", StringComparison.Ordinal), "OTLP payload 应包含 resourceSpans。");
        Assert(payload.Contains("selftest.span", StringComparison.Ordinal), "OTLP payload 应包含 span 名称。");
        Assert(payload.Contains("test.key", StringComparison.Ordinal), "OTLP payload 应包含 span 属性。");
        Assert(payload.Contains("service.name", StringComparison.Ordinal), "OTLP payload 应包含 service.name 资源属性。");
    }

    /// <summary>自测用：声明重复状态键的提供器。</summary>
    private sealed class DuplicateStateProvider : AIContextProvider
    {
        public override IReadOnlyList<string> StateKeys => ["duplicate-state"];
    }

    private static async Task TestObservabilityAsync(string workRoot, IHarnessLogger logger)
    {
        string journalPath = Path.Combine(workRoot, "journal-" + Guid.NewGuid().ToString("N")[..6] + ".jsonl");
        var journal = new EventJournal(journalPath);
        var sink = new DelegateAgentEventSink(agentEvent => journal.Write("agent_event", agentEvent));

        var client = new ScriptedChatClient().ThenText("审计完成");
        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            client, BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll)), logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        await runtime.Agent.RunAsync("你好", session, new AgentRunOptions { EventSink = sink });

        journal.Dispose();

        Assert(File.Exists(journalPath), $"审计日志应存在：{journalPath}");
        string[] lines = await File.ReadAllLinesAsync(journalPath);
        Assert(lines.Length >= 3, $"审计日志应包含多个事件，实际 {lines.Length} 行。");

        var payloads = new List<JsonElement>();
        foreach (string line in lines)
        {
            using JsonDocument document = JsonDocument.Parse(line);
            Assert(document.RootElement.TryGetProperty("kind", out JsonElement kind) && kind.GetString() == "agent_event",
                "每行都应带 kind=agent_event。");
            payloads.Add(document.RootElement.GetProperty("payload").Clone());
        }

        Assert(payloads.Any(payload => payload.TryGetProperty("historyMessageCount", out _)), "应记录 RunStartedEvent。");
        Assert(payloads.Any(payload => payload.TryGetProperty("iterations", out _)), "应记录 RunCompletedEvent。");
    }

    private static async Task TestAuthAsync(string workRoot)
    {
        const string initialPassword = "InitPass123";
        string? previous = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD");
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", initialPassword);
        string dbPath = Path.Combine(workRoot, "auth-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        using var database = HarnessDatabase.Create(
            new DatabaseOptions
            {
                Provider = "sqlite",
                ConnectionString = $"Data Source={dbPath}",
                AutoMigrate = true,
                SeedFromConfig = false,
            },
            workRoot,
            message => Console.Error.WriteLine(message));
        database.Initialize();

        try
        {
            var auth = new AuthService(database, workRoot);
            await auth.InitializeAsync();

            AuthLoginResult wrong = await auth.LoginAsync("admin", "wrong-password", "test");
            Assert(!wrong.Ok && wrong.StatusCode == 401, "错误密码应返回 401。");

            AuthLoginResult login = await auth.LoginAsync("admin", initialPassword, "test");
            Assert(login.Ok && login.Token is not null, $"默认 admin 应能登录：{login.Error}");
            Assert(login.User!.MustChangePassword, "首次登录应要求修改密码。");
            Assert(login.User.Permissions.Contains("users.create"), "admin 应拥有用户管理按钮权限。");
            Assert(login.User.MenuTree.Any(node => node.Code == "system" &&
                                                   node.Children.Any(child => child.Code == "system.users")),
                "admin 应返回包含系统管理/用户管理的菜单树。");
            Assert(login.User.MenuTree.Any(node => node.Code == "config" &&
                                                   node.Children.Any(child => child.Code == "config.agents")),
                "配置中心目录与页签应出现在菜单树中。");

            AuthPrincipal? principal = await auth.AuthenticateAsync(login.Token!);
            Assert(principal is { IsAutomation: false } && principal.User.Username == "admin", "令牌应能解析为 admin。");
            string tampered = login.Token![..^1] + (login.Token[^1] == 'A' ? "B" : "A");
            Assert(!auth.Tokens.Validate(tampered).Valid, "被篡改的令牌应校验失败。");
            auth.Tokens.Revoke(principal!.Claims.TokenId, principal.Claims.ExpiresAt);
            Assert(await auth.AuthenticateAsync(login.Token!) is null, "撤销后的令牌应失效。");

            AuthLoginResult weak = await auth.ChangePasswordAsync(login.User.Id, initialPassword, "short");
            Assert(!weak.Ok && weak.StatusCode == 400, "弱密码应被拒绝。");

            AuthLoginResult changed = await auth.ChangePasswordAsync(login.User.Id, initialPassword, "AdminPass1234");
            Assert(changed.Ok && changed.Token is not null, $"合法改密应成功：{changed.Error}");
            Assert(!changed.User!.MustChangePassword, "改密后不应再要求改密。");
            Assert(await auth.AuthenticateAsync(login.Token!) is null, "改密后旧令牌应失效。");
            Assert(await auth.AuthenticateAsync(changed.Token!) is not null, "改密后新令牌应有效。");

            List<RoleEntity> roles = await auth.ListRolesAsync();
            Assert(roles.Any(role => role.Name == "admin") &&
                   roles.Any(role => role.Name == "operator") &&
                   roles.Any(role => role.Name == "viewer"), "应初始化三个内置角色。");
            RoleEntity adminRole = roles.Single(role => role.Name == "admin");
            Assert((await auth.GetRolePermissionsAsync(adminRole.Id)).Count == MenuCatalog.AllCodes.Count,
                "admin 角色应拥有全部菜单/按钮权限码。");
            RoleEntity viewerRole = roles.Single(role => role.Name == "viewer");
            List<string> viewerPermissions = await auth.GetRolePermissionsAsync(viewerRole.Id);
            Assert(viewerPermissions.Contains("chat.use") && !viewerPermissions.Contains("agents.create"),
                "viewer 应为只读权限。");
            Assert(viewerPermissions.Contains("config.agents") && !viewerPermissions.Contains("agents.edit"),
                "viewer 可查看配置页签但不能修改。");

            (bool roleOk, string? roleError, _, string? roleId) = await auth.CreateRoleAsync(
                "auditor", "审计员", "测试角色", ["chat", "chat.use"]);
            Assert(roleOk && roleId is not null, $"创建自定义角色失败：{roleError}");
            UserMutationResult created = await auth.CreateUserAsync(
                "auditor1", "审计用户", null, [roleId!], mustChangePassword: false);
            Assert(created.Ok && !string.IsNullOrWhiteSpace(created.TemporaryPassword), "创建用户应返回临时密码。");
            AuthLoginResult auditorLogin = await auth.LoginAsync("auditor1", created.TemporaryPassword!, "test");
            Assert(auditorLogin.Ok, $"新用户应能登录：{auditorLogin.Error}");
            Assert(auditorLogin.User!.Permissions.Contains("chat") && auditorLogin.User.Permissions.Contains("chat.use") &&
                   auditorLogin.User.Permissions.All(code => code is "chat" or "chat.use"),
                "新用户权限应仅来自自定义角色。");

            // 角色启用/禁用：禁用后角色授权立即失效，启用后恢复。
            (bool disableRoleOk, string? disableRoleError, _) = await auth.SetRoleEnabledAsync(roleId!, false);
            Assert(disableRoleOk, $"禁用角色失败：{disableRoleError}");
            AuthUserInfo? roleDisabledInfo = await auth.GetUserInfoAsync(created.User!.Id);
            Assert(roleDisabledInfo is not null && roleDisabledInfo.Permissions.Count == 0,
                "禁用角色后该角色不应再产生任何权限。");
            await auth.SetRoleEnabledAsync(roleId!, true);

            (bool adminDisableOk, _, int adminDisableStatus) = await auth.SetRoleEnabledAsync(adminRole.Id, false);
            Assert(!adminDisableOk && adminDisableStatus == 409, "内置 admin 角色不应允许禁用。");

            // 用户级直接授权：allow 追加（补齐祖先），deny 优先于角色授权。
            UserGrantResult grant = await auth.SetUserGrantsAsync(created.User!.Id, ["users.view"], ["chat.use"]);
            Assert(grant.Ok, $"用户级授权失败：{grant.Error}");
            AuthUserInfo? grantedInfo = await auth.GetUserInfoAsync(created.User!.Id);
            Assert(grantedInfo is not null && grantedInfo.Permissions.Contains("users.view"),
                "用户级 allow 应追加菜单权限。");
            Assert(grantedInfo!.Permissions.Contains("system") && grantedInfo.Permissions.Contains("system.users"),
                "用户级 allow 应自动补齐祖先目录与页面。");
            Assert(!grantedInfo.Permissions.Contains("chat.use"),
                "用户级 deny 应优先于角色授权。");

            // 菜单管理：新增自定义页面 → 授予角色 → 禁用 → 删除保护 → 清理。
            MenuMutationResult customMenu = await auth.CreateMenuAsync(new MenuUpsertRequest(
                "custom.reports", "自定义报表", MenuTypes.Page, null, "/custom/reports", "config", "DataAnalysis",
                80, "自测自定义页面", true, true));
            Assert(customMenu.Ok && customMenu.Menu is { IsSystem: false }, $"新增菜单失败：{customMenu.Error}");

            MenuMutationResult duplicateMenu = await auth.CreateMenuAsync(new MenuUpsertRequest(
                "custom.reports", "重复页面", MenuTypes.Page, null, "/custom/reports2", "config", null, 0, null, true, true));
            Assert(!duplicateMenu.Ok && duplicateMenu.StatusCode == 409, "重复权限码应返回 409。");

            MenuMutationResult badButton = await auth.CreateMenuAsync(new MenuUpsertRequest(
                "custom.bad", "错误按钮", MenuTypes.Button, "system", null, null, null, 0, null, true, true));
            Assert(!badButton.Ok, "按钮挂在目录下应被拒绝。");

            (bool customRoleOk, string? customRoleError, _, string? customRoleId) = await auth.CreateRoleAsync(
                "reporter", "报表角色", "自定义页面授权", ["custom.reports"]);
            Assert(customRoleOk && customRoleId is not null, $"创建报表角色失败：{customRoleError}");
            UserMutationResult reporter = await auth.CreateUserAsync(
                "reporter1", "报表用户", null, [customRoleId!], mustChangePassword: false);
            Assert(reporter.Ok, $"创建报表用户失败：{reporter.Error}");
            AuthUserInfo? reporterInfo = await auth.GetUserInfoAsync(reporter.User!.Id);
            Assert(reporterInfo is not null && reporterInfo.Permissions.Contains("custom.reports"),
                "自定义菜单应能通过数据库授权并出现在有效权限中。");

            MenuMutationResult disabledMenu = await auth.UpdateMenuAsync("custom.reports", new MenuUpsertRequest(
                null, null, null, null, null, null, null, null, null, null, false));
            Assert(disabledMenu.Ok, $"禁用菜单失败：{disabledMenu.Error}");
            AuthUserInfo? disabledMenuInfo = await auth.GetUserInfoAsync(reporter.User.Id);
            Assert(disabledMenuInfo is not null && !disabledMenuInfo.Permissions.Contains("custom.reports"),
                "禁用菜单后其权限应立即失效。");

            (bool deleteMenuOk, string? deleteMenuError, int deleteMenuStatus) = await auth.DeleteMenuAsync("custom.reports");
            Assert(!deleteMenuOk && deleteMenuStatus == 409,
                $"被角色引用的菜单应禁止删除（实际 {deleteMenuStatus} {deleteMenuError}）。");
            (bool deleteSystemOk, _, int deleteSystemStatus) = await auth.DeleteMenuAsync("chat");
            Assert(!deleteSystemOk && deleteSystemStatus == 409, "系统内置菜单应禁止删除。");

            await auth.UpdateUserAsync(login.User.Id, reporter.User.Id, null, true, []);
            await auth.DeleteRoleAsync(customRoleId!);
            (bool cleanDeleteOk, string? cleanDeleteError, _) = await auth.DeleteMenuAsync("custom.reports");
            Assert(cleanDeleteOk, $"解除引用后应能删除自定义菜单：{cleanDeleteError}");

            // 只授予按钮码时，服务端应自动补齐祖先页面与目录。
            (bool leafOk, string? leafError, _, string? leafRoleId) = await auth.CreateRoleAsync(
                "leafonly", "叶子角色", "只授予删除按钮", ["agents.delete"]);
            Assert(leafOk && leafRoleId is not null, $"创建叶子角色失败：{leafError}");
            IReadOnlyList<string> leafMenus = await auth.GetRolePermissionsAsync(leafRoleId!);
            Assert(leafMenus.Contains("config") && leafMenus.Contains("config.agents") && leafMenus.Contains("agents.delete"),
                "只授予按钮码时应补齐目录与页面祖先。");

            (bool copyOk, string? copyError, _, string? copyId) = await auth.CopyRoleAsync(leafRoleId!, "leafcopy", "叶子副本");
            Assert(copyOk && copyId is not null, $"复制角色失败：{copyError}");
            RolePreviewResult preview = await auth.PreviewRoleAsync(copyId!);
            Assert(preview.Ok && preview.Preview!.Codes.Contains("agents.delete") && preview.Preview.Tree.Count > 0,
                "复制出的角色应保留权限并返回预览树。");

            UserMutationResult disabled = await auth.UpdateUserAsync(
                login.User.Id, created.User!.Id, null, false, null);
            Assert(disabled.Ok, $"禁用用户失败：{disabled.Error}");
            AuthLoginResult disabledLogin = await auth.LoginAsync("auditor1", created.TemporaryPassword!, "test");
            Assert(!disabledLogin.Ok && disabledLogin.StatusCode == 403, "禁用用户登录应返回 403。");

            (bool builtinDelete, _, int builtinStatus) = await auth.DeleteRoleAsync(adminRole.Id);
            Assert(!builtinDelete && builtinStatus == 400, "内置角色不应允许删除。");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previous);
        }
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
        Assert(info.Status == BackgroundTaskStatus.Queued, $"新任务应排队，实际 {info.Status}");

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

    /// <summary>MCP 技能源：从 Demo 服务器加载技能列表、正文、资源、脚本，并验证未知服务器降级。</summary>
    private static async Task TestMcpSkillSourceAsync(string repoRoot, IHarnessLogger logger)
    {
        string dll = FindDemoServer(repoRoot) ?? throw new InvalidOperationException("未找到 DemoMcpServer 程序集。");
        var serverConfig = new McpServerConfig
        {
            Name = "skill-server",
            Command = "dotnet",
            TimeoutSeconds = 30,
        };
        serverConfig.Args.Add(dll);

        await using McpClient client = await McpClient.ConnectAsync(serverConfig, logger).ConfigureAwait(false);
        var clients = new McpClientProvider();
        clients.Register("skill-server", client);

        var requests = new List<SkillSourceRequest>
        {
            new()
            {
                Type = "mcp",
                Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["server"] = "skill-server",
                },
            },
        };

        AgentSkillsSource source = await AgentSkillsSource
            .BuildFromRequestsAsync(requests, logger, default, clients)
            .ConfigureAwait(false);

        Assert(source.Skills.Count == 1, $"应加载 1 个 MCP 技能，实际 {source.Skills.Count}");
        AgentSkill skill = source.Skills[0];
        Assert(skill.Name == "demo-mcp-skill", $"技能名不符：{skill.Name}");
        Assert(skill.SourceType == "mcp", $"来源类型应为 mcp，实际 {skill.SourceType}");
        Assert(skill.Body.Contains("MCP 技能源演示", StringComparison.Ordinal), "技能正文应来自 skills_load");
        Assert(skill.Resources.Contains("references/guide.md"), "应包含 MCP 技能资源");
        Assert(skill.Scripts.Contains("scripts/check.sh"), "应包含 MCP 技能脚本");

        Assert(skill.ContentProvider is not null, "MCP 技能应带内容提供器");
        string guide = await skill.ContentProvider!
            .ReadResourceAsync(skill, "references/guide.md")
            .ConfigureAwait(false);
        Assert(guide.Contains("skills_list", StringComparison.Ordinal), "资源内容应来自 skills_resource");

        string scriptOutput = await skill.ContentProvider!
            .RunScriptAsync(skill, "scripts/check.sh", "--help")
            .ConfigureAwait(false);
        Assert(scriptOutput.Contains("MCP 技能脚本已执行", StringComparison.Ordinal), $"脚本输出不符：{scriptOutput}");

        string escape = await skill.ContentProvider!.ReadResourceAsync(skill, "../secret").ConfigureAwait(false);
        Assert(escape.StartsWith("错误", StringComparison.Ordinal), "MCP 技能路径逃逸应被拒绝");

        SkillFileNode tree = SkillBrowser.BuildTree(skill);
        Assert(tree.Children.Any(node => node.Name == "SKILL.md"), "虚拟文件树应包含 SKILL.md");
        Assert(tree.Children.Any(node => node.Name == "references"), "虚拟文件树应包含 resources 目录");
        SkillFileContent file = await SkillBrowser.ReadFileAsync(skill, "references/guide.md").ConfigureAwait(false);
        Assert(file.Content.Contains("MCP 技能资源", StringComparison.Ordinal), "技能文件浏览应读取 MCP 资源");

        // 未知服务器：记录告警并返回空集合，不影响启动。
        AgentSkillsSource missing = await AgentSkillsSource
            .BuildFromRequestsAsync(
                [new SkillSourceRequest
                {
                    Type = "mcp",
                    Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["server"] = "missing" },
                }],
                logger,
                default,
                clients)
            .ConfigureAwait(false);
        Assert(missing.Skills.Count == 0, "未知 MCP 服务器应降级为空技能集");

        await clients.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>类技能：注册/发现、资源与脚本、插件程序集加载、审批策略一致性。</summary>
    private static async Task TestClassSkillsAsync(string repoRoot, IHarnessLogger logger)
    {
        ClassSkillRegistry.Register(new SelfTestClassSkill(), overwrite: true);
        Assert(ClassSkillRegistry.TryGet("selftest-class-skill", out _), "类技能应注册成功");

        var requests = new List<SkillSourceRequest>
        {
            new()
            {
                Type = "class",
                Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["names"] = "selftest-class-*",
                },
            },
        };

        AgentSkillsSource source = await AgentSkillsSource
            .BuildFromRequestsAsync(requests, logger)
            .ConfigureAwait(false);
        Assert(source.Skills.Count == 1, $"类技能来源应加载 1 个技能，实际 {source.Skills.Count}");

        AgentSkill skill = source.Skills[0];
        Assert(skill.SourceType == "class", $"来源类型应为 class，实际 {skill.SourceType}");
        Assert(skill.ContentProvider is not null, "类技能应带内容提供器");

        string resource = await skill.ContentProvider!
            .ReadResourceAsync(skill, "references/template.md")
            .ConfigureAwait(false);
        Assert(resource.Contains("模板", StringComparison.Ordinal), "类技能资源读取失败");

        SkillFileNode tree = SkillBrowser.BuildTree(skill);
        Assert(tree.Children.Any(node => node.Name == "scripts"), "类技能文件树应包含 scripts 目录");
        SkillFileContent file = await SkillBrowser.ReadFileAsync(skill, "scripts/check.sh").ConfigureAwait(false);
        Assert(file.Content.Contains("echo", StringComparison.Ordinal), "类技能脚本内容浏览失败");

        var provider = new AgentSkillsProvider(
            source,
            new AgentSkillsProviderOptions { EnableScripts = true, RequireApprovalForScripts = true },
            logger);
        AIContext context = await provider
            .InvokingAsync(new InvokingContext(new SelfTestBackgroundAgent((_, _, _) => Task.FromResult(
                new AgentResponse([ChatMessage.Assistant("ok")], ChatFinishReason.Stop))), new AgentSession(), new AIContext()))
            .ConfigureAwait(false);

        AITool scriptTool = context.Tools!.First(tool => tool.Name == "run_skill_script");
        Assert(scriptTool.RequiresApproval, "类技能脚本应与文件技能一样需要审批");
        Assert(context.Tools!.First(tool => tool.Name == "read_skill_resource").RequiresApproval == false,
            "读取资源不应需要审批");

        var session = new AgentSession();
        var call = new FunctionCallContent(
            "call-class-skill",
            "run_skill_script",
            JsonDocument.Parse("{\"skill\":\"selftest-class-skill\",\"script\":\"scripts/check.sh\",\"arguments\":\"--ci\"}").RootElement.Clone(),
            "{\"skill\":\"selftest-class-skill\",\"script\":\"scripts/check.sh\",\"arguments\":\"--ci\"}");

        var deniedInvoker = new ToolInvoker(logger, new ToolInvokerOptions { ApprovalPolicy = PolicyToolApprovalPolicy.DenyAllTools });
        FunctionResultContent denied = await deniedInvoker
            .InvokeAsync(call, context.Tools!.ToList(), session, NullAgentEventSink.Instance)
            .ConfigureAwait(false);
        Assert(denied.IsError, "拒绝审批时类技能脚本不应执行");

        var approvedInvoker = new ToolInvoker(logger, new ToolInvokerOptions
        {
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
        });
        FunctionResultContent approved = await approvedInvoker
            .InvokeAsync(call, context.Tools!.ToList(), session, NullAgentEventSink.Instance)
            .ConfigureAwait(false);
        Assert(!approved.IsError && approved.Result.Contains("类技能脚本已执行", StringComparison.Ordinal),
            $"批准后应执行类技能脚本，实际：{approved.Result}");

        var disabledProvider = new AgentSkillsProvider(
            source,
            new AgentSkillsProviderOptions { EnableScripts = false },
            logger);
        AIContext disabledContext = await disabledProvider
            .InvokingAsync(new InvokingContext(new SelfTestBackgroundAgent((_, _, _) => Task.FromResult(
                new AgentResponse([ChatMessage.Assistant("ok")], ChatFinishReason.Stop))), new AgentSession(), new AIContext()))
            .ConfigureAwait(false);
        Assert(disabledContext.Tools!.All(tool => tool.Name != "run_skill_script"),
            "skills.enableScripts=false 时不应暴露脚本工具");

        // 插件程序集：HarnessPluginHost 应自动发现 IAgentClassSkill 实现。
        string pluginPath = Path.Combine(
            repoRoot, "plugins", "AgentHarness.SamplePlugin", "bin", "Debug", "net11.0", "AgentHarness.SamplePlugin.dll");
        Assert(File.Exists(pluginPath), $"示例插件程序集不存在：{pluginPath}");

        var pluginConfig = new HarnessConfig();
        pluginConfig.Plugins.Assemblies.Add(new PluginAssemblySettings { Path = pluginPath, Enabled = true });
        HarnessPluginHost host = HarnessPluginHost.Load(pluginConfig, repoRoot, logger);
        Assert(host.Plugins.Any(plugin => plugin.Name == "sample-plugin" && plugin.Error is null),
            "示例插件应加载成功");
        Assert(ClassSkillRegistry.TryGet("release-notes", out IAgentClassSkill releaseNotes),
            "插件程序集中的类技能应被自动发现");
        Assert(releaseNotes.Body.Contains("发布说明", StringComparison.Ordinal), "插件类技能正文缺失");
    }

    /// <summary>新功能配置校验：后台限制、MCP 技能源与档案级 MCP 技能选择。</summary>
    private static Task TestNewFeatureConfigAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "agent-harness-cfg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        var config = new HarnessConfig();
        config.Model.Provider = "mock";
        config.Model.Model = "mock";
        config.Model.BaseUrl = string.Empty;
        config.BackgroundAgents.MaxDepth = -1;
        config.BackgroundAgents.TimeoutSeconds = 1;
        config.BackgroundAgents.AllowedAgents.Add("missing-agent");
        config.Skills.Sources.Add(new SkillSourceSettings
        {
            Type = "mcp",
            Path = string.Empty,
            Options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["server"] = "not-configured" },
        });
        config.McpServers.Add(new McpServerConfig { Name = "demo", Command = "dotnet" });
        config.Agents["audit"] = new AgentProfileSettings
        {
            Name = "审计档案",
            Skills = new SkillSelectionSettings { McpSources = ["unknown-server"] },
        };

        ConfigValidationResult result = ConfigValidator.Validate(config, root);
        Assert(result.Errors.Any(error => error.Contains("backgroundAgents.maxDepth", StringComparison.Ordinal)),
            "应校验 backgroundAgents.maxDepth");
        Assert(result.Errors.Any(error => error.Contains("backgroundAgents.timeoutSeconds", StringComparison.Ordinal)),
            "应校验 backgroundAgents.timeoutSeconds");
        Assert(result.Errors.Any(error => error.Contains("allowedAgents", StringComparison.Ordinal)),
            "应校验 allowedAgents 引用");
        Assert(result.Errors.Any(error => error.Contains("skills.mcpSources", StringComparison.Ordinal)),
            "应校验档案级 MCP 技能源引用");
        Assert(result.Warnings.Any(warning => warning.Contains("not-configured", StringComparison.Ordinal)),
            "未定义的 MCP 技能服务器应给出告警");

        Directory.Delete(root, recursive: true);
        return Task.CompletedTask;
    }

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

    /// <summary>种子：空库首次、二次幂等、用户修改不被覆盖、force 只重置系统项、关闭种子。</summary>
    private static async Task TestSeedAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string dbPath = Path.Combine(workRoot, $"seed-{Guid.NewGuid():N}.db");
        HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "SeedTest@123456");

        try
        {
            HarnessDatabase database = HarnessDatabase.Create(
                new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={dbPath}" },
                workRoot,
                null);
            database.Initialize();

            // 1) 空库首次：全部类别补齐，统计可查询。
            SeedReport first = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(first.Executed, "空库种子应执行");
            Assert(first.Inserted > 0, "空库种子应有新增");
            Assert(first.Category("menus").Inserted == MenuCatalog.All.Count, "菜单应全部补齐");
            Assert(first.Category("roles").Inserted == 3, "应补齐 admin/operator/viewer 三个角色");
            Assert(first.Category("admin").Inserted == 1, "应创建初始管理员");
            Assert(first.Category("models").Inserted >= 6, $"应补齐 default+5 个模型档案，实际 {first.Category("models").Inserted}");
            Assert(first.Category("agents").Inserted == 4, "应补齐 default/researcher/coder/planner");
            Assert(first.Category("tools").Inserted >= 20, "应补齐内置工具");
            Assert(first.Category("mcp").Inserted >= 1, "应补齐 demo MCP");
            Assert(first.Category("skills").Inserted >= 2, "应补齐目录与内联技能");
            Assert(!string.IsNullOrWhiteSpace(await database.GetMetaAsync("seed.lastReport")), "种子报告应写入 meta");

            // 2) 二次启动：不重复插入。
            SeedReport second = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(second.Inserted == 0, $"二次种子不应新增，实际 {second.Inserted}");
            Assert(second.Skipped > 0, "二次种子应记录跳过");
            Assert(second.Category("admin").Skipped == 1, "已存在管理员应跳过");

            // 3) 用户修改与用户新增：missing-only 不覆盖、不误删。
            var agents = new AgentConfigRepository(database);
            AgentConfigEntity defaultAgent = (await agents.FindAsync("default"))!;
            string baselineName = defaultAgent.Name;
            defaultAgent.Name = "用户改名后的智能体";
            await agents.UpdateAsync(defaultAgent);

            var menus = new MenuRepository(database);
            MenuEntity chatMenu = (await menus.FindAsync("chat"))!;
            chatMenu.Name = "用户改名的对话页";
            await menus.UpdateAsync(chatMenu);

            var roles = new RoleRepository(database);
            RoleEntity operatorRole = (await roles.FindByNameAsync("operator"))!;
            await roles.SetMenuCodesAsync(operatorRole.Id, ["chat", "chat.use"]);

            var models = new ModelConfigRepository(database);
            ModelConfigEntity openai = (await models.FindAsync("openai"))!;
            openai.Description = "用户修改的描述";
            await models.UpdateAsync(openai);
            await models.InsertAsync(new ModelConfigEntity
            {
                Name = "stale-system",
                Provider = "mock",
                Model = "mock",
                Enabled = true,
                IsSystem = true,
            });
            await models.InsertAsync(new ModelConfigEntity
            {
                Name = "mine-model",
                Provider = "mock",
                Model = "mock",
                Enabled = true,
                IsSystem = false,
            });

            await agents.InsertAsync(new AgentConfigEntity { Id = "mine-agent", Name = "用户新增智能体", Model = "default" });
            await new ToolConfigRepository(database).InsertAsync(new ToolConfigEntity
            {
                Name = "mine-tool",
                Kind = "tool",
                Category = "test",
                Enabled = true,
            });
            await new McpServerConfigRepository(database).InsertAsync(new McpServerConfigEntity
            {
                Name = "mine-mcp",
                Command = "dotnet",
            });
            await new SkillConfigRepository(database).InsertAsync(new SkillConfigEntity
            {
                Name = "mine-skill",
                Kind = "inline",
                Body = "# 用户技能",
                Enabled = true,
            });
            await new ApprovalRuleRepository(database).AddAsync("mine_tool", null, true);

            SeedReport third = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(third.Inserted == 0, "用户修改后 missing-only 不应新增");
            Assert((await agents.FindAsync("default"))!.Name == "用户改名后的智能体", "missing-only 不得覆盖用户修改");
            Assert((await menus.FindAsync("chat"))!.Name == "用户改名的对话页", "missing-only 不得覆盖菜单改名");
            Assert((await roles.GetMenuCodesAsync(operatorRole.Id)).Count == 2, "missing-only 不得覆盖角色授权");
            Assert((await models.FindAsync("openai"))!.Description == "用户修改的描述", "missing-only 不得覆盖模型档案");
            Assert(await agents.FindAsync("mine-agent") is not null, "用户新增智能体应保留");

            // 4) force：只重置系统项，用户新增项与管理员密码保持不变。
            UserEntity admin = (await new UserRepository(database).FindByUsernameAsync("admin"))!;
            string hash = admin.PasswordHash;
            SeedReport forced = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            Assert(forced.Updated > 0, "force 应记录更新");
            Assert(forced.Deleted >= 1, "force 应删除不在基线中的系统行");
            Assert((await agents.FindAsync("default"))!.Name == baselineName, "force 应把内置智能体恢复为基线");
            Assert((await menus.FindAsync("chat"))!.Name == "对话工作台", "force 应把内置菜单恢复为基线");
            Assert((await roles.GetMenuCodesAsync(operatorRole.Id)).Count > 2, "force 应恢复内置角色授权");
            Assert((await models.FindAsync("openai"))!.Description?.Contains("系统内置基线", StringComparison.Ordinal) == true,
                "force 应把内置模型档案恢复为基线");
            Assert(await models.FindAsync("stale-system") is null, "force 应删除不在基线中的系统行");
            Assert(await models.FindAsync("mine-model") is not null, "force 必须保留用户新增模型");
            Assert(await agents.FindAsync("mine-agent") is not null, "force 必须保留用户新增智能体");
            Assert(await new ToolConfigRepository(database).FindAsync("mine-tool") is not null, "force 必须保留用户新增工具");
            Assert(await new McpServerConfigRepository(database).FindAsync("mine-mcp") is not null, "force 必须保留用户新增 MCP");
            Assert(await new SkillConfigRepository(database).FindAsync("mine-skill") is not null, "force 必须保留用户新增技能");
            Assert((await new ApprovalRuleRepository(database).GetAllAsync())
                .Any(row => row.ToolPattern == "mine_tool" && !row.IsSystem), "force 必须保留用户新增审批规则");
            Assert((await new UserRepository(database).FindByUsernameAsync("admin"))!.PasswordHash == hash,
                "force 不应重置管理员密码");

            // 5) seed.enabled=false：不执行也不改动。
            config.Seed.Enabled = false;
            SeedReport disabled = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            Assert(!disabled.Executed && disabled.SkippedReason?.Contains("seed.enabled", StringComparison.Ordinal) == true,
                "关闭种子后应跳过执行");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响测试结论。
            }
        }
    }

    /// <summary>种子 profile：minimal / standard / demo 的层选择、重复执行与损坏文件定位。</summary>
    private static async Task TestSeedProfilesAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "SeedProfile@123456");
        var created = new List<HarnessDatabase>();
        try
        {
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);

            async Task<HarnessDatabase> NewDatabaseAsync(string name)
            {
                string path = Path.Combine(workRoot, $"seed-profile-{name}-{Guid.NewGuid():N}.db");
                HarnessDatabase db = HarnessDatabase.Create(
                    new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={path}" },
                    workRoot,
                    null);
                db.Initialize();
                created.Add(db);
                return db;
            }

            HarnessDatabase minimalDb = await NewDatabaseAsync("minimal");
            config.Seed.Profile = "minimal";
            SeedReport minimal = await SeedService.RunAsync(minimalDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(minimal.Layers.Count == 1 && minimal.Layers[0].Name == "core", "minimal 只应加载 core 层");
            Assert(minimal.Category("menus").Inserted == MenuCatalog.All.Count, "minimal 应补齐全部菜单");
            Assert(minimal.Category("roles").Inserted == 3, "minimal 应补齐三个内置角色");
            Assert(minimal.Category("admin").Inserted == 1, "minimal 应创建初始管理员");
            Assert(minimal.Category("models").Inserted == 0, "minimal 不应加载平台层模型");
            Assert(minimal.Category("agents").Inserted == 0, "minimal 不应加载平台层智能体");
            Assert(minimal.Layers.All(item => item.Name != "code"), "minimal 不应加载代码种子层");

            HarnessDatabase standardDb = await NewDatabaseAsync("standard");
            config.Seed.Profile = "standard";
            SeedReport standard = await SeedService.RunAsync(standardDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(standard.Category("models").Inserted == 6, "standard 应加载 default+5 个模型档案");
            Assert(standard.Category("agents").Inserted == 4, "standard 应加载 4 个智能体");
            Assert(standard.Category("mcp").Inserted == 1, "standard 应加载 demo MCP");
            Assert(standard.Category("skills").Inserted == 2, "standard 应加载目录与内联技能");
            Assert(standard.Category("approvalRules").Inserted == 7, "standard 应加载审批规则");
            Assert(standard.Category("demo").Inserted == 0, "standard 不应加载演示层");
            Assert(standard.Layers.All(item => item.Name != "code"), "standard 不应加载仅 demo profile 的代码种子");
            Assert(standard.Layers.Select(item => item.Name).Contains("platform") &&
                   standard.Layers.Select(item => item.Name).Contains("content"), "standard 应包含平台层与内容层");

            HarnessDatabase demoDb = await NewDatabaseAsync("demo");
            config.Seed.Profile = "demo";
            SeedReport demo = await SeedService.RunAsync(demoDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(demo.Category("demo").Inserted == 4, "demo 层应加载 1 模型 / 1 智能体 / 1 技能 / 1 规则");
            Assert(demo.Layers.Any(item => item.Name == "demo"), "demo 报告应包含 demo 层");
            SeedLayerResult demoCode = demo.Layers.Single(item => item.Name == "code");
            Assert(demoCode.Inserted == 5, $"demo profile 应执行 5 个代码种子类，实际 {demoCode.Inserted}");
            Assert(demoCode.Categories.All(item => item.Source.StartsWith("code:", StringComparison.Ordinal)),
                "代码种子分类的 source 应为 code:类名");

            SeedReport repeated = await SeedService.RunAsync(demoDb, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(repeated.Inserted == 0, "同一 profile 重复执行不应新增");
            Assert(repeated.Category("demo").Skipped == 4, "demo 层重复执行应全部跳过");
            Assert(repeated.Layers.Single(item => item.Name == "code").Skipped == 5, "代码种子重复执行应全部跳过");

            // 损坏文件：把模型 provider 置空，错误必须指出文件与条目。
            string badRepo = Path.Combine(workRoot, $"badseed-{Guid.NewGuid():N}");
            CopyDirectory(Path.Combine(repoRoot, "seed"), Path.Combine(badRepo, "seed"));
            string modelFile = Path.Combine(badRepo, "seed/platform/10-models.json");
            string json = await File.ReadAllTextAsync(modelFile);
            int index = json.IndexOf("\"provider\": \"openai\"", StringComparison.Ordinal);
            Assert(index >= 0, "测试前置：模型文件应包含 provider");
            json = json[..index] + "\"provider\": \"\"" + json[(index + "\"provider\": \"openai\"".Length)..];
            await File.WriteAllTextAsync(modelFile, json);
            try
            {
                SeedCatalog.Load(badRepo, "standard");
                Assert(false, "损坏的种子文件应抛出校验异常");
            }
            catch (SeedValidationException ex)
            {
                Assert(ex.Message.Contains("seed/platform/10-models.json", StringComparison.Ordinal),
                    "校验错误应指出文件：" + ex.Message);
                Assert(ex.Message.Contains("models[0].provider", StringComparison.Ordinal),
                    "校验错误应指出条目：" + ex.Message);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            foreach (HarnessDatabase db in created)
            {
                db.Dispose();
            }
        }

        static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }

            foreach (string directory in Directory.GetDirectories(source))
            {
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }
    }

    /// <summary>代码种子：程序集/插件发现、幂等、force、IgnoreUpdateSeed 与跨类校验。</summary>
    private static async Task TestCodeSeedsAsync(string workRoot, string repoRoot, IHarnessLogger logger)
    {
        string previousPassword = Environment.GetEnvironmentVariable("HARNESS_ADMIN_PASSWORD")!;
        Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", "CodeSeed@123456");
        string dbPath = Path.Combine(workRoot, $"code-seed-{Guid.NewGuid():N}.db");
        HarnessDatabase? database = null;
        try
        {
            HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
            config.Seed.Profile = "demo";
            database = HarnessDatabase.Create(
                new DatabaseOptions { Provider = "sqlite", ConnectionString = $"Data Source={dbPath}" },
                workRoot,
                null);
            database.Initialize();

            SeedReport first = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            SeedLayerResult codeLayer = first.Layers.Single(item => item.Name == "code");
            Assert(codeLayer.Inserted == 5, $"demo 空库应插入 5 个代码种子项，实际 {codeLayer.Inserted}");
            Assert(codeLayer.Categories.Select(item => item.Name).OrderBy(item => item, StringComparer.Ordinal)
                    .SequenceEqual(new[] { "agents", "mcp", "models", "skills", "tools" }),
                "代码种子分类应为 agents/mcp/models/skills/tools");
            Assert(codeLayer.Categories.All(item => item.Source.StartsWith("code:", StringComparison.Ordinal)),
                "分类 source 应带 code:类名");

            var models = new ModelConfigRepository(database);
            ModelConfigEntity model = (await models.FindAsync("code-demo-model"))!;
            Assert(model.SeedSource == "code:" + typeof(SeedProfiles).Namespace + ".Samples.CodeDemoModelSeedData",
                $"模型 SeedSource 应为代码类名，实际 {model.SeedSource}");
            Assert(await new ToolConfigRepository(database).FindAsync("plugin-demo-tool") is not null,
                "插件程序集里的代码种子类应被发现并插入");

            SeedReport second = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(second.Inserted == 0, $"重复执行不应新增，实际 {second.Inserted}");
            Assert(second.Layers.Single(item => item.Name == "code").Skipped == 5, "重复执行应跳过 5 个代码种子项");

            string baselineDescription = model.Description!;
            model.Description = "用户修改的代码种子模型";
            await models.UpdateAsync(model);
            var skills = new SkillConfigRepository(database);
            SkillConfigEntity skill = (await skills.FindAsync("code-demo-skill"))!;
            skill.Body = "用户修改的代码种子技能";
            await skills.UpdateAsync(skill);

            SeedReport third = await SeedService.RunAsync(database, config, repoRoot, SeedMode.MissingOnly, logger);
            Assert(third.Inserted == 0, "missing-only 不应新增");
            Assert((await models.FindAsync("code-demo-model"))!.Description == "用户修改的代码种子模型",
                "missing-only 不得覆盖代码种子行");
            Assert((await skills.FindAsync("code-demo-skill"))!.Body == "用户修改的代码种子技能",
                "missing-only 不得覆盖 IgnoreUpdateSeed 行");

            SeedReport forced = await SeedService.RunAsync(database, config, repoRoot, SeedMode.Force, logger);
            Assert((await models.FindAsync("code-demo-model"))!.Description == baselineDescription,
                "force 应重置未标记 IgnoreUpdateSeed 的代码种子行");
            Assert((await skills.FindAsync("code-demo-skill"))!.Body == "用户修改的代码种子技能",
                "force 下 [IgnoreUpdateSeed] 仍不覆盖已有数据");
            Assert(forced.Layers.Single(item => item.Name == "code").Categories
                    .Single(item => item.Name == "skills").Skipped == 1,
                "IgnoreUpdateSeed 在 force 下应计入 skipped");
            Assert((await models.GetAllAsync()).Count == 8, "force 不应删除代码种子行，也不应级联删除其他层");

            var errors = new List<string>();
            SeedClassCatalog.ValidateDescriptors(
                [
                    new CodeSeedDescriptor
                    {
                        ClassType = typeof(object), ClassName = "Demo.SeedA", EntityType = typeof(ModelConfigEntity),
                        Order = 900, IgnoreUpdate = false, Profile = "standard", Data = [], KeyOf = _ => string.Empty,
                        Category = "models",
                    },
                    new CodeSeedDescriptor
                    {
                        ClassType = typeof(object), ClassName = "Demo.SeedB", EntityType = typeof(ModelConfigEntity),
                        Order = 900, IgnoreUpdate = false, Profile = "standard", Data = [], KeyOf = _ => string.Empty,
                        Category = "models",
                    },
                ],
                errors);
            Assert(errors.Any(item => item.Contains("order 冲突", StringComparison.Ordinal) &&
                                      item.Contains("Demo.SeedA", StringComparison.Ordinal) &&
                                      item.Contains("Demo.SeedB", StringComparison.Ordinal)),
                "order 冲突错误应包含类名：" + string.Join(" | ", errors));
            Assert(errors.Any(item => item.Contains("实体类型重复", StringComparison.Ordinal) &&
                                      item.Contains("ModelConfigEntity", StringComparison.Ordinal)),
                "实体类型重复错误应指出实体：" + string.Join(" | ", errors));

            string missingKey = SeedClassCatalog.MissingKeyMessage(typeof(SessionEntity), "Demo.SessionSeed");
            Assert(missingKey.Contains("Demo.SessionSeed", StringComparison.Ordinal) &&
                   missingKey.Contains("SessionEntity", StringComparison.Ordinal) &&
                   missingKey.Contains("自然键", StringComparison.Ordinal),
                "缺自然键错误应包含类名与实体：" + missingKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_ADMIN_PASSWORD", previousPassword);
            database?.Dispose();
            try
            {
                if (File.Exists(dbPath))
                {
                    File.Delete(dbPath);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响测试结论。
            }
        }
    }

    /// <summary>
    /// SQL Server 映射静态审计（无实例时兜底）：
    /// TEXT 列不能有默认值/不能进索引；唯一索引宽度不超过 900 字节；保留字由 SqlSugar 统一引用。
    /// </summary>
    private static Task TestSqlServerMappingAsync()
    {
        Type[] entities =
        [
            typeof(AgentConfigEntity), typeof(ToolConfigEntity), typeof(McpServerConfigEntity),
            typeof(SkillConfigEntity), typeof(ModelConfigEntity), typeof(SessionEntity),
            typeof(ApprovalRuleEntity), typeof(MetaEntity), typeof(UserEntity), typeof(RoleEntity),
            typeof(UserRoleEntity), typeof(RolePermissionEntity), typeof(MenuEntity),
            typeof(RoleMenuEntity), typeof(UserMenuEntity), typeof(RoleParentEntity),
            typeof(AuthSessionEntity), typeof(AuthAuditEntity), typeof(PasswordHistoryEntity),
            typeof(ErrorLogEntity), typeof(OperationLogEntity),
        ];

        foreach (Type type in entities)
        {
            SugarTable table = type.GetCustomAttribute<SugarTable>()
                ?? throw new InvalidOperationException($"{type.Name} 缺少 SugarTable。");
            Assert(table.TableName.StartsWith("ah_", StringComparison.Ordinal), $"{type.Name} 表名不规范。");
            Assert(!string.IsNullOrWhiteSpace(table.TableDescription), $"{table.TableName} 缺少表描述。");

            PropertyInfo[] properties = type.GetProperties();
            SugarIndexAttribute[] indexes = type.GetCustomAttributes<SugarIndexAttribute>().ToArray();
            foreach (PropertyInfo property in properties)
            {
                SugarColumn? column = property.GetCustomAttribute<SugarColumn>();
                if (column is null)
                {
                    continue;
                }

                Assert(!string.IsNullOrWhiteSpace(column.ColumnDescription),
                    $"{table.TableName}.{property.Name} 缺少字段描述。");
                Assert(!column.ColumnName.Contains(']'), $"{table.TableName}.{column.ColumnName} 非法列名。");

                bool isText = string.Equals(column.ColumnDataType, "TEXT", StringComparison.OrdinalIgnoreCase);
                if (!isText)
                {
                    continue;
                }

                Assert(string.IsNullOrEmpty(column.DefaultValue),
                    $"{table.TableName}.{column.ColumnName} 为 TEXT，不能声明数据库默认值（SQL Server 不允许）。");
                foreach (SugarIndexAttribute index in indexes)
                {
                    Assert(!index.IndexFields.Keys.Contains(property.Name, StringComparer.OrdinalIgnoreCase),
                        $"{table.TableName}.{column.ColumnName} 为 TEXT，不能进入索引 {index.IndexName}。");
                }
            }

            foreach (SugarIndexAttribute index in indexes.Where(item => item.IsUnique))
            {
                int bytes = 0;
                foreach (string field in index.IndexFields.Keys)
                {
                    PropertyInfo property = type.GetProperty(field)
                        ?? throw new InvalidOperationException($"{table.TableName} 索引 {index.IndexName} 引用未知字段 {field}。");
                    SugarColumn column = property.GetCustomAttribute<SugarColumn>()
                        ?? throw new InvalidOperationException($"{table.TableName}.{field} 缺少 SugarColumn。");
                    int length = column.Length > 0 ? column.Length : 255;
                    bytes += column.ColumnDataType?.Equals("TEXT", StringComparison.OrdinalIgnoreCase) == true
                        ? 0
                        : length * 2;
                }

                Assert(bytes <= 900,
                    $"{table.TableName} 唯一索引 {index.IndexName} 宽度 {bytes} 字节超过 SQL Server 900 字节限制。");
            }
        }

        SugarColumn stack = typeof(ErrorLogEntity).GetProperty(nameof(ErrorLogEntity.StackTrace))!
            .GetCustomAttribute<SugarColumn>()!;
        Assert(string.Equals(stack.ColumnDataType, "TEXT", StringComparison.OrdinalIgnoreCase),
            "异常堆栈必须使用大文本类型，避免 SQL Server 8060 字节行限制。");
        SugarColumn payload = typeof(SessionEntity).GetProperty(nameof(SessionEntity.PayloadJson))!
            .GetCustomAttribute<SugarColumn>()!;
        Assert(string.IsNullOrEmpty(payload.DefaultValue),
            "PayloadJson 为 TEXT，不能声明数据库默认值。");
        return Task.CompletedTask;
    }

    /// <summary>
    /// SQL Server DDL 静态审计（无实例）：
    /// 默认值只能包一层引号、表名必须是 ah_* 复数形式、描述不能含未转义单引号。
    /// </summary>
    private static Task TestSqlServerDdlAsync()
    {
        Type[] entities =
        [
            typeof(AgentConfigEntity), typeof(ToolConfigEntity), typeof(McpServerConfigEntity),
            typeof(SkillConfigEntity), typeof(ModelConfigEntity), typeof(SessionEntity),
            typeof(ApprovalRuleEntity), typeof(MetaEntity), typeof(UserEntity), typeof(RoleEntity),
            typeof(UserRoleEntity), typeof(RolePermissionEntity), typeof(MenuEntity),
            typeof(RoleMenuEntity), typeof(UserMenuEntity), typeof(RoleParentEntity),
            typeof(AuthSessionEntity), typeof(AuthAuditEntity), typeof(PasswordHistoryEntity),
            typeof(ErrorLogEntity), typeof(OperationLogEntity),
        ];

        var database = new SqlSugarClient(new ConnectionConfig
        {
            DbType = DbType.SqlServer,
            ConnectionString = "Server=localhost;Database=harness-ddl;User Id=sa;Password=NotUsed!123;TrustServerCertificate=True;Connect Timeout=2",
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (_, column) => HarnessDatabase.NormalizeSqlServerColumnDefault(column),
            },
            MoreSettings = new ConnMoreSettings { SqlServerCodeFirstNvarchar = true },
        });

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        MethodInfo toDbColumn = typeof(CodeFirstProvider)
            .GetMethod("EntityColumnToDbColumn", flags)
            ?? throw new InvalidOperationException("SqlSugar 缺少 EntityColumnToDbColumn。");
        MethodInfo getCreateSql = typeof(DbMaintenanceProvider)
            .GetMethod("GetCreateTableSql", flags)
            ?? throw new InvalidOperationException("SqlSugar 缺少 GetCreateTableSql。");

        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Type type in entities)
        {
            EntityInfo info = database.EntityMaintenance.GetEntityInfoNoCache(type);
            tables.Add(info.DbTableName);
            Assert(!string.IsNullOrWhiteSpace(info.TableDescription), $"{info.DbTableName} 缺少表描述。");
            Assert(!info.TableDescription.Contains('\''), $"{info.DbTableName} 表描述不能含未转义单引号。");

            var columns = new List<DbColumnInfo>();
            foreach (EntityColumnInfo column in info.Columns.Where(item => !item.IsIgnore)
                         .OrderBy(item => item.CreateTableFieldSort))
            {
                columns.Add((DbColumnInfo)toDbColumn.Invoke(database.CodeFirst, [info, info.DbTableName, column])!);
            }

            string create = (string)getCreateSql.Invoke(database.DbMaintenance, [info.DbTableName, columns])!;
            Assert(create.StartsWith($"CREATE TABLE [{info.DbTableName}]", StringComparison.Ordinal),
                $"{info.DbTableName} 的建表语句对象名不正确：{create.Split('\n')[0]}");
            Assert(!create.Contains("CONSTRAINT TABLE", StringComparison.OrdinalIgnoreCase),
                $"{info.DbTableName} 出现非法约束名 TABLE。");

            foreach (EntityColumnInfo column in info.Columns.Where(item => !item.IsIgnore))
            {
                Assert(!string.IsNullOrWhiteSpace(column.ColumnDescription),
                    $"{info.DbTableName}.{column.DbColumnName} 缺少字段描述。");
                Assert(!column.ColumnDescription.Contains('\''),
                    $"{info.DbTableName}.{column.DbColumnName} 描述不能含未转义单引号。");

                string? defaultValue = column.DefaultValue;
                bool hasDefault = !string.IsNullOrEmpty(defaultValue) ||
                                  (defaultValue == "" && column.UnderType == typeof(string));
                if (!hasDefault)
                {
                    continue;
                }

                string value = defaultValue ?? "";
                if (value == "''")
                {
                    value = "";
                }

                Assert(!(value.Length >= 2 && value[0] == '\'' && value[^1] == '\''),
                    $"{info.DbTableName}.{column.DbColumnName} 默认值仍带引号：{value}");
                string sql = $"alter table [{info.DbTableName}] ADD DEFAULT '{value}' FOR [{column.DbColumnName}]";
                Assert(!(value.Length > 0 && sql.Contains("DEFAULT ''", StringComparison.Ordinal)),
                    $"{info.DbTableName}.{column.DbColumnName} 生成了双层引号默认值：{sql}");
            }
        }

        Assert(tables.Contains("ah_menus"), "菜单表名应为 ah_menus。");
        Assert(!tables.Contains("ah_menu"), "不应存在单数表名 ah_menu。");

        var quoted = new EntityColumnInfo { DefaultValue = "'default'" };
        HarnessDatabase.NormalizeSqlServerColumnDefault(quoted);
        Assert(quoted.DefaultValue == "default", "SQL Server 默认值应剥掉一层引号。");
        var empty = new EntityColumnInfo { DefaultValue = "''" };
        HarnessDatabase.NormalizeSqlServerColumnDefault(empty);
        Assert(empty.DefaultValue == "", "空字符串默认值应归一化为空串。");
        var numeric = new EntityColumnInfo { DefaultValue = "0" };
        HarnessDatabase.NormalizeSqlServerColumnDefault(numeric);
        Assert(numeric.DefaultValue == "0", "数字默认值不应被改写。");
        return Task.CompletedTask;
    }

    private static Task TestLogMaskingAsync()
    {
        const string json =
            "{\"username\":\"alice\",\"password\":\"P@ssw0rd\",\"nested\":{\"accessToken\":\"tok-123\"," +
            "\"mustChangePassword\":false},\"items\":[{\"secret\":\"s3cr3t\"}]," +
            "\"note\":\"Bearer abcdefghijklmnop\"}";
        string masked = SensitiveDataMasker.MaskJson(json, 4000);
        Assert(!masked.Contains("P@ssw0rd", StringComparison.Ordinal), "密码原文不应出现在日志参数中");
        Assert(!masked.Contains("tok-123", StringComparison.Ordinal), "访问令牌不应出现在日志参数中");
        Assert(!masked.Contains("s3cr3t", StringComparison.Ordinal), "数组内敏感字段也应脱敏");
        Assert(!masked.Contains("abcdefghijklmnop", StringComparison.Ordinal), "Bearer 令牌应脱敏");
        Assert(masked.Contains("\"mustChangePassword\":false", StringComparison.Ordinal),
            "mustChangePassword 是状态字段，不应被误脱敏");
        Assert(masked.Contains("\"username\":\"alice\"", StringComparison.Ordinal), "普通字段应保留");

        string text = SensitiveDataMasker.MaskText(
            "password=abc123&token: xyz Authorization=Bearer 1234567890abcdef", 2000);
        Assert(!text.Contains("abc123", StringComparison.Ordinal), "key=value 密码应脱敏");
        Assert(!text.Contains("xyz", StringComparison.Ordinal), "token: value 应脱敏");
        Assert(!text.Contains("1234567890abcdef", StringComparison.Ordinal), "文本中的 Bearer 应脱敏");

        string query = SensitiveDataMasker.MaskQuery("?user=alice&api_key=k-123&page=2", 2000);
        Assert(!query.Contains("k-123", StringComparison.Ordinal), "查询串中的 api_key 应脱敏");
        Assert(query.Contains("user=alice", StringComparison.Ordinal), "查询串普通参数应保留");

        string truncated = SensitiveDataMasker.Truncate(new string('x', 20), 5);
        Assert(truncated.StartsWith("xxxxx", StringComparison.Ordinal) && truncated.Contains("截断", StringComparison.Ordinal),
            "超长内容应按上限截断并标注");
        return Task.CompletedTask;
    }

    private static async Task TestLogStoreAsync(string workRoot, IHarnessLogger logger)
    {
        string dbPath = Path.Combine(workRoot, "logstore-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        using var database = HarnessDatabase.Create(new DatabaseOptions
        {
            Enabled = true,
            Provider = "sqlite",
            ConnectionString = $"Data Source={dbPath}",
            AutoMigrate = true,
        }, workRoot);
        database.Initialize();

        var store = new SqlSugarLogStore(database);
        var center = new LogCenter(store, new LogSettings
        {
            Enabled = true,
            MinimumLevel = "debug",
            QueueCapacity = 64,
            BatchSize = 4,
            RetentionDays = 30,
        }, logger);
        center.Start();
        try
        {
            center.TryWriteError(new ErrorLogEntity
            {
                Level = "error", TraceId = "trace-e1", UserId = "u1", Username = "alice",
                ExceptionType = "System.InvalidOperationException", Message = "boom e1",
                StackTrace = "stack-e1", Method = "POST", Path = "/api/admin/agents",
                Parameters = "{\"password\":\"***\"}", StatusCode = 500, DurationMs = 12.3,
            });
            center.TryWriteError(new ErrorLogEntity
            {
                Level = "warn", TraceId = "trace-e2", UserId = "u2", Username = "bob",
                ExceptionType = "BadHttpRequestException", Message = "bad request e2",
                Method = "POST", Path = "/api/admin/users", StatusCode = 400,
            });
            center.TryWriteOperation(new OperationLogEntity
            {
                Level = "info", TraceId = "trace-o1", Module = "agents", Action = "create",
                Target = "agent-a", Method = "POST", Path = "/api/admin/agents",
                Parameters = "{\"name\":\"agent-a\"}", StatusCode = 200, Success = true, Username = "alice",
            });
            center.TryWriteOperation(new OperationLogEntity
            {
                Level = "warn", TraceId = "trace-o2", Module = "users", Action = "delete",
                Target = "user-b", Method = "DELETE", Path = "/api/admin/users/user-b",
                StatusCode = 403, Success = false, Username = "bob", ErrorMessage = "forbidden",
            });
            await Task.Delay(300);

            LogRuntimeStats runtime = center.BuildRuntime();
            Assert(runtime.Accepted >= 4, $"日志中心应接受至少 4 条日志，实际 {runtime.Accepted}");

            await center.DisposeAsync();

            LogPage<ErrorLogEntity> byTrace = await store.QueryErrorsAsync(new LogQuery { TraceId = "trace-e1" });
            Assert(byTrace.Total == 1 && byTrace.Items[0].Message == "boom e1", "按 TraceId 过滤异常日志失败");

            LogPage<ErrorLogEntity> byLevel = await store.QueryErrorsAsync(new LogQuery { Level = "warn" });
            Assert(byLevel.Total == 1 && byLevel.Items[0].Username == "bob", "按级别过滤异常日志失败");

            LogPage<OperationLogEntity> byModule = await store.QueryOperationsAsync(
                new LogQuery { Module = "agents", Action = "create", Result = "success" });
            Assert(byModule.Total == 1 && byModule.Items[0].Target == "agent-a", "按模块/动作/结果过滤操作日志失败");

            LogPage<OperationLogEntity> failed = await store.QueryOperationsAsync(new LogQuery { Result = "failure" });
            Assert(failed.Total == 1 && failed.Items[0].StatusCode == 403, "失败结果过滤应命中 403 记录");

            LogPage<OperationLogEntity> paged = await store.QueryOperationsAsync(new LogQuery { Page = 2, PageSize = 1 });
            Assert(paged.Total == 2 && paged.Items.Count == 1 && paged.Page == 2, "操作日志分页不正确");

            LogPage<OperationLogEntity> keyword = await store.QueryOperationsAsync(new LogQuery { Keyword = "forbidden" });
            Assert(keyword.Total == 1, "关键字应能匹配错误消息");

            await new AuthAuditRepository(database).InsertAsync(new AuthAuditEntity
            {
                At = DateTime.UtcNow, Category = "auth", Action = "login.failed", Success = false,
                Username = "alice", Reason = "用户名或密码错误", TraceId = "trace-login",
                Ip = "127.0.0.1", UserAgent = "selftest-ua", Detail = "用户名或密码错误",
            });
            LogPage<AuthAuditEntity> login = await store.QueryLoginAsync(new LogQuery { TraceId = "trace-login" });
            Assert(login.Total == 1 && login.Items[0].Reason == "用户名或密码错误", "登录日志应带失败原因与 TraceId");
            Assert(login.Items[0].UserAgent == "selftest-ua", "登录日志应记录 User-Agent");

            await store.InsertErrorsAsync([new ErrorLogEntity
            {
                At = DateTime.UtcNow.AddDays(-60), Level = "error", ExceptionType = "Old",
                Message = "old entry", Method = "GET", Path = "/old",
            }]);
            int deleted = await store.DeleteBeforeAsync(DateTime.UtcNow.AddDays(-30), LogKind.Error);
            Assert(deleted == 1, $"按时间清理应删除 1 条旧日志，实际 {deleted}");
            Assert((await store.QueryErrorsAsync(new LogQuery { Keyword = "old entry" })).Total == 0, "清理后旧日志应不可见");
        }
        finally
        {
            await center.DisposeAsync();
        }
    }

    private static Task TestLogConfigAsync(string repoRoot)
    {
        HarnessConfig config = ConfigLoader.Load(null, repoRoot, validate: false);
        config.Logs.MinimumLevel = "verbose";
        ConfigValidationResult invalidLevel = ConfigLoader.Validate(config, repoRoot);
        Assert(!invalidLevel.IsValid, "非法日志级别应被启动校验拦截");
        Assert(invalidLevel.Errors.Any(item => item.Contains("logs.minimumLevel", StringComparison.Ordinal)),
            "错误信息应指出 logs.minimumLevel");

        config.Logs.MinimumLevel = "info";
        config.Logs.QueueCapacity = 8;
        Assert(!ConfigLoader.Validate(config, repoRoot).IsValid, "过小的队列容量应被拦截");

        config.Logs.QueueCapacity = 2048;
        config.Logs.BatchSize = 4096;
        Assert(!ConfigLoader.Validate(config, repoRoot).IsValid, "批量大于队列容量应被拦截");

        config.Logs.BatchSize = 64;
        config.Logs.RetentionDays = 0;
        Assert(!ConfigLoader.Validate(config, repoRoot).IsValid, "保留天数为 0 应被拦截");

        string? previous = Environment.GetEnvironmentVariable("HARNESS_LOG_LEVEL");
        try
        {
            Environment.SetEnvironmentVariable("HARNESS_LOG_LEVEL", "warn");
            HarnessConfig overridden = ConfigLoader.Load(null, repoRoot, validate: false);
            Assert(overridden.Logs.MinimumLevel == "warn",
                $"HARNESS_LOG_LEVEL 未生效：{overridden.Logs.MinimumLevel}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_LOG_LEVEL", previous);
        }

        return Task.CompletedTask;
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

/// <summary>自测用后台智能体：把执行委托给测试代码，便于模拟延迟、失败与超时。</summary>
internal sealed class SelfTestBackgroundAgent(
    Func<IReadOnlyList<ChatMessage>, AgentRunOptions?, CancellationToken, Task<AgentResponse>> run) : AIAgent
{
    public override Task<AgentResponse> RunAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
        => run(messages, options, cancellationToken);

    public override IAsyncEnumerable<AgentResponseUpdate> RunStreamingAsync(
        IReadOnlyList<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("自测后台智能体不支持流式运行。");
}

/// <summary>自测类技能：验证注册、发现、资源读取、脚本执行与审批一致性。</summary>
[AgentSkill(Name = "selftest-class-skill", Description = "自测类技能：提供模板资源与检查脚本。")]
public sealed class SelfTestClassSkill : IAgentClassSkill
{
    public string Name => "selftest-class-skill";

    public string Description => "自测类技能";

    public string Body => "# 自测类技能\n\n用于验证类技能链路。";

    public IReadOnlyList<string> Resources => ["references/template.md"];

    public IReadOnlyList<string> Scripts => ["scripts/check.sh"];

    public Task<string> ReadResourceAsync(string path, CancellationToken cancellationToken = default)
    {
        string content = path switch
        {
            "references/template.md" => "# 模板\n- 变更\n- 验证\n",
            "scripts/check.sh" => "#!/usr/bin/env bash\necho class-skill-ok\n",
            _ => throw new FileNotFoundException($"未找到资源 {path}"),
        };

        return Task.FromResult(content);
    }

    public Task<string> RunScriptAsync(string script, string arguments, CancellationToken cancellationToken = default)
        => Task.FromResult($"类技能脚本已执行：{script} 参数={arguments}");
}

/// <summary>
/// 自测插件：通过配置加载 CLI 程序集并实例化本类，验证四类扩展点都能被注册与发现。
/// 这是一个真实插件的最小实现，可作为扩展指南的参考代码。
/// </summary>
public sealed class SelfTestHarnessPlugin : IHarnessPlugin
{
    public string Name => "selftest-plugin";

    public string Description => "自测用插件：注册模型 Provider、工具、MCP 传输与技能来源";

    public string? Version => "1.0.0";

    public void Configure(HarnessPluginContext context)
    {
        context.RegisterModelProvider(new SelfTestModelProvider());
        context.RegisterToolPlugin(new SelfTestToolPlugin());
        context.RegisterMcpTransport(new SelfTestMcpTransportFactory());
        context.RegisterSkillSource(new SelfTestSkillSource());
    }
}

public sealed class SelfTestModelProvider : IModelProviderFactory
{
    public string Name => "selftest-provider";

    public string Description => "自测模型 Provider";

    public bool RequiresApiKey => false;

    public bool IsOffline => true;

    public IChatClient Create(ModelConnection connection, ModelSettings settings, IHarnessLogger logger)
        => new MockChatClient();
}

public sealed class SelfTestToolPlugin : IToolPlugin
{
    public string Name => "selftest-tools";

    public string Description => "自测工具插件";

    public string Category => "test";

    public IEnumerable<AITool> CreateTools(ToolPluginContext context)
    {
        yield return AIFunctionFactory.Create(
            () => "selftest-ok",
            "selftest_tool",
            "自测工具：返回固定字符串。",
            category: "test");
    }
}

public sealed class SelfTestMcpTransportFactory : IMcpTransportFactory
{
    public string Name => "selftest-transport";

    public string Description => "自测 MCP 传输";

    public Task<IMcpTransport> CreateAsync(McpServerConfig config, IHarnessLogger logger, CancellationToken cancellationToken)
        => Task.FromResult<IMcpTransport>(new SelfTestMcpTransport());
}

public sealed class SelfTestMcpTransport : IMcpTransport
{
    public bool IsAlive => false;

    public Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task SendNotificationAsync(string method, object? parameters, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class SelfTestSkillSource : ISkillSource
{
    public string Type => "selftest-skill";

    public string Description => "自测技能来源";

    public Task<IReadOnlyList<AgentSkill>> LoadAsync(SkillSourceContext context, CancellationToken cancellationToken = default)
    {
        string directory = Path.Combine(Path.GetTempPath(), "agent-harness-selftest-skill");
        IReadOnlyList<AgentSkill> skills = new List<AgentSkill>
        {
            new()
            {
                Name = "selftest-skill",
                Description = "来自插件技能来源",
                Body = "# 插件技能",
                DirectoryPath = directory,
                SkillFilePath = Path.Combine(directory, "SKILL.md"),
                SourceType = "selftest-skill",
            },
        };
        return Task.FromResult(skills);
    }
}

/// <summary>自测用流式客户端：先输出一段文本，然后挂起直到取消，用于验证取消时保留部分回复。</summary>
public sealed class PartialStreamingChatClient : IChatClient
{
    public string ProviderName => "partial-stream";

    public Task<ChatResponse> GetResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new ChatResponse(ChatMessage.Assistant("整段回复"), ChatFinishReason.Stop));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var first = new ChatResponseUpdate { Role = ChatRole.Assistant };
        first.Contents.Add(new TextContent("部分回复"));
        yield return first;

        await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
    }

    public void Dispose()
    {
    }
}
