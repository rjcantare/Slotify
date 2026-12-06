using System.IO;
using System.IO.Compression;
using System.Text;
using RentalServer.Core.EventLog;

namespace RentalServer.Engine;

/// <summary>
/// "Export Diagnostics" (Health), shared by the window and the web panel:
/// a zip next to the database with a copy of rental.db, the last 500 events
/// and a station list. Same contents as before the move.
/// </summary>
public static class Diagnostics
{
    public static async Task<string> ExportAsync(ServerHost host, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(host.DatabasePath)!;
        var ts = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        var zipPath = Path.Combine(dir, $"diagnostics-{ts}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);

        if (File.Exists(host.DatabasePath))
        {
            var tmp = Path.GetTempFileName();
            File.Copy(host.DatabasePath, tmp, overwrite: true);
            zip.CreateEntryFromFile(tmp, "rental.db");
            File.Delete(tmp);
        }

        var events = await host.EventLog.QueryAsync(new EventLogQuery { Limit = 500 }, ct);
        var eventCsv = new StringBuilder("ts,event_type,station_id,acceptor_id,amount_pesos,seconds_credited,payload\n");
        foreach (var ev in events)
        {
            eventCsv.AppendFormat(
                "{0},{1},{2},{3},{4},{5},\"{6}\"\n",
                ev.Ts, ev.EventType, ev.StationId ?? "", ev.AcceptorId ?? "",
                ev.AmountPesos?.ToString() ?? "", ev.SecondsCredited?.ToString() ?? "",
                ev.Payload.Replace("\"", "\"\""));
        }
        zip.CreateEntryFromString("event_log.csv", eventCsv.ToString());

        var sb = new StringBuilder();
        foreach (var s in await host.Stations.GetAllAsync(ct))
        {
            var remaining = host.Sessions.GetLiveRemainingSeconds(s.StationId);
            var state = remaining switch { null => "No session", <= 0 => "LOCKED", _ => "Active" };
            var left = remaining is null ? "—" : Hms(remaining.Value);
            sb.AppendLine($"{s.StationId}\t{s.DeviceType}\t{(s.IsOnline ? "Yes" : "No")}\t{s.AppVersion ?? "?"}\t{state}\t{left}");
        }
        zip.CreateEntryFromString("stations.tsv", sb.ToString());

        return zipPath;
    }

    private static string Hms(int totalSeconds)
    {
        var h = totalSeconds / 3600;
        var m = totalSeconds % 3600 / 60;
        var s = totalSeconds % 60;
        return $"{h:D2}:{m:D2}:{s:D2}";
    }
}
