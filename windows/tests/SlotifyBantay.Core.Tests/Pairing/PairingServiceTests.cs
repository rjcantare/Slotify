using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Pairing;

public sealed class PairingServiceTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 0);
    private ChatRepository _chats = null!;
    private PairingService _pairing = null!;
    private int _nextCode = 123456;

    public async Task InitializeAsync()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        _chats = new ChatRepository(db, _clock);
        _pairing = new PairingService(_chats, _clock, () => _nextCode);
    }

    public Task DisposeAsync()
    {
        _dir.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public void Code_is_six_digits_and_expires_in_ten_minutes()
    {
        var code = _pairing.StartPairing();

        Assert.Equal("123456", code.Code);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(10), code.ExpiresAt);
        Assert.Equal(code, _pairing.Current);
    }

    [Fact]
    public void Default_generator_pads_small_numbers_to_six_digits()
    {
        var pairing = new PairingService(_chats, _clock, () => 42);
        Assert.Equal("000042", pairing.StartPairing().Code);

        var real = new PairingService(_chats, _clock);
        for (var i = 0; i < 50; i++)
        {
            Assert.Matches("^[0-9]{6}$", real.StartPairing().Code);
        }
    }

    [Fact]
    public async Task First_private_chat_becomes_owner_and_code_is_single_use()
    {
        _pairing.StartPairing();

        var result = await _pairing.TryPairAsync(7, "private", "Rain", "123456");

        Assert.Equal(PairOutcome.Paired, result.Outcome);
        Assert.StartsWith("✅ Paired na!", result.Reply);
        var chat = Assert.Single(await _chats.ListAsync());
        Assert.Equal(7, chat.ChatId);
        Assert.Equal("owner", chat.Role);
        Assert.Equal("Rain", chat.Label);
        Assert.Null(_pairing.Current);

        var again = await _pairing.TryPairAsync(8, "private", "Other", "123456");
        Assert.Equal(PairOutcome.NoActiveCode, again.Outcome);
    }

    [Fact]
    public async Task Later_chats_are_co_owner_or_group()
    {
        _pairing.StartPairing();
        await _pairing.TryPairAsync(7, "private", "Rain", "123456");
        _pairing.StartPairing();
        await _pairing.TryPairAsync(8, "private", "Partner", "123456");
        _pairing.StartPairing();
        await _pairing.TryPairAsync(-100555, "supergroup", "Shop Group", "123456");

        var roles = (await _chats.ListAsync()).ToDictionary(c => c.ChatId, c => c.Role);
        Assert.Equal("owner", roles[7]);
        Assert.Equal("co-owner", roles[8]);
        Assert.Equal("group", roles[-100555]);
    }

    [Fact]
    public async Task Spaces_inside_the_code_are_tolerated()
    {
        _pairing.StartPairing();

        var result = await _pairing.TryPairAsync(7, "private", "Rain", " 123 456 ");

        Assert.Equal(PairOutcome.Paired, result.Outcome);
    }

    [Fact]
    public async Task Expired_code_is_rejected()
    {
        _pairing.StartPairing();
        _clock.Advance(TimeSpan.FromMinutes(10).Add(TimeSpan.FromSeconds(1)));

        var result = await _pairing.TryPairAsync(7, "private", "Rain", "123456");

        Assert.Equal(PairOutcome.NoActiveCode, result.Outcome);
        Assert.Empty(await _chats.ListAsync());
        Assert.Null(_pairing.Current);
    }

    [Fact]
    public async Task Five_wrong_codes_cancel_the_code()
    {
        _pairing.StartPairing();

        for (var i = 0; i < 4; i++)
        {
            var wrong = await _pairing.TryPairAsync(666, "private", "Stranger", "000000");
            Assert.Equal(PairOutcome.WrongCode, wrong.Outcome);
            Assert.StartsWith("❌ Mali o expired ang code", wrong.Reply);
        }

        var fifth = await _pairing.TryPairAsync(666, "private", "Stranger", "000001");
        Assert.Equal(PairOutcome.LockedOut, fifth.Outcome);
        Assert.Null(_pairing.Current);

        // Even the right code no longer works; the owner must make a new one.
        var right = await _pairing.TryPairAsync(7, "private", "Rain", "123456");
        Assert.Equal(PairOutcome.NoActiveCode, right.Outcome);
        Assert.Empty(await _chats.ListAsync());
    }

    [Fact]
    public async Task New_code_replaces_old_and_resets_wrong_attempts()
    {
        _pairing.StartPairing();
        for (var i = 0; i < 4; i++) await _pairing.TryPairAsync(666, "private", null, "000000");

        _nextCode = 654321;
        _pairing.StartPairing();

        Assert.Equal(PairOutcome.WrongCode, (await _pairing.TryPairAsync(666, "private", null, "123456")).Outcome);
        Assert.Equal(PairOutcome.Paired, (await _pairing.TryPairAsync(7, "private", "Rain", "654321")).Outcome);
    }

    [Fact]
    public async Task Max_three_chats()
    {
        foreach (var id in new long[] { 1, 2, 3 })
        {
            _pairing.StartPairing();
            await _pairing.TryPairAsync(id, "private", null, "123456");
        }

        _pairing.StartPairing();
        var fourth = await _pairing.TryPairAsync(4, "private", null, "123456");

        Assert.Equal(PairOutcome.Full, fourth.Outcome);
        Assert.Equal("Puno na ang listahan (3 chats). Mag-remove muna sa Bantay settings.", fourth.Reply);
        Assert.Equal(3, (await _chats.ListAsync()).Count);
        Assert.NotNull(_pairing.Current); // code still usable after someone is removed
    }

    [Fact]
    public async Task Already_paired_chat_does_not_burn_the_code()
    {
        _pairing.StartPairing();
        await _pairing.TryPairAsync(7, "private", "Rain", "123456");
        _pairing.StartPairing();

        var result = await _pairing.TryPairAsync(7, "private", "Rain", "123456");

        Assert.Equal(PairOutcome.AlreadyPaired, result.Outcome);
        Assert.NotNull(_pairing.Current);
    }

    [Fact]
    public async Task Remove_chat_unpairs_it()
    {
        _pairing.StartPairing();
        await _pairing.TryPairAsync(7, "private", "Rain", "123456");

        Assert.True(await _chats.RemoveAsync(7));

        Assert.Empty(await _chats.ListAsync());
        Assert.False(await _chats.IsPairedAsync(7));
    }

    [Fact]
    public async Task Group_upgraded_to_supergroup_keeps_its_pairing_under_the_new_id()
    {
        _pairing.StartPairing();
        await _pairing.TryPairAsync(-555, "group", "Shop Group", "123456");

        Assert.True(await _chats.MigrateAsync(-555, -1001234));

        var chat = Assert.Single(await _chats.ListAsync());
        Assert.Equal(-1001234, chat.ChatId);
        Assert.Equal("group", chat.Role);
        Assert.Equal("Shop Group", chat.Label);
        Assert.False(await _chats.MigrateAsync(-777, -1009999)); // unknown chat: nothing to move
    }

    [Fact]
    public async Task Paired_event_fires()
    {
        PairedChat? seen = null;
        _pairing.Paired += (_, chat) => seen = chat;
        _pairing.StartPairing();

        await _pairing.TryPairAsync(7, "private", "Rain", "123456");

        Assert.Equal(7, seen?.ChatId);
    }
}
