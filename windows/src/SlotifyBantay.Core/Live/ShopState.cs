using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Slotify;

namespace SlotifyBantay.Core.Live;

public sealed record LiveStation(string StationId, bool? Online, SessionSignal? Session);

/// <summary>Latest MQTT-reported state per station and coin box. Thread-safe.</summary>
public sealed class ShopState
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LiveStation> _stations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _acceptors = new(StringComparer.OrdinalIgnoreCase);

    public void Apply(MqttSignal signal)
    {
        lock (_gate)
        {
            switch (signal)
            {
                case StationStatusSignal s:
                    _stations[s.StationId] = Get(s.StationId) with { Online = s.Online };
                    break;
                case SessionSignal s:
                    _stations[s.StationId] = Get(s.StationId) with { Session = s };
                    break;
                case AcceptorStatusSignal a:
                    _acceptors[a.AcceptorId] = a.Online;
                    break;
            }
        }
    }

    public LiveStation? GetStation(string stationId)
    {
        lock (_gate) return _stations.GetValueOrDefault(stationId);
    }

    /// <summary>Null until any coin box has reported; true if any known coin box is online.</summary>
    public bool? CoinBoxOnline
    {
        get
        {
            lock (_gate) return _acceptors.Count == 0 ? null : _acceptors.Values.Any(v => v);
        }
    }

    public IReadOnlyList<string> AcceptorIds
    {
        get
        {
            lock (_gate) return [.. _acceptors.Keys];
        }
    }

    /// <summary>
    /// Live online state and remaining time win over rental.db; names, the station list
    /// (hidden stations stay hidden) and coins still come from the DB.
    /// </summary>
    public static ShopDbSnapshot Overlay(ShopDbSnapshot db, ShopState live, DateTimeOffset now)
    {
        var stations = db.Stations.Select(s =>
        {
            var l = live.GetStation(s.StationId);
            if (l is null) return s;
            var merged = s with { IsOnline = l.Online ?? s.IsOnline };
            if (l.Session is { } session)
            {
                var remaining = session.LiveRemaining(now);
                merged = merged with { RemainingSec = remaining, IsRunning = !session.Locked && remaining > 0 };
            }

            return merged;
        }).ToList();

        return db with { Stations = stations, CoinBoxOnline = live.CoinBoxOnline ?? db.CoinBoxOnline };
    }

    private LiveStation Get(string id) => _stations.GetValueOrDefault(id) ?? new LiveStation(id, null, null);
}
