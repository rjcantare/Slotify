using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RentalServer.Core.EventLog;
using static RentalServer.Engine.ServerEnvironment;

namespace RentalServer.Engine.Web;

/// <summary>"Transactions" page: the full audit log with filters, CSV export and hash-chain check.</summary>
internal static class TransactionsPage
{
    /// <summary>Same filter list as the Transactions window.</summary>
    public static readonly string[] EventTypeFilters =
    {
        EventTypes.CoinCredit, EventTypes.AdminCredit, EventTypes.ClaimGranted, EventTypes.ClaimEnded,
        EventTypes.ClaimCancelled, EventTypes.ClaimExpired, EventTypes.SessionLocked,
        EventTypes.RatePublished, EventTypes.PcPolicyPublished
    };

    private const int MaxRowsOnPage = 1000;

    public static void Map(IEndpointRouteBuilder app, ServerHost host, System.Text.Json.JsonSerializerOptions json)
    {
        app.MapGet("/api/transactions", async (string? from, string? to, string? type, string? station, CancellationToken ct) =>
        {
            var rows = await host.EventLog.QueryAsync(BuildQuery(from, to, type, station), ct);
            return Results.Json(new
            {
                types = EventTypeFilters,
                total = rows.Count,
                totalPesos = rows.Where(r => r.AmountPesos.HasValue).Sum(r => r.AmountPesos!.Value),
                totalSeconds = rows.Where(r => r.SecondsCredited.HasValue).Sum(r => r.SecondsCredited!.Value),
                truncated = rows.Count > MaxRowsOnPage,
                // The newest rows (the page shows newest first).
                rows = rows.Skip(Math.Max(0, rows.Count - MaxRowsOnPage)).Select(r => new
                {
                    r.Id,
                    local = ToLocal(r.Ts),
                    r.EventType,
                    r.StationId,
                    r.AcceptorId,
                    r.AmountPesos,
                    r.SecondsCredited,
                    r.Payload
                })
            }, json);
        });

        app.MapGet("/api/transactions.csv", async (string? from, string? to, string? type, string? station, CancellationToken ct) =>
        {
            var rows = await host.EventLog.QueryAsync(BuildQuery(from, to, type, station), ct);
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(EventLogCsv.Build(rows))).ToArray();
            return Results.File(bytes, "text/csv; charset=utf-8", $"slotify-transactions-{DateTime.Now:yyyyMMdd-HHmm}.csv");
        });

        app.MapPost("/api/transactions/verify", async (CancellationToken ct) =>
        {
            var firstBad = await host.EventLog.VerifyChainAsync(ct);
            return Results.Json(firstBad is null
                ? new ActionResult(true, "Buo ang chain. Walang binagong record.")
                : new ActionResult(false, $"Sira ang chain sa id {firstBad}. May record na nabago o nabura."), json);
        });
    }

    /// <summary>from/to are local dates (yyyy-MM-dd); "to" includes the whole day.</summary>
    private static EventLogQuery BuildQuery(string? from, string? to, string? type, string? station)
    {
        static string? Bound(string? date, bool upper)
        {
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                return null;
            }

            var local = upper ? d.Date.AddDays(1).AddMilliseconds(-1) : d.Date;
            return FormatUtc(new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)));
        }

        return new EventLogQuery(
            FromTs: Bound(from, upper: false),
            ToTs: Bound(to, upper: true),
            EventType: EventTypeFilters.Contains(type) ? type : null,
            StationId: string.IsNullOrWhiteSpace(station) ? null : station.Trim());
    }

    private static string ToLocal(string ts) =>
        DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : ts;
}
