namespace SlotifyBantay.Core.Tests.TestSupport;

/// <summary>
/// Manually advanced clock. Local zone defaults to Philippine time (UTC+8, no DST)
/// so "today", "late: 2:14 PM" and midnight boundaries match the shop.
/// </summary>
public sealed class FakeTimeProvider : TimeProvider
{
    public static readonly TimeZoneInfo Manila =
        TimeZoneInfo.CreateCustomTimeZone("PH-Test", TimeSpan.FromHours(8), "PH", "PH");

    private DateTimeOffset _utcNow;
    private readonly TimeZoneInfo _zone;

    public FakeTimeProvider(DateTimeOffset utcNow, TimeZoneInfo? zone = null)
    {
        _utcNow = utcNow.ToUniversalTime();
        _zone = zone ?? Manila;
    }

    /// <summary>Convenience: build from a shop-local wall-clock time.</summary>
    public static FakeTimeProvider AtLocal(int year, int month, int day, int hour, int minute, int second = 0)
        => new(new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.FromHours(8)));

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public override TimeZoneInfo LocalTimeZone => _zone;

    public void Advance(TimeSpan by) => _utcNow = _utcNow.Add(by);

    public void SetUtcNow(DateTimeOffset value) => _utcNow = value.ToUniversalTime();
}
