using RentalServer.Core.Admin;
using RentalServer.Core.Stations;

namespace RentalServer.Engine;

/// <summary>Outcome of a station action, with a short Taglish message for the operator.</summary>
public sealed record ActionResult(bool Ok, string Message, int? RemainingSeconds = null);

/// <summary>A transfer target, or a PC that can't receive the time and why.</summary>
public sealed record TransferOption(string Id, string Name, bool Allowed, string Reason);

/// <summary>What the "Ilipat ang oras" picker shows for one source PC.</summary>
public sealed record TransferChoices(bool CanStart, string Reason, int? SourceRemainingSeconds, IReadOnlyList<TransferOption> Options);

/// <summary>
/// Time actions for one station, without any UI: add, remove, clear and
/// transfer. Used by the web panel (and later the phone). The rules are the
/// services' own (AdminTimeService, SessionService) and, for transfer,
/// BugFixer's TransferTimePlanner, so the window and the panel can't drift.
/// SessionService serializes writes, so both UIs can act at the same time.
/// </summary>
public sealed class StationActions
{
    /// <summary>Same cap as the window: at most 24 h per click.</summary>
    public const int MaxSecondsPerAction = 24 * 3600;

    private readonly ServerHost _host;

    public StationActions(ServerHost host)
    {
        _host = host;
    }

    public async Task<ActionResult> AddTimeAsync(string stationId, int seconds, CancellationToken ct)
    {
        if (!IsValidAmount(seconds, out var error)) return new ActionResult(false, error);
        if (Find(stationId) is not { } station) return Unknown(stationId);

        var result = await _host.AdminTime.AddTimeAsync(station.StationId, seconds, ct);
        return result.Status switch
        {
            AdminAddTimeStatus.Applied => Done(station.StationId,
                $"Nadagdagan ang {station.StationId} ng {Duration(seconds)}."),
            AdminAddTimeStatus.StationOffline => new ActionResult(false, $"Offline ang {station.StationId}. Hindi nadagdagan."),
            _ => Unknown(stationId)
        };
    }

    public async Task<ActionResult> RemoveTimeAsync(string stationId, int seconds, CancellationToken ct)
    {
        if (!IsValidAmount(seconds, out var error)) return new ActionResult(false, error);
        if (Find(stationId) is not { } station) return Unknown(stationId);

        var result = await _host.AdminTime.RemoveTimeAsync(station.StationId, seconds, ct);
        return result.Status switch
        {
            AdminRemoveTimeStatus.Applied => Done(station.StationId, result.NowLocked
                ? $"Nabawasan ang {station.StationId} ng {Duration(result.ActualRemovedSec)}. Naka-lock na ito."
                : $"Nabawasan ang {station.StationId} ng {Duration(result.ActualRemovedSec)}."),
            AdminRemoveTimeStatus.StationOffline => new ActionResult(false, $"Offline ang {station.StationId}. Hindi nabawasan."),
            AdminRemoveTimeStatus.NoActiveSession or AdminRemoveTimeStatus.NothingToRemove =>
                new ActionResult(false, $"Walang oras na mababawas sa {station.StationId}."),
            _ => Unknown(stationId)
        };
    }

    public async Task<ActionResult> ClearTimeAsync(string stationId, CancellationToken ct)
    {
        if (Find(stationId) is not { } station) return Unknown(stationId);

        var session = await _host.Sessions.ClearSessionAsync(station.StationId, station.DeviceType, ct);
        return session is null
            ? new ActionResult(false, $"Walang session ang {station.StationId}.")
            : Done(station.StationId, $"Na-clear ang oras ng {station.StationId}. Naka-lock na ito.");
    }

    /// <summary>
    /// The picker for "Ilipat ang oras" from <paramref name="sourceId"/>:
    /// every other PC, allowed or not, with the reason when not.
    /// </summary>
    public TransferChoices GetTransferChoices(string sourceId)
    {
        var all = Candidates();
        var source = all.FirstOrDefault(c => Same(c.StationId, sourceId));
        if (source is null)
        {
            return new TransferChoices(false, "Wala na ang unit na ito sa listahan.", null, Array.Empty<TransferOption>());
        }

        var plan = TransferTimePlanner.Plan(new[] { source }, all);
        var options = all
            .Where(c => !Same(c.StationId, sourceId) && string.Equals(c.DeviceType, "pc", StringComparison.OrdinalIgnoreCase))
            .Select(c => new TransferOption(
                c.StationId,
                NameOf(c.StationId),
                TransferTimePlanner.IsEligibleTarget(c),
                TargetBlockReason(c)))
            .OrderByDescending(o => o.Allowed)
            .ThenBy(o => o.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new TransferChoices(plan.CanStart, plan.CanStart ? string.Empty : plan.Reason, source.RemainingSeconds, options);
    }

    public async Task<ActionResult> TransferAsync(string sourceId, string targetId, CancellationToken ct)
    {
        // Re-check with the planner at the moment of the click: state may have
        // changed since the picker was opened (a coin, a logout, a disconnect).
        var all = Candidates();
        var source = all.FirstOrDefault(c => Same(c.StationId, sourceId));
        var target = all.FirstOrDefault(c => Same(c.StationId, targetId));
        if (source is null || target is null)
        {
            return new ActionResult(false, "Wala na ang unit sa listahan.");
        }

        var plan = TransferTimePlanner.Plan(new[] { source, target }, all);
        if (!plan.CanStart || plan.Source is null || plan.Target is null ||
            !Same(plan.Source.StationId, source.StationId))
        {
            return new ActionResult(false, plan.CanStart ? "Hindi puwedeng ilipat dito." : plan.Reason);
        }

        var result = await _host.AdminTime.TransferTimeAsync(source.StationId, target.StationId, ct);
        return result.Status switch
        {
            AdminTransferTimeStatus.Applied => new ActionResult(true,
                $"Nailipat ang {Duration(result.SecondsTransferred)} mula {source.StationId} papuntang {target.StationId}. Naka-lock na ang {source.StationId}.",
                _host.Sessions.GetLiveRemainingSeconds(target.StationId)),
            AdminTransferTimeStatus.TargetHasTime => new ActionResult(false, $"May oras na ang {target.StationId}."),
            AdminTransferTimeStatus.NoSourceTime => new ActionResult(false, $"Wala nang oras ang {source.StationId}."),
            AdminTransferTimeStatus.SourceOffline or AdminTransferTimeStatus.TargetOffline =>
                new ActionResult(false, "Dapat online ang dalawang PC."),
            _ => new ActionResult(false, "Hindi nailipat ang oras.")
        };
    }

    // ---------- helpers ----------

    private IReadOnlyList<TransferCandidate> Candidates()
    {
        var activeClaim = _host.ActiveClaimStationId;
        return _host.CurrentStations
            .Select(s => new TransferCandidate(
                s.StationId,
                s.DeviceType,
                s.IsOnline,
                s.IsOnline && Same(s.StationId, activeClaim),
                _host.Sessions.GetLiveRemainingSeconds(s.StationId)))
            .ToArray();
    }

    private StationRecord? Find(string stationId) =>
        _host.CurrentStations.FirstOrDefault(s => Same(s.StationId, stationId));

    private string NameOf(string stationId) =>
        Find(stationId) is { DisplayName: { Length: > 0 } name } ? name : stationId;

    private ActionResult Done(string stationId, string message) =>
        new(true, message, _host.Sessions.GetLiveRemainingSeconds(stationId));

    private static ActionResult Unknown(string stationId) =>
        new(false, $"Hindi kilala ang unit na {stationId}.");

    private static string TargetBlockReason(TransferCandidate c) =>
        !c.IsOnline ? "Offline"
        : c.HasActiveClaim ? "Naghuhulog pa ng barya"
        : c.HasTime ? "May oras pa"
        : string.Empty;

    private static bool IsValidAmount(int seconds, out string error)
    {
        if (seconds <= 0)
        {
            error = "Maglagay ng oras na higit sa 0.";
            return false;
        }

        if (seconds > MaxSecondsPerAction)
        {
            error = "Hanggang 24 oras lang bawat pindot.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static string Duration(int seconds)
    {
        var h = seconds / 3600;
        var m = seconds % 3600 / 60;
        var s = seconds % 60;
        if (h > 0) return m > 0 ? $"{h}h {m}m" : $"{h}h";
        if (m > 0) return s > 0 ? $"{m}m {s}s" : $"{m} min";
        return $"{s}s";
    }
}
