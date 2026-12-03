using System.Globalization;
using System.Text.RegularExpressions;
using WarpKMWin.Services;
using Xunit;

namespace WarpKMWin.Tests;

/// <summary>
/// The HID usage to Win32 key table exists twice: WinHidKeyMap.HidToWin here and hidToWinKey in
/// peer/win32_windows.go. A key that differs between them types a different character depending on
/// which Windows peer runs, so the two must stay identical.
/// </summary>
public sealed partial class HidKeyMapTests
{
    [GeneratedRegex(@"0x(?<hid>[0-9A-Fa-f]+):\s*\{0x(?<scan>[0-9A-Fa-f]+),\s*(?<ext>true|false),\s*0x(?<vk>[0-9A-Fa-f]+)\}")]
    private static partial Regex GoEntry();

    private static Dictionary<ushort, WinKeySpec> GoTable()
    {
        string src = RepoFiles.ReadText("peer", "win32_windows.go");
        int start = src.IndexOf("var hidToWinKey = map[uint16]winKeySpec{", StringComparison.Ordinal);
        Assert.True(start >= 0, "hidToWinKey not found in peer/win32_windows.go");
        int end = src.IndexOf("\n}", start, StringComparison.Ordinal);
        var table = new Dictionary<ushort, WinKeySpec>();
        foreach (Match m in GoEntry().Matches(src[start..end]))
        {
            ushort hid = ushort.Parse(m.Groups["hid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Assert.False(table.ContainsKey(hid), $"HID 0x{hid:X2} listed twice in peer/win32_windows.go");
            table[hid] = new WinKeySpec(
                ushort.Parse(m.Groups["scan"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                m.Groups["ext"].Value == "true",
                ushort.Parse(m.Groups["vk"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        return table;
    }

    [Fact]
    public void GoAndCSharpTablesAreIdentical()
    {
        var go = GoTable();
        Assert.True(go.Count > 100, $"parsed only {go.Count} entries from peer/win32_windows.go");
        var diffs = new List<string>();
        foreach (ushort hid in go.Keys.Union(WinHidKeyMap.HidToWin.Keys).OrderBy(k => k))
        {
            bool inGo = go.TryGetValue(hid, out var g);
            bool inCs = WinHidKeyMap.HidToWin.TryGetValue(hid, out var c);
            if (inGo != inCs || g != c)
                diffs.Add($"HID 0x{hid:X2}: Go {(inGo ? g.ToString() : "missing")}, C# {(inCs ? c.ToString() : "missing")}");
        }
        Assert.True(diffs.Count == 0, string.Join(Environment.NewLine, diffs));
    }

    [Theory]
    // vk, scan, extended, hid
    [InlineData(0x41u, 0x1Eu, false, (ushort)0x04)] // A
    [InlineData(0x0Du, 0x1Cu, false, (ushort)0x28)] // Return
    [InlineData(0x0Du, 0x1Cu, true, (ushort)0x58)]  // keypad Enter
    [InlineData(0x10u, 0x2Au, false, (ushort)0xE1)] // left Shift
    [InlineData(0x10u, 0x36u, false, (ushort)0xE5)] // right Shift
    [InlineData(0x11u, 0x1Du, false, (ushort)0xE0)] // left Ctrl
    [InlineData(0x11u, 0x1Du, true, (ushort)0xE4)]  // right Ctrl
    [InlineData(0x12u, 0x38u, true, (ushort)0xE6)]  // right Alt
    [InlineData(0x5Bu, 0x5Bu, true, (ushort)0xE3)]  // left Win
    [InlineData(0xB3u, 0x00u, false, (ushort)0xE8)] // media play/pause
    public void WinToHid(uint vk, uint scan, bool extended, ushort hid)
    {
        Assert.True(WinHidKeyMap.TryWinToHid(vk, scan, extended, out ushort got));
        Assert.Equal(hid, got);
    }

    [Fact]
    public void EveryMappedKeyRoundTrips()
    {
        foreach (var (hid, spec) in WinHidKeyMap.HidToWin)
        {
            if (spec.Vk == 0) continue;
            Assert.True(WinHidKeyMap.TryWinToHid(spec.Vk, spec.Scan, spec.Extended, out ushort back), $"HID 0x{hid:X2}");
            // Keys that share a virtual key (keypad digits and arrows, Enter) come back as one of them.
            Assert.True(WinHidKeyMap.HidToWin[back].Vk == spec.Vk, $"HID 0x{hid:X2} -> VK 0x{spec.Vk:X2} -> HID 0x{back:X2}");
        }
    }
}
