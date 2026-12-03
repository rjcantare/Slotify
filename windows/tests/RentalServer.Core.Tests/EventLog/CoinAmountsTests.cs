using RentalServer.Core.EventLog;

namespace RentalServer.Core.Tests.EventLog;

public sealed class CoinAmountsTests
{
    private static EventLogRecord Row(string type, int? pesos, string payload) =>
        new(1, "2026-12-04T00:00:00.000Z", type, "pc-01", "coin-01", pesos, 60, payload, "", "");

    [Fact]
    public void NonCoinRowUsesColumn() =>
        Assert.Equal(5, CoinAmounts.EffectiveAmountPesos(Row(EventTypes.AdminCredit, 5, "{\"pesoAmount\":20}")));

    [Fact]
    public void CoinRowTakesLargerPayloadValue() =>
        Assert.Equal(10, CoinAmounts.EffectiveAmountPesos(Row(EventTypes.CoinCredit, 1, "{\"pulseCount\":5,\"pesoAmount\":10}")));

    [Fact]
    public void CoinRowKeepsLargerColumnValue() =>
        Assert.Equal(20, CoinAmounts.EffectiveAmountPesos(Row(EventTypes.CoinCredit, 20, "{\"pulseCount\":5}")));

    [Fact]
    public void CoinRowWithoutColumnUsesPayload() =>
        Assert.Equal(5, CoinAmounts.EffectiveAmountPesos(Row(EventTypes.CoinCredit, null, "{\"pulseCount\":5}")));

    [Fact]
    public void BadPayloadFallsBackToColumn() =>
        Assert.Equal(1, CoinAmounts.EffectiveAmountPesos(Row(EventTypes.CoinCredit, 1, "not json")));
}
