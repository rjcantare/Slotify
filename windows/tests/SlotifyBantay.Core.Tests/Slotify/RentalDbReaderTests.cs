using Microsoft.Data.Sqlite;
using RentalServer.Core.Sessions;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Slotify;

public sealed class RentalDbReaderTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Read_only_connection_cannot_write()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));

        await using var conn = await RentalDbReader.OpenReadOnlyAsync(rental.Path);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM event_log;";

        var ex = await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(8, ex.SqliteErrorCode); // SQLITE_READONLY
    }

    [Fact]
    public async Task Reads_rows_committed_by_the_server_while_server_keeps_a_connection_open()
    {
        var clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));

        // Simulate the running server: an open read-write WAL connection the whole time.
        await using var server = new SqliteConnection($"Data Source={rental.Path}");
        await server.OpenAsync();
        await using (var hold = server.CreateCommand())
        {
            hold.CommandText = "PRAGMA journal_mode=WAL; SELECT count(*) FROM event_log;";
            await hold.ExecuteScalarAsync();
        }

        var reader = new RentalDbReader(rental.Path, clock);
        Assert.Equal(0, (await reader.ReadSnapshotAsync()).CoinsTodayPesos);

        await rental.AddCoinAsync("pc-01", 5, clock.GetUtcNow());

        Assert.Equal(5, (await reader.ReadSnapshotAsync()).CoinsTodayPesos);
    }

    [Fact]
    public async Task Coins_today_counts_from_shop_local_midnight_and_only_coin_credits()
    {
        // 00:30 PH time on the 22nd == 16:30 UTC on the 21st.
        var clock = FakeTimeProvider.AtLocal(2026, 11, 22, 0, 30);
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        var localMidnight = new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.FromHours(8));

        await rental.AddCoinAsync("pc-01", 20, localMidnight.AddSeconds(-1)); // yesterday, PH time
        await rental.AddCoinAsync("pc-01", 5, localMidnight);                 // exactly midnight counts
        await rental.AddCoinAsync("pc-02", 10, localMidnight.AddMinutes(10));
        await rental.EventLog.AppendAsync(new RentalServer.Core.EventLog.EventLogAppendRequest(
            SlotifyRentalDb.Ts(localMidnight.AddMinutes(5)), "admin_credit", "pc-03", null, null, 1800, "{}"));

        var snapshot = await new RentalDbReader(rental.Path, clock).ReadSnapshotAsync();

        Assert.Equal(15, snapshot.CoinsTodayPesos);
    }

    [Fact]
    public async Task Station_rows_show_live_remaining_time_and_skip_hidden_stations()
    {
        var clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
        var now = clock.GetUtcNow();
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));

        await rental.Stations.UpsertOnlineAsync("pc-01", "pc", "1.3.0", SlotifyRentalDb.Ts(now));
        await rental.Stations.UpsertOnlineAsync("pc-02", "pc", "1.3.0", SlotifyRentalDb.Ts(now));
        await rental.Stations.UpsertOnlineAsync("pc-08", "pc", "1.3.0", SlotifyRentalDb.Ts(now));
        await rental.Stations.UpsertOnlineAsync("tab-01", "tab", "1.3.0", SlotifyRentalDb.Ts(now));
        await rental.Stations.UpsertOnlineAsync("pc-99", "pc", "1.3.0", SlotifyRentalDb.Ts(now));
        await rental.Stations.MarkOfflineAsync("pc-08", SlotifyRentalDb.Ts(now));
        await rental.Stations.MarkOfflineAsync("pc-99", SlotifyRentalDb.Ts(now));
        await rental.Stations.HideOfflineAsync("pc-99");
        await rental.ExecAsync("UPDATE stations SET display_name = 'TAB-1' WHERE station_id = 'tab-01';");

        // pc-01: 15 min left as of 2.5 minutes ago, running → 12:30 now.
        await rental.Sessions.UpsertAsync(new SessionRecord("s1", "pc-01", SlotifyRentalDb.Ts(now.AddHours(-1)), null,
            900, IsLocked: false, 0, SlotifyRentalDb.Ts(now.AddSeconds(-150))));
        // pc-02: locked with leftover time → paused, not counting down.
        await rental.Sessions.UpsertAsync(new SessionRecord("s2", "pc-02", SlotifyRentalDb.Ts(now.AddHours(-2)), null,
            300, IsLocked: true, 0, SlotifyRentalDb.Ts(now.AddMinutes(-30))));
        // tab-01: ran out while nobody was saving → clamps to 0, not negative.
        await rental.Sessions.UpsertAsync(new SessionRecord("s3", "tab-01", SlotifyRentalDb.Ts(now.AddHours(-1)), null,
            60, IsLocked: false, 0, SlotifyRentalDb.Ts(now.AddMinutes(-5))));

        var snapshot = await new RentalDbReader(rental.Path, clock).ReadSnapshotAsync();

        Assert.Equal(new[] { "pc-01", "pc-02", "pc-08", "tab-01" }, snapshot.Stations.Select(s => s.StationId));

        var pc01 = snapshot.Stations[0];
        Assert.True(pc01.IsOnline);
        Assert.True(pc01.IsRunning);
        Assert.Equal(750, pc01.RemainingSec);

        var pc02 = snapshot.Stations[1];
        Assert.False(pc02.IsRunning);
        Assert.Equal(300, pc02.RemainingSec);

        Assert.False(snapshot.Stations[2].IsOnline);

        var tab = snapshot.Stations[3];
        Assert.Equal("tab", tab.DeviceType);
        Assert.Equal("TAB-1", tab.DisplayName);
        Assert.Equal(0, tab.RemainingSec);
        Assert.False(tab.IsRunning);
    }

    [Fact]
    public async Task Coin_box_online_is_null_when_no_acceptor_ever_seen()
    {
        var clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        var reader = new RentalDbReader(rental.Path, clock);

        Assert.Null((await reader.ReadSnapshotAsync()).CoinBoxOnline);

        await rental.Acceptors.UpsertOnlineAsync("coin-01", "1.0", -60, SlotifyRentalDb.Ts(clock.GetUtcNow()));
        Assert.True((await reader.ReadSnapshotAsync()).CoinBoxOnline);

        await rental.Acceptors.MarkOfflineAsync("coin-01", SlotifyRentalDb.Ts(clock.GetUtcNow()));
        Assert.False((await reader.ReadSnapshotAsync()).CoinBoxOnline);
    }

    [Fact]
    public async Task Works_when_server_is_stopped_and_wal_side_files_are_gone()
    {
        var clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.AddCoinAsync("pc-01", 10, clock.GetUtcNow());

        SqliteConnection.ClearAllPools(); // server closes → SQLite checkpoints and removes -wal/-shm
        Assert.False(File.Exists(rental.Path + "-wal"));

        var snapshot = await new RentalDbReader(rental.Path, clock).ReadSnapshotAsync();

        Assert.Equal(10, snapshot.CoinsTodayPesos);
        Assert.Equal(SchemaStatus.Compatible, (await SchemaGuard.CheckAsync(rental.Path)).Status);
    }

    [Fact]
    public async Task Reading_does_not_modify_rental_db()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.AddCoinAsync("pc-01", 5, DateTimeOffset.UtcNow);
        // Close the "server" connections first so their WAL checkpoint lands before we measure
        // (other tests clearing the global pool would otherwise checkpoint mid-test).
        SqliteConnection.ClearAllPools();
        var before = Hash(rental.Path);

        await new RentalDbReader(rental.Path, TimeProvider.System).ReadSnapshotAsync();
        await SchemaGuard.CheckAsync(rental.Path);

        Assert.Equal(before, Hash(rental.Path));
        Assert.False(File.Exists(rental.Path + "-wal") && new FileInfo(rental.Path + "-wal").Length > 0);
    }

    private static string Hash(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void Live_remaining_handles_bad_timestamp_and_future_anchor()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 0, 0, TimeSpan.Zero);

        Assert.Equal(300, RentalDbReader.LiveRemaining(300, "not-a-date", now));
        Assert.Equal(300, RentalDbReader.LiveRemaining(300, "2026-11-22T07:00:05.000Z", now)); // clock skew
        Assert.Equal(240, RentalDbReader.LiveRemaining(300, "2026-11-22T06:59:00.000Z", now));
    }
}
