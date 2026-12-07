using RentalServer.Core.ClosingHours;
using RentalServer.Core.Rates;

namespace RentalServer.Core.Tests.ClosingHours;

public sealed class ClosingTimeRulesTests
{
    private static readonly ClosingHoursConfig Night = new(true, "22:00", "08:00");   // crosses midnight
    private static readonly ClosingHoursConfig Late = new(true, "02:00", "10:00");    // closes after midnight
    // The shop's ladder: ₱7 = 30 min, then +6 min per peso; from ₱10, 6 min per peso (₱10 = 1 h).
    private static readonly InsertCoinRateRule Rule = new(7, 1800, 10, 360);

    private static DateTime At(int day, int h, int m) => new(2026, 12, day, h, m, 0);

    [Fact]
    public void DisabledMeansNoLimit()
    {
        var off = Night with { Enabled = false };
        Assert.False(ClosingTimeRules.IsClosed(off, At(7, 23, 0)));
        Assert.Null(ClosingTimeRules.AllowedSeconds(off, At(7, 21, 0), 0));
    }

    [Theory]
    [InlineData(21, 59, false)]
    [InlineData(22, 0, true)]
    [InlineData(23, 30, true)]
    [InlineData(3, 0, true)]
    [InlineData(7, 59, true)]
    [InlineData(8, 0, false)]
    public void ClosedWindowCrossingMidnight(int h, int m, bool closed) =>
        Assert.Equal(closed, ClosingTimeRules.IsClosed(Night, At(7, h, m)));

    [Theory]
    [InlineData(23, 0, false)]
    [InlineData(1, 59, false)]
    [InlineData(2, 0, true)]
    [InlineData(9, 59, true)]
    [InlineData(10, 0, false)]
    public void ClosingAfterMidnight(int h, int m, bool closed) =>
        Assert.Equal(closed, ClosingTimeRules.IsClosed(Late, At(7, h, m)));

    [Fact]
    public void AllowedSecondsCountsTimeAlreadyOnTheUnit()
    {
        // 21:00, closes 22:00 = 3600 s; the unit already has 20 min.
        Assert.Equal(3600 - 1200, ClosingTimeRules.AllowedSeconds(Night, At(7, 21, 0), 1200));
        // More time than the window: nothing allowed.
        Assert.Equal(0, ClosingTimeRules.AllowedSeconds(Night, At(7, 21, 0), 5000));
        // While closed: nothing.
        Assert.Equal(0, ClosingTimeRules.AllowedSeconds(Night, At(7, 23, 0), 0));
    }

    [Fact]
    public void NextClosingRollsOverMidnight()
    {
        // 23:00 with closing at 02:00 → tomorrow 02:00 = 3 h.
        Assert.Equal(3 * 3600, ClosingTimeRules.AllowedSeconds(Late, At(7, 23, 0), 0));
        Assert.Equal(At(8, 2, 0), ClosingTimeRules.NextClosing(Late, At(7, 23, 0)));
    }

    [Theory]
    [InlineData(1799, 0)]      // starter (30 min) doesn't fit → slot must not open
    [InlineData(1800, 7)]      // exactly the starter
    [InlineData(2160, 8)]      // starter + one peso (36 min)
    [InlineData(3599, 9)]      // ₱10 = 60 min doesn't fit yet
    [InlineData(3600, 10)]
    [InlineData(7200, 20)]
    public void MaxPesosForInsertCoinFollowsTheLadder(int allowed, int expected) =>
        Assert.Equal(expected, ClosingTimeRules.MaxPesosInsertCoin(Rule, allowed));

    [Fact]
    public void MaxPesosForAddTimeUsesOnePesoRate()
    {
        Assert.Equal(5, ClosingTimeRules.MaxPesosAddTime(360, 2000));
        Assert.Equal(0, ClosingTimeRules.MaxPesosAddTime(360, 359));
    }

    [Fact]
    public void InsertCoinClosesWhenOneMorePesoWouldPassClosing()
    {
        // 40 min left: ₱8 = 36 min fits, ₱9 = 42 min doesn't.
        Assert.False(ClosingTimeRules.ShouldCloseInsertCoin(Rule, 7, 2400));
        Assert.True(ClosingTimeRules.ShouldCloseInsertCoin(Rule, 8, 2400));
        // Below the starter the slot stays open.
        Assert.False(ClosingTimeRules.ShouldCloseInsertCoin(Rule, 5, 2400));
    }

    [Fact]
    public void AddTimeClosesWhenOnePesoNoLongerFits()
    {
        Assert.False(ClosingTimeRules.ShouldCloseAddTime(360, 360));
        Assert.True(ClosingTimeRules.ShouldCloseAddTime(360, 359));
    }

    [Theory]
    [InlineData("22:00", "08:00", true)]
    [InlineData("10pm", "08:00", false)]
    [InlineData("22:00", "22:00", false)]
    public void Validation(string closing, string opening, bool ok)
    {
        var cfg = new ClosingHoursConfig(true, closing, opening);
        if (ok) cfg.Validate();
        else Assert.Throws<ArgumentException>(cfg.Validate);
    }
}
