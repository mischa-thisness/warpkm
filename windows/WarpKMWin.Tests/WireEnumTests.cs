using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Edge bytes from ENTER, LEAVE and ROLE_SYNC are checked before they become enum values (SEC-26).</summary>
public sealed class WireEnumTests
{
    [Theory]
    [InlineData(0, CrossingEdge.Left)]
    [InlineData(1, CrossingEdge.Right)]
    [InlineData(2, CrossingEdge.Top)]
    [InlineData(3, CrossingEdge.Bottom)]
    public void TryEdgeFromWireAcceptsTheFourEdges(byte wire, CrossingEdge expected)
    {
        Assert.True(WkmProto.TryEdgeFromWire(wire, out var edge));
        Assert.Equal(expected, edge);
        Assert.True(Enum.IsDefined(edge));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(0x80)]
    [InlineData(0xFF)]
    public void TryEdgeFromWireRefusesEverythingElse(byte wire)
    {
        Assert.False(WkmProto.TryEdgeFromWire(wire, out _));
    }
}
