using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Tools;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    /// <summary>工具调用超限/中断时，历史中不能留下「有调用无结果」的消息（否则会话不可重放）。</summary>
    private static async Task TestToolLimitHistoryAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTools(("now", "{}"), ("now", "{}"))
            .ThenText("结束");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.MaxToolCalls = 1;

        await using HarnessRuntime runtime = await HarnessAgentFactory
            .CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        await runtime.Agent.RunAsync("同时调用两个工具", session);

        int dangling = session.ChatHistory.Count(message =>
            message.Role == ChatRole.Assistant && message.FunctionCalls.Any() &&
            message.FunctionCalls.Any(call => !session.ChatHistory
                .SelectMany(item => item.FunctionResults)
                .Any(result => result.CallId == call.CallId)));
        Assert(dangling == 0, $"超限后历史仍存在 {dangling} 条悬空工具调用");

        int results = session.ChatHistory.SelectMany(message => message.FunctionResults).Count();
        Assert(results == 2, $"两个调用都应回填结果（成功或错误），实际 {results} 条");
        Assert(SessionHistoryRepair.Repair(session.ChatHistory) == 0, "修复器不应再发现缺失结果");

        // 直接构造一条「助手调用但无结果」的历史，验证修复器会补齐并保持顺序。
        var history = new List<ChatMessage> { ChatMessage.User("历史") };
        var assistant = new ChatMessage(ChatRole.Assistant);
        assistant.Contents.Add(new FunctionCallContent(
            "call-missing",
            "now",
            JsonDocument.Parse("{}").RootElement.Clone(),
            "{}"));
        history.Add(assistant);

        int repaired = SessionHistoryRepair.Repair(history);
        Assert(repaired == 1, $"应补齐 1 个缺失结果，实际 {repaired}");
        Assert(history.Count == 3 && history[2].Role == ChatRole.Tool, "缺失结果应作为紧邻的工具消息插入");
        Assert(history[2].FunctionResults.Single().CallId == "call-missing", "补齐结果的 CallId 必须与调用一致");
    }

    /// <summary>运行中上下文超预算时，应在下一次模型调用前压缩，而不是等整轮结束。</summary>
    private static async Task TestMidRunCompactionAsync(string workRoot, IHarnessLogger logger)
    {
        var client = new ScriptedChatClient()
            .ThenCallTool("now", "{}")
            .ThenText("压缩后完成");

        HarnessOptions options = BaseOptions(workRoot, PolicyToolApprovalPolicy.DenyAllTools);
        options.EnableCompaction = true;
        options.CompactionStrategy = CompactionStrategies.Sliding;
        options.CompactionTokenBudget = 300;
        options.MinRetainedMessages = 2;

        await using HarnessRuntime runtime = await HarnessAgentFactory
            .CreateAsync(client, options, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();

        // 预置一段超过预算的历史（每条约 100 token）。
        for (int i = 0; i < 8; i++)
        {
            session.ChatHistory.Add(ChatMessage.User(new string('历', 300) + i));
        }

        var events = new List<AgentEvent>();
        var sink = new DelegateAgentEventSink(agentEvent => events.Add(agentEvent));
        await runtime.Agent.RunAsync("继续", session, new AgentRunOptions { EventSink = sink });

        List<ModelRequestEvent> requests = events.OfType<ModelRequestEvent>().ToList();
        Assert(requests.Count > 0, "应至少发出一次模型请求事件");
        Assert(events.OfType<CompactionEvent>().Any(), "运行中应发出压缩事件");
        Assert(
            requests[0].MessageCount < 9,
            $"压缩应发生在第一次模型调用之前，实际首轮消息数 {requests[0].MessageCount}");
        Assert(session.EstimateTokenCount() < 1000, $"压缩后历史应显著缩小，实际 {session.EstimateTokenCount()} tokens");
    }

    /// <summary>项目规则文件按「上层 &lt; 工作区根 &lt; 子目录」注入，并保留来源。</summary>
    private static async Task TestProjectRulesAsync(string workRoot, IHarnessLogger logger)
    {
        string root = Path.Combine(workRoot, "rules-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, ".harness", "rules"));
        File.WriteAllText(Path.Combine(root, "AGENTS.md"), "# 根规则\n- 使用中文回答\n- 修改前先读代码");
        File.WriteAllText(Path.Combine(root, "src", "CLAUDE.md"), "# 子目录规则\n- 测试文件放在 tests/");
        File.WriteAllText(Path.Combine(root, ".harness", "rules", "team.md"), "# 团队规则\n- 提交信息用中文");

        var provider = new ProjectRulesProvider(new ProjectRulesProviderOptions
        {
            WorkspaceRoot = root,
            IncludeParentDirectories = false,
            MaxDepth = 2,
        });

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(
            new ScriptedChatClient(),
            new HarnessOptions { WorkspaceRoot = root, EnableProjectRules = false },
            logger);
        AIContext context = await provider.InvokingAsync(
            new InvokingContext(runtime.CoreAgent, new AgentSession(), new AIContext()));

        string instructions = context.Instructions ?? string.Empty;
        Assert(instructions.Contains("项目规则（自动加载）", StringComparison.Ordinal), "应注入项目规则标题");
        Assert(instructions.Contains("根规则", StringComparison.Ordinal), "应包含工作区根规则");
        Assert(instructions.Contains("子目录规则", StringComparison.Ordinal), "应包含子目录规则");
        Assert(instructions.Contains("团队规则", StringComparison.Ordinal), "应包含 .harness/rules 规则");
        Assert(
            instructions.IndexOf("根规则", StringComparison.Ordinal) <
            instructions.IndexOf("子目录规则", StringComparison.Ordinal),
            "工作区根规则应排在子目录规则之前");

        IReadOnlyList<ProjectRuleFile> files = provider.Files;
        Assert(files.Count == 3, $"应加载 3 个规则文件，实际 {files.Count}：{string.Join(", ", files.Select(f => f.RelativePath))}");
        Assert(files.Any(file => file.Scope == "子目录"), "子目录规则应标注作用域");
    }

    /// <summary>edit_file：唯一匹配替换、多匹配拒绝、replaceAll、dryRun 与 diff 输出。</summary>
    private static Task TestEditFileAsync(string workRoot)
    {
        string root = Path.Combine(workRoot, "edit-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "sample.txt");
        File.WriteAllText(path, "alpha\nbeta\ngamma\nbeta\n");

        var tools = new FileSystemTools(root);
        Assert(tools.CreateTools().Any(tool => tool.Name == "edit_file"), "应暴露 edit_file 工具");

        string ambiguous = tools.EditFile("sample.txt", "beta", "BETA");
        Assert(ambiguous.Contains("匹配 2 处", StringComparison.Ordinal), $"多匹配应拒绝，实际：{ambiguous}");
        Assert(File.ReadAllText(path).Contains("beta", StringComparison.Ordinal), "拒绝时不应写入文件");

        string diffPreview = tools.EditFile("sample.txt", "gamma", "GAMMA", dryRun: true);
        Assert(diffPreview.Contains("--- a/sample.txt", StringComparison.Ordinal), "应返回 unified diff 头");
        Assert(diffPreview.Contains("+GAMMA", StringComparison.Ordinal), "diff 应包含新增行");
        Assert(!File.ReadAllText(path).Contains("GAMMA", StringComparison.Ordinal), "dryRun 不应写入文件");

        string applied = tools.EditFile("sample.txt", "gamma", "GAMMA");
        Assert(applied.Contains("-gamma", StringComparison.Ordinal), "应用后 diff 应包含删除行");
        Assert(File.ReadAllText(path).Contains("GAMMA", StringComparison.Ordinal), "应用后文件应更新");

        string all = tools.EditFile("sample.txt", "beta", "BETA", replaceAll: true);
        Assert(all.Contains("替换 2 处", StringComparison.Ordinal), $"replaceAll 应替换全部匹配，实际：{all}");
        Assert(File.ReadAllText(path).Split("BETA").Length - 1 == 2, "两处 beta 都应被替换");

        string missing = tools.EditFile("sample.txt", "不存在的片段", "x");
        Assert(missing.Contains("未找到", StringComparison.Ordinal), $"未匹配应给出明确错误，实际：{missing}");
        return Task.CompletedTask;
    }
}
