using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arc.Protocol;
using Microsoft.Data.Sqlite;

namespace PcClient.Core.Execution;

internal static partial class AntigravityConversationHistory
{
    private const int PageSize = 24;

    public static async Task<ConversationPage> ReadAsync(Guid id, bool desktopStorage, string? cursor,
        CancellationToken cancellationToken)
    {
        string storage = desktopStorage ? DesktopSessionMonitor.AntigravityDesktopStorage : "antigravity-cli";
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini",
            storage, "conversations", id.ToString("D") + ".db");
        if (!File.Exists(path) && !desktopStorage)
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini",
                DesktopSessionMonitor.AntigravityDesktopStorage, "conversations", id.ToString("D") + ".db");
        if (!File.Exists(path)) return new("unavailable", []);

        long before = long.MaxValue;
        if (cursor is not null && (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out before) || before < 0))
            return new("unavailable", []);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ConnectionString);
        await db.OpenAsync(cancellationToken).ConfigureAwait(false);
        using SqliteCommand command = db.CreateCommand();
        // Desktop stores tool results separately from the assistant text that requested them.
        command.CommandText = """
            SELECT idx, step_type, step_payload, status FROM steps
            WHERE idx < $before AND step_type IN (14, 15, 132) AND step_format = 0
              AND length(step_payload) BETWEEN 1 AND 4194304
            ORDER BY idx DESC LIMIT $limit
            """;
        command.Parameters.AddWithValue("$before", before);
        command.Parameters.AddWithValue("$limit", PageSize + 1);
        using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var messages = new List<ConversationMessage>();
        long oldest = 0;
        int count = 0;
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (count++ == PageSize) break;
            oldest = rows.GetInt64(0);
            int type = rows.GetInt32(1);
            string idText = oldest.ToString(CultureInfo.InvariantCulture);
            byte[] payload = (byte[])rows.GetValue(2);
            ConversationMessage? entry = ParseStep(idText, type, payload, rows.GetInt32(3));
            if (entry is not null) messages.Add(entry);
        }
        messages.Reverse();
        return new("ready", messages, count > PageSize ? oldest.ToString(CultureInfo.InvariantCulture) : null);
    }

    internal static ConversationMessage? ParseStep(string id, int type, byte[] payload, int status)
    {
        if (type == 132)
        {
            ContentBlock? block = ReadToolResult(payload, status);
            if (block is null) return null;
            return new ConversationMessage(id, "assistant", block.Command ?? block.Title ?? "工具调用", Blocks: [block]);
        }

        if (type is not (14 or 15)) return null;
        ReadOnlySpan<byte> message = FindBytes(payload, type == 14 ? 19 : 20);
        string text = ReadText(message, type == 14 ? 2 : 1);
        if (string.IsNullOrWhiteSpace(text)) return null;
        return new ConversationMessage(id, type == 14 ? "user" : "assistant", text,
            Blocks: [new ContentBlock("markdown", Text: text)]);
    }

    // Only read named arguments and the rendered tool result. Other metadata includes
    // internal model data and full file contents unrelated to the displayed change.
    private static ContentBlock? ReadToolResult(ReadOnlySpan<byte> payload, int status)
    {
        ReadOnlySpan<byte> call = FindBytes(FindBytes(payload, 5), 4);
        string name = ReadText(call, 2);
        if (name.Length is 0 or > 128 || name.Any(char.IsControl)) return null;
        ReadOnlySpan<byte> result = FindBytes(FindBytes(payload, 140), 2);
        string output = ReadText(result, 1);
        string? state = status switch { 3 => "success", 5 => "error", _ => null };
        ReadOnlySpan<byte> arguments = FindBytes(call, 3);
        if (arguments.IsEmpty) return new ContentBlock("tool_call", Title: name, Status: state);

        try
        {
            using var doc = JsonDocument.Parse(arguments.ToArray());
            JsonElement args = doc.RootElement;
            string? path = StringField(args, "Path");
            if (name == "run_command" && StringField(args, "CommandLine") is { } line)
            {
                Match exit = CommandExit().Match(output);
                int? code = exit.Success && int.TryParse(exit.Groups[1].Value, out int parsed) ? parsed : null;
                return new ContentBlock("command", Title: name, Command: line, ExitCode: code,
                    Status: code is not null and not 0 ? "error" : state, Output: output);
            }

            if (name == "edit_file" && status == 3 && path is not null)
            {
                IEnumerable<JsonElement> edits = args.TryGetProperty("Edits", out var batch) && batch.ValueKind == JsonValueKind.Array
                    ? batch.EnumerateArray() : [args];
                var diff = new StringBuilder();
                int added = 0, deleted = 0;
                foreach (var edit in edits)
                {
                    if (StringField(edit, "Target") is not { } oldText ||
                        StringField(edit, "Replacement") is not { } newText) continue;
                    if (diff.Length > 0) diff.AppendLine("@@");
                    deleted += AppendLines(diff, '-', oldText);
                    added += AppendLines(diff, '+', newText);
                }
                if (diff.Length > 0)
                    return new ContentBlock("file_diff", Title: path, Status: state, Language: "diff",
                        Diff: diff.ToString(), Additions: added, Deletions: deleted);
            }

            // Avoid duplicating the contents of every file inspected by the agent.
            return new ContentBlock("tool_call", Title: name, Status: state, Command: path,
                Output: name is "write_file" or "edit_file" or "manage_task" ? output : null);
        }
        catch (JsonException)
        {
            return new ContentBlock("tool_call", Title: name, Status: state);
        }
    }

    private static int AppendLines(StringBuilder diff, char prefix, string text)
    {
        using var reader = new StringReader(text);
        int count = 0;
        while (reader.ReadLine() is { } line)
        {
            diff.Append(prefix).AppendLine(line);
            count++;
        }
        return count;
    }

    private static string? StringField(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^\s*Command exited with code (-?\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CommandExit();

    private static string ReadText(ReadOnlySpan<byte> message, int field) =>
        Encoding.UTF8.GetString(FindBytes(message, field)).TrimEnd('\r', '\n');

    private static ReadOnlySpan<byte> FindBytes(ReadOnlySpan<byte> bytes, int field)
    {
        while (ReadVarint(ref bytes, out ulong key) && key != 0)
        {
            int wireType = (int)(key & 7);
            if (wireType == 0)
            {
                if (!ReadVarint(ref bytes, out _)) break;
                continue;
            }
            ulong length;
            switch (wireType)
            {
                case 1: length = 8; break;
                case 2 when ReadVarint(ref bytes, out length): break;
                case 5: length = 4; break;
                default: return [];
            }
            if (length > (ulong)bytes.Length) break;
            if (wireType == 2 && key >> 3 == (ulong)field) return bytes[..(int)length];
            bytes = bytes[(int)length..];
        }
        return [];
    }

    private static bool ReadVarint(ref ReadOnlySpan<byte> bytes, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64 && !bytes.IsEmpty; shift += 7)
        {
            byte next = bytes[0];
            bytes = bytes[1..];
            value |= (ulong)(next & 127) << shift;
            if (next < 128) return true;
        }
        return false;
    }
}
