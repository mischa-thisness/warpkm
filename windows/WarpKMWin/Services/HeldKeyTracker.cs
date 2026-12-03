namespace WarpKMWin.Services;

/// <summary>
/// Keys that were already down on this PC when host capture began (COR-9). While capturing, the
/// low-level hook swallows their key-up, so Windows would keep them logically down after control
/// returns (a stuck Ctrl turns the next click into Ctrl+click). The tracker remembers which of
/// those releases it swallowed, and the controller injects matching key-ups on return.
/// Not thread-safe: callers hold the controller lock.
/// </summary>
internal sealed class HeldKeyTracker
{
    /// <summary>A key-up that the capture hook swallowed for a key that was down locally at entry.</summary>
    internal readonly record struct OwedKeyUp(ushort Vk, ushort Scan, bool Extended);

    private readonly HashSet<uint> _heldAtEnter = new();
    private readonly Dictionary<uint, OwedKeyUp> _owed = new();

    /// <summary>
    /// Virtual keys worth snapshotting at entry: every keyboard key, but not the mouse buttons
    /// (0x01-0x06) or the generic Shift/Ctrl/Alt codes, which the LL hook never reports (it uses
    /// the left/right codes) and which follow the left/right state anyway.
    /// </summary>
    public static bool IsTrackedVk(int vk) =>
        vk is >= 0x08 and <= 0xFE and not (0x10 or 0x11 or 0x12);

    /// <summary>Windows key or Alt: releasing one alone opens Start or activates a menu bar.</summary>
    public static bool NeedsMenuMask(ushort vk) => vk is 0x5B or 0x5C or 0xA4 or 0xA5;

    /// <summary>Starts a capture session with the keys that are down locally right now.</summary>
    public void Begin(IEnumerable<int> downVks)
    {
        _heldAtEnter.Clear();
        _owed.Clear();
        foreach (int vk in downVks)
            if (IsTrackedVk(vk)) _heldAtEnter.Add((uint)vk);
    }

    /// <summary>
    /// Records a key event that the capture hook is about to swallow. Returns true when it is the
    /// release of a key that was down at entry, which this PC must later see released.
    /// </summary>
    public bool OnCapturedKey(uint vk, ushort scan, bool extended, bool down)
    {
        if (down) return false;
        if (!_heldAtEnter.Remove(vk)) return false;
        _owed[vk] = new OwedKeyUp((ushort)vk, scan, extended);
        return true;
    }

    /// <summary>Returns the owed key-ups (Windows and Alt last) and ends the session.</summary>
    public List<OwedKeyUp> TakeOwed()
    {
        var list = _owed.Values.OrderBy(k => NeedsMenuMask(k.Vk) ? 1 : 0).ThenBy(k => k.Vk).ToList();
        _owed.Clear();
        _heldAtEnter.Clear();
        return list;
    }
}
