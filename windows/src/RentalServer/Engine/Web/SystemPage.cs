using System.Diagnostics;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static RentalServer.Engine.ServerEnvironment;

namespace RentalServer.Engine.Web;

public sealed record BackupItem(string Name, string CreatedLocal, long SizeBytes);

/// <summary>"Backup &amp; updates" page: backup status/list/run, update check/install.</summary>
internal static class SystemPage
{
    private static int _installing;

    public static void Map(IEndpointRouteBuilder app, ServerHost host, System.Text.Json.JsonSerializerOptions json)
    {
        app.MapGet("/api/backups", () => Results.Json(new
        {
            running = host.IsBackingUp,
            last = host.LastBackupText,
            folder = host.BackupOptions.BackupRootPath,
            items = ListBackups(host.BackupOptions.BackupRootPath)
        }, json));

        app.MapPost("/api/backups", async (CancellationToken ct) =>
        {
            var report = await host.RunBackupAsync("manual", ct);
            var (ok, message) = report.State switch
            {
                BackupState.Completed => (true, "Backup finished."),
                BackupState.Busy => (false, "A backup is already running."),
                BackupState.Failed => (false, $"Backup failed: {report.Error}"),
                _ => (false, "Backup didn't finish.")
            };
            return Results.Json(new ActionResult(ok, message), json);
        });

        // Opens Explorer on the server PC. Panel is loopback-only, so the
        // person clicking is sitting at that PC.
        app.MapPost("/api/backups/open-folder", () =>
        {
            try
            {
                Directory.CreateDirectory(host.BackupOptions.BackupRootPath);
                Process.Start(new ProcessStartInfo { FileName = host.BackupOptions.BackupRootPath, UseShellExecute = true });
                return Results.Json(new ActionResult(true, "Opened the backup folder."), json);
            }
            catch (Exception ex)
            {
                return Results.Json(new ActionResult(false, $"Couldn't open the folder: {ex.Message}"), json);
            }
        });

        app.MapGet("/api/update", async (CancellationToken ct) =>
        {
            var check = await new ServerUpdater(host).CheckAsync(ct);
            return Results.Json(new
            {
                state = check.State.ToString(),
                current = check.CurrentVersion,
                available = check.AvailableVersion,
                sizeMb = check.SizeBytes / 1024 / 1024,
                active = check.ActiveStations
            }, json);
        });

        app.MapPost("/api/update", async (CancellationToken ct) =>
        {
            if (Interlocked.Exchange(ref _installing, 1) == 1)
            {
                return Results.Json(new ActionResult(false, "An update is already installing."), json);
            }

            try
            {
                var updater = new ServerUpdater(host);
                var check = await updater.CheckAsync(ct);
                if (check.State != UpdateCheckState.Available || check.Manifest is null)
                {
                    return Results.Json(new ActionResult(false, $"No new update (installed: {check.CurrentVersion})."), json);
                }

                var staged = await updater.DownloadAndStageAsync(check.Manifest, ct);
                if (staged.Result == StageResult.HashMismatch)
                {
                    return Results.Json(new ActionResult(false, "The download is damaged (SHA-256 mismatch). It was not installed."), json);
                }

                // On a UAC-on PC Windows asks for permission on the server
                // PC's screen; the page tells the operator to click Yes.
                if (!ServerUpdater.LaunchSwap(staged))
                {
                    return Results.Json(new ActionResult(false,
                        "Update cancelled. It needs admin rights: click again and choose Yes on the Windows prompt."), json);
                }

                host.RequestRestartForUpdate();
                return Results.Json(new ActionResult(true,
                    $"Installing v{check.AvailableVersion}. The server will restart; this page comes back after."), json);
            }
            finally
            {
                Interlocked.Exchange(ref _installing, 0);
            }
        });
    }

    private static IReadOnlyList<BackupItem> ListBackups(string root)
    {
        if (!Directory.Exists(root))
        {
            return Array.Empty<BackupItem>();
        }

        return Directory.EnumerateDirectories(root, "backup-*", SearchOption.TopDirectoryOnly)
            .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
            .Select(d => new DirectoryInfo(d))
            .OrderByDescending(d => d.CreationTimeUtc)
            .Take(14)
            .Select(d => new BackupItem(
                d.Name,
                d.CreationTime.ToString("yyyy-MM-dd HH:mm"),
                d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)))
            .ToList();
    }
}
