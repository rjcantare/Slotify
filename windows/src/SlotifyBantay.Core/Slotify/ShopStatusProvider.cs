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
/// /status for week 1: schema guard → read-only snapshot of rental.db → text.
/// Week 2 swaps the station/session part for live MQTT state.
/// </summary>
public sealed class ShopStatusProvider(string rentalDbPath, TimeProvider clock, IServerProcessProbe probe) : IStatusProvider
{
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

        return StatusFormatter.Format(new StatusInput(clock.GetUtcNow(), clock.LocalTimeZone, schema, snapshot, probe.IsRunning()));
    }
}
