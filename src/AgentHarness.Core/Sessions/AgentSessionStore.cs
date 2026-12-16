using System.Text.Json;
using AgentHarness.Abstractions.Agent;
using AgentHarness.Abstractions.Chat;

namespace AgentHarness.Core.Sessions;

public sealed record SessionSummary(string SessionId, DateTimeOffset UpdatedAt, int MessageCount, long TokenEstimate)
{
    /// <summary>会话标题（取首条用户消息），用于 Web 侧栏展示。</summary>
    public string? Title { get; init; }

    /// <summary>会话所属用户；null 表示历史共享会话（升级前创建）。</summary>
    public string? OwnerUserId { get; init; }
}

internal static class SessionTitle
{
    public static string Derive(AgentSession session)
    {
        string? custom = session.StateBag.GetValue<string>("web_title");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return custom.Trim();
        }

        ChatMessage? first = session.ChatHistory.FirstOrDefault(m =>
            m.Role == ChatRole.User && !string.IsNullOrWhiteSpace(m.Text));
        if (first is null)
        {
            return "新会话";
        }

        string text = first.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 36 ? text : text[..36] + "…";
    }
}

/// <summary>会话存储：把会话（历史 + 提供器状态）持久化，实现跨进程恢复。</summary>
public interface IAgentSessionStore
{
    Task SaveAsync(AgentSession session, CancellationToken cancellationToken = default);

    Task<AgentSession?> LoadAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default);
}

/// <summary>基于文件的会话存储（每个会话一个 JSON 文件）。</summary>
public sealed class FileAgentSessionStore : IAgentSessionStore
{
    private readonly string _directory;

    public FileAgentSessionStore(string directory)
    {
        this._directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this._directory);
    }

    public string DirectoryPath => this._directory;

    public async Task SaveAsync(AgentSession session, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(this._directory);
        JsonElement json = AgentSessionSerializer.Serialize(session);
        string path = this.GetPath(session.SessionId);
        string temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(json, AgentJson.Indented), cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    public async Task<AgentSession?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        string path = this.GetPath(sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        string content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        using JsonDocument document = JsonDocument.Parse(content);
        return AgentSessionSerializer.Deserialize(document.RootElement);
    }

    public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        var summaries = new List<SessionSummary>();
        if (!Directory.Exists(this._directory))
        {
            return Task.FromResult<IReadOnlyList<SessionSummary>>(summaries);
        }

        foreach (string file in Directory.EnumerateFiles(this._directory, "*.json"))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                AgentSession session = AgentSessionSerializer.Deserialize(document.RootElement);
                summaries.Add(new SessionSummary(
                    session.SessionId,
                    session.UpdatedAt,
                    session.ChatHistory.Count,
                    session.EstimateTokenCount())
                {
                    Title = SessionTitle.Derive(session),
                    OwnerUserId = session.StateBag.GetValue<string>("web_owner"),
                });
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // 跳过损坏的会话文件。
            }
        }

        return Task.FromResult<IReadOnlyList<SessionSummary>>(
            summaries.OrderByDescending(s => s.UpdatedAt).ToList());
    }

    public Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        string path = this.GetPath(sessionId);
        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        File.Delete(path);
        return Task.FromResult(true);
    }

    private string GetPath(string sessionId)
    {
        string safe = string.Join('_', sessionId.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        return Path.Combine(this._directory, safe + ".json");
    }
}

/// <summary>内存会话存储（测试 / 临时会话）。</summary>
public sealed class InMemoryAgentSessionStore : IAgentSessionStore
{
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);

    public Task SaveAsync(AgentSession session, CancellationToken cancellationToken = default)
    {
        lock (this._sessions)
        {
            this._sessions[session.SessionId] = Clone(session);
        }

        return Task.CompletedTask;
    }

    public Task<AgentSession?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        lock (this._sessions)
        {
            return Task.FromResult(this._sessions.TryGetValue(sessionId, out AgentSession? session) ? Clone(session) : null);
        }
    }

    public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (this._sessions)
        {
            IReadOnlyList<SessionSummary> result = this._sessions.Values
                .Select(s => new SessionSummary(s.SessionId, s.UpdatedAt, s.ChatHistory.Count, s.EstimateTokenCount())
                {
                    Title = SessionTitle.Derive(s),
                    OwnerUserId = s.StateBag.GetValue<string>("web_owner"),
                })
                .OrderByDescending(s => s.UpdatedAt)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        lock (this._sessions)
        {
            return Task.FromResult(this._sessions.Remove(sessionId));
        }
    }

    private static AgentSession Clone(AgentSession session)
        => AgentSessionSerializer.Deserialize(AgentSessionSerializer.Serialize(session));
}
