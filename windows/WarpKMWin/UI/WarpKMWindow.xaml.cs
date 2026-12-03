using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WarpKMWin.Services;
using WarpKMWin.ViewModels;
using WinForms = System.Windows.Forms;

namespace WarpKMWin.UI;

public partial class WarpKMWindow : Window
{
    private readonly WarpViewModel _vm;
    private DateTime _lastHiddenAt = DateTime.MinValue;
    private DateTime _lastShownAt = DateTime.MinValue;
    private System.Drawing.Point? _lastAnchorPhysical;

    public WarpKMWindow(WarpViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = _vm;

        _vm.LayoutNeedsUpdate += () => Dispatcher.BeginInvoke(() =>
        {
            MainScroll.ScrollToTop();
            PositionNearTray(_lastAnchorPhysical);
        });
        SizeChanged += (_, _) => { if (IsVisible) PositionNearTray(_lastAnchorPhysical); };
        Deactivated += (_, _) =>
        {
            if (IsVisible && !_vm.InspectInputEnabled && (DateTime.UtcNow - _lastShownAt).TotalMilliseconds > 450)
            {
                HideFlyout();
            }
        };
    }

    public bool WasJustHidden => (DateTime.UtcNow - _lastHiddenAt).TotalMilliseconds < 250;

    public void ToggleFlyout(System.Drawing.Point? anchorPhysical = null)
    {
        if (IsVisible) HideFlyout();
        else ShowFlyout(anchorPhysical);
    }

    public void ShowFlyout(System.Drawing.Point? anchorPhysical = null)
    {
        _lastAnchorPhysical = anchorPhysical;
        _lastShownAt = DateTime.UtcNow;
        _vm.SetFlyoutVisible(true);
        Show();
        UpdateLayout();
        PositionNearTray(anchorPhysical);
        Activate();
        Focus();
    }

    public void HideFlyout()
    {
        _lastHiddenAt = DateTime.UtcNow;
        // The peer IP boxes commit on focus loss, which hiding the window does not raise.
        CommitFocusedTextBox();
        _vm.SetFlyoutVisible(false);
        Hide();
    }

    public void PositionNearTray(System.Drawing.Point? anchorPhysical = null)
    {
        var screen = anchorPhysical.HasValue
            ? WinForms.Screen.FromPoint(anchorPhysical.Value)
            : (WinForms.Screen.PrimaryScreen ?? WinForms.Screen.FromPoint(WinForms.Cursor.Position));
        var pt = anchorPhysical ?? WinForms.Cursor.Position;
        // The process is per-monitor DPI aware (app.manifest), so Screen and Cursor report
        // physical pixels. Lay out in the target monitor's DIPs, then convert the result back to
        // physical pixels and into the DIPs of the monitor the window is on right now, which is
        // what WPF uses to place Left/Top. A move onto a monitor with another scale triggers
        // WM_DPICHANGED, SizeChanged, and one more pass here with matching scales.
        double targetScale = MonitorScaleAt(pt);
        var dpi = VisualTreeHelper.GetDpi(this);
        double currentScale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sx = targetScale;
        double sy = targetScale;

        double waLeft = screen.WorkingArea.Left / sx;
        double waTop = screen.WorkingArea.Top / sy;
        double waRight = screen.WorkingArea.Right / sx;
        double waBottom = screen.WorkingArea.Bottom / sy;
        double scTop = screen.Bounds.Top / sy;
        double scBottom = screen.Bounds.Bottom / sy;

        double availH = Math.Max(420, (waBottom - waTop) - 8);
        double desiredH = Math.Min(656, availH);
        if (Math.Abs(Height - desiredH) > 1.0)
            Height = Math.Round(desiredH);

        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;

        bool hasTopBar = (waTop - scTop) > 10;
        bool hasBottomBar = (scBottom - waBottom) > 10;
        double cursorDipX = pt.X / sx;
        double cursorDipY = pt.Y / sy;

        bool anchorTop = anchorPhysical.HasValue
            ? (cursorDipY < (waTop + waBottom) / 2.0)
            : (hasTopBar || !hasBottomBar);

        double left = anchorPhysical.HasValue ? cursorDipX - (w / 2.0) : waRight - w - 4;
        double top = anchorTop ? waTop + 2 : waBottom - h - 2;

        left = Math.Max(waLeft - 4, Math.Min(left, waRight - w + 4));
        top = Math.Max(waTop - 4, Math.Min(top, waBottom - h + 4));

        Left = Math.Round(left * targetScale / currentScale);
        Top = Math.Round(top * targetScale / currentScale);
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>Scale factor (1.0 = 96 DPI) of the monitor that contains a physical point.</summary>
    private static double MonitorScaleAt(System.Drawing.Point physical)
    {
        try
        {
            IntPtr mon = MonitorFromPoint(new POINT { X = physical.X, Y = physical.Y }, MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                return dx / 96.0;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return 1.0;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_vm.InspectInputEnabled)
        {
            HideFlyout();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.OriginalSource is System.Windows.Controls.TextBox { AcceptsReturn: false } tb)
        {
            // Enter commits a peer IP box without leaving it (the binding updates on focus loss).
            tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
    }

    private void CommitFocusedTextBox()
    {
        if (FocusManager.GetFocusedElement(this) is System.Windows.Controls.TextBox tb)
            tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
    }

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int tab))
            _vm.SelectedTab = tab;
    }

    private void Role_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int r))
            _vm.Role = (WarpRole)r;
    }

    private void Transport_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int t))
            _vm.Transport = (TransportPreference)t;
    }

    private void Edge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int ed))
            _vm.CrossingEdge = (CrossingEdge)ed;
    }

    private void PixelEdge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int ed))
            _vm.PixelEdge = (OptionalCrossingEdge)ed;
    }

    private void PlacementTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int t))
            _vm.SelectedPlacementTarget = (RemoteTarget)t;
    }

    private void MacPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        if (tag.Equals("full", StringComparison.OrdinalIgnoreCase))
            _vm.ApplyMacPhysicalPreset(null);
        else if (double.TryParse(tag, CultureInfo.InvariantCulture, out double inches))
            _vm.ApplyMacPhysicalPreset(inches);
    }

    private void PixelPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag }) return;
        switch (tag.ToLowerInvariant())
        {
            case "port": _vm.ApplyPixelPhysicalPreset(6.8, landscape: false); break;
            case "land": _vm.ApplyPixelPhysicalPreset(6.8, landscape: true); break;
            case "20": _vm.ApplyPixelPhysicalPreset(null, customSpan: 0.20); break;
            case "full": _vm.ApplyPixelPhysicalPreset(null); break;
        }
    }

    private void SnapPos_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && double.TryParse(s, CultureInfo.InvariantCulture, out double pos))
            _vm.PlacementPos = pos;
    }

    private void Rate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int hz))
            _vm.PollingRateHz = hz;
    }

    private void BenchTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int t))
            _vm.BenchTarget = (RemoteTarget)t;
    }

    private void BenchRate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int hz))
            _vm.BenchRateHz = hz;
    }

    private void Barrier_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int ms))
            _vm.BarrierMs = ms;
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s } && int.TryParse(s, out int p))
            _vm.ApplyBindingPreset((WinBindingPreset)p);
    }

    private void ToggleInspector_Click(object sender, RoutedEventArgs e) => _vm.InspectInputEnabled = !_vm.InspectInputEnabled;
    private void ClearInspector_Click(object sender, RoutedEventArgs e) => _vm.ClearInspectedEvents();
    private void OpenBindings_Click(object sender, RoutedEventArgs e) => _vm.SelectedTab = 1;
    private void ToggleEndpoints_Click(object sender, RoutedEventArgs e) => _vm.ShowEndpoints = !_vm.ShowEndpoints;
    private void ToggleUsb4Help_Click(object sender, RoutedEventArgs e) => _vm.ShowUsb4Help = !_vm.ShowUsb4Help;
    private void JumpMac_Click(object sender, RoutedEventArgs e) => _vm.JumpToMac();
    private void JumpPixel_Click(object sender, RoutedEventArgs e) => _vm.JumpToPixel();
    private void StartPixelPeer_Click(object sender, RoutedEventArgs e) => _ = _vm.StartPixelPeerDaemonAsync();
    private void Release_Click(object sender, RoutedEventArgs e) => _vm.ForceRelease();
    private void RunBench_Click(object sender, RoutedEventArgs e) => _ = _vm.RunQuickBenchmarkAsync();
    private void RunCompare_Click(object sender, RoutedEventArgs e) => _ = _vm.RunCompareTransportsAsync();
    private void Quit_Click(object sender, RoutedEventArgs e) => System.Windows.Application.Current.Shutdown();
}
