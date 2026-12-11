using AgentAdapters.Codex;
using AgentAdapters.Models;
using PcClient.Core.Models;
using PcClient.Core.Networking;

namespace PcClient.Core.Execution;

internal sealed partial class CommandExecutionEngine
{
    private bool HasDesktopQueueForSession(string sessionId) => _stateStore.Read(state =>
        state.Commands.Any(entry => entry.SessionId == sessionId && entry.State == CommandExecutionState.DesktopQueued));

    private async Task<bool> DispatchOrDeferDesktopCommandAsync(string serverUrl, string token,
        PcCommandDto command, CancellationToken cancellationToken)
    {
        if (await TryDispatchCodexQueueAsync(serverUrl, token, command, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        RemoveUnacknowledgedClaim(command.CommandId);
        await ReportDesktopWaitAsync(serverUrl, token, command, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> TryDispatchCodexQueueAsync(string serverUrl, string token,
        PcCommandDto command, CancellationToken cancellationToken)
    {
        var target = ValidateCommandTarget(command);
        if (!target.IsValid || target.Workspace?.Provider != ProviderNames.Codex ||
            target.ExistingSession?.NativeSessionId is not { } nativeId || _desktopMonitor.LocalCodex is not { } codex)
        {
            return false;
        }

        try
        {
            await codex.ProbeLocalInputQueueAsync(nativeId, cancellationToken).ConfigureAwait(false);
        }
        catch (AdapterException)
        {
            // Older Codex versions can continue through the existing writer retry path.
            return false;
        }

        try
        {
            PcCommandDto acknowledged = await _apiClient.AcknowledgeCommandAsync(serverUrl, token, command.CommandId,
                "已交给 Codex 原会话。会话空闲时开始，执行和回复都会显示在 Codex 中。", cancellationToken).ConfigureAwait(false);
            if (acknowledged.Status != "acknowledged")
            {
                RemoveUnacknowledgedClaim(command.CommandId);
                return true;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is (ServerApiException or HttpRequestException or OperationCanceledException))
        {
            _log("WARN", "Command", $"Could not acknowledge a Codex queue command ({ex.GetType().Name}).");
            return false;
        }

        string clientId = Guid.NewGuid().ToString("D");
        _stateStore.Update(state =>
        {
            CommandLedgerEntry entry = state.Commands.Single(row => row.CommandId == command.CommandId);
            entry.State = CommandExecutionState.DesktopQueued;
            entry.WorkspaceId = target.Workspace.WorkspaceId;
            entry.Provider = ProviderNames.Codex;
            entry.Action = CommandActions.Continue;
            entry.DesktopNativeSessionId = nativeId;
            entry.DesktopClientMessageId = clientId;
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
        });

        try
        {
            await codex.AddLocalQueuedInputAsync(nativeId, clientId, command.Text, cancellationToken).ConfigureAwait(false);
        }
        catch (AdapterException ex)
        {
            // Reconcile against the native ID before deciding the request was lost. Avoid a second submission.
            _log("WARN", "Command", $"Codex queue submission needs reconciliation ({ex.GetType().Name}).");
        }
        return true;
    }

    private async Task ReconcileDesktopQueueAsync(string serverUrl, string token, CancellationToken cancellationToken)
    {
        if (_desktopMonitor.LocalCodex is not { } codex) return;

        CommandLedgerEntry[] entries = _stateStore.Read(state => state.Commands
            .Where(entry => entry.DesktopClientMessageId is not null &&
                entry.State is CommandExecutionState.DesktopQueued or CommandExecutionState.PendingConfirmation)
            .Select(entry => entry.Clone()).ToArray());
        foreach (CommandLedgerEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ReconcileDesktopEntryAsync(codex, entry, serverUrl, token, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AdapterException or IOException or InvalidOperationException)
            {
                _log("WARN", "Command", $"Could not read a queued Codex turn ({ex.GetType().Name}).");
            }
        }
    }

    private async Task ReconcileDesktopEntryAsync(CodexAppServerAdapter codex, CommandLedgerEntry entry,
        string serverUrl, string token, CancellationToken cancellationToken)
    {
        if (entry.DesktopNativeSessionId is not { } nativeId || entry.DesktopClientMessageId is not { } clientId) return;

        var command = new PcCommandDto(entry.CommandId, entry.PcId, entry.SessionId, string.Empty,
            "acknowledged", entry.ReceivedAtUtc, Action: entry.Action, Provider: entry.Provider, WorkspaceId: entry.WorkspaceId);
        CodexLocalTurn? turn = await codex.FindLocalTurnForClientMessageAsync(nativeId, clientId, cancellationToken)
            .ConfigureAwait(false);
        if (turn is null)
        {
            if (await codex.HasLocalQueuedInputAsync(nativeId, clientId, cancellationToken).ConfigureAwait(false))
            {
                await TryResumeQueuedDesktopAsync(command, cancellationToken).ConfigureAwait(false);
            }
            else if (entry.State == CommandExecutionState.DesktopQueued &&
                DateTimeOffset.UtcNow - entry.UpdatedAtUtc > TimeSpan.FromMinutes(2))
            {
                _stateStore.Update(state =>
                {
                    CommandLedgerEntry latest = state.Commands.Single(row => row.CommandId == entry.CommandId);
                    latest.State = CommandExecutionState.PendingConfirmation;
                    latest.ResultMessage = "Codex 尚未返回这条指令的记录，请在原会话确认。";
                });
            }
            return;
        }

        bool completed = turn.Status == "completed";
        // A reader in a different process can see an unfinished rollout as interrupted.
        // Wait for an actual completion time or provider error before publishing failure.
        if (!completed && !(turn.Status is "failed" or "interrupted" or "cancelled" &&
            (turn.HasCompletionTime || turn.ErrorMessage is not null)))
        {
            return;
        }

        RecordTerminalOutcome(entry.CommandId, entry.SessionId, completed,
            completed ? "Codex 已在原会话完成指令。" :
                Truncate(turn.ErrorMessage ?? "Codex 原会话中的指令未完成。", MaxResultMessageLength),
            turn.LastAnswer, completed ? SessionStatuses.Completed : SessionStatuses.Failed);

        if (!HasDesktopQueueForSession(entry.SessionId))
        {
            await _adapterHost.ReleaseDesktopContinuationAsync(entry.SessionId).ConfigureAwait(false);
        }
        var target = ValidateCommandTarget(command);
        if (completed && target.IsValid && target.Workspace is { } workspace && turn.LastAnswer is { } resultText)
        {
            await _resultMediaUploader.UploadAsync(serverUrl, token, command, workspace, resultText, cancellationToken).ConfigureAwait(false);
        }
        await TryReportFinalResultAsync(serverUrl, token, entry.CommandId, ensureAckFirst: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryResumeQueuedDesktopAsync(PcCommandDto command, CancellationToken cancellationToken)
    {
        if ((_desktopWriterRetryAfter.TryGetValue(command.SessionId, out DateTimeOffset retryAt) && retryAt > DateTimeOffset.UtcNow) ||
            _stateStore.Read(state => state.RemoteCommandsPaused))
        {
            return;
        }

        var target = ValidateCommandTarget(command);
        if (!target.IsValid || target.ExistingSession is not { } session || target.Workspace is not { } workspace ||
            string.IsNullOrWhiteSpace(target.ExecutablePath))
        {
            return;
        }

        _desktopWriterRetryAfter[command.SessionId] = DateTimeOffset.UtcNow.AddSeconds(10);
        // Resuming an unloaded thread wakes Codex's persisted queue. Its owner sends the message.
        await _adapterHost.TryReserveDesktopContinuationAsync(session, workspace, target.ExecutablePath, cancellationToken)
            .ConfigureAwait(false);
    }
}
