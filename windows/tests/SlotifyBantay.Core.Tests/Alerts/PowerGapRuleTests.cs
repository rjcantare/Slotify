using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Alerts;

public sealed class PowerGapRuleTests
{
    private static DateTimeOffset Local(int h, int m) => new(2026, 11, 22, h, m, 0, TimeSpan.FromHours(8));

    [Fact]
    public void Booted_after_last_heartbeat_means_the_pc_was_off()
    {
        var alert = PowerGapRule.Evaluate(lastAliveAt: Local(13, 5), bootedAt: Local(13, 31), now: Local(13, 32), FakeTimeProvider.Manila);

        Assert.NotNull(alert);
        Assert.Equal(AlertCode.A4a, alert.Code);
        Assert.Equal("🔌 Naka-off ang server PC mula 1:05 PM hanggang 1:31 PM (26 min). Brownout?", alert.Text);
        Assert.True(alert.Urgent);
    }

    [Fact]
    public void No_reboot_means_bantay_was_not_watching()
    {
        var alert = PowerGapRule.Evaluate(Local(13, 5), bootedAt: Local(8, 0), now: Local(13, 31), FakeTimeProvider.Manila);

        Assert.Equal("⏸ Hindi nakabantay ang Bantay mula 1:05 PM hanggang 1:31 PM (26 min). Naka-sleep ang PC o sarado ang Bantay.",
            alert!.Text);
    }

    [Fact]
    public void Each_gap_is_its_own_event_for_dedup()
    {
        var first = PowerGapRule.Evaluate(Local(13, 5), Local(8, 0), Local(13, 31), FakeTimeProvider.Manila);
        var second = PowerGapRule.Evaluate(Local(13, 33), Local(8, 0), Local(13, 40), FakeTimeProvider.Manila);

        Assert.NotEqual(first!.DedupKey, second!.DedupKey);
        Assert.StartsWith("A4a:", first.DedupKey);
    }

    [Fact]
    public void Short_gaps_and_first_run_are_silent()
    {
        Assert.Null(PowerGapRule.Evaluate(Local(13, 5), Local(13, 6), Local(13, 6).AddSeconds(50), FakeTimeProvider.Manila));
        Assert.Null(PowerGapRule.Evaluate(null, Local(8, 0), Local(13, 31), FakeTimeProvider.Manila));
    }

    [Fact]
    public void Off_overnight_shows_the_day()
    {
        var alert = PowerGapRule.Evaluate(
            new DateTimeOffset(2026, 11, 21, 23, 50, 0, TimeSpan.FromHours(8)), Local(7, 10), Local(7, 12), FakeTimeProvider.Manila);

        Assert.Equal("🔌 Naka-off ang server PC mula kahapon 11:50 PM hanggang 7:10 AM (7 oras 20 min). Brownout?", alert!.Text);
    }
}
