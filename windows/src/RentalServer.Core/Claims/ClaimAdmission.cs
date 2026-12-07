namespace RentalServer.Core.Claims;

/// <summary>
/// The host's answer to "may this station open the coin slot now?".
/// Denied claims get <see cref="DenyReason"/> (e.g. "closing_time").
/// </summary>
/// <param name="ClosesAt">Shop closing time ("HH:mm") when closing-time enforcement is on.</param>
/// <param name="MaxPesos">Most pesos this claim can take before the slot closes itself.</param>
public sealed record ClaimAdmission(bool Allowed, string? DenyReason = null, string? ClosesAt = null, int? MaxPesos = null)
{
    public static ClaimAdmission Open { get; } = new(true);
}
