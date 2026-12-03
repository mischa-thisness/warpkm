using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using WarpKMWin.Services;
using WarpKMWin.UI;
using WarpKMWin.ViewModels;
using WinForms = System.Windows.Forms;

namespace WarpKMWin;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\WarpKMWin_SingleInstance_v1";
    private const string WakeEventName = @"Local\WarpKMWin_ShowFlyout_v1";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private RegisteredWaitHandle? _wakeRegistration;
    private TrayIconHost? _trayHost;
    private WarpViewModel? _vm;
    private WarpKMWindow? _window;

    private (bool Enabled, bool Active, LatencyBand Band, bool Usb4, bool LightBar)? _lastIconKey;
    private bool _themeHooked;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        InstallCrashHandlers();

        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--mcp", StringComparison.OrdinalIgnoreCase))
        {
            int code = WarpKMAgentServer.RunStdio();
            Shutdown(code);
            return;
        }

        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--mcp-config", StringComparison.OrdinalIgnoreCase))
        {
            WarpIpcServer.AttachParentConsoleIfInteractive();
            string client = e.Args.Length > 1 ? e.Args[1] : "http";
            Console.WriteLine(WarpKMAgentServer.FormatMcpClientConfig(client));
            Shutdown(0);
            return;
        }

        if (WarpIpcServer.IsCliInvocation(e.Args))
        {
            int code = WarpIpcServer.RunCli(e.Args);
            Shutdown(code);
            return;
        }

        int icoIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--export-icon", StringComparison.OrdinalIgnoreCase));
        if (icoIdx >= 0 && icoIdx + 1 < e.Args.Length)
        {
            TrayIconRenderer.SaveAppIconFile(e.Args[icoIdx + 1]);
            Shutdown();
            return;
        }

        int prevIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--render-preview", StringComparison.OrdinalIgnoreCase));
        if (prevIdx >= 0 && prevIdx + 1 < e.Args.Length)
        {
            RenderPreviewSnapshots(e.Args[prevIdx + 1]);
            TrayIconRenderer.SavePreviewIcons(e.Args[prevIdx + 1]);
            Shutdown();
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
        {
            // A real exit code, so CI can gate on the smoke test.
            Shutdown(RunSmokeTest() ? 0 : 1);
            return;
        }

        _singleInstanceMutex = SingleInstance.TryAcquire(MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another WarpKMWin owns the mutex, or (when it runs elevated) we may not even open it.
            // Either way it is already running: ask it to show its flyout and exit cleanly.
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            SingleInstance.SignalWake(WakeEventName);
            Shutdown();
            return;
        }

        _wakeEvent = SingleInstance.CreateWakeEvent(WakeEventName);
        _wakeRegistration = ThreadPool.RegisterWaitForSingleObject(
            _wakeEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _window?.ShowFlyout(_trayHost?.TryGetAnchorPoint())),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _vm = new WarpViewModel(Dispatcher, startEngine: true);
        _window = new WarpKMWindow(_vm);

        bool lightBar = TrayIconRenderer.IsLightTaskbar();
        _lastIconKey = (_vm.Enabled, _vm.IsAnyRemoteActive, _vm.CurrentBand, _vm.Usb4Selected, lightBar);
        IntPtr initialHicon = TrayIconRenderer.CreateTrayHicon(_vm.Enabled, _vm.IsAnyRemoteActive, _vm.CurrentBand, _vm.Usb4Selected);
        _trayHost = new TrayIconHost(initialHicon, "WarpKM — Dual-Host KVM", BuildContextMenu());
        _trayHost.LeftClicked += anchor =>
        {
            if (_window == null || _window.WasJustHidden) return;
            _window.ToggleFlyout(anchor);
        };
        _trayHost.HotkeyPressed += anchor =>
        {
            if (_window == null) return;
            _window.ToggleFlyout(anchor);
        };

        _vm.TrayNeedsUpdate += UpdateTrayVisuals;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _themeHooked = true;
        UpdateTrayVisuals();
        WriteStartupDiagnostics();
        if (_vm.UdpBindError is string bindError)
            _trayHost.ShowWarningBalloon("WarpKM cannot receive peer traffic", bindError);

        bool startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)
                                        || a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startHidden)
        {
            _window.ShowFlyout(_trayHost.TryGetAnchorPoint());
        }
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.General)
            UpdateTrayVisuals();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_themeHooked)
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _themeHooked = false;
        }
        try { _wakeRegistration?.Unregister(null); } catch { }
        try { _wakeEvent?.Dispose(); } catch { }
        try { _trayHost?.Dispose(); } catch { }
        try { _vm?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private WinForms.ContextMenuStrip BuildContextMenu()
    {
        var menu = new WinForms.ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true,
            BackColor = System.Drawing.Color.FromArgb(30, 34, 42),
            ForeColor = System.Drawing.Color.FromArgb(245, 247, 250),
            Font = new System.Drawing.Font("Segoe UI", 9.5f),
            Padding = new WinForms.Padding(4),
            Renderer = new DarkFluentMenuRenderer()
        };

        var openItem = new WinForms.ToolStripMenuItem("Open WarpKM (Ctrl+Alt+W)")
        {
            Font = new System.Drawing.Font("Segoe UI", 9.5f, System.Drawing.FontStyle.Bold)
        };
        openItem.Click += (_, _) => _window?.ShowFlyout(_trayHost?.TryGetAnchorPoint());
        menu.Items.Add(openItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());

        // Exact macOS WarpKM.app right-click menu order & labels
        var pauseItem = new WinForms.ToolStripMenuItem("Pause WarpKM");
        pauseItem.Click += (_, _) => { if (_vm != null) _vm.Enabled = !_vm.Enabled; };
        menu.Items.Add(pauseItem);

        var jumpMacItem = new WinForms.ToolStripMenuItem("Jump to Mac Now");
        jumpMacItem.Click += (_, _) => _vm?.JumpToMac();
        menu.Items.Add(jumpMacItem);

        var jumpPxItem = new WinForms.ToolStripMenuItem("Jump to Pixel Now");
        jumpPxItem.Click += (_, _) => _vm?.JumpToPixel();
        menu.Items.Add(jumpPxItem);

        var startPxItem = new WinForms.ToolStripMenuItem("Start Pixel UHID Peer");
        startPxItem.Click += (_, _) => { if (_vm != null) _ = _vm.StartPixelPeerDaemonAsync(); };
        menu.Items.Add(startPxItem);

        var panicItem = new WinForms.ToolStripMenuItem("Panic Release Cursor");
        panicItem.Click += (_, _) => _vm?.ForceRelease();
        menu.Items.Add(panicItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        var roleMenu = new WinForms.ToolStripMenuItem("Role");
        var roleDual = new WinForms.ToolStripMenuItem("Dual (Both Ways)");
        roleDual.Click += (_, _) => { if (_vm != null) _vm.Role = WarpRole.Dual; };
        var roleHost = new WinForms.ToolStripMenuItem("PC Host \u2192 Mac");
        roleHost.Click += (_, _) => { if (_vm != null) _vm.Role = WarpRole.Host; };
        var roleClient = new WinForms.ToolStripMenuItem("Mac Host \u2192 PC");
        roleClient.Click += (_, _) => { if (_vm != null) _vm.Role = WarpRole.Client; };
        roleMenu.DropDownItems.AddRange(new WinForms.ToolStripItem[] { roleDual, roleHost, roleClient });
        if (roleMenu.DropDown is WinForms.ToolStripDropDownMenu subDd)
        {
            subDd.ShowImageMargin = false;
            subDd.ShowCheckMargin = true;
            subDd.BackColor = System.Drawing.Color.FromArgb(30, 34, 42);
            subDd.ForeColor = System.Drawing.Color.FromArgb(245, 247, 250);
            subDd.Renderer = menu.Renderer;
        }
        menu.Items.Add(roleMenu);

        menu.Items.Add("Open Log File", null, (_, _) =>
        {
            try
            {
                if (File.Exists(WarpConfig.LogPath))
                    Process.Start(new ProcessStartInfo(WarpConfig.LogPath) { UseShellExecute = true });
            }
            catch { }
        });

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit WarpKM", null, (_, _) => Shutdown());

        menu.Opening += (_, _) =>
        {
            if (_vm == null) return;
            pauseItem.Text = _vm.Enabled ? "Pause WarpKM" : "Enable WarpKM";
            jumpMacItem.Enabled = _vm.CanJumpToMac;
            jumpPxItem.Enabled = _vm.CanJumpToPixel;
            startPxItem.Enabled = _vm.CanStartPixelPeer;
            roleDual.Checked = _vm.Role == WarpRole.Dual;
            roleHost.Checked = _vm.Role == WarpRole.Host;
            roleClient.Checked = _vm.Role == WarpRole.Client;
        };

        return menu;
    }

    private sealed class DarkFluentMenuRenderer : WinForms.ToolStripProfessionalRenderer
    {
        private static readonly System.Drawing.Color Bg = System.Drawing.Color.FromArgb(28, 31, 38);
        private static readonly System.Drawing.Color BorderCol = System.Drawing.Color.FromArgb(58, 64, 78);
        private static readonly System.Drawing.Color HoverBg = System.Drawing.Color.FromArgb(10, 132, 255);
        private static readonly System.Drawing.Color SepCol = System.Drawing.Color.FromArgb(46, 51, 63);
        private static readonly System.Drawing.Color TextPrimary = System.Drawing.Color.FromArgb(245, 247, 250);
        private static readonly System.Drawing.Color TextDisabled = System.Drawing.Color.FromArgb(118, 126, 140);

        public DarkFluentMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
        {
            using var b = new System.Drawing.SolidBrush(Bg);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
        {
            using var p = new System.Drawing.Pen(BorderCol);
            var r = e.AffectedBounds;
            e.Graphics.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected && e.Item.Enabled)
            {
                var r = new System.Drawing.Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
                using var path = new System.Drawing.Drawing2D.GraphicsPath();
                int d = 10;
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var b = new System.Drawing.SolidBrush(HoverBg);
                e.Graphics.FillPath(b, path);
            }
        }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? TextPrimary : TextDisabled;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var p = new System.Drawing.Pen(SepCol);
            e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderArrow(WinForms.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Enabled == true ? TextPrimary : TextDisabled;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(WinForms.ToolStripItemImageRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using var p = new System.Drawing.Pen(TextPrimary, 1.8f)
            {
                StartCap = System.Drawing.Drawing2D.LineCap.Round,
                EndCap = System.Drawing.Drawing2D.LineCap.Round,
                LineJoin = System.Drawing.Drawing2D.LineJoin.Round
            };
            e.Graphics.DrawLines(p, new[]
            {
                new System.Drawing.PointF(r.Left + 3, r.Top + r.Height * 0.52f),
                new System.Drawing.PointF(r.Left + r.Width * 0.42f, r.Bottom - 3),
                new System.Drawing.PointF(r.Right - 2, r.Top + 3)
            });
        }

        private sealed class DarkColorTable : WinForms.ProfessionalColorTable
        {
            public override System.Drawing.Color MenuBorder => BorderCol;
            public override System.Drawing.Color ToolStripDropDownBackground => Bg;
            public override System.Drawing.Color ImageMarginGradientBegin => Bg;
            public override System.Drawing.Color ImageMarginGradientMiddle => Bg;
            public override System.Drawing.Color ImageMarginGradientEnd => Bg;
        }
    }

    private void UpdateTrayVisuals()
    {
        if (_trayHost == null || _vm == null) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateTrayVisuals);
            return;
        }

        var nextKey = (Enabled: _vm.Enabled, Active: _vm.IsAnyRemoteActive, Band: _vm.CurrentBand, Usb4: _vm.Usb4Selected, LightBar: TrayIconRenderer.IsLightTaskbar());
        string tip = _vm.TrayTooltip;

        if (_lastIconKey != nextKey)
        {
            _lastIconKey = nextKey;
            IntPtr hicon = TrayIconRenderer.CreateTrayHicon(nextKey.Enabled, nextKey.Active, nextKey.Band, nextKey.Usb4);
            _trayHost.UpdateIconAndTooltip(hicon, tip);
        }
        else
        {
            _trayHost.UpdateTooltipOnly(tip);
        }
    }

    private void WriteStartupDiagnostics()
    {
        try
        {
            var diag = _trayHost?.GetDiagnostics();
            Directory.CreateDirectory(WarpConfig.ConfigDir);
            var payload = new
            {
                pid = Environment.ProcessId,
                elevated = SystemHelpers.IsElevated(),
                started_utc = DateTime.UtcNow.ToString("O"),
                winsta = diag?.WinSta,
                desktop = diag?.Desktop,
                shell_tray_hwnd = diag?.ShellTrayHwnd,
                nim_add_ok = diag?.NimAddOk ?? false,
                nim_add_win32_error = diag?.NimAddWin32Error ?? -1,
                tray_rect_ok = diag?.RectOk ?? false,
                tray_rect = diag?.TrayRect,
                hotkey_ctrl_alt_w = diag?.HotkeyRegistered ?? false,
                udp_listening = _vm?.Udp.IsListening ?? false,
                udp_bind_error = _vm?.UdpBindError
            };
            File.WriteAllText(
                Path.Combine(WarpConfig.ConfigDir, "warpkmwin-status.json"),
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void RenderPreviewSnapshots(string outDir)
    {
        Directory.CreateDirectory(outDir);
        using var vm = new WarpViewModel(Dispatcher, startEngine: false);
        var win = new WarpKMWindow(vm)
        {
            Left = -20000,
            Top = -20000,
            ShowActivated = false,
            Topmost = false
        };
        win.Show();
        try
        {
            void Save(string name, int tab, double scrollY = 0)
            {
                vm.SelectedTab = tab;
                win.UpdateLayout();
                if (win.FindName("MainScroll") is System.Windows.Controls.ScrollViewer sv)
                {
                    sv.ScrollToVerticalOffset(scrollY);
                    win.UpdateLayout();
                }
                Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                if (win.Content is FrameworkElement root)
                {
                    int pw = (int)Math.Ceiling(win.ActualWidth * 2);
                    int ph = (int)Math.Ceiling(win.ActualHeight * 2);
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(pw, ph, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(win);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using var fs = File.Create(Path.Combine(outDir, name));
                    enc.Save(fs);
                }
            }
            Save("tab0_top.png", 0, 0);
            Save("tab0_placement.png", 0, 340);
            Save("tab1_bindings.png", 1, 0);
            Save("tab2_latency.png", 2, 0);
            Save("tab3_tuning.png", 3, 0);
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// Records unhandled exceptions from the UI thread, other threads and unobserved tasks in the
    /// log and in warpkmwin-crash.log next to it, so a crash at startup is never silent.
    /// </summary>
    private void InstallCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) => WriteCrashReport("dispatcher", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashReport(args.IsTerminating ? "appdomain (terminating)" : "appdomain", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashReport("unobserved task", args.Exception);
            args.SetObserved();
        };
    }

    internal static string CrashLogPath =>
        Path.Combine(Path.GetDirectoryName(WarpConfig.LogPath) ?? Path.GetTempPath(), "warpkmwin-crash.log");

    private static void WriteCrashReport(string source, Exception? ex)
    {
        string text = $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} unhandled exception ({source}) in WarpKMWin {typeof(App).Assembly.GetName().Version}:{Environment.NewLine}{ex}{Environment.NewLine}";
        SystemHelpers.Log($"[crash] unhandled exception ({source}): {ex?.GetType().Name}: {ex?.Message} (details in {CrashLogPath})");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath, text + Environment.NewLine);
        }
        catch { }
    }

    private bool RunSmokeTest()
    {
        string outPath = Path.Combine(Path.GetTempPath(), "warpkmwin-smoketest.json");
        try
        {
            using var vm = new WarpViewModel(Dispatcher, startEngine: false);
            var win = new WarpKMWindow(vm);
            win.Close();
            using var bmp = TrayIconRenderer.RenderBitmap(32, true, false, LatencyBand.Fast, false);

            var report = new
            {
                ok = true,
                elevated = SystemHelpers.IsElevated(),
                xaml_window_loaded = true,
                tray_bmp = $"{bmp.Width}x{bmp.Height}",
                hid_keys_mapped = WinHidKeyMap.HidToWin.Count
            };
            File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(outPath, JsonSerializer.Serialize(new { ok = false, error = ex.ToString() }, new JsonSerializerOptions { WriteIndented = true })); }
            catch { }
            return false;
        }
    }
}
