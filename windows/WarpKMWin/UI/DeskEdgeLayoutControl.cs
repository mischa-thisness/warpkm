using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using WarpKMWin.Services;
using WarpKMWin.ViewModels;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace WarpKMWin.UI;

/// <summary>
/// Interactive proportional physical desk edge-placement canvas (1:1 parity with macOS DeskEdgeLayoutView,
/// rendered in crisp PerMonitorV2 Windows 11 Fluent vector graphics).
/// Users can click or drag the Mac and Pixel display blocks directly along any host display edge.
/// </summary>
public sealed class DeskEdgeLayoutControl : FrameworkElement
{
    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    private static readonly Brush DeskFill = FreezeBrush(Color.FromArgb(64, 0, 0, 0));
    private static readonly Pen DeskBorder = FreezePen(Color.FromArgb(24, 255, 255, 255), 1.0);
    private static readonly Brush HostFill = FreezeBrush(Color.FromArgb(24, 255, 255, 255));
    private static readonly Pen HostBorder = FreezePen(Color.FromArgb(74, 255, 255, 255), 1.2);
    private static readonly Brush TextPrimary = FreezeBrush(Color.FromArgb(245, 245, 247, 250));
    private static readonly Brush TextSecondary = FreezeBrush(Color.FromArgb(180, 166, 176, 190));
    private static readonly Brush TextSubtle = FreezeBrush(Color.FromArgb(135, 166, 176, 190));

    // Matched Apple/Fluent palette: System Blue (#0A84FF / #409CFF) for Mac, System Cyan (#64D2FF) for Pixel
    private static readonly Color MacColor = Color.FromRgb(0x0A, 0x84, 0xFF);
    private static readonly Color MacLabelColor = Color.FromRgb(0x40, 0x9C, 0xFF);
    private static readonly Color PixelColor = Color.FromRgb(0x64, 0xD2, 0xFF);

    private static readonly Brush MacSeamGlow = FreezeBrush(Color.FromArgb(72, 0x0A, 0x84, 0xFF));
    private static readonly Brush MacSeamCore = FreezeBrush(MacColor);
    private static readonly Brush MacFillSelBrush = FreezeBrush(Color.FromArgb(78, 0x0A, 0x84, 0xFF));
    private static readonly Brush MacFillIdleBrush = FreezeBrush(Color.FromArgb(42, 0x0A, 0x84, 0xFF));
    private static readonly Brush MacLabelBrush = FreezeBrush(MacLabelColor);
    private static readonly Pen MacPenSel = FreezePen(Color.FromArgb(245, 0x40, 0x9C, 0xFF), 1.5);
    private static readonly Pen MacPenHover = FreezePen(Color.FromArgb(200, 0x40, 0x9C, 0xFF), 1.0);
    private static readonly Pen MacPenIdle = FreezePen(Color.FromArgb(145, 0x0A, 0x84, 0xFF), 1.0);

    private static readonly Brush PixelSeamGlow = FreezeBrush(Color.FromArgb(72, 0x64, 0xD2, 0xFF));
    private static readonly Brush PixelSeamCore = FreezeBrush(PixelColor);
    private static readonly Brush PixelFillSelBrush = FreezeBrush(Color.FromArgb(78, 0x64, 0xD2, 0xFF));
    private static readonly Brush PixelFillIdleBrush = FreezeBrush(Color.FromArgb(40, 0x64, 0xD2, 0xFF));
    private static readonly Brush PixelLabelBrush = FreezeBrush(PixelColor);
    private static readonly Pen PixelPenSel = FreezePen(Color.FromArgb(245, 0x64, 0xD2, 0xFF), 1.5);
    private static readonly Pen PixelPenHover = FreezePen(Color.FromArgb(200, 0x64, 0xD2, 0xFF), 1.0);
    private static readonly Pen PixelPenIdle = FreezePen(Color.FromArgb(145, 0x64, 0xD2, 0xFF), 1.0);

    private WarpViewModel? _vm;
    private Rect _hostRect;
    private Rect _macHitRect;
    private Rect _macSeamRect;
    private Rect _pixelHitRect;
    private Rect _pixelSeamRect;
    private bool _hasPixelVisual;

    private RemoteTarget? _draggingTarget;
    private RemoteTarget? _hoveredTarget;

    public DeskEdgeLayoutControl()
    {
        ClipToBounds = true;
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null) _vm.PlacementCanvasChanged -= OnModelChanged;
        _vm = e.NewValue as WarpViewModel;
        if (_vm != null) _vm.PlacementCanvasChanged += OnModelChanged;
        InvalidateVisual();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.PlacementCanvasChanged -= OnModelChanged;
    }

    private void OnModelChanged()
    {
        if (!Dispatcher.CheckAccess())
            Dispatcher.BeginInvoke(InvalidateVisual);
        else
            InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        // 1. Desk canvas backdrop (Windows 11 Fluent recessed container)
        dc.DrawRoundedRectangle(DeskFill, DeskBorder, new Rect(0.5, 0.5, w - 1, h - 1), 8, 8);

        if (_vm == null) return;

        var host = _vm.MainHostDisplay;
        double aspect = Math.Clamp((double)host.W / Math.Max(1, host.H), 1.2, 2.4);
        double maxHostW = Math.Max(60, w - 134);
        double maxHostH = Math.Max(48, h - 58);
        double hostW = Math.Min(maxHostW, maxHostH * aspect);
        double hostH = hostW / aspect;
        _hostRect = new Rect((w - hostW) / 2.0, (h - hostH) / 2.0, hostW, hostH);

        // 2. Center PC Display block (real physical proportion)
        dc.DrawRoundedRectangle(HostFill, HostBorder, _hostRect, 5, 5);

        double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawCenteredHostLabels(dc, host, _hostRect, ppd);

        // 3. Mac bezel seam + draggable proportional block
        _macSeamRect = DrawPortalSeam(dc, _vm.CrossingEdge, _vm.MacPortal, _hostRect, MacSeamGlow, MacSeamCore);
        _macHitRect = DrawPeerBlock(
            dc,
            RemoteTarget.Mac,
            "Mac",
            _vm.CrossingEdge,
            _vm.MacPortal,
            _hostRect,
            MacFillSelBrush,
            MacFillIdleBrush,
            MacPenSel,
            MacPenHover,
            MacPenIdle,
            MacLabelBrush,
            depth: 52,
            minVisualLength: 28,
            ppd);

        // 4. Pixel bezel seam + draggable proportional phone block
        var pxEdge = _vm.PixelEdge.ToCrossingEdge();
        if (_vm.PixelEnabled && pxEdge.HasValue)
        {
            _hasPixelVisual = true;
            _pixelSeamRect = DrawPortalSeam(dc, pxEdge.Value, _vm.PixelPortal, _hostRect, PixelSeamGlow, PixelSeamCore);
            _pixelHitRect = DrawPeerBlock(
                dc,
                RemoteTarget.Pixel,
                "Pixel",
                pxEdge.Value,
                _vm.PixelPortal,
                _hostRect,
                PixelFillSelBrush,
                PixelFillIdleBrush,
                PixelPenSel,
                PixelPenHover,
                PixelPenIdle,
                PixelLabelBrush,
                depth: 24,
                minVisualLength: 32,
                ppd);
        }
        else
        {
            _hasPixelVisual = false;
            _pixelHitRect = Rect.Empty;
            _pixelSeamRect = Rect.Empty;
        }
    }

    private static void DrawCenteredHostLabels(DrawingContext dc, HostDisplayMetrics host, Rect r, double ppd)
    {
        var titleFt = MakeText($"This PC {host.DiagonalInches:F1}\"", UiFont, 10.5, FontWeights.SemiBold, TextPrimary, ppd);
        var resFt = MakeText($"{host.W}\u00d7{host.H}", MonoFont, 9.0, FontWeights.Normal, TextSecondary, ppd);
        var hintFt = MakeText("drag peers along edges", UiFont, 8.5, FontWeights.Normal, TextSubtle, ppd);

        double totalH = titleFt.Height + resFt.Height + hintFt.Height + 2;
        double y = r.Top + (r.Height - totalH) / 2.0;

        dc.DrawText(titleFt, new Point(r.Left + (r.Width - titleFt.Width) / 2.0, y));
        y += titleFt.Height + 1;
        dc.DrawText(resFt, new Point(r.Left + (r.Width - resFt.Width) / 2.0, y));
        y += resFt.Height + 1;
        dc.DrawText(hintFt, new Point(r.Left + (r.Width - hintFt.Width) / 2.0, y));
    }

    private static Rect DrawPortalSeam(DrawingContext dc, CrossingEdge edge, EdgePortal portal, Rect hostRect, Brush glowBrush, Brush coreBrush)
    {
        double s = portal.Start;
        double len = portal.ClampedSpan;
        Rect seam;
        switch (edge)
        {
            case CrossingEdge.Left:
            {
                double sh = Math.Max(6, hostRect.Height * len);
                double cy = hostRect.Top + hostRect.Height * (s + len / 2.0);
                seam = new Rect(hostRect.Left - 2.0, cy - sh / 2.0, 4.0, sh);
                break;
            }
            case CrossingEdge.Right:
            {
                double sh = Math.Max(6, hostRect.Height * len);
                double cy = hostRect.Top + hostRect.Height * (s + len / 2.0);
                seam = new Rect(hostRect.Right - 2.0, cy - sh / 2.0, 4.0, sh);
                break;
            }
            case CrossingEdge.Top:
            {
                double sw = Math.Max(6, hostRect.Width * len);
                double cx = hostRect.Left + hostRect.Width * (s + len / 2.0);
                seam = new Rect(cx - sw / 2.0, hostRect.Top - 2.0, sw, 4.0);
                break;
            }
            default: // Bottom
            {
                double sw = Math.Max(6, hostRect.Width * len);
                double cx = hostRect.Left + hostRect.Width * (s + len / 2.0);
                seam = new Rect(cx - sw / 2.0, hostRect.Bottom - 2.0, sw, 4.0);
                break;
            }
        }

        // Soft glow + bright core capsule (pre-frozen brushes)
        var glowRect = new Rect(seam.X - 1.5, seam.Y - 1.5, seam.Width + 3.0, seam.Height + 3.0);
        dc.DrawRoundedRectangle(glowBrush, null, glowRect, 3.0, 3.0);
        dc.DrawRoundedRectangle(coreBrush, null, seam, 2.0, 2.0);
        return new Rect(seam.X - 4, seam.Y - 4, seam.Width + 8, seam.Height + 8);
    }

    private Rect DrawPeerBlock(
        DrawingContext dc,
        RemoteTarget target,
        string title,
        CrossingEdge edge,
        EdgePortal portal,
        Rect hostRect,
        Brush fillSelected,
        Brush fillIdle,
        Pen penSelected,
        Pen penHover,
        Pen penIdle,
        Brush idleLabelBrush,
        double depth,
        double minVisualLength,
        double ppd)
    {
        bool isSelected = _vm != null && _vm.SelectedPlacementTarget == target;
        bool isHovered = _hoveredTarget == target || _draggingTarget == target;

        double s = portal.Start;
        double span = portal.ClampedSpan;
        double centerFrac = s + span / 2.0;
        const double gap = 6.0;

        Size blockSize = edge is CrossingEdge.Left or CrossingEdge.Right
            ? new Size(depth, Math.Max(minVisualLength, hostRect.Height * span))
            : new Size(Math.Max(minVisualLength, hostRect.Width * span), depth);

        Point center;
        switch (edge)
        {
            case CrossingEdge.Left:
            {
                double cy = hostRect.Top + hostRect.Height * centerFrac;
                double clampedY = Math.Clamp(cy, hostRect.Top + blockSize.Height / 2.0 - 4, hostRect.Bottom - blockSize.Height / 2.0 + 4);
                center = new Point(hostRect.Left - gap - blockSize.Width / 2.0, clampedY);
                break;
            }
            case CrossingEdge.Right:
            {
                double cy = hostRect.Top + hostRect.Height * centerFrac;
                double clampedY = Math.Clamp(cy, hostRect.Top + blockSize.Height / 2.0 - 4, hostRect.Bottom - blockSize.Height / 2.0 + 4);
                center = new Point(hostRect.Right + gap + blockSize.Width / 2.0, clampedY);
                break;
            }
            case CrossingEdge.Top:
            {
                double cx = hostRect.Left + hostRect.Width * centerFrac;
                double clampedX = Math.Clamp(cx, hostRect.Left + blockSize.Width / 2.0 - 4, hostRect.Right - blockSize.Width / 2.0 + 4);
                center = new Point(clampedX, hostRect.Top - gap - blockSize.Height / 2.0);
                break;
            }
            default: // Bottom
            {
                double cx = hostRect.Left + hostRect.Width * centerFrac;
                double clampedX = Math.Clamp(cx, hostRect.Left + blockSize.Width / 2.0 - 4, hostRect.Right - blockSize.Width / 2.0 + 4);
                center = new Point(clampedX, hostRect.Bottom + gap + blockSize.Height / 2.0);
                break;
            }
        }

        var rect = new Rect(center.X - blockSize.Width / 2.0, center.Y - blockSize.Height / 2.0, blockSize.Width, blockSize.Height);

        var fill = isSelected ? fillSelected : fillIdle;
        var pen = isSelected ? penSelected : (isHovered ? penHover : penIdle);
        dc.DrawRoundedRectangle(fill, pen, rect, 5, 5);

        var labelBrush = isSelected ? TextPrimary : idleLabelBrush;
        double fontSize = title.Length > 5 && rect.Width < 48 ? 7.8 : 8.5;
        var ft = MakeText(title, UiFont, fontSize, FontWeights.Bold, labelBrush, ppd);
        ft.MaxTextWidth = Math.Max(12, rect.Width - 4);
        ft.MaxLineCount = 1;
        ft.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(ft, new Point(rect.Left + (rect.Width - ft.Width) / 2.0, rect.Top + (rect.Height - ft.Height) / 2.0));

        return rect;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_vm == null) return;

        Point pt = e.GetPosition(this);
        var hit = HitTestTarget(pt);
        if (!hit.HasValue) return;

        _draggingTarget = hit.Value;
        _vm.SelectedPlacementTarget = hit.Value;
        CaptureMouse();
        UpdateDrag(pt);
        UpdateHoverCursor(pt);
        e.Handled = true;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pt = e.GetPosition(this);
        if (_draggingTarget.HasValue && IsMouseCaptured)
        {
            UpdateDrag(pt);
            e.Handled = true;
            return;
        }

        var nextHover = HitTestTarget(pt);
        if (nextHover != _hoveredTarget)
        {
            _hoveredTarget = nextHover;
            InvalidateVisual();
        }
        UpdateHoverCursor(pt);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_draggingTarget.HasValue)
        {
            _draggingTarget = null;
            if (IsMouseCaptured) ReleaseMouseCapture();
            // The drag moved the portal in memory; write config.json once, now (PERF-3).
            _vm?.FlushPendingConfigSave();
            UpdateHoverCursor(e.GetPosition(this));
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredTarget.HasValue && !_draggingTarget.HasValue)
        {
            _hoveredTarget = null;
            Cursor = System.Windows.Input.Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private RemoteTarget? HitTestTarget(Point pt)
    {
        // Prioritize the currently selected target when overlapping on the same edge
        if (_vm != null && _vm.SelectedPlacementTarget == RemoteTarget.Pixel && _hasPixelVisual)
        {
            if (_pixelHitRect.Contains(pt) || _pixelSeamRect.Contains(pt)) return RemoteTarget.Pixel;
            if (_macHitRect.Contains(pt) || _macSeamRect.Contains(pt)) return RemoteTarget.Mac;
        }
        else
        {
            if (_macHitRect.Contains(pt) || _macSeamRect.Contains(pt)) return RemoteTarget.Mac;
            if (_hasPixelVisual && (_pixelHitRect.Contains(pt) || _pixelSeamRect.Contains(pt))) return RemoteTarget.Pixel;
        }
        return null;
    }

    private void UpdateDrag(Point pt)
    {
        if (_vm == null || !_draggingTarget.HasValue) return;
        var tgt = _draggingTarget.Value;
        CrossingEdge edge = tgt == RemoteTarget.Pixel
            ? (_vm.PixelEdge.ToCrossingEdge() ?? CrossingEdge.Bottom)
            : _vm.CrossingEdge;
        EdgePortal portal = tgt == RemoteTarget.Pixel ? _vm.PixelPortal : _vm.MacPortal;
        double sp = portal.ClampedSpan;
        if (sp >= 0.999) return;

        double cursorFrac = edge is CrossingEdge.Left or CrossingEdge.Right
            ? (pt.Y - _hostRect.Top) / Math.Max(1.0, _hostRect.Height)
            : (pt.X - _hostRect.Left) / Math.Max(1.0, _hostRect.Width);

        double desiredStart = cursorFrac - sp / 2.0;
        double newPos = Math.Clamp(desiredStart / (1.0 - sp), 0.0, 1.0);
        _vm.SetPortalPositionFromDrag(tgt, newPos);
    }

    private void UpdateHoverCursor(Point pt)
    {
        if (_vm == null) { Cursor = System.Windows.Input.Cursors.Arrow; return; }
        var active = _draggingTarget ?? HitTestTarget(pt);
        if (!active.HasValue)
        {
            Cursor = System.Windows.Input.Cursors.Arrow;
            return;
        }
        CrossingEdge edge = active.Value == RemoteTarget.Pixel
            ? (_vm.PixelEdge.ToCrossingEdge() ?? CrossingEdge.Bottom)
            : _vm.CrossingEdge;
        Cursor = edge is CrossingEdge.Left or CrossingEdge.Right
            ? System.Windows.Input.Cursors.SizeNS
            : System.Windows.Input.Cursors.SizeWE;
    }

    private static FormattedText MakeText(string text, FontFamily font, double size, FontWeight weight, Brush brush, double ppd) =>
        new(text, CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight,
            new Typeface(font, FontStyles.Normal, weight, FontStretches.Normal),
            size, brush, ppd);

    private static Brush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FreezePen(Color c, double thickness)
    {
        var p = new Pen(FreezeBrush(c), thickness);
        p.Freeze();
        return p;
    }
}
