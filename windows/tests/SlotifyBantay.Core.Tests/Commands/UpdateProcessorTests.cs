using SlotifyBantay.Core.Commands;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Commands;

public sealed class UpdateProcessorTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
    private readonly ListLog _log = new();
    private ChatRepository _chats = null!;
    private PairingService _pairing = null!;
    private MessageOutbox _outbox = null!;
    private StateRepository _state = null!;
    private UpdateProcessor _processor = null!;
    private int _statusCalls;

    public async Task InitializeAsync()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        _chats = new ChatRepository(db, _clock);
        _pairing = new PairingService(_chats, _clock, () => 123456);
        _outbox = new MessageOutbox(db, _clock);
        _state = new StateRepository(db);
        var status = new DelegateStatusProvider(_ => { _statusCalls++; return Task.FromResult("STATUS TEXT"); });
        _processor = new UpdateProcessor(_chats, _pairing, status, _outbox, _state, _log);
    }

    public Task DisposeAsync()
    {
        _dir.Dispose();
        return Task.CompletedTask;
    }

    private static TelegramUpdate Msg(long id, long chat, string? text, string type = "private") =>
        new(id, chat, type, "Rain", text);

    private async Task PairAsync(long chat)
    {
        _pairing.StartPairing();
        await _pairing.TryPairAsync(chat, "private", "Rain", "123456");
    }

    private async Task<List<(long ChatId, string Text)>> QueuedAsync() =>
        (await _outbox.GetPendingAsync()).Select(r => (r.ChatId, r.Text)).ToList();

    [Fact]
    public async Task Pair_command_pairs_and_replies_to_that_chat()
    {
        _pairing.StartPairing();

        await _processor.ProcessAsync([Msg(1, 7, "/pair 123456")], "TestShopBot");

        Assert.True(await _chats.IsPairedAsync(7));
        var (chat, text) = Assert.Single(await QueuedAsync());
        Assert.Equal(7, chat);
        Assert.StartsWith("✅ Paired na!", text);
    }

    [Fact]
    public async Task Unpaired_chat_is_ignored_and_logged_without_reply()
    {
        await _processor.ProcessAsync([Msg(1, 666, "/status"), Msg(2, 666, "hello")], "TestShopBot");

        Assert.Equal(0, _statusCalls);
        Assert.Empty(await QueuedAsync());
        Assert.Contains(_log.Lines, l => l.Contains("666") && l.Contains("unpaired"));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("hello")); // message text is not logged
    }

    [Fact]
    public async Task Pair_attempt_with_no_active_code_gets_no_reply()
    {
        await _processor.ProcessAsync([Msg(1, 666, "/pair 000000")], "TestShopBot");

        Assert.Empty(await QueuedAsync());
    }

    [Fact]
    public async Task Start_from_unpaired_chat_explains_pairing_only_while_a_code_is_active()
    {
        await _processor.ProcessAsync([Msg(1, 7, "/start")], "TestShopBot");
        Assert.Empty(await QueuedAsync());

        _pairing.StartPairing();
        await _processor.ProcessAsync([Msg(2, 7, "/start")], "TestShopBot");

        Assert.Contains("/pair", Assert.Single(await QueuedAsync()).Text);
    }

    [Fact]
    public async Task Status_from_paired_chat_replies_with_status()
    {
        await PairAsync(7);

        await _processor.ProcessAsync([Msg(1, 7, "/status")], "TestShopBot");

        Assert.Contains((7L, "STATUS TEXT"), await QueuedAsync());
    }

    [Fact]
    public async Task Group_command_with_this_bots_name_is_handled_other_bots_ignored()
    {
        await PairAsync(-100555);

        await _processor.ProcessAsync(
            [
                Msg(1, -100555, "/status@TestShopBot", "group"),
                Msg(2, -100555, "/status@SomeOtherBot", "group"),
                Msg(3, -100555, "/STATUS@testshopbot", "group"),
            ],
            "TestShopBot");

        Assert.Equal(2, _statusCalls);
    }

    [Fact]
    public async Task Help_lists_commands_in_taglish()
    {
        await PairAsync(7);

        await _processor.ProcessAsync([Msg(1, 7, "/help")], "TestShopBot");

        var text = (await QueuedAsync()).Last().Text;
        Assert.Contains("/status", text);
        Assert.Contains("/help", text);
        Assert.Contains("Read-only", text);
    }

    [Fact]
    public async Task Unknown_command_points_to_help_and_plain_text_is_ignored()
    {
        await PairAsync(7);
        var before = (await QueuedAsync()).Count;

        await _processor.ProcessAsync([Msg(1, 7, "/addtime 30"), Msg(2, 7, "salamat po")], "TestShopBot");

        var added = (await QueuedAsync()).Skip(before).ToList();
        var (_, text) = Assert.Single(added);
        Assert.Equal("Hindi ko kilala ang command na 'yan. I-type ang /help.", text);
    }

    [Fact]
    public async Task Paired_group_that_becomes_a_supergroup_keeps_working()
    {
        _pairing.StartPairing();
        await _pairing.TryPairAsync(-555, "group", "Shop", "123456");

        await _processor.ProcessAsync(
            [
                new TelegramUpdate(1, -555, "group", "Shop", null, MigrateToChatId: -1001234),
                new TelegramUpdate(2, -1001234, "supergroup", "Shop", "/status@TestShopBot"),
            ],
            "TestShopBot");

        Assert.Contains((-1001234L, "STATUS TEXT"), await QueuedAsync());
        Assert.Contains(_log.Lines, l => l.Contains("-555") && l.Contains("-1001234"));
    }

    [Fact]
    public async Task Help_and_pairing_hints_show_the_group_form_with_the_bot_name()
    {
        await PairAsync(7);

        await _processor.ProcessAsync([Msg(1, 7, "/help")], "TestShopBot");

        Assert.Contains("/status@TestShopBot", (await QueuedAsync()).Last().Text);
        Assert.Contains("/pair@", PairingService.HowToPairReply);
    }

    [Fact]
    public async Task Offset_is_saved_past_every_update_including_ignored_ones()
    {
        await _processor.ProcessAsync(
            [Msg(41, 666, "spam"), new TelegramUpdate(42, null, null, null, null)], "TestShopBot");

        Assert.Equal(43, await _state.GetTelegramOffsetAsync());
    }

    [Fact]
    public async Task Status_provider_failure_sends_a_friendly_error_not_a_crash()
    {
        await PairAsync(7);
        var failing = new UpdateProcessor(_chats, _pairing,
            new DelegateStatusProvider(_ => throw new IOException("disk")), _outbox, _state, _log);

        await failing.ProcessAsync([Msg(1, 7, "/status")], "TestShopBot");

        Assert.Contains("Nagka-error", (await QueuedAsync()).Last().Text);
        Assert.Contains(_log.Lines, l => l.StartsWith("ERROR") && l.Contains("disk"));
    }
}
