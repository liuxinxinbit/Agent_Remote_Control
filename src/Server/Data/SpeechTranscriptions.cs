using Arc.Protocol;

namespace Server.Data;

/// <summary>
/// Ephemeral in-memory relay for short phone-to-PC speech transcription requests.
/// Audio bytes are never written to disk and are cleared immediately once transcribed or expired.
/// </summary>
public sealed class SpeechTranscriptions
{
    private const int MaxPendingPerPc = 4;
    private const int MaxEntries = 16;

    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly object _gate = new();

    private sealed class Entry
    {
        public required Guid RequestId { get; init; }
        public required string PcId { get; init; }
        public required string OwnerId { get; init; }
        public required string ContentType { get; init; }
        public required string Language { get; init; }
        public byte[]? AudioBytes { get; set; }
        public int SizeBytes { get; init; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset LeaseUntil { get; set; }
        public SpeechTranscribeResult? Result { get; set; }
        public TaskCompletionSource<SpeechTranscribeResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public bool TryEnqueue(
        string pcId,
        string ownerId,
        string contentType,
        string language,
        byte[] audioBytes,
        out Guid requestId,
        out Task<SpeechTranscribeResult> completionTask)
    {
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpiredLocked(now);

            if (_entries.Values.Count(e => e.PcId == pcId && e.Result is null) >= MaxPendingPerPc)
            {
                requestId = Guid.Empty;
                completionTask = Task.FromResult(new SpeechTranscribeResult("busy", Error: "Too many pending speech requests for this PC."));
                return false;
            }

            if (_entries.Count >= MaxEntries)
            {
                Entry? oldestDone = _entries.Values.Where(e => e.Result is not null).MinBy(e => e.ExpiresAt);
                if (oldestDone is null)
                {
                    requestId = Guid.Empty;
                    completionTask = Task.FromResult(new SpeechTranscribeResult("busy", Error: "Speech transcription queue is busy."));
                    return false;
                }
                _entries.Remove(oldestDone.RequestId);
            }

            requestId = Guid.NewGuid();
            var entry = new Entry
            {
                RequestId = requestId,
                PcId = pcId,
                OwnerId = ownerId,
                ContentType = contentType,
                Language = language,
                AudioBytes = audioBytes,
                SizeBytes = audioBytes.Length,
                ExpiresAt = now.AddSeconds(60),
                LeaseUntil = now
            };
            _entries.Add(requestId, entry);
            completionTask = entry.Completion.Task;
            return true;
        }
    }

    public SpeechTranscribeResponse? GetStatus(string pcId, string ownerId, Guid requestId)
    {
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpiredLocked(now);

            if (!_entries.TryGetValue(requestId, out Entry? entry) ||
                entry.PcId != pcId ||
                entry.OwnerId != ownerId)
            {
                return null;
            }

            if (entry.Result is { } result)
            {
                return new SpeechTranscribeResponse(requestId, result.Status, result.Text, result.Error);
            }

            return new SpeechTranscribeResponse(requestId, "pending");
        }
    }

    public SpeechReadRequest? Take(string pcId, string? ownerId)
    {
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpiredLocked(now);

            Entry? entry = _entries.Values.FirstOrDefault(e =>
                e.PcId == pcId &&
                e.OwnerId == ownerId &&
                e.Result is null &&
                e.AudioBytes is not null &&
                e.LeaseUntil <= now);
            if (entry is null) return null;

            entry.LeaseUntil = now.AddSeconds(55);
            return new SpeechReadRequest(entry.RequestId, entry.ContentType, entry.Language, entry.SizeBytes);
        }
    }

    public (byte[] Bytes, string ContentType)? ReadAudio(string pcId, string? ownerId, Guid requestId)
    {
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpiredLocked(now);

            if (!_entries.TryGetValue(requestId, out Entry? entry) ||
                entry.PcId != pcId ||
                entry.OwnerId != ownerId ||
                entry.Result is not null ||
                entry.AudioBytes is null)
            {
                return null;
            }

            return (entry.AudioBytes, entry.ContentType);
        }
    }

    public bool Complete(string pcId, string? ownerId, Guid requestId, SpeechTranscribeResult result)
    {
        TaskCompletionSource<SpeechTranscribeResult>? completion = null;
        lock (_gate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            RemoveExpiredLocked(now);

            if (!_entries.TryGetValue(requestId, out Entry? entry) ||
                entry.PcId != pcId ||
                entry.OwnerId != ownerId)
            {
                return false;
            }

            if (entry.Result is null)
            {
                entry.Result = result;
                entry.AudioBytes = null; // Immediately discard audio bytes from memory.
                entry.ExpiresAt = now.AddSeconds(45);
                completion = entry.Completion;
            }
        }

        completion?.TrySetResult(result);
        return true;
    }

    private void RemoveExpiredLocked(DateTimeOffset now)
    {
        foreach (Entry expired in _entries.Values.Where(e => e.ExpiresAt <= now).ToArray())
        {
            _entries.Remove(expired.RequestId);
            expired.AudioBytes = null;
            expired.Completion.TrySetResult(new SpeechTranscribeResult("failed", Error: "Speech transcription request expired."));
        }
    }
}
