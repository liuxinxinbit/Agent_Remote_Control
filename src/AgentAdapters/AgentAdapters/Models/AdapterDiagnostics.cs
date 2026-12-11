namespace AgentAdapters.Models;

public enum AdapterAvailabilityStatus
{
    Available,
    ExecutableNotFound,
    WorkspaceInvalid,
    HandshakeFailed,
    ProcessExitedEarly,
    TimedOut,
    Unavailable
}

public enum EvidenceStatus
{
    Verified,
    Unverified,
    Unsupported,
    Blocked
}

public sealed record NativeSessionEvidence(
    AgentProviderKind Provider,
    EvidenceStatus ManagedSessionStatus,
    EvidenceStatus NativeHistoryStatus,
    EvidenceStatus NativeLiveStatusStatus,
    EvidenceStatus NativeControlStatus,
    string Summary,
    IReadOnlyList<string> EvidenceNotes,
    DateTimeOffset CapturedAtUtc);

public sealed record ProcessDiagnosticSnapshot(
    int? ProcessId,
    string ConfiguredExecutable,
    string? ResolvedExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkspacePath,
    bool IsRunning,
    int? ExitCode,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? ExitedAtUtc,
    IReadOnlyList<string> RecentStderrLines);

public sealed record AdapterProbeResult(
    AgentProviderKind Provider,
    AdapterAvailabilityStatus Availability,
    string Summary,
    string? RemediationHint,
    AdapterCapabilities? Capabilities,
    ProcessDiagnosticSnapshot Process,
    NativeSessionEvidence NativeEvidence,
    string? ErrorDetail,
    DateTimeOffset ProbedAtUtc);

public class AdapterException : Exception
{
    public AdapterException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class AdapterUnavailableException : AdapterException
{
    public AdapterAvailabilityStatus Availability { get; }
    public IReadOnlyList<string> RecentStderrLines { get; }

    public AdapterUnavailableException(
        AdapterAvailabilityStatus availability,
        string message,
        IReadOnlyList<string>? recentStderrLines = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Availability = availability;
        RecentStderrLines = recentStderrLines ?? Array.Empty<string>();
    }
}

public sealed class AdapterProcessExitedException : AdapterException
{
    public int? ExitCode { get; }
    public IReadOnlyList<string> RecentStderrLines { get; }

    public AdapterProcessExitedException(
        string message,
        int? exitCode,
        IReadOnlyList<string>? recentStderrLines = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ExitCode = exitCode;
        RecentStderrLines = recentStderrLines ?? Array.Empty<string>();
    }
}

public sealed class AdapterTimeoutException : AdapterException
{
    public TimeSpan Timeout { get; }
    public IReadOnlyList<string> RecentStderrLines { get; }

    public AdapterTimeoutException(
        string message,
        TimeSpan timeout,
        IReadOnlyList<string>? recentStderrLines = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Timeout = timeout;
        RecentStderrLines = recentStderrLines ?? Array.Empty<string>();
    }
}

public sealed class AdapterProtocolException : AdapterException
{
    public int? ErrorCode { get; }
    public string? RawPayloadJson { get; }

    public AdapterProtocolException(
        string message,
        int? errorCode = null,
        string? rawPayloadJson = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        RawPayloadJson = rawPayloadJson;
    }
}
