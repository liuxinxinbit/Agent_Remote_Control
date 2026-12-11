using System.Text;
using System.Text.Json;
using AgentAdapters.Codex;
using Microsoft.Data.Sqlite;
using PcClient.Core.Models;

namespace PcClient.Core.Execution;

internal sealed record CodexProjectedTurn(string Id, string Status, long? StartedAtUnixSeconds, bool HasCompletionTime);

internal static class CodexConversationActivity
{
    private static readonly TimeSpan RecentActivity = TimeSpan.FromMinutes(10);
    private const int MaxRolloutTailBytes = 512 * 1024;

    public static IReadOnlyDictionary<string, CodexProjectedTurn> ReadProjectedTurns(
        IReadOnlyList<CodexLocalThread> threads, CancellationToken cancellationToken)
    {
        var turns = new Dictionary<string, CodexProjectedTurn>(StringComparer.Ordinal);
        if (threads.Count == 0) return turns;

        string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        string path = Path.Combine(home, "thread_history_1.sqlite");
        if (!File.Exists(path)) return turns;

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT thread_id, turn_id, status, started_at, completed_at
                FROM json_each($threads) AS id
                JOIN thread_turns AS turn ON turn.rowid = (
                    SELECT rowid FROM thread_turns
                    WHERE thread_id = id.value
                    ORDER BY rollout_ordinal DESC
                    LIMIT 1
                )
                """;
            command.Parameters.AddWithValue("$threads", JsonSerializer.Serialize(threads.Select(t => t.Id)));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                turns[reader.GetString(0)] = new CodexProjectedTurn(reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3), !reader.IsDBNull(4));
            }
        }
        catch (SqliteException)
        {
            // Keep app-server and bounded rollout fallback available if the projection is absent or busy.
        }

        return turns;
    }

    public static string ResolveStatus(CodexLocalThread thread, CodexLocalTurn? turn, CodexProjectedTurn? projected,
        DateTimeOffset lastWrite, DateTimeOffset now)
    {
        if (thread.RuntimeStatus == "active") return SessionStatuses.Running;

        bool recent = now - lastWrite < RecentActivity;
        string? actual = turn?.Status;
        bool projectionCurrent = projected is not null &&
            (turn?.StartedAtUnixSeconds is not { } rpcStart || projected.StartedAtUnixSeconds is not { } projectedStart ||
                rpcStart <= projectedStart) &&
            !((turn?.HasCompletionTime == true || turn?.ErrorMessage is not null) &&
                (turn.Id == projected.Id || (turn.Id is null && turn.StartedAtUnixSeconds == projected.StartedAtUnixSeconds)));
        if (projectionCurrent)
        {
            // An isolated app-server marks an unowned unfinished turn interrupted even while the desktop is writing it.
            if (IsRunning(projected!.Status))
                return recent && !projected.HasCompletionTime ? SessionStatuses.Running : "unknown";
            actual = projected.Status;
        }
        else if (projected is null && recent && turn?.HasCompletionTime != true &&
                 actual is null or "interrupted" && HasUnfinishedRollout(thread.RolloutPath))
        {
            return SessionStatuses.Running;
        }

        return actual switch
        {
            "inProgress" or "in_progress" => recent ? SessionStatuses.Running : "unknown",
            "completed" => SessionStatuses.Completed,
            "failed" => SessionStatuses.Failed,
            "interrupted" or "cancelled" or "canceled" => SessionStatuses.Idle,
            _ when thread.RuntimeStatus is "idle" or "notLoaded" => SessionStatuses.Idle,
            _ => "unknown"
        };
    }

    private static bool IsRunning(string status) => status is "inProgress" or "in_progress";

    private static bool HasUnfinishedRollout(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".jsonl", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long offset = Math.Max(0, file.Length - MaxRolloutTailBytes);
            if (offset > 0) file.Seek(offset - 1, SeekOrigin.Begin);
            int length = (int)Math.Clamp(file.Length - file.Position, 0, MaxRolloutTailBytes + 1);
            var bytes = new byte[length];
            int read = file.ReadAtLeast(bytes, length, false);
            string tail = Encoding.UTF8.GetString(bytes, 0, read);
            // Look only at complete lines. The current writer may append a partial final JSON event.
            int lineStart = offset == 0 ? 0 : tail.IndexOf('\n') + 1;
            bool active = false;
            for (int end = tail.IndexOf('\n', lineStart); end >= 0; end = tail.IndexOf('\n', lineStart))
            {
                ReadOnlySpan<char> line = tail.AsSpan(lineStart, end - lineStart);
                lineStart = end + 1;
                if (!line.Contains("\"event_msg\"", StringComparison.Ordinal) ||
                    (!line.Contains("\"task_started\"", StringComparison.Ordinal) &&
                     !line.Contains("\"task_complete\"", StringComparison.Ordinal) &&
                     !line.Contains("\"turn_aborted\"", StringComparison.Ordinal))) continue;

                using var record = JsonDocument.Parse(line.ToString());
                var root = record.RootElement;
                if (root.GetProperty("type").GetString() != "event_msg") continue;
                active = root.GetProperty("payload").GetProperty("type").GetString() switch
                {
                    "task_started" => true,
                    "task_complete" or "turn_aborted" => false,
                    _ => active
                };
            }
            return active;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }
}
