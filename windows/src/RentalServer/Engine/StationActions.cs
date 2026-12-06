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

    // ---------- Several units at once (the window's Ctrl-click) ----------

    public Task<ActionResult> AddTimeManyAsync(IReadOnlyList<string> ids, int seconds, CancellationToken ct) =>
        ManyAsync(ids, id => AddTimeAsync(id, seconds, ct), $"Dagdag {Duration(seconds)}");

    public Task<ActionResult> RemoveTimeManyAsync(IReadOnlyList<string> ids, int seconds, CancellationToken ct) =>
        ManyAsync(ids, id => RemoveTimeAsync(id, seconds, ct), $"Bawas {Duration(seconds)}");

    public Task<ActionResult> ClearTimeManyAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        ManyAsync(ids, id => ClearTimeAsync(id, ct), "I-clear ang oras");

    private static async Task<ActionResult> ManyAsync(IReadOnlyList<string> ids, Func<string, Task<ActionResult>> one, string label)
    {
        if (ids.Count == 0) return new ActionResult(false, "Walang napiling unit.");
        if (ids.Count == 1) return await one(ids[0]);

        var done = new List<string>();
        var skipped = new List<string>();
        foreach (var id in ids)
        {
            var r = await one(id);
            (r.Ok ? done : skipped).Add(id);
        }

        return new ActionResult(done.Count > 0,
            $"{label}: {done.Count} unit" + (done.Count > 0 ? $" ({string.Join(", ", done)})" : string.Empty) +
            (skipped.Count > 0 ? $". Hindi nagawa sa: {string.Join(", ", skipped)}." : "."));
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
            ? Task.FromResult(new ActionResult(false, "Walang naka-lock na PC na online."))
            : CommandAsync(idle, pcOnly: true, "Shut Down Idle PCs",
                (id, t) => _host.AdminCommands.ShutdownPcAsync(id, "operator shutdown idle pcs", t), ct);
    }

    /// <summary>Online PCs with no time: the ones "Patayin ang idle PCs" would shut down.</summary>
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
            return new ActionResult(false, "Wala na ang unit sa listahan.");
        }

        if (stations.Any(s => !s!.IsOnline))
        {
            return new ActionResult(false, $"{label}: may offline sa napili. Online lang ang puwede.");
        }

        if (pcOnly && stations.Any(s => !Same(s!.DeviceType, "pc")))
        {
            return new ActionResult(false, $"{label}: para lang sa Windows PC.");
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
            $"{label}: naipadala sa {string.Join(", ", sent)}." +
            (skipped.Count > 0 ? $" Hindi naipadala: {string.Join(", ", skipped)}." : string.Empty) +
            (sent.Count > 0 ? " Hinihintay ang sagot ng unit…" : string.Empty));
    }

    // ---------- Other unit actions ----------

    /// <summary>Hides offline units from the list. Their sessions and coin history are kept.</summary>
    public async Task<ActionResult> RemoveOfflineAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var stations = ids.Select(Find).Where(s => s is not null).ToList();
        if (stations.Count == 0) return new ActionResult(false, "Walang napiling unit.");
        var online = stations.Where(s => s!.IsOnline).Select(s => s!.StationId).ToList();
        if (online.Count > 0) return new ActionResult(false, $"Online pa: {string.Join(", ", online)}. Offline lang ang puwedeng alisin.");

        var removed = 0;
        foreach (var s in stations)
        {
            removed += await _host.Stations.HideOfflineAsync(s!.StationId, ct);
        }

        await _host.StationRegistry.RefreshAsync(ct);
        return removed == 0
            ? new ActionResult(false, "Walang naalis.")
            : new ActionResult(true, $"Naalis ang {removed} offline na unit sa listahan. Naiwan ang history nila.");
    }

    /// <summary>
    /// Opens maintenance on a tablet (MQTT admin-open). For a PC this starts
    /// the client on THIS server PC with --maintenance, like the window does.
    /// </summary>
    public async Task<ActionResult> OpenAsAdminAsync(string stationId, CancellationToken ct)
    {
        if (Find(stationId) is not { } station) return Unknown(stationId);
        if (!station.IsOnline) return new ActionResult(false, $"Offline ang {station.StationId}.");

        if (Same(station.DeviceType, "tab"))
        {
            if (!_host.Mqtt.IsConnected) return new ActionResult(false, "Hindi naka-connect ang broker.");
            var message = new MQTTnet.MqttApplicationMessageBuilder()
                .WithTopic(RentalShared.Mqtt.MqttTopics.StationAdminOpen(station.StationId))
                .WithPayload("{}")
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .WithRetainFlag(false)
                .Build();
            await _host.Mqtt.PublishRawAsync(message);
            return new ActionResult(true, $"Binuksan ang maintenance sa {station.StationId}.");
        }

        var clientPath = System.IO.Path.Combine(
            AppContext.BaseDirectory.Replace("RentalServer", "RentalClient.Windows"),
            "RentalClient.Windows.exe");
        if (!System.IO.File.Exists(clientPath))
        {
            return new ActionResult(false, $"Walang RentalClient sa {clientPath}.");
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = clientPath,
            Arguments = "--maintenance",
            WorkingDirectory = System.IO.Path.GetDirectoryName(clientPath),
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal
        });
        return new ActionResult(true, "Binuksan ang Slotify client sa maintenance mode sa server PC.");
    }

    /// <summary>Rare safety action: LED off on the online coin acceptor. Customer time is not touched.</summary>
    public async Task<ActionResult> AcceptorLedOffAsync(CancellationToken ct)
    {
        var acceptor = _host.CurrentAcceptors.FirstOrDefault(a => a.IsOnline);
        if (acceptor is null) return new ActionResult(false, "Offline ang coin box. Hindi naipadala ang LED off.");

        var pending = await _host.Claims.GetPendingForAcceptorAsync(acceptor.AcceptorId, ct);
        await _host.Mqtt.PublishLedAsync(
            acceptor.AcceptorId,
            new RentalShared.Mqtt.LedCommandMessage { State = "off", ClaimId = pending?.ClaimId ?? "manual-off" },
            ct);
        _host.ForgetActiveClaimForAcceptor(acceptor.AcceptorId);
        return new ActionResult(true, pending is null
            ? $"Pinatay ang LED ng {acceptor.AcceptorId}."
            : $"Pinatay ang LED ng {acceptor.AcceptorId}. Mag-e-expire pa rin ang bukas na claim gaya ng dati.");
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
