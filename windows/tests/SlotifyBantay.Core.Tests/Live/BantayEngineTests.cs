using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Live;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Live;

public sealed class BantayEngineTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 14, 0);
    private readonly ListLog _log = new();
    private readonly SwitchProbe _probe = new() { Running = true };
    private MessageOutbox _outbox = null!;
    private BantayEngine _engine = null!;
    private ShopState _state = null!;
    private SlotifyRentalDb _rental = null!;

    public async Task InitializeAsync()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        _outbox = new MessageOutbox(db, _clock);
        var chats = new ChatRepository(db, _clock);
        await chats.TryAddAsync(7, false, "Rain");
        _rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await _rental.Stations.UpsertOnlineAsync("pc-07", "pc", "1.3.0", SlotifyRentalDb.Ts(_clock.GetUtcNow()));
        await _rental.ExecAsync("UPDATE stations SET display_name = 'VIP-7' WHERE station_id = 'pc-07';");
        _state = new ShopState();
        _engine = new BantayEngine(
            _state,
            new AlertDispatcher(db, _outbox, chats, _clock, _log),
            _probe,
            _rental.Path,
            _clock,
            _log,
            bootedAt: () => _clock.GetUtcNow().AddDays(-1));
    }

    public Task DisposeAsync()
    {
        _dir.Dispose();
        return Task.CompletedTask;
    }

    private async Task<List<string>> AlertTextsAsync() =>
        (await _outbox.GetPendingAsync()).Where(r => r.Kind == OutboxKind.Alert).Select(r => r.Text).ToList();

    [Fact]
    public async Task Pc_dropping_mid_session_becomes_a_queued_alert_with_the_slotify_display_name()
    {
        await _engine.RefreshLabelsAsync();
        var now = _clock.GetUtcNow();
        await _engine.ProcessAsync(new StationStatusSignal("pc-07", true, now, false));
        await _engine.ProcessAsync(new SessionSignal("pc-07", false, 1380, now, now, false));
        await _engine.ProcessAsync(new StationStatusSignal("pc-07", false, now, false));

        _clock.Advance(TimeSpan.FromSeconds(60));
        await _engine.TickAsync();

        Assert.Equal(new[] { "⚠️ VIP-7 nag-offline habang may 23 min pa. Na-unplug, na-kill ang client, o nawalan ng kuryente?" },
            await AlertTextsAsync());
        Assert.False(_state.GetStation("pc-07")!.Online);
    }

    [Fact]
    public async Task Server_app_missing_is_detected_by_polling()
    {
        _probe.Running = false;
        await _engine.PollServerAsync();
        _clock.Advance(TimeSpan.FromMinutes(2));
        await _engine.PollServerAsync();
        await _engine.TickAsync();

        Assert.Contains("🛑 Hindi tumatakbo ang Slotify server app. Walang makakapag-hulog.", await AlertTextsAsync());
        Assert.False(_engine.ServerRunning);
    }

    [Fact]
    public async Task Startup_power_gap_is_reported_once()
    {
        var lastAlive = _clock.GetUtcNow().AddMinutes(-26);
        var engine = new BantayEngine(
            new ShopState(),
            new AlertDispatcher(new BantayDatabase(_dir.File("bantay.db")), _outbox,
                new ChatRepository(new BantayDatabase(_dir.File("bantay.db")), _clock), _clock, _log),
            _probe, _rental.Path, _clock, _log, bootedAt: () => _clock.GetUtcNow().AddMinutes(-1));

        await engine.CheckPowerGapAsync(lastAlive);

        Assert.Equal(new[] { "🔌 Naka-off ang server PC mula 1:34 PM hanggang 1:59 PM (25 min). Brownout?" }, await AlertTextsAsync());
    }

    [Fact]
    public async Task Run_loop_processes_posted_signals_and_ticks_without_crashing_on_bad_input()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = _engine.RunAsync(new EngineTimings(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), TimeSpan.FromMinutes(1)), cts.Token);

        _engine.Post(new AcceptorStatusSignal("coin-01", false, _clock.GetUtcNow(), true));
        while (_state.CoinBoxOnline is null) await Task.Delay(20, cts.Token); // processed before time moves
        _clock.Advance(TimeSpan.FromMinutes(3));
        while ((await AlertTextsAsync()).Count == 0) await Task.Delay(20, cts.Token);
        cts.Cancel();
        await run;

        Assert.Equal(new[] { "⚠️ Offline ang coin box. Hindi makakapaghulog ang customers." }, await AlertTextsAsync());
        Assert.False(_state.CoinBoxOnline);
    }

    private sealed class SwitchProbe : IServerProcessProbe
    {
        public bool Running { get; set; }
        public bool IsRunning() => Running;
    }
}
