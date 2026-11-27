using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay.Core.Outbox;

public enum TelegramHealth { Unknown, Online, NoInternet, BadToken, NoToken }

public sealed record SendSummary(int Sent, int Failed, int Expired, TelegramHealth Health);

/// <summary>Delivers due outbox rows with retry/backoff, a "late" tag and expiry.</summary>
public sealed class OutboxSender(
    MessageOutbox outbox, Func<ITelegramClient?> client, TimeProvider clock, IBantayLog log,
    Pairing.ChatRepository? chats = null)
{
    /// <summary>Wait after the Nth failure (1-based); the last value repeats.</summary>
    public static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5),
    ];

    public static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(2);

    /// <summary>A /status answer from long ago is useless; an alert is still worth knowing a day later.</summary>
    public static TimeSpan TimeToLive(OutboxKind kind) => kind switch
    {
        OutboxKind.Reply or OutboxKind.Test => TimeSpan.FromMinutes(10),
        _ => TimeSpan.FromHours(24),
    };

    public async Task<SendSummary> SendDueAsync(CancellationToken ct = default)
    {
        int sent = 0, failed = 0, expired = 0;
        var health = TelegramHealth.Unknown;
        var telegram = client();

        foreach (var row in await outbox.GetDueAsync(50, ct))
        {
            var now = clock.GetUtcNow();
            var age = now - row.CreatedAt;
            if (age > TimeToLive(row.Kind))
            {
                await outbox.MarkExpiredAsync(row.Id, $"expired after {age.TotalMinutes:0} min", ct);
                log.Warn($"Outbox #{row.Id} ({row.Kind}) to chat {row.ChatId} expired unsent after {age.TotalMinutes:0} min.");
                expired++;
                continue;
            }

            if (telegram is null)
            {
                health = TelegramHealth.NoToken;
                break; // rows wait; nothing counts as an attempt
            }

            var text = age > LateAfter
                ? $"{row.Text}\n(late: nangyari {Text.LocalTime(row.CreatedAt, clock.LocalTimeZone)})"
                : row.Text;

            try
            {
                await telegram.SendMessageAsync(row.ChatId, text, ct);
                await outbox.MarkSentAsync(row.Id, ct);
                sent++;
                health = TelegramHealth.Online;
            }
            catch (TelegramApiException ex) when (ex.MigrateToChatId is { } newId && chats is not null)
            {
                // Group became a supergroup: follow it (pairing + queued rows) and send on the next pass.
                var moved = await chats.MigrateAsync(row.ChatId, newId, ct);
                log.Info($"Chat {row.ChatId} became supergroup {newId}; pairing {(moved ? "moved" : "was not found")}.");
                if (!moved) await outbox.MarkExpiredAsync(row.Id, "group migrated, not paired", ct);
            }
            catch (TelegramApiException ex) when (ex.IsPermanentForChat)
            {
                await outbox.MarkExpiredAsync(row.Id, ex.Message, ct);
                log.Warn($"Chat {row.ChatId} can't receive messages (blocked or removed the bot?): {ex.Description}");
                expired++;
            }
            catch (TelegramApiException ex)
            {
                var wait = Max(NextBackoff(row.Attempts), ex.RetryAfter ?? TimeSpan.Zero);
                await outbox.MarkFailedAsync(row.Id, ex.Message, now.Add(wait), ct);
                failed++;
                if (ex.IsUnauthorized)
                {
                    health = TelegramHealth.BadToken;
                    log.Error("Telegram rejected the bot token (401). Paste a new token in settings.");
                    break;
                }

                log.Warn($"Outbox #{row.Id} send failed, retry in {wait.TotalSeconds:0}s: {ex.Message}");
                if (ex.ErrorCode == 429) break; // rate limited: back off the whole batch
            }
            catch (TelegramNetworkException ex)
            {
                var wait = NextBackoff(row.Attempts);
                await outbox.MarkFailedAsync(row.Id, ex.Message, now.Add(wait), ct);
                failed++;
                health = TelegramHealth.NoInternet;
                log.Warn($"Outbox #{row.Id} send failed (network), retry in {wait.TotalSeconds:0}s: {ex.Message}");
                break; // same dead connection for every row; don't hammer it
            }
        }

        return new SendSummary(sent, failed, expired, health);
    }

    private static TimeSpan NextBackoff(int previousAttempts) => Backoff[Math.Min(previousAttempts, Backoff.Length - 1)];

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
