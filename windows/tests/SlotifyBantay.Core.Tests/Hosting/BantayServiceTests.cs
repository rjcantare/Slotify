using System.Text;
using SlotifyBantay.Core.Hosting;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Security;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Telegram;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Hosting;

public sealed class BantayServiceTests : IDisposable
{
    private const string GoodToken = "111:good";
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
    private readonly FakeTelegramClient _telegram = new();
    private readonly List<string> _tokensUsed = [];

    public void Dispose() => _dir.Dispose();

    private Task<BantayService> CreateAsync(Func<string, ITelegramClient>? factory = null) =>
        BantayService.CreateAsync(new BantayOptions(
            BantayDbPath: _dir.File("bantay.db"),
            RentalDbPath: _dir.File("rental.db"),
            Clock: _clock,
            Log: new ListLog(),
            Protector: new PlainProtector(),
            ClientFactory: factory ?? (t => { _tokensUsed.Add(t); return _telegram; }),
            ServerProbe: new Probe(),
            Timings: HostTimings.Production));

    [Fact]
    public async Task Fresh_install_has_no_token()
    {
        await using var svc = await CreateAsync();

        Assert.False(svc.HasToken);
        Assert.Null(svc.CurrentClient);
    }

    [Fact]
    public async Task Valid_token_is_checked_with_getMe_saved_and_survives_restart()
    {
        await using (var svc = await CreateAsync())
        {
            var result = await svc.SaveTokenAsync("  " + GoodToken + "  ");

            Assert.True(result.Ok);
            Assert.Equal("Bot: @TestShopBot ✓", result.Message);
            Assert.True(svc.HasToken);
            Assert.Same(_telegram, svc.CurrentClient);
            Assert.Equal(GoodToken, _tokensUsed.Last());
        }

        await using var again = await CreateAsync();
        Assert.True(again.HasToken);
    }

    [Fact]
    public async Task Wrong_token_is_not_saved()
    {
        await using var svc = await CreateAsync(_ => new ThrowingClient(new TelegramApiException(401, "Unauthorized", null)));

        var result = await svc.SaveTokenAsync("111:bad");

        Assert.False(result.Ok);
        Assert.Equal("Mali ang token. Kopyahin ulit nang buo mula sa @BotFather.", result.Message);
        Assert.False(svc.HasToken);
    }

    [Fact]
    public async Task No_internet_while_saving_token_is_explained_and_not_saved()
    {
        await using var svc = await CreateAsync(_ => new ThrowingClient(new TelegramNetworkException("dns")));

        var result = await svc.SaveTokenAsync(GoodToken);

        Assert.False(result.Ok);
        Assert.Equal("Hindi maabot ang Telegram. Tingnan ang internet at subukan ulit.", result.Message);
        Assert.False(svc.HasToken);
    }

    [Fact]
    public async Task Obviously_malformed_token_is_rejected_without_a_network_call()
    {
        await using var svc = await CreateAsync();

        var result = await svc.SaveTokenAsync("hello");

        Assert.False(result.Ok);
        Assert.Empty(_tokensUsed);
    }

    [Fact]
    public async Task Test_message_needs_a_paired_chat()
    {
        await using var svc = await CreateAsync();
        await svc.SaveTokenAsync(GoodToken);

        Assert.Equal("Wala pang naka-pair na chat. Gumawa muna ng pairing code.", await svc.SendTestMessageAsync());
        Assert.Equal(0, await svc.PendingCountAsync());
    }

    [Fact]
    public async Task Test_message_is_queued_for_every_paired_chat()
    {
        await using var svc = await CreateAsync();
        await svc.SaveTokenAsync(GoodToken);
        foreach (var id in new long[] { 7, 8 })
        {
            svc.StartPairing();
            await svc.Pairing.TryPairAsync(id, "private", null, svc.CurrentPairingCode!.Code);
        }

        var message = await svc.SendTestMessageAsync();

        Assert.Equal("Naka-queue ang test message para sa 2 chat.", message);
        var rows = await svc.Outbox.GetPendingAsync();
        Assert.All(rows, r => Assert.Equal(OutboxKind.Test, r.Kind));
        Assert.Equal("🧪 Test lang po ito mula sa Slotify Bantay. Gumagana!", rows[0].Text);
    }

    [Fact]
    public async Task Switching_to_a_different_bot_resets_the_update_offset_but_a_revoked_secret_does_not()
    {
        await using var svc = await CreateAsync();
        var state = new SlotifyBantay.Core.Storage.StateRepository(new SlotifyBantay.Core.Storage.BantayDatabase(_dir.File("bantay.db")));
        await svc.SaveTokenAsync("111:first");
        await state.SetTelegramOffsetAsync(900_000);

        await svc.SaveTokenAsync("111:revokedAndRegenerated"); // same bot id (BotFather /revoke)
        Assert.Equal(900_000, await state.GetTelegramOffsetAsync());

        await svc.SaveTokenAsync("222:otherBot");             // different bot: its update ids start elsewhere
        Assert.Equal(0, await state.GetTelegramOffsetAsync());
    }

    [Fact]
    public async Task Clear_token_disconnects()
    {
        await using var svc = await CreateAsync();
        await svc.SaveTokenAsync(GoodToken);

        await svc.ClearTokenAsync();

        Assert.False(svc.HasToken);
        Assert.Null(svc.CurrentClient);
    }

    [Fact]
    public async Task Mqtt_is_reported_disconnected_when_the_broker_is_unreachable()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nothing listens there now
        await using var svc = await BantayService.CreateAsync(new BantayOptions(
            _dir.File("bantay.db"), _dir.File("rental.db"), _clock, new ListLog(), new PlainProtector(),
            _ => _telegram, new Probe(), HostTimings.Production,
            Mqtt: new SlotifyBantay.Core.Mqtt.MqttWatcherOptions("127.0.0.1", port, "bantay-svc-test")));

        svc.Start();
        await Task.Delay(300);

        Assert.False(svc.MqttConnected);
        Assert.NotNull(svc.Live);
    }

    [Fact]
    public async Task Slotify_check_reports_missing_db()
    {
        await using var svc = await CreateAsync();

        Assert.Equal(SchemaStatus.NotFound, (await svc.CheckSlotifyAsync()).Status);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public byte[] Protect(string secret) => Encoding.UTF8.GetBytes(secret);
        public string Unprotect(byte[] blob) => Encoding.UTF8.GetString(blob);
    }

    private sealed class Probe : IServerProcessProbe
    {
        public bool IsRunning() => true;
    }

    private sealed class ThrowingClient(Exception ex) : ITelegramClient
    {
        public Task<BotInfo> GetMeAsync(CancellationToken ct = default) => throw ex;
        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSec, CancellationToken ct = default) => throw ex;
        public Task SendMessageAsync(long chatId, string text, CancellationToken ct = default) => throw ex;
    }
}
