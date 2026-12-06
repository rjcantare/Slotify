using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MQTTnet;
using RentalShared.Updates;
using static RentalServer.Engine.ServerEnvironment;

namespace RentalServer.Engine;

public enum UpdateCheckState { NoManifest, NoServerUpdate, UpToDate, Available }

public sealed record ActivePaidStation(string StationId, int RemainingSeconds);

public sealed record UpdateCheck(
    UpdateCheckState State,
    string CurrentVersion,
    string? AvailableVersion,
    long SizeBytes,
    IReadOnlyList<ActivePaidStation> ActiveStations,
    UpdateManifest? Manifest);

public enum StageResult { Staged, HashMismatch }

/// <param name="Elevate">True when the exe folder isn't writable: the swap must run elevated (UAC prompt).</param>
public sealed record StagedUpdate(StageResult Result, string ExePath, string NewExePath, bool Elevate, string? Detail = null);

/// <summary>
/// The server's self-update (S50a + v1.3.4 UAC fix), without UI: read the
/// retained manifest, download and verify the exe, stage it next to the exe or
/// in %ProgramData%\RentalSystem\updates when Program Files isn't writable,
/// then hand over to App.LaunchSwapBatch. The window and the web panel both use
/// it; each shows its own prompts. Only RentalServer.exe is replaced.
/// </summary>
public sealed class ServerUpdater
{
    private readonly ServerHost _host;

    public ServerUpdater(ServerHost host)
    {
        _host = host;
    }

    public async Task<UpdateCheck> CheckAsync(CancellationToken ct)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        var options = new MqttClientOptionsBuilder()
            .WithTcpServer(_host.MqttConfig.Host, _host.MqttConfig.Port)
            .Build();
        await client.ConnectAsync(options, ct);

        var received = new TaskCompletionSource<string?>();
        client.ApplicationMessageReceivedAsync += args =>
        {
            received.TrySetResult(Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()));
            return Task.CompletedTask;
        };

        await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder().WithTopicFilter(UpdateManifest.MqttTopic).Build(), ct);

        var timeout = Task.Delay(3000, ct);
        var winner = await Task.WhenAny(received.Task, timeout);
        await client.DisconnectAsync();

        var current = GetRunningVersionDisplay();
        if (winner == timeout)
        {
            return new UpdateCheck(UpdateCheckState.NoManifest, current, null, 0, Array.Empty<ActivePaidStation>(), null);
        }

        var manifest = JsonSerializer.Deserialize<UpdateManifest>(received.Task.Result!,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (manifest?.Server is null)
        {
            return new UpdateCheck(UpdateCheckState.NoServerUpdate, current, null, 0, Array.Empty<ActivePaidStation>(), manifest);
        }

        // FileVersion of the running exe (stamped at publish), not the assembly
        // version, or an applied update would keep offering itself.
        var (currentVersion, publishedIsNewer) = CompareWithRunningVersion(manifest.Server.Version);
        return new UpdateCheck(
            publishedIsNewer ? UpdateCheckState.Available : UpdateCheckState.UpToDate,
            currentVersion,
            manifest.Server.Version,
            manifest.Server.SizeBytes,
            ActivePaidStations(),
            manifest);
    }

    /// <summary>Downloads, verifies (SHA-256) and writes the new exe where the swap script expects it.</summary>
    public async Task<StagedUpdate> DownloadAndStageAsync(UpdateManifest manifest, CancellationToken ct)
    {
        var server = manifest.Server ?? throw new InvalidOperationException("No server update in manifest.");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var bytes = await http.GetByteArrayAsync(server.Url, ct);

        var exePath = Environment.ProcessPath!;
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(actualHash, server.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return new StagedUpdate(StageResult.HashMismatch, exePath, string.Empty, false,
                $"Expected: {server.Sha256[..16]}...\nGot: {actualHash[..16]}...");
        }

        var newExePath = Path.ChangeExtension(exePath, ".exe.new");
        try
        {
            await File.WriteAllBytesAsync(newExePath, bytes, ct);
            return new StagedUpdate(StageResult.Staged, exePath, newExePath, false);
        }
        catch (UnauthorizedAccessException)
        {
            // v1.3.4: Program Files isn't writable for the normal (unelevated)
            // startup task. Stage in ProgramData and run the swap elevated.
            var staging = App.UpdateStagingDirectory();
            Directory.CreateDirectory(staging);
            newExePath = Path.Combine(staging, "RentalServer.exe.new");
            await File.WriteAllBytesAsync(newExePath, bytes, ct);
            return new StagedUpdate(StageResult.Staged, exePath, newExePath, true);
        }
    }

    /// <summary>
    /// Starts the swap script. False when the operator said No to the UAC
    /// prompt; the staged file is removed then. On true the caller must shut
    /// the app down so the script can replace the exe.
    /// </summary>
    public static bool LaunchSwap(StagedUpdate staged)
    {
        if (App.LaunchSwapBatch(staged.ExePath, staged.NewExePath, staged.Elevate))
        {
            return true;
        }

        try { File.Delete(staged.NewExePath); } catch { /* best-effort */ }
        return false;
    }

    private IReadOnlyList<ActivePaidStation> ActivePaidStations() =>
        _host.CurrentStations
            .Select(s => new ActivePaidStation(s.StationId, _host.Sessions.GetLiveRemainingSeconds(s.StationId) ?? 0))
            .Where(s => s.RemainingSeconds > 0)
            .ToList();
}
