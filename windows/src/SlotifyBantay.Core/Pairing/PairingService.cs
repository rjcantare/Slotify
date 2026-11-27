using System.Security.Cryptography;

namespace SlotifyBantay.Core.Pairing;

public sealed record PairingCode(string Code, DateTimeOffset ExpiresAt);

public enum PairOutcome { Paired, AlreadyPaired, NoActiveCode, MissingCode, WrongCode, LockedOut, Full }

/// <param name="Reply">Taglish reply for the chat, or null when Bantay should stay silent.</param>
public sealed record PairResult(PairOutcome Outcome, string? Reply);

/// <summary>
/// Spec §4.1 pairing: the owner clicks "Gumawa ng pairing code" on the server PC, then sends
/// /pair 123456 to the bot within 10 minutes. The code lives only in memory, is single use,
/// and is cancelled after 5 wrong tries (anyone can find a bot by its username).
/// </summary>
public sealed class PairingService
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    public const int MaxWrongAttempts = 5;

    public const string WrongCodeReply = "❌ Mali o expired ang code. Gumawa ng bagong code sa Bantay settings sa server PC.";
    public const string LockedOutReply = "❌ Masyadong maraming maling code. Gumawa ng bagong code sa Bantay settings sa server PC.";
    public const string FullReply = "Puno na ang listahan (3 chats). Mag-remove muna sa Bantay settings.";
    public const string PairedReply = "✅ Paired na! Dito na ipapadala ng Slotify Bantay ang alerts at report.\nI-type ang /status para makita ang shop, o /help para sa listahan ng commands.";
    public const string AlreadyPairedReply = "Paired na ang chat na ito. I-type ang /status.";
    public const string HowToPairReply =
        "Para i-pair ang chat na ito, i-send ang code na nasa Bantay settings:\n/pair 123456\n" +
        "Sa group, idagdag ang pangalan ng bot: /pair@PangalanNgBot 123456";

    private readonly ChatRepository _chats;
    private readonly TimeProvider _clock;
    private readonly Func<int> _nextCode;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PairingCode? _current;
    private int _wrongAttempts;

    public PairingService(ChatRepository chats, TimeProvider clock, Func<int>? codeGenerator = null)
    {
        _chats = chats;
        _clock = clock;
        _nextCode = codeGenerator ?? (() => RandomNumberGenerator.GetInt32(0, 1_000_000));
    }

    public event EventHandler<PairedChat>? Paired;

    /// <summary>The active code, or null if none / expired / used / locked out.</summary>
    public PairingCode? Current
    {
        get
        {
            var c = _current;
            return c is not null && _clock.GetUtcNow() < c.ExpiresAt ? c : null;
        }
    }

    public PairingCode StartPairing()
    {
        var code = new PairingCode((_nextCode() % 1_000_000).ToString("D6"), _clock.GetUtcNow().Add(CodeLifetime));
        _gate.Wait();
        try
        {
            _current = code;
            _wrongAttempts = 0;
        }
        finally { _gate.Release(); }

        return code;
    }

    public void CancelPairing()
    {
        _gate.Wait();
        try { _current = null; }
        finally { _gate.Release(); }
    }

    public async Task<PairResult> TryPairAsync(long chatId, string? chatType, string? label, string? codeText, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (await _chats.IsPairedAsync(chatId, ct))
            {
                return new PairResult(PairOutcome.AlreadyPaired, AlreadyPairedReply);
            }

            if (Current is not { } active)
            {
                _current = null;
                // Silent: with no code on screen, nobody legitimate is pairing right now.
                return new PairResult(PairOutcome.NoActiveCode, null);
            }

            var entered = new string((codeText ?? "").Where(char.IsAsciiDigit).ToArray());
            if (entered.Length == 0)
            {
                return new PairResult(PairOutcome.MissingCode, HowToPairReply);
            }

            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(entered), System.Text.Encoding.ASCII.GetBytes(active.Code)))
            {
                if (++_wrongAttempts >= MaxWrongAttempts)
                {
                    _current = null;
                    return new PairResult(PairOutcome.LockedOut, LockedOutReply);
                }

                return new PairResult(PairOutcome.WrongCode, WrongCodeReply);
            }

            var isGroup = chatType is "group" or "supergroup";
            var added = await _chats.TryAddAsync(chatId, isGroup, label, ct);
            if (added is null)
            {
                return new PairResult(PairOutcome.Full, FullReply); // keep the code for after a removal
            }

            _current = null;
            Paired?.Invoke(this, added);
            return new PairResult(PairOutcome.Paired, PairedReply);
        }
        finally
        {
            _gate.Release();
        }
    }
}
