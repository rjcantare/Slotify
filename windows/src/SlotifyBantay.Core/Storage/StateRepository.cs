using System.Globalization;

namespace SlotifyBantay.Core.Storage;

/// <summary>Timestamps in bantay.db: fixed-width UTC so string comparison == time comparison.</summary>
internal static class DbTime
{
    public static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset Parse(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}

/// <summary>bantay_state single row: Telegram offset, heartbeat, (week 3) last event_log id.</summary>
public sealed class StateRepository(BantayDatabase db)
{
    public async Task<long> GetTelegramOffsetAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT telegram_offset FROM bantay_state WHERE id = 1;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public async Task SetTelegramOffsetAsync(long offset, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        // MAX(): never move backwards, even if two writers race.
        cmd.CommandText = "UPDATE bantay_state SET telegram_offset = MAX(telegram_offset, $o) WHERE id = 1;";
        cmd.Parameters.AddWithValue("$o", offset);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Only for switching to a different bot, whose update ids are unrelated.</summary>
    public async Task ResetTelegramOffsetAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE bantay_state SET telegram_offset = 0 WHERE id = 1;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<DateTimeOffset?> GetLastAliveAtAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_alive_at FROM bantay_state WHERE id = 1;";
        return await cmd.ExecuteScalarAsync(ct) is string s ? DbTime.Parse(s) : null;
    }

    public async Task SetLastAliveAtAsync(DateTimeOffset at, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE bantay_state SET last_alive_at = $t WHERE id = 1;";
        cmd.Parameters.AddWithValue("$t", DbTime.Format(at));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
