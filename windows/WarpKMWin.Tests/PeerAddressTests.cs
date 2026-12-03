using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Peer IP fields reach adb and the phone's shell, so only IP literals pass (SEC-5).</summary>
public sealed class PeerAddressTests
{
    [Theory]
    [InlineData("192.0.2.10", "192.0.2.10")]
    [InlineData("  198.51.100.7 ", "198.51.100.7")]
    [InlineData("100.64.0.30", "100.64.0.30")]
    [InlineData("2001:DB8::1", "2001:db8::1")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void NormalizeAcceptsIpLiterals(string? input, string expected)
    {
        Assert.Equal(expected, PeerAddress.Normalize(input));
    }

    [Theory]
    [InlineData("192.0.2.10'; reboot; echo '")]
    [InlineData("192.0.2.10\" & calc & \"")]
    [InlineData("192.0.2.10;id")]
    [InlineData("$(id)")]
    [InlineData("192.0.2.10 192.0.2.11")]
    [InlineData("phone.local")]
    [InlineData("010.0.0.1")]
    [InlineData("1")]
    [InlineData("192.0.2")]
    [InlineData("256.1.1.1")]
    [InlineData("fe80::1%12")]
    public void NormalizeRefusesAnythingElse(string input)
    {
        Assert.Null(PeerAddress.Normalize(input));
        Assert.False(PeerAddress.IsValidOrEmpty(input));
    }

    [Theory]
    [InlineData("lan:192.0.2.10:48890,ts:100.64.0.30:48890", true)]
    [InlineData("", true)]
    [InlineData("lan:192.0.2.10:48890 -role host", false)]
    [InlineData("lan:'x'", false)]
    public void PeersArgAllowlist(string value, bool ok)
    {
        Assert.Equal(ok, PeerAddress.IsSafePeersArg(value));
    }

    [Theory]
    [InlineData("R5CT1234ABC", true)]
    [InlineData("192.0.2.10:5555", true)]
    [InlineData("adb-R5CT1234-AbCdEf._adb-tls-connect._tcp", true)]
    [InlineData("x;reboot", false)]
    [InlineData("x y", false)]
    [InlineData("", false)]
    public void AdbSerialAllowlist(string value, bool ok)
    {
        Assert.Equal(ok, PeerAddress.IsSafeAdbSerial(value));
    }
}
