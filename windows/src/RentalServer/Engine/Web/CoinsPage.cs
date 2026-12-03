using RentalServer.Core.EventLog;

namespace RentalServer.Engine.Web;

public sealed record CoinsEntry(string Time, string StationId, string Kind, int? Pesos, int? Seconds, bool BelowMinimum);

public sealed record CoinsUnit(string StationId, string Name, string Type, int Pesos, int Seconds);

public sealed record CoinsPageData(
    string Date,
    bool IsToday,
    int TotalPesos,
    int CoinDrops,
    int TotalAddedSeconds,
    int TotalRemovedSeconds,
    int AdminFreeSeconds,
    int AdminFreeCount,
    int[] PesosByHour,
    int[] PreviousDayPesosByHour,
    IReadOnlyDictionary<string, int> PesosByType,
    IReadOnlyList<CoinsUnit> Units,
    IReadOnlyList<CoinsEntry> Entries);

/// <summary>Data for the web panel's "Kita &amp; barya" page (one local day).</summary>
public static class CoinsPage
{
    public static async Task<CoinsPageData> BuildAsync(ServerHost host, DateOnly date, CancellationToken ct)
    {
        var tz = TimeZoneInfo.Local;
        var report = await DailyCoinReportBuilder.LoadAsync(host.EventLog, date, tz, ct);
        var previous = await DailyCoinReportBuilder.LoadAsync(host.EventLog, date.AddDays(-1), tz, ct);

        var stations = host.CurrentStations.ToDictionary(s => s.StationId, StringComparer.OrdinalIgnoreCase);
        string TypeOf(string id) => stations.TryGetValue(id, out var s) ? s.DeviceType : "pc";
        string NameOf(string id) => stations.TryGetValue(id, out var s) && !string.IsNullOrWhiteSpace(s.DisplayName) ? s.DisplayName! : id;

        var units = report.ByStation()
            .Select(u => new CoinsUnit(u.StationId, NameOf(u.StationId), TypeOf(u.StationId), u.Pesos, u.Seconds))
            .ToList();

        var byType = units
            .GroupBy(u => u.Type)
            .ToDictionary(g => g.Key, g => g.Sum(u => u.Pesos));

        var coinKinds = new[] { CoinEntryKind.StarterCoin, CoinEntryKind.AddTimeCoin, CoinEntryKind.Coin };
        var adminAdds = report.Entries.Where(e => e.Kind == CoinEntryKind.AdminAdd).ToList();

        return new CoinsPageData(
            date.ToString("yyyy-MM-dd"),
            date == DateOnly.FromDateTime(DateTime.Today),
            report.TotalPesos,
            report.Entries.Count(e => coinKinds.Contains(e.Kind)),
            report.TotalAddedSeconds,
            report.TotalRemovedSeconds,
            adminAdds.Sum(e => e.Seconds ?? 0),
            adminAdds.Count,
            report.PesosByHour(),
            previous.PesosByHour(),
            byType,
            units,
            report.Entries
                .Select(e => new CoinsEntry(
                    e.AtLocal.ToString("HH:mm"),
                    e.StationId,
                    e.Kind switch
                    {
                        CoinEntryKind.StarterCoin => "starter",
                        CoinEntryKind.AddTimeCoin => "addtime",
                        CoinEntryKind.Coin => "coin",
                        CoinEntryKind.AdminAdd => "admin-add",
                        _ => "admin-remove"
                    },
                    e.Pesos,
                    e.Seconds,
                    e.BelowMinimum))
                .ToList());
    }
}
