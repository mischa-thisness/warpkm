using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>The parked cursor stays off the corner pixel and the taskbar edge (COR-40).</summary>
public sealed class CursorParkTests
{
    [Fact]
    public void ParksInsideTheWorkAreaAwayFromTheCorner()
    {
        // 1920x1080 monitor with a 48 px taskbar at the bottom: work area 0,0 - 1920,1032.
        var (x, y) = MonitorMetricsHelper.CursorParkPoint(0, 0, 1920, 1032, 6);
        Assert.Equal(1913, x);
        Assert.Equal(1025, y);
        Assert.True(x < 1919 && y < 1031);
    }

    [Fact]
    public void WorksOnMonitorsLeftOfAndAboveThePrimary()
    {
        var (x, y) = MonitorMetricsHelper.CursorParkPoint(-2560, -400, 0, 1040, 6);
        Assert.Equal(-7, x);
        Assert.Equal(1033, y);
    }

    [Fact]
    public void ClampsToTinyWorkAreas()
    {
        var (x, y) = MonitorMetricsHelper.CursorParkPoint(100, 200, 103, 202, 6);
        Assert.Equal(100, x);
        Assert.Equal(200, y);
    }
}
