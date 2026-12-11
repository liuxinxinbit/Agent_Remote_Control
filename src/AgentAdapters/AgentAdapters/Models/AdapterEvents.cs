namespace AgentAdapters.Models;

public enum AdapterEventKind
{
    Connected,
    SessionCreated,
    SessionResumed,
    TurnStarted,
    TextDelta,
    ReasoningDelta,
    ToolActivity,
    StatusChanged,
    TurnCompleted,
    ServerRequestReceived,
    ServerRequestResponded,
    StderrLine,
    ProcessExited,
    Timeout,
    ProtocolError
}

public sealed record AdapterEvent(
    long Sequence,
    DateTimeOffset TimestampUtc,
    AgentProviderKind Provider,
    AdapterEventKind Kind,
    string? NativeSessionId = null,
    string? NativeTurnId = null,
    string? NativeItemId = null,
    string? TextDelta = null,
    TurnLifecycleState? State = null,
    string? StatusMessage = null,
    bool IsHistoricalReplay = false,
    string? ServerRequestId = null,
    string? RawMethod = null,
    string? RawPayloadJson = null,
    int? ExitCode = null);
