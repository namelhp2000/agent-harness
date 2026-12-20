using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Hosting;
using AgentHarness.Hosting.Configuration;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 单轮运行时间预算：默认 1 小时、测试覆盖与边界校验。
/// 该预算只影响“两次模型调用之间”的协作式收尾，不能与 SSE 空闲、工具超时混为一谈，
/// 因此这里同时锁定默认值与可填范围，避免后续误把其它超时统一拉长。
/// </summary>
public sealed class RunTimeoutPolicyTests
{
    [Fact]
    public void DefaultsToOneHour()
    {
        Assert.Equal(3600, new AgentSettings().RunTimeoutSeconds);
        Assert.Equal(3600, RunTimeoutPolicy.DefaultSeconds);
    }

    [Theory]
    [InlineData("0", true)]        // 0 = 不限制
    [InlineData("60", true)]       // 下限
    [InlineData("3599", true)]
    [InlineData("3600", true)]     // 1 小时
    [InlineData("3601", true)]
    [InlineData("86400", true)]    // 上限（24h）
    [InlineData("86401", false)]   // 超上限
    [InlineData("59", false)]      // 低于下限且非 0
    [InlineData("1", false)]
    [InlineData("-1", false)]      // 负数
    [InlineData("abc", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ValidateEnforcesRange(string? raw, bool valid)
    {
        string? error = RunTimeoutPolicy.Validate(raw);
        Assert.Equal(valid, error is null);
        if (!valid)
        {
            Assert.Contains("agent.runTimeoutSeconds", error);
        }
    }

    [Fact]
    public async Task ResolveFallsBackToConfiguredValueWhenParameterMissing()
    {
        string? previous = Environment.GetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable, null);

            // 参数服务为空（数据库未启用/旧部署未种子）时沿用档案或 appsettings 的解析值。
            RunTimeoutResolution resolution = await RunTimeoutPolicy.ResolveAsync(null, 42);
            Assert.Equal(42, resolution.Seconds);
            Assert.Equal(RunTimeoutPolicy.SourceConfig, resolution.Source);
            Assert.Equal(TimeSpan.FromSeconds(42), resolution.ToDuration());
        }
        finally
        {
            Environment.SetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable, previous);
        }
    }

    [Fact]
    public async Task EnvironmentVariableShortensBudgetForTests()
    {
        string? previous = Environment.GetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable, "6");

            // 测试覆盖只用于缩短同一代码路径；生产断言仍应看到 3600。
            RunTimeoutResolution resolution = await RunTimeoutPolicy.ResolveAsync(null, 3600);
            Assert.Equal(6, resolution.Seconds);
            Assert.Equal(RunTimeoutPolicy.SourceEnvironment, resolution.Source);
            Assert.Equal(TimeSpan.FromSeconds(6), resolution.ToDuration());

            // 非法覆盖值必须被忽略，回退到配置值而不是变成“不限制”。
            Environment.SetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable, "abc");
            RunTimeoutResolution fallback = await RunTimeoutPolicy.ResolveAsync(null, 3600);
            Assert.Equal(3600, fallback.Seconds);
            Assert.Equal(RunTimeoutPolicy.SourceConfig, fallback.Source);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RunTimeoutPolicy.EnvironmentVariable, previous);
        }
    }

    [Fact]
    public void ZeroMeansUnlimited()
    {
        Assert.Null(new RunTimeoutResolution(0, RunTimeoutPolicy.SourceParameter).ToDuration());
    }

    [Fact]
    public async Task RunBudget_ExcludesApprovalWait()
    {
        // 预算 120ms，审批等待 500ms：等待属于“等用户”，不得让本轮被判超时。
        var client = new ScriptedChatClient()
            .ThenToolCalls(("c1", "write_note", "{}"))
            .ThenText("完成");
        var sink = new RecordingSink();
        var options = new ChatClientAgentOptions
        {
            Instructions = "测试",
            EnableCompaction = false,
            MaxIterations = 4,
            MaxToolCalls = 4,
            MaxRunDuration = TimeSpan.FromMilliseconds(120),
            Tools = { TestTools.Writer() },
        };
        var agent = new ChatClientAgent(client, options);

        await agent.RunAsync(
            [ChatMessage.User("写文件")],
            new AgentSession(),
            new AgentRunOptions
            {
                EventSink = sink,
                MaxDuration = TimeSpan.FromMilliseconds(120),
                ApprovalPolicy = new SlowApprovalPolicy(500),
            });

        Assert.DoesNotContain(sink.OfType<WarningEvent>(), item => item.Message.Contains("时间预算"));
        RunCompletedEvent run = Assert.Single(sink.OfType<RunCompletedEvent>());
        Assert.False(run.TimedOut);
        Assert.Equal(2, client.CallCount);
    }

    [Fact]
    public void UserWaitClock_AccumulatesPausedTime()
    {
        var clock = new UserWaitClock();
        using (clock.Pause())
        {
            Thread.Sleep(40);
        }

        Assert.True(clock.Waited >= TimeSpan.FromMilliseconds(30), clock.Waited.ToString());
    }

    private sealed class SlowApprovalPolicy(int delayMs) : IToolApprovalPolicy
    {
        public async ValueTask<ToolApprovalDecision> EvaluateAsync(
            ToolApprovalRequest request,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            return ToolApprovalDecision.Approve;
        }
    }
}
