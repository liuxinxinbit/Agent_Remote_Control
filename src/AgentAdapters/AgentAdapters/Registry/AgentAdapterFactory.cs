using AgentAdapters.Abstractions;
using AgentAdapters.Antigravity;
using AgentAdapters.Codex;
using AgentAdapters.Models;

namespace AgentAdapters.Registry;

public sealed record AdapterDiscoveryReport(
    IReadOnlyList<AdapterProbeResult> Results,
    bool HasAnyAvailableAdapter,
    string Summary,
    DateTimeOffset GeneratedAtUtc);

public static class AgentAdapterFactory
{
    public static IAgentAdapter CreateCodexAdapter(
        CodexAppServerOptions options,
        IServerRequestHandler? serverRequestHandler = null) =>
        new CodexAppServerAdapter(options, serverRequestHandler);

    public static IAgentAdapter CreateAntigravityAdapter(
        AntigravityAcpOptions options,
        IServerRequestHandler? serverRequestHandler = null) =>
        new AntigravityAcpAdapter(options, serverRequestHandler);

    public static async Task<AdapterDiscoveryReport> ProbeAllAsync(
        CodexAppServerOptions? codexOptions,
        AntigravityAcpOptions? antigravityOptions,
        CancellationToken cancellationToken = default)
    {
        var results = new List<AdapterProbeResult>();

        if (codexOptions is not null)
        {
            await using var codex = new CodexAppServerAdapter(codexOptions);
            results.Add(await codex.ProbeAsync(cancellationToken).ConfigureAwait(false));
        }

        if (antigravityOptions is not null)
        {
            await using var agy = new AntigravityAcpAdapter(antigravityOptions);
            results.Add(await agy.ProbeAsync(cancellationToken).ConfigureAwait(false));
        }

        int availableCount = results.Count(r => r.Availability == AdapterAvailabilityStatus.Available);
        string summary = results.Count == 0
            ? "No adapter configurations were supplied."
            : availableCount == 0
                ? $"No usable local adapters found ({results.Count} probed). Inspect per-adapter diagnostics and remediation hints."
                : $"{availableCount} of {results.Count} local adapters are available.";

        return new AdapterDiscoveryReport(
            Results: results,
            HasAnyAvailableAdapter: availableCount > 0,
            Summary: summary,
            GeneratedAtUtc: DateTimeOffset.UtcNow);
    }
}
