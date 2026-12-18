using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace PcClient.Desktop;

/// <summary>
/// Ensures at most one desktop client instance runs per normalized state directory.
/// Secondary launches signal the primary instance over a same-user named pipe
/// (connection-only, no payload) to restore the existing window, then exit cleanly.
/// </summary>
internal sealed class DesktopSingleInstanceGuard : IDisposable
{
    private const int SignalTimeoutMs = 1500;

    private readonly object _callbackLock = new();
    private readonly Mutex? _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _listenerCts = new();
    private readonly Task _listener;
    private Action? _onActivate;
    private bool _pendingActivate;

    private DesktopSingleInstanceGuard(Mutex? mutex, string pipeName, bool isPrimary)
    {
        _mutex = mutex;
        _pipeName = pipeName;
        IsPrimaryInstance = isPrimary;

        _listener = isPrimary
            ? Task.Run(() => ListenForActivationsAsync(_listenerCts.Token))
            : Task.CompletedTask;
    }

    public bool IsPrimaryInstance { get; }

    public static DesktopSingleInstanceGuard TryAcquire(string resolvedStateDirectory, bool activateExisting = true)
    {
        string instanceKey = ComputeInstanceKey(resolvedStateDirectory);
        string mutexName = OperatingSystem.IsWindows()
            ? $@"Local\AgentRemoteControl.PcClient.Desktop.{instanceKey}"
            : $"AgentRemoteControl.PcClient.Desktop.{instanceKey}";
        string pipeName = $"AgentRemoteControl.PcClient.Desktop.Wake.{instanceKey}";

        // Holding the named handle makes creation atomic across desktop processes.
        var mutex = new Mutex(initiallyOwned: false, name: mutexName, createdNew: out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            if (activateExisting)
            {
                TrySignalPrimary(pipeName);
            }
            return new DesktopSingleInstanceGuard(null, pipeName, isPrimary: false);
        }

        return new DesktopSingleInstanceGuard(mutex, pipeName, isPrimary: true);
    }

    public void SetActivationHandler(Action onActivate)
    {
        bool shouldInvokeImmediately;
        lock (_callbackLock)
        {
            _onActivate = onActivate;
            shouldInvokeImmediately = _pendingActivate;
            _pendingActivate = false;
        }

        if (shouldInvokeImmediately)
        {
            SafeInvoke(onActivate);
        }
    }

    public void Dispose()
    {
        _listenerCts.Cancel();
        try
        {
            _listener.GetAwaiter().GetResult();
        }
        finally
        {
            _listenerCts.Dispose();
            _mutex?.Dispose();
        }
    }

    private async Task ListenForActivationsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                NotifyActivation();

            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private void NotifyActivation()
    {
        Action? handler;
        lock (_callbackLock)
        {
            handler = _onActivate;
            if (handler is null)
            {
                _pendingActivate = true;
            }
        }

        if (handler is not null)
        {
            SafeInvoke(handler);
        }
    }

    private static void TrySignalPrimary(string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.Out,
                PipeOptions.CurrentUserOnly);
            client.Connect(SignalTimeoutMs);
        }
        catch
        {
            // Best-effort wake signal; primary may be starting up or shutting down.
        }
    }

    private static string ComputeInstanceKey(string resolvedStateDirectory)
    {
        string normalized = Path.GetFullPath(resolvedStateDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (OperatingSystem.IsWindows())
        {
            normalized = normalized.ToUpperInvariant();
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{Environment.UserName}\n{normalized}"));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // Keep pipe listener resilient against UI shutdown races.
        }
    }
}
