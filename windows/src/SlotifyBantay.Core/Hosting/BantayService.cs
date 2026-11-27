using System.Text.RegularExpressions;
using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Live;
using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Security;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay.Core.Hosting;

public sealed record BantayOptions(
    string BantayDbPath,
    string RentalDbPath,
    TimeProvider Clock,
    IBantayLog Log,
    ISecretProtector Protector,
    Func<string, ITelegramClient> ClientFactory,
    IServerProcessProbe ServerProbe,
    HostTimings Timings,
    MqttWatcherOptions? Mqtt = null);

public sealed record TokenSaveResult(bool Ok, string Message);

/// <summary>
/// Everything the tray app needs, wired together. The WPF layer only calls this, so the
/// behaviour behind each button is unit-tested here.
/// </summary>
public sealed partial class BantayService : IAsyncDisposable
{
    public const string TestMessage = "🧪 Test lang po ito mula sa Slotify Bantay. Gumagana!";

    private readonly BantayOptions _options;
    private readonly TokenStore _tokens;
    private readonly BantayEngine _engine;
    private readonly MqttWatcher? _watcher;
    private readonly StateRepository _state;
    private readonly BantayHost _host;
    private volatile ITelegramClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _running;

    private BantayService(BantayOptions options, BantayDatabase db)
    {
        _options = options;
        _tokens = new TokenStore(db, options.Protector);
        Chats = new ChatRepository(db, options.Clock);
        Pairing = new PairingService(Chats, options.Clock);
        Outbox = new MessageOutbox(db, options.Clock);
        var state = _state = new StateRepository(db);
        Live = new ShopState();
        _engine = new BantayEngine(Live, new AlertDispatcher(db, Outbox, Chats, options.Clock, options.Log),
            options.ServerProbe, options.RentalDbPath, options.Clock, options.Log);
        _watcher = options.Mqtt is null ? null : new MqttWatcher(options.Mqtt, _engine.Post, options.Clock, options.Log);
        if (_watcher is not null) _watcher.ConnectionChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        var status = new ShopStatusProvider(options.RentalDbPath, options.Clock, options.ServerProbe, Live, () => MqttConnected);
        var processor = new UpdateProcessor(Chats, Pairing, status, Outbox, state, options.Log);
        var sender = new OutboxSender(Outbox, () => _client, options.Clock, options.Log, Chats);
        _host = new BantayHost(() => _client, processor, sender, Outbox, state, options.Clock, options.Log, options.Timings,
            _engine, _watcher);
        _host.HealthChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised from background threads when Telegram health changes.</summary>
    public event EventHandler? Changed;

    public ChatRepository Chats { get; }

    public PairingService Pairing { get; }

    public MessageOutbox Outbox { get; }

    public ITelegramClient? CurrentClient => _client;

    public bool HasToken => _client is not null;

    public TelegramHealth Health => _host.Health;

    public string? BotUsername => _host.BotUsername;

    public PairingCode? CurrentPairingCode => Pairing.Current;

    public static async Task<BantayService> CreateAsync(BantayOptions options, CancellationToken ct = default)
    {
        var db = new BantayDatabase(options.BantayDbPath);
        await db.InitializeAsync(ct);
        var svc = new BantayService(options, db);
        var token = await svc._tokens.LoadAsync(ct);
        if (token is not null) svc._client = options.ClientFactory(token);
        return svc;
    }

    public void Start()
    {
        if (_running is not null) return;
        _cts = new CancellationTokenSource();
        _running = Task.Run(() => _host.RunAsync(_cts.Token));
        _options.Log.Info("Slotify Bantay started.");
    }

    public async Task<TokenSaveResult> SaveTokenAsync(string token, CancellationToken ct = default)
    {
        token = (token ?? "").Trim();
        if (!TokenShape().IsMatch(token))
        {
            return new TokenSaveResult(false, "Mukhang mali ang token. Ganito dapat ang itsura: 123456789:ABCdef...");
        }

        var candidate = _options.ClientFactory(token);
        BotInfo me;
        try
        {
            me = await candidate.GetMeAsync(ct);
        }
        catch (TelegramApiException ex) when (ex.IsUnauthorized || ex.ErrorCode == 404)
        {
            return new TokenSaveResult(false, "Mali ang token. Kopyahin ulit nang buo mula sa @BotFather.");
        }
        catch (TelegramNetworkException)
        {
            return new TokenSaveResult(false, "Hindi maabot ang Telegram. Tingnan ang internet at subukan ulit.");
        }
        catch (TelegramApiException ex)
        {
            return new TokenSaveResult(false, $"Telegram error: {ex.Description}");
        }

        // Update ids are per bot. The bot id is the part before ':' and survives a BotFather
        // /revoke, so only a genuinely different bot needs the offset reset (otherwise every
        // message to the new bot would be skipped as "already seen").
        var previous = await _tokens.LoadAsync(ct);
        if (previous is not null && BotIdOf(previous) != BotIdOf(token))
        {
            await _state.ResetTelegramOffsetAsync(ct);
            _options.Log.Info("Different bot configured; Telegram update offset reset.");
        }

        await _tokens.SaveAsync(token, ct);
        _client = candidate;
        _options.Log.Info($"Bot token saved for @{me.Username}.");
        Changed?.Invoke(this, EventArgs.Empty);
        return new TokenSaveResult(true, $"Bot: @{me.Username} ✓");
    }

    public async Task ClearTokenAsync(CancellationToken ct = default)
    {
        await _tokens.ClearAsync(ct);
        _client = null;
        _options.Log.Info("Bot token removed.");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public PairingCode StartPairing()
    {
        var code = Pairing.StartPairing();
        _options.Log.Info("Pairing code created (valid 10 min).");
        return code;
    }

    public async Task<string> SendTestMessageAsync(CancellationToken ct = default)
    {
        var chats = await Chats.ChatIdsAsync(ct);
        if (chats.Count == 0) return "Wala pang naka-pair na chat. Gumawa muna ng pairing code.";
        await Outbox.EnqueueAsync(OutboxKind.Test, TestMessage, chats, ct: ct);
        return $"Naka-queue ang test message para sa {chats.Count} chat.";
    }

    public Task<int> PendingCountAsync(CancellationToken ct = default) => Outbox.PendingCountAsync(ct);

    public Task<SchemaCheckResult> CheckSlotifyAsync(CancellationToken ct = default) =>
        SchemaGuard.CheckAsync(_options.RentalDbPath, ct);

    public bool IsServerRunning() => _engine.ServerRunning ?? _options.ServerProbe.IsRunning();

    /// <summary>Live MQTT view of the shop (week 2).</summary>
    public ShopState Live { get; }

    public bool MqttEnabled => _watcher is not null;

    public bool MqttConnected => _watcher?.IsConnected ?? false;

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { if (_running is not null) await _running; }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        if (_watcher is not null) await _watcher.DisposeAsync();
        _options.Log.Info("Slotify Bantay stopped.");
    }

    private static string BotIdOf(string token) => token.Split(':', 2)[0];

    [GeneratedRegex(@"^\d+:[A-Za-z0-9_-]+$")]
    private static partial Regex TokenShape();
}
