using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RentalServer.Core.PhoneAccess;

namespace RentalServer.Engine.Web;

public sealed record EnableBody(bool Enabled);
public sealed record PinBody(string? Pin);
public sealed record IdBody(string? Id);
public sealed record PairBody(string? Code, string? Name, string? Pin);

/// <summary>
/// "Phone access": owner settings (local only, no phone tag) and the phone's
/// own pairing / PIN sign-in (tagged <see cref="PhoneAnonymous"/>).
/// </summary>
internal static class PhonePage
{
    public static void Map(IEndpointRouteBuilder app, ServerHost host, WebPanel panel, System.Text.Json.JsonSerializerOptions json)
    {
        var phone = host.PhoneAccess;
        IResult J(object o) => Results.Json(o, json);
        IResult Ok(string m) => J(new ActionResult(true, m));
        IResult No(string m) => J(new ActionResult(false, m));

        // ---------- Owner, on the server PC only ----------

        app.MapGet("/api/phone", () =>
        {
            var s = phone.State;
            var now = DateTimeOffset.UtcNow;
            var pairing = phone.Pairing.Current(now);
            return J(new
            {
                enabled = s.Enabled,
                pinSet = s.PinHash is not null,
                permissions = s.Permissions,
                phones = s.Phones.Select(p => new { p.Id, p.Name, p.CreatedUtc, p.LastUsedUtc }),
                phoneUrl = panel.PhoneUrl,
                blockedReason = s.Enabled ? panel.PhoneBlockedReason : null,
                pairing = pairing is { } pc ? new { code = pc.Code, expiresUtc = pc.Expires.ToString("o") } : null,
                lockedUntilUtc = phone.Lockout.LockedUntil(now)?.ToString("o")
            });
        });

        app.MapPost("/api/phone/enable", (EnableBody body) =>
        {
            try
            {
                phone.SetEnabled(body.Enabled);
                return Ok(body.Enabled ? "Phone access is on." : "Phone access is off. Phones were signed out.");
            }
            catch (ArgumentException ex) { return No(ex.Message); }
        });

        app.MapPost("/api/phone/pin", (PinBody body) =>
        {
            try
            {
                phone.SetPin(body.Pin ?? string.Empty);
                return Ok("PIN saved. Phones must sign in again with the new PIN.");
            }
            catch (ArgumentException ex) { return No(ex.Message); }
        });

        app.MapPost("/api/phone/permissions", (PhonePermissions body) =>
        {
            phone.SetPermissions(body);
            return Ok("Saved what phones may do.");
        });

        app.MapPost("/api/phone/pair-code", () =>
        {
            var s = phone.State;
            if (!s.Enabled) return No("Turn phone access on first.");
            if (panel.PhoneUrl is null) return No(panel.PhoneBlockedReason ?? "Phones can't connect yet.");
            var (code, expires) = phone.Pairing.Create(DateTimeOffset.UtcNow);
            return J(new { ok = true, message = "Pairing code ready.", code, expiresUtc = expires.ToString("o"), url = panel.PhoneUrl });
        });

        app.MapPost("/api/phone/remove", (IdBody body) =>
        {
            phone.RemovePhone(body.Id ?? string.Empty);
            return Ok("Phone removed. It must pair again to use the panel.");
        });

        app.MapPost("/api/phone/remove-all", () =>
        {
            phone.RemoveAllPhones();
            return Ok("All phones removed.");
        });

        // ---------- The phone itself (no sign-in needed to reach these) ----------

        app.MapGet("/api/auth/state", (HttpContext http) =>
        {
            if (!PhoneGate.IsPhone(http)) return J(new { phone = false, signedIn = true });
            var caller = PhoneGate.Reauthenticate(http, host);
            return J(new
            {
                phone = true,
                signedIn = caller is not null,
                paired = phone.IsPairedDevice(http.Request.Cookies[PhoneGate.DeviceCookie]),
                device = caller?.DeviceName,
                permissions = caller?.Permissions,
                lockedUntilUtc = phone.Lockout.LockedUntil(DateTimeOffset.UtcNow)?.ToString("o")
            });
        }).WithMetadata(new PhoneAnonymous());

        app.MapPost("/api/auth/pair", (HttpContext http, PairBody body) =>
        {
            if (!PhoneGate.IsPhone(http)) return No("Pairing is done from a phone.");
            var (result, deviceToken, sessionToken, lockedUntil) = phone.Pair(body.Code, body.Name, body.Pin, DateTimeOffset.UtcNow);
            if (result != PhoneLoginResult.Ok) return No(Message(result, lockedUntil));
            SetCookies(http, deviceToken, sessionToken);
            return Ok("Phone paired. Welcome!");
        }).WithMetadata(new PhoneAnonymous());

        app.MapPost("/api/auth/login", (HttpContext http, PinBody body) =>
        {
            if (!PhoneGate.IsPhone(http)) return Ok("Signed in.");
            var (result, sessionToken, lockedUntil) = phone.Login(http.Request.Cookies[PhoneGate.DeviceCookie], body.Pin, DateTimeOffset.UtcNow);
            if (result != PhoneLoginResult.Ok) return No(Message(result, lockedUntil));
            SetCookies(http, null, sessionToken);
            return Ok("Signed in.");
        }).WithMetadata(new PhoneAnonymous());

        app.MapPost("/api/auth/logout", (HttpContext http) =>
        {
            phone.Logout(http.Request.Cookies[PhoneGate.SessionCookie]);
            http.Response.Cookies.Delete(PhoneGate.SessionCookie);
            return Ok("Signed out.");
        }).WithMetadata(new PhoneAnonymous());
    }

    private static string Message(PhoneLoginResult result, DateTimeOffset? lockedUntil) => result switch
    {
        PhoneLoginResult.WrongPin => lockedUntil is null ? "Wrong PIN." : LockedText(lockedUntil),
        PhoneLoginResult.WrongCode => lockedUntil is null
            ? "Wrong code or PIN, or the code expired. Check both, or make a new code on the server PC."
            : LockedText(lockedUntil),
        PhoneLoginResult.LockedOut => LockedText(lockedUntil),
        PhoneLoginResult.UnknownPhone => "This phone isn't paired (or was removed). Pair it again.",
        PhoneLoginResult.NotSetUp => "Phone access is off on the server.",
        _ => "Couldn't sign in."
    };

    private static string LockedText(DateTimeOffset? until) =>
        $"Too many wrong tries. Try again after {until?.ToLocalTime():h:mm tt}.";

    private static void SetCookies(HttpContext http, string? deviceToken, string? sessionToken)
    {
        // HttpOnly: page scripts can't read them. SameSite=Strict: other sites
        // can't send them. Not Secure: the shop LAN is plain HTTP.
        if (deviceToken is not null)
        {
            http.Response.Cookies.Append(PhoneGate.DeviceCookie, deviceToken, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromDays(365), IsEssential = true
            });
        }

        if (sessionToken is not null)
        {
            http.Response.Cookies.Append(PhoneGate.SessionCookie, sessionToken, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true
            });
        }
    }
}
