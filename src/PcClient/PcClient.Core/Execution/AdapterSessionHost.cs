using System.Collections.Concurrent;
using System.Text;
using Arc.Protocol;
using AgentAdapters.Abstractions;
using AgentAdapters.Antigravity;
using AgentAdapters.Codex;
using AgentAdapters.Models;
using AgentAdapters.Registry;
using PcClient.Core.Models;

namespace PcClient.Core.Execution;

public sealed record AdapterTurnExecutionOutput(
    string NativeSessionId,
    string ProviderProfileId,
    string NativeTurnId,
    TurnLifecycleState State,
    string FinalText,
    string? ErrorMessage);

/// <summary>
/// Manages local AgentAdapters (Codex App Server / Antigravity ACP) instances per product session.
/// Uses the existing A02 adapters directly without scanning or reading native user sessions.
/// </summary>
public sealed class AdapterSessionHost : IAsyncDisposable
{
    private sealed class LiveAdapterEntry
    {
        public required IAgentAdapter Adapter { get; init; }
        public required string Provider { get; init; }
        public required string WorkspacePath { get; init; }
        public required bool UseFullDeviceAccess { get; init; }
        public bool UseAntigravityDesktopStorage { get; init; }
        public required string NativeSessionId { get; set; }
        public required string ProviderProfileId { get; set; }
        public required CancellationTokenSource EventPumpCts { get; init; }
        public Task EventPumpTask { get; set; } = Task.CompletedTask;
        public Action<string>? CurrentDeltaHandler { get; set; }
    }

    private sealed class LiveTurnProgress
    {
        public object Gate { get; } = new();
        public string TurnId { get; } = "live-" + Guid.NewGuid().ToString("N")[..8];
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public StringBuilder ThinkingBuffer { get; } = new();
        public StringBuilder TextBuffer { get; } = new();
        public List<ContentBlock> ToolBlocks { get; } = [];
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveAdapterEntry> _liveAdapters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveTurnProgress> _liveTurns = new(StringComparer.Ordinal);
    private readonly Action<string, string, string> _log;

    public AdapterSessionHost(Action<string, string, string> log)
    {
        _log = log;
    }

    public ConversationMessage? GetLiveTurnMessage(string productSessionId)
    {
        if (!_liveTurns.TryGetValue(productSessionId, out LiveTurnProgress? progress))
        {
            return null;
        }

        lock (progress.Gate)
        {
            var blocks = new List<ContentBlock>();
            if (progress.ThinkingBuffer.Length > 0)
            {
                string thinking = progress.ThinkingBuffer.ToString().Trim();
                if (thinking.Length > 0)
                {
                    blocks.Add(new ContentBlock(
                        Kind: "thinking",
                        Text: thinking.Length > 8_000 ? thinking[^8_000..] : thinking,
                        Title: "正在思考…",
                        Status: "running"));
                }
            }

            if (progress.ToolBlocks.Count > 0)
            {
                blocks.AddRange(progress.ToolBlocks.TakeLast(12));
            }

            string text = progress.TextBuffer.ToString().Trim();
            if (text.Length > 0)
            {
                blocks.Add(new ContentBlock("markdown", Text: text));
            }

            if (blocks.Count == 0)
            {
                blocks.Add(new ContentBlock("notice", Text: "正在执行中，等待输出…", Title: "执行中", Status: "running"));
            }

            string fallbackText = text.Length > 0
                ? text
                : (progress.ToolBlocks.LastOrDefault()?.Title ?? "正在执行中…");
            return new ConversationMessage(
                Id: progress.TurnId,
                Role: "assistant",
                Text: fallbackText,
                TimestampUtc: progress.StartedAtUtc,
                Status: "running",
                Blocks: blocks);
        }
    }

    public async Task<AdapterProbeSummary> ProbeAdaptersAsync(
        string workspacePath,
        string codexExecutablePath,
        string antigravityExecutablePath,
        CancellationToken cancellationToken = default)
    {
        string resolvedWorkspace = Path.GetFullPath(workspacePath);
        var codexOptions = new CodexAppServerOptions
        {
            ExecutablePath = string.IsNullOrWhiteSpace(codexExecutablePath) ? "codex" : codexExecutablePath.Trim(),
            WorkspacePath = resolvedWorkspace,
            StartupTimeout = TimeSpan.FromSeconds(15),
            RequestTimeout = TimeSpan.FromSeconds(15)
        };

        var agyOptions = new AntigravityAcpOptions
        {
            ExecutablePath = string.IsNullOrWhiteSpace(antigravityExecutablePath) ? "agy" : antigravityExecutablePath.Trim(),
            WorkspacePath = resolvedWorkspace,
            StartupTimeout = TimeSpan.FromSeconds(15),
            RequestTimeout = TimeSpan.FromSeconds(15)
        };

        AdapterDiscoveryReport report = await AgentAdapterFactory
            .ProbeAllAsync(codexOptions, agyOptions, cancellationToken)
            .ConfigureAwait(false);

        return new AdapterProbeSummary(
            ProbedAtUtc: report.GeneratedAtUtc,
            WorkspacePath: resolvedWorkspace,
            Results: report.Results,
            Summary: report.Summary);
    }

    public async Task<AdapterTurnExecutionOutput> StartSessionAndRunTurnAsync(
        string productSessionId,
        AuthorizedWorkspace workspace,
        string executablePath,
        string promptText,
        Action<string>? onPartialText = null,
        CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = _sessionLocks.GetOrAdd(productSessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await DisposeLiveEntryLockedAsync(productSessionId).ConfigureAwait(false);

            string provider = ProviderNames.Normalize(workspace.Provider);
            IAgentAdapter adapter = CreateAdapter(provider, executablePath, workspace);

            var pumpCts = new CancellationTokenSource();
            var entry = new LiveAdapterEntry
            {
                Adapter = adapter,
                Provider = provider,
                WorkspacePath = workspace.AbsolutePath,
                UseFullDeviceAccess = workspace.UseFullDeviceAccess,
                NativeSessionId = string.Empty,
                ProviderProfileId = "default-local",
                EventPumpCts = pumpCts,
                EventPumpTask = Task.CompletedTask
            };

            var partialBuffer = new StringBuilder();
            entry.CurrentDeltaHandler = delta =>
            {
                partialBuffer.Append(delta);
                onPartialText?.Invoke(partialBuffer.ToString());
            };

            entry.EventPumpTask = StartEventPump(productSessionId, entry);

            try
            {
                _log("INFO", "Adapter", $"Connecting {provider} adapter for new session {productSessionId}.");
                await adapter.ConnectAsync(cancellationToken).ConfigureAwait(false);

                SessionStateSnapshot created = await adapter.CreateSessionAsync(cancellationToken).ConfigureAwait(false);
                entry.NativeSessionId = created.Locator.NativeSessionId;
                entry.ProviderProfileId = created.Locator.ProviderProfileId;
                _liveAdapters[productSessionId] = entry;

                _log("INFO", "Adapter", $"Created native {provider} session '{entry.NativeSessionId}' for product session '{productSessionId}'.");

                _liveTurns[productSessionId] = new LiveTurnProgress();
                TurnSubmissionResult turn = await adapter.SendTurnAsync(
                    entry.NativeSessionId,
                    promptText,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                string finalText = !string.IsNullOrWhiteSpace(turn.FinalText)
                    ? turn.FinalText
                    : partialBuffer.ToString();

                return new AdapterTurnExecutionOutput(
                    NativeSessionId: entry.NativeSessionId,
                    ProviderProfileId: entry.ProviderProfileId,
                    NativeTurnId: turn.NativeTurnId,
                    State: turn.State,
                    FinalText: finalText,
                    ErrorMessage: turn.ErrorMessage);
            }
            catch
            {
                _liveAdapters.TryRemove(productSessionId, out _);
                await DisposeEntryAsync(entry).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _liveTurns.TryRemove(productSessionId, out _);
                entry.CurrentDeltaHandler = null;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AdapterTurnExecutionOutput> ContinueSessionTurnAsync(
        string productSessionId,
        ManagedSessionRecord session,
        AuthorizedWorkspace workspace,
        string executablePath,
        string promptText,
        Action<string>? onPartialText = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(session.NativeSessionId))
        {
            throw new InvalidOperationException($"Session '{productSessionId}' does not have a mapped native session ID.");
        }

        SemaphoreSlim gate = _sessionLocks.GetOrAdd(productSessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var partialBuffer = new StringBuilder();
            Action<string> deltaHandler = delta =>
            {
                partialBuffer.Append(delta);
                onPartialText?.Invoke(partialBuffer.ToString());
            };

            LiveAdapterEntry entry = await ResumeLockedAsync(productSessionId, session, workspace, executablePath, cancellationToken)
                .ConfigureAwait(false);
            entry.CurrentDeltaHandler = deltaHandler;

            try
            {
                _liveTurns[productSessionId] = new LiveTurnProgress();
                TurnSubmissionResult turn = await entry.Adapter.SendTurnAsync(
                    entry.NativeSessionId,
                    promptText,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                string finalText = !string.IsNullOrWhiteSpace(turn.FinalText)
                    ? turn.FinalText
                    : partialBuffer.ToString();

                return new AdapterTurnExecutionOutput(
                    NativeSessionId: entry.NativeSessionId,
                    ProviderProfileId: entry.ProviderProfileId,
                    NativeTurnId: turn.NativeTurnId,
                    State: turn.State,
                    FinalText: finalText,
                    ErrorMessage: turn.ErrorMessage);
            }
            catch (AdapterProcessExitedException)
            {
                await DisposeLiveEntryLockedAsync(productSessionId).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _liveTurns.TryRemove(productSessionId, out _);
                entry.CurrentDeltaHandler = null;
                if (session.NativeWorkspacePath is not null)
                {
                    // Release the app-server writer so Codex desktop can reopen or archive its own chat.
                    await DisposeLiveEntryLockedAsync(productSessionId).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<bool> TryReserveDesktopContinuationAsync(
        ManagedSessionRecord session, AuthorizedWorkspace workspace, string executablePath, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = _sessionLocks.GetOrAdd(session.SessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ResumeLockedAsync(session.SessionId, session, workspace, executablePath, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (AdapterProtocolException ex) when (ex.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task ReleaseDesktopContinuationAsync(string sessionId)
    {
        SemaphoreSlim gate = _sessionLocks.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeLiveEntryLockedAsync(sessionId).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<LiveAdapterEntry> ResumeLockedAsync(
        string productSessionId, ManagedSessionRecord session, AuthorizedWorkspace workspace,
        string executablePath, CancellationToken cancellationToken)
    {
        string provider = ProviderNames.Normalize(session.Provider);
        if (_liveAdapters.TryGetValue(productSessionId, out LiveAdapterEntry? existing) &&
            existing.Adapter.IsConnected && existing.Provider == provider && existing.NativeSessionId == session.NativeSessionId &&
            existing.UseFullDeviceAccess == workspace.UseFullDeviceAccess &&
            existing.UseAntigravityDesktopStorage == workspace.UseAntigravityDesktopStorage &&
            DesktopSessionMonitor.PathsMatch(existing.WorkspacePath, workspace.AbsolutePath))
        {
            return existing;
        }

        await DisposeLiveEntryLockedAsync(productSessionId).ConfigureAwait(false);
        string nativeId = session.NativeSessionId ?? throw new InvalidOperationException("Native session ID is missing.");
        IAgentAdapter adapter = CreateAdapter(provider, executablePath, workspace);
        var entry = new LiveAdapterEntry
        {
            Adapter = adapter,
            Provider = provider,
            WorkspacePath = workspace.AbsolutePath,
            UseFullDeviceAccess = workspace.UseFullDeviceAccess,
            UseAntigravityDesktopStorage = workspace.UseAntigravityDesktopStorage,
            NativeSessionId = nativeId,
            ProviderProfileId = session.ProviderProfileId,
            EventPumpCts = new CancellationTokenSource()
        };
        entry.EventPumpTask = StartEventPump(productSessionId, entry);
        try
        {
            AdapterCapabilities capabilities = await adapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (!capabilities.CanResumeSession)
            {
                throw new InvalidOperationException($"The {provider} adapter cannot resume this session.");
            }

            SessionStateSnapshot resumed = await adapter.ResumeSessionAsync(nativeId, cancellationToken).ConfigureAwait(false);
            if (resumed.Locator.NativeSessionId != nativeId)
            {
                throw new AdapterProtocolException("The agent returned a different session ID when resuming.");
            }
            entry.ProviderProfileId = resumed.Locator.ProviderProfileId;
            _liveAdapters[productSessionId] = entry;
            return entry;
        }
        catch
        {
            await DisposeEntryAsync(entry).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> InterruptSessionAsync(string productSessionId, CancellationToken cancellationToken = default)
    {
        if (!_liveAdapters.TryGetValue(productSessionId, out LiveAdapterEntry? entry) || !entry.Adapter.IsConnected)
        {
            return false;
        }

        await entry.Adapter.InterruptOrCancelAsync(entry.NativeSessionId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private IAgentAdapter CreateAdapter(string provider, string executablePath, AuthorizedWorkspace workspace)
    {
        string exe = executablePath.Trim();
        string fullWorkspace = Path.GetFullPath(workspace.AbsolutePath);

        if (provider == ProviderNames.Codex)
        {
            return AgentAdapterFactory.CreateCodexAdapter(new CodexAppServerOptions
            {
                ExecutablePath = string.IsNullOrWhiteSpace(exe) ? "codex" : exe,
                WorkspacePath = fullWorkspace,
                FullDeviceAccess = workspace.UseFullDeviceAccess,
                ServerRequestPolicy = ServerRequestPolicy.DeclineByDefault
            });
        }

        if (provider == ProviderNames.Antigravity)
        {
            var args = new List<string>();
            if (workspace.UseFullDeviceAccess)
            {
                args.AddRange(["--dangerously-skip-permissions", "--sandbox=false"]);
            }
            if (workspace.UseAntigravityDesktopStorage)
            {
                args.AddRange(["--app-data-dir", DesktopSessionMonitor.AntigravityDesktopStorage]);
            }

            return AgentAdapterFactory.CreateAntigravityAdapter(new AntigravityAcpOptions
            {
                ExecutablePath = string.IsNullOrWhiteSpace(exe) ? "agy" : exe,
                WorkspacePath = fullWorkspace,
                ExtraArguments = args,
                ServerRequestPolicy = ServerRequestPolicy.DeclineByDefault
            });
        }

        throw new ArgumentException($"Unsupported provider '{provider}'.", nameof(provider));
    }

    private Task StartEventPump(string productSessionId, LiveAdapterEntry entry)
    {
        return Task.Run(async () =>
        {
            try
            {
                await foreach (AdapterEvent ev in entry.Adapter.EventReader.ReadAllAsync(entry.EventPumpCts.Token).ConfigureAwait(false))
                {
                    if (ev.IsHistoricalReplay)
                    {
                        continue;
                    }

                    if (ev.Kind == AdapterEventKind.TextDelta && !string.IsNullOrEmpty(ev.TextDelta))
                    {
                        if (_liveTurns.TryGetValue(productSessionId, out LiveTurnProgress? progress))
                        {
                            lock (progress.Gate)
                            {
                                if (progress.TextBuffer.Length < 40_000)
                                {
                                    progress.TextBuffer.Append(ev.TextDelta);
                                }
                            }
                        }
                        entry.CurrentDeltaHandler?.Invoke(ev.TextDelta);
                    }
                    else if (ev.Kind == AdapterEventKind.ReasoningDelta && !string.IsNullOrEmpty(ev.TextDelta))
                    {
                        if (_liveTurns.TryGetValue(productSessionId, out LiveTurnProgress? progress))
                        {
                            lock (progress.Gate)
                            {
                                if (progress.ThinkingBuffer.Length < 12_000)
                                {
                                    progress.ThinkingBuffer.Append(ev.TextDelta);
                                }
                            }
                        }
                    }
                    else if (ev.Kind == AdapterEventKind.ToolActivity && !string.IsNullOrWhiteSpace(ev.StatusMessage))
                    {
                        if (_liveTurns.TryGetValue(productSessionId, out LiveTurnProgress? progress))
                        {
                            string title = ev.StatusMessage.Trim();
                            if (title.Length > 200) title = title[..200];
                            string blockStatus = ev.State switch
                            {
                                TurnLifecycleState.Completed => "success",
                                TurnLifecycleState.Failed => "error",
                                _ => "running"
                            };
                            lock (progress.Gate)
                            {
                                if (progress.ToolBlocks.Count > 0 && progress.ToolBlocks[^1].Title == title)
                                {
                                    progress.ToolBlocks[^1] = progress.ToolBlocks[^1] with { Status = blockStatus };
                                }
                                else
                                {
                                    progress.ToolBlocks.Add(new ContentBlock("tool_call", Title: title, Status: blockStatus));
                                    if (progress.ToolBlocks.Count > 24)
                                    {
                                        progress.ToolBlocks.RemoveAt(0);
                                    }
                                }
                            }
                        }
                    }
                    else if (ev.Kind == AdapterEventKind.ProcessExited)
                    {
                        _log("WARN", "Adapter", $"Adapter process for session '{productSessionId}' exited with code {ev.ExitCode}.");
                    }
                    else if (ev.Kind == AdapterEventKind.ProtocolError)
                    {
                        _log("WARN", "Adapter", $"Adapter protocol error on session '{productSessionId}': {ev.StatusMessage}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
            catch (Exception ex)
            {
                _log("WARN", "Adapter", $"Adapter event reader stopped for session '{productSessionId}': {ex.Message}");
            }
        });
    }

    private async Task DisposeLiveEntryLockedAsync(string productSessionId)
    {
        if (_liveAdapters.TryRemove(productSessionId, out LiveAdapterEntry? existing))
        {
            await DisposeEntryAsync(existing).ConfigureAwait(false);
        }
    }

    private static async Task DisposeEntryAsync(LiveAdapterEntry entry)
    {
        try
        {
            entry.EventPumpCts.Cancel();
        }
        catch
        {
            // Ignore cancellation race.
        }

        try
        {
            await entry.Adapter.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort adapter disposal.
        }

        try
        {
            await Task.WhenAny(entry.EventPumpTask, Task.Delay(500)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore pump shutdown errors.
        }

        entry.EventPumpCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string sessionId in _liveAdapters.Keys.ToList())
        {
            if (_liveAdapters.TryRemove(sessionId, out LiveAdapterEntry? entry))
            {
                await DisposeEntryAsync(entry).ConfigureAwait(false);
            }
        }

        foreach (SemaphoreSlim gate in _sessionLocks.Values)
        {
            gate.Dispose();
        }

        _sessionLocks.Clear();
    }
}
