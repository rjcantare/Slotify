using System.Globalization;
using Microsoft.Data.Sqlite;
using RentalServer.Core.EventLog;
using RentalServer.Core.Persistence;

namespace SlotifyBantay.Core.Slotify;

/// <param name="IsRunning">Unlocked with time left, i.e. a customer is using it right now.</param>
/// <param name="RemainingSec">Live remaining time (counts down while running; frozen while locked).</param>
public sealed record StationView(
    string StationId, string DeviceType, string? DisplayName, bool IsOnline, bool IsRunning, int RemainingSec);

/// <param name="CoinBoxOnline">Null when Slotify has never seen a coin box.</param>
public sealed record ShopDbSnapshot(IReadOnlyList<StationView> Stations, bool? CoinBoxOnline, int CoinsTodayPesos);

/// <summary>
/// Read-only view of Slotify's rental.db. Every connection is opened with Mode=ReadOnly
/// and no pooling, so Bantay can never write and never holds a file handle between reads
/// (Slotify's backup/restore must be able to replace the file).
/// Callers must run <see cref="SchemaGuard"/> first and stop if it isn't Compatible.
/// </summary>
public sealed class RentalDbReader
{
    private readonly string _path;
    private readonly TimeProvider _clock;

    public RentalDbReader(string rentalDbPath, TimeProvider clock)
    {
        _path = rentalDbPath;
        _clock = clock;
    }

    /// <summary>Where Slotify keeps rental.db (dev tree or %ProgramData%\RentalSystem).</summary>
    public static string DefaultPath => RentalDatabase.GetDefaultDatabasePath();

    public static async Task<SqliteConnection> OpenReadOnlyAsync(string path, CancellationToken ct = default)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        await conn.OpenAsync(ct);
        return conn;
    }

    public async Task<ShopDbSnapshot> ReadSnapshotAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        await using var conn = await OpenReadOnlyAsync(_path, ct);

        // One read transaction = one consistent snapshot of all three queries.
        await using var tx = conn.BeginTransaction(deferred: true);
        var stations = await ReadStationsAsync(conn, tx, now, ct);
        var coinBox = await ReadCoinBoxAsync(conn, tx, ct);
        var coins = await ReadCoinsTodayAsync(conn, tx, now, ct);
        return new ShopDbSnapshot(stations, coinBox, coins);
    }

    private static async Task<List<StationView>> ReadStationsAsync(
        SqliteConnection conn, SqliteTransaction tx, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT s.station_id, s.device_type, s.display_name, s.is_online,
                   se.remaining_sec, se.is_locked, se.updated_at
            FROM stations s
            LEFT JOIN sessions se ON se.session_id = (
                SELECT x.session_id FROM sessions x
                WHERE x.station_id = s.station_id AND x.ended_at IS NULL
                ORDER BY x.updated_at DESC LIMIT 1)
            WHERE s.is_hidden = 0
            ORDER BY s.station_id;
            """;

        var list = new List<StationView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var remaining = 0;
            var running = false;
            if (!r.IsDBNull(4))
            {
                var savedRemaining = r.GetInt32(4);
                var locked = r.GetInt32(5) == 1;
                remaining = locked ? savedRemaining : LiveRemaining(savedRemaining, r.GetString(6), now);
                running = !locked && remaining > 0;
            }

            list.Add(new StationView(
                r.GetString(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.GetInt32(3) == 1,
                running,
                remaining));
        }

        return list;
    }

    /// <summary>
    /// Slotify saves remaining_sec only when it changes (credit, lock, transfer), stamped with
    /// updated_at. While unlocked the real value is that minus the time since.
    /// </summary>
    internal static int LiveRemaining(int savedRemaining, string updatedAt, DateTimeOffset now)
    {
        if (!DateTimeOffset.TryParse(updatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var anchor))
        {
            return savedRemaining;
        }

        var elapsed = (long)Math.Floor((now - anchor).TotalSeconds);
        if (elapsed <= 0) return savedRemaining;
        return (int)Math.Max(0, savedRemaining - elapsed);
    }

    private static async Task<bool?> ReadCoinBoxAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*), COALESCE(MAX(is_online), 0) FROM acceptors;";
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return r.GetInt64(0) == 0 ? null : r.GetInt64(1) == 1;
    }

    private async Task<int> ReadCoinsTodayAsync(
        SqliteConnection conn, SqliteTransaction tx, DateTimeOffset now, CancellationToken ct)
    {
        var (startUtc, endUtc) = LocalDayBoundsUtc(now, _clock.LocalTimeZone);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // Slotify writes ts as yyyy-MM-ddTHH:mm:ss.fffZ (UTC), so a string range compare is exact.
        cmd.CommandText = """
            SELECT COALESCE(SUM(amount_pesos), 0) FROM event_log
            WHERE event_type = $type AND ts >= $start AND ts < $end;
            """;
        cmd.Parameters.AddWithValue("$type", EventTypes.CoinCredit);
        cmd.Parameters.AddWithValue("$start", SlotifyTs(startUtc));
        cmd.Parameters.AddWithValue("$end", SlotifyTs(endUtc));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    internal static (DateTimeOffset StartUtc, DateTimeOffset EndUtc) LocalDayBoundsUtc(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var midnight = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Unspecified);
        var start = new DateTimeOffset(midnight, zone.GetUtcOffset(midnight));
        var nextMidnight = midnight.AddDays(1);
        var end = new DateTimeOffset(nextMidnight, zone.GetUtcOffset(nextMidnight));
        return (start.ToUniversalTime(), end.ToUniversalTime());
    }

    internal static string SlotifyTs(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
