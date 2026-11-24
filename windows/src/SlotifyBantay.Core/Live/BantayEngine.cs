using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Slotify;

namespace SlotifyBantay.Core.Live;

public sealed record EngineTimings(TimeSpan Tick, TimeSpan ServerPoll, TimeSpan LabelRefresh)
{
    public static readonly EngineTimings Production = new(
        Tick: TimeSpan.FromSeconds(5), ServerPoll: TimeSpan.FromSeconds(30), LabelRefresh: TimeSpan.FromMinutes(1));
}

/// <summary>
/// The one place alert state changes. MQTT signals are posted from the MQTT thread into a
/// queue; ticks, server polls and label refreshes run on the same loop, so AlertRules is
/// never touched by two threads.
/// </summary>
public sealed class BantayEngine
{
    private readonly ShopState _state;
    private readonly AlertDispatcher _dispatcher;
    private readonly IServerProcessProbe _probe;
    private readonly string _rentalDbPath;
    private readonly TimeProvider _clock;
    private readonly IBantayLog _log;
    private readonly Func<DateTimeOffset> _bootedAt;
    private readonly AlertRules _rules;
    private readonly Channel<MqttSignal> _queue = Channel.CreateUnbounded<MqttSignal>(new UnboundedChannelOptions { SingleReader = true });
    private volatile IReadOnlyDictionary<string, string> _labels = new Dictionary<string, string>();

    public BantayEngine(
        ShopState state, AlertDispatcher dispatcher, IServerProcessProbe probe, string rentalDbPath,
        TimeProvider clock, IBantayLog log, Func<DateTimeOffset>? bootedAt = null, AlertTimings? timings = null)
    {
        _state = state;
        _dispatcher = dispatcher;
        _probe = probe;
        _rentalDbPath = rentalDbPath;
        _clock = clock;
        _log = log;
        _bootedAt = bootedAt ?? WindowsBootTime;
        _rules = new AlertRules(Label, clock.LocalTimeZone, timings);
    }

    /// <summary>Null until the first poll.</summary>
    public bool? ServerRunning { get; private set; }

    /// <summary>Thread-safe; called from the MQTT client thread.</summary>
    public void Post(MqttSignal signal) => _queue.Writer.TryWrite(signal);

    public async Task ProcessAsync(MqttSignal signal, CancellationToken ct = default)
    {
        _state.Apply(signal);
        await _dispatcher.DispatchAsync(_rules.Handle(signal, _clock.GetUtcNow()), ct);
    }

    public async Task TickAsync(CancellationToken ct = default) =>
        await _dispatcher.DispatchAsync(_rules.Tick(_clock.GetUtcNow()), ct);

    public async Task PollServerAsync(CancellationToken ct = default)
    {
        var running = _probe.IsRunning();
        ServerRunning = running;
        await _dispatcher.DispatchAsync(_rules.ServerProcess(running, _clock.GetUtcNow()), ct);
    }

    /// <summary>A4a. At startup pass the saved last_alive_at; while running pass the previous heartbeat.</summary>
    public async Task CheckPowerGapAsync(DateTimeOffset? lastAliveAt, CancellationToken ct = default)
    {
        var alert = PowerGapRule.Evaluate(lastAliveAt, _bootedAt(), _clock.GetUtcNow(), _clock.LocalTimeZone);
        if (alert is not null) await _dispatcher.DispatchAsync([alert], ct);
    }

    /// <summary>Station display names from rental.db ("VIP-7" instead of "PC-07"), read-only.</summary>
    public async Task RefreshLabelsAsync(CancellationToken ct = default)
    {
        try
        {
            if (!(await SchemaGuard.CheckAsync(_rentalDbPath, ct)).IsCompatible) return;
            var snapshot = await new RentalDbReader(_rentalDbPath, _clock).ReadSnapshotAsync(ct);
            _labels = snapshot.Stations.ToDictionary(s => s.StationId, StatusFormatter.Label, StringComparer.OrdinalIgnoreCase);
        }
        catch (SqliteException ex)
        {
            _log.Warn($"Could not refresh station names: SQLite {ex.SqliteErrorCode}");
        }
    }

    public string Label(string stationId) =>
        _labels.TryGetValue(stationId, out var label) ? label : stationId.ToUpperInvariant();

    public async Task RunAsync(EngineTimings timings, CancellationToken ct)
    {
        var nextTick = TimeSpan.Zero;
        var nextPoll = TimeSpan.Zero;
        var nextLabels = TimeSpan.Zero;
        var uptime = System.Diagnostics.Stopwatch.StartNew();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                while (_queue.Reader.TryRead(out var signal)) await ProcessAsync(signal, ct);

                var t = uptime.Elapsed;
                if (t >= nextLabels) { await RefreshLabelsAsync(ct); nextLabels = t + timings.LabelRefresh; }
                if (t >= nextPoll) { await PollServerAsync(ct); nextPoll = t + timings.ServerPoll; }
                if (t >= nextTick) { await TickAsync(ct); nextTick = t + timings.Tick; }

                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(timings.Tick);
                try { await _queue.Reader.WaitToReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error("Bantay engine step failed; continuing", ex);
                try { await Task.Delay(timings.Tick, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private DateTimeOffset WindowsBootTime() =>
        _clock.GetUtcNow() - TimeSpan.FromMilliseconds(Environment.TickCount64);
}
