using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Hosting;

namespace AgentHarness.Web;

/// <summary>单个共享目录的自检结果：存在/可写/跨实例可见。</summary>
public sealed record SharedStorageCheck(
    string Name,
    string Path,
    bool Exists,
    bool Writable,
    bool? CrossInstanceVisible,
    string? Warning);

/// <summary>启动共享存储自检报告：多实例部署时目录不可写或不可见要显式告警，而不是静默失败。</summary>
public sealed record SharedStorageReport(
    string InstanceId,
    DateTimeOffset At,
    IReadOnlyList<SharedStorageCheck> Checks,
    bool Ok);

/// <summary>
/// 启动时探测文件快照、检查点、spill 与实例日志目录：
/// - 目录可创建、可写、可删除探针文件；
/// - 共享目录中写入实例探针，读取其他实例探针判断跨实例可见性；
/// - 实例日志目录按 instanceId 隔离，避免多实例写同一文件。
/// </summary>
public static class SharedStorageSelfCheck
{
    public static async Task<SharedStorageReport> RunAsync(
        HarnessConfig config,
        string repoRoot,
        IHarnessLogger logger,
        CancellationToken cancellationToken = default)
    {
        string instanceId = InstanceId();
        var checks = new List<SharedStorageCheck>();
        string probeRoot = Path.Combine(repoRoot, ".harness", "storage-probe");
        bool crossVisible = false;

        checks.Add(await ProbeAsync(
            "checkpoints",
            Resolve(repoRoot, config.Sessions.CheckpointDirectory),
            probeRoot,
            instanceId,
            cancellationToken).ConfigureAwait(false));
        checks.Add(await ProbeAsync(
            "spill",
            Resolve(config.Tools.WorkspaceRoot, config.Tools.ResultSpill.Directory),
            probeRoot,
            instanceId,
            cancellationToken).ConfigureAwait(false));
        checks.Add(await ProbeAsync(
            "instance-logs",
            Path.Combine(repoRoot, ".harness", "logs", instanceId),
            probeRoot,
            instanceId,
            cancellationToken).ConfigureAwait(false));

        // 跨实例可见性：读取近 24h 其他实例的探针文件。
        try
        {
            if (Directory.Exists(probeRoot))
            {
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                crossVisible = Directory.EnumerateFiles(probeRoot, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Any(name => !string.IsNullOrWhiteSpace(name) &&
                                 !string.Equals(name, instanceId, StringComparison.OrdinalIgnoreCase) &&
                                 File.GetLastWriteTimeUtc(Path.Combine(probeRoot, name + ".json")) >= cutoff);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            crossVisible = false;
        }

        checks = checks
            .Select(check => check with
            {
                CrossInstanceVisible = check.Name == "instance-logs" ? null : crossVisible,
            })
            .ToList();

        bool ok = checks.All(check => check.Writable);
        var report = new SharedStorageReport(instanceId, DateTimeOffset.UtcNow, checks, ok);
        foreach (SharedStorageCheck check in checks)
        {
            if (!check.Writable)
            {
                logger.Warn("storage", $"共享目录自检失败：{check.Name} {check.Path} 不可写（{check.Warning}）。");
            }
            else if (check.CrossInstanceVisible == false)
            {
                logger.Warn(
                    "storage",
                    $"共享目录 {check.Name} 未观察到其他实例探针：多机部署请确认目录共享（{check.Path}）。");
            }
        }

        if (!ok)
        {
            logger.Warn("storage", "存在不可写的共享目录：文件快照/检查点/spill 可能退化为实例内局部可见。");
        }

        return report;
    }

    private static async Task<SharedStorageCheck> ProbeAsync(
        string name,
        string directory,
        string probeRoot,
        string instanceId,
        CancellationToken cancellationToken)
    {
        bool exists = false;
        bool writable = false;
        string? warning = null;
        try
        {
            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(probeRoot);
            exists = Directory.Exists(directory);
            string probe = Path.Combine(directory, $".probe-{instanceId}-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, DateTimeOffset.UtcNow.ToString("O"), cancellationToken)
                .ConfigureAwait(false);
            File.Delete(probe);
            writable = true;

            await File.WriteAllTextAsync(
                Path.Combine(probeRoot, instanceId + ".json"),
                JsonSerializer.Serialize(new
                {
                    instance = instanceId,
                    at = DateTimeOffset.UtcNow,
                    directory,
                }),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            warning = ex.Message;
        }

        return new SharedStorageCheck(name, directory, exists, writable, null, warning);
    }

    public static string InstanceId()
        => Environment.GetEnvironmentVariable("HARNESS_INSTANCE_ID") is { Length: > 0 } configured
            ? configured
            : $"{Environment.MachineName}-{Environment.ProcessId}";

    private static string Resolve(string root, string configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return root;
        }

        return Path.IsPathRooted(configured)
            ? Path.GetFullPath(configured)
            : Path.GetFullPath(Path.Combine(root, configured));
    }
}
