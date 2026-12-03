using System.Text.Json;

namespace RentalServer.Core.EventLog;

/// <summary>
/// How many pesos an event_log row stands for. Shared by the Coin History
/// window and the web panel so both show the same totals.
/// </summary>
public static class CoinAmounts
{
    /// <summary>
    /// The amount_pesos column, except for coin credits, where the payload's
    /// pulseCount / pesoAmount wins when it is larger (older rows can carry a
    /// smaller denormalized value). Bad payloads fall back to the column.
    /// </summary>
    public static int? EffectiveAmountPesos(EventLogRecord r)
    {
        var amount = r.AmountPesos;
        if (r.EventType != EventTypes.CoinCredit || string.IsNullOrWhiteSpace(r.Payload))
        {
            return amount;
        }

        try
        {
            using var document = JsonDocument.Parse(r.Payload);
            var root = document.RootElement;

            if (root.TryGetProperty("pulseCount", out var pulseCountElement) &&
                pulseCountElement.TryGetInt32(out var pulseCount) &&
                pulseCount > 0)
            {
                amount = amount.HasValue ? Math.Max(amount.Value, pulseCount) : pulseCount;
            }

            if (root.TryGetProperty("pesoAmount", out var pesoAmountElement) &&
                pesoAmountElement.TryGetInt32(out var payloadPesoAmount) &&
                payloadPesoAmount > 0)
            {
                amount = amount.HasValue ? Math.Max(amount.Value, payloadPesoAmount) : payloadPesoAmount;
            }
        }
        catch (JsonException)
        {
            // Older/tampered payloads still fall back to the denormalized column.
        }

        return amount;
    }
}
