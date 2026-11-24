using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Slotify;

public sealed class ShopStatusProviderTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeTimeProvider _clock = FakeTimeProvider.AtLocal(2026, 11, 22, 15, 42);

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Builds_status_from_real_db_and_process_probe()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.Stations.UpsertOnlineAsync("pc-01", "pc", "1.3.0", SlotifyRentalDb.Ts(_clock.GetUtcNow()));
        await rental.AddCoinAsync("pc-01", 5, _clock.GetUtcNow());

        var text = await new ShopStatusProvider(rental.Path, _clock, new Probe(false)).BuildStatusAsync();

        Assert.Contains("3:42 PM", text);
        Assert.Contains("PC-01 ⏸ idle", text);
        Assert.Contains("Server app: 🛑 hindi tumatakbo", text);
        Assert.Contains("Kita ngayong araw: ₱5", text);
    }

    [Fact]
    public async Task Incompatible_db_is_never_read_past_the_guard()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.ExecAsync("DROP TABLE sessions;");

        var text = await new ShopStatusProvider(rental.Path, _clock, new Probe(true)).BuildStatusAsync();

        Assert.Contains("Hindi compatible ang Slotify version na ito, i-update ang Bantay.", text);
        Assert.DoesNotContain("Kita ngayong araw", text);
    }

    [Fact]
    public async Task Missing_db_says_so()
    {
        var text = await new ShopStatusProvider(_dir.File("nope.db"), _clock, new Probe(true)).BuildStatusAsync();

        Assert.Contains("Hindi makita ang Slotify database", text);
        Assert.False(File.Exists(_dir.File("nope.db")));
    }

    [Fact]
    public async Task Live_mqtt_state_wins_over_the_database()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        var now = _clock.GetUtcNow();
        await rental.Stations.UpsertOnlineAsync("pc-01", "pc", "1.3.0", SlotifyRentalDb.Ts(now)); // DB says online, idle
        var live = new SlotifyBantay.Core.Live.ShopState();
        live.Apply(new SlotifyBantay.Core.Mqtt.StationStatusSignal("pc-01", false, now, false));
        live.Apply(new SlotifyBantay.Core.Mqtt.SessionSignal("pc-01", false, 600, now, now, false));

        var text = await new ShopStatusProvider(rental.Path, _clock, new Probe(true), live, () => true).BuildStatusAsync();

        Assert.Contains("PC-01 ❌ offline (may 10:00 pa)", text);
        Assert.DoesNotContain("MQTT", text);
    }

    [Fact]
    public async Task Mqtt_down_falls_back_to_database_with_a_note()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.Stations.UpsertOnlineAsync("pc-01", "pc", "1.3.0", SlotifyRentalDb.Ts(_clock.GetUtcNow()));
        var live = new SlotifyBantay.Core.Live.ShopState();
        live.Apply(new SlotifyBantay.Core.Mqtt.StationStatusSignal("pc-01", false, _clock.GetUtcNow(), false)); // stale

        var text = await new ShopStatusProvider(rental.Path, _clock, new Probe(true), live, () => false).BuildStatusAsync();

        Assert.Contains("PC-01 ⏸ idle", text);
        Assert.EndsWith("⚠️ Hindi konektado ang Bantay sa MQTT broker, kaya galing sa database ang status (baka luma).", text);
    }

    [Fact]
    public void Real_probe_finds_a_running_process_by_name()
    {
        var self = System.Diagnostics.Process.GetCurrentProcess().ProcessName;

        Assert.True(new ServerProcessProbe(self).IsRunning());
        Assert.False(new ServerProcessProbe("Definitely-Not-Running-" + Guid.NewGuid().ToString("N")).IsRunning());
        Assert.Equal("RentalServer", ServerProcessProbe.DefaultProcessName);
    }

    private sealed class Probe(bool running) : IServerProcessProbe
    {
        public bool IsRunning() => running;
    }
}
