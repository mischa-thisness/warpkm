using WarpKMWin.Services;
using WarpKMWin.ViewModels;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>The bench and compare CLI verbs take their arguments in any order, as on macOS (COR-30).</summary>
public sealed class CliBenchArgsTests
{
    [Fact]
    public void TargetWithoutRateIsHonoured()
    {
        var (hz, target, tag) = WarpViewModel.ParseBenchArgs(new[] { "bench", "pixel" });
        Assert.Equal(500, hz);
        Assert.Equal(RemoteTarget.Pixel, target);
        Assert.Null(tag);
    }

    [Fact]
    public void TokensMayComeInAnyOrder()
    {
        var (hz, target, tag) = WarpViewModel.ParseBenchArgs(new[] { "bench", "lan", "pixel", "1000" });
        Assert.Equal(1000, hz);
        Assert.Equal(RemoteTarget.Pixel, target);
        Assert.Equal(TransportTag.Lan, tag);
    }

    [Fact]
    public void CompareTargetWithoutRateIsHonoured()
    {
        var (hz, target, _) = WarpViewModel.ParseBenchArgs(new[] { "compare", "android" });
        Assert.Equal(500, hz);
        Assert.Equal(RemoteTarget.Pixel, target);
    }

    [Fact]
    public void DefaultsAndOutOfRangeRate()
    {
        var (hz, target, tag) = WarpViewModel.ParseBenchArgs(new[] { "bench", "5" });
        Assert.Equal(500, hz);
        Assert.Equal(RemoteTarget.Mac, target);
        Assert.Null(tag);
    }
}
