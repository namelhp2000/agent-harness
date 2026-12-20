using System.Security.Cryptography;
using System.Text;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;
using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 大输出闭环回归：1MB / 5MB / 20MB 工具结果的落盘完整性、模型可见预览严格有界、
/// read_tool_result 按块回读（单次有上限、越界安全），以及 read_tool_result 自身不再二次落盘。
/// </summary>
public sealed class LargeOutputSpillTests
{
    [Theory]
    [InlineData(1_048_576)]
    [InlineData(5_242_880)]
    [InlineData(20_971_520)]
    public void SaveAndChunkedRead_PreserveLargeContent(int chars)
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 12000, PreviewChars = 2000 },
                root);
            string content = BuildContent(chars);
            string? id = store.Save("read_file", "call-" + chars, content);
            Assert.NotNull(id);

            string path = Path.Combine(store.RootDirectory, id + ".txt");
            Assert.True(File.Exists(path), "spill 文件应存在");
            Assert.Equal(Encoding.UTF8.GetByteCount(content), new FileInfo(path).Length);

            var rebuilt = new StringBuilder(content.Length);
            int offset = 0;
            while (true)
            {
                string? chunk = store.Read(id!, offset, ToolResultSpillStore.MaxReadCharsPerCall);
                Assert.NotNull(chunk);
                if (chunk!.Length == 0)
                {
                    break;
                }

                Assert.True(chunk.Length <= ToolResultSpillStore.MaxReadCharsPerCall, "单次分块读取不得超过上限");
                rebuilt.Append(chunk);
                offset += chunk.Length;
            }

            // 分块拼接后必须与原始内容逐字节一致（不能只看长度，避免中间丢块）。
            Assert.Equal(content.Length, offset);
            Assert.Equal(Hash(content), Hash(rebuilt.ToString()));

            // 请求超过单次上限时按上限截断，不把整个文件读进内存。
            string clamped = store.Read(id!, 0, 10_000_000)!;
            Assert.Equal(ToolResultSpillStore.MaxReadCharsPerCall, clamped.Length);

            // 越界 offset 返回空串而不是抛异常或返回整段内容。
            Assert.Equal(string.Empty, store.Read(id!, content.Length + 10, 100));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Preview_IsBounded_AndSpillIdIsRecoverable()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 12000, PreviewChars = 2000 },
                root);
            ToolInvoker invoker = NewInvoker(store);
            string content = BuildContent(1_048_576);
            var sink = new RecordingSink();

            FunctionResultContent result = await invoker.InvokeAsync(
                TestTools.Call("read_file", "{\"path\":\"big.txt\"}", "c-big"),
                [TextTool("read_file", content)],
                new AgentSession { SessionId = "big" },
                sink);

            ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
            Assert.NotNull(completed.SpillId);
            Assert.Equal("spill", completed.TruncationReason);
            Assert.Equal(content.Length, completed.ResultChars);
            Assert.True(result.Result.Length <= 2400, $"模型可见预览应严格有界，实际 {result.Result.Length} 字符");
            Assert.Contains(completed.SpillId!, result.Result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReadToolResult_IsNotSpilledAgain()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions { ThresholdChars = 12000, PreviewChars = 2000 },
                root);
            ToolInvoker invoker = NewInvoker(store);
            var sink = new RecordingSink();
            string chunk = BuildContent(40_000);

            FunctionResultContent result = await invoker.InvokeAsync(
                TestTools.Call(ToolResultSpillStore.ReadToolName, "{\"id\":\"spill-abcdef\"}", "c-read"),
                [TextTool(ToolResultSpillStore.ReadToolName, chunk)],
                new AgentSession { SessionId = "read" },
                sink);

            ToolCallCompletedEvent completed = Assert.Single(sink.OfType<ToolCallCompletedEvent>());
            Assert.Null(completed.SpillId);
            Assert.True(completed.Truncated);
            Assert.StartsWith(chunk[..1000], result.Result, StringComparison.Ordinal);
            Assert.InRange(result.Result.Length, 32_000, 33_000);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_OverFileCap_TruncatesWithMarker()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions
                {
                    ThresholdChars = 1000,
                    PreviewChars = 500,
                    MaxPerFileChars = 50_000,
                },
                root);
            string content = BuildContent(80_000);
            string? id = store.Save("shell", "cap", content);
            Assert.NotNull(id);

            string text = store.Read(id!, 0, ToolResultSpillStore.MaxReadCharsPerCall)!;
            Assert.StartsWith(content[..1000], text, StringComparison.Ordinal);
            // 上限标记写在文件末尾，按 offset 读最后一段才能看到。
            string tail = store.Read(id!, 48_000, 4_000)!;
            Assert.Contains("单条上限", tail);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_Rejects_WhenSingleResultExceedsTotalBudget()
    {
        string root = NewTempDirectory();
        try
        {
            var store = new ToolResultSpillStore(
                new ToolResultSpillOptions
                {
                    ThresholdChars = 1000,
                    PreviewChars = 500,
                    MaxTotalBytes = 2048,
                    MaxFiles = 10,
                },
                root);
            Assert.Null(store.Save("shell", "too-big", BuildContent(5000)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ToolInvoker NewInvoker(ToolResultSpillStore store) => new(
        new SilentLogger(),
        new ToolInvokerOptions
        {
            MaxResultChars = 32_000,
            ApprovalPolicy = new PolicyToolApprovalPolicy(ApprovalMode.ApproveAll),
            SpillStore = store,
        });

    private static AIFunction TextTool(string name, string text) => new(
        name,
        "测试工具",
        JsonSchemaFactory.EmptyObjectSchema,
        (_, _) => ValueTask.FromResult<object?>(text),
        category: "file");

    /// <summary>按行号生成可校验内容：同一段重复无法发现“中间丢块”。</summary>
    private static string BuildContent(int chars)
    {
        var builder = new StringBuilder(chars + 128);
        int line = 0;
        while (builder.Length < chars)
        {
            builder.Append('L').Append(line.ToString("D7")).Append(':');
            int pad = Math.Min(120, chars - builder.Length);
            for (int index = 0; index < pad; index++)
            {
                builder.Append((char)('a' + (line + index) % 26));
            }

            builder.Append('\n');
            line++;
        }

        return builder.Length == chars ? builder.ToString() : builder.ToString(0, chars);
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string NewTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "harness-spill-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }
}
