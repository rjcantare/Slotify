using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RentalServer.Core.Acceptors;
using RentalServer.Core.Claims;
using RentalServer.Core.ClosingHours;
using RentalShared.Mqtt;

namespace RentalServer.Engine;

/// <summary>
/// Closing-time enforcement on the server (owner request, 2026-12-07):
/// - Insert Coin / Add Time is denied ("closing_time") when even the smallest
///   purchase would end after closing.
/// - After every coin, the coin slot is closed ("auto done") as soon as one
///   more peso would push the time past closing.
/// - Owner-added time is never limited; units whose time passes closing are
///   only flagged on the dashboard.
/// The rules are pure (Core ClosingTimeRules). The setting is a small JSON file
/// next to the database, so there is no schema change.
/// </summary>
public sealed class ClosingTimeEnforcer
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ServerHost _host;
    private readonly string _path;
    private volatile ClosingHoursConfig _config = ClosingHoursConfig.Default;

    public ClosingTimeEnforcer(ServerHost host)
    {
        _host = host;
        _path = Path.Combine(Path.GetDirectoryName(host.DatabasePath) ?? AppContext.BaseDirectory, "closing-hours.json");
    }

    public ClosingHoursConfig Config => _config;
    public string FilePath => _path;

    public void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var cfg = JsonSerializer.Deserialize<ClosingHoursConfig>(File.ReadAllText(_path), Json);
                if (cfg is not null)
                {
                    cfg.Validate();
                    _config = cfg;
                }
            }
        }
        catch (Exception ex)
        {
            // A broken file must not stop the server: run without enforcement.
            Debug.WriteLine($"[closing] could not read {_path}: {ex.Message}");
            _config = ClosingHoursConfig.Default;
        }
    }

    public void Save(ClosingHoursConfig config)
    {
        config.Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, Json));
        File.Move(tmp, _path, overwrite: true);
        _config = config;
    }

    /// <summary>ClaimService admission hook: may this station open the coin slot now?</summary>
    public async Task<ClaimAdmission> AdmitAsync(string stationId, ClaimRateMode mode, CancellationToken ct)
    {
        var cfg = _config;
        if (!cfg.Enabled)
        {
            return ClaimAdmission.Open;
        }

        var device = _host.CurrentStations.FirstOrDefault(s => s.StationId == stationId)?.DeviceType ?? "pc";
        var sheet = await _host.Rates.GetCurrentRateSheetAsync(ct);
        if (sheet is null || !sheet.InsertCoinRules.ContainsKey(device) || !sheet.AddTimeRates.ContainsKey(device))
        {
            return ClaimAdmission.Open;
        }

        var now = DateTime.Now;
        if (mode == ClaimRateMode.InsertCoin)
        {
            var allowed = ClosingTimeRules.AllowedSeconds(cfg, now, 0) ?? int.MaxValue;
            var max = ClosingTimeRules.MaxPesosInsertCoin(sheet.InsertCoinRules[device], allowed);
            return max == 0
                ? new ClaimAdmission(false, "closing_time", cfg.Closing)
                : new ClaimAdmission(true, null, cfg.Closing, max);
        }

        var remaining = _host.Sessions.GetLiveRemainingSeconds(stationId) ?? 0;
        var allowedAdd = ClosingTimeRules.AllowedSeconds(cfg, now, remaining) ?? int.MaxValue;
        var perPeso = sheet.AddTimeRates[device].TryGetValue(1, out var s1) ? s1 : 0;
        return perPeso <= 0 || perPeso > allowedAdd
            ? new ClaimAdmission(false, "closing_time", cfg.Closing)
            : new ClaimAdmission(true, null, cfg.Closing, ClosingTimeRules.MaxPesosAddTime(perPeso, allowedAdd));
    }

    /// <summary>After a coin: close the slot when one more peso would pass closing.</summary>
    public async Task OnPulseAsync(PulseService.PulseOutcome outcome, CancellationToken ct)
    {
        var cfg = _config;
        if (!cfg.Enabled || outcome.Reason != PulseService.RejectReason.None || outcome.StationId is null)
        {
            return;
        }

        var acceptor = _host.CurrentAcceptors.FirstOrDefault(a => a.IsOnline);
        if (acceptor is null) return;
        var claim = await _host.Claims.GetPendingForAcceptorAsync(acceptor.AcceptorId, ct);
        if (claim is null || claim.StationId != outcome.StationId) return;

        var device = _host.CurrentStations.FirstOrDefault(s => s.StationId == claim.StationId)?.DeviceType ?? "pc";
        var sheet = await _host.Rates.GetCurrentRateSheetAsync(ct);
        if (sheet is null || !sheet.InsertCoinRules.ContainsKey(device) || !sheet.AddTimeRates.ContainsKey(device)) return;

        var now = DateTime.Now;
        bool close;
        if (claim.RateMode == ClaimRateMode.InsertCoin)
        {
            var total = await _host.ClaimRepository.GetAccumulatedPesosAsync(claim.ClaimId, ct);
            close = ClosingTimeRules.ShouldCloseInsertCoin(
                sheet.InsertCoinRules[device], total, ClosingTimeRules.AllowedSeconds(cfg, now, 0) ?? int.MaxValue);
        }
        else
        {
            // Add Time credits each coin at once, so the live remaining already includes it.
            var remaining = _host.Sessions.GetLiveRemainingSeconds(claim.StationId) ?? 0;
            var perPeso = sheet.AddTimeRates[device].TryGetValue(1, out var s1) ? s1 : 0;
            close = perPeso > 0 && ClosingTimeRules.ShouldCloseAddTime(
                perPeso, ClosingTimeRules.AllowedSeconds(cfg, now, remaining) ?? int.MaxValue);
        }

        if (!close) return;

        await _host.Claims.ProcessClaimEndAsync(
            claim.StationId,
            new ClaimEndMessage
            {
                RequestId = "server-closing-time",
                ClaimId = claim.ClaimId,
                StationId = claim.StationId,
                EndedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
            },
            ct);
        _host.Activity.Add(true, $"{claim.StationId}: coin slot closed; one more peso would go past closing ({cfg.Closing}).");
    }

    /// <summary>True when this unit's time runs past the next closing (dashboard warning).</summary>
    public bool EndsAfterClosing(int? remainingSeconds)
    {
        var cfg = _config;
        if (!cfg.Enabled || remainingSeconds is not > 0) return false;
        var now = DateTime.Now;
        if (ClosingTimeRules.IsClosed(cfg, now)) return true;
        var next = ClosingTimeRules.NextClosing(cfg, now)!.Value;
        return now.AddSeconds(remainingSeconds.Value) > next;
    }
}
