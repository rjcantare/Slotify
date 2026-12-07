using System.Globalization;
using RentalServer.Core.Rates;

namespace RentalServer.Core.ClosingHours;

/// <summary>
/// The shop's closing time. Closed from <see cref="Closing"/> until
/// <see cref="Opening"/> (the window may cross midnight, e.g. 22:00 → 08:00,
/// or 02:00 → 10:00). Times are the server PC's local clock, "HH:mm".
/// </summary>
public sealed record ClosingHoursConfig(bool Enabled, string Closing, string Opening)
{
    public static ClosingHoursConfig Default { get; } = new(false, "22:00", "08:00");

    public TimeOnly ClosingTime => TimeOnly.ParseExact(Closing, "HH:mm", CultureInfo.InvariantCulture);
    public TimeOnly OpeningTime => TimeOnly.ParseExact(Opening, "HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Throws ArgumentException with an operator-facing message when invalid.</summary>
    public void Validate()
    {
        if (!TimeOnly.TryParseExact(Closing, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var c))
            throw new ArgumentException("Enter the closing time as HH:mm, e.g. 22:00.");
        if (!TimeOnly.TryParseExact(Opening, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var o))
            throw new ArgumentException("Enter the opening time as HH:mm, e.g. 08:00.");
        if (c == o)
            throw new ArgumentException("Closing and opening time can't be the same.");
    }
}

/// <summary>
/// Closing-time enforcement for coins (owner request, 2026-12-07):
/// - Insert Coin / Add Time is refused when even the smallest purchase would
///   end after closing (Insert Coin: the starter amount; Add Time: one peso).
/// - While the coin slot is open, it is closed ("auto done") as soon as one
///   more peso would push the time past closing.
/// The acceptor can only open or close the whole slot; it can't refuse one
/// coin. A bigger coin dropped near the limit can still pass closing; it is
/// credited in full and logged, never cut. Admin-added time is not limited.
/// All methods are pure (no clock, no I/O) so they are unit-tested.
/// </summary>
public static class ClosingTimeRules
{
    /// <summary>True while the shop is in its closed window.</summary>
    public static bool IsClosed(ClosingHoursConfig cfg, DateTime nowLocal)
    {
        if (!cfg.Enabled) return false;
        var t = TimeOnly.FromDateTime(nowLocal);
        var (c, o) = (cfg.ClosingTime, cfg.OpeningTime);
        return c < o
            ? t >= c && t < o            // e.g. 02:00 → 10:00
            : t >= c || t < o;           // e.g. 22:00 → 08:00 (crosses midnight)
    }

    /// <summary>The next closing moment at or after <paramref name="nowLocal"/>; null when disabled.</summary>
    public static DateTime? NextClosing(ClosingHoursConfig cfg, DateTime nowLocal)
    {
        if (!cfg.Enabled) return null;
        var today = nowLocal.Date + cfg.ClosingTime.ToTimeSpan();
        return today >= nowLocal ? today : today.AddDays(1);
    }

    /// <summary>
    /// How many more seconds of time this unit may receive from coins so its
    /// session ends at or before closing. 0 while closed; null when disabled.
    /// </summary>
    public static int? AllowedSeconds(ClosingHoursConfig cfg, DateTime nowLocal, int currentRemainingSeconds)
    {
        if (!cfg.Enabled) return null;
        if (IsClosed(cfg, nowLocal)) return 0;
        var untilClosing = (int)Math.Floor((NextClosing(cfg, nowLocal)!.Value - nowLocal).TotalSeconds);
        return Math.Max(0, untilClosing - Math.Max(0, currentRemainingSeconds));
    }

    /// <summary>
    /// Insert Coin on a locked unit: total pesos for the whole claim, using the
    /// device's rule. Returns the most pesos whose time still fits, or 0 when
    /// even the starter amount doesn't fit (then the slot must not open).
    /// </summary>
    public static int MaxPesosInsertCoin(InsertCoinRateRule rule, int allowedSeconds, int limit = 2000)
    {
        if (rule.CalculateSeconds(rule.StarterMaxPesos) > allowedSeconds) return 0;
        var max = rule.StarterMaxPesos;
        for (var p = rule.StarterMaxPesos + 1; p <= limit; p++)
        {
            if (rule.CalculateSeconds(p) > allowedSeconds) break;
            max = p;
        }
        return max;
    }

    /// <summary>Add Time on a running unit: pesos that fit at the one-peso rate.</summary>
    public static int MaxPesosAddTime(int secondsPerPeso, int allowedSeconds) =>
        secondsPerPeso <= 0 ? 0 : allowedSeconds / secondsPerPeso;

    /// <summary>
    /// After a coin in an Insert Coin claim: close the slot when one more peso
    /// would end the time after closing. Below the starter amount the slot
    /// stays open (the customer is still building up to the minimum).
    /// </summary>
    public static bool ShouldCloseInsertCoin(InsertCoinRateRule rule, int totalPesos, int allowedSeconds) =>
        totalPesos >= rule.StarterMaxPesos && rule.CalculateSeconds(totalPesos + 1) > allowedSeconds;

    /// <summary>After a coin in an Add Time claim (time already credited): close when one peso no longer fits.</summary>
    public static bool ShouldCloseAddTime(int secondsPerPeso, int allowedSecondsAfterCredit) =>
        secondsPerPeso > allowedSecondsAfterCredit;
}
