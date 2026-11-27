using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Outbox;

public sealed class OutboxTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 14, 14);
    private readonly FakeTelegramClient _telegram = new();
    private readonly ListLog _log = new();
    private BantayDatabase _db = null!;
    private MessageOutbox _outbox = null!;
    private OutboxSender _sender = null!;

    public async Task InitializeAsync()
    {
        _db = new BantayDatabase(_dir.File("bantay.db"));
        await _db.InitializeAsync();
        _outbox = new MessageOutbox(_db, _clock);
        _sender = new OutboxSender(_outbox, () => _telegram, _clock, _log);
    }

    public Task DisposeAsync()
    {
        _dir.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Enqueue_saves_one_pending_row_per_chat_before_any_send()
    {
        var rows = await _outbox.EnqueueAsync(OutboxKind.Alert, "⚠️ test", [7, 8], dedupKey: "A3");

        Assert.Equal(2, rows);
        Assert.Empty(_telegram.Sent);
        Assert.Equal(2, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task Send_due_delivers_oldest_first_and_marks_sent()
    {
        await _outbox.EnqueueAsync(OutboxKind.Alert, "first", [7]);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _outbox.EnqueueAsync(OutboxKind.Alert, "second", [7]);

        var summary = await _sender.SendDueAsync();

        Assert.Equal(2, summary.Sent);
        Assert.Equal(new[] { "first", "second" }, _telegram.Sent.Select(s => s.Text));
        Assert.Equal(0, await _outbox.PendingCountAsync());

        await _sender.SendDueAsync();
        Assert.Equal(2, _telegram.Sent.Count); // nothing re-sent
    }

    [Fact]
    public async Task Failure_for_one_chat_retries_only_that_chat()
    {
        _telegram.SendBehavior = (chat, _) => chat == 8 ? new TelegramApiException(500, "Internal", null) : null;
        await _outbox.EnqueueAsync(OutboxKind.Alert, "hello", [7, 8]);

        await _sender.SendDueAsync();
        _telegram.SendBehavior = (_, _) => null;
        _clock.Advance(TimeSpan.FromSeconds(5));
        await _sender.SendDueAsync();

        Assert.Equal(new long[] { 7, 8 }, _telegram.Sent.Select(s => s.ChatId));
    }

    [Fact]
    public async Task Backoff_grows_5s_15s_30s_1m_2m_then_caps_at_5m()
    {
        var expected = new[] { 5, 15, 30, 60, 120, 300, 300 };
        _telegram.SendBehavior = (_, _) => new TelegramNetworkException("no internet");
        await _outbox.EnqueueAsync(OutboxKind.Alert, "x", [7]);

        foreach (var seconds in expected)
        {
            await _sender.SendDueAsync();
            var row = Assert.Single(await _outbox.GetPendingAsync());
            Assert.Equal(_clock.GetUtcNow().AddSeconds(seconds), row.NextAttemptAt);

            // Not due yet one second before.
            _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.Empty(await _outbox.GetDueAsync(10));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        var final = Assert.Single(await _outbox.GetPendingAsync());
        Assert.Equal(expected.Length, final.Attempts);
        Assert.Contains("no internet", final.LastError);
    }

    [Fact]
    public async Task Telegram_retry_after_is_respected_when_longer_than_backoff()
    {
        _telegram.SendBehavior = (_, _) => new TelegramApiException(429, "Too Many Requests", TimeSpan.FromSeconds(40));
        await _outbox.EnqueueAsync(OutboxKind.Alert, "x", [7]);

        await _sender.SendDueAsync();

        Assert.Equal(_clock.GetUtcNow().AddSeconds(40), Assert.Single(await _outbox.GetPendingAsync()).NextAttemptAt);
    }

    [Fact]
    public async Task Message_sent_more_than_two_minutes_late_gets_late_tag_with_local_time()
    {
        _telegram.SendBehavior = (_, _) => new TelegramNetworkException("down");
        await _outbox.EnqueueAsync(OutboxKind.Alert, "⚠️ Offline ang coin box.", [7]); // at 2:14 PM
        await _sender.SendDueAsync();

        _telegram.SendBehavior = (_, _) => null;
        _clock.Advance(TimeSpan.FromMinutes(9));
        await _sender.SendDueAsync();

        Assert.Equal("⚠️ Offline ang coin box.\n(late: nangyari 2:14 PM)", Assert.Single(_telegram.Sent).Text);
    }

    [Fact]
    public async Task Message_within_two_minutes_has_no_late_tag()
    {
        await _outbox.EnqueueAsync(OutboxKind.Alert, "on time", [7]);
        _clock.Advance(TimeSpan.FromMinutes(2));

        await _sender.SendDueAsync();

        Assert.Equal("on time", Assert.Single(_telegram.Sent).Text);
    }

    [Fact]
    public async Task Replies_expire_after_ten_minutes_alerts_after_a_day()
    {
        _telegram.SendBehavior = (_, _) => new TelegramNetworkException("down");
        await _outbox.EnqueueAsync(OutboxKind.Reply, "status reply", [7]);
        await _outbox.EnqueueAsync(OutboxKind.Alert, "alert", [7]);
        await _sender.SendDueAsync();

        _telegram.SendBehavior = (_, _) => null;
        _clock.Advance(TimeSpan.FromMinutes(11));
        var summary = await _sender.SendDueAsync();

        Assert.Equal(1, summary.Expired);
        Assert.Equal("alert", Assert.Single(_telegram.Sent).Text.Split('\n')[0]);

        _telegram.Sent.Clear();
        _telegram.SendBehavior = (_, _) => new TelegramNetworkException("down");
        await _outbox.EnqueueAsync(OutboxKind.Alert, "old alert", [7]);
        await _sender.SendDueAsync();
        _telegram.SendBehavior = (_, _) => null;
        _clock.Advance(TimeSpan.FromHours(24).Add(TimeSpan.FromSeconds(1)));

        var later = await _sender.SendDueAsync();
        Assert.Equal(1, later.Expired);
        Assert.Empty(_telegram.Sent);
        Assert.Equal(0, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task Group_moved_to_a_supergroup_follows_the_new_id_instead_of_expiring()
    {
        var chats = new SlotifyBantay.Core.Pairing.ChatRepository(_db, _clock);
        await chats.TryAddAsync(-555, true, "Shop Group");
        var sender = new OutboxSender(_outbox, () => _telegram, _clock, _log, chats);
        _telegram.SendBehavior = (chat, _) => chat == -555
            ? new TelegramApiException(400, "Bad Request: group chat was upgraded to a supergroup chat", null, migrateToChatId: -1001234)
            : null;
        await _outbox.EnqueueAsync(OutboxKind.Alert, "⚠️ alert", [-555]);

        await sender.SendDueAsync();
        await sender.SendDueAsync();

        Assert.Equal((-1001234L, "⚠️ alert"), Assert.Single(_telegram.Sent));
        Assert.Equal(-1001234, Assert.Single(await chats.ListAsync()).ChatId);
    }

    [Fact]
    public async Task Blocked_by_user_expires_the_row_instead_of_retrying_forever()
    {
        _telegram.SendBehavior = (_, _) => new TelegramApiException(403, "Forbidden: bot was blocked by the user", null);
        await _outbox.EnqueueAsync(OutboxKind.Alert, "x", [7]);

        var summary = await _sender.SendDueAsync();

        Assert.Equal(1, summary.Expired);
        Assert.Equal(0, await _outbox.PendingCountAsync());
        Assert.Contains(_log.Lines, l => l.Contains("7") && l.Contains("blocked"));
    }

    [Fact]
    public async Task Network_failure_stops_the_batch_so_we_do_not_hammer_a_dead_connection()
    {
        _telegram.SendBehavior = (_, _) => new TelegramNetworkException("down");
        await _outbox.EnqueueAsync(OutboxKind.Alert, "a", [7]);
        await _outbox.EnqueueAsync(OutboxKind.Alert, "b", [7]);

        var summary = await _sender.SendDueAsync();

        Assert.Equal(1, summary.Failed);
        Assert.Equal(TelegramHealth.NoInternet, summary.Health);
        var rows = await _outbox.GetPendingAsync();
        Assert.Equal(new[] { 1, 0 }, rows.Select(r => r.Attempts));
    }

    [Fact]
    public async Task Bad_token_is_reported_and_stops_the_batch()
    {
        _telegram.SendBehavior = (_, _) => new TelegramApiException(401, "Unauthorized", null);
        await _outbox.EnqueueAsync(OutboxKind.Alert, "a", [7]);
        await _outbox.EnqueueAsync(OutboxKind.Alert, "b", [8]);

        var summary = await _sender.SendDueAsync();

        Assert.Equal(TelegramHealth.BadToken, summary.Health);
        Assert.Equal(2, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task No_client_means_nothing_is_sent_and_rows_wait()
    {
        var sender = new OutboxSender(_outbox, () => null, _clock, _log);
        await _outbox.EnqueueAsync(OutboxKind.Alert, "a", [7]);

        var summary = await sender.SendDueAsync();

        Assert.Equal(TelegramHealth.NoToken, summary.Health);
        Assert.Equal(1, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task Pending_rows_survive_a_restart()
    {
        _telegram.SendBehavior = (_, _) => new TelegramNetworkException("down");
        await _outbox.EnqueueAsync(OutboxKind.Alert, "survivor", [7]);
        await _sender.SendDueAsync();

        // "Power cut": brand new objects over the same file.
        var outbox2 = new MessageOutbox(new BantayDatabase(_db.DatabasePath), _clock);
        var telegram2 = new FakeTelegramClient();
        var sender2 = new OutboxSender(outbox2, () => telegram2, _clock, _log);
        _clock.Advance(TimeSpan.FromSeconds(5));

        await sender2.SendDueAsync();

        Assert.Equal("survivor", Assert.Single(telegram2.Sent).Text);
    }

    [Fact]
    public async Task Enqueued_event_wakes_the_sender_loop()
    {
        var woke = 0;
        _outbox.Enqueued += (_, _) => woke++;

        await _outbox.EnqueueAsync(OutboxKind.Reply, "x", [7]);
        await _outbox.EnqueueAsync(OutboxKind.Reply, "y", []);

        Assert.Equal(1, woke); // nothing to wake for when there are no recipients
    }
}
