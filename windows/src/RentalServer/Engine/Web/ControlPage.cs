using System.Diagnostics;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RentalServer.Core.PhoneAccess;

namespace RentalServer.Engine.Web;

public sealed record IdsBody(List<string>? Ids, int Seconds = 0, string? Op = null);

/// <summary>
/// Remote control, several-unit actions and the Health page: the parts of the
/// old window that weren't on a page yet. All go through StationActions /
/// ServerHost, the same code the window uses.
/// </summary>
internal static class ControlPage
{
    public static void Map(IEndpointRouteBuilder app, ServerHost host, StationActions actions, System.Text.Json.JsonSerializerOptions json)
    {
        IReadOnlyList<string> Ids(IdsBody b) => (b.Ids ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        IResult J(ActionResult r) => Results.Json(r, json);

        // Several units at once: op = add | remove | clear.
        app.MapPost("/api/units/batch", async (HttpContext http, IdsBody body, CancellationToken ct) =>
        {
            // Phones: add/remove need time rights, clear needs clear rights.
            if (!PhoneGate.Allows(http, PhoneAuthorizer.ForBatchOp(body.Op))) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return J(body.Op switch
            {
                "add" => await actions.AddTimeManyAsync(Ids(body), body.Seconds, ct),
                "remove" => await actions.RemoveTimeManyAsync(Ids(body), body.Seconds, ct),
                "clear" => await actions.ClearTimeManyAsync(Ids(body), ct),
                _ => new ActionResult(false, "Unknown action.")
            });
        }).WithMetadata(new PhoneAllowed(PhoneNeed.View));

        // op = restart | reboot | shutdown
        app.MapPost("/api/units/command", async (HttpContext http, IdsBody body, CancellationToken ct) =>
        {
            // Phones: restart vs reboot/shut down are separate permissions.
            if (!PhoneGate.Allows(http, PhoneAuthorizer.ForCommandOp(body.Op))) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return J(body.Op switch
            {
                "restart" => await actions.RestartClientAsync(Ids(body), ct),
                "reboot" => await actions.RebootPcAsync(Ids(body), ct),
                "shutdown" => await actions.ShutdownPcAsync(Ids(body), ct),
                _ => new ActionResult(false, "Unknown command.")
            });
        }).WithMetadata(new PhoneAllowed(PhoneNeed.View));

        app.MapPost("/api/units/shutdown-idle", async (CancellationToken ct) => J(await actions.ShutdownIdlePcsAsync(ct)))
            .WithMetadata(new PhoneAllowed(PhoneNeed.PowerPc));
        app.MapPost("/api/units/remove-offline", async (IdsBody body, CancellationToken ct) => J(await actions.RemoveOfflineAsync(Ids(body), ct)));
        app.MapPost("/api/units/{id}/open-admin", async (string id, CancellationToken ct) => J(await actions.OpenAsAdminAsync(id, ct)));
        app.MapPost("/api/acceptor/led-off", async (CancellationToken ct) => J(await actions.AcceptorLedOffAsync(ct)));

        app.MapPost("/api/reconnect", async () =>
        {
            await host.ConnectAsync();
            return J(host.Mqtt.IsConnected
                ? new ActionResult(true, "Reconnected to the broker.")
                : new ActionResult(false, "Still can't connect to the broker. See Check Setup."));
        });

        app.MapGet("/api/health", async (CancellationToken ct) =>
        {
            var acceptors = await host.Acceptors.GetAllAsync(ct);
            var stations = await host.Stations.GetAllAsync(ct);
            var db = new FileInfo(host.DatabasePath);
            return Results.Json(new
            {
                brokerConnected = host.Mqtt.IsConnected,
                acceptors = acceptors.Select(a => new { a.AcceptorId, a.IsOnline, a.FirmwareVersion, a.LastRssi }),
                database = db.Exists ? new { sizeMb = Math.Round(db.Length / 1048576.0, 1), wal = File.Exists(host.DatabasePath + "-wal") } : null,
                pendingCredits = await host.PendingCredits.CountAsync(ct),
                idlePcs = actions.IdlePcIds().Count,
                stations = stations.Select(s =>
                {
                    var remaining = host.Sessions.GetLiveRemainingSeconds(s.StationId);
                    return new
                    {
                        s.StationId,
                        s.DeviceType,
                        s.IsOnline,
                        appVersion = s.AppVersion ?? "?",
                        state = remaining switch { null => "none", <= 0 => "locked", _ => "active" },
                        remaining
                    };
                })
            }, json);
        });

        // Builds the diagnostics zip next to the database and shows it in
        // Explorer on the server PC (the panel is loopback-only for now).
        app.MapPost("/api/diagnostics", async (CancellationToken ct) =>
        {
            try
            {
                var zip = await Diagnostics.ExportAsync(host, ct);
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"") { UseShellExecute = true }); }
                catch { /* the path is in the message anyway */ }
                return J(new ActionResult(true, $"Exported: {zip}"));
            }
            catch (Exception ex)
            {
                return J(new ActionResult(false, $"Export failed: {ex.Message}"));
            }
        });
    }
}
