namespace AgentAdapters.Models;

public enum AgentProviderKind
{
    Codex,
    Antigravity
}

public enum TurnLifecycleState
{
    Unknown,
    Idle,
    Running,
    WaitingForInput,
    WaitingForApproval,
    Completed,
    Interrupted,
    Failed,
    Cancelled
}

public sealed record SessionLocator(
    AgentProviderKind Provider,
    string ProviderProfileId,
    string NativeSessionId,
    string WorkspacePath);

public sealed record AdapterCapabilities(
    bool CanCreateSession,
    bool CanSendPrompt,
    bool CanStreamEvents,
    bool CanResumeSession,
    bool CanReadHistory,
    bool CanListSessions,
    bool CanInterruptTurn,
    bool CanSteerActiveTurn,
    bool SupportsServerRequests,
    string? ProtocolVersion = null,
    string? ServerName = null,
    string? ServerVersion = null,
    string? RawCapabilitiesJson = null);

public sealed record TurnHistoryEntry(
    string NativeTurnId,
    TurnLifecycleState State,
    string? UserText = null,
    string? AssistantSummary = null,
    DateTimeOffset? CompletedAtUtc = null,
    string? ErrorMessage = null);

public sealed record ActiveTurnSnapshot(
    string NativeTurnId,
    TurnLifecycleState State,
    DateTimeOffset? StartedAtUtc = null,
    bool IsAttachedToLiveStream = false,
    bool ReconciledAfterReconnect = false);

public sealed record SessionStateSnapshot(
    SessionLocator Locator,
    IReadOnlyList<TurnHistoryEntry> HistoryTurns,
    ActiveTurnSnapshot? ActiveTurn,
    DateTimeOffset CapturedAtUtc,
    bool IsReconciled);

public sealed record TurnSubmissionOptions(
    bool SteerIfActive = false,
    string? ExpectedActiveTurnId = null);

public sealed record TurnSubmissionResult(
    SessionLocator Locator,
    string NativeTurnId,
    TurnLifecycleState State,
    string FinalText,
    string? StopReason = null,
    string? ErrorMessage = null,
    DateTimeOffset? CompletedAtUtc = null,
    bool UsedSteer = false);
