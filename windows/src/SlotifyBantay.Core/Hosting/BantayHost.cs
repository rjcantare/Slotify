using SlotifyBantay.Core.Commands;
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
/// 3. Heartbeat: last_alive_at, used in week 2 for the "shop PC was off" alert (A4a).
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
    HostTimings timings)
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
            await Task.WhenAll(
                Guarded("updates", UpdateLoopAsync, ct),
                Guarded("sender", SendLoopAsync, ct),
                Guarded("heartbeat", HeartbeatLoopAsync, ct));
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
        while (!ct.IsCancellationRequested)
        {
            await state.SetLastAliveAtAsync(clock.GetUtcNow(), ct);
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
