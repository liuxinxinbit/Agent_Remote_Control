using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentAdapters.Models;

namespace AgentAdapters.Transport;

internal sealed class StdioJsonRpcClient : IAsyncDisposable
{
    private readonly string _configuredExecutable;
    private readonly string _resolvedExecutablePath;
    private readonly IReadOnlyList<string> _arguments;
    private readonly string _workspacePath;
    private readonly IReadOnlyDictionary<string, string?> _environmentVariables;
    private readonly StderrDiagnosticsBuffer _stderrBuffer;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetimeCts = new();

    private Process? _process;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private Task? _exitWatchTask;
    private long _nextRequestId;
    private int _disposed;
    private int _exitHandled;
    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _exitedAtUtc;
    private int? _exitCode;

    public Func<IncomingRpcMessage, Task>? OnNotification { get; set; }
    public Func<IncomingRpcMessage, Task<(bool IsError, JsonNode? Result, int ErrorCode, string? ErrorMessage)>>? OnServerRequest { get; set; }
    public Action<string>? OnStderrLine { get; set; }
    public Action<int?>? OnProcessExited { get; set; }
    public Action<string, string>? OnProtocolNoise { get; set; }

    public StdioJsonRpcClient(
        string configuredExecutable,
        string resolvedExecutablePath,
        IReadOnlyList<string> arguments,
        string workspacePath,
        IReadOnlyDictionary<string, string?> environmentVariables,
        int stderrBufferCapacity = 200)
    {
        _configuredExecutable = configuredExecutable;
        _resolvedExecutablePath = resolvedExecutablePath;
        _arguments = arguments;
        _workspacePath = workspacePath;
        _environmentVariables = environmentVariables;
        _stderrBuffer = new StderrDiagnosticsBuffer(stderrBufferCapacity);
    }

    public bool IsRunning
    {
        get
        {
            Process? proc = _process;
            if (proc is null)
            {
                return false;
            }

            try
            {
                return !proc.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    public void Start()
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("Stdio process has already been started.");
        }

        ProcessStartInfo startInfo = ExecutableResolver.CreateStartInfo(
            _resolvedExecutablePath,
            _arguments,
            _workspacePath,
            _environmentVariables);

        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new AdapterUnavailableException(
                AdapterAvailabilityStatus.Unavailable,
                $"Failed to start process '{_resolvedExecutablePath}'.");
        }

        _process = process;
        _startedAtUtc = DateTimeOffset.UtcNow;

        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(process, _lifetimeCts.Token));
        _stderrTask = Task.Run(() => ReadStderrLoopAsync(process, _lifetimeCts.Token));
        _exitWatchTask = Task.Run(() => WatchExitAsync(process));
    }

    public async Task<JsonElement> SendRequestAsync(
        string method,
        JsonNode? parameters,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        EnsureRunning();

        long id = Interlocked.Increment(ref _nextRequestId);
        string idKey = id.ToString();
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pendingRequests.TryAdd(idKey, tcs))
        {
            throw new InvalidOperationException($"Duplicate JSON-RPC request id '{idKey}'.");
        }

        try
        {
            string payload = JsonRpcCodec.SerializeRequest(id, method, parameters);
            await WriteLineAsync(payload, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            Task completedTask = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, linkedCts.Token))
                .ConfigureAwait(false);

            if (completedTask == tcs.Task)
            {
                return await tcs.Task.ConfigureAwait(false);
            }

            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new AdapterTimeoutException(
                    $"JSON-RPC request '{method}' timed out after {timeout.TotalSeconds:F1}s.",
                    timeout,
                    _stderrBuffer.Snapshot());
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            _pendingRequests.TryRemove(idKey, out _);
        }
    }

    public async Task SendNotificationAsync(
        string method,
        JsonNode? parameters,
        CancellationToken cancellationToken)
    {
        EnsureRunning();
        string payload = JsonRpcCodec.SerializeNotification(method, parameters);
        await WriteLineAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public ProcessDiagnosticSnapshot GetDiagnosticsSnapshot()
    {
        int? pid = null;
        try
        {
            pid = _process?.Id;
        }
        catch
        {
            // Process may not have started or already been disposed.
        }

        return new ProcessDiagnosticSnapshot(
            ProcessId: pid,
            ConfiguredExecutable: _configuredExecutable,
            ResolvedExecutablePath: _resolvedExecutablePath,
            Arguments: _arguments,
            WorkspacePath: _workspacePath,
            IsRunning: IsRunning,
            ExitCode: _exitCode,
            StartedAtUtc: _startedAtUtc,
            ExitedAtUtc: _exitedAtUtc,
            RecentStderrLines: _stderrBuffer.Snapshot());
    }

    public IReadOnlyList<string> GetRecentStderrLines() => _stderrBuffer.Snapshot();

    private void EnsureRunning()
    {
        if (!IsRunning)
        {
            throw new AdapterProcessExitedException(
                $"Child process '{_configuredExecutable}' is not running.",
                _exitCode,
                _stderrBuffer.Snapshot());
        }
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        Process? proc = _process;
        if (proc is null)
        {
            throw new AdapterProcessExitedException(
                "Child process has not been started.",
                _exitCode,
                _stderrBuffer.Snapshot());
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (proc.HasExited)
            {
                throw new AdapterProcessExitedException(
                    $"Child process '{_configuredExecutable}' exited before request could be written.",
                    SafeGetExitCode(proc),
                    _stderrBuffer.Snapshot());
            }

            await proc.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new AdapterProcessExitedException(
                $"Failed to write to stdin of '{_configuredExecutable}': {ex.Message}",
                SafeGetExitCode(proc),
                _stderrBuffer.Snapshot(),
                ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(Process process, CancellationToken ct)
    {
        try
        {
            StreamReader reader = process.StandardOutput;
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (!JsonRpcCodec.TryParse(line, out IncomingRpcMessage? message, out string? parseError) || message is null)
                {
                    OnProtocolNoise?.Invoke(line, parseError ?? "Unparseable JSON-RPC line");
                    continue;
                }

                switch (message.Kind)
                {
                    case IncomingRpcKind.Response:
                        HandleResponse(message);
                        break;
                    case IncomingRpcKind.Notification:
                        await HandleNotificationAsync(message).ConfigureAwait(false);
                        break;
                    case IncomingRpcKind.ServerRequest:
                        _ = Task.Run(() => HandleServerRequestAsync(message, ct), ct);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            OnProtocolNoise?.Invoke(string.Empty, $"Stdout reader terminated: {ex.Message}");
        }
    }

    private async Task ReadStderrLoopAsync(Process process, CancellationToken ct)
    {
        try
        {
            StreamReader reader = process.StandardError;
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                _stderrBuffer.Add(line);
                OnStderrLine?.Invoke(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch
        {
            // Ignore stderr termination errors during disposal.
        }
    }

    private async Task WatchExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch
        {
            // Process may already be disposed.
        }

        if (Interlocked.Exchange(ref _exitHandled, 1) != 0)
        {
            return;
        }

        _exitedAtUtc = DateTimeOffset.UtcNow;
        _exitCode = SafeGetExitCode(process);

        // Give stderr reader a brief moment to drain final lines before failing pending requests.
        if (_stderrTask is not null)
        {
            await Task.WhenAny(_stderrTask, Task.Delay(150)).ConfigureAwait(false);
        }

        IReadOnlyList<string> stderrTail = _stderrBuffer.Snapshot();
        var exitEx = new AdapterProcessExitedException(
            $"Child process '{_configuredExecutable}' exited unexpectedly with code {_exitCode?.ToString() ?? "unknown"}.",
            _exitCode,
            stderrTail);

        foreach (KeyValuePair<string, TaskCompletionSource<JsonElement>> pending in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(pending.Key, out TaskCompletionSource<JsonElement>? tcs))
            {
                tcs.TrySetException(exitEx);
            }
        }

        OnProcessExited?.Invoke(_exitCode);
    }

    private void HandleResponse(IncomingRpcMessage message)
    {
        if (message.IdKey is null)
        {
            return;
        }

        if (!_pendingRequests.TryRemove(message.IdKey, out TaskCompletionSource<JsonElement>? tcs))
        {
            return;
        }

        if (message.Error is JsonElement errorEl)
        {
            int? code = errorEl.ValueKind == JsonValueKind.Object &&
                        errorEl.TryGetProperty("code", out JsonElement codeEl) &&
                        codeEl.TryGetInt32(out int parsedCode)
                ? parsedCode
                : null;
            string errorMsg = errorEl.ValueKind == JsonValueKind.Object &&
                              errorEl.TryGetProperty("message", out JsonElement msgEl) &&
                              msgEl.ValueKind == JsonValueKind.String
                ? msgEl.GetString() ?? "JSON-RPC error"
                : errorEl.GetRawText();

            tcs.TrySetException(new AdapterProtocolException(
                $"JSON-RPC error ({code?.ToString() ?? "unknown"}): {errorMsg}",
                code,
                message.RawJson));
            return;
        }

        if (message.Result is JsonElement resultEl)
        {
            tcs.TrySetResult(resultEl);
            return;
        }

        using JsonDocument emptyDoc = JsonDocument.Parse("{}");
        tcs.TrySetResult(emptyDoc.RootElement.Clone());
    }

    private async Task HandleNotificationAsync(IncomingRpcMessage message)
    {
        Func<IncomingRpcMessage, Task>? handler = OnNotification;
        if (handler is null)
        {
            return;
        }

        try
        {
            await handler(message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OnProtocolNoise?.Invoke(message.RawJson, $"Notification handler error: {ex.Message}");
        }
    }

    private async Task HandleServerRequestAsync(IncomingRpcMessage message, CancellationToken ct)
    {
        if (message.RawId is not JsonElement rawId)
        {
            return;
        }

        try
        {
            Func<IncomingRpcMessage, Task<(bool IsError, JsonNode? Result, int ErrorCode, string? ErrorMessage)>>? handler = OnServerRequest;
            string responseLine;

            if (handler is null)
            {
                responseLine = JsonRpcCodec.SerializeServerError(
                    rawId,
                    -32601,
                    $"No server request handler registered for '{message.Method}'.");
            }
            else
            {
                (bool isError, JsonNode? result, int errorCode, string? errorMessage) = await handler(message).ConfigureAwait(false);
                responseLine = isError
                    ? JsonRpcCodec.SerializeServerError(rawId, errorCode, errorMessage ?? "Server request rejected.")
                    : JsonRpcCodec.SerializeServerResponse(rawId, result);
            }

            await WriteLineAsync(responseLine, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                string fallback = JsonRpcCodec.SerializeServerError(rawId, -32603, $"Server request handling failed: {ex.Message}");
                await WriteLineAsync(fallback, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Process may have exited while sending error response.
            }
        }
    }

    private static int? SafeGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifetimeCts.Cancel();

        Process? proc = _process;
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    try
                    {
                        proc.StandardInput.Close();
                    }
                    catch
                    {
                        // Ignore stdin close errors.
                    }

                    using var exitWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await proc.WaitForExitAsync(exitWaitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try
                        {
                            if (!proc.HasExited)
                            {
                                proc.Kill(entireProcessTree: true);
                            }
                        }
                        catch
                        {
                            // Ignore kill errors if process exited concurrently.
                        }
                    }
                }
            }
            catch
            {
                // Ignore process state exceptions during cleanup.
            }
        }

        Task[] backgroundTasks = new[] { _stdoutTask, _stderrTask, _exitWatchTask }
            .Where(t => t is not null)
            .Cast<Task>()
            .ToArray();

        if (backgroundTasks.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(backgroundTasks), Task.Delay(500)).ConfigureAwait(false);
        }

        proc?.Dispose();
        _writeLock.Dispose();
        _lifetimeCts.Dispose();
    }
}
