using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentAdapters.Abstractions;
using AgentAdapters.Models;
using AgentAdapters.Transport;

namespace AgentAdapters.Antigravity;

public sealed class AntigravityAcpAdapter : IAgentAdapter
{
    private sealed class ActivePromptState
    {
        public string TurnId { get; }
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public StringBuilder TextBuffer { get; } = new();

        public ActivePromptState(string turnId) => TurnId = turnId;
    }

    private sealed class HistoryReplayCollector
    {
        public List<TurnHistoryEntry> Entries { get; } = new();
        public StringBuilder CurrentUserBuffer { get; } = new();
        public StringBuilder CurrentAssistantBuffer { get; } = new();

        public void FlushTurn(int index)
        {
            if (CurrentUserBuffer.Length == 0 && CurrentAssistantBuffer.Length == 0)
            {
                return;
            }

            Entries.Add(new TurnHistoryEntry(
                NativeTurnId: $"replayed-turn-{index}",
                State: TurnLifecycleState.Completed,
                UserText: CurrentUserBuffer.Length > 0 ? CurrentUserBuffer.ToString() : null,
                AssistantSummary: CurrentAssistantBuffer.Length > 0 ? CurrentAssistantBuffer.ToString() : null));

            CurrentUserBuffer.Clear();
            CurrentAssistantBuffer.Clear();
        }
    }

    private readonly AntigravityAcpOptions _options;
    private readonly IServerRequestHandler _serverRequestHandler;
    private readonly Channel<AdapterEvent> _eventChannel;
    private readonly ConcurrentDictionary<string, SessionStateSnapshot> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActivePromptState> _activePrompts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HistoryReplayCollector> _replayingSessions = new(StringComparer.Ordinal);
    private readonly object _bufferGate = new();

    private StdioJsonRpcClient? _client;
    private AdapterCapabilities? _capabilities;
    private AcpNegotiatedFeatures? _negotiatedFeatures;
    private long _eventSequence;
    private long _turnSequence;
    private int _disposed;

    public AntigravityAcpAdapter(
        AntigravityAcpOptions options,
        IServerRequestHandler? serverRequestHandler = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _serverRequestHandler = serverRequestHandler ?? new DefaultServerRequestHandler(options.ServerRequestPolicy);
        _eventChannel = Channel.CreateUnbounded<AdapterEvent>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });
    }

    public AgentProviderKind Provider => AgentProviderKind.Antigravity;

    public bool IsConnected => _client?.IsRunning == true && _capabilities is not null;

    public AdapterCapabilities? Capabilities => _capabilities;

    public ChannelReader<AdapterEvent> EventReader => _eventChannel.Reader;

    public async Task<AdapterProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<string> args = _options.BuildArguments();

        if (!Directory.Exists(_options.WorkspacePath))
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Antigravity,
                Availability: AdapterAvailabilityStatus.WorkspaceInvalid,
                Summary: $"Workspace directory does not exist: {_options.WorkspacePath}",
                RemediationHint: "Pass an existing local workspace directory via --workspace.",
                Capabilities: null,
                Process: CreateUnstartedSnapshot(null, args),
                NativeEvidence: GetNativeSessionEvidence(managedVerified: false),
                ErrorDetail: "Workspace directory not found.",
                ProbedAtUtc: now);
        }

        string? resolvedExe = ExecutableResolver.Resolve(_options.ExecutablePath);
        if (resolvedExe is null)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Antigravity,
                Availability: AdapterAvailabilityStatus.ExecutableNotFound,
                Summary: $"Antigravity CLI ('agy') executable not found: {_options.ExecutablePath}",
                RemediationHint: "Install Antigravity CLI ('agy') or pass an explicit executable path via --agy-exe.",
                Capabilities: null,
                Process: CreateUnstartedSnapshot(null, args),
                NativeEvidence: GetNativeSessionEvidence(managedVerified: false),
                ErrorDetail: $"Unable to resolve '{_options.ExecutablePath}' on disk or PATH.",
                ProbedAtUtc: now);
        }

        await using var probeClient = new StdioJsonRpcClient(
            _options.ExecutablePath,
            resolvedExe,
            args,
            _options.WorkspacePath,
            _options.EnvironmentVariables,
            _options.StderrBufferCapacity);

        try
        {
            probeClient.Start();
            (AdapterCapabilities caps, _) = await PerformHandshakeAsync(probeClient, cancellationToken).ConfigureAwait(false);
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Antigravity,
                Availability: AdapterAvailabilityStatus.Available,
                Summary: $"Antigravity ACP handshake succeeded ({caps.ServerName ?? "agy-acp"}, {caps.ProtocolVersion}).",
                RemediationHint: null,
                Capabilities: caps,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(managedVerified: true),
                ErrorDetail: null,
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (AdapterTimeoutException ex)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Antigravity,
                Availability: AdapterAvailabilityStatus.TimedOut,
                Summary: $"Antigravity ACP handshake timed out after {ex.Timeout.TotalSeconds:F1}s.",
                RemediationHint: "Check stderr diagnostics and verify the selected binary supports 'agy acp' over stdio.",
                Capabilities: null,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(managedVerified: false),
                ErrorDetail: ex.Message,
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (AdapterProcessExitedException ex)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Antigravity,
                Availability: AdapterAvailabilityStatus.ProcessExitedEarly,
                Summary: $"Antigravity ACP exited during handshake (code {ex.ExitCode?.ToString() ?? "unknown"}).",
                RemediationHint: "Inspect RecentStderrLines for authentication, CLI version, or flag errors.",
                Capabilities: null,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(managedVerified: false),
                ErrorDetail: ex.Message,
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Antigravity,
                Availability: AdapterAvailabilityStatus.HandshakeFailed,
                Summary: $"Antigravity ACP handshake failed: {ex.Message}",
                RemediationHint: "Verify 'agy acp' stdio JSON-RPC support on this host.",
                Capabilities: null,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(managedVerified: false),
                ErrorDetail: ex.ToString(),
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    public async Task<AdapterCapabilities> ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (IsConnected && _capabilities is not null)
        {
            return _capabilities;
        }

        if (!Directory.Exists(_options.WorkspacePath))
        {
            throw new AdapterUnavailableException(
                AdapterAvailabilityStatus.WorkspaceInvalid,
                $"Workspace directory does not exist: {_options.WorkspacePath}");
        }

        string? resolvedExe = ExecutableResolver.Resolve(_options.ExecutablePath);
        if (resolvedExe is null)
        {
            throw new AdapterUnavailableException(
                AdapterAvailabilityStatus.ExecutableNotFound,
                $"Antigravity CLI ('agy') executable not found: {_options.ExecutablePath}");
        }

        var client = new StdioJsonRpcClient(
            _options.ExecutablePath,
            resolvedExe,
            _options.BuildArguments(),
            _options.WorkspacePath,
            _options.EnvironmentVariables,
            _options.StderrBufferCapacity);

        client.OnNotification = HandleNotificationAsync;
        client.OnServerRequest = HandleServerRequestAsync;
        client.OnStderrLine = line => EmitEvent(AdapterEventKind.StderrLine, statusMessage: line);
        client.OnProcessExited = HandleProcessExited;
        client.OnProtocolNoise = (raw, reason) =>
            EmitEvent(AdapterEventKind.ProtocolError, statusMessage: reason, rawPayloadJson: raw);

        client.Start();
        _client = client;

        try
        {
            (_capabilities, _negotiatedFeatures) = await PerformHandshakeAsync(client, cancellationToken).ConfigureAwait(false);
            EmitEvent(
                AdapterEventKind.Connected,
                statusMessage: $"Connected to {_capabilities.ServerName ?? "agy-acp"} ({_capabilities.ProtocolVersion})",
                rawPayloadJson: _capabilities.RawCapabilitiesJson);
            return _capabilities;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            _client = null;
            _capabilities = null;
            _negotiatedFeatures = null;
            throw;
        }
    }

    public async Task<SessionStateSnapshot> CreateSessionAsync(CancellationToken cancellationToken = default)
    {
        StdioJsonRpcClient client = EnsureConnected();

        var parameters = new JsonObject
        {
            ["cwd"] = Path.GetFullPath(_options.WorkspacePath),
            ["mcpServers"] = new JsonArray()
        };

        JsonElement result = await client.SendRequestAsync(
            "session/new",
            parameters,
            _options.RequestTimeout,
            cancellationToken).ConfigureAwait(false);

        string sessionId = JsonRpcCodec.TryGetString(result, "sessionId", "id")
            ?? throw new AdapterProtocolException("ACP session/new response did not contain a sessionId.", rawPayloadJson: result.GetRawText());

        var locator = new SessionLocator(
            AgentProviderKind.Antigravity,
            _options.ProviderProfileId,
            sessionId,
            Path.GetFullPath(_options.WorkspacePath));

        var snapshot = new SessionStateSnapshot(
            Locator: locator,
            HistoryTurns: Array.Empty<TurnHistoryEntry>(),
            ActiveTurn: null,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            IsReconciled: true);

        _sessions[sessionId] = snapshot;

        EmitEvent(
            AdapterEventKind.SessionCreated,
            nativeSessionId: sessionId,
            state: TurnLifecycleState.Idle,
            statusMessage: $"Created Antigravity ACP session '{sessionId}'.",
            rawMethod: "session/new",
            rawPayloadJson: result.GetRawText());

        return snapshot;
    }

    public async Task<IReadOnlyDictionary<string, string?>> ListLocalSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        StdioJsonRpcClient client = EnsureConnected();
        var sessions = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var parameters = new JsonObject();
            if (cursor is not null) parameters["cursor"] = cursor;
            JsonElement result = await client.SendRequestAsync(
                "session/list", parameters, _options.RequestTimeout, cancellationToken).ConfigureAwait(false);
            if (!result.TryGetProperty("sessions", out JsonElement page) || page.ValueKind != JsonValueKind.Array) break;
            foreach (JsonElement item in page.EnumerateArray())
            {
                if (JsonRpcCodec.TryGetString(item, "sessionId", "id") is { } id)
                {
                    sessions[id] = JsonRpcCodec.TryGetString(item, "cwd");
                }
            }
            string? next = JsonRpcCodec.TryGetString(result, "nextCursor");
            if (string.IsNullOrEmpty(next) || next == cursor) break;
            cursor = next;
        } while (true);
        return sessions;
    }

    public async Task<SessionStateSnapshot> ResumeSessionAsync(
        string nativeSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        StdioJsonRpcClient client = EnsureConnected();
        AcpNegotiatedFeatures features = _negotiatedFeatures
            ?? throw new AdapterUnavailableException(AdapterAvailabilityStatus.Unavailable, "ACP capabilities were not negotiated.");

        if (!features.SupportsLoadSession && !features.SupportsResumeSession)
        {
            throw new AdapterProtocolException(
                $"Antigravity ACP server did not advertise 'loadSession' or 'sessionCapabilities.resume' during initialize; cannot resume session '{nativeSessionId}'.");
        }

        string method = features.SupportsLoadSession ? "session/load" : "session/resume";
        var collector = new HistoryReplayCollector();
        _replayingSessions[nativeSessionId] = collector;

        try
        {
            var parameters = new JsonObject
            {
                ["sessionId"] = nativeSessionId,
                ["cwd"] = Path.GetFullPath(_options.WorkspacePath),
                ["mcpServers"] = new JsonArray()
            };

            JsonElement result = await client.SendRequestAsync(
                method,
                parameters,
                _options.RequestTimeout,
                cancellationToken).ConfigureAwait(false);

            lock (_bufferGate)
            {
                collector.FlushTurn(collector.Entries.Count + 1);
            }

            var locator = new SessionLocator(
                AgentProviderKind.Antigravity,
                _options.ProviderProfileId,
                nativeSessionId,
                Path.GetFullPath(_options.WorkspacePath));

            var snapshot = new SessionStateSnapshot(
                Locator: locator,
                HistoryTurns: collector.Entries.ToArray(),
                ActiveTurn: null,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                IsReconciled: true);

            _sessions[nativeSessionId] = snapshot;

            EmitEvent(
                AdapterEventKind.SessionResumed,
                nativeSessionId: nativeSessionId,
                state: TurnLifecycleState.Idle,
                statusMessage: $"Resumed Antigravity ACP session '{nativeSessionId}' via '{method}' (replayedTurns={snapshot.HistoryTurns.Count}).",
                rawMethod: method,
                rawPayloadJson: result.GetRawText());

            return snapshot;
        }
        finally
        {
            _replayingSessions.TryRemove(nativeSessionId, out _);
        }
    }

    public Task<SessionStateSnapshot> GetSessionStateAsync(
        string nativeSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        cancellationToken.ThrowIfCancellationRequested();

        if (_sessions.TryGetValue(nativeSessionId, out SessionStateSnapshot? existing))
        {
            ActiveTurnSnapshot? activeTurn = _activePrompts.TryGetValue(nativeSessionId, out ActivePromptState? prompt)
                ? new ActiveTurnSnapshot(prompt.TurnId, TurnLifecycleState.Running, prompt.StartedAtUtc, IsAttachedToLiveStream: true)
                : null;

            return Task.FromResult(existing with
            {
                ActiveTurn = activeTurn,
                CapturedAtUtc = DateTimeOffset.UtcNow
            });
        }

        var locator = new SessionLocator(
            AgentProviderKind.Antigravity,
            _options.ProviderProfileId,
            nativeSessionId,
            Path.GetFullPath(_options.WorkspacePath));

        return Task.FromResult(new SessionStateSnapshot(
            Locator: locator,
            HistoryTurns: Array.Empty<TurnHistoryEntry>(),
            ActiveTurn: null,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            IsReconciled: false));
    }

    public async Task<TurnSubmissionResult> SendTurnAsync(
        string nativeSessionId,
        string promptText,
        TurnSubmissionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        ArgumentNullException.ThrowIfNull(promptText);
        StdioJsonRpcClient client = EnsureConnected();

        if (options?.SteerIfActive == true)
        {
            throw new AdapterProtocolException("Antigravity ACP does not support steering an active turn; wait for completion or cancel first.");
        }

        SessionLocator locator = _sessions.TryGetValue(nativeSessionId, out SessionStateSnapshot? existing)
            ? existing.Locator
            : new SessionLocator(AgentProviderKind.Antigravity, _options.ProviderProfileId, nativeSessionId, Path.GetFullPath(_options.WorkspacePath));

        string syntheticTurnId = $"acp-turn-{Interlocked.Increment(ref _turnSequence)}";
        var promptState = new ActivePromptState(syntheticTurnId);
        if (!_activePrompts.TryAdd(nativeSessionId, promptState))
        {
            throw new AdapterException($"ACP session '{nativeSessionId}' already has an active prompt in progress.");
        }

        EmitEvent(
            AdapterEventKind.TurnStarted,
            nativeSessionId: nativeSessionId,
            nativeTurnId: syntheticTurnId,
            state: TurnLifecycleState.Running,
            rawMethod: "session/prompt");

        try
        {
            var parameters = new JsonObject
            {
                ["sessionId"] = nativeSessionId,
                ["prompt"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = promptText
                    }
                }
            };

            JsonElement result;
            try
            {
                result = await client.SendRequestAsync(
                    "session/prompt",
                    parameters,
                    _options.TurnTimeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AdapterTimeoutException)
            {
                EmitEvent(
                    AdapterEventKind.Timeout,
                    nativeSessionId: nativeSessionId,
                    nativeTurnId: syntheticTurnId,
                    statusMessage: $"ACP prompt timed out after {_options.TurnTimeout.TotalSeconds:F1}s.");
                await BestEffortCancelAsync(client, nativeSessionId).ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                await BestEffortCancelAsync(client, nativeSessionId).ConfigureAwait(false);
                throw;
            }

            string? stopReason = JsonRpcCodec.TryGetString(result, "stopReason");
            string nativeTurnId = JsonRpcCodec.TryGetString(result, "turnId", "messageId") ?? syntheticTurnId;
            TurnLifecycleState finalState = AntigravityProtocolMapper.ParseStopReason(stopReason);

            string finalText;
            lock (_bufferGate)
            {
                finalText = promptState.TextBuffer.ToString();
            }

            RecordCompletedTurn(locator, nativeTurnId, finalState, promptText, finalText, errorMessage: null);

            EmitEvent(
                AdapterEventKind.TurnCompleted,
                nativeSessionId: nativeSessionId,
                nativeTurnId: nativeTurnId,
                state: finalState,
                statusMessage: stopReason ?? "completed",
                rawMethod: "session/prompt",
                rawPayloadJson: result.GetRawText());

            return new TurnSubmissionResult(
                Locator: locator,
                NativeTurnId: nativeTurnId,
                State: finalState,
                FinalText: finalText,
                StopReason: stopReason ?? "end_turn",
                ErrorMessage: null,
                CompletedAtUtc: DateTimeOffset.UtcNow,
                UsedSteer: false);
        }
        finally
        {
            _activePrompts.TryRemove(nativeSessionId, out _);
        }
    }

    public async Task InterruptOrCancelAsync(
        string nativeSessionId,
        string? nativeTurnId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        StdioJsonRpcClient client = EnsureConnected();

        var parameters = new JsonObject
        {
            ["sessionId"] = nativeSessionId
        };

        await client.SendNotificationAsync("session/cancel", parameters, cancellationToken).ConfigureAwait(false);

        EmitEvent(
            AdapterEventKind.StatusChanged,
            nativeSessionId: nativeSessionId,
            nativeTurnId: nativeTurnId,
            state: TurnLifecycleState.Cancelled,
            statusMessage: "Sent ACP session/cancel notification.",
            rawMethod: "session/cancel");
    }

    public ProcessDiagnosticSnapshot GetDiagnosticsSnapshot()
    {
        if (_client is not null)
        {
            return _client.GetDiagnosticsSnapshot();
        }

        return CreateUnstartedSnapshot(
            ExecutableResolver.Resolve(_options.ExecutablePath),
            _options.BuildArguments());
    }

    public NativeSessionEvidence GetNativeSessionEvidence() =>
        GetNativeSessionEvidence(managedVerified: IsConnected);

    private NativeSessionEvidence GetNativeSessionEvidence(bool managedVerified)
    {
        return new NativeSessionEvidence(
            Provider: AgentProviderKind.Antigravity,
            ManagedSessionStatus: managedVerified ? EvidenceStatus.Verified : EvidenceStatus.Unverified,
            NativeHistoryStatus: EvidenceStatus.Unverified,
            NativeLiveStatusStatus: EvidenceStatus.Unverified,
            NativeControlStatus: EvidenceStatus.Unsupported,
            Summary: "Managed stdio sessions use official 'agy acp'. Native Antigravity desktop/IDE session control is NOT provided by ACP and requires separate evidence.",
            EvidenceNotes:
            [
                "Managed path: 'agy acp' stdio JSON-RPC (initialize -> session/new|session/load|session/resume -> session/prompt|session/cancel + session/update).",
                "Tool permissions: clientCapabilities.fs and clientCapabilities.terminal are set to false so execution permissions remain governed by Antigravity itself.",
                "Native desktop/IDE sessions: 'agy acp' spawns an isolated CLI ACP session. Native desktop session discovery/subscription/control must be separately verified and recorded in the Windows/Linux matrix."
            ],
            CapturedAtUtc: DateTimeOffset.UtcNow);
    }

    private async Task<(AdapterCapabilities Capabilities, AcpNegotiatedFeatures Features)> PerformHandshakeAsync(
        StdioJsonRpcClient client,
        CancellationToken cancellationToken)
    {
        var initParams = new JsonObject
        {
            ["protocolVersion"] = _options.ProtocolVersion,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject
                {
                    ["readTextFile"] = false,
                    ["writeTextFile"] = false
                },
                ["terminal"] = false
            },
            ["clientInfo"] = new JsonObject
            {
                ["name"] = _options.ClientName,
                ["title"] = _options.ClientTitle,
                ["version"] = _options.ClientVersion
            }
        };

        JsonElement result = await client.SendRequestAsync(
            "initialize",
            initParams,
            _options.StartupTimeout,
            cancellationToken).ConfigureAwait(false);

        return AntigravityProtocolMapper.ParseInitializeResult(result);
    }

    private Task HandleNotificationAsync(IncomingRpcMessage message)
    {
        string method = message.Method ?? string.Empty;
        JsonElement p = message.Params ?? default;

        if (!string.Equals(method, "session/update", StringComparison.Ordinal))
        {
            EmitEvent(
                AdapterEventKind.StatusChanged,
                statusMessage: method,
                rawMethod: method,
                rawPayloadJson: message.RawJson);
            return Task.CompletedTask;
        }

        string? sessionId = p.ValueKind == JsonValueKind.Object
            ? JsonRpcCodec.TryGetString(p, "sessionId")
            : null;
        bool isReplay = sessionId is not null && _replayingSessions.ContainsKey(sessionId);

        string? activeTurnId = null;
        if (!isReplay && sessionId is not null && _activePrompts.TryGetValue(sessionId, out ActivePromptState? promptState))
        {
            activeTurnId = promptState.TurnId;
        }

        if (p.ValueKind != JsonValueKind.Object ||
            !p.TryGetProperty("update", out JsonElement updateEl) ||
            updateEl.ValueKind != JsonValueKind.Object)
        {
            EmitEvent(
                AdapterEventKind.StatusChanged,
                nativeSessionId: sessionId,
                nativeTurnId: activeTurnId,
                isHistoricalReplay: isReplay,
                rawMethod: method,
                rawPayloadJson: message.RawJson);
            return Task.CompletedTask;
        }

        string updateKind = JsonRpcCodec.TryGetString(updateEl, "sessionUpdate") ?? "unknown";
        string? text = AntigravityProtocolMapper.ExtractUpdateText(updateEl);
        string? itemId = JsonRpcCodec.TryGetString(updateEl, "toolCallId", "id");

        switch (updateKind)
        {
            case "agent_message_chunk":
            {
                if (isReplay && sessionId is not null && _replayingSessions.TryGetValue(sessionId, out HistoryReplayCollector? collector) && !string.IsNullOrEmpty(text))
                {
                    lock (_bufferGate)
                    {
                        collector.CurrentAssistantBuffer.Append(text);
                    }
                }
                else if (!isReplay && sessionId is not null && _activePrompts.TryGetValue(sessionId, out ActivePromptState? active) && !string.IsNullOrEmpty(text))
                {
                    lock (_bufferGate)
                    {
                        active.TextBuffer.Append(text);
                    }
                }

                EmitEvent(
                    AdapterEventKind.TextDelta,
                    nativeSessionId: sessionId,
                    nativeTurnId: activeTurnId,
                    nativeItemId: itemId,
                    textDelta: text,
                    isHistoricalReplay: isReplay,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "agent_thought_chunk":
            {
                EmitEvent(
                    AdapterEventKind.ReasoningDelta,
                    nativeSessionId: sessionId,
                    nativeTurnId: activeTurnId,
                    nativeItemId: itemId,
                    textDelta: text,
                    isHistoricalReplay: isReplay,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "user_message_chunk":
            {
                if (isReplay && sessionId is not null && _replayingSessions.TryGetValue(sessionId, out HistoryReplayCollector? collector) && !string.IsNullOrEmpty(text))
                {
                    lock (_bufferGate)
                    {
                        if (collector.CurrentAssistantBuffer.Length > 0)
                        {
                            collector.FlushTurn(collector.Entries.Count + 1);
                        }

                        collector.CurrentUserBuffer.Append(text);
                    }
                }

                EmitEvent(
                    AdapterEventKind.StatusChanged,
                    nativeSessionId: sessionId,
                    nativeTurnId: activeTurnId,
                    textDelta: text,
                    statusMessage: "user_message_chunk",
                    isHistoricalReplay: isReplay,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "tool_call":
            case "tool_call_update":
            {
                string? title = JsonRpcCodec.TryGetString(updateEl, "title", "status");
                EmitEvent(
                    AdapterEventKind.ToolActivity,
                    nativeSessionId: sessionId,
                    nativeTurnId: activeTurnId,
                    nativeItemId: itemId,
                    statusMessage: $"{updateKind}: {title ?? "activity"}",
                    isHistoricalReplay: isReplay,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            default:
            {
                EmitEvent(
                    AdapterEventKind.StatusChanged,
                    nativeSessionId: sessionId,
                    nativeTurnId: activeTurnId,
                    nativeItemId: itemId,
                    statusMessage: updateKind,
                    isHistoricalReplay: isReplay,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }
        }

        return Task.CompletedTask;
    }

    private async Task<(bool IsError, JsonNode? Result, int ErrorCode, string? ErrorMessage)> HandleServerRequestAsync(
        IncomingRpcMessage message)
    {
        string requestId = message.IdKey ?? string.Empty;
        string method = message.Method ?? string.Empty;
        string? sessionId = message.Params is JsonElement p ? JsonRpcCodec.TryGetString(p, "sessionId") : null;
        string? activeTurnId = sessionId is not null && _activePrompts.TryGetValue(sessionId, out ActivePromptState? prompt)
            ? prompt.TurnId
            : null;

        EmitEvent(
            AdapterEventKind.ServerRequestReceived,
            nativeSessionId: sessionId,
            nativeTurnId: activeTurnId,
            state: TurnLifecycleState.WaitingForApproval,
            statusMessage: $"ACP server request '{method}' received.",
            serverRequestId: requestId,
            rawMethod: method,
            rawPayloadJson: message.RawJson);

        var context = new ServerRequestContext(
            Provider: AgentProviderKind.Antigravity,
            RequestId: requestId,
            Method: method,
            Params: message.Params,
            NativeSessionId: sessionId,
            NativeTurnId: activeTurnId);

        ServerRequestDecision decision = await _serverRequestHandler
            .HandleAsync(context, CancellationToken.None)
            .ConfigureAwait(false);

        EmitEvent(
            AdapterEventKind.ServerRequestResponded,
            nativeSessionId: sessionId,
            nativeTurnId: activeTurnId,
            statusMessage: decision.Summary ?? (decision.IsError ? decision.ErrorMessage : "Responded"),
            serverRequestId: requestId,
            rawMethod: method,
            rawPayloadJson: decision.Result?.ToJsonString());

        return (decision.IsError, decision.Result, decision.ErrorCode, decision.ErrorMessage);
    }

    private void HandleProcessExited(int? exitCode)
    {
        EmitEvent(
            AdapterEventKind.ProcessExited,
            statusMessage: $"Antigravity ACP process exited (code {exitCode?.ToString() ?? "unknown"}).",
            exitCode: exitCode);
    }

    private static async Task BestEffortCancelAsync(StdioJsonRpcClient client, string sessionId)
    {
        try
        {
            if (client.IsRunning)
            {
                await client.SendNotificationAsync(
                    "session/cancel",
                    new JsonObject { ["sessionId"] = sessionId },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort cancellation.
        }
    }

    private void RecordCompletedTurn(
        SessionLocator locator,
        string turnId,
        TurnLifecycleState state,
        string promptText,
        string finalText,
        string? errorMessage)
    {
        var entry = new TurnHistoryEntry(
            NativeTurnId: turnId,
            State: state,
            UserText: promptText,
            AssistantSummary: finalText,
            CompletedAtUtc: DateTimeOffset.UtcNow,
            ErrorMessage: errorMessage);

        _sessions.AddOrUpdate(
            locator.NativeSessionId,
            _ => new SessionStateSnapshot(
                Locator: locator,
                HistoryTurns: [entry],
                ActiveTurn: null,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                IsReconciled: true),
            (_, existing) =>
            {
                var updated = new List<TurnHistoryEntry>(existing.HistoryTurns.Count + 1);
                updated.AddRange(existing.HistoryTurns);
                updated.Add(entry);
                return existing with
                {
                    HistoryTurns = updated,
                    ActiveTurn = null,
                    CapturedAtUtc = DateTimeOffset.UtcNow
                };
            });
    }

    private StdioJsonRpcClient EnsureConnected()
    {
        if (_client is null || !_client.IsRunning || _capabilities is null)
        {
            throw new AdapterUnavailableException(
                AdapterAvailabilityStatus.Unavailable,
                "Antigravity ACP adapter is not connected. Call ConnectAsync first.",
                _client?.GetRecentStderrLines());
        }

        return _client;
    }

    private ProcessDiagnosticSnapshot CreateUnstartedSnapshot(string? resolvedExe, IReadOnlyList<string> args) =>
        new(
            ProcessId: null,
            ConfiguredExecutable: _options.ExecutablePath,
            ResolvedExecutablePath: resolvedExe,
            Arguments: args,
            WorkspacePath: _options.WorkspacePath,
            IsRunning: false,
            ExitCode: null,
            StartedAtUtc: null,
            ExitedAtUtc: null,
            RecentStderrLines: Array.Empty<string>());

    private void EmitEvent(
        AdapterEventKind kind,
        string? nativeSessionId = null,
        string? nativeTurnId = null,
        string? nativeItemId = null,
        string? textDelta = null,
        TurnLifecycleState? state = null,
        string? statusMessage = null,
        bool isHistoricalReplay = false,
        string? serverRequestId = null,
        string? rawMethod = null,
        string? rawPayloadJson = null,
        int? exitCode = null)
    {
        long seq = Interlocked.Increment(ref _eventSequence);
        var ev = new AdapterEvent(
            Sequence: seq,
            TimestampUtc: DateTimeOffset.UtcNow,
            Provider: AgentProviderKind.Antigravity,
            Kind: kind,
            NativeSessionId: nativeSessionId,
            NativeTurnId: nativeTurnId,
            NativeItemId: nativeItemId,
            TextDelta: textDelta,
            State: state,
            StatusMessage: statusMessage,
            IsHistoricalReplay: isHistoricalReplay,
            ServerRequestId: serverRequestId,
            RawMethod: rawMethod,
            RawPayloadJson: rawPayloadJson,
            ExitCode: exitCode);

        _eventChannel.Writer.TryWrite(ev);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
        }

        _eventChannel.Writer.TryComplete();
    }
}
