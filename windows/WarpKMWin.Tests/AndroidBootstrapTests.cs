using System.IO;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The Android bootstrap only targets the configured adb serial, connects only through TLS
/// wireless-debugging advertisements, and pushes only a binary with the pinned SHA-256 (SEC-16).
/// </summary>
public sealed class AndroidBootstrapTests
{
    private const string Hash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";

    [Theory]
    [InlineData(Hash, Hash)]
    [InlineData("  9F86D081884C7D659A2FEAA0C55AD015A3BF4F1B2B0B822CD15D6C15B0F00A08 ", Hash)]
    [InlineData("", null)]
    [InlineData("9f86d081", null)]
    [InlineData("9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a0g", null)]
    [InlineData("9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08;", null)]
    public void Sha256Normalization(string value, string? expected)
    {
        Assert.Equal(expected, PeerAddress.NormalizeSha256(value));
    }

    [Fact]
    public void ParsesSha256SumOutput()
    {
        Assert.Equal(Hash, SystemHelpers.ParseSha256Output(Hash + "  /data/local/tmp/warpkm-android\r\n"));
        Assert.Null(SystemHelpers.ParseSha256Output("sha256sum: /data/local/tmp/warpkm-android: No such file or directory"));
        Assert.Null(SystemHelpers.ParseSha256Output(""));
    }

    [Theory]
    [InlineData("running\r\n", true)]
    [InlineData("running", true)]
    [InlineData("stopped\r\n", false)]
    [InlineData("", false)]
    [InlineData("error: device offline", false)]
    public void DaemonRunningCheckOutput(string output, bool running)
    {
        Assert.Equal(running, SystemHelpers.IsDaemonRunningOutput(output));
    }

    [Fact]
    public void AndroidBinaryIsNotLookedForInAFixedSourceTreePath()
    {
        // COR-11: the per-user install location first, then only paths relative to WarpKMWin.exe.
        string oldFixedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects", "warpkm", "dist", "warpkm-android");
        string appRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        var candidates = SystemHelpers.AndroidBinaryCandidates();
        Assert.Equal(WarpConfig.AndroidBinaryPath, candidates[0]);
        Assert.DoesNotContain(oldFixedPath, candidates, StringComparer.OrdinalIgnoreCase);
        Assert.All(candidates.Skip(1), c => Assert.StartsWith(appRoot, c, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FileHashIsLowerCaseHex()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "test");
            Assert.Equal(Hash, SystemHelpers.ComputeFileSha256(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private const string Devices =
        "List of devices attached\r\n" +
        "R5CT1111AAA\tdevice\r\n" +
        "R5CT2222BBB\tunauthorized\r\n" +
        "adb-R5CT3333-AbCdEf._adb-tls-connect._tcp\tdevice\r\n";

    [Theory]
    [InlineData("R5CT1111AAA", true)]
    [InlineData("R5CT2222BBB", false)]
    [InlineData("adb-R5CT3333-AbCdEf._adb-tls-connect._tcp", true)]
    [InlineData("r5ct1111aaa", false)]
    [InlineData("R5CT9999ZZZ", false)]
    public void OnlyTheConfiguredSerialCounts(string serial, bool online)
    {
        Assert.Equal(online, SystemHelpers.IsAdbDeviceOnline(Devices, serial));
    }

    private const string Mdns =
        "List of discovered mdns services\n" +
        "adb-R5CT1111-Other1\t_adb-tls-connect._tcp\t192.0.2.40:41111\n" +
        "adb-R5CT3333-AbCdEf\t_adb-tls-pairing._tcp\t192.0.2.30:42222\n" +
        "adb-R5CT3333-AbCdEf\t_adb-tls-connect._tcp.\t192.0.2.30:37123\n";

    [Fact]
    public void ConnectsOnlyTheMatchingTlsAdvertisement()
    {
        Assert.Equal("192.0.2.30:37123", SystemHelpers.FindTlsEndpointForSerial(Mdns, "adb-R5CT3333-AbCdEf._adb-tls-connect._tcp"));
        // A USB serial or a host:port serial is never connected by WarpKMWin.
        Assert.Null(SystemHelpers.FindTlsEndpointForSerial(Mdns, "R5CT3333"));
        Assert.Null(SystemHelpers.FindTlsEndpointForSerial(Mdns, "192.0.2.30:5555"));
        // No advertisement for this instance: nothing to connect.
        Assert.Null(SystemHelpers.FindTlsEndpointForSerial(Mdns, "adb-R5CT4444-Zz._adb-tls-connect._tcp"));
        Assert.Null(SystemHelpers.FindTlsEndpointForSerial(
            "adb-R5CT3333-AbCdEf\t_adb-tls-connect._tcp\t192.0.2.30:5555;reboot\n", "adb-R5CT3333-AbCdEf._adb-tls-connect._tcp"));
    }
}
