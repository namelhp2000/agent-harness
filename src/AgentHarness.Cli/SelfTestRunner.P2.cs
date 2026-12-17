using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.ChatClients;
using AgentHarness.Core.Commands;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Core.Hooks;
using AgentHarness.Core.Providers;
using AgentHarness.Core.Tools;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    /// <summary>斜杠命令：只展开已配置命令，未知/路径开头不误判，参数策略生效。</summary>
    private static Task TestCommandsAsync()
    {
        var commands = new List<CommandDefinition>
        {
            new() { Name = "review", Description = "审查", Template = "请审查：{args}" },
            new() { Name = "noargs", Description = "无参数", Template = "固定提示", AllowArguments = false },
            new() { Name = "disabled", Description = "停用", Template = "x", Enabled = false },
        };

        Assert(CommandCatalog.TryMatch("/review 并发安全", commands, out CommandDefinition? review, out string args),
            "应识别 /review");
        Assert(review!.Name == "review" && args == "并发安全", $"参数解析错误：{args}");
        Assert(CommandCatalog.Expand(review, args) == "请审查：并发安全", "模板参数应被替换");

        Assert(!CommandCatalog.TryMatch("/usr/bin/ls", commands, out _, out _), "路径不应被当作命令");
        Assert(!CommandCatalog.TryMatch("/unknown", commands, out _, out _), "未知命令不应误判");
        Assert(!CommandCatalog.TryMatch("/disabled", commands, out _, out _), "停用命令不应匹配");

        Assert(CommandCatalog.TryMatch("/review", commands, out CommandDefinition? bare, out string empty), "无参数也应匹配");
        Assert(CommandCatalog.Expand(bare!, empty) == "请审查：", "空参数替换为空字符串");

        bool rejected = false;
        try
        {
            CommandCatalog.Expand(commands[1], "多余参数");
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }

        Assert(rejected, "不允许参数的命令带参数应被拒绝");
        return Task.CompletedTask;
    }

    /// <summary>hooks：默认关闭、匹配工具、失败策略 abort 会中止工具调用，输出进入审计。</summary>
    private static async Task TestHooksAsync(string workRoot, IHarnessLogger logger)
    {
        string root = Path.Combine(workRoot, "hooks-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);

        var disabled = new HookRunner(new HookOptions { Enabled = false, WorkspaceRoot = root }, logger);
        var disabledOutcome = await disabled.RunAsync("pre_tool", new Dictionary<string, string?> { ["tool"] = "now" }, CancellationToken.None);
        Assert(disabledOutcome.Count == 0, "hooks 默认关闭时不应执行");

        var options = new HookOptions { Enabled = true, WorkspaceRoot = root };
        options.Items.Add(new HookDefinition
        {
            Event = "pre_tool",
            Command = "echo tool=$HARNESS_TOOL",
            Match = "write_file",
        });
        var runner = new HookRunner(options, logger);
        IReadOnlyList<HookOutcome> matched = await runner.RunAsync(
            "pre_tool",
            new Dictionary<string, string?> { ["tool"] = "write_file" },
            CancellationToken.None);
        Assert(matched.Count == 1 && matched[0].Ok, "匹配的 pre_tool hook 应成功执行");
        Assert(matched[0].Output.Contains("tool=write_file", StringComparison.Ordinal), $"hook 应拿到工具名：{matched[0].Output}");

        IReadOnlyList<HookOutcome> skipped = await runner.RunAsync(
            "pre_tool",
            new Dictionary<string, string?> { ["tool"] = "read_file" },
            CancellationToken.None);
        Assert(skipped.Count == 0, "不匹配的工具不应执行 hook");

        // 失败策略 abort：工具不会被真正执行，模型收到错误结果。
        var client = new ScriptedChatClient()
            .ThenCallTools(("now", "{}"))
            .ThenText("结束");
        HarnessOptions harness = BaseOptions(root, PolicyToolApprovalPolicy.DenyAllTools);
        harness.Hooks = new HookOptions { Enabled = true, WorkspaceRoot = root };
        harness.Hooks.Items.Add(new HookDefinition
        {
            Event = "pre_tool",
            Command = "exit 7",
            FailurePolicy = "abort",
        });

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, harness, logger);
        AgentSession session = await runtime.Agent.CreateSessionAsync();
        AgentResponse response = await runtime.Agent.RunAsync("现在几点", session);
        FunctionResultContent toolResult = session.ChatHistory
            .SelectMany(message => message.FunctionResults)
            .Single();
        Assert(toolResult.IsError, "abort 策略下工具结果应为错误");
        Assert(toolResult.Result.Contains("Hook", StringComparison.Ordinal), $"错误信息应说明 hook 中止：{toolResult.Result}");
        Assert(response.Text.Contains("结束", StringComparison.Ordinal), "模型应继续完成本轮回答");
    }

    /// <summary>仓库地图：限制条目/深度生成摘要，关闭时不注入。</summary>
    private static Task TestRepoMapAsync(string workRoot)
    {
        string root = Path.Combine(workRoot, "repomap-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        File.WriteAllText(Path.Combine(root, "package.json"), "{}");
        File.WriteAllText(Path.Combine(root, "README.md"), "# demo");
        File.WriteAllText(Path.Combine(root, "src", "a.cs"), "class A {}");
        File.WriteAllText(Path.Combine(root, "src", "b.cs"), "class B {}");
        File.WriteAllText(Path.Combine(root, "docs", "guide.md"), "# guide");

        var provider = new RepoMapProvider(new RepoMapOptions
        {
            WorkspaceRoot = root,
            Enabled = true,
            MaxDepth = 2,
            MaxEntries = 100,
            MaxChars = 4000,
            RefreshSeconds = 60,
        });
        string? summary = provider.GetSummary(refresh: true);
        Assert(summary is not null, "启用时应生成仓库地图");
        Assert(summary!.Contains(".cs × 2", StringComparison.Ordinal), $"应统计语言分布：{summary}");
        Assert(summary.Contains("package.json", StringComparison.Ordinal), "应列出关键文件");
        Assert(summary.Contains("src/", StringComparison.Ordinal), "应列出主要目录");

        RepoMapStats stats = provider.Snapshot()!;
        Assert(stats.Files >= 5, $"文件数应至少为 5，实际 {stats.Files}");
        Assert(stats.Chars > 0 && stats.Chars <= 4000, $"摘要长度应在限制内，实际 {stats.Chars}");

        var disabled = new RepoMapProvider(new RepoMapOptions { WorkspaceRoot = root, Enabled = false });
        Assert(disabled.GetSummary(refresh: true) is null, "关闭时不应生成摘要");
        return Task.CompletedTask;
    }

    /// <summary>文件级回退：记录写前快照；不覆盖外部修改；支持新建/删除与大文件跳过。</summary>
    private static async Task TestFileSnapshotsAsync(string workRoot)
    {
        string root = Path.Combine(workRoot, "filesnap-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "note.txt");
        File.WriteAllText(path, "v1");

        var tracker = new FileChangeTracker(new FileChangeTrackerOptions { WorkspaceRoot = root, MaxBytes = 1024 });
        await tracker.CaptureBeforeAsync("write_file", "note.txt");
        File.WriteAllText(path, "v2");
        await tracker.CaptureAfterAsync("write_file", "note.txt");
        IReadOnlyList<FileSnapshotRecord> snapshots = tracker.Drain();
        Assert(snapshots.Count == 1 && snapshots[0].Existed, "应记录一个已存在文件的快照");
        Assert(Convert.FromBase64String(snapshots[0].BeforeBase64!) is { } before &&
               System.Text.Encoding.UTF8.GetString(before) == "v1", "快照应保存写前内容");

        FileRestoreResult restored = await FileSnapshotRestorer.RestoreAsync(root, snapshots, overwriteExternal: false, maxBytes: 1024);
        Assert(restored.Restored == 1 && File.ReadAllText(path) == "v1", "回退应恢复写前内容");

        // 外部修改后再回退：默认跳过，不能覆盖用户改动。
        File.WriteAllText(path, "v3");
        FileRestoreResult conflict = await FileSnapshotRestorer.RestoreAsync(root, snapshots, overwriteExternal: false, maxBytes: 1024);
        Assert(conflict.Restored == 0 && conflict.Skipped == 1 && File.ReadAllText(path) == "v3",
            "检测到外部修改时应跳过回退");

        // 新建文件：回退应删除。
        string created = Path.Combine(root, "created.txt");
        var createTracker = new FileChangeTracker(new FileChangeTrackerOptions { WorkspaceRoot = root });
        await createTracker.CaptureBeforeAsync("write_file", "created.txt");
        File.WriteAllText(created, "new");
        await createTracker.CaptureAfterAsync("write_file", "created.txt");
        FileRestoreResult createdResult = await FileSnapshotRestorer.RestoreAsync(
            root, createTracker.Drain(), overwriteExternal: false, maxBytes: 1024);
        Assert(createdResult.Restored == 1 && !File.Exists(created), "新建文件的回退应删除文件");

        // 删除文件：回退应恢复。
        var deleteTracker = new FileChangeTracker(new FileChangeTrackerOptions { WorkspaceRoot = root });
        await deleteTracker.CaptureBeforeAsync("delete_file", "note.txt");
        File.Delete(path);
        await deleteTracker.CaptureAfterAsync("delete_file", "note.txt");
        FileRestoreResult deleteResult = await FileSnapshotRestorer.RestoreAsync(
            root, deleteTracker.Drain(), overwriteExternal: false, maxBytes: 1024);
        Assert(deleteResult.Restored == 1 && File.ReadAllText(path) == "v3", "删除文件的回退应恢复原内容");

        // 超过快照上限：标记跳过，回退时明确报告。
        File.WriteAllText(path, new string('x', 64));
        var bigTracker = new FileChangeTracker(new FileChangeTrackerOptions { WorkspaceRoot = root, MaxBytes = 8 });
        await bigTracker.CaptureBeforeAsync("write_file", "note.txt");
        File.WriteAllText(path, "small");
        await bigTracker.CaptureAfterAsync("write_file", "note.txt");
        IReadOnlyList<FileSnapshotRecord> big = bigTracker.Drain();
        Assert(big.Count == 1 && big[0].Skipped, "超大文件应标记为跳过");
        FileRestoreResult bigResult = await FileSnapshotRestorer.RestoreAsync(root, big, overwriteExternal: false, maxBytes: 8);
        Assert(bigResult.Skipped == 1 && bigResult.Items[0].Reason is { Length: > 0 }, "跳过原因应可展示");
    }
}
