using SlotifyBantay.Core.Alerts;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Alerts;

public sealed class AlertDispatcherTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 14, 0);
    private readonly ListLog _log = new();
    private BantayDatabase _db = null!;
    private MessageOutbox _outbox = null!;
    private ChatRepository _chats = null!;
    private AlertDispatcher _dispatcher = null!;

    public async Task InitializeAsync()
    {
        _db = new BantayDatabase(_dir.File("bantay.db"));
        await _db.InitializeAsync();
        _outbox = new MessageOutbox(_db, _clock);
        _chats = new ChatRepository(_db, _clock);
        _dispatcher = new AlertDispatcher(_db, _outbox, _chats, _clock, _log);
        await _chats.TryAddAsync(7, false, "Rain");
        await _chats.TryAddAsync(8, false, "Partner");
    }

    public Task DisposeAsync()
    {
        _dir.Dispose();
        return Task.CompletedTask;
    }

    private Alert A(AlertCode code, string key, string text = "x", string? subject = null, string? detail = null) =>
        new(code, key, text, code is AlertCode.A4a or AlertCode.A4b, _clock.GetUtcNow(), subject, detail);

    [Fact]
    public async Task Alert_goes_to_every_paired_chat_as_an_alert_row()
    {
        var sent = await _dispatcher.DispatchAsync([A(AlertCode.A3, "A3:coin-01", "⚠️ Offline ang coin box.")]);

        Assert.Equal(1, sent);
        var rows = await _outbox.GetPendingAsync();
        Assert.Equal(new long[] { 7, 8 }, rows.Select(r => r.ChatId));
        Assert.All(rows, r => Assert.Equal(OutboxKind.Alert, r.Kind));
        Assert.All(rows, r => Assert.Equal("⚠️ Offline ang coin box.", r.Text));
    }

    [Fact]
    public async Task Same_alert_within_ten_minutes_is_dropped_and_allowed_after()
    {
        await _dispatcher.DispatchAsync([A(AlertCode.A3, "A3:coin-01")]);

        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(0, await _dispatcher.DispatchAsync([A(AlertCode.A3, "A3:coin-01")]));

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await _dispatcher.DispatchAsync([A(AlertCode.A3, "A3:coin-01")]));
    }

    [Fact]
    public async Task Dedup_is_per_key_and_survives_a_restart()
    {
        await _dispatcher.DispatchAsync([A(AlertCode.A2, "A2:pc-07", subject: "PC-07", detail: "23 min")]);

        var afterRestart = new AlertDispatcher(new BantayDatabase(_db.DatabasePath), _outbox, _chats, _clock, _log);
        Assert.Equal(0, await afterRestart.DispatchAsync([A(AlertCode.A2, "A2:pc-07", subject: "PC-07", detail: "5 min")]));
        Assert.Equal(1, await afterRestart.DispatchAsync([A(AlertCode.A2, "A2:pc-08", subject: "PC-08", detail: "5 min")]));
    }

    [Fact]
    public async Task Several_pc_drops_become_one_message_but_each_is_deduped()
    {
        var sent = await _dispatcher.DispatchAsync(
        [
            A(AlertCode.A2, "A2:pc-01", subject: "PC-01", detail: "23 min"),
            A(AlertCode.A2, "A2:pc-03", subject: "PC-03", detail: "10 min"),
            A(AlertCode.A2, "A2:tab-01", subject: "TAB-1", detail: "5 min"),
        ]);

        Assert.Equal(1, sent);
        Assert.Equal(
            "⚠️ 3 PC/tablet ang nag-offline habang may oras pa: PC-01 (23 min), PC-03 (10 min), TAB-1 (5 min). Brownout sa mga PC, sira ang LAN/switch, o na-unplug?",
            (await _outbox.GetPendingAsync())[0].Text);

        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, await _dispatcher.DispatchAsync([A(AlertCode.A2, "A2:pc-03", subject: "PC-03", detail: "8 min")]));
    }

    [Fact]
    public async Task Alert_flags_turn_an_alert_and_its_recovery_off()
    {
        await using (var conn = await _db.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """UPDATE bantay_config SET alert_flags = '{"A2":true,"A3":false,"A4a":true,"A4b":true}'""";
            await cmd.ExecuteNonQueryAsync();
        }

        var sent = await _dispatcher.DispatchAsync(
            [A(AlertCode.A3, "A3:coin-01"), A(AlertCode.A3Recovered, "A3-ok:coin-01"), A(AlertCode.A4b, "A4b")]);

        Assert.Equal(1, sent);
    }

    [Fact]
    public async Task Missing_or_broken_flags_default_to_on()
    {
        await using (var conn = await _db.OpenAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE bantay_config SET alert_flags = 'not json'";
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Equal(1, await _dispatcher.DispatchAsync([A(AlertCode.A3, "A3:coin-01")]));
    }

    [Fact]
    public async Task No_paired_chats_logs_and_drops()
    {
        await _chats.RemoveAsync(7);
        await _chats.RemoveAsync(8);

        Assert.Equal(0, await _dispatcher.DispatchAsync([A(AlertCode.A4b, "A4b", "🛑 server")]));
        Assert.Contains(_log.Lines, l => l.Contains("no paired chat"));
    }
}
