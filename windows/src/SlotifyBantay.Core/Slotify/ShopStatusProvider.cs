using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SlotifyBantay.Core.Commands;

namespace SlotifyBantay.Core.Slotify;

public interface IServerProcessProbe
{
    bool IsRunning();
}

/// <summary>Spec §2: "is the Slotify server running?" = does a RentalServer process exist.</summary>
public sealed class ServerProcessProbe(string processName = ServerProcessProbe.DefaultProcessName) : IServerProcessProbe
{
    public const string DefaultProcessName = "RentalServer";

    public bool IsRunning()
    {
        var processes = Process.GetProcessesByName(processName);
        try { return processes.Length > 0; }
        finally { foreach (var p in processes) p.Dispose(); }
    }
}

/// <summary>
/// /status: schema guard → read-only rental.db snapshot (names, coins) → live MQTT overlay
/// (online, time left, coin box) when connected → text. With MQTT down it says so and uses the DB.
/// </summary>
public sealed class ShopStatusProvider(
    string rentalDbPath, TimeProvider clock, IServerProcessProbe probe,
    Live.ShopState? live = null, Func<bool>? mqttConnected = null) : IStatusProvider
{
    public const string MqttDownNote =
        "⚠️ Hindi konektado ang Bantay sa MQTT broker, kaya galing sa database ang status (baka luma).";

    public async Task<string> BuildStatusAsync(CancellationToken ct = default)
    {
        var schema = await SchemaGuard.CheckAsync(rentalDbPath, ct);
        ShopDbSnapshot? snapshot = null;
        if (schema.IsCompatible)
        {
            try
            {
                snapshot = await new RentalDbReader(rentalDbPath, clock).ReadSnapshotAsync(ct);
            }
            catch (SqliteException)
            {
                // Busy during a Slotify backup/restore, etc. The formatter says "subukan ulit".
            }
        }

        string? note = null;
        if (live is not null && mqttConnected is not null)
        {
            if (mqttConnected())
            {
                if (snapshot is not null) snapshot = Live.ShopState.Overlay(snapshot, live, clock.GetUtcNow());
            }
            else
            {
                note = MqttDownNote;
            }
        }

        return StatusFormatter.Format(new StatusInput(
            clock.GetUtcNow(), clock.LocalTimeZone, schema, snapshot, probe.IsRunning(), note));
    }
}
