using RentalServer.Core.Admin;
using RentalServer.Core.Stations;

namespace RentalServer.Engine;

/// <summary>Outcome of a station action, with a short Taglish message for the operator.</summary>
public sealed record ActionResult(bool Ok, string Message, int? RemainingSeconds = null);

/// <summary>A transfer target, or a PC that can't receive the time and why.</summary>
public sealed record TransferOption(string Id, string Name, bool Allowed, string Reason);

/// <summary>What the "Transfer time" picker shows for one source PC.</summary>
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
                $"Added {Duration(seconds)} to {station.StationId}."),
            AdminAddTimeStatus.StationOffline => new ActionResult(false, $"{station.StationId} is offline. No time added."),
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
                ? $"Removed {Duration(result.ActualRemovedSec)} from {station.StationId}. It is locked now."
                : $"Removed {Duration(result.ActualRemovedSec)} from {station.StationId}."),
            AdminRemoveTimeStatus.StationOffline => new ActionResult(false, $"{station.StationId} is offline. No time removed."),
            AdminRemoveTimeStatus.NoActiveSession or AdminRemoveTimeStatus.NothingToRemove =>
                new ActionResult(false, $"{station.StationId} has no time to remove."),
            _ => Unknown(stationId)
        };
    }

    public async Task<ActionResult> ClearTimeAsync(string stationId, CancellationToken ct)
    {
        if (Find(stationId) is not { } station) return Unknown(stationId);

        var session = await _host.Sessions.ClearSessionAsync(station.StationId, station.DeviceType, ct);
        return session is null
            ? new ActionResult(false, $"{station.StationId} has no session.")
            : Done(station.StationId, $"Cleared the time on {station.StationId}. It is locked now.");
    }

    /// <summary>
    /// The picker for "Transfer time" from <paramref name="sourceId"/>:
    /// every other PC, allowed or not, with the reason when not.
    /// </summary>
    public TransferChoices GetTransferChoices(string sourceId)
    {
        var all = Candidates();
        var source = all.FirstOrDefault(c => Same(c.StationId, sourceId));
        if (source is null)
        {
            return new TransferChoices(false, "This unit is no longer in the list.", null, Array.Empty<TransferOption>());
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
            return new ActionResult(false, "That unit is no longer in the list.");
        }

        var plan = TransferTimePlanner.Plan(new[] { source, target }, all);
        if (!plan.CanStart || plan.Source is null || plan.Target is null ||
            !Same(plan.Source.StationId, source.StationId))
        {
            return new ActionResult(false, plan.CanStart ? "Time can't be transferred there." : plan.Reason);
        }

        var result = await _host.AdminTime.TransferTimeAsync(source.StationId, target.StationId, ct);
        return result.Status switch
        {
            AdminTransferTimeStatus.Applied => new ActionResult(true,
                $"Moved {Duration(result.SecondsTransferred)} from {source.StationId} to {target.StationId}. {source.StationId} is locked now.",
                _host.Sessions.GetLiveRemainingSeconds(target.StationId)),
            AdminTransferTimeStatus.TargetHasTime => new ActionResult(false, $"{target.StationId} already has time."),
            AdminTransferTimeStatus.NoSourceTime => new ActionResult(false, $"{source.StationId} has no time left."),
            AdminTransferTimeStatus.SourceOffline or AdminTransferTimeStatus.TargetOffline =>
                new ActionResult(false, "Both PCs must be online."),
            _ => new ActionResult(false, "The time was not transferred.")
        };
    }

    // ---------- Several units at once (the window's Ctrl-click) ----------

    public Task<ActionResult> AddTimeManyAsync(IReadOnlyList<string> ids, int seconds, CancellationToken ct) =>
        ManyAsync(ids, id => AddTimeAsync(id, seconds, ct), $"Add {Duration(seconds)}");

    public Task<ActionResult> RemoveTimeManyAsync(IReadOnlyList<string> ids, int seconds, CancellationToken ct) =>
        ManyAsync(ids, id => RemoveTimeAsync(id, seconds, ct), $"Remove {Duration(seconds)}");

    public Task<ActionResult> ClearTimeManyAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        ManyAsync(ids, id => ClearTimeAsync(id, ct), "Clear time");

    private static async Task<ActionResult> ManyAsync(IReadOnlyList<string> ids, Func<string, Task<ActionResult>> one, string label)
    {
        if (ids.Count == 0) return new ActionResult(false, "No units selected.");
        if (ids.Count == 1) return await one(ids[0]);

        var done = new List<string>();
        var skipped = new List<string>();
        foreach (var id in ids)
        {
            var r = await one(id);
            (r.Ok ? done : skipped).Add(id);
        }

        return new ActionResult(done.Count > 0,
            $"{label}: {done.Count} units" + (done.Count > 0 ? $" ({string.Join(", ", done)})" : string.Empty) +
            (skipped.Count > 0 ? $". Not done on: {string.Join(", ", skipped)}." : "."));
    }

    // ---------- Remote control (same commands and audit as the window) ----------

    public Task<ActionResult> RestartClientAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        CommandAsync(ids, pcOnly: false, "Restart Client", (id, t) => _host.AdminCommands.RestartClientAsync(id, "operator restart", t), ct);

    public Task<ActionResult> RebootPcAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        CommandAsync(ids, pcOnly: true, "Reboot PC", (id, t) => _host.AdminCommands.RebootPcAsync(id, "operator reboot", t), ct);

    public Task<ActionResult> ShutdownPcAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        CommandAsync(ids, pcOnly: true, "Shut Down PC", (id, t) => _host.AdminCommands.ShutdownPcAsync(id, "operator shutdown", t), ct);

    /// <summary>Shuts down every online Windows PC that is locked / has no time.</summary>
    public Task<ActionResult> ShutdownIdlePcsAsync(CancellationToken ct)
    {
        var idle = IdlePcIds();
        return idle.Count == 0
            ? Task.FromResult(new ActionResult(false, "No locked PCs are online."))
            : CommandAsync(idle, pcOnly: true, "Shut Down Idle PCs",
                (id, t) => _host.AdminCommands.ShutdownPcAsync(id, "operator shutdown idle pcs", t), ct);
    }

    /// <summary>Online PCs with no time: the ones "Shut down idle PCs" would shut down.</summary>
    public IReadOnlyList<string> IdlePcIds() =>
        _host.CurrentStations
            .Where(s => s.IsOnline && Same(s.DeviceType, "pc") &&
                        (_host.Sessions.GetLiveRemainingSeconds(s.StationId) ?? 0) <= 0)
            .Select(s => s.StationId)
            .ToList();

    private async Task<ActionResult> CommandAsync(
        IReadOnlyList<string> ids,
        bool pcOnly,
        string label,
        Func<string, CancellationToken, Task<RentalServer.Core.Admin.AdminCommandResult>> send,
        CancellationToken ct)
    {
        var stations = ids.Select(Find).ToList();
        if (stations.Count == 0 || stations.Any(s => s is null))
        {
            return new ActionResult(false, "That unit is no longer in the list.");
        }

        if (stations.Any(s => !s!.IsOnline))
        {
            return new ActionResult(false, $"{label}: some selected units are offline. Online units only.");
        }

        if (pcOnly && stations.Any(s => !Same(s!.DeviceType, "pc")))
        {
            return new ActionResult(false, $"{label}: Windows PCs only.");
        }

        var sent = new List<string>();
        var skipped = new List<string>();
        foreach (var s in stations)
        {
            var result = await send(s!.StationId, ct);
            if (result.Status == RentalServer.Core.Admin.AdminCommandStatus.Published)
            {
                sent.Add(s.StationId);
                _host.TrackCommand(result.RequestId, label);
            }
            else
            {
                skipped.Add($"{s.StationId} ({result.Status})");
            }
        }

        return new ActionResult(sent.Count > 0,
            $"{label}: sent to {string.Join(", ", sent)}." +
            (skipped.Count > 0 ? $" Not sent: {string.Join(", ", skipped)}." : string.Empty) +
            (sent.Count > 0 ? " Waiting for the unit to answer…" : string.Empty));
    }

    // ---------- Other unit actions ----------

    /// <summary>Hides offline units from the list. Their sessions and coin history are kept.</summary>
    public async Task<ActionResult> RemoveOfflineAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var stations = ids.Select(Find).Where(s => s is not null).ToList();
        if (stations.Count == 0) return new ActionResult(false, "No units selected.");
        var online = stations.Where(s => s!.IsOnline).Select(s => s!.StationId).ToList();
        if (online.Count > 0) return new ActionResult(false, $"Still online: {string.Join(", ", online)}. Only offline units can be removed.");

        var removed = 0;
        foreach (var s in stations)
        {
            removed += await _host.Stations.HideOfflineAsync(s!.StationId, ct);
        }

        await _host.StationRegistry.RefreshAsync(ct);
        return removed == 0
            ? new ActionResult(false, "Nothing was removed.")
            : new ActionResult(true, $"Removed {removed} offline units from the list. Their history is kept.");
    }

    /// <summary>
    /// Opens maintenance on a tablet (MQTT admin-open). For a PC this starts
    /// the client on THIS server PC with --maintenance, like the window does.
    /// </summary>
    public async Task<ActionResult> OpenAsAdminAsync(string stationId, CancellationToken ct)
    {
        if (Find(stationId) is not { } station) return Unknown(stationId);
        if (!station.IsOnline) return new ActionResult(false, $"{station.StationId} is offline.");

        if (Same(station.DeviceType, "tab"))
        {
            if (!_host.Mqtt.IsConnected) return new ActionResult(false, "The broker is not connected.");
            var message = new MQTTnet.MqttApplicationMessageBuilder()
                .WithTopic(RentalShared.Mqtt.MqttTopics.StationAdminOpen(station.StationId))
                .WithPayload("{}")
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainFlag(false)
                .Build();
            await _host.Mqtt.PublishRawAsync(message);
            return new ActionResult(true, $"Opened maintenance mode on {station.StationId}.");
        }

        var clientPath = System.IO.Path.Combine(
            AppContext.BaseDirectory.Replace("RentalServer", "RentalClient.Windows"),
            "RentalClient.Windows.exe");
        if (!System.IO.File.Exists(clientPath))
        {
            return new ActionResult(false, $"RentalClient not found at {clientPath}.");
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = clientPath,
            Arguments = "--maintenance",
            WorkingDirectory = System.IO.Path.GetDirectoryName(clientPath),
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal
        });
        return new ActionResult(true, "Opened the Slotify client in maintenance mode on the server PC.");
    }

    /// <summary>Rare safety action: LED off on the online coin acceptor. Customer time is not touched.</summary>
    public async Task<ActionResult> AcceptorLedOffAsync(CancellationToken ct)
    {
        var acceptor = _host.CurrentAcceptors.FirstOrDefault(a => a.IsOnline);
        if (acceptor is null) return new ActionResult(false, "The coin box is offline. LED off was not sent.");

        var pending = await _host.Claims.GetPendingForAcceptorAsync(acceptor.AcceptorId, ct);
        await _host.Mqtt.PublishLedAsync(
            acceptor.AcceptorId,
            new RentalShared.Mqtt.LedCommandMessage { State = "off", ClaimId = pending?.ClaimId ?? "manual-off" },
            ct);
        _host.ForgetActiveClaimForAcceptor(acceptor.AcceptorId);
        return new ActionResult(true, pending is null
            ? $"Turned the LED off on {acceptor.AcceptorId}."
            : $"Turned the LED off on {acceptor.AcceptorId}. The open claim still expires as usual.");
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
        new(false, $"Unknown unit {stationId}.");

    private static string TargetBlockReason(TransferCandidate c) =>
        !c.IsOnline ? "Offline"
        : c.HasActiveClaim ? "Inserting coins"
        : c.HasTime ? "Has time"
        : string.Empty;

    private static bool IsValidAmount(int seconds, out string error)
    {
        if (seconds <= 0)
        {
            error = "Enter a time greater than 0.";
            return false;
        }

        if (seconds > MaxSecondsPerAction)
        {
            error = "Up to 24 hours per click.";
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
