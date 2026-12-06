using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace RentalServer.Engine.Web;

/// <summary>
/// The web panel (UI makeover, option C), served by Kestrel inside the server
/// exe. Phase 2 step 2: loopback only (http://127.0.0.1:8090), read-only.
/// Phone/LAN access comes later, behind pairing + PIN and a firewall rule
/// added by the installer; until then nothing here listens on the LAN.
/// </summary>
public sealed class WebPanel : IAsyncDisposable
{
    public const int Port = 8090;
    public static string LocalUrl => $"http://127.0.0.1:{Port}/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Only these Host headers are served. Blocks DNS rebinding: a web page on
    // another site can point its own hostname at 127.0.0.1, but the browser
    // then still sends that other hostname here.
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        $"127.0.0.1:{Port}",
        $"localhost:{Port}"
    };

    private readonly ServerHost _host;
    private readonly PanelSnapshotBuilder _snapshots;
    private readonly StationActions _actions;
    private WebApplication? _app;

    public WebPanel(ServerHost host)
    {
        _host = host;
        _snapshots = new PanelSnapshotBuilder(host);
        _actions = new StationActions(host);
    }

    public bool IsRunning => _app is not null;

    /// <summary>Starts the panel. Never throws: a busy port must not stop the server.</summary>
    public async Task StartAsync()
    {
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, Port));

            var app = builder.Build();
            app.Use(GuardAsync);

            var files = new ManifestEmbeddedFileProvider(typeof(WebPanel).Assembly, "wwwroot");
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files });

            // Written by hand: a lambda taking only HttpContext binds as a
            // RequestDelegate, which would silently drop a returned IResult.
            app.MapGet("/api/snapshot", async (HttpContext ctx) =>
            {
                var snapshot = await _snapshots.BuildAsync(ctx.RequestAborted);
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.Headers.CacheControl = "no-store";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(snapshot, Json), ctx.RequestAborted);
            });
            app.MapGet("/api/stream", StreamAsync);

            // Kita & barya page: one local day, ?date=yyyy-MM-dd (default today).
            app.MapGet("/api/coins", async (string? date, CancellationToken ct) =>
            {
                var day = DateOnly.TryParseExact(date, "yyyy-MM-dd", out var d) ? d : DateOnly.FromDateTime(DateTime.Today);
                return Results.Json(await CoinsPage.BuildAsync(_host, day, ct), Json);
            });

            // Backup & updates page.
            SystemPage.Map(app, _host, Json);
            RatesPage.Map(app, _host, Json);
            PolicyPage.Map(app, _host, Json);
            TransactionsPage.Map(app, _host, Json);
            TabletPage.Map(app, _host, Json);
            ControlPage.Map(app, _host, _actions, Json);

            // Check Setup page: the same SetupChecker rules as the window.
            app.MapGet("/api/setup", async () =>
            {
                var snapshot = await _host.GatherSetupSnapshotAsync();
                var results = RentalServer.Core.SetupCheck.SetupChecker.Evaluate(snapshot);
                return Results.Json(new
                {
                    results = results.Select(r => new
                    {
                        area = r.Area,
                        title = r.Title,
                        status = r.Status.ToString().ToLowerInvariant(),
                        detail = r.Detail,
                        fix = r.Status == RentalServer.Core.SetupCheck.CheckStatus.Pass ? string.Empty : r.Fix
                    }),
                    report = RentalServer.Core.SetupCheck.SetupChecker.BuildReport(snapshot, results)
                }, Json);
            });

            // Station time actions (step 3). The guard above requires the
            // panel's own origin + X-Slotify-Panel header on every POST.
            app.MapPost("/api/units/{id}/add", async (string id, TimeBody body, CancellationToken ct) =>
                Results.Json(await _actions.AddTimeAsync(id, body.Seconds, ct), Json));
            app.MapPost("/api/units/{id}/remove", async (string id, TimeBody body, CancellationToken ct) =>
                Results.Json(await _actions.RemoveTimeAsync(id, body.Seconds, ct), Json));
            app.MapPost("/api/units/{id}/clear", async (string id, CancellationToken ct) =>
                Results.Json(await _actions.ClearTimeAsync(id, ct), Json));
            app.MapGet("/api/units/{id}/transfer", (string id) =>
                Results.Json(_actions.GetTransferChoices(id), Json));
            app.MapPost("/api/units/{id}/transfer", async (string id, TransferBody body, CancellationToken ct) =>
                Results.Json(await _actions.TransferAsync(id, body.Target ?? string.Empty, ct), Json));

            await app.StartAsync(_host.ShutdownToken);
            _app = app;
            Debug.WriteLine($"[web] panel listening on {LocalUrl}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[web] panel failed to start: {ex.Message}");
        }
    }

    /// <summary>Server-sent events: one snapshot per second until the tab closes.</summary>
    private async Task StreamAsync(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-store";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _host.ShutdownToken);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var snapshot = await _snapshots.BuildAsync(stop.Token);
                await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(snapshot, Json)}\n\n", stop.Token);
                await ctx.Response.Body.FlushAsync(stop.Token);
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task GuardAsync(HttpContext ctx, Func<Task> next)
    {
        if (!AllowedHosts.Contains(ctx.Request.Host.Value ?? string.Empty))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Writes (none yet) must come from the panel itself: same-origin plus a
        // custom header, which a plain cross-site form post cannot send.
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            var origin = ctx.Request.Headers.Origin.ToString();
            var sameOrigin = origin.Length == 0 ||
                             AllowedHosts.Contains(origin.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase));
            if (!sameOrigin || ctx.Request.Headers["X-Slotify-Panel"] != "1")
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        var headers = ctx.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers.ContentSecurityPolicy =
            "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
        await next();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _app.StopAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[web] panel stop failed: {ex.Message}");
        }

        await _app.DisposeAsync();
        _app = null;
    }
}

public sealed record TimeBody(int Seconds);

public sealed record TransferBody(string? Target);
