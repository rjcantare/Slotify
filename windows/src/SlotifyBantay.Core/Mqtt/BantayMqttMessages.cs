using System.Globalization;
using System.Text.Json;
using RentalShared.Mqtt;

namespace SlotifyBantay.Core.Mqtt;

/// <summary>Something Bantay heard on MQTT. <paramref name="Retained"/> = delivered from the broker's
/// retained store on subscribe (state from before Bantay was listening), not a live change.</summary>
public abstract record MqttSignal(DateTimeOffset ReceivedAt, bool Retained);

public sealed record StationStatusSignal(string StationId, bool Online, DateTimeOffset ReceivedAt, bool Retained)
    : MqttSignal(ReceivedAt, Retained);

/// <param name="UpdatedAt">Server's anchor for <paramref name="RemainingSec"/>; null if missing or unparseable.</param>
public sealed record SessionSignal(
    string StationId, bool Locked, int RemainingSec, DateTimeOffset? UpdatedAt, DateTimeOffset ReceivedAt, bool Retained)
    : MqttSignal(ReceivedAt, Retained)
{
    /// <summary>Slotify publishes only on changes; while unlocked the time keeps running from UpdatedAt.</summary>
    public int LiveRemaining(DateTimeOffset now)
    {
        if (Locked) return Math.Max(0, RemainingSec); // paused: not counting down
        if (RemainingSec <= 0) return 0;
        var anchor = UpdatedAt ?? ReceivedAt;
        var elapsed = (long)Math.Floor((now - anchor).TotalSeconds);
        return elapsed <= 0 ? RemainingSec : (int)Math.Max(0, RemainingSec - elapsed);
    }

    public bool IsPaidAndRunning(DateTimeOffset now) => !Locked && LiveRemaining(now) > 0;
}

public sealed record AcceptorStatusSignal(string AcceptorId, bool Online, DateTimeOffset ReceivedAt, bool Retained)
    : MqttSignal(ReceivedAt, Retained);

/// <summary>
/// Parses the three topics Bantay listens to, using Slotify's own message records
/// (RentalShared) so field names stay in one place. Never throws: anything unexpected is ignored.
/// </summary>
public static class BantayMqttMessages
{
    private const string StationPrefix = "rental/station/";
    private const string SessionSuffix = "/session";

    public static readonly IReadOnlyList<string> Topics =
    [
        MqttTopics.StationStatusWildcard,
        StationPrefix + "+" + SessionSuffix,
        MqttTopics.CoinAcceptorStatusWildcard,
    ];

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static MqttSignal? Parse(string topic, string payload, bool retained, DateTimeOffset receivedAt)
    {
        try
        {
            if (MqttTopics.TryGetStationIdFromStatusTopic(topic, out var stationId))
            {
                var m = Deserialize<StationStatusMessage>(payload);
                if (m is null || !SameDevice(m.DeviceId, stationId)) return null;
                return new StationStatusSignal(stationId, m.Online, receivedAt, retained);
            }

            if (TryGetStationIdFromSessionTopic(topic, out stationId))
            {
                if (string.IsNullOrWhiteSpace(payload))
                {
                    // Retained message cleared: no session for this station.
                    return new SessionSignal(stationId, true, 0, null, receivedAt, retained);
                }

                var m = Deserialize<SessionMessage>(payload);
                if (m is null) return null;
                return new SessionSignal(stationId, m.Locked, Math.Max(0, m.RemainingSec), ParseTs(m.UpdatedAt), receivedAt, retained);
            }

            if (MqttTopics.TryGetAcceptorIdFromStatusTopic(topic, out var acceptorId))
            {
                var m = Deserialize<AcceptorStatusMessage>(payload);
                if (m is null || !SameDevice(m.DeviceId, acceptorId)) return null;
                return new AcceptorStatusSignal(acceptorId, m.Online, receivedAt, retained);
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static T? Deserialize<T>(string payload) where T : class =>
        string.IsNullOrWhiteSpace(payload) ? null : JsonSerializer.Deserialize<T>(payload, Json);

    // Same rule as Slotify's StationRegistry: a payload naming a different device is ignored.
    private static bool SameDevice(string? deviceId, string topicId) =>
        string.IsNullOrWhiteSpace(deviceId) || string.Equals(deviceId, topicId, StringComparison.OrdinalIgnoreCase);

    private static bool TryGetStationIdFromSessionTopic(string topic, out string stationId)
    {
        stationId = "";
        if (!topic.StartsWith(StationPrefix, StringComparison.Ordinal) || !topic.EndsWith(SessionSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        var len = topic.Length - StationPrefix.Length - SessionSuffix.Length;
        if (len <= 0) return false;
        stationId = topic.Substring(StationPrefix.Length, len);
        return !stationId.Contains('/');
    }

    private static DateTimeOffset? ParseTs(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
}
