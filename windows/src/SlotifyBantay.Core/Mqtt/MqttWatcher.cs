using System.Buffers;
using System.Text;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RentalServer.Core.Mqtt;
using SlotifyBantay.Core.Logging;

namespace SlotifyBantay.Core.Mqtt;

public sealed record MqttWatcherOptions(string Host, int Port, string ClientId)
{
    /// <summary>Same broker as Slotify's server (RentalServer/appsettings.json default).</summary>
    public static MqttWatcherOptions Default => new("127.0.0.1", 1883, $"slotify-bantay-{Environment.MachineName}");
}

/// <summary>
/// Listen-only MQTT client. Subscribes to the three Bantay topics and hands every parsed
/// message to <c>onSignal</c>. It never publishes: no LWT, no retained messages, nothing.
/// Clean session, so the retained store gives a fresh snapshot on every (re)connect.
/// </summary>
public sealed class MqttWatcher : IAsyncDisposable
{
    private static readonly TimeSpan HealthCheck = TimeSpan.FromSeconds(2);

    private readonly MqttWatcherOptions _options;
    private readonly Action<MqttSignal> _onSignal;
    private readonly TimeProvider _clock;
    private readonly IBantayLog _log;
    private readonly IMqttClient _client;
    private readonly ReconnectBackoff _backoff = new(); // Slotify's own schedule: 1 s … 60 s
    private volatile bool _connected;

    public MqttWatcher(MqttWatcherOptions options, Action<MqttSignal> onSignal, TimeProvider clock, IBantayLog log)
    {
        _options = options;
        _onSignal = onSignal;
        _clock = clock;
        _log = log;
        _client = new MqttClientFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnMessageAsync;
        _client.DisconnectedAsync += _ =>
        {
            SetConnected(false);
            return Task.CompletedTask;
        };
    }

    public bool IsConnected => _connected;

    public event EventHandler? ConnectionChanged;

    public async Task RunAsync(CancellationToken ct)
    {
        var wasDown = false;
        while (!ct.IsCancellationRequested)
        {
            if (_client.IsConnected)
            {
                await Delay(HealthCheck, ct);
                continue;
            }

            SetConnected(false);
            try
            {
                await _client.ConnectAsync(BuildOptions(), ct);
                await SubscribeAsync(ct);
                _backoff.Reset();
                SetConnected(true);
                _log.Info($"MQTT: connected to {_options.Host}:{_options.Port}.");
                wasDown = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!wasDown)
                {
                    _log.Warn($"MQTT: can't reach broker at {_options.Host}:{_options.Port} ({ex.GetType().Name}). Retrying.");
                    wasDown = true;
                }

                await Delay(_backoff.NextDelay(), ct);
            }
        }
    }

    private MqttClientOptions BuildOptions() => new MqttClientOptionsBuilder()
        .WithTcpServer(_options.Host, _options.Port)
        .WithClientId(_options.ClientId)
        .WithProtocolVersion(MqttProtocolVersion.V311) // same as Slotify
        .WithCleanSession(true)
        .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
        .WithTimeout(TimeSpan.FromSeconds(5))
        .Build();

    private async Task SubscribeAsync(CancellationToken ct)
    {
        var builder = new MqttClientSubscribeOptionsBuilder();
        foreach (var topic in BantayMqttMessages.Topics)
        {
            builder.WithTopicFilter(f => f.WithTopic(topic).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        }

        await _client.SubscribeAsync(builder.Build(), ct);
    }

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        try
        {
            var msg = e.ApplicationMessage;
            var payload = Encoding.UTF8.GetString(msg.Payload.ToArray());
            var signal = BantayMqttMessages.Parse(msg.Topic, payload, msg.Retain, _clock.GetUtcNow());
            if (signal is not null) _onSignal(signal);
        }
        catch (Exception ex)
        {
            _log.Error("MQTT: failed to handle a message", ex);
        }

        return Task.CompletedTask;
    }

    private void SetConnected(bool value)
    {
        if (_connected == value) return;
        _connected = value;
        if (!value) _log.Warn("MQTT: disconnected from broker.");
        ConnectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private static async Task Delay(TimeSpan wait, CancellationToken ct)
    {
        try { await Task.Delay(wait, ct); }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client.IsConnected)
        {
            try { await _client.DisconnectAsync(); } catch { /* shutting down anyway */ }
        }

        _client.Dispose();
    }
}
