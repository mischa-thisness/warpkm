using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using WarpKMWin.Services;

namespace WarpKMWin.ViewModels;

public sealed class CompareRowVm
{
    public string TransportLabel { get; init; } = "";
    public string P50Text { get; init; } = "";
    public string P99Text { get; init; } = "";
    public string JitterText { get; init; } = "";
}

public sealed class InspectedEventVm
{
    public string Kind { get; init; } = "";
    public string SourceText { get; init; } = "";
    public string TargetText { get; init; } = "";
}

public sealed class WarpViewModel : INotifyPropertyChanged, IDisposable
{
    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly SolidColorBrush GrayBrush = CreateFrozenBrush(255, 142, 142, 147);
    private static readonly SolidColorBrush GraySoftBrush = CreateFrozenBrush(46, 142, 142, 147);
    private static readonly SolidColorBrush AccentLightBrush = CreateFrozenBrush(255, 64, 156, 255);
    private static readonly SolidColorBrush CyanBrush = CreateFrozenBrush(255, 100, 210, 255);
    private static readonly SolidColorBrush CyanSoftBrush = CreateFrozenBrush(46, 100, 210, 255);
    private static readonly SolidColorBrush GreenBrush = CreateFrozenBrush(255, 48, 209, 88);
    private static readonly SolidColorBrush GreenSoftBrush = CreateFrozenBrush(46, 48, 209, 88);
    private static readonly SolidColorBrush YellowBrush = CreateFrozenBrush(255, 255, 214, 10);
    private static readonly SolidColorBrush YellowSoftBrush = CreateFrozenBrush(46, 255, 214, 10);
    private static readonly SolidColorBrush RedBrush = CreateFrozenBrush(255, 255, 69, 58);
    private static readonly SolidColorBrush RedSoftBrush = CreateFrozenBrush(46, 255, 69, 58);
    private static readonly SolidColorBrush PrimaryTextBrush = CreateFrozenBrush(255, 245, 247, 250);
    private static readonly SolidColorBrush NeutralSoftBrush = CreateFrozenBrush(36, 255, 255, 255);
    private static readonly SolidColorBrush OfflineDotBrush = CreateFrozenBrush(95, 142, 142, 147);

    private static readonly JsonSerializerOptions BindingsJsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Dispatcher _dispatcher;
    private readonly WarpConfig _cfg;
    public WarpConfig CurrentConfig => _cfg;
    public UdpEngine Udp { get; }
    public Win32InputController Input { get; }
    public WarpKMAgentServer? AgentServer { get; private set; }
    private readonly WarpIpcServer? _ipc;
    private readonly DispatcherTimer _hwTimer;

    // Settings changes reach the engines at once but are written to config.json once they stop
    // for ConfigSaveDelay, and on flyout close, drag end and exit (PERF-3).
    internal static readonly TimeSpan ConfigSaveDelay = TimeSpan.FromMilliseconds(400);
    private readonly DebouncedAction _configSave;
    private UdpRouteSettings? _appliedUdpRoutes;

    public Task RunOnUiAsync(Action action) => _dispatcher.InvokeAsync(action).Task;

    // Mac paths
    private Dictionary<TransportTag, PeerPathInfo> _latestPaths = new();
    private TransportTag? _activeTransport;
    private string _lastBandKey = "";

    // Pixel paths
    private Dictionary<TransportTag, PeerPathInfo> _latestPixelPaths = new();
    private TransportTag? _pixelActiveTransport;
    private string _lastPixelBandKey = "";
    private bool _pixelDaemonBusy;

    private bool _isFlyoutVisible;
    private bool _applyingRemoteRoleSync;
    private bool _suppressPortalRecalc;

    private bool _controllingRemote;
    private RemoteTarget _activeRemoteTarget = RemoteTarget.Mac;
    private bool _controlledByRemote;
    private int _livePacketsPerSec;
    private Usb4AdapterStatus _usb4 = new(false, null, "USB4 P2P");
    private bool _startAtLogin;
    private bool _startAtLoginBusy;
    private bool _isElevated;

    // UI navigation state
    private int _selectedTab;
    private RemoteTarget _selectedPlacementTarget = RemoteTarget.Mac;
    private RemoteTarget _benchTarget = RemoteTarget.Mac;
    private bool _showEndpoints;
    private bool _showUsb4Help;
    private int _benchRateHz = 500;
    private bool _benchRunning;
    private BenchmarkResult? _latestBench;

    // Bindings & Live Input Inspector state
    private bool _inspectInputEnabled;
    private int _highlightedModSlot = -1;
    private int _highlightedMouseSlot = -1;
    private List<string> _keychronDevices = new();

    public ObservableCollection<CompareRowVm> CompareRows { get; } = new();
    public ObservableCollection<InspectedEventVm> InspectedEvents { get; } = new();

    public IReadOnlyList<ChoiceItem<MacKeyTarget>> MacKeyTargetChoices { get; } =
        Enum.GetValues<MacKeyTarget>().Select(t => new ChoiceItem<MacKeyTarget>(t, t.Label())).ToList();

    public IReadOnlyList<ChoiceItem<WinMouseButtonAction>> MouseActionChoices { get; } =
        Enum.GetValues<WinMouseButtonAction>().Select(a => new ChoiceItem<WinMouseButtonAction>(a, a.Label())).ToList();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? TrayNeedsUpdate;
    public event Action? LayoutNeedsUpdate;
    public event Action? PlacementCanvasChanged;

    public WarpViewModel(Dispatcher dispatcher, bool startEngine = true)
    {
        _dispatcher = dispatcher;
        _cfg = WarpConfig.Load();
        _cfg.Bindings ??= KeyBindingsConfig.Preset(_cfg.SwapCmdCtrl ? WinBindingPreset.WinToMacSmart : WinBindingPreset.Passthrough);
        _cfg.MacPortal ??= EdgePortal.DefaultMac;
        _cfg.PixelPortal ??= EdgePortal.DefaultPixel;
        // WarpConfig.Save refuses to write when the load failed, so a debounced save keeps rule 4.
        _configSave = new DebouncedAction(_dispatcher, ConfigSaveDelay, () => _cfg.Save());
        _isElevated = SystemHelpers.IsElevated();
        _startAtLogin = SystemHelpers.IsScheduledTaskInstalled();
        if (SystemHelpers.ElevationLocationProblem() is string elevationProblem)
        {
            SystemHelpers.Log($"[startup] {elevationProblem}");
            // A WarpKM-Peer task registered by an older build (RunLevel Highest) keeps starting this
            // user-writable copy elevated at every logon. Re-register it without elevation (SEC-9).
            if (startEngine && _startAtLogin)
            {
                // Off the UI thread: schtasks can take many seconds right after logon (COR-34).
                _ = Task.Run(() =>
                {
                    if (SystemHelpers.SetStartAtLogin(true))
                        SystemHelpers.Log("[startup] WarpKM-Peer re-registered to run without elevation");
                });
            }
        }

        Udp = new UdpEngine();
        Input = new Win32InputController(Udp);

        Udp.PathsUpdated += OnPathsUpdated;
        Udp.PixelPathsUpdated += OnPixelPathsUpdated;
        Udp.RoleSyncReceived += OnRoleSyncReceived;
        Input.DisplaysChanged += () => _dispatcher.BeginInvoke(() =>
        {
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        });
        Input.ControllingRemoteChanged += (active, target) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_controllingRemote != active || _activeRemoteTarget != target)
                {
                    _controllingRemote = active;
                    _activeRemoteTarget = target;
                    Udp.SetActivityMode(_isFlyoutVisible, _controllingRemote || _controlledByRemote);
                    RaiseStatusProps();
                    TrayNeedsUpdate?.Invoke();
                    AgentServer?.BroadcastStatusEvent();
                }
            });
        };
        Input.ControlledByRemoteChanged += active =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_controlledByRemote != active)
                {
                    _controlledByRemote = active;
                    Udp.SetActivityMode(_isFlyoutVisible, _controllingRemote || _controlledByRemote);
                    RaiseStatusProps();
                    TrayNeedsUpdate?.Invoke();
                    AgentServer?.BroadcastStatusEvent();
                }
            });
        };
        Input.PacketStatsUpdated += hz =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_livePacketsPerSec != hz)
                {
                    _livePacketsPerSec = hz;
                    OnPropertyChanged(nameof(LivePacketsPerSec));
                    OnPropertyChanged(nameof(HasLivePackets));
                    OnPropertyChanged(nameof(LivePacketsText));
                }
            });
        };
        Input.InputInspected += OnInputInspected;

        ApplyConfig(syncPeerRole: false);
        RefreshHardwareStatus();

        if (startEngine)
        {
            Udp.Start(WkmProto.DefaultPort);
            Input.Start();
            AgentServer = new WarpKMAgentServer(this);
            AgentServer.Start();
            // The CLI pipe only exists with the engine: --smoke-test and --render-preview must not
            // take the pipe name or accept commands (SEC-10).
            _ipc = new WarpIpcServer(HandleIpcCommandAsync);
        }

        _hwTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        _hwTimer.Tick += (_, _) => { if (_isFlyoutVisible) RefreshHardwareStatus(); };
    }

    public void SetFlyoutVisible(bool visible)
    {
        _isFlyoutVisible = visible;
        Udp.SetActivityMode(visible, _controllingRemote || _controlledByRemote);
        if (visible)
        {
            RefreshHardwareStatus();
            RaisePathProps();
            RaisePixelProps();
            RaiseStatusProps();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
            if (!_hwTimer.IsEnabled) _hwTimer.Start();
        }
        else
        {
            if (_hwTimer.IsEnabled) _hwTimer.Stop();
            if (_inspectInputEnabled) InspectInputEnabled = false;
            FlushPendingConfigSave();
        }
    }

    public void RefreshHardwareStatus()
    {
        var next = SystemHelpers.DetectUsb4Status();
        if (next != _usb4)
        {
            _usb4 = next;
            OnPropertyChanged(nameof(Usb4BridgeUp));
            OnPropertyChanged(nameof(Usb4StatusText));
        }

        var kc = WinHidDeviceScanner.ConnectedKeychronDevices();
        if (!kc.SequenceEqual(_keychronDevices))
        {
            _keychronDevices = kc;
            OnPropertyChanged(nameof(HasKeychronDevices));
            OnPropertyChanged(nameof(ConnectedKeychronText));
        }
    }

    // MARK: - Config Properties (1:1 Parity with macOS AppModel)

    public bool Enabled
    {
        get => _cfg.Enabled;
        set
        {
            if (_cfg.Enabled == value) return;
            _cfg.Enabled = value;
            SaveAndApply();
            OnPropertyChanged();
            RaiseStatusProps();
            RaisePixelProps();
            TrayNeedsUpdate?.Invoke();
        }
    }

    public WarpRole Role
    {
        get => _cfg.Role;
        set
        {
            if (_cfg.Role == value || !Enum.IsDefined(value)) return;
            _cfg.Role = value;
            SaveAndApply(syncPeerRole: !_applyingRemoteRoleSync);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RoleInt));
            OnPropertyChanged(nameof(ShowJumpToMacRow));
            OnPropertyChanged(nameof(ShowClientOnlyHint));
            OnPropertyChanged(nameof(CanJumpToMac));
            OnPropertyChanged(nameof(CanJumpToPixel));
            OnPropertyChanged(nameof(RoleHintText));
            RaiseStatusProps();
            TrayNeedsUpdate?.Invoke();
        }
    }

    public int RoleInt => (int)_cfg.Role;
    public bool ShowJumpToMacRow => _cfg.Role == WarpRole.Host || _cfg.Role == WarpRole.Dual;
    public bool ShowClientOnlyHint => _cfg.Role == WarpRole.Client;

    public TransportPreference Transport
    {
        get => _cfg.Transport;
        set
        {
            if (_cfg.Transport == value || !Enum.IsDefined(value)) return;
            _cfg.Transport = value;
            SaveAndApply();
            OnPropertyChanged();
            OnPropertyChanged(nameof(TransportInt));
            RaisePathProps();
            RaiseStatusProps();
            TrayNeedsUpdate?.Invoke();
        }
    }

    public int TransportInt => (int)_cfg.Transport;

    public CrossingEdge CrossingEdge
    {
        get => _cfg.CrossingEdge;
        set
        {
            if (_cfg.CrossingEdge == value || !Enum.IsDefined(value)) return;
            _cfg.CrossingEdge = value;
            if (!_suppressPortalRecalc && _cfg.MacPortal.PhysicalInches > 0)
            {
                RecalcMacPhysicalSpan();
            }
            SaveAndApply(syncPeerRole: !_applyingRemoteRoleSync);
            OnPropertyChanged();
            OnPropertyChanged(nameof(EdgeInt));
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public int EdgeInt => (int)_cfg.CrossingEdge;

    public EdgePortal MacPortal
    {
        get => _cfg.MacPortal;
        set
        {
            if (value == null || _cfg.MacPortal.Equals(value)) return;
            _cfg.MacPortal = value.Clone();
            SaveAndApply();
            OnPropertyChanged();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public int PollingRateHz
    {
        get => _cfg.PollingRateHz;
        set
        {
            if (_cfg.PollingRateHz == value) return;
            _cfg.PollingRateHz = value;
            SaveAndApply();
            OnPropertyChanged();
        }
    }

    public double Sensitivity
    {
        get => _cfg.Sensitivity;
        set
        {
            double clamped = Math.Round(Math.Clamp(value, 0.4, 2.2), 2);
            if (Math.Abs(_cfg.Sensitivity - clamped) < 0.001) return;
            _cfg.Sensitivity = clamped;
            SaveAndApply();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SensitivityText));
        }
    }

    public string SensitivityText => $"{_cfg.Sensitivity:0.00}\u00d7";

    public int BarrierMs
    {
        get => _cfg.BarrierMs;
        set
        {
            if (_cfg.BarrierMs == value) return;
            _cfg.BarrierMs = value;
            SaveAndApply();
            OnPropertyChanged();
        }
    }

    public bool SwapCmdCtrl
    {
        get => _cfg.SwapCmdCtrl;
        set
        {
            if (_cfg.SwapCmdCtrl == value) return;
            _cfg.SwapCmdCtrl = value;
            if (value)
            {
                _cfg.Bindings.LeftCtrl = MacKeyTarget.LeftCmd;
                _cfg.Bindings.LeftWin = MacKeyTarget.LeftCtrl;
                _cfg.Bindings.RightCtrl = MacKeyTarget.RightCmd;
                _cfg.Bindings.RightWin = MacKeyTarget.RightCtrl;
            }
            else
            {
                _cfg.Bindings.LeftCtrl = MacKeyTarget.LeftCtrl;
                _cfg.Bindings.LeftWin = MacKeyTarget.LeftCmd;
                _cfg.Bindings.RightCtrl = MacKeyTarget.RightCtrl;
                _cfg.Bindings.RightWin = MacKeyTarget.RightCmd;
            }
            SaveAndApply();
            OnPropertyChanged();
            RaiseBindingProps();
        }
    }

    public bool ClipboardSync
    {
        get => _cfg.ClipboardSync;
        set
        {
            if (_cfg.ClipboardSync == value) return;
            _cfg.ClipboardSync = value;
            SaveAndApply();
            OnPropertyChanged();
        }
    }

    public bool LockToCurrent
    {
        get => _cfg.LockToCurrent;
        set
        {
            if (_cfg.LockToCurrent == value) return;
            _cfg.LockToCurrent = value;
            SaveAndApply();
            OnPropertyChanged();
            AgentServer?.BroadcastStatusEvent();
        }
    }

    public string Usb4PeerIp
    {
        get => _cfg.Usb4PeerIp;
        set => SetPeerIp(value, _cfg.Usb4PeerIp, ip => _cfg.Usb4PeerIp = ip);
    }

    public string LanPeerIp
    {
        get => _cfg.LanPeerIp;
        set => SetPeerIp(value, _cfg.LanPeerIp, ip => _cfg.LanPeerIp = ip);
    }

    public string TailscalePeerIp
    {
        get => _cfg.TailscalePeerIp;
        set => SetPeerIp(value, _cfg.TailscalePeerIp, ip => _cfg.TailscalePeerIp = ip);
    }

    // MARK: - Android (Secondary Peer) Properties

    public bool PixelEnabled
    {
        get => _cfg.PixelEnabled;
        set
        {
            if (_cfg.PixelEnabled == value) return;
            _cfg.PixelEnabled = value;
            SaveAndApply();
            OnPropertyChanged();
            RaisePixelProps();
            RaisePlacementProps();
            RaiseStatusProps();
            PlacementCanvasChanged?.Invoke();
            TrayNeedsUpdate?.Invoke();
        }
    }

    public OptionalCrossingEdge PixelEdge
    {
        get => _cfg.PixelEdge;
        set
        {
            if (_cfg.PixelEdge == value || !Enum.IsDefined(value)) return;
            _cfg.PixelEdge = value;
            if (!_suppressPortalRecalc && _cfg.PixelPortal.PhysicalInches > 0)
            {
                RecalcPixelPhysicalSpan(null);
            }
            SaveAndApply();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PixelEdgeInt));
            RaisePixelProps();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public int PixelEdgeInt => (int)_cfg.PixelEdge;

    public EdgePortal PixelPortal
    {
        get => _cfg.PixelPortal;
        set
        {
            if (value == null || _cfg.PixelPortal.Equals(value)) return;
            _cfg.PixelPortal = value.Clone();
            SaveAndApply();
            OnPropertyChanged();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public string PixelLanIp
    {
        get => _cfg.PixelLanIp;
        set => SetPeerIp(value, _cfg.PixelLanIp, ip => _cfg.PixelLanIp = ip);
    }

    public string PixelTailscaleIp
    {
        get => _cfg.PixelTailscaleIp;
        set => SetPeerIp(value, _cfg.PixelTailscaleIp, ip => _cfg.PixelTailscaleIp = ip);
    }

    public bool PixelDaemonBusy
    {
        get => _pixelDaemonBusy;
        private set
        {
            if (_pixelDaemonBusy == value) return;
            _pixelDaemonBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanStartPixelPeer));
            OnPropertyChanged(nameof(StartPixelPeerText));
        }
    }

    public bool CanStartPixelPeer => !_pixelDaemonBusy;
    public string StartPixelPeerText => _pixelDaemonBusy ? "Starting\u2026" : "Start Peer";

    public PeerPathInfo? PixelActivePathInfo =>
        _pixelActiveTransport.HasValue && _latestPixelPaths.TryGetValue(_pixelActiveTransport.Value, out var p) ? p : null;

    public bool PixelAlive => PixelActivePathInfo?.IsAlive == true;

    public System.Windows.Media.Brush PixelDotBrush => PixelAlive ? GreenBrush : OfflineDotBrush;

    public string PixelStatusLineText
    {
        get
        {
            var p = PixelActivePathInfo;
            if (p != null && p.IsAlive)
            {
                string rtt = p.LastRttMs.HasValue ? $" \u00b7 {p.LastRttMs.Value:F1} ms" : "";
                string res = (p.ScreenW > 0 && p.ScreenH > 0) ? $" \u00b7 {p.ScreenW}\u00d7{p.ScreenH}" : "";
                return $"{p.Tag.ShortBadge()} ({p.Ip}){rtt}{res}";
            }
            return "Offline \u2014 start UHID peer on Pixel";
        }
    }

    public bool CanJumpToPixel =>
        _cfg.Enabled && _cfg.PixelEnabled && (_cfg.Role == WarpRole.Host || _cfg.Role == WarpRole.Dual)
        && _pixelActiveTransport.HasValue && !IsAnyRemoteActive;

    // MARK: - Physical Edge Placement & Alignment Properties

    public RemoteTarget SelectedPlacementTarget
    {
        get => _selectedPlacementTarget;
        set
        {
            if (_selectedPlacementTarget == value) return;
            _selectedPlacementTarget = value;
            OnPropertyChanged();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public int PlacementTargetInt => (int)_selectedPlacementTarget;
    public bool IsEditingPixelPlacement => _selectedPlacementTarget == RemoteTarget.Pixel;
    public bool IsEditingMacPlacement => _selectedPlacementTarget == RemoteTarget.Mac;

    public CrossingEdge ActivePlacementEdge =>
        IsEditingPixelPlacement ? (_cfg.PixelEdge.ToCrossingEdge() ?? CrossingEdge.Bottom) : _cfg.CrossingEdge;

    public EdgePortal ActivePlacementPortal =>
        IsEditingPixelPlacement ? _cfg.PixelPortal : _cfg.MacPortal;

    public bool IsVerticalPlacementEdge => ActivePlacementEdge is CrossingEdge.Left or CrossingEdge.Right;

    public HostDisplayMetrics MainHostDisplay => Input.MainDisplayMetrics();
    public HostDisplayMetrics HostDisplayForEdge(CrossingEdge edge) => Input.OuterDisplayMetrics(edge);

    public bool PortalsConflict
    {
        get
        {
            if (!_cfg.PixelEnabled) return false;
            var pe = _cfg.PixelEdge.ToCrossingEdge();
            if (!pe.HasValue || pe.Value != _cfg.CrossingEdge) return false;
            return _cfg.MacPortal.Overlaps(_cfg.PixelPortal);
        }
    }

    public string PortalConflictText =>
        $"Overlap: Pixel & Mac share {_cfg.CrossingEdge} with overlapping zones \u2014 slide them apart below or pick another edge.";

    public string PlacementTargetMacLabel => $"Mac \u00b7 {_cfg.CrossingEdge}";
    public string PlacementTargetPixelLabel => $"Pixel \u00b7 {_cfg.PixelEdge.Label()}";

    public string PlacementZoneText
    {
        get
        {
            var portal = ActivePlacementPortal;
            int s = (int)Math.Round(portal.Start * 100.0);
            int e = (int)Math.Round(portal.End * 100.0);
            return $"{ActivePlacementEdge} zone: {s}%\u2013{e}%";
        }
    }

    public string PlacementEdgeSpanInfoText
    {
        get
        {
            var host = Input.OuterDisplayMetrics(ActivePlacementEdge);
            int spanPct = (int)Math.Round(ActivePlacementPortal.ClampedSpan * 100.0);
            return $"{spanPct}% of {host.DiagonalInches:F1}\" edge";
        }
    }

    public string PlacementSpanPctText => $"{(int)Math.Round(ActivePlacementPortal.ClampedSpan * 100.0)}%";

    public System.Windows.Media.Brush PlacementAccentBrush =>
        IsEditingPixelPlacement ? CyanBrush : AccentLightBrush;

    public bool CanAdjustPlacementPos => ActivePlacementPortal.ClampedSpan < 0.999;

    public string SnapMinLabel => IsVerticalPlacementEdge ? "Top" : "L";
    public string SnapMaxLabel => IsVerticalPlacementEdge ? "Bot" : "R";

    public double PlacementPos
    {
        get => ActivePlacementPortal.ClampedPosition;
        set
        {
            double clamped = Math.Round(Math.Clamp(value, 0.0, 1.0), 3);
            if (IsEditingPixelPlacement)
            {
                if (Math.Abs(_cfg.PixelPortal.Position - clamped) < 0.0005) return;
                _cfg.PixelPortal = new EdgePortal(clamped, _cfg.PixelPortal.Span, _cfg.PixelPortal.PhysicalInches);
            }
            else
            {
                if (Math.Abs(_cfg.MacPortal.Position - clamped) < 0.0005) return;
                _cfg.MacPortal = new EdgePortal(clamped, _cfg.MacPortal.Span, _cfg.MacPortal.PhysicalInches);
            }
            SaveAndApply();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public double PlacementSpan
    {
        get => ActivePlacementPortal.ClampedSpan;
        set
        {
            double clamped = Math.Round(Math.Clamp(value, 0.06, 1.0), 3);
            if (IsEditingPixelPlacement)
            {
                if (Math.Abs(_cfg.PixelPortal.Span - clamped) < 0.0005 && _cfg.PixelPortal.PhysicalInches == 0) return;
                _cfg.PixelPortal = new EdgePortal(_cfg.PixelPortal.Position, clamped, 0);
            }
            else
            {
                if (Math.Abs(_cfg.MacPortal.Span - clamped) < 0.0005 && _cfg.MacPortal.PhysicalInches == 0) return;
                _cfg.MacPortal = new EdgePortal(_cfg.MacPortal.Position, clamped, 0);
            }
            SaveAndApply();
            RaisePlacementProps();
            PlacementCanvasChanged?.Invoke();
        }
    }

    public void SetPortalPositionFromDrag(RemoteTarget target, double newPos)
    {
        double clamped = Math.Round(Math.Clamp(newPos, 0.0, 1.0), 3);
        if (_selectedPlacementTarget != target)
        {
            _selectedPlacementTarget = target;
            OnPropertyChanged(nameof(SelectedPlacementTarget));
        }
        if (target == RemoteTarget.Pixel)
        {
            if (Math.Abs(_cfg.PixelPortal.Position - clamped) < 0.0005) return;
            _cfg.PixelPortal = new EdgePortal(clamped, _cfg.PixelPortal.Span, _cfg.PixelPortal.PhysicalInches);
        }
        else
        {
            if (Math.Abs(_cfg.MacPortal.Position - clamped) < 0.0005) return;
            _cfg.MacPortal = new EdgePortal(clamped, _cfg.MacPortal.Span, _cfg.MacPortal.PhysicalInches);
        }
        SaveAndApply();
        RaisePlacementProps();
        PlacementCanvasChanged?.Invoke();
    }

    // Physical preset active highlight flags
    public bool PresetMac14Active => Math.Abs(_cfg.MacPortal.PhysicalInches - 14.0) < 0.2;
    public bool PresetMac16Active => Math.Abs(_cfg.MacPortal.PhysicalInches - 16.0) < 0.2;
    public bool PresetMac24Active => Math.Abs(_cfg.MacPortal.PhysicalInches - 24.0) < 0.2;
    public bool PresetMac27Active => Math.Abs(_cfg.MacPortal.PhysicalInches - 27.0) < 0.2;
    public bool PresetMacFullActive => _cfg.MacPortal.ClampedSpan >= 0.99;

    public bool PresetPxPortActive => Math.Abs(_cfg.PixelPortal.PhysicalInches - 6.8) < 0.2 && _cfg.PixelPortal.ClampedSpan < 0.16;
    public bool PresetPxLandActive => Math.Abs(_cfg.PixelPortal.PhysicalInches - 6.8) < 0.2 && _cfg.PixelPortal.ClampedSpan >= 0.16;
    public bool PresetPx20Active => _cfg.PixelPortal.PhysicalInches == 0 && Math.Abs(_cfg.PixelPortal.ClampedSpan - 0.20) < 0.02;
    public bool PresetPxFullActive => _cfg.PixelPortal.ClampedSpan >= 0.99;

    public void ApplyMacPhysicalPreset(double? inches)
    {
        _suppressPortalRecalc = true;
        try
        {
            if (inches.HasValue)
            {
                var host = Input.OuterDisplayMetrics(_cfg.CrossingEdge);
                var info = ActivePathInfo;
                int rw = info != null && info.ScreenW > 0 ? info.ScreenW : 2056;
                int rh = info != null && info.ScreenH > 0 ? info.ScreenH : 1329;
                double span = EdgePortal.ComputePhysicalSpan(inches.Value, rw, rh, _cfg.CrossingEdge, host.PhysicalWmm, host.PhysicalHmm);
                _cfg.MacPortal = new EdgePortal(_cfg.MacPortal.Position, span, inches.Value);
            }
            else
            {
                _cfg.MacPortal = new EdgePortal(0.5, 1.0, 0);
            }
        }
        finally
        {
            _suppressPortalRecalc = false;
        }
        SaveAndApply();
        RaisePlacementProps();
        PlacementCanvasChanged?.Invoke();
    }

    public void ApplyPixelPhysicalPreset(double? inches, bool landscape = false, double? customSpan = null)
    {
        _suppressPortalRecalc = true;
        try
        {
            if (customSpan.HasValue)
            {
                _cfg.PixelPortal = new EdgePortal(_cfg.PixelPortal.Position, customSpan.Value, 0);
            }
            else if (!inches.HasValue)
            {
                _cfg.PixelPortal = new EdgePortal(0.5, 1.0, 0);
            }
            else
            {
                var targetEdge = _cfg.PixelEdge.ToCrossingEdge() ?? CrossingEdge.Bottom;
                var host = Input.OuterDisplayMetrics(targetEdge);
                var pinfo = PixelActivePathInfo;
                int rawW = pinfo != null && pinfo.ScreenW > 0 ? pinfo.ScreenW : 1080;
                int rawH = pinfo != null && pinfo.ScreenH > 0 ? pinfo.ScreenH : 2404;
                int shortSide = Math.Min(rawW, rawH);
                int longSide = Math.Max(rawW, rawH);
                int rw = landscape ? longSide : shortSide;
                int rh = landscape ? shortSide : longSide;
                double span = EdgePortal.ComputePhysicalSpan(inches.Value, rw, rh, targetEdge, host.PhysicalWmm, host.PhysicalHmm);
                _cfg.PixelPortal = new EdgePortal(_cfg.PixelPortal.Position, span, inches.Value);
            }
        }
        finally
        {
            _suppressPortalRecalc = false;
        }
        SaveAndApply();
        RaisePlacementProps();
        PlacementCanvasChanged?.Invoke();
    }

    private void RecalcMacPhysicalSpan()
    {
        double diag = _cfg.MacPortal.PhysicalInches;
        if (diag > 1.0) ApplyMacPhysicalPreset(diag);
    }

    private void RecalcPixelPhysicalSpan(bool? landscapeOverride)
    {
        double diag = _cfg.PixelPortal.PhysicalInches;
        if (diag <= 1.0) return;
        var pinfo = PixelActivePathInfo;
        int rawW = pinfo != null && pinfo.ScreenW > 0 ? pinfo.ScreenW : 1080;
        int rawH = pinfo != null && pinfo.ScreenH > 0 ? pinfo.ScreenH : 2404;
        bool isLand = landscapeOverride ?? (rawW > rawH);
        ApplyPixelPhysicalPreset(diag, isLand);
    }

    public bool StartAtLogin
    {
        get => _startAtLogin;
        set
        {
            if (_startAtLogin == value) return;
            if (_startAtLoginBusy)
            {
                // One change at a time: snap the switch back to the state being applied.
                _dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(StartAtLogin)));
                return;
            }
            _ = ApplyStartAtLoginAsync(value);
        }
    }

    /// <summary>True while the logon task is being registered or removed.</summary>
    public bool IsStartAtLoginBusy => _startAtLoginBusy;

    /// <summary>
    /// Registers or removes the logon task on a worker thread, so the flyout stays responsive, and
    /// then shows the task's real state: on a failure or timeout that is whatever schtasks left
    /// behind, not a guess (COR-34).
    /// </summary>
    private async Task ApplyStartAtLoginAsync(bool value)
    {
        _startAtLoginBusy = true;
        _startAtLogin = value; // optimistic, so the switch does not flicker while schtasks runs
        OnPropertyChanged(nameof(StartAtLogin));
        OnPropertyChanged(nameof(IsStartAtLoginBusy));
        bool installed;
        try
        {
            installed = await SystemHelpers.ApplyStartAtLoginAsync(value).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SystemHelpers.Log($"[startup] start-at-login change failed: {ex.Message}");
            installed = await Task.Run(SystemHelpers.IsScheduledTaskInstalled).ConfigureAwait(true);
        }
        _startAtLogin = installed;
        _startAtLoginBusy = false;
        OnPropertyChanged(nameof(StartAtLogin));
        OnPropertyChanged(nameof(IsStartAtLoginBusy));
    }

    public bool IsElevated => _isElevated;
    public string ElevationBadgeText => _isElevated ? "Elevated (UIPI-Free)" : "Standard (Non-Elevated)";

    // MARK: - Key & Mouse Bindings Properties

    public bool HasKeychronDevices => _keychronDevices.Count > 0;
    public string ConnectedKeychronText => _keychronDevices.Count > 0
        ? string.Join(" \u00b7 ", _keychronDevices)
        : "Applies whenever this PC sends keyboard & mouse input to the Mac (Pixel uses 1:1 HID).";

    public int ActivePresetInt
    {
        get
        {
            if (_cfg.Bindings.ValueEquals(KeyBindingsConfig.Preset(WinBindingPreset.WinToMacSmart))) return 0;
            if (_cfg.Bindings.ValueEquals(KeyBindingsConfig.Preset(WinBindingPreset.Passthrough))) return 1;
            if (_cfg.Bindings.ValueEquals(KeyBindingsConfig.Preset(WinBindingPreset.BottomRowMac))) return 2;
            return -1;
        }
    }

    public bool InspectInputEnabled
    {
        get => _inspectInputEnabled;
        set
        {
            if (_inspectInputEnabled == value) return;
            _inspectInputEnabled = value;
            Input.SetInspectMode(value);
            if (!value)
            {
                _highlightedModSlot = -1;
                _highlightedMouseSlot = -1;
                OnPropertyChanged(nameof(HighlightedModSlot));
                OnPropertyChanged(nameof(HighlightedMouseSlot));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(InspectButtonText));
        }
    }

    public string InspectButtonText => _inspectInputEnabled
        ? "Inspecting \u2014 Press Any Key / Side Btn"
        : "Inspect Live Input";

    public bool HasInspectedEvents => InspectedEvents.Count > 0;
    public int HighlightedModSlot => _highlightedModSlot;
    public int HighlightedMouseSlot => _highlightedMouseSlot;

    public MacKeyTarget BindLeftCtrl { get => _cfg.Bindings.LeftCtrl; set { if (_cfg.Bindings.LeftCtrl == value) return; _cfg.Bindings.LeftCtrl = value; CommitBindingChange(); } }
    public MacKeyTarget BindLeftWin { get => _cfg.Bindings.LeftWin; set { if (_cfg.Bindings.LeftWin == value) return; _cfg.Bindings.LeftWin = value; CommitBindingChange(); } }
    public MacKeyTarget BindLeftAlt { get => _cfg.Bindings.LeftAlt; set { if (_cfg.Bindings.LeftAlt == value) return; _cfg.Bindings.LeftAlt = value; CommitBindingChange(); } }
    public MacKeyTarget BindRightAlt { get => _cfg.Bindings.RightAlt; set { if (_cfg.Bindings.RightAlt == value) return; _cfg.Bindings.RightAlt = value; CommitBindingChange(); } }
    public MacKeyTarget BindRightWin { get => _cfg.Bindings.RightWin; set { if (_cfg.Bindings.RightWin == value) return; _cfg.Bindings.RightWin = value; CommitBindingChange(); } }
    public MacKeyTarget BindRightCtrl { get => _cfg.Bindings.RightCtrl; set { if (_cfg.Bindings.RightCtrl == value) return; _cfg.Bindings.RightCtrl = value; CommitBindingChange(); } }
    public MacKeyTarget BindAppsMenu { get => _cfg.Bindings.AppsMenu; set { if (_cfg.Bindings.AppsMenu == value) return; _cfg.Bindings.AppsMenu = value; CommitBindingChange(); } }
    public MacKeyTarget BindCapsLock { get => _cfg.Bindings.CapsLock; set { if (_cfg.Bindings.CapsLock == value) return; _cfg.Bindings.CapsLock = value; CommitBindingChange(); } }
    public WinMouseButtonAction BindMouseMiddle { get => _cfg.Bindings.MouseMiddle; set { if (_cfg.Bindings.MouseMiddle == value) return; _cfg.Bindings.MouseMiddle = value; CommitBindingChange(); } }
    public WinMouseButtonAction BindMouseSide1 { get => _cfg.Bindings.MouseSide1; set { if (_cfg.Bindings.MouseSide1 == value) return; _cfg.Bindings.MouseSide1 = value; CommitBindingChange(); } }
    public WinMouseButtonAction BindMouseSide2 { get => _cfg.Bindings.MouseSide2; set { if (_cfg.Bindings.MouseSide2 == value) return; _cfg.Bindings.MouseSide2 = value; CommitBindingChange(); } }

    public void ApplyBindingPreset(WinBindingPreset preset)
    {
        _cfg.Bindings = KeyBindingsConfig.Preset(preset);
        CommitBindingChange();
    }

    public void ClearInspectedEvents()
    {
        InspectedEvents.Clear();
        _highlightedModSlot = -1;
        _highlightedMouseSlot = -1;
        OnPropertyChanged(nameof(HasInspectedEvents));
        OnPropertyChanged(nameof(HighlightedModSlot));
        OnPropertyChanged(nameof(HighlightedMouseSlot));
    }

    private void CommitBindingChange()
    {
        bool smartSwap = _cfg.Bindings.LeftCtrl == MacKeyTarget.LeftCmd && _cfg.Bindings.LeftWin == MacKeyTarget.LeftCtrl;
        if (_cfg.SwapCmdCtrl != smartSwap)
        {
            _cfg.SwapCmdCtrl = smartSwap;
            OnPropertyChanged(nameof(SwapCmdCtrl));
        }
        SaveAndApply();
        RaiseBindingProps();
    }

    private void OnInputInspected(InspectedInputEvent ev)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (!_inspectInputEnabled) return;
            InspectedEvents.Insert(0, new InspectedEventVm
            {
                Kind = ev.Kind,
                SourceText = ev.SourceText,
                TargetText = ev.TargetText
            });
            while (InspectedEvents.Count > 5)
                InspectedEvents.RemoveAt(InspectedEvents.Count - 1);

            _highlightedModSlot = ev.ModSlot.HasValue ? (int)ev.ModSlot.Value : -1;
            _highlightedMouseSlot = ev.MouseSlot.HasValue ? (int)ev.MouseSlot.Value : -1;
            OnPropertyChanged(nameof(HasInspectedEvents));
            OnPropertyChanged(nameof(HighlightedModSlot));
            OnPropertyChanged(nameof(HighlightedMouseSlot));
        });
    }

    // MARK: - UI Navigation & Flyout State

    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (_selectedTab == value) return;
            _selectedTab = value;
            if (_selectedTab != 1 && _inspectInputEnabled)
                InspectInputEnabled = false;
            OnPropertyChanged();
            LayoutNeedsUpdate?.Invoke();
        }
    }

    public bool ShowEndpoints
    {
        get => _showEndpoints;
        set { if (_showEndpoints == value) return; _showEndpoints = value; OnPropertyChanged(); OnPropertyChanged(nameof(EndpointsChevron)); }
    }

    public string EndpointsChevron => _showEndpoints ? "\uE70E" : "\uE70D";

    public bool ShowUsb4Help
    {
        get => _showUsb4Help;
        set { if (_showUsb4Help == value) return; _showUsb4Help = value; OnPropertyChanged(); OnPropertyChanged(nameof(Usb4HelpButtonText)); }
    }

    public string Usb4HelpButtonText => _showUsb4Help ? "Hide" : "Setup";

    public RemoteTarget BenchTarget
    {
        get => _benchTarget;
        set
        {
            if (_benchTarget == value) return;
            _benchTarget = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BenchTargetInt));
            OnPropertyChanged(nameof(CanRunBench));
        }
    }

    public int BenchTargetInt => (int)_benchTarget;

    public int BenchRateHz
    {
        get => _benchRateHz;
        set { if (_benchRateHz == value) return; _benchRateHz = value; OnPropertyChanged(); }
    }

    public bool BenchRunning
    {
        get => _benchRunning;
        private set { if (_benchRunning == value) return; _benchRunning = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanRunBench)); OnPropertyChanged(nameof(RunBenchButtonText)); }
    }

    public bool CanRunBench => !_benchRunning && (_benchTarget == RemoteTarget.Pixel ? _pixelActiveTransport.HasValue : _activeTransport.HasValue);
    public string RunBenchButtonText => _benchRunning ? "Testing\u2026" : "Run Quick Test";

    // MARK: - Live Status & Visual Bindings

    public PeerPathInfo? ActivePathInfo =>
        _activeTransport.HasValue && _latestPaths.TryGetValue(_activeTransport.Value, out var p) ? p : null;

    public bool MacAlive => ActivePathInfo?.IsAlive == true;

    public string MacStatusLineText
    {
        get
        {
            var info = ActivePathInfo;
            if (info != null && info.IsAlive)
            {
                string rtt = info.LastRttMs.HasValue ? $" \u00b7 {info.LastRttMs.Value:F1} ms" : "";
                string res = (info.ScreenW > 0 && info.ScreenH > 0) ? $" \u00b7 {info.ScreenW}\u00d7{info.ScreenH}" : "";
                return $"{info.Tag.ShortBadge()} ({info.Ip}){rtt}{res}";
            }
            return "Offline \u2014 waiting for Mac on UDP :48890";
        }
    }

    public System.Windows.Media.Brush MacDotBrush
    {
        get
        {
            var info = ActivePathInfo;
            if (info == null || !info.IsAlive) return OfflineDotBrush;
            var band = LatencyClassifier.Classify(info.LastRttMs, true);
            return band switch
            {
                LatencyBand.Fast => GreenBrush,
                LatencyBand.Medium => YellowBrush,
                _ => RedBrush
            };
        }
    }

    public LatencyBand CurrentBand
    {
        get
        {
            var info = ActivePathInfo;
            if (info != null && info.IsAlive)
                return LatencyClassifier.Classify(info.LastRttMs, true);
            var px = PixelActivePathInfo;
            if (_cfg.PixelEnabled && px != null && px.IsAlive)
                return LatencyClassifier.Classify(px.LastRttMs, true);
            return LatencyBand.Offline;
        }
    }

    public bool ControllingRemote => _controllingRemote;
    public RemoteTarget ActiveRemoteTarget => _activeRemoteTarget;
    public bool ControlledByRemote => _controlledByRemote;
    public bool IsAnyRemoteActive => _controllingRemote || _controlledByRemote;
    public bool CanJumpToMac => _cfg.Enabled && (_cfg.Role == WarpRole.Host || _cfg.Role == WarpRole.Dual) && _activeTransport.HasValue && !IsAnyRemoteActive;
    public string JumpButtonText => "Jump to Mac";

    public string RoleHintText => _cfg.Role switch
    {
        WarpRole.Dual => "Push past your edge to control Mac or Pixel, or cross from Mac to control this PC.",
        WarpRole.Host => "This PC's keyboard & mouse cross over to control Mac & Pixel.",
        _ => "Listening for input from Mac as host."
    };

    public string StatusBadgeText
    {
        get
        {
            if (!_cfg.Enabled) return "PAUSED";
            if (UdpBindError != null) return "NO UDP";
            if (_controllingRemote) return _activeRemoteTarget.ActiveBadge();
            if (_controlledByRemote) return "FROM MAC";
            if (_activeTransport.HasValue) return _activeTransport.Value.ShortBadge();
            if (_cfg.PixelEnabled && _pixelActiveTransport.HasValue) return $"PX\u00b7{_pixelActiveTransport.Value.ShortBadge()}";
            return "OFFLINE";
        }
    }

    private PeerPathInfo? DisplayedRttPathInfo =>
        (_controllingRemote && _activeRemoteTarget == RemoteTarget.Pixel)
            ? PixelActivePathInfo
            : (ActivePathInfo ?? (_cfg.PixelEnabled ? PixelActivePathInfo : null));

    private LatencyBand LiveRttBand
    {
        get
        {
            var info = DisplayedRttPathInfo;
            return LatencyClassifier.Classify(info?.LastRttMs, info?.IsAlive == true);
        }
    }

    public string LiveRttBadgeText
    {
        get
        {
            var info = DisplayedRttPathInfo;
            return (info != null && info.IsAlive && info.LastRttMs.HasValue)
                ? $"{info.LastRttMs.Value:F1} ms"
                : "";
        }
    }

    public bool HasLiveRtt => !string.IsNullOrEmpty(LiveRttBadgeText);

    public System.Windows.Media.Brush LiveRttFgBrush => LiveRttBand switch
    {
        LatencyBand.Fast => PrimaryTextBrush,
        LatencyBand.Medium => YellowBrush,
        _ => RedBrush
    };

    public System.Windows.Media.Brush LiveRttBgBrush => LiveRttBand switch
    {
        LatencyBand.Fast => NeutralSoftBrush,
        LatencyBand.Medium => YellowSoftBrush,
        _ => RedSoftBrush
    };

    public string StatusSubtitle
    {
        get
        {
            if (_controllingRemote && _activeRemoteTarget == RemoteTarget.Pixel && PixelActivePathInfo is { IsAlive: true } pxAct)
                return $"{pxAct.OsName} \u00b7 {pxAct.Ip} \u00b7 {pxAct.ScreenW}\u00d7{pxAct.ScreenH}";
            if (ActivePathInfo is { IsAlive: true } macInfo)
            {
                if (_cfg.PixelEnabled && PixelActivePathInfo is { IsAlive: true } pxInfo)
                    return $"{macInfo.OsName} + Pixel ({pxInfo.Tag.ShortBadge()})";
                return $"{macInfo.OsName} \u00b7 {macInfo.Ip} \u00b7 {macInfo.ScreenW}\u00d7{macInfo.ScreenH}";
            }
            if (_cfg.PixelEnabled && PixelActivePathInfo is { IsAlive: true } pxOnly)
                return $"{pxOnly.OsName} \u00b7 {pxOnly.Ip} \u00b7 {pxOnly.ScreenW}\u00d7{pxOnly.ScreenH}";
            if (UdpBindError != null) return $"UDP :{Udp.BoundPort} unavailable \u00b7 see warp_diagnostics";
            return "Waiting for Mac or Pixel on UDP :48890\u2026";
        }
    }

    /// <summary>Why UDP 48890 could not be bound at startup; null when the engine is listening.</summary>
    public string? UdpBindError => Udp.BindError;

    public System.Windows.Media.Imaging.BitmapImage HeaderIconImage => WarpKMWin.UI.TrayIconRenderer.GetWpfHeaderIcon(IsAnyRemoteActive);

    public System.Windows.Media.Brush StatusBrush
    {
        get
        {
            if (!_cfg.Enabled) return GrayBrush;
            if (IsAnyRemoteActive) return CyanBrush;
            return CurrentBand switch
            {
                LatencyBand.Fast => GreenBrush,
                LatencyBand.Medium => YellowBrush,
                _ => RedBrush
            };
        }
    }

    public System.Windows.Media.Brush StatusSoftBrush
    {
        get
        {
            if (!_cfg.Enabled) return GraySoftBrush;
            if (IsAnyRemoteActive) return CyanSoftBrush;
            return CurrentBand switch
            {
                LatencyBand.Fast => GreenSoftBrush,
                LatencyBand.Medium => YellowSoftBrush,
                _ => RedSoftBrush
            };
        }
    }

    public bool Usb4BridgeUp => _usb4.BridgeUp;
    public string Usb4StatusText => _usb4.BridgeUp
        ? $"USB4/TB4 Active ({_usb4.LocalIp ?? _usb4.InterfaceName})"
        : "USB4/TB4 Direct: plug cable for ~0.2ms link";

    public bool Usb4Alive => PathAlive(TransportTag.Usb4);
    public bool LanAlive => PathAlive(TransportTag.Lan);
    public bool TsAlive => PathAlive(TransportTag.Tailscale);

    public bool Usb4Selected => _activeTransport == TransportTag.Usb4;
    public bool LanSelected => _activeTransport == TransportTag.Lan;
    public bool TsSelected => _activeTransport == TransportTag.Tailscale;

    public string Usb4RttText => PathRttText(TransportTag.Usb4);
    public string LanRttText => PathRttText(TransportTag.Lan);
    public string TsRttText => PathRttText(TransportTag.Tailscale);

    public System.Windows.Media.Brush Usb4DotBrush => PathDotBrush(TransportTag.Usb4);
    public System.Windows.Media.Brush LanDotBrush => PathDotBrush(TransportTag.Lan);
    public System.Windows.Media.Brush TsDotBrush => PathDotBrush(TransportTag.Tailscale);

    public int LivePacketsPerSec => _livePacketsPerSec;
    public bool HasLivePackets => _livePacketsPerSec > 0;
    public string LivePacketsText => $"{_livePacketsPerSec} pkt/s";

    public string TrayTooltip
    {
        get
        {
            if (!_cfg.Enabled) return "WarpKM \u2014 Paused";
            if (_controllingRemote) return $"WarpKM \u00b7 {_activeRemoteTarget.ActiveBadge()}";
            if (_controlledByRemote) return "WarpKM \u00b7 FROM MAC";
            var info = ActivePathInfo;
            if (info != null && info.IsAlive)
            {
                string rtt = info.LastRttMs.HasValue ? $" \u00b7 {info.LastRttMs.Value:F1}ms" : "";
                string px = (_cfg.PixelEnabled && PixelAlive) ? " + Pixel" : "";
                return $"WarpKM \u00b7 {info.Tag.DisplayLabel()} ({info.Ip}){rtt}{px} \u00b7 [{LatencyClassifier.Label(CurrentBand)}]";
            }
            var pxInfo = PixelActivePathInfo;
            if (_cfg.PixelEnabled && pxInfo != null && pxInfo.IsAlive)
            {
                string prtt = pxInfo.LastRttMs.HasValue ? $" \u00b7 {pxInfo.LastRttMs.Value:F1}ms" : "";
                return $"WarpKM \u00b7 Pixel {pxInfo.Tag.ShortBadge()} ({pxInfo.Ip}){prtt}";
            }
            return "WarpKM \u00b7 Offline (waiting for Mac / Pixel)";
        }
    }

    // MARK: - Benchmark Properties

    public bool HasBenchmark => _latestBench != null;
    public bool HasCompareResults => CompareRows.Count > 1;
    public string BenchHeaderText => _latestBench == null ? "" : $"{_latestBench.TargetLabel} \u00b7 {_latestBench.TransportLabel} ({_latestBench.PeerIp}) \u00b7 {_latestBench.RateHz} Hz";
    public string BenchLossText => _latestBench == null ? "" : $"Loss: {_latestBench.LossPct:F1}%";
    public bool BenchHasLoss => _latestBench != null && _latestBench.LossPct > 0;
    public string BenchP50Text => _latestBench == null ? "--" : $"{_latestBench.P50Ms:F2} ms";
    public string BenchP95Text => _latestBench == null ? "--" : $"{_latestBench.P95Ms:F2} ms";
    public string BenchP99Text => _latestBench == null ? "--" : $"{_latestBench.P99Ms:F2} ms";
    public string BenchJitterText => _latestBench == null ? "--" : $"{_latestBench.JitterMs:F2} ms";
    public string BenchOneWayText => _latestBench == null ? "--" : $"{_latestBench.OneWayP50Ms:F2} ms";
    public string BenchFramesText => _latestBench == null ? "--" : $"{_latestBench.FramesAt240Hz:F2} fr";
    public string BenchFooterText => _latestBench == null ? "" : $"Min {_latestBench.MinMs:F2}ms \u00b7 Max {_latestBench.MaxMs:F2}ms \u00b7 \u03c3 {_latestBench.StdDevMs:F2}ms \u00b7 Peer {_latestBench.PeerProcUs:F0}\u00b5s";

    public PointCollection SparklinePoints { get; private set; } = new();
    public double SparklineP50Y { get; private set; } = 32;

    // MARK: - Actions

    public void JumpToMac() => Input.JumpToRemoteNow(RemoteTarget.Mac);
    public void JumpToPixel() => Input.JumpToRemoteNow(RemoteTarget.Pixel);
    public void ForceRelease() => Input.ForceReleaseToLocal();

    public async Task StartPixelPeerDaemonAsync()
    {
        if (PixelDaemonBusy) return;
        PixelDaemonBusy = true;
        try
        {
            await SystemHelpers.StartPixelPeerDaemonAsync(_cfg.LanPeerIp, _cfg.TailscalePeerIp, _cfg.PairingSecret, _cfg.AndroidSerial, _cfg.AndroidBinarySha256, _cfg.AndroidClipboardBridge);
            Udp.TickHeartbeatAndProbe();
        }
        finally
        {
            PixelDaemonBusy = false;
        }
    }

    public async Task<BenchmarkResult?> RunQuickBenchmarkAsync(int? rateHz = null, TransportTag? tag = null, RemoteTarget? targetOverride = null)
    {
        if (BenchRunning) return null;
        int hz = rateHz ?? BenchRateHz;
        var tgt = targetOverride ?? BenchTarget;
        BenchRunning = true;
        try
        {
            var res = await Udp.RunBenchmarkAsync(tgt, tag, hz, 200);
            if (res != null)
            {
                _latestBench = res;
                BuildSparkline(res);
                RaiseBenchProps();
            }
            return res;
        }
        finally
        {
            BenchRunning = false;
        }
    }

    public async Task<List<BenchmarkResult>> RunCompareTransportsAsync(int? rateHz = null, RemoteTarget? targetOverride = null)
    {
        var results = new List<BenchmarkResult>();
        if (BenchRunning) return results;
        int hz = rateHz ?? BenchRateHz;
        var tgt = targetOverride ?? BenchTarget;
        BenchRunning = true;
        CompareRows.Clear();
        OnPropertyChanged(nameof(HasCompareResults));

        try
        {
            var snap = tgt == RemoteTarget.Pixel ? Udp.GetPixelSnapshot() : Udp.GetSnapshot();
            var candidates = tgt == RemoteTarget.Pixel
                ? new[] { TransportTag.Lan, TransportTag.Tailscale }
                : new[] { TransportTag.Usb4, TransportTag.Lan, TransportTag.Tailscale };
            var alive = candidates.Where(t => snap.Paths.TryGetValue(t, out var p) && p.IsAlive).ToList();

            foreach (var tag in alive)
            {
                var r = await Udp.RunBenchmarkAsync(tgt, tag, hz, 150);
                if (r != null)
                {
                    results.Add(r);
                    CompareRows.Add(new CompareRowVm
                    {
                        TransportLabel = r.TransportLabel,
                        P50Text = $"p50 {r.P50Ms:F2}ms",
                        P99Text = $"p99 {r.P99Ms:F2}ms",
                        JitterText = $"jit {r.JitterMs:F2}ms"
                    });
                }
            }

            if (results.Count > 0)
            {
                _latestBench = results[0];
                BuildSparkline(results[0]);
                RaiseBenchProps();
            }
            OnPropertyChanged(nameof(HasCompareResults));
            return results;
        }
        finally
        {
            BenchRunning = false;
        }
    }

    // MARK: - Internal Handlers

    private void OnPathsUpdated(Dictionary<TransportTag, PeerPathInfo> newPaths, TransportTag? active)
    {
        _dispatcher.BeginInvoke(() =>
        {
            _latestPaths = newPaths;
            var activeInfo = active.HasValue && newPaths.TryGetValue(active.Value, out var p) ? p : null;
            var band = LatencyClassifier.Classify(activeInfo?.LastRttMs, activeInfo?.IsAlive == true);
            string aliveFlags = $"{(PathAlive(TransportTag.Usb4) ? '1' : '0')}{(PathAlive(TransportTag.Lan) ? '1' : '0')}{(PathAlive(TransportTag.Tailscale) ? '1' : '0')}";
            string bandKey = $"{(byte?)active ?? 0}|{band}|{aliveFlags}";

            bool bandChanged = bandKey != _lastBandKey;
            _lastBandKey = bandKey;
            bool transportChanged = _activeTransport != active;
            _activeTransport = active;

            if (_isFlyoutVisible || bandChanged || transportChanged)
            {
                RaisePathProps();
                RaiseStatusProps();
            }
            if (bandChanged || transportChanged)
            {
                TrayNeedsUpdate?.Invoke();
            }
        });
    }

    private void OnPixelPathsUpdated(Dictionary<TransportTag, PeerPathInfo> newPaths, TransportTag? active)
    {
        _dispatcher.BeginInvoke(() =>
        {
            _latestPixelPaths = newPaths;
            var activeInfo = active.HasValue && newPaths.TryGetValue(active.Value, out var p) ? p : null;
            string aliveFlags = $"{(newPaths.TryGetValue(TransportTag.Lan, out var l) && l.IsAlive ? '1' : '0')}{(newPaths.TryGetValue(TransportTag.Tailscale, out var t) && t.IsAlive ? '1' : '0')}";
            string key = $"{(byte?)active ?? 0}|{(activeInfo?.IsAlive == true ? '1' : '0')}|{aliveFlags}";
            bool changed = key != _lastPixelBandKey;
            _lastPixelBandKey = key;
            bool transportChanged = _pixelActiveTransport != active;
            _pixelActiveTransport = active;

            if (_isFlyoutVisible || changed || transportChanged)
            {
                RaisePixelProps();
                RaiseStatusProps();
            }
            if (changed || transportChanged)
            {
                TrayNeedsUpdate?.Invoke();
            }
        });
    }

    private void OnRoleSyncReceived(WarpRole remoteRole, CrossingEdge remoteEdge)
    {
        _dispatcher.BeginInvoke(() =>
        {
            _applyingRemoteRoleSync = true;
            try
            {
                Role = remoteRole;
                CrossingEdge = remoteEdge;
                SystemHelpers.Log($"[role] Synced from Mac: role={remoteRole} edge={remoteEdge}");
            }
            finally
            {
                _applyingRemoteRoleSync = false;
            }
        });
    }

    /// <summary>
    /// Stores a peer route typed into the flyout or set by an agent. Only IP literals and "" are
    /// accepted (the engine ignores anything else); an invalid value is dropped and the box shows
    /// the stored address again (ENG-15).
    /// </summary>
    private void SetPeerIp(string? value, string current, Action<string> store, [CallerMemberName] string? propertyName = null)
    {
        string? ip = PeerAddress.Normalize(value);
        if (ip == null)
        {
            SystemHelpers.Log($"[config] {propertyName} not changed: the value is not an IPv4 or IPv6 address");
            OnPropertyChanged(propertyName);
            return;
        }
        if (ip == current)
        {
            if (!string.Equals(value, ip, StringComparison.Ordinal)) OnPropertyChanged(propertyName);
            return;
        }
        store(ip);
        SaveAndApply();
        OnPropertyChanged(propertyName);
    }

    /// <summary>
    /// Applies the settings to the engines now and schedules the config.json write, so a burst of
    /// changes (slider ticks, canvas drags, multi-field agent updates) is written once (PERF-3).
    /// </summary>
    private void SaveAndApply(bool syncPeerRole = false)
    {
        _configSave.Request();
        ApplyConfig(syncPeerRole);
    }

    /// <summary>Writes a scheduled settings change to config.json now, if one is waiting.</summary>
    public void FlushPendingConfigSave() => _configSave.Flush();

    /// <summary>
    /// Writes config.json now, replacing any scheduled write. Returns false when nothing was saved
    /// (for example when config.json could not be read at startup).
    /// </summary>
    public bool SaveConfigNow()
    {
        _configSave.Cancel();
        return _cfg.Save();
    }

    private void ApplyConfig(bool syncPeerRole)
    {
        Udp.SetPairingSecret(_cfg.PairingSecret);
        // UpdateConfig refreshes the local addresses and sends a HELLO/PING burst to every route,
        // so it only runs when a setting it uses changed, not for every slider tick (PERF-3).
        var routes = UdpRouteSettings.From(_cfg);
        if (routes != _appliedUdpRoutes)
        {
            _appliedUdpRoutes = routes;
            Udp.UpdateConfig(
                _cfg.Transport, _cfg.Role,
                _cfg.Usb4PeerIp, _cfg.LanPeerIp, _cfg.TailscalePeerIp,
                _cfg.PixelEnabled, _cfg.PixelLanIp, _cfg.PixelTailscaleIp);
        }
        Input.UpdateSettings(_cfg);
        if (syncPeerRole)
        {
            Udp.SendRoleSyncToPeer(_cfg.Role.ComplementaryPeerRole(), _cfg.CrossingEdge.Opposite());
        }
    }

    private void BuildSparkline(BenchmarkResult res)
    {
        const double w = 380.0;
        const double h = 68.0;
        var samples = res.SamplesMs;
        double maxVal = Math.Max(samples.Count > 0 ? samples.Max() : 10.0, Math.Max(res.P99Ms * 1.15, 1.0));
        SparklineP50Y = h - (res.P50Ms / maxVal) * (h - 8.0) - 4.0;

        var pts = new PointCollection();
        if (samples.Count > 1)
        {
            double step = (w - 8.0) / (samples.Count - 1);
            for (int i = 0; i < samples.Count; i++)
            {
                double x = 4.0 + i * step;
                double y = h - (Math.Min(samples[i], maxVal) / maxVal) * (h - 8.0) - 4.0;
                pts.Add(new System.Windows.Point(x, y));
            }
        }
        pts.Freeze();
        SparklinePoints = pts;
    }

    private bool PathAlive(TransportTag tag) => _latestPaths.TryGetValue(tag, out var p) && p.IsAlive;

    private string PathRttText(TransportTag tag)
    {
        if (!_latestPaths.TryGetValue(tag, out var p) || !p.IsAlive) return "offline";
        return p.LastRttMs.HasValue ? $"{p.LastRttMs.Value:F1}ms" : "up";
    }

    private System.Windows.Media.Brush PathDotBrush(TransportTag tag)
    {
        if (!_latestPaths.TryGetValue(tag, out var p) || !p.IsAlive)
            return OfflineDotBrush;
        var band = LatencyClassifier.Classify(p.LastRttMs, true);
        return band switch
        {
            LatencyBand.Fast => GreenBrush,
            LatencyBand.Medium => YellowBrush,
            _ => RedBrush
        };
    }

    // MARK: - Local IPC Command Handler (1:1 Parity with the macOS CLI socket)

    /// <summary>
    /// Arguments of the <c>bench</c> and <c>compare</c> CLI verbs, in any order as on macOS
    /// (COR-30): a rate of 50-2000 Hz (default 500), a target (default the Mac) and, for bench, a
    /// transport. parts[0] is the verb.
    /// </summary>
    internal static (int Hz, RemoteTarget Target, TransportTag? Tag) ParseBenchArgs(IReadOnlyList<string> parts)
    {
        int hz = 500;
        RemoteTarget target = RemoteTarget.Mac;
        TransportTag? tag = null;
        for (int i = 1; i < parts.Count; i++)
        {
            string arg = parts[i].ToLowerInvariant();
            if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 50 && n <= 2000) hz = n;
            else if (arg is "pixel" or "android") target = RemoteTarget.Pixel;
            else if (arg is "mac" or "macbook" or "legion") target = RemoteTarget.Mac;
            else if (arg is "usb4" or "tb4") tag = TransportTag.Usb4;
            else if (arg is "lan" or "wifi") tag = TransportTag.Lan;
            else if (arg is "ts" or "tailscale") tag = TransportTag.Tailscale;
        }
        return (hz, target, tag);
    }

    private async Task<string> HandleIpcCommandAsync(string raw)
    {
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts.Length > 0 ? parts[0].ToLowerInvariant() : "status";

        switch (cmd)
        {
            case "status":
                var snap = Udp.GetSnapshot();
                var pxSnap = Udp.GetPixelSnapshot();
                var paths = snap.Paths.ToDictionary(
                    kv => kv.Key.ShortBadge(),
                    kv => new
                    {
                        ip = kv.Value.Ip,
                        port = kv.Value.Port,
                        alive = kv.Value.IsAlive,
                        rtt_ms = kv.Value.LastRttMs,
                        screen = $"{kv.Value.ScreenW}x{kv.Value.ScreenH}",
                        os = kv.Value.OsName
                    });
                var pxPaths = pxSnap.Paths.ToDictionary(
                    kv => kv.Key.ShortBadge(),
                    kv => new
                    {
                        ip = kv.Value.Ip,
                        port = kv.Value.Port,
                        alive = kv.Value.IsAlive,
                        rtt_ms = kv.Value.LastRttMs,
                        screen = $"{kv.Value.ScreenW}x{kv.Value.ScreenH}",
                        os = kv.Value.OsName
                    });
                var displays = Input.AllDisplaysMetrics().Select(d => new
                {
                    device = d.DeviceName,
                    primary = d.IsMain,
                    rect = $"{d.X},{d.Y},{d.W}x{d.H}",
                    physical_mm = $"{d.PhysicalWmm:0}x{d.PhysicalHmm:0}",
                    diagonal_in = Math.Round(d.DiagonalInches, 1)
                }).ToList();

                var payload = new
                {
                    version = WarpKMAgentServer.ServerVersion,
                    enabled = _cfg.Enabled,
                    locked_to_current = _cfg.LockToCurrent,
                    mcp_port = AgentServer?.Port ?? WarpKMAgentServer.ResolvePort(_cfg),
                    mcp_enabled = _cfg.AgentMcpEnabled,
                    role = _cfg.Role.ToString().ToLowerInvariant(),
                    transport_pref = _cfg.Transport.ToString().ToLowerInvariant(),
                    active_transport = snap.Active?.ShortBadge() ?? "none",
                    controlling_remote = _controllingRemote,
                    active_target = _activeRemoteTarget.ToString().ToLowerInvariant(),
                    controlled_by_remote = _controlledByRemote,
                    elevated = _isElevated,
                    edge = _cfg.CrossingEdge.ToString(),
                    mac_portal = new
                    {
                        position = Math.Round(_cfg.MacPortal.ClampedPosition, 2),
                        span = Math.Round(_cfg.MacPortal.ClampedSpan, 2),
                        start = Math.Round(_cfg.MacPortal.Start, 3),
                        end = Math.Round(_cfg.MacPortal.End, 3),
                        physical_inches = _cfg.MacPortal.PhysicalInches
                    },
                    polling_hz = _cfg.PollingRateHz,
                    sensitivity = _cfg.Sensitivity,
                    barrier_ms = _cfg.BarrierMs,
                    swap_cmd_ctrl = _cfg.SwapCmdCtrl,
                    clipboard_sync = _cfg.ClipboardSync,
                    usb4_bridge_up = _usb4.BridgeUp,
                    usb4_local_ip = _usb4.LocalIp ?? "",
                    displays,
                    paths,
                    pixel = new
                    {
                        enabled = _cfg.PixelEnabled,
                        edge = _cfg.PixelEdge.Label(),
                        portal = new
                        {
                            position = Math.Round(_cfg.PixelPortal.ClampedPosition, 2),
                            span = Math.Round(_cfg.PixelPortal.ClampedSpan, 2),
                            start = Math.Round(_cfg.PixelPortal.Start, 3),
                            end = Math.Round(_cfg.PixelPortal.End, 3),
                            physical_inches = _cfg.PixelPortal.PhysicalInches
                        },
                        active_transport = pxSnap.Active?.ShortBadge() ?? "none",
                        paths = pxPaths
                    }
                };
                return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });

            case "bindings":
                return JsonSerializer.Serialize(_cfg.Bindings, BindingsJsonOpts);

            case "preset":
                if (parts.Length > 1)
                {
                    WinBindingPreset? np = parts[1].ToLowerInvariant() switch
                    {
                        "wintomacsmart" or "smart" => WinBindingPreset.WinToMacSmart,
                        "passthrough" or "raw" or "1:1" => WinBindingPreset.Passthrough,
                        "bottomrowmac" or "bottomrow" => WinBindingPreset.BottomRowMac,
                        _ => null
                    };
                    if (np.HasValue)
                    {
                        await _dispatcher.InvokeAsync(() => ApplyBindingPreset(np.Value));
                        return $"{{\"ok\":true,\"preset\":\"{np.Value}\"}}";
                    }
                }
                return "{\"error\":\"usage: preset winToMacSmart|passthrough|bottomRowMac\"}";

            case "bench":
                var (hz, benchTgt, tag) = ParseBenchArgs(parts);
                var benchRes = await _dispatcher.InvokeAsync(() => RunQuickBenchmarkAsync(hz, tag, benchTgt)).Task.Unwrap();
                return benchRes != null
                    ? JsonSerializer.Serialize(benchRes)
                    : "{\"error\":\"no alive peer for benchmark\"}";

            case "compare":
                var (chz, cmpTgt, _) = ParseBenchArgs(parts);
                var list = await _dispatcher.InvokeAsync(() => RunCompareTransportsAsync(chz, cmpTgt)).Task.Unwrap();
                return JsonSerializer.Serialize(list);

            case "role":
                if (parts.Length > 1)
                {
                    WarpRole? nr = parts[1].ToLowerInvariant() switch
                    {
                        "dual" => WarpRole.Dual,
                        "host" => WarpRole.Host,
                        "client" => WarpRole.Client,
                        _ => null
                    };
                    if (nr.HasValue)
                    {
                        await _dispatcher.InvokeAsync(() => Role = nr.Value);
                        return $"{{\"ok\":true,\"role\":\"{nr.Value.ToString().ToLowerInvariant()}\"}}";
                    }
                }
                return "{\"error\":\"usage: role dual|host|client\"}";

            case "transport":
                if (parts.Length > 1)
                {
                    TransportPreference? np = parts[1].ToLowerInvariant() switch
                    {
                        "auto" => TransportPreference.Auto,
                        "usb4" => TransportPreference.Usb4,
                        "lan" => TransportPreference.Lan,
                        "ts" or "tailscale" => TransportPreference.Tailscale,
                        _ => null
                    };
                    if (np.HasValue)
                    {
                        await _dispatcher.InvokeAsync(() => Transport = np.Value);
                        return $"{{\"ok\":true,\"transport\":\"{np.Value.ToString().ToLowerInvariant()}\"}}";
                    }
                }
                return "{\"error\":\"usage: transport auto|usb4|lan|tailscale\"}";

            case "edge":
                if (parts.Length > 1 && WkmProto.ParseEdge(parts[1]) is CrossingEdge ne)
                {
                    await _dispatcher.InvokeAsync(() => CrossingEdge = ne);
                    return $"{{\"ok\":true,\"edge\":\"{ne}\"}}";
                }
                return "{\"error\":\"usage: edge left|right|top|bottom\"}";

            case "pixel-edge":
                if (parts.Length > 1 && WkmProto.ParseOptionalEdge(parts[1]) is OptionalCrossingEdge pe)
                {
                    await _dispatcher.InvokeAsync(() => PixelEdge = pe);
                    return $"{{\"ok\":true,\"pixel_edge\":\"{pe.Label()}\"}}";
                }
                return "{\"error\":\"usage: pixel-edge off|left|right|top|bottom\"}";

            case "mac-portal":
            case "legion-portal":
                if (parts.Length >= 3
                    && double.TryParse(parts[1], CultureInfo.InvariantCulture, out double mpos)
                    && double.TryParse(parts[2], CultureInfo.InvariantCulture, out double mspan))
                {
                    double normPos = mpos > 1.0 ? mpos / 100.0 : mpos;
                    double normSpan = mspan > 1.0 ? mspan / 100.0 : mspan;
                    await _dispatcher.InvokeAsync(() => MacPortal = new EdgePortal(normPos, normSpan, 0));
                    return FormattableString.Invariant($"{{\"ok\":true,\"start\":{_cfg.MacPortal.Start:0.000},\"end\":{_cfg.MacPortal.End:0.000}}}");
                }
                return "{\"error\":\"usage: mac-portal <position 0..100> <span 6..100>\"}";

            case "pixel-portal":
                if (parts.Length >= 3
                    && double.TryParse(parts[1], CultureInfo.InvariantCulture, out double ppos)
                    && double.TryParse(parts[2], CultureInfo.InvariantCulture, out double pspan))
                {
                    double normPos = ppos > 1.0 ? ppos / 100.0 : ppos;
                    double normSpan = pspan > 1.0 ? pspan / 100.0 : pspan;
                    await _dispatcher.InvokeAsync(() => PixelPortal = new EdgePortal(normPos, normSpan, 0));
                    return FormattableString.Invariant($"{{\"ok\":true,\"start\":{_cfg.PixelPortal.Start:0.000},\"end\":{_cfg.PixelPortal.End:0.000}}}");
                }
                return "{\"error\":\"usage: pixel-portal <position 0..100> <span 6..100>\"}";

            case "pixel-start":
                _ = _dispatcher.InvokeAsync(() => StartPixelPeerDaemonAsync());
                return "{\"ok\":true,\"starting\":true}";

            case "enable":
                await _dispatcher.InvokeAsync(() => Enabled = true);
                return "{\"ok\":true,\"enabled\":true}";

            case "disable":
            case "pause":
                await _dispatcher.InvokeAsync(() => Enabled = false);
                return "{\"ok\":true,\"enabled\":false}";

            case "rate":
                if (parts.Length > 1)
                {
                    int? parsedRate = parts[1].ToLowerInvariant() switch
                    {
                        "raw" or "0" => 0,
                        "250" => 250,
                        "500" => 500,
                        "1000" or "1k" or "1khz" => 1000,
                        _ => null
                    };
                    if (parsedRate.HasValue)
                    {
                        await _dispatcher.InvokeAsync(() => PollingRateHz = parsedRate.Value);
                        return $"{{\"ok\":true,\"polling_hz\":{parsedRate.Value}}}";
                    }
                }
                return "{\"error\":\"usage: rate 250|500|1000|raw\"}";

            case "barrier":
                if (parts.Length > 1 && int.TryParse(parts[1], out int bms) && bms >= 0 && bms <= 500)
                {
                    await _dispatcher.InvokeAsync(() => BarrierMs = bms);
                    return $"{{\"ok\":true,\"barrier_ms\":{bms}}}";
                }
                return "{\"error\":\"usage: barrier <ms 0..500>\"}";

            case "sensitivity":
                if (parts.Length > 1 && double.TryParse(parts[1], CultureInfo.InvariantCulture, out double sensVal))
                {
                    double clamped = Math.Round(Math.Clamp(sensVal, 0.4, 2.2), 2);
                    await _dispatcher.InvokeAsync(() => Sensitivity = clamped);
                    return FormattableString.Invariant($"{{\"ok\":true,\"sensitivity\":{clamped:0.00}}}");
                }
                return "{\"error\":\"usage: sensitivity <0.4..2.2>\"}";

            case "release":
                await _dispatcher.InvokeAsync(ForceRelease);
                return "{\"ok\":true}";

            case "jump":
                var jtgt = (parts.Length > 1 && parts[1].ToLowerInvariant() is "pixel" or "android")
                    ? RemoteTarget.Pixel : RemoteTarget.Mac;
                if (!Udp.IsPeerAlive(jtgt))
                    return $"{{\"error\":\"target {jtgt.ToString().ToLowerInvariant()} is offline\"}}";
                await _dispatcher.InvokeAsync(() => Input.JumpToRemoteNow(jtgt));
                return $"{{\"ok\":true,\"target\":\"{jtgt.ToString().ToLowerInvariant()}\"}}";

            case "help":
                return JsonSerializer.Serialize(new
                {
                    commands = new[]
                    {
                        "status", "enable", "disable|pause", "role dual|host|client",
                        "transport auto|usb4|lan|ts", "edge left|right|top|bottom",
                        "pixel-edge off|left|right|top|bottom",
                        "mac-portal <pos 0..100> <span 6..100>",
                        "pixel-portal <pos 0..100> <span 6..100>",
                        "rate 250|500|1000|raw", "barrier <ms>", "sensitivity <0.4..2.2>",
                        "jump [mac|pixel]", "release", "pixel-start",
                        "bench [hz] [mac|pixel] [usb4|lan|ts]", "compare [hz] [mac|pixel]",
                        "bindings", "preset winToMacSmart|passthrough|bottomRowMac"
                    }
                }, new JsonSerializerOptions { WriteIndented = true });

            default:
                return "{\"error\":\"unknown command (try help)\"}";
        }
    }

    private void RaiseBindingProps()
    {
        OnPropertyChanged(nameof(ActivePresetInt));
        OnPropertyChanged(nameof(BindLeftCtrl));
        OnPropertyChanged(nameof(BindLeftWin));
        OnPropertyChanged(nameof(BindLeftAlt));
        OnPropertyChanged(nameof(BindRightAlt));
        OnPropertyChanged(nameof(BindRightWin));
        OnPropertyChanged(nameof(BindRightCtrl));
        OnPropertyChanged(nameof(BindAppsMenu));
        OnPropertyChanged(nameof(BindCapsLock));
        OnPropertyChanged(nameof(BindMouseMiddle));
        OnPropertyChanged(nameof(BindMouseSide1));
        OnPropertyChanged(nameof(BindMouseSide2));
    }

    private void RaiseStatusProps()
    {
        OnPropertyChanged(nameof(ControllingRemote));
        OnPropertyChanged(nameof(ActiveRemoteTarget));
        OnPropertyChanged(nameof(ControlledByRemote));
        OnPropertyChanged(nameof(IsAnyRemoteActive));
        OnPropertyChanged(nameof(CanJumpToMac));
        OnPropertyChanged(nameof(CanJumpToPixel));
        OnPropertyChanged(nameof(CanRunBench));
        OnPropertyChanged(nameof(MacAlive));
        OnPropertyChanged(nameof(MacStatusLineText));
        OnPropertyChanged(nameof(MacDotBrush));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(LiveRttBadgeText));
        OnPropertyChanged(nameof(HasLiveRtt));
        OnPropertyChanged(nameof(LiveRttFgBrush));
        OnPropertyChanged(nameof(LiveRttBgBrush));
        OnPropertyChanged(nameof(StatusSubtitle));
        OnPropertyChanged(nameof(HeaderIconImage));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusSoftBrush));
    }

    private void RaisePathProps()
    {
        OnPropertyChanged(nameof(Usb4Alive));
        OnPropertyChanged(nameof(LanAlive));
        OnPropertyChanged(nameof(TsAlive));
        OnPropertyChanged(nameof(Usb4Selected));
        OnPropertyChanged(nameof(LanSelected));
        OnPropertyChanged(nameof(TsSelected));
        OnPropertyChanged(nameof(Usb4RttText));
        OnPropertyChanged(nameof(LanRttText));
        OnPropertyChanged(nameof(TsRttText));
        OnPropertyChanged(nameof(Usb4DotBrush));
        OnPropertyChanged(nameof(LanDotBrush));
        OnPropertyChanged(nameof(TsDotBrush));
        OnPropertyChanged(nameof(MacAlive));
        OnPropertyChanged(nameof(MacStatusLineText));
        OnPropertyChanged(nameof(MacDotBrush));
    }

    private void RaisePixelProps()
    {
        OnPropertyChanged(nameof(PixelAlive));
        OnPropertyChanged(nameof(PixelDotBrush));
        OnPropertyChanged(nameof(PixelStatusLineText));
        OnPropertyChanged(nameof(CanJumpToPixel));
        OnPropertyChanged(nameof(CanRunBench));
        OnPropertyChanged(nameof(PortalsConflict));
        OnPropertyChanged(nameof(PortalConflictText));
    }

    private void RaisePlacementProps()
    {
        OnPropertyChanged(nameof(PlacementTargetInt));
        OnPropertyChanged(nameof(IsEditingPixelPlacement));
        OnPropertyChanged(nameof(IsEditingMacPlacement));
        OnPropertyChanged(nameof(PortalsConflict));
        OnPropertyChanged(nameof(PortalConflictText));
        OnPropertyChanged(nameof(PlacementTargetMacLabel));
        OnPropertyChanged(nameof(PlacementTargetPixelLabel));
        OnPropertyChanged(nameof(PlacementZoneText));
        OnPropertyChanged(nameof(PlacementEdgeSpanInfoText));
        OnPropertyChanged(nameof(PlacementSpanPctText));
        OnPropertyChanged(nameof(PlacementAccentBrush));
        OnPropertyChanged(nameof(CanAdjustPlacementPos));
        OnPropertyChanged(nameof(SnapMinLabel));
        OnPropertyChanged(nameof(SnapMaxLabel));
        OnPropertyChanged(nameof(PlacementPos));
        OnPropertyChanged(nameof(PlacementSpan));
        OnPropertyChanged(nameof(PresetMac14Active));
        OnPropertyChanged(nameof(PresetMac16Active));
        OnPropertyChanged(nameof(PresetMac24Active));
        OnPropertyChanged(nameof(PresetMac27Active));
        OnPropertyChanged(nameof(PresetMacFullActive));
        OnPropertyChanged(nameof(PresetPxPortActive));
        OnPropertyChanged(nameof(PresetPxLandActive));
        OnPropertyChanged(nameof(PresetPx20Active));
        OnPropertyChanged(nameof(PresetPxFullActive));
    }

    private void RaiseBenchProps()
    {
        OnPropertyChanged(nameof(HasBenchmark));
        OnPropertyChanged(nameof(BenchHeaderText));
        OnPropertyChanged(nameof(BenchLossText));
        OnPropertyChanged(nameof(BenchHasLoss));
        OnPropertyChanged(nameof(BenchP50Text));
        OnPropertyChanged(nameof(BenchP95Text));
        OnPropertyChanged(nameof(BenchP99Text));
        OnPropertyChanged(nameof(BenchJitterText));
        OnPropertyChanged(nameof(BenchOneWayText));
        OnPropertyChanged(nameof(BenchFramesText));
        OnPropertyChanged(nameof(BenchFooterText));
        OnPropertyChanged(nameof(SparklinePoints));
        OnPropertyChanged(nameof(SparklineP50Y));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        _hwTimer.Stop();
        FlushPendingConfigSave();
        AgentServer?.Dispose();
        _ipc?.Dispose();
        Input.Dispose();
        Udp.Dispose();
    }
}

/// <summary>The settings UdpEngine.UpdateConfig uses; ApplyConfig calls it only when they change.</summary>
internal readonly record struct UdpRouteSettings(
    TransportPreference Transport, WarpRole Role,
    string Usb4Ip, string LanIp, string TailscaleIp,
    bool PixelEnabled, string PixelLanIp, string PixelTailscaleIp)
{
    public static UdpRouteSettings From(WarpConfig cfg) => new(
        cfg.Transport, cfg.Role,
        (cfg.Usb4PeerIp ?? "").Trim(), (cfg.LanPeerIp ?? "").Trim(), (cfg.TailscalePeerIp ?? "").Trim(),
        cfg.PixelEnabled, (cfg.PixelLanIp ?? "").Trim(), (cfg.PixelTailscaleIp ?? "").Trim());
}
