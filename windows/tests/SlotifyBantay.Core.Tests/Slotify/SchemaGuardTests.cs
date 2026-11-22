using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Tests.TestSupport;

namespace SlotifyBantay.Core.Tests.Slotify;

public sealed class SchemaGuardTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Current_slotify_schema_is_compatible()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));

        var result = await SchemaGuard.CheckAsync(rental.Path);

        Assert.Equal(SchemaStatus.Compatible, result.Status);
        Assert.Empty(result.Missing);
        Assert.Null(result.OwnerMessage);
    }

    [Fact]
    public async Task Extra_columns_from_a_newer_slotify_are_fine()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.ExecAsync("ALTER TABLE event_log ADD COLUMN future_thing TEXT;");

        var result = await SchemaGuard.CheckAsync(rental.Path);

        Assert.Equal(SchemaStatus.Compatible, result.Status);
    }

    [Fact]
    public async Task Missing_column_is_incompatible_and_named()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.ExecAsync("ALTER TABLE event_log RENAME COLUMN amount_pesos TO amount_php;");

        var result = await SchemaGuard.CheckAsync(rental.Path);

        Assert.Equal(SchemaStatus.Incompatible, result.Status);
        Assert.Equal(new[] { "event_log.amount_pesos" }, result.Missing);
        Assert.Equal("Hindi compatible ang Slotify version na ito, i-update ang Bantay.", result.OwnerMessage);
    }

    [Fact]
    public async Task Missing_table_is_incompatible_and_named()
    {
        var rental = await SlotifyRentalDb.CreateAsync(_dir.File("rental.db"));
        await rental.ExecAsync("DROP TABLE acceptors;");

        var result = await SchemaGuard.CheckAsync(rental.Path);

        Assert.Equal(SchemaStatus.Incompatible, result.Status);
        Assert.Equal(new[] { "acceptors" }, result.Missing);
    }

    [Fact]
    public async Task No_file_is_not_found_and_does_not_create_one()
    {
        var path = _dir.File("rental.db");

        var result = await SchemaGuard.CheckAsync(path);

        Assert.Equal(SchemaStatus.NotFound, result.Status);
        Assert.Equal("Hindi makita ang Slotify database. Naka-install ba ang Slotify server?", result.OwnerMessage);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Garbage_file_is_unreadable_not_a_crash()
    {
        var path = _dir.File("rental.db");
        await File.WriteAllTextAsync(path, "this is not a sqlite database, just some text padding it out to a page.");

        var result = await SchemaGuard.CheckAsync(path);

        Assert.Equal(SchemaStatus.Unreadable, result.Status);
        Assert.StartsWith("Hindi mabasa ang Slotify database", result.OwnerMessage);
    }
}
