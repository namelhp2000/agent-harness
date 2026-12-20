using System.Collections.Concurrent;

namespace AgentHarness.Core.Concurrency;

/// <summary>
/// 按 key 串行化的异步闸门，支持在运行结束时回收 key 对应的信号量。
/// 常用于“同一运行的持久化事件必须有序、不同运行互不阻塞”的场景：
/// 直接 <see cref="ConcurrentDictionary{TKey,TValue}"/> 持有 SemaphoreSlim 会随运行数无界增长，
/// 这里通过引用计数 + Retire 在无人使用时把条目移除，且新的 Acquire 不会拿到已退休的旧闸门。
/// </summary>
public sealed class KeyedSemaphoreGate
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>当前保留的 key 数量（测试与泄漏观测用）。</summary>
    public int Count => this._entries.Count;

    /// <summary>当前保留的 key 快照（用于后台巡检回收）。</summary>
    public IReadOnlyList<string> SnapshotKeys() => this._entries.Keys.ToList();

    /// <summary>取得该 key 的独占租约；释放租约后其他等待者继续。</summary>
    public async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        while (true)
        {
            Entry entry = _entries.GetOrAdd(key, static _ => new Entry());
            Interlocked.Increment(ref entry.References);
            if (Volatile.Read(ref entry.Retired) != 0)
            {
                this.ReleaseReference(key, entry);
                continue;
            }

            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                this.ReleaseReference(key, entry);
                throw;
            }

            // 等待期间可能被退休：不把旧闸门的租约交出去，重试以拿到新闸门。
            if (Volatile.Read(ref entry.Retired) != 0)
            {
                entry.Semaphore.Release();
                this.ReleaseReference(key, entry);
                continue;
            }

            return new Lease(this, key, entry);
        }
    }

    /// <summary>
    /// 标记 key 已结束：后续 Acquire 使用新闸门，旧条目在所有租约释放后被移除。
    /// 只应在“不会再有必须与旧事件保序的写入”时调用（如运行终态落库之后）。
    /// </summary>
    public void Retire(string key)
    {
        if (!_entries.TryRemove(key, out Entry? entry))
        {
            return;
        }

        Interlocked.Exchange(ref entry.Retired, 1);
    }

    private void ReleaseReference(string key, Entry entry)
    {
        if (Interlocked.Decrement(ref entry.References) == 0 && Volatile.Read(ref entry.Retired) != 0)
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        }
    }

    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int References;
        public int Retired;
    }

    private sealed class Lease : IDisposable
    {
        private KeyedSemaphoreGate? _owner;
        private readonly string _key;
        private readonly Entry _entry;

        public Lease(KeyedSemaphoreGate owner, string key, Entry entry)
        {
            this._owner = owner;
            this._key = key;
            this._entry = entry;
        }

        public void Dispose()
        {
            KeyedSemaphoreGate? owner = Interlocked.Exchange(ref this._owner, null);
            if (owner is null)
            {
                return;
            }

            this._entry.Semaphore.Release();
            owner.ReleaseReference(this._key, this._entry);
        }
    }
}
