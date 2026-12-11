using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentAdapters.Abstractions;
using AgentAdapters.Models;
using AgentAdapters.Transport;

namespace AgentAdapters.Codex;

public sealed record CodexLocalThread(
    string Id, string Title, string WorkspacePath, string? RolloutPath, DateTimeOffset UpdatedAtUtc, string? RuntimeStatus);

public sealed record CodexLocalTurn(string? Status, string? LastAnswer, string? ErrorMessage = null,
    bool HasCompletionTime = false, string? Id = null, long? StartedAtUnixSeconds = null);
public sealed record CodexChatMessage(string Id, string Role, string Text);

public sealed class CodexAppServerAdapter : IAgentAdapter
{
    private sealed class ActiveTurnTracker
    {
        public string SessionId { get; }
        public string? TurnId { get; set; }
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public StringBuilder TextBuffer { get; } = new();
        public TaskCompletionSource<TurnCompletionSignal> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ActiveTurnTracker(string sessionId) => SessionId = sessionId;
    }

    private sealed record TurnCompletionSignal(
        string TurnId,
        TurnLifecycleState State,
        string? ErrorMessage);

    private readonly CodexAppServerOptions _options;
    private readonly IServerRequestHandler _serverRequestHandler;
    private readonly Channel<AdapterEvent> _eventChannel;
    private readonly ConcurrentDictionary<string, SessionStateSnapshot> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveTurnTracker> _activeTurns = new(StringComparer.Ordinal);
    private readonly object _turnGate = new();

    private StdioJsonRpcClient? _client;
    private AdapterCapabilities? _capabilities;
    private long _eventSequence;
    private int _disposed;

    public CodexAppServerAdapter(
        CodexAppServerOptions options,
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

    public AgentProviderKind Provider => AgentProviderKind.Codex;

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
                Provider: AgentProviderKind.Codex,
                Availability: AdapterAvailabilityStatus.WorkspaceInvalid,
                Summary: $"Workspace directory does not exist: {_options.WorkspacePath}",
                RemediationHint: "Pass an existing local workspace directory via --workspace.",
                Capabilities: null,
                Process: CreateUnstartedSnapshot(null, args),
                NativeEvidence: GetNativeSessionEvidence(),
                ErrorDetail: "Workspace directory not found.",
                ProbedAtUtc: now);
        }

        string? resolvedExe = ExecutableResolver.Resolve(_options.ExecutablePath);
        if (resolvedExe is null)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Codex,
                Availability: AdapterAvailabilityStatus.ExecutableNotFound,
                Summary: $"Codex executable not found: {_options.ExecutablePath}",
                RemediationHint: "Install Codex CLI or pass an explicit executable path via --codex-exe.",
                Capabilities: null,
                Process: CreateUnstartedSnapshot(null, args),
                NativeEvidence: GetNativeSessionEvidence(),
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
            AdapterCapabilities caps = await PerformHandshakeAsync(probeClient, cancellationToken).ConfigureAwait(false);
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Codex,
                Availability: AdapterAvailabilityStatus.Available,
                Summary: $"Codex App Server handshake succeeded ({caps.ServerName ?? "codex"}).",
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
                Provider: AgentProviderKind.Codex,
                Availability: AdapterAvailabilityStatus.TimedOut,
                Summary: $"Codex App Server handshake timed out after {ex.Timeout.TotalSeconds:F1}s.",
                RemediationHint: "Check stderr diagnostics and verify the selected binary supports 'app-server' over stdio.",
                Capabilities: null,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(),
                ErrorDetail: ex.Message,
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (AdapterProcessExitedException ex)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Codex,
                Availability: AdapterAvailabilityStatus.ProcessExitedEarly,
                Summary: $"Codex App Server exited during handshake (code {ex.ExitCode?.ToString() ?? "unknown"}).",
                RemediationHint: "Inspect RecentStderrLines for authentication, flag, or binary compatibility errors.",
                Capabilities: null,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(),
                ErrorDetail: ex.Message,
                ProbedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            return new AdapterProbeResult(
                Provider: AgentProviderKind.Codex,
                Availability: AdapterAvailabilityStatus.HandshakeFailed,
                Summary: $"Codex App Server handshake failed: {ex.Message}",
                RemediationHint: "Verify Codex CLI version and app-server stdio support.",
                Capabilities: null,
                Process: probeClient.GetDiagnosticsSnapshot(),
                NativeEvidence: GetNativeSessionEvidence(),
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
                $"Codex executable not found: {_options.ExecutablePath}");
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
            _capabilities = await PerformHandshakeAsync(client, cancellationToken).ConfigureAwait(false);
            EmitEvent(
                AdapterEventKind.Connected,
                statusMessage: $"Connected to {_capabilities.ServerName ?? "codex-app-server"}",
                rawPayloadJson: _capabilities.RawCapabilitiesJson);
            return _capabilities;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            _client = null;
            _capabilities = null;
            throw;
        }
    }

    public async Task<SessionStateSnapshot> CreateSessionAsync(CancellationToken cancellationToken = default)
    {
        StdioJsonRpcClient client = EnsureConnected();

        var parameters = new JsonObject
        {
            ["cwd"] = Path.GetFullPath(_options.WorkspacePath)
        };
        ApplyThreadPermissions(parameters);
        if (!string.IsNullOrWhiteSpace(_options.Model))
        {
            parameters["model"] = _options.Model;
        }

        JsonElement result = await client.SendRequestAsync(
            "thread/start",
            parameters,
            _options.RequestTimeout,
            cancellationToken).ConfigureAwait(false);

        string threadId = CodexProtocolMapper.ExtractThreadId(result)
            ?? throw new AdapterProtocolException("Codex thread/start response did not contain a thread id.", rawPayloadJson: result.GetRawText());

        SessionStateSnapshot snapshot = CodexProtocolMapper.ParseThreadSnapshot(
            result,
            threadId,
            _options.ProviderProfileId,
            _options.WorkspacePath,
            isReconnect: false,
            isAttachedToLiveStream: true);

        _sessions[threadId] = snapshot;

        EmitEvent(
            AdapterEventKind.SessionCreated,
            nativeSessionId: threadId,
            state: TurnLifecycleState.Idle,
            statusMessage: $"Created Codex thread '{threadId}'.",
            rawMethod: "thread/start",
            rawPayloadJson: result.GetRawText());

        return snapshot;
    }

    public async Task<IReadOnlyList<CodexLocalThread>> ListLocalThreadsAsync(int maxCount, CancellationToken cancellationToken)
    {
        var threads = new List<CodexLocalThread>();
        string? cursor = null;
        do
        {
            JsonElement page = await ReadLocalThreadPageAsync(archived: false, cursor, cancellationToken).ConfigureAwait(false);
            foreach (JsonElement item in page.GetProperty("data").EnumerateArray())
            {
                string? id = Text(item, "id");
                string? cwd = Text(item, "cwd");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(cwd) ||
                    !item.TryGetProperty("updatedAt", out JsonElement updated) || !updated.TryGetInt64(out long unixSeconds))
                {
                    continue;
                }

                string? status = item.TryGetProperty("status", out JsonElement runtime) && runtime.ValueKind == JsonValueKind.Object
                    ? Text(runtime, "type")
                    : null;
                string title = Text(item, "name") ?? Text(item, "preview") ?? "Codex 会话";
                threads.Add(new CodexLocalThread(
                    id, title, cwd, Text(item, "path"), DateTimeOffset.FromUnixTimeSeconds(unixSeconds), status));
                if (threads.Count >= maxCount) return threads;
            }
            cursor = Text(page, "nextCursor");
        } while (!string.IsNullOrEmpty(cursor));
        return threads;
    }

    public async Task<IReadOnlySet<string>> ListArchivedLocalThreadIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            JsonElement page = await ReadLocalThreadPageAsync(archived: true, cursor, cancellationToken).ConfigureAwait(false);
            foreach (JsonElement item in page.GetProperty("data").EnumerateArray())
            {
                if (Text(item, "id") is { } id) ids.Add(id);
            }
            cursor = Text(page, "nextCursor");
        } while (!string.IsNullOrEmpty(cursor));

        return ids;
    }

    private Task<JsonElement> ReadLocalThreadPageAsync(bool archived, string? cursor, CancellationToken cancellationToken) =>
        EnsureConnected().SendRequestAsync(
            "thread/list",
            new JsonObject
            {
                ["limit"] = archived ? 100 : 50,
                ["sortKey"] = "updated_at",
                ["archived"] = archived,
                ["cursor"] = cursor,
                ["sourceKinds"] = new JsonArray("cli", "vscode", "exec", "appServer", "unknown"),
                ["modelProviders"] = new JsonArray(),
                ["useStateDbOnly"] = true
            },
            _options.RequestTimeout,
            cancellationToken);

    public async Task<CodexLocalTurn> ReadLatestLocalTurnAsync(string threadId, CancellationToken cancellationToken)
    {
        JsonElement result = await ReadLocalTurnPageAsync(threadId, 1, null, cancellationToken).ConfigureAwait(false);
        JsonElement turn = result.GetProperty("data").EnumerateArray().FirstOrDefault();
        return turn.ValueKind == JsonValueKind.Object ? ParseLocalTurn(turn) : new CodexLocalTurn(null, null);
    }

    public async Task<CodexLocalTurn?> FindLocalTurnForClientMessageAsync(
        string threadId, string clientMessageId, CancellationToken cancellationToken)
    {
        string? cursor = null;
        for (int page = 0; page < 4; page++)
        {
            JsonElement result = await ReadLocalTurnPageAsync(threadId, 25, cursor, cancellationToken).ConfigureAwait(false);
            foreach (JsonElement turn in result.GetProperty("data").EnumerateArray())
            {
                if (turn.GetProperty("items").EnumerateArray().Any(item =>
                    Text(item, "type") == "userMessage" && Text(item, "clientId") == clientMessageId))
                {
                    return ParseLocalTurn(turn);
                }
            }
            cursor = Text(result, "nextCursor");
            if (string.IsNullOrEmpty(cursor)) break;
        }
        return null;
    }

    public async Task<(IReadOnlyList<CodexChatMessage> Messages, string? NextCursor)> ReadLocalChatPageAsync(
        string threadId, string? cursor, CancellationToken cancellationToken)
    {
        JsonElement result = await ReadLocalTurnPageAsync(threadId, 5, cursor, cancellationToken, "full").ConfigureAwait(false);
        var messages = new List<CodexChatMessage>();
        foreach (JsonElement turn in result.GetProperty("data").EnumerateArray().Reverse())
        {
            string? role = null;
            string? id = null;
            var text = new StringBuilder();
            foreach (JsonElement item in turn.GetProperty("items").EnumerateArray())
            {
                string? type = Text(item, "type");
                if (type is not ("userMessage" or "agentMessage")) continue;
                string itemRole = type == "userMessage" ? "user" : "assistant";
                string? content = itemRole == "user" ? ReadChatInput(item) : Text(item, "text");
                if (string.IsNullOrWhiteSpace(content)) continue;
                if (role != itemRole)
                {
                    AppendMessage();
                    role = itemRole;
                    id = Text(item, "id") ?? $"{Text(turn, "id")}-{messages.Count}";
                }
                if (text.Length > 0) text.AppendLine().AppendLine();
                text.Append(content);
            }
            AppendMessage();

            void AppendMessage()
            {
                if (text.Length == 0) return;
                messages.Add(new CodexChatMessage(id!, role!, text.ToString()));
                text.Clear();
            }
        }
        return (messages, Text(result, "nextCursor"));
    }

    private static string ReadChatInput(JsonElement item)
    {
        var text = new StringBuilder();
        if (!item.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
            return string.Empty;
        foreach (JsonElement part in content.EnumerateArray())
        {
            switch (Text(part, "type"))
            {
                case "text": text.AppendLine(Text(part, "text")); break;
                case "localImage" when Text(part, "path") is { } path:
                    text.AppendLine($"[图片](<{path}>)");
                    break;
                case "image": text.AppendLine("[图片]"); break;
            }
        }
        return text.ToString().Trim();
    }

    private Task<JsonElement> ReadLocalTurnPageAsync(string threadId, int limit, string? cursor,
        CancellationToken cancellationToken, string itemsView = "summary") =>
        EnsureConnected().SendRequestAsync("thread/turns/list",
            new JsonObject { ["threadId"] = threadId, ["limit"] = limit, ["cursor"] = cursor, ["itemsView"] = itemsView },
            _options.RequestTimeout, cancellationToken);

    public async Task ProbeLocalInputQueueAsync(string threadId, CancellationToken cancellationToken) =>
        await ReadLocalQueuePageAsync(threadId, 1, null, cancellationToken).ConfigureAwait(false);

    public async Task<bool> HasLocalQueuedInputAsync(string threadId, string clientMessageId, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            JsonElement result = await ReadLocalQueuePageAsync(threadId, 100, cursor, cancellationToken).ConfigureAwait(false);
            if (result.GetProperty("data").EnumerateArray().Any(item => Text(item, "clientUserMessageId") == clientMessageId))
            {
                return true;
            }
            string? next = Text(result, "nextCursor");
            if (next == cursor) break;
            cursor = next;
        } while (!string.IsNullOrEmpty(cursor));
        return false;
    }

    private Task<JsonElement> ReadLocalQueuePageAsync(string threadId, int limit, string? cursor, CancellationToken cancellationToken) =>
        EnsureConnected().SendRequestAsync("thread/queue/list",
            new JsonObject { ["threadId"] = threadId, ["limit"] = limit, ["cursor"] = cursor },
            _options.RequestTimeout, cancellationToken);

    public async Task AddLocalQueuedInputAsync(string threadId, string clientMessageId, string message, CancellationToken cancellationToken)
    {
        JsonElement response = await EnsureConnected().SendRequestAsync(
            "thread/queue/add",
            new JsonObject
            {
                ["threadId"] = threadId,
                ["clientUserMessageId"] = clientMessageId,
                ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message })
            },
            _options.RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (!response.TryGetProperty("queuedSubmission", out JsonElement queued) ||
            Text(queued, "clientUserMessageId") != clientMessageId)
        {
            throw new AdapterProtocolException("Codex did not confirm the expected queued input ID.");
        }
    }

    private static CodexLocalTurn ParseLocalTurn(JsonElement turn)
    {
        string? answer = null;
        if (turn.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in items.EnumerateArray())
            {
                if (Text(item, "type") == "agentMessage" && Text(item, "text") is { } text)
                {
                    answer = text;
                }
            }
        }
        string? errorMessage = turn.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object
            ? Text(error, "message")
            : null;
        bool hasCompletionTime = turn.TryGetProperty("completedAt", out JsonElement completedAt) &&
            completedAt.ValueKind == JsonValueKind.Number;
        long? startedAtUnix = turn.TryGetProperty("startedAt", out JsonElement startedAt) &&
            startedAt.ValueKind == JsonValueKind.Number && startedAt.TryGetInt64(out long seconds) ? seconds : null;
        return new CodexLocalTurn(Text(turn, "status"), answer, errorMessage, hasCompletionTime,
            Text(turn, "id"), startedAtUnix);
    }

    private void ApplyThreadPermissions(JsonObject parameters)
    {
        if (_options.FullDeviceAccess)
        {
            parameters["approvalPolicy"] = "never";
            parameters["sandbox"] = "danger-full-access";
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public async Task<SessionStateSnapshot> ResumeSessionAsync(
        string nativeSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        StdioJsonRpcClient client = EnsureConnected();

        var parameters = new JsonObject
        {
            ["threadId"] = nativeSessionId,
            ["cwd"] = Path.GetFullPath(_options.WorkspacePath)
        };
        ApplyThreadPermissions(parameters);

        JsonElement result = await client.SendRequestAsync(
            "thread/resume",
            parameters,
            _options.RequestTimeout,
            cancellationToken).ConfigureAwait(false);

        SessionStateSnapshot snapshot = CodexProtocolMapper.ParseThreadSnapshot(
            result,
            nativeSessionId,
            _options.ProviderProfileId,
            _options.WorkspacePath,
            isReconnect: true,
            isAttachedToLiveStream: true);

        _sessions[snapshot.Locator.NativeSessionId] = snapshot;

        EmitEvent(
            AdapterEventKind.SessionResumed,
            nativeSessionId: snapshot.Locator.NativeSessionId,
            nativeTurnId: snapshot.ActiveTurn?.NativeTurnId,
            state: snapshot.ActiveTurn?.State ?? TurnLifecycleState.Idle,
            statusMessage: $"Resumed Codex thread '{snapshot.Locator.NativeSessionId}' (historyTurns={snapshot.HistoryTurns.Count}, activeTurn={snapshot.ActiveTurn?.NativeTurnId ?? "none"}).",
            rawMethod: "thread/resume",
            rawPayloadJson: result.GetRawText());

        return snapshot;
    }

    public async Task<SessionStateSnapshot> GetSessionStateAsync(
        string nativeSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        StdioJsonRpcClient client = EnsureConnected();

        try
        {
            var parameters = new JsonObject
            {
                ["threadId"] = nativeSessionId,
                ["includeTurns"] = true
            };

            JsonElement result = await client.SendRequestAsync(
                "thread/read",
                parameters,
                _options.RequestTimeout,
                cancellationToken).ConfigureAwait(false);

            bool attached = _activeTurns.ContainsKey(nativeSessionId);
            SessionStateSnapshot snapshot = CodexProtocolMapper.ParseThreadSnapshot(
                result,
                nativeSessionId,
                _options.ProviderProfileId,
                _options.WorkspacePath,
                isReconnect: !attached,
                isAttachedToLiveStream: attached);

            _sessions[nativeSessionId] = snapshot;
            return snapshot;
        }
        catch (AdapterProtocolException) when (_sessions.TryGetValue(nativeSessionId, out SessionStateSnapshot? cached))
        {
            return cached with
            {
                CapturedAtUtc = DateTimeOffset.UtcNow,
                IsReconciled = false
            };
        }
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

        SessionLocator locator = _sessions.TryGetValue(nativeSessionId, out SessionStateSnapshot? existing)
            ? existing.Locator
            : new SessionLocator(AgentProviderKind.Codex, _options.ProviderProfileId, nativeSessionId, Path.GetFullPath(_options.WorkspacePath));

        if (options?.SteerIfActive == true &&
            TryGetActiveTurnId(nativeSessionId, options.ExpectedActiveTurnId, out string? activeTurnId) &&
            !string.IsNullOrWhiteSpace(activeTurnId))
        {
            var steerParams = new JsonObject
            {
                ["threadId"] = nativeSessionId,
                ["expectedTurnId"] = activeTurnId,
                ["input"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = promptText
                    }
                }
            };

            JsonElement steerResult = await client.SendRequestAsync(
                "turn/steer",
                steerParams,
                _options.RequestTimeout,
                cancellationToken).ConfigureAwait(false);

            string steeredTurnId = CodexProtocolMapper.ExtractTurnId(steerResult) ?? activeTurnId;
            return new TurnSubmissionResult(
                Locator: locator,
                NativeTurnId: steeredTurnId,
                State: TurnLifecycleState.Running,
                FinalText: string.Empty,
                StopReason: "steered",
                UsedSteer: true);
        }

        var tracker = new ActiveTurnTracker(nativeSessionId);
        if (!_activeTurns.TryAdd(nativeSessionId, tracker))
        {
            throw new AdapterException($"Session '{nativeSessionId}' already has an active turn in progress.");
        }

        try
        {
            var startParams = new JsonObject
            {
                ["threadId"] = nativeSessionId,
                ["input"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = promptText
                    }
                }
            };
            if (_options.FullDeviceAccess)
            {
                startParams["approvalPolicy"] = "never";
                startParams["sandboxPolicy"] = new JsonObject { ["type"] = "dangerFullAccess" };
            }

            JsonElement startResult = await client.SendRequestAsync(
                "turn/start",
                startParams,
                _options.RequestTimeout,
                cancellationToken).ConfigureAwait(false);

            string? turnIdFromStart = CodexProtocolMapper.ExtractTurnId(startResult);
            lock (_turnGate)
            {
                tracker.TurnId ??= turnIdFromStart ?? $"turn-{Guid.NewGuid():N}";
            }

            UpdateSessionActiveTurn(locator, tracker.TurnId, TurnLifecycleState.Running);

            using var timeoutCts = new CancellationTokenSource(_options.TurnTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            Task completed = await Task.WhenAny(
                tracker.Completion.Task,
                Task.Delay(Timeout.Infinite, linkedCts.Token)).ConfigureAwait(false);

            if (completed != tracker.Completion.Task)
            {
                if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    EmitEvent(
                        AdapterEventKind.Timeout,
                        nativeSessionId: nativeSessionId,
                        nativeTurnId: tracker.TurnId,
                        statusMessage: $"Codex turn timed out after {_options.TurnTimeout.TotalSeconds:F1}s.");
                    throw new AdapterTimeoutException(
                        $"Codex turn '{tracker.TurnId}' timed out after {_options.TurnTimeout.TotalSeconds:F1}s.",
                        _options.TurnTimeout,
                        client.GetRecentStderrLines());
                }

                // Attempt cooperative interrupt when caller cancels.
                try
                {
                    await InterruptOrCancelAsync(nativeSessionId, tracker.TurnId, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort interrupt on cancellation.
                }

                cancellationToken.ThrowIfCancellationRequested();
                throw new OperationCanceledException(cancellationToken);
            }

            TurnCompletionSignal signal = await tracker.Completion.Task.ConfigureAwait(false);
            string finalText;
            lock (_turnGate)
            {
                finalText = tracker.TextBuffer.ToString();
            }

            RecordCompletedTurnInSnapshot(locator, signal.TurnId, signal.State, promptText, finalText, signal.ErrorMessage);

            return new TurnSubmissionResult(
                Locator: locator,
                NativeTurnId: signal.TurnId,
                State: signal.State,
                FinalText: finalText,
                StopReason: signal.State.ToString().ToLowerInvariant(),
                ErrorMessage: signal.ErrorMessage,
                CompletedAtUtc: DateTimeOffset.UtcNow,
                UsedSteer: false);
        }
        finally
        {
            _activeTurns.TryRemove(nativeSessionId, out _);
        }
    }

    public async Task InterruptOrCancelAsync(
        string nativeSessionId,
        string? nativeTurnId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeSessionId);
        StdioJsonRpcClient client = EnsureConnected();

        string? resolvedTurnId = nativeTurnId;
        if (string.IsNullOrWhiteSpace(resolvedTurnId) &&
            _activeTurns.TryGetValue(nativeSessionId, out ActiveTurnTracker? tracker))
        {
            lock (_turnGate)
            {
                resolvedTurnId = tracker.TurnId;
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedTurnId) &&
            _sessions.TryGetValue(nativeSessionId, out SessionStateSnapshot? snapshot))
        {
            resolvedTurnId = snapshot.ActiveTurn?.NativeTurnId;
        }

        var parameters = new JsonObject
        {
            ["threadId"] = nativeSessionId
        };
        if (!string.IsNullOrWhiteSpace(resolvedTurnId))
        {
            parameters["turnId"] = resolvedTurnId;
        }

        await client.SendRequestAsync(
            "turn/interrupt",
            parameters,
            _options.RequestTimeout,
            cancellationToken).ConfigureAwait(false);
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
            Provider: AgentProviderKind.Codex,
            ManagedSessionStatus: managedVerified ? EvidenceStatus.Verified : EvidenceStatus.Unverified,
            NativeHistoryStatus: EvidenceStatus.Unverified,
            NativeLiveStatusStatus: EvidenceStatus.Unverified,
            NativeControlStatus: EvidenceStatus.Unverified,
            Summary: "Managed stdio sessions use official 'codex app-server'. Native desktop/IDE session sharing and control require independent host verification.",
            EvidenceNotes:
            [
                "Managed path: 'codex app-server' stdio JSON-RPC (initialize -> thread/start|thread/resume|thread/read -> turn/start|turn/steer|turn/interrupt).",
                "Reconnect path: distinguishes persisted thread history (HistoryTurns) from any in-progress turn (ActiveTurn).",
                "Native desktop sessions: not assumed accessible via this stdio subprocess; must be recorded separately in the Windows/Linux capability matrix."
            ],
            CapturedAtUtc: DateTimeOffset.UtcNow);
    }

    private async Task<AdapterCapabilities> PerformHandshakeAsync(
        StdioJsonRpcClient client,
        CancellationToken cancellationToken)
    {
        var initParams = new JsonObject
        {
            ["clientInfo"] = new JsonObject
            {
                ["name"] = _options.ClientName,
                ["title"] = _options.ClientTitle,
                ["version"] = _options.ClientVersion
            },
            ["capabilities"] = new JsonObject
            {
                ["experimentalApi"] = _options.ExperimentalApi
            }
        };

        JsonElement result = await client.SendRequestAsync(
            "initialize",
            initParams,
            _options.StartupTimeout,
            cancellationToken).ConfigureAwait(false);

        await client.SendNotificationAsync("initialized", new JsonObject(), cancellationToken).ConfigureAwait(false);

        return CodexProtocolMapper.ParseInitializeCapabilities(result);
    }

    private Task HandleNotificationAsync(IncomingRpcMessage message)
    {
        string method = message.Method ?? string.Empty;
        JsonElement p = message.Params ?? default;

        string? sessionId = p.ValueKind == JsonValueKind.Object
            ? CodexProtocolMapper.ExtractThreadId(p)
            : null;
        string? turnId = p.ValueKind == JsonValueKind.Object
            ? CodexProtocolMapper.ExtractTurnId(p)
            : null;
        string? itemId = p.ValueKind == JsonValueKind.Object
            ? JsonRpcCodec.TryGetString(p, "itemId")
            : null;

        switch (method)
        {
            case "turn/started":
            {
                if (sessionId is not null && _activeTurns.TryGetValue(sessionId, out ActiveTurnTracker? tracker))
                {
                    lock (_turnGate)
                    {
                        tracker.TurnId ??= turnId;
                    }
                }

                EmitEvent(
                    AdapterEventKind.TurnStarted,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    state: TurnLifecycleState.Running,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "item/agentMessage/delta":
            {
                string? delta = p.ValueKind == JsonValueKind.Object
                    ? JsonRpcCodec.TryGetString(p, "delta", "text")
                    : null;

                if (sessionId is not null &&
                    !string.IsNullOrEmpty(delta) &&
                    _activeTurns.TryGetValue(sessionId, out ActiveTurnTracker? tracker))
                {
                    lock (_turnGate)
                    {
                        tracker.TextBuffer.Append(delta);
                    }
                }

                EmitEvent(
                    AdapterEventKind.TextDelta,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    nativeItemId: itemId,
                    textDelta: delta,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "item/reasoning/summaryTextDelta":
            case "item/reasoning/textDelta":
            {
                string? delta = p.ValueKind == JsonValueKind.Object
                    ? JsonRpcCodec.TryGetString(p, "delta", "text")
                    : null;
                EmitEvent(
                    AdapterEventKind.ReasoningDelta,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    nativeItemId: itemId,
                    textDelta: delta,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "item/commandExecution/outputDelta":
            case "item/fileChange/outputDelta":
            case "item/started":
            case "item/completed":
            {
                string? statusMsg = null;
                if (method == "item/completed" &&
                    p.ValueKind == JsonValueKind.Object &&
                    p.TryGetProperty("item", out JsonElement itemEl) &&
                    itemEl.ValueKind == JsonValueKind.Object)
                {
                    string? itemType = JsonRpcCodec.TryGetString(itemEl, "type");
                    itemId ??= JsonRpcCodec.TryGetString(itemEl, "id");
                    if (string.Equals(itemType, "agentMessage", StringComparison.OrdinalIgnoreCase))
                    {
                        string? fullMsg = CodexProtocolMapper.ExtractAgentMessageText(itemEl);
                        if (sessionId is not null &&
                            !string.IsNullOrEmpty(fullMsg) &&
                            _activeTurns.TryGetValue(sessionId, out ActiveTurnTracker? tracker))
                        {
                            lock (_turnGate)
                            {
                                if (tracker.TextBuffer.Length == 0)
                                {
                                    tracker.TextBuffer.Append(fullMsg);
                                }
                            }
                        }
                    }

                    statusMsg = $"Item completed: {itemType ?? "unknown"}";
                }
                else
                {
                    statusMsg = method;
                }

                EmitEvent(
                    AdapterEventKind.ToolActivity,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    nativeItemId: itemId,
                    statusMessage: statusMsg,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            case "turn/completed":
            {
                string? statusStr = null;
                string? errorMsg = null;
                if (p.ValueKind == JsonValueKind.Object)
                {
                    if (p.TryGetProperty("turn", out JsonElement turnEl) && turnEl.ValueKind == JsonValueKind.Object)
                    {
                        statusStr = JsonRpcCodec.TryGetString(turnEl, "status");
                        errorMsg = CodexProtocolMapper.ExtractErrorMessage(turnEl);
                    }
                    else
                    {
                        statusStr = JsonRpcCodec.TryGetString(p, "status");
                        errorMsg = CodexProtocolMapper.ExtractErrorMessage(p);
                    }
                }

                TurnLifecycleState state = CodexProtocolMapper.ParseTurnStatus(statusStr);
                if (state == TurnLifecycleState.Unknown)
                {
                    state = TurnLifecycleState.Completed;
                }

                EmitEvent(
                    AdapterEventKind.TurnCompleted,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    state: state,
                    statusMessage: errorMsg ?? statusStr,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);

                if (sessionId is not null && _activeTurns.TryGetValue(sessionId, out ActiveTurnTracker? tracker))
                {
                    string resolvedTurnId = turnId ?? tracker.TurnId ?? "unknown";
                    tracker.Completion.TrySetResult(new TurnCompletionSignal(resolvedTurnId, state, errorMsg));
                }

                break;
            }

            case "error":
            {
                string? errMsg = p.ValueKind == JsonValueKind.Object
                    ? CodexProtocolMapper.ExtractErrorMessage(p)
                    : message.RawJson;

                EmitEvent(
                    AdapterEventKind.ProtocolError,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    statusMessage: errMsg,
                    rawMethod: method,
                    rawPayloadJson: message.RawJson);
                break;
            }

            default:
            {
                EmitEvent(
                    AdapterEventKind.StatusChanged,
                    nativeSessionId: sessionId,
                    nativeTurnId: turnId,
                    nativeItemId: itemId,
                    statusMessage: method,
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
        string? sessionId = message.Params is JsonElement p ? CodexProtocolMapper.ExtractThreadId(p) : null;
        string? turnId = message.Params is JsonElement p2 ? CodexProtocolMapper.ExtractTurnId(p2) : null;

        EmitEvent(
            AdapterEventKind.ServerRequestReceived,
            nativeSessionId: sessionId,
            nativeTurnId: turnId,
            state: TurnLifecycleState.WaitingForApproval,
            statusMessage: $"Codex server request '{method}' received.",
            serverRequestId: requestId,
            rawMethod: method,
            rawPayloadJson: message.RawJson);

        var context = new ServerRequestContext(
            Provider: AgentProviderKind.Codex,
            RequestId: requestId,
            Method: method,
            Params: message.Params,
            NativeSessionId: sessionId,
            NativeTurnId: turnId);

        ServerRequestDecision decision = await _serverRequestHandler
            .HandleAsync(context, CancellationToken.None)
            .ConfigureAwait(false);

        EmitEvent(
            AdapterEventKind.ServerRequestResponded,
            nativeSessionId: sessionId,
            nativeTurnId: turnId,
            statusMessage: decision.Summary ?? (decision.IsError ? decision.ErrorMessage : "Responded"),
            serverRequestId: requestId,
            rawMethod: method,
            rawPayloadJson: decision.Result?.ToJsonString());

        return (decision.IsError, decision.Result, decision.ErrorCode, decision.ErrorMessage);
    }

    private void HandleProcessExited(int? exitCode)
    {
        IReadOnlyList<string> stderrTail = _client?.GetRecentStderrLines() ?? Array.Empty<string>();
        EmitEvent(
            AdapterEventKind.ProcessExited,
            statusMessage: $"Codex App Server process exited (code {exitCode?.ToString() ?? "unknown"}).",
            exitCode: exitCode);

        var exitEx = new AdapterProcessExitedException(
            $"Codex App Server exited while a turn was active (code {exitCode?.ToString() ?? "unknown"}).",
            exitCode,
            stderrTail);

        foreach (KeyValuePair<string, ActiveTurnTracker> kvp in _activeTurns)
        {
            kvp.Value.Completion.TrySetException(exitEx);
        }
    }

    private bool TryGetActiveTurnId(string nativeSessionId, string? explicitTurnId, out string? activeTurnId)
    {
        if (!string.IsNullOrWhiteSpace(explicitTurnId))
        {
            activeTurnId = explicitTurnId;
            return true;
        }

        if (_activeTurns.TryGetValue(nativeSessionId, out ActiveTurnTracker? tracker))
        {
            lock (_turnGate)
            {
                if (!string.IsNullOrWhiteSpace(tracker.TurnId))
                {
                    activeTurnId = tracker.TurnId;
                    return true;
                }
            }
        }

        if (_sessions.TryGetValue(nativeSessionId, out SessionStateSnapshot? snapshot) &&
            snapshot.ActiveTurn is not null)
        {
            activeTurnId = snapshot.ActiveTurn.NativeTurnId;
            return true;
        }

        activeTurnId = null;
        return false;
    }

    private void UpdateSessionActiveTurn(SessionLocator locator, string turnId, TurnLifecycleState state)
    {
        _sessions.AddOrUpdate(
            locator.NativeSessionId,
            _ => new SessionStateSnapshot(
                Locator: locator,
                HistoryTurns: Array.Empty<TurnHistoryEntry>(),
                ActiveTurn: new ActiveTurnSnapshot(turnId, state, DateTimeOffset.UtcNow, IsAttachedToLiveStream: true),
                CapturedAtUtc: DateTimeOffset.UtcNow,
                IsReconciled: true),
            (_, existing) => existing with
            {
                ActiveTurn = new ActiveTurnSnapshot(turnId, state, DateTimeOffset.UtcNow, IsAttachedToLiveStream: true),
                CapturedAtUtc = DateTimeOffset.UtcNow
            });
    }

    private void RecordCompletedTurnInSnapshot(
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
                var updatedHistory = new List<TurnHistoryEntry>(existing.HistoryTurns.Count + 1);
                updatedHistory.AddRange(existing.HistoryTurns);
                updatedHistory.Add(entry);
                return existing with
                {
                    HistoryTurns = updatedHistory,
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
                "Codex App Server adapter is not connected. Call ConnectAsync first.",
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
            Provider: AgentProviderKind.Codex,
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
