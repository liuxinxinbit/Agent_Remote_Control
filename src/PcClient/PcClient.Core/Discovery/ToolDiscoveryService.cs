using System.Runtime.InteropServices;
using AgentAdapters.Abstractions;
using AgentAdapters.Antigravity;
using AgentAdapters.Codex;
using AgentAdapters.Models;
using AgentAdapters.Registry;
using PcClient.Core.Models;

namespace PcClient.Core.Discovery;

/// <summary>
/// Discovers local Codex and Antigravity installations across configured paths,
/// known official installation directories (Windows user installs, Windows Codex Store
/// package app resources, Linux user installs), and system PATH.
/// Desktop apps and CLIs are probed separately; CLI protocol readiness reuses A02 adapters
/// without reading existing user sessions, triggering login, or auto-installing.
/// </summary>
public sealed class ToolDiscoveryService
{
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(12);

    private readonly Action<string, string, string> _log;

    public ToolDiscoveryService(Action<string, string, string> log)
    {
        _log = log;
    }

    public async Task<ToolDiscoverySnapshot> DiscoverAllAsync(
        string probeWorkspacePath,
        string? configuredCodexExecutable,
        string? configuredAntigravityExecutable,
        CancellationToken cancellationToken = default)
    {
        string resolvedWorkspace = Path.GetFullPath(probeWorkspacePath);
        Directory.CreateDirectory(resolvedWorkspace);

        Task<ToolDetectionResult> codexTask = DiscoverToolAsync(
            provider: ProviderNames.Codex,
            displayName: "Codex",
            defaultCommandName: "codex",
            configuredExecutable: configuredCodexExecutable,
            probeWorkspacePath: resolvedWorkspace,
            cancellationToken: cancellationToken);

        Task<ToolDetectionResult> agyTask = DiscoverToolAsync(
            provider: ProviderNames.Antigravity,
            displayName: "Antigravity",
            defaultCommandName: "agy",
            configuredExecutable: configuredAntigravityExecutable,
            probeWorkspacePath: resolvedWorkspace,
            cancellationToken: cancellationToken);

        ToolDetectionResult[] results = await Task.WhenAll(codexTask, agyTask).ConfigureAwait(false);
        ToolDetectionResult codex = results[0];
        ToolDetectionResult agy = results[1];

        string summary = BuildOverallSummary(codex, agy);

        return new ToolDiscoverySnapshot(
            ProbedAtUtc: DateTimeOffset.UtcNow,
            ProbeWorkspacePath: resolvedWorkspace,
            IsDiscovering: false,
            Codex: codex,
            Antigravity: agy,
            Summary: summary);
    }

    private async Task<ToolDetectionResult> DiscoverToolAsync(
        string provider,
        string displayName,
        string defaultCommandName,
        string? configuredExecutable,
        string probeWorkspacePath,
        CancellationToken cancellationToken)
    {
        bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Resolve official Windows Codex MSIX package directories once per discovery
        // (cached in-process; shared by desktop detection and official CLI candidate collection).
        IReadOnlyList<string> codexStorePackageDirs = provider == ProviderNames.Codex && isWindows
            ? await WindowsAppxPackageLocator.GetCodexPackageDirectoriesAsync(_log, cancellationToken).ConfigureAwait(false)
            : Array.Empty<string>();

        // 1. Detect native desktop app separately (file existence check only; never launch GUI app).
        (string? desktopPath, string? desktopSource) = provider == ProviderNames.Codex
            ? DetectCodexDesktopApp(isWindows, codexStorePackageDirs)
            : DetectAntigravityDesktopApp(isWindows);

        bool desktopDetected = !string.IsNullOrWhiteSpace(desktopPath);
        string desktopBadge = desktopDetected ? "原生桌面: 已检测到" : "原生桌面: 未检测到";

        // 2. Collect deduplicated CLI candidates in strict priority order:
        //    (a) Configured explicit path / custom configured command
        //    (b) Known official installation directories (Windows user installs, Windows Codex Store app resources, Linux user installs)
        //    (c) System PATH
        List<ToolCandidate> cliCandidates = CollectCliCandidates(
            provider,
            defaultCommandName,
            configuredExecutable,
            isWindows,
            codexStorePackageDirs);

        List<string> probedPaths = [];
        ToolCandidate? readyCandidate = null;
        AdapterProbeResult? bestProbeResult = null;
        ToolCandidate? bestFailedCandidate = null;

        // 3. Reuse A02 protocol probe on discovered CLI candidates in priority order.
        foreach (ToolCandidate candidate in cliCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            probedPaths.Add(candidate.Path);

            AdapterProbeResult probeResult = await ProbeCliCandidateAsync(
                provider,
                candidate.Path,
                probeWorkspacePath,
                cancellationToken).ConfigureAwait(false);

            if (probeResult.Availability == AdapterAvailabilityStatus.Available)
            {
                readyCandidate = candidate;
                bestProbeResult = probeResult;
                break;
            }

            if (bestProbeResult is null ||
                (bestProbeResult.Availability == AdapterAvailabilityStatus.ExecutableNotFound &&
                 probeResult.Availability != AdapterAvailabilityStatus.ExecutableNotFound))
            {
                bestProbeResult = probeResult;
                bestFailedCandidate = candidate;
            }
        }

        string nativeSessionNote = bestProbeResult?.NativeEvidence?.Summary is { Length: > 0 } evidenceSummary
            ? $"{ToolDetectionResult.DefaultNativeSessionNote} ({evidenceSummary})"
            : ToolDetectionResult.DefaultNativeSessionNote;

        // 4. Classify result into explicit, explainable states.
        if (readyCandidate is not null && bestProbeResult is not null)
        {
            string sourceText = FormatSourceLabel(readyCandidate.Source, readyCandidate.OriginLabel);
            string summary = desktopDetected
                ? $"{displayName} CLI 已就绪（{sourceText}），同时检测到原生桌面版。"
                : $"{displayName} CLI 已就绪（{sourceText}），可直接接入托管会话。";

            return new ToolDetectionResult(
                Provider: provider,
                DisplayName: displayName,
                Status: ToolIntegrationStatus.Ready,
                StatusLabel: "可接入",
                DesktopAppDetected: desktopDetected,
                DesktopAppPath: desktopPath,
                DesktopAppSource: desktopSource,
                DesktopBadgeText: desktopBadge,
                CliDetected: true,
                CliReady: true,
                CliExecutablePath: bestProbeResult.Process.ResolvedExecutablePath ?? readyCandidate.Path,
                CliSource: readyCandidate.Source,
                CliBadgeText: "CLI: 已就绪",
                Summary: summary,
                RemediationHint: null,
                NativeSessionNote: nativeSessionNote,
                ProtocolProbeResult: bestProbeResult,
                ProbedCliCandidates: probedPaths,
                ProbedAtUtc: now);
        }

        bool cliFoundButNotReady = cliCandidates.Count > 0;
        string cliFailureReason = BuildCliFailureReason(displayName, defaultCommandName, bestProbeResult);
        string? remediationHint = BuildRemediationHint(provider, defaultCommandName, desktopDetected, cliFoundButNotReady, bestProbeResult);

        if (desktopDetected)
        {
            string cliBadge = cliFoundButNotReady
                ? $"CLI: 未就绪 ({FormatAvailabilityShort(bestProbeResult?.Availability)})"
                : "CLI: 未检测到";

            string summary = cliFoundButNotReady
                ? $"已检测到 {displayName} 桌面版（{desktopSource}），但 {defaultCommandName} CLI 协议探测未通过：{cliFailureReason}"
                : $"已检测到 {displayName} 桌面版（{desktopSource}），但未检测到可用的 {defaultCommandName} CLI。";

            return new ToolDetectionResult(
                Provider: provider,
                DisplayName: displayName,
                Status: ToolIntegrationStatus.DesktopOnlyCliNotReady,
                StatusLabel: "检测到桌面版，CLI 未就绪",
                DesktopAppDetected: true,
                DesktopAppPath: desktopPath,
                DesktopAppSource: desktopSource,
                DesktopBadgeText: desktopBadge,
                CliDetected: cliFoundButNotReady,
                CliReady: false,
                CliExecutablePath: bestFailedCandidate?.Path,
                CliSource: bestFailedCandidate?.Source,
                CliBadgeText: cliBadge,
                Summary: summary,
                RemediationHint: remediationHint,
                NativeSessionNote: nativeSessionNote,
                ProtocolProbeResult: bestProbeResult,
                ProbedCliCandidates: probedPaths,
                ProbedAtUtc: now);
        }

        if (cliFoundButNotReady)
        {
            return new ToolDetectionResult(
                Provider: provider,
                DisplayName: displayName,
                Status: ToolIntegrationStatus.CliNotReady,
                StatusLabel: "CLI 未就绪",
                DesktopAppDetected: false,
                DesktopAppPath: null,
                DesktopAppSource: null,
                DesktopBadgeText: desktopBadge,
                CliDetected: true,
                CliReady: false,
                CliExecutablePath: bestFailedCandidate?.Path,
                CliSource: bestFailedCandidate?.Source,
                CliBadgeText: $"CLI: 未就绪 ({FormatAvailabilityShort(bestProbeResult?.Availability)})",
                Summary: $"已找到 {defaultCommandName} CLI，但协议探测失败：{cliFailureReason}",
                RemediationHint: remediationHint,
                NativeSessionNote: nativeSessionNote,
                ProtocolProbeResult: bestProbeResult,
                ProbedCliCandidates: probedPaths,
                ProbedAtUtc: now);
        }

        return new ToolDetectionResult(
            Provider: provider,
            DisplayName: displayName,
            Status: ToolIntegrationStatus.NotDetected,
            StatusLabel: "未检测到",
            DesktopAppDetected: false,
            DesktopAppPath: null,
            DesktopAppSource: null,
            DesktopBadgeText: desktopBadge,
            CliDetected: false,
            CliReady: false,
            CliExecutablePath: null,
            CliSource: null,
            CliBadgeText: "CLI: 未检测到",
            Summary: $"未在已配置路径、已知官方安装目录或系统 PATH 中检测到 {displayName} 桌面版或 {defaultCommandName} CLI。",
            RemediationHint: remediationHint,
            NativeSessionNote: nativeSessionNote,
            ProtocolProbeResult: null,
            ProbedCliCandidates: probedPaths,
            ProbedAtUtc: now);
    }

    private async Task<AdapterProbeResult> ProbeCliCandidateAsync(
        string provider,
        string executablePath,
        string workspacePath,
        CancellationToken cancellationToken)
    {
        try
        {
            if (provider == ProviderNames.Codex)
            {
                await using IAgentAdapter adapter = AgentAdapterFactory.CreateCodexAdapter(new CodexAppServerOptions
                {
                    ExecutablePath = executablePath,
                    WorkspacePath = workspacePath,
                    StartupTimeout = DefaultProbeTimeout,
                    RequestTimeout = DefaultProbeTimeout
                });
                return await adapter.ProbeAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using IAgentAdapter adapter = AgentAdapterFactory.CreateAntigravityAdapter(new AntigravityAcpOptions
                {
                    ExecutablePath = executablePath,
                    WorkspacePath = workspacePath,
                    StartupTimeout = DefaultProbeTimeout,
                    RequestTimeout = DefaultProbeTimeout
                });
                return await adapter.ProbeAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log("WARN", "Discovery", $"Protocol probe for {provider} candidate '{executablePath}' threw {ex.GetType().Name}: {ex.Message}");
            AgentProviderKind kind = ProviderNames.ToProviderKind(provider);
            return new AdapterProbeResult(
                Provider: kind,
                Availability: AdapterAvailabilityStatus.Unavailable,
                Summary: $"协议探测异常: {ex.Message}",
                RemediationHint: "可在「高级」中检查可执行文件路径或查看运行日志。",
                Capabilities: null,
                Process: new ProcessDiagnosticSnapshot(
                    ProcessId: null,
                    ConfiguredExecutable: executablePath,
                    ResolvedExecutablePath: File.Exists(executablePath) ? executablePath : null,
                    Arguments: Array.Empty<string>(),
                    WorkspacePath: workspacePath,
                    IsRunning: false,
                    ExitCode: null,
                    StartedAtUtc: null,
                    ExitedAtUtc: null,
                    RecentStderrLines: Array.Empty<string>()),
                NativeEvidence: new NativeSessionEvidence(
                    Provider: kind,
                    ManagedSessionStatus: EvidenceStatus.Blocked,
                    NativeHistoryStatus: EvidenceStatus.Unverified,
                    NativeLiveStatusStatus: EvidenceStatus.Unverified,
                    NativeControlStatus: EvidenceStatus.Unsupported,
                    Summary: "协议探测异常，无法建立托管会话。",
                    EvidenceNotes: Array.Empty<string>(),
                    CapturedAtUtc: DateTimeOffset.UtcNow),
                ErrorDetail: ex.Message,
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    private List<ToolCandidate> CollectCliCandidates(
        string provider,
        string defaultCommandName,
        string? configuredExecutable,
        bool isWindows,
        IReadOnlyList<string> codexStorePackageDirs)
    {
        StringComparer comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var list = new List<ToolCandidate>();

        void TryAddFile(string? candidatePath, ToolCandidateSource source, string originLabel)
        {
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                return;
            }

            string? resolved = ResolveExistingFile(candidatePath, isWindows);
            if (resolved is not null && seen.Add(resolved))
            {
                list.Add(new ToolCandidate(resolved, source, originLabel));
            }
        }

        // Priority 1: Configured executable (explicit file path, or custom non-default command on PATH).
        string trimmedConfigured = configuredExecutable?.Trim() ?? string.Empty;
        bool hasConfigured = !string.IsNullOrWhiteSpace(trimmedConfigured);
        bool configuredIsExplicitPath = hasConfigured && IsExplicitPath(trimmedConfigured);
        bool configuredIsCustomCommand = hasConfigured &&
                                         !configuredIsExplicitPath &&
                                         !string.Equals(trimmedConfigured, defaultCommandName, StringComparison.OrdinalIgnoreCase);

        if (configuredIsExplicitPath)
        {
            TryAddFile(trimmedConfigured, ToolCandidateSource.Configured, "已配置路径");
        }
        else if (configuredIsCustomCommand)
        {
            foreach (string resolved in ResolveAllOnPath(trimmedConfigured, isWindows))
            {
                TryAddFile(resolved, ToolCandidateSource.Configured, "已配置命令");
            }
        }

        // Priority 2: Known official installation directories.
        if (provider == ProviderNames.Codex)
        {
            AddOfficialCodexCliCandidates(isWindows, codexStorePackageDirs, TryAddFile);
        }
        else
        {
            AddOfficialAntigravityCliCandidates(isWindows, TryAddFile);
        }

        // Priority 3: System PATH lookup for canonical command name (and configured default bare name).
        foreach (string resolved in ResolveAllOnPath(defaultCommandName, isWindows))
        {
            TryAddFile(resolved, ToolCandidateSource.SystemPath, "系统 PATH");
        }

        return list;
    }

    private static void AddOfficialCodexCliCandidates(
        bool isWindows,
        IReadOnlyList<string> codexStorePackageDirs,
        Action<string?, ToolCandidateSource, string> tryAddFile)
    {
        if (isWindows)
        {
            // 1. Windows Codex Store package (MSIX) app resources.
            foreach (string pkgDir in codexStorePackageDirs)
            {
                tryAddFile(Path.Combine(pkgDir, "app", "resources", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 商店包应用资源");
                tryAddFile(Path.Combine(pkgDir, "resources", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 商店包应用资源");
                tryAddFile(Path.Combine(pkgDir, "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 商店包应用资源");
            }

            string? localAppData = GetEnvOrFolder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
            string? appData = GetEnvOrFolder("APPDATA", Environment.SpecialFolder.ApplicationData);
            string? userProfile = GetEnvOrFolder("USERPROFILE", Environment.SpecialFolder.UserProfile);
            string? programFiles = GetEnvOrFolder("ProgramFiles", Environment.SpecialFolder.ProgramFiles);

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                tryAddFile(Path.Combine(localAppData, "Microsoft", "WindowsApps", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 应用执行别名");
                tryAddFile(Path.Combine(localAppData, "Programs", "Codex", "resources", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Programs", "Codex", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Codex", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
            }

            if (!string.IsNullOrWhiteSpace(appData))
            {
                tryAddFile(Path.Combine(appData, "npm", "codex.cmd"), ToolCandidateSource.OfficialInstall, "Windows npm 用户目录");
                tryAddFile(Path.Combine(appData, "npm", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows npm 用户目录");
                tryAddFile(Path.Combine(appData, "npm", "codex"), ToolCandidateSource.OfficialInstall, "Windows npm 用户目录");
            }

            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                tryAddFile(Path.Combine(userProfile, ".local", "bin", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(userProfile, ".local", "bin", "codex.cmd"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(userProfile, ".cargo", "bin", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(userProfile, ".codex", "bin", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
            }

            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                tryAddFile(Path.Combine(programFiles, "Codex", "resources", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 系统安装目录");
                tryAddFile(Path.Combine(programFiles, "Codex", "codex.exe"), ToolCandidateSource.OfficialInstall, "Windows 系统安装目录");
            }
        }
        else
        {
            string? home = GetLinuxHomeDirectory();
            if (!string.IsNullOrWhiteSpace(home))
            {
                tryAddFile(Path.Combine(home, ".local", "bin", "codex"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".npm-global", "bin", "codex"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".volta", "bin", "codex"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".pnpm-global", "bin", "codex"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".local", "share", "pnpm", "codex"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".cargo", "bin", "codex"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");

                foreach (string nvmNodeDir in EnumerateSubdirectoriesDescending(Path.Combine(home, ".nvm", "versions", "node")))
                {
                    tryAddFile(Path.Combine(nvmNodeDir, "bin", "codex"), ToolCandidateSource.OfficialInstall, "Linux nvm 用户目录");
                }
            }

            tryAddFile("/usr/local/bin/codex", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
            tryAddFile("/usr/bin/codex", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
            tryAddFile("/opt/codex/codex", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
        }
    }

    private static void AddOfficialAntigravityCliCandidates(
        bool isWindows,
        Action<string?, ToolCandidateSource, string> tryAddFile)
    {
        if (isWindows)
        {
            string? localAppData = GetEnvOrFolder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
            string? appData = GetEnvOrFolder("APPDATA", Environment.SpecialFolder.ApplicationData);
            string? userProfile = GetEnvOrFolder("USERPROFILE", Environment.SpecialFolder.UserProfile);
            string? programFiles = GetEnvOrFolder("ProgramFiles", Environment.SpecialFolder.ProgramFiles);

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                tryAddFile(Path.Combine(localAppData, "agy", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 官方 CLI 目录");
                tryAddFile(Path.Combine(localAppData, "agy", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 官方 CLI 目录");
                tryAddFile(Path.Combine(localAppData, "Programs", "Antigravity", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Programs", "Antigravity", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Programs", "Antigravity", "bin", "agy"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Programs", "Antigravity", "resources", "app", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Programs", "Antigravity", "resources", "app", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Antigravity", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(localAppData, "Antigravity", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
            }

            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                tryAddFile(Path.Combine(programFiles, "Google", "antigravity-cli", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 官方 CLI 目录");
                tryAddFile(Path.Combine(programFiles, "Google", "antigravity-cli", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 官方 CLI 目录");
                tryAddFile(Path.Combine(programFiles, "Antigravity", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 系统安装目录");
                tryAddFile(Path.Combine(programFiles, "Antigravity", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 系统安装目录");
            }

            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                tryAddFile(Path.Combine(userProfile, ".antigravity", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(userProfile, ".antigravity", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(userProfile, ".local", "bin", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
                tryAddFile(Path.Combine(userProfile, ".local", "bin", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows 用户安装目录");
            }

            if (!string.IsNullOrWhiteSpace(appData))
            {
                tryAddFile(Path.Combine(appData, "npm", "agy.cmd"), ToolCandidateSource.OfficialInstall, "Windows npm 用户目录");
                tryAddFile(Path.Combine(appData, "npm", "agy.exe"), ToolCandidateSource.OfficialInstall, "Windows npm 用户目录");
            }
        }
        else
        {
            string? home = GetLinuxHomeDirectory();
            if (!string.IsNullOrWhiteSpace(home))
            {
                tryAddFile(Path.Combine(home, ".local", "bin", "agy"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".antigravity", "bin", "agy"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".local", "share", "antigravity", "bin", "agy"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
                tryAddFile(Path.Combine(home, ".local", "opt", "antigravity", "bin", "agy"), ToolCandidateSource.OfficialInstall, "Linux 用户安装目录");
            }

            tryAddFile("/usr/share/antigravity/bin/agy", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
            tryAddFile("/opt/antigravity/bin/agy", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
            tryAddFile("/opt/Antigravity/bin/agy", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
            tryAddFile("/usr/local/bin/agy", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
            tryAddFile("/usr/bin/agy", ToolCandidateSource.OfficialInstall, "Linux 标准目录");
        }
    }

    private static (string? Path, string? Source) DetectCodexDesktopApp(
        bool isWindows,
        IReadOnlyList<string> codexStorePackageDirs)
    {
        if (isWindows)
        {
            foreach (string pkgDir in codexStorePackageDirs)
            {
                string appExe = Path.Combine(pkgDir, "app", "Codex.exe");
                if (SafeFileExists(appExe))
                {
                    return (appExe, "Windows 商店包 (WindowsApps)");
                }

                string rootExe = Path.Combine(pkgDir, "Codex.exe");
                if (SafeFileExists(rootExe))
                {
                    return (rootExe, "Windows 商店包 (WindowsApps)");
                }
            }

            string? localAppData = GetEnvOrFolder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string userExe1 = Path.Combine(localAppData, "Programs", "Codex", "Codex.exe");
                if (SafeFileExists(userExe1))
                {
                    return (userExe1, "Windows 用户安装目录");
                }

                string userExe2 = Path.Combine(localAppData, "Codex", "Codex.exe");
                if (SafeFileExists(userExe2))
                {
                    return (userExe2, "Windows 用户安装目录");
                }
            }

            string? programFiles = GetEnvOrFolder("ProgramFiles", Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                string sysExe = Path.Combine(programFiles, "Codex", "Codex.exe");
                if (SafeFileExists(sysExe))
                {
                    return (sysExe, "Windows 系统安装目录");
                }
            }

            return (null, null);
        }
        else
        {
            string? home = GetLinuxHomeDirectory();
            if (!string.IsNullOrWhiteSpace(home))
            {
                string userOpt = Path.Combine(home, ".local", "opt", "Codex", "codex");
                if (SafeFileExists(userOpt))
                {
                    return (userOpt, "Linux 用户安装目录");
                }

                string userDesktop = Path.Combine(home, ".local", "share", "applications", "codex.desktop");
                if (SafeFileExists(userDesktop))
                {
                    return (userDesktop, "Linux 用户桌面入口");
                }
            }

            if (SafeFileExists("/opt/Codex/codex"))
            {
                return ("/opt/Codex/codex", "Linux 标准安装目录");
            }

            if (SafeFileExists("/usr/share/applications/codex.desktop"))
            {
                return ("/usr/share/applications/codex.desktop", "Linux 系统桌面入口");
            }

            return (null, null);
        }
    }

    private static (string? Path, string? Source) DetectAntigravityDesktopApp(bool isWindows)
    {
        if (isWindows)
        {
            string? localAppData = GetEnvOrFolder("LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string userExe1 = Path.Combine(localAppData, "Programs", "Antigravity", "Antigravity.exe");
                if (SafeFileExists(userExe1))
                {
                    return (userExe1, "Windows 用户安装目录");
                }

                string userExe2 = Path.Combine(localAppData, "Antigravity", "Antigravity.exe");
                if (SafeFileExists(userExe2))
                {
                    return (userExe2, "Windows 用户安装目录");
                }
            }

            string? programFiles = GetEnvOrFolder("ProgramFiles", Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                string sysExe = Path.Combine(programFiles, "Antigravity", "Antigravity.exe");
                if (SafeFileExists(sysExe))
                {
                    return (sysExe, "Windows 系统安装目录");
                }
            }

            return (null, null);
        }
        else
        {
            string? home = GetLinuxHomeDirectory();
            if (!string.IsNullOrWhiteSpace(home))
            {
                string[] userCandidates =
                [
                    Path.Combine(home, ".local", "share", "antigravity", "antigravity"),
                    Path.Combine(home, ".local", "opt", "antigravity", "antigravity"),
                    Path.Combine(home, ".local", "share", "applications", "antigravity.desktop")
                ];
                foreach (string candidate in userCandidates)
                {
                    if (SafeFileExists(candidate))
                    {
                        return (candidate, "Linux 用户安装目录");
                    }
                }
            }

            string[] systemCandidates =
            [
                "/usr/share/antigravity/antigravity",
                "/opt/antigravity/antigravity",
                "/opt/Antigravity/antigravity",
                "/usr/bin/antigravity",
                "/usr/share/applications/antigravity.desktop"
            ];
            foreach (string candidate in systemCandidates)
            {
                if (SafeFileExists(candidate))
                {
                    return (candidate, "Linux 系统安装目录");
                }
            }

            string? pathDesktop = ResolveAllOnPath("antigravity", isWindows: false).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(pathDesktop))
            {
                return (pathDesktop, "Linux 系统 PATH");
            }

            return (null, null);
        }
    }

    private static IEnumerable<string> EnumerateSubdirectoriesDescending(string parentDirectory)
    {
        string[] dirs;
        try
        {
            if (!Directory.Exists(parentDirectory))
            {
                yield break;
            }

            dirs = Directory
                .GetDirectories(parentDirectory)
                .OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            yield break;
        }

        foreach (string dir in dirs)
        {
            yield return dir;
        }
    }

    private static IEnumerable<string> ResolveAllOnPath(string commandName, bool isWindows)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            yield break;
        }

        string[] directories = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string[] extensions = isWindows
            ? (Path.HasExtension(commandName) ? [string.Empty] : GetWindowsPathExtensions())
            : [string.Empty];

        foreach (string rawDir in directories)
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            foreach (string ext in extensions)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(dir, commandName + ext);
                }
                catch
                {
                    continue;
                }

                if (SafeFileExists(candidate))
                {
                    yield return Path.GetFullPath(candidate);
                }
            }
        }
    }

    private static string? ResolveExistingFile(string path, bool isWindows)
    {
        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (SafeFileExists(fullPath))
            {
                return fullPath;
            }

            if (isWindows && !Path.HasExtension(fullPath))
            {
                foreach (string ext in GetWindowsPathExtensions())
                {
                    string withExt = fullPath + ext;
                    if (SafeFileExists(withExt))
                    {
                        return withExt;
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed path strings.
        }

        return null;
    }

    private static bool IsExplicitPath(string value) =>
        value.Contains(Path.DirectorySeparatorChar) ||
        value.Contains(Path.AltDirectorySeparatorChar) ||
        Path.IsPathRooted(value);

    private static bool SafeFileExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static string? GetEnvOrFolder(string envVarName, Environment.SpecialFolder fallbackFolder)
    {
        string? fromEnv = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv.Trim();
        }

        try
        {
            string fromFolder = Environment.GetFolderPath(fallbackFolder);
            return string.IsNullOrWhiteSpace(fromFolder) ? null : fromFolder;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetLinuxHomeDirectory()
    {
        string? home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            return home.Trim();
        }

        try
        {
            string fromFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrWhiteSpace(fromFolder) ? null : fromFolder;
        }
        catch
        {
            return null;
        }
    }

    private static string[] GetWindowsPathExtensions()
    {
        string? pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathExt))
        {
            return [".exe", ".cmd", ".bat", ".com"];
        }

        return pathExt
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ext => ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string FormatSourceLabel(ToolCandidateSource source, string originLabel) =>
        source switch
        {
            ToolCandidateSource.Configured => $"已配置 · {originLabel}",
            ToolCandidateSource.OfficialInstall => $"官方目录 · {originLabel}",
            ToolCandidateSource.SystemPath => "系统 PATH",
            _ => originLabel
        };

    private static string FormatAvailabilityShort(AdapterAvailabilityStatus? status) =>
        status switch
        {
            AdapterAvailabilityStatus.HandshakeFailed => "握手失败",
            AdapterAvailabilityStatus.TimedOut => "探测超时",
            AdapterAvailabilityStatus.ProcessExitedEarly => "进程提前退出",
            AdapterAvailabilityStatus.WorkspaceInvalid => "工作区不可用",
            AdapterAvailabilityStatus.ExecutableNotFound => "未找到可执行文件",
            AdapterAvailabilityStatus.Unavailable => "不可用",
            _ => "探测失败"
        };

    private static string BuildCliFailureReason(string displayName, string defaultCommandName, AdapterProbeResult? probe)
    {
        if (probe is null)
        {
            return $"未找到可执行的 {defaultCommandName} CLI。";
        }

        if (!string.IsNullOrWhiteSpace(probe.Summary))
        {
            return probe.Summary;
        }

        return $"{displayName} ({defaultCommandName}) 返回状态 {probe.Availability}。";
    }

    private static string BuildRemediationHint(
        string provider,
        string defaultCommandName,
        bool desktopDetected,
        bool cliFoundButNotReady,
        AdapterProbeResult? probe)
    {
        if (!string.IsNullOrWhiteSpace(probe?.RemediationHint))
        {
            return probe.RemediationHint;
        }

        if (desktopDetected && !cliFoundButNotReady)
        {
            return provider == ProviderNames.Antigravity
                ? "请确认 Antigravity 的 agy CLI 已安装并可执行，或在「高级」中手动指定 agy 路径。"
                : "请确认 Codex CLI 已安装并支持 app-server，或在「高级」中手动指定 codex 路径。";
        }

        if (cliFoundButNotReady)
        {
            return $"请检查本机 {defaultCommandName} 版本与运行环境（本工具不会自动安装或触发登录），也可在「高级」中覆盖路径并查看详细日志。";
        }

        return $"如已安装在自定义位置，可在「高级」中手动指定 {defaultCommandName} 路径。";
    }

    private static string BuildOverallSummary(ToolDetectionResult codex, ToolDetectionResult agy)
    {
        int readyCount = (codex.Status == ToolIntegrationStatus.Ready ? 1 : 0) +
                         (agy.Status == ToolIntegrationStatus.Ready ? 1 : 0);

        return $"自动识别完成：Codex [{codex.StatusLabel}]，Antigravity [{agy.StatusLabel}]（共 {readyCount}/2 个工具可接入）。";
    }
}
