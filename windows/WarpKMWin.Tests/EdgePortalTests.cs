using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// Edge-portal geometry (WkmProtocol.cs). The macOS twin in Protocol.swift is checked with the same
/// table in macos/Tests/WarpKMTests/ProtocolTests.swift; keep the two tables in step.
/// </summary>
public sealed class EdgePortalTests
{
    private const double Eps = 1e-9;

    [Theory]
    // position, span, start, end
    [InlineData(0.5, 0.54, 0.23, 0.77)]
    [InlineData(0.0, 0.54, 0.0, 0.54)]
    [InlineData(1.0, 0.54, 0.46, 1.0)]
    [InlineData(0.5, 1.0, 0.0, 1.0)]
    [InlineData(0.5, 0.01, 0.47, 0.53)]   // span clamps to 0.06
    [InlineData(0.5, 2.0, 0.0, 1.0)]      // span clamps to 1.0
    [InlineData(-1.0, 0.5, 0.0, 0.5)]     // position clamps to 0
    [InlineData(7.0, 0.5, 0.5, 1.0)]      // position clamps to 1
    public void StartAndEnd(double position, double span, double start, double end)
    {
        var p = new EdgePortal(position, span, 16.0);
        Assert.Equal(start, p.Start, 9);
        Assert.Equal(end, p.End, 9);
        Assert.True(p.Contains(start) && p.Contains(end) && p.Contains((start + end) / 2));
        Assert.False(p.Contains(start - 0.001) && start > 0);
        Assert.False(p.Contains(end + 0.001) && end < 1);
    }

    [Theory]
    [InlineData(0.5, 0.54)]
    [InlineData(0.0, 0.11)]
    [InlineData(1.0, 0.3)]
    [InlineData(0.25, 1.0)]
    public void HostToRemoteAndBackRoundTrips(double position, double span)
    {
        var p = new EdgePortal(position, span, 16.0);
        Assert.Equal(0, p.HostToRemoteNormU16(p.Start));
        Assert.Equal(65535, p.HostToRemoteNormU16(p.End));
        Assert.Equal(0, p.HostToRemoteNormU16(p.Start - 0.2));   // outside the portal clamps
        Assert.Equal(65535, p.HostToRemoteNormU16(p.End + 0.2));
        for (int i = 0; i <= 20; i++)
        {
            double frac = p.Start + (p.End - p.Start) * i / 20.0;
            ushort norm = p.HostToRemoteNormU16(frac);
            // One norm step is span/65535 of the edge; rounding loses at most half of it.
            Assert.InRange(p.RemoteToHostFrac(norm), frac - p.ClampedSpan / 65535.0 - Eps, frac + p.ClampedSpan / 65535.0 + Eps);
        }
        Assert.Equal(p.Start, p.RemoteToHostFrac(0), 9);
        Assert.Equal(p.End, p.RemoteToHostFrac(65535), 9);
    }

    [Fact]
    public void Overlaps()
    {
        var left = new EdgePortal(0.0, 0.4, 16.0);    // [0, 0.4]
        var right = new EdgePortal(1.0, 0.4, 16.0);   // [0.6, 1]
        var middle = new EdgePortal(0.5, 0.4, 16.0);  // [0.3, 0.7]
        var touching = new EdgePortal(0.4 / 0.6, 0.4, 16.0); // [0.4, 0.8]
        Assert.False(left.Overlaps(right));
        Assert.True(left.Overlaps(middle));
        Assert.True(middle.Overlaps(right));
        Assert.False(left.Overlaps(touching)); // shared border only (within the 0.005 tolerance)
        Assert.True(middle.Overlaps(middle));
    }

    [Theory]
    // 16:10 16" remote on a 600 x 340 mm host: left/right use the remote's height, top/bottom its width.
    [InlineData(16.0, 2560, 1600, CrossingEdge.Right, 600.0, 340.0, 215.3929 / 340.0)]
    [InlineData(16.0, 2560, 1600, CrossingEdge.Bottom, 600.0, 340.0, 344.6286 / 600.0)]
    // Tiny phone on a big host clamps to the 0.06 minimum.
    [InlineData(2.0, 1080, 2400, CrossingEdge.Top, 1200.0, 700.0, 0.06)]
    // Remote larger than the host clamps to 1.0.
    [InlineData(32.0, 3840, 2160, CrossingEdge.Left, 300.0, 200.0, 1.0)]
    // Missing data: full edge.
    [InlineData(0.0, 2560, 1600, CrossingEdge.Right, 600.0, 340.0, 1.0)]
    [InlineData(16.0, 0, 1600, CrossingEdge.Right, 600.0, 340.0, 1.0)]
    public void PhysicalSpan(double inches, int w, int h, CrossingEdge edge, double hostWmm, double hostHmm, double want)
    {
        Assert.Equal(want, EdgePortal.ComputePhysicalSpan(inches, w, h, edge, hostWmm, hostHmm), 4);
    }
}
