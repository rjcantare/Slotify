using RentalServer.Core.EventLog;

namespace RentalServer.Core.Tests.EventLog;

public sealed class DailyCoinReportTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly DateOnly Day = new(2026, 12, 4);
    private static readonly IReadOnlyList<EventLogRecord> None = Array.Empty<EventLogRecord>();

    private static EventLogRecord Row(long id, string ts, string type, string station, int? pesos, int? seconds, string payload = "{}") =>
        new(id, ts, type, station, "coin-01", pesos, seconds, payload, "", "");

    [Fact]
    public void StarterClaimTimeIsSplitAcrossItsCoins()
    {
        // Two ₱1 starter coins; the claim ended with 30 min for ₱2 total.
        var coins = new[]
        {
            Row(1, "2026-12-04T08:00:00.000Z", EventTypes.CoinCredit, "pc-01", 1, 0, "{\"rateMode\":\"insert_coin\",\"claimId\":\"c1\"}"),
            Row(2, "2026-12-04T08:00:05.000Z", EventTypes.CoinCredit, "pc-01", 1, 0, "{\"rateMode\":\"insert_coin\",\"claimId\":\"c1\"}")
        };
        var ended = new[]
        {
            Row(3, "2026-12-04T08:00:30.000Z", EventTypes.ClaimEnded, "pc-01", 2, 1800, "{\"rateMode\":\"insert_coin\",\"claimId\":\"c1\"}")
        };

        var report = DailyCoinReportBuilder.Build(Day, Utc, coins, ended, None, None);

        Assert.Equal(2, report.Entries.Count);
        Assert.Equal(new long[] { 2, 1 }, report.Entries.Select(e => e.Id));      // newest first
        Assert.Equal(1800, report.Entries.Sum(e => e.Seconds ?? 0));
        Assert.All(report.Entries, e => Assert.Equal(CoinEntryKind.StarterCoin, e.Kind));
        Assert.Equal(2, report.TotalPesos);
        Assert.Equal(1800, report.TotalAddedSeconds);
    }

    [Fact]
    public void StarterCoinWithoutClaimSummaryIsBelowMinimum()
    {
        var coins = new[]
        {
            Row(1, "2026-12-04T09:00:00.000Z", EventTypes.CoinCredit, "pc-02", 1, 0, "{\"rateMode\":\"insert_coin\",\"claimId\":\"c9\"}")
        };

        var entry = Assert.Single(DailyCoinReportBuilder.Build(Day, Utc, coins, None, None, None).Entries);

        Assert.True(entry.BelowMinimum);
        Assert.Null(entry.Seconds);
        Assert.Equal(1, entry.Pesos);
    }

    [Fact]
    public void AdminRemoveCountsAgainstNetTime()
    {
        var coins = new[] { Row(1, "2026-12-04T10:00:00.000Z", EventTypes.CoinCredit, "pc-01", 10, 3600, "{\"rateMode\":\"add_time\"}") };
        var adds = new[] { Row(2, "2026-12-04T10:10:00.000Z", EventTypes.AdminCredit, "pc-01", null, 1800) };
        var removes = new[] { Row(3, "2026-12-04T10:20:00.000Z", EventTypes.AdminRemoveTime, "pc-01", null, 600) };

        var report = DailyCoinReportBuilder.Build(Day, Utc, coins, None, adds, removes);

        Assert.Equal(10, report.TotalPesos);
        Assert.Equal(5400, report.TotalAddedSeconds);
        Assert.Equal(600, report.TotalRemovedSeconds);
        Assert.Equal(4800, report.NetSeconds);
        Assert.Contains(report.Entries, e => e.Kind == CoinEntryKind.AdminRemove && e.Pesos is null);
    }

    [Fact]
    public void HourAndStationBreakdownsUseCoinsOnly()
    {
        var coins = new[]
        {
            Row(1, "2026-12-04T14:05:00.000Z", EventTypes.CoinCredit, "pc-01", 5, 1800, "{\"rateMode\":\"add_time\"}"),
            Row(2, "2026-12-04T14:45:00.000Z", EventTypes.CoinCredit, "pc-02", 20, 7200, "{\"rateMode\":\"add_time\"}"),
            Row(3, "2026-12-04T15:00:00.000Z", EventTypes.CoinCredit, "pc-01", 10, 3600, "{\"rateMode\":\"add_time\"}")
        };
        var adds = new[] { Row(4, "2026-12-04T15:30:00.000Z", EventTypes.AdminCredit, "pc-03", null, 1800) };

        var report = DailyCoinReportBuilder.Build(Day, Utc, coins, None, adds, None);
        var hours = report.PesosByHour();
        var stations = report.ByStation();

        Assert.Equal(25, hours[14]);
        Assert.Equal(10, hours[15]);
        Assert.Equal(new[] { "pc-02", "pc-01" }, stations.Select(s => s.StationId));
        Assert.Equal(15, stations.Single(s => s.StationId == "pc-01").Pesos);
        Assert.DoesNotContain(stations, s => s.StationId == "pc-03");
    }
}
