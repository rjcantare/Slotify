using RentalClient.Windows.Claims;
using RentalShared.Mqtt;

namespace RentalClient.Windows.Tests.Claims;

public sealed class ClaimTrackerClosingTests
{
    [Fact]
    public void ClosingTimeDenialKeepsTheReasonAndTime()
    {
        var tracker = new ClaimTracker();
        tracker.StartPending("r1");
        tracker.Apply(new ClaimResultMessage { RequestId = "r1", Result = "denied", Reason = "closing_time", ClosesAt = "22:00" });

        var state = tracker.GetCurrentState();
        Assert.Equal(ClaimStatus.Denied, state.Status);
        Assert.Equal("closing_time", state.DenyReason);
        Assert.Equal("22:00", state.ClosesAt);
        Assert.Null(state.ClosingCapText);
        Assert.Equal("Closing at 22:00. Coins are off.", state.ClosingDenyText);
    }

    [Fact]
    public void GrantedWithCapShowsMaxAndKeepsItAcrossWindowExtensions()
    {
        var tracker = new ClaimTracker();
        tracker.StartPending("r2");
        tracker.Apply(new ClaimResultMessage
        {
            RequestId = "r2", Result = "granted", ClaimId = "c1", WindowSec = 60, AcceptorId = "coin-01",
            ClosesAt = "22:00", MaxPesos = 8
        });
        Assert.Equal("Max ₱8, closes at 22:00", tracker.GetCurrentState().ClosingCapText);

        // A coin drop re-sends "granted" for the same claim without the cap fields.
        tracker.Apply(new ClaimResultMessage { RequestId = "r2", Result = "granted", ClaimId = "c1", WindowSec = 60, AcceptorId = "coin-01" });
        Assert.Equal("Max ₱8, closes at 22:00", tracker.GetCurrentState().ClosingCapText);
    }

    [Fact]
    public void GrantedWithoutClosingTimeHasNoCap()
    {
        var tracker = new ClaimTracker();
        tracker.StartPending("r3");
        tracker.Apply(new ClaimResultMessage { RequestId = "r3", Result = "granted", ClaimId = "c2", WindowSec = 60 });
        Assert.Null(tracker.GetCurrentState().ClosingCapText);

        tracker.StartPending("r4");
        Assert.Null(tracker.GetCurrentState().ClosesAt);
    }
}
