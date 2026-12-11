using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PcClient.Core.Models;

namespace PcClient.Core.Storage;

/// <summary>
/// Thread-safe, versioned, atomically persisted local state store for PC client configuration,
/// authorized workspaces, managed session mappings, and command execution ledger.
/// </summary>
public sealed class PcStateStore
{
    public const string StateFileName = "pc-state.json";
    private const int MaxLedgerEntries = 500;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly object _sync = new();
    private readonly string _stateDirectory;
    private readonly string _statePath;
    private PcClientState _state = new();

    public PcStateStore(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        _stateDirectory = Path.GetFullPath(stateDirectory);
        _statePath = Path.Combine(_stateDirectory, StateFileName);
    }

    public string StateDirectory => _stateDirectory;

    public string StateFilePath => _statePath;

    /// <summary>
    /// Loads the persisted state and marks any in-flight commands from a previous crash/restart
    /// as PendingConfirmation so they are never silently re-executed.
    /// </summary>
    public int LoadAndReconcileOnStartup()
    {
        lock (_sync)
        {
            Directory.CreateDirectory(_stateDirectory);

            if (!File.Exists(_statePath))
            {
                _state = new PcClientState();
                SaveLocked();
                return 0;
            }

            string raw = File.ReadAllText(_statePath, Utf8NoBom);
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new InvalidOperationException($"State file '{_statePath}' is empty.");
            }

            PcClientState? loaded = JsonSerializer.Deserialize<PcClientState>(raw, JsonOptions);
            if (loaded is null)
            {
                throw new InvalidOperationException($"State file '{_statePath}' could not be deserialized.");
            }

            if (loaded.SchemaVersion != PcClientState.CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"Unsupported PC client state schemaVersion={loaded.SchemaVersion}. Expected {PcClientState.CurrentSchemaVersion}.");
            }

            loaded.Workspaces ??= [];
            loaded.Sessions ??= [];
            loaded.Commands ??= [];
            if (loaded.PollIntervalSeconds < 1 || loaded.PollIntervalSeconds > 60)
            {
                loaded.PollIntervalSeconds = 2;
            }

            int reconciledCount = 0;
            DateTimeOffset now = DateTimeOffset.UtcNow;

            foreach (CommandLedgerEntry cmd in loaded.Commands)
            {
                if (cmd.State is CommandExecutionState.Claimed
                    or CommandExecutionState.Acknowledged
                    or CommandExecutionState.Executing)
                {
                    cmd.State = CommandExecutionState.PendingConfirmation;
                    cmd.ResultMessage = "PC client restarted while command execution outcome was uncertain. Manual confirmation required.";
                    cmd.UpdatedAtUtc = now;
                    reconciledCount++;

                    ManagedSessionRecord? session = loaded.Sessions
                        .FirstOrDefault(s => string.Equals(s.SessionId, cmd.SessionId, StringComparison.Ordinal));
                    if (session is not null)
                    {
                        session.Status = SessionStatuses.PendingConfirmation;
                        session.LastError = cmd.ResultMessage;
                        session.UpdatedAtUtc = now;
                    }
                }
            }

            foreach (ManagedSessionRecord session in loaded.Sessions)
            {
                if (string.Equals(session.Status, SessionStatuses.Running, StringComparison.OrdinalIgnoreCase))
                {
                    session.Status = SessionStatuses.PendingConfirmation;
                    session.LastError ??= "PC client restarted while session was running. Verify state before continuing.";
                    session.UpdatedAtUtc = now;
                }
            }

            _state = loaded;

            if (reconciledCount > 0)
            {
                SaveLocked();
            }

            return reconciledCount;
        }
    }

    public T Read<T>(Func<PcClientState, T> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (_sync)
        {
            return reader(_state);
        }
    }

    public void Update(Action<PcClientState> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        lock (_sync)
        {
            mutator(_state);
            TrimLedgerLocked();
            SaveLocked();
        }
    }

    public T Update<T>(Func<PcClientState, T> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        lock (_sync)
        {
            T result = mutator(_state);
            TrimLedgerLocked();
            SaveLocked();
            return result;
        }
    }

    internal void UpdateWorkspaces(Action<List<AuthorizedWorkspace>> mutator)
    {
        lock (_sync)
        {
            List<AuthorizedWorkspace> previous = _state.Workspaces;
            List<AuthorizedWorkspace> updated = previous.Select(workspace => workspace.Clone()).ToList();
            mutator(updated);
            _state.Workspaces = updated;
            try
            {
                SaveLocked();
            }
            catch
            {
                _state.Workspaces = previous;
                throw;
            }
        }
    }

    internal void SetFullDeviceAccess(bool enabled)
    {
        lock (_sync)
        {
            bool previous = _state.FullDeviceAccess;
            _state.FullDeviceAccess = enabled;
            try
            {
                SaveLocked();
            }
            catch
            {
                _state.FullDeviceAccess = previous;
                throw;
            }
        }
    }

    private void TrimLedgerLocked()
    {
        if (_state.Commands.Count <= MaxLedgerEntries)
        {
            return;
        }

        // Preserve all non-terminal and pending-confirmation commands; prune oldest terminal entries.
        List<CommandLedgerEntry> activeOrPending = _state.Commands
            .Where(c => c.State is not (CommandExecutionState.Completed or CommandExecutionState.Failed))
            .ToList();

        int terminalQuota = Math.Max(50, MaxLedgerEntries - activeOrPending.Count);
        List<CommandLedgerEntry> recentTerminal = _state.Commands
            .Where(c => c.State is CommandExecutionState.Completed or CommandExecutionState.Failed)
            .OrderByDescending(c => c.UpdatedAtUtc)
            .Take(terminalQuota)
            .ToList();

        _state.Commands = activeOrPending
            .Concat(recentTerminal)
            .OrderBy(c => c.ReceivedAtUtc)
            .ToList();
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(_stateDirectory);
        _state.SchemaVersion = PcClientState.CurrentSchemaVersion;

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(_state, JsonOptions);
        string tempPath = Path.Combine(_stateDirectory, $".{StateFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _statePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            throw;
        }
    }
}
