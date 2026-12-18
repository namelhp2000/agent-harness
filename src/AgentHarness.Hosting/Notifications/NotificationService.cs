using System.Text.Json;
using AgentHarness.Core.Diagnostics;
using AgentHarness.Data;

namespace AgentHarness.Hosting.Notifications;

/// <summary>
/// 系统告警服务：把真实运行时事件写成站内告警，并按 DedupKey 合并。
/// 数据库不可用时先落到 .harness/pending-notifications.json，下次成功启动后再补写，
/// 保证“数据库 ready 失败”这类告警不会因写库失败而丢失。
/// </summary>
public sealed class NotificationService
{
    private static readonly object FileGate = new();
    private readonly HarnessDatabase? _database;
    private readonly string _stateDirectory;
    private readonly IHarnessLogger _logger;

    public NotificationService(HarnessDatabase? database, string repoRoot, IHarnessLogger logger)
    {
        this._database = database;
        this._stateDirectory = Path.Combine(repoRoot, ".harness");
        this._logger = logger;
    }

    /// <summary>数据库未启用时告警只写日志，不影响其余功能。</summary>
    public bool Enabled => this._database is not null;

    /// <summary>写入或合并一条告警；失败时进入待补写队列。</summary>
    public async Task RaiseAlertAsync(AlertDraft draft, CancellationToken cancellationToken = default)
    {
        if (this._database is null)
        {
            this._logger.Warn("notify", $"数据库未启用，告警仅记录日志：{draft.Title}");
            return;
        }

        try
        {
            var repository = new NotificationRepository(this._database);
            await repository.RaiseAlertAsync(draft).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this._logger.Warn("notify", $"告警写入失败，已暂存待补写：{ex.Message}");
            this.EnqueuePending(draft);
        }
    }

    /// <summary>启动成功时补写上次失败期间产生的告警，以及上次启动失败留下的诊断告警。</summary>
    public async Task FlushPendingAsync(CancellationToken cancellationToken = default)
    {
        foreach (AlertDraft draft in this.ReadPending())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var repository = new NotificationRepository(this._database!);
                await repository.RaiseAlertAsync(draft).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this._logger.Warn("notify", $"补写告警失败，保留待下次重试：{ex.Message}");
                return;
            }
        }

        this.ClearPending();

        StartupFailure? failure = this.ReadStartupFailure();
        if (failure is not null)
        {
            try
            {
                var repository = new NotificationRepository(this._database!);
                await repository.RaiseAlertAsync(new AlertDraft(
                    failure.Source,
                    "error",
                    failure.Title,
                    failure.Detail,
                    "/system/maintenance",
                    $"startup-failure:{failure.Source}")).ConfigureAwait(false);
                this.ClearStartupFailure();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this._logger.Warn("notify", $"启动失败告警补写失败，保留待下次重试：{ex.Message}");
            }
        }
    }

    /// <summary>
    /// 启动失败无法访问数据库时调用：把真实失败原因写到固定文件，下次成功启动后转成告警。
    /// 不伪造内容，Detail 就是本次异常信息。
    /// </summary>
    public static void RecordStartupFailure(string repoRoot, string source, string title, string detail)
    {
        try
        {
            string directory = Path.Combine(repoRoot, ".harness");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "startup-failure.json");
            var payload = new StartupFailure(source, title, detail, DateTime.UtcNow);
            lock (FileGate)
            {
                File.WriteAllText(path, JsonSerializer.Serialize(payload));
            }
        }
        catch
        {
            // 启动失败路径不能再抛异常，控制台已有原始错误输出。
        }
    }

    private void EnqueuePending(AlertDraft draft)
    {
        try
        {
            lock (FileGate)
            {
                Directory.CreateDirectory(this._stateDirectory);
                string path = Path.Combine(this._stateDirectory, "pending-notifications.json");
                List<AlertDraft> items = File.Exists(path)
                    ? JsonSerializer.Deserialize<List<AlertDraft>>(File.ReadAllText(path)) ?? []
                    : [];
                items.Add(draft);
                File.WriteAllText(path, JsonSerializer.Serialize(items));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            this._logger.Warn("notify", $"待补写告警暂存失败：{ex.Message}");
        }
    }

    private List<AlertDraft> ReadPending()
    {
        string path = Path.Combine(this._stateDirectory, "pending-notifications.json");
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<AlertDraft>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            this._logger.Warn("notify", $"待补写告警文件无法解析，已忽略：{ex.Message}");
            return [];
        }
    }

    private void ClearPending()
    {
        try
        {
            string path = Path.Combine(this._stateDirectory, "pending-notifications.json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响主流程，下次会按 DedupKey 合并。
        }
    }

    private StartupFailure? ReadStartupFailure()
    {
        string path = Path.Combine(this._stateDirectory, "startup-failure.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StartupFailure>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            this._logger.Warn("notify", $"启动失败标记无法解析：{ex.Message}");
            return null;
        }
    }

    private void ClearStartupFailure()
    {
        try
        {
            string path = Path.Combine(this._stateDirectory, "startup-failure.json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 同上，忽略清理失败。
        }
    }

    private sealed record StartupFailure(string Source, string Title, string Detail, DateTime At);
}
