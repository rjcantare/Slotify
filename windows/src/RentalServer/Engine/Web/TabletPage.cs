using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RentalServer.Core.TabletApps;

namespace RentalServer.Engine.Web;

public sealed record TabletAppDto(string DisplayName, string PackageName, bool Enabled, bool DeepFreeze, int SortOrder, string Category);

public sealed record TabletAppsBody(List<TabletAppDto>? Apps);

public sealed record PasswordBody(string? Password);

/// <summary>"Tablet apps" page: allowed apps, import from a tablet, admin password. Same services as the windows.</summary>
internal static class TabletPage
{
    public static void Map(IEndpointRouteBuilder app, ServerHost host, System.Text.Json.JsonSerializerOptions json)
    {
        app.MapGet("/api/tablet-apps", async (CancellationToken ct) =>
        {
            var config = await host.TabletAppConfig.GetCurrentConfigAsync(ct);
            var apps = (config?.Apps ?? Array.Empty<TabletAppDefinition>())
                .OrderBy(a => a.SortOrder)
                .Select(a => new TabletAppDto(a.DisplayName, a.PackageName, a.Enabled, a.DeepFreeze, a.SortOrder, a.Category))
                .ToList();

            // Same rules as the import window: newest inventory, skip apps already
            // listed and protected packages; games default to no deep-freeze.
            var existing = apps.Select(a => a.PackageName).ToHashSet(StringComparer.Ordinal);
            var latest = host.TabletAppInventory.GetAll()
                .OrderByDescending(i => i.PublishedAt, StringComparer.Ordinal)
                .FirstOrDefault();
            var importable = latest?.Apps
                .Where(a => !existing.Contains(a.PackageName) && !TabletAppClassifier.IsProtectedPackage(a.PackageName))
                .Select(a =>
                {
                    var category = TabletAppClassifier.InferCategory(a.DisplayName, a.PackageName);
                    return new TabletAppDto(a.DisplayName, a.PackageName, true, category != TabletAppCategories.Games, 0, category);
                })
                .ToList();

            return Results.Json(new
            {
                apps,
                categories = TabletAppCategories.All,
                importFrom = latest?.StationId,
                importable = importable ?? new List<TabletAppDto>()
            }, json);
        });

        app.MapPost("/api/tablet-apps", async (TabletAppsBody body, CancellationToken ct) =>
        {
            var apps = (body.Apps ?? new List<TabletAppDto>())
                .Select((a, i) => new TabletAppDefinition(
                    (a.DisplayName ?? string.Empty).Trim(),
                    (a.PackageName ?? string.Empty).Trim(),
                    a.Enabled,
                    a.DeepFreeze,
                    i,
                    a.Category ?? TabletAppCategories.Other))
                .ToList();
            try
            {
                var config = new TabletAppConfig(apps);
                TabletAppConfigService.ValidateConfig(config);
                var version = await host.TabletAppConfig.UpdateConfigAsync(config, ct);
                return Results.Json(new ActionResult(true, $"Na-save ang tablet apps (version {version}). Ipinadala na sa mga tablet."), json);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new ActionResult(false, ex.Message), json);
            }
        });

        app.MapPost("/api/tablet-admin/password", async (PasswordBody body, CancellationToken ct) =>
        {
            try
            {
                var version = await host.TabletAdminConfig.UpdatePasswordAsync(body.Password ?? string.Empty, ct);
                return Results.Json(new ActionResult(true, $"Napalitan ang admin password ng tablet (version {version})."), json);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new ActionResult(false, ex.Message), json);
            }
        });
    }
}
