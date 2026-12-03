using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>Modifier remapping a Windows host applies before keys go to a Mac (KeyBindings.cs).</summary>
public sealed class KeyBindingsTests
{
    private const uint VkLControl = 0xA2, VkRControl = 0xA3, VkControl = 0x11, VkLWin = 0x5B, VkRWin = 0x5C;
    private const uint VkLMenu = 0xA4, VkRMenu = 0xA5, VkMenu = 0x12, VkApps = 0x5D, VkCapital = 0x14;

    [Theory]
    // preset, VK, extended, HID sent to the Mac
    [InlineData(WinBindingPreset.WinToMacSmart, VkLControl, false, (ushort)0xE3)] // Ctrl -> Cmd
    [InlineData(WinBindingPreset.WinToMacSmart, VkControl, false, (ushort)0xE3)]
    [InlineData(WinBindingPreset.WinToMacSmart, VkLWin, false, (ushort)0xE0)]     // Win -> Ctrl
    [InlineData(WinBindingPreset.WinToMacSmart, VkLMenu, false, (ushort)0xE2)]    // Alt -> Option
    [InlineData(WinBindingPreset.WinToMacSmart, VkRControl, false, (ushort)0xE7)] // right Ctrl -> right Cmd
    [InlineData(WinBindingPreset.WinToMacSmart, VkControl, true, (ushort)0xE7)]
    [InlineData(WinBindingPreset.WinToMacSmart, VkRWin, false, (ushort)0xE4)]
    [InlineData(WinBindingPreset.WinToMacSmart, VkMenu, true, (ushort)0xE6)]     // AltGr -> right Option
    [InlineData(WinBindingPreset.WinToMacSmart, VkApps, false, (ushort)0xE7)]
    [InlineData(WinBindingPreset.Passthrough, VkLControl, false, (ushort)0xE0)]
    [InlineData(WinBindingPreset.Passthrough, VkLWin, false, (ushort)0xE3)]
    [InlineData(WinBindingPreset.Passthrough, VkRMenu, false, (ushort)0xE6)]
    [InlineData(WinBindingPreset.BottomRowMac, VkLWin, false, (ushort)0xE2)]
    [InlineData(WinBindingPreset.BottomRowMac, VkLMenu, false, (ushort)0xE3)]
    [InlineData(WinBindingPreset.BottomRowMac, VkCapital, false, (ushort)0x39)]
    public void PresetsMapModifiers(WinBindingPreset preset, uint vk, bool extended, ushort hid)
    {
        var bindings = KeyBindingsConfig.Preset(preset);
        Assert.True(bindings.TryMapWinKeyToHid(vk, 0, extended, out ushort got));
        Assert.Equal(hid, got);
    }

    [Fact]
    public void DisabledModifierSendsNothing()
    {
        var bindings = KeyBindingsConfig.Preset(WinBindingPreset.Passthrough);
        Assert.Equal(MacKeyTarget.Disabled, bindings.AppsMenu);
        Assert.False(bindings.TryMapWinKeyToHid(VkApps, 0x5D, true, out _));
    }

    [Fact]
    public void OrdinaryKeysAreNotRemapped()
    {
        foreach (WinBindingPreset preset in Enum.GetValues<WinBindingPreset>())
        {
            var bindings = KeyBindingsConfig.Preset(preset);
            Assert.True(bindings.TryMapWinKeyToHid(0x41, 0x1E, false, out ushort a));
            Assert.Equal(0x04, a);
        }
    }

    [Fact]
    public void CloneIsAnEqualIndependentCopy()
    {
        var original = KeyBindingsConfig.Preset(WinBindingPreset.BottomRowMac);
        var copy = original.Clone();
        Assert.True(copy.ValueEquals(original));
        copy.LeftCtrl = MacKeyTarget.F13;
        Assert.False(copy.ValueEquals(original));
        Assert.Equal(MacKeyTarget.LeftCtrl, original.LeftCtrl);
    }

    [Fact]
    public void EveryMacTargetButDisabledHasAHidUsage()
    {
        foreach (MacKeyTarget target in Enum.GetValues<MacKeyTarget>())
        {
            Assert.Equal(target != MacKeyTarget.Disabled, target.HidUsage().HasValue);
        }
    }
}
