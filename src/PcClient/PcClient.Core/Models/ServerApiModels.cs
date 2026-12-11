using AgentAdapters.Models;

namespace PcClient.Core.Models;

public static class ProviderNames
{
    public const string Codex = "codex";
    public const string Antigravity = "antigravity";

    public static bool IsValid(string? provider) =>
        string.Equals(provider?.Trim(), Codex, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(provider?.Trim(), Antigravity, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        string trimmed = provider.Trim();
        if (trimmed.Equals(Codex, StringComparison.OrdinalIgnoreCase))
        {
            return Codex;
        }

        if (trimmed.Equals(Antigravity, StringComparison.OrdinalIgnoreCase))
        {
            return Antigravity;
        }

        throw new ArgumentException($"Unsupported provider '{provider}'. Expected '{Codex}' or '{Antigravity}'.", nameof(provider));
    }

    public static AgentProviderKind ToProviderKind(string provider) =>
        Normalize(provider) == Codex ? AgentProviderKind.Codex : AgentProviderKind.Antigravity;

    public static string FromProviderKind(AgentProviderKind kind) =>
        kind == AgentProviderKind.Codex ? Codex : Antigravity;
}

public static class CommandActions
{
    public const string Start = "start";
    public const string Continue = "continue";

    public static string? NormalizeOrNull(string? action)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return null;
        }

        string trimmed = action.Trim();
        if (trimmed.Equals(Start, StringComparison.OrdinalIgnoreCase))
        {
            return Start;
        }

        if (trimmed.Equals(Continue, StringComparison.OrdinalIgnoreCase))
        {
            return Continue;
        }

        return trimmed.ToLowerInvariant();
    }
}

public static class SessionStatuses
{
    public const string Idle = "idle";
    public const string Running = "running";
    public const string Waiting = "waiting";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string PendingConfirmation = "pending_confirmation";
}

public sealed record HealthResponse(string Status);

public sealed record ErrorResponse(string Error, string Message);

public sealed record PairPcRequest(
    string InviteCode,
    string PcId,
    string DisplayName);

public sealed record PairPcResponse(
    string PcId,
    string DisplayName,
    string Token,
    DateTimeOffset PairedAtUtc);

public sealed record SnapshotWorkspaceDto(
    string WorkspaceId,
    string DisplayName,
    string Provider);

public sealed record SnapshotSessionDto(
    string SessionId,
    string WorkspaceId,
    string Provider,
    string Title,
    string Status,
    string? LastText,
    DateTimeOffset UpdatedAtUtc);

public sealed record PutPcSnapshotRequest(
    IReadOnlyList<SnapshotWorkspaceDto> Workspaces,
    IReadOnlyList<SnapshotSessionDto> Sessions);

public sealed record PcCommandDto(
    string CommandId,
    string PcId,
    string SessionId,
    string Text,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? AcknowledgedAtUtc = null,
    string? AckMessage = null,
    string? Action = null,
    string? Provider = null,
    string? WorkspaceId = null);

public sealed record ListPcCommandsResponse(IReadOnlyList<PcCommandDto> Commands);

public sealed record AckCommandRequest(string? Message = null);

public sealed record CommandResultRequest(
    string Status,
    string? Message = null);
