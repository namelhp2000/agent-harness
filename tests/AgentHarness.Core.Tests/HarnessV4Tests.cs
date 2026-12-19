using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Agent;
using AgentHarness.Core.Text;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 第四轮（web-search 截断）回归：结构化截断、spill 预览可解析、UTF-16 安全、
/// 压缩后仍可解析，以及工具捕获上限与 spill 阈值的一致性。
/// </summary>
public sealed class HarnessV4Tests
{
    [Fact]
    public void StructuredTruncation_KeepsSearchJsonParseableAndPreservesUrls()
    {
        string json = SearchJson(count: 6, snippetChars: 400);

        StructuredTruncationResult result = StructuredTruncation.Truncate(json, 1200, "result_limit");

        Assert.True(result.Truncated);
        Assert.True(result.IsJson);
        Assert.True(result.Text.Length <= 1200, $"预览超预算：{result.Text.Length}");
        Assert.DoesNotContain('\uFFFD', result.Text);
        using JsonDocument document = JsonDocument.Parse(result.Text);
        JsonElement root = document.RootElement;
        JsonElement results = root.GetProperty("results");
        Assert.True(results.GetArrayLength() >= 1);
        Assert.True(results.GetArrayLength() < 6, "应丢弃尾部条目而不是裸切 JSON");
        foreach (JsonElement item in results.EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("url").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("title").GetString()));
            Assert.True(item.GetProperty("snippet").GetString()!.Length <= StructuredTruncation.DefaultSnippetChars + 1);
        }

        JsonElement truncation = root.GetProperty("truncation");
        Assert.Equal(json.Length, truncation.GetProperty("originalChars").GetInt32());
        Assert.True(truncation.GetProperty("droppedItems").GetInt32() > 0);
        Assert.Equal("result_limit", truncation.GetProperty("reason").GetString());
    }

    [Fact]
    public void StructuredTruncation_ExactlyAtLimitIsUnchanged()
    {
        string json = SearchJson(count: 3, snippetChars: 40);

        StructuredTruncationResult result = StructuredTruncation.Truncate(json, json.Length);

        Assert.False(result.Truncated);
        Assert.Equal(json, result.Text);
    }

    [Fact]
    public void StructuredTruncation_InvalidJsonFallsBackToUtf16SafeSlice()
    {
        string text = "{not-json " + new string('x', 500) + "😀tail";

        StructuredTruncationResult result = StructuredTruncation.Truncate(text, 120, "result_limit");

        Assert.True(result.Truncated);
        Assert.False(result.IsJson);
        Assert.Contains("结果被截断", result.Text, StringComparison.Ordinal);
        Assert.Contains("原始", result.Text, StringComparison.Ordinal);
        AssertNoLoneSurrogate(result.Text);
    }

    [Fact]
    public void StructuredTruncation_NeverSplitsSurrogatePair()
    {
        string text = new string('a', 99) + "😀" + new string('b', 200);

        StructuredTruncationResult result = StructuredTruncation.Truncate(text, 100, "result_limit");

        Assert.True(result.Truncated);
        AssertNoLoneSurrogate(result.Text);
        Assert.EndsWith("a", result.Text.Split('\n')[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SpillPreview_IsParseableJsonAndReadableById()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions
                {
                    ThresholdChars = 300,
                    PreviewChars = 700,
                    MaxFiles = 10,
                    MaxTotalBytes = 4 * 1024 * 1024,
                },
                root);
            ToolInvoker invoker = new(new SilentLogger(), new ToolInvokerOptions
            {
                MaxResultChars = 2000,
                ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
                SpillStore = store,
            });
            string json = SearchJson(count: 6, snippetChars: 400);
            AIFunction tool = new(
                "web_search",
                "搜索",
                JsonSchemaFactory.EmptyObjectSchema,
                (_, _) => ValueTask.FromResult<object?>(json),
                category: "skill");
            var sink = new RecordingSink();

            FunctionResultContent result = await invoker.InvokeAsync(
                TestTools.Call("web_search", "{}", "c-search"),
                [tool],
                new AgentSession { SessionId = "search" },
                sink,
                cancellationToken: CancellationToken.None);

            ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
            Assert.NotNull(completed.SpillId);
            Assert.Equal("spill", completed.TruncationReason);
            Assert.True(completed.KeptChars > 0 && completed.KeptChars <= result.Result.Length);
            Assert.True(completed.ResultChars > completed.KeptChars);
            using JsonDocument preview = JsonDocument.Parse(result.Result);
            JsonElement truncation = preview.RootElement.GetProperty("truncation");
            Assert.Equal(completed.SpillId, truncation.GetProperty("spillId").GetString());
            Assert.True(truncation.GetProperty("recoverable").GetBoolean());
            Assert.True(preview.RootElement.GetProperty("results").GetArrayLength() >= 1);

            // 完整内容仍可按标识回读（模型工具与 store 两条路径）。
            Assert.Equal(json, store.Read(completed.SpillId!));
            AITool readTool = store.CreateReadTool();
            Assert.Equal("read_tool_result", readTool.Name);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NonJsonSpillPreview_ContainsReadableMetadata()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 200, PreviewChars = 400 },
                root);
            ToolInvoker invoker = new(new SilentLogger(), new ToolInvokerOptions
            {
                MaxResultChars = 1000,
                ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
                SpillStore = store,
            });
            string html = "<html><script>var x=1;</script>" + new string('中', 900) + "😀</html>";
            AIFunction tool = new(
                "http_get",
                "抓取",
                JsonSchemaFactory.EmptyObjectSchema,
                (_, _) => ValueTask.FromResult<object?>(html),
                category: "network");
            var sink = new RecordingSink();

            FunctionResultContent result = await invoker.InvokeAsync(
                TestTools.Call("http_get", "{}", "c-http"),
                [tool],
                new AgentSession { SessionId = "http" },
                sink,
                cancellationToken: CancellationToken.None);

            ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
            Assert.NotNull(completed.SpillId);
            Assert.Contains("完整内容已落盘", result.Result, StringComparison.Ordinal);
            Assert.Contains(completed.SpillId!, result.Result, StringComparison.Ordinal);
            Assert.Contains("read_tool_result", result.Result, StringComparison.Ordinal);
            Assert.Equal(html, store.Read(completed.SpillId!));
            AssertNoLoneSurrogate(result.Result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CompactionKeepsSearchJsonParseableAndPreservesUrls()
    {
        string json = SearchJson(count: 5, snippetChars: 600);
        var session = new AgentSession { SessionId = "compact-search" };
        session.ChatHistory.Add(ChatMessage.User("搜索最新 AI 资讯"));
        var assistant = new ChatMessage(ChatRole.Assistant);
        assistant.Contents.Add(TestTools.Call("web_search", "{}", "c1"));
        session.ChatHistory.Add(assistant);
        var toolMessage = new ChatMessage(ChatRole.Tool);
        toolMessage.Contents.Add(new FunctionResultContent("c1", "web_search", json, isError: false));
        session.ChatHistory.Add(toolMessage);
        session.ChatHistory.Add(ChatMessage.Assistant("以下是结果…"));

        var strategy = new ToolResultCompactionStrategy();
        await strategy.CompactAsync(
            session,
            new ScriptedChatClient(),
            new CompactionPreferences
            {
                TokenBudget = 100_000,
                MinRetainedMessages = 2,
                ToolResultThreshold = 400,
            });

        FunctionResultContent compacted = session.ChatHistory
            .SelectMany(message => message.FunctionResults)
            .Single(item => item.CallId == "c1");
        using JsonDocument document = JsonDocument.Parse(compacted.Result);
        JsonElement results = document.RootElement.GetProperty("results");
        Assert.True(results.GetArrayLength() >= 1);
        Assert.False(string.IsNullOrWhiteSpace(results[0].GetProperty("url").GetString()));
        Assert.Equal("compaction", document.RootElement.GetProperty("truncation").GetProperty("reason").GetString());
    }

    [Fact]
    public void SkillEnvelope_TruncatesStdoutJsonButKeepsEnvelope()
    {
        string json = SearchJson(count: 6, snippetChars: 400);
        string envelope = "exit_code=0\n--- stdout ---\n" + json + "\n--- stderr ---\n";

        StructuredTruncationResult result = StructuredTruncation.Truncate(
            envelope,
            1400,
            "spill",
            "spill-envelope1234");

        Assert.True(result.Truncated);
        Assert.StartsWith("exit_code=0", result.Text, StringComparison.Ordinal);
        Assert.EndsWith("--- stderr ---\n", result.Text, StringComparison.Ordinal);
        int start = result.Text.IndexOf("--- stdout ---\n", StringComparison.Ordinal) + "--- stdout ---\n".Length;
        int end = result.Text.LastIndexOf("\n--- stderr ---", StringComparison.Ordinal);
        string stdout = result.Text[start..end];
        using JsonDocument document = JsonDocument.Parse(stdout);
        Assert.True(document.RootElement.GetProperty("results").GetArrayLength() >= 1);
        Assert.Equal(
            "spill-envelope1234",
            document.RootElement.GetProperty("truncation").GetProperty("spillId").GetString());
    }

    [Fact]
    public void ToolOutputBudget_CaptureIsAboveSpillThreshold()
    {
        var spill = new ToolResultSpillOptions { Enabled = true, ThresholdChars = 12000, PreviewChars = 1200 };

        int capture = ToolOutputBudget.CaptureChars(configured: 8000, spill);
        int floor = ToolOutputBudget.RequestFloor(spill);

        Assert.True(capture > spill.ThresholdChars, $"捕获上限 {capture} 必须高于 spill 阈值");
        Assert.True(floor > spill.ThresholdChars);
        Assert.True(ToolOutputBudget.CaptureChars(configured: 40000, spill) >= 40000);
        Assert.Equal(0, ToolOutputBudget.RequestFloor(new ToolResultSpillOptions { Enabled = false }));
    }

    [Fact]
    public void TextTruncation_EmojiAtBoundary()
    {
        string text = new string('a', 9) + "😀" + new string('b', 10);
        string cut = TextTruncation.Truncate(text, 10);
        AssertNoLoneSurrogate(cut);
        Assert.Equal(9, cut.Length);
    }

    private static string SearchJson(int count, int snippetChars)
    {
        var results = Enumerable.Range(0, count).Select(index => new Dictionary<string, object?>
        {
            ["title"] = $"第 {index} 条：AI 行业最新动态 – 标题测试",
            ["url"] = $"https://example.com/news/{index}?utm_source=bing",
            ["snippet"] = new string('摘', snippetChars) + $" 😀 摘要结尾 {index}",
            ["source"] = "bing",
            ["score"] = 3.2 + index,
        }).ToList();

        return JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["query"] = "AI 最新资讯",
                ["count"] = count,
                ["elapsed_ms"] = 120,
                ["sources"] = new object[]
                {
                    new { name = "bing", http_status = 200, elapsed_ms = 96, count },
                },
                ["results"] = results,
            },
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static void AssertNoLoneSurrogate(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]))
            {
                Assert.True(index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]), "存在孤立高代理字符");
                index++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[index]), "存在孤立低代理字符");
            }
        }
    }

    private static string NewTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "harness-v4-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }
}
