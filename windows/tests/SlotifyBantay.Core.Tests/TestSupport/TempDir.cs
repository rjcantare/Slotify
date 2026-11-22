using Microsoft.Data.Sqlite;

namespace SlotifyBantay.Core.Tests.TestSupport;

/// <summary>A throwaway folder per test; deleted (best effort) on dispose.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bantay-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        // Pooled SQLite connections keep file handles open on Windows.
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
    }
}
