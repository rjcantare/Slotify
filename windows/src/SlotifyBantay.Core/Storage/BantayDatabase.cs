using Microsoft.Data.Sqlite;

namespace SlotifyBantay.Core.Storage;

public static class BantayPaths
{
    public static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Slotify", "Bantay");

    public static string DefaultDatabasePath => Path.Combine(DataFolder, "bantay.db");

    public static string LogsFolder => Path.Combine(DataFolder, "logs");
}

/// <summary>
/// Bantay's own database. Spec §5 schema plus three week-1 additions:
/// outbox.chat_id / status / next_attempt_at (per-recipient retries and expiry) and
/// state.telegram_offset (don't replay old commands after a restart).
/// This is the only database Bantay ever writes to.
/// </summary>
public sealed class BantayDatabase
{
    public const string DefaultAlertFlags =
        "{\"A2\":true,\"A3\":true,\"A4a\":true,\"A4b\":true,\"A5\":true,\"A6\":true,\"A7\":true}";

    private const string Schema = $$"""
        CREATE TABLE IF NOT EXISTS bantay_config (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          enabled INTEGER NOT NULL DEFAULT 0,
          token_protected BLOB,
          report_time TEXT NOT NULL DEFAULT '23:00',
          open_hours TEXT NOT NULL DEFAULT '{"mode":"always"}',
          quiet_start TEXT, quiet_end TEXT,
          staff_alert_mode TEXT NOT NULL DEFAULT 'batch30',
          no_coin_hours INTEGER NOT NULL DEFAULT 3,
          alert_flags TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS bantay_chats (
          chat_id INTEGER PRIMARY KEY, role TEXT NOT NULL, label TEXT, paired_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS bantay_costs (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          rent_monthly INTEGER, internet_monthly INTEGER, staff_monthly INTEGER, other_monthly INTEGER,
          kwh_rate_centavos INTEGER, pc_watts INTEGER DEFAULT 120, tablet_watts INTEGER DEFAULT 10,
          extra_watts INTEGER DEFAULT 0, extra_hours REAL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS bantay_usage (
          day TEXT NOT NULL, station_id TEXT NOT NULL, active_seconds INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY (day, station_id)
        );
        CREATE TABLE IF NOT EXISTS bantay_outbox (
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          created_at TEXT NOT NULL, kind TEXT NOT NULL, dedup_key TEXT,
          text TEXT NOT NULL, sent_at TEXT, attempts INTEGER NOT NULL DEFAULT 0, last_error TEXT,
          chat_id INTEGER NOT NULL,
          status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','sent','expired')),
          next_attempt_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_bantay_outbox_due ON bantay_outbox (status, next_attempt_at);
        CREATE TABLE IF NOT EXISTS bantay_state (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          last_alive_at TEXT, last_event_log_id INTEGER NOT NULL DEFAULT 0,
          telegram_offset INTEGER NOT NULL DEFAULT 0
        );
        INSERT OR IGNORE INTO bantay_config (id, alert_flags) VALUES (1, '{{DefaultAlertFlags}}');
        INSERT OR IGNORE INTO bantay_costs (id) VALUES (1);
        INSERT OR IGNORE INTO bantay_state (id) VALUES (1);
        """;

    public BantayDatabase(string path) => DatabasePath = path;

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);

        await using var conn = await OpenAsync(ct);
        await using (var wal = conn.CreateCommand())
        {
            // Persistent per-file setting; only needs to be set once, but cheap to repeat.
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            await wal.ExecuteNonQueryAsync(ct);
        }

        await using var tx = conn.BeginTransaction();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = Schema;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 10,
        }.ToString());
        await conn.OpenAsync(ct);
        return conn;
    }
}
