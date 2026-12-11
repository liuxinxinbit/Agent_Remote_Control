using Arc.Protocol;

namespace Server.Data;

public sealed class ConversationReads
{
    private static readonly ConversationPage Pending = new("pending", []);
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly object _gate = new();

    private sealed record Entry(string PcId, string OwnerId, ConversationReadRequest Request, DateTimeOffset UpdatedAt,
        DateTimeOffset ExpiresAt, DateTimeOffset LeaseUntil, ConversationPage? Page = null);

    public ConversationPage Read(string pcId, string ownerId, string sessionId, string? cursor, DateTimeOffset updatedAt,
        out bool enqueued)
    {
        enqueued = false;
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpired(now);
            Entry? entry = _entries.Values.FirstOrDefault(e => e.PcId == pcId && e.OwnerId == ownerId &&
                e.Request.SessionId == sessionId && e.Request.Cursor == cursor);
            if (entry is not null)
            {
                if (entry.Page is null) return Pending;
                if (cursor is not null || entry.UpdatedAt >= updatedAt || now < entry.LeaseUntil)
                    return entry.Page;
                _entries.Remove(entry.Request.RequestId);
            }

            if (_entries.Values.Count(e => e.PcId == pcId && e.Page is null) >= 8)
                return new("busy", []);

            if (_entries.Count >= 192)
            {
                Entry? oldestResult = _entries.Values.Where(e => e.Page is not null).MinBy(e => e.ExpiresAt);
                if (oldestResult is null) return new("busy", []);
                _entries.Remove(oldestResult.Request.RequestId);
            }

            var work = new ConversationReadRequest(Guid.NewGuid(), sessionId, cursor);
            _entries.Add(work.RequestId, new Entry(pcId, ownerId, work, updatedAt, now.AddMinutes(1), now));
            enqueued = true;
            return Pending;
        }
    }

    public ConversationReadRequest? Take(string pcId, string? ownerId)
    {
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpired(now);
            Entry? entry = _entries.Values.FirstOrDefault(e =>
                e.PcId == pcId && e.OwnerId == ownerId && e.Page is null && e.LeaseUntil <= now);
            if (entry is null) return null;
            _entries[entry.Request.RequestId] = entry with { LeaseUntil = now.AddSeconds(30) };
            return entry.Request;
        }
    }

    public bool Complete(string pcId, string? ownerId, Guid id, ConversationPage page)
    {
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpired(now);
            if (!_entries.TryGetValue(id, out Entry? entry) || entry.PcId != pcId || entry.OwnerId != ownerId)
                return false;
            if (entry.Page is null)
                _entries[id] = entry with { Page = page, LeaseUntil = now.AddSeconds(5),
                    ExpiresAt = page.Status == "ready" ? now.AddMinutes(10) : now.AddSeconds(8) };
            return true;
        }
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (Guid id in _entries.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            _entries.Remove(id);
    }
}
