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

internal static partial class SelfTestRunner
{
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

}
