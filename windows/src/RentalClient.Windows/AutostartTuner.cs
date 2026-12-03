using System.Diagnostics;

namespace RentalClient.Windows;

/// <summary>
/// Keeps the RentalClient logon scheduled-task launch delay short so the kiosk
/// lock appears quickly after boot. The S38 installer registered the task with a
/// 20 s AtLogOn delay (later 5 s); the Windows OTA only swaps the EXE and never re-runs the
/// installer (see App.TryApplyPendingUpdate), so already-deployed PCs keep the
/// old delay until something fixes the task itself. This self-heals it to 0 s
/// (v1.3.4) on launch: the next boot starts the kiosk with no delay. On a
/// diskless PC the fix only sticks once it runs in the image's update mode.
///
/// Best-effort by design: a missing task, insufficient rights, or PowerShell
/// being unavailable are all swallowed so it can never delay or crash the kiosk.
/// Modifying the installer-created task needs admin rights; the iCafe8 rental
/// user is an admin. Runs on a background thread so it never blocks the UI.
/// </summary>
internal static class AutostartTuner
{
    // One read-modify-write: only rewrites when the current delay is > 0 s,
    // so steady-state boots are a no-op. Uses the ScheduledTasks module —
    // the same mechanism client-install-autostart.cmd uses to register the task.
    private const string PatchScript =
        "$ErrorActionPreference='Stop';" +
        "$t = Get-ScheduledTask -TaskName 'RentalClient';" +
        "$d = $t.Triggers[0].Delay;" +
        "$needs = $false;" +
        "if ($d) { try { if ([System.Xml.XmlConvert]::ToTimeSpan($d).TotalSeconds -gt 0) { $needs = $true } } catch { $needs = $true } };" +
        "if ($needs) { $t.Triggers[0].Delay = 'PT0S'; $t | Set-ScheduledTask | Out-Null }";

    public static Task EnsureFastLogonDelayAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments =
                        "-NoProfile -NonInteractive -ExecutionPolicy Bypass " +
                        "-WindowStyle Hidden -Command \"" + PatchScript + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc is null) return;

                // Bounded wait: the kiosk never depends on this finishing.
                if (!proc.WaitForExit(15000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                }
            }
            catch
            {
                // Best-effort: autostart tuning must never affect the kiosk.
            }
        });
    }
}
