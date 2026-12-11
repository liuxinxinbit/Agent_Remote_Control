using AgentAdapters.Models;

namespace PcClient.Core.Models;

public enum ToolIntegrationStatus
{
    Pending,
    Ready,
    DesktopOnlyCliNotReady,
    CliNotReady,
    NotDetected
}

public enum ToolCandidateSource
{
    Configured,
    OfficialInstall,
    SystemPath
}

public sealed record ToolCandidate(
    string Path,
    ToolCandidateSource Source,
    string OriginLabel);

public sealed record ToolDetectionResult(
    string Provider,
    string DisplayName,
    ToolIntegrationStatus Status,
    string StatusLabel,
    bool DesktopAppDetected,
    string? DesktopAppPath,
    string? DesktopAppSource,
    string DesktopBadgeText,
    bool CliDetected,
    bool CliReady,
    string? CliExecutablePath,
    ToolCandidateSource? CliSource,
    string CliBadgeText,
    string Summary,
    string? RemediationHint,
    string NativeSessionNote,
    AdapterProbeResult? ProtocolProbeResult,
    IReadOnlyList<string> ProbedCliCandidates,
    DateTimeOffset ProbedAtUtc)
{
    public const string DefaultNativeSessionNote =
        "已有原生桌面会话接管仍受可用接口限制，当前仅接入受控托管会话。";

    public static ToolDetectionResult CreatePending(string provider, string displayName) =>
        new(
            Provider: provider,
            DisplayName: displayName,
            Status: ToolIntegrationStatus.Pending,
            StatusLabel: "识别中...",
            DesktopAppDetected: false,
            DesktopAppPath: null,
            DesktopAppSource: null,
            DesktopBadgeText: "原生桌面: 检测中",
            CliDetected: false,
            CliReady: false,
            CliExecutablePath: null,
            CliSource: null,
            CliBadgeText: "CLI: 检测中",
            Summary: $"正在自动识别本地 {displayName} 安装与 CLI 协议能力...",
            RemediationHint: null,
            NativeSessionNote: DefaultNativeSessionNote,
            ProtocolProbeResult: null,
            ProbedCliCandidates: Array.Empty<string>(),
            ProbedAtUtc: DateTimeOffset.UtcNow);
}

public sealed record ToolDiscoverySnapshot(
    DateTimeOffset ProbedAtUtc,
    string ProbeWorkspacePath,
    bool IsDiscovering,
    ToolDetectionResult Codex,
    ToolDetectionResult Antigravity,
    string Summary)
{
    public IReadOnlyList<ToolDetectionResult> AllTools => [Codex, Antigravity];

    public bool HasAnyReadyTool =>
        Codex.Status == ToolIntegrationStatus.Ready ||
        Antigravity.Status == ToolIntegrationStatus.Ready;

    public static ToolDiscoverySnapshot CreateInitial(string workspacePath) =>
        new(
            ProbedAtUtc: DateTimeOffset.UtcNow,
            ProbeWorkspacePath: workspacePath,
            IsDiscovering: false,
            Codex: ToolDetectionResult.CreatePending(ProviderNames.Codex, "Codex"),
            Antigravity: ToolDetectionResult.CreatePending(ProviderNames.Antigravity, "Antigravity"),
            Summary: "尚未完成本地工具自动识别。");
}

public sealed record DefaultWorkspaceSyncResult(
    string ManagedDirectoryPath,
    IReadOnlyList<AuthorizedWorkspace> AddedWorkspaces,
    bool SkippedBecauseCustomWorkspacesExist);
