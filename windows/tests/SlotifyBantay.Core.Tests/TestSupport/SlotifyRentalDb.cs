using System.Globalization;
using Microsoft.Data.Sqlite;
using RentalServer.Core.Acceptors;
using RentalServer.Core.EventLog;
using RentalServer.Core.Sessions;
using RentalServer.Core.Stations;

namespace SlotifyBantay.Core.Tests.TestSupport;

/// <summary>
/// A temp rental.db created by Slotify's OWN repositories, so tests run against the
/// schema the real server creates (not a hand-copied one that could drift).
/// Writes here play the role of the Slotify server; Bantay code under test only reads.
/// </summary>
public sealed class SlotifyRentalDb
{
    private SlotifyRentalDb(string path)
    {
        Path = path;
        Stations = new StationRepository(path);
        Sessions = new SessionRepository(path);
        Acceptors = new AcceptorRepository(path);
        EventLog = new EventLogRepository(path);
    }

    public string Path { get; }
    public StationRepository Stations { get; }
    public SessionRepository Sessions { get; }
    public AcceptorRepository Acceptors { get; }
    public EventLogRepository EventLog { get; }

    public static async Task<SlotifyRentalDb> CreateAsync(string path)
    {
        var db = new SlotifyRentalDb(path);
        await db.Stations.InitializeAsync();
        await db.Sessions.InitializeAsync();
        await db.Acceptors.InitializeAsync();
        await db.EventLog.InitializeAsync();
        return db;
    }

    public static string Ts(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public Task AddCoinAsync(string stationId, int pesos, DateTimeOffset at) =>
        EventLog.AppendAsync(new EventLogAppendRequest(Ts(at), EventTypes.CoinCredit, stationId, "coin-01", pesos, pesos * 60, "{}"));

    public async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={Path}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
