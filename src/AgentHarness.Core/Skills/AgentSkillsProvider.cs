using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Skills;

public sealed class AgentSkillsProviderOptions
{
    public bool EnableScripts { get; set; } = true;

    public bool RequireApprovalForScripts { get; set; } = true;

    public int MaxSkillBodyChars { get; set; } = 24000;

    public TimeSpan ScriptTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// 技能提供器：实现 agentskills.io 的渐进披露模型
/// 1) 只把 name + description 放进系统提示词；2) load_skill 按需加载正文；
/// 3) read_skill_resource 读取附属资料；4) run_skill_script 执行脚本（默认需要审批）。
/// </summary>
public sealed class AgentSkillsProvider : AIContextProvider
{
    /// <summary>技能工具统一分类：审计、审批规则与「系统工具」标识都以它为准。</summary>
    public const string ToolCategory = "skill";

    public const string ListSkillsToolName = "list_skills";

    public const string LoadSkillToolName = "load_skill";

    public const string ReadSkillResourceToolName = "read_skill_resource";

    public const string RunSkillScriptToolName = "run_skill_script";

    /// <summary>全部由本提供器注入的系统工具名（不含脚本工具，脚本受模块开关控制）。</summary>
    public static readonly IReadOnlyList<string> ToolNames =
    [
        ListSkillsToolName,
        LoadSkillToolName,
        ReadSkillResourceToolName,
        RunSkillScriptToolName,
    ];

    private readonly AgentSkillsSource _source;
    private readonly AgentSkillsProviderOptions _options;
    private readonly IHarnessLogger _logger;
    private readonly SkillScriptRunner _scriptRunner;

    public AgentSkillsProvider(AgentSkillsSource source, AgentSkillsProviderOptions? options = null, IHarnessLogger? logger = null)
    {
        this._source = source ?? throw new ArgumentNullException(nameof(source));
        this._options = options ?? new AgentSkillsProviderOptions();
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._scriptRunner = new SkillScriptRunner(this._options.EnableScripts, this._options.ScriptTimeout, logger);
    }

    public IReadOnlyList<AgentSkill> Skills => this._source.Skills;

    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AgentSkill> skills = this._source.Skills;
        if (skills.Count == 0)
        {
            return new ValueTask<AIContext>(new AIContext());
        }

        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                () => this.ListSkillsJson(),
                ListSkillsToolName,
                "列出所有可用技能（名称与描述）。",
                category: ToolCategory,
                isSystem: true),
            AIFunctionFactory.Create(
                (string name) => this.LoadSkill(name),
                LoadSkillToolName,
                "加载指定技能的完整说明（SKILL.md 正文）。在按技能工作前必须先调用。",
                category: ToolCategory,
                isSystem: true),
            AIFunctionFactory.Create(
                (string skill, string path) => this.ReadResourceAsync(skill, path),
                ReadSkillResourceToolName,
                "读取技能目录下的资源文件（如 references/xxx.md）。",
                category: ToolCategory,
                isSystem: true),
        };

        if (this._options.EnableScripts && skills.Any(s => s.Scripts.Count > 0))
        {
            tools.Add(AIFunctionFactory.Create(
                this.RunScript,
                RunSkillScriptToolName,
                "运行技能自带的脚本（如 scripts/check.sh），可传入命令行参数。",
                requiresApproval: this._options.RequireApprovalForScripts,
                category: ToolCategory,
                isSystem: true));
        }

        var sb = new StringBuilder();
        sb.AppendLine("## 技能（Skills）");
        sb.AppendLine("技能是带说明、资源与脚本的领域能力包。使用方式：");
        sb.AppendLine("1. 先看下面的清单，判断是否需要某个技能；");
        sb.AppendLine("2. 用 `load_skill` 加载完整说明后，再严格按说明执行；");
        sb.AppendLine("3. 需要细节时用 `read_skill_resource` 读取引用文件；");
        sb.AppendLine("4. 技能声明了脚本时，可用 `run_skill_script` 执行。");
        sb.AppendLine();
        sb.AppendLine("可用技能：");

        foreach (AgentSkill skill in skills)
        {
            string extras = skill.Scripts.Count > 0 ? $"（含 {skill.Scripts.Count} 个脚本）" : string.Empty;
            string source = string.IsNullOrWhiteSpace(skill.SourceType) ? string.Empty : $"［{skill.SourceType}］";
            sb.AppendLine($"- `{skill.Name}`{source}: {skill.Description}{extras}");
        }

        // 脚本被档案关闭时，必须让模型明确知道“不是技能缺失，而是脚本能力未启用”，
        // 否则会出现“技能存在、脚本可读，但工具表里没有 run_skill_script”的误判。
        if (!this._options.EnableScripts && skills.Any(skill => skill.Scripts.Count > 0))
        {
            sb.AppendLine();
            sb.AppendLine("注意：当前智能体档案已关闭技能脚本（skills.enableScripts=false），" +
                          "`run_skill_script` 不在本次会话工具表中。若技能说明要求执行 `scripts/` 下的脚本，" +
                          "请让用户在 配置中心 → 智能体 → 技能脚本 中启用，或改用允许脚本执行的档案（如默认档案）。");
        }

        return new ValueTask<AIContext>(new AIContext
        {
            Instructions = sb.ToString().TrimEnd(),
            Tools = tools,
        });
    }

    private string ListSkillsJson()
    {
        var payload = this._source.Skills.Select(s => new
        {
            name = s.Name,
            description = s.Description,
            source = s.SourceType,
            scripts = s.Scripts,
            resources = s.Resources,
        });

        return JsonSerializer.Serialize(payload, AgentJson.Options);
    }

    private string LoadSkill(string name)
    {
        AgentSkill? skill = this._source.Find(name);
        if (skill is null)
        {
            return $"错误：未找到技能 '{name}'。可用技能：{string.Join(", ", this._source.Skills.Select(s => s.Name))}";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"<skill name=\"{skill.Name}\">");
        sb.AppendLine(skill.Body);
        sb.AppendLine("</skill>");

        if (skill.Resources.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("资源文件：" + string.Join(", ", skill.Resources));
        }

        if (skill.Scripts.Count > 0)
        {
            sb.AppendLine("脚本：" + string.Join(", ", skill.Scripts));
        }

        string result = sb.ToString();
        if (result.Length > this._options.MaxSkillBodyChars)
        {
            result = result[..this._options.MaxSkillBodyChars] + "\n...[技能正文过长已截断，请用 read_skill_resource 读取细节]";
        }

        this._logger.Debug("skills", $"加载技能 {skill.Name}（{result.Length} 字符）");
        return result;
    }

    private async Task<string> ReadResourceAsync(string skillName, string path)
    {
        AgentSkill? skill = this._source.Find(skillName);
        if (skill is null)
        {
            return $"错误：未找到技能 '{skillName}'。";
        }

        if (skill.ContentProvider is not null)
        {
            try
            {
                string remote = await skill.ContentProvider.ReadResourceAsync(skill, path).ConfigureAwait(false);
                return Truncate(remote, this._options.MaxSkillBodyChars);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                return "错误：" + ex.Message;
            }
        }

        string full;
        try
        {
            full = this.ResolveSkillPath(skill, path);
        }
        catch (UnauthorizedAccessException ex)
        {
            return "错误：" + ex.Message;
        }

        if (!File.Exists(full))
        {
            return $"错误：资源 '{path}' 不存在。可用：{string.Join(", ", skill.Resources.Concat(skill.Scripts))}";
        }

        if (new FileInfo(full).Length > 1_000_000)
        {
            return "错误：资源文件超过 1MB，无法直接读取。";
        }

        string content = File.ReadAllText(full);
        return Truncate(content, this._options.MaxSkillBodyChars);
    }

    private async Task<string> RunScript(string skill, string script, string arguments = "")
    {
        AgentSkill? found = this._source.Find(skill);
        if (found is null)
        {
            return $"错误：未找到技能 '{skill}'。";
        }

        if (found.ContentProvider is not null)
        {
            try
            {
                string output = await found.ContentProvider.RunScriptAsync(found, script, arguments).ConfigureAwait(false);
                return Truncate(output, Math.Max(this._options.MaxSkillBodyChars, 12000));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                return "错误：" + ex.Message;
            }
        }

        string full;
        try
        {
            full = this.ResolveSkillPath(found, script);
        }
        catch (UnauthorizedAccessException ex)
        {
            return "错误：" + ex.Message;
        }

        if (!File.Exists(full))
        {
            return $"错误：脚本 '{script}' 不存在。可用：{string.Join(", ", found.Scripts)}";
        }

        return await this._scriptRunner.RunAsync(found, full, arguments).ConfigureAwait(false);
    }

    private static string Truncate(string value, int maxChars)
        => SkillScriptRunner.TruncateSafe(value, maxChars, "\n...[内容已截断]");

    private string ResolveSkillPath(AgentSkill skill, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new UnauthorizedAccessException("资源路径不能为空。");
        }

        string root = Path.GetFullPath(skill.DirectoryPath);
        string full = Path.GetFullPath(Path.Combine(root, relativePath));
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"拒绝访问技能目录之外的路径：{relativePath}");
        }

        return full;
    }
}

/// <summary>技能脚本执行器：按扩展名选择解释器，带超时与输出截断。</summary>
public sealed class SkillScriptRunner
{
    /// <summary>stdout/stderr 各自最多保留的字符数，防止脚本刷屏把内存打满。</summary>
    private const int MaxCapturedChars = 200_000;

    /// <summary>返回给模型的正文上限。</summary>
    private const int MaxResultChars = 20_000;

    /// <summary>
    /// 统一的子进程输出编码：强制 UTF-8，避免 Windows 下按 cp936 解码 Python 的 UTF-8 输出。
    /// throwOnInvalidBytes=false 保证个别非法字节被替换为 U+FFFD，而不是异常或整段丢失。
    /// </summary>
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly bool _enabled;
    private readonly TimeSpan _timeout;
    private readonly IHarnessLogger _logger;

    public SkillScriptRunner(bool enabled, TimeSpan? timeout = null, IHarnessLogger? logger = null)
    {
        this._enabled = enabled;
        this._timeout = timeout ?? TimeSpan.FromSeconds(60);
        this._logger = logger ?? new ConsoleHarnessLogger();
    }

    public async Task<string> RunAsync(AgentSkill skill, string scriptPath, string arguments = "")
    {
        if (!this._enabled)
        {
            return "错误：技能脚本执行已被配置禁用（skills.enableScripts=false）。";
        }

        (string fileName, string prefixArgs) = GetInterpreter(scriptPath);
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = skill.DirectoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };

        // 解释器侧也要固定为 UTF-8：Windows 默认按代码页（cp936）写 stdout，
        // 即使父进程按 UTF-8 读取也会整段乱码；emoji 还会直接 UnicodeEncodeError。
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONLEGACYWINDOWSFSENCODING"] = "0";

        if (!string.IsNullOrEmpty(prefixArgs))
        {
            startInfo.ArgumentList.Add(prefixArgs);
        }

        startInfo.ArgumentList.Add(scriptPath);
        foreach (string part in SplitArguments(arguments))
        {
            startInfo.ArgumentList.Add(part);
        }

        var stdout = new OutputCapture();
        var stderr = new OutputCapture();

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => stdout.Append(e.Data);
            process.ErrorDataReceived += (_, e) => stderr.Append(e.Data);

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = new CancellationTokenSource(this._timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // WaitForExitAsync 取消不会结束子进程；必须显式杀掉整棵进程树，避免超时后脚本继续联网/写盘。
                TryKill(process);
                return $"错误：脚本执行超时（{this._timeout.TotalSeconds:0}s），已终止进程。\nstdout:\n{stdout.Text}";
            }

            // 异步输出事件可能在 WaitForExitAsync 返回后才排空，再同步等待一次保证尾部输出完整。
            process.WaitForExit();

            string suffix = stdout.Truncated || stderr.Truncated
                ? $"\n...[输出超过 {MaxCapturedChars} 字符已截断]"
                : string.Empty;
            string body = $"exit_code={process.ExitCode}\n--- stdout ---\n{stdout.Text}\n--- stderr ---\n{stderr.Text}{suffix}";
            string output = TruncateSafe(body, MaxResultChars, "\n...[输出已截断]");
            this._logger.Debug("skills", $"脚本 {Path.GetFileName(scriptPath)} 执行完成：exit={process.ExitCode}");
            return process.ExitCode == 0
                ? output
                : $"错误：脚本退出码 {process.ExitCode}。\n{output}";
        }
        catch (OperationCanceledException)
        {
            return $"错误：脚本执行超时（{this._timeout.TotalSeconds:0}s）。\nstdout:\n{stdout.Text}";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"错误：无法启动脚本解释器 {fileName}：{ex.Message}";
        }
    }

    /// <summary>带上限的输出收集器：行回调可能并发，统一加锁并限制累计字符数。</summary>
    private sealed class OutputCapture
    {
        private readonly StringBuilder _builder = new();

        public bool Truncated { get; private set; }

        public string Text
        {
            get
            {
                lock (this._builder)
                {
                    return this._builder.ToString();
                }
            }
        }

        public void Append(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (this._builder)
            {
                if (this.Truncated)
                {
                    return;
                }

                int remaining = MaxCapturedChars - this._builder.Length;
                if (remaining <= 0)
                {
                    this.Truncated = true;
                    return;
                }

                this._builder.AppendLine(line.Length <= remaining ? line : line[..SafeCut(line, remaining)]);
                if (this._builder.Length >= MaxCapturedChars)
                {
                    this.Truncated = true;
                }
            }
        }
    }

    /// <summary>按字符数截断，但不切断代理对（emoji 等），避免产生非法 UTF-16 让 JSON 序列化失败。</summary>
    public static string TruncateSafe(string value, int maxChars, string suffix = "")
        => Text.TextTruncation.Truncate(value, maxChars, suffix);

    private static int SafeCut(string value, int maxChars)
    {
        int cut = Math.Min(maxChars, value.Length);
        if (cut > 0 && cut < value.Length &&
            char.IsHighSurrogate(value[cut - 1]) && char.IsLowSurrogate(value[cut]))
        {
            cut--;
        }

        return cut;
    }

    private void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            this._logger.Warn("skills", $"终止超时脚本进程失败：{ex.Message}");
        }
    }

    private static (string FileName, string PrefixArgs) GetInterpreter(string scriptPath)
    {
        string extension = Path.GetExtension(scriptPath).ToLowerInvariant();
        return extension switch
        {
            ".sh" or ".bash" => (OperatingSystem.IsWindows() ? "bash.exe" : "/bin/bash", string.Empty),
            ".py" => (OperatingSystem.IsWindows() ? "python.exe" : "python3", string.Empty),
            ".js" or ".mjs" => (OperatingSystem.IsWindows() ? "node.exe" : "node", string.Empty),
            ".ps1" => ("pwsh", "-File"),
            ".cmd" or ".bat" => ("cmd.exe", "/c"),
            _ => throw new NotSupportedException($"不支持的脚本类型：{extension}（支持 .sh/.py/.js/.ps1/.cmd）"),
        };
    }

    private static IEnumerable<string> SplitArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            yield break;
        }

        foreach (string part in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return part.Trim('"');
        }
    }
}
