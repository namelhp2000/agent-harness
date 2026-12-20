using System.Collections.Concurrent;
using System.Threading.Channels;

namespace AgentHarness.Web;

/// <summary>一条团队 SSE 消息；持久化事件带 Seq，实时 delta 不带。</summary>
public sealed record TeamSseMessage(string Event, object Data, long? Seq = null);

/// <summary>
/// 团队运行实时事件总线（进程内）。里程碑事件同时落库，跨实例可回放；
/// 逐 token delta 只在本实例内存中流转，避免高频写库。
/// </summary>
public sealed class TeamRunHub
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Channel<TeamSseMessage>>> _subscribers =
        new(StringComparer.Ordinal);

    public (Guid Id, ChannelReader<TeamSseMessage> Reader) Subscribe(string runId)
    {
        Channel<TeamSseMessage> channel = Channel.CreateBounded<TeamSseMessage>(
            new BoundedChannelOptions(4096)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
        Guid id = Guid.NewGuid();
        this._subscribers.GetOrAdd(runId, _ => new ConcurrentDictionary<Guid, Channel<TeamSseMessage>>())[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(string runId, Guid id)
    {
        if (this._subscribers.TryGetValue(runId, out ConcurrentDictionary<Guid, Channel<TeamSseMessage>>? channels) &&
            channels.TryRemove(id, out Channel<TeamSseMessage>? channel))
        {
            channel.Writer.TryComplete();
            // 最后一个订阅者离开后回收 runId 槽位，否则每个跑过的运行都会在进程里残留一个空字典。
            // 若期间恰好有新订阅写入同一个字典，SSE 仍会按 700ms 轮询补库，不会永久丢事件。
            if (channels.IsEmpty)
            {
                this._subscribers.TryRemove(
                    new KeyValuePair<string, ConcurrentDictionary<Guid, Channel<TeamSseMessage>>>(runId, channels));
            }
        }
    }

    public void Publish(string runId, string type, object data, long? seq = null)
    {
        if (!this._subscribers.TryGetValue(runId, out ConcurrentDictionary<Guid, Channel<TeamSseMessage>>? channels))
        {
            return;
        }

        var message = new TeamSseMessage(type, data, seq);
        foreach (Channel<TeamSseMessage> channel in channels.Values)
        {
            channel.Writer.TryWrite(message);
        }
    }
}
