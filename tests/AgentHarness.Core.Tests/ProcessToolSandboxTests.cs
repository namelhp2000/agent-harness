using AgentHarness.Abstractions.Tools;
using AgentHarness.Core.Tools;

namespace AgentHarness.Core.Tests;

/// <summary>
/// 默认进程沙箱：路径逃逸（含符号链接）、环境变量白名单、无 shell 拼接、超时清理、输出上限、并发。
/// 这些用例是「工具沙箱」的安全基线，换实现（容器等）也应满足同一组断言。
/// </summary>
public sealed class ProcessToolSandboxTests : IDisposable
{
    private readonly string _root;
    private readonly string _outside;
    private readonly ProcessToolSandbox _sandbox;

    public ProcessToolSandboxTests()
    {
        this._root = Path.Combine(Path.GetTempPath(), "sandbox-root-" + Guid.NewGuid().ToString("N")[..8]);
        this._outside = Path.Combine(Path.GetTempPath(), "sandbox-outside-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(this._root);
        Directory.CreateDirectory(this._outside);
        this._sandbox = new ProcessToolSandbox(new ProcessToolSandboxOptions
        {
            RootDirectory = this._root,
            DefaultTimeout = TimeSpan.FromSeconds(5),
            MaxTimeout = TimeSpan.FromSeconds(10),
        });
    }

    public void Dispose()
    {
        TryDelete(this._root);
        TryDelete(this._outside);
    }

    [Fact]
    public async Task WorkingDirectoryEscape_IsRejected()
    {
        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = Shell(),
            Arguments = ["-c", "echo hi"],
            WorkingDirectory = "../",
        });

        Assert.Equal(ToolSandboxFailure.PathEscape, result.FailureKind);
        Assert.False(result.Started);
    }

    [Fact]
    public async Task SymlinkEscape_IsRejected()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(Path.Combine(this._outside, "secret.txt"), "top-secret");
        Directory.CreateSymbolicLink(Path.Combine(this._root, "link"), this._outside);

        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = Shell(),
            Arguments = ["-c", "cat secret.txt"],
            WorkingDirectory = "link",
        });

        Assert.Equal(ToolSandboxFailure.PathEscape, result.FailureKind);
    }

    [Fact]
    public async Task ParentEnvironment_IsNotInherited()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Environment.SetEnvironmentVariable("HARNESS_TEST_SECRET", "leaked-value");
        try
        {
            ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
            {
                Executable = Shell(),
                Arguments = ["-c", "printf '%s' \"${HARNESS_TEST_SECRET:-missing}\""],
                WorkingDirectory = this._root,
            });

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("missing", result.StdOut.Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HARNESS_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task Arguments_AreNotInterpretedByShell()
    {
        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = "/bin/echo",
            Arguments = ["a; echo pwned $(id)"],
            WorkingDirectory = this._root,
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("a; echo pwned $(id)", result.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain("uid=", result.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_KillsProcessAndReturnsTimedOut()
    {
        long started = Environment.TickCount64;
        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = Shell(),
            Arguments = ["-c", "sleep 30"],
            WorkingDirectory = this._root,
            Timeout = TimeSpan.FromMilliseconds(200),
        });

        Assert.True(result.TimedOut);
        Assert.True(Environment.TickCount64 - started < 5000, "超时后必须及时终止子进程");
    }

    [Fact]
    public async Task Output_IsCapped()
    {
        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = Shell(),
            Arguments = ["-c", "for i in $(seq 1 5000); do echo 0123456789; done"],
            WorkingDirectory = this._root,
            MaxOutputChars = 200,
        });

        Assert.True(result.OutputTruncated);
        Assert.True(result.StdOut.Length <= 220, $"输出应被限制在 200 字符附近，实际 {result.StdOut.Length}");
    }

    [Fact]
    public async Task Cancellation_PropagatesAndStopsProcess()
    {
        using var cts = new CancellationTokenSource();
        Task<ToolSandboxResult> running = this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = Shell(),
            Arguments = ["-c", "sleep 30"],
            WorkingDirectory = this._root,
            Timeout = TimeSpan.FromSeconds(30),
        }, cts.Token);

        await Task.Delay(150);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task ConcurrentExecutions_AreIndependent()
    {
        ToolSandboxResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(index => this._sandbox.ExecuteAsync(new ToolSandboxRequest
            {
                Executable = "/bin/echo",
                Arguments = [$"task-{index}"],
                WorkingDirectory = this._root,
            })));

        for (int index = 0; index < results.Length; index++)
        {
            Assert.Equal(0, results[index].ExitCode);
            Assert.Contains($"task-{index}", results[index].StdOut, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MissingWorkingDirectory_IsRejected()
    {
        ToolSandboxResult result = await this._sandbox.ExecuteAsync(new ToolSandboxRequest
        {
            Executable = Shell(),
            Arguments = ["-c", "echo hi"],
            WorkingDirectory = "not-created",
        });

        Assert.Equal(ToolSandboxFailure.PathEscape, result.FailureKind);
    }

    private static string Shell() => OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
