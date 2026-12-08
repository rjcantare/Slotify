using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using RentalServer.Core.PhoneAccess;

namespace RentalServer.Engine;

public sealed record PairedPhone(string Id, string Name, string TokenHash, string CreatedUtc, string? LastUsedUtc);

/// <summary>What is saved in phone-access.json (next to the database).</summary>
public sealed record PhoneAccessState(
    bool Enabled,
    string? PinHash,
    PhonePermissions Permissions,
    IReadOnlyList<PairedPhone> Phones)
{
    public static PhoneAccessState Initial { get; } = new(false, null, PhonePermissions.Default, Array.Empty<PairedPhone>());
}

/// <summary>A signed-in phone for one request.</summary>
public sealed record PhoneCaller(string DeviceId, string DeviceName, PhonePermissions Permissions);

public enum PhoneLoginResult { Ok, WrongPin, WrongCode, LockedOut, NotSetUp, UnknownPhone }

/// <summary>
/// Phone access to the web panel (off by default). Pairing: the server PC
/// shows a one-time 6-digit code; the phone types it with a name and the
/// owner PIN and gets a device token (cookie). Later visits need only the
/// PIN, which opens a session (30 min idle, 12 h max). Only hashes of PIN and
/// tokens are stored; sessions live in memory. Changing the PIN or removing a
/// phone ends its sessions.
/// </summary>
public sealed class PhoneAccessService
{
    public static readonly TimeSpan SessionIdle = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan SessionMax = TimeSpan.FromHours(12);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, (string DeviceId, DateTimeOffset Created, DateTimeOffset LastSeen)> _sessions = new();
    private PhoneAccessState _state = PhoneAccessState.Initial;

    public PhoneAccessService(string databasePath)
    {
        _path = Path.Combine(Path.GetDirectoryName(databasePath) ?? AppContext.BaseDirectory, "phone-access.json");
    }

    public FailureLockout Lockout { get; } = new();
    public PairingCodes Pairing { get; } = new();

    /// <summary>Raised when the enabled flag changes, so the web panel can (un)bind the LAN listener.</summary>
    public event EventHandler? EnabledChanged;

    public PhoneAccessState State { get { lock (_gate) return _state; } }

    // Dev/test only: SLOTIFY_PHONE_TEST_IP=127.0.0.2 binds the "phone" listener
    // on a second loopback address, so the phone path can be tested on a PC
    // without the firewall rule and without exposing anything to the LAN.
    public static IPAddress? TestPhoneAddress =>
        IPAddress.TryParse(Environment.GetEnvironmentVariable("SLOTIFY_PHONE_TEST_IP"), out var ip) && IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Loopback)
            ? ip
            : null;

    public void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var s = JsonSerializer.Deserialize<PhoneAccessState>(File.ReadAllText(_path), Json);
                if (s is not null)
                {
                    lock (_gate) _state = s with { Permissions = s.Permissions ?? PhonePermissions.Default, Phones = s.Phones ?? Array.Empty<PairedPhone>() };
                }
            }
        }
        catch (Exception ex)
        {
            // A broken file must not stop the server: phone access stays off.
            Debug.WriteLine($"[phone] could not read {_path}: {ex.Message}");
            lock (_gate) _state = PhoneAccessState.Initial;
        }
    }

    private void Save(PhoneAccessState next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
        File.Move(tmp, _path, overwrite: true);
        _state = next;
    }

    // ---------- Owner settings (server PC only) ----------

    public void SetEnabled(bool enabled)
    {
        bool changed;
        lock (_gate)
        {
            if (enabled && _state.PinHash is null) throw new ArgumentException("Set an owner PIN first.");
            changed = _state.Enabled != enabled;
            Save(_state with { Enabled = enabled });
            if (!enabled) { _sessions.Clear(); Pairing.Cancel(); }
        }

        if (changed) EnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetPin(string pin)
    {
        var hash = PinHasher.Hash(pin);   // validates
        lock (_gate)
        {
            Save(_state with { PinHash = hash });
            _sessions.Clear();             // a new PIN signs every phone out
        }
        Lockout.RecordSuccess();
    }

    public void SetPermissions(PhonePermissions permissions)
    {
        lock (_gate) Save(_state with { Permissions = permissions });
    }

    public void RemovePhone(string id)
    {
        lock (_gate)
        {
            Save(_state with { Phones = _state.Phones.Where(p => p.Id != id).ToList() });
            foreach (var s in _sessions.Where(s => s.Value.DeviceId == id).ToList()) _sessions.TryRemove(s.Key, out _);
        }
    }

    public void RemoveAllPhones()
    {
        lock (_gate)
        {
            Save(_state with { Phones = Array.Empty<PairedPhone>() });
            _sessions.Clear();
        }
    }

    // ---------- Phone sign-in ----------

    /// <summary>First time: pairing code + phone name + PIN. Returns the device and session tokens.</summary>
    public (PhoneLoginResult Result, string? DeviceToken, string? SessionToken, DateTimeOffset? LockedUntil) Pair(
        string? code, string? name, string? pin, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_state.Enabled || _state.PinHash is null) return (PhoneLoginResult.NotSetUp, null, null, null);
            // No code on screen = nothing to pair with. Answer before looking
            // at the PIN and don't count it, so a customer PC on the LAN can
            // neither test PINs nor lock the owner out through this page.
            if (Pairing.Current(now) is null) return (PhoneLoginResult.WrongCode, null, null, null);
            if (Lockout.LockedUntil(now) is { } until) return (PhoneLoginResult.LockedOut, null, null, until);

            // Same answer for a wrong PIN and a wrong code: a guess must not
            // reveal which of the two was right.
            var ok = PinHasher.Verify(pin, _state.PinHash) && Pairing.TryConsume(code, now);
            if (!ok)
            {
                Lockout.RecordFailure(now);
                return (PhoneLoginResult.WrongCode, null, null, Lockout.LockedUntil(now));
            }

            Lockout.RecordSuccess();
            var deviceToken = SecretTokens.New();
            var phone = new PairedPhone(
                Guid.NewGuid().ToString("N")[..12],
                CleanName(name),
                SecretTokens.Hash(deviceToken),
                now.ToString("o"),
                now.ToString("o"));
            Save(_state with { Phones = _state.Phones.Append(phone).ToList() });
            return (PhoneLoginResult.Ok, deviceToken, NewSession(phone.Id, now), null);
        }
    }

    /// <summary>A paired phone signs in with the PIN.</summary>
    public (PhoneLoginResult Result, string? SessionToken, DateTimeOffset? LockedUntil) Login(
        string? deviceToken, string? pin, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_state.Enabled || _state.PinHash is null) return (PhoneLoginResult.NotSetUp, null, null);
            if (Lockout.LockedUntil(now) is { } until) return (PhoneLoginResult.LockedOut, null, until);

            var phone = FindPhone(deviceToken);
            if (phone is null) return (PhoneLoginResult.UnknownPhone, null, null);

            if (!PinHasher.Verify(pin, _state.PinHash))
            {
                Lockout.RecordFailure(now);
                return (PhoneLoginResult.WrongPin, null, Lockout.LockedUntil(now));
            }

            Lockout.RecordSuccess();
            Touch(phone.Id, now);
            return (PhoneLoginResult.Ok, NewSession(phone.Id, now), null);
        }
    }

    public void Logout(string? sessionToken)
    {
        if (sessionToken is not null) _sessions.TryRemove(SecretTokens.Hash(sessionToken), out _);
    }

    /// <summary>The phone behind a request, or null when not signed in (or phone access is off).</summary>
    public PhoneCaller? Authenticate(string? deviceToken, string? sessionToken, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(sessionToken)) return null;
        PhoneAccessState state;
        lock (_gate) state = _state;
        if (!state.Enabled) return null;

        var key = SecretTokens.Hash(sessionToken);
        if (!_sessions.TryGetValue(key, out var s)) return null;
        if (now - s.LastSeen > SessionIdle || now - s.Created > SessionMax)
        {
            _sessions.TryRemove(key, out _);
            return null;
        }

        var phone = FindPhone(deviceToken);
        if (phone is null || phone.Id != s.DeviceId) return null;

        _sessions[key] = s with { LastSeen = now };
        return new PhoneCaller(phone.Id, phone.Name, state.Permissions);
    }

    /// <summary>True when the cookie belongs to a paired phone (to show the PIN screen instead of pairing).</summary>
    public bool IsPairedDevice(string? deviceToken)
    {
        lock (_gate) return FindPhone(deviceToken) is not null;
    }

    private PairedPhone? FindPhone(string? deviceToken) =>
        string.IsNullOrEmpty(deviceToken) ? null : _state.Phones.FirstOrDefault(p => SecretTokens.Matches(deviceToken, p.TokenHash));

    private string NewSession(string deviceId, DateTimeOffset now)
    {
        var token = SecretTokens.New();
        _sessions[SecretTokens.Hash(token)] = (deviceId, now, now);
        return token;
    }

    private void Touch(string deviceId, DateTimeOffset now) =>
        Save(_state with { Phones = _state.Phones.Select(p => p.Id == deviceId ? p with { LastUsedUtc = now.ToString("o") } : p).ToList() });

    private static string CleanName(string? name)
    {
        var n = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (n.Length == 0) n = "Phone";
        return n.Length > 40 ? n[..40] : n;
    }
}
