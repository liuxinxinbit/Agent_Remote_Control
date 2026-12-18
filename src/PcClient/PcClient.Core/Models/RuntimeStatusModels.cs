using AgentAdapters.Models;

namespace PcClient.Core.Models;

public enum PcConnectionState
{
    Unpaired,
    Idle,
    Connecting,
    Connected,
    Reconnecting,
    Paused,
    Error
}

public sealed record RuntimeLogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Category,
    string Message);

public sealed record PcRuntimeSnapshot(
    Guid DeviceId,
    string ShortDeviceId,
    string StateDirectory,
    string DisplayName,
    string? ServerBaseUrl,
    bool IsPaired,
    DateTimeOffset? PairedAtUtc,
    string CredentialStorageMode,
    string CodexExecutablePath,
    string AntigravityExecutablePath,
    int PollIntervalSeconds,
    PcConnectionState ConnectionState,
    string ConnectionMessage,
    bool BackgroundLoopRunning,
    bool RemoteCommandsPaused,
    bool FullDeviceAccess,
    DateTimeOffset? LastSnapshotSyncUtc,
    DateTimeOffset? LastCommandPollUtc,
    DateTimeOffset? LastSuccessfulSyncUtc,
    int PendingConfirmationCount,
    int RunningSessionCount,
    IReadOnlyList<AuthorizedWorkspace> Workspaces,
    IReadOnlyList<ManagedSessionRecord> Sessions,
    IReadOnlyList<ManagedSessionRecord> VisibleConversations,
    IReadOnlyList<CommandLedgerEntry> PendingConfirmationCommands,
    IReadOnlyList<CommandLedgerEntry> RecentCommands,
    IReadOnlyList<RuntimeLogEntry> RecentLogs,
    ToolDiscoverySnapshot ToolDiscovery,
    string? SpeechCliCommand = null);

public sealed record PairingResult(
    bool Succeeded,
    string Message,
    Guid PcId,
    string? DisplayName = null,
    DateTimeOffset? PairedAtUtc = null);

public sealed record AdapterProbeSummary(
    DateTimeOffset ProbedAtUtc,
    string WorkspacePath,
    IReadOnlyList<AdapterProbeResult> Results,
    string Summary);
