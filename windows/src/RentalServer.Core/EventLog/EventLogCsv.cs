using System.Globalization;
using System.Text;

namespace RentalServer.Core.EventLog;

/// <summary>
/// CSV export of event_log rows (Transactions window and web panel).
/// RFC 4180 quoting, plus a guard against spreadsheet formula injection:
/// station and acceptor ids come from devices on the LAN, so a text value
/// starting with = + - @ (or a tab/CR) gets a leading apostrophe, which Excel
/// shows as plain text.
/// </summary>
public static class EventLogCsv
{
    public const string Header = "id,ts,event_type,station_id,acceptor_id,amount_pesos,seconds_credited,payload,prev_hash,row_hash";

    public static string Build(IEnumerable<EventLogRecord> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header);
        foreach (var row in rows)
        {
            sb.Append(row.Id.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(Text(row.Ts)).Append(',');
            sb.Append(Text(row.EventType)).Append(',');
            sb.Append(Text(row.StationId)).Append(',');
            sb.Append(Text(row.AcceptorId)).Append(',');
            sb.Append(row.AmountPesos?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',');
            sb.Append(row.SecondsCredited?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',');
            sb.Append(Text(row.Payload)).Append(',');
            sb.Append(Text(row.PrevHash)).Append(',');
            sb.Append(Text(row.RowHash)).AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>One text cell: neutralise formulas, then quote if needed.</summary>
    public static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
        {
            return value;
        }

        return '"' + value.Replace("\"", "\"\"") + '"';
    }
}
