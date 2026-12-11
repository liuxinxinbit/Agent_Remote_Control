using System.Threading.Channels;
using AgentAdapters.Models;

namespace AgentAdapters.Abstractions;

public interface IAgentAdapter : IAsyncDisposable
{
    AgentProviderKind Provider { get; }

    bool IsConnected { get; }

    AdapterCapabilities? Capabilities { get; }

    ChannelReader<AdapterEvent> EventReader { get; }

    Task<AdapterProbeResult> ProbeAsync(CancellationToken cancellationToken = default);

    Task<AdapterCapabilities> ConnectAsync(CancellationToken cancellationToken = default);

    Task<SessionStateSnapshot> CreateSessionAsync(CancellationToken cancellationToken = default);

    Task<SessionStateSnapshot> ResumeSessionAsync(
        string nativeSessionId,
        CancellationToken cancellationToken = default);

    Task<SessionStateSnapshot> GetSessionStateAsync(
        string nativeSessionId,
        CancellationToken cancellationToken = default);

    Task<TurnSubmissionResult> SendTurnAsync(
        string nativeSessionId,
        string promptText,
        TurnSubmissionOptions? options = null,
        CancellationToken cancellationToken = default);

    Task InterruptOrCancelAsync(
        string nativeSessionId,
        string? nativeTurnId = null,
        CancellationToken cancellationToken = default);

    ProcessDiagnosticSnapshot GetDiagnosticsSnapshot();

    NativeSessionEvidence GetNativeSessionEvidence();
}
