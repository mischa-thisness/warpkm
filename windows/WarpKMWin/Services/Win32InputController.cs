using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WarpKMWin.Services;

/// <summary>
/// Full multi-peer bidirectional native Win32 input controller (1:1 parity with macOS InputController):
/// - Host mode (PC -> Mac or Android phone): Win32 Raw Input (WM_INPUT / RIDEV_INPUTSINK)
///   + WH_MOUSE_LL + WH_KEYBOARD_LL on dedicated STA thread, millimeter-accurate EdgePortal bezel
///   crossing/return mapping across multi-monitor setups, on-demand delta coalescing (zero idle wakeups),
///   customizable modifier + mouse side-button bindings (1:1 standard HID for Pixel Android),
///   passive Live Input Inspector, Ctrl+Alt+Win+Esc hardware panic unlock, clipboard push, 2.5s auto-release.
/// - Client mode (Mac -> PC): SendInput verbatim 1:1 injection with portal-aware entry/return,
///   sub-pixel sensitivity remainder accumulation, and hybrid real + virtual cursor tracking.
/// - Dual mode: both directions active seamlessly alongside simultaneous Pixel UHID control!
/// </summary>
public sealed class Win32InputController : IDisposable
{
    private readonly UdpEngine _udp;
    private readonly object _lock = new();

    // Settings
    private bool _enabled = true;
    private WarpRole _role = WarpRole.Dual;
    private CrossingEdge _edge = CrossingEdge.Right;
    private EdgePortal _macPortal = EdgePortal.DefaultMac;
    private bool _pixelEnabled = true;
    private OptionalCrossingEdge _pixelEdge = OptionalCrossingEdge.Bottom;
    private EdgePortal _pixelPortal = EdgePortal.DefaultPixel;
    private int _pollingRateHz = 500;
    private double _sensitivity = 1.0;
    private int _barrierMs = 40;
    private bool _clipboardSync = true;
    private bool _lockToCurrent;
    private KeyBindingsConfig _bindings = KeyBindingsConfig.Preset(WinBindingPreset.WinToMacSmart);
    private bool _inspectMode;

    // Cached multi-monitor geometry (updated on startup + DisplaySettingsChanged, zero IPC on hot path)
    private HostDisplayMetrics _cachedUnion = HostDisplayMetrics.Fallback;
    private List<HostDisplayMetrics> _cachedDisplays = new() { HostDisplayMetrics.Fallback };
    private ulong _lastBoundsRefreshNs;

    // Host capture state (PC controlling Mac or Pixel)
    private bool _controllingRemote;
    private RemoteTarget _activeRemoteTarget = RemoteTarget.Mac;
    private CrossingEdge _activeRemoteEdge = CrossingEdge.Right;
    private RemoteTarget _pendingEdgeTarget = RemoteTarget.Mac;
    private int _anchorX;
    private int _anchorY;
    private ulong _edgeHoverStartNs;
    private double _edgePushAccum;
    private ulong _enteredRemoteNs;
    private ulong _releasedLocalNs;
    private readonly HashSet<ushort> _heldHostHid = new();
    // Keys down locally when capture began, whose swallowed key-ups we owe Windows (COR-9).
    private readonly HeldKeyTracker _heldLocalKeys = new();
    private readonly Dictionary<WinMouseButtonSlot, ushort[]> _activeMouseComboKeys = new();
    // ENTER hand-off (COR-1): a peer that advertises control flags must answer ENTER with
    // ENTER_ACK within EnterAckTimeoutMs, or Windows takes its input back. _enterGeneration ties a
    // timeout check to the crossing that scheduled it.
    private const int EnterAckTimeoutMs = 300;
    private bool _awaitingEnterAck;
    private ulong _enterGeneration;

    // On-demand delta coalescing (zero idle wakeups)
    private double _accumDx;
    private double _accumDy;
    private ulong _lastMouseSendNs;
    private bool _flushScheduled;
    private System.Threading.Timer? _oneShotFlushTimer;

    // Client injection state (PC receiving from Mac)
    private bool _clientControlled;
    private CrossingEdge _clientReturnEdge = CrossingEdge.Right;
    private int _clientEdgePushAccum;
    private ulong _clientEdgeHoverStartNs;
    private ulong _clientEnteredNs;
    private double _clientFracX;
    private double _clientFracY;
    private int _virtX;
    private int _virtY;
    private int _lastRealX;
    private int _lastRealY;
    private int _stuckMoves;
    private ulong _stuckStartNs;
    private readonly HashSet<ushort> _clientHeldKeys = new();
    private readonly HashSet<byte> _clientHeldBtns = new();
    private readonly Dictionary<RemoteTarget, string> _lastClipSentByTarget = new();
    // Remote clipboard text (SEC-8) is accepted only from the peer of a current control session, or
    // of one that ended less than ClipboardSessionGraceNs ago, and at most once per ClipboardMinIntervalNs.
    private const ulong ClipboardSessionGraceNs = 3_000_000_000UL;
    private const ulong ClipboardMinIntervalNs = 200_000_000UL;
    private ulong _hostSessionEndNs;
    private ulong _lastRemoteClipNs;

    // Stats & safety monitor
    private int _packetsSentThisSec;
    private int _lastEmittedHz = -1;
    private ulong _lastStatTick = WkmProto.MonotonicNowNs();
    private System.Threading.Timer? _safetyTimer;

    // Hook thread & Win32 Raw Input sink
    private Thread? _hookThread;
    private uint _hookThreadId;
    private bool _hooksRunning;
    private ulong _lastHookRearmNs;
    private LowLevelProc? _mouseProcDelegate;
    private LowLevelProc? _kbdProcDelegate;
    private WndProcDelegate? _rawWndProcDelegate;
    private IntPtr _rawHwnd;
    // Tiny invisible topmost window placed under the parked cursor while capturing; it answers
    // WM_SETCURSOR with no cursor so the parked pointer is hidden (COR-40). Hook thread only.
    private IntPtr _cloakHwnd;
    private WndProcDelegate? _cloakWndProcDelegate;
    private int _cloakX;
    private int _cloakY;
    private volatile bool _rawInputRegistered;
    private volatile bool _controllingRemoteVolatile;
    private volatile bool _canHostVolatile = true;
    private volatile bool _inspectModeVolatile;
    private volatile bool _edgeHoverActiveVolatile;
    private volatile bool _nearOuterEdgeVolatile;
    private volatile bool _clientEdgeHoverActiveVolatile;
    private int _lastHookPtX;
    private int _lastHookPtY;
    private bool _hasLastHookPt;
    private int _rawOutwardLeft;
    private int _rawOutwardRight;
    private int _rawOutwardUp;
    private int _rawOutwardDown;
    private readonly HashSet<uint> _inspectHeldVks = new();
    private volatile int _unionMinX;
    private volatile int _unionMaxX = 3840;
    private volatile int _unionMinY;
    private volatile int _unionMaxY = 2160;
    private volatile int _pollingRateHzVolatile = 500;
    private volatile int _activeRemoteTargetVolatile;
    private double _sensitivityVolatile = 1.0;
    private bool _timerPeriodSet;
    private bool _systemEventsHooked;

    public event Action<bool, RemoteTarget>? ControllingRemoteChanged;
    public event Action<bool>? ControlledByRemoteChanged;
    public event Action<int>? PacketStatsUpdated;
    public event Action<InspectedInputEvent>? InputInspected;
    public event Action? DisplaysChanged;

    public Win32InputController(UdpEngine udp)
    {
        _udp = udp;
        RefreshCachedDisplays();

        _udp.ScreenDimensionsProvider = AdvertisedScreenSize;

        _udp.LeaveReceived += HandleRemoteLeave;
        _udp.ClipboardReceived += HandleRemoteClipboard;
        _udp.ClientEnterReceived += HandleClientEnter;
        _udp.ClientMouseRelReceived += HandleClientMouseRel;
        _udp.ClientMouseBtnReceived += HandleClientMouseBtn;
        _udp.ClientMouseWheelReceived += HandleClientMouseWheel;
        _udp.ClientKeyReceived += HandleClientKey;
        _udp.ClientReleaseAllReceived += HandleClientReleaseAll;
        _udp.PeerRestarted += HandlePeerRestarted;
        _udp.EnterAcked += HandleEnterAcked;
        _udp.EnterRejected += HandleEnterRejected;
        _udp.AcceptsControlProvider = AcceptsControlNow;
    }

    /// <summary>
    /// Whether this PC would take an ENTER from the primary peer now; advertised in HELLO flags so
    /// the peer never crosses onto a PC that would throw its input away (COR-1).
    /// </summary>
    private bool AcceptsControlNow()
    {
        lock (_lock)
        {
            return _enabled && (_role == WarpRole.Client || _role == WarpRole.Dual) && !_controllingRemote;
        }
    }

    private void HandleEnterAcked(RemoteTarget target)
    {
        lock (_lock)
        {
            if (_controllingRemote && _activeRemoteTarget == target) _awaitingEnterAck = false;
        }
    }

    // The peer refused our ENTER: that answer arrives within one round trip, so the 80 ms bounce
    // guard for ordinary LEAVEs does not apply.
    private void HandleEnterRejected(RemoteTarget target, CrossingEdge remoteEdge, ushort normPos)
    {
        ReleaseFromRemote(target, normPos, bypassBounceGuard: true, "refused ENTER");
    }

    // No ENTER_ACK (and no rejection) arrived for this crossing: the ENTER was lost or the peer is
    // not taking input, so give Windows its cursor back instead of capturing into the void.
    private void CheckEnterAck(ulong generation, RemoteTarget target, ushort normPos)
    {
        lock (_lock)
        {
            if (!_controllingRemote || !_awaitingEnterAck || _enterGeneration != generation || _activeRemoteTarget != target) return;
        }
        SystemHelpers.Log($"[host] {target.Label()} did not acknowledge ENTER — releasing to this PC");
        _udp.MarkNotAccepting(target);
        ReleaseFromRemote(target, normPos, bypassBounceGuard: true, "unacknowledged ENTER");
    }

    public void Start()
    {
        try
        {
            SetPriorityClass(GetCurrentProcess(), ABOVE_NORMAL_PRIORITY_CLASS);
        }
        catch { }

        RefreshCachedDisplays();
        if (!_systemEventsHooked)
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _systemEventsHooked = true;
        }

        _oneShotFlushTimer = new System.Threading.Timer(_ => FlushPendingMouseDelta(), null, Timeout.Infinite, Timeout.Infinite);
        _safetyTimer = new System.Threading.Timer(_ => SafetyTick(), null, 500, 500);
        EnsureHooksMatchState();
    }

    public void Stop()
    {
        if (_systemEventsHooked)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _systemEventsHooked = false;
        }

        _safetyTimer?.Dispose();
        _safetyTimer = null;
        _oneShotFlushTimer?.Dispose();
        _oneShotFlushTimer = null;

        ForceReleaseToLocal();
        HandleClientReleaseAll();
        StopHostHooks();
        SetHighResTimer(false);
    }

    public void Dispose() => Stop();

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        RefreshCachedDisplays();
        DisplaysChanged?.Invoke();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            ForceReleaseToLocal();
            HandleClientReleaseAll();
        }
        else if (e.Mode == PowerModes.Resume)
        {
            RefreshCachedDisplays();
            DisplaysChanged?.Invoke();
            ThreadPool.QueueUserWorkItem(_ => _udp.TickHeartbeatAndProbe());
        }
    }

    // MARK: - Multi-Monitor & Physical Display Geometry

    public void RefreshCachedDisplays()
    {
        var (union, list) = MonitorMetricsHelper.QueryDisplays();
        lock (_lock)
        {
            _cachedUnion = union;
            _cachedDisplays = list;
            _lastBoundsRefreshNs = WkmProto.MonotonicNowNs();
            _unionMinX = union.MinX;
            _unionMaxX = union.MaxX;
            _unionMinY = union.MinY;
            _unionMaxY = union.MaxY;
        }
    }

    public HostDisplayMetrics OuterDisplayMetrics(CrossingEdge edge)
    {
        lock (_lock)
        {
            if (_cachedDisplays.Count == 0) return HostDisplayMetrics.Fallback;
            return edge switch
            {
                CrossingEdge.Left => _cachedDisplays.MinBy(d => d.MinX),
                CrossingEdge.Right => _cachedDisplays.MaxBy(d => d.MaxX),
                CrossingEdge.Top => _cachedDisplays.MinBy(d => d.MinY),
                CrossingEdge.Bottom => _cachedDisplays.MaxBy(d => d.MaxY),
                _ => _cachedDisplays[0]
            };
        }
    }

    /// <summary>
    /// HELLO screen_w/screen_h: the display adjoining the crossing edge toward that peer, not the
    /// virtual-desktop union, so the peer's physical portal presets see the real display (COR-32).
    /// </summary>
    private (int W, int H) AdvertisedScreenSize(bool toPixel)
    {
        CrossingEdge edge;
        lock (_lock) edge = toPixel ? (_pixelEdge.ToCrossingEdge() ?? _edge.Opposite()) : _edge;
        var d = OuterDisplayMetrics(edge);
        return (d.W, d.H);
    }

    public HostDisplayMetrics MainDisplayMetrics()
    {
        lock (_lock)
        {
            foreach (var d in _cachedDisplays)
            {
                if (d.IsMain) return d;
            }
            return _cachedDisplays.Count > 0 ? _cachedDisplays[0] : HostDisplayMetrics.Fallback;
        }
    }

    public IReadOnlyList<HostDisplayMetrics> AllDisplaysMetrics()
    {
        lock (_lock) return _cachedDisplays.ToList();
    }

    private HostDisplayMetrics GetCachedUnion()
    {
        lock (_lock) return _cachedUnion;
    }

    private HostDisplayMetrics DisplayContaining(int px, int py)
    {
        lock (_lock)
        {
            foreach (var d in _cachedDisplays)
            {
                if (d.Contains(px, py)) return d;
            }
            HostDisplayMetrics best = _cachedDisplays.Count > 0 ? _cachedDisplays[0] : HostDisplayMetrics.Fallback;
            double bestDist = double.MaxValue;
            foreach (var d in _cachedDisplays)
            {
                double dx = px - d.MidX;
                double dy = py - d.MidY;
                double dist = dx * dx + dy * dy;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = d;
                }
            }
            return best;
        }
    }

    private void SetHighResTimer(bool active)
    {
        lock (_lock)
        {
            if (active == _timerPeriodSet) return;
            try
            {
                if (active)
                {
                    if (timeBeginPeriod(1) == 0) _timerPeriodSet = true;
                }
                else
                {
                    timeEndPeriod(1);
                    _timerPeriodSet = false;
                }
            }
            catch { }
        }
    }

    public void SetInspectMode(bool enabled)
    {
        lock (_lock)
        {
            _inspectMode = enabled;
            _inspectModeVolatile = enabled;
            if (!enabled) _inspectHeldVks.Clear();
        }
        EnsureHooksMatchState();
    }

    public void UpdateSettings(WarpConfig cfg)
    {
        bool wasCtrl, wasClient;
        RemoteTarget wasTarget;
        CrossingEdge clientEdge;
        lock (_lock)
        {
            wasCtrl = _controllingRemote;
            wasTarget = _activeRemoteTarget;
            wasClient = _clientControlled;
            clientEdge = _clientReturnEdge;
            _enabled = cfg.Enabled;
            _role = cfg.Role;
            _edge = cfg.CrossingEdge;
            _macPortal = (cfg.MacPortal ?? EdgePortal.DefaultMac).Clone();
            _pixelEnabled = cfg.PixelEnabled;
            _pixelEdge = cfg.PixelEdge;
            _pixelPortal = (cfg.PixelPortal ?? EdgePortal.DefaultPixel).Clone();
            _pollingRateHz = cfg.PollingRateHz;
            _pollingRateHzVolatile = cfg.PollingRateHz;
            _sensitivity = cfg.Sensitivity;
            Volatile.Write(ref _sensitivityVolatile, cfg.Sensitivity);
            _barrierMs = cfg.BarrierMs;
            _clipboardSync = cfg.ClipboardSync;
            _lockToCurrent = cfg.LockToCurrent;
            _bindings = (cfg.Bindings ?? KeyBindingsConfig.Preset(WinBindingPreset.WinToMacSmart)).Clone();
            _canHostVolatile = _enabled && (_role == WarpRole.Host || _role == WarpRole.Dual) && !_clientControlled;
        }

        bool canHost = cfg.Enabled && (cfg.Role == WarpRole.Host || cfg.Role == WarpRole.Dual);
        bool canClient = cfg.Enabled && (cfg.Role == WarpRole.Client || cfg.Role == WarpRole.Dual);

        if ((!canHost || (wasTarget == RemoteTarget.Pixel && !cfg.PixelEnabled)) && wasCtrl)
            ForceReleaseToLocal();
        if (!canClient && wasClient)
        {
            // Paused or switched to Host while controlled: hand control back so the host stops
            // capturing instead of sending input that is now ignored (COR-1).
            HandleClientReleaseAll();
            _udp.SendLeave(RemoteTarget.Mac, clientEdge, 32768);
        }

        EnsureHooksMatchState();
    }

    private void EnsureHooksMatchState()
    {
        bool needHooks;
        lock (_lock)
        {
            bool canHost = _enabled && (_role == WarpRole.Host || _role == WarpRole.Dual);
            needHooks = canHost || _inspectMode;
        }
        if (needHooks) EnsureHostHooksIfNeeded();
        else StopHostHooks();
    }

    public void JumpToRemoteNow(RemoteTarget target = RemoteTarget.Mac)
    {
        if (!_udp.IsPeerAlive(target) || !_udp.PeerAcceptsControl(target)) return;
        CrossingEdge edge;
        lock (_lock)
        {
            bool canHost = _enabled && (_role == WarpRole.Host || _role == WarpRole.Dual);
            if (!canHost || _controllingRemote || _clientControlled) return;
            if (target == RemoteTarget.Pixel)
            {
                if (!_pixelEnabled) return;
                edge = _pixelEdge.ToCrossingEdge() ?? _edge.Opposite();
            }
            else
            {
                edge = _edge;
            }
        }
        if (AnyMouseButtonDown())
        {
            // Parking the cursor mid-drag would drag the window along and strand the button (COR-9).
            SystemHelpers.Log($"[host] jump to {target.Label()} skipped: a mouse button is held");
            return;
        }
        EnterRemote(target, edge, 32768);
    }

    public void ForceReleaseToLocal((int X, int Y)? restorePoint = null)
    {
        bool wasCtrl;
        bool wasClient;
        RemoteTarget wasTarget;
        bool emitZeroHz = false;
        List<HeldKeyTracker.OwedKeyUp> owedUps;
        lock (_lock)
        {
            wasCtrl = _controllingRemote;
            wasTarget = _activeRemoteTarget;
            wasClient = _clientControlled;
            _controllingRemote = false;
            _controllingRemoteVolatile = false;
            _awaitingEnterAck = false;
            _accumDx = 0;
            _accumDy = 0;
            _flushScheduled = false;
            _edgeHoverStartNs = 0;
            _edgePushAccum = 0;
            _edgeHoverActiveVolatile = false;
            _releasedLocalNs = WkmProto.MonotonicNowNs();
            if (wasCtrl) _hostSessionEndNs = _releasedLocalNs;
            _heldHostHid.Clear();
            _activeMouseComboKeys.Clear();
            owedUps = _heldLocalKeys.TakeOwed();
            Interlocked.Exchange(ref _packetsSentThisSec, 0);
            if (wasCtrl && _lastEmittedHz != 0)
            {
                _lastEmittedHz = 0;
                emitZeroHz = true;
            }
        }

        SetHighResTimer(false);
        ReleaseOwedLocalKeys(owedUps);

        if (wasCtrl)
        {
            HideCursorCloak();
            _udp.SendReleaseAll(wasTarget);
            if (restorePoint.HasValue)
            {
                SetCursorPos(restorePoint.Value.X, restorePoint.Value.Y);
            }
            else
            {
                // Restore cleanly to primary display center if parked at off-screen corner
                var main = MainDisplayMetrics();
                SetCursorPos((int)main.MidX, (int)main.MidY);
            }
            if (emitZeroHz) PacketStatsUpdated?.Invoke(0);
            ControllingRemoteChanged?.Invoke(false, wasTarget);
        }
        if (wasClient)
        {
            HandleClientReleaseAll();
        }
    }

    private void HandlePeerRestarted(RemoteTarget target)
    {
        bool releaseHost = false;
        bool releaseClient = false;
        lock (_lock)
        {
            if (_controllingRemote && _activeRemoteTarget == target) releaseHost = true;
            if (target == RemoteTarget.Mac && _clientControlled) releaseClient = true;
        }
        if (releaseHost) ForceReleaseToLocal();
        if (releaseClient) HandleClientReleaseAll();
    }

    private void SafetyTick()
    {
        bool ctrl, cli, needBoundsRefresh;
        RemoteTarget ctrlTarget;
        int? hzOut = null;
        ulong now = WkmProto.MonotonicNowNs();

        lock (_lock)
        {
            ctrl = _controllingRemote;
            ctrlTarget = _activeRemoteTarget;
            cli = _clientControlled;
            ulong refreshIntervalNs = (ctrl || cli) ? 5_000_000_000UL : 30_000_000_000UL;
            needBoundsRefresh = (now - _lastBoundsRefreshNs >= refreshIntervalNs);
            if (now - _lastStatTick >= 1_000_000_000UL)
            {
                int cur = Interlocked.Exchange(ref _packetsSentThisSec, 0);
                _lastStatTick = now;
                if (cur != _lastEmittedHz)
                {
                    _lastEmittedHz = cur;
                    hzOut = cur;
                }
            }
        }

        if (hzOut.HasValue) PacketStatsUpdated?.Invoke(hzOut.Value);
        if (needBoundsRefresh) RefreshCachedDisplays();

        if (ctrl)
        {
            var sinceRx = _udp.TimeSinceLastPeerRx(ctrlTarget);
            if (!_udp.IsPeerAlive(ctrlTarget) || sinceRx.TotalMilliseconds > 2500)
            {
                SystemHelpers.Log($"[safety] {ctrlTarget.Label()} heartbeat timeout while controlling — auto-releasing to this PC");
                ForceReleaseToLocal();
            }
            else if (now - Volatile.Read(ref _lastHookRearmNs) >= 500_000_000UL)
            {
                // Keep WarpKM at the head of Windows' LIFO WH_KEYBOARD_LL/WH_MOUSE_LL chain while
                // routing to a remote peer so background hotkey tools with watchdog re-armers (e.g. Hex)
                // cannot jump ahead and hijack or swallow keys intended for macOS/Pixel.
                RequestHostHookRearm();
            }
        }
        if (cli)
        {
            var sinceMacRx = _udp.TimeSinceLastPeerRx(RemoteTarget.Mac);
            if (sinceMacRx.TotalMilliseconds > 2500)
            {
                SystemHelpers.Log("[safety] Remote host heartbeat timeout while controlled — releasing all injected inputs");
                CrossingEdge rEdge;
                lock (_lock) rEdge = _clientReturnEdge;
                HandleClientReleaseAll();
                // Tell the host, in case only its packets to us are lost, so it stops capturing too.
                _udp.SendLeave(RemoteTarget.Mac, rEdge, 32768);
            }
        }
    }

    // MARK: - Host Mode (PC -> Mac or Pixel)

    private void EnterRemote(RemoteTarget target, CrossingEdge edge, ushort normPos)
    {
        var main = MainDisplayMetrics();
        int parkX = (int)main.MidX;
        int parkY = (int)main.MidY;
        if (_rawInputRegistered)
        {
            // Raw Input supplies the deltas, so the cursor can sit near a corner where its arrow is
            // mostly off-screen. Use the primary work area, a few pixels in: the exact corner pixel
            // raises an auto-hidden taskbar and can trigger Show-desktop peek (COR-40).
            var work = MonitorMetricsHelper.WorkAreaNear(parkX, parkY)
                ?? (main.MinX, main.MinY, main.MaxX, main.MaxY);
            (parkX, parkY) = MonitorMetricsHelper.CursorParkPoint(work.Item1, work.Item2, work.Item3, work.Item4, CursorParkInset);
        }
        bool syncClip;
        bool needAck = _udp.PeerAcksEnter(target);
        ulong generation;
        // Keys held right now lose their key-up to the capture hook; remember them (COR-9).
        var downVks = SnapshotLocalDownVks();

        // Pre-warp BEFORE activating capture so SetCursorPos never injects a synthetic jump delta
        SetCursorPos(parkX, parkY);

        lock (_lock)
        {
            if (_controllingRemote || _clientControlled) return;
            _controllingRemote = true;
            _controllingRemoteVolatile = true;
            generation = ++_enterGeneration;
            _awaitingEnterAck = needAck;
            _activeRemoteTarget = target;
            _activeRemoteTargetVolatile = (int)target;
            _activeRemoteEdge = edge;
            _anchorX = parkX;
            _anchorY = parkY;
            _accumDx = 0;
            _accumDy = 0;
            _flushScheduled = false;
            _lastMouseSendNs = 0;
            _edgeHoverStartNs = 0;
            _edgePushAccum = 0;
            _edgeHoverActiveVolatile = false;
            _nearOuterEdgeVolatile = false;
            _enteredRemoteNs = WkmProto.MonotonicNowNs();
            _heldHostHid.Clear();
            _activeMouseComboKeys.Clear();
            _heldLocalKeys.Begin(downVks);
            syncClip = _clipboardSync;
        }

        SetHighResTimer(true);
        ShowCursorCloak(parkX, parkY);
        // Immediately re-arm our LL hooks to the head of Windows' LIFO hook chain so apps that
        // re-armed their own hooks on prior foreground switches (e.g. Windows Hex) cannot steal keys.
        RequestHostHookRearm();
        _udp.SetActiveControlTarget(target);
        _udp.SendEnter(target, edge, normPos);
        SystemHelpers.Log($"[host] ENTER -> {target.Label()} edge={edge} norm={normPos}");
        if (needAck)
        {
            _ = Task.Delay(EnterAckTimeoutMs).ContinueWith(
                _ => CheckEnterAck(generation, target, normPos), TaskScheduler.Default);
        }

        if (syncClip) PushLocalClipboardAsync(target);
        ControllingRemoteChanged?.Invoke(true, target);
    }

    private void ShowCursorCloak(int x, int y)
    {
        uint tid;
        lock (_lock)
        {
            tid = _hookThreadId;
            _cloakX = x;
            _cloakY = y;
        }
        if (tid != 0) PostThreadMessageW(tid, WM_WARPKM_CURSOR_CLOAK, (IntPtr)1, IntPtr.Zero);
    }

    private void HideCursorCloak()
    {
        uint tid;
        lock (_lock) tid = _hookThreadId;
        if (tid != 0) PostThreadMessageW(tid, WM_WARPKM_CURSOR_CLOAK, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Hook thread: creates the cursor cloak window (hidden until capture starts).</summary>
    private bool CreateCursorCloak(IntPtr hInst)
    {
        _cloakWndProcDelegate = CursorCloakWndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_cloakWndProcDelegate),
            hInstance = hInst,
            lpszClassName = CloakClassName
        };
        if (RegisterClassExW(ref wc) == 0) return false;
        _cloakHwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED,
            CloakClassName, "", WS_POPUP, 0, 0, CloakSize, CloakSize, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
        if (_cloakHwnd == IntPtr.Zero)
        {
            UnregisterClassW(CloakClassName, hInst);
            return false;
        }
        // Alpha 1/255: invisible, but unlike alpha 0 it still receives hit tests and WM_SETCURSOR.
        SetLayeredWindowAttributes(_cloakHwnd, 0, 1, LWA_ALPHA);
        return true;
    }

    /// <summary>Hook thread: shows the cloak under (x, y) or hides it.</summary>
    private void ApplyCursorCloak(bool show)
    {
        if (_cloakHwnd == IntPtr.Zero) return;
        if (show && _controllingRemoteVolatile)
        {
            int x, y;
            lock (_lock) { x = _cloakX; y = _cloakY; }
            SetWindowPos(_cloakHwnd, HWND_TOPMOST, x - CloakSize / 2, y - CloakSize / 2, CloakSize, CloakSize,
                SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        else
        {
            SetWindowPos(_cloakHwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_HIDEWINDOW);
        }
    }

    private IntPtr CursorCloakWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_SETCURSOR:
                SetCursor(IntPtr.Zero);
                return (IntPtr)1;
            case WM_MOUSEACTIVATE:
                return (IntPtr)MA_NOACTIVATE;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void RequestHostHookRearm()
    {
        uint tid;
        lock (_lock)
        {
            tid = _hookThreadId;
            if (tid == 0) return;
        }
        Volatile.Write(ref _lastHookRearmNs, WkmProto.MonotonicNowNs());
        PostThreadMessageW(tid, WM_WARPKM_REARM_HOOKS, IntPtr.Zero, IntPtr.Zero);
    }

    private void HandleRemoteLeave(RemoteTarget fromTarget, CrossingEdge remoteEdge, ushort normPos)
    {
        ReleaseFromRemote(fromTarget, normPos, bypassBounceGuard: false, "LEAVE");
    }

    private void ReleaseFromRemote(RemoteTarget fromTarget, ushort normPos, bool bypassBounceGuard, string reason)
    {
        CrossingEdge hostEdge;
        EdgePortal portal;
        lock (_lock)
        {
            if (!_controllingRemote || _activeRemoteTarget != fromTarget) return;
            if (!bypassBounceGuard && WkmProto.MonotonicNowNs() - _enteredRemoteNs < 80_000_000UL) return;
            hostEdge = _activeRemoteEdge;
            portal = fromTarget == RemoteTarget.Pixel ? _pixelPortal : _macPortal;
        }

        var d = OuterDisplayMetrics(hostEdge);
        double hostFrac = portal.RemoteToHostFrac(normPos);
        var (rx, ry) = DisplayEdgePoint(d, hostEdge, hostFrac, 20);
        SystemHelpers.Log($"[host] {reason} from {fromTarget.Label()} back to this PC pos=({rx},{ry}) frac={hostFrac:0.00}");
        ForceReleaseToLocal((rx, ry));
    }

    private void FlushPendingMouseDelta()
    {
        short ix, iy;
        lock (_lock)
        {
            _flushScheduled = false;
            if (!_controllingRemote)
            {
                _accumDx = 0;
                _accumDy = 0;
                return;
            }
            ix = ClampInt16((int)Math.Truncate(_accumDx));
            iy = ClampInt16((int)Math.Truncate(_accumDy));
            if (ix == 0 && iy == 0) return;
            _accumDx -= ix;
            _accumDy -= iy;
            _lastMouseSendNs = WkmProto.MonotonicNowNs();
            Interlocked.Increment(ref _packetsSentThisSec);
        }
        _udp.SendMouseRel(ix, iy);
    }

    private void DispatchHostMouseSlot(WinMouseButtonSlot slot, bool isDown, RemoteTarget target, KeyBindingsConfig bindings)
    {
        // When controlling Pixel (Android), forward native Middle/X1(Back)/X2(Forward) buttons directly
        if (target == RemoteTarget.Pixel)
        {
            byte nativeBtn = slot switch
            {
                WinMouseButtonSlot.Middle => WkmProto.BtnMiddle,
                WinMouseButtonSlot.Side1 => WkmProto.BtnX1,
                WinMouseButtonSlot.Side2 => WkmProto.BtnX2,
                _ => WkmProto.BtnMiddle
            };
            _udp.SendMouseBtn(nativeBtn, isDown);
            return;
        }

        var act = bindings.GetAction(slot);
        var btn = act.NativeMouseBtn();
        if (btn.HasValue)
        {
            _udp.SendMouseBtn(btn.Value, isDown);
            return;
        }

        var combo = act.KeyComboHid();
        if (combo != null && combo.Length > 0)
        {
            if (isDown)
            {
                lock (_lock) _activeMouseComboKeys[slot] = combo;
                foreach (var h in combo) _udp.SendKey(h, true);
            }
            else
            {
                ushort[]? toRelease;
                lock (_lock)
                {
                    if (!_activeMouseComboKeys.Remove(slot, out toRelease))
                        toRelease = combo;
                }
                for (int i = toRelease.Length - 1; i >= 0; i--)
                    _udp.SendKey(toRelease[i], false);
            }
        }
    }

    private void EmitInspectedAsync(InspectedInputEvent ev)
    {
        var handler = InputInspected;
        if (handler == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { handler(ev); } catch { }
        });
    }

    private void EnsureHostHooksIfNeeded()
    {
        lock (_lock)
        {
            if (_hooksRunning) return;
            _hooksRunning = true;
        }

        _hookThread = new Thread(HookThreadMain)
        {
            Name = "WarpKM-Win32Hooks",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
    }

    private void StopHostHooks()
    {
        uint tid;
        List<HeldKeyTracker.OwedKeyUp> owedUps;
        lock (_lock)
        {
            tid = _hookThreadId;
            _controllingRemote = false;
            _controllingRemoteVolatile = false;
            owedUps = _heldLocalKeys.TakeOwed();
        }
        if (tid != 0) PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { _hookThread?.Join(500); } catch { }
        SetHighResTimer(false);
        ReleaseOwedLocalKeys(owedUps);
        lock (_lock)
        {
            _hooksRunning = false;
            _hookThreadId = 0;
        }
    }

    private void HookThreadMain()
    {
        uint tid = GetCurrentThreadId();
        lock (_lock) _hookThreadId = tid;

        _mouseProcDelegate = MouseHookCallback;
        _kbdProcDelegate = KeyboardHookCallback;
        _rawWndProcDelegate = RawInputWndProc;

        const string rawClassName = "WarpKM_RawInputSink_v1";
        IntPtr hInst = GetModuleHandleW(null);
        bool classRegistered = false;
        _rawHwnd = IntPtr.Zero;
        _rawInputRegistered = false;

        try
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_rawWndProcDelegate),
                hInstance = hInst,
                lpszClassName = rawClassName
            };
            ushort atom = RegisterClassExW(ref wc);
            classRegistered = atom != 0;
            if (classRegistered)
            {
                _rawHwnd = CreateWindowExW(0, rawClassName, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
                if (_rawHwnd != IntPtr.Zero)
                {
                    var rid = new RAWINPUTDEVICE
                    {
                        usUsagePage = 0x01,
                        usUsage = 0x02,
                        dwFlags = RIDEV_INPUTSINK,
                        hwndTarget = _rawHwnd
                    };
                    _rawInputRegistered = RegisterRawInputDevices(ref rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
                }
            }
        }
        catch (Exception ex)
        {
            SystemHelpers.Log($"[host] Raw Input init warning: {ex.Message}");
            _rawInputRegistered = false;
        }

        bool cloakCreated = false;
        try { cloakCreated = CreateCursorCloak(hInst); }
        catch (Exception ex) { SystemHelpers.Log($"[host] cursor cloak init warning: {ex.Message}"); }

        IntPtr hMouse = SetWindowsHookExW(WH_MOUSE_LL, _mouseProcDelegate, IntPtr.Zero, 0);
        IntPtr hKbd = SetWindowsHookExW(WH_KEYBOARD_LL, _kbdProcDelegate, IntPtr.Zero, 0);
        SystemHelpers.Log($"[host] Win32 LL hooks installed (mouse={hMouse != IntPtr.Zero} kbd={hKbd != IntPtr.Zero} rawInput={_rawInputRegistered})");

        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.hwnd == IntPtr.Zero && msg.message == WM_WARPKM_CURSOR_CLOAK)
            {
                ApplyCursorCloak(msg.wParam != IntPtr.Zero);
                continue;
            }
            if (msg.hwnd == IntPtr.Zero && msg.message == WM_WARPKM_REARM_HOOKS)
            {
                if (_controllingRemoteVolatile)
                {
                    // Install fresh hooks BEFORE unhooking the previous handles -> 0us unhooked gap.
                    // Because _controllingRemoteVolatile is true, new hooks swallow events (return 1)
                    // before the old handles could ever be reached.
                    IntPtr newKbd = SetWindowsHookExW(WH_KEYBOARD_LL, _kbdProcDelegate, IntPtr.Zero, 0);
                    if (newKbd != IntPtr.Zero)
                    {
                        if (hKbd != IntPtr.Zero) UnhookWindowsHookEx(hKbd);
                        hKbd = newKbd;
                    }
                    IntPtr newMouse = SetWindowsHookExW(WH_MOUSE_LL, _mouseProcDelegate, IntPtr.Zero, 0);
                    if (newMouse != IntPtr.Zero)
                    {
                        if (hMouse != IntPtr.Zero) UnhookWindowsHookEx(hMouse);
                        hMouse = newMouse;
                    }
                }
                continue;
            }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (hMouse != IntPtr.Zero) UnhookWindowsHookEx(hMouse);
        if (hKbd != IntPtr.Zero) UnhookWindowsHookEx(hKbd);

        if (_rawInputRegistered)
        {
            var removeRid = new RAWINPUTDEVICE
            {
                usUsagePage = 0x01,
                usUsage = 0x02,
                dwFlags = RIDEV_REMOVE,
                hwndTarget = IntPtr.Zero
            };
            RegisterRawInputDevices(ref removeRid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            _rawInputRegistered = false;
        }
        if (_rawHwnd != IntPtr.Zero)
        {
            DestroyWindow(_rawHwnd);
            _rawHwnd = IntPtr.Zero;
        }
        if (classRegistered) UnregisterClassW(rawClassName, hInst);
        if (cloakCreated)
        {
            DestroyWindow(_cloakHwnd);
            _cloakHwnd = IntPtr.Zero;
            UnregisterClassW(CloakClassName, hInst);
        }

        lock (_lock)
        {
            _hooksRunning = false;
            _controllingRemote = false;
            _controllingRemoteVolatile = false;
            _hookThreadId = 0;
        }
    }

    private unsafe IntPtr RawInputWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_INPUT && (_controllingRemoteVolatile || _nearOuterEdgeVolatile))
        {
            byte* buf = stackalloc byte[128];
            uint cbSize = 128;
            uint res = GetRawInputData(lParam, RID_INPUT, (IntPtr)buf, ref cbSize, (uint)sizeof(RAWINPUTHEADER));
            if (res != uint.MaxValue && res >= (uint)sizeof(RAWINPUT))
            {
                var raw = *(RAWINPUT*)buf;
                if (raw.Header.dwType == RIM_TYPEMOUSE
                    && raw.Header.hDevice != IntPtr.Zero
                    && (raw.Mouse.usFlags & MOUSE_MOVE_ABSOLUTE) == 0)
                {
                    int rawDx = raw.Mouse.lLastX;
                    int rawDy = raw.Mouse.lLastY;
                    if (_controllingRemoteVolatile)
                    {
                        if (rawDx != 0 || rawDy != 0)
                        {
                            ProcessHostMouseDelta(
                                rawDx,
                                rawDy,
                                _pollingRateHzVolatile,
                                Volatile.Read(ref _sensitivityVolatile),
                                (RemoteTarget)_activeRemoteTargetVolatile,
                                WkmProto.MonotonicNowNs());
                        }
                        return IntPtr.Zero;
                    }
                    if (_nearOuterEdgeVolatile)
                    {
                        if (rawDx < 0) _rawOutwardLeft += -rawDx;
                        else if (rawDx > 0) _rawOutwardRight += rawDx;
                        if (rawDy < 0) _rawOutwardUp += -rawDy;
                        else if (rawDy > 0) _rawOutwardDown += rawDy;
                    }
                }
            }
            if (_controllingRemoteVolatile) return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ProcessHostMouseDelta(int rawDx, int rawDy, int rateHz, double sens, RemoteTarget target, ulong nowMove)
    {
        double dx = rawDx * sens;
        double dy = rawDy * sens;
        if (dx == 0 && dy == 0) return;

        // Keep true uncoalesced Raw on USB4/TB4 wired links; over Wi-Fi/Tailscale, coalesce
        // 8K mouse reports (500Hz Mac / 250Hz Pixel) to eliminate A-MPDU burst jitter & UHID stalls.
        int effectiveHz;
        if (rateHz <= 0)
        {
            effectiveHz = _udp.IsActiveControlTargetWired() ? 0 : (target == RemoteTarget.Pixel ? 250 : 500);
        }
        else if (target == RemoteTarget.Pixel && rateHz > 500)
        {
            effectiveHz = 500;
        }
        else
        {
            effectiveHz = rateHz;
        }

        if (effectiveHz <= 0)
        {
            short ix = ClampInt16((int)Math.Round(dx));
            short iy = ClampInt16((int)Math.Round(dy));
            if (ix != 0 || iy != 0)
            {
                Interlocked.Increment(ref _packetsSentThisSec);
                _udp.SendMouseRel(ix, iy);
            }
        }
        else
        {
            ulong intervalNs = (ulong)(1_000_000_000 / Math.Max(100, effectiveHz));
            (short ix, short iy)? sendNow = null;
            int? scheduleMs = null;

            lock (_lock)
            {
                if (!_controllingRemote) return;
                _accumDx += dx;
                _accumDy += dy;
                ulong elapsed = nowMove - _lastMouseSendNs;
                if (elapsed >= intervalNs)
                {
                    short ix = ClampInt16((int)Math.Truncate(_accumDx));
                    short iy = ClampInt16((int)Math.Truncate(_accumDy));
                    if (ix != 0 || iy != 0)
                    {
                        _accumDx -= ix;
                        _accumDy -= iy;
                        _lastMouseSendNs = nowMove;
                        Interlocked.Increment(ref _packetsSentThisSec);
                        sendNow = (ix, iy);
                    }
                }
                else if (!_flushScheduled)
                {
                    _flushScheduled = true;
                    scheduleMs = Math.Max(1, (int)((intervalNs - elapsed) / 1_000_000UL));
                }
            }

            if (sendNow.HasValue)
            {
                _udp.SendMouseRel(sendNow.Value.ix, sendNow.Value.iy);
            }
            else if (scheduleMs.HasValue)
            {
                _oneShotFlushTimer?.Change(scheduleMs.Value, Timeout.Infinite);
            }
        }
    }

    private (bool Hit, double Push, ushort Norm) CheckHostEdge(POINT pt, int prevX, int prevY, bool hasPrev, CrossingEdge edge, EdgePortal portal, HostDisplayMetrics union)
    {
        switch (edge)
        {
            case CrossingEdge.Left:
                if (pt.X <= union.MinX)
                {
                    int rawPush = _rawOutwardLeft;
                    _rawOutwardLeft = 0;
                    int overshoot = union.MinX - pt.X;
                    int approach = (hasPrev && pt.X < prevX) ? (prevX - pt.X) : 0;
                    int outward = Math.Max(overshoot, Math.Max(approach, rawPush));
                    if (outward > 0)
                    {
                        var d = DisplayContaining(pt.X, pt.Y);
                        if (Math.Abs(d.MinX - union.MinX) <= 2)
                        {
                            double hostFrac = Math.Clamp((pt.Y - d.MinY) / Math.Max(1.0, d.H - 1.0), 0.0, 1.0);
                            if (portal.Contains(hostFrac))
                                return (true, outward, portal.HostToRemoteNormU16(hostFrac));
                        }
                    }
                }
                break;

            case CrossingEdge.Right:
                if (pt.X >= union.MaxX - 1)
                {
                    int rawPush = _rawOutwardRight;
                    _rawOutwardRight = 0;
                    int overshoot = pt.X - (union.MaxX - 1);
                    int approach = (hasPrev && pt.X > prevX) ? (pt.X - prevX) : 0;
                    int outward = Math.Max(overshoot, Math.Max(approach, rawPush));
                    if (outward > 0)
                    {
                        var d = DisplayContaining(pt.X, pt.Y);
                        if (Math.Abs(d.MaxX - union.MaxX) <= 2)
                        {
                            double hostFrac = Math.Clamp((pt.Y - d.MinY) / Math.Max(1.0, d.H - 1.0), 0.0, 1.0);
                            if (portal.Contains(hostFrac))
                                return (true, outward, portal.HostToRemoteNormU16(hostFrac));
                        }
                    }
                }
                break;

            case CrossingEdge.Top:
                if (pt.Y <= union.MinY)
                {
                    int rawPush = _rawOutwardUp;
                    _rawOutwardUp = 0;
                    int overshoot = union.MinY - pt.Y;
                    int approach = (hasPrev && pt.Y < prevY) ? (prevY - pt.Y) : 0;
                    int outward = Math.Max(overshoot, Math.Max(approach, rawPush));
                    if (outward > 0)
                    {
                        var d = DisplayContaining(pt.X, pt.Y);
                        if (Math.Abs(d.MinY - union.MinY) <= 2)
                        {
                            double hostFrac = Math.Clamp((pt.X - d.MinX) / Math.Max(1.0, d.W - 1.0), 0.0, 1.0);
                            if (portal.Contains(hostFrac))
                                return (true, outward, portal.HostToRemoteNormU16(hostFrac));
                        }
                    }
                }
                break;

            case CrossingEdge.Bottom:
                if (pt.Y >= union.MaxY - 1)
                {
                    int rawPush = _rawOutwardDown;
                    _rawOutwardDown = 0;
                    int overshoot = pt.Y - (union.MaxY - 1);
                    int approach = (hasPrev && pt.Y > prevY) ? (pt.Y - prevY) : 0;
                    int outward = Math.Max(overshoot, Math.Max(approach, rawPush));
                    if (outward > 0)
                    {
                        var d = DisplayContaining(pt.X, pt.Y);
                        if (Math.Abs(d.MaxY - union.MaxY) <= 2)
                        {
                            double hostFrac = Math.Clamp((pt.X - d.MinX) / Math.Max(1.0, d.W - 1.0), 0.0, 1.0);
                            if (portal.Contains(hostFrac))
                                return (true, outward, portal.HostToRemoteNormU16(hostFrac));
                        }
                    }
                }
                break;
        }
        return (false, 0.0, 32768);
    }

    private unsafe IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            MSLLHOOKSTRUCT info = *(MSLLHOOKSTRUCT*)lParam;
            if ((info.Flags & LLMHF_INJECTED) == 0)
            {
                uint msg = (uint)wParam.ToInt64();
                int prevX = _lastHookPtX;
                int prevY = _lastHookPtY;
                bool hasPrev = _hasLastHookPt;

                // Lock-free, zero-allocation fast-paths for 8000 Hz mice
                if (_controllingRemoteVolatile)
                {
                    if (msg == WM_MOUSEMOVE && _rawInputRegistered)
                        return (IntPtr)1;
                }
                else
                {
                    if (msg == WM_MOUSEMOVE)
                    {
                        _lastHookPtX = info.Pt.X;
                        _lastHookPtY = info.Pt.Y;
                        _hasLastHookPt = true;
                        if (!_canHostVolatile)
                        {
                            _nearOuterEdgeVolatile = false;
                            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                        }
                        bool nearOuter = info.Pt.X <= _unionMinX || info.Pt.X >= _unionMaxX - 1
                                      || info.Pt.Y <= _unionMinY || info.Pt.Y >= _unionMaxY - 1;
                        _nearOuterEdgeVolatile = nearOuter;
                        if (!nearOuter)
                        {
                            _rawOutwardLeft = _rawOutwardRight = _rawOutwardUp = _rawOutwardDown = 0;
                            if (!_edgeHoverActiveVolatile)
                                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                        }
                    }
                    else if (!_inspectModeVolatile)
                    {
                        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                    }
                }

                bool enabled, capturing, cliCtrl, inspect, pxEnabled;
                WarpRole role;
                CrossingEdge macEdge;
                EdgePortal macPortal, pxPortal;
                CrossingEdge? pxEdge;
                RemoteTarget activeTarget;
                int ax, ay, rateHz, barrier;
                double sens;
                ulong relNs, entNs;
                KeyBindingsConfig bindings;

                bool lockEdge;
                lock (_lock)
                {
                    enabled = _enabled;
                    role = _role;
                    capturing = _controllingRemote;
                    activeTarget = _activeRemoteTarget;
                    cliCtrl = _clientControlled;
                    inspect = _inspectMode;
                    lockEdge = _lockToCurrent;
                    macEdge = _edge;
                    macPortal = _macPortal;
                    pxEnabled = _pixelEnabled;
                    pxEdge = _pixelEdge.ToCrossingEdge();
                    pxPortal = _pixelPortal;
                    ax = _anchorX;
                    ay = _anchorY;
                    rateHz = _pollingRateHz;
                    sens = _sensitivity;
                    barrier = _barrierMs;
                    relNs = _releasedLocalNs;
                    entNs = _enteredRemoteNs;
                    bindings = _bindings;
                }

                // Passive Live Input Inspector (never swallows events when local)
                if (!capturing && inspect)
                {
                    if (msg == WM_MBUTTONDOWN)
                    {
                        EmitInspectedAsync(bindings.DescribeWinMouseMapping(WinMouseButtonSlot.Middle));
                    }
                    else if (msg == WM_XBUTTONDOWN)
                    {
                        ushort xbtn = (ushort)(info.MouseData >> 16);
                        var slot = xbtn == XBUTTON1 ? WinMouseButtonSlot.Side1 : WinMouseButtonSlot.Side2;
                        EmitInspectedAsync(bindings.DescribeWinMouseMapping(slot));
                    }
                }

                bool canHost = enabled && (role == WarpRole.Host || role == WarpRole.Dual) && !cliCtrl;
                if (canHost)
                {
                    if (!capturing && !lockEdge && msg == WM_MOUSEMOVE)
                    {
                        ulong now = WkmProto.MonotonicNowNs();
                        if (now - relNs >= 250_000_000UL)
                        {
                            var union = GetCachedUnion();
                            // Fast-path: pointer away from outer screen edges -> skip portal math
                            bool nearAnyEdge = info.Pt.X <= union.MinX || info.Pt.X >= union.MaxX - 1
                                            || info.Pt.Y <= union.MinY || info.Pt.Y >= union.MaxY - 1;
                            // Never cross mid-drag: the button-up would be swallowed by capture and
                            // parking the cursor would drag the window along (COR-9).
                            if (nearAnyEdge && !AnyMouseButtonDown())
                            {
                                RemoteTarget? matchedTarget = null;
                                CrossingEdge matchedEdge = macEdge;
                                double pushAmt = 0;
                                ushort norm = 32768;

                                // Cross only to a peer that is alive and says it takes control (COR-1).
                                var macCheck = CheckHostEdge(info.Pt, prevX, prevY, hasPrev, macEdge, macPortal, union);
                                if (macCheck.Hit && _udp.IsPeerAlive(RemoteTarget.Mac) && _udp.PeerAcceptsControl(RemoteTarget.Mac))
                                {
                                    matchedTarget = RemoteTarget.Mac;
                                    matchedEdge = macEdge;
                                    pushAmt = macCheck.Push;
                                    norm = macCheck.Norm;
                                }
                                else if (pxEnabled && pxEdge.HasValue)
                                {
                                    var pxCheck = CheckHostEdge(info.Pt, prevX, prevY, hasPrev, pxEdge.Value, pxPortal, union);
                                    if (pxCheck.Hit && _udp.IsPeerAlive(RemoteTarget.Pixel) && _udp.PeerAcceptsControl(RemoteTarget.Pixel))
                                    {
                                        matchedTarget = RemoteTarget.Pixel;
                                        matchedEdge = pxEdge.Value;
                                        pushAmt = pxCheck.Push;
                                        norm = pxCheck.Norm;
                                    }
                                }

                                if (matchedTarget.HasValue)
                                {
                                    bool crossed = false;
                                    lock (_lock)
                                    {
                                        if (_pendingEdgeTarget != matchedTarget.Value)
                                        {
                                            _pendingEdgeTarget = matchedTarget.Value;
                                            _edgeHoverStartNs = 0;
                                            _edgePushAccum = 0;
                                        }
                                        if (barrier <= 0)
                                        {
                                            _edgePushAccum += pushAmt;
                                            _edgeHoverActiveVolatile = true;
                                            if (_edgePushAccum >= 10.0) { crossed = true; _edgePushAccum = 0; _edgeHoverActiveVolatile = false; }
                                        }
                                        else
                                        {
                                            if (_edgeHoverStartNs == 0) _edgeHoverStartNs = now;
                                            _edgePushAccum += pushAmt;
                                            _edgeHoverActiveVolatile = true;
                                            int elapsedMs = (int)((now - _edgeHoverStartNs) / 1_000_000UL);
                                            if (elapsedMs >= barrier && _edgePushAccum >= 4.0)
                                            {
                                                crossed = true;
                                                _edgeHoverStartNs = 0;
                                                _edgePushAccum = 0;
                                                _edgeHoverActiveVolatile = false;
                                            }
                                        }
                                    }
                                    if (crossed)
                                    {
                                        _rawOutwardLeft = _rawOutwardRight = _rawOutwardUp = _rawOutwardDown = 0;
                                        EnterRemote(matchedTarget.Value, matchedEdge, norm);
                                        return (IntPtr)1;
                                    }
                                }
                                else if (_edgeHoverActiveVolatile)
                                {
                                    lock (_lock)
                                    {
                                        _edgeHoverStartNs = 0;
                                        _edgePushAccum = 0;
                                        _edgeHoverActiveVolatile = false;
                                    }
                                }
                            }
                            else if (_edgeHoverActiveVolatile)
                            {
                                lock (_lock)
                                {
                                    _edgeHoverStartNs = 0;
                                    _edgePushAccum = 0;
                                    _edgeHoverActiveVolatile = false;
                                }
                            }
                        }
                    }
                    else if (capturing)
                    {
                        switch (msg)
                        {
                            case WM_MOUSEMOVE:
                                if (_rawInputRegistered) return (IntPtr)1;

                                int rawDx = info.Pt.X - ax;
                                int rawDy = info.Pt.Y - ay;
                                ulong nowMove = WkmProto.MonotonicNowNs();
                                if (nowMove - entNs < 35_000_000UL && (Math.Abs(rawDx) > 200 || Math.Abs(rawDy) > 200))
                                    return (IntPtr)1;

                                ProcessHostMouseDelta(rawDx, rawDy, rateHz, sens, activeTarget, nowMove);
                                return (IntPtr)1;

                            case WM_LBUTTONDOWN: _udp.SendMouseBtn(WkmProto.BtnLeft, true); return (IntPtr)1;
                            case WM_LBUTTONUP: _udp.SendMouseBtn(WkmProto.BtnLeft, false); return (IntPtr)1;
                            case WM_RBUTTONDOWN: _udp.SendMouseBtn(WkmProto.BtnRight, true); return (IntPtr)1;
                            case WM_RBUTTONUP: _udp.SendMouseBtn(WkmProto.BtnRight, false); return (IntPtr)1;
                            case WM_MBUTTONDOWN:
                                DispatchHostMouseSlot(WinMouseButtonSlot.Middle, true, activeTarget, bindings);
                                return (IntPtr)1;
                            case WM_MBUTTONUP:
                                DispatchHostMouseSlot(WinMouseButtonSlot.Middle, false, activeTarget, bindings);
                                return (IntPtr)1;
                            case WM_XBUTTONDOWN:
                            case WM_XBUTTONUP:
                                ushort xbtn = (ushort)(info.MouseData >> 16);
                                var xslot = xbtn == XBUTTON1 ? WinMouseButtonSlot.Side1 : WinMouseButtonSlot.Side2;
                                DispatchHostMouseSlot(xslot, msg == WM_XBUTTONDOWN, activeTarget, bindings);
                                return (IntPtr)1;

                            case WM_MOUSEWHEEL:
                            {
                                short wRaw = unchecked((short)(info.MouseData >> 16));
                                if (wRaw != 0)
                                {
                                    if (wRaw % 120 == 0)
                                    {
                                        short notches = (short)(wRaw / 120);
                                        int vScale = activeTarget == RemoteTarget.Pixel ? 1 : 3;
                                        _udp.SendMouseWheel(0, ClampInt16(notches * vScale), false);
                                    }
                                    else
                                    {
                                        // Precision Touchpad / high-res smooth wheel -> continuous pixel deltas
                                        int px = (int)Math.Round(wRaw / 3.0);
                                        if (px == 0) px = wRaw > 0 ? 1 : -1;
                                        _udp.SendMouseWheel(0, ClampInt16(px), true);
                                    }
                                }
                                return (IntPtr)1;
                            }

                            case WM_MOUSEHWHEEL:
                            {
                                short hwRaw = unchecked((short)(info.MouseData >> 16));
                                if (hwRaw != 0)
                                {
                                    if (hwRaw % 120 == 0)
                                    {
                                        short hNotches = (short)(hwRaw / 120);
                                        int hScale = activeTarget == RemoteTarget.Pixel ? 1 : 3;
                                        _udp.SendMouseWheel(ClampInt16(-hNotches * hScale), 0, false);
                                    }
                                    else
                                    {
                                        int hpx = (int)Math.Round(-hwRaw / 3.0);
                                        if (hpx == 0) hpx = hwRaw > 0 ? -1 : 1;
                                        _udp.SendMouseWheel(ClampInt16(hpx), 0, true);
                                    }
                                }
                                return (IntPtr)1;
                            }
                        }
                    }
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private unsafe IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            if (!_controllingRemoteVolatile && !_inspectModeVolatile)
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);

            KBDLLHOOKSTRUCT info = *(KBDLLHOOKSTRUCT*)lParam;
            if ((info.Flags & LLKHF_INJECTED) == 0)
            {
                bool capturing, inspect;
                RemoteTarget activeTarget;
                KeyBindingsConfig bindings;
                lock (_lock)
                {
                    capturing = _controllingRemote;
                    activeTarget = _activeRemoteTarget;
                    inspect = _inspectMode;
                    bindings = _bindings;
                }

                uint msg = (uint)wParam.ToInt64();
                bool down = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                bool isExt = (info.Flags & LLKHF_EXTENDED) != 0;

                if (!capturing && inspect)
                {
                    // Deduplicate Windows key-repeat events on held modifiers/CapsLock so Inspector matches macOS
                    bool isNonRepeatMod = KeyBindingExtensions.SlotFromVk(info.VkCode, isExt).HasValue;
                    bool shouldEmit = down;
                    if (isNonRepeatMod)
                    {
                        lock (_lock)
                        {
                            if (down) shouldEmit = _inspectHeldVks.Add(info.VkCode);
                            else _inspectHeldVks.Remove(info.VkCode);
                        }
                    }
                    if (shouldEmit)
                    {
                        EmitInspectedAsync(bindings.DescribeWinKeyMapping(info.VkCode, info.ScanCode, isExt));
                    }
                }

                if (capturing)
                {
                    if (!down)
                    {
                        lock (_lock) _heldLocalKeys.OnCapturedKey(info.VkCode, (ushort)info.ScanCode, isExt, down: false);
                    }
                    bool isPhysRepeat = false;
                    // Always evaluate physical Ctrl+Alt+Win+Esc Hardware Panic Unlock regardless of bindings
                    if (WinHidKeyMap.TryWinToHid(info.VkCode, info.ScanCode, isExt, out ushort physHid))
                    {
                        bool panic = false;
                        lock (_lock)
                        {
                            if (down) isPhysRepeat = !_heldHostHid.Add(physHid);
                            else _heldHostHid.Remove(physHid);

                            if (down && !isPhysRepeat && physHid == 0x29)
                            {
                                bool hasCtrl = _heldHostHid.Contains(0xE0) || _heldHostHid.Contains(0xE4) || (GetAsyncKeyState(0x11) & 0x8000) != 0;
                                bool hasAlt = _heldHostHid.Contains(0xE2) || _heldHostHid.Contains(0xE6) || (GetAsyncKeyState(0x12) & 0x8000) != 0;
                                bool hasWin = _heldHostHid.Contains(0xE3) || _heldHostHid.Contains(0xE7) || (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0;
                                panic = hasCtrl && hasAlt && hasWin;
                            }
                        }

                        if (panic)
                        {
                            SystemHelpers.Log("[host] Panic Unlock (Ctrl+Alt+Win+Esc) triggered!");
                            ForceReleaseToLocal();
                            return (IntPtr)1;
                        }
                    }

                    // Pixel (Android) expects standard 1:1 PC/Android HID (Ctrl=Ctrl, Alt=Alt, Win=Meta);
                    // Mac uses user's customizable Win -> Mac bindings.
                    // Suppress Windows key-repeat floods on held modifiers/CapsLock so macOS receives
                    // clean single press/release transitions (required for hold/double-tap hotkeys like Hex).
                    if (activeTarget == RemoteTarget.Pixel)
                    {
                        if (WinHidKeyMap.TryWinToHid(info.VkCode, info.ScanCode, isExt, out ushort rawHid))
                        {
                            if (!(isPhysRepeat && IsNonRepeatingHid(rawHid)))
                                _udp.SendKey(rawHid, down);
                        }
                    }
                    else
                    {
                        if (bindings.TryMapWinKeyToHid(info.VkCode, info.ScanCode, isExt, out ushort wireHid))
                        {
                            if (!(isPhysRepeat && IsNonRepeatingHid(wireHid)))
                                _udp.SendKey(wireHid, down);
                        }
                    }
                    return (IntPtr)1;
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    // MARK: - Client Mode (Mac -> PC)

    private void HandleClientEnter(CrossingEdge hostEdge, ushort normPos)
    {
        CrossingEdge ourEdge = hostEdge.Opposite();
        EdgePortal portal;
        bool canClient, alreadyControlled;
        lock (_lock)
        {
            canClient = _enabled && (_role == WarpRole.Client || _role == WarpRole.Dual) && !_controllingRemote;
            alreadyControlled = canClient && _clientControlled && _clientReturnEdge == ourEdge
                && WkmProto.ElapsedSinceMonotonic(_clientEnteredNs).TotalMilliseconds < 120;
            portal = _macPortal;
        }
        if (!canClient)
        {
            // Refuse out loud so the host releases at once instead of capturing into the void (COR-1).
            SystemHelpers.Log("[client] ENTER refused: paused, Host-only role, or controlling another peer");
            _udp.SendEnterReject(ourEdge, normPos);
            return;
        }
        if (alreadyControlled)
        {
            _udp.SendEnterAck(); // already controlled by this host: the session stands
            return;
        }

        RefreshCachedDisplays();
        var outer = OuterDisplayMetrics(ourEdge);
        double hostFrac = portal.RemoteToHostFrac(normPos);
        var (ex, ey) = DisplayEdgePoint(outer, ourEdge, hostFrac, 20);
        SetCursorPos(ex, ey);
        bool posOk = GetCursorPos(out POINT realPt);
        int rx = posOk ? realPt.X : ex;
        int ry = posOk ? realPt.Y : ey;
        ulong nowNs = WkmProto.MonotonicNowNs();

        lock (_lock)
        {
            _clientControlled = true;
            _canHostVolatile = false;
            _clientReturnEdge = ourEdge;
            _clientEdgePushAccum = 0;
            _clientEdgeHoverStartNs = 0;
            _clientEdgeHoverActiveVolatile = false;
            _clientEnteredNs = nowNs;
            _clientFracX = 0;
            _clientFracY = 0;
            _virtX = ex;
            _virtY = ey;
            _lastRealX = rx;
            _lastRealY = ry;
            _stuckMoves = 0;
            _stuckStartNs = 0;
        }
        _udp.SendEnterAck();
        SystemHelpers.Log($"[client] ENTER hostEdge={hostEdge} -> ourEdge={ourEdge} pos=({ex},{ey}) frac={hostFrac:0.00} disp={outer.W}x{outer.H}");
        ControlledByRemoteChanged?.Invoke(true);
    }

    private void HandleClientMouseRel(short dx, short dy)
    {
        CrossingEdge rEdge;
        ulong enteredNs;
        bool syncClip;
        double sens;
        int barrier;
        HostDisplayMetrics union;
        EdgePortal portal;
        short sdx, sdy;
        ulong nowNs = WkmProto.MonotonicNowNs();

        lock (_lock)
        {
            bool canClient = _enabled && (_role == WarpRole.Client || _role == WarpRole.Dual) && _clientControlled && !_controllingRemote;
            if (!canClient) return;
            rEdge = _clientReturnEdge;
            enteredNs = _clientEnteredNs;
            // Defense-in-depth: drop any giant host warp-jump spike arriving right after ENTER before injecting
            if ((nowNs - enteredNs) < 80_000_000UL && (Math.Abs((int)dx) > 400 || Math.Abs((int)dy) > 400))
                return;

            syncClip = _clipboardSync;
            sens = _sensitivity;
            barrier = _barrierMs;
            union = _cachedUnion;
            portal = _macPortal;

            // Sub-pixel fractional remainder accumulation so non-1.0 sensitivity tracks smoothly
            double fx = _clientFracX + dx * sens;
            double fy = _clientFracY + dy * sens;
            sdx = ClampInt16((int)Math.Truncate(fx));
            sdy = ClampInt16((int)Math.Truncate(fy));
            _clientFracX = fx - sdx;
            _clientFracY = fy - sdy;
        }

        bool injOk = (sdx == 0 && sdy == 0) || InjectMouseRel(sdx, sdy);
        bool posOk = GetCursorPos(out POINT pt);

        bool useVirtual = false;
        int effX, effY;
        lock (_lock)
        {
            if (!injOk || !posOk)
            {
                if (_stuckStartNs == 0) _stuckStartNs = nowNs;
                _stuckMoves++;
                _virtX = Math.Clamp(_virtX + sdx, union.MinX, union.MaxX - 1);
                _virtY = Math.Clamp(_virtY + sdy, union.MinY, union.MaxY - 1);
                useVirtual = true;
            }
            else if (pt.X != _lastRealX || pt.Y != _lastRealY)
            {
                _stuckMoves = 0;
                _stuckStartNs = 0;
                _lastRealX = pt.X;
                _lastRealY = pt.Y;
                _virtX = pt.X;
                _virtY = pt.Y;
            }
            else if (sdx != 0 || sdy != 0)
            {
                bool pinned = (pt.X <= union.MinX && sdx < 0) || (pt.X >= union.MaxX - 1 && sdx > 0)
                           || (pt.Y <= union.MinY && sdy < 0) || (pt.Y >= union.MaxY - 1 && sdy > 0);
                if (!pinned)
                {
                    if (_stuckStartNs == 0) _stuckStartNs = nowNs;
                    _stuckMoves++;
                    _virtX = Math.Clamp(_virtX + sdx, union.MinX, union.MaxX - 1);
                    _virtY = Math.Clamp(_virtY + sdy, union.MinY, union.MaxY - 1);
                    if (_stuckMoves >= 10 && (nowNs - _stuckStartNs) >= 150_000_000UL)
                        useVirtual = true;
                }
                else
                {
                    _stuckMoves = 0;
                    _stuckStartNs = 0;
                }
            }
            effX = useVirtual ? _virtX : pt.X;
            effY = useVirtual ? _virtY : pt.Y;
        }

        // 120ms entry grace window prevents accidental rapid ping-pong bounces across the seam
        if ((nowNs - enteredNs) < 120_000_000UL) return;

        bool atEdge = false;
        int rawPush = 0;
        ushort norm = 32768;

        switch (rEdge)
        {
            case CrossingEdge.Right:
                if (effX >= union.MaxX - 1 && dx > 0)
                {
                    var d = DisplayContaining(effX, effY);
                    if (Math.Abs(d.MaxX - union.MaxX) <= 2)
                    {
                        double hostFrac = Math.Clamp((effY - d.MinY) / Math.Max(1.0, d.H - 1.0), 0.0, 1.0);
                        if (portal.Contains(hostFrac))
                        {
                            atEdge = true;
                            rawPush = dx;
                            norm = portal.HostToRemoteNormU16(hostFrac);
                        }
                    }
                }
                break;

            case CrossingEdge.Left:
                if (effX <= union.MinX && dx < 0)
                {
                    var d = DisplayContaining(effX, effY);
                    if (Math.Abs(d.MinX - union.MinX) <= 2)
                    {
                        double hostFrac = Math.Clamp((effY - d.MinY) / Math.Max(1.0, d.H - 1.0), 0.0, 1.0);
                        if (portal.Contains(hostFrac))
                        {
                            atEdge = true;
                            rawPush = -dx;
                            norm = portal.HostToRemoteNormU16(hostFrac);
                        }
                    }
                }
                break;

            case CrossingEdge.Top:
                if (effY <= union.MinY && dy < 0)
                {
                    var d = DisplayContaining(effX, effY);
                    if (Math.Abs(d.MinY - union.MinY) <= 2)
                    {
                        double hostFrac = Math.Clamp((effX - d.MinX) / Math.Max(1.0, d.W - 1.0), 0.0, 1.0);
                        if (portal.Contains(hostFrac))
                        {
                            atEdge = true;
                            rawPush = -dy;
                            norm = portal.HostToRemoteNormU16(hostFrac);
                        }
                    }
                }
                break;

            case CrossingEdge.Bottom:
                if (effY >= union.MaxY - 1 && dy > 0)
                {
                    var d = DisplayContaining(effX, effY);
                    if (Math.Abs(d.MaxY - union.MaxY) <= 2)
                    {
                        double hostFrac = Math.Clamp((effX - d.MinX) / Math.Max(1.0, d.W - 1.0), 0.0, 1.0);
                        if (portal.Contains(hostFrac))
                        {
                            atEdge = true;
                            rawPush = dy;
                            norm = portal.HostToRemoteNormU16(hostFrac);
                        }
                    }
                }
                break;
        }

        int push = Math.Max(1, (int)Math.Ceiling(rawPush * sens));
        bool leave = false;
        if (atEdge || _clientEdgeHoverActiveVolatile)
        {
            lock (_lock)
            {
                if (atEdge)
                {
                    _clientEdgeHoverActiveVolatile = true;
                    if (barrier <= 0)
                    {
                        _clientEdgePushAccum += push;
                        if (_clientEdgePushAccum >= 12) leave = true;
                    }
                    else
                    {
                        if (_clientEdgeHoverStartNs == 0) _clientEdgeHoverStartNs = nowNs;
                        _clientEdgePushAccum += push;
                        int elapsedMs = (int)((nowNs - _clientEdgeHoverStartNs) / 1_000_000UL);
                        if (elapsedMs >= barrier && _clientEdgePushAccum >= 8)
                        {
                            leave = true;
                        }
                    }

                    if (leave)
                    {
                        _clientControlled = false;
                        _canHostVolatile = _enabled && (_role == WarpRole.Host || _role == WarpRole.Dual);
                        _clientEdgePushAccum = 0;
                        _clientEdgeHoverStartNs = 0;
                        _clientEdgeHoverActiveVolatile = false;
                        _clientFracX = 0;
                        _clientFracY = 0;
                        _stuckMoves = 0;
                        _stuckStartNs = 0;
                    }
                }
                else
                {
                    _clientEdgePushAccum = 0;
                    _clientEdgeHoverStartNs = 0;
                    _clientEdgeHoverActiveVolatile = false;
                }
            }
        }

        if (leave)
        {
            ReleaseAllInjected();
            if (syncClip) PushLocalClipboardAsync(RemoteTarget.Mac);
            _udp.SendLeave(RemoteTarget.Mac, rEdge, norm);
            SystemHelpers.Log($"[client] LEAVE back to Mac edge={rEdge} norm={norm} virtual={useVirtual}");
            ControlledByRemoteChanged?.Invoke(false);
        }
    }

    private void HandleClientMouseBtn(byte btn, bool down)
    {
        lock (_lock)
        {
            bool canClient = _enabled && (_role == WarpRole.Client || _role == WarpRole.Dual) && !_controllingRemote;
            if (!canClient) return;
            if (down && !_clientControlled) return;
            if (down) _clientHeldBtns.Add(btn);
            else _clientHeldBtns.Remove(btn);
        }
        InjectMouseBtn(btn, down);
    }

    private void HandleClientMouseWheel(short dx, short dy, byte flags)
    {
        lock (_lock)
        {
            bool canClient = _enabled && (_role == WarpRole.Client || _role == WarpRole.Dual) && _clientControlled && !_controllingRemote;
            if (!canClient) return;
        }
        InjectMouseWheel(dx, dy, flags);
    }

    private void HandleClientKey(ushort hid, bool down)
    {
        lock (_lock)
        {
            bool canClient = _enabled && (_role == WarpRole.Client || _role == WarpRole.Dual) && !_controllingRemote;
            if (!canClient) return;
            if (down && !_clientControlled) return;
            if (down) _clientHeldKeys.Add(hid);
            else _clientHeldKeys.Remove(hid);
        }
        InjectKey(hid, down);
    }

    private void HandleClientReleaseAll()
    {
        bool wasClient;
        lock (_lock)
        {
            wasClient = _clientControlled || _clientHeldKeys.Count > 0 || _clientHeldBtns.Count > 0;
            _clientControlled = false;
            _canHostVolatile = _enabled && (_role == WarpRole.Host || _role == WarpRole.Dual);
            _clientEdgePushAccum = 0;
            _clientEdgeHoverStartNs = 0;
            _clientEdgeHoverActiveVolatile = false;
            _clientFracX = 0;
            _clientFracY = 0;
            _stuckMoves = 0;
            _stuckStartNs = 0;
        }
        if (wasClient)
        {
            ReleaseAllInjected();
            ControlledByRemoteChanged?.Invoke(false);
        }
    }

    private void ReleaseAllInjected()
    {
        ushort[] keys;
        byte[] btns;
        lock (_lock)
        {
            keys = _clientHeldKeys.ToArray();
            btns = _clientHeldBtns.ToArray();
            _clientHeldKeys.Clear();
            _clientHeldBtns.Clear();
        }
        foreach (var k in keys) InjectKey(k, false);
        foreach (var b in btns) InjectMouseBtn(b, false);
    }

    // MARK: - Clipboard Helpers

    public static string ReadLocalClipboardText() => GetClipboardText();

    public static void WriteLocalClipboardText(string text)
    {
        if (text != null) SetClipboardText(text);
    }

    private void PushLocalClipboardAsync(RemoteTarget target)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string txt = GetClipboardText();
            if (string.IsNullOrEmpty(txt)) return;
            bool changed;
            lock (_lock)
            {
                changed = !_lastClipSentByTarget.TryGetValue(target, out var prev) || !string.Equals(txt, prev, StringComparison.Ordinal);
                if (changed) _lastClipSentByTarget[target] = txt;
            }
            if (!changed) return;
            // Never replace the peer's clipboard with a cut-off copy (COR-18): text over the
            // CLIPBOARD_TEXT limit is not synced automatically, as on the Go peer.
            int size = System.Text.Encoding.UTF8.GetByteCount(txt);
            if (size > UdpEngine.MaxClipboardBytes)
            {
                SystemHelpers.Log($"[clipboard] not synced to {target}: {size} bytes exceeds the {UdpEngine.MaxClipboardBytes}-byte limit");
                return;
            }
            _udp.SendClipboardText(txt, target);
        });
    }

    private void HandleRemoteClipboard(RemoteTarget fromTarget, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        ulong now = WkmProto.MonotonicNowNs();
        lock (_lock)
        {
            // The host pushes its clipboard right after ENTER and the client right before LEAVE, so
            // only the peer we control or are controlled by (or were, a moment ago) may set ours (SEC-8).
            bool hostSession = _activeRemoteTarget == fromTarget
                && (_controllingRemote || (_hostSessionEndNs != 0 && now - _hostSessionEndNs < ClipboardSessionGraceNs));
            bool clientSession = fromTarget == RemoteTarget.Mac
                && (_clientControlled || (_clientEnteredNs != 0 && now - _clientEnteredNs < ClipboardSessionGraceNs));
            bool tooSoon = _lastRemoteClipNs != 0 && now - _lastRemoteClipNs < ClipboardMinIntervalNs;
            if (!_clipboardSync || !_enabled || !(hostSession || clientSession) || tooSoon) return;
            _lastRemoteClipNs = now;
            _lastClipSentByTarget[fromTarget] = text;
        }
        SetClipboardText(text);
    }

    // MARK: - Win32 SendInput & Geometry Helpers

    private static (int X, int Y) DisplayEdgePoint(HostDisplayMetrics d, CrossingEdge edge, double frac, int inset)
    {
        double f = Math.Clamp(frac, 0.0, 1.0);
        return edge switch
        {
            CrossingEdge.Right => (d.MaxX - 1 - inset, d.MinY + (int)Math.Round(f * (d.H - 1))),
            CrossingEdge.Left => (d.MinX + inset, d.MinY + (int)Math.Round(f * (d.H - 1))),
            CrossingEdge.Top => (d.MinX + (int)Math.Round(f * (d.W - 1)), d.MinY + inset),
            CrossingEdge.Bottom => (d.MinX + (int)Math.Round(f * (d.W - 1)), d.MaxY - 1 - inset),
            _ => ((int)d.MidX, (int)d.MidY)
        };
    }

    private static short ClampInt16(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);

    private static unsafe bool InjectMouseRel(short dx, short dy)
    {
        var inp = new INPUT
        {
            Type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE }
            }
        };
        return SendInput(1, &inp, sizeof(INPUT)) == 1;
    }

    private static unsafe void InjectMouseBtn(byte btn, bool down)
    {
        uint flags = 0, mdata = 0;
        switch (btn)
        {
            case WkmProto.BtnLeft: flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
            case WkmProto.BtnRight: flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
            case WkmProto.BtnMiddle: flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
            case WkmProto.BtnX1: mdata = XBUTTON1; flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; break;
            case WkmProto.BtnX2: mdata = XBUTTON2; flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; break;
            default: return;
        }
        var inp = new INPUT
        {
            Type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { mouseData = mdata, dwFlags = flags } }
        };
        SendInput(1, &inp, sizeof(INPUT));
    }

    private static unsafe void InjectMouseWheel(short dx, short dy, byte flags)
    {
        if (dy != 0)
        {
            int delta = (flags & 1) != 0 ? dy * 8 : dy * 120;
            var inp = new INPUT
            {
                Type = INPUT_MOUSE,
                U = new InputUnion { mi = new MOUSEINPUT { mouseData = unchecked((uint)delta), dwFlags = MOUSEEVENTF_WHEEL } }
            };
            SendInput(1, &inp, sizeof(INPUT));
        }
        if (dx != 0)
        {
            int delta = (flags & 1) != 0 ? -dx * 8 : -dx * 120;
            var inp = new INPUT
            {
                Type = INPUT_MOUSE,
                U = new InputUnion { mi = new MOUSEINPUT { mouseData = unchecked((uint)delta), dwFlags = MOUSEEVENTF_HWHEEL } }
            };
            SendInput(1, &inp, sizeof(INPUT));
        }
    }

    private static bool AnyMouseButtonDown()
    {
        // VK_LBUTTON, VK_RBUTTON, VK_MBUTTON, VK_XBUTTON1, VK_XBUTTON2
        return (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0
            || (GetAsyncKeyState(0x04) & 0x8000) != 0 || (GetAsyncKeyState(0x05) & 0x8000) != 0
            || (GetAsyncKeyState(0x06) & 0x8000) != 0;
    }

    private static List<int> SnapshotLocalDownVks()
    {
        var down = new List<int>();
        for (int vk = 0x08; vk <= 0xFE; vk++)
        {
            if (HeldKeyTracker.IsTrackedVk(vk) && (GetAsyncKeyState(vk) & 0x8000) != 0)
                down.Add(vk);
        }
        return down;
    }

    /// <summary>
    /// Injects the key-ups the capture hook swallowed for keys that were down when capture began,
    /// so Windows does not keep them logically down (COR-9). Sent unconditionally: whether a
    /// blocked release updates the async key state varies, and a redundant key-up is harmless.
    /// Our hooks ignore injected events.
    /// </summary>
    private static void ReleaseOwedLocalKeys(List<HeldKeyTracker.OwedKeyUp> owed)
    {
        bool masked = false;
        int sent = 0;
        foreach (var key in owed)
        {
            if (HeldKeyTracker.NeedsMenuMask(key.Vk) && !masked)
            {
                // An unassigned key between Win/Alt down and up keeps Start or a menu bar from
                // opening on the lone release (the usual "mask key" trick).
                SendKeyboardEvent(0xE8, 0, 0);
                SendKeyboardEvent(0xE8, 0, KEYEVENTF_KEYUP);
                masked = true;
            }
            if (SendKeyboardEvent(key.Vk, key.Scan, KEYEVENTF_KEYUP | (key.Extended ? KEYEVENTF_EXTENDEDKEY : 0)))
                sent++;
        }
        if (sent > 0)
            SystemHelpers.Log($"[host] released {sent} key(s) held across the crossing");
    }

    private static unsafe bool SendKeyboardEvent(ushort vk, ushort scan, uint flags)
    {
        var inp = new INPUT
        {
            Type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
        };
        return SendInput(1, &inp, sizeof(INPUT)) == 1;
    }

    private static bool IsNonRepeatingHid(ushort hid) => (hid >= 0xE0 && hid <= 0xE7) || hid == 0x39;

    private static unsafe void InjectKey(ushort hidUsage, bool down)
    {
        if (!WinHidKeyMap.HidToWin.TryGetValue(hidUsage, out var spec)) return;

        uint flags = KEYEVENTF_SCANCODE;
        if (spec.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (!down) flags |= KEYEVENTF_KEYUP;

        ushort vk = 0;
        bool useVk = hidUsage is 0xE0 or 0xE1 or 0xE2 or 0xE3 or 0xE4 or 0xE5 or 0xE6 or 0xE7
                                or 0x65 or 0x68 or 0x69 or 0x6A or 0x6B or 0x6C or 0x6D or 0x6E or 0x6F
                                or 0x7F or 0x80 or 0x81 or 0xE8 or 0xE9 or 0xEA;
        if (useVk)
        {
            vk = spec.Vk;
            flags &= ~KEYEVENTF_SCANCODE;
        }

        var inp = new INPUT
        {
            Type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = spec.Scan, dwFlags = flags } }
        };
        SendInput(1, &inp, sizeof(INPUT));
    }

    private static bool TryOpenClipboardWithRetry()
    {
        for (int i = 0; i < 3; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    private static string GetClipboardText()
    {
        if (!TryOpenClipboardWithRetry()) return "";
        try
        {
            IntPtr hMem = GetClipboardData(CF_UNICODETEXT);
            if (hMem == IntPtr.Zero) return "";
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(ptr) ?? ""; }
            finally { GlobalUnlock(hMem); }
        }
        finally { CloseClipboard(); }
    }

    private static void SetClipboardText(string text)
    {
        if (!TryOpenClipboardWithRetry()) return;
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hMem == IntPtr.Zero) return;
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hMem);
                return;
            }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0);
            }
            finally { GlobalUnlock(hMem); }
            if (SetClipboardData(CF_UNICODETEXT, hMem) == IntPtr.Zero)
            {
                GlobalFree(hMem);
            }
        }
        finally { CloseClipboard(); }
    }

    // MARK: - Win32 P/Invoke

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const uint WM_INPUT = 0x00FF;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
    private const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_WARPKM_REARM_HOOKS = 0x8001; // WM_APP + 1
    private const uint WM_WARPKM_CURSOR_CLOAK = 0x8002; // WM_APP + 2, wParam 1 = show, 0 = hide
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const string CloakClassName = "WarpKM_CursorCloak_v1";
    private const int CloakSize = 64;
    // Pixels between the parked cursor and the work area's right and bottom edges (COR-40).
    private const int CursorParkInset = 6;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLKHF_EXTENDED = 0x00000001;
    private const uint LLKHF_INJECTED = 0x00000010;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public uint ulButtons;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUT
    {
        public RAWINPUTHEADER Header;
        public RAWMOUSE Mouse;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern unsafe uint SendInput(uint nInputs, INPUT* pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
