using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Keys held across a crossing are released locally on return (COR-9).</summary>
public sealed class HeldKeyTrackerTests
{
    private const uint VkLControl = 0xA2;
    private const uint VkLShift = 0xA0;
    private const uint VkLWin = 0x5B;
    private const uint VkA = 0x41;

    [Fact]
    public void OwesOnlyReleasesOfKeysThatWereDownAtEntry()
    {
        var t = new HeldKeyTracker();
        t.Begin([(int)VkLControl, (int)VkLShift]);

        Assert.False(t.OnCapturedKey(VkA, 0x1E, false, down: true));
        Assert.False(t.OnCapturedKey(VkA, 0x1E, false, down: false));      // pressed during capture
        Assert.True(t.OnCapturedKey(VkLControl, 0x1D, false, down: false)); // held at entry
        Assert.False(t.OnCapturedKey(VkLControl, 0x1D, false, down: false)); // only once

        var owed = t.TakeOwed();
        Assert.Single(owed);
        Assert.Equal(new HeldKeyTracker.OwedKeyUp((ushort)VkLControl, 0x1D, false), owed[0]);
        Assert.Empty(t.TakeOwed());
    }

    [Fact]
    public void StillHeldKeysAreNotOwed()
    {
        var t = new HeldKeyTracker();
        t.Begin([(int)VkLShift]);
        Assert.Empty(t.TakeOwed());
    }

    [Fact]
    public void BeginResetsThePreviousSession()
    {
        var t = new HeldKeyTracker();
        t.Begin([(int)VkLShift]);
        t.Begin([]);
        Assert.False(t.OnCapturedKey(VkLShift, 0x2A, false, down: false));
        Assert.Empty(t.TakeOwed());
    }

    [Fact]
    public void WindowsAndAltAreReleasedLast()
    {
        var t = new HeldKeyTracker();
        t.Begin([(int)VkLWin, (int)VkLControl]);
        t.OnCapturedKey(VkLWin, 0x5B, true, down: false);
        t.OnCapturedKey(VkLControl, 0x1D, false, down: false);
        var owed = t.TakeOwed();
        Assert.Equal([(ushort)VkLControl, (ushort)VkLWin], owed.Select(k => k.Vk).ToArray());
        Assert.True(HeldKeyTracker.NeedsMenuMask((ushort)VkLWin));
        Assert.False(HeldKeyTracker.NeedsMenuMask((ushort)VkLControl));
    }

    [Theory]
    [InlineData(0x01, false)] // VK_LBUTTON
    [InlineData(0x06, false)] // VK_XBUTTON2
    [InlineData(0x10, false)] // VK_SHIFT (generic)
    [InlineData(0x11, false)] // VK_CONTROL (generic)
    [InlineData(0x12, false)] // VK_MENU (generic)
    [InlineData(0xA0, true)]  // VK_LSHIFT
    [InlineData(0x41, true)]  // 'A'
    [InlineData(0xFF, false)]
    public void TracksKeyboardKeysOnly(int vk, bool tracked) =>
        Assert.Equal(tracked, HeldKeyTracker.IsTrackedVk(vk));
}
