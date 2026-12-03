using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace WarpKMWin.Services;

public static class WkmProto
{
    public const ushort Magic = 0x574B; // "WK"
    public const byte Version = 1;
    public const int HeaderSize = 20;
    public const int DefaultPort = 48890;

    public const byte MsgHello = 0x01;
    public const byte MsgHelloAck = 0x02;
    public const byte MsgEnter = 0x03;
    public const byte MsgLeave = 0x04;
    public const byte MsgMouseRel = 0x05;
    public const byte MsgMouseBtn = 0x06;
    public const byte MsgMouseWheel = 0x07;
    public const byte MsgKey = 0x08;
    public const byte MsgReleaseAll = 0x09;
    public const byte MsgPing = 0x0A;
    public const byte MsgPong = 0x0B;
    public const byte MsgClipboardText = 0x0C;
    public const byte MsgRoleSync = 0x0D;
    public const byte MsgEnterAck = 0x0E;

    // Control hand-off (COR-1), shared with peer/protocol.go and Protocol.swift. HELLO / HELLO_ACK
    // byte 27 carries flags: HelloFlagAdvertised says the sender fills in the other bits (older
    // peers send 0), HelloFlagAcceptsControl says it would take an ENTER now. A client that
    // advertises answers each accepted ENTER with ENTER_ACK (payload: the ENTER's seq, u32) and
    // each refused one with a LEAVE carrying LeaveFlagRejected in byte 21.
    public const byte HelloFlagAcceptsControl = 0x01;
    public const byte HelloFlagAdvertised = 0x80;
    public const byte LeaveFlagRejected = 0x01;

    public static byte HelloFlags(bool acceptsControl) =>
        acceptsControl ? (byte)(HelloFlagAdvertised | HelloFlagAcceptsControl) : HelloFlagAdvertised;

    /// <summary>A host may cross to a peer that accepts control or that does not advertise (old peers).</summary>
    public static bool PeerAcceptsControl(byte flags) =>
        (flags & HelloFlagAdvertised) == 0 || (flags & HelloFlagAcceptsControl) != 0;

    /// <summary>Peers that advertise answer ENTER with ENTER_ACK or a rejecting LEAVE.</summary>
    public static bool PeerAcksEnter(byte flags) => (flags & HelloFlagAdvertised) != 0;

    public const byte OsMac = 1;
    public const byte OsWindows = 2;
    public const byte OsLinux = 3;
    public const byte OsAndroid = 4;

    public const byte BtnLeft = 0;
    public const byte BtnRight = 1;
    public const byte BtnMiddle = 2;
    public const byte BtnX1 = 3;
    public const byte BtnX2 = 4;

    private static readonly long TickFreq = Stopwatch.Frequency;
    private static readonly bool Is10Mhz = TickFreq == 10_000_000L;

    public static ulong MonotonicNowNs()
    {
        long ts = Stopwatch.GetTimestamp();
        return Is10Mhz ? unchecked((ulong)ts * 100UL) : (ulong)((double)ts * 1_000_000_000.0 / TickFreq);
    }

    /// <summary>
    /// Time elapsed since a MonotonicNowNs() stamp; TimeSpan.MaxValue for 0 (never). Liveness and
    /// safety timeouts use this instead of DateTime.UtcNow so a wall-clock step cannot trip or
    /// stretch them (COR-41).
    /// </summary>
    public static TimeSpan ElapsedSinceMonotonic(ulong stampNs) => ElapsedSinceMonotonic(stampNs, MonotonicNowNs());

    internal static TimeSpan ElapsedSinceMonotonic(ulong stampNs, ulong nowNs)
    {
        if (stampNs == 0) return TimeSpan.MaxValue;
        if (nowNs <= stampNs) return TimeSpan.Zero;
        return TimeSpan.FromTicks((long)Math.Min((nowNs - stampNs) / 100UL, (ulong)long.MaxValue));
    }

    public static void EncodeHeader(Span<byte> buf, byte msgType, uint seq, ulong tsNs, uint sessionId)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf[0..2], Magic);
        buf[2] = Version;
        buf[3] = msgType;
        BinaryPrimitives.WriteUInt32LittleEndian(buf[4..8], seq);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..16], tsNs);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[16..20], sessionId);
    }

    public static bool TryDecodeHeader(ReadOnlySpan<byte> buf, out byte msgType, out uint seq, out ulong tsNs, out uint sessionId)
    {
        if (buf.Length < HeaderSize ||
            BinaryPrimitives.ReadUInt16LittleEndian(buf[0..2]) != Magic ||
            buf[2] != Version)
        {
            msgType = 0; seq = 0; tsNs = 0; sessionId = 0;
            return false;
        }
        msgType = buf[3];
        seq = BinaryPrimitives.ReadUInt32LittleEndian(buf[4..8]);
        tsNs = BinaryPrimitives.ReadUInt64LittleEndian(buf[8..16]);
        sessionId = BinaryPrimitives.ReadUInt32LittleEndian(buf[16..20]);
        return true;
    }

    public static ushort ClampNorm(int val, int span)
    {
        if (span <= 1) return 32768;
        int c = Math.Clamp(val, 0, span - 1);
        return (ushort)((long)c * 65535L / (span - 1));
    }

    public static CrossingEdge Opposite(this CrossingEdge edge) => edge switch
    {
        CrossingEdge.Left => CrossingEdge.Right,
        CrossingEdge.Right => CrossingEdge.Left,
        CrossingEdge.Top => CrossingEdge.Bottom,
        CrossingEdge.Bottom => CrossingEdge.Top,
        _ => CrossingEdge.Left
    };

    public static CrossingEdge? ToCrossingEdge(this OptionalCrossingEdge edge) => edge switch
    {
        OptionalCrossingEdge.Left => CrossingEdge.Left,
        OptionalCrossingEdge.Right => CrossingEdge.Right,
        OptionalCrossingEdge.Top => CrossingEdge.Top,
        OptionalCrossingEdge.Bottom => CrossingEdge.Bottom,
        _ => null
    };

    public static string Label(this OptionalCrossingEdge edge) => edge switch
    {
        OptionalCrossingEdge.Off => "Off",
        OptionalCrossingEdge.Left => "Left",
        OptionalCrossingEdge.Right => "Right",
        OptionalCrossingEdge.Top => "Top",
        OptionalCrossingEdge.Bottom => "Bottom",
        _ => "Off"
    };

    public static OptionalCrossingEdge? ParseOptionalEdge(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "off" or "none" or "disabled" => OptionalCrossingEdge.Off,
        "left" => OptionalCrossingEdge.Left,
        "right" => OptionalCrossingEdge.Right,
        "top" => OptionalCrossingEdge.Top,
        "bottom" => OptionalCrossingEdge.Bottom,
        _ => null
    };

    public static CrossingEdge? ParseEdge(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "left" => CrossingEdge.Left,
        "right" => CrossingEdge.Right,
        "top" => CrossingEdge.Top,
        "bottom" => CrossingEdge.Bottom,
        _ => null
    };

    public static string Label(this RemoteTarget target) => target switch
    {
        RemoteTarget.Mac => "Mac",
        RemoteTarget.Pixel => "Pixel",
        _ => "Peer"
    };

    public static string ActiveBadge(this RemoteTarget target) => target switch
    {
        RemoteTarget.Mac => "ON MAC",
        RemoteTarget.Pixel => "ON PIXEL",
        _ => "REMOTE"
    };

    public static string ShortBadge(this TransportTag tag) => tag switch
    {
        TransportTag.Usb4 => "USB4",
        TransportTag.Lan => "LAN",
        TransportTag.Tailscale => "TS",
        _ => "NET"
    };

    public static string DisplayLabel(this TransportTag tag) => tag switch
    {
        TransportTag.Usb4 => "USB4 / TB4",
        TransportTag.Lan => "Local LAN",
        TransportTag.Tailscale => "Tailscale",
        _ => "Network"
    };

    public static byte ToWireByte(this WarpRole role) => role switch
    {
        WarpRole.Client => 0,
        WarpRole.Host => 1,
        _ => 2
    };

    public static WarpRole RoleFromWire(byte b) => b switch
    {
        0 => WarpRole.Client,
        1 => WarpRole.Host,
        _ => WarpRole.Dual
    };

    /// <summary>Edge byte from the wire; false for anything but Left/Right/Top/Bottom (0-3).</summary>
    public static bool TryEdgeFromWire(byte b, out CrossingEdge edge)
    {
        edge = (CrossingEdge)b;
        return b <= (byte)CrossingEdge.Bottom;
    }

    public static WarpRole ComplementaryPeerRole(this WarpRole localRole) => localRole switch
    {
        WarpRole.Dual => WarpRole.Dual,
        WarpRole.Host => WarpRole.Client,
        WarpRole.Client => WarpRole.Host,
        _ => WarpRole.Dual
    };
}

public enum TransportTag : byte
{
    Usb4 = 1,
    Lan = 2,
    Tailscale = 3
}

public enum TransportPreference
{
    Auto,
    Usb4,
    Lan,
    Tailscale
}

public enum WarpRole
{
    Dual,   // Both PC and Mac can cross over seamlessly
    Host,   // PC Host -> Mac Client
    Client  // Mac Host -> PC Client
}

public enum CrossingEdge : byte
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3
}

public enum OptionalCrossingEdge
{
    Off = -1,
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3
}

public enum RemoteTarget
{
    Mac = 0,
    Pixel = 1
}

/// <summary>
/// Physical edge-crossing portal along a host display's outer edge (1:1 parity with macOS EdgePortal).
/// Defines the exact sub-segment [Start, End] (0.0..1.0) where the cursor crosses to/from a remote
/// display and maps entry/return coordinates 1:1 across the shared physical bezel seam.
/// </summary>
public sealed class EdgePortal : IEquatable<EdgePortal>
{
    /// <summary>Alignment along the edge: 0.0 = Top/Left end, 0.5 = Centered, 1.0 = Bottom/Right end.</summary>
    public double Position { get; set; } = 0.5;

    /// <summary>Fraction of the host outer display edge covered by this peer's physical display (0.06..1.0).</summary>
    public double Span { get; set; } = 0.54;

    /// <summary>Physical diagonal in inches used for proportional sizing (0 = custom manual span).</summary>
    public double PhysicalInches { get; set; } = 16.0;

    public EdgePortal() { }

    public EdgePortal(double position, double span, double physicalInches)
    {
        Position = position;
        Span = span;
        PhysicalInches = physicalInches;
    }

    public static EdgePortal DefaultMac => new(0.5, 0.54, 16.0);
    public static EdgePortal DefaultPixel => new(0.5, 0.11, 6.8);

    [JsonIgnore] public double ClampedSpan => Math.Clamp(Span, 0.06, 1.0);
    [JsonIgnore] public double ClampedPosition => Math.Clamp(Position, 0.0, 1.0);
    [JsonIgnore] public double Start => ClampedPosition * (1.0 - ClampedSpan);
    [JsonIgnore] public double End => Start + ClampedSpan;

    public bool Contains(double hostFrac) => hostFrac >= Start && hostFrac <= End;

    public bool Overlaps(EdgePortal other) => Math.Max(Start, other.Start) < Math.Min(End, other.End) - 0.005;

    public ushort HostToRemoteNormU16(double hostFrac)
    {
        double local = Math.Clamp((hostFrac - Start) / Math.Max(0.001, ClampedSpan), 0.0, 1.0);
        return (ushort)Math.Round(local * 65535.0);
    }

    public double RemoteToHostFrac(ushort normPos)
    {
        double remoteFrac = normPos / 65535.0;
        return Start + remoteFrac * ClampedSpan;
    }

    public EdgePortal Clone() => new(Position, Span, PhysicalInches);

    public bool Equals(EdgePortal? other)
    {
        if (other is null) return false;
        return Math.Abs(Position - other.Position) < 0.0001
            && Math.Abs(Span - other.Span) < 0.0001
            && Math.Abs(PhysicalInches - other.PhysicalInches) < 0.0001;
    }

    public override bool Equals(object? obj) => obj is EdgePortal other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Math.Round(Position, 4), Math.Round(Span, 4), Math.Round(PhysicalInches, 2));

    /// <summary>Computes exact physical edge span ratio from remote diagonal + aspect vs host physical mm.</summary>
    public static double ComputePhysicalSpan(
        double diagonalInches,
        int remoteW,
        int remoteH,
        CrossingEdge hostEdge,
        double hostPhysicalWmm,
        double hostPhysicalHmm)
    {
        if (diagonalInches <= 1.0 || remoteW <= 0 || remoteH <= 0) return 1.0;
        double rw = remoteW;
        double rh = remoteH;
        double diagPx = Math.Sqrt(rw * rw + rh * rh);
        if (diagPx <= 0) return 1.0;

        double diagMm = diagonalInches * 25.4;
        double remotePhysW = diagMm * (rw / diagPx);
        double remotePhysH = diagMm * (rh / diagPx);
        double hostW = hostPhysicalWmm > 50 ? hostPhysicalWmm : 700.0;
        double hostH = hostPhysicalHmm > 50 ? hostPhysicalHmm : 400.0;

        double ratio = hostEdge is CrossingEdge.Left or CrossingEdge.Right
            ? remotePhysH / hostH
            : remotePhysW / hostW;
        return Math.Clamp(ratio, 0.06, 1.0);
    }
}

public readonly record struct HostDisplayMetrics(
    int X,
    int Y,
    int W,
    int H,
    double PhysicalWmm,
    double PhysicalHmm,
    bool IsMain,
    string DeviceName)
{
    public int MinX => X;
    public int MaxX => X + W;
    public int MinY => Y;
    public int MaxY => Y + H;
    public double MidX => X + W / 2.0;
    public double MidY => Y + H / 2.0;
    public double DiagonalInches => Math.Sqrt(PhysicalWmm * PhysicalWmm + PhysicalHmm * PhysicalHmm) / 25.4;

    public bool Contains(int px, int py) => px >= X && px < X + W && py >= Y && py < Y + H;

    public static HostDisplayMetrics Fallback => new(0, 0, 3840, 2160, 700, 400, true, @"\\.\DISPLAY1");
}

/// <summary>
/// Queries Win32 per-monitor virtual bounds + WMI EDID physical millimeter dimensions so physical
/// edge-portal sizing matches macOS CGDisplayScreenSize millimeter accuracy on Windows 11.
/// </summary>
public static class MonitorMetricsHelper
{
    public static (HostDisplayMetrics Union, List<HostDisplayMetrics> Displays) QueryDisplays()
    {
        var edidMap = ReadEdidPhysicalMmByPnpId();
        var list = new List<HostDisplayMetrics>();

        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    int x = mi.rcMonitor.Left;
                    int y = mi.rcMonitor.Top;
                    int w = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left);
                    int h = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                    bool isPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;
                    string devName = mi.szDevice ?? "";

                    var (pw, ph) = ResolvePhysicalMm(devName, w, h, edidMap);
                    list.Add(new HostDisplayMetrics(x, y, w, h, pw, ph, isPrimary, devName));
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        if (list.Count == 0)
        {
            int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (w <= 0) w = 1920;
            if (h <= 0) h = 1080;
            list.Add(new HostDisplayMetrics(x, y, w, h, 700, 400, true, @"\\.\DISPLAY1"));
        }

        int minX = list.Min(d => d.MinX);
        int minY = list.Min(d => d.MinY);
        int maxX = list.Max(d => d.MaxX);
        int maxY = list.Max(d => d.MaxY);
        var primary = list.FirstOrDefault(d => d.IsMain);
        if (primary.W <= 0) primary = list[0];

        var union = new HostDisplayMetrics(
            minX, minY,
            Math.Max(1, maxX - minX),
            Math.Max(1, maxY - minY),
            primary.PhysicalWmm,
            primary.PhysicalHmm,
            true,
            "VirtualDesktop");

        return (union, list);
    }

    /// <summary>Work area (the monitor minus taskbar and app bars) of the monitor nearest a point.</summary>
    public static (int Left, int Top, int Right, int Bottom)? WorkAreaNear(int x, int y)
    {
        try
        {
            IntPtr mon = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
            if (mon != IntPtr.Zero && GetMonitorInfoW(mon, ref mi)
                && mi.rcWork.Right > mi.rcWork.Left && mi.rcWork.Bottom > mi.rcWork.Top)
            {
                return (mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Where host capture parks the local cursor (COR-40): <paramref name="inset"/> pixels inside the
    /// bottom-right corner of a work area. Inside the work area it is off any visible taskbar, and
    /// the inset keeps it off the edge strip that reveals an auto-hidden taskbar and off the
    /// Show-desktop corner, while the arrow, which extends down-right from its hotspot, stays
    /// mostly off-screen.
    /// </summary>
    public static (int X, int Y) CursorParkPoint(int left, int top, int right, int bottom, int inset)
    {
        int x = Math.Max(left, Math.Min(right - 1, right - 1 - inset));
        int y = Math.Max(top, Math.Min(bottom - 1, bottom - 1 - inset));
        return (x, y);
    }

    private static (double Wmm, double Hmm) ResolvePhysicalMm(
        string displayDeviceName,
        int pxW,
        int pxH,
        Dictionary<string, (double Wmm, double Hmm)> edidMap)
    {
        try
        {
            if (!string.IsNullOrEmpty(displayDeviceName))
            {
                var dd = new DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>() };
                if (EnumDisplayDevicesW(displayDeviceName, 0, ref dd, 0))
                {
                    // dd.DeviceID format: MONITOR\<PNPID>\{GUID}\0001
                    string devId = dd.DeviceID ?? "";
                    var parts = devId.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && edidMap.TryGetValue(parts[1].ToUpperInvariant(), out var mm))
                    {
                        if (mm.Wmm > 50 && mm.Hmm > 50) return mm;
                    }
                }
            }
        }
        catch { }

        // Fallback estimate based on resolution/aspect
        if (pxW >= 3840) return (700.0, 400.0); // 32" 16:9 class
        if (pxW == 2560 && pxH == 1600) return (345.0, 215.0); // 16" 16:10 class
        double estW = 600.0;
        double estH = estW * ((double)pxH / Math.Max(1, pxW));
        return (estW, Math.Max(180.0, estH));
    }

    private static Dictionary<string, (double Wmm, double Hmm)> ReadEdidPhysicalMmByPnpId()
    {
        var map = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var displayRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY");
            if (displayRoot == null) return map;

            foreach (var pnpId in displayRoot.GetSubKeyNames())
            {
                using var pnpKey = displayRoot.OpenSubKey(pnpId);
                if (pnpKey == null) continue;

                foreach (var instName in pnpKey.GetSubKeyNames())
                {
                    using var dpKey = pnpKey.OpenSubKey($@"{instName}\Device Parameters");
                    if (dpKey?.GetValue("EDID") is not byte[] edid || edid.Length < 72) continue;

                    // Prefer exact millimeter dimensions from Detailed Timing Descriptor #1 (bytes 66..68)
                    double wMm = ((edid[68] & 0xF0) << 4) | edid[66];
                    double hMm = ((edid[68] & 0x0F) << 8) | edid[67];

                    // Fallback to basic display parameters (bytes 21..22, in cm)
                    double basicW = edid[21] * 10.0;
                    double basicH = edid[22] * 10.0;
                    if (wMm < 80 || hMm < 60 || wMm > 2500 || hMm > 1500)
                    {
                        wMm = basicW;
                        hMm = basicH;
                    }
                    else if (basicW >= 80 && basicH >= 60 && (Math.Abs(wMm - basicW) > 60 || Math.Abs(hMm - basicH) > 60))
                    {
                        wMm = basicW;
                        hMm = basicH;
                    }

                    if (wMm >= 80 && hMm >= 60)
                    {
                        map[pnpId.ToUpperInvariant()] = (wMm, hMm);
                        break;
                    }
                }
            }
        }
        catch { }
        return map;
    }

    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public uint cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}

public enum LatencyBand
{
    Fast,    // < 12 ms
    Medium,  // 12..25 ms
    Slow,    // > 25 ms
    Offline
}

public static class LatencyClassifier
{
    public static LatencyBand Classify(double? rttMs, bool alive)
    {
        if (!alive) return LatencyBand.Offline;
        if (!rttMs.HasValue) return LatencyBand.Fast;
        if (rttMs.Value < 12.0) return LatencyBand.Fast;
        if (rttMs.Value <= 25.0) return LatencyBand.Medium;
        return LatencyBand.Slow;
    }

    public static string Label(LatencyBand band) => band switch
    {
        LatencyBand.Fast => "Normal",
        LatencyBand.Medium => "Medium",
        LatencyBand.Slow => "Slow",
        _ => "Offline"
    };
}

public sealed class PeerPathInfo
{
    private SocketAddress? _socketAddress;

    public TransportTag Tag { get; init; }
    public string Ip { get; init; } = "";
    public int Port { get; init; } = WkmProto.DefaultPort;
    public IPEndPoint EndPoint { get; init; } = new(IPAddress.Loopback, WkmProto.DefaultPort);
    public SocketAddress SocketAddress => _socketAddress ??= EndPoint.Serialize();
    /// <summary>Monotonic receive time (WkmProto.MonotonicNowNs), 0 = never seen (COR-41).</summary>
    public ulong LastSeenNs { get; set; }
    public double? LastRttMs { get; set; }
    public int ScreenW { get; set; }
    public int ScreenH { get; set; }
    public byte OsCode { get; set; }
    public byte RoleByte { get; set; }
    public uint SessionId { get; set; }
    /// <summary>HELLO / HELLO_ACK flags byte (WkmProto.HelloFlag*): whether the peer takes control now.</summary>
    public byte Flags { get; set; }

    public bool IsAlive => WkmProto.ElapsedSinceMonotonic(LastSeenNs) < AliveWindow;

    private static readonly TimeSpan AliveWindow = TimeSpan.FromSeconds(4);

    public string OsName => OsCode switch
    {
        WkmProto.OsMac => "macOS",
        WkmProto.OsWindows => "Windows 11",
        WkmProto.OsLinux => "Linux",
        WkmProto.OsAndroid => "Android (Pixel)",
        _ => "Peer"
    };

    public PeerPathInfo Clone() => new()
    {
        _socketAddress = _socketAddress,
        Tag = Tag,
        Ip = Ip,
        Port = Port,
        EndPoint = EndPoint,
        LastSeenNs = LastSeenNs,
        LastRttMs = LastRttMs,
        ScreenW = ScreenW,
        ScreenH = ScreenH,
        OsCode = OsCode,
        RoleByte = RoleByte,
        SessionId = SessionId,
        Flags = Flags
    };
}

public sealed class BenchmarkResult
{
    public string TargetLabel { get; init; } = "Mac";
    public string TransportLabel { get; init; } = "";
    public string PeerIp { get; init; } = "";
    public int RateHz { get; init; }
    public int Sent { get; init; }
    public int Received { get; init; }
    public double LossPct => Sent > 0 ? (double)(Sent - Received) / Sent * 100.0 : 0.0;
    public double MinMs { get; init; }
    public double P50Ms { get; init; }
    public double P95Ms { get; init; }
    public double P99Ms { get; init; }
    public double MaxMs { get; init; }
    public double JitterMs { get; init; }
    public double StdDevMs { get; init; }
    public double PeerProcUs { get; init; }
    public double OneWayP50Ms => P50Ms / 2.0;
    public double FramesAt240Hz => OneWayP50Ms / (1000.0 / 240.0);
    public IReadOnlyList<double> SamplesMs { get; init; } = Array.Empty<double>();
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

public readonly record struct WinKeySpec(ushort Scan, bool Extended, ushort Vk);

/// <summary>
/// Complete bidirectional USB HID Usage Page 0x07 <-> Win32 AT Set-1 ScanCode + VirtualKey table.
/// </summary>
public static class WinHidKeyMap
{
    public static readonly Dictionary<ushort, WinKeySpec> HidToWin = new()
    {
        // Letters A-Z (0x04..0x1D)
        [0x04] = new(0x1E, false, 0x41), [0x05] = new(0x30, false, 0x42), [0x06] = new(0x2E, false, 0x43),
        [0x07] = new(0x20, false, 0x44), [0x08] = new(0x12, false, 0x45), [0x09] = new(0x21, false, 0x46),
        [0x0A] = new(0x22, false, 0x47), [0x0B] = new(0x23, false, 0x48), [0x0C] = new(0x17, false, 0x49),
        [0x0D] = new(0x24, false, 0x4A), [0x0E] = new(0x25, false, 0x4B), [0x0F] = new(0x26, false, 0x4C),
        [0x10] = new(0x32, false, 0x4D), [0x11] = new(0x31, false, 0x4E), [0x12] = new(0x18, false, 0x4F),
        [0x13] = new(0x19, false, 0x50), [0x14] = new(0x10, false, 0x51), [0x15] = new(0x13, false, 0x52),
        [0x16] = new(0x1F, false, 0x53), [0x17] = new(0x14, false, 0x54), [0x18] = new(0x16, false, 0x55),
        [0x19] = new(0x2F, false, 0x56), [0x1A] = new(0x11, false, 0x57), [0x1B] = new(0x2D, false, 0x58),
        [0x1C] = new(0x15, false, 0x59), [0x1D] = new(0x2C, false, 0x5A),
        // Digits 1-0 (0x1E..0x27)
        [0x1E] = new(0x02, false, 0x31), [0x1F] = new(0x03, false, 0x32), [0x20] = new(0x04, false, 0x33),
        [0x21] = new(0x05, false, 0x34), [0x22] = new(0x06, false, 0x35), [0x23] = new(0x07, false, 0x36),
        [0x24] = new(0x08, false, 0x37), [0x25] = new(0x09, false, 0x38), [0x26] = new(0x0A, false, 0x39),
        [0x27] = new(0x0B, false, 0x30),
        // Control & punctuation
        [0x28] = new(0x1C, false, 0x0D), // Return
        [0x29] = new(0x01, false, 0x1B), // Escape
        [0x2A] = new(0x0E, false, 0x08), // Backspace
        [0x2B] = new(0x0F, false, 0x09), // Tab
        [0x2C] = new(0x39, false, 0x20), // Space
        [0x2D] = new(0x0C, false, 0xBD), // -
        [0x2E] = new(0x0D, false, 0xBB), // =
        [0x2F] = new(0x1A, false, 0xDB), // [
        [0x30] = new(0x1B, false, 0xDD), // ]
        [0x31] = new(0x2B, false, 0xDC), // \
        [0x33] = new(0x27, false, 0xBA), // ;
        [0x34] = new(0x28, false, 0xDE), // '
        [0x35] = new(0x29, false, 0xC0), // `
        [0x36] = new(0x33, false, 0xBC), // ,
        [0x37] = new(0x34, false, 0xBE), // .
        [0x38] = new(0x35, false, 0xBF), // /
        [0x39] = new(0x3A, false, 0x14), // CapsLock
        // F1-F12
        [0x3A] = new(0x3B, false, 0x70), [0x3B] = new(0x3C, false, 0x71), [0x3C] = new(0x3D, false, 0x72),
        [0x3D] = new(0x3E, false, 0x73), [0x3E] = new(0x3F, false, 0x74), [0x3F] = new(0x40, false, 0x75),
        [0x40] = new(0x41, false, 0x76), [0x41] = new(0x42, false, 0x77), [0x42] = new(0x43, false, 0x78),
        [0x43] = new(0x44, false, 0x79), [0x44] = new(0x57, false, 0x7A), [0x45] = new(0x58, false, 0x7B),
        // Nav keys (extended)
        [0x46] = new(0x37, true, 0x2C),  // PrintScreen
        [0x49] = new(0x52, true, 0x2D),  // Insert
        [0x4A] = new(0x47, true, 0x24),  // Home
        [0x4B] = new(0x49, true, 0x21),  // PageUp
        [0x4C] = new(0x53, true, 0x2E),  // Delete
        [0x4D] = new(0x4F, true, 0x23),  // End
        [0x4E] = new(0x51, true, 0x22),  // PageDown
        [0x4F] = new(0x4D, true, 0x27),  // RightArrow
        [0x50] = new(0x4B, true, 0x25),  // LeftArrow
        [0x51] = new(0x50, true, 0x28),  // DownArrow
        [0x52] = new(0x48, true, 0x26),  // UpArrow
        // Numpad
        [0x53] = new(0x45, true, 0x90),  // NumLock
        [0x54] = new(0x35, true, 0x6F),  // KP /
        [0x55] = new(0x37, false, 0x6A), // KP *
        [0x56] = new(0x4A, false, 0x6D), // KP -
        [0x57] = new(0x4E, false, 0x6B), // KP +
        [0x58] = new(0x1C, true, 0x0D),  // KP Enter
        [0x59] = new(0x4F, false, 0x61), [0x5A] = new(0x50, false, 0x62), [0x5B] = new(0x51, false, 0x63),
        [0x5C] = new(0x4B, false, 0x64), [0x5D] = new(0x4C, false, 0x65), [0x5E] = new(0x4D, false, 0x66),
        [0x5F] = new(0x47, false, 0x67), [0x60] = new(0x48, false, 0x68), [0x61] = new(0x49, false, 0x69),
        [0x62] = new(0x52, false, 0x60), [0x63] = new(0x53, false, 0x6E),
        // ISO Non-US Backslash & Context Menu / Apps
        [0x64] = new(0x56, false, 0xE2), // VK_OEM_102
        [0x65] = new(0x5D, true, 0x5D),  // VK_APPS
        // F13-F20
        [0x68] = new(0x64, false, 0x7C), [0x69] = new(0x65, false, 0x7D),
        [0x6A] = new(0x66, false, 0x7E), [0x6B] = new(0x67, false, 0x7F),
        [0x6C] = new(0x68, false, 0x80), [0x6D] = new(0x69, false, 0x81),
        [0x6E] = new(0x6A, false, 0x82), [0x6F] = new(0x6B, false, 0x83),
        // Media / Audio keys (VK-injected on Windows)
        [0x7F] = new(0x00, false, 0xAD), // VK_VOLUME_MUTE
        [0x80] = new(0x00, false, 0xAF), // VK_VOLUME_UP
        [0x81] = new(0x00, false, 0xAE), // VK_VOLUME_DOWN
        [0xE8] = new(0x00, false, 0xB3), // VK_MEDIA_PLAY_PAUSE
        [0xE9] = new(0x00, false, 0xB0), // VK_MEDIA_NEXT_TRACK
        [0xEA] = new(0x00, false, 0xB1), // VK_MEDIA_PREV_TRACK
        // Modifiers (0xE0..0xE7)
        [0xE0] = new(0x1D, false, 0xA2), // Left Ctrl
        [0xE1] = new(0x2A, false, 0xA0), // Left Shift
        [0xE2] = new(0x38, false, 0xA4), // Left Alt
        [0xE3] = new(0x5B, true, 0x5B),  // Left Win
        [0xE4] = new(0x1D, true, 0xA3),  // Right Ctrl
        [0xE5] = new(0x36, false, 0xA1), // Right Shift
        [0xE6] = new(0x38, true, 0xA5),  // Right Alt
        [0xE7] = new(0x5C, true, 0x5C),  // Right Win
    };

    private static readonly Dictionary<uint, ushort> VkToHid = BuildVkToHid();

    private static Dictionary<uint, ushort> BuildVkToHid()
    {
        var map = new Dictionary<uint, ushort>();
        foreach (var (hid, spec) in HidToWin)
        {
            if (spec.Vk != 0 && !map.ContainsKey(spec.Vk))
            {
                map[spec.Vk] = hid;
            }
        }
        map[0x10] = 0xE1; // VK_SHIFT -> LShift
        map[0x11] = 0xE0; // VK_CONTROL -> LCtrl
        map[0x12] = 0xE2; // VK_MENU -> LAlt
        map[0x14] = 0x39; // VK_CAPITAL -> CapsLock
        map[0x5D] = 0x65; // VK_APPS -> Context Menu
        map[0xA0] = 0xE1; // VK_LSHIFT
        map[0xA1] = 0xE5; // VK_RSHIFT
        map[0xA2] = 0xE0; // VK_LCONTROL
        map[0xA3] = 0xE4; // VK_RCONTROL
        map[0xA4] = 0xE2; // VK_LMENU
        map[0xA5] = 0xE6; // VK_RMENU
        map[0x5B] = 0xE3; // VK_LWIN
        map[0x5C] = 0xE7; // VK_RWIN
        return map;
    }

    public static bool TryWinToHid(uint vkCode, uint scanCode, bool isExtended, out ushort hid)
    {
        if (vkCode == 0x0D)
        {
            hid = isExtended ? (ushort)0x58 : (ushort)0x28;
            return true;
        }
        if (vkCode == 0x10)
        {
            hid = scanCode == 0x36 ? (ushort)0xE5 : (ushort)0xE1;
            return true;
        }
        if (vkCode == 0x11)
        {
            hid = isExtended ? (ushort)0xE4 : (ushort)0xE0;
            return true;
        }
        if (vkCode == 0x12)
        {
            hid = isExtended ? (ushort)0xE6 : (ushort)0xE2;
            return true;
        }
        return VkToHid.TryGetValue(vkCode, out hid);
    }

    public static string HidName(ushort hid)
    {
        if (hid >= 0x04 && hid <= 0x1D) return ((char)('A' + (hid - 0x04))).ToString();
        if (hid >= 0x1E && hid <= 0x26) return ((char)('1' + (hid - 0x1E))).ToString();
        if (hid >= 0x3A && hid <= 0x45) return $"F{hid - 0x39}";
        if (hid >= 0x68 && hid <= 0x6F) return $"F{hid - 0x68 + 13}";
        return hid switch
        {
            0x27 => "0",
            0x28 => "Enter",
            0x29 => "Escape",
            0x2A => "Backspace",
            0x2B => "Tab",
            0x2C => "Space",
            0x2D => "-",
            0x2E => "=",
            0x2F => "[",
            0x30 => "]",
            0x31 => "\\",
            0x33 => ";",
            0x34 => "'",
            0x35 => "`",
            0x36 => ",",
            0x37 => ".",
            0x38 => "/",
            0x39 => "Caps Lock",
            0x46 => "PrintScreen",
            0x49 => "Insert",
            0x4A => "Home",
            0x4B => "PageUp",
            0x4C => "Delete",
            0x4D => "End",
            0x4E => "PageDown",
            0x4F => "Right",
            0x50 => "Left",
            0x51 => "Down",
            0x52 => "Up",
            0x58 => "KP Enter",
            0x65 => "Menu/Apps",
            0x7F => "Mute",
            0x80 => "Vol Up",
            0x81 => "Vol Down",
            0xE0 => "Left Ctrl",
            0xE1 => "Left Shift",
            0xE2 => "Left Alt",
            0xE3 => "Left Win/Cmd",
            0xE4 => "Right Ctrl",
            0xE5 => "Right Shift",
            0xE6 => "Right Alt",
            0xE7 => "Right Win/Cmd",
            0xE8 => "Play/Pause",
            0xE9 => "Media Next",
            0xEA => "Media Prev",
            _ => $"HID 0x{hid:X2}"
        };
    }
}
