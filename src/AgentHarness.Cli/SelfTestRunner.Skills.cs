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
using AgentHarness.Hosting.Seed.Seeds;
using AgentHarness.Hosting.Security;

namespace AgentHarness.Cli;

internal static partial class SelfTestRunner
{
    private static async Task TestSkillsAsync(string repoRoot, IHarnessLogger logger)
    {
        string skillsRoot = Path.Combine(repoRoot, "skills");
        AgentSkillsSource source = AgentSkillsSource.FromDirectories([skillsRoot], logger);
        Assert(source.Skills.Count > 0, $"未在 {skillsRoot} 发现技能");

        // 目录扫描结果已按路径排序：显式挑选仓库内置技能，避免把导入技能（可能依赖外部环境）当作用例。
        AgentSkill skill = source.Skills.FirstOrDefault(item =>
                                item.Name.Equals("workspace-inspector", StringComparison.OrdinalIgnoreCase))
                            ?? source.Skills.First(item => item.Scripts.Count > 0 && item.Resources.Count > 0);
        var provider = new AgentSkillsProvider(source, new AgentSkillsProviderOptions { EnableScripts = true }, logger);
        var dummyAgent = new ChatClientAgent(new MockChatClient());
        var session = new AgentSession();

        AIContext context = await provider.InvokingAsync(new InvokingContext(dummyAgent, session, new AIContext()));
        List<AITool> tools = context.Tools?.ToList() ?? [];
        Assert(tools.Any(t => t.Name == "load_skill"), "应暴露 load_skill 工具");
        Assert(tools.Any(t => t.Name == "run_skill_script"), "应暴露 run_skill_script 工具");
        Assert(tools.All(t => t.IsSystem), "技能工具应标记为系统工具（不进入用户工具清单）");
        Assert(context.Instructions?.Contains(skill.Name, StringComparison.Ordinal) == true, "指令中应广告技能名");

        var invoker = new ToolInvoker(logger, new ToolInvokerOptions
        {
            // 技能脚本声明必须在沙箱中执行：宿主测试需像生产一样提供沙箱实例。
            Sandbox = new ProcessToolSandbox(new ProcessToolSandboxOptions { RootDirectory = skill.DirectoryPath }),
        });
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

        // 来源归类与重名优先级：imported 覆盖 builtin，被覆盖方进入冲突列表而不是静默消失。
        static AgentSkill Fake(string name, string origin, string directory) => new()
        {
            Name = name,
            Description = string.Empty,
            Body = string.Empty,
            DirectoryPath = directory,
            SkillFilePath = Path.Combine(directory, "SKILL.md"),
            SourceType = "directory",
            Origin = origin,
        };

        var merged = new AgentSkillsSource();
        merged.Add(Fake("dup-skill", "builtin", "/tmp/skills/dup-skill"));
        merged.Add(Fake("dup-skill", "imported", "/tmp/skills/imported/dup-skill"));
        Assert(string.Equals(merged.Skills.Single().Origin, "imported", StringComparison.Ordinal),
            "同名技能应由 imported 覆盖 builtin");
        Assert(merged.Conflicts.Count == 1 &&
               string.Equals(merged.Conflicts[0].IgnoredOrigin, "builtin", StringComparison.Ordinal),
            "应记录被覆盖的技能来源");

        merged.Add(Fake("dup-skill", "external", "/tmp/extra/dup-skill"));
        Assert(string.Equals(merged.Skills.Single().Origin, "imported", StringComparison.Ordinal),
            "external 不应覆盖 imported");

        Assert(AgentSkillsSource.GlobMatch("web-search", "web-*"), "include 通配应匹配前缀");
        Assert(!AgentSkillsSource.GlobMatch("answer-format", "web-*"), "include 通配不应误匹配");
    }

    /// <summary>
    /// 技能脚本编码：子进程强制 UTF-8 + Windows 代码页模拟。
    /// 在没有修复时，PYTHONIOENCODING=cp936 会让 Python 输出 GBK 字节，父进程按 UTF-8 读取即乱码。
    /// </summary>
    private static async Task TestSkillScriptEncodingAsync(string workRoot, IHarnessLogger logger)
    {
        string directory = Path.Combine(workRoot, "encoding-skill");
        Directory.CreateDirectory(Path.Combine(directory, "scripts"));
        File.WriteAllText(Path.Combine(directory, "SKILL.md"),
            "---\nname: encoding-probe\ndescription: 编码验证\n---\n\n# encoding probe\n", Encoding.UTF8);
        string script = Path.Combine(directory, "scripts", "probe.py");
        File.WriteAllText(script, """
            import json, sys
            print(json.dumps({
                "encoding": getattr(sys.stdout, "encoding", ""),
                "title": "中文标题：OpenAI 发布新模型",
                "snippet": "摘要：UTF-8 与 emoji 😀 验证",
            }, ensure_ascii=False))
            """, new UTF8Encoding(false));

        var skill = new AgentSkill
        {
            Name = "encoding-probe",
            Description = "编码验证",
            Body = string.Empty,
            DirectoryPath = directory,
            SkillFilePath = Path.Combine(directory, "SKILL.md"),
            SourceType = "directory",
            Origin = "builtin",
        };
        skill.Scripts.Add("scripts/probe.py");

        string? originalIoEncoding = Environment.GetEnvironmentVariable("PYTHONIOENCODING");
        string? originalUtf8 = Environment.GetEnvironmentVariable("PYTHONUTF8");
        try
        {
            // 模拟 Windows 中文代码页：子进程默认 stdout 会变成 cp936。
            Environment.SetEnvironmentVariable("PYTHONIOENCODING", "cp936");
            Environment.SetEnvironmentVariable("PYTHONUTF8", "0");
            var runner = new SkillScriptRunner(true, TimeSpan.FromSeconds(30), logger);
            string output = await runner.RunAsync(skill, script, string.Empty);
            Assert(output.Contains("exit_code=0", StringComparison.Ordinal), $"编码探针应成功执行：{output}");
            Assert(output.Contains("中文标题：OpenAI 发布新模型", StringComparison.Ordinal),
                $"中文输出不应乱码：{output}");
            Assert(output.Contains("😀", StringComparison.Ordinal), $"emoji 不应丢失：{output}");
            Assert(output.Contains("\"encoding\": \"utf-8\"", StringComparison.OrdinalIgnoreCase),
                $"Python stdout 应被强制为 UTF-8：{output}");
            Assert(!output.Contains("锛", StringComparison.Ordinal) &&
                   !output.Contains("銆", StringComparison.Ordinal), $"不应出现 GBK 乱码残留：{output}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PYTHONIOENCODING", originalIoEncoding);
            Environment.SetEnvironmentVariable("PYTHONUTF8", originalUtf8);
        }

        // 截断不能切断代理对，否则 JSON 序列化会出现非法 UTF-16。
        string sample = new string('a', 9) + "😀" + "tail";
        string truncated = SkillScriptRunner.TruncateSafe(sample, 10, "...");
        Assert(truncated == new string('a', 9) + "...", $"截断应避开代理对：{truncated}");
        Assert(!HasLoneSurrogate(truncated), "截断结果不应包含孤立代理字符");

        static bool HasLoneSurrogate(string value)
        {
            for (int index = 0; index < value.Length; index++)
            {
                if (char.IsHighSurrogate(value[index]))
                {
                    if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                    {
                        return true;
                    }

                    index++;
                }
                else if (char.IsLowSurrogate(value[index]))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// 绑定模型与系统工具：旧 include/exclude 的迁移映射、显式清单语义，
    /// 以及“技能工具不受普通工具白名单误关”的运行时保证。
    /// </summary>
    private static async Task TestSkillBindingModelAsync(string workRoot, IHarnessLogger logger)
    {
        string[] catalog = ["workspace-inspector", "web-search", "answer-format"];

        (string mode, List<string> names, List<string> warnings) = SkillBinding.FromLegacy(["workspace-*"], [], catalog);
        Assert(mode == SkillBinding.ModeSelected && names.SequenceEqual(["workspace-inspector"]),
            $"通配 include 应展开为显式清单，实际 {mode}/{string.Join(",", names)}");
        Assert(warnings.Any(item => item.Contains("通配", StringComparison.Ordinal)), "通配展开应给出显式提示");

        (string noneMode, List<string> noneNames, _) = SkillBinding.FromLegacy(["none"], [], catalog);
        Assert(noneMode == SkillBinding.ModeOff && noneNames.Count == 0, "none 应映射为显式关闭");

        (string excludeMode, List<string> excludeNames, _) = SkillBinding.FromLegacy([], ["web-*"], catalog);
        Assert(excludeMode == SkillBinding.ModeSelected && excludeNames.Count == 2 &&
               !excludeNames.Contains("web-search"), "旧 exclude 应展开为“其余技能”的显式清单");

        (string inheritMode, _, _) = SkillBinding.FromLegacy([], [], catalog);
        Assert(inheritMode == SkillBinding.ModeInherit, "空 include/exclude 应映射为继承");

        static AgentSkill Fake(string name) => new()
        {
            Name = name,
            Description = string.Empty,
            Body = string.Empty,
            DirectoryPath = Path.Combine(Path.GetTempPath(), "binding-fixture", name),
            SkillFilePath = Path.Combine(Path.GetTempPath(), "binding-fixture", name, "SKILL.md"),
            SourceType = "directory",
            Origin = "builtin",
        };

        var source = new AgentSkillsSource();
        foreach (string name in catalog)
        {
            source.Add(Fake(name));
        }

        Assert(SkillBinding.Apply(source, SkillBinding.ModeSelected, ["web-search"], [], []).Skills.Count == 1,
            "selected 模式只应保留显式清单中的技能");
        Assert(SkillBinding.Apply(source, SkillBinding.ModeOff, [], [], []).Skills.Count == 0,
            "off 模式不应加载任何技能");
        Assert(SkillBinding.Apply(source, SkillBinding.ModeAll, [], [], []).Skills.Count == 3,
            "all 模式应加载全部技能");
        Assert(SkillBinding.Apply(source, null, [], ["workspace-*"], []).Skills.Count == 1,
            "模式为空时应保持旧 include 通配语义");

        // 运行时保证：技能工具是系统工具，普通工具白名单即使全部排除也不能误关。
        string skillsRoot = Path.Combine(workRoot, "binding-skills", "bound-skill");
        Directory.CreateDirectory(skillsRoot);
        await File.WriteAllTextAsync(
            Path.Combine(skillsRoot, "SKILL.md"),
            "---\nname: bound-skill\ndescription: 绑定测试技能\n---\n# Bound\n");

        HarnessOptions options = BaseOptions(workRoot, new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll), skills: true);
        options.SkillPaths.Add(Path.Combine(workRoot, "binding-skills"));
        options.SkillMode = SkillBinding.ModeAll;
        options.ToolFilter = _ => false;

        var client = new ScriptedChatClient();
        IReadOnlyList<string> seenTools = [];
        client.Then((_, chatOptions) =>
        {
            seenTools = chatOptions?.Tools?.Select(tool => tool.Name).ToList() ?? [];
            return new ChatResponse(ChatMessage.Assistant("ok"), ChatFinishReason.Stop);
        });

        await using HarnessRuntime runtime = await HarnessAgentFactory.CreateAsync(client, options, logger);
        Assert(runtime.Skills.Count == 1, $"绑定后应只剩 1 个技能，实际 {runtime.Skills.Count}");
        await runtime.Agent.RunAsync([ChatMessage.User("hi")]);

        Assert(seenTools.Contains("load_skill") && seenTools.Contains("list_skills"),
            $"技能系统工具不应被普通工具过滤器误关，实际 [{string.Join(",", seenTools)}]");
        Assert(!seenTools.Contains("read_file"), "普通工具仍应受白名单过滤");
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

        // zip 内的符号链接条目必须被忽略，不能把宿主机文件带入技能目录。
        string symlinkZip = Path.Combine(workRoot, "symlink.zip");
        using (var archive = ZipFile.Open(symlinkZip, ZipArchiveMode.Create))
        {
            using (StreamWriter writer = new(archive.CreateEntry("sym-skill/SKILL.md").Open()))
            {
                writer.Write("---\nname: sym-skill\ndescription: 符号链接测试\n---\n# Sym\n");
            }

            ZipArchiveEntry link = archive.CreateEntry("sym-skill/leak.txt");
            link.ExternalAttributes = unchecked((int)0xA1FF0000);
            using StreamWriter linkWriter = new(link.Open());
            linkWriter.Write("/etc/passwd");
        }

        using (FileStream stream = File.OpenRead(symlinkZip))
        {
            SkillImportResult result = SkillImporter.ImportZip(stream, workRoot, config);
            Assert(result.Imported.Contains("sym-skill"), "含符号链接条目的 zip 仍应导入正常技能");
        }

        string symlinkRoot = Path.Combine(SkillImporter.ResolveImportRoot(config, workRoot), "sym-skill");
        Assert(!File.Exists(Path.Combine(symlinkRoot, "leak.txt")), "zip 内的符号链接条目不应被解压");

        // zip 根目录直接放 SKILL.md（没有外层技能目录）也应被识别。
        string flatRoot = Path.Combine(workRoot, "flat-skill-src");
        Directory.CreateDirectory(flatRoot);
        File.WriteAllText(
            Path.Combine(flatRoot, "SKILL.md"),
            "---\nname: flat-skill\ndescription: 根目录技能\n---\n# Flat\n");
        string flatZip = Path.Combine(workRoot, "flat-skill.zip");
        ZipFile.CreateFromDirectory(flatRoot, flatZip, CompressionLevel.Fastest, includeBaseDirectory: false);
        using (FileStream stream = File.OpenRead(flatZip))
        {
            SkillImportResult result = SkillImporter.ImportZip(stream, workRoot, config);
            Assert(result.Imported.Contains("flat-skill"), "zip 根目录的 SKILL.md 应被识别");
        }

        // 小写 skill.md 也应被识别（Linux 文件名大小写敏感，zip 可能来自 Windows/macOS 工具）。
        string lowerDir = Path.Combine(workRoot, "skills-root", "lower-skill");
        Directory.CreateDirectory(lowerDir);
        File.WriteAllText(
            Path.Combine(lowerDir, "skill.md"),
            "---\nname: lower-skill\ndescription: 小写入口测试\n---\n# Lower\n");
        AgentSkillsSource lowerSource = AgentSkillsSource.FromDirectories([Path.Combine(workRoot, "skills-root")]);
        Assert(lowerSource.Find("lower-skill") is not null, "小写 skill.md 也应被扫描发现");

        // 缺少 SKILL.md 时要指出包内顶层结构，便于用户定位层级/文件名问题。
        string noSkillRoot = Path.Combine(workRoot, "no-skill-src");
        Directory.CreateDirectory(Path.Combine(noSkillRoot, "scripts"));
        File.WriteAllText(Path.Combine(noSkillRoot, "README.md"), "# 没有技能入口\n");
        string noSkillZip = Path.Combine(workRoot, "no-skill.zip");
        ZipFile.CreateFromDirectory(noSkillRoot, noSkillZip, CompressionLevel.Fastest, includeBaseDirectory: false);
        string noSkillMessage = string.Empty;
        try
        {
            using FileStream stream = File.OpenRead(noSkillZip);
            SkillImporter.ImportZip(stream, workRoot, config);
        }
        catch (InvalidOperationException ex)
        {
            noSkillMessage = ex.Message;
        }

        Assert(
            noSkillMessage.Contains("顶层条目", StringComparison.Ordinal) &&
            noSkillMessage.Contains("SKILL.md", StringComparison.Ordinal),
            $"缺少 SKILL.md 时应给出层级定位，实际：{noSkillMessage}");

        // 没有任何启用目录来源时必须明确报错，而不是写到不会被扫描的位置。
        bool noPathRejected = false;
        try
        {
            SkillImporter.ResolveImportRoot(new HarnessConfig { Skills = new SkillsSettings() }, workRoot);
        }
        catch (InvalidOperationException ex)
        {
            noPathRejected = ex.Message.Contains("没有启用", StringComparison.Ordinal);
        }

        Assert(noPathRejected, "无启用技能目录时应拒绝导入并给出明确原因");
        return Task.CompletedTask;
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

            // 中间目录是符号链接时，fs 层面叶子文件不是链接，也必须被拒绝。
            bool linkedDirReadRejected = false;
            try
            {
                SkillBrowser.ReadFile(skill, "linked-outside/secret.txt");
            }
            catch (ArgumentException)
            {
                linkedDirReadRejected = true;
            }

            Assert(linkedDirReadRejected, "通过符号链接目录读取外部文件应被拒绝。");
        }

        _ = logger;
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
            Sandbox = new ProcessToolSandbox(new ProcessToolSandboxOptions { RootDirectory = skill.DirectoryPath }),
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

    /// <summary>
    /// 技能脚本执行边界：成功、非零退出、超时终止、非法 JSON 透传、路径穿越、无网络降级。
    /// 全部走生产 <see cref="SkillScriptRunner"/> 与 <see cref="AgentSkillsProvider"/>。
    /// </summary>
    private static async Task TestSkillScriptRuntimeAsync(string workRoot, IHarnessLogger logger)
    {
        string root = Path.Combine(workRoot, "script-skill");
        string scripts = Path.Combine(root, "scripts");
        Directory.CreateDirectory(scripts);
        await File.WriteAllTextAsync(Path.Combine(root, "SKILL.md"),
            "---\nname: script-runtime\ndescription: 脚本运行时自测\n---\n\n# 脚本运行时\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(scripts, "ok.py"),
            "import json,sys\nprint(json.dumps({'ok': True, 'args': sys.argv[1:]}, ensure_ascii=False))\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(scripts, "fail.py"),
            "import sys\nprint('boom', file=sys.stderr)\nsys.exit(3)\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(scripts, "slow.py"),
            "import time\nprint('start', flush=True)\ntime.sleep(5)\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(scripts, "invalid.py"),
            "print('not-json')\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(scripts, "netfail.py"),
            "import sys\nprint('错误：无网络连接（测试桩）')\nsys.exit(2)\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(workRoot, "outside.py"), "print('should-not-run')\n").ConfigureAwait(false);
        Directory.CreateDirectory(Path.Combine(scripts, "__pycache__"));
        await File.WriteAllTextAsync(Path.Combine(scripts, "__pycache__", "ok.cpython-313.pyc"), "cache").ConfigureAwait(false);

        AgentSkillsSource source = AgentSkillsSource.FromDirectories([root], logger);
        Assert(source.Skills.Count == 1, $"脚本自测技能应加载 1 个，实际 {source.Skills.Count}");
        AgentSkill skill = source.Skills[0];
        Assert(skill.Scripts.Contains("scripts/slow.py"), "scripts/ 下的文件应被识别为脚本");
        Assert(skill.Scripts.All(path => !path.Contains("__pycache__") && !path.EndsWith(".pyc")),
            "Python 缓存不应被当成可执行脚本暴露");

        var provider = new AgentSkillsProvider(
            source,
            new AgentSkillsProviderOptions { EnableScripts = true, ScriptTimeout = TimeSpan.FromSeconds(1) },
            logger);
        AIContext context = await provider
            .InvokingAsync(new InvokingContext(new ChatClientAgent(new MockChatClient()), new AgentSession(), new AIContext()))
            .ConfigureAwait(false);
        List<AITool> tools = context.Tools!.ToList();
        Assert(tools.Any(tool => tool.Name == "run_skill_script"), "启用脚本时应暴露 run_skill_script");
        Assert(context.Instructions!.Contains("skills.enableScripts=false") == false, "启用脚本时不应出现禁用提示");

        var invoker = new ToolInvoker(logger, new ToolInvokerOptions
        {
            Sandbox = new ProcessToolSandbox(new ProcessToolSandboxOptions
            {
                RootDirectory = skill.DirectoryPath,
                DefaultTimeout = TimeSpan.FromSeconds(1),
            }),
        });
        var approval = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll);

        async Task<FunctionResultContent> RunAsync(string script, string arguments = "")
            => await invoker.InvokeAsync(
                Call("run_skill_script", new { skill = skill.Name, script, arguments }),
                tools,
                new AgentSession(),
                NullAgentEventSink.Instance,
                approval).ConfigureAwait(false);

        FunctionResultContent ok = await RunAsync("scripts/ok.py", "a b").ConfigureAwait(false);
        Assert(!ok.IsError, $"成功脚本不应报错：{ok.Result}");
        Assert(ok.Result.Contains("\"ok\": true", StringComparison.Ordinal) && ok.Result.Contains("exit_code=0", StringComparison.Ordinal),
            $"成功脚本输出不符合预期：{ok.Result}");

        FunctionResultContent failed = await RunAsync("scripts/fail.py").ConfigureAwait(false);
        Assert(failed.IsError, "非零退出必须标记为错误");
        Assert(failed.Result.Contains("退出码 3", StringComparison.Ordinal) && failed.Result.Contains("boom", StringComparison.Ordinal),
            $"非零退出应同时给出退出码与 stderr：{failed.Result}");

        var started = Stopwatch.GetTimestamp();
        FunctionResultContent timeout = await RunAsync("scripts/slow.py").ConfigureAwait(false);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        Assert(timeout.IsError && timeout.Result.Contains("超时", StringComparison.Ordinal), $"超时应返回可读错误：{timeout.Result}");
        Assert(timeout.Result.Contains("已终止进程", StringComparison.Ordinal), "超时必须显式终止子进程");
        Assert(elapsed < TimeSpan.FromSeconds(4), $"超时脚本应被及时终止，实际耗时 {elapsed.TotalSeconds:0.0}s");

        FunctionResultContent invalidJson = await RunAsync("scripts/invalid.py").ConfigureAwait(false);
        Assert(!invalidJson.IsError && invalidJson.Result.Contains("not-json", StringComparison.Ordinal),
            "非法 JSON 应原样透传给模型/技能自行处理，不崩溃");

        FunctionResultContent netFail = await RunAsync("scripts/netfail.py").ConfigureAwait(false);
        Assert(netFail.IsError && netFail.Result.Contains("无网络连接", StringComparison.Ordinal),
            $"无网络等业务失败应返回可读错误：{netFail.Result}");

        FunctionResultContent traversal = await RunAsync("../outside.py").ConfigureAwait(false);
        Assert(traversal.IsError && traversal.Result.Contains("拒绝访问", StringComparison.Ordinal),
            $"脚本路径穿越必须拒绝：{traversal.Result}");

        var disabledProvider = new AgentSkillsProvider(
            source,
            new AgentSkillsProviderOptions { EnableScripts = false },
            logger);
        AIContext disabledContext = await disabledProvider
            .InvokingAsync(new InvokingContext(new ChatClientAgent(new MockChatClient()), new AgentSession(), new AIContext()))
            .ConfigureAwait(false);
        Assert(disabledContext.Tools!.All(tool => tool.Name != "run_skill_script"), "禁用脚本时不应暴露 run_skill_script");
        Assert(disabledContext.Instructions!.Contains("skills.enableScripts=false", StringComparison.Ordinal),
            "禁用脚本时系统提示必须说明原因，避免模型误判为工具缺失");
    }

    /// <summary>planner 种子：plan 模式不再静态裁掉工具，切到 execute 后可恢复写/命令/脚本能力。</summary>
    private static Task TestPlannerCapabilitySeedAsync()
    {
        AgentConfigEntity planner = PlatformAgentSeed.Create().Single(agent => agent.Id == "planner");
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };
        ToolSelectionSettings tools = JsonSerializer.Deserialize<ToolSelectionSettings>(planner.ToolsJson ?? "{}", options)
                                       ?? new ToolSelectionSettings();
        SkillSelectionSettings skills = JsonSerializer.Deserialize<SkillSelectionSettings>(planner.SkillsJson ?? "{}", options)
                                        ?? new SkillSelectionSettings();
        Assert(tools.Include.Count == 0 && tools.Exclude.Count == 0 && tools.ExcludeCategories.Count == 0,
            $"planner 不应静态裁剪工具：{planner.ToolsJson}");
        Assert(skills.EnableScripts is null, $"planner 应继承全局脚本开关，实际 enableScripts={skills.EnableScripts}");
        Assert(skills.Mode == "all", $"planner 应可见全部技能或按需绑定，实际 mode={skills.Mode}");
        return Task.CompletedTask;
    }
}
