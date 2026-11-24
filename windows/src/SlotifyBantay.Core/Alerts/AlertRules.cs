using System.Globalization;
using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Mqtt;

namespace SlotifyBantay.Core.Alerts;

public enum AlertCode { A2, A3, A3Recovered, A4a, A4b, A4bRecovered }

/// <param name="DedupKey">Same key → sent at most once per dedup window (spec §4.2 noise control).</param>
/// <param name="Urgent">"Shop is down" alerts (A4a/A4b): week 3's mute and quiet hours never hold these.</param>
/// <param name="Subject">Station label for A2, used to combine several drops into one message.</param>
public sealed record Alert(
    AlertCode Code, string DedupKey, string Text, bool Urgent, DateTimeOffset OccurredAt,
    string? Subject = null, string? Detail = null);

public sealed record AlertTimings(TimeSpan StationGrace, TimeSpan CoinBoxOffline, TimeSpan ServerMissing)
{
    public static readonly AlertTimings Default = new(
        StationGrace: TimeSpan.FromSeconds(60),
        CoinBoxOffline: TimeSpan.FromMinutes(2),
        ServerMissing: TimeSpan.FromMinutes(2));
}

/// <summary>
/// Spec A2, A3, A4b as a pure state machine. Signals and an explicit "now" go in, alerts come
/// out; time only advances through <see cref="Tick"/>. Not thread-safe: the engine serializes calls.
/// </summary>
public sealed class AlertRules
{
    private readonly Func<string, string> _label;
    private readonly AlertTimings _t;

    private readonly Dictionary<string, bool> _stationOnline = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SessionSignal> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, (DateTimeOffset Since, int RemainingSec)> _pendingA2 = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, OutageState> _acceptors = new(StringComparer.OrdinalIgnoreCase);
    private OutageState _server = new(null, false);

    public AlertRules(Func<string, string> label, TimeZoneInfo zone, AlertTimings? timings = null)
    {
        _label = label;
        Zone = zone;
        _t = timings ?? AlertTimings.Default;
    }

    public TimeZoneInfo Zone { get; }

    public IReadOnlyList<Alert> Handle(MqttSignal signal, DateTimeOffset now)
    {
        switch (signal)
        {
            case SessionSignal s:
                _sessions[s.StationId] = s;
                return [];

            case StationStatusSignal s:
                _stationOnline[s.StationId] = s.Online;
                if (s.Online)
                {
                    _pendingA2.Remove(s.StationId); // reconnected within the grace period
                }
                else if (!s.Retained && !_pendingA2.ContainsKey(s.StationId) &&
                         _sessions.TryGetValue(s.StationId, out var session) && session.IsPaidAndRunning(now))
                {
                    // Capture time left NOW: Slotify keeps the session running while the PC is gone.
                    _pendingA2[s.StationId] = (now, session.LiveRemaining(now));
                }

                return [];

            case AcceptorStatusSignal a:
                return AcceptorChanged(a, now);

            default:
                return [];
        }
    }

    /// <summary>Called on every RentalServer process poll (every 30 s).</summary>
    public IReadOnlyList<Alert> ServerProcess(bool running, DateTimeOffset now)
    {
        if (!running)
        {
            if (_server.Since is null) _server = new OutageState(now, false);
            return [];
        }

        var was = _server;
        _server = new OutageState(null, false);
        return was is { Alerted: true, Since: { } since }
            ? [new Alert(AlertCode.A4bRecovered, "A4b-ok",
                $"✅ Tumatakbo na ulit ang Slotify server app (patay ng {Minutes(now - since)}).", true, now)]
            : [];
    }

    public IReadOnlyList<Alert> Tick(DateTimeOffset now)
    {
        var alerts = new List<Alert>();

        foreach (var (stationId, pending) in _pendingA2.ToList())
        {
            if (now - pending.Since < _t.StationGrace) continue;
            _pendingA2.Remove(stationId);
            if (_stationOnline.GetValueOrDefault(stationId)) continue;

            var label = _label(stationId);
            var left = Minutes(TimeSpan.FromSeconds(pending.RemainingSec));
            alerts.Add(new Alert(AlertCode.A2, $"A2:{stationId}",
                $"⚠️ {label} nag-offline habang may {left} pa. Na-unplug, na-kill ang client, o nawalan ng kuryente?",
                Urgent: false, now, Subject: label, Detail: left));
        }

        foreach (var (id, state) in _acceptors.ToList())
        {
            if (state is { Alerted: false, Since: { } since } && now - since >= _t.CoinBoxOffline)
            {
                _acceptors[id] = state with { Alerted = true };
                alerts.Add(new Alert(AlertCode.A3, $"A3:{id}",
                    $"⚠️ Offline ang {CoinBoxName(id)}. Hindi makakapaghulog ang customers.", false, now));
            }
        }

        if (_server is { Alerted: false, Since: { } down } && now - down >= _t.ServerMissing)
        {
            _server = _server with { Alerted = true };
            alerts.Add(new Alert(AlertCode.A4b, "A4b",
                "🛑 Hindi tumatakbo ang Slotify server app. Walang makakapag-hulog.", true, now));
        }

        return alerts;
    }

    private IReadOnlyList<Alert> AcceptorChanged(AcceptorStatusSignal a, DateTimeOffset now)
    {
        var state = _acceptors.GetValueOrDefault(a.AcceptorId) ?? new OutageState(null, false);
        if (!a.Online)
        {
            // Retained offline counts too: "customers can't pay" matters even if it began before Bantay.
            if (state.Since is null) _acceptors[a.AcceptorId] = new OutageState(now, false);
            else _acceptors[a.AcceptorId] = state;
            return [];
        }

        _acceptors[a.AcceptorId] = new OutageState(null, false);
        return state is { Alerted: true, Since: { } since }
            ? [new Alert(AlertCode.A3Recovered, $"A3-ok:{a.AcceptorId}",
                $"✅ Online na ulit ang {CoinBoxName(a.AcceptorId)} (offline ng {Minutes(now - since)}).", false, now)]
            : [];
    }

    private string CoinBoxName(string id) => _acceptors.Count > 1 ? $"coin box ({id})" : "coin box";

    /// <summary>"14 min", "1 oras", "2 oras 5 min". Rounded, never below 1 min.</summary>
    public static string Minutes(TimeSpan span)
    {
        var total = (int)Math.Max(1, Math.Round(span.TotalMinutes, MidpointRounding.AwayFromZero));
        var hours = total / 60;
        var mins = total % 60;
        if (hours == 0) return string.Create(CultureInfo.InvariantCulture, $"{mins} min");
        return mins == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours} oras")
            : string.Create(CultureInfo.InvariantCulture, $"{hours} oras {mins} min");
    }

    private sealed record OutageState(DateTimeOffset? Since, bool Alerted);
}

/// <summary>
/// A4a: compares the last heartbeat with now and with Windows' boot time. Booted after the last
/// heartbeat → the PC itself was off (brownout?). Otherwise the PC slept or Bantay was closed.
/// </summary>
public static class PowerGapRule
{
    public static readonly TimeSpan Threshold = TimeSpan.FromMinutes(2);

    public static Alert? Evaluate(DateTimeOffset? lastAliveAt, DateTimeOffset bootedAt, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (lastAliveAt is not { } last) return null; // first run: nothing to compare

        if (bootedAt > last)
        {
            if (bootedAt - last < Threshold) return null;
            return new Alert(AlertCode.A4a, GapKey(last),
                $"🔌 Naka-off ang server PC mula {When(last, bootedAt, zone)} hanggang {Text.LocalTime(bootedAt, zone)} ({AlertRules.Minutes(bootedAt - last)}). Brownout?",
                true, now);
        }

        if (now - last < Threshold) return null;
        return new Alert(AlertCode.A4a, GapKey(last),
            $"⏸ Hindi nakabantay ang Bantay mula {When(last, now, zone)} hanggang {Text.LocalTime(now, zone)} ({AlertRules.Minutes(now - last)}). Naka-sleep ang PC o sarado ang Bantay.",
            true, now);
    }

    // A gap is a one-off event, not a repeating state: key it by when it began so two separate
    // gaps (off at noon, asleep at 3 PM) are both reported, but a re-check of the same gap is not.
    private static string GapKey(DateTimeOffset lastAlive) =>
        "A4a:" + lastAlive.UtcDateTime.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture);

    /// <summary>Start time, with "kahapon" or the date when it isn't the same local day as the end.</summary>
    private static string When(DateTimeOffset start, DateTimeOffset end, TimeZoneInfo zone)
    {
        var s = TimeZoneInfo.ConvertTime(start, zone);
        var e = TimeZoneInfo.ConvertTime(end, zone);
        var time = Text.LocalTime(start, zone);
        if (s.Date == e.Date) return time;
        if (s.Date == e.Date.AddDays(-1)) return "kahapon " + time;
        return s.ToString("MMM d", CultureInfo.InvariantCulture) + " " + time;
    }
}
