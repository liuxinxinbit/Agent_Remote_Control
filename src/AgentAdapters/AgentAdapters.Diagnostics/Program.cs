using System.Text.Json;
using System.Text.Json.Serialization;
using AgentAdapters.Abstractions;
using AgentAdapters.Antigravity;
using AgentAdapters.Codex;
using AgentAdapters.Models;
using AgentAdapters.Registry;

namespace AgentAdapters.Diagnostics;

public static class Program
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        if (args[0] == "--mock-codex")
        {
            return await MockStdioHarness.RunMockCodexAsync();
        }

        if (args[0] == "--mock-acp")
        {
            return await MockStdioHarness.RunMockAcpAsync();
        }

        string command = args[0].ToLowerInvariant();
        Dictionary<string, string?> parsed = ParseOptions(args.Skip(1).ToArray());

        try
        {
            return command switch
            {
                "probe" => await RunProbeAsync(parsed),
                "run" => await RunSingleAdapterAsync(parsed),
                "self-test" => await RunSelfTestAsync(parsed),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[error] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunProbeAsync(Dictionary<string, string?> opts)
    {
        string workspace = ResolveWorkspace(opts);
        bool jsonOutput = opts.ContainsKey("json");
        int timeoutSec = ParseInt(opts, "timeout-sec", 20);
        string? providerFilter = GetValue(opts, "provider");

        CodexAppServerOptions? codexOptions = null;
        AntigravityAcpOptions? agyOptions = null;

        if (providerFilter is null || providerFilter.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            codexOptions = new CodexAppServerOptions
            {
                ExecutablePath = GetValue(opts, "codex-exe") ?? "codex",
                WorkspacePath = workspace,
                StartupTimeout = TimeSpan.FromSeconds(timeoutSec),
                RequestTimeout = TimeSpan.FromSeconds(timeoutSec)
            };
        }

        if (providerFilter is null || providerFilter.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
        {
            agyOptions = new AntigravityAcpOptions
            {
                ExecutablePath = GetValue(opts, "agy-exe") ?? "agy",
                WorkspacePath = workspace,
                StartupTimeout = TimeSpan.FromSeconds(timeoutSec),
                RequestTimeout = TimeSpan.FromSeconds(timeoutSec)
            };
        }

        AdapterDiscoveryReport report = await AgentAdapterFactory.ProbeAllAsync(codexOptions, agyOptions);

        if (jsonOutput)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, PrettyJson));
        }
        else
        {
            Console.WriteLine($"Probe Summary: {report.Summary}");
            Console.WriteLine($"Workspace:     {workspace}");
            Console.WriteLine();
            foreach (AdapterProbeResult item in report.Results)
            {
                Console.WriteLine($"[{item.Provider}] Availability={item.Availability}");
                Console.WriteLine($"  Summary:      {item.Summary}");
                Console.WriteLine($"  Executable:   {item.Process.ConfiguredExecutable} -> {item.Process.ResolvedExecutablePath ?? "(not resolved)"}");
                if (item.Capabilities is not null)
                {
                    Console.WriteLine($"  Capabilities: protocol={item.Capabilities.ProtocolVersion}, resume={item.Capabilities.CanResumeSession}, history={item.Capabilities.CanReadHistory}, interrupt={item.Capabilities.CanInterruptTurn}, steer={item.Capabilities.CanSteerActiveTurn}");
                }
                Console.WriteLine($"  NativeMatrix: managed={item.NativeEvidence.ManagedSessionStatus}, nativeHistory={item.NativeEvidence.NativeHistoryStatus}, nativeLive={item.NativeEvidence.NativeLiveStatusStatus}, nativeControl={item.NativeEvidence.NativeControlStatus}");
                if (!string.IsNullOrWhiteSpace(item.RemediationHint))
                {
                    Console.WriteLine($"  Hint:         {item.RemediationHint}");
                }
                if (item.Process.RecentStderrLines.Count > 0)
                {
                    Console.WriteLine($"  StderrTail:   {string.Join(" | ", item.Process.RecentStderrLines.TakeLast(3))}");
                }
                Console.WriteLine();
            }
        }

        return report.HasAnyAvailableAdapter ? 0 : 2;
    }

    private static async Task<int> RunSingleAdapterAsync(Dictionary<string, string?> opts)
    {
        string providerRaw = GetValue(opts, "provider") ?? "codex";
        string workspace = ResolveWorkspace(opts);
        string prompt = GetValue(opts, "prompt") ?? "Reply with a brief diagnostic acknowledgement only.";
        string? followUp = GetValue(opts, "follow-up");
        string? resumeSessionId = GetValue(opts, "resume-session-id");
        int timeoutSec = ParseInt(opts, "timeout-sec", 120);
        int? interruptAfterMs = opts.ContainsKey("interrupt-after-ms") ? ParseInt(opts, "interrupt-after-ms", 1500) : null;
        bool jsonOutput = opts.ContainsKey("json");
        ServerRequestPolicy policy = string.Equals(GetValue(opts, "server-request-policy"), "accept", StringComparison.OrdinalIgnoreCase)
            ? ServerRequestPolicy.AcceptForDiagnostics
            : ServerRequestPolicy.DeclineByDefault;

        IAgentAdapter adapter;
        if (providerRaw.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            adapter = AgentAdapterFactory.CreateCodexAdapter(new CodexAppServerOptions
            {
                ExecutablePath = GetValue(opts, "exe") ?? GetValue(opts, "codex-exe") ?? "codex",
                WorkspacePath = workspace,
                StartupTimeout = TimeSpan.FromSeconds(Math.Min(timeoutSec, 30)),
                RequestTimeout = TimeSpan.FromSeconds(Math.Min(timeoutSec, 30)),
                TurnTimeout = TimeSpan.FromSeconds(timeoutSec),
                ServerRequestPolicy = policy
            });
        }
        else if (providerRaw.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
        {
            adapter = AgentAdapterFactory.CreateAntigravityAdapter(new AntigravityAcpOptions
            {
                ExecutablePath = GetValue(opts, "exe") ?? GetValue(opts, "agy-exe") ?? "agy",
                WorkspacePath = workspace,
                StartupTimeout = TimeSpan.FromSeconds(Math.Min(timeoutSec, 30)),
                RequestTimeout = TimeSpan.FromSeconds(Math.Min(timeoutSec, 30)),
                TurnTimeout = TimeSpan.FromSeconds(timeoutSec),
                ServerRequestPolicy = policy
            });
        }
        else
        {
            await Console.Error.WriteLineAsync($"Unknown provider '{providerRaw}'. Use 'codex' or 'antigravity'.");
            return 1;
        }

        await using (adapter)
        {
            var capturedEvents = new List<AdapterEvent>();
            using var eventCts = new CancellationTokenSource();
            Task eventDrainTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (AdapterEvent ev in adapter.EventReader.ReadAllAsync(eventCts.Token))
                    {
                        capturedEvents.Add(ev);
                        if (!jsonOutput && ev.Kind == AdapterEventKind.TextDelta && !string.IsNullOrEmpty(ev.TextDelta))
                        {
                            Console.Write(ev.TextDelta);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            AdapterCapabilities capabilities = await adapter.ConnectAsync();

            SessionStateSnapshot session = !string.IsNullOrWhiteSpace(resumeSessionId)
                ? await adapter.ResumeSessionAsync(resumeSessionId)
                : await adapter.CreateSessionAsync();

            if (!jsonOutput)
            {
                Console.WriteLine($"[{adapter.Provider}] Session={session.Locator.NativeSessionId} (historyTurns={session.HistoryTurns.Count})");
            }

            TurnSubmissionResult firstTurn;
            if (interruptAfterMs is int delayMs)
            {
                Task<TurnSubmissionResult> turnTask = adapter.SendTurnAsync(session.Locator.NativeSessionId, prompt);
                await Task.Delay(delayMs);
                await adapter.InterruptOrCancelAsync(session.Locator.NativeSessionId);
                firstTurn = await turnTask;
            }
            else
            {
                firstTurn = await adapter.SendTurnAsync(session.Locator.NativeSessionId, prompt);
            }

            if (!jsonOutput)
            {
                Console.WriteLine();
                Console.WriteLine($"[Turn 1] id={firstTurn.NativeTurnId} state={firstTurn.State} stopReason={firstTurn.StopReason}");
            }

            TurnSubmissionResult? secondTurn = null;
            if (!string.IsNullOrWhiteSpace(followUp))
            {
                secondTurn = await adapter.SendTurnAsync(session.Locator.NativeSessionId, followUp);
                if (!jsonOutput)
                {
                    Console.WriteLine();
                    Console.WriteLine($"[Turn 2] id={secondTurn.NativeTurnId} state={secondTurn.State} stopReason={secondTurn.StopReason}");
                }
            }

            SessionStateSnapshot finalState = await adapter.GetSessionStateAsync(session.Locator.NativeSessionId);
            ProcessDiagnosticSnapshot diag = adapter.GetDiagnosticsSnapshot();
            NativeSessionEvidence evidence = adapter.GetNativeSessionEvidence();

            eventCts.Cancel();
            await Task.WhenAny(eventDrainTask, Task.Delay(200));

            if (jsonOutput)
            {
                var payload = new
                {
                    capabilities,
                    session = finalState,
                    firstTurn,
                    secondTurn,
                    eventCount = capturedEvents.Count,
                    events = capturedEvents,
                    diagnostics = diag,
                    nativeEvidence = evidence
                };
                Console.WriteLine(JsonSerializer.Serialize(payload, PrettyJson));
            }
            else
            {
                Console.WriteLine($"Events captured: {capturedEvents.Count}, Stderr lines: {diag.RecentStderrLines.Count}");
            }

            return 0;
        }
    }

    private static async Task<int> RunSelfTestAsync(Dictionary<string, string?> opts)
    {
        string workspace = ResolveWorkspace(opts);
        (string selfExe, string[] selfPrefixArgs) = ResolveSelfInvocation();
        var results = new List<(string Name, bool Passed, string Detail)>();

        // 1. Unavailable executable diagnostic test
        {
            AdapterDiscoveryReport report = await AgentAdapterFactory.ProbeAllAsync(
                new CodexAppServerOptions { ExecutablePath = "nonexistent-codex-binary-xyz", WorkspacePath = workspace },
                new AntigravityAcpOptions { ExecutablePath = "nonexistent-agy-binary-xyz", WorkspacePath = workspace });

            bool ok = !report.HasAnyAvailableAdapter &&
                      report.Results.Count == 2 &&
                      report.Results.All(r => r.Availability == AdapterAvailabilityStatus.ExecutableNotFound);
            results.Add(("UnavailableAdaptersDiagnostic", ok, report.Summary));
        }

        // 2. Codex mock full lifecycle: handshake -> create -> stream + server request -> resume history -> interrupt -> exit handling
        {
            string[] codexArgs = [.. selfPrefixArgs, "--mock-codex"];
            var codexOpts = new CodexAppServerOptions
            {
                ExecutablePath = selfExe,
                SubcommandArguments = codexArgs,
                WorkspacePath = workspace,
                ServerRequestPolicy = ServerRequestPolicy.DeclineByDefault,
                StartupTimeout = TimeSpan.FromSeconds(10),
                RequestTimeout = TimeSpan.FromSeconds(10),
                TurnTimeout = TimeSpan.FromSeconds(10)
            };

            await using var adapter = new CodexAppServerAdapter(codexOpts);
            var events = new List<AdapterEvent>();
            using var drainCts = new CancellationTokenSource();
            Task drain = Task.Run(async () =>
            {
                try
                {
                    await foreach (AdapterEvent ev in adapter.EventReader.ReadAllAsync(drainCts.Token))
                    {
                        events.Add(ev);
                    }
                }
                catch (OperationCanceledException) { }
            });

            AdapterCapabilities caps = await adapter.ConnectAsync();
            SessionStateSnapshot created = await adapter.CreateSessionAsync();
            TurnSubmissionResult turn1 = await adapter.SendTurnAsync(created.Locator.NativeSessionId, "Hello TRIGGER_APPROVAL");
            SessionStateSnapshot resumed = await adapter.ResumeSessionAsync(created.Locator.NativeSessionId);

            // Interrupt test
            Task<TurnSubmissionResult> interruptTask = adapter.SendTurnAsync(created.Locator.NativeSessionId, "WAIT_INTERRUPT");
            await Task.Delay(150);
            await adapter.InterruptOrCancelAsync(created.Locator.NativeSessionId);
            TurnSubmissionResult interrupted = await interruptTask;

            // Unexpected process exit test
            bool exitCaught = false;
            try
            {
                await adapter.SendTurnAsync(created.Locator.NativeSessionId, "TRIGGER_EXIT");
            }
            catch (AdapterProcessExitedException ex) when (ex.ExitCode == 42)
            {
                exitCaught = true;
            }

            await Task.Delay(100);
            drainCts.Cancel();
            await Task.WhenAny(drain, Task.Delay(200));

            bool ok = caps.CanCreateSession &&
                      turn1.State == TurnLifecycleState.Completed &&
                      turn1.FinalText.Contains("Hello TRIGGER_APPROVAL", StringComparison.Ordinal) &&
                      resumed.HistoryTurns.Count == 1 &&
                      resumed.ActiveTurn is null &&
                      interrupted.State == TurnLifecycleState.Interrupted &&
                      exitCaught &&
                      events.Any(e => e.Kind == AdapterEventKind.ServerRequestResponded) &&
                      adapter.GetDiagnosticsSnapshot().RecentStderrLines.Count > 0;

            results.Add(("CodexMockProtocolLifecycle", ok,
                $"session={created.Locator.NativeSessionId}, historyTurns={resumed.HistoryTurns.Count}, interrupted={interrupted.State}, exitCaught={exitCaught}, events={events.Count}"));
        }

        // 3. Antigravity ACP mock full lifecycle: initialize -> session/new -> prompt + permission request -> session/load replay -> cancel
        {
            string[] acpArgs = [.. selfPrefixArgs, "--mock-acp"];
            var acpOpts = new AntigravityAcpOptions
            {
                ExecutablePath = selfExe,
                SubcommandArguments = acpArgs,
                WorkspacePath = workspace,
                ServerRequestPolicy = ServerRequestPolicy.DeclineByDefault,
                StartupTimeout = TimeSpan.FromSeconds(10),
                RequestTimeout = TimeSpan.FromSeconds(10),
                TurnTimeout = TimeSpan.FromSeconds(10)
            };

            await using var adapter = new AntigravityAcpAdapter(acpOpts);
            var events = new List<AdapterEvent>();
            using var drainCts = new CancellationTokenSource();
            Task drain = Task.Run(async () =>
            {
                try
                {
                    await foreach (AdapterEvent ev in adapter.EventReader.ReadAllAsync(drainCts.Token))
                    {
                        events.Add(ev);
                    }
                }
                catch (OperationCanceledException) { }
            });

            AdapterCapabilities caps = await adapter.ConnectAsync();
            SessionStateSnapshot created = await adapter.CreateSessionAsync();
            TurnSubmissionResult turn1 = await adapter.SendTurnAsync(created.Locator.NativeSessionId, "Hello TRIGGER_PERMISSION");
            SessionStateSnapshot loaded = await adapter.ResumeSessionAsync(created.Locator.NativeSessionId);

            // Cancel test
            Task<TurnSubmissionResult> cancelTask = adapter.SendTurnAsync(created.Locator.NativeSessionId, "WAIT_CANCEL");
            await Task.Delay(150);
            await adapter.InterruptOrCancelAsync(created.Locator.NativeSessionId);
            TurnSubmissionResult cancelled = await cancelTask;

            await Task.Delay(100);
            drainCts.Cancel();
            await Task.WhenAny(drain, Task.Delay(200));

            NativeSessionEvidence evidence = adapter.GetNativeSessionEvidence();

            bool ok = caps.CanCreateSession &&
                      caps.CanResumeSession &&
                      turn1.State == TurnLifecycleState.Completed &&
                      turn1.FinalText.Contains("Hello TRIGGER_PERMISSION", StringComparison.Ordinal) &&
                      loaded.HistoryTurns.Count == 1 &&
                      cancelled.State == TurnLifecycleState.Cancelled &&
                      events.Any(e => e.Kind == AdapterEventKind.ServerRequestResponded) &&
                      events.Any(e => e.IsHistoricalReplay) &&
                      evidence.NativeControlStatus == EvidenceStatus.Unsupported &&
                      adapter.GetDiagnosticsSnapshot().RecentStderrLines.Count > 0;

            results.Add(("AntigravityAcpMockProtocolLifecycle", ok,
                $"session={created.Locator.NativeSessionId}, replayedTurns={loaded.HistoryTurns.Count}, cancelled={cancelled.State}, events={events.Count}"));
        }

        bool allPassed = results.All(r => r.Passed);
        foreach ((string name, bool passed, string detail) in results)
        {
            Console.WriteLine($"[{(passed ? "PASS" : "FAIL")}] {name}: {detail}");
        }

        return allPassed ? 0 : 1;
    }

    private static (string Executable, string[] PrefixArgs) ResolveSelfInvocation()
    {
        string processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine current process path for self-test.");
        string exeName = Path.GetFileNameWithoutExtension(processPath);

        if (exeName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (processPath, [typeof(Program).Assembly.Location]);
        }

        return (processPath, Array.Empty<string>());
    }

    private static string ResolveWorkspace(Dictionary<string, string?> opts)
    {
        string workspace = GetValue(opts, "workspace") ?? Environment.CurrentDirectory;
        return Path.GetFullPath(workspace);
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

    private static int ParseInt(Dictionary<string, string?> opts, string key, int defaultValue) =>
        opts.TryGetValue(key, out string? raw) && int.TryParse(raw, out int parsed) && parsed > 0
            ? parsed
            : defaultValue;

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            AgentAdapters.Diagnostics - Controlled local stdio adapter probe & diagnostic runner

            Usage:
              probe [--workspace <dir>] [--provider codex|antigravity] [--codex-exe <path>] [--agy-exe <path>] [--timeout-sec <n>] [--json]
              run   --provider codex|antigravity --workspace <dir> [--exe <path>] [--prompt <text>] [--follow-up <text>]
                    [--resume-session-id <id>] [--interrupt-after-ms <ms>] [--server-request-policy decline|accept]
                    [--timeout-sec <n>] [--json]
              self-test [--workspace <dir>]

            Notes:
              - Never scans or reads existing user sessions.
              - 'run' creates a dedicated test session unless --resume-session-id is explicitly passed.
              - Tool execution permissions remain governed by the underlying tool; server requests default to decline.
            """);
    }
}
