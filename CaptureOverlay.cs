using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace Recortador;

enum SnipMode { Rectangle, Window, FullScreen, FreeForm }

sealed class CaptureOverlay : Form
{
    // ---- P/Invoke ----
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int L, T, R, B; }

    delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr hdcDest, int x, int y, int w, int h, IntPtr hdcSrc, int sx, int sy, uint rop);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetInt(IntPtr h, int attr, out int v, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetRect(IntPtr h, int attr, out RECT v, int size);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    const int WM_DPICHANGED = 0x02E0, WM_GETDPISCALEDSIZE = 0x02E4;

    // ---- Pure helpers (callable from SelfTest) ----
    internal static Bitmap CaptureScreen(Rectangle area)
    {
        var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            IntPtr src = GetDC(IntPtr.Zero), dst = g.GetHdc();
            bool ok;
            try { ok = BitBlt(dst, 0, 0, area.Width, area.Height, src, area.X, area.Y, SRCCOPY | CAPTUREBLT); }
            finally { g.ReleaseHdc(dst); ReleaseDC(IntPtr.Zero, src); }
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), "BitBlt falló");
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    internal static Rectangle Normalize(Point a, Point b) =>
        Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    internal static Bitmap Crop(Bitmap src, Rectangle r)
    {
        r.Intersect(new Rectangle(0, 0, src.Width, src.Height));
        if (r.Width < 1 || r.Height < 1) r = new Rectangle(0, 0, 1, 1); // MS: 2026-12-18: never return a 0-size bitmap
        var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(src, new Rectangle(0, 0, r.Width, r.Height), r, GraphicsUnit.Pixel);
        return bmp;
    }

    internal static Bitmap CropFreeForm(Bitmap src, Point[] polygon)
    {
        var box = new Rectangle(0, 0, 1, 1);
        if (polygon.Length > 0)
        {
            box = Rectangle.FromLTRB(polygon.Min(p => p.X), polygon.Min(p => p.Y), polygon.Max(p => p.X), polygon.Max(p => p.Y));
            box.Intersect(new Rectangle(0, 0, src.Width, src.Height));
        }
        if (box.Width < 1 || box.Height < 1) box = new Rectangle(0, 0, 1, 1);
        var bmp = new Bitmap(box.Width, box.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        if (polygon.Length >= 3)
        {
            using var path = new GraphicsPath(FillMode.Winding); // MS: 2026-12-18: Winding; con Alternate un lazo que se cruza deja blanca la zona doble
            path.AddPolygon(Array.ConvertAll(polygon, p => new Point(p.X - box.X, p.Y - box.Y)));
            g.SetClip(path);
        }
        g.DrawImage(src, new Rectangle(0, 0, box.Width, box.Height), box, GraphicsUnit.Pixel);
        return bmp;
    }

    internal static List<Rectangle> VisibleWindowRects()
    {
        var list = new List<Rectangle>();
        var sb = new StringBuilder(64);
        EnumProc cb = (h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            if (DwmGetInt(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            sb.Clear();
            GetClassName(h, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls is "Progman" or "WorkerW") return true;
            bool tray = cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
            if (!tray && GetWindowTextLength(h) == 0) return true;
            if (DwmGetRect(h, 9, out RECT r, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(h, out r)) return true;
            var rc = Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
            if (rc.Width > 0 && rc.Height > 0) list.Add(rc);
            return true;
        };
        EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list;
    }

    public static Bitmap? Snip(ref SnipMode mode)
    {
        var vs = SystemInformation.VirtualScreen;
        using var shot = CaptureScreen(vs);
        if (mode == SnipMode.FullScreen) return Crop(shot, new Rectangle(Point.Empty, vs.Size));

        var windows = VisibleWindowRects(); // MS: 2026-12-18: before the overlay exists so it is never listed
        // MS: 2026-12-18: the default buffer cap is smaller than the virtual screen, which would allocate a full-size buffer on every paint
        var ctx = BufferedGraphicsManager.Current;
        var oldMax = ctx.MaximumBuffer;
        ctx.MaximumBuffer = vs.Size;
        try
        {
            using var ov = new CaptureOverlay(shot, vs, mode, windows, Cursor.Position);
            ov.ShowDialog();
            mode = ov.pick;
            return ov.result;
        }
        finally { ctx.MaximumBuffer = oldMax; ctx.Invalidate(); }
    }

    // ---- Instance state ----
    static readonly SnipMode[] BtnModes = { SnipMode.Rectangle, SnipMode.Window, SnipMode.FullScreen, SnipMode.FreeForm };
    static readonly string[] BtnNames = { "Rectángulo", "Ventana", "Pantalla completa", "Forma libre", "Cerrar" };
    static readonly int[] BtnGlyphs = { 0xF407, 0xF7ED, 0xE740, 0xF408, 0xE711 };
    const TextFormatFlags TextFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;

    readonly Bitmap shot;
    readonly Rectangle vs;
    readonly Bitmap bright, dim;
    readonly List<Rectangle> windows = new();   // client coords
    readonly List<Rectangle> monitors = new();  // client coords
    readonly List<Point> pts = new();
    readonly float s;
    readonly Font labelFont;
    readonly Bitmap[] icons;
    static readonly Color Ink = Color.FromArgb(0x60, 0xCD, 0xFF);   // MS: 2026-12-22: el overlay es oscuro con cualquier tema de Windows
    readonly Pen penAccent = new(Ink, 1), penFree = new(Ink, 2) { LineJoin = LineJoin.Round };
    readonly Pen penPanel = new(Color.FromArgb(36, Color.White), 1), penSep = new(Color.FromArgb(48, Color.White), 1);
    readonly Rectangle panel, area;
    readonly Rectangle[] btns = new Rectangle[5];
    readonly int halfGap, shadow;   // shadow = cuanto puede sobresalir la sombra de una caja

    SnipMode pick;
    Bitmap? result;
    Rectangle region;        // bright area (selection or hovered window)
    Point anchor, lastPt;
    bool dragging, pressed;
    int hoverBtn = -1, downBtn = -1;

    CaptureOverlay(Bitmap shot, Rectangle vs, SnipMode mode, List<Rectangle> wins, Point cursor)
    {
        this.shot = shot; this.vs = vs; pick = mode;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;
        BackColor = Color.Black;
        Bounds = vs;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Opaque, true);

        var off = new Point(-vs.X, -vs.Y);
        foreach (var w in wins) { var r = w; r.Offset(off); windows.Add(r); }
        foreach (var m in Screen.AllScreens) { var r = m.Bounds; r.Offset(off); monitors.Add(r); }

        bright = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppPArgb);
        dim = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppPArgb);
        var full = new Rectangle(0, 0, vs.Width, vs.Height);
        using (var g = Graphics.FromImage(bright))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(shot, full, full, GraphicsUnit.Pixel);
        }
        using (var g = Graphics.FromImage(dim))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(bright, full, full, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            using var veil = new SolidBrush(Color.FromArgb(102, 0, 0, 0));
            g.FillRectangle(veil, full);
        }

        s = DeviceDpi / 96f;
        labelFont = new Font(Theme.Body.FontFamily, 13f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        icons = Array.ConvertAll(BtnGlyphs, code => Theme.Icon(code, Px(20), Color.White));

        int b = Px(40), gap = Px(4), pad = Px(6), sep = Px(13);
        halfGap = gap / 2;
        shadow = Px(10);
        var mon = monitors.FirstOrDefault(r => r.Contains(cursor.X + off.X, cursor.Y + off.Y));
        if (mon.IsEmpty) mon = monitors[0];
        int width = pad * 2 + b * 5 + gap * 3 + sep;
        panel = new Rectangle(mon.X + (mon.Width - width) / 2, mon.Y + Px(12), width, b + pad * 2);
        for (int i = 0; i < 4; i++) btns[i] = new Rectangle(panel.X + pad + i * (b + gap), panel.Y + pad, b, b);
        btns[4] = new Rectangle(btns[3].Right + sep, panel.Y + pad, b, b);
        // MS: 2026-12-22: incluye la sombra y la etiqueta de abajo; si queda corta, al repintar quedan restos en pantalla.
        area = Rectangle.FromLTRB(panel.X - shadow, panel.Y - shadow, panel.Right + shadow,
            panel.Bottom + Px(8) + labelFont.Height + Px(8) + shadow);
        lastPt = new Point(cursor.X + off.X, cursor.Y + off.Y);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            bright.Dispose(); dim.Dispose(); labelFont.Dispose();
            foreach (var i in icons) i.Dispose();
            penAccent.Dispose(); penFree.Dispose(); penPanel.Dispose(); penSep.Dispose();
            // result is owned by the caller
        }
        base.Dispose(disposing);
    }

    // ---- Window plumbing ----
    void Place() => SetWindowPos(Handle, new IntPtr(-1), vs.X, vs.Y, vs.Width, vs.Height, 0x0010 | 0x0200); // NOACTIVATE | NOOWNERZORDER

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Place(); }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Place();
        Activate();
        if (GetForegroundWindow() != Handle)
        {
            // MS: 2026-12-18: an ALT tap lets SetForegroundWindow succeed when we were launched from a hotkey/tray
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
            SetForegroundWindow(Handle);
        }
        Focus();
        if (pick == SnipMode.Window) SetRegion(HitWindow(lastPt));
    }

    protected override void WndProc(ref Message m)
    {
        // MS: 2026-12-18: never let DPI changes rescale/move the virtual-screen-sized window
        if (m.Msg == WM_DPICHANGED) { m.Result = IntPtr.Zero; return; }
        if (m.Msg == WM_GETDPISCALEDSIZE) { m.Result = IntPtr.Zero; return; }
        base.WndProc(ref m);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    // ---- Geometry helpers ----
    int Px(int v) => (int)Math.Round(v * s);

    // Cada boton se queda con la mitad del hueco vecino: al pasar de uno a otro la etiqueta no parpadea.
    int BtnAt(Point p) => Array.FindIndex(btns, r => Rectangle.Inflate(r, halfGap, 0).Contains(p));

    Point Clamp(Point p) => new(Math.Clamp(p.X, 0, Width), Math.Clamp(p.Y, 0, Height));

    Rectangle HitWindow(Point p)
    {
        foreach (var w in windows)
            if (w.Contains(p)) return Rectangle.Intersect(w, ClientRectangle);
        foreach (var m in monitors)
            if (m.Contains(p)) return Rectangle.Intersect(m, ClientRectangle);
        return Rectangle.Empty;
    }

    static string SizeText(Rectangle r) => $"{r.Width} × {r.Height}";

    Rectangle LabelRect(Rectangle r)
    {
        var t = TextRenderer.MeasureText(SizeText(r), labelFont, new Size(int.MaxValue, int.MaxValue), TextFlags);
        int w = t.Width + Px(20), h = t.Height + Px(8), gap = Px(8);
        int y = r.Bottom + gap;
        if (y + h > Height) y = r.Top - gap - h;
        if (y < 0) y = r.Top + gap;
        return new Rectangle(Math.Clamp(r.X, 0, Math.Max(0, Width - w)), y, w, h);
    }

    Rectangle Dirty(Rectangle r)
    {
        if (r.IsEmpty) return r;
        var d = r; d.Inflate(3, 3);
        return Rectangle.Union(d, Rectangle.Inflate(LabelRect(r), shadow, shadow));
    }

    // MS: 2026-12-18: Invalidate(Rectangle.Empty) repaints the whole form, so empty dirty rects are skipped
    void Inv(Rectangle r) { if (!r.IsEmpty) Invalidate(r); }

    void SetRegion(Rectangle r)
    {
        if (r == region) return;
        Inv(Dirty(region));
        region = r;
        Inv(Dirty(r));
    }

    // ---- Painting ----
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
        if (clip.IsEmpty) return;

        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(dim, clip, clip, GraphicsUnit.Pixel);
        var act = Rectangle.Intersect(region, clip);
        if (!act.IsEmpty) g.DrawImage(bright, act, act, GraphicsUnit.Pixel);
        g.CompositingMode = CompositingMode.SourceOver;

        if (!region.IsEmpty)
        {
            g.SmoothingMode = SmoothingMode.None;
            g.DrawRectangle(penAccent, region.X - 1, region.Y - 1, region.Width + 1, region.Height + 1);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            DrawLabel(g, LabelRect(region), SizeText(region));
        }
        if (pts.Count > 1)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawLines(penFree, pts.ToArray());
        }
        if (!dragging && clip.IntersectsWith(area)) DrawToolbar(g);
    }

    // MS: 2026-12-22: barra y etiquetas comparten la misma caja: sombra suave, fondo casi opaco y borde fino.
    void Box(Graphics g, Rectangle r, float rad)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        for (int i = 8; i >= 1; i--)
        {
            var sh = RectangleF.Inflate(r, i * s, i * s);
            sh.Offset(0, 2 * s);
            Theme.Fill(g, sh, rad + i * s, Color.FromArgb(8, Color.Black));
        }
        Theme.Fill(g, r, rad, Color.FromArgb(245, 0x20, 0x20, 0x20));
        g.PixelOffsetMode = PixelOffsetMode.Default;
        using var path = Theme.Round(new RectangleF(r.X, r.Y, r.Width - 1, r.Height - 1), rad);
        g.DrawPath(penPanel, path);
    }

    void DrawLabel(Graphics g, Rectangle r, string text)
    {
        Box(g, r, r.Height / 2f);
        TextRenderer.DrawText(g, text, labelFont, r, Color.White, TextFlags);
    }

    void DrawToolbar(Graphics g)
    {
        Box(g, panel, 12 * s);
        for (int i = 0; i < 5; i++)
        {
            bool active = i < 4 && BtnModes[i] == pick;
            if (active || i == hoverBtn)
            {
                g.PixelOffsetMode = PixelOffsetMode.Half;
                Theme.Fill(g, btns[i], 6 * s, active ? Theme.Accent : Color.FromArgb(36, Color.White));
                g.PixelOffsetMode = PixelOffsetMode.Default;
            }
            var ico = icons[i];
            g.DrawImage(ico, new Rectangle(btns[i].X + (btns[i].Width - ico.Width) / 2, btns[i].Y + (btns[i].Height - ico.Height) / 2, ico.Width, ico.Height),
                new Rectangle(Point.Empty, ico.Size), GraphicsUnit.Pixel);
        }
        int sx = (btns[3].Right + btns[4].X) / 2;
        g.DrawLine(penSep, sx, panel.Y + Px(14), sx, panel.Bottom - Px(14));
        if (hoverBtn >= 0)
        {
            var t = TextRenderer.MeasureText(BtnNames[hoverBtn], labelFont, new Size(int.MaxValue, int.MaxValue), TextFlags);
            int w = t.Width + Px(24), h = t.Height + Px(8);
            DrawLabel(g, new Rectangle(panel.X + (panel.Width - w) / 2, panel.Bottom + Px(8), w, h), BtnNames[hoverBtn]);
        }
    }

    // ---- Input ----
    void Finish(Bitmap? bmp, DialogResult r) { result = bmp; DialogResult = r; }

    void SetMode(SnipMode m)
    {
        pick = m;
        pts.Clear();
        SetRegion(m == SnipMode.Window ? HitWindow(lastPt) : Rectangle.Empty);
        Invalidate(area);
        Invalidate();
    }

    void SetHover(int i)
    {
        if (i == hoverBtn) return;
        hoverBtn = i;
        Invalidate(area);
    }

    void SetDragging(bool d)
    {
        dragging = d;
        Invalidate(area);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) { e.Handled = true; Finish(null, DialogResult.Cancel); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right) return; // MS: 2026-12-18: se cancela al soltar; si se cancela en el down, el WM_RBUTTONUP le llega a la ventana de abajo y abre su menú
        if (e.Button != MouseButtons.Left) return;
        if (!dragging && panel.Contains(e.Location))
        {
            downBtn = BtnAt(e.Location);
            return;
        }
        pressed = true;
        lastPt = e.Location;
        if (pick == SnipMode.Window) return;
        anchor = Clamp(e.Location);
        pts.Clear();
        if (pick == SnipMode.FreeForm) pts.Add(anchor);
        SetRegion(Rectangle.Empty);
        SetDragging(true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        lastPt = e.Location;
        bool onBar = !dragging && panel.Contains(e.Location);
        SetHover(onBar ? BtnAt(e.Location) : -1);
        var want = onBar ? Cursors.Default : Cursors.Cross;
        if (Cursor != want) Cursor = want;

        var p = Clamp(e.Location);
        if (dragging && pick == SnipMode.Rectangle) SetRegion(Normalize(anchor, p));
        else if (dragging && pick == SnipMode.FreeForm && pts[^1] != p)
        {
            var d = Rectangle.Inflate(Normalize(pts[^1], p), 4, 4);
            pts.Add(p);
            Invalidate(d);
        }
        else if (pick == SnipMode.Window && !dragging) SetRegion(HitWindow(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(-1);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) { Finish(null, DialogResult.Cancel); return; }
        if (e.Button != MouseButtons.Left) return;
        if (downBtn >= 0)
        {
            int i = downBtn; downBtn = -1;
            if (panel.Contains(e.Location) && BtnAt(e.Location) == i) Pick(i);
            return;
        }
        if (!pressed) return;
        pressed = false;

        if (pick == SnipMode.Window)
        {
            var r = HitWindow(e.Location);
            if (!r.IsEmpty) Finish(Crop(shot, r), DialogResult.OK);
            return;
        }
        if (pick == SnipMode.Rectangle && region.Width >= 2 && region.Height >= 2)
        {
            Finish(Crop(shot, region), DialogResult.OK);
            return;
        }
        if (pick == SnipMode.FreeForm && pts.Count >= 3)
        {
            var poly = pts.ToArray();
            var box = Rectangle.FromLTRB(poly.Min(q => q.X), poly.Min(q => q.Y), poly.Max(q => q.X), poly.Max(q => q.Y));
            if (box.Width >= 2 && box.Height >= 2)
            {
                Finish(CropFreeForm(shot, poly), DialogResult.OK);
                return;
            }
        }
        // too small: ignore and stay open
        pts.Clear();
        SetRegion(Rectangle.Empty);
        SetDragging(false);
        Invalidate();
    }

    void Pick(int i)
    {
        if (i == 4) { Finish(null, DialogResult.Cancel); return; }
        if (BtnModes[i] == SnipMode.FullScreen)
        {
            Finish(Crop(shot, new Rectangle(Point.Empty, shot.Size)), DialogResult.OK);
            return;
        }
        SetMode(BtnModes[i]);
    }
}
