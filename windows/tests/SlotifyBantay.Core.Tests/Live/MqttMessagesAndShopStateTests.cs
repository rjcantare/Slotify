using SlotifyBantay.Core.Live;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Slotify;

namespace SlotifyBantay.Core.Tests.Live;

public sealed class MqttMessagesAndShopStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 22, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Subscribes_to_exactly_the_three_read_only_topics()
    {
        Assert.Equal(
            new[] { "rental/station/+/status", "rental/station/+/session", "rental/coinacceptor/+/status" },
            BantayMqttMessages.Topics);
    }

    [Fact]
    public void Parses_station_online_and_lwt()
    {
        var online = BantayMqttMessages.Parse("rental/station/pc-07/status",
            """{"online":true,"deviceId":"pc-07","deviceType":"pc","appVersion":"1.3.0","uptimeSec":120}""", retained: false, T0);
        var lwt = BantayMqttMessages.Parse("rental/station/pc-07/status",
            """{"online":false,"deviceId":"pc-07"}""", retained: true, T0);

        var s1 = Assert.IsType<StationStatusSignal>(online);
        Assert.Equal("pc-07", s1.StationId);
        Assert.True(s1.Online);
        Assert.False(s1.Retained);

        var s2 = Assert.IsType<StationStatusSignal>(lwt);
        Assert.False(s2.Online);
        Assert.True(s2.Retained);
    }

    [Fact]
    public void Parses_session_with_updated_at()
    {
        var signal = BantayMqttMessages.Parse("rental/station/pc-07/session",
            """{"sessionId":"s1","stationId":"pc-07","deviceType":"pc","locked":false,"remainingSec":1380,"lastCreditSeqNo":4,"updatedAt":"2026-11-22T06:58:00.000Z"}""",
            retained: false, T0);

        var s = Assert.IsType<SessionSignal>(signal);
        Assert.Equal("pc-07", s.StationId);
        Assert.False(s.Locked);
        Assert.Equal(1380, s.RemainingSec);
        Assert.Equal(new DateTimeOffset(2026, 11, 22, 6, 58, 0, TimeSpan.Zero), s.UpdatedAt);
        Assert.Equal(1260, s.LiveRemaining(T0)); // 2 min of the 23 already used
    }

    [Fact]
    public void Empty_retained_session_means_no_session()
    {
        var s = Assert.IsType<SessionSignal>(BantayMqttMessages.Parse("rental/station/pc-07/session", "", true, T0));

        Assert.True(s.Locked);
        Assert.Equal(0, s.LiveRemaining(T0));
    }

    [Fact]
    public void Parses_acceptor_status()
    {
        var a = Assert.IsType<AcceptorStatusSignal>(BantayMqttMessages.Parse("rental/coinacceptor/coin-01/status",
            """{"online":false,"deviceId":"coin-01"}""", false, T0));

        Assert.Equal("coin-01", a.AcceptorId);
        Assert.False(a.Online);
    }

    [Theory]
    [InlineData("rental/station/pc-07/status", "not json")]
    [InlineData("rental/station/pc-07/status", "")]
    [InlineData("rental/station/pc-07/status", """{"online":true,"deviceId":"pc-99"}""")] // deviceId mismatch, like the server
    [InlineData("rental/station/pc-07/session/clear", "{}")]
    [InlineData("rental/station/pc-07/credit", "{}")]
    [InlineData("rental/coinacceptor/coin-01/pulse", "{}")]
    [InlineData("rental/station//status", """{"online":true}""")]
    public void Ignores_garbage_and_other_topics(string topic, string payload)
    {
        Assert.Null(BantayMqttMessages.Parse(topic, payload, false, T0));
    }

    [Fact]
    public void Live_state_overlays_db_snapshot()
    {
        var db = new ShopDbSnapshot(
            [
                new StationView("pc-01", "pc", "PC-01", IsOnline: true, IsRunning: false, RemainingSec: 0),
                new StationView("pc-02", "pc", null, IsOnline: true, IsRunning: true, RemainingSec: 600),
                new StationView("pc-03", "pc", null, IsOnline: false, IsRunning: false, RemainingSec: 0),
            ],
            CoinBoxOnline: true, CoinsTodayPesos: 50);
        var live = new ShopState();
        live.Apply(new StationStatusSignal("pc-01", false, T0, false));
        live.Apply(new SessionSignal("pc-01", Locked: false, RemainingSec: 900, UpdatedAt: T0.AddMinutes(-5), T0, false));
        live.Apply(new StationStatusSignal("pc-99", true, T0, false)); // hidden in Slotify: must not appear
        live.Apply(new AcceptorStatusSignal("coin-01", false, T0, false));

        var merged = ShopState.Overlay(db, live, T0);

        Assert.Equal(new[] { "pc-01", "pc-02", "pc-03" }, merged.Stations.Select(s => s.StationId));
        var pc01 = merged.Stations[0];
        Assert.False(pc01.IsOnline);
        Assert.True(pc01.IsRunning);
        Assert.Equal(600, pc01.RemainingSec);
        Assert.Equal("PC-01", pc01.DisplayName);
        Assert.Equal(db.Stations[1], merged.Stations[1]); // no live data → DB as-is
        Assert.False(merged.CoinBoxOnline);
        Assert.Equal(50, merged.CoinsTodayPesos);
    }

    [Fact]
    public void Coin_box_is_online_if_any_known_acceptor_is_online()
    {
        var live = new ShopState();
        Assert.Null(live.CoinBoxOnline);

        live.Apply(new AcceptorStatusSignal("coin-01", false, T0, false));
        live.Apply(new AcceptorStatusSignal("coin-02", true, T0, false));

        Assert.True(live.CoinBoxOnline);
    }
}
