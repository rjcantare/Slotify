using SlotifyBantay.Core.Storage;

namespace SlotifyBantay.Core.Outbox;

public enum OutboxKind { Reply, Test, Alert, Report }

public sealed record OutboxRow(
    long Id, DateTimeOffset CreatedAt, OutboxKind Kind, long ChatId, string Text,
    int Attempts, DateTimeOffset NextAttemptAt, string? LastError);

/// <summary>
/// Spec §3 outbox: every message is saved to bantay.db first, then delivered by
/// <see cref="OutboxSender"/>. Survives no-internet and power cuts. One row per recipient
/// chat, so a failure for one chat never causes a duplicate for another.
/// </summary>
public sealed class MessageOutbox(BantayDatabase db, TimeProvider clock)
{
    public event EventHandler? Enqueued;

    public TimeProvider Clock => clock;

    public async Task<int> EnqueueAsync(
        OutboxKind kind, string text, IEnumerable<long> chatIds, string? dedupKey = null, CancellationToken ct = default)
    {
        var ids = chatIds.Distinct().ToList();
        if (ids.Count == 0) return 0;

        var now = DbTime.Format(clock.GetUtcNow());
        await using var conn = await db.OpenAsync(ct);
        await using var tx = conn.BeginTransaction();
        foreach (var chatId in ids)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO bantay_outbox (created_at, kind, dedup_key, text, chat_id, status, next_attempt_at)
                VALUES ($now, $kind, $dedup, $text, $chat, 'pending', $now);
                """;
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$kind", KindToDb(kind));
            cmd.Parameters.AddWithValue("$dedup", (object?)dedupKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$text", text);
            cmd.Parameters.AddWithValue("$chat", chatId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        Enqueued?.Invoke(this, EventArgs.Empty);
        return ids.Count;
    }

    public Task<IReadOnlyList<OutboxRow>> GetDueAsync(int max, CancellationToken ct = default) =>
        QueryAsync("status = 'pending' AND next_attempt_at <= $now", max, ct);

    public Task<IReadOnlyList<OutboxRow>> GetPendingAsync(CancellationToken ct = default) =>
        QueryAsync("status = 'pending'", int.MaxValue, ct);

    public async Task<int> PendingCountAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM bantay_outbox WHERE status = 'pending';";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public Task MarkSentAsync(long id, CancellationToken ct = default) =>
        ExecAsync("UPDATE bantay_outbox SET status = 'sent', sent_at = $now, attempts = attempts + 1 WHERE id = $id;", id, null, null, ct);

    public Task MarkFailedAsync(long id, string error, DateTimeOffset nextAttemptAt, CancellationToken ct = default) =>
        ExecAsync("UPDATE bantay_outbox SET attempts = attempts + 1, last_error = $err, next_attempt_at = $next WHERE id = $id;",
            id, error, nextAttemptAt, ct);

    public Task MarkExpiredAsync(long id, string reason, CancellationToken ct = default) =>
        ExecAsync("UPDATE bantay_outbox SET status = 'expired', last_error = $err WHERE id = $id;", id, reason, null, ct);

    private async Task ExecAsync(string sql, long id, string? error, DateTimeOffset? next, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$now", DbTime.Format(clock.GetUtcNow()));
        cmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$next", next is null ? DBNull.Value : DbTime.Format(next.Value));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<IReadOnlyList<OutboxRow>> QueryAsync(string where, int max, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT id, created_at, kind, chat_id, text, attempts, next_attempt_at, last_error
            FROM bantay_outbox WHERE {where} ORDER BY id LIMIT $max;
            """;
        cmd.Parameters.AddWithValue("$now", DbTime.Format(clock.GetUtcNow()));
        cmd.Parameters.AddWithValue("$max", max);
        var rows = new List<OutboxRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            rows.Add(new OutboxRow(
                r.GetInt64(0), DbTime.Parse(r.GetString(1)), KindFromDb(r.GetString(2)), r.GetInt64(3), r.GetString(4),
                r.GetInt32(5), DbTime.Parse(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7)));
        }

        return rows;
    }

    private static string KindToDb(OutboxKind kind) => kind.ToString().ToLowerInvariant();

    private static OutboxKind KindFromDb(string value) =>
        Enum.TryParse<OutboxKind>(value, ignoreCase: true, out var k) ? k : OutboxKind.Alert;
}
