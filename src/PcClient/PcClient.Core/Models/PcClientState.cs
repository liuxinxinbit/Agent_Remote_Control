using System.Text.Json.Serialization;

namespace PcClient.Core.Models;

public enum CommandExecutionState
{
    Claimed,
    Acknowledged,
    Executing,
    CompletedPendingReport,
    FailedPendingReport,
    Completed,
    Failed,
    PendingConfirmation,
    DesktopQueued
}

public sealed class PcClientState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string? ServerBaseUrl { get; set; }

    public string DisplayName { get; set; } = ResolveDefaultDisplayName();

    public DateTimeOffset? PairedAtUtc { get; set; }

    public string CodexExecutablePath { get; set; } = "codex";

    public string AntigravityExecutablePath { get; set; } = "agy";

    public string? SpeechCliCommand { get; set; }

    public int PollIntervalSeconds { get; set; } = 2;

    public bool RemoteCommandsPaused { get; set; }
    public bool FullDeviceAccess { get; set; }

    public List<AuthorizedWorkspace> Workspaces { get; set; } = [];

    public List<ManagedSessionRecord> Sessions { get; set; } = [];

    public List<CommandLedgerEntry> Commands { get; set; } = [];

    private static string ResolveDefaultDisplayName()
    {
        try
        {
            string name = Environment.MachineName;
            return string.IsNullOrWhiteSpace(name) ? "My-PC" : name.Trim();
        }
        catch
        {
            return "My-PC";
        }
    }
}

public sealed class AuthorizedWorkspace
{
    public string WorkspaceId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string AbsolutePath { get; set; } = string.Empty;

    public string Provider { get; set; } = ProviderNames.Codex;

    public bool AllowRemoteControl { get; set; } = true;

    public bool IsAutoManagedDefault { get; set; }

    [JsonIgnore]
    internal bool UseFullDeviceAccess { get; set; }

    [JsonIgnore]
    internal bool UseAntigravityDesktopStorage { get; set; }

    public DateTimeOffset AddedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public AuthorizedWorkspace Clone() => new()
    {
        WorkspaceId = WorkspaceId,
        DisplayName = DisplayName,
        AbsolutePath = AbsolutePath,
        Provider = Provider,
        AllowRemoteControl = AllowRemoteControl,
        IsAutoManagedDefault = IsAutoManagedDefault,
        UseFullDeviceAccess = UseFullDeviceAccess,
        UseAntigravityDesktopStorage = UseAntigravityDesktopStorage,
        AddedAtUtc = AddedAtUtc
    };
}

public sealed class ManagedSessionRecord
{
    public string SessionId { get; set; } = string.Empty;

    public string WorkspaceId { get; set; } = string.Empty;

    public string Provider { get; set; } = ProviderNames.Codex;

    public string ProviderProfileId { get; set; } = "default-local";

    public string? NativeSessionId { get; set; }
    public string? NativeWorkspacePath { get; set; }

    [JsonIgnore]
    internal bool UseAntigravityDesktopStorage { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Status { get; set; } = SessionStatuses.Idle;

    public string? LastText { get; set; }

    public string? LastError { get; set; }

    public string? LastTurnId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public ManagedSessionRecord Clone() => new()
    {
        SessionId = SessionId,
        WorkspaceId = WorkspaceId,
        Provider = Provider,
        ProviderProfileId = ProviderProfileId,
        NativeSessionId = NativeSessionId,
        NativeWorkspacePath = NativeWorkspacePath,
        UseAntigravityDesktopStorage = UseAntigravityDesktopStorage,
        Title = Title,
        Status = Status,
        LastText = LastText,
        LastError = LastError,
        LastTurnId = LastTurnId,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc
    };
}

public sealed class CommandLedgerEntry
{
    public string CommandId { get; set; } = string.Empty;

    public string PcId { get; set; } = string.Empty;

    public string SessionId { get; set; } = string.Empty;

    public string? Action { get; set; }

    public string? Provider { get; set; }

    public string? WorkspaceId { get; set; }

    public CommandExecutionState State { get; set; } = CommandExecutionState.Claimed;

    public string? ResultStatus { get; set; }

    public string? ResultMessage { get; set; }

    public DateTimeOffset ReceivedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? ReportedAtUtc { get; set; }
    public string? DesktopClientMessageId { get; set; }
    public string? DesktopNativeSessionId { get; set; }

    public CommandLedgerEntry Clone() => new()
    {
        CommandId = CommandId,
        PcId = PcId,
        SessionId = SessionId,
        Action = Action,
        Provider = Provider,
        WorkspaceId = WorkspaceId,
        State = State,
        ResultStatus = ResultStatus,
        ResultMessage = ResultMessage,
        ReceivedAtUtc = ReceivedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
        ReportedAtUtc = ReportedAtUtc,
        DesktopClientMessageId = DesktopClientMessageId,
        DesktopNativeSessionId = DesktopNativeSessionId
    };
}
