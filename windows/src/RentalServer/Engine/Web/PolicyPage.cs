using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RentalServer.Core.Abuse;
using RentalServer.Core.PcPolicy;

namespace RentalServer.Engine.Web;

public sealed record PolicyDto(
    bool AutoCloseOnLockEnabled,
    bool IdleShutdownEnabled,
    int IdleShutdownMinutes,
    bool AbuseEnabled,
    int MaxEmptyClaims,
    int BanMinutes);

/// <summary>"PC &amp; coin slot policy" page: same validators and save path as the window.</summary>
internal static class PolicyPage
{
    public static void Map(IEndpointRouteBuilder app, ServerHost host, System.Text.Json.JsonSerializerOptions json)
    {
        app.MapGet("/api/policy", () =>
        {
            var pc = host.PcPolicy;
            var abuse = host.AbusePrevention.CurrentConfig;
            return Results.Json(new PolicyDto(
                pc.AutoCloseOnLockEnabled, pc.IdleShutdownEnabled, pc.IdleShutdownMinutes,
                abuse.Enabled, abuse.MaxEmptyClaims, abuse.BanMinutes), json);
        });

        app.MapPost("/api/policy", async (PolicyDto body, CancellationToken ct) =>
        {
            var pc = new PcPolicyConfig(body.AutoCloseOnLockEnabled, body.IdleShutdownEnabled, body.IdleShutdownMinutes);
            var abuse = new AbusePreventionService.Config(body.AbuseEnabled, body.MaxEmptyClaims, body.BanMinutes);
            try
            {
                PcPolicyConfigService.ValidateConfig(pc);
                AbusePreventionService.ValidateConfig(abuse);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new ActionResult(false, ex.Message), json);
            }

            var (pcVersion, saved, abuseVersion) = await host.UpdatePoliciesAsync(pc, abuse, ct);
            return Results.Json(new ActionResult(true,
                $"Na-save (PC v{pcVersion}, coin slot v{abuseVersion}). " +
                $"Auto shut down: {(saved.IdleShutdownEnabled ? saved.IdleShutdownMinutes + " min" : "off")}. " +
                $"Abuse block: {(abuse.Enabled ? $"{abuse.MaxEmptyClaims} bakanteng bukas / {abuse.BanMinutes} min ban" : "off")}."), json);
        });
    }
}
