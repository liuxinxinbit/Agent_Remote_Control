using System.Globalization;
using System.Text.Json;
using AgentAdapters.Antigravity;
using AgentAdapters.Codex;
using AgentAdapters.Models;
using Microsoft.Data.Sqlite;
using PcClient.Core.Models;

namespace PcClient.Core.Execution;

internal sealed class DesktopSessionMonitor(string workingDirectory, Action<string, string, string> log) : IAsyncDisposable
{
    public const string CodexSessionPrefix = "native-codex:";
    public const string AntigravitySessionPrefix = "native-antigravity:";
    internal const string CodexReadOnlyWorkspace = "codex-observed";
    internal const string AntigravityDesktopStorage = "antigravity";
    private const string AntigravityReadOnlyWorkspace = "antigravity-observed";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, (DateTimeOffset Updated, CodexLocalTurn Turn)> _turns = new(StringComparer.Ordinal);
    private CodexAppServerAdapter? _codex;
    private string? _codexPath;
    internal CodexAppServerAdapter? LocalCodex => _codex?.IsConnected == true ? _codex : null;
    private AntigravityAcpAdapter? _antigravity;
    private string? _antigravityPath;
    private IReadOnlyDictionary<string, string?>? _antigravityCatalog;
    private DateTimeOffset _nextRefresh;
    private ManagedSessionRecord[] _codexSessions = [];
    private ManagedSessionRecord[] _antigravitySessions = [];
    private IReadOnlySet<string> _archivedCodexIds = new HashSet<string>(StringComparer.Ordinal);
    private IReadOnlySet<string> _archivedAntigravityIds = new HashSet<string>(StringComparer.Ordinal);

    public IEnumerable<ManagedSessionRecord> Sessions =>
        Volatile.Read(ref _codexSessions).Concat(Volatile.Read(ref _antigravitySessions));

    public ManagedSessionRecord? FindResumableSession(string sessionId) =>
        Sessions.FirstOrDefault(s => s.SessionId == sessionId && s.NativeWorkspacePath is not null && !IsArchivedSession(s))?.Clone();

    internal static bool IsDesktopSession(string sessionId) =>
        sessionId.StartsWith(CodexSessionPrefix, StringComparison.Ordinal) ||
        sessionId.StartsWith(AntigravitySessionPrefix, StringComparison.Ordinal);

    public bool IsArchivedCodex(ManagedSessionRecord session) =>
        session.Provider == ProviderNames.Codex && session.NativeSessionId is { } id &&
        Volatile.Read(ref _archivedCodexIds).Contains(id);

    public bool IsArchivedSession(ManagedSessionRecord session) =>
        IsArchivedCodex(session) || (session.Provider == ProviderNames.Antigravity && session.NativeSessionId is { } id &&
            Volatile.Read(ref _archivedAntigravityIds).Contains(id));

    public async Task RefreshAsync(string codexExecutable, string agyExecutable, bool fullDeviceAccess,
        CancellationToken cancellationToken)
    {
        if (_nextRefresh > DateTimeOffset.UtcNow)
        {
            return;
        }

        _nextRefresh = DateTimeOffset.UtcNow + RefreshInterval;
        await RefreshAntigravityCatalogAsync(agyExecutable, fullDeviceAccess, cancellationToken).ConfigureAwait(false);
        RefreshAntigravityDesktop(fullDeviceAccess, fullDeviceAccess ? _antigravityCatalog : null);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(fullDeviceAccess ? 7 : 4));
            if (_codex is null || !_codex.IsConnected || _codexPath != codexExecutable)
            {
                if (_codex is not null) await _codex.DisposeAsync().ConfigureAwait(false);
                _codexPath = codexExecutable;
                _codex = new CodexAppServerAdapter(new CodexAppServerOptions
                {
                    ExecutablePath = codexExecutable,
                    WorkspacePath = workingDirectory,
                    ExperimentalApi = true,
                    RequestTimeout = TimeSpan.FromSeconds(2)
                });
                await _codex.ConnectAsync(deadline.Token).ConfigureAwait(false);
            }

            IReadOnlyList<CodexLocalThread> threads = await _codex.ListLocalThreadsAsync(
                fullDeviceAccess ? 500 : 50, deadline.Token).ConfigureAwait(false);
            IReadOnlySet<string> archived = await _codex.ListArchivedLocalThreadIdsAsync(deadline.Token).ConfigureAwait(false);
            Volatile.Write(ref _archivedCodexIds, archived);
            var projectedTurns = CodexConversationActivity.ReadProjectedTurns(threads, cancellationToken);
            DateTimeOffset observedAt = DateTimeOffset.UtcNow;
            var sessions = new List<ManagedSessionRecord>(threads.Count);
            var recentTurns = new Dictionary<string, (DateTimeOffset Updated, CodexLocalTurn Turn)>(StringComparer.Ordinal);
            foreach (CodexLocalThread thread in threads)
            {
                DateTimeOffset updated = LatestWrite(thread);
                if (!_turns.TryGetValue(thread.Id, out var cached) || cached.Updated != updated)
                {
                    try
                    {
                        if (!deadline.IsCancellationRequested)
                        {
                            cached = (updated, await _codex.ReadLatestLocalTurnAsync(thread.Id, deadline.Token).ConfigureAwait(false));
                        }
                    }
                    catch (AdapterProtocolException)
                    {
                        cached = (updated, new CodexLocalTurn(null, null));
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Keep publishing the index while the remaining turn summaries wait for the next refresh.
                    }
                }

                if (cached.Turn is not null) recentTurns[thread.Id] = cached;
                string status = CodexConversationActivity.ResolveStatus(thread, cached.Turn,
                    projectedTurns.GetValueOrDefault(thread.Id), updated, observedAt);
                sessions.Add(new ManagedSessionRecord
                {
                    SessionId = CodexSessionPrefix + thread.Id,
                    NativeSessionId = thread.Id,
                    NativeWorkspacePath = thread.WorkspacePath,
                    WorkspaceId = CodexReadOnlyWorkspace,
                    Provider = ProviderNames.Codex,
                    Title = Clip(thread.Title, 96),
                    Status = status,
                    LastText = Clip(cached.Turn?.LastAnswer, 300),
                    UpdatedAtUtc = updated
                });
            }

            _turns.Clear();
            foreach (var entry in recentTurns)
            {
                _turns.Add(entry.Key, entry.Value);
            }

            Volatile.Write(ref _codexSessions, sessions.ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AdapterException or OperationCanceledException)
        {
            log("WARN", "Discovery", $"Could not read Codex desktop history: {ex.Message}");
        }
    }

    private async Task RefreshAntigravityCatalogAsync(string executable, bool enabled, CancellationToken cancellationToken)
    {
        if (!enabled || _antigravityPath != executable || _antigravity?.IsConnected == false)
        {
            if (_antigravity is not null) await _antigravity.DisposeAsync().ConfigureAwait(false);
            _antigravity = null;
            _antigravityCatalog = null;
            _antigravityPath = executable;
        }
        if (!enabled) return;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            _antigravity ??= new AntigravityAcpAdapter(new AntigravityAcpOptions
            {
                ExecutablePath = executable,
                WorkspacePath = workingDirectory,
                RequestTimeout = TimeSpan.FromSeconds(2)
            });
            var capabilities = await _antigravity.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (capabilities.CanResumeSession)
            {
                _antigravityCatalog = await _antigravity.ListLocalSessionsAsync(deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is AdapterException or OperationCanceledException)
        {
            log("WARN", "Discovery", $"Could not list resumable Antigravity desktop sessions ({ex.GetType().Name}).");
        }
    }

    private void RefreshAntigravityDesktop(bool fullDeviceAccess, IReadOnlyDictionary<string, string?>? catalog)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string storage = Path.Combine(home, ".gemini", AntigravityDesktopStorage);
        string path = Path.Combine(storage, "conversation_summaries.db");
        if (!File.Exists(path))
        {
            Volatile.Write(ref _antigravitySessions, []);
            return;
        }

        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ConnectionString);
            db.Open();
            bool hasSearchIndex;
            using (SqliteCommand schema = db.CreateCommand())
            {
                schema.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='conversations_fts'";
                hasSearchIndex = schema.ExecuteScalar() is not null;
            }

            if (!hasSearchIndex)
            {
                Volatile.Write(ref _antigravitySessions, []);
                return;
            }

            using (SqliteCommand archiveQuery = db.CreateCommand())
            {
                archiveQuery.CommandText = "SELECT DISTINCT conversation_id FROM conversations_fts WHERE CAST(archived AS INTEGER) <> 0";
                using SqliteDataReader archived = archiveQuery.ExecuteReader();
                var archivedIds = new HashSet<string>(StringComparer.Ordinal);
                while (archived.Read())
                {
                    if (!archived.IsDBNull(0) && Guid.TryParse(archived.GetString(0), out Guid id))
                    {
                        archivedIds.Add(id.ToString("D"));
                    }
                }
                Volatile.Write(ref _archivedAntigravityIds, archivedIds);
            }

            using SqliteCommand query = db.CreateCommand();
            query.CommandText = """
                SELECT conversation_id, title, preview, last_modified_time, status, not_fully_idle, killed,
                       (SELECT substr(agent_body, -300) FROM conversations_fts f
                        WHERE f.conversation_id = s.conversation_id AND length(agent_body) > 0
                        ORDER BY CAST(chunk_index AS INTEGER) DESC LIMIT 1),
                       workspace_uris, app_data_dir, 0
                FROM conversation_summaries s
                WHERE conversation_id IS NOT NULL AND parent_conversation_id = '' AND (title <> '' OR preview <> '')
                  AND NOT EXISTS (SELECT 1 FROM conversations_fts f WHERE f.conversation_id = s.conversation_id AND CAST(f.archived AS INTEGER) <> 0)
                ORDER BY last_modified_time DESC
                LIMIT $sessionLimit
                """;
            query.Parameters.AddWithValue("$sessionLimit", fullDeviceAccess ? 500 : 50);
            List<ManagedSessionRecord> sessions;
            using (SqliteDataReader records = query.ExecuteReader())
            {
                sessions = ReadAntigravityIndex(records, storage, fullDeviceAccess, catalog)
                    .Select(entry => entry.Session).ToList();
            }
            if (fullDeviceAccess)
            {
                MergeAntigravityDesktopMirror(home, storage, sessions);
            }
            Volatile.Write(ref _antigravitySessions, sessions.OrderByDescending(session => session.UpdatedAtUtc).Take(500).ToArray());
        }
        catch (SqliteException ex)
        {
            log("WARN", "Discovery", $"Could not read Antigravity desktop history: {ex.SqliteErrorCode}.");
        }
    }

    private void MergeAntigravityDesktopMirror(string home, string storage, List<ManagedSessionRecord> sessions)
    {
        string path = Path.Combine(home, ".gemini", "antigravity-cli", "conversation_summaries.db");
        if (!File.Exists(path)) return;

        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ConnectionString);
            db.Open();
            using SqliteCommand query = db.CreateCommand();
            query.CommandText = """
                SELECT conversation_id, title, preview, last_modified_time, status,
                       not_fully_idle, killed, NULL, workspace_uris, app_data_dir,
                       COALESCE(status, '') = '' AND step_count > 0
                FROM conversation_summaries
                WHERE app_data_dir = $storage AND parent_conversation_id = '' AND (title <> '' OR preview <> '')
                ORDER BY last_modified_time DESC LIMIT 500
                """;
            query.Parameters.AddWithValue("$storage", AntigravityDesktopStorage);
            using SqliteDataReader rows = query.ExecuteReader();
            var index = sessions.Select((session, position) => (session.SessionId, position))
                .ToDictionary(entry => entry.SessionId, entry => entry.position, StringComparer.Ordinal);
            foreach (var (mirrored, inferredIdle) in ReadAntigravityIndex(rows, storage, fullDeviceAccess: true, catalog: null))
            {
                if (!mirrored.UseAntigravityDesktopStorage || IsArchivedSession(mirrored)) continue;
                if (!index.TryGetValue(mirrored.SessionId, out int position))
                {
                    if (inferredIdle && mirrored.Status == "unknown")
                        mirrored.Status = SessionStatuses.Idle;
                    index.Add(mirrored.SessionId, sessions.Count);
                    sessions.Add(mirrored);
                }
                else if (ShouldUseAntigravityMirror(sessions[position], mirrored))
                {
                    mirrored.LastText = sessions[position].LastText;
                    sessions[position] = mirrored;
                }
            }
        }
        catch (SqliteException ex)
        {
            log("WARN", "Discovery", $"Could not read mirrored Antigravity history ({ex.SqliteErrorCode}).");
        }
    }

    internal static bool ShouldUseAntigravityMirror(ManagedSessionRecord desktop, ManagedSessionRecord mirror) =>
        mirror.Status != "unknown" && mirror.UpdatedAtUtc > desktop.UpdatedAtUtc &&
        (mirror.Status != SessionStatuses.Idle || desktop.Status is not (SessionStatuses.Running or SessionStatuses.Waiting));

    internal static IEnumerable<(ManagedSessionRecord Session, bool InferredIdle)> ReadAntigravityIndex(SqliteDataReader rows, string storage,
        bool fullDeviceAccess, IReadOnlyDictionary<string, string?>? catalog)
    {
        while (rows.Read())
        {
            if (rows.IsDBNull(0) || rows.IsDBNull(3) || !Guid.TryParse(rows.GetString(0), out Guid id) ||
                !DateTimeOffset.TryParse(rows.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updated))
            {
                continue;
            }

            string title = rows.GetString(1);
            string preview = rows.GetString(2);
            string nativeId = id.ToString("D");
            // Summaries can be mirrored before the app index is refreshed. Route by the physical trajectory.
            bool desktopStorage = !rows.IsDBNull(9) &&
                rows.GetString(9) == AntigravityDesktopStorage &&
                File.Exists(Path.Combine(storage, "conversations", nativeId + ".db"));
            string? workspace = desktopStorage
                ? ReadWorkspaceDirectory(rows.IsDBNull(8) ? null : rows.GetString(8), fullDeviceAccess)
                : catalog is not null && catalog.TryGetValue(nativeId, out string? directory)
                    ? NormalizeAcpDirectory(directory)
                    : null;
            string? status = rows.IsDBNull(4) ? null : rows.GetString(4);
            bool notFullyIdle = rows.GetBoolean(5);
            string mapped = rows.GetBoolean(6) ? SessionStatuses.Idle : status switch
            {
                "CASCADE_RUN_STATUS_RUNNING" => SessionStatuses.Running,
                "CASCADE_RUN_STATUS_WAITING" or "CASCADE_RUN_STATUS_PAUSED" => SessionStatuses.Waiting,
                "CASCADE_RUN_STATUS_ERROR" => SessionStatuses.Failed,
                "CASCADE_RUN_STATUS_IDLE" => notFullyIdle ? SessionStatuses.Running : SessionStatuses.Idle,
                null or "" when notFullyIdle => SessionStatuses.Running,
                _ => "unknown"
            };
            yield return (new ManagedSessionRecord
            {
                SessionId = AntigravitySessionPrefix + nativeId,
                NativeSessionId = nativeId,
                NativeWorkspacePath = workspace,
                UseAntigravityDesktopStorage = desktopStorage,
                Provider = ProviderNames.Antigravity,
                WorkspaceId = AntigravityReadOnlyWorkspace,
                Title = Clip(string.IsNullOrWhiteSpace(title) ? preview : title, 96),
                LastText = rows.IsDBNull(7) ? null : Clip(rows.GetString(7), 300),
                Status = mapped,
                UpdatedAtUtc = updated.ToUniversalTime()
            }, rows.GetBoolean(10));
        }
    }

    private static DateTimeOffset LatestWrite(CodexLocalThread thread)
    {
        DateTimeOffset updated = thread.UpdatedAtUtc;
        if (!string.IsNullOrWhiteSpace(thread.RolloutPath))
        {
            try
            {
                DateTimeOffset written = File.GetLastWriteTimeUtc(thread.RolloutPath);
                if (written > updated) updated = written;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return updated;
    }

    private static string NormalizeAcpDirectory(string? directory)
    {
        if (directory is null) return string.Empty;
        if (Uri.TryCreate(directory, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            return uri.LocalPath;
        }
        return directory;
    }

    private static string ReadWorkspaceDirectory(string? workspaceUris, bool fullDeviceAccess)
    {
        if (string.IsNullOrWhiteSpace(workspaceUris)) return string.Empty;
        try
        {
            string[] uris = JsonSerializer.Deserialize<string[]>(workspaceUris) ?? [];
            if (!fullDeviceAccess && uris.Length != 1) return string.Empty;
            return uris.Select(NormalizeAcpDirectory).FirstOrDefault(path =>
                Path.IsPathFullyQualified(path) && Directory.Exists(path)) ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    internal static bool PathsMatch(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string GetAuthorizedCodexWorkspaceId(IEnumerable<AuthorizedWorkspace> workspaces, string directory) =>
        workspaces.FirstOrDefault(workspace => workspace.AllowRemoteControl && workspace.Provider == ProviderNames.Codex &&
            PathsMatch(workspace.AbsolutePath, directory))?.WorkspaceId ?? CodexReadOnlyWorkspace;

    internal static string ResolveDesktopWorkspaceId(string provider, ManagedSessionRecord? observed, PcClientState state)
    {
        if (provider == ProviderNames.Antigravity)
        {
            if (observed?.NativeSessionId is null) return AntigravityReadOnlyWorkspace;
            if (state.FullDeviceAccess) return FullDeviceWorkspace.AntigravityId;
            if (!observed.UseAntigravityDesktopStorage ||
                observed.NativeWorkspacePath is not { } path || !Directory.Exists(path))
                return AntigravityReadOnlyWorkspace;

            return state.Workspaces.FirstOrDefault(w => w.AllowRemoteControl &&
                w.Provider == ProviderNames.Antigravity && PathsMatch(w.AbsolutePath, path))
                ?.WorkspaceId ?? AntigravityReadOnlyWorkspace;
        }

        if (observed?.NativeWorkspacePath is not { } directory) return CodexReadOnlyWorkspace;
        string scoped = Directory.Exists(directory)
            ? GetAuthorizedCodexWorkspaceId(state.Workspaces, directory)
            : CodexReadOnlyWorkspace;
        return state.FullDeviceAccess && scoped == CodexReadOnlyWorkspace ? FullDeviceWorkspace.CodexId : scoped;
    }

    private static string Clip(string? text, int limit)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        int length = Math.Min(trimmed.Length, limit);
        if (length > 0 && char.IsHighSurrogate(trimmed[length - 1])) length--;
        return trimmed[..length];
    }

    public async ValueTask DisposeAsync()
    {
        if (_antigravity is not null)
        {
            await _antigravity.DisposeAsync().ConfigureAwait(false);
            _antigravity = null;
        }
        if (_codex is not null)
        {
            await _codex.DisposeAsync().ConfigureAwait(false);
            _codex = null;
        }
    }
}
