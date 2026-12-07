using RentalServer.Core.EventLog;
using static RentalServer.Engine.ServerEnvironment;

namespace RentalServer.Engine.Web;

/// <summary>Everything the web panel's dashboard shows, in one JSON object.</summary>
public sealed record PanelSnapshot(PanelServer Server, PanelKpis Kpis, IReadOnlyList<PanelUnit> Units, IReadOnlyList<ActivityItem> Activity, int IdlePcs);

public sealed record PanelServer(
    bool BrokerConnected,
    string Version,
    string? LanIp,
    string CoinBox,          // "online" | "offline" | "none"
    string? Backup,
    string? ClosesAt,        // "HH:mm" when closing time is on
    bool ClosedNow);

public sealed record PanelKpis(
    int SalesTodayPesos,
    int CoinDropsToday,
    string? LastCoinStation,
    string? LastCoinAtUtc,
    int Total,
    int InUse,
    int Free,
    int Offline,
    int LowTime);

public sealed record PanelUnit(
    string Id,
    string Name,
    string Type,             // "pc" | "tab" | "phn"
    string State,            // "use" | "low" | "coin" | "free" | "off"
    int? RemainingSeconds,
    string? AppVersion,
    string? LastSeenAtUtc,
    bool EndsAfterClosing);

/// <summary>
/// Builds <see cref="PanelSnapshot"/> from the host. Station state is read from
/// memory every call; today's coin totals hit the DB at most every 15 s.
/// </summary>
public sealed class PanelSnapshotBuilder
{
    /// <summary>Under this many seconds a running unit shows as "low".</summary>
    public const int LowTimeSeconds = 5 * 60;

    private static readonly TimeSpan CoinCacheTtl = TimeSpan.FromSeconds(15);

    private readonly ServerHost _host;
    private readonly SemaphoreSlim _coinGate = new(1, 1);
    private (DateTimeOffset At, int Pesos, int Drops, string? LastStation, string? LastAt) _coinCache;

    public PanelSnapshotBuilder(ServerHost host)
    {
        _host = host;
    }

    public async Task<PanelSnapshot> BuildAsync(CancellationToken cancellationToken)
    {
        var activeClaimStation = _host.ActiveClaimStationId;
        var units = _host.CurrentStations
            .Select(s =>
            {
                var remaining = _host.Sessions.GetLiveRemainingSeconds(s.StationId);
                return new PanelUnit(
                    s.StationId,
                    string.IsNullOrWhiteSpace(s.DisplayName) ? s.StationId : s.DisplayName!,
                    s.DeviceType,
                    StateOf(s.IsOnline,
                        s.IsOnline && string.Equals(s.StationId, activeClaimStation, StringComparison.Ordinal),
                        remaining),
                    remaining,
                    s.AppVersion,
                    s.LastSeenAt,
                    _host.ClosingTime.EndsAfterClosing(remaining));
            })
            .ToArray();

        var coins = await GetCoinTotalsAsync(cancellationToken);
        var acceptors = _host.CurrentAcceptors;

        return new PanelSnapshot(
            new PanelServer(
                _host.Mqtt.IsConnected,
                GetRunningVersionDisplay(),
                _host.AdvertisedIp,
                acceptors.Count == 0 ? "none" : acceptors.Any(a => a.IsOnline) ? "online" : "offline",
                _host.LastBackupText,
                _host.ClosingTime.Config.Enabled ? _host.ClosingTime.Config.Closing : null,
                RentalServer.Core.ClosingHours.ClosingTimeRules.IsClosed(_host.ClosingTime.Config, DateTime.Now)),
            new PanelKpis(
                coins.Pesos,
                coins.Drops,
                coins.LastStation,
                coins.LastAt,
                units.Length,
                units.Count(u => u.State is "use" or "low"),
                units.Count(u => u.State == "free"),
                units.Count(u => u.State == "off"),
                units.Count(u => u.State == "low")),
            units,
            _host.Activity.Latest(10),
            units.Count(u => u.Type == "pc" && u.State == "free"));
    }

    /// <summary>Same rules the dashboard colours use. Public for tests and reuse.</summary>
    public static string StateOf(bool isOnline, bool hasOpenClaim, int? remainingSeconds)
    {
        if (!isOnline) return "off";
        if (hasOpenClaim) return "coin";
        if (remainingSeconds is > 0 and <= LowTimeSeconds) return "low";
        if (remainingSeconds is > 0) return "use";
        return "free";
    }

    private async Task<(DateTimeOffset At, int Pesos, int Drops, string? LastStation, string? LastAt)> GetCoinTotalsAsync(
        CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow - _coinCache.At < CoinCacheTtl)
        {
            return _coinCache;
        }

        await _coinGate.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow - _coinCache.At < CoinCacheTtl)
            {
                return _coinCache;
            }

            // "Today" is the operator's local calendar day, like Coin History.
            var today = DateTime.Today;
            var startLocal = new DateTimeOffset(today, TimeZoneInfo.Local.GetUtcOffset(today));
            var rows = await _host.EventLog.QueryAsync(
                new EventLogQuery(
                    FromTs: FormatUtc(startLocal),
                    ToTs: FormatUtc(startLocal.AddDays(1)),
                    EventType: EventTypes.CoinCredit,
                    StationId: null),
                cancellationToken);

            var last = rows.OrderByDescending(r => r.Id).FirstOrDefault();
            _coinCache = (
                DateTimeOffset.UtcNow,
                rows.Sum(r => CoinAmounts.EffectiveAmountPesos(r) ?? 0),
                rows.Count,
                last?.StationId,
                last?.Ts);
            return _coinCache;
        }
        finally
        {
            _coinGate.Release();
        }
    }
}
