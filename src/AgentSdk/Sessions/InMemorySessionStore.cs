using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentSdk.Contracts;

namespace AgentSdk.Sessions;

public sealed class InMemorySessionStore : ISessionStore
{
    private readonly SessionStoreOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<SessionKey, Entry> _entries = new();

    public InMemorySessionStore(SessionStoreOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new SessionStoreOptions();
        _options.Validate();
        _time = timeProvider ?? TimeProvider.System;
    }

    public Task<SessionSnapshot> LoadAsync(
        SessionKey key,
        int maxMessages,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        while (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Gate)
            {
                if (entry.Removed)
                {
                    continue;
                }
                if (IsExpired(entry))
                {
                    Remove(key, entry);
                    return Task.FromResult(Empty());
                }

                var start = entry.Messages.Count;
                var bytes = 0;
                while (start > 0 && entry.Messages.Count - start < maxMessages)
                {
                    var size = Encoding.UTF8.GetByteCount(entry.Messages[start - 1].GetRawText());
                    if (bytes + size > maxBytes)
                    {
                        break;
                    }
                    bytes += size;
                    start--;
                }
                return Task.FromResult(new SessionSnapshot
                {
                    Version = entry.Version,
                    Messages = entry.Messages.GetRange(start, entry.Messages.Count - start),
                });
            }
        }
        return Task.FromResult(Empty());
    }

    public Task<SessionAppendResult> AppendAsync(
        SessionAppendRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Sweep();
        while (true)
        {
            var entry = _entries.GetOrAdd(request.Key, _ => new Entry());
            lock (entry.Gate)
            {
                if (entry.Removed)
                {
                    continue;
                }
                if (IsExpired(entry))
                {
                    entry.Version = 0;
                    entry.Messages.Clear();
                    entry.Committed.Clear();
                    entry.CommittedOrder.Clear();
                }
                if (entry.Committed.TryGetValue(request.IdempotencyKey, out var committedVersion))
                {
                    return Task.FromResult(new SessionAppendResult { NewVersion = committedVersion, Deduplicated = true });
                }
                if (entry.Version != request.ExpectedVersion)
                {
                    throw new SessionConflictException(request.ExpectedVersion, entry.Version);
                }

                entry.Messages.AddRange(request.Messages.Select(m => m.Clone()));
                if (entry.Messages.Count > _options.MaxStoredMessages)
                {
                    entry.Messages.RemoveRange(0, entry.Messages.Count - _options.MaxStoredMessages);
                }
                entry.Version++;
                entry.Committed[request.IdempotencyKey] = entry.Version;
                entry.CommittedOrder.Enqueue(request.IdempotencyKey);
                if (entry.CommittedOrder.Count > _options.MaxStoredMessages)
                {
                    entry.Committed.Remove(entry.CommittedOrder.Dequeue());
                }
                entry.ExpiresAt = _time.GetUtcNow() + (request.Ttl ?? _options.DefaultTtl);
                return Task.FromResult(new SessionAppendResult { NewVersion = entry.Version, Deduplicated = false });
            }
        }
    }

    private void Sweep()
    {
        foreach (var (key, entry) in _entries)
        {
            lock (entry.Gate)
            {
                if (!entry.Removed && IsExpired(entry))
                {
                    Remove(key, entry);
                }
            }
        }
    }

    private void Remove(SessionKey key, Entry entry)
    {
        entry.Removed = true;
        _entries.TryRemove(new KeyValuePair<SessionKey, Entry>(key, entry));
    }

    private bool IsExpired(Entry entry) => entry.Version > 0 && _time.GetUtcNow() >= entry.ExpiresAt;

    private static SessionSnapshot Empty() => new() { Version = 0 };

    private sealed class Entry
    {
        public object Gate { get; } = new();

        public bool Removed { get; set; }

        public long Version { get; set; }

        public List<JsonElement> Messages { get; } = [];

        public Dictionary<Guid, long> Committed { get; } = [];

        public Queue<Guid> CommittedOrder { get; } = new();

        public DateTimeOffset ExpiresAt { get; set; }
    }
}
