using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WarpKMWin.Services;

public sealed class UdpEngine : IDisposable
{
    private static readonly TransportTag[] AutoPriorityOrder = { TransportTag.Usb4, TransportTag.Lan, TransportTag.Tailscale };
    private static readonly TransportTag[] PixelPriorityOrder = { TransportTag.Lan, TransportTag.Tailscale };

    private readonly object _stateLock = new();

    // Primary peer endpoints (populated from config)
    private readonly Dictionary<TransportTag, PeerPathInfo> _paths = new();
    private readonly Dictionary<TransportTag, string> _configuredIps = new()
    {
        [TransportTag.Usb4] = "10.99.99.1",
        [TransportTag.Lan] = "",
        [TransportTag.Tailscale] = ""
    };
    private TransportTag? _activeTag;
    private uint _lastMacSessionId;
    private long _lastMacRxTicks;

    // Secondary peer (Android UHID)
    private bool _pixelEnabled = true;
    private readonly Dictionary<TransportTag, PeerPathInfo> _pixelPaths = new();
    private readonly Dictionary<TransportTag, string> _pixelConfiguredIps = new()
    {
        [TransportTag.Lan] = "",
        [TransportTag.Tailscale] = ""
    };
    private TransportTag? _pixelActiveTag;
    private uint _lastPixelSessionId;
    private long _lastPixelRxTicks;
    private int _probeInFlight;
    private long _txPackets;
    private long _rxPackets;
    private int _boundPort = WkmProto.DefaultPort;

    public bool IsListening => _sockVolatile != null;
    public int BoundPort => _boundPort;
    public long TxPackets => Interlocked.Read(ref _txPackets);
    public long RxPackets => Interlocked.Read(ref _rxPackets);

    private RemoteTarget _activeControlTarget = RemoteTarget.Mac;

    // Lock-free zero-allocation hot-path caches (updated under _stateLock)
    private volatile Socket? _sockVolatile;
    private volatile SocketAddress? _activeMacSockAddr;
    private volatile SocketAddress? _activePixelSockAddr;
    private volatile SocketAddress? _fallbackMacSockAddr;
    private volatile SocketAddress? _fallbackPixelSockAddr;
    private volatile int _activeControlTargetVolatile = (int)RemoteTarget.Mac;
    private volatile bool _activeControlTargetWiredVolatile;
    private volatile uint _pixelLanIpv4Key;
    private volatile uint _pixelTsIpv4Key;

    private Socket? _sock;
    private CancellationTokenSource? _cts;
    private Thread? _recvThread;
    private System.Threading.Timer? _probeTimer;

    private int _seqCounter;
    public uint SessionId { get; } = GenerateSessionId();

    private TransportPreference _preference = TransportPreference.Auto;
    private WarpRole _localRole = WarpRole.Dual;

    // Unconditional dedup keys for 3x redundant Wi-Fi ENTER/LEAVE packets
    private uint _lastEnterSessionId;
    private uint _lastEnterSeq;
    private uint _lastLeaveMacSessionId;
    private uint _lastLeaveMacSeq;
    private uint _lastLeavePixelSessionId;
    private uint _lastLeavePixelSeq;
    private uint _lastClientMouseSeq;
    private uint _lastClientSeqSessionId;
    private bool _hasClientMouseSeq;

    // Adaptive idle probing & UI notification throttling
    private bool _uiVisible;
    private bool _remoteActive;
    private int _probeIntervalMs = 1500;
    private int _idleTickCount;
    private bool _usb4UpCached;
    private Usb4AdapterStatus _lastUsb4Status = new(false, null, "USB4 P2P");
    private DateTime _lastUsb4CheckUtc = DateTime.MinValue;
    private int _netReprobeGen;
    private string _lastNotifiedPathKey = "";
    private string _lastNotifiedPixelKey = "";
    private bool _netChangeHooked;

    // Live RTT probes (benchId = 1 for Mac, benchId = 2 for Pixel)
    private const uint ProbeBenchId = 1;
    private const uint PixelProbeBenchId = 2;
    private readonly ConcurrentDictionary<uint, (RemoteTarget Target, TransportTag Tag, ulong SendNs)> _pendingProbes = new();

    // Dedicated benchmark tracking
    private uint _activeBenchId;
    private readonly Dictionary<uint, ulong> _benchSentTimes = new();
    private readonly List<(double RttMs, uint PeerProcUs)> _benchSamples = new();
    private readonly object _benchLock = new();

    // Events
    public event Action<Dictionary<TransportTag, PeerPathInfo>, TransportTag?>? PathsUpdated;
    public event Action<Dictionary<TransportTag, PeerPathInfo>, TransportTag?>? PixelPathsUpdated;
    public event Action<RemoteTarget, CrossingEdge, ushort>? LeaveReceived;
    public event Action<RemoteTarget, string>? ClipboardReceived;
    public event Action<CrossingEdge, ushort>? ClientEnterReceived;
    public event Action<short, short>? ClientMouseRelReceived;
    public event Action<byte, bool>? ClientMouseBtnReceived;
    public event Action<short, short, byte>? ClientMouseWheelReceived;
    public event Action<ushort, bool>? ClientKeyReceived;
    public event Action? ClientReleaseAllReceived;
    public event Action<WarpRole, CrossingEdge>? RoleSyncReceived;
    public event Action<RemoteTarget>? PeerRestarted;
    public event Action<Usb4AdapterStatus>? Usb4StatusChanged;

    public Func<(int W, int H)>? ScreenDimensionsProvider { get; set; }

    private static uint GenerateSessionId()
    {
        Span<byte> b = stackalloc byte[4];
        RandomNumberGenerator.Fill(b);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(b);
        return v == 0 ? 1u : v;
    }

    public void Start(int port = WkmProto.DefaultPort)
    {
        lock (_stateLock)
        {
            if (_sock != null) return;

            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            sock.ReceiveBufferSize = 1 << 20;
            sock.SendBufferSize = 1 << 20;
            try
            {
                // DSCP EF (0xB8) for low-latency Wi-Fi WMM priority
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, 0xB8);
            }
            catch { }

            // Suppress Windows SIO_UDP_CONNRESET (ICMP Port Unreachable throwing SocketException on recv)
            try
            {
                const int SIO_UDP_CONNRESET = -1744830452;
                sock.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch { }

            sock.Bind(new IPEndPoint(IPAddress.Any, port));
            _boundPort = port;
            _sock = sock;
            _sockVolatile = sock;
            RefreshFallbackSockAddrsLocked();
            _cts = new CancellationTokenSource();

            _recvThread = new Thread(ReceiveLoop)
            {
                Name = "WarpKM-UDP-RX",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };
            _recvThread.Start();

            _probeIntervalMs = _remoteActive ? 500 : (_uiVisible ? 1000 : 1500);
            _probeTimer = new System.Threading.Timer(_ => TickHeartbeatAndProbe(), null, 200, _probeIntervalMs);
            if (!_netChangeHooked)
            {
                NetworkChange.NetworkAddressChanged += OnNetworkChanged;
                NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
                _netChangeHooked = true;
            }
            SystemHelpers.Log($"WarpKMWin UDP listening on 0.0.0.0:{port} (session={SessionId:x8}, DSCP EF, dual-peer)");
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => ScheduleNetworkReprobe();
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => ScheduleNetworkReprobe();

    private void ScheduleNetworkReprobe()
    {
        lock (_stateLock)
        {
            if (_sock == null) return;
            _lastUsb4CheckUtc = DateTime.MinValue;
        }
        int gen = Interlocked.Increment(ref _netReprobeGen);
        // Multi-wave reprobe so USB4 promotes automatically right after Windows auto-IP settles (~1-3s)
        _ = Task.Run(async () =>
        {
            foreach (int delayMs in new[] { 300, 1200, 2000 })
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (Volatile.Read(ref _netReprobeGen) != gen) return;
                lock (_stateLock)
                {
                    if (_sock == null) return;
                    _lastUsb4CheckUtc = DateTime.MinValue;
                }
                TickHeartbeatAndProbe();
            }
        });
    }

    public void SetActivityMode(bool uiVisible, bool remoteActive)
    {
        bool triggerNow = false;
        lock (_stateLock)
        {
            bool becameVisible = uiVisible && !_uiVisible;
            bool becameRemote = remoteActive && !_remoteActive;
            _uiVisible = uiVisible;
            _remoteActive = remoteActive;
            int desiredMs = _remoteActive ? 500 : (_uiVisible ? 1000 : 1500);
            if (desiredMs != _probeIntervalMs)
            {
                _probeIntervalMs = desiredMs;
                _probeTimer?.Change(desiredMs, desiredMs);
            }
            if (becameVisible || becameRemote)
            {
                if (becameVisible) _lastUsb4CheckUtc = DateTime.MinValue;
                triggerNow = true;
            }
        }
        if (triggerNow)
        {
            ThreadPool.QueueUserWorkItem(_ => TickHeartbeatAndProbe());
        }
    }

    public void SetRemoteActiveImmediate(bool remoteActive)
    {
        bool triggerNow = false;
        lock (_stateLock)
        {
            bool becameRemote = remoteActive && !_remoteActive;
            _remoteActive = remoteActive;
            int desiredMs = _remoteActive ? 500 : (_uiVisible ? 1000 : 1500);
            if (desiredMs != _probeIntervalMs)
            {
                _probeIntervalMs = desiredMs;
                _probeTimer?.Change(desiredMs, desiredMs);
            }
            if (becameRemote)
            {
                triggerNow = true;
            }
        }
        if (triggerNow)
        {
            ThreadPool.QueueUserWorkItem(_ => TickHeartbeatAndProbe());
        }
    }

    public void Stop()
    {
        Socket? sock;
        lock (_stateLock)
        {
            if (_netChangeHooked)
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                _netChangeHooked = false;
            }
            _probeTimer?.Dispose();
            _probeTimer = null;
            _cts?.Cancel();
            sock = _sock;
            _sock = null;
            _sockVolatile = null;
        }
        try { sock?.Close(); } catch { }
        try { _recvThread?.Join(500); } catch { }
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();

    public void UpdateConfig(
        TransportPreference pref,
        WarpRole role,
        string usb4Ip,
        string lanIp,
        string tsIp,
        bool pixelEnabled = true,
        string pixelLanIp = "",
        string pixelTsIp = "")
    {
        lock (_stateLock)
        {
            _preference = pref;
            _localRole = role;
            _configuredIps[TransportTag.Usb4] = usb4Ip?.Trim() ?? "";
            _configuredIps[TransportTag.Lan] = lanIp?.Trim() ?? "";
            _configuredIps[TransportTag.Tailscale] = tsIp?.Trim() ?? "";
            _pixelEnabled = pixelEnabled;
            _pixelConfiguredIps[TransportTag.Lan] = pixelLanIp?.Trim() ?? "";
            _pixelConfiguredIps[TransportTag.Tailscale] = pixelTsIp?.Trim() ?? "";
            RefreshFallbackSockAddrsLocked();
        }
        RecomputeActivePath();
        ThreadPool.QueueUserWorkItem(_ => TickHeartbeatAndProbe());
    }

    public void SetActiveControlTarget(RemoteTarget target)
    {
        lock (_stateLock)
        {
            _activeControlTarget = target;
            _activeControlTargetVolatile = (int)target;
            _activeControlTargetWiredVolatile = target != RemoteTarget.Pixel && _activeTag == TransportTag.Usb4;
        }
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c)) return c;
        }
        return null;
    }

    private void RefreshFallbackSockAddrsLocked()
    {
        string? usb4 = _configuredIps.GetValueOrDefault(TransportTag.Usb4);
        string? lan = _configuredIps.GetValueOrDefault(TransportTag.Lan);
        string? ts = _configuredIps.GetValueOrDefault(TransportTag.Tailscale);
        string? fallbackIp = _preference switch
        {
            TransportPreference.Usb4 => usb4,
            TransportPreference.Lan => lan,
            TransportPreference.Tailscale => ts,
            _ => FirstNonEmpty(lan, ts, usb4)
        };
        _fallbackMacSockAddr = (!string.IsNullOrWhiteSpace(fallbackIp) && IPAddress.TryParse(fallbackIp, out var macIp))
            ? new IPEndPoint(macIp, WkmProto.DefaultPort).Serialize()
            : null;

        string? pxLan = _pixelConfiguredIps.GetValueOrDefault(TransportTag.Lan);
        string? pxTs = _pixelConfiguredIps.GetValueOrDefault(TransportTag.Tailscale);
        _pixelLanIpv4Key = (!string.IsNullOrWhiteSpace(pxLan) && IPAddress.TryParse(pxLan, out var pLanIp)) ? Ipv4ToKey(pLanIp) : 0u;
        _pixelTsIpv4Key = (!string.IsNullOrWhiteSpace(pxTs) && IPAddress.TryParse(pxTs, out var pTsIp)) ? Ipv4ToKey(pTsIp) : 0u;

        string? fallbackPx = FirstNonEmpty(pxLan, pxTs);
        _fallbackPixelSockAddr = (!string.IsNullOrWhiteSpace(fallbackPx) && IPAddress.TryParse(fallbackPx, out var pip))
            ? new IPEndPoint(pip, WkmProto.DefaultPort).Serialize()
            : null;
    }

    private static uint Ipv4ToKey(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[4];
        return ip.TryWriteBytes(b, out int written) && written == 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(b)
            : 0u;
    }

    private static uint ReadIpv4Key(SocketAddress sa)
    {
        if (sa.Size < 8) return 0u;
        return (uint)(sa[4] | (sa[5] << 8) | (sa[6] << 16) | (sa[7] << 24));
    }

    private static IPEndPoint SocketAddressToEndPoint(SocketAddress sa)
    {
        Span<byte> ipBytes = stackalloc byte[4];
        ipBytes[0] = sa[4];
        ipBytes[1] = sa[5];
        ipBytes[2] = sa[6];
        ipBytes[3] = sa[7];
        int port = (sa[2] << 8) | sa[3];
        return new IPEndPoint(new IPAddress(ipBytes), port);
    }

    public (Dictionary<TransportTag, PeerPathInfo> Paths, TransportTag? Active) GetSnapshot()
    {
        lock (_stateLock)
        {
            var copy = new Dictionary<TransportTag, PeerPathInfo>(_paths.Count);
            foreach (var (k, v) in _paths) copy[k] = v.Clone();
            return (copy, _activeTag);
        }
    }

    public (Dictionary<TransportTag, PeerPathInfo> Paths, TransportTag? Active) GetPixelSnapshot()
    {
        lock (_stateLock)
        {
            var copy = new Dictionary<TransportTag, PeerPathInfo>(_pixelPaths.Count);
            foreach (var (k, v) in _pixelPaths) copy[k] = v.Clone();
            return (copy, _pixelActiveTag);
        }
    }

    public bool IsPathAlive(TransportTag tag)
    {
        lock (_stateLock)
        {
            return _paths.TryGetValue(tag, out var p) && p.IsAlive;
        }
    }

    public bool IsPeerAlive(RemoteTarget target = RemoteTarget.Mac)
    {
        lock (_stateLock)
        {
            if (target == RemoteTarget.Pixel)
            {
                if (!_pixelEnabled) return false;
                if (_pixelActiveTag.HasValue && _pixelPaths.TryGetValue(_pixelActiveTag.Value, out var pp) && pp.IsAlive)
                    return true;
                foreach (var p2 in _pixelPaths.Values)
                {
                    if (p2.IsAlive) return true;
                }
                return false;
            }

            if (_activeTag.HasValue && _paths.TryGetValue(_activeTag.Value, out var p) && p.IsAlive)
                return true;
            if (_preference == TransportPreference.Auto)
            {
                foreach (var p2 in _paths.Values)
                {
                    if (p2.IsAlive) return true;
                }
            }
            return false;
        }
    }

    public bool IsActiveControlTargetWired() => _activeControlTargetWiredVolatile;

    public TransportTag? GetActiveTag(RemoteTarget target = RemoteTarget.Mac)
    {
        lock (_stateLock)
        {
            return target == RemoteTarget.Pixel ? _pixelActiveTag : _activeTag;
        }
    }

    private void MarkPeerRx(bool isPixel)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        if (isPixel) Volatile.Write(ref _lastPixelRxTicks, nowTicks);
        else Volatile.Write(ref _lastMacRxTicks, nowTicks);
    }

    public TimeSpan TimeSinceLastPeerRx(RemoteTarget target = RemoteTarget.Mac)
    {
        long ticks = target == RemoteTarget.Pixel
            ? Volatile.Read(ref _lastPixelRxTicks)
            : Volatile.Read(ref _lastMacRxTicks);
        if (ticks == 0) return TimeSpan.MaxValue;
        long delta = DateTime.UtcNow.Ticks - ticks;
        return delta <= 0 ? TimeSpan.Zero : TimeSpan.FromTicks(delta);
    }

    private uint NextSeq() => unchecked((uint)Interlocked.Increment(ref _seqCounter));

    // MARK: - Outbound Hot Path

    public void SendEnter(RemoteTarget target, CrossingEdge edge, ushort normPos)
    {
        var pkt = new byte[24];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgEnter, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        pkt[20] = (byte)edge;
        pkt[21] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(22, 2), normPos);
        var sa = GetTargetSocketAddress(target);
        if (sa == null) return;
        RawSend(pkt, sa);
        // 3 redundant copies (0ms, 1ms, 3ms) pinned strictly to resolved target endpoint
        _ = Task.Run(async () =>
        {
            await Task.Delay(1);
            RawSend(pkt, sa);
            await Task.Delay(2);
            RawSend(pkt, sa);
        });
    }

    public void SendLeave(RemoteTarget target, CrossingEdge edge, ushort normPos)
    {
        var pkt = new byte[24];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgLeave, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        pkt[20] = (byte)edge;
        pkt[21] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(22, 2), normPos);
        var sa = GetTargetSocketAddress(target);
        if (sa == null) return;
        RawSend(pkt, sa);
        _ = Task.Run(async () =>
        {
            await Task.Delay(1);
            RawSend(pkt, sa);
            await Task.Delay(2);
            RawSend(pkt, sa);
        });
    }

    public void SendMouseRel(short dx, short dy, byte buttons = 0, RemoteTarget? target = null)
    {
        Span<byte> pkt = stackalloc byte[26];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgMouseRel, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt[20..22], unchecked((ushort)dx));
        BinaryPrimitives.WriteUInt16LittleEndian(pkt[22..24], unchecked((ushort)dy));
        pkt[24] = buttons;
        pkt[25] = 0;
        SendToTarget(pkt, target);
    }

    public void SendMouseBtn(byte button, bool down, RemoteTarget? target = null)
    {
        Span<byte> pkt = stackalloc byte[22];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgMouseBtn, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        pkt[20] = button;
        pkt[21] = down ? (byte)1 : (byte)0;
        SendToTarget(pkt, target);
    }

    public void SendMouseWheel(short dx, short dy, bool isContinuous = false, RemoteTarget? target = null)
    {
        Span<byte> pkt = stackalloc byte[25];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgMouseWheel, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt[20..22], unchecked((ushort)dx));
        BinaryPrimitives.WriteUInt16LittleEndian(pkt[22..24], unchecked((ushort)dy));
        pkt[24] = isContinuous ? (byte)1 : (byte)0;
        SendToTarget(pkt, target);
    }

    public void SendKey(ushort hidUsage, bool down, byte mods = 0, RemoteTarget? target = null)
    {
        Span<byte> pkt = stackalloc byte[24];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgKey, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        BinaryPrimitives.WriteUInt16LittleEndian(pkt[20..22], hidUsage);
        pkt[22] = down ? (byte)1 : (byte)0;
        pkt[23] = mods;
        SendToTarget(pkt, target);
    }

    public void SendClipboardToIp(string ip, int port, string text)
    {
        if (string.IsNullOrWhiteSpace(ip) || string.IsNullOrEmpty(text)) return;
        if (!IPAddress.TryParse(ip.Trim(), out var addr)) return;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int len = Utf8SafePrefixLength(utf8, 1350);
        if (len <= 0) return;
        var pkt = new byte[WkmProto.HeaderSize + len];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgClipboardText, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        Buffer.BlockCopy(utf8, 0, pkt, WkmProto.HeaderSize, len);
        RawSend(pkt, new IPEndPoint(addr, port > 0 ? port : WkmProto.DefaultPort));
    }

    public sealed record RouteProbeResult(string Ip, int Port, bool Reachable, int Sent, int Received, double? MinMs, double? P50Ms, double? MaxMs, double? PeerProcUs, double LossPct);

    public static async Task<RouteProbeResult> ProbeUdpRouteAsync(string ip, int port = WkmProto.DefaultPort, int samples = 3, int timeoutMs = 400)
    {
        samples = Math.Clamp(samples, 1, 10);
        timeoutMs = Math.Clamp(timeoutMs, 100, 2000);
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var addr))
            return new RouteProbeResult(ip ?? "", port, false, 0, 0, null, null, null, null, 100.0);

        return await Task.Run(() =>
        {
            var rtts = new List<double>(samples);
            var procList = new List<double>(samples);
            try
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.ReceiveTimeout = timeoutMs;
                var ep = new IPEndPoint(addr, port > 0 ? port : WkmProto.DefaultPort);
                uint sid = GenerateSessionId();
                uint benchId = 0x50524F42; // "PROB"
                var pkt = new byte[32];
                var rx = new byte[128];

                for (uint i = 1; i <= (uint)samples; i++)
                {
                    ulong t0 = WkmProto.MonotonicNowNs();
                    WkmProto.EncodeHeader(pkt, WkmProto.MsgPing, i, t0, sid);
                    BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(20, 4), benchId);
                    BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(24, 8), t0);
                    sock.SendTo(pkt, ep);

                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    try
                    {
                        int n = sock.ReceiveFrom(rx, ref remote);
                        ulong t1 = WkmProto.MonotonicNowNs();
                        if (n >= 36 && WkmProto.TryDecodeHeader(rx.AsSpan(0, n), out byte mtype, out _, out _, out _) && mtype == WkmProto.MsgPong)
                        {
                            ulong sentNs = BinaryPrimitives.ReadUInt64LittleEndian(rx.AsSpan(24, 8));
                            uint procUs = BinaryPrimitives.ReadUInt32LittleEndian(rx.AsSpan(32, 4));
                            double rttMs = Math.Max(0.01, (t1 >= sentNs ? t1 - sentNs : t1 - t0) / 1_000_000.0);
                            rtts.Add(Math.Round(rttMs, 3));
                            procList.Add(procUs);
                        }
                    }
                    catch (SocketException) { }
                }
            }
            catch { }

            if (rtts.Count == 0)
                return new RouteProbeResult(ip.Trim(), port, false, samples, 0, null, null, null, null, 100.0);

            rtts.Sort();
            double p50 = rtts[rtts.Count / 2];
            double avgProc = procList.Count > 0 ? Math.Round(procList.Average(), 1) : 0;
            double loss = Math.Round((double)(samples - rtts.Count) / samples * 100.0, 1);
            return new RouteProbeResult(ip.Trim(), port, true, samples, rtts.Count, rtts[0], p50, rtts[^1], avgProc, loss);
        }).ConfigureAwait(false);
    }

    public void SendReleaseAll(RemoteTarget? target = null)
    {
        Span<byte> pkt = stackalloc byte[20];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgReleaseAll, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        SendToTarget(pkt, target);
    }

    public void SendClipboardText(string text, RemoteTarget? target = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int len = Utf8SafePrefixLength(utf8, 1350);
        if (len <= 0) return;
        var pkt = new byte[WkmProto.HeaderSize + len];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgClipboardText, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        Buffer.BlockCopy(utf8, 0, pkt, WkmProto.HeaderSize, len);
        SendToTarget(pkt, target);
    }

    private static int Utf8SafePrefixLength(byte[] utf8, int maxBytes)
    {
        if (utf8.Length <= maxBytes) return utf8.Length;
        int end = maxBytes;
        while (end > 0 && (utf8[end] & 0xC0) == 0x80) end--;
        return end;
    }

    public void SendRoleSyncToPeer(WarpRole peerRole, CrossingEdge peerEdge)
    {
        Span<byte> pkt = stackalloc byte[22];
        WkmProto.EncodeHeader(pkt, WkmProto.MsgRoleSync, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
        pkt[20] = peerRole.ToWireByte();
        pkt[21] = (byte)peerEdge;
        SendToAllAliveMac(pkt);
    }

    private SocketAddress? GetTargetSocketAddress(RemoteTarget? targetOverride)
    {
        var tgt = targetOverride ?? (RemoteTarget)_activeControlTargetVolatile;
        if (tgt == RemoteTarget.Pixel)
            return _activePixelSockAddr ?? _fallbackPixelSockAddr;
        return _activeMacSockAddr ?? _fallbackMacSockAddr;
    }

    private void SendToTarget(ReadOnlySpan<byte> pkt, RemoteTarget? targetOverride)
    {
        var sa = GetTargetSocketAddress(targetOverride);
        if (sa != null) RawSend(pkt, sa);
    }

    private void SendToAllAliveMac(ReadOnlySpan<byte> pkt)
    {
        List<SocketAddress> targets;
        lock (_stateLock)
        {
            targets = _paths.Values.Where(p => p.IsAlive).Select(p => p.SocketAddress).ToList();
            if (targets.Count == 0)
            {
                foreach (var ipStr in _configuredIps.Values)
                {
                    if (IPAddress.TryParse(ipStr, out var ip))
                        targets.Add(new IPEndPoint(ip, WkmProto.DefaultPort).Serialize());
                }
            }
        }
        foreach (var sa in targets) RawSend(pkt, sa);
    }

    private void RawSend(ReadOnlySpan<byte> pkt, SocketAddress dst)
    {
        var sock = _sockVolatile;
        if (sock == null) return;
        try
        {
            sock.SendTo(pkt, SocketFlags.None, dst);
            Interlocked.Increment(ref _txPackets);
        }
        catch { }
    }

    private void RawSend(ReadOnlySpan<byte> pkt, EndPoint dst)
    {
        var sock = _sockVolatile;
        if (sock == null) return;
        try
        {
            sock.SendTo(pkt, SocketFlags.None, dst);
            Interlocked.Increment(ref _txPackets);
        }
        catch { }
    }

    // MARK: - Heartbeat & Live RTT Probes

    public void TickHeartbeatAndProbe()
    {
        if (Interlocked.Exchange(ref _probeInFlight, 1) != 0) return;
        try
        {
            TickHeartbeatAndProbeCore();
        }
        finally
        {
            Volatile.Write(ref _probeInFlight, 0);
        }
    }

    private void TickHeartbeatAndProbeCore()
    {
        var (w, h) = ScreenDimensionsProvider?.Invoke() ?? (3840, 2160);
        WarpRole role;
        Dictionary<TransportTag, string> cfg;
        List<(TransportTag Tag, IPEndPoint Ep)> aliveMac;
        bool pxEnabled;
        Dictionary<TransportTag, string> pxCfg;
        List<(TransportTag Tag, IPEndPoint Ep)> alivePx;
        bool shouldPing;
        bool probeUsb4;
        bool needUsb4Check;

        lock (_stateLock)
        {
            if (_sock == null) return;
            role = _localRole;
            cfg = new Dictionary<TransportTag, string>(_configuredIps);
            aliveMac = _paths.Where(kv => kv.Value.IsAlive).Select(kv => (kv.Key, kv.Value.EndPoint)).ToList();
            pxEnabled = _pixelEnabled;
            pxCfg = new Dictionary<TransportTag, string>(_pixelConfiguredIps);
            alivePx = _pixelPaths.Where(kv => kv.Value.IsAlive).Select(kv => (kv.Key, kv.Value.EndPoint)).ToList();
            _idleTickCount++;
            shouldPing = true; // Keep live tray RTT color & active control liveness fresh (500ms active / 1s UI / 1.5s idle)
            needUsb4Check = (DateTime.UtcNow - _lastUsb4CheckUtc).TotalSeconds >= 3.0;
            probeUsb4 = _usb4UpCached || _preference == TransportPreference.Usb4;
        }

        if (needUsb4Check)
        {
            string? expectedUsb4Peer = cfg.GetValueOrDefault(TransportTag.Usb4);
            var usb4St = SystemHelpers.DetectUsb4Status(expectedUsb4Peer);
            bool statusChanged;
            lock (_stateLock)
            {
                statusChanged = usb4St != _lastUsb4Status;
                _lastUsb4Status = usb4St;
                _usb4UpCached = usb4St.BridgeUp;
                _lastUsb4CheckUtc = DateTime.UtcNow;
                probeUsb4 = usb4St.BridgeUp || _preference == TransportPreference.Usb4;
            }
            if (statusChanged)
            {
                Usb4StatusChanged?.Invoke(usb4St);
            }
            if (usb4St.CableLinked && usb4St.NeedsIpConfig && SystemHelpers.IsElevated())
            {
                _ = SystemHelpers.TryEnsureUsb4IpAsync(expectedUsb4Peer).ContinueWith(t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion && t.Result)
                    {
                        ScheduleNetworkReprobe();
                    }
                }, TaskScheduler.Default);
            }
        }

        // 1. Outbound HELLO beacons to MacBook & Pixel IPs
        Span<byte> hello = stackalloc byte[32];
        foreach (var (tag, ipStr) in cfg)
        {
            if (tag == TransportTag.Usb4 && !probeUsb4) continue;
            if (string.IsNullOrWhiteSpace(ipStr) || !IPAddress.TryParse(ipStr, out var ip)) continue;
            hello.Clear();
            WkmProto.EncodeHeader(hello, WkmProto.MsgHello, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
            hello[20] = role.ToWireByte();
            hello[21] = (byte)tag;
            BinaryPrimitives.WriteUInt16LittleEndian(hello[22..24], (ushort)Math.Clamp(w, 0, 65535));
            BinaryPrimitives.WriteUInt16LittleEndian(hello[24..26], (ushort)Math.Clamp(h, 0, 65535));
            hello[26] = WkmProto.OsWindows;
            RawSend(hello, new IPEndPoint(ip, WkmProto.DefaultPort));
        }

        if (pxEnabled)
        {
            foreach (var (tag, ipStr) in pxCfg)
            {
                if (string.IsNullOrWhiteSpace(ipStr) || !IPAddress.TryParse(ipStr, out var ip)) continue;
                hello.Clear();
                WkmProto.EncodeHeader(hello, WkmProto.MsgHello, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
                hello[20] = WarpRole.Host.ToWireByte();
                hello[21] = (byte)tag;
                BinaryPrimitives.WriteUInt16LittleEndian(hello[22..24], (ushort)Math.Clamp(w, 0, 65535));
                BinaryPrimitives.WriteUInt16LittleEndian(hello[24..26], (ushort)Math.Clamp(h, 0, 65535));
                hello[26] = WkmProto.OsWindows;
                RawSend(hello, new IPEndPoint(ip, WkmProto.DefaultPort));
            }
        }

        // 2. Lightweight PING to alive MacBook & Pixel paths for live RTT
        if (shouldPing)
        {
            Span<byte> ping = stackalloc byte[32];
            foreach (var (tag, ep) in aliveMac)
            {
                uint seq = NextSeq();
                ulong now = WkmProto.MonotonicNowNs();
                WkmProto.EncodeHeader(ping, WkmProto.MsgPing, seq, now, SessionId);
                BinaryPrimitives.WriteUInt32LittleEndian(ping[20..24], ProbeBenchId);
                BinaryPrimitives.WriteUInt64LittleEndian(ping[24..32], now);

                if (_pendingProbes.Count > 96) _pendingProbes.Clear();
                _pendingProbes[seq] = (RemoteTarget.Mac, tag, now);
                RawSend(ping, ep);
            }

            if (pxEnabled)
            {
                foreach (var (tag, ep) in alivePx)
                {
                    uint seq = NextSeq();
                    ulong now = WkmProto.MonotonicNowNs();
                    WkmProto.EncodeHeader(ping, WkmProto.MsgPing, seq, now, SessionId);
                    BinaryPrimitives.WriteUInt32LittleEndian(ping[20..24], PixelProbeBenchId);
                    BinaryPrimitives.WriteUInt64LittleEndian(ping[24..32], now);

                    if (_pendingProbes.Count > 96) _pendingProbes.Clear();
                    _pendingProbes[seq] = (RemoteTarget.Pixel, tag, now);
                    RawSend(ping, ep);
                }
            }
        }

        RecomputeActivePath();
    }

    private void RecomputeActivePath()
    {
        Dictionary<TransportTag, PeerPathInfo>? macSnap = null;
        TransportTag? macChosen = null;
        Dictionary<TransportTag, PeerPathInfo>? pxSnap = null;
        TransportTag? pxChosen = null;

        lock (_stateLock)
        {
            switch (_preference)
            {
                case TransportPreference.Auto:
                    // Prefer freshly-responding routes (<2.0s) in priority order so wireless stalls
                    // fail over cleanly before the 4.0s expiry / safety heartbeat cutoff fires.
                    foreach (var cand in AutoPriorityOrder)
                    {
                        if (_paths.TryGetValue(cand, out var p) && p.IsFresh)
                        {
                            macChosen = cand;
                            break;
                        }
                    }
                    if (!macChosen.HasValue)
                    {
                        foreach (var cand in AutoPriorityOrder)
                        {
                            if (_paths.TryGetValue(cand, out var p) && p.IsAlive)
                            {
                                macChosen = cand;
                                break;
                            }
                        }
                    }
                    break;
                case TransportPreference.Usb4:
                    if (_paths.TryGetValue(TransportTag.Usb4, out var u) && u.IsAlive) macChosen = TransportTag.Usb4;
                    break;
                case TransportPreference.Lan:
                    if (_paths.TryGetValue(TransportTag.Lan, out var l) && l.IsAlive) macChosen = TransportTag.Lan;
                    break;
                case TransportPreference.Tailscale:
                    if (_paths.TryGetValue(TransportTag.Tailscale, out var t) && t.IsAlive) macChosen = TransportTag.Tailscale;
                    break;
            }
            _activeTag = macChosen;
            _activeMacSockAddr = macChosen.HasValue && _paths.TryGetValue(macChosen.Value, out var chosenMacInfo)
                ? chosenMacInfo.SocketAddress
                : null;
            _activeControlTargetWiredVolatile = _activeControlTarget != RemoteTarget.Pixel && macChosen == TransportTag.Usb4;

            int macAliveMask =
                (_paths.TryGetValue(TransportTag.Usb4, out var pu) && pu.IsAlive ? 1 : 0) |
                (_paths.TryGetValue(TransportTag.Lan, out var pl) && pl.IsAlive ? 2 : 0) |
                (_paths.TryGetValue(TransportTag.Tailscale, out var pt) && pt.IsAlive ? 4 : 0);
            var activeInfo = macChosen.HasValue && _paths.TryGetValue(macChosen.Value, out var ap) ? ap : null;
            var band = LatencyClassifier.Classify(activeInfo?.LastRttMs, activeInfo?.IsAlive == true);
            string macKey = $"{(byte?)macChosen ?? 0}|{macAliveMask}|{(int)band}";
            bool macChanged = macKey != _lastNotifiedPathKey;
            if (macChanged) _lastNotifiedPathKey = macKey;
            if (_uiVisible || macChanged)
            {
                macSnap = new Dictionary<TransportTag, PeerPathInfo>(_paths.Count);
                foreach (var (k, v) in _paths) macSnap[k] = v.Clone();
            }

            if (_pixelEnabled)
            {
                foreach (var cand in PixelPriorityOrder)
                {
                    if (_pixelPaths.TryGetValue(cand, out var pp) && pp.IsFresh)
                    {
                        pxChosen = cand;
                        break;
                    }
                }
                if (!pxChosen.HasValue)
                {
                    foreach (var cand in PixelPriorityOrder)
                    {
                        if (_pixelPaths.TryGetValue(cand, out var pp) && pp.IsAlive)
                        {
                            pxChosen = cand;
                            break;
                        }
                    }
                }
            }
            _pixelActiveTag = pxChosen;
            _activePixelSockAddr = pxChosen.HasValue && _pixelPaths.TryGetValue(pxChosen.Value, out var chosenPxInfo)
                ? chosenPxInfo.SocketAddress
                : null;

            int pxAliveMask =
                (_pixelPaths.TryGetValue(TransportTag.Lan, out var ppl) && ppl.IsAlive ? 1 : 0) |
                (_pixelPaths.TryGetValue(TransportTag.Tailscale, out var ppt) && ppt.IsAlive ? 2 : 0);
            string pxKey = $"{(byte?)pxChosen ?? 0}|{pxAliveMask}|{(_pixelEnabled ? 1 : 0)}";
            bool pxChanged = pxKey != _lastNotifiedPixelKey;
            if (pxChanged) _lastNotifiedPixelKey = pxKey;
            if (_uiVisible || pxChanged)
            {
                pxSnap = new Dictionary<TransportTag, PeerPathInfo>(_pixelPaths.Count);
                foreach (var (k, v) in _pixelPaths) pxSnap[k] = v.Clone();
            }
        }

        if (macSnap != null) PathsUpdated?.Invoke(macSnap, macChosen);
        if (pxSnap != null) PixelPathsUpdated?.Invoke(pxSnap, pxChosen);
    }

    // MARK: - Receive Loop

    private void ReceiveLoop()
    {
        var buf = new byte[2048];
        var pongResp = new byte[36];
        var ackBuf = new byte[32];
        var rxAddr = new SocketAddress(AddressFamily.InterNetwork);

        while (_cts != null && !_cts.IsCancellationRequested)
        {
            var sock = _sockVolatile;
            if (sock == null) break;

            int n;
            try
            {
                n = sock.ReceiveFrom(buf.AsSpan(), SocketFlags.None, rxAddr);
            }
            catch (SocketException)
            {
                if (_cts == null || _cts.IsCancellationRequested) break;
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (n < WkmProto.HeaderSize) continue;
            ulong recvNs = WkmProto.MonotonicNowNs();
            ReadOnlySpan<byte> span = buf.AsSpan(0, n);
            if (!WkmProto.TryDecodeHeader(span, out byte msgType, out uint seq, out _, out uint peerSession))
                continue;
            Interlocked.Increment(ref _rxPackets);

            // Fast path: PONG (zero-alloc, zero IP parsing)
            if (msgType == WkmProto.MsgPong && n >= 36)
            {
                uint benchId = BinaryPrimitives.ReadUInt32LittleEndian(span[20..24]);
                ulong clientSendNs = BinaryPrimitives.ReadUInt64LittleEndian(span[24..32]);
                uint peerProcUs = BinaryPrimitives.ReadUInt32LittleEndian(span[32..36]);
                double rttMs = (recvNs - clientSendNs) / 1_000_000.0;

                if (benchId == ProbeBenchId || benchId == PixelProbeBenchId)
                {
                    if (_pendingProbes.TryRemove(seq, out var probe))
                    {
                        bool needNotify = false;
                        lock (_stateLock)
                        {
                            if (probe.Target == RemoteTarget.Pixel)
                            {
                                MarkPeerRx(true);
                                if (_pixelPaths.TryGetValue(probe.Tag, out var pinfo))
                                {
                                    var prevBand = LatencyClassifier.Classify(pinfo.LastRttMs, true);
                                    var nextBand = LatencyClassifier.Classify(rttMs, true);
                                    if (!pinfo.LastRttMs.HasValue || prevBand != nextBand || _uiVisible || _pixelActiveTag != probe.Tag) needNotify = true;
                                    pinfo.LastRttMs = rttMs;
                                    pinfo.LastSeenUtc = DateTime.UtcNow;
                                }
                            }
                            else
                            {
                                MarkPeerRx(false);
                                if (_paths.TryGetValue(probe.Tag, out var info))
                                {
                                    var prevBand = LatencyClassifier.Classify(info.LastRttMs, true);
                                    var nextBand = LatencyClassifier.Classify(rttMs, true);
                                    if (!info.LastRttMs.HasValue || prevBand != nextBand || _uiVisible || (_preference == TransportPreference.Auto && _activeTag != probe.Tag)) needNotify = true;
                                    info.LastRttMs = rttMs;
                                    info.LastSeenUtc = DateTime.UtcNow;
                                }
                            }
                        }
                        if (needNotify) RecomputeActivePath();
                    }
                }
                else
                {
                    uint pongSrcKey = ReadIpv4Key(rxAddr);
                    MarkPeerRx(IsPixelSourceFast(pongSrcKey, msgType, span, n));
                    lock (_benchLock)
                    {
                        if (benchId == _activeBenchId && _benchSentTimes.Remove(seq))
                        {
                            _benchSamples.Add((rttMs, peerProcUs));
                        }
                    }
                }
                continue;
            }

            // Fast path: PING -> instant PONG (zero-alloc, zero-lock)
            if (msgType == WkmProto.MsgPing && n >= 32)
            {
                uint benchId = BinaryPrimitives.ReadUInt32LittleEndian(span[20..24]);
                ulong sendNs = BinaryPrimitives.ReadUInt64LittleEndian(span[24..32]);
                uint procUs = (uint)((WkmProto.MonotonicNowNs() - recvNs) / 1000);
                Span<byte> resp = pongResp;
                WkmProto.EncodeHeader(resp, WkmProto.MsgPong, seq, WkmProto.MonotonicNowNs(), SessionId);
                BinaryPrimitives.WriteUInt32LittleEndian(resp[20..24], benchId);
                BinaryPrimitives.WriteUInt64LittleEndian(resp[24..32], sendNs);
                BinaryPrimitives.WriteUInt32LittleEndian(resp[32..36], procUs);
                try { sock.SendTo(resp, SocketFlags.None, rxAddr); } catch { }
                uint pingSrcKey = ReadIpv4Key(rxAddr);
                MarkPeerRx(IsPixelSourceFast(pingSrcKey, msgType, span, n));
                continue;
            }

            uint srcIpv4Key = ReadIpv4Key(rxAddr);
            bool isPixelSender = IsPixelSourceFast(srcIpv4Key, msgType, span, n);
            var senderTarget = isPixelSender ? RemoteTarget.Pixel : RemoteTarget.Mac;

            bool restarted = false;
            MarkPeerRx(isPixelSender);
            lock (_stateLock)
            {
                if (isPixelSender)
                {
                    if (_lastPixelSessionId != 0 && peerSession != _lastPixelSessionId)
                        restarted = true;
                    _lastPixelSessionId = peerSession;
                }
                else
                {
                    if (_lastMacSessionId != 0 && peerSession != _lastMacSessionId)
                    {
                        restarted = true;
                        _hasClientMouseSeq = false;
                    }
                    _lastMacSessionId = peerSession;
                }
            }
            if (restarted) PeerRestarted?.Invoke(senderTarget);

            switch (msgType)
            {
                case WkmProto.MsgHello:
                case WkmProto.MsgHelloAck:
                    if (n < 32) break;
                    var src = SocketAddressToEndPoint(rxAddr);
                    string srcIp = src.Address.ToString();
                    byte peerRole = span[20];
                    byte wireTag = span[21];
                    int sw = BinaryPrimitives.ReadUInt16LittleEndian(span[22..24]);
                    int sh = BinaryPrimitives.ReadUInt16LittleEndian(span[24..26]);
                    byte osCode = span[26];
                    var tag = ClassifyTransport(srcIp, wireTag);

                    WarpRole myRole;
                    lock (_stateLock)
                    {
                        if (isPixelSender)
                        {
                            double? existingRtt = _pixelPaths.TryGetValue(tag, out var ex) ? ex.LastRttMs : null;
                            _pixelPaths[tag] = new PeerPathInfo
                            {
                                Tag = tag,
                                Ip = srcIp,
                                Port = src.Port,
                                EndPoint = src,
                                LastSeenUtc = DateTime.UtcNow,
                                LastRttMs = existingRtt,
                                ScreenW = sw,
                                ScreenH = sh,
                                OsCode = osCode == 0 ? WkmProto.OsAndroid : osCode,
                                RoleByte = peerRole,
                                SessionId = peerSession
                            };
                            if (tag == TransportTag.Lan) _pixelLanIpv4Key = srcIpv4Key;
                            else if (tag == TransportTag.Tailscale) _pixelTsIpv4Key = srcIpv4Key;
                        }
                        else
                        {
                            double? existingRtt = _paths.TryGetValue(tag, out var ex) ? ex.LastRttMs : null;
                            _paths[tag] = new PeerPathInfo
                            {
                                Tag = tag,
                                Ip = srcIp,
                                Port = src.Port,
                                EndPoint = src,
                                LastSeenUtc = DateTime.UtcNow,
                                LastRttMs = existingRtt,
                                ScreenW = sw,
                                ScreenH = sh,
                                OsCode = osCode,
                                RoleByte = peerRole,
                                SessionId = peerSession
                            };
                        }
                        myRole = _localRole;
                    }

                    if (msgType == WkmProto.MsgHello)
                    {
                        var (mw, mh) = ScreenDimensionsProvider?.Invoke() ?? (3840, 2160);
                        Span<byte> ack = ackBuf;
                        ack.Clear();
                        WkmProto.EncodeHeader(ack, WkmProto.MsgHelloAck, NextSeq(), WkmProto.MonotonicNowNs(), SessionId);
                        ack[20] = isPixelSender ? WarpRole.Host.ToWireByte() : myRole.ToWireByte();
                        ack[21] = (byte)tag;
                        BinaryPrimitives.WriteUInt16LittleEndian(ack[22..24], (ushort)Math.Clamp(mw, 0, 65535));
                        BinaryPrimitives.WriteUInt16LittleEndian(ack[24..26], (ushort)Math.Clamp(mh, 0, 65535));
                        ack[26] = WkmProto.OsWindows;
                        try { sock.SendTo(ack, SocketFlags.None, rxAddr); } catch { }
                    }
                    RecomputeActivePath();
                    break;

                case WkmProto.MsgEnter:
                    if (n < 24 || isPixelSender) break;
                    bool dupEnter;
                    lock (_stateLock)
                    {
                        dupEnter = (peerSession == _lastEnterSessionId && seq == _lastEnterSeq);
                        if (!dupEnter)
                        {
                            _lastEnterSessionId = peerSession;
                            _lastEnterSeq = seq;
                            _lastClientSeqSessionId = peerSession;
                            _hasClientMouseSeq = false;
                        }
                    }
                    if (!dupEnter)
                    {
                        ClientEnterReceived?.Invoke((CrossingEdge)span[20], BinaryPrimitives.ReadUInt16LittleEndian(span[22..24]));
                    }
                    break;

                case WkmProto.MsgLeave:
                    if (n < 24) break;
                    bool dupLeave;
                    lock (_stateLock)
                    {
                        if (isPixelSender)
                        {
                            dupLeave = (peerSession == _lastLeavePixelSessionId && seq == _lastLeavePixelSeq);
                            if (!dupLeave)
                            {
                                _lastLeavePixelSessionId = peerSession;
                                _lastLeavePixelSeq = seq;
                            }
                        }
                        else
                        {
                            dupLeave = (peerSession == _lastLeaveMacSessionId && seq == _lastLeaveMacSeq);
                            if (!dupLeave)
                            {
                                _lastLeaveMacSessionId = peerSession;
                                _lastLeaveMacSeq = seq;
                            }
                        }
                    }
                    if (!dupLeave)
                    {
                        LeaveReceived?.Invoke(senderTarget, (CrossingEdge)span[20], BinaryPrimitives.ReadUInt16LittleEndian(span[22..24]));
                    }
                    break;

                case WkmProto.MsgMouseRel:
                    if (n < 26 || isPixelSender) break;
                    if (_hasClientMouseSeq && peerSession == _lastClientSeqSessionId)
                    {
                        int deltaSeq = unchecked((int)(seq - _lastClientMouseSeq));
                        if (deltaSeq <= 0 && deltaSeq > -10000) break;
                    }
                    _lastClientSeqSessionId = peerSession;
                    _lastClientMouseSeq = seq;
                    _hasClientMouseSeq = true;
                    ClientMouseRelReceived?.Invoke(
                        unchecked((short)BinaryPrimitives.ReadUInt16LittleEndian(span[20..22])),
                        unchecked((short)BinaryPrimitives.ReadUInt16LittleEndian(span[22..24])));
                    break;

                case WkmProto.MsgMouseBtn:
                    if (n < 22 || isPixelSender) break;
                    ClientMouseBtnReceived?.Invoke(span[20], span[21] != 0);
                    break;

                case WkmProto.MsgMouseWheel:
                    if (n < 25 || isPixelSender) break;
                    ClientMouseWheelReceived?.Invoke(
                        unchecked((short)BinaryPrimitives.ReadUInt16LittleEndian(span[20..22])),
                        unchecked((short)BinaryPrimitives.ReadUInt16LittleEndian(span[22..24])),
                        span[24]);
                    break;

                case WkmProto.MsgKey:
                    if (n < 24 || isPixelSender) break;
                    ClientKeyReceived?.Invoke(BinaryPrimitives.ReadUInt16LittleEndian(span[20..22]), span[22] != 0);
                    break;

                case WkmProto.MsgReleaseAll:
                    if (!isPixelSender) ClientReleaseAllReceived?.Invoke();
                    break;

                case WkmProto.MsgClipboardText:
                    if (n > WkmProto.HeaderSize)
                    {
                        string text = Encoding.UTF8.GetString(span[WkmProto.HeaderSize..]);
                        if (!string.IsNullOrEmpty(text)) ClipboardReceived?.Invoke(senderTarget, text);
                    }
                    break;

                case WkmProto.MsgRoleSync:
                    if (n >= 22 && !isPixelSender)
                    {
                        RoleSyncReceived?.Invoke(WkmProto.RoleFromWire(span[20]), (CrossingEdge)span[21]);
                    }
                    break;
            }
        }
    }

    private bool IsPixelSourceFast(uint srcIpv4Key, byte msgType, ReadOnlySpan<byte> span, int n)
    {
        if ((msgType == WkmProto.MsgHello || msgType == WkmProto.MsgHelloAck) && n >= 27 && span[26] == WkmProto.OsAndroid)
            return true;
        if (srcIpv4Key == 0u) return false;
        return srcIpv4Key == _pixelLanIpv4Key || srcIpv4Key == _pixelTsIpv4Key;
    }

    private static TransportTag ClassifyTransport(string ip, byte wireTag)
    {
        if (ip.StartsWith("100.", StringComparison.Ordinal)) return TransportTag.Tailscale;
        if (ip.StartsWith("10.99.99.", StringComparison.Ordinal) || ip.StartsWith("169.254.", StringComparison.Ordinal))
            return TransportTag.Usb4;
        if (wireTag is >= 1 and <= 3) return (TransportTag)wireTag;
        return TransportTag.Lan;
    }

    // MARK: - Precision Paced Latency & Jitter Benchmark (200 packets)

    public Task<BenchmarkResult?> RunBenchmarkAsync(RemoteTarget target, TransportTag? tag, int rateHz, int count = 200)
    {
        return Task.Run(() =>
        {
            PeerPathInfo? info;
            TransportTag chosenTag;
            lock (_stateLock)
            {
                var table = target == RemoteTarget.Pixel ? _pixelPaths : _paths;
                var active = target == RemoteTarget.Pixel ? _pixelActiveTag : _activeTag;
                if (!tag.HasValue)
                {
                    if (!active.HasValue) return null;
                    chosenTag = active.Value;
                }
                else
                {
                    chosenTag = tag.Value;
                }
                if (!table.TryGetValue(chosenTag, out var p) || !p.IsAlive) return null;
                info = p.Clone();
            }

            uint benchId = (uint)Random.Shared.Next(100, int.MaxValue);
            lock (_benchLock)
            {
                _activeBenchId = benchId;
                _benchSentTimes.Clear();
                _benchSamples.Clear();
            }

            ulong intervalNs = (ulong)(1_000_000_000 / Math.Max(50, rateHz));
            var pkt = new byte[32];

            bool hiRes = false;
            try
            {
                try { hiRes = timeBeginPeriod(1) == 0; } catch { }
                ulong startNs = WkmProto.MonotonicNowNs();

                for (int i = 0; i < count; i++)
                {
                    uint seq = NextSeq();
                    ulong sendNs = WkmProto.MonotonicNowNs();
                    WkmProto.EncodeHeader(pkt, WkmProto.MsgPing, seq, sendNs, SessionId);
                    BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(20, 4), benchId);
                    BinaryPrimitives.WriteUInt64LittleEndian(pkt.AsSpan(24, 8), sendNs);

                    lock (_benchLock) _benchSentTimes[seq] = sendNs;
                    RawSend(pkt, info.SocketAddress);

                    ulong targetNs = startNs + (ulong)(i + 1) * intervalNs;
                    while (true)
                    {
                        ulong nowNs = WkmProto.MonotonicNowNs();
                        if (nowNs >= targetNs) break;
                        long remMs = (long)((targetNs - nowNs) / 1_000_000);
                        if (remMs >= 2) Thread.Sleep(1);
                        else Thread.SpinWait(40);
                    }
                }

                Thread.Sleep(120);
            }
            finally
            {
                if (hiRes) { try { timeEndPeriod(1); } catch { } }
            }

            List<(double RttMs, uint PeerProcUs)> samples;
            lock (_benchLock)
            {
                samples = new List<(double, uint)>(_benchSamples);
                _activeBenchId = 0;
                _benchSentTimes.Clear();
            }

            if (samples.Count == 0)
            {
                return new BenchmarkResult
                {
                    TargetLabel = target.Label(),
                    TransportLabel = chosenTag.DisplayLabel(),
                    PeerIp = info.Ip,
                    RateHz = rateHz,
                    Sent = count,
                    Received = 0
                };
            }

            var rawRtts = samples.Select(s => s.RttMs).ToList();
            var sorted = rawRtts.OrderBy(v => v).ToList();
            int n = sorted.Count;
            double mean = rawRtts.Average();
            double variance = rawRtts.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, n - 1);
            double rfcJitter = 0.0;
            for (int i = 1; i < rawRtts.Count; i++)
            {
                double d = Math.Abs(rawRtts[i] - rawRtts[i - 1]);
                rfcJitter += (d - rfcJitter) / 16.0;
            }
            double avgProcUs = samples.Average(s => (double)s.PeerProcUs);

            return new BenchmarkResult
            {
                TargetLabel = target.Label(),
                TransportLabel = chosenTag.DisplayLabel(),
                PeerIp = info.Ip,
                RateHz = rateHz,
                Sent = count,
                Received = n,
                MinMs = sorted[0],
                MaxMs = sorted[n - 1],
                P50Ms = sorted[n / 2],
                P95Ms = sorted[Math.Min(n - 1, (int)((n - 1) * 0.95))],
                P99Ms = sorted[Math.Min(n - 1, (int)((n - 1) * 0.99))],
                JitterMs = rfcJitter,
                StdDevMs = Math.Sqrt(variance),
                PeerProcUs = avgProcUs,
                SamplesMs = rawRtts
            };
        });
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
