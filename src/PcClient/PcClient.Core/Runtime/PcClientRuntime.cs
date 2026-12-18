using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Arc.Protocol;
using AgentAdapters.Models;
using DeviceCore;
using PcClient.Core.Discovery;
using PcClient.Core.Execution;
using PcClient.Core.Models;
using PcClient.Core.Networking;
using PcClient.Core.Storage;

namespace PcClient.Core.Runtime;

/// <summary>
/// Shared PC client background runtime used by both PcClient.Cli and PcClient.Desktop (Avalonia).
/// Manages DeviceCore identity, pairing, workspace authorization, periodic snapshot reporting,
/// remote command polling/execution via AgentAdapters, and crash-safe recovery.
/// </summary>
public sealed class PcClientRuntime : IAsyncDisposable
{
    public const string ManagedWorkspaceFolderName = "managed-workspace";
    public const string DefaultCodexWorkspaceId = "ws-default-codex";
    public const string DefaultAntigravityWorkspaceId = "ws-default-antigravity";

    private const int MaxLogEntries = 200;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeartbeatCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SnapshotRepairInterval = TimeSpan.FromMinutes(5);
    private static readonly string UserProfilePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string[] GeneralWorkspaceDirectories =
    [
        UserProfilePath,
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(UserProfilePath, "Downloads"),
    ];

    private readonly object _statusLock = new();
    private readonly List<RuntimeLogEntry> _logs = [];
    private readonly SemaphoreSlim _syncCycleGate = new(1, 1);
    private readonly SemaphoreSlim _commandCycleGate = new(1, 1);
    private readonly SemaphoreSlim _snapshotUploadGate = new(1, 1);
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);

    private readonly PcStateStore _stateStore;
    private readonly CredentialProtector _credentialProtector;
    private readonly ServerApiClient _apiClient;
    private readonly AdapterSessionHost _adapterHost;
    private readonly CommandExecutionEngine _commandEngine;
    private readonly ToolDiscoveryService _toolDiscoveryService;
    private readonly DesktopSessionMonitor _desktopSessionMonitor;
    private readonly ResultMediaUploader _historyMediaUploader;
    private readonly LocalSpeechTranscriber _speechTranscriber;
    private readonly Channel<HistoryMediaWork> _mediaUploads = Channel.CreateBounded<HistoryMediaWork>(
        new BoundedChannelOptions(24) { SingleReader = true, SingleWriter = false });

    private string? _cachedToken;
    private SyncTarget? _snapshotTarget;
    private PutPcSnapshotRequest? _publishedSnapshot;
    private DateTimeOffset _lastFullSnapshotUtc;
    private DateTimeOffset _probeHeartbeatAfterUtc;
    private PcConnectionState _connectionState = PcConnectionState.Unpaired;
    private string _connectionMessage = "未配对服务器";
    private DateTimeOffset? _lastSnapshotSyncUtc;
    private DateTimeOffset? _lastCommandPollUtc;
    private DateTimeOffset? _lastSuccessfulSyncUtc;
    private ToolDiscoverySnapshot _toolDiscovery;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private bool _disposed;

    private sealed record SyncTarget(string Url, string Token);

    public PcClientRuntime(string? stateDirectory = null, HttpClient? httpClient = null)
    {
        StateDirectory = ResolveStateDirectory(stateDirectory);

        DeviceId = DeviceIdentity.LoadOrCreate(StateDirectory);
        ShortDeviceId = DeviceId.ToString("N")[^8..].ToUpperInvariant();

        _stateStore = new PcStateStore(StateDirectory);
        int reconciled = _stateStore.LoadAndReconcileOnStartup();
        string? savedServerUrl = _stateStore.Read(state => state.ServerBaseUrl);
        string? migratedUrl = savedServerUrl is null ? null : ServerApiClient.MigrateServerUrl(savedServerUrl);
        if (migratedUrl != savedServerUrl)
        {
            _stateStore.Update(state => state.ServerBaseUrl = migratedUrl);
        }

        _credentialProtector = new CredentialProtector(StateDirectory);
        _apiClient = new ServerApiClient(httpClient);
        _historyMediaUploader = new ResultMediaUploader(_apiClient, AppendLog);
        _speechTranscriber = new LocalSpeechTranscriber(AppendLog);
        _adapterHost = new AdapterSessionHost(AppendLog);
        _toolDiscoveryService = new ToolDiscoveryService(AppendLog);
        _desktopSessionMonitor = new DesktopSessionMonitor(StateDirectory, AppendLog);
        _toolDiscovery = ToolDiscoverySnapshot.CreateInitial(StateDirectory);
        _commandEngine = new CommandExecutionEngine(
            _stateStore,
            _apiClient,
            _adapterHost,
            UploadSnapshotOnlyAsync,
            AppendLog,
            _desktopSessionMonitor,
            QueueResultMediaAsync);

        try
        {
            _cachedToken = _credentialProtector.LoadToken();
        }
        catch (Exception ex)
        {
            _cachedToken = null;
            AppendLog("ERROR", "Auth", $"Failed to load persisted credential: {ex.Message}");
        }

        if (IsPaired)
        {
            _connectionState = PcConnectionState.Idle;
            _connectionMessage = "Paired. Background sync is stopped.";
        }

        AppendLog("INFO", "Runtime", $"Initialized PC client (pcId={DeviceId:D}, stateDir={StateDirectory}).");
        if (reconciled > 0)
        {
            AppendLog("WARN", "Recovery",
                $"Detected {reconciled} in-flight command(s) from previous run; marked as pending_confirmation.");
        }
    }

    public Guid DeviceId { get; }

    public string ShortDeviceId { get; }

    public string StateDirectory { get; }

    public static string ResolveStateDirectory(string? stateDirectory = null) =>
        Path.GetFullPath(
            string.IsNullOrWhiteSpace(stateDirectory)
                ? DeviceIdentity.GetDefaultStateDirectory()
                : stateDirectory);

    public bool IsPaired
    {
        get
        {
            string? url = _stateStore.Read(s => s.ServerBaseUrl);
            return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(_cachedToken);
        }
    }

    public IReadOnlyList<string> GetDetectedCodexWorkspacePaths() => _desktopSessionMonitor.Sessions
        .Where(session => session.Provider == ProviderNames.Codex && !_desktopSessionMonitor.IsArchivedCodex(session))
        .OrderByDescending(session => session.UpdatedAtUtc)
        .Select(session => session.NativeWorkspacePath)
        .OfType<string>()
        .Where(path => Path.IsPathFullyQualified(path) && Directory.Exists(path))
        .Select(Path.TrimEndingDirectorySeparator)
        .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        .ToArray();

    public bool IsQuickWorkspaceCandidate(string path) =>
        Path.GetPathRoot(path) is { } root && !DesktopSessionMonitor.PathsMatch(path, root) &&
        !DesktopSessionMonitor.PathsMatch(path, ManagedWorkspaceDirectory) &&
        !GeneralWorkspaceDirectories.Any(directory => DesktopSessionMonitor.PathsMatch(path, directory));

    public static bool IsCodexWorkspaceAuthorized(IEnumerable<AuthorizedWorkspace> workspaces, string path) =>
        DesktopSessionMonitor.GetAuthorizedCodexWorkspaceId(workspaces, path) != DesktopSessionMonitor.CodexReadOnlyWorkspace;

    public bool IsBackgroundLoopRunning
    {
        get
        {
            lock (_statusLock)
            {
                return _loopTask is not null && !_loopTask.IsCompleted;
            }
        }
    }

    public event Action<PcRuntimeSnapshot>? StateChanged;

    public PcRuntimeSnapshot GetSnapshot()
    {
        PcClientState snapshotState = _stateStore.Read(s => new PcClientState
        {
            SchemaVersion = s.SchemaVersion,
            ServerBaseUrl = s.ServerBaseUrl,
            DisplayName = s.DisplayName,
            PairedAtUtc = s.PairedAtUtc,
            CodexExecutablePath = s.CodexExecutablePath,
            AntigravityExecutablePath = s.AntigravityExecutablePath,
            SpeechCliCommand = s.SpeechCliCommand,
            PollIntervalSeconds = s.PollIntervalSeconds,
            RemoteCommandsPaused = s.RemoteCommandsPaused,
            FullDeviceAccess = s.FullDeviceAccess,
            Workspaces = s.Workspaces.Select(w => w.Clone()).ToList(),
            Sessions = s.Sessions.Select(x => x.Clone()).ToList(),
            Commands = s.Commands.Select(c => c.Clone()).ToList()
        });

        PcConnectionState connState;
        string connMsg;
        DateTimeOffset? lastSnap;
        DateTimeOffset? lastPoll;
        DateTimeOffset? lastSuccess;
        bool bgRunning;
        List<RuntimeLogEntry> recentLogs;
        ToolDiscoverySnapshot discovery;

        lock (_statusLock)
        {
            connState = _connectionState;
            connMsg = _connectionMessage;
            lastSnap = _lastSnapshotSyncUtc;
            lastPoll = _lastCommandPollUtc;
            lastSuccess = _lastSuccessfulSyncUtc;
            bgRunning = _loopTask is not null && !_loopTask.IsCompleted;
            recentLogs = _logs.TakeLast(80).Reverse().ToList();
            discovery = _toolDiscovery;
        }

        List<CommandLedgerEntry> pendingConfirmation = snapshotState.Commands
            .Where(c => c.State == CommandExecutionState.PendingConfirmation)
            .OrderByDescending(c => c.UpdatedAtUtc)
            .ToList();

        List<CommandLedgerEntry> recentCommands = snapshotState.Commands
            .OrderByDescending(c => c.UpdatedAtUtc)
            .Take(40)
            .ToList();

        int runningCount = snapshotState.Sessions.Count(s =>
            string.Equals(s.Status, SessionStatuses.Running, StringComparison.OrdinalIgnoreCase));

        return new PcRuntimeSnapshot(
            DeviceId: DeviceId,
            ShortDeviceId: ShortDeviceId,
            StateDirectory: StateDirectory,
            DisplayName: snapshotState.DisplayName,
            ServerBaseUrl: snapshotState.ServerBaseUrl,
            IsPaired: IsPaired,
            PairedAtUtc: snapshotState.PairedAtUtc,
            CredentialStorageMode: _credentialProtector.StorageModeDescription,
            CodexExecutablePath: snapshotState.CodexExecutablePath,
            AntigravityExecutablePath: snapshotState.AntigravityExecutablePath,
            PollIntervalSeconds: snapshotState.PollIntervalSeconds,
            ConnectionState: connState,
            ConnectionMessage: connMsg,
            BackgroundLoopRunning: bgRunning,
            RemoteCommandsPaused: snapshotState.RemoteCommandsPaused,
            FullDeviceAccess: snapshotState.FullDeviceAccess,
            LastSnapshotSyncUtc: lastSnap,
            LastCommandPollUtc: lastPoll,
            LastSuccessfulSyncUtc: lastSuccess,
            PendingConfirmationCount: pendingConfirmation.Count,
            RunningSessionCount: runningCount,
            Workspaces: snapshotState.Workspaces,
            Sessions: snapshotState.Sessions.OrderByDescending(s => s.UpdatedAtUtc).ToList(),
            VisibleConversations: GetVisibleConversations(snapshotState).Select(s => s.Clone()).ToArray(),
            PendingConfirmationCommands: pendingConfirmation,
            RecentCommands: recentCommands,
            RecentLogs: recentLogs,
            ToolDiscovery: discovery,
            SpeechCliCommand: snapshotState.SpeechCliCommand);
    }

    public async Task<bool> CheckServerHealthAsync(string serverBaseUrl, CancellationToken cancellationToken = default)
    {
        HealthResponse health = await _apiClient.CheckHealthAsync(serverBaseUrl, cancellationToken).ConfigureAwait(false);
        return string.Equals(health.Status, "ok", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PairingResult> PairAsync(
        string serverBaseUrl,
        string inviteCode,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serverBaseUrl))
        {
            return new PairingResult(false, "Server URL is required.", DeviceId);
        }

        if (string.IsNullOrWhiteSpace(inviteCode))
        {
            return new PairingResult(false, "Invite code is required.", DeviceId);
        }

        string normalizedDisplayName = string.IsNullOrWhiteSpace(displayName)
            ? _stateStore.Read(s => s.DisplayName)
            : displayName.Trim();

        if (normalizedDisplayName.Length > 128)
        {
            return new PairingResult(false, "Display name must be 128 characters or fewer.", DeviceId);
        }

        string normalizedUrl;
        try
        {
            normalizedUrl = ServerApiClient.NormalizeBaseUrl(serverBaseUrl);
        }
        catch (Exception ex)
        {
            return new PairingResult(false, ex.Message, DeviceId);
        }

        try
        {
            SetConnectionState(PcConnectionState.Connecting, $"Pairing with {normalizedUrl}...");

            PairPcResponse response = await _apiClient.PairPcAsync(
                normalizedUrl,
                new PairPcRequest(inviteCode.Trim(), DeviceId.ToString("D"), normalizedDisplayName),
                cancellationToken).ConfigureAwait(false);

            _credentialProtector.SaveToken(response.Token);
            _stateStore.Update(state =>
            {
                state.ServerBaseUrl = normalizedUrl;
                state.DisplayName = response.DisplayName;
                state.PairedAtUtc = response.PairedAtUtc;
                _cachedToken = response.Token;
            });

            SetConnectionState(PcConnectionState.Connected, $"Paired with {normalizedUrl} as '{response.DisplayName}'.");
            AppendLog("INFO", "Pairing", $"Paired device {ShortDeviceId} with {normalizedUrl} as '{response.DisplayName}'.");

            // Push initial snapshot right after pairing.
            await TryUploadSnapshotSilentlyAsync(cancellationToken).ConfigureAwait(false);

            NotifyStateChanged();
            return new PairingResult(true, "Paired successfully.", DeviceId, response.DisplayName, response.PairedAtUtc);
        }
        catch (Exception ex)
        {
            SetConnectionState(IsPaired ? PcConnectionState.Error : PcConnectionState.Unpaired, $"Pairing failed: {ex.Message}");
            AppendLog("ERROR", "Pairing", $"Pairing failed: {ex.Message}");
            NotifyStateChanged();
            return new PairingResult(false, ex.Message, DeviceId);
        }
    }

    public void UnpairLocal()
    {
        _credentialProtector.ClearToken();
        _stateStore.Update(state =>
        {
            state.PairedAtUtc = null;
            state.FullDeviceAccess = false;
            _cachedToken = null;
        });

        SetConnectionState(PcConnectionState.Unpaired, "Local pairing credential cleared. Device ID is preserved.");
        AppendLog("WARN", "Pairing", "Cleared local pairing credential (device identity preserved).");
        NotifyStateChanged();
    }

    public void UpdateToolSettings(
        string? codexExecutablePath,
        string? antigravityExecutablePath,
        int? pollIntervalSeconds = null,
        string? displayName = null,
        string? speechCliCommand = null)
    {
        _stateStore.Update(state =>
        {
            if (!string.IsNullOrWhiteSpace(codexExecutablePath))
            {
                state.CodexExecutablePath = codexExecutablePath.Trim();
            }

            if (!string.IsNullOrWhiteSpace(antigravityExecutablePath))
            {
                state.AntigravityExecutablePath = antigravityExecutablePath.Trim();
            }

            if (speechCliCommand is not null)
            {
                state.SpeechCliCommand = string.IsNullOrWhiteSpace(speechCliCommand) ? null : speechCliCommand.Trim();
            }

            if (pollIntervalSeconds is int interval && interval >= 1 && interval <= 60)
            {
                state.PollIntervalSeconds = interval;
            }

            if (!string.IsNullOrWhiteSpace(displayName) && displayName.Trim().Length <= 128)
            {
                state.DisplayName = displayName.Trim();
            }
        });

        AppendLog("INFO", "Config", "Updated local tool/polling settings.");
        NotifyStateChanged();
    }

    public AuthorizedWorkspace AddWorkspace(
        string absolutePath,
        string displayName,
        string provider,
        bool allowRemoteControl = true,
        string? workspaceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        string trimmedPath = absolutePath.Trim();
        if (!Path.IsPathFullyQualified(trimmedPath))
        {
            throw new ArgumentException("Workspace path must be an explicit absolute directory path.", nameof(absolutePath));
        }

        string fullPath = Path.GetFullPath(trimmedPath);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Workspace directory does not exist: '{fullPath}'.");
        }

        AuthorizedWorkspace entry = CreateWorkspace(fullPath, displayName, provider, allowRemoteControl, workspaceId);
        if (FullDeviceWorkspace.IsReservedId(entry.WorkspaceId))
        {
            throw new ArgumentException("This workspace ID is reserved for full-device access.", nameof(workspaceId));
        }
        AuthorizedWorkspace created = _stateStore.Update(state =>
        {
            if (state.Workspaces.Any(w => string.Equals(w.WorkspaceId, entry.WorkspaceId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Workspace ID '{entry.WorkspaceId}' already exists.");
            }

            state.Workspaces.Add(entry);
            return entry.Clone();
        });

        AppendLog("INFO", "Workspace", $"Authorized workspace '{created.DisplayName}' ({created.WorkspaceId}, provider={created.Provider}).");
        NotifyStateChanged();

        if (IsPaired)
        {
            _ = TryUploadSnapshotSilentlyAsync(CancellationToken.None);
        }

        return created;
    }

    public async Task<bool> AuthorizeDetectedCodexWorkspaceAsync(string path, CancellationToken cancellationToken = default)
    {
        string? detectedPath = GetDetectedCodexWorkspacePaths().FirstOrDefault(directory =>
            DesktopSessionMonitor.PathsMatch(directory, path) && IsQuickWorkspaceCandidate(directory));
        if (detectedPath is null)
        {
            throw new InvalidOperationException("无法找到所选的 Codex 项目目录，请重新选择。");
        }

        _stateStore.UpdateWorkspaces(workspaces =>
        {
            AuthorizedWorkspace? existing = workspaces
                .Where(w => w.Provider == ProviderNames.Codex && DesktopSessionMonitor.PathsMatch(w.AbsolutePath, detectedPath))
                .OrderByDescending(w => w.AllowRemoteControl)
                .FirstOrDefault();
            if (existing is null)
            {
                workspaces.Add(CreateWorkspace(detectedPath, string.Empty, ProviderNames.Codex, allowRemoteControl: true));
            }
            else
            {
                existing.AllowRemoteControl = true;
            }
        });
        AppendLog("INFO", "Workspace", $"Authorized Codex directory '{detectedPath}'.");
        NotifyStateChanged();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await TryUploadSnapshotSilentlyAsync(deadline.Token).ConfigureAwait(false);
    }

    private static AuthorizedWorkspace CreateWorkspace(string fullPath, string displayName, string provider,
        bool allowRemoteControl, string? workspaceId = null)
    {
        string name = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath))
            : displayName.Trim();
        return new AuthorizedWorkspace
        {
            WorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? $"ws-{Guid.NewGuid():N}"[..15] : workspaceId.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(name) ? fullPath : name,
            AbsolutePath = fullPath,
            Provider = ProviderNames.Normalize(provider),
            AllowRemoteControl = allowRemoteControl,
            AddedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public bool RemoveWorkspace(string workspaceId)
    {
        bool removed = _stateStore.Update(state =>
        {
            int count = state.Workspaces.RemoveAll(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.Ordinal));
            return count > 0;
        });

        if (removed)
        {
            AppendLog("INFO", "Workspace", $"Removed workspace '{workspaceId}'.");
            NotifyStateChanged();
            if (IsPaired)
            {
                _ = TryUploadSnapshotSilentlyAsync(CancellationToken.None);
            }
        }

        return removed;
    }

    public bool SetWorkspaceRemoteControl(string workspaceId, bool allowRemoteControl)
    {
        bool updated = _stateStore.Update(state =>
        {
            AuthorizedWorkspace? ws = state.Workspaces
                .FirstOrDefault(w => string.Equals(w.WorkspaceId, workspaceId, StringComparison.Ordinal));
            if (ws is null)
            {
                return false;
            }

            ws.AllowRemoteControl = allowRemoteControl;
            return true;
        });

        if (updated)
        {
            AppendLog("INFO", "Workspace", $"Workspace '{workspaceId}' remote control set to {allowRemoteControl}.");
            NotifyStateChanged();
            if (IsPaired)
            {
                _ = TryUploadSnapshotSilentlyAsync(CancellationToken.None);
            }
        }

        return updated;
    }

    public void SetRemoteCommandsPaused(bool paused)
    {
        _stateStore.Update(state => state.RemoteCommandsPaused = paused);
        AppendLog("INFO", "Runtime", paused ? "Remote command execution paused." : "Remote command execution resumed.");
        if (paused && IsPaired)
        {
            SetConnectionState(PcConnectionState.Paused, "Remote commands are paused (snapshots still sync if background loop is active).");
        }
        NotifyStateChanged();
    }

    public async Task<bool> SetFullDeviceAccessAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (enabled)
        {
            Directory.CreateDirectory(ManagedWorkspaceDirectory);
        }
        _stateStore.SetFullDeviceAccess(enabled);
        AppendLog("INFO", "Workspace", enabled ? "Full access enabled for the paired account." : "Full access disabled.");
        NotifyStateChanged();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        return await TryUploadSnapshotSilentlyAsync(deadline.Token).ConfigureAwait(false);
    }

    public void StartBackgroundLoop()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_statusLock)
        {
            if (_loopTask is not null && !_loopTask.IsCompleted)
            {
                return;
            }

            _loopCts = new CancellationTokenSource();
            CancellationToken token = _loopCts.Token;
            _loopTask = Task.Run(() => RunBackgroundLoopAsync(token), token);
        }

        AppendLog("INFO", "Runtime", "Started background sync and command polling loop.");
        NotifyStateChanged();
    }

    public async Task StopBackgroundLoopAsync()
    {
        CancellationTokenSource? cts;
        Task? task;

        lock (_statusLock)
        {
            cts = _loopCts;
            task = _loopTask;
            _loopCts = null;
            _loopTask = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancel race.
            }
        }

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
            catch (Exception ex)
            {
                AppendLog("WARN", "Runtime", $"Background loop ended with error: {ex.Message}");
            }
        }

        cts?.Dispose();

        if (IsPaired)
        {
            SetConnectionState(PcConnectionState.Idle, "Background sync loop stopped.");
        }

        AppendLog("INFO", "Runtime", "Stopped background sync loop.");
        NotifyStateChanged();
    }

    /// <summary>
    /// Refreshes local conversations and publishes a full snapshot, then checks for commands.
    /// </summary>
    public async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        SyncTarget? target = GetSyncTarget();
        if (target is null)
        {
            SetConnectionState(PcConnectionState.Unpaired, "请先配对服务器。");
            NotifyStateChanged();
            return;
        }

        try
        {
            await RefreshAndPublishAsync(target, forceSnapshot: true, cancellationToken).ConfigureAwait(false);
            await PollAndProcessCommandsAsync(target, waitForChange: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ReportSyncFailure(target, ex);
        }
    }

    private SyncTarget? GetSyncTarget() => _stateStore.Read<SyncTarget?>(state =>
        !string.IsNullOrWhiteSpace(state.ServerBaseUrl) && !string.IsNullOrWhiteSpace(_cachedToken)
            ? new SyncTarget(state.ServerBaseUrl, _cachedToken)
            : null);

    public async Task<bool> RefreshSnapshotNowAsync(CancellationToken cancellationToken = default)
    {
        if (GetSyncTarget() is not { } target) return false;
        try
        {
            return await RefreshAndPublishAsync(target, forceSnapshot: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ReportSyncFailure(target, ex);
            return false;
        }
    }

    private async Task<bool> RefreshAndPublishAsync(SyncTarget target, bool forceSnapshot, CancellationToken cancellationToken)
    {
        await _syncCycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = _stateStore.Read(state =>
                (state.CodexExecutablePath, state.AntigravityExecutablePath, state.FullDeviceAccess));
            await _desktopSessionMonitor.RefreshAsync(settings.CodexExecutablePath, settings.AntigravityExecutablePath,
                settings.FullDeviceAccess, cancellationToken).ConfigureAwait(false);
            bool published = await UploadSnapshotCoreAsync(target, cancellationToken,
                forceSnapshot: forceSnapshot).ConfigureAwait(false);
            if (published) MarkReachable(target);
            NotifyStateChanged();
            return published;
        }
        finally
        {
            _syncCycleGate.Release();
        }
    }

    private async Task PollAndProcessCommandsAsync(SyncTarget target, bool waitForChange, CancellationToken cancellationToken)
    {
        if (!await _commandCycleGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            if (target != GetSyncTarget()) return;
            await _commandEngine.RetryPendingReportsAsync(target.Url, target.Token, cancellationToken).ConfigureAwait(false);
            if (_stateStore.Read(s => s.RemoteCommandsPaused)) return;

            ListPcCommandsResponse pending = await _apiClient.GetPendingCommandsAsync(target.Url, target.Token,
                cancellationToken, waitForChange).ConfigureAwait(false);
            if (target != GetSyncTarget()) return;

            DateTimeOffset now = DateTimeOffset.UtcNow;
            lock (_statusLock)
            {
                _lastCommandPollUtc = now;
                _lastSuccessfulSyncUtc = now;
            }

            MarkReachable(target);
            NotifyStateChanged();

            var deferredSessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (PcCommandDto command in pending.Commands)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (target != GetSyncTarget() || _stateStore.Read(state => state.RemoteCommandsPaused)) break;
                if (deferredSessions.Contains(command.SessionId))
                {
                    await _commandEngine.ReportDesktopWaitAsync(target.Url, target.Token, command, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                bool handled = await _commandEngine.ProcessCommandAsync(target.Url, target.Token, DeviceId, command,
                    cancellationToken).ConfigureAwait(false);
                if (!handled) deferredSessions.Add(command.SessionId);
                NotifyStateChanged();
            }
        }
        finally
        {
            _commandCycleGate.Release();
        }
    }

    private void MarkReachable(SyncTarget target)
    {
        if (target != GetSyncTarget()) return;
        bool paused = _stateStore.Read(s => s.RemoteCommandsPaused);
        SetConnectionState(paused ? PcConnectionState.Paused : PcConnectionState.Connected,
            paused ? "已连接。远程指令已暂停，仍会同步状态。" : "已连接。手机可以查看此电脑的对话和任务。");
    }

    private void ReportSyncFailure(SyncTarget target, Exception error)
    {
        if (target != GetSyncTarget()) return;
        bool rejected = error is ServerApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
        SetConnectionState(rejected ? PcConnectionState.Error : PcConnectionState.Reconnecting,
            rejected ? "服务器拒绝了此设备。请检查手机端的配对状态。" : "暂时无法连接服务器，正在自动重试。");
        AppendLog(rejected ? "ERROR" : "WARN", "Sync", error.Message);
        NotifyStateChanged();
    }

    public string ManagedWorkspaceDirectory => Path.Combine(StateDirectory, ManagedWorkspaceFolderName);

    public async Task<ToolDiscoverySnapshot> DiscoverToolsAsync(
        bool createDefaultWorkspacesIfEmpty = true,
        string? workspacePath = null,
        CancellationToken cancellationToken = default)
    {
        await _discoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_statusLock)
            {
                _toolDiscovery = _toolDiscovery with { IsDiscovering = true };
            }
            NotifyStateChanged();

            (string codexExe, string agyExe, string fallbackWorkspace) = _stateStore.Read(s =>
                (s.CodexExecutablePath,
                 s.AntigravityExecutablePath,
                 s.Workspaces.FirstOrDefault(w => Directory.Exists(w.AbsolutePath))?.AbsolutePath ?? StateDirectory));

            string targetWorkspace = string.IsNullOrWhiteSpace(workspacePath) ? fallbackWorkspace : workspacePath.Trim();
            AppendLog("INFO", "Discovery", $"Starting automatic tool discovery in '{targetWorkspace}'.");

            ToolDiscoverySnapshot snapshot = await _toolDiscoveryService
                .DiscoverAllAsync(targetWorkspace, codexExe, agyExe, cancellationToken)
                .ConfigureAwait(false);

            ApplyDiscoveredExecutablePaths(snapshot);

            DefaultWorkspaceSyncResult? workspaceSync = null;
            if (createDefaultWorkspacesIfEmpty)
            {
                workspaceSync = EnsureDefaultWorkspacesForAvailableTools(snapshot);
            }

            lock (_statusLock)
            {
                _toolDiscovery = snapshot;
            }

            AppendLog("INFO", "Discovery", snapshot.Summary);
            NotifyStateChanged();

            if (IsPaired && workspaceSync is { AddedWorkspaces.Count: > 0 })
            {
                await TryUploadSnapshotSilentlyAsync(cancellationToken).ConfigureAwait(false);
            }

            return snapshot;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_statusLock)
            {
                _toolDiscovery = _toolDiscovery with { IsDiscovering = false };
            }
            NotifyStateChanged();
            throw;
        }
        catch (Exception ex)
        {
            AppendLog("WARN", "Discovery", $"Tool discovery failed: {ex.Message}");
            lock (_statusLock)
            {
                _toolDiscovery = _toolDiscovery with
                {
                    IsDiscovering = false,
                    Summary = $"自动识别异常: {ex.Message}"
                };
            }
            NotifyStateChanged();
            return _toolDiscovery;
        }
        finally
        {
            _discoveryGate.Release();
        }
    }

    public async Task<AdapterProbeSummary> ProbeAdaptersAsync(
        string? workspacePath = null,
        CancellationToken cancellationToken = default)
    {
        ToolDiscoverySnapshot discovery = await DiscoverToolsAsync(
            createDefaultWorkspacesIfEmpty: false,
            workspacePath: workspacePath,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        List<AdapterProbeResult> results = discovery.AllTools
            .Select(tool => tool.ProtocolProbeResult ?? BuildFallbackProbeResult(tool, discovery.ProbeWorkspacePath))
            .ToList();

        return new AdapterProbeSummary(
            ProbedAtUtc: discovery.ProbedAtUtc,
            WorkspacePath: discovery.ProbeWorkspacePath,
            Results: results,
            Summary: discovery.Summary);
    }

    private void ApplyDiscoveredExecutablePaths(ToolDiscoverySnapshot snapshot)
    {
        bool changed = _stateStore.Update(state =>
        {
            bool updated = false;

            if (snapshot.Codex.Status == ToolIntegrationStatus.Ready &&
                !string.IsNullOrWhiteSpace(snapshot.Codex.CliExecutablePath) &&
                ShouldAdoptDiscoveredExecutable(state.CodexExecutablePath, "codex", snapshot.Codex.CliExecutablePath))
            {
                state.CodexExecutablePath = snapshot.Codex.CliExecutablePath;
                updated = true;
            }

            if (snapshot.Antigravity.Status == ToolIntegrationStatus.Ready &&
                !string.IsNullOrWhiteSpace(snapshot.Antigravity.CliExecutablePath) &&
                ShouldAdoptDiscoveredExecutable(state.AntigravityExecutablePath, "agy", snapshot.Antigravity.CliExecutablePath))
            {
                state.AntigravityExecutablePath = snapshot.Antigravity.CliExecutablePath;
                updated = true;
            }

            return updated;
        });

        if (changed)
        {
            AppendLog("INFO", "Discovery", "Adopted discovered CLI executable path(s) into local configuration.");
        }
    }

    private static bool ShouldAdoptDiscoveredExecutable(string? currentConfigured, string defaultName, string discoveredPath)
    {
        if (string.IsNullOrWhiteSpace(currentConfigured))
        {
            return true;
        }

        string trimmed = currentConfigured.Trim();
        if (string.Equals(trimmed, defaultName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        bool isExplicitPath =
            trimmed.Contains(Path.DirectorySeparatorChar) ||
            trimmed.Contains(Path.AltDirectorySeparatorChar) ||
            Path.IsPathRooted(trimmed);

        if (isExplicitPath && !File.Exists(trimmed))
        {
            return true;
        }

        return false;
    }

    private DefaultWorkspaceSyncResult EnsureDefaultWorkspacesForAvailableTools(ToolDiscoverySnapshot snapshot)
    {
        string managedDir = ManagedWorkspaceDirectory;
        List<ToolDetectionResult> readyTools = snapshot.AllTools
            .Where(t => t.Status == ToolIntegrationStatus.Ready)
            .ToList();

        if (readyTools.Count == 0)
        {
            return new DefaultWorkspaceSyncResult(managedDir, Array.Empty<AuthorizedWorkspace>(), SkippedBecauseCustomWorkspacesExist: false);
        }

        DefaultWorkspaceSyncResult result = _stateStore.Update(state =>
        {
            // Keep existing user-configured workspaces untouched.
            if (state.Workspaces.Any(w => !IsDefaultManagedWorkspace(w)))
            {
                return new DefaultWorkspaceSyncResult(managedDir, Array.Empty<AuthorizedWorkspace>(), SkippedBecauseCustomWorkspacesExist: true);
            }

            string normalizedManagedDir = Path.GetFullPath(managedDir);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            var added = new List<AuthorizedWorkspace>();

            foreach (ToolDetectionResult tool in readyTools)
            {
                string defaultWorkspaceId = tool.Provider == ProviderNames.Codex
                    ? DefaultCodexWorkspaceId
                    : DefaultAntigravityWorkspaceId;

                bool alreadyExists = state.Workspaces.Any(w =>
                    string.Equals(w.WorkspaceId, defaultWorkspaceId, StringComparison.Ordinal) ||
                    (string.Equals(w.Provider, tool.Provider, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(NormalizePathSafe(w.AbsolutePath), normalizedManagedDir, pathComparison)));

                if (alreadyExists)
                {
                    continue;
                }

                Directory.CreateDirectory(normalizedManagedDir);

                var entry = new AuthorizedWorkspace
                {
                    WorkspaceId = defaultWorkspaceId,
                    DisplayName = $"默认工作区 ({tool.DisplayName})",
                    AbsolutePath = normalizedManagedDir,
                    Provider = tool.Provider,
                    AllowRemoteControl = true,
                    IsAutoManagedDefault = true,
                    AddedAtUtc = DateTimeOffset.UtcNow
                };

                state.Workspaces.Add(entry);
                added.Add(entry.Clone());
            }

            return new DefaultWorkspaceSyncResult(normalizedManagedDir, added, SkippedBecauseCustomWorkspacesExist: false);
        });

        foreach (AuthorizedWorkspace ws in result.AddedWorkspaces)
        {
            AppendLog("INFO", "Workspace",
                $"Created isolated default workspace '{ws.DisplayName}' ({ws.WorkspaceId}, provider={ws.Provider}) at '{ws.AbsolutePath}'.");
        }

        return result;
    }

    private static bool IsDefaultManagedWorkspace(AuthorizedWorkspace workspace) =>
        workspace.IsAutoManagedDefault ||
        string.Equals(workspace.WorkspaceId, DefaultCodexWorkspaceId, StringComparison.Ordinal) ||
        string.Equals(workspace.WorkspaceId, DefaultAntigravityWorkspaceId, StringComparison.Ordinal);

    private static string NormalizePathSafe(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static AdapterProbeResult BuildFallbackProbeResult(ToolDetectionResult tool, string workspacePath)
    {
        AgentProviderKind kind = ProviderNames.ToProviderKind(tool.Provider);
        string defaultCmd = tool.Provider == ProviderNames.Codex ? "codex" : "agy";
        return new AdapterProbeResult(
            Provider: kind,
            Availability: AdapterAvailabilityStatus.ExecutableNotFound,
            Summary: tool.Summary,
            RemediationHint: tool.RemediationHint,
            Capabilities: null,
            Process: new ProcessDiagnosticSnapshot(
                ProcessId: null,
                ConfiguredExecutable: tool.CliExecutablePath ?? defaultCmd,
                ResolvedExecutablePath: null,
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
                Summary: tool.NativeSessionNote,
                EvidenceNotes: Array.Empty<string>(),
                CapturedAtUtc: tool.ProbedAtUtc),
            ErrorDetail: tool.Summary,
            ProbedAtUtc: tool.ProbedAtUtc);
    }

    public async Task<bool> ResolvePendingCommandAsync(
        string commandId,
        bool markCompleted,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        string? serverUrl = _stateStore.Read(s => s.ServerBaseUrl);
        bool resolved = await _commandEngine
            .ResolvePendingConfirmationAsync(serverUrl, _cachedToken, commandId, markCompleted, note, cancellationToken)
            .ConfigureAwait(false);

        if (resolved)
        {
            AppendLog("INFO", "Recovery", $"Manually resolved pending command '{commandId}' as {(markCompleted ? "completed" : "failed")}.");
            NotifyStateChanged();
        }

        return resolved;
    }

    public async Task<bool> InterruptSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        bool interrupted = await _adapterHost.InterruptSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (interrupted)
        {
            AppendLog("INFO", "Adapter", $"Sent interrupt/cancel signal to session '{sessionId}'.");
            NotifyStateChanged();
        }

        return interrupted;
    }

    private Task RunBackgroundLoopAsync(CancellationToken cancellationToken)
    {
        var firstSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return Task.WhenAll(
            RunSnapshotLoopAsync(firstSnapshot, cancellationToken),
            RunHeartbeatLoopAsync(firstSnapshot.Task, cancellationToken),
            RunCommandLoopAsync(firstSnapshot.Task, cancellationToken),
            RunConversationHistoryAsync(firstSnapshot.Task, cancellationToken),
            RunSpeechTranscriptionLoopAsync(firstSnapshot.Task, cancellationToken));
    }

    private async Task RunSnapshotLoopAsync(TaskCompletionSource firstSnapshot, CancellationToken cancellationToken)
    {
        int failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            if (GetSyncTarget() is { } target)
            {
                try
                {
                    await RefreshAndPublishAsync(target, forceSnapshot: !firstSnapshot.Task.IsCompleted,
                        cancellationToken).ConfigureAwait(false);
                    firstSnapshot.TrySetResult();
                    failures = 0;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    failures++;
                    ReportSyncFailure(target, ex);
                }
            }

            int period = _stateStore.Read(s => Math.Clamp(s.PollIntervalSeconds, 1, 60));
            await WaitForNextPollAsync(started, period, failures, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunCommandLoopAsync(Task firstSnapshot, CancellationToken cancellationToken)
    {
        await firstSnapshot.WaitAsync(cancellationToken).ConfigureAwait(false);
        int failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            if (GetSyncTarget() is { } target)
            {
                try
                {
                    await PollAndProcessCommandsAsync(target, waitForChange: true, cancellationToken).ConfigureAwait(false);
                    failures = 0;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    failures++;
                    ReportSyncFailure(target, ex);
                }
            }

            int period = _stateStore.Read(s => Math.Clamp(s.PollIntervalSeconds, 1, 60));
            await WaitForNextPollAsync(started, period, failures, cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task WaitForNextPollAsync(long started, int period, int failures, CancellationToken cancellationToken)
    {
        TimeSpan delay = failures > 0
            ? TimeSpan.FromMilliseconds(Math.Max(period * 1000, 1000 << Math.Min(failures, 3)) + Random.Shared.Next(250))
            : TimeSpan.FromSeconds(period) - Stopwatch.GetElapsedTime(started);
        return delay > TimeSpan.Zero ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;
    }

    private async Task RunHeartbeatLoopAsync(Task firstSnapshot, CancellationToken cancellationToken)
    {
        await firstSnapshot.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(HeartbeatCheckInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (GetSyncTarget() is not { } target || !IsHeartbeatDue()) continue;

            try
            {
                if (await UploadSnapshotCoreAsync(target, cancellationToken, onlyIfHeartbeatDue: true)
                    .ConfigureAwait(false))
                {
                    MarkReachable(target);
                    NotifyStateChanged();
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                ReportSyncFailure(target, ex);
            }
        }
    }

    public async Task<ConversationPage> ReadLocalConversationAsync(string sessionId, string? cursor,
        CancellationToken cancellationToken = default)
    {
        var (session, scope, _) = FindHistorySession(sessionId);
        if (session is null) return new("unavailable", []);
        var (page, _) = await ReadConversationWithMediaAsync(session, scope, cursor, cancellationToken).ConfigureAwait(false);
        return page;
    }

    public IReadOnlyList<string> GetLocalConversationAttachments(string sessionId, ConversationPage page)
    {
        var (_, scope, _) = FindHistorySession(sessionId);
        if (scope is null) return [];
        return page.Messages.SelectMany(m => ResultMediaUploader.ReadAttachments(scope, m.Text))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Take(24).ToArray();
    }

    private (ManagedSessionRecord? Session, MediaAccessScope? Scope, bool Authorized) FindHistorySession(string sessionId) =>
        _stateStore.Read<(ManagedSessionRecord?, MediaAccessScope?, bool)>(state =>
        {
            ManagedSessionRecord? session = state.Sessions.FirstOrDefault(s => s.SessionId == sessionId) ??
                _desktopSessionMonitor.Sessions.FirstOrDefault(s => s.SessionId == sessionId);
            if (session is null || _desktopSessionMonitor.IsArchivedSession(session))
                return (null, null, false);

            string workspaceId = ResolveSessionWorkspaceId(session, state,
                DesktopSessionMonitor.IsDesktopSession(session.SessionId)
                    ? _desktopSessionMonitor.FindResumableSession(session.SessionId)
                    : null);
            AuthorizedWorkspace? workspace = state.Workspaces.FirstOrDefault(w => w.WorkspaceId == workspaceId);
            string? directory = session.NativeWorkspacePath;
            if (!Directory.Exists(directory)) directory = workspace?.AbsolutePath;
            string? brainDir = ResultMediaUploader.ResolveAntigravityBrainDir(session.SessionId, session.Provider, session.NativeSessionId);
            bool authorized = state.FullDeviceAccess || workspace?.AllowRemoteControl == true;
            var scope = new MediaAccessScope(
                PrimaryWorkspaceDir: Directory.Exists(directory) ? directory : null,
                AntigravityBrainDir: brainDir,
                AllowExplicitExternalFiles: state.FullDeviceAccess);
            return (session.Clone(), scope, authorized);
        });

    private async Task<(ConversationPage Page, IReadOnlyList<ResolvedMediaFile> PendingMedia)> ReadConversationWithMediaAsync(
        ManagedSessionRecord session,
        MediaAccessScope? scope,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var pendingMedia = new List<ResolvedMediaFile>();
        string sourceId = "history:" + session.SessionId;
        ConversationPage rawPage = new("unavailable", []);

        if (session.NativeSessionId is { } id)
        {
            try
            {
                if (session.Provider == ProviderNames.Antigravity && Guid.TryParse(id, out Guid conversationId))
                {
                    rawPage = await AntigravityConversationHistory.ReadAsync(
                        conversationId, session.UseAntigravityDesktopStorage, cursor, cancellationToken).ConfigureAwait(false);
                    if (rawPage.Status == "ready" && scope is not null)
                    {
                        var enriched = new List<ConversationMessage>(rawPage.Messages.Count);
                        foreach (ConversationMessage msg in rawPage.Messages)
                        {
                            enriched.Add(msg.Blocks?.Any(b => b.Kind == "markdown") == true
                                ? AttachMediaBlocks(msg, scope, sourceId, extraPaths: null, pendingMedia)
                                : msg);
                        }
                        if (cursor is null)
                        {
                            var known = pendingMedia.Select(f => f.FullPath).ToHashSet(
                                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                            var artifacts = ResultMediaUploader.ReadSessionArtifacts(scope).Where(path => !known.Contains(path)).ToArray();
                            if (artifacts.Length > 0)
                            {
                                var gallery = new ConversationMessage("arc-session-artifacts", "assistant", "本次对话的附件");
                                var bound = AttachMediaBlocks(gallery, scope, sourceId, artifacts, pendingMedia);
                                if (bound.Blocks is not null) enriched.Add(bound);
                            }
                        }
                        rawPage = rawPage with { Messages = enriched };
                    }
                }
                else if (session.Provider == ProviderNames.Codex && _desktopSessionMonitor.LocalCodex is { } codex)
                {
                    var (messages, next) = await codex.ReadLocalChatPageAsync(id, cursor, cancellationToken).ConfigureAwait(false);
                    var mapped = new List<ConversationMessage>(messages.Count);
                    foreach (AgentAdapters.Codex.CodexChatMessage m in messages)
                    {
                        IReadOnlyList<ContentBlock>? blocks = m.Blocks?.Select(b => new ContentBlock(
                            Kind: b.Kind,
                            Text: b.Text,
                            Title: b.Title,
                            Status: b.Status,
                            Language: b.Language,
                            Command: b.Command,
                            ExitCode: b.ExitCode,
                            Output: b.Output,
                            Diff: b.Diff,
                            Additions: b.Additions,
                            Deletions: b.Deletions)).ToList();

                        var message = new ConversationMessage(
                            Id: m.Id,
                            Role: m.Role,
                            Text: m.Text,
                            TimestampUtc: m.TimestampUtc,
                            Status: m.Status,
                            Blocks: blocks);

                        if (scope is not null)
                        {
                            message = AttachMediaBlocks(message, scope, sourceId, m.LocalMediaPaths, pendingMedia);
                        }
                        mapped.Add(message);
                    }
                    rawPage = new("ready", mapped, next);
                }
            }
            catch (Exception ex) when (ex is AdapterException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
            {
                AppendLog("WARN", "History", $"Could not read conversation history ({ex.GetType().Name}).");
            }
        }

        // Merge in-progress live turn steps when viewing the latest page so the phone sees real-time activity.
        if (cursor is null && _adapterHost.GetLiveTurnMessage(session.SessionId) is { } liveMessage)
        {
            List<ConversationMessage> combined = rawPage.Status == "ready"
                ? rawPage.Messages.ToList()
                : [];
            if (combined.All(m => m.Id != liveMessage.Id))
            {
                combined.Add(liveMessage);
            }
            rawPage = new("ready", combined, rawPage.NextCursor);
        }

        return (rawPage, pendingMedia);
    }

    private ConversationMessage AttachMediaBlocks(
        ConversationMessage message,
        MediaAccessScope scope,
        string sourceId,
        IReadOnlyList<string>? extraPaths,
        List<ResolvedMediaFile> pendingMedia)
    {
        var (refs, files) = _historyMediaUploader.BuildBindings(scope, sourceId, message.Text, extraPaths);
        if (refs.Count == 0) return message;

        pendingMedia.AddRange(files);
        List<ContentBlock> blocks = message.Blocks is { Count: > 0 }
            ? message.Blocks.ToList()
            : [new ContentBlock("markdown", Text: message.Text)];
        foreach (MediaBlockRef mediaRef in refs)
        {
            blocks.Add(new ContentBlock("media", Media: mediaRef));
        }
        return message with { Blocks = blocks };
    }

    private sealed record HistoryMediaWork(string ServerUrl, string Token, string SessionId, IReadOnlyList<ResolvedMediaFile> Files);

    private Task RunConversationHistoryAsync(Task firstSnapshot, CancellationToken cancellationToken) =>
        Task.WhenAll(RunConversationReadsAsync(firstSnapshot, _mediaUploads.Writer, cancellationToken),
            RunHistoryMediaAsync(_mediaUploads.Reader, cancellationToken));

    private Task QueueResultMediaAsync(string url, string token, PcCommandDto command, AuthorizedWorkspace workspace,
        string resultText, CancellationToken cancellationToken)
    {
        var scope = new MediaAccessScope(workspace.AbsolutePath,
            ResultMediaUploader.ResolveAntigravityBrainDir(command.SessionId, workspace.Provider),
            workspace.UseFullDeviceAccess);
        var (_, files) = _historyMediaUploader.BuildBindings(scope, "history:" + command.SessionId, resultText);
        if (files.Count == 0) return Task.CompletedTask;
        if (IsBackgroundLoopRunning && _mediaUploads.Writer.TryWrite(new(url, token, command.SessionId, files)))
            return Task.CompletedTask;

        // CLI sync-once has no background reader.
        return _historyMediaUploader.UploadResolvedFilesAsync(url, token, command.SessionId, files, cancellationToken);
    }

    private async Task RunHistoryMediaAsync(ChannelReader<HistoryMediaWork> reader, CancellationToken cancellationToken)
    {
        await foreach (HistoryMediaWork work in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            var (_, scope, authorized) = FindHistorySession(work.SessionId);
            if (!authorized || scope is null || work.Files.Count == 0 || work.Token != _cachedToken ||
                work.ServerUrl != _stateStore.Read(s => s.ServerBaseUrl)) continue;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(12));
            try
            {
                // Recheck access after queueing in case a workspace was revoked or a path replaced.
                var allowed = work.Files.Where(file => ResultMediaUploader.IsStillAuthorized(scope, file)).ToArray();
                await _historyMediaUploader.UploadResolvedFilesAsync(work.ServerUrl, work.Token, work.SessionId, allowed, deadline.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                AppendLog("WARN", "Media", $"Could not sync conversation attachments ({ex.GetType().Name}).");
            }
        }
    }

    private async Task RunConversationReadsAsync(Task firstSnapshot, ChannelWriter<HistoryMediaWork> media,
        CancellationToken cancellationToken)
    {
        await firstSnapshot.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        DateTimeOffset nextPoll = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (GetSyncTarget() is not { } target || DateTimeOffset.UtcNow < nextPoll) continue;

            try
            {
                ConversationReadRequest? work = await _apiClient.TakeConversationReadAsync(target.Url, target.Token,
                    cancellationToken, waitForChange: true)
                    .ConfigureAwait(false);
                if (work is null || target != GetSyncTarget()) continue;

                var (session, scope, authorized) = FindHistorySession(work.SessionId);
                ConversationPage page;
                IReadOnlyList<ResolvedMediaFile> pendingMedia = [];
                if (!authorized || session is null)
                {
                    page = new("unavailable", []);
                }
                else
                {
                    (page, pendingMedia) = await ReadConversationWithMediaAsync(session, scope, work.Cursor, cancellationToken)
                        .ConfigureAwait(false);
                }

                ConversationMessage[] messages = page.Messages.TakeLast(96).ToArray();
                page = page with { Messages = LimitPhoneHistoryPage(messages) };
                await _apiClient.SubmitConversationReadAsync(target.Url, target.Token, work.RequestId, page, cancellationToken)
                    .ConfigureAwait(false);

                if (pendingMedia.Count > 0)
                {
                    ResolvedMediaFile[] deduped = pendingMedia.DistinctBy(f => f.MediaId).ToArray();
                    if (!media.TryWrite(new HistoryMediaWork(target.Url, target.Token, work.SessionId, deduped)))
                        AppendLog("WARN", "Media", "Media queue is full. Refresh the conversation to retry.");
                }
            }
            catch (ServerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                nextPoll = DateTimeOffset.UtcNow.AddSeconds(20);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                nextPoll = DateTimeOffset.UtcNow.AddSeconds(8);
                AppendLog("WARN", "History", $"Conversation synchronization will retry ({ex.GetType().Name}).");
            }
        }
    }

    private async Task RunSpeechTranscriptionLoopAsync(Task firstSnapshot, CancellationToken cancellationToken)
    {
        await firstSnapshot.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        DateTimeOffset nextPoll = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (GetSyncTarget() is not { } target || DateTimeOffset.UtcNow < nextPoll) continue;

            try
            {
                SpeechReadRequest? work = await _apiClient.TakeSpeechRequestAsync(
                    target.Url, target.Token, cancellationToken, waitForChange: true).ConfigureAwait(false);
                if (work is null || target != GetSyncTarget()) continue;

                byte[] audioBytes = await _apiClient.GetSpeechAudioAsync(
                    target.Url, target.Token, work.RequestId, cancellationToken).ConfigureAwait(false);
                string? speechCmd = _stateStore.Read(s => s.SpeechCliCommand);
                SpeechTranscribeResult result = await _speechTranscriber.TranscribeAsync(
                    audioBytes, work.ContentType, work.Language, speechCmd, cancellationToken).ConfigureAwait(false);
                await _apiClient.SubmitSpeechResultAsync(
                    target.Url, target.Token, work.RequestId, result, cancellationToken).ConfigureAwait(false);
            }
            catch (ServerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                // Older server does not support PC speech transcription relay yet.
                nextPoll = DateTimeOffset.UtcNow.AddSeconds(30);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                nextPoll = DateTimeOffset.UtcNow.AddSeconds(6);
                AppendLog("WARN", "Speech", $"Speech transcription relay will retry ({ex.GetType().Name}).");
            }
        }
    }

    private static ConversationMessage[] LimitPhoneHistoryPage(ConversationMessage[] messages)
    {
        const string suffix = "\n…（完整内容请在电脑端查看）";
        int remaining = 180_000;
        int limit = 40_000;
        int count = Math.Max(1, messages.Length);
        foreach (int length in messages.Select(m => m.Text.Length).Order())
        {
            int available = remaining / count;
            if (length > available)
            {
                limit = Math.Min(limit, Math.Max(512, available));
                break;
            }
            remaining -= length;
            count = Math.Max(1, count - 1);
        }

        int blockBudget = 320_000;
        var bounded = new ConversationMessage[messages.Length];
        for (int i = messages.Length - 1; i >= 0; i--)
        {
            ConversationMessage m = messages[i];
            string clippedText = ClipString(m.Text, limit, suffix);
            IReadOnlyList<ContentBlock>? clippedBlocks = null;
            if (m.Blocks is { Count: > 0 })
            {
                var list = new List<ContentBlock>(Math.Min(m.Blocks.Count, 64));
                // Long tool runs must not push the final response and its attachments off the page.
                if (m.Blocks.Count > 64)
                    list.Add(new ContentBlock("notice", Text: $"已折叠较早的 {m.Blocks.Count - 63} 个执行片段，完整记录可在电脑查看。"));
                foreach (ContentBlock b in m.Blocks.TakeLast(m.Blocks.Count > 64 ? 63 : 64))
                {
                    ContentBlock trimmed = b with
                    {
                        Title = b.Title is null ? null : ClipString(b.Title, 512, suffix),
                        Command = b.Command is null ? null : ClipString(b.Command, 4_096, suffix),
                        Text = b.Text is null ? null : ClipString(b.Text, Math.Min(limit, Math.Max(512, blockBudget)), suffix),
                        Output = b.Output is null ? null : ClipString(b.Output, Math.Min(12_000, Math.Max(256, blockBudget)), suffix),
                        Diff = b.Diff is null ? null : ClipString(b.Diff, Math.Min(12_000, Math.Max(256, blockBudget)), suffix)
                    };
                    int used = (trimmed.Text?.Length ?? 0) + (trimmed.Output?.Length ?? 0) + (trimmed.Diff?.Length ?? 0) + (trimmed.Command?.Length ?? 0);
                    blockBudget = Math.Max(0, blockBudget - used);
                    list.Add(trimmed);
                }
                clippedBlocks = list;
            }
            bounded[i] = m with { Text = clippedText, Blocks = clippedBlocks };
        }
        return bounded;
    }

    private static string ClipString(string value, int limit, string suffix)
    {
        if (value.Length <= limit) return value;
        int end = Math.Max(1, limit - suffix.Length);
        if (end < value.Length && char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end] + suffix;
    }

    private bool IsHeartbeatDue()
    {
        lock (_statusLock)
        {
            return _lastSnapshotSyncUtc is not { } lastSnapshot || DateTimeOffset.UtcNow - lastSnapshot >= HeartbeatInterval;
        }
    }

    private async Task<bool> UploadSnapshotOnlyAsync(CancellationToken cancellationToken)
    {
        if (GetSyncTarget() is not { } target) return false;

        bool uploaded = await UploadSnapshotCoreAsync(target, cancellationToken).ConfigureAwait(false);
        if (uploaded) NotifyStateChanged();
        return uploaded;
    }

    private async Task<bool> TryUploadSnapshotSilentlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await UploadSnapshotOnlyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog("WARN", "Sync", $"Immediate snapshot upload failed: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> UploadSnapshotCoreAsync(SyncTarget target, CancellationToken cancellationToken,
        bool onlyIfHeartbeatDue = false, bool forceSnapshot = false)
    {
        await _snapshotUploadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (target != GetSyncTarget() || (onlyIfHeartbeatDue && !IsHeartbeatDue())) return false;

            if (target != _snapshotTarget)
            {
                _snapshotTarget = target;
                _publishedSnapshot = null;
                _probeHeartbeatAfterUtc = DateTimeOffset.MinValue;
            }

            PutPcSnapshotRequest snapshot = BuildSnapshotPayload();
            bool publishFull = forceSnapshot || _publishedSnapshot is null ||
                DateTimeOffset.UtcNow - _lastFullSnapshotUtc >= SnapshotRepairInterval ||
                !_publishedSnapshot.Workspaces.SequenceEqual(snapshot.Workspaces) ||
                !_publishedSnapshot.Sessions.SequenceEqual(snapshot.Sessions);
            if (!publishFull && !IsHeartbeatDue()) return false;

            if (!publishFull && DateTimeOffset.UtcNow >= _probeHeartbeatAfterUtc)
            {
                try
                {
                    await _apiClient.TouchSnapshotAsync(target.Url, target.Token, cancellationToken).ConfigureAwait(false);
                }
                catch (ServerApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                {
                    // Older servers only accept a complete snapshot to refresh presence.
                    _probeHeartbeatAfterUtc = DateTimeOffset.UtcNow.AddMinutes(2);
                    publishFull = true;
                }
                catch (ServerApiException ex) when (ex.StatusCode is HttpStatusCode.Conflict)
                {
                    // The cloud lost or reset its saved snapshot. Repair it before sending another heartbeat.
                    publishFull = true;
                    _publishedSnapshot = null;
                }
            }
            else
            {
                publishFull = true;
            }

            if (publishFull)
            {
                if (target != GetSyncTarget()) return false;
                await _apiClient.PutSnapshotAsync(target.Url, target.Token, snapshot, cancellationToken).ConfigureAwait(false);
                _publishedSnapshot = snapshot;
                _lastFullSnapshotUtc = DateTimeOffset.UtcNow;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            lock (_statusLock)
            {
                _lastSnapshotSyncUtc = now;
                _lastSuccessfulSyncUtc = now;
            }
            return true;
        }
        finally
        {
            _snapshotUploadGate.Release();
        }
    }

    private PutPcSnapshotRequest BuildSnapshotPayload() => _stateStore.Read(state =>
        {
            List<SnapshotWorkspaceDto> workspaces = state.Workspaces
                .Where(w => (w.AllowRemoteControl || state.FullDeviceAccess) && !FullDeviceWorkspace.IsReservedId(w.WorkspaceId))
                .Select(w => new SnapshotWorkspaceDto(w.WorkspaceId, w.DisplayName, w.Provider))
                .ToList();
            if (state.FullDeviceAccess)
            {
                foreach (string id in new[] { FullDeviceWorkspace.AntigravityId, FullDeviceWorkspace.CodexId })
                {
                    AuthorizedWorkspace workspace = FullDeviceWorkspace.Resolve(id, ManagedWorkspaceDirectory)!;
                    workspaces.Insert(0, new SnapshotWorkspaceDto(id, workspace.DisplayName, workspace.Provider));
                }
            }

            Dictionary<string, ManagedSessionRecord> resumable = _desktopSessionMonitor.Sessions
                .Where(s => s.NativeWorkspacePath is not null && !_desktopSessionMonitor.IsArchivedSession(s))
                .DistinctBy(s => s.SessionId)
                .ToDictionary(s => s.SessionId, StringComparer.Ordinal);
            List<SnapshotSessionDto> sessions = GetVisibleConversations(state)
                .Select(s => new SnapshotSessionDto(
                    s.SessionId,
                    ResolveSessionWorkspaceId(s, state, resumable.GetValueOrDefault(s.SessionId)),
                    s.Provider,
                    s.Title,
                    s.Status,
                    SnapshotExcerpt(s.LastText),
                    s.UpdatedAtUtc))
                .ToList();

            return new PutPcSnapshotRequest(workspaces.Take(100).ToArray(), sessions);
        });

    private IEnumerable<ManagedSessionRecord> GetVisibleConversations(PcClientState state)
    {
        var managedNativeIds = state.Sessions.Where(s => s.NativeSessionId is not null)
            .Select(s => (s.Provider, s.NativeSessionId)).ToHashSet();
        var managedIds = state.Sessions.Select(s => s.SessionId).ToHashSet(StringComparer.Ordinal);
        ManagedSessionRecord[] desktop = _desktopSessionMonitor.Sessions.ToArray();
        var desktopByNativeId = desktop.Where(s => managedNativeIds.Contains((s.Provider, s.NativeSessionId)))
            .GroupBy(s => (s.Provider, s.NativeSessionId))
            .ToDictionary(group => group.Key, group => group.MaxBy(s => s.UpdatedAtUtc)!);
        var activeManagedIds = state.Commands.Where(c => c.State is CommandExecutionState.Claimed
                or CommandExecutionState.Acknowledged or CommandExecutionState.Executing)
            .Select(c => c.SessionId).ToHashSet(StringComparer.Ordinal);
        IEnumerable<ManagedSessionRecord> observed = desktop.Where(s =>
            !managedIds.Contains(s.SessionId) && !managedNativeIds.Contains((s.Provider, s.NativeSessionId)));
        IEnumerable<ManagedSessionRecord> managed = state.Sessions.Select(s => ProjectManagedConversation(
            s, desktopByNativeId.GetValueOrDefault((s.Provider, s.NativeSessionId)), activeManagedIds.Contains(s.SessionId)));
        return managed.Concat(observed)
            .Where(s => !_desktopSessionMonitor.IsArchivedSession(s))
            .OrderByDescending(s => s.UpdatedAtUtc)
            .ThenBy(s => s.SessionId, StringComparer.Ordinal)
            .Take(state.FullDeviceAccess ? 500 : 100);
    }

    internal static ManagedSessionRecord ProjectManagedConversation(ManagedSessionRecord managed,
        ManagedSessionRecord? desktop, bool executingLocally)
    {
        if (executingLocally || managed.Status == SessionStatuses.PendingConfirmation || desktop is null ||
            desktop.UpdatedAtUtc <= managed.UpdatedAtUtc || desktop.Status == "unknown")
            return managed;

        ManagedSessionRecord projected = managed.Clone();
        projected.Status = desktop.Status;
        projected.UpdatedAtUtc = desktop.UpdatedAtUtc;
        projected.LastText = desktop.LastText ?? managed.LastText;
        return projected;
    }

    private static string ResolveSessionWorkspaceId(ManagedSessionRecord session, PcClientState state,
        ManagedSessionRecord? observed)
    {
        if (!DesktopSessionMonitor.IsDesktopSession(session.SessionId))
        {
            return FullDeviceWorkspace.ForManagedSession(session, state);
        }

        return DesktopSessionMonitor.ResolveDesktopWorkspaceId(session.Provider, observed, state);
    }

    private static string? SnapshotExcerpt(string? text)
    {
        if (text is null || text.Length <= 300) return text;
        int end = char.IsHighSurrogate(text[299]) ? 299 : 300;
        return text[..end];
    }

    private void SetConnectionState(PcConnectionState state, string message)
    {
        lock (_statusLock)
        {
            _connectionState = state;
            _connectionMessage = message;
        }
    }

    private void AppendLog(string level, string category, string message)
    {
        lock (_statusLock)
        {
            _logs.Add(new RuntimeLogEntry(DateTimeOffset.UtcNow, level, category, message));
            if (_logs.Count > MaxLogEntries)
            {
                _logs.RemoveRange(0, _logs.Count - MaxLogEntries);
            }
        }
    }

    private void NotifyStateChanged()
    {
        Action<PcRuntimeSnapshot>? handler = StateChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(GetSnapshot());
        }
        catch
        {
            // Subscribers handle their own exceptions.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopBackgroundLoopAsync().ConfigureAwait(false);
        await _desktopSessionMonitor.DisposeAsync().ConfigureAwait(false);
        await _adapterHost.DisposeAsync().ConfigureAwait(false);
        _apiClient.Dispose();
        _syncCycleGate.Dispose();
        _commandCycleGate.Dispose();
        _discoveryGate.Dispose();
    }
}
