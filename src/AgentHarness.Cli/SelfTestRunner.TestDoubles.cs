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

    public string? LastError => "selftest transport unavailable";

    public event EventHandler<McpTransportClosedEventArgs>? Closed
    {
        add { }
        remove { }
    }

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
