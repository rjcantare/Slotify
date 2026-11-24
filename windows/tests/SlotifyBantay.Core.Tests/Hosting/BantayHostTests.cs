using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Hosting;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Hosting;

public sealed class BantayHostTests : IAsyncLifetime
{
    private static readonly HostTimings Fast = new(
        IdlePoll: TimeSpan.FromMilliseconds(20),
        SendInterval: TimeSpan.FromMilliseconds(50),
        Heartbeat: TimeSpan.FromMilliseconds(50),
        ErrorBackoff: TimeSpan.FromMilliseconds(50),
        LongPollSeconds: 1);

    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 42);
    private readonly FakeTelegramClient _telegram = new();
    private readonly ListLog _log = new();
    private BantayDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new BantayDatabase(_dir.File("bantay.db"));
        await _db.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _dir.Dispose();
        return Task.CompletedTask;
    }

    private (BantayHost Host, PairingService Pairing, StateRepository State) Build(
        Func<ITelegramClient?> client, string rentalDbPath, bool serverRunning = true)
    {
        var chats = new ChatRepository(_db, _clock);
        var pairing = new PairingService(chats, _clock, () => 123456);
        var outbox = new MessageOutbox(_db, _clock);
        var state = new StateRepository(_db);
        var status = new ShopStatusProvider(rentalDbPath, _clock, new FixedProbe(serverRunning));
        var processor = new UpdateProcessor(chats, pairing, status, outbox, state, _log);
        var sender = new OutboxSender(outbox, client, _clock, _log);
        var host = new BantayHost(client, processor, sender, outbox, state, _clock, _log, Fast);
        return (host, pairing, state);
    }

    [Fact]
    public async Task Pair_then_status_round_trip_over_fake_telegram()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.Stations.UpsertOnlineAsync("pc-01", "pc", "1.3.0", SlotifyRentalDb.Ts(_clock.GetUtcNow()));
        await rental.AddCoinAsync("pc-01", 20, _clock.GetUtcNow());
        var (host, pairing, state) = Build(() => _telegram, rental.Path);
        pairing.StartPairing();
        _telegram.PushMessage(7, "/pair 123456");
        _telegram.PushMessage(7, "/status");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = host.RunAsync(cts.Token);
        await WaitUntilAsync(() => _telegram.SentSnapshot().Count >= 2, cts.Token);
        cts.Cancel();
        await run;

        var sent = _telegram.SentSnapshot();
        Assert.StartsWith("✅ Paired na!", sent[0].Text);
        Assert.Contains("PC-01 ⏸ idle", sent[1].Text);
        Assert.Contains("Kita ngayong araw: ₱20", sent[1].Text);
        Assert.All(sent, s => Assert.Equal(7, s.ChatId));
        Assert.True(await state.GetTelegramOffsetAsync() > 0);
        Assert.Equal(TelegramHealth.Online, host.Health);
    }

    [Fact]
    public async Task Without_a_token_host_idles_reports_no_token_and_still_heartbeats()
    {
        var (host, _, state) = Build(() => null, _dir.File("missing-rental.db"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = host.RunAsync(cts.Token);
        await WaitUntilAsync(() => host.Health == TelegramHealth.NoToken, cts.Token);
        while (await state.GetLastAliveAtAsync() is null) await Task.Delay(20, cts.Token);
        cts.Cancel();
        await run;

        Assert.Equal(_clock.GetUtcNow(), await state.GetLastAliveAtAsync());
    }

    [Fact]
    public async Task Network_errors_do_not_kill_the_host()
    {
        var flaky = new FlakyClient(_telegram, failuresBeforeWorking: 3);
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        var (host, pairing, _) = Build(() => flaky, rental.Path);
        pairing.StartPairing();
        _telegram.PushMessage(7, "/pair 123456");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = host.RunAsync(cts.Token);
        await WaitUntilAsync(() => _telegram.SentSnapshot().Count >= 1, cts.Token);
        cts.Cancel();
        await run;

        Assert.Contains(_log.Lines, l => l.Contains("no internet (test)"));
    }

    [Fact]
    public async Task Startup_reports_the_power_gap_before_the_heartbeat_overwrites_it_and_catches_sleep_while_running()
    {
        var chats = new ChatRepository(_db, _clock);
        await chats.TryAddAsync(7, false, "Rain");
        var state = new StateRepository(_db);
        await state.SetLastAliveAtAsync(_clock.GetUtcNow().AddMinutes(-26));
        var bootedAt = _clock.GetUtcNow().AddMinutes(-1); // Windows started 1 min ago, after the last heartbeat
        var outbox = new MessageOutbox(_db, _clock);
        var engine = new SlotifyBantay.Core.Live.BantayEngine(new SlotifyBantay.Core.Live.ShopState(),
            new SlotifyBantay.Core.Alerts.AlertDispatcher(_db, outbox, chats, _clock, _log),
            new FixedProbe(true), _dir.File("none.db"), _clock, _log, bootedAt: () => bootedAt);
        var pairing = new PairingService(chats, _clock);
        var processor = new UpdateProcessor(chats, pairing, new DelegateStatusProvider(_ => Task.FromResult("")), outbox, state, _log);
        var host = new BantayHost(() => null, processor, new OutboxSender(outbox, () => null, _clock, _log),
            outbox, state, _clock, _log, Fast, engine);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = host.RunAsync(cts.Token);
        while ((await outbox.GetPendingAsync()).Count == 0) await Task.Delay(20, cts.Token);
        Assert.Contains("Naka-off ang server PC", (await outbox.GetPendingAsync())[0].Text);

        _clock.Advance(TimeSpan.FromMinutes(5)); // PC slept between two heartbeats
        while ((await outbox.GetPendingAsync()).Count < 2) await Task.Delay(20, cts.Token);
        cts.Cancel();
        await run;

        Assert.StartsWith("⏸ Hindi nakabantay ang Bantay", (await outbox.GetPendingAsync())[1].Text);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(20, ct);
        }
    }

    private sealed class FixedProbe(bool running) : IServerProcessProbe
    {
        public bool IsRunning() => running;
    }

    private sealed class FlakyClient(ITelegramClient inner, int failuresBeforeWorking) : ITelegramClient
    {
        private int _failures;

        public Task<BotInfo> GetMeAsync(CancellationToken ct = default) => inner.GetMeAsync(ct);

        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSec, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _failures) <= failuresBeforeWorking)
            {
                throw new TelegramNetworkException("no internet (test)");
            }

            return inner.GetUpdatesAsync(offset, timeoutSec, ct);
        }

        public Task SendMessageAsync(long chatId, string text, CancellationToken ct = default) =>
            inner.SendMessageAsync(chatId, text, ct);
    }
}
