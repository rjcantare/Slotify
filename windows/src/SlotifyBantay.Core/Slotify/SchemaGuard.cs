using Microsoft.Data.Sqlite;

namespace SlotifyBantay.Core.Slotify;

public enum SchemaStatus { Compatible, Incompatible, NotFound, Unreadable }

public sealed record SchemaCheckResult(SchemaStatus Status, IReadOnlyList<string> Missing, string? Detail = null)
{
    public bool IsCompatible => Status == SchemaStatus.Compatible;

    /// <summary>Taglish line for the owner (settings window, /status). Null when all is well.</summary>
    public string? OwnerMessage => Status switch
    {
        SchemaStatus.Compatible => null,
        SchemaStatus.Incompatible => "Hindi compatible ang Slotify version na ito, i-update ang Bantay.",
        SchemaStatus.NotFound => "Hindi makita ang Slotify database. Naka-install ba ang Slotify server?",
        _ => $"Hindi mabasa ang Slotify database ({Detail}).",
    };
}

/// <summary>
/// Spec §2 compatibility guard. Bantay reads Slotify's tables directly, so before reading
/// anything it confirms every table/column it depends on still exists. Extra columns are
/// fine (Slotify only ever adds); anything missing means "stop reading, don't guess".
/// </summary>
public static class SchemaGuard
{
    // Keep in sync with every column RentalDbReader (and later EventLogPoller) touches.
    internal static readonly IReadOnlyDictionary<string, string[]> Required = new Dictionary<string, string[]>
    {
        ["event_log"] = ["id", "ts", "event_type", "station_id", "amount_pesos", "seconds_credited", "payload"],
        ["stations"] = ["station_id", "device_type", "display_name", "is_online", "is_hidden"],
        ["sessions"] = ["session_id", "station_id", "ended_at", "remaining_sec", "is_locked", "updated_at"],
        ["acceptors"] = ["acceptor_id", "is_online"],
    };

    public static async Task<SchemaCheckResult> CheckAsync(string rentalDbPath, CancellationToken ct = default)
    {
        if (!File.Exists(rentalDbPath))
        {
            return new SchemaCheckResult(SchemaStatus.NotFound, []);
        }

        try
        {
            await using var conn = await RentalDbReader.OpenReadOnlyAsync(rentalDbPath, ct);
            var missing = new List<string>();

            foreach (var (table, columns) in Required)
            {
                var present = await ColumnsAsync(conn, table, ct);
                if (present.Count == 0)
                {
                    missing.Add(table);
                    continue;
                }

                missing.AddRange(columns.Where(c => !present.Contains(c)).Select(c => $"{table}.{c}"));
            }

            return missing.Count == 0
                ? new SchemaCheckResult(SchemaStatus.Compatible, [])
                : new SchemaCheckResult(SchemaStatus.Incompatible, missing);
        }
        catch (SqliteException ex)
        {
            return new SchemaCheckResult(SchemaStatus.Unreadable, [], ex.SqliteErrorCode switch
            {
                26 => "hindi SQLite file",          // SQLITE_NOTADB
                5 or 6 => "busy/locked, susubukan ulit", // SQLITE_BUSY / SQLITE_LOCKED
                _ => $"SQLite error {ex.SqliteErrorCode}",
            });
        }
    }

    private static async Task<HashSet<string>> ColumnsAsync(SqliteConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pragma_table_info($t);";
        cmd.Parameters.AddWithValue("$t", table);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
        return names;
    }
}
