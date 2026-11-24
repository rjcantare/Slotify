using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using MQTTnet.Server;
using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Live;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Mqtt;

/// <summary>
/// Spec §7 integration test: a real MQTT broker (in-process, random localhost port) with
/// Slotify-shaped retained and live messages, a PC client with a real LWT, through the real
/// MqttWatcher → BantayEngine → outbox. No internet involved.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MqttWatcherIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly EngineTimings FastEngine = new(TimeSpan.FromMilliseconds(25), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));

    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 14, 0);
    private readonly ListLog _log = new();
    private readonly ConcurrentBag<string> _publishersSeen = [];
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));
    private readonly MqttClientFactory _clients = new();
    private int _port;
    private MqttServer _broker = null!;
    private MessageOutbox _outbox = null!;
    private ShopState _state = null!;
    private BantayEngine _engine = null!;
    private MqttWatcher _watcher = null!;
    private Task _running = Task.CompletedTask;

    public async Task InitializeAsync()
    {
        _port = FreePort();
        _broker = await StartBrokerAsync(_port);

        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        _outbox = new MessageOutbox(db, _clock);
        var chats = new ChatRepository(db, _clock);
        await chats.TryAddAsync(7, false, "Rain");
        _state = new ShopState();
        _engine = new BantayEngine(_state, new AlertDispatcher(db, _outbox, chats, _clock, _log),
            new AlwaysRunning(), _dir.File("no-rental.db"), _clock, _log);
        _watcher = new MqttWatcher(new MqttWatcherOptions("127.0.0.1", _port, "slotify-bantay-test"), _engine.Post, _clock, _log);
    }

    public async Task DisposeAsync()
    {
        _cts.Cancel();
        try { await _running; } catch (OperationCanceledException) { }
        await _watcher.DisposeAsync();
        await _broker.StopAsync();
        _broker.Dispose();
        _dir.Dispose();
    }

    private void StartBantay() =>
        _running = Task.WhenAll(_watcher.RunAsync(_cts.Token), _engine.RunAsync(FastEngine, _cts.Token));

    [Fact]
    public async Task Retained_state_arrives_on_connect_and_is_not_treated_as_news()
    {
        await using var slotify = await ConnectAsync("rental-server-test");
        await PublishAsync(slotify, "rental/station/pc-01/status", """{"online":false,"deviceId":"pc-01"}""", retain: true);
        await PublishAsync(slotify, "rental/station/pc-01/session",
            $$"""{"sessionId":"s1","stationId":"pc-01","locked":false,"remainingSec":1380,"updatedAt":"{{Ts(_clock.GetUtcNow())}}"}""", retain: true);
        await PublishAsync(slotify, "rental/coinacceptor/coin-01/status", """{"online":true,"deviceId":"coin-01"}""", retain: true);

        StartBantay();
        await Until(() => _state.GetStation("pc-01")?.Session is not null && _state.CoinBoxOnline == true);

        Assert.False(_state.GetStation("pc-01")!.Online);
        Assert.True(_state.GetStation("pc-01")!.Session!.Retained);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(200);
        Assert.Empty(await _outbox.GetPendingAsync()); // already offline before Bantay: A4a's job, not A2
    }

    [Fact]
    public async Task Pc_with_paid_time_losing_power_triggers_A2_through_its_real_LWT()
    {
        StartBantay();
        await Until(() => _watcher.IsConnected);
        await using var slotify = await ConnectAsync("rental-server-test");
        var pc = await ConnectStationAsync("pc-07");
        await Until(() => _state.GetStation("pc-07")?.Online == true);
        await PublishAsync(slotify, "rental/station/pc-07/session",
            $$"""{"sessionId":"s7","stationId":"pc-07","locked":false,"remainingSec":1380,"updatedAt":"{{Ts(_clock.GetUtcNow())}}"}""", retain: true);
        await Until(() => _state.GetStation("pc-07")?.Session is not null);

        pc.Dispose(); // pulled plug: no DISCONNECT packet, so the broker publishes the LWT
        await Until(() => _state.GetStation("pc-07")?.Online == false);
        _clock.Advance(TimeSpan.FromSeconds(61));

        await Until(() => _outbox.GetPendingAsync().Result.Count > 0);
        Assert.Equal("⚠️ PC-07 nag-offline habang may 23 min pa. Na-unplug, na-kill ang client, o nawalan ng kuryente?",
            Assert.Single(await _outbox.GetPendingAsync()).Text);
    }

    [Fact]
    public async Task Pc_that_reconnects_within_the_grace_period_does_not_alert()
    {
        StartBantay();
        await Until(() => _watcher.IsConnected);
        await using var slotify = await ConnectAsync("rental-server-test");
        var pc = await ConnectStationAsync("pc-08");
        await PublishAsync(slotify, "rental/station/pc-08/session",
            $$"""{"sessionId":"s8","stationId":"pc-08","locked":false,"remainingSec":900,"updatedAt":"{{Ts(_clock.GetUtcNow())}}"}""", retain: true);
        await Until(() => _state.GetStation("pc-08")?.Session is not null);

        pc.Dispose();
        await Until(() => _state.GetStation("pc-08")?.Online == false);
        _clock.Advance(TimeSpan.FromSeconds(20));
        using var back = await ConnectStationAsync("pc-08");
        await Until(() => _state.GetStation("pc-08")?.Online == true);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(200);

        Assert.Empty(await _outbox.GetPendingAsync());
    }

    [Fact]
    public async Task Watcher_reconnects_after_the_broker_restarts_and_never_publishes()
    {
        StartBantay();
        await Until(() => _watcher.IsConnected);

        await _broker.StopAsync();
        _broker.Dispose();
        await Until(() => !_watcher.IsConnected);
        _broker = await StartBrokerAsync(_port);
        await Until(() => _watcher.IsConnected, TimeSpan.FromSeconds(30));

        await using var slotify = await ConnectAsync("rental-server-test");
        await PublishAsync(slotify, "rental/coinacceptor/coin-01/status", """{"online":false,"deviceId":"coin-01"}""", retain: true);
        await Until(() => _state.CoinBoxOnline == false);

        Assert.DoesNotContain("slotify-bantay-test", _publishersSeen);
    }

    // ---------- helpers ----------

    private async Task<MqttServer> StartBrokerAsync(int port)
    {
        var options = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port).Build();
        var broker = new MqttServerFactory().CreateMqttServer(options);
        broker.InterceptingPublishAsync += e =>
        {
            if (!string.IsNullOrEmpty(e.ClientId)) _publishersSeen.Add(e.ClientId);
            return Task.CompletedTask;
        };
        await broker.StartAsync();
        return broker;
    }

    private async Task<DisposableClient> ConnectAsync(string clientId, Action<MqttClientOptionsBuilder>? configure = null)
    {
        var client = _clients.CreateMqttClient();
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", _port)
            .WithClientId(clientId)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession(true);
        configure?.Invoke(builder);
        await client.ConnectAsync(builder.Build(), _cts.Token);
        return new DisposableClient(client);
    }

    /// <summary>Like Slotify's Windows client: retained LWT, then a retained online status.</summary>
    private async Task<DisposableClient> ConnectStationAsync(string stationId)
    {
        var station = await ConnectAsync($"station-{stationId}-{Guid.NewGuid():N}", b => b
            .WithWillTopic($"rental/station/{stationId}/status")
            .WithWillPayload($$"""{"online":false,"deviceId":"{{stationId}}"}""")
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithWillRetain(true)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(5)));
        await PublishAsync(station, $"rental/station/{stationId}/status",
            $$"""{"online":true,"deviceId":"{{stationId}}","deviceType":"pc","appVersion":"1.3.0","uptimeSec":10}""", retain: true);
        return station;
    }

    private Task PublishAsync(DisposableClient client, string topic, string payload, bool retain) =>
        client.Inner.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain).Build(), _cts.Token);

    private async Task Until(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? Wait);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met. Log:\n" + string.Join("\n", _log.Lines));
            await Task.Delay(25, _cts.Token);
        }
    }

    private static string Ts(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private sealed class AlwaysRunning : IServerProcessProbe
    {
        public bool IsRunning() => true;
    }

    /// <summary>Dispose() = abrupt socket close (no DISCONNECT), DisposeAsync() = polite disconnect.</summary>
    private sealed class DisposableClient(IMqttClient inner) : IDisposable, IAsyncDisposable
    {
        public IMqttClient Inner { get; } = inner;

        public void Dispose() => Inner.Dispose();

        public async ValueTask DisposeAsync()
        {
            if (Inner.IsConnected)
            {
                try { await Inner.DisconnectAsync(); } catch { /* already gone */ }
            }

            Inner.Dispose();
        }
    }
}
