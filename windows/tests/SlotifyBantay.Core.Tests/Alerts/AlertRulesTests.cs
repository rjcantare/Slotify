using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Alerts;

public sealed class AlertRulesTests
{
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 14, 0);
    private readonly AlertRules _rules;

    public AlertRulesTests()
    {
        _rules = new AlertRules(id => id == "tab-01" ? "TAB-1" : id.ToUpperInvariant(), FakeTimeProvider.Manila);
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private List<Alert> Advance(TimeSpan by)
    {
        _clock.Advance(by);
        return [.. _rules.Tick(Now)];
    }

    private void Status(string id, bool online, bool retained = false) =>
        Assert.Empty(_rules.Handle(new StationStatusSignal(id, online, Now, retained), Now));

    private void Session(string id, bool locked, int remaining, bool retained = false) =>
        Assert.Empty(_rules.Handle(new SessionSignal(id, locked, remaining, Now, Now, retained), Now));

    private List<Alert> Acceptor(bool online, bool retained = false, string id = "coin-01") =>
        [.. _rules.Handle(new AcceptorStatusSignal(id, online, Now, retained), Now)];

    // ---------- A2: PC offline during a paid session ----------

    [Fact]
    public void A2_offline_then_reconnect_within_60s_is_silent()
    {
        Status("pc-07", true);
        Session("pc-07", locked: false, remaining: 1380);

        Status("pc-07", false);
        Assert.Empty(Advance(TimeSpan.FromSeconds(45)));
        Status("pc-07", true);

        Assert.Empty(Advance(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A2_still_offline_after_60s_alerts_with_time_left_at_the_moment_it_dropped()
    {
        Status("pc-07", true);
        Session("pc-07", locked: false, remaining: 1500);
        _clock.Advance(TimeSpan.FromMinutes(2)); // 23 min left now

        Status("pc-07", false);
        Assert.Empty(Advance(TimeSpan.FromSeconds(59)));
        var alert = Assert.Single(Advance(TimeSpan.FromSeconds(1)));

        Assert.Equal(AlertCode.A2, alert.Code);
        Assert.Equal("A2:pc-07", alert.DedupKey);
        Assert.Equal("⚠️ PC-07 nag-offline habang may 23 min pa. Na-unplug, na-kill ang client, o nawalan ng kuryente?", alert.Text);
        Assert.Equal("PC-07", alert.Subject);
        Assert.False(alert.Urgent);

        Assert.Empty(Advance(TimeSpan.FromMinutes(10))); // fires once per offline
    }

    [Fact]
    public void A2_ignores_locked_or_used_up_sessions_and_unknown_sessions()
    {
        Status("pc-01", true);
        Session("pc-01", locked: true, remaining: 600);   // paused with leftover time: nobody is paying right now
        Status("pc-02", true);
        Session("pc-02", locked: false, remaining: 30);
        Status("pc-03", true);                            // never had a session message

        _clock.Advance(TimeSpan.FromSeconds(31));         // pc-02 has run out
        Status("pc-01", false);
        Status("pc-02", false);
        Status("pc-03", false);

        Assert.Empty(Advance(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A2_retained_offline_at_startup_is_not_a_new_event()
    {
        Session("pc-07", locked: false, remaining: 1380, retained: true);
        Status("pc-07", false, retained: true);

        Assert.Empty(Advance(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A2_several_pcs_in_the_same_tick_each_produce_an_alert_for_the_composer()
    {
        foreach (var (id, mins) in new[] { ("pc-01", 23), ("pc-03", 10), ("tab-01", 5) })
        {
            Status(id, true);
            Session(id, locked: false, remaining: mins * 60);
        }

        Status("pc-01", false);
        Status("pc-03", false);
        Status("tab-01", false);
        var alerts = Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(new[] { "PC-01", "PC-03", "TAB-1" }, alerts.Select(a => a.Subject));
        Assert.All(alerts, a => Assert.Equal(AlertCode.A2, a.Code));
    }

    [Fact]
    public void A2_under_a_minute_left_rounds_up_to_one_minute()
    {
        Status("pc-07", true);
        Session("pc-07", locked: false, remaining: 40);
        Status("pc-07", false);

        Assert.Contains("habang may 1 min pa", Assert.Single(Advance(TimeSpan.FromSeconds(60))).Text);
    }

    // ---------- A3: coin box offline ----------

    [Fact]
    public void A3_alerts_after_two_minutes_offline_then_reports_recovery()
    {
        Assert.Empty(Acceptor(true));
        Assert.Empty(Acceptor(false));

        Assert.Empty(Advance(TimeSpan.FromSeconds(119)));
        var alert = Assert.Single(Advance(TimeSpan.FromSeconds(1)));
        Assert.Equal(AlertCode.A3, alert.Code);
        Assert.Equal("A3:coin-01", alert.DedupKey);
        Assert.Equal("⚠️ Offline ang coin box. Hindi makakapaghulog ang customers.", alert.Text);
        Assert.Empty(Advance(TimeSpan.FromMinutes(5)));

        _clock.Advance(TimeSpan.FromMinutes(7)); // 14 min offline in total
        var back = Assert.Single(Acceptor(true));
        Assert.Equal(AlertCode.A3Recovered, back.Code);
        Assert.Equal("✅ Online na ulit ang coin box (offline ng 14 min).", back.Text);
    }

    [Fact]
    public void A3_short_blip_is_silent_including_no_recovery_message()
    {
        Acceptor(false);
        Advance(TimeSpan.FromSeconds(90));

        Assert.Empty(Acceptor(true));
        Assert.Empty(Advance(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void A3_retained_offline_at_startup_still_alerts_because_customers_cannot_pay()
    {
        Assert.Empty(Acceptor(false, retained: true));

        Assert.Equal(AlertCode.A3, Assert.Single(Advance(TimeSpan.FromMinutes(2))).Code);
    }

    [Fact]
    public void A3_names_the_coin_box_when_there_are_several()
    {
        Acceptor(true, id: "coin-01");
        Acceptor(false, id: "coin-02");

        Assert.Equal("⚠️ Offline ang coin box (coin-02). Hindi makakapaghulog ang customers.",
            Assert.Single(Advance(TimeSpan.FromMinutes(2))).Text);
    }

    // ---------- A4b: server app not running ----------

    [Fact]
    public void A4b_alerts_after_two_minutes_missing_and_reports_recovery()
    {
        Assert.Empty(_rules.ServerProcess(running: false, Now));
        Assert.Empty(Advance(TimeSpan.FromSeconds(90)));
        Assert.Empty(_rules.ServerProcess(running: false, Now));

        var alert = Assert.Single(Advance(TimeSpan.FromSeconds(30)));
        Assert.Equal(AlertCode.A4b, alert.Code);
        Assert.Equal("🛑 Hindi tumatakbo ang Slotify server app. Walang makakapag-hulog.", alert.Text);
        Assert.True(alert.Urgent);

        _clock.Advance(TimeSpan.FromMinutes(4));
        var back = Assert.Single(_rules.ServerProcess(running: true, Now));
        Assert.Equal(AlertCode.A4bRecovered, back.Code);
        Assert.Equal("✅ Tumatakbo na ulit ang Slotify server app (patay ng 6 min).", back.Text);
    }

    [Fact]
    public void A4b_one_missed_poll_is_silent()
    {
        _rules.ServerProcess(running: false, Now);
        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Empty(_rules.ServerProcess(running: true, Now));
        Assert.Empty(Advance(TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void Durations_over_an_hour_read_naturally()
    {
        Assert.Equal("14 min", AlertRules.Minutes(TimeSpan.FromMinutes(14)));
        Assert.Equal("1 oras", AlertRules.Minutes(TimeSpan.FromMinutes(60)));
        Assert.Equal("2 oras 5 min", AlertRules.Minutes(TimeSpan.FromMinutes(125)));
        Assert.Equal("1 min", AlertRules.Minutes(TimeSpan.FromSeconds(20)));
    }
}
