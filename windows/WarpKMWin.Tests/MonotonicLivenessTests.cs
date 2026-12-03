using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Peer liveness runs on the monotonic clock, not the wall clock (COR-41).</summary>
public sealed class MonotonicLivenessTests
{
    [Fact]
    public void NeverSeenIsInfinitelyOld()
    {
        Assert.Equal(TimeSpan.MaxValue, WkmProto.ElapsedSinceMonotonic(0, 5_000_000_000UL));
        Assert.False(new PeerPathInfo().IsAlive);
    }

    [Fact]
    public void ElapsedIsTheMonotonicDifference()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2500), WkmProto.ElapsedSinceMonotonic(1_000_000_000UL, 3_500_000_000UL));
        Assert.Equal(TimeSpan.Zero, WkmProto.ElapsedSinceMonotonic(3_500_000_000UL, 1_000_000_000UL));
    }

    [Fact]
    public void PathAliveFollowsTheMonotonicStamp()
    {
        var fresh = new PeerPathInfo { LastSeenNs = WkmProto.MonotonicNowNs() };
        Assert.True(fresh.IsAlive);
        Assert.True(fresh.Clone().IsAlive);
        ulong now = WkmProto.MonotonicNowNs();
        if (now > 5_000_000_000UL)
            Assert.False(new PeerPathInfo { LastSeenNs = now - 5_000_000_000UL }.IsAlive);
    }
}
