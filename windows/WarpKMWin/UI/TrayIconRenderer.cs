using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using WarpKMWin.Services;

namespace WarpKMWin.UI;

/// <summary>
/// Renders razor-sharp, edge-to-edge 0..32 GDI+ vector system tray icons matching macOS WarpKM.app's
/// exact 4 SF Symbols and Apple semantic latency colors at 16px, 24px, and 32px Windows taskbars:
///   Normal (<12ms)            -> rectangle.on.rectangle.angled  (White #FFFFFF / Charcoal #1C1C1E)
///   Medium (12-25ms)          -> rectangle.on.rectangle.angled  (Yellow #FFD60A)
///   Slow (>25ms) / Offline    -> rectangle.on.rectangle.angled  (Red #FF453A)
///   USB4 / TB4 Direct         -> bolt.horizontal.fill           (White / Yellow / Red)
///   Controlling / Controlled  -> cursorarrow.motionlines        (Cyan #64D2FF)
///   Paused                    -> rectangle.slash                (Gray #8E8E93)
/// </summary>
public static class TrayIconRenderer
{
    private static readonly BitmapImage HeaderNormalImg = LoadFrozenWpfImage(SharedSymbolAssets.TrayNormalPng);
    private static readonly BitmapImage HeaderActiveImg = LoadFrozenWpfImage(SharedSymbolAssets.TrayActivePng);

    public static BitmapImage GetWpfHeaderIcon(bool activeControl) =>
        activeControl ? HeaderActiveImg : HeaderNormalImg;

    private static BitmapImage LoadFrozenWpfImage(byte[] pngBytes)
    {
        var bi = new BitmapImage();
        using var ms = new MemoryStream(pngBytes);
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    public static bool IsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int v)
                return v == 1;
        }
        catch { }
        return false;
    }

    public static Bitmap RenderBitmap(int size, bool enabled, bool activeControl, LatencyBand band, bool isUsb4, bool? lightTaskbarOverride = null)
    {
        bool lightBar = lightTaskbarOverride ?? IsLightTaskbar();
        Color tint;

        if (!enabled)
        {
            tint = Color.FromArgb(255, 142, 142, 147); // macOS secondaryLabelColor gray
        }
        else if (activeControl)
        {
            tint = Color.FromArgb(255, 100, 210, 255); // macOS systemCyan #64D2FF
        }
        else
        {
            tint = band switch
            {
                LatencyBand.Fast => lightBar
                    ? Color.FromArgb(255, 28, 28, 30)     // Crisp dark glyph on light taskbar
                    : Color.FromArgb(255, 255, 255, 255), // Crisp pure white on dark taskbar
                LatencyBand.Medium => Color.FromArgb(255, 255, 214, 10), // macOS systemYellow #FFD60A
                _ => Color.FromArgb(255, 255, 69, 58),                   // macOS systemRed #FF453A
            };
        }

        // Dark interior knockout fill gives crisp separation on overlapping displays/slashes
        Color cutoutFill = lightBar
            ? Color.FromArgb(235, 240, 242, 246)
            : Color.FromArgb(242, 22, 24, 30);

        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;

        float s = size / 32f;
        g.ScaleTransform(s, s);

        if (!enabled)
        {
            DrawPausedDisplayGlyph(g, tint, cutoutFill);
        }
        else if (activeControl)
        {
            DrawActiveCursorMotionGlyph(g, tint);
        }
        else if (isUsb4)
        {
            DrawUsb4BoltGlyph(g, tint);
        }
        else
        {
            DrawDualDisplaysAngledGlyph(g, tint, cutoutFill);
        }

        return bmp;
    }

    /// <summary>
    /// Exact silhouette of SF Symbol "rectangle.on.rectangle.angled" filling ~90% of 0..32 canvas
    /// so it stays razor-sharp at 16px, 24px, and 32px Windows system tray sizes.
    /// </summary>
    private static void DrawDualDisplaysAngledGlyph(Graphics g, Color tint, Color cutoutFill)
    {
        // Back angled display (top-left, rotated -11 deg around its center)
        var saved = g.Save();
        g.TranslateTransform(12.2f, 12.6f);
        g.RotateTransform(-11f);
        using (var backPath = RoundedRect(new RectangleF(-9.8f, -7.2f, 19.6f, 14.4f), 3.0f))
        using (var backFill = new SolidBrush(Color.FromArgb(45, tint)))
        using (var backPen = new Pen(Color.FromArgb(220, tint), 2.55f) { LineJoin = LineJoin.Round })
        {
            g.FillPath(backFill, backPath);
            g.DrawPath(backPen, backPath);
        }
        g.Restore(saved);

        // Front straight display (bottom-right) with clean knockout backdrop so overlap never muddies at 16px
        var frontRect = new RectangleF(9.6f, 12.2f, 20.6f, 15.6f);
        using (var knockout = RoundedRect(new RectangleF(frontRect.X - 1.3f, frontRect.Y - 1.3f, frontRect.Width + 2.6f, frontRect.Height + 2.6f), 3.8f))
        using (var knockoutBrush = new SolidBrush(cutoutFill))
        {
            g.FillPath(knockoutBrush, knockout);
        }

        using (var frontPath = RoundedRect(frontRect, 3.0f))
        using (var frontFill = new SolidBrush(Color.FromArgb(32, tint)))
        using (var frontPen = new Pen(tint, 2.7f) { LineJoin = LineJoin.Round })
        {
            g.FillPath(frontFill, frontPath);
            g.DrawPath(frontPen, frontPath);
        }
    }

    /// <summary>
    /// Exact silhouette of SF Symbol "bolt.horizontal.fill" filling 90% width of 0..32 canvas.
    /// </summary>
    private static void DrawUsb4BoltGlyph(Graphics g, Color tint)
    {
        var pts = new[]
        {
            new PointF(2.2f, 22.8f),
            new PointF(12.4f, 8.2f),
            new PointF(18.6f, 14.2f),
            new PointF(29.8f, 9.2f),
            new PointF(19.6f, 23.8f),
            new PointF(13.4f, 17.8f),
        };
        using var path = new GraphicsPath();
        path.AddPolygon(pts);
        using var fill = new SolidBrush(tint);
        using var pen = new Pen(tint, 1.9f) { LineJoin = LineJoin.Round };
        g.FillPath(fill, path);
        g.DrawPath(pen, path);
    }

    /// <summary>
    /// Exact silhouette of SF Symbol "cursorarrow.motionlines" optimized for 16px–32px crispness:
    /// bold cursor arrow on left + 3 clean horizontal round-capped motion lines on right.
    /// </summary>
    private static void DrawActiveCursorMotionGlyph(Graphics g, Color tint)
    {
        // Classic macOS pointer arrow
        var arrow = new[]
        {
            new PointF(3.2f, 3.2f),
            new PointF(3.2f, 24.4f),
            new PointF(8.8f, 19.6f),
            new PointF(12.4f, 28.4f),
            new PointF(16.0f, 26.8f),
            new PointF(12.4f, 18.2f),
            new PointF(19.4f, 17.4f),
        };
        using (var path = new GraphicsPath())
        {
            path.AddPolygon(arrow);
            using var fill = new SolidBrush(tint);
            using var pen = new Pen(tint, 1.3f) { LineJoin = LineJoin.Round };
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }

        // 3 bold round-capped motion lines (widely spaced so 16x16 never smudges!)
        using var linePen = new Pen(tint, 2.75f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(linePen, 16.0f, 6.2f, 27.2f, 6.2f);
        g.DrawLine(linePen, 20.0f, 12.2f, 29.5f, 12.2f);
        g.DrawLine(linePen, 22.8f, 18.2f, 29.0f, 18.2f);
    }

    /// <summary>
    /// Exact silhouette of SF Symbol "rectangle.slash" for Paused state.
    /// </summary>
    private static void DrawPausedDisplayGlyph(Graphics g, Color tint, Color cutoutFill)
    {
        using (var rect = RoundedRect(new RectangleF(3.2f, 6.8f, 25.6f, 18.4f), 3.4f))
        using (var fill = new SolidBrush(Color.FromArgb(28, tint)))
        using (var pen = new Pen(tint, 2.55f) { LineJoin = LineJoin.Round })
        {
            g.FillPath(fill, rect);
            g.DrawPath(pen, rect);
        }

        // Clean cutout halo + diagonal slash
        using (var halo = new Pen(cutoutFill, 5.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(halo, 5.0f, 27.0f, 27.0f, 5.0f);
        using (var slash = new Pen(tint, 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(slash, 5.0f, 27.0f, 27.0f, 5.0f);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static IntPtr CreateTrayHicon(bool enabled, bool activeControl, LatencyBand band, bool isUsb4, int size = 32)
    {
        using var bmp = RenderBitmap(size, enabled, activeControl, band, isUsb4);
        return bmp.GetHicon();
    }

    /// <summary>
    /// Exports a visual QA contact sheet of all 6 tray states at 32px and 16px on dark taskbar backdrop.
    /// </summary>
    public static void SavePreviewIcons(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var states = new (string Name, bool Enabled, bool Active, LatencyBand Band, bool Usb4)[]
        {
            ("normal", true, false, LatencyBand.Fast, false),
            ("medium", true, false, LatencyBand.Medium, false),
            ("slow", true, false, LatencyBand.Slow, false),
            ("usb4", true, false, LatencyBand.Fast, true),
            ("active", true, true, LatencyBand.Fast, false),
            ("paused", false, false, LatencyBand.Fast, false),
        };

        // Contact sheet: row 1 = 32px scaled 2x (64px), row 2 = 16px scaled 4x nearest-neighbor (64px)
        const int cell = 84;
        using var sheet = new Bitmap(cell * states.Length, cell * 2, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(255, 31, 31, 31)); // Dark Windows 11 taskbar tone
            for (int i = 0; i < states.Length; i++)
            {
                var st = states[i];
                using var b32 = RenderBitmap(32, st.Enabled, st.Active, st.Band, st.Usb4, lightTaskbarOverride: false);
                using var b16 = RenderBitmap(16, st.Enabled, st.Active, st.Band, st.Usb4, lightTaskbarOverride: false);
                b32.Save(Path.Combine(outDir, $"tray_{st.Name}_32.png"), ImageFormat.Png);

                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(b32, new Rectangle(i * cell + 10, 10, 64, 64));
                g.DrawImage(b16, new Rectangle(i * cell + 10, cell + 10, 64, 64));
            }
        }
        sheet.Save(Path.Combine(outDir, "tray_contact_sheet.png"), ImageFormat.Png);
    }

    /// <summary>
    /// Generates Assets\warpkm.ico directly from WarpKM.app's exact macOS AppIcon graphic.
    /// </summary>
    public static void SaveAppIconFile(string path)
    {
        int[] sizes = { 16, 24, 32, 48, 64, 256 };
        using var ms = new MemoryStream(SharedSymbolAssets.AppBadge256Png);
        using var master = new Bitmap(ms);
        var bitmaps = new List<Bitmap>(sizes.Length);
        try
        {
            foreach (var sz in sizes)
            {
                var scaled = new Bitmap(sz, sz, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.Clear(Color.Transparent);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(master, 0, 0, sz, sz);
                }
                bitmaps.Add(scaled);
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, BuildMultiSizeIco(bitmaps));
        }
        finally
        {
            foreach (var b in bitmaps) b.Dispose();
        }
    }

    private static byte[] BuildMultiSizeIco(IReadOnlyList<Bitmap> bitmaps)
    {
        var payloads = new List<byte[]>(bitmaps.Count);
        foreach (var bmp in bitmaps)
        {
            if (bmp.Width >= 256 || bmp.Height >= 256)
            {
                using var png = new MemoryStream();
                bmp.Save(png, ImageFormat.Png);
                payloads.Add(png.ToArray());
            }
            else
            {
                payloads.Add(EncodeDibIconImage(bmp));
            }
        }

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)bitmaps.Count);
            uint offset = (uint)(6 + 16 * bitmaps.Count);
            for (int i = 0; i < bitmaps.Count; i++)
            {
                var b = bitmaps[i];
                var p = payloads[i];
                bw.Write((byte)(b.Width >= 256 ? 0 : b.Width));
                bw.Write((byte)(b.Height >= 256 ? 0 : b.Height));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write((uint)p.Length);
                bw.Write(offset);
                offset += (uint)p.Length;
            }
            foreach (var p in payloads) bw.Write(p);
        }
        return ms.ToArray();
    }

    private static byte[] EncodeDibIconImage(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        int xorBytes = w * h * 4;
        int andStride = ((w + 31) / 32) * 4;
        int andBytes = andStride * h;
        var data = new byte[40 + xorBytes + andBytes];
        using (var ms = new MemoryStream(data))
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(40); bw.Write(w); bw.Write(h * 2);
            bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(0);
            bw.Write(xorBytes + andBytes);
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
        }
        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var raw = new byte[Math.Abs(bd.Stride) * h];
            Marshal.Copy(bd.Scan0, raw, 0, raw.Length);
            int xorBase = 40, andBase = 40 + xorBytes;
            for (int y = 0; y < h; y++)
            {
                int srcRow = (h - 1 - y) * bd.Stride;
                int dstXor = xorBase + y * w * 4;
                int dstAnd = andBase + y * andStride;
                for (int x = 0; x < w; x++)
                {
                    int si = srcRow + x * 4, di = dstXor + x * 4;
                    data[di] = raw[si]; data[di + 1] = raw[si + 1]; data[di + 2] = raw[si + 2]; data[di + 3] = raw[si + 3];
                    if (raw[si + 3] == 0) data[dstAnd + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }
            }
        }
        finally { bmp.UnlockBits(bd); }
        return data;
    }
}
