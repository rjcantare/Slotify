namespace RentalServer.Core.Admin;

/// <param name="RemainingSeconds">Live remaining time; null or &lt;= 0 means locked / no time.</param>
public sealed record TransferCandidate(
    string StationId,
    string DeviceType,
    bool IsOnline,
    bool HasActiveClaim,
    int? RemainingSeconds)
{
    public bool HasTime => RemainingSeconds is > 0;
}

/// <summary>
/// Result of planning a "Transfer Time" from the current selection.
/// <see cref="CanStart"/> drives the button's IsEnabled. When <see cref="Target"/>
/// is null but <see cref="Targets"/> is not empty, the UI asks the operator
/// to pick one of <see cref="Targets"/>.
/// </summary>
public sealed record TransferPlan(
    bool CanStart,
    TransferCandidate? Source,
    TransferCandidate? Target,
    IReadOnlyList<TransferCandidate> Targets,
    string Reason);

/// <summary>
/// The rule for the server's Transfer Time button (v1.3.4). Before this, the
/// button needed exactly two PCs selected at once (Ctrl+click), so with the
/// normal single selection it was always grayed out.
///
/// Rule:
///  - Select ONE online PC that has time (no coin claim open) → enabled; the
///    operator then picks a target from the eligible PCs.
///  - Or select TWO PCs: one with time and one locked/no-time → enabled, goes
///    straight to that pair.
///  - Eligible target: online PC, no time left, no coin claim open.
///  - Transfer is PC-only (tablets/phones excluded), same as before.
/// </summary>
public static class TransferTimePlanner
{
    public static TransferPlan Plan(
        IReadOnlyList<TransferCandidate> selected,
        IReadOnlyList<TransferCandidate> all)
    {
        if (selected.Count == 1)
        {
            var source = selected[0];
            if (!IsEligibleSource(source, out var reason))
            {
                return Fail(reason);
            }

            var targets = all
                .Where(c => !SameStation(c, source) && IsEligibleTarget(c))
                .OrderBy(c => c.StationId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return targets.Count == 0
                ? Fail("No locked online PC to transfer to.")
                : new TransferPlan(true, source, null, targets, string.Empty);
        }

        if (selected.Count == 2)
        {
            var withTime = selected.Where(c => c.HasTime).ToList();
            var withoutTime = selected.Where(c => !c.HasTime).ToList();
            if (withTime.Count != 1 || withoutTime.Count != 1)
            {
                return Fail("Select one PC with time and one locked PC.");
            }

            var source = withTime[0];
            var target = withoutTime[0];
            if (!IsEligibleSource(source, out var reason))
            {
                return Fail(reason);
            }

            if (!IsEligibleTarget(target))
            {
                return Fail(TargetReason(target));
            }

            return new TransferPlan(true, source, target, new[] { target }, string.Empty);
        }

        return Fail("Select the PC that has the time to transfer.");
    }

    public static bool IsEligibleSource(TransferCandidate c, out string reason)
    {
        if (!IsPc(c))
        {
            reason = "Time transfer only works between Windows PCs.";
            return false;
        }

        if (!c.IsOnline)
        {
            reason = $"{c.StationId} is offline.";
            return false;
        }

        if (c.HasActiveClaim)
        {
            reason = "Wait for the coin slot window to finish.";
            return false;
        }

        if (!c.HasTime)
        {
            reason = $"{c.StationId} has no time to transfer. Select the PC that has the time.";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    public static bool IsEligibleTarget(TransferCandidate c) =>
        IsPc(c) && c.IsOnline && !c.HasActiveClaim && !c.HasTime;

    private static string TargetReason(TransferCandidate c) =>
        !IsPc(c) ? "Time transfer only works between Windows PCs."
        : !c.IsOnline ? $"{c.StationId} is offline."
        : c.HasActiveClaim ? "Wait for the coin slot window to finish."
        : $"{c.StationId} already has time.";

    private static bool IsPc(TransferCandidate c) =>
        string.Equals(c.DeviceType, "pc", StringComparison.OrdinalIgnoreCase);

    private static bool SameStation(TransferCandidate a, TransferCandidate b) =>
        string.Equals(a.StationId, b.StationId, StringComparison.OrdinalIgnoreCase);

    private static TransferPlan Fail(string reason) =>
        new(false, null, null, Array.Empty<TransferCandidate>(), reason);
}
