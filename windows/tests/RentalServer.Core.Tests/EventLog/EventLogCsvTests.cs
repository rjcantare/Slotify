using RentalServer.Core.EventLog;

namespace RentalServer.Core.Tests.EventLog;

public sealed class EventLogCsvTests
{
    [Theory]
    [InlineData("pc-01", "pc-01")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=HYPERLINK(1)", "'=HYPERLINK(1)")]
    [InlineData("+1", "'+1")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("@x", "'@x")]
    [InlineData("=a,b", "\"'=a,b\"")]
    public void TextCellsAreQuotedAndNeutralised(string input, string expected) =>
        Assert.Equal(expected, EventLogCsv.Text(input));

    [Fact]
    public void BuildWritesHeaderAndRow()
    {
        var csv = EventLogCsv.Build(new[]
        {
            new EventLogRecord(7, "2026-12-04T00:00:00.000Z", "coin_credit", "pc-01", "coin-01", 5, 1800, "{\"a\":1}", "p", "r")
        });
        var lines = csv.TrimEnd().Split(Environment.NewLine);
        Assert.Equal(EventLogCsv.Header, lines[0]);
        Assert.Equal("7,2026-12-04T00:00:00.000Z,coin_credit,pc-01,coin-01,5,1800,\"{\"\"a\"\":1}\",p,r", lines[1]);
    }
}
