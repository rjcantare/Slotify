using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Live;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay.Core.Hosting;

public sealed record HostTimings(
    TimeSpan IdlePoll, TimeSpan SendInterval, TimeSpan Heartbeat, TimeSpan ErrorBackoff, int LongPollSeconds)
{
    public static readonly HostTimings Production = new(
        IdlePoll: TimeSpan.FromSeconds(3),
        SendInterval: TimeSpan.FromSeconds(5),
        Heartbeat: TimeSpan.FromSeconds(30),
        ErrorBackoff: TimeSpan.FromSeconds(10),
        LongPollSeconds: 50);
}

/// <summary>
/// Runs Bantay's background loops until cancelled:
/// 1. Telegram updates (long poll) → pairing / commands.
/// 2. Outbox sender (every few seconds, or right away when something is queued).
/// 3. Heartbeat: last_alive_at. A gap between beats = the PC slept (A4a).
/// 4. (week 2) Alert engine and the listen-only MQTT watcher.
/// No loop is allowed to die on an exception; it logs, waits and tries again.
/// </summary>
public sealed class BantayHost(
    Func<ITelegramClient?> client,
    UpdateProcessor processor,
    OutboxSender sender,
    MessageOutbox outbox,
    StateRepository state,
    TimeProvider clock,
    IBantayLog log,
    HostTimings timings,
    BantayEngine? engine = null,
    MqttWatcher? watcher = null,
    EngineTimings? engineTimings = null)
{
    private readonly SemaphoreSlim _wakeSender = new(0, int.MaxValue);
    private ITelegramClient? _knownClient;
    private string? _botUsername;
    private volatile TelegramHealth _health = TelegramHealth.Unknown;

    public TelegramHealth Health => _health;

    public string? BotUsername => _botUsername;

    public event EventHandler? HealthChanged;

    public async Task RunAsync(CancellationToken ct)
    {
        outbox.Enqueued += OnEnqueued;
        try
        {
            if (engine is not null)
            {
                // A4a must read last_alive_at BEFORE the heartbeat overwrites it.
                try { await engine.CheckPowerGapAsync(await state.GetLastAliveAtAsync(ct), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { log.Error("Startup power-gap check failed", ex); }
            }

            var loops = new List<Task>
            {
                Guarded("updates", UpdateLoopAsync, ct),
                Guarded("sender", SendLoopAsync, ct),
                Guarded("heartbeat", HeartbeatLoopAsync, ct),
            };
            if (engine is not null) loops.Add(Guarded("engine", c => engine.RunAsync(engineTimings ?? EngineTimings.Production, c), ct));
            if (watcher is not null) loops.Add(Guarded("mqtt", watcher.RunAsync, ct));
            await Task.WhenAll(loops);
        }
        finally
        {
            outbox.Enqueued -= OnEnqueued;
        }
    }

    private void OnEnqueued(object? sender, EventArgs e) => _wakeSender.Release();

    private async Task UpdateLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var telegram = client();
            if (telegram is null)
            {
                SetHealth(TelegramHealth.NoToken);
                await Delay(timings.IdlePoll, ct);
                continue;
            }

            try
            {
                if (!ReferenceEquals(telegram, _knownClient))
                {
                    // New token: learn the bot's @username (needed for /cmd@Bot in groups).
                    _botUsername = (await telegram.GetMeAsync(ct)).Username;
                    _knownClient = telegram;
                    log.Info($"Connected to Telegram as @{_botUsername}.");
                }

                var offset = await state.GetTelegramOffsetAsync(ct);
                var updates = await telegram.GetUpdatesAsync(offset, timings.LongPollSeconds, ct);
                SetHealth(TelegramHealth.Online);
                if (updates.Count > 0)
                {
                    await processor.ProcessAsync(updates, _botUsername, ct);
                }
            }
            catch (TelegramNetworkException ex)
            {
                SetHealth(TelegramHealth.NoInternet);
                log.Warn($"Telegram poll: {ex.Message}");
                await Delay(timings.ErrorBackoff, ct);
            }
            catch (TelegramApiException ex) when (ex.IsUnauthorized)
            {
                SetHealth(TelegramHealth.BadToken);
                log.Error("Telegram rejected the bot token (401). Paste a new token in settings.");
                await Delay(timings.ErrorBackoff * 3, ct);
            }
            catch (TelegramApiException ex)
            {
                // 409 = another program is polling with the same token, or a webhook is set.
                log.Warn($"Telegram poll: {ex.Message}");
                await Delay(ex.RetryAfter ?? timings.ErrorBackoff, ct);
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var summary = await sender.SendDueAsync(ct);
            if (summary.Health != TelegramHealth.Unknown) SetHealth(summary.Health);
            await _wakeSender.WaitAsync(timings.SendInterval, ct);
            while (_wakeSender.CurrentCount > 0) _wakeSender.Wait(0); // collapse a burst of wake-ups
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        DateTimeOffset? previous = null;
        while (!ct.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            if (engine is not null && previous is { } prev && now - prev >= PowerGapRule.Threshold)
            {
                await engine.CheckPowerGapAsync(prev, ct); // beats stopped: the PC slept
            }

            await state.SetLastAliveAtAsync(now, ct);
            previous = now;
            await Delay(timings.Heartbeat, ct);
        }
    }

    private async Task Guarded(string name, Func<CancellationToken, Task> loop, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await loop(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Error($"Bantay {name} loop crashed; restarting", ex);
                try { await Delay(timings.ErrorBackoff, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private void SetHealth(TelegramHealth health)
    {
        if (_health == health) return;
        _health = health;
        HealthChanged?.Invoke(this, EventArgs.Empty);
    }

    private static Task Delay(TimeSpan wait, CancellationToken ct) => Task.Delay(wait, ct);
}
