using SlotifyBantay.Core.Storage;

namespace SlotifyBantay.Core.Pairing;

public sealed record PairedChat(long ChatId, string Role, string? Label, DateTimeOffset PairedAt);

/// <summary>The allowlist (bantay_chats). Only these chats get replies and alerts.</summary>
public sealed class ChatRepository(BantayDatabase db, TimeProvider clock)
{
    public const int MaxChats = 3;

    public async Task<IReadOnlyList<PairedChat>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT chat_id, role, label, paired_at FROM bantay_chats ORDER BY paired_at, chat_id;";
        var list = new List<PairedChat>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new PairedChat(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), DbTime.Parse(r.GetString(3))));
        }

        return list;
    }

    public async Task<IReadOnlyList<long>> ChatIdsAsync(CancellationToken ct = default) =>
        (await ListAsync(ct)).Select(c => c.ChatId).ToList();

    public async Task<bool> IsPairedAsync(long chatId, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM bantay_chats WHERE chat_id = $id;";
        cmd.Parameters.AddWithValue("$id", chatId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>Adds the chat unless the list is full. Role is decided inside the same transaction.</summary>
    internal async Task<PairedChat?> TryAddAsync(long chatId, bool isGroup, string? label, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = conn.BeginTransaction();

        long count;
        bool hasOwner;
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COUNT(*), COALESCE(SUM(role = 'owner'), 0) FROM bantay_chats;";
            await using var r = await q.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            count = r.GetInt64(0);
            hasOwner = r.GetInt64(1) > 0;
        }

        if (count >= MaxChats) return null;

        var role = isGroup ? "group" : hasOwner ? "co-owner" : "owner";
        var chat = new PairedChat(chatId, role, label, clock.GetUtcNow());
        await using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO bantay_chats (chat_id, role, label, paired_at) VALUES ($id, $role, $label, $at);";
            ins.Parameters.AddWithValue("$id", chatId);
            ins.Parameters.AddWithValue("$role", role);
            ins.Parameters.AddWithValue("$label", (object?)label ?? DBNull.Value);
            ins.Parameters.AddWithValue("$at", DbTime.Format(chat.PairedAt));
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return chat;
    }

    public async Task<bool> RemoveAsync(long chatId, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        // Also drop anything still queued for that chat: it is no longer allowed to receive.
        cmd.CommandText = """
            DELETE FROM bantay_chats WHERE chat_id = $id;
            UPDATE bantay_outbox SET status = 'expired', last_error = 'unpaired' WHERE chat_id = $id AND status = 'pending';
            """;
        cmd.Parameters.AddWithValue("$id", chatId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }
}
