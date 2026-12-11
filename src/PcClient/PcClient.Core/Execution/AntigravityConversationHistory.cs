using System.Globalization;
using System.Text;
using Arc.Protocol;
using Microsoft.Data.Sqlite;

namespace PcClient.Core.Execution;

internal static class AntigravityConversationHistory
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
        // Read user inputs and visible assistant text from their trajectory steps.
        command.CommandText = """
            SELECT idx, step_type, step_payload FROM steps
            WHERE idx < $before AND step_type IN (14, 15) AND step_format = 0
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
            string text = ReadMessageText((byte[])rows.GetValue(2), type);
            if (!string.IsNullOrWhiteSpace(text))
                messages.Add(new ConversationMessage(idText, type == 14 ? "user" : "assistant", text));
        }
        messages.Reverse();
        return new("ready", messages, count > PageSize ? oldest.ToString(CultureInfo.InvariantCulture) : null);
    }

    private static string ReadMessageText(ReadOnlySpan<byte> payload, int type)
    {
        // The desktop search index maps these fields to user_body and agent_body respectively.
        ReadOnlySpan<byte> message = FindBytes(payload, type == 14 ? 19 : 20);
        return Encoding.UTF8.GetString(FindBytes(message, type == 14 ? 2 : 1)).Trim();
    }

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
