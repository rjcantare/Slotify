using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RentalServer.Core.Rates;

namespace RentalServer.Engine.Web;

public sealed record RuleDto(int StarterMaxPesos, int StarterSeconds, int NormalizedFromPesos, int PerPesoSeconds);

/// <param name="AddTime">Seconds per coin while a session runs, keyed "1", "5", "10", "20".</param>
public sealed record DeviceRatesDto(Dictionary<string, int> AddTime, RuleDto Rule);

/// <summary>"Rates" page. Same RateService (validate, save new version, publish retained) as the window.</summary>
internal static class RatesPage
{
    public static readonly string[] Devices = { "pc", "tab", "phn" };
    private static readonly int[] Denominations = { 1, 5, 10, 20 };

    /// <summary>Same cap as the window's editor: 24 h for one coin or rule step.</summary>
    private const int MaxSeconds = 24 * 60 * 60;

    public static void Map(IEndpointRouteBuilder app, ServerHost host, System.Text.Json.JsonSerializerOptions json)
    {
        app.MapGet("/api/rates", async (CancellationToken ct) =>
        {
            var sheet = await host.Rates.GetCurrentRateSheetAsync(ct);
            if (sheet is null)
            {
                return Results.Json(new ActionResult(false, "Wala pang rates. I-restart ang server para maisulat ang default."), json);
            }

            return Results.Json(Devices.ToDictionary(d => d, d => new DeviceRatesDto(
                Denominations.ToDictionary(p => p.ToString(), p => sheet.AddTimeRates[d][p]),
                new RuleDto(
                    sheet.InsertCoinRules[d].StarterMaxPesos,
                    sheet.InsertCoinRules[d].StarterSeconds,
                    sheet.InsertCoinRules[d].NormalizedFromPesos,
                    sheet.InsertCoinRules[d].PerPesoSeconds))), json);
        });

        app.MapPost("/api/rates", async (Dictionary<string, DeviceRatesDto> body, CancellationToken ct) =>
        {
            try
            {
                var sheet = ToSheet(body);
                var version = await host.Rates.UpdateRateSheetAsync(sheet, ct);
                return Results.Json(new ActionResult(true, $"Na-save ang rates (version {version}). Ipinadala na sa lahat ng PC at tablet."), json);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new ActionResult(false, ex.Message), json);
            }
        });
    }

    private static RateSheet ToSheet(Dictionary<string, DeviceRatesDto> body)
    {
        var addTime = new Dictionary<string, IReadOnlyDictionary<int, int>>(StringComparer.Ordinal);
        var rules = new Dictionary<string, InsertCoinRateRule>(StringComparer.Ordinal);

        foreach (var device in Devices)
        {
            var label = device == "pc" ? "PC" : device == "tab" ? "Tablet" : "Phone";
            if (!body.TryGetValue(device, out var d) || d.AddTime is null || d.Rule is null)
            {
                throw new ArgumentException($"{label}: kulang ang rates.");
            }

            addTime[device] = Denominations.ToDictionary(
                p => p,
                p => Seconds(d.AddTime.TryGetValue(p.ToString(), out var s) ? s : 0, $"{label} dagdag oras ₱{p}"));

            var r = d.Rule;
            if (r.StarterMaxPesos <= 0) throw new ArgumentException($"{label}: ang starter na piso ay dapat higit sa 0.");
            if (r.NormalizedFromPesos <= r.StarterMaxPesos)
                throw new ArgumentException($"{label}: ang normal rate ay dapat magsimula sa mas mataas na piso kaysa sa starter.");

            rules[device] = new InsertCoinRateRule(
                r.StarterMaxPesos,
                Seconds(r.StarterSeconds, $"{label} starter time"),
                r.NormalizedFromPesos,
                Seconds(r.PerPesoSeconds, $"{label} oras kada ₱1"));
        }

        return new RateSheet(addTime, rules);
    }

    private static int Seconds(int value, string label)
    {
        if (value <= 0) throw new ArgumentException($"{label}: dapat higit sa 0.");
        if (value > MaxSeconds) throw new ArgumentException($"{label}: hanggang 24 oras lang.");
        return value;
    }
}
