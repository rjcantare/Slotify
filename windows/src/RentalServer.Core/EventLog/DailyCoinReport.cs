using System.Globalization;
using System.Text.Json;

namespace RentalServer.Core.EventLog;

public enum CoinEntryKind
{
    StarterCoin,
    AddTimeCoin,
    Coin,
    AdminAdd,
    AdminRemove
}

/// <summary>One line of the day's coin history.</summary>
/// <param name="Pesos">Pesos this line stands for; null for admin lines.</param>
/// <param name="Seconds">Time added (or removed, for AdminRemove) shown for this line.</param>
/// <param name="BelowMinimum">A starter coin whose claim never reached the starter amount.</param>
public sealed record CoinEntry(
    long Id,
    DateTimeOffset AtLocal,
    string StationId,
    CoinEntryKind Kind,
    int? Pesos,
    int? Seconds,
    bool BelowMinimum);

/// <summary>Everything the operator's daily coin view shows, newest first.</summary>
public sealed record DailyCoinReport(
    DateOnly Date,
    IReadOnlyList<CoinEntry> Entries,
    int TotalPesos,
    int TotalAddedSeconds,
    int TotalRemovedSeconds)
{
    public int NetSeconds => TotalAddedSeconds - TotalRemovedSeconds;

    /// <summary>Pesos per local hour (index 0..23).</summary>
    public int[] PesosByHour()
    {
        var hours = new int[24];
        foreach (var e in Entries)
        {
            if (e.Pesos is > 0) hours[e.AtLocal.Hour] += e.Pesos.Value;
        }
        return hours;
    }

    /// <summary>Pesos and coin seconds per station, biggest first. Admin lines are left out.</summary>
    public IReadOnlyList<(string StationId, int Pesos, int Seconds)> ByStation() =>
        Entries
            .Where(e => e.Kind is CoinEntryKind.StarterCoin or CoinEntryKind.AddTimeCoin or CoinEntryKind.Coin)
            .GroupBy(e => e.StationId, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Sum(e => e.Pesos ?? 0), g.Sum(e => e.Seconds ?? 0)))
            .OrderByDescending(x => x.Item2)
            .ToList();
}

/// <summary>
/// Builds the daily coin report from event_log rows. Moved unchanged out of
/// the WPF Coin History window (S33) so the web panel shows the same numbers:
/// starter-claim time is split across its coins, payload peso amounts win
/// over smaller denormalized columns, and Remove Time counts against the
/// net time added.
/// </summary>
public static class DailyCoinReportBuilder
{
    /// <summary>Loads one local calendar day from the event log.</summary>
    public static async Task<DailyCoinReport> LoadAsync(
        EventLogRepository repository,
        DateOnly localDate,
        TimeZoneInfo timeZone,
        CancellationToken cancellationToken = default)
    {
        var day = localDate.ToDateTime(TimeOnly.MinValue);
        var startLocal = new DateTimeOffset(day, timeZone.GetUtcOffset(day));
        var fromTs = FormatUtc(startLocal);
        var toTs = FormatUtc(startLocal.AddDays(1));

        // One query per event type: EventLogQuery filters by a single type.
        Task<IReadOnlyList<EventLogRecord>> Query(string type) =>
            repository.QueryAsync(new EventLogQuery(fromTs, toTs, type, null), cancellationToken);

        var coinRows = await Query(EventTypes.CoinCredit);
        var claimEndedRows = await Query(EventTypes.ClaimEnded);
        var adminAddRows = await Query(EventTypes.AdminCredit);
        var adminRemoveRows = await Query(EventTypes.AdminRemoveTime);

        return Build(localDate, timeZone, coinRows, claimEndedRows, adminAddRows, adminRemoveRows);
    }

    public static DailyCoinReport Build(
        DateOnly localDate,
        TimeZoneInfo timeZone,
        IReadOnlyList<EventLogRecord> coinRows,
        IReadOnlyList<EventLogRecord> claimEndedRows,
        IReadOnlyList<EventLogRecord> adminAddRows,
        IReadOnlyList<EventLogRecord> adminRemoveRows)
    {
        var starterSeconds = BuildStarterDisplaySecondsLookup(coinRows, claimEndedRows);

        var combined = coinRows
            .Concat(adminAddRows)
            .Concat(adminRemoveRows)
            .OrderByDescending(r => r.Id) // latest first
            .ToList();

        var entries = combined.Select(r => ToEntry(r, starterSeconds, timeZone)).ToList();

        var totalPesos = combined
            .Select(CoinAmounts.EffectiveAmountPesos)
            .Where(p => p.HasValue)
            .Sum(p => p!.Value);
        var totalAdded = combined
            .Where(r => r.EventType != EventTypes.AdminRemoveTime)
            .Select(r => DisplaySeconds(r, starterSeconds))
            .Where(s => s.HasValue)
            .Sum(s => s!.Value);
        var totalRemoved = combined
            .Where(r => r.SecondsCredited.HasValue && r.EventType == EventTypes.AdminRemoveTime)
            .Sum(r => r.SecondsCredited!.Value);

        return new DailyCoinReport(localDate, entries, totalPesos, totalAdded, totalRemoved);
    }

    private static CoinEntry ToEntry(EventLogRecord r, IReadOnlyDictionary<long, int> starterSeconds, TimeZoneInfo timeZone)
    {
        var utc = DateTimeOffset.Parse(
            r.Ts,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var local = TimeZoneInfo.ConvertTime(utc, timeZone);

        var rateMode = GetPayloadString(r, "rateMode");
        var kind = r.EventType switch
        {
            EventTypes.CoinCredit when rateMode == "insert_coin" => CoinEntryKind.StarterCoin,
            EventTypes.CoinCredit when rateMode == "add_time" => CoinEntryKind.AddTimeCoin,
            EventTypes.CoinCredit => CoinEntryKind.Coin,
            EventTypes.AdminRemoveTime => CoinEntryKind.AdminRemove,
            _ => CoinEntryKind.AdminAdd
        };

        var seconds = DisplaySeconds(r, starterSeconds);
        var belowMinimum = kind == CoinEntryKind.StarterCoin && seconds is null or <= 0;
        var pesos = CoinAmounts.EffectiveAmountPesos(r);

        return new CoinEntry(
            r.Id,
            local,
            r.StationId ?? "(unknown)",
            kind,
            pesos is > 0 ? pesos : null,
            seconds is > 0 ? seconds : null,
            belowMinimum);
    }

    private static IReadOnlyDictionary<long, int> BuildStarterDisplaySecondsLookup(
        IReadOnlyList<EventLogRecord> coinRows,
        IReadOnlyList<EventLogRecord> claimEndedRows)
    {
        var result = new Dictionary<long, int>();
        var starterSummaries = claimEndedRows
            .Where(IsStarterClaimSummary)
            .Select(r => new
            {
                ClaimId = GetPayloadString(r, "claimId"),
                TotalPesos = EffectiveClaimTotalPesos(r),
                TotalSeconds = r.SecondsCredited ?? 0
            })
            .Where(x => x.ClaimId is not null && x.TotalPesos is > 0 && x.TotalSeconds > 0)
            .GroupBy(x => x.ClaimId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        var groupedCoins = coinRows
            .Where(r => GetPayloadString(r, "rateMode") == "insert_coin")
            .Select(r => new { Row = r, ClaimId = GetPayloadString(r, "claimId"), Amount = CoinAmounts.EffectiveAmountPesos(r) })
            .Where(x => x.ClaimId is not null && x.Amount is > 0)
            .GroupBy(x => x.ClaimId!, StringComparer.Ordinal);

        foreach (var group in groupedCoins)
        {
            if (!starterSummaries.TryGetValue(group.Key, out var summary))
            {
                continue;
            }

            var coins = group.OrderBy(x => x.Row.Id).ToList();
            var visibleTotalPesos = coins.Sum(x => x.Amount!.Value);
            var splitByPesos = visibleTotalPesos == summary.TotalPesos
                ? summary.TotalPesos.Value
                : visibleTotalPesos;
            if (splitByPesos <= 0)
            {
                continue;
            }

            var remainingSeconds = summary.TotalSeconds;
            for (var i = 0; i < coins.Count; i++)
            {
                var amount = coins[i].Amount!.Value;
                var seconds = i == coins.Count - 1
                    ? remainingSeconds
                    : (int)Math.Floor((double)summary.TotalSeconds * amount / splitByPesos);
                seconds = Math.Max(0, seconds);
                result[coins[i].Row.Id] = seconds;
                remainingSeconds -= seconds;
            }
        }

        return result;
    }

    private static int? DisplaySeconds(EventLogRecord r, IReadOnlyDictionary<long, int> starterSeconds) =>
        starterSeconds.TryGetValue(r.Id, out var split) ? split : r.SecondsCredited;

    private static int? EffectiveClaimTotalPesos(EventLogRecord r)
    {
        var amount = r.AmountPesos;
        if (string.IsNullOrWhiteSpace(r.Payload))
        {
            return amount;
        }

        try
        {
            using var document = JsonDocument.Parse(r.Payload);
            if (document.RootElement.TryGetProperty("accumulatedPesos", out var accumulated) &&
                accumulated.TryGetInt32(out var accumulatedPesos) &&
                accumulatedPesos > 0)
            {
                amount = amount.HasValue ? Math.Max(amount.Value, accumulatedPesos) : accumulatedPesos;
            }
        }
        catch (JsonException)
        {
        }

        return amount;
    }

    private static bool IsStarterClaimSummary(EventLogRecord r) =>
        r.EventType == EventTypes.ClaimEnded &&
        r.SecondsCredited is > 0 &&
        GetPayloadString(r, "rateMode") == "insert_coin";

    private static string? GetPayloadString(EventLogRecord r, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(r.Payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(r.Payload);
            return document.RootElement.TryGetProperty(propertyName, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
