using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgentSdk.Contracts;

namespace AgentSdk.Sessions;

public sealed class InMemorySessionStore(SessionStoreOptions? options = null, TimeProvider? timeProvider = null) : ISessionStore
{
    private readonly SessionStoreOptions _options = options ?? new SessionStoreOptions();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<SessionKey, Entry> _entries = new();

    public Task<SessionSnapshot> LoadAsync(
        SessionKey key,
        int maxMessages,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_entries.TryGetValue(key, out var entry))
        {
            return Task.FromResult(Empty());
        }

        lock (entry.Gate)
        {
            if (IsExpired(entry))
            {
                _entries.TryRemove(key, out _);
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

    public Task<SessionAppendResult> AppendAsync(
        SessionAppendRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var entry = _entries.GetOrAdd(request.Key, _ => new Entry());
        lock (entry.Gate)
        {
            if (IsExpired(entry))
            {
                entry.Version = 0;
                entry.Messages.Clear();
                entry.Committed.Clear();
            }
            if (entry.Committed.Contains(request.IdempotencyKey))
            {
                return Task.FromResult(new SessionAppendResult { NewVersion = entry.Version, Deduplicated = true });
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
            entry.Committed.Add(request.IdempotencyKey);
            entry.Version++;
            entry.ExpiresAt = _time.GetUtcNow() + (request.Ttl ?? _options.DefaultTtl);
            return Task.FromResult(new SessionAppendResult { NewVersion = entry.Version, Deduplicated = false });
        }
    }

    private bool IsExpired(Entry entry) => entry.Version > 0 && _time.GetUtcNow() >= entry.ExpiresAt;

    private static SessionSnapshot Empty() => new() { Version = 0 };

    private sealed class Entry
    {
        public object Gate { get; } = new();

        public long Version { get; set; }

        public List<JsonElement> Messages { get; } = [];

        public HashSet<Guid> Committed { get; } = [];

        public DateTimeOffset ExpiresAt { get; set; }
    }
}
