using System.Text.Json;
using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Storage;

namespace SlotifyBantay.Core.Alerts;

/// <summary>
/// Alerts → outbox. Applies the owner's on/off flags, the 10-minute same-alert dedup (spec §4.2,
/// persisted via bantay_outbox.dedup_key so it survives restarts), and folds several PC drops
/// from one tick into a single message.
/// </summary>
public sealed class AlertDispatcher(
    BantayDatabase db, MessageOutbox outbox, ChatRepository chats, TimeProvider clock, IBantayLog log)
{
    public static readonly TimeSpan DedupWindow = TimeSpan.FromMinutes(10);

    /// <returns>Number of messages queued (each goes to every paired chat).</returns>
    public async Task<int> DispatchAsync(IReadOnlyList<Alert> alerts, CancellationToken ct = default)
    {
        if (alerts.Count == 0) return 0;

        var flags = await LoadFlagsAsync(ct);
        var fresh = new List<Alert>();
        foreach (var alert in alerts)
        {
            if (!flags.GetValueOrDefault(FlagFor(alert.Code), true)) continue;
            if (await SentRecentlyAsync(alert.DedupKey, ct))
            {
                log.Info($"Alert {alert.DedupKey} suppressed (same alert within {DedupWindow.TotalMinutes:0} min).");
                continue;
            }

            fresh.Add(alert);
        }

        if (fresh.Count == 0) return 0;

        var recipients = await chats.ChatIdsAsync(ct);
        if (recipients.Count == 0)
        {
            log.Warn($"{fresh.Count} alert(s) dropped: no paired chat yet.");
            return 0;
        }

        var messages = Compose(fresh);
        foreach (var (text, keys) in messages)
        {
            // "|A2:pc-01|A2:pc-03|": one row can carry several dedup keys (a combined A2 message).
            await outbox.EnqueueAsync(OutboxKind.Alert, text, recipients, "|" + string.Join('|', keys) + "|", ct);
            log.Info($"Alert queued: {string.Join(", ", keys)}");
        }

        return messages.Count;
    }

    private static List<(string Text, List<string> Keys)> Compose(List<Alert> alerts)
    {
        var result = new List<(string, List<string>)>();
        var drops = alerts.Where(a => a.Code == AlertCode.A2).ToList();
        if (drops.Count == 1)
        {
            result.Add((drops[0].Text, [drops[0].DedupKey]));
        }
        else if (drops.Count > 1)
        {
            var list = string.Join(", ", drops.Select(d => $"{d.Subject} ({d.Detail})"));
            result.Add((
                $"⚠️ {drops.Count} PC/tablet ang nag-offline habang may oras pa: {list}. Brownout sa mga PC, sira ang LAN/switch, o na-unplug?",
                drops.Select(d => d.DedupKey).ToList()));
        }

        result.AddRange(alerts.Where(a => a.Code != AlertCode.A2).Select(a => (a.Text, new List<string> { a.DedupKey })));
        return result;
    }

    private static string FlagFor(AlertCode code) => code switch
    {
        AlertCode.A3Recovered => "A3",
        AlertCode.A4bRecovered => "A4b",
        _ => code.ToString(),
    };

    private async Task<bool> SentRecentlyAsync(string key, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM bantay_outbox
            WHERE kind = 'alert' AND created_at > $since AND instr(dedup_key, $k) > 0
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$since", DbTime.Format(clock.GetUtcNow() - DedupWindow));
        cmd.Parameters.AddWithValue("$k", "|" + key + "|");
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private async Task<Dictionary<string, bool>> LoadFlagsAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT alert_flags FROM bantay_config WHERE id = 1;";
        try
        {
            return await cmd.ExecuteScalarAsync(ct) is string json
                ? JsonSerializer.Deserialize<Dictionary<string, bool>>(json) ?? []
                : [];
        }
        catch (JsonException)
        {
            log.Warn("alert_flags is not valid JSON; treating every alert as on.");
            return [];
        }
    }
}
