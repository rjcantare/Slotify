using System.Security.Cryptography;
using System.Text;

namespace RentalServer.Core.PhoneAccess;

/// <summary>
/// The owner PIN for phone access. Separate from the tablet admin password on
/// purpose: that one is published as retained config on the (anonymous) broker.
/// Stored as PBKDF2-SHA256 with a random salt; compared in constant time.
/// </summary>
public static class PinHasher
{
    public const int Iterations = 120_000;
    public const int MinLength = 6;
    public const int MaxLength = 12;

    /// <summary>Throws ArgumentException with an operator-facing message.</summary>
    public static void Validate(string? pin)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length < MinLength || pin.Length > MaxLength || !pin.All(char.IsAsciiDigit))
        {
            throw new ArgumentException($"Use a PIN of {MinLength} to {MaxLength} digits.");
        }
    }

    public static string Hash(string pin)
    {
        Validate(pin);
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string? pin, string? stored)
    {
        if (string.IsNullOrEmpty(pin) || string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Random device / session tokens. Only their SHA-256 is ever stored.</summary>
public static class SecretTokens
{
    public static string New() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool Matches(string? token, string? storedHash) =>
        !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(storedHash) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(token)), Encoding.ASCII.GetBytes(storedHash));
}

/// <summary>
/// Locks out PIN / pairing-code guessing. Counted globally (not per IP):
/// on a shared Wi-Fi an attacker can change IP freely.
/// </summary>
public sealed class FailureLockout
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private int _failures;
    private DateTimeOffset? _lockedUntil;

    /// <summary>When locked, the time it ends; otherwise null.</summary>
    public DateTimeOffset? LockedUntil(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_lockedUntil is { } until && until > now) return until;
            if (_lockedUntil is not null) { _lockedUntil = null; _failures = 0; }
            return null;
        }
    }

    public void RecordFailure(DateTimeOffset now)
    {
        lock (_gate)
        {
            _failures++;
            if (_failures >= MaxFailures)
            {
                _lockedUntil = now + LockFor;
            }
        }
    }

    public void RecordSuccess()
    {
        lock (_gate) { _failures = 0; _lockedUntil = null; }
    }
}

/// <summary>
/// One pairing code at a time: 6 random digits, single use, valid 5 minutes,
/// voided after 5 wrong tries. Only the server PC (loopback) can create one.
/// </summary>
public sealed class PairingCodes
{
    public static readonly TimeSpan ValidFor = TimeSpan.FromMinutes(5);
    public const int MaxWrongTries = 5;

    private readonly object _gate = new();
    private string? _code;
    private DateTimeOffset _expires;
    private int _wrongTries;

    public (string Code, DateTimeOffset Expires) Create(DateTimeOffset now)
    {
        lock (_gate)
        {
            _code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _expires = now + ValidFor;
            _wrongTries = 0;
            return (_code, _expires);
        }
    }

    /// <summary>The current code and its expiry, if one is still valid.</summary>
    public (string Code, DateTimeOffset Expires)? Current(DateTimeOffset now)
    {
        lock (_gate)
        {
            return _code is not null && now < _expires ? (_code, _expires) : null;
        }
    }

    public void Cancel()
    {
        lock (_gate) { _code = null; }
    }

    /// <summary>True (and the code is used up) when it matches and is still valid.</summary>
    public bool TryConsume(string? code, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_code is null || now >= _expires) { _code = null; return false; }
            var ok = code is not null && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(code.Trim().PadRight(6)), Encoding.ASCII.GetBytes(_code));
            if (ok) { _code = null; return true; }
            if (++_wrongTries >= MaxWrongTries) _code = null;
            return false;
        }
    }
}

/// <summary>What the owner lets paired phones do. Viewing is always allowed.</summary>
public sealed record PhonePermissions(bool AddRemoveTime, bool TransferClearTime, bool RestartApp, bool PowerPc)
{
    /// <summary>The defaults the owner approved: time actions and restart on, reboot/shut down off.</summary>
    public static PhonePermissions Default { get; } = new(true, true, true, false);
}

/// <summary>A permission a phone request needs. Endpoints not tagged at all are local-only.</summary>
public enum PhoneNeed { View, AddRemoveTime, TransferClearTime, RestartApp, PowerPc }

public static class PhoneAuthorizer
{
    public static bool Allows(PhonePermissions p, PhoneNeed need) => need switch
    {
        PhoneNeed.View => true,
        PhoneNeed.AddRemoveTime => p.AddRemoveTime,
        PhoneNeed.TransferClearTime => p.TransferClearTime,
        PhoneNeed.RestartApp => p.RestartApp,
        PhoneNeed.PowerPc => p.PowerPc,
        _ => false
    };

    /// <summary>/api/units/batch: add/remove need time rights; clear needs clear rights.</summary>
    public static PhoneNeed? ForBatchOp(string? op) => op switch
    {
        "add" or "remove" => PhoneNeed.AddRemoveTime,
        "clear" => PhoneNeed.TransferClearTime,
        _ => null
    };

    /// <summary>/api/units/command: restart vs reboot/shutdown.</summary>
    public static PhoneNeed? ForCommandOp(string? op) => op switch
    {
        "restart" => PhoneNeed.RestartApp,
        "reboot" or "shutdown" => PhoneNeed.PowerPc,
        _ => null
    };
}
