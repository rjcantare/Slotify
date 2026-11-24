using System.Globalization;
using System.Text;
using SlotifyBantay.Core.Slotify;

namespace SlotifyBantay.Core.Commands;

/// <param name="Note">Optional last line, e.g. why the data may be stale.</param>
public sealed record StatusInput(
    DateTimeOffset Now, TimeZoneInfo Zone, SchemaCheckResult Schema, ShopDbSnapshot? Snapshot, bool ServerRunning,
    string? Note = null);

/// <summary>Pure text builder for /status. No I/O, so every branch is unit-tested.</summary>
public static class StatusFormatter
{
    public static string Format(StatusInput input)
    {
        var sb = new StringBuilder();
        sb.Append("📍 Slotify Bantay — ").Append(Text.LocalTime(input.Now, input.Zone)).Append('\n');

        if (!input.Schema.IsCompatible)
        {
            sb.Append('\n').Append(input.Schema.OwnerMessage).Append('\n');
        }
        else if (input.Snapshot is null)
        {
            sb.Append('\n').Append("Hindi mabasa ngayon ang Slotify database. Subukan ulit mamaya.").Append('\n');
        }
        else
        {
            AppendShop(sb, input.Snapshot);
        }

        sb.Append(input.ServerRunning ? "Server app: ✅ tumatakbo" : "Server app: 🛑 hindi tumatakbo");

        if (input.Schema.IsCompatible && input.Snapshot is not null)
        {
            sb.Append('\n').Append("Kita ngayong araw: ").Append(Text.Pesos(input.Snapshot.CoinsTodayPesos));
        }

        if (input.Note is not null) sb.Append("\n\n").Append(input.Note);
        return sb.ToString();
    }

    private static void AppendShop(StringBuilder sb, ShopDbSnapshot snap)
    {
        if (snap.Stations.Count == 0)
        {
            sb.Append('\n').Append("Wala pang PC o tablet na naka-register.").Append("\n\n");
        }
        else
        {
            var running = snap.Stations.Count(s => s.IsOnline && s.IsRunning);
            var offline = snap.Stations.Count(s => !s.IsOnline);
            var idle = snap.Stations.Count - running - offline;
            sb.Append($"▶ {running} may gumagamit · ⏸ {idle} idle · ❌ {offline} offline\n\n");

            foreach (var s in snap.Stations)
            {
                sb.Append(Label(s)).Append(' ').Append(StateText(s)).Append('\n');
            }

            sb.Append('\n');
        }

        sb.Append(snap.CoinBoxOnline switch
        {
            true => "Coin box: ✅ online",
            false => "Coin box: ❌ offline",
            null => "Coin box: ❔ hindi pa nakikita",
        }).Append('\n');
    }

    private static string StateText(StationView s)
    {
        if (!s.IsOnline)
        {
            return s.IsRunning && s.RemainingSec > 0 ? $"❌ offline (may {Text.Duration(s.RemainingSec)} pa)" : "❌ offline";
        }

        if (s.IsRunning) return $"▶ {Text.Duration(s.RemainingSec)} left";
        return s.RemainingSec > 0 ? $"⏸ naka-pause ({Text.Duration(s.RemainingSec)} pa)" : "⏸ idle";
    }

    public static string Label(StationView s) =>
        string.IsNullOrWhiteSpace(s.DisplayName) ? s.StationId.ToUpperInvariant() : s.DisplayName.Trim();
}

/// <summary>Shared Taglish/PH formatting helpers.</summary>
public static class Text
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>"3:42 PM" in shop local time.</summary>
    public static string LocalTime(DateTimeOffset utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(utc, zone).ToString("h:mm tt", Inv);

    /// <summary>"12:30" under an hour, "1:05:00" from an hour up.</summary>
    public static string Duration(int seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? string.Create(Inv, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(Inv, $"{t.Minutes:00}:{t.Seconds:00}");
    }

    public static string Pesos(int amount) => "₱" + amount.ToString("N0", Inv);
}
