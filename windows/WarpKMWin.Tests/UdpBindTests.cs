using System.IO;
using System.Net;
using System.Net.Sockets;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// UDP 48890 is owned exclusively, and a port that is already taken is reported instead of
/// crashing the app (ENG-V1, ENG-7, COR-42). Only the failure path is exercised: a successful
/// Start would send heartbeats to the default peer addresses. The log goes to a temporary folder.
/// </summary>
[Collection(EnvironmentSerial.Name)]
public sealed class UdpBindTests : IDisposable
{
    private readonly string _dir;
    private readonly string? _oldLog;

    public UdpBindTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "warpkm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _oldLog = Environment.GetEnvironmentVariable("WARPKM_LOG_PATH");
        Environment.SetEnvironmentVariable("WARPKM_LOG_PATH", Path.Combine(_dir, "warpkm-win.log"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("WARPKM_LOG_PATH", _oldLog);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void StartReportsAPortThatIsAlreadyTaken()
    {
        using var holder = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        holder.Bind(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)holder.LocalEndPoint!).Port;

        using var engine = new UdpEngine();
        engine.Start(port);

        Assert.False(engine.IsListening);
        Assert.Equal(port, engine.BoundPort);
        Assert.NotNull(engine.BindError);
        Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), engine.BindError, StringComparison.Ordinal);
        Assert.Contains("bind 0.0.0.0:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture) + " failed", File.ReadAllText(Path.Combine(_dir, "warpkm-win.log")), StringComparison.Ordinal);
    }

    [Fact]
    public void AddressInUseIsExplained()
    {
        string text = UdpEngine.DescribeBindFailure(48890, new SocketException((int)SocketError.AddressAlreadyInUse));
        Assert.Contains("already in use", text, StringComparison.Ordinal);
        text = UdpEngine.DescribeBindFailure(48890, new SocketException((int)SocketError.AccessDenied));
        Assert.Contains("excluded port range", text, StringComparison.Ordinal);
    }
}
