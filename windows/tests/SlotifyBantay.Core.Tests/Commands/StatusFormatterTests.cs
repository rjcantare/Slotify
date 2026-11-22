using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Commands;

public sealed class StatusFormatterTests
{
    private static readonly SchemaCheckResult Ok = new(SchemaStatus.Compatible, []);
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 42);

    [Fact]
    public void Formats_full_shop_status()
    {
        var snapshot = new ShopDbSnapshot(
            [
                new StationView("pc-01", "pc", null, IsOnline: true, IsRunning: true, RemainingSec: 750),
                new StationView("pc-02", "pc", null, true, false, 0),
                new StationView("pc-03", "pc", "VIP-1", true, true, 3900),
                new StationView("pc-05", "pc", null, true, false, 300),
                new StationView("pc-08", "pc", null, false, false, 0),
                new StationView("tab-01", "tab", "TAB-1", true, true, 310),
            ],
            CoinBoxOnline: true,
            CoinsTodayPesos: 1284);

        var text = StatusFormatter.Format(new StatusInput(_clock.GetUtcNow(), _clock.LocalTimeZone, Ok, snapshot, ServerRunning: true));

        Assert.Equal(
            """
            📍 Slotify Bantay — 3:42 PM
            ▶ 3 may gumagamit · ⏸ 2 idle · ❌ 1 offline

            PC-01 ▶ 12:30 left
            PC-02 ⏸ idle
            VIP-1 ▶ 1:05:00 left
            PC-05 ⏸ naka-pause (05:00 pa)
            PC-08 ❌ offline
            TAB-1 ▶ 05:10 left

            Coin box: ✅ online
            Server app: ✅ tumatakbo
            Kita ngayong araw: ₱1,284
            """.ReplaceLineEndings("\n"),
            text);
    }

    [Fact]
    public void Offline_station_with_running_time_shows_what_is_left()
    {
        var snapshot = new ShopDbSnapshot(
            [new StationView("pc-07", "pc", null, IsOnline: false, IsRunning: true, RemainingSec: 1380)],
            CoinBoxOnline: false, CoinsTodayPesos: 0);

        var text = StatusFormatter.Format(new StatusInput(_clock.GetUtcNow(), _clock.LocalTimeZone, Ok, snapshot, ServerRunning: false));

        Assert.Contains("PC-07 ❌ offline (may 23:00 pa)", text);
        Assert.Contains("Coin box: ❌ offline", text);
        Assert.Contains("Server app: 🛑 hindi tumatakbo", text);
        Assert.Contains("Kita ngayong araw: ₱0", text);
    }

    [Fact]
    public void Coin_box_never_seen()
    {
        var snapshot = new ShopDbSnapshot([], CoinBoxOnline: null, CoinsTodayPesos: 0);

        var text = StatusFormatter.Format(new StatusInput(_clock.GetUtcNow(), _clock.LocalTimeZone, Ok, snapshot, true));

        Assert.Contains("Coin box: ❔ hindi pa nakikita", text);
        Assert.Contains("Wala pang PC o tablet na naka-register.", text);
    }

    [Fact]
    public void Incompatible_schema_replaces_shop_lines_but_still_reports_server_app()
    {
        var bad = new SchemaCheckResult(SchemaStatus.Incompatible, ["event_log.amount_pesos"]);

        var text = StatusFormatter.Format(new StatusInput(_clock.GetUtcNow(), _clock.LocalTimeZone, bad, null, true));

        Assert.Contains("Hindi compatible ang Slotify version na ito, i-update ang Bantay.", text);
        Assert.Contains("Server app: ✅ tumatakbo", text);
        Assert.DoesNotContain("Kita ngayong araw", text);
    }

    [Fact]
    public void Compatible_but_unreadable_right_now()
    {
        var text = StatusFormatter.Format(new StatusInput(_clock.GetUtcNow(), _clock.LocalTimeZone, Ok, null, true));

        Assert.Contains("Hindi mabasa ngayon ang Slotify database. Subukan ulit mamaya.", text);
    }
}
