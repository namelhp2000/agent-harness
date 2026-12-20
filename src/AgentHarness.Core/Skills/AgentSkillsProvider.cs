using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;
using AgentHarness.Core.Diagnostics;

namespace AgentHarness.Core.Skills;

public sealed class AgentSkillsProviderOptions
{
    public bool EnableScripts { get; set; } = true;

    public bool RequireApprovalForScripts { get; set; } = true;

    public int MaxSkillBodyChars { get; set; } = 24000;

    /// <summary>脚本输出返回给模型的字符上限；spill 启用时由宿主抬到阈值之上。</summary>
    public int MaxScriptResultChars { get; set; } = 20_000;

    public TimeSpan ScriptTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>脚本执行沙箱；为空时按技能目录创建默认进程沙箱。</summary>
    public IToolSandbox? Sandbox { get; set; }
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
        this._scriptRunner = new SkillScriptRunner(
            this._options.EnableScripts,
            this._options.ScriptTimeout,
            logger,
            this._options.Sandbox,
            this._options.MaxScriptResultChars);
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
                isSystem: true,
                requiresSandbox: true));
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

    private async Task<string> RunScript(string skill, string script, string arguments = "",
        CancellationToken cancellationToken = default)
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
                string output = await found.ContentProvider
                    .RunScriptAsync(found, script, arguments, cancellationToken).ConfigureAwait(false);
                return Truncate(output, Math.Max(this._options.MaxSkillBodyChars, this._options.MaxScriptResultChars));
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

        return await this._scriptRunner.RunAsync(found, full, arguments, cancellationToken).ConfigureAwait(false);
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

    private readonly bool _enabled;
    private readonly TimeSpan _timeout;
    private readonly IHarnessLogger _logger;
    private readonly IToolSandbox? _sandbox;

    /// <summary>返回给模型的正文上限（spill 启用时可高于默认 20k）。</summary>
    private readonly int _maxResultChars;

    public SkillScriptRunner(
        bool enabled,
        TimeSpan? timeout = null,
        IHarnessLogger? logger = null,
        IToolSandbox? sandbox = null,
        int maxResultChars = 20_000)
    {
        this._enabled = enabled;
        this._timeout = timeout ?? TimeSpan.FromSeconds(60);
        this._logger = logger ?? new ConsoleHarnessLogger();
        this._maxResultChars = Math.Clamp(maxResultChars <= 0 ? 20_000 : maxResultChars, 1000, MaxCapturedChars);
        // 未注入时按技能目录创建默认进程沙箱：技能脚本与命令工具走同一契约。
        this._sandbox = sandbox;
    }

    public async Task<string> RunAsync(
        AgentSkill skill,
        string scriptPath,
        string arguments = "",
        CancellationToken cancellationToken = default)
    {
        if (!this._enabled)
        {
            return "错误：技能脚本执行已被配置禁用（skills.enableScripts=false）。";
        }

        (string fileName, string prefixArgs) = GetInterpreter(scriptPath);
        var scriptArguments = new List<string>();
        if (!string.IsNullOrEmpty(prefixArgs))
        {
            scriptArguments.Add(prefixArgs);
        }

        scriptArguments.Add(scriptPath);
        scriptArguments.AddRange(ParseArguments(arguments));

        IToolSandbox sandbox = this._sandbox ?? this.CreateSkillSandbox(skill);
        // 共享沙箱通常以工作区为根，而技能目录可能在工作区之外（仓库内置 skills/ 就是如此）。
        // 此时继续复用会被路径守卫拒绝，导致 run_skill_script 永远失败；改为按技能目录新建受控沙箱。
        if (sandbox is ProcessToolSandbox processSandbox &&
            !WorkspacePathGuard.IsInside(Path.GetFullPath(skill.DirectoryPath), processSandbox.RootDirectory))
        {
            sandbox = this.CreateSkillSandbox(skill);
        }

        // 解释器侧也要固定为 UTF-8：Windows 默认按代码页（cp936）写 stdout，
        // 即使父进程按 UTF-8 读取也会整段乱码；emoji 还会直接 UnicodeEncodeError。
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUTF8"] = "1",
            ["PYTHONLEGACYWINDOWSFSENCODING"] = "0",
        };

        ToolSandboxResult result = await sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = fileName,
            Arguments = scriptArguments,
            WorkingDirectory = skill.DirectoryPath,
            Environment = environment,
            Timeout = this._timeout,
            MaxOutputChars = MaxCapturedChars,
            Purpose = "skill-script",
        }, cancellationToken).ConfigureAwait(false);

        if (result.FailureKind == ToolSandboxFailure.LaunchFailed)
        {
            return $"错误：无法启动脚本解释器 {fileName}：{result.Failure}";
        }

        if (result.FailureKind == ToolSandboxFailure.PathEscape)
        {
            return "错误：" + result.Failure;
        }

        if (result.TimedOut)
        {
            return $"错误：脚本执行超时（{this._timeout.TotalSeconds:0}s），已终止进程。\nstdout:\n{result.StdOut}";
        }

        string suffix = result.OutputTruncated
            ? $"\n...[输出超过 {MaxCapturedChars} 字符已截断]"
            : string.Empty;
        string body = $"exit_code={result.ExitCode}\n--- stdout ---\n{result.StdOut}\n--- stderr ---\n{result.StdErr}{suffix}";
        string output = TruncateSafe(body, this._maxResultChars, "\n...[输出已截断]");
        this._logger.Debug("skills", $"脚本 {Path.GetFileName(scriptPath)} 执行完成：exit={result.ExitCode}");
        return result.ExitCode == 0
            ? output
            : $"错误：脚本退出码 {result.ExitCode}。\n{output}";
    }

    /// <summary>按技能目录创建默认进程沙箱：技能脚本只能读写自己的目录。</summary>
    private ProcessToolSandbox CreateSkillSandbox(AgentSkill skill)
        => new(new ProcessToolSandboxOptions
        {
            RootDirectory = skill.DirectoryPath,
            DefaultTimeout = this._timeout,
            MaxOutputChars = MaxCapturedChars,
        });

    /// <summary>按字符数截断，但不切断代理对（emoji 等），避免产生非法 UTF-16 让 JSON 序列化失败。</summary>
    public static string TruncateSafe(string value, int maxChars, string suffix = "")
        => Text.TextTruncation.Truncate(value, maxChars, suffix);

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

    /// <summary>
    /// 解析技能脚本参数：优先接受 JSON 数组（便于模型传含空格的参数），
    /// 否则按 shell 风格处理单/双引号与反斜杠转义；无法配对的引号按字面量保留，避免丢参数。
    /// </summary>
    public static IReadOnlyList<string> ParseArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return [];
        }

        string trimmed = arguments.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                List<string>? parsed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(trimmed);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // 不是合法 JSON 数组：退化为 shell 风格解析，保持旧用法可用。
            }
        }

        var result = new List<string>();
        var current = new StringBuilder();
        bool hasToken = false;
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < arguments.Length; i++)
        {
            char c = arguments[i];
            if (inSingle)
            {
                if (c == '\'')
                {
                    inSingle = false;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (inDouble)
            {
                if (c == '"')
                {
                    inDouble = false;
                }
                else if (c == '\\' && i + 1 < arguments.Length && (arguments[i + 1] == '"' || arguments[i + 1] == '\\'))
                {
                    current.Append(arguments[++i]);
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '\'':
                    inSingle = true;
                    hasToken = true;
                    break;
                case '"':
                    inDouble = true;
                    hasToken = true;
                    break;
                case '\\' when i + 1 < arguments.Length:
                    current.Append(arguments[++i]);
                    hasToken = true;
                    break;
                default:
                    if (char.IsWhiteSpace(c))
                    {
                        if (hasToken)
                        {
                            result.Add(current.ToString());
                            current.Clear();
                            hasToken = false;
                        }
                    }
                    else
                    {
                        current.Append(c);
                        hasToken = true;
                    }

                    break;
            }
        }

        if (hasToken)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}
