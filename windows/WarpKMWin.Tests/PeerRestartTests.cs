using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Only a HELLO with a new session counts as a peer restart (COR-26).</summary>
public sealed class PeerRestartTests
{
    [Fact]
    public void FirstHelloIsNotARestart()
    {
        uint last = 0;
        Assert.False(UdpEngine.NoteHelloSession(ref last, 0x1111_1111));
        Assert.Equal(0x1111_1111u, last);
    }

    [Fact]
    public void SameSessionIsNotARestartAndANewOneIs()
    {
        uint last = 0x1111_1111;
        Assert.False(UdpEngine.NoteHelloSession(ref last, 0x1111_1111));
        Assert.True(UdpEngine.NoteHelloSession(ref last, 0x2222_2222));
        Assert.Equal(0x2222_2222u, last);
        Assert.False(UdpEngine.NoteHelloSession(ref last, 0x2222_2222));
    }

    [Fact]
    public void SessionZeroIsIgnored()
    {
        uint last = 0x1111_1111;
        Assert.False(UdpEngine.NoteHelloSession(ref last, 0));
        Assert.Equal(0x1111_1111u, last);
    }
}
