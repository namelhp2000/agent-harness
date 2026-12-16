using System.Text.Json;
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
using AgentHarness.Hosting;

namespace AgentHarness.Cli;

/// <summary>交互主机的职责：持有运行时、会话与命令解析，把一次用户输入转成一次 Agent 运行。</summary>
public sealed class AgentHost : IAsyncDisposable
{
    private readonly HarnessRuntime _runtime;
    private readonly HarnessConfig _config;
    private readonly ResolvedProfile _profile;
    private readonly ModelConnection _model;
    private readonly IAgentSessionStore _store;
    private readonly ConsoleEventSink _sink;
    private readonly IAgentEventSink _runEventSink;
    private readonly PolicyToolApprovalPolicy _approval;
    private readonly IHarnessLogger _logger;

    public AgentHost(
        HarnessRuntime runtime,
        HarnessConfig config,
        ResolvedProfile profile,
        IAgentSessionStore store,
        ConsoleEventSink sink,
        IAgentEventSink? runEventSink,
        PolicyToolApprovalPolicy approval,
        IHarnessLogger logger,
        AgentSession session)
    {
        this._runtime = runtime;
        this._config = config;
        this._profile = profile;
        this._model = profile.Model;
        this._store = store;
        this._sink = sink;
        this._runEventSink = runEventSink ?? sink;
        this._approval = approval;
        this._logger = logger;
        this.Session = session;
    }

    public AgentSession Session { get; private set; }

    public async Task<int> RunReplAsync(CancellationToken cancellationToken)
    {
        this.PrintBanner();

        while (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine();
            Ansi.Write("你 > ", ConsoleColor.White);
            string? line = Console.ReadLine();
            if (line is null)
            {
                break;
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('/'))
            {
                bool keepRunning = await this.HandleCommandAsync(line, cancellationToken).ConfigureAwait(false);
                if (!keepRunning)
                {
                    break;
                }

                continue;
            }

            await this.RunTurnAsync(line, cancellationToken).ConfigureAwait(false);
        }

        Ansi.Line("\n再见。", ConsoleColor.DarkGray);
        return 0;
    }

    public async Task RunOnceAsync(string prompt, CancellationToken cancellationToken)
    {
        this.PrintBanner();
        Console.WriteLine();
        Ansi.Line($"你 > {prompt}", ConsoleColor.White);
        await this.RunTurnAsync(prompt, cancellationToken).ConfigureAwait(false);
    }

    public async Task RunTurnAsync(string userText, CancellationToken cancellationToken)
    {
        this._sink.BeginStreamLine();
        bool wroteText = false;

        try
        {
            await foreach (AgentResponseUpdate update in this._runtime.Agent
                .RunStreamingAsync([ChatMessage.User(userText)], this.Session, new AgentRunOptions
                {
                    EventSink = this._runEventSink,
                    ApprovalPolicy = this._approval,
                }, cancellationToken)
                .ConfigureAwait(false))
            {
                if (update.Text.Length > 0)
                {
                    this._sink.StreamText(update.Text);
                    wroteText = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Ansi.Line("\n（已取消）", ConsoleColor.DarkYellow);
        }
        catch (Exception ex) when (ex is ModelHttpException or ModelConnectionException)
        {
            this._sink.EndStreamLine();
            Ansi.Line($"\n模型调用失败：{ex.Message}", ConsoleColor.Red);
            Ansi.Line(
                "提示：检查 HARNESS_API_KEY / HARNESS_BASE_URL / HARNESS_MODEL 是否正确；" +
                "Ollama 默认地址为 http://localhost:11434/v1；也可用 HARNESS_MODEL_PROVIDER=mock 离线体验。",
                ConsoleColor.DarkGray);
        }
        catch (Exception ex)
        {
            this._sink.EndStreamLine();
            Ansi.Line($"\n运行失败：{ex.GetType().Name}: {ex.Message}", ConsoleColor.Red);
            this._logger.Debug("cli", ex.ToString());
        }
        finally
        {
            this._sink.EndStreamLine();
            if (!wroteText)
            {
                Ansi.Line("(本轮没有文本输出)", ConsoleColor.DarkGray);
            }
        }

        if (this._config.Sessions.Enabled && this._config.Sessions.AutoSave)
        {
            await this._store.SaveAsync(this.Session, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this._config.Sessions.Enabled)
        {
            await this._store.SaveAsync(this.Session).ConfigureAwait(false);
        }

        await this._runtime.DisposeAsync().ConfigureAwait(false);
    }

    private void PrintBanner()
    {
        Ansi.Line("╭──────────────────────────────────────────────────────────────╮", ConsoleColor.DarkCyan);
        Ansi.Line("│  Agent Harness · C# 智能体运行时                              │", ConsoleColor.DarkCyan);
        Ansi.Line("╰──────────────────────────────────────────────────────────────╯", ConsoleColor.DarkCyan);

        string provider = this._model.IsMock ? "mock（离线，无需密钥）" : $"{this._model.Provider} · {this._model.Model}";
        Ansi.Line($"  模型      : {provider}", ConsoleColor.Gray);
        Ansi.Line($"  档案      : {this._profile.Id}（{this._profile.Name}）", ConsoleColor.Gray);
        Ansi.Line($"  工具      : {this._runtime.Tools.Count} 个    技能: {this._runtime.Skills.Count} 个    MCP: {this._runtime.McpToolsets.Count} 个服务器", ConsoleColor.Gray);
        Ansi.Line($"  工作区    : {this._config.Tools.WorkspaceRoot}", ConsoleColor.Gray);
        Ansi.Line($"  审批模式  : {this._approval.Mode}    规则: {this._approval.Rules.Rules.Count} 条    会话: {this.Session.SessionId}", ConsoleColor.Gray);
        Ansi.Line("  输入 /help 查看命令，Ctrl+C 退出。", ConsoleColor.DarkGray);
    }

    private async Task<bool> HandleCommandAsync(string line, CancellationToken cancellationToken)
    {
        string[] parts = line.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string command = parts[0].ToLowerInvariant();

        switch (command)
        {
            case "/exit":
            case "/quit":
                return false;

            case "/help":
                this.PrintHelp();
                break;

            case "/tools":
                this.PrintTools();
                break;

            case "/skills":
                this.PrintSkills();
                break;

            case "/skill":
                this.PrintSkillBody(parts.Length > 1 ? parts[1] : string.Empty);
                break;

            case "/mcp":
                await this.PrintMcpAsync(cancellationToken).ConfigureAwait(false);
                break;

            case "/mcp-call":
                await this.CallMcpToolAsync(parts, cancellationToken).ConfigureAwait(false);
                break;

            case "/todos":
                this.PrintTodos();
                break;

            case "/agents":
                this.PrintAgents();
                break;

            case "/rules":
                this.PrintRules();
                break;

            case "/memory":
                this.PrintMemory();
                break;

            case "/session":
                await this.HandleSessionCommandAsync(parts, cancellationToken).ConfigureAwait(false);
                break;

            case "/new":
                this.Session = new AgentSession();
                Ansi.Line($"已创建新会话：{this.Session.SessionId}", ConsoleColor.Green);
                break;

            case "/approvals":
                this.HandleApprovalCommand(parts);
                break;

            case "/verbose":
                this._sink.Verbose = !this._sink.Verbose;
                Ansi.Line($"详细模式：{(this._sink.Verbose ? "开" : "关")}", ConsoleColor.DarkGray);
                break;

            case "/config":
                this.PrintConfig();
                break;

            case "/clear":
                Console.Clear();
                break;

            default:
                Ansi.Line($"未知命令：{command}（输入 /help 查看）", ConsoleColor.Yellow);
                break;
        }

        return true;
    }

    private void PrintHelp()
    {
        Ansi.Line("""
            命令：
              /help                     查看帮助
              /tools                    列出所有可用工具（含审批要求）
              /skills                   列出技能
              /skill <name>             查看技能正文
              /mcp                      查看 MCP 服务器 / 工具 / 资源 / 提示词
              /mcp-call <server> <tool> [json]   直接调用 MCP 工具
              /todos                    查看当前待办
              /agents                   查看所有智能体档案
              /rules                    查看审批规则
              /memory                   查看会话记忆文件
              /session list             列出已保存会话
              /session save [id]        保存当前会话
              /session load <id>        加载会话
              /session delete <id>      删除会话
              /new                      新建会话
              /approvals [readonly|all|deny]  查看/切换审批模式
              /verbose                  切换详细日志
              /config                   查看生效配置
              /clear                    清屏
              /exit                     退出
            """, ConsoleColor.Gray);
    }

    private void PrintTools()
    {
        Ansi.Line($"工具（{this._runtime.Tools.Count}）：", ConsoleColor.Cyan);
        foreach (AITool tool in this._runtime.Tools.OrderBy(t => t.Category).ThenBy(t => t.Name, StringComparer.Ordinal))
        {
            string approval = tool.RequiresApproval ? " ⚠需审批" : string.Empty;
            Ansi.Line($"  [{tool.Category,-8}] {tool.Name}{approval}", tool.RequiresApproval ? ConsoleColor.Yellow : ConsoleColor.Gray);
            if (!string.IsNullOrWhiteSpace(tool.Description))
            {
                Ansi.Line($"             {tool.Description}", ConsoleColor.DarkGray);
            }
        }
    }

    private void PrintSkills()
    {
        if (this._runtime.Skills.Count == 0)
        {
            Ansi.Line("没有发现技能（skills/ 下需要 SKILL.md）。", ConsoleColor.DarkYellow);
            return;
        }

        Ansi.Line($"技能（{this._runtime.Skills.Count}）：", ConsoleColor.Cyan);
        foreach (AgentSkill skill in this._runtime.Skills)
        {
            Ansi.Line($"  {skill.Name}", ConsoleColor.Gray);
            Ansi.Line($"    {skill.Description}", ConsoleColor.DarkGray);
            Ansi.Line($"    目录：{this.DisplaySkillPath(skill)}  资源 {skill.Resources.Count}  脚本 {skill.Scripts.Count}", ConsoleColor.DarkGray);
        }
    }

    private string DisplaySkillPath(AgentSkill skill)
    {
        // 相对技能根目录的上级（通常是仓库根）展示，避免受启动目录影响。
        string? root = this._profile.SkillPaths.FirstOrDefault(path =>
            skill.DirectoryPath.StartsWith(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        if (root is null)
        {
            return skill.DirectoryPath;
        }

        string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))) ?? root;
        return Path.GetRelativePath(parent, skill.DirectoryPath).Replace('\\', '/');
    }

    private void PrintSkillBody(string name)
    {
        AgentSkill? skill = this._runtime.Skills.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
        {
            Ansi.Line($"未找到技能 '{name}'。", ConsoleColor.Yellow);
            return;
        }

        Ansi.Line($"# {skill.Name}\n{skill.Description}\n", ConsoleColor.Cyan);
        Ansi.Line(skill.Body.Length > 4000 ? skill.Body[..4000] + "\n...（已截断）" : skill.Body, ConsoleColor.Gray);
        if (skill.Scripts.Count > 0)
        {
            Ansi.Line("\n脚本：" + string.Join(", ", skill.Scripts), ConsoleColor.DarkGray);
        }
    }

    private async Task PrintMcpAsync(CancellationToken cancellationToken)
    {
        if (this._runtime.McpToolsets.Count == 0)
        {
            Ansi.Line("没有已连接的 MCP 服务器。", ConsoleColor.DarkYellow);
            return;
        }

        foreach (McpToolset toolset in this._runtime.McpToolsets)
        {
            McpClient client = toolset.Client;
            Ansi.Line($"● {client.ServerName}  ({client.ServerNameFromServer} {client.ServerVersion}, 协议 {client.ProtocolVersion})", ConsoleColor.Cyan);
            foreach (AITool tool in toolset.Tools)
            {
                Ansi.Line($"    工具 {tool.Name}  → 远端 {toolset.RemoteToolName(tool.Name)}", ConsoleColor.Gray);
            }

            try
            {
                foreach ((string uri, string? name, string? description) in await client.ListResourcesAsync(cancellationToken).ConfigureAwait(false))
                {
                    Ansi.Line($"    资源 {uri}  {name}  {description}", ConsoleColor.DarkGray);
                }

                foreach ((string name, string? description) in await client.ListPromptsAsync(cancellationToken).ConfigureAwait(false))
                {
                    Ansi.Line($"    提示词 {name}  {description}", ConsoleColor.DarkGray);
                }
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException)
            {
                Ansi.Line($"    （读取资源/提示词失败：{ex.Message}）", ConsoleColor.DarkYellow);
            }
        }
    }

    private async Task CallMcpToolAsync(string[] parts, CancellationToken cancellationToken)
    {
        if (parts.Length < 3)
        {
            Ansi.Line("用法：/mcp-call <server> <tool> [json 参数]", ConsoleColor.Yellow);
            return;
        }

        McpToolset? toolset = this._runtime.McpToolsets.FirstOrDefault(t =>
            string.Equals(t.Client.ServerName, parts[1], StringComparison.OrdinalIgnoreCase));
        if (toolset is null)
        {
            Ansi.Line($"未找到 MCP 服务器 '{parts[1]}'。", ConsoleColor.Yellow);
            return;
        }

        string arguments = parts.Length > 3 ? parts[3] : "{}";
        try
        {
            JsonElement payload = JsonDocument.Parse(arguments).RootElement.Clone();
            McpToolResult result = await toolset.Client
                .CallToolAsync(parts[2], payload, cancellationToken)
                .ConfigureAwait(false);
            Ansi.Line(result.IsError ? $"✗ {result.Text}" : result.Text, result.IsError ? ConsoleColor.Red : ConsoleColor.Gray);
        }
        catch (JsonException ex)
        {
            Ansi.Line($"参数不是合法 JSON：{ex.Message}", ConsoleColor.Red);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            Ansi.Line($"调用失败：{ex.Message}", ConsoleColor.Red);
        }
    }

    private void PrintTodos()
    {
        var provider = this._runtime.ContextProviders.OfType<TodoProvider>().FirstOrDefault();
        if (provider is null)
        {
            Ansi.Line("TodoProvider 未启用。", ConsoleColor.DarkYellow);
            return;
        }

        IReadOnlyList<TodoItem> items = provider.GetItems(this.Session);
        if (items.Count == 0)
        {
            Ansi.Line("当前没有待办。", ConsoleColor.DarkGray);
            return;
        }

        foreach (TodoItem item in items)
        {
            Ansi.Line($"  [{item.Id}] {(item.Completed ? "✓" : "·")} {item.Title}" +
                      (item.Completed ? $"（{item.CompletionReason}）" : string.Empty),
                item.Completed ? ConsoleColor.DarkGreen : ConsoleColor.Gray);
        }
    }

    private void PrintMemory()
    {
        var provider = this._runtime.ContextProviders.OfType<FileMemoryProvider>().FirstOrDefault();
        if (provider is null)
        {
            Ansi.Line("FileMemoryProvider 未启用。", ConsoleColor.DarkYellow);
            return;
        }

        string directory = provider.GetSessionDirectory(this.Session);
        if (!Directory.Exists(directory))
        {
            Ansi.Line("当前会话还没有记忆文件。", ConsoleColor.DarkGray);
            return;
        }

        Ansi.Line($"记忆目录：{directory}", ConsoleColor.Cyan);
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).OrderBy(f => f))
        {
            Ansi.Line($"  {Path.GetRelativePath(directory, file)}  ({new FileInfo(file).Length} 字节)", ConsoleColor.Gray);
        }
    }

    private async Task HandleSessionCommandAsync(string[] parts, CancellationToken cancellationToken)
    {
        string action = parts.Length > 1 ? parts[1].ToLowerInvariant() : "info";
        switch (action)
        {
            case "list":
            {
                IReadOnlyList<SessionSummary> sessions = await this._store.ListAsync(cancellationToken).ConfigureAwait(false);
                if (sessions.Count == 0)
                {
                    Ansi.Line("没有已保存的会话。", ConsoleColor.DarkGray);
                    return;
                }

                foreach (SessionSummary session in sessions)
                {
                    string marker = session.SessionId == this.Session.SessionId ? "*" : " ";
                    Ansi.Line($"{marker} {session.SessionId}  消息 {session.MessageCount}  ~{session.TokenEstimate} tokens  更新于 {session.UpdatedAt.ToLocalTime():yyyy-MM-dd HH:mm}", ConsoleColor.Gray);
                }

                break;
            }

            case "save":
            {
                if (parts.Length > 2)
                {
                    this.Session.SessionId = parts[2];
                }

                await this._store.SaveAsync(this.Session, cancellationToken).ConfigureAwait(false);
                Ansi.Line($"已保存会话 {this.Session.SessionId}。", ConsoleColor.Green);
                break;
            }

            case "load":
            {
                if (parts.Length < 3)
                {
                    Ansi.Line("用法：/session load <id>", ConsoleColor.Yellow);
                    return;
                }

                AgentSession? loaded = await this._store.LoadAsync(parts[2], cancellationToken).ConfigureAwait(false);
                if (loaded is null)
                {
                    Ansi.Line($"会话 '{parts[2]}' 不存在。", ConsoleColor.Yellow);
                    return;
                }

                this.Session = loaded;
                Ansi.Line($"已加载会话 {loaded.SessionId}（{loaded.ChatHistory.Count} 条历史）。", ConsoleColor.Green);
                break;
            }

            case "delete":
            {
                if (parts.Length < 3)
                {
                    Ansi.Line("用法：/session delete <id>", ConsoleColor.Yellow);
                    return;
                }

                bool deleted = await this._store.DeleteAsync(parts[2], cancellationToken).ConfigureAwait(false);
                Ansi.Line(deleted ? "已删除。" : "未找到该会话。", deleted ? ConsoleColor.Green : ConsoleColor.Yellow);
                break;
            }

            default:
                Ansi.Line($"会话 {this.Session.SessionId}：{this.Session.ChatHistory.Count} 条历史，约 {this.Session.EstimateTokenCount()} tokens，" +
                          $"创建于 {this.Session.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}", ConsoleColor.Gray);
                break;
        }

        if (this._config.Sessions.Enabled)
        {
            await this._store.SaveAsync(this.Session, cancellationToken).ConfigureAwait(false);
        }
    }

    private void HandleApprovalCommand(string[] parts)
    {
        if (parts.Length < 2)
        {
            Ansi.Line($"当前审批模式：{this._approval.Mode}（readonly / all / deny）", ConsoleColor.Gray);
            return;
        }

        switch (parts[1].ToLowerInvariant())
        {
            case "readonly":
            case "read-only":
                this._approval.Mode = ApprovalMode.ReadOnly;
                break;
            case "all":
            case "approveall":
                this._approval.Mode = ApprovalMode.ApproveAll;
                break;
            case "deny":
            case "denyall":
                this._approval.Mode = ApprovalMode.DenyAll;
                break;
            default:
                Ansi.Line("未知模式，可选：readonly / all / deny", ConsoleColor.Yellow);
                return;
        }

        Ansi.Line($"审批模式已切换为：{this._approval.Mode}", ConsoleColor.Green);
    }

    private void PrintConfig()
    {
        Ansi.Line("生效配置（密钥不显示）：", ConsoleColor.Cyan);
        Ansi.Line($"  档案      : {this._profile.Id}（{this._profile.Name}）", ConsoleColor.Gray);
        Ansi.Line($"  模型      : {this._model.Provider} / {this._model.Model} / {this._model.BaseUrl}", ConsoleColor.Gray);
        Ansi.Line($"  密钥      : {(this._model.HasCredentials ? "已从环境变量注入" : "未设置（将使用离线 Mock）")}", ConsoleColor.Gray);
        Ansi.Line($"  迭代上限  : {this._profile.Agent.MaxIterations}    工具上限: {this._profile.Agent.MaxToolCalls}", ConsoleColor.Gray);
        Ansi.Line($"  温度      : {this._profile.Agent.Temperature}    最大输出: {this._profile.Agent.MaxOutputTokens?.ToString() ?? "默认"}", ConsoleColor.Gray);
        Ansi.Line($"  压缩      : {this._profile.EnableCompaction} / {this._profile.CompactionStrategy} / {this._profile.Agent.CompactionTokenBudget} tokens", ConsoleColor.Gray);
        Ansi.Line($"  文件工具  : {this._config.Tools.EnableFileTools}    命令执行: {this._config.Tools.EnableShellTool}    网络: {this._config.Tools.EnableHttpTool}", ConsoleColor.Gray);
        Ansi.Line($"  技能      : {this._config.Skills.Enabled}  路径: {string.Join(", ", this._profile.SkillPaths)}", ConsoleColor.Gray);
        Ansi.Line($"  MCP       : {string.Join(", ", this._profile.McpServers.Select(s => s.Name))}", ConsoleColor.Gray);
        Ansi.Line($"  会话存储  : {this._profile.Config.Sessions.Store} → {this._config.Sessions.Directory}", ConsoleColor.Gray);
        Ansi.Line($"  事件日志  : {this._config.Telemetry.JournalPath}", ConsoleColor.Gray);
        Ansi.Line($"  审批规则  : {this._approval.Rules.Rules.Count} 条", ConsoleColor.Gray);
    }

    private void PrintAgents()
    {
        Ansi.Line("智能体档案：", ConsoleColor.Cyan);
        foreach (AgentProfileDescriptor profile in AgentProfileResolver.Describe(this._config))
        {
            string marker = string.Equals(profile.Id, this._profile.Id, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
            Ansi.Line($"  {marker} {profile.Id,-16} {profile.Name,-18} 模型={profile.Model} 模式={profile.Mode}", ConsoleColor.Gray);
        }
    }

    private void PrintRules()
    {
        if (this._approval.Rules.Rules.Count == 0)
        {
            Ansi.Line("当前没有审批规则。", ConsoleColor.DarkGray);
            return;
        }

        Ansi.Line("审批规则（优先于审批模式）：", ConsoleColor.Cyan);
        foreach (ApprovalRule rule in this._approval.Rules.Rules)
        {
            Ansi.Line($"  {rule.DecisionName,-5} tool={rule.ToolPattern ?? "*"} category={rule.Category ?? "*"}",
                rule.Allow ? ConsoleColor.Green : ConsoleColor.Red);
        }
    }
}
