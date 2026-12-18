using AgentAdapters.Models;
using PcClient.Core.Models;
using PcClient.Core.Networking;
using PcClient.Core.Runtime;
using PcClient.Core.Storage;

namespace PcClient.Core.Execution;

/// <summary>
/// Executes PC-targeted remote commands with claim-first persistence, server ACK,
/// authorization/mapping validation, A02 adapter invocation, and idempotent result reporting.
/// </summary>
internal sealed partial class CommandExecutionEngine
{
    private const int MaxLastTextLength = 2000;
    private const int MaxTitleLength = 80;
    private const int MaxResultMessageLength = 500;

    private readonly PcStateStore _stateStore;
    private readonly ServerApiClient _apiClient;
    private readonly AdapterSessionHost _adapterHost;
    private readonly Func<CancellationToken, Task> _triggerSnapshotSyncAsync;
    private readonly Action<string, string, string> _log;
    private readonly DesktopSessionMonitor _desktopMonitor;
    private readonly Func<string, string, PcCommandDto, AuthorizedWorkspace, string, CancellationToken, Task> _queueResultMedia;
    private readonly Dictionary<string, DateTimeOffset> _desktopWriterRetryAfter = new(StringComparer.Ordinal);

    public CommandExecutionEngine(
        PcStateStore stateStore,
        ServerApiClient apiClient,
        AdapterSessionHost adapterHost,
        Func<CancellationToken, Task> triggerSnapshotSyncAsync,
        Action<string, string, string> log,
        DesktopSessionMonitor desktopMonitor,
        Func<string, string, PcCommandDto, AuthorizedWorkspace, string, CancellationToken, Task> queueResultMedia)
    {
        _stateStore = stateStore;
        _apiClient = apiClient;
        _adapterHost = adapterHost;
        _triggerSnapshotSyncAsync = triggerSnapshotSyncAsync;
        _log = log;
        _desktopMonitor = desktopMonitor;
        _queueResultMedia = queueResultMedia;
    }

    /// <summary>
    /// Retries reporting any locally finalized commands whose terminal result has not yet been accepted by Server.
    /// </summary>
    public async Task RetryPendingReportsAsync(
        string serverBaseUrl,
        string bearerToken,
        CancellationToken cancellationToken = default)
    {
        await ReconcileDesktopQueueAsync(serverBaseUrl, bearerToken, cancellationToken).ConfigureAwait(false);
        List<CommandLedgerEntry> pendingReports = _stateStore.Read(state => state.Commands
            .Where(c => c.State is CommandExecutionState.CompletedPendingReport or CommandExecutionState.FailedPendingReport)
            .Select(c => c.Clone())
            .ToList());

        foreach (CommandLedgerEntry entry in pendingReports)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await TryReportFinalResultAsync(serverBaseUrl, bearerToken, entry.CommandId, ensureAckFirst: true, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Processes a single command fetched from GET /v1/pc/commands.
    /// </summary>
    public async Task<bool> ProcessCommandAsync(
        string serverBaseUrl,
        string bearerToken,
        Guid localPcId,
        PcCommandDto command,
        CancellationToken cancellationToken = default)
    {
        // Defense-in-depth: never execute a command targeting a different pcId.
        if (!Guid.TryParse(command.PcId, out Guid targetPcId) || targetPcId != localPcId)
        {
            _log("WARN", "Command", $"Ignoring command '{command.CommandId}' because target pcId does not match local device.");
            return true;
        }

        var target = ValidateCommandTarget(command);
        bool needsDesktopWriter = target.IsValid && !target.IsStartAction && target.ExistingSession?.NativeWorkspacePath is not null;
        // 1. Check existing ledger state and atomically persist Claimed BEFORE ack or execution.
        CommandExecutionState? existingState = _stateStore.Update(state =>
        {
            CommandLedgerEntry? existing = state.Commands
                .FirstOrDefault(c => string.Equals(c.CommandId, command.CommandId, StringComparison.Ordinal));
            if (existing is not null)
            {
                return (CommandExecutionState?)existing.State;
            }

            state.Commands.Add(new CommandLedgerEntry
            {
                CommandId = command.CommandId,
                PcId = command.PcId,
                SessionId = command.SessionId,
                Action = CommandActions.NormalizeOrNull(command.Action),
                Provider = command.Provider?.Trim().ToLowerInvariant(),
                WorkspaceId = command.WorkspaceId?.Trim(),
                State = CommandExecutionState.Claimed,
                ReceivedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });

            return null;
        });

        if (existingState is CommandExecutionState.Completed or CommandExecutionState.Failed or CommandExecutionState.DesktopQueued)
        {
            return true;
        }

        if (existingState is CommandExecutionState.PendingConfirmation)
        {
            _log("WARN", "Command", $"Skipping command '{command.CommandId}': awaiting manual confirmation after restart.");
            return false;
        }

        if (existingState is CommandExecutionState.CompletedPendingReport or CommandExecutionState.FailedPendingReport)
        {
            await TryReportFinalResultAsync(serverBaseUrl, bearerToken, command.CommandId, ensureAckFirst: true, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }

        if (existingState is CommandExecutionState.Executing)
        {
            // Already executing on another worker in this process.
            return false;
        }

        if (needsDesktopWriter &&
            (_desktopMonitor.FindResumableSession(command.SessionId)?.Status is not (SessionStatuses.Completed or SessionStatuses.Idle or SessionStatuses.Failed) ||
             (_desktopWriterRetryAfter.TryGetValue(command.SessionId, out DateTimeOffset retryAt) && retryAt > DateTimeOffset.UtcNow) ||
             HasDesktopQueueForSession(command.SessionId)))
        {
            return await DispatchOrDeferDesktopCommandAsync(serverBaseUrl, bearerToken, command, cancellationToken).ConfigureAwait(false);
        }

        // Acquire the native writer before acknowledging the command out of the server queue.
        bool reservedDesktopWriter = false;
        if (needsDesktopWriter)
        {
            try
            {
                reservedDesktopWriter = await _adapterHost.TryReserveDesktopContinuationAsync(
                    target.ExistingSession!, target.Workspace!, target.ExecutablePath!, cancellationToken).ConfigureAwait(false);
                if (!reservedDesktopWriter)
                {
                    _desktopWriterRetryAfter[command.SessionId] = DateTimeOffset.UtcNow.AddSeconds(7);
                    return await DispatchOrDeferDesktopCommandAsync(serverBaseUrl, bearerToken, command, cancellationToken).ConfigureAwait(false);
                }

                _desktopWriterRetryAfter.Remove(command.SessionId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RemoveUnacknowledgedClaim(command.CommandId);
                throw;
            }
            catch (Exception ex)
            {
                _desktopWriterRetryAfter.Remove(command.SessionId);
                target = (false, ex.Message, false, target.Workspace, target.ExistingSession, target.ExecutablePath);
            }
        }

        // 2. Acknowledge command on Server BEFORE executing or reporting result.
        try
        {
            await _apiClient.AcknowledgeCommandAsync(
                serverBaseUrl,
                bearerToken,
                command.CommandId,
                "电脑已接收指令并开始处理。",
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log("ERROR", "Command", $"Failed to acknowledge command '{command.CommandId}': {ex.Message}");
            if (reservedDesktopWriter)
            {
                await _adapterHost.ReleaseDesktopContinuationAsync(command.SessionId).ConfigureAwait(false);
            }
            RemoveUnacknowledgedClaim(command.CommandId);
            return false;
        }

        _stateStore.Update(state =>
        {
            CommandLedgerEntry? entry = state.Commands
                .FirstOrDefault(c => string.Equals(c.CommandId, command.CommandId, StringComparison.Ordinal));
            if (entry is not null)
            {
                entry.State = CommandExecutionState.Acknowledged;
                entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
        });

        _log("INFO", "Command", $"Acknowledged command '{command.CommandId}' for session '{command.SessionId}'.");

        // 3. Validate action, provider, authorized workspace, and product session mapping.
        if (target.IsValid)
        {
            target = ValidateCommandTarget(command);
        }
        (bool isValid, string? validationError, bool isStartAction, AuthorizedWorkspace? workspace, ManagedSessionRecord? existingSession, string? executablePath) = target;

        if (!isValid || workspace is null || string.IsNullOrWhiteSpace(executablePath))
        {
            if (reservedDesktopWriter)
            {
                await _adapterHost.ReleaseDesktopContinuationAsync(command.SessionId).ConfigureAwait(false);
            }
            string failureMessage = Truncate(validationError ?? "Command target validation failed.", MaxResultMessageLength);
            _log("WARN", "Command", $"Rejected command '{command.CommandId}': {failureMessage}");
            RecordTerminalOutcome(command.CommandId, command.SessionId, isSuccess: false, failureMessage, finalText: null, newSessionStatus: null);
            await TryReportFinalResultAsync(serverBaseUrl, bearerToken, command.CommandId, ensureAckFirst: false, cancellationToken)
                .ConfigureAwait(false);
            await SafeSyncSnapshotAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        // 4. Mark Executing and update/create ManagedSessionRecord as running.
        string titleFallback = BuildSessionTitle(command.Text, workspace.DisplayName);
        _stateStore.Update(state =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CommandLedgerEntry? entry = state.Commands
                .FirstOrDefault(c => string.Equals(c.CommandId, command.CommandId, StringComparison.Ordinal));
            if (entry is not null)
            {
                entry.Action = isStartAction ? CommandActions.Start : CommandActions.Continue;
                entry.Provider = workspace.Provider;
                entry.WorkspaceId = workspace.WorkspaceId;
                entry.State = CommandExecutionState.Executing;
                entry.UpdatedAtUtc = now;
            }

            ManagedSessionRecord? session = state.Sessions
                .FirstOrDefault(s => string.Equals(s.SessionId, command.SessionId, StringComparison.Ordinal));

            if (session is null)
            {
                state.Sessions.Add(new ManagedSessionRecord
                {
                    SessionId = command.SessionId,
                    WorkspaceId = workspace.WorkspaceId,
                    Provider = workspace.Provider,
                    NativeSessionId = existingSession?.NativeSessionId,
                    NativeWorkspacePath = existingSession?.NativeWorkspacePath,
                    Title = existingSession?.Title ?? titleFallback,
                    Status = SessionStatuses.Running,
                    LastText = "Running...",
                    CreatedAtUtc = existingSession?.CreatedAtUtc ?? now,
                    UpdatedAtUtc = now
                });
            }
            else
            {
                session.WorkspaceId = workspace.WorkspaceId;
                session.Status = SessionStatuses.Running;
                session.LastError = null;
                session.UpdatedAtUtc = now;
            }
        });

        await SafeSyncSnapshotAsync(cancellationToken).ConfigureAwait(false);

        // 5. Execute turn via existing A02 adapter.
        DateTimeOffset lastPartialSyncUtc = DateTimeOffset.MinValue;
        Action<string> onPartialText = partial =>
        {
            string trimmed = Truncate(partial, MaxLastTextLength);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            _stateStore.Update(state =>
            {
                ManagedSessionRecord? session = state.Sessions
                    .FirstOrDefault(s => string.Equals(s.SessionId, command.SessionId, StringComparison.Ordinal));
                if (session is not null)
                {
                    session.LastText = trimmed;
                    session.UpdatedAtUtc = now;
                }
            });

            if (now - lastPartialSyncUtc >= TimeSpan.FromSeconds(2))
            {
                lastPartialSyncUtc = now;
                _ = SafeSyncSnapshotAsync(CancellationToken.None);
            }
        };

        try
        {
            AdapterTurnExecutionOutput output = isStartAction
                ? await _adapterHost.StartSessionAndRunTurnAsync(
                    command.SessionId,
                    workspace,
                    executablePath,
                    command.Text,
                    onPartialText,
                    cancellationToken).ConfigureAwait(false)
                : await _adapterHost.ContinueSessionTurnAsync(
                    command.SessionId,
                    existingSession!,
                    workspace,
                    executablePath,
                    command.Text,
                    onPartialText,
                    cancellationToken).ConfigureAwait(false);

            bool succeeded = output.State is TurnLifecycleState.Completed
                or TurnLifecycleState.WaitingForInput
                or TurnLifecycleState.WaitingForApproval;

            string sessionStatus = output.State switch
            {
                TurnLifecycleState.Completed => SessionStatuses.Completed,
                TurnLifecycleState.WaitingForInput or TurnLifecycleState.WaitingForApproval => SessionStatuses.Waiting,
                TurnLifecycleState.Interrupted or TurnLifecycleState.Cancelled => SessionStatuses.Idle,
                _ => SessionStatuses.Failed
            };

            string resultMessage = succeeded
                ? $"Turn completed ({output.State}) via {workspace.Provider}."
                : Truncate(output.ErrorMessage ?? $"Turn ended in state {output.State}.", MaxResultMessageLength);

            string? lastText = !string.IsNullOrWhiteSpace(output.FinalText)
                ? Truncate(output.FinalText, MaxLastTextLength)
                : output.ErrorMessage;

            _stateStore.Update(state =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                ManagedSessionRecord? session = state.Sessions
                    .FirstOrDefault(s => string.Equals(s.SessionId, command.SessionId, StringComparison.Ordinal));
                if (session is not null)
                {
                    session.NativeSessionId = output.NativeSessionId;
                    session.ProviderProfileId = output.ProviderProfileId;
                    session.LastTurnId = output.NativeTurnId;
                    session.Status = sessionStatus;
                    session.LastText = lastText;
                    session.LastError = succeeded ? null : resultMessage;
                    session.UpdatedAtUtc = now;
                }

                CommandLedgerEntry? entry = state.Commands
                    .FirstOrDefault(c => string.Equals(c.CommandId, command.CommandId, StringComparison.Ordinal));
                if (entry is not null)
                {
                    entry.State = succeeded
                        ? CommandExecutionState.CompletedPendingReport
                        : CommandExecutionState.FailedPendingReport;
                    entry.ResultStatus = succeeded ? "completed" : "failed";
                    entry.ResultMessage = resultMessage;
                    entry.UpdatedAtUtc = now;
                }
            });

            if (succeeded)
            {
                await _queueResultMedia(serverBaseUrl, bearerToken, command, workspace, output.FinalText, cancellationToken)
                    .ConfigureAwait(false);
            }

            _log(succeeded ? "INFO" : "WARN", "Command",
                $"Command '{command.CommandId}' finished locally with status '{(succeeded ? "completed" : "failed")}'.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Runtime shutdown during execution: mark PendingConfirmation so outcome is never assumed.
            _stateStore.Update(state =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                CommandLedgerEntry? entry = state.Commands
                    .FirstOrDefault(c => string.Equals(c.CommandId, command.CommandId, StringComparison.Ordinal));
                if (entry is not null)
                {
                    entry.State = CommandExecutionState.PendingConfirmation;
                    entry.ResultMessage = "Execution interrupted by PC client shutdown. Confirm outcome before retrying.";
                    entry.UpdatedAtUtc = now;
                }

                ManagedSessionRecord? session = state.Sessions
                    .FirstOrDefault(s => string.Equals(s.SessionId, command.SessionId, StringComparison.Ordinal));
                if (session is not null)
                {
                    session.Status = SessionStatuses.PendingConfirmation;
                    session.UpdatedAtUtc = now;
                }
            });
            throw;
        }
        catch (Exception ex)
        {
            string failureMessage = Truncate($"{ex.GetType().Name}: {ex.Message}", MaxResultMessageLength);
            _log("ERROR", "Command", $"Command '{command.CommandId}' execution failed: {failureMessage}");
            RecordTerminalOutcome(
                command.CommandId,
                command.SessionId,
                isSuccess: false,
                failureMessage,
                finalText: failureMessage,
                newSessionStatus: SessionStatuses.Failed);
        }

        // 6. Report terminal result to Server and push updated session snapshot.
        await TryReportFinalResultAsync(serverBaseUrl, bearerToken, command.CommandId, ensureAckFirst: false, cancellationToken)
            .ConfigureAwait(false);
        await SafeSyncSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private void RemoveUnacknowledgedClaim(string commandId) => _stateStore.Update(state =>
        state.Commands.RemoveAll(c => c.CommandId == commandId && c.State == CommandExecutionState.Claimed));

    internal async Task ReportDesktopWaitAsync(string serverBaseUrl, string bearerToken,
        PcCommandDto command, CancellationToken cancellationToken)
    {
        if (command.AcknowledgedAtUtc is not null ||
            !DesktopSessionMonitor.IsDesktopSession(command.SessionId) ||
            CommandActions.NormalizeOrNull(command.Action) == CommandActions.Start ||
            _desktopMonitor.FindResumableSession(command.SessionId) is not { } desktop ||
            (desktop.Status is SessionStatuses.Completed or SessionStatuses.Idle or SessionStatuses.Failed &&
             (!_desktopWriterRetryAfter.TryGetValue(command.SessionId, out DateTimeOffset retryAt) || retryAt <= DateTimeOffset.UtcNow)))
        {
            return;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            await _apiClient.ReportDesktopWaitAsync(serverBaseUrl, bearerToken, command.CommandId, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (ServerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Older servers leave the received command in their existing queue.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ServerApiException or HttpRequestException or OperationCanceledException)
        {
            _log("WARN", "Command", $"Could not report desktop waiting status ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Manually resolves a command stuck in PendingConfirmation after an unclean restart.
    /// </summary>
    public async Task<bool> ResolvePendingConfirmationAsync(
        string? serverBaseUrl,
        string? bearerToken,
        string commandId,
        bool markCompleted,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        string status = markCompleted ? "completed" : "failed";
        string message = string.IsNullOrWhiteSpace(note)
            ? (markCompleted
                ? "Manually confirmed as completed on PC after restart."
                : "Manually marked as failed on PC after restart.")
            : Truncate(note.Trim(), MaxResultMessageLength);

        bool found = _stateStore.Update(state =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CommandLedgerEntry? entry = state.Commands
                .FirstOrDefault(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal));
            if (entry is null || entry.State != CommandExecutionState.PendingConfirmation)
            {
                return false;
            }

            entry.State = markCompleted
                ? CommandExecutionState.CompletedPendingReport
                : CommandExecutionState.FailedPendingReport;
            entry.ResultStatus = status;
            entry.ResultMessage = message;
            entry.UpdatedAtUtc = now;

            ManagedSessionRecord? session = state.Sessions
                .FirstOrDefault(s => string.Equals(s.SessionId, entry.SessionId, StringComparison.Ordinal));
            if (session is not null && string.Equals(session.Status, SessionStatuses.PendingConfirmation, StringComparison.Ordinal))
            {
                session.Status = markCompleted ? SessionStatuses.Completed : SessionStatuses.Failed;
                session.LastError = markCompleted ? null : message;
                session.UpdatedAtUtc = now;
            }

            return true;
        });

        if (!found)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(serverBaseUrl) && !string.IsNullOrWhiteSpace(bearerToken))
        {
            await TryReportFinalResultAsync(serverBaseUrl, bearerToken, commandId, ensureAckFirst: true, cancellationToken)
                .ConfigureAwait(false);
            await SafeSyncSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private (bool IsValid, string? Error, bool IsStartAction, AuthorizedWorkspace? Workspace, ManagedSessionRecord? ExistingSession, string? ExecutablePath)
        ValidateCommandTarget(PcCommandDto command)
    {
        bool isDesktopSession = DesktopSessionMonitor.IsDesktopSession(command.SessionId);
        ManagedSessionRecord? desktopSession = isDesktopSession
            ? _desktopMonitor.FindResumableSession(command.SessionId)
            : null;
        return _stateStore.Read<(bool IsValid, string? Error, bool IsStartAction, AuthorizedWorkspace? Workspace, ManagedSessionRecord? ExistingSession, string? ExecutablePath)>(state =>
        {
            ManagedSessionRecord? existingSession = state.Sessions
                .FirstOrDefault(s => string.Equals(s.SessionId, command.SessionId, StringComparison.Ordinal))
                ?.Clone() ?? desktopSession;

            string? normalizedAction = CommandActions.NormalizeOrNull(command.Action);
            bool isStart;

            if (normalizedAction is null)
            {
                if (existingSession is not null)
                {
                    isStart = false;
                }
                else if (!string.IsNullOrWhiteSpace(command.WorkspaceId) && !string.IsNullOrWhiteSpace(command.Provider))
                {
                    isStart = true;
                }
                else
                {
                    return (false,
                        $"Session '{command.SessionId}' does not exist locally and command did not specify action='start' with workspaceId and provider.",
                        false, null, null, null);
                }
            }
            else if (normalizedAction == CommandActions.Start)
            {
                isStart = true;
            }
            else if (normalizedAction == CommandActions.Continue)
            {
                isStart = false;
            }
            else
            {
                return (false, $"Unsupported command action '{command.Action}'. Expected 'start' or 'continue'.", false, null, null, null);
            }

            if (isStart)
            {
                if (existingSession is not null && !string.IsNullOrWhiteSpace(existingSession.NativeSessionId))
                {
                    return (false, $"Session '{command.SessionId}' already exists on this PC; use action='continue' instead of 'start'.", true, null, existingSession, null);
                }

                if (!ProviderNames.IsValid(command.Provider))
                {
                    return (false, $"Invalid or missing provider '{command.Provider}'. Expected 'codex' or 'antigravity'.", true, null, null, null);
                }

                string normalizedProvider = ProviderNames.Normalize(command.Provider!);
                if (string.IsNullOrWhiteSpace(command.WorkspaceId))
                {
                    return (false, "Field 'workspaceId' is required for action='start'.", true, null, null, null);
                }

                AuthorizedWorkspace? workspace = ResolveWorkspace(state, command.WorkspaceId.Trim());

                if (workspace is null)
                {
                    return (false, $"Workspace '{command.WorkspaceId}' is not authorized on this PC.", true, null, null, null);
                }

                if (!string.Equals(workspace.Provider, normalizedProvider, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, $"Workspace '{workspace.WorkspaceId}' is configured for '{workspace.Provider}', not '{normalizedProvider}'.", true, null, null, null);
                }

                if (!workspace.AllowRemoteControl)
                {
                    return (false, $"Remote control is disabled for workspace '{workspace.DisplayName}'.", true, null, null, null);
                }

                if (!Directory.Exists(workspace.AbsolutePath))
                {
                    return (false, $"Authorized workspace directory does not exist on disk: '{workspace.AbsolutePath}'.", true, null, null, null);
                }

                string exePath = ResolveExecutablePath(state, normalizedProvider);
                return (true, null, true, workspace, existingSession, exePath);
            }
            else
            {
                if (existingSession is null || string.IsNullOrWhiteSpace(existingSession.NativeSessionId))
                {
                    return (false, $"Session '{command.SessionId}' is not mapped to an active/resumable local session on this PC.", false, null, null, null);
                }

                if (isDesktopSession)
                {
                    if (desktopSession?.NativeWorkspacePath is not { } nativeWorkspacePath)
                    {
                        return (false, "The desktop session is no longer available for continuation.", false, null, null, null);
                    }
                    existingSession.NativeWorkspacePath = nativeWorkspacePath;
                    existingSession.UseAntigravityDesktopStorage = desktopSession.UseAntigravityDesktopStorage;
                    existingSession.WorkspaceId = DesktopSessionMonitor.ResolveDesktopWorkspaceId(
                        existingSession.Provider, desktopSession, state);
                }
                else
                {
                    existingSession.WorkspaceId = FullDeviceWorkspace.ForManagedSession(existingSession, state);
                }

                if (string.Equals(existingSession.Status, SessionStatuses.PendingConfirmation, StringComparison.Ordinal))
                {
                    return (false, $"Session '{command.SessionId}' has an unresolved command awaiting manual confirmation on this PC.", false, null, existingSession, null);
                }

                if (!string.IsNullOrWhiteSpace(command.Provider))
                {
                    if (!ProviderNames.IsValid(command.Provider) ||
                        !string.Equals(ProviderNames.Normalize(command.Provider), existingSession.Provider, StringComparison.Ordinal))
                    {
                        return (false, $"Provider mismatch for session '{command.SessionId}'. Expected '{existingSession.Provider}'.", false, null, existingSession, null);
                    }
                }

                if (!string.IsNullOrWhiteSpace(command.WorkspaceId) &&
                    !string.Equals(command.WorkspaceId.Trim(), existingSession.WorkspaceId, StringComparison.Ordinal))
                {
                    return (false, $"Workspace mismatch for session '{command.SessionId}'. Expected '{existingSession.WorkspaceId}'.", false, null, existingSession, null);
                }

                AuthorizedWorkspace? workspace = ResolveWorkspace(state, existingSession.WorkspaceId);

                if (workspace is null)
                {
                    return (false, $"Workspace '{existingSession.WorkspaceId}' for session '{command.SessionId}' is no longer authorized.", false, null, existingSession, null);
                }

                if (!workspace.AllowRemoteControl)
                {
                    return (false, $"Remote control is disabled for workspace '{workspace.DisplayName}'.", false, null, existingSession, null);
                }

                workspace.UseAntigravityDesktopStorage = existingSession.UseAntigravityDesktopStorage;

                if (FullDeviceWorkspace.IsReservedId(workspace.WorkspaceId) &&
                    existingSession.NativeWorkspacePath is { } originalDirectory && Directory.Exists(originalDirectory))
                {
                    workspace.AbsolutePath = originalDirectory;
                }

                if (existingSession.NativeWorkspacePath is { } nativeDirectory && !FullDeviceWorkspace.IsReservedId(workspace.WorkspaceId) &&
                    !DesktopSessionMonitor.PathsMatch(workspace.AbsolutePath, nativeDirectory))
                {
                    return (false, "The desktop session directory is not authorized for this workspace.", true, null, existingSession, null);
                }

                if (!Directory.Exists(workspace.AbsolutePath))
                {
                    return (false, $"Workspace directory does not exist on disk: '{workspace.AbsolutePath}'.", false, null, existingSession, null);
                }

                string exePath = ResolveExecutablePath(state, existingSession.Provider);
                return (true, null, false, workspace, existingSession, exePath);
            }
        });
    }

    private AuthorizedWorkspace? ResolveWorkspace(PcClientState state, string id)
    {
        if (FullDeviceWorkspace.IsReservedId(id))
        {
            return state.FullDeviceAccess
                ? FullDeviceWorkspace.Resolve(id, Path.Combine(_stateStore.StateDirectory, PcClientRuntime.ManagedWorkspaceFolderName))
                : null;
        }

        AuthorizedWorkspace? workspace = state.Workspaces.FirstOrDefault(w => w.WorkspaceId == id)?.Clone();
        if (workspace is not null)
        {
            workspace.UseFullDeviceAccess = state.FullDeviceAccess;
            workspace.AllowRemoteControl |= state.FullDeviceAccess;
        }
        return workspace;
    }

    private void RecordTerminalOutcome(
        string commandId,
        string sessionId,
        bool isSuccess,
        string resultMessage,
        string? finalText,
        string? newSessionStatus)
    {
        _stateStore.Update(state =>
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            CommandLedgerEntry? entry = state.Commands
                .FirstOrDefault(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal));
            if (entry is not null)
            {
                entry.State = isSuccess
                    ? CommandExecutionState.CompletedPendingReport
                    : CommandExecutionState.FailedPendingReport;
                entry.ResultStatus = isSuccess ? "completed" : "failed";
                entry.ResultMessage = resultMessage;
                entry.UpdatedAtUtc = now;
            }

            if (newSessionStatus is not null)
            {
                ManagedSessionRecord? session = state.Sessions
                    .FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
                if (session is not null)
                {
                    session.Status = newSessionStatus;
                    session.LastError = isSuccess ? null : resultMessage;
                    if (finalText is not null)
                    {
                        session.LastText = Truncate(finalText, MaxLastTextLength);
                    }
                    session.UpdatedAtUtc = now;
                }
            }
        });
    }

    private async Task TryReportFinalResultAsync(
        string serverBaseUrl,
        string bearerToken,
        string commandId,
        bool ensureAckFirst,
        CancellationToken cancellationToken)
    {
        CommandLedgerEntry? entry = _stateStore.Read(state => state.Commands
            .FirstOrDefault(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal))
            ?.Clone());

        if (entry is null || string.IsNullOrWhiteSpace(entry.ResultStatus))
        {
            return;
        }

        try
        {
            if (ensureAckFirst)
            {
                await _apiClient.AcknowledgeCommandAsync(
                    serverBaseUrl,
                    bearerToken,
                    commandId,
                    "Confirmed by PC client",
                    cancellationToken).ConfigureAwait(false);
            }

            await _apiClient.SubmitCommandResultAsync(
                serverBaseUrl,
                bearerToken,
                commandId,
                new CommandResultRequest(entry.ResultStatus, entry.ResultMessage),
                cancellationToken).ConfigureAwait(false);

            _stateStore.Update(state =>
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                CommandLedgerEntry? target = state.Commands
                    .FirstOrDefault(c => string.Equals(c.CommandId, commandId, StringComparison.Ordinal));
                if (target is not null)
                {
                    target.State = string.Equals(target.ResultStatus, "completed", StringComparison.Ordinal)
                        ? CommandExecutionState.Completed
                        : CommandExecutionState.Failed;
                    target.ReportedAtUtc = now;
                    target.UpdatedAtUtc = now;
                }
            });

            _log("INFO", "Command", $"Reported terminal result '{entry.ResultStatus}' for command '{commandId}'.");
        }
        catch (Exception ex)
        {
            _log("WARN", "Command", $"Could not report result for command '{commandId}' yet (will retry): {ex.Message}");
        }
    }

    private async Task SafeSyncSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _triggerSnapshotSyncAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log("WARN", "Sync", $"Snapshot sync after command update failed: {ex.Message}");
        }
    }

    private static string ResolveExecutablePath(PcClientState state, string provider) =>
        provider == ProviderNames.Codex ? state.CodexExecutablePath : state.AntigravityExecutablePath;

    private static string BuildSessionTitle(string promptText, string workspaceDisplayName)
    {
        string normalized = promptText.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return $"{workspaceDisplayName} session";
        }

        return Truncate(normalized, MaxTitleLength);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value[..(maxLength - 3)] + "...";
    }
}
