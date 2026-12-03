using RentalClient.Windows.Discovery;

namespace RentalClient.Windows.Tests.Discovery;

public sealed class DiscoveryRaceTests
{
    private static Func<CancellationToken, Task<DiscoveryResult?>> After(int ms, DiscoveryResult? result) =>
        async ct =>
        {
            await Task.Delay(ms, ct);
            return result;
        };

    [Fact]
    public async Task Fast_answer_wins_without_waiting_for_slow_method()
    {
        var started = DateTime.UtcNow;

        var result = await DiscoveryRace.FirstAsync(new[]
        {
            After(5000, new DiscoveryResult("10.0.0.9", 1883)), // e.g. mDNS blocked → slow
            After(50, new DiscoveryResult("192.168.1.10", 1883))
        });

        Assert.Equal("192.168.1.10", result!.BrokerHost);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Null_from_fast_method_falls_through_to_slower_answer()
    {
        var result = await DiscoveryRace.FirstAsync(new[]
        {
            After(10, null),
            After(100, new DiscoveryResult("192.168.1.10", 1883))
        });

        Assert.Equal("192.168.1.10", result!.BrokerHost);
    }

    [Fact]
    public async Task Losing_method_is_cancelled_after_a_win()
    {
        var loserCancelled = new TaskCompletionSource<bool>();
        Func<CancellationToken, Task<DiscoveryResult?>> loser = async ct =>
        {
            try
            {
                await Task.Delay(10000, ct);
            }
            catch (OperationCanceledException)
            {
                loserCancelled.TrySetResult(true);
                throw;
            }

            return null;
        };

        await DiscoveryRace.FirstAsync(new[] { loser, After(20, new DiscoveryResult("h", 1883)) });

        Assert.True(await loserCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task All_null_or_throwing_returns_null()
    {
        Func<CancellationToken, Task<DiscoveryResult?>> throws = _ => throw new InvalidOperationException("port busy");

        var result = await DiscoveryRace.FirstAsync(new[] { After(10, null), throws });

        Assert.Null(result);
    }
}
