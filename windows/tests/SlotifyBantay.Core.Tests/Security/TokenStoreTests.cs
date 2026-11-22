using System.Runtime.Versioning;
using System.Text;
using Microsoft.Data.Sqlite;
using SlotifyBantay.Core.Security;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Security;

public sealed class TokenStoreTests : IDisposable
{
    private const string Token = "123456789:AAH-fake_TOKEN_for_tests_only_xyz";
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Dpapi_round_trips_and_blob_has_no_plaintext()
    {
        if (!OperatingSystem.IsWindows()) return;
        var protector = new DpapiSecretProtector();

        var blob = protector.Protect(Token);

        Assert.Equal(Token, protector.Unprotect(blob));
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(blob));
        Assert.DoesNotContain(Token, Encoding.Unicode.GetString(blob));
    }

    [Fact]
    public async Task Save_then_load_returns_token_and_db_file_never_contains_it()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        var store = new TokenStore(db, new ReversingProtector());

        Assert.Null(await store.LoadAsync());
        await store.SaveAsync(Token);

        Assert.Equal(Token, await store.LoadAsync());

        SqliteConnection.ClearAllPools(); // flush WAL into the main file
        var bytes = await File.ReadAllBytesAsync(db.DatabasePath);
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task Clear_removes_token()
    {
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        var store = new TokenStore(db, new ReversingProtector());
        await store.SaveAsync(Token);

        await store.ClearAsync();

        Assert.Null(await store.LoadAsync());
    }

    [Fact]
    public async Task Undecryptable_blob_reads_as_no_token()
    {
        // e.g. bantay.db copied to another PC: DPAPI LocalMachine can't decrypt it there.
        var db = new BantayDatabase(_dir.File("bantay.db"));
        await db.InitializeAsync();
        await new TokenStore(db, new ReversingProtector()).SaveAsync(Token);

        var other = new TokenStore(db, new ThrowingProtector());

        Assert.Null(await other.LoadAsync());
    }

    /// <summary>Not secure; just proves the store stores whatever the protector returns.</summary>
    private sealed class ReversingProtector : ISecretProtector
    {
        public byte[] Protect(string secret) => Encoding.UTF8.GetBytes(secret).Reverse().ToArray();
        public string Unprotect(byte[] blob) => Encoding.UTF8.GetString(blob.Reverse().ToArray());
    }

    private sealed class ThrowingProtector : ISecretProtector
    {
        public byte[] Protect(string secret) => throw new NotSupportedException();
        public string Unprotect(byte[] blob) => throw new System.Security.Cryptography.CryptographicException("wrong machine");
    }
}
