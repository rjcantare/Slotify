using RentalServer.Core.PhoneAccess;

namespace RentalServer.Core.Tests.PhoneAccess;

public sealed class PhoneAccessSecurityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("12345", false)]
    [InlineData("123456", true)]
    [InlineData("123456789012", true)]
    [InlineData("1234567890123", false)]
    [InlineData("12345a", false)]
    public void PinRules(string pin, bool ok)
    {
        if (ok) PinHasher.Validate(pin);
        else Assert.Throws<ArgumentException>(() => PinHasher.Validate(pin));
    }

    [Fact]
    public void PinHashVerifiesOnlyTheRightPinAndIsSalted()
    {
        var a = PinHasher.Hash("482913");
        var b = PinHasher.Hash("482913");
        Assert.NotEqual(a, b);                  // random salt
        Assert.True(PinHasher.Verify("482913", a));
        Assert.False(PinHasher.Verify("482914", a));
        Assert.False(PinHasher.Verify("482913", "garbage"));
        Assert.False(PinHasher.Verify(null, a));
    }

    [Fact]
    public void TokensAreRandomAndOnlyTheHashIsCompared()
    {
        var t = SecretTokens.New();
        Assert.NotEqual(t, SecretTokens.New());
        Assert.True(t.Length >= 40);
        var h = SecretTokens.Hash(t);
        Assert.True(SecretTokens.Matches(t, h));
        Assert.False(SecretTokens.Matches(t + "x", h));
        Assert.False(SecretTokens.Matches(null, h));
    }

    [Fact]
    public void LockoutAfterFiveFailuresForFifteenMinutes()
    {
        var l = new FailureLockout();
        for (var i = 0; i < 4; i++) l.RecordFailure(T0);
        Assert.Null(l.LockedUntil(T0));
        l.RecordFailure(T0);
        Assert.Equal(T0 + FailureLockout.LockFor, l.LockedUntil(T0.AddMinutes(1)));
        Assert.Null(l.LockedUntil(T0.AddMinutes(16)));
        // The count restarts after the lock ends.
        l.RecordFailure(T0.AddMinutes(16));
        Assert.Null(l.LockedUntil(T0.AddMinutes(16)));
    }

    [Fact]
    public void SuccessResetsTheCount()
    {
        var l = new FailureLockout();
        for (var i = 0; i < 4; i++) l.RecordFailure(T0);
        l.RecordSuccess();
        l.RecordFailure(T0);
        Assert.Null(l.LockedUntil(T0));
    }

    [Fact]
    public void PairingCodeIsSingleUse()
    {
        var p = new PairingCodes();
        var (code, _) = p.Create(T0);
        Assert.Matches("^[0-9]{6}$", code);
        Assert.True(p.TryConsume(code, T0.AddMinutes(1)));
        Assert.False(p.TryConsume(code, T0.AddMinutes(1)));
    }

    [Fact]
    public void PairingCodeExpiresAfterFiveMinutes()
    {
        var p = new PairingCodes();
        var (code, _) = p.Create(T0);
        Assert.False(p.TryConsume(code, T0.AddMinutes(5)));
        Assert.Null(p.Current(T0.AddMinutes(5)));
    }

    [Fact]
    public void PairingCodeIsVoidedAfterFiveWrongTries()
    {
        var p = new PairingCodes();
        var (code, _) = p.Create(T0);
        var wrong = code == "000000" ? "000001" : "000000";
        for (var i = 0; i < PairingCodes.MaxWrongTries; i++) Assert.False(p.TryConsume(wrong, T0));
        Assert.False(p.TryConsume(code, T0));
    }

    [Theory]
    [InlineData("add", PhoneNeed.AddRemoveTime)]
    [InlineData("remove", PhoneNeed.AddRemoveTime)]
    [InlineData("clear", PhoneNeed.TransferClearTime)]
    public void BatchOpsMapToPermissions(string op, PhoneNeed need) =>
        Assert.Equal(need, PhoneAuthorizer.ForBatchOp(op));

    [Theory]
    [InlineData("restart", PhoneNeed.RestartApp)]
    [InlineData("reboot", PhoneNeed.PowerPc)]
    [InlineData("shutdown", PhoneNeed.PowerPc)]
    public void CommandOpsMapToPermissions(string op, PhoneNeed need) =>
        Assert.Equal(need, PhoneAuthorizer.ForCommandOp(op));

    [Fact]
    public void UnknownOpsNeedNothingAndAreRefusedByTheCaller()
    {
        Assert.Null(PhoneAuthorizer.ForBatchOp("drop table"));
        Assert.Null(PhoneAuthorizer.ForCommandOp(null));
    }

    [Fact]
    public void DefaultsAllowTimeAndRestartButNotPower()
    {
        var d = PhonePermissions.Default;
        Assert.True(PhoneAuthorizer.Allows(d, PhoneNeed.View));
        Assert.True(PhoneAuthorizer.Allows(d, PhoneNeed.AddRemoveTime));
        Assert.True(PhoneAuthorizer.Allows(d, PhoneNeed.TransferClearTime));
        Assert.True(PhoneAuthorizer.Allows(d, PhoneNeed.RestartApp));
        Assert.False(PhoneAuthorizer.Allows(d, PhoneNeed.PowerPc));
    }
}
