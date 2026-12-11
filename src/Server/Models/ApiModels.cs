namespace Server.Models;

public enum DeviceRole
{
    Phone,
    Pc
}

public sealed record AuthenticatedDevice(
    string DeviceId,
    DeviceRole Role,
    string? PcId,
    string DisplayName,
    string? UserId = null,
    string? Username = null);

public sealed record ErrorResponse(string Error, string Message);

public sealed record HealthResponse(string Status);

public sealed record RegisterRequest(
    string? Username,
    string? Password,
    string? DeviceName = null);

public sealed record LoginRequest(
    string? Username,
    string? Password,
    string? DeviceName = null);

public sealed record AuthResponse(
    string UserId,
    string Username,
    string DeviceId,
    string Token);

public sealed record AuthMeResponse(
    string UserId,
    string Username,
    string DeviceId);

public sealed record AdoptLegacyRequest(string? LegacyToken);

public sealed record RenamePcRequest(string? DisplayName);

public sealed record ClaimRequest(string? ClaimCode, string? DeviceName = null);

public sealed record ClaimResponse(
    string DeviceId,
    string Token,
    DateTimeOffset ClaimedAtUtc);

public sealed record CreateInviteRequest(int? TtlMinutes = null);

public sealed record CreateInviteResponse(
    string InviteId,
    string InviteCode,
    DateTimeOffset ExpiresAtUtc);

public sealed record PairPcRequest(
    string? InviteCode,
    string? PcId,
    string? DisplayName);

public sealed record PairPcResponse(
    string PcId,
    string DisplayName,
    string Token,
    DateTimeOffset PairedAtUtc);

public sealed record PcSummary(
    string PcId,
    string DisplayName,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset? LastSeenAtUtc = null);

public sealed record ListPcsResponse(IReadOnlyList<PcSummary> Pcs);

public sealed record ListPcSnapshotsResponse(IReadOnlyList<PcSummary> Pcs, IReadOnlyList<PcSnapshotResponse> Snapshots);

public sealed record CreateCommandRequest(
    string? CommandId,
    string? PcId,
    string? SessionId,
    string? Text,
    string? Action = null,
    string? Provider = null,
    string? WorkspaceId = null);

public sealed record CommandDto(
    string CommandId,
    string PcId,
    string SessionId,
    string Text,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? AcknowledgedAtUtc,
    string? AckMessage,
    string? Action = null,
    string? Provider = null,
    string? WorkspaceId = null,
    DateTimeOffset? CompletedAtUtc = null,
    string? ResultMessage = null);

public sealed record ListPcCommandsResponse(IReadOnlyList<CommandDto> Commands);

public sealed record AckCommandRequest(string? Message = null);

public sealed record SubmitCommandResultRequest(
    string? Status,
    string? Message = null);

public sealed record SnapshotWorkspaceInput(
    string? WorkspaceId,
    string? DisplayName,
    string? Provider);

public sealed record SnapshotSessionInput(
    string? SessionId,
    string? WorkspaceId,
    string? Provider,
    string? Title,
    string? Status,
    string? LastText,
    DateTimeOffset? UpdatedAtUtc);

public sealed record PutPcSnapshotRequest(
    IReadOnlyList<SnapshotWorkspaceInput>? Workspaces,
    IReadOnlyList<SnapshotSessionInput>? Sessions,
    string? PcId = null);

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

public sealed record PcSnapshotResponse(
    string PcId,
    DateTimeOffset? LastSeenAtUtc,
    IReadOnlyList<SnapshotWorkspaceDto> Workspaces,
    IReadOnlyList<SnapshotSessionDto> Sessions);

public sealed record MediaItemDto(
    string MediaId,
    string FileName,
    string ContentType,
    long SizeBytes);

public sealed record ListSessionMediaResponse(IReadOnlyList<MediaItemDto> Media);
