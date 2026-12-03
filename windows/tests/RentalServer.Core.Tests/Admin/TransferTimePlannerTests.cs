using RentalServer.Core.Admin;

namespace RentalServer.Core.Tests.Admin;

public sealed class TransferTimePlannerTests
{
    private static TransferCandidate Pc(string id, int? remaining, bool online = true, bool claim = false) =>
        new(id, "pc", online, claim, remaining);

    private static readonly TransferCandidate[] Shop =
    {
        Pc("pc-01", 3600),
        Pc("pc-02", 0),
        Pc("pc-03", null),
        Pc("pc-04", 0, online: false),
        Pc("pc-05", 0, claim: true),
        Pc("pc-06", 120),
        new("tab-01", "tab", true, false, 0)
    };

    [Fact]
    public void One_selected_pc_with_time_enables_and_lists_locked_online_pcs()
    {
        var plan = TransferTimePlanner.Plan(new[] { Shop[0] }, Shop);

        Assert.True(plan.CanStart);
        Assert.Equal("pc-01", plan.Source!.StationId);
        Assert.Null(plan.Target);
        Assert.Equal(new[] { "pc-02", "pc-03" }, plan.Targets.Select(t => t.StationId));
    }

    [Fact]
    public void One_selected_pc_without_time_is_disabled_with_reason()
    {
        var plan = TransferTimePlanner.Plan(new[] { Shop[1] }, Shop);

        Assert.False(plan.CanStart);
        Assert.Contains("no time", plan.Reason);
    }

    [Fact]
    public void No_eligible_target_disables()
    {
        var all = new[] { Pc("pc-01", 3600), Pc("pc-02", 60) };

        var plan = TransferTimePlanner.Plan(new[] { all[0] }, all);

        Assert.False(plan.CanStart);
        Assert.Contains("No locked online PC", plan.Reason);
    }

    [Fact]
    public void Two_selected_pair_goes_straight_to_target_in_either_order()
    {
        var plan = TransferTimePlanner.Plan(new[] { Shop[1], Shop[0] }, Shop);

        Assert.True(plan.CanStart);
        Assert.Equal("pc-01", plan.Source!.StationId);
        Assert.Equal("pc-02", plan.Target!.StationId);
    }

    [Fact]
    public void Two_selected_both_with_time_is_disabled()
    {
        Assert.False(TransferTimePlanner.Plan(new[] { Shop[0], Shop[5] }, Shop).CanStart);
    }

    [Fact]
    public void Offline_or_claiming_or_tablet_target_is_rejected()
    {
        Assert.False(TransferTimePlanner.Plan(new[] { Shop[0], Shop[3] }, Shop).CanStart);
        Assert.False(TransferTimePlanner.Plan(new[] { Shop[0], Shop[4] }, Shop).CanStart);
        Assert.False(TransferTimePlanner.Plan(new[] { Shop[0], Shop[6] }, Shop).CanStart);
    }

    [Fact]
    public void Source_with_open_coin_claim_is_disabled()
    {
        var all = new[] { Pc("pc-01", 3600, claim: true), Pc("pc-02", 0) };

        var plan = TransferTimePlanner.Plan(new[] { all[0] }, all);

        Assert.False(plan.CanStart);
        Assert.Contains("coin slot", plan.Reason);
    }

    [Fact]
    public void Nothing_or_three_selected_is_disabled()
    {
        Assert.False(TransferTimePlanner.Plan(Array.Empty<TransferCandidate>(), Shop).CanStart);
        Assert.False(TransferTimePlanner.Plan(Shop.Take(3).ToArray(), Shop).CanStart);
    }
}
