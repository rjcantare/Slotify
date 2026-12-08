using System.Globalization;
using RentalServer.Core.EventLog;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using RentalServer.Core.PhoneAccess;

namespace RentalServer.Engine.Web;

/// <summary>
/// The web panel (UI makeover, option C), served by Kestrel inside the server exe.
///
/// Two kinds of caller, told apart by the LISTENER a request arrived on (never
/// by headers, which the client controls):
/// - Owner: the loopback listener 127.0.0.1:8090 (someone at the server PC).
///   Full access, as before.
/// - Phone: the LAN listener &lt;LAN IP&gt;:8090, bound only while phone access is
///   on AND the installer's firewall rule exists. Denied by default: only
///   endpoints tagged <see cref="PhoneAllowed"/> answer, only to a paired,
///   signed-in phone, and only within the owner's phone permissions.
/// </summary>
public sealed class WebPanel : IAsyncDisposable
{
    public const int Port = 8090;
    public static string LocalUrl => $"http://127.0.0.1:{Port}/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ServerHost _host;
    private readonly PanelSnapshotBuilder _snapshots;
    private readonly StationActions _actions;
    private readonly SemaphoreSlim _restartGate = new(1, 1);
    private WebApplication? _app;

    // Only these Host headers are served. Blocks DNS rebinding: a web page on
    // another site can point its own hostname at our IP, but the browser then
    // still sends that other hostname here.
    private volatile HashSet<string> _allowedHosts = LoopbackHosts();

    public WebPanel(ServerHost host)
    {
        _host = host;
        _snapshots = new PanelSnapshotBuilder(host);
        _actions = new StationActions(host);
    }

    public bool IsRunning => _app is not null;

    /// <summary>The LAN address phones use (http://x.x.x.x:8090/), or null while phones are off.</summary>
    public string? PhoneUrl { get; private set; }

    /// <summary>Why phones can't connect yet, for the Phone access page; null when they can.</summary>
    public string? PhoneBlockedReason { get; private set; }

    /// <summary>Starts the panel. Never throws: a busy port must not stop the server.</summary>
    public async Task StartAsync()
    {
        try
        {
            var lan = ResolvePhoneListener();
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, Port);
                if (lan is not null) options.Listen(lan, Port);
            });

            var app = builder.Build();
            app.Use(GuardAsync);

            var files = new ManifestEmbeddedFileProvider(typeof(WebPanel).Assembly, "wwwroot");
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = files });

            app.UseRouting();
            app.Use(PhoneAuthAsync);

            // Everything below shares one group so phone actions get audited.
            var api = app.MapGroup(string.Empty);
            api.AddEndpointFilter(AuditPhoneActionAsync);

            // Written by hand: a lambda taking only HttpContext binds as a
            // RequestDelegate, which would silently drop a returned IResult.
            api.MapGet("/api/snapshot", async (HttpContext ctx) =>
            {
                var snapshot = await _snapshots.BuildAsync(ctx.RequestAborted);
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.Headers.CacheControl = "no-store";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(snapshot, Json), ctx.RequestAborted);
            }).WithMetadata(new PhoneAllowed(PhoneNeed.View));
            api.MapGet("/api/stream", StreamAsync).WithMetadata(new PhoneAllowed(PhoneNeed.View));

            // Kita & barya page: one local day, ?date=yyyy-MM-dd (default today).
            api.MapGet("/api/coins", async (string? date, CancellationToken ct) =>
            {
                var day = DateOnly.TryParseExact(date, "yyyy-MM-dd", out var d) ? d : DateOnly.FromDateTime(DateTime.Today);
                return Results.Json(await CoinsPage.BuildAsync(_host, day, ct), Json);
            }).WithMetadata(new PhoneAllowed(PhoneNeed.View));

            SystemPage.Map(api, _host, Json);
            RatesPage.Map(api, _host, Json);
            PolicyPage.Map(api, _host, Json);
            TransactionsPage.Map(api, _host, Json);
            TabletPage.Map(api, _host, Json);
            ControlPage.Map(api, _host, _actions, Json);
            PhonePage.Map(api, _host, this, Json);

            // Check Setup page: the same SetupChecker rules as the window.
            api.MapGet("/api/setup", async () =>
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

            // Station time actions. The guard requires the panel's own origin +
            // X-Slotify-Panel header on every POST.
            api.MapPost("/api/units/{id}/add", async (string id, TimeBody body, CancellationToken ct) =>
                Results.Json(await _actions.AddTimeAsync(id, body.Seconds, ct), Json))
                .WithMetadata(new PhoneAllowed(PhoneNeed.AddRemoveTime));
            api.MapPost("/api/units/{id}/remove", async (string id, TimeBody body, CancellationToken ct) =>
                Results.Json(await _actions.RemoveTimeAsync(id, body.Seconds, ct), Json))
                .WithMetadata(new PhoneAllowed(PhoneNeed.AddRemoveTime));
            api.MapPost("/api/units/{id}/clear", async (string id, CancellationToken ct) =>
                Results.Json(await _actions.ClearTimeAsync(id, ct), Json))
                .WithMetadata(new PhoneAllowed(PhoneNeed.TransferClearTime));
            api.MapGet("/api/units/{id}/transfer", (string id) =>
                Results.Json(_actions.GetTransferChoices(id), Json))
                .WithMetadata(new PhoneAllowed(PhoneNeed.TransferClearTime));
            api.MapPost("/api/units/{id}/transfer", async (string id, TransferBody body, CancellationToken ct) =>
                Results.Json(await _actions.TransferAsync(id, body.Target ?? string.Empty, ct), Json))
                .WithMetadata(new PhoneAllowed(PhoneNeed.TransferClearTime));

            await app.StartAsync(_host.ShutdownToken);
            _app = app;
            _allowedHosts = LoopbackHosts(lan);
            PhoneUrl = lan is null ? null : $"http://{lan}:{Port}/";
            Debug.WriteLine($"[web] panel listening on {LocalUrl}" + (lan is null ? string.Empty : $" and {PhoneUrl}"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[web] panel failed to start: {ex.Message}");
        }
    }

    /// <summary>Re-binds the listeners (phone access turned on/off).</summary>
    public async Task RestartAsync()
    {
        await _restartGate.WaitAsync();
        try
        {
            await StopAppAsync();
            await StartAsync();
        }
        finally
        {
            _restartGate.Release();
        }
    }

    /// <summary>
    /// The address the phone listener may bind, or null. Needs: phone access
    /// on; a real LAN IP; the installer's firewall rule (binding without it can
    /// pop the Windows firewall prompt, and "Cancel" there leaves a block rule).
    /// </summary>
    private IPAddress? ResolvePhoneListener()
    {
        PhoneBlockedReason = null;
        if (!_host.PhoneAccess.State.Enabled)
        {
            PhoneBlockedReason = "Phone access is off.";
            return null;
        }

        if (PhoneAccessService.TestPhoneAddress is { } test)
        {
            return test;   // dev/test: second loopback address, no firewall involved
        }

        if (!IPAddress.TryParse(_host.AdvertisedIp, out var ip) || IPAddress.IsLoopback(ip) ||
            ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            PhoneBlockedReason = "This PC has no LAN address for phones to use.";
            return null;
        }

        if (!SetupProbe.WebPanelRuleAllowsInbound())
        {
            PhoneBlockedReason = "The firewall rule for phones (port 8090) is missing. Install the latest Slotify Server installer.";
            return null;
        }

        return ip;
    }

    private static HashSet<string> LoopbackHosts(IPAddress? lan = null)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"127.0.0.1:{Port}", $"localhost:{Port}" };
        if (lan is not null) set.Add($"{lan}:{Port}");
        return set;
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
                // A phone signed out (or phone access turned off) mid-stream: stop.
                if (PhoneGate.IsPhone(ctx) && PhoneGate.Reauthenticate(ctx, _host) is null) break;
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

    private async Task GuardAsync(HttpContext ctx, Func<Task> next)
    {
        var hosts = _allowedHosts;
        if (!hosts.Contains(ctx.Request.Host.Value ?? string.Empty))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Writes must come from the panel itself: same-origin plus a custom
        // header, which a plain cross-site form post cannot send.
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            var origin = ctx.Request.Headers.Origin.ToString();
            var sameOrigin = origin.Length == 0 ||
                             hosts.Contains(origin.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase));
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

    /// <summary>
    /// Phone requests: deny by default. Runs after routing, so it sees the
    /// matched endpoint's tags. Owner (loopback listener) requests pass.
    /// </summary>
    private async Task PhoneAuthAsync(HttpContext ctx, Func<Task> next)
    {
        if (!PhoneGate.IsPhone(ctx))
        {
            await next();
            return;
        }

        var endpoint = ctx.GetEndpoint();
        if (endpoint is null)
        {
            await next();   // unmatched: 404 from the pipeline
            return;
        }

        if (endpoint.Metadata.GetMetadata<PhoneAnonymous>() is not null)
        {
            await next();
            return;
        }

        var allowed = endpoint.Metadata.GetMetadata<PhoneAllowed>();
        if (allowed is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;   // local-only endpoint
            return;
        }

        var caller = PhoneGate.Reauthenticate(ctx, _host);
        if (caller is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!PhoneAuthorizer.Allows(caller.Permissions, allowed.Need))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next();
    }

    /// <summary>Phone actions go in the activity list with the phone's name.</summary>
    private async ValueTask<object?> AuditPhoneActionAsync(EndpointFilterInvocationContext ic, EndpointFilterDelegate next)
    {
        var result = await next(ic);
        var ctx = ic.HttpContext;
        if (PhoneGate.IsPhone(ctx) && HttpMethods.IsPost(ctx.Request.Method) &&
            PhoneGate.Caller(ctx) is { } caller &&
            result is IValueHttpResult { Value: ActionResult action })
        {
            _host.Activity.Add(action.Ok, $"Phone \"{caller.DeviceName}\": {action.Message}");
            await LogPhoneActionAsync(caller, ctx, action);
        }

        return result;
    }

    // Saved to event_log too, next to the admin_* row the action itself
    // writes. A logging failure must never fail the phone's request.
    private async Task LogPhoneActionAsync(PhoneCaller caller, HttpContext ctx, ActionResult action)
    {
        try
        {
            var stationId = ctx.Request.RouteValues.TryGetValue("id", out var id) ? id as string : null;
            var payload = JsonSerializer.Serialize(new
            {
                deviceId = caller.DeviceId,
                deviceName = caller.DeviceName,
                endpoint = ctx.Request.Path.Value,
                ok = action.Ok,
                message = action.Message
            });
            await _host.EventLog.AppendAsync(new EventLogAppendRequest(
                Ts: DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                EventType: EventTypes.PhoneAction,
                StationId: stationId,
                AcceptorId: null,
                AmountPesos: null,
                SecondsCredited: null,
                Payload: payload));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[web] phone_action not logged: {ex.Message}");
        }
    }

    private async Task StopAppAsync()
    {
        var app = _app;
        _app = null;
        _allowedHosts = LoopbackHosts();
        PhoneUrl = null;
        if (app is null) return;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[web] panel stop failed: {ex.Message}");
        }

        await app.DisposeAsync();
    }

    public async ValueTask DisposeAsync() => await StopAppAsync();
}

public sealed record TimeBody(int Seconds);

public sealed record TransferBody(string? Target);

/// <summary>Endpoint tag: a signed-in phone may call this when it has <see cref="Need"/>.</summary>
public sealed record PhoneAllowed(PhoneNeed Need);

/// <summary>Endpoint tag: phones may call this without signing in (pairing / PIN screens).</summary>
public sealed record PhoneAnonymous;

/// <summary>Who is calling, decided per request from the listener and the cookies.</summary>
public static class PhoneGate
{
    public const string DeviceCookie = "slotify_phone";
    public const string SessionCookie = "slotify_session";
    private const string CallerKey = "slotify.phone";

    /// <summary>True unless the request came in on the loopback (owner) listener.</summary>
    public static bool IsPhone(HttpContext ctx) =>
        ctx.Connection.LocalIpAddress is not { } local || !local.Equals(IPAddress.Loopback);

    public static PhoneCaller? Caller(HttpContext ctx) => ctx.Items[CallerKey] as PhoneCaller;

    public static PhoneCaller? Reauthenticate(HttpContext ctx, ServerHost host)
    {
        var caller = host.PhoneAccess.Authenticate(
            ctx.Request.Cookies[DeviceCookie], ctx.Request.Cookies[SessionCookie], DateTimeOffset.UtcNow);
        ctx.Items[CallerKey] = caller;
        return caller;
    }

    /// <summary>For endpoints whose need depends on the body (batch / command ops).</summary>
    public static bool Allows(HttpContext ctx, PhoneNeed? need) =>
        !IsPhone(ctx) || (need is { } n && Caller(ctx) is { } c && PhoneAuthorizer.Allows(c.Permissions, n));
}
