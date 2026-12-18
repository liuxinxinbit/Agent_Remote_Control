using System.Text.Json;
using System.Text.Json.Serialization;
using AgentAdapters.Models;
using PcClient.Core.Models;
using PcClient.Core.Runtime;

namespace PcClient.Cli;

public static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();

        try
        {
            if (command == "workspace")
            {
                return await HandleWorkspaceCommandAsync(rest);
            }

            Dictionary<string, string?> opts = ParseOptions(rest);
            string? stateDir = GetValue(opts, "state-dir");

            await using var runtime = new PcClientRuntime(stateDir);

            return command switch
            {
                "status" => PrintStatus(runtime, opts.ContainsKey("json")),
                "pair" => await HandlePairAsync(runtime, opts),
                "unpair" => HandleUnpair(runtime),
                "config" => HandleConfig(runtime, opts),
                "discover" => await HandleDiscoverAsync(runtime, opts),
                "probe" => await HandleProbeAsync(runtime, opts),
                "sync-once" => await HandleSyncOnceAsync(runtime),
                "run" => await HandleRunAsync(runtime, opts),
                "resolve" => await HandleResolveAsync(runtime, opts),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[error] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static int PrintStatus(PcClientRuntime runtime, bool json)
    {
        PcRuntimeSnapshot snap = runtime.GetSnapshot();
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(snap, PrettyJson));
            return 0;
        }

        Console.WriteLine($"PC ID:            {snap.DeviceId:D} (short: {snap.ShortDeviceId})");
        Console.WriteLine($"Display Name:     {snap.DisplayName}");
        Console.WriteLine($"State Directory:  {snap.StateDirectory}");
        Console.WriteLine($"Paired:           {snap.IsPaired} ({snap.ServerBaseUrl ?? "not configured"})");
        Console.WriteLine($"Credential Store: {snap.CredentialStorageMode}");
        Console.WriteLine($"Connection:       {snap.ConnectionState} - {snap.ConnectionMessage}");
        Console.WriteLine($"Remote Paused:    {snap.RemoteCommandsPaused}");
        Console.WriteLine($"Codex Path:       {snap.CodexExecutablePath}");
        Console.WriteLine($"Antigravity Path: {snap.AntigravityExecutablePath}");
        Console.WriteLine($"Poll Interval:    {snap.PollIntervalSeconds}s");
        Console.WriteLine($"Last Sync (UTC):  {FormatUtc(snap.LastSuccessfulSyncUtc)}");
        Console.WriteLine($"Workspaces ({snap.Workspaces.Count}):");
        foreach (AuthorizedWorkspace ws in snap.Workspaces)
        {
            string kind = ws.IsAutoManagedDefault ? "default" : "custom";
            Console.WriteLine($"  - [{ws.WorkspaceId}] ({kind}) {ws.DisplayName} | provider={ws.Provider} | control={ws.AllowRemoteControl} | {ws.AbsolutePath}");
        }

        Console.WriteLine($"Sessions ({snap.Sessions.Count}):");
        foreach (ManagedSessionRecord s in snap.Sessions)
        {
            Console.WriteLine($"  - [{s.SessionId}] {s.Provider} | ws={s.WorkspaceId} | status={s.Status} | native={s.NativeSessionId ?? "-"} | updated={s.UpdatedAtUtc:O}");
        }

        if (snap.PendingConfirmationCommands.Count > 0)
        {
            Console.WriteLine($"Pending Confirmation ({snap.PendingConfirmationCommands.Count}):");
            foreach (CommandLedgerEntry c in snap.PendingConfirmationCommands)
            {
                Console.WriteLine($"  - [{c.CommandId}] session={c.SessionId} | updated={c.UpdatedAtUtc:O} | {c.ResultMessage}");
            }
        }

        return 0;
    }

    private static async Task<int> HandlePairAsync(PcClientRuntime runtime, Dictionary<string, string?> opts)
    {
        string? server = GetValue(opts, "server");
        string? invite = GetValue(opts, "invite");
        string? name = GetValue(opts, "name");

        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(invite))
        {
            await Console.Error.WriteLineAsync("Usage: pair --server <url> --invite <code> [--name <displayName>] [--state-dir <dir>]");
            return 1;
        }

        PairingResult result = await runtime.PairAsync(server, invite, name ?? runtime.GetSnapshot().DisplayName);
        if (!result.Succeeded)
        {
            await Console.Error.WriteLineAsync($"Pairing failed: {result.Message}");
            return 1;
        }

        Console.WriteLine($"Paired successfully: pcId={result.PcId:D}, displayName={result.DisplayName}, pairedAtUtc={result.PairedAtUtc:O}");
        return 0;
    }

    private static int HandleUnpair(PcClientRuntime runtime)
    {
        runtime.UnpairLocal();
        Console.WriteLine($"Cleared local pairing credential. Device ID {runtime.DeviceId:D} is preserved.");
        return 0;
    }

    private static int HandleConfig(PcClientRuntime runtime, Dictionary<string, string?> opts)
    {
        string? codexExe = GetValue(opts, "codex-exe");
        string? agyExe = GetValue(opts, "agy-exe");
        string? name = GetValue(opts, "name");
        int? pollSec = int.TryParse(GetValue(opts, "poll-sec"), out int parsed) ? parsed : null;

        runtime.UpdateToolSettings(codexExe, agyExe, pollSec, name);
        PcRuntimeSnapshot snap = runtime.GetSnapshot();
        Console.WriteLine($"Updated config: codex='{snap.CodexExecutablePath}', antigravity='{snap.AntigravityExecutablePath}', poll={snap.PollIntervalSeconds}s, name='{snap.DisplayName}'");
        return 0;
    }

    private static async Task<int> HandleWorkspaceCommandAsync(string[] args)
    {
        if (args.Length == 0)
        {
            await Console.Error.WriteLineAsync("Usage: workspace <add|list|remove> [options]");
            return 1;
        }

        string sub = args[0].ToLowerInvariant();
        Dictionary<string, string?> opts = ParseOptions(args.Skip(1).ToArray());
        string? stateDir = GetValue(opts, "state-dir");

        await using var runtime = new PcClientRuntime(stateDir);

        switch (sub)
        {
            case "add":
            {
                string? path = GetValue(opts, "path");
                string? provider = GetValue(opts, "provider");
                string? name = GetValue(opts, "name");
                string? id = GetValue(opts, "id");
                bool allowControl = !opts.ContainsKey("read-only");

                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(provider))
                {
                    await Console.Error.WriteLineAsync("Usage: workspace add --path <absDir> --provider codex|antigravity [--name <name>] [--id <id>] [--read-only] [--state-dir <dir>]");
                    return 1;
                }

                AuthorizedWorkspace created = runtime.AddWorkspace(path, name ?? string.Empty, provider, allowControl, id);
                Console.WriteLine($"Added workspace: id={created.WorkspaceId}, name={created.DisplayName}, provider={created.Provider}, control={created.AllowRemoteControl}, path={created.AbsolutePath}");
                return 0;
            }
            case "list":
            {
                PcRuntimeSnapshot snap = runtime.GetSnapshot();
                if (opts.ContainsKey("json"))
                {
                    Console.WriteLine(JsonSerializer.Serialize(snap.Workspaces, PrettyJson));
                    return 0;
                }

                if (snap.Workspaces.Count == 0)
                {
                    Console.WriteLine("No authorized workspaces configured.");
                    return 0;
                }

                foreach (AuthorizedWorkspace ws in snap.Workspaces)
                {
                    Console.WriteLine($"{ws.WorkspaceId}\t{ws.Provider}\tcontrol={ws.AllowRemoteControl}\t{ws.DisplayName}\t{ws.AbsolutePath}");
                }
                return 0;
            }
            case "remove":
            {
                string? id = GetValue(opts, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    await Console.Error.WriteLineAsync("Usage: workspace remove --id <workspaceId> [--state-dir <dir>]");
                    return 1;
                }

                bool removed = runtime.RemoveWorkspace(id);
                Console.WriteLine(removed ? $"Removed workspace '{id}'." : $"Workspace '{id}' not found.");
                return removed ? 0 : 1;
            }
            default:
                await Console.Error.WriteLineAsync($"Unknown workspace subcommand '{sub}'. Expected add, list, or remove.");
                return 1;
        }
    }

    private static async Task<int> HandleDiscoverAsync(PcClientRuntime runtime, Dictionary<string, string?> opts)
    {
        string? workspace = GetValue(opts, "workspace");
        bool createDefaults = !opts.ContainsKey("no-auto-workspace");
        ToolDiscoverySnapshot discovery = await runtime.DiscoverToolsAsync(createDefaults, workspace);
        PcRuntimeSnapshot snap = runtime.GetSnapshot();

        if (opts.ContainsKey("json"))
        {
            var payload = new
            {
                discovery,
                workspaces = snap.Workspaces
            };
            Console.WriteLine(JsonSerializer.Serialize(payload, PrettyJson));
        }
        else
        {
            PrintDiscoverySummary(discovery);
            Console.WriteLine($"Workspaces ({snap.Workspaces.Count}):");
            foreach (AuthorizedWorkspace ws in snap.Workspaces)
            {
                string kind = ws.IsAutoManagedDefault ? "default" : "custom";
                Console.WriteLine($"  - [{ws.WorkspaceId}] ({kind}) {ws.DisplayName} | provider={ws.Provider} | {ws.AbsolutePath}");
            }
        }

        return discovery.HasAnyReadyTool ? 0 : 2;
    }

    private static async Task<int> HandleProbeAsync(PcClientRuntime runtime, Dictionary<string, string?> opts)
    {
        string? workspace = GetValue(opts, "workspace");
        ToolDiscoverySnapshot discovery = await runtime.DiscoverToolsAsync(
            createDefaultWorkspacesIfEmpty: false,
            workspacePath: workspace);

        if (opts.ContainsKey("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(discovery, PrettyJson));
        }
        else
        {
            PrintDiscoverySummary(discovery);
        }

        return discovery.HasAnyReadyTool ? 0 : 2;
    }

    private static void PrintDiscoverySummary(ToolDiscoverySnapshot discovery)
    {
        Console.WriteLine($"Discovery Summary: {discovery.Summary}");
        Console.WriteLine($"Probe Workspace:   {discovery.ProbeWorkspacePath}");
        foreach (ToolDetectionResult tool in discovery.AllTools)
        {
            Console.WriteLine($"[{tool.Provider}] {tool.StatusLabel} ({tool.Status})");
            Console.WriteLine($"  Desktop: {(tool.DesktopAppDetected ? $"detected ({tool.DesktopAppSource}) -> {tool.DesktopAppPath}" : "not detected")}");
            Console.WriteLine($"  CLI:     {tool.CliBadgeText}{(string.IsNullOrWhiteSpace(tool.CliExecutablePath) ? "" : $" -> {tool.CliExecutablePath} ({tool.CliSource})")}");
            Console.WriteLine($"  Detail:  {tool.Summary}");
            if (!string.IsNullOrWhiteSpace(tool.RemediationHint))
            {
                Console.WriteLine($"  Hint:    {tool.RemediationHint}");
            }
        }
    }

    private static async Task<int> HandleSyncOnceAsync(PcClientRuntime runtime)
    {
        if (!runtime.IsPaired)
        {
            await Console.Error.WriteLineAsync("PC client is not paired. Run 'pair' first.");
            return 1;
        }

        await runtime.SyncOnceAsync();
        PcRuntimeSnapshot snap = runtime.GetSnapshot();
        Console.WriteLine($"Sync finished: state={snap.ConnectionState}, lastSyncUtc={FormatUtc(snap.LastSuccessfulSyncUtc)}, sessions={snap.Sessions.Count}, pendingConfirmation={snap.PendingConfirmationCount}");
        return snap.ConnectionState is PcConnectionState.Connected or PcConnectionState.Paused ? 0 : 1;
    }

    private static async Task<int> HandleRunAsync(PcClientRuntime runtime, Dictionary<string, string?> opts)
    {
        if (int.TryParse(GetValue(opts, "poll-sec"), out int pollSec) && pollSec >= 1 && pollSec <= 60)
        {
            runtime.UpdateToolSettings(null, null, pollSec);
        }

        if (opts.ContainsKey("paused"))
        {
            runtime.SetRemoteCommandsPaused(true);
        }

        using var stopCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopCts.Cancel();
        };

        runtime.StateChanged += snap =>
        {
            RuntimeLogEntry? latest = snap.RecentLogs.FirstOrDefault();
            if (latest is not null)
            {
                Console.WriteLine($"[{latest.TimestampUtc:HH:mm:ss}] [{latest.Level}] [{latest.Category}] {latest.Message}");
            }
        };

        Console.WriteLine($"Starting PC client background runtime (pcId={runtime.DeviceId:D}, short={runtime.ShortDeviceId}). Press Ctrl+C to stop.");

        if (!opts.ContainsKey("skip-discover"))
        {
            bool createDefaults = !opts.ContainsKey("no-auto-workspace");
            ToolDiscoverySnapshot discovery = await runtime.DiscoverToolsAsync(createDefaults, cancellationToken: stopCts.Token);
            PrintDiscoverySummary(discovery);
        }

        runtime.StartBackgroundLoop();

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown.
        }

        await runtime.StopBackgroundLoopAsync();
        Console.WriteLine("PC client stopped cleanly.");
        return 0;
    }

    private static async Task<int> HandleResolveAsync(PcClientRuntime runtime, Dictionary<string, string?> opts)
    {
        string? commandId = GetValue(opts, "command-id");
        string? status = GetValue(opts, "status");
        string? note = GetValue(opts, "note");

        if (string.IsNullOrWhiteSpace(commandId) ||
            !(string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)))
        {
            await Console.Error.WriteLineAsync("Usage: resolve --command-id <id> --status completed|failed [--note <text>] [--state-dir <dir>]");
            return 1;
        }

        bool markCompleted = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
        bool ok = await runtime.ResolvePendingCommandAsync(commandId, markCompleted, note);
        if (!ok)
        {
            await Console.Error.WriteLineAsync($"Command '{commandId}' was not found in pending_confirmation state.");
            return 1;
        }

        Console.WriteLine($"Resolved command '{commandId}' as '{(markCompleted ? "completed" : "failed")}'.");
        return 0;
    }

    private static Dictionary<string, string?> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            string key = token[2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                dict[key] = args[++i];
            }
            else
            {
                dict[key] = null;
            }
        }

        return dict;
    }

    private static string? GetValue(Dictionary<string, string?> opts, string key) =>
        opts.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string FormatUtc(DateTimeOffset? value) =>
        value is null ? "Never" : value.Value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Agent Remote Control - PC Client CLI (Windows & Linux)

            Usage:
              status    [--state-dir <dir>] [--json]
              pair      --server <url> --invite <code> [--name <displayName>] [--state-dir <dir>]
              unpair    [--state-dir <dir>]
              config    [--codex-exe <path>] [--agy-exe <path>] [--poll-sec <n>] [--name <displayName>] [--state-dir <dir>]
              workspace add --path <absDir> --provider codex|antigravity [--name <name>] [--id <id>] [--read-only] [--state-dir <dir>]
              workspace list [--state-dir <dir>] [--json]
              workspace remove --id <workspaceId> [--state-dir <dir>]
              discover  [--workspace <absDir>] [--no-auto-workspace] [--state-dir <dir>] [--json]
              probe     [--workspace <absDir>] [--state-dir <dir>] [--json]
              sync-once [--state-dir <dir>]
              run       [--state-dir <dir>] [--poll-sec <n>] [--paused] [--skip-discover] [--no-auto-workspace]
              resolve   --command-id <id> --status completed|failed [--note <text>] [--state-dir <dir>]
            """);
    }
}
