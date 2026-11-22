using Microsoft.Data.Sqlite;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Storage;

public sealed class BantayDatabaseTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Initialize_creates_missing_folder_and_all_tables()
    {
        var path = Path.Combine(_dir.Path, "nested", "Bantay", "bantay.db");
        var db = new BantayDatabase(path);

        await db.InitializeAsync();

        Assert.True(File.Exists(path));
        var tables = await ScalarListAsync(db, "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'bantay_%' ORDER BY name");
        Assert.Equal(
            new[] { "bantay_chats", "bantay_config", "bantay_costs", "bantay_outbox", "bantay_state", "bantay_usage" },
            tables);
    }

    [Fact]
    public async Task Outbox_and_state_have_the_week1_additions()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();

        var outboxCols = await ScalarListAsync(db, "SELECT name FROM pragma_table_info('bantay_outbox')");
        Assert.Contains("chat_id", outboxCols);
        Assert.Contains("status", outboxCols);
        Assert.Contains("next_attempt_at", outboxCols);

        var stateCols = await ScalarListAsync(db, "SELECT name FROM pragma_table_info('bantay_state')");
        Assert.Contains("telegram_offset", stateCols);
        Assert.Contains("last_alive_at", stateCols);
        Assert.Contains("last_event_log_id", stateCols);
    }

    [Fact]
    public async Task Seeds_single_rows_with_spec_defaults()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();

        await using var conn = await db.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.enabled, c.report_time, c.open_hours, c.staff_alert_mode, c.no_coin_hours, c.alert_flags,
                   k.pc_watts, k.tablet_watts, s.last_event_log_id, s.telegram_offset
            FROM bantay_config c, bantay_costs k, bantay_state s
            """;
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal(0, r.GetInt32(0));
        Assert.Equal("23:00", r.GetString(1));
        Assert.Equal("{\"mode\":\"always\"}", r.GetString(2));
        Assert.Equal("batch30", r.GetString(3));
        Assert.Equal(3, r.GetInt32(4));
        foreach (var flag in new[] { "A2", "A3", "A4a", "A4b", "A5", "A6", "A7" })
        {
            Assert.Contains($"\"{flag}\":true", r.GetString(5));
        }
        Assert.Equal(120, r.GetInt32(6));
        Assert.Equal(10, r.GetInt32(7));
        Assert.Equal(0, r.GetInt64(8));
        Assert.Equal(0, r.GetInt64(9));
        Assert.False(await r.ReadAsync());
    }

    [Fact]
    public async Task Reinitialize_is_idempotent_and_keeps_owner_settings()
    {
        var path = _dir.File("bantay.db");
        var db = new BantayDatabase(path);
        await db.InitializeAsync();
        await ExecAsync(db, "UPDATE bantay_config SET report_time = '22:00'");

        await new BantayDatabase(path).InitializeAsync();

        var values = await ScalarListAsync(db, "SELECT report_time FROM bantay_config");
        Assert.Equal(new[] { "22:00" }, values);
    }

    [Fact]
    public async Task Uses_wal_journal_mode()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();

        var mode = await ScalarListAsync(db, "PRAGMA journal_mode");
        Assert.Equal(new[] { "wal" }, mode);
    }

    [Fact]
    public void Default_path_is_under_programdata_slotify_bantay()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Slotify", "Bantay", "bantay.db");

        Assert.Equal(expected, BantayPaths.DefaultDatabasePath);
    }

    private static async Task ExecAsync(BantayDatabase db, string sql)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> ScalarListAsync(BantayDatabase db, string sql)
    {
        await using var conn = await db.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(Convert.ToString(r.GetValue(0))!);
        return list;
    }
}
