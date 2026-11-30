using System.Runtime.InteropServices;

namespace WarpKMWin.Services;

public enum WinModifierSlot
{
    LeftCtrl = 0,
    LeftWin = 1,
    LeftAlt = 2,
    RightAlt = 3,
    RightWin = 4,
    RightCtrl = 5,
    AppsMenu = 6,
    CapsLock = 7
}

public enum MacKeyTarget
{
    LeftCmd,
    RightCmd,
    LeftCtrl,
    RightCtrl,
    LeftOpt,
    RightOpt,
    LeftShift,
    RightShift,
    CapsLock,
    Escape,
    F13,
    F14,
    F15,
    F16,
    Disabled
}

public enum WinMouseButtonSlot
{
    Middle = 0,
    Side1 = 1,
    Side2 = 2
}

public enum WinMouseButtonAction
{
    MiddleClick,
    MouseBackX1,
    MouseForwardX2,
    MacBrowserBack,    // Cmd + [
    MacBrowserFwd,     // Cmd + ]
    MacMissionControl, // Ctrl + Up
    MacAppSwitcher,    // Cmd + Tab
    MacCopy,           // Cmd + C
    MacPaste,          // Cmd + V
    MacUndo,           // Cmd + Z
    MacCloseTab,       // Cmd + W
    MacSpotlight,      // Cmd + Space
    EscapeKey,         // Esc
    MediaMute,         // Mute Audio
    MediaPlay,         // Play / Pause
    Disabled
}

public enum WinBindingPreset
{
    WinToMacSmart = 0,
    Passthrough = 1,
    BottomRowMac = 2
}

public sealed record ChoiceItem<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record InspectedInputEvent(
    DateTime Timestamp,
    string Kind,
    string SourceText,
    string TargetText,
    WinModifierSlot? ModSlot,
    WinMouseButtonSlot? MouseSlot);

public static class KeyBindingExtensions
{
    public static string Label(this WinModifierSlot slot) => slot switch
    {
        WinModifierSlot.LeftCtrl => "Left Ctrl",
        WinModifierSlot.LeftWin => "Left Win (\u229E)",
        WinModifierSlot.LeftAlt => "Left Alt",
        WinModifierSlot.RightAlt => "Right Alt / AltGr",
        WinModifierSlot.RightWin => "Right Win (\u229E)",
        WinModifierSlot.RightCtrl => "Right Ctrl",
        WinModifierSlot.AppsMenu => "Menu / Apps Key",
        WinModifierSlot.CapsLock => "Caps Lock",
        _ => slot.ToString()
    };

    public static WinModifierSlot? SlotFromVk(uint vkCode, bool isExtended = false) => vkCode switch
    {
        0xA2 => WinModifierSlot.LeftCtrl,
        0xA3 => WinModifierSlot.RightCtrl,
        0x11 => isExtended ? WinModifierSlot.RightCtrl : WinModifierSlot.LeftCtrl,
        0x5B => WinModifierSlot.LeftWin,
        0xA4 => WinModifierSlot.LeftAlt,
        0xA5 => WinModifierSlot.RightAlt,
        0x12 => isExtended ? WinModifierSlot.RightAlt : WinModifierSlot.LeftAlt,
        0x5C => WinModifierSlot.RightWin,
        0x5D => WinModifierSlot.AppsMenu,
        0x14 => WinModifierSlot.CapsLock,
        _ => null
    };

    public static string Label(this MacKeyTarget target) => target switch
    {
        MacKeyTarget.LeftCmd => "Left Command (\u2318)",
        MacKeyTarget.RightCmd => "Right Command (\u2318)",
        MacKeyTarget.LeftCtrl => "Left Control (\u2303)",
        MacKeyTarget.RightCtrl => "Right Control (\u2303)",
        MacKeyTarget.LeftOpt => "Left Option (\u2325)",
        MacKeyTarget.RightOpt => "Right Option (\u2325)",
        MacKeyTarget.LeftShift => "Left Shift (\u21E7)",
        MacKeyTarget.RightShift => "Right Shift (\u21E7)",
        MacKeyTarget.CapsLock => "Caps Lock (\u21EA)",
        MacKeyTarget.Escape => "Escape (\u238B)",
        MacKeyTarget.F13 => "F13",
        MacKeyTarget.F14 => "F14",
        MacKeyTarget.F15 => "F15",
        MacKeyTarget.F16 => "F16",
        MacKeyTarget.Disabled => "Disabled",
        _ => target.ToString()
    };

    public static ushort? HidUsage(this MacKeyTarget target) => target switch
    {
        MacKeyTarget.LeftCtrl => 0xE0,
        MacKeyTarget.LeftShift => 0xE1,
        MacKeyTarget.LeftOpt => 0xE2,
        MacKeyTarget.LeftCmd => 0xE3,
        MacKeyTarget.RightCtrl => 0xE4,
        MacKeyTarget.RightShift => 0xE5,
        MacKeyTarget.RightOpt => 0xE6,
        MacKeyTarget.RightCmd => 0xE7,
        MacKeyTarget.CapsLock => 0x39,
        MacKeyTarget.Escape => 0x29,
        MacKeyTarget.F13 => 0x68,
        MacKeyTarget.F14 => 0x69,
        MacKeyTarget.F15 => 0x6A,
        MacKeyTarget.F16 => 0x6B,
        MacKeyTarget.Disabled => null,
        _ => null
    };

    public static string Label(this WinMouseButtonSlot slot) => slot switch
    {
        WinMouseButtonSlot.Middle => "Middle Click (Btn 2)",
        WinMouseButtonSlot.Side1 => "Side 1 / Back (X1)",
        WinMouseButtonSlot.Side2 => "Side 2 / Forward (X2)",
        _ => slot.ToString()
    };

    public static string Label(this WinMouseButtonAction action) => action switch
    {
        WinMouseButtonAction.MiddleClick => "Middle Click",
        WinMouseButtonAction.MouseBackX1 => "Mouse Back (X1)",
        WinMouseButtonAction.MouseForwardX2 => "Mouse Forward (X2)",
        WinMouseButtonAction.MacBrowserBack => "Mac Back (\u2318[)",
        WinMouseButtonAction.MacBrowserFwd => "Mac Forward (\u2318])",
        WinMouseButtonAction.MacMissionControl => "Mission Control (\u2303\u2191)",
        WinMouseButtonAction.MacAppSwitcher => "App Switcher (\u2318Tab)",
        WinMouseButtonAction.MacCopy => "Copy (\u2318C)",
        WinMouseButtonAction.MacPaste => "Paste (\u2318V)",
        WinMouseButtonAction.MacUndo => "Undo (\u2318Z)",
        WinMouseButtonAction.MacCloseTab => "Close Tab (\u2318W)",
        WinMouseButtonAction.MacSpotlight => "Spotlight (\u2318Space)",
        WinMouseButtonAction.EscapeKey => "Escape",
        WinMouseButtonAction.MediaMute => "Mute Audio",
        WinMouseButtonAction.MediaPlay => "Play / Pause",
        WinMouseButtonAction.Disabled => "Disabled",
        _ => action.ToString()
    };

    public static byte? NativeMouseBtn(this WinMouseButtonAction action) => action switch
    {
        WinMouseButtonAction.MiddleClick => WkmProto.BtnMiddle,
        WinMouseButtonAction.MouseBackX1 => WkmProto.BtnX1,
        WinMouseButtonAction.MouseForwardX2 => WkmProto.BtnX2,
        _ => null
    };

    public static ushort[]? KeyComboHid(this WinMouseButtonAction action) => action switch
    {
        WinMouseButtonAction.MacBrowserBack => new ushort[] { 0xE3, 0x2F },    // Cmd + [
        WinMouseButtonAction.MacBrowserFwd => new ushort[] { 0xE3, 0x30 },     // Cmd + ]
        WinMouseButtonAction.MacMissionControl => new ushort[] { 0xE0, 0x52 }, // Ctrl + Up
        WinMouseButtonAction.MacAppSwitcher => new ushort[] { 0xE3, 0x2B },    // Cmd + Tab
        WinMouseButtonAction.MacCopy => new ushort[] { 0xE3, 0x06 },           // Cmd + C
        WinMouseButtonAction.MacPaste => new ushort[] { 0xE3, 0x19 },          // Cmd + V
        WinMouseButtonAction.MacUndo => new ushort[] { 0xE3, 0x1D },           // Cmd + Z
        WinMouseButtonAction.MacCloseTab => new ushort[] { 0xE3, 0x1A },       // Cmd + W
        WinMouseButtonAction.MacSpotlight => new ushort[] { 0xE3, 0x2C },      // Cmd + Space
        WinMouseButtonAction.EscapeKey => new ushort[] { 0x29 },               // Esc
        WinMouseButtonAction.MediaMute => new ushort[] { 0x7F },               // Mute
        WinMouseButtonAction.MediaPlay => new ushort[] { 0xE8 },               // Play / Pause
        _ => null
    };
}

public sealed class KeyBindingsConfig
{
    public MacKeyTarget LeftCtrl { get; set; } = MacKeyTarget.LeftCmd;
    public MacKeyTarget LeftWin { get; set; } = MacKeyTarget.LeftCtrl;
    public MacKeyTarget LeftAlt { get; set; } = MacKeyTarget.LeftOpt;
    public MacKeyTarget RightAlt { get; set; } = MacKeyTarget.RightOpt;
    public MacKeyTarget RightWin { get; set; } = MacKeyTarget.RightCtrl;
    public MacKeyTarget RightCtrl { get; set; } = MacKeyTarget.RightCmd;
    public MacKeyTarget AppsMenu { get; set; } = MacKeyTarget.RightCmd;
    public MacKeyTarget CapsLock { get; set; } = MacKeyTarget.CapsLock;

    public WinMouseButtonAction MouseMiddle { get; set; } = WinMouseButtonAction.MiddleClick;
    public WinMouseButtonAction MouseSide1 { get; set; } = WinMouseButtonAction.MacBrowserBack;
    public WinMouseButtonAction MouseSide2 { get; set; } = WinMouseButtonAction.MacBrowserFwd;

    public static KeyBindingsConfig Preset(WinBindingPreset preset) => preset switch
    {
        WinBindingPreset.WinToMacSmart => new KeyBindingsConfig(),
        WinBindingPreset.Passthrough => new KeyBindingsConfig
        {
            LeftCtrl = MacKeyTarget.LeftCtrl,
            LeftWin = MacKeyTarget.LeftCmd,
            LeftAlt = MacKeyTarget.LeftOpt,
            RightAlt = MacKeyTarget.RightOpt,
            RightWin = MacKeyTarget.RightCmd,
            RightCtrl = MacKeyTarget.RightCtrl,
            AppsMenu = MacKeyTarget.Disabled,
            CapsLock = MacKeyTarget.CapsLock,
            MouseMiddle = WinMouseButtonAction.MiddleClick,
            MouseSide1 = WinMouseButtonAction.MouseBackX1,
            MouseSide2 = WinMouseButtonAction.MouseForwardX2
        },
        WinBindingPreset.BottomRowMac => new KeyBindingsConfig
        {
            LeftCtrl = MacKeyTarget.LeftCtrl,
            LeftWin = MacKeyTarget.LeftOpt,
            LeftAlt = MacKeyTarget.LeftCmd,
            RightAlt = MacKeyTarget.RightCmd,
            RightWin = MacKeyTarget.RightOpt,
            RightCtrl = MacKeyTarget.RightCtrl,
            AppsMenu = MacKeyTarget.RightOpt,
            CapsLock = MacKeyTarget.CapsLock,
            MouseMiddle = WinMouseButtonAction.MiddleClick,
            MouseSide1 = WinMouseButtonAction.MacBrowserBack,
            MouseSide2 = WinMouseButtonAction.MacBrowserFwd
        },
        _ => new KeyBindingsConfig()
    };

    public KeyBindingsConfig Clone() => new()
    {
        LeftCtrl = LeftCtrl,
        LeftWin = LeftWin,
        LeftAlt = LeftAlt,
        RightAlt = RightAlt,
        RightWin = RightWin,
        RightCtrl = RightCtrl,
        AppsMenu = AppsMenu,
        CapsLock = CapsLock,
        MouseMiddle = MouseMiddle,
        MouseSide1 = MouseSide1,
        MouseSide2 = MouseSide2
    };

    public bool ValueEquals(KeyBindingsConfig other) =>
        LeftCtrl == other.LeftCtrl &&
        LeftWin == other.LeftWin &&
        LeftAlt == other.LeftAlt &&
        RightAlt == other.RightAlt &&
        RightWin == other.RightWin &&
        RightCtrl == other.RightCtrl &&
        AppsMenu == other.AppsMenu &&
        CapsLock == other.CapsLock &&
        MouseMiddle == other.MouseMiddle &&
        MouseSide1 == other.MouseSide1 &&
        MouseSide2 == other.MouseSide2;

    public MacKeyTarget GetTarget(WinModifierSlot slot) => slot switch
    {
        WinModifierSlot.LeftCtrl => LeftCtrl,
        WinModifierSlot.LeftWin => LeftWin,
        WinModifierSlot.LeftAlt => LeftAlt,
        WinModifierSlot.RightAlt => RightAlt,
        WinModifierSlot.RightWin => RightWin,
        WinModifierSlot.RightCtrl => RightCtrl,
        WinModifierSlot.AppsMenu => AppsMenu,
        WinModifierSlot.CapsLock => CapsLock,
        _ => MacKeyTarget.Disabled
    };

    public WinMouseButtonAction GetAction(WinMouseButtonSlot slot) => slot switch
    {
        WinMouseButtonSlot.Middle => MouseMiddle,
        WinMouseButtonSlot.Side1 => MouseSide1,
        WinMouseButtonSlot.Side2 => MouseSide2,
        _ => WinMouseButtonAction.Disabled
    };

    public bool TryMapWinKeyToHid(uint vkCode, uint scanCode, bool isExtended, out ushort hid)
    {
        if (KeyBindingExtensions.SlotFromVk(vkCode, isExtended) is WinModifierSlot slot)
        {
            var mapped = GetTarget(slot).HidUsage();
            if (mapped.HasValue)
            {
                hid = mapped.Value;
                return true;
            }
            hid = 0;
            return false;
        }
        return WinHidKeyMap.TryWinToHid(vkCode, scanCode, isExtended, out hid);
    }

    public InspectedInputEvent DescribeWinKeyMapping(uint vkCode, uint scanCode, bool isExtended)
    {
        if (KeyBindingExtensions.SlotFromVk(vkCode, isExtended) is WinModifierSlot slot)
        {
            var target = GetTarget(slot);
            var h = target.HidUsage();
            string outText = h.HasValue ? $"{target.Label()} (HID 0x{h.Value:X2})" : "Disabled";
            return new InspectedInputEvent(DateTime.Now, "MOD", $"{slot.Label()} (VK 0x{vkCode:X2})", outText, slot, null);
        }

        if (WinHidKeyMap.TryWinToHid(vkCode, scanCode, isExtended, out ushort hid))
        {
            string name = WinHidKeyMap.HidName(hid);
            return new InspectedInputEvent(DateTime.Now, "KEY", $"{name} (VK 0x{vkCode:X2})", $"{name} (HID 0x{hid:X2})", null, null);
        }

        return new InspectedInputEvent(DateTime.Now, "KEY", $"Key VK 0x{vkCode:X2} (scan 0x{scanCode:X2})", "Not mapped", null, null);
    }

    public InspectedInputEvent DescribeWinMouseMapping(WinMouseButtonSlot slot)
    {
        var act = GetAction(slot);
        return new InspectedInputEvent(DateTime.Now, "MOUSE", slot.Label(), act.Label(), null, slot);
    }
}

/// <summary>
/// Read-only Win32 RawInput device scanner to detect connected Keychron (VID_3434) hardware.
/// </summary>
public static class WinHidDeviceScanner
{
    public static List<string> ConnectedKeychronDevices()
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            uint count = 0;
            uint structSize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
            if (GetRawInputDeviceList(null, ref count, structSize) != 0 || count == 0)
                return found;

            var list = new RAWINPUTDEVICELIST[count];
            if (GetRawInputDeviceList(list, ref count, structSize) == uint.MaxValue)
                return found;

            for (int i = 0; i < count; i++)
            {
                uint charCount = 0;
                GetRawInputDeviceInfoW(list[i].hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref charCount);
                if (charCount == 0 || charCount > 1024) continue;

                IntPtr buf = Marshal.AllocHGlobal((int)(charCount * 2));
                try
                {
                    if (GetRawInputDeviceInfoW(list[i].hDevice, RIDI_DEVICENAME, buf, ref charCount) != uint.MaxValue)
                    {
                        string path = Marshal.PtrToStringUni(buf) ?? "";
                        if (path.Contains("VID_3434", StringComparison.OrdinalIgnoreCase))
                        {
                            string label = IdentifyKeychronPid(path);
                            if (seen.Add(label)) found.Add(label);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch { }

        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }

    private static string IdentifyKeychronPid(string devicePath)
    {
        int pidIdx = devicePath.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
        if (pidIdx >= 0 && pidIdx + 8 <= devicePath.Length)
        {
            string pid = devicePath.Substring(pidIdx + 4, 4).ToUpperInvariant();
            return pid switch
            {
                "0BC0" => "Keychron Q12 HE",
                "D028" => "Keychron Ultra-Link 8K",
                _ => $"Keychron HID (PID {pid})"
            };
        }
        return "Keychron HID Device";
    }

    private const uint RIDI_DEVICENAME = 0x20000007;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICELIST
    {
        public IntPtr hDevice;
        public uint dwType;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceInfoW(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);
}
