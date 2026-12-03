namespace RentalClient.Windows.Discovery;

/// <summary>
/// Runs several discovery methods at the same time and returns the first
/// non-null answer, then cancels the rest (v1.3.4). Before this, the client
/// tried mDNS (up to 8 s) and only then the LAN broadcast (up to 12 s), so a
/// PC whose firewall blocks mDNS sat "offline" for 8 s before even listening
/// for the broadcast. Returns null when every method finds nothing.
/// </summary>
public static class DiscoveryRace
{
    public static async Task<T?> FirstAsync<T>(
        IReadOnlyList<Func<CancellationToken, Task<T?>>> methods,
        CancellationToken cancellationToken = default)
        where T : class
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = methods.Select(m => SafeRun(m, cts.Token)).ToList();

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            var result = await done.ConfigureAwait(false);
            if (result is not null)
            {
                cts.Cancel(); // stop the slower methods (frees UDP 1884 / mDNS sockets)
                return result;
            }
        }

        return null;
    }

    private static async Task<T?> SafeRun<T>(Func<CancellationToken, Task<T?>> method, CancellationToken token)
        where T : class
    {
        try
        {
            return await method(token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }
}
