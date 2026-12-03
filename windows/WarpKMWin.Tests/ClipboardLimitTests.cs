using System.Text;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Explicit clipboard pushes send a UTF-8-safe prefix of at most 1350 bytes and can tell when they cut (COR-18).</summary>
public sealed class ClipboardLimitTests
{
    [Fact]
    public void ShortTextIsSentWhole()
    {
        Assert.Equal(12, UdpEngine.ClipboardPayloadBytes("hello-warpkm"));
    }

    [Fact]
    public void LongTextIsCutAtTheLimit()
    {
        string text = new('a', 2000);
        Assert.Equal(UdpEngine.MaxClipboardBytes, UdpEngine.ClipboardPayloadBytes(text));
    }

    [Fact]
    public void CutNeverSplitsACharacter()
    {
        // 1349 ASCII bytes then a 3-byte character: the character does not fit and is dropped whole.
        string text = new string('a', 1349) + "€" + "tail";
        int sent = UdpEngine.ClipboardPayloadBytes(text);
        Assert.Equal(1349, sent);
        Assert.True(sent < Encoding.UTF8.GetByteCount(text));
    }
}
