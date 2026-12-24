using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Recortador;

sealed class EditorForm : Form
{
    internal enum Kind { Pen, Highlighter, Arrow, Rect, Text }

    internal sealed record Stroke(Kind Kind, Color Color, float Width, PointF[] Points, string? Text = null);

    enum Tool { None, Pen, Highlighter, Eraser, Arrow, Rect, Text, Crop }

    sealed record Snapshot(Bitmap Image, Stroke[] Strokes);

    // MS: 2026-12-18: control sin propiedades publicas (WFO1000); toda la logica vive en el formulario.
    sealed class Canvas : Control
    {
        public Canvas()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint | ControlStyles.Selectable, true);
            DoubleBuffered = true;
        }
    }

    // MS: 2026-12-18: evita que el panel salte al origen al recuperar el foco (ScrollToControl con Left/Top negativos) y hace que Ctrl+rueda haga zoom en todo el panel.
    sealed class ScrollPanel : Panel
    {
        [DllImport("user32.dll")] static extern IntPtr GetWindowDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);

        public ScrollPanel() => DoubleBuffered = true;

        // MS: 2026-12-22: en modo oscuro Windows deja gris clara la esquina entre las dos barras de scroll. Se tapa en WM_NCPAINT y tambien en
        // WM_WINDOWPOSCHANGED, porque al cambiar de tamaño el primero llega cuando Width y Height todavia tienen el valor anterior.
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg is not (0x85 or 0x47) || !Theme.Dark || !HScroll || !VScroll) return;
            IntPtr dc = GetWindowDC(Handle);
            if (dc == IntPtr.Zero) return;
            int w = SystemInformation.VerticalScrollBarWidth, h = SystemInformation.HorizontalScrollBarHeight;
            using (var g = Graphics.FromHdc(dc))
            using (var br = new SolidBrush(BackColor)) g.FillRectangle(br, Width - w, Height - h, w, h);
            ReleaseDC(Handle, dc);
        }

        protected override Point ScrollToControl(Control activeControl) => DisplayRectangle.Location;

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if ((ModifierKeys & Keys.Control) != 0 && FindForm() is EditorForm f)
            {
                f.ZoomBy(Math.Pow(ZoomStep, e.Delta / 120.0), e.Location);
                if (e is HandledMouseEventArgs h) h.Handled = true;
                return;
            }
            base.OnMouseWheel(e);
        }
    }

    const float HlAlphaMax = 0x70;
    const double MinZoom = 0.1, MaxZoom = 8.0, ZoomStep = 1.25;
    const string CopiedText = "Copiado";
    const int ToastEnd = 1750;

    readonly Action<Form> _newSnip;
    readonly HashSet<Bitmap> _owned = new();      // every bitmap ever used as state: disposed on FormClosed
    readonly List<Bitmap> _imgs = new();          // toolbar / menu images
    readonly Stack<Snapshot> _undo = new();
    readonly Stack<Snapshot> _redo = new();
    readonly Panel _panel;
    readonly Canvas _canvas;
    readonly ToolStrip _strip, _status;
    readonly ToolStripLabel _sizeLabel;
    readonly ToolStripButton _btnUndo, _btnRedo, _btnCopy, _btnZoom;
    readonly Bitmap _imgCopy, _imgDone;
    readonly Dictionary<Tool, ToolStripItem> _toolItems = new();
    readonly float _s;                            // MS: 2026-12-22: px reales por cada px de diseño (96 DPI)

    Bitmap _image;
    List<Stroke> _strokes = new();
    double _zoom = 1.0;
    Tool _tool = Tool.None;
    bool _dirty, _copied;

    Color _penColor = Color.Red, _hlColor = Color.FromArgb(255, 235, 0);
    float _penWidth = 4, _hlWidth = 18, _textSize = 24;

    // MS: 2026-12-18: cuadro de texto en edicion (hijo del canvas, se mueve con el scroll); null si no hay.
    TextBox? _tb;
    PointF _tbAt;
    float _tbSize;
    Color _tbCol;
    RectangleF _tbLast;   // MS: 2026-12-18: ultima region sucia del texto en edicion (coords de imagen)

    // gesture state
    bool _down, _eraseSnap;
    int _wheelRest;
    readonly List<PointF> _pts = new();
    PointF _p0, _p1;

    // MS: 2026-12-22: aviso de copiado/guardado. _toastAt es el cuadro actual: el panel y el canvas pintan el mismo aunque lo hagan en momentos distintos.
    readonly System.Windows.Forms.Timer _toastTimer = new() { Interval = 15 };
    readonly Stopwatch _toastClock = new();
    string? _toast;
    (float Alpha, float Rise, float Check) _toastAt;

    public EditorForm(Bitmap image, Action<Form> newSnip)
    {
        _image = image;
        _owned.Add(image);
        _newSnip = newSnip;

        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        Theme.Chrome(this);
        _s = DeviceDpi / 96f;

        _panel = new ScrollPanel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Work };
        _canvas = new Canvas { BackColor = Theme.Work, Cursor = Cursors.Default };
        _panel.Controls.Add(_canvas);

        // --- toolbar ---
        _strip = new ToolStrip { Dock = DockStyle.Top, Padding = new Padding(S(8), S(6), S(8), S(7)) };
        var penColors = new (string, Color)[]
        {
            ("Rojo", Color.Red), ("Negro", Color.Black), ("Azul", Color.FromArgb(0, 90, 220)),
            ("Verde", Color.FromArgb(0, 170, 60)), ("Amarillo", Color.FromArgb(255, 220, 0)), ("Blanco", Color.White),
        };
        var hlColors = new (string, Color)[]
        {
            ("Amarillo", Color.FromArgb(255, 235, 0)), ("Verde", Color.FromArgb(0, 230, 64)),
            ("Rosa", Color.FromArgb(255, 105, 180)), ("Celeste", Color.FromArgb(0, 200, 255)),
        };
        Color PenInk() => _penColor;

        _strip.Items.Add(Theme.Button(_s, Glyph(0xE710), "Nuevo recorte (Ctrl+N)", (_, _) => NewSnip(), "Nuevo"));
        _strip.Items.Add(Theme.Separator(_s));
        ToolSplit(Tool.Pen, 0xE70F, "Lápiz", penColors, PenInk, c => _penColor = c,
            new (string, float)[] { ("Fino (2 px)", 2), ("Medio (4 px)", 4), ("Grueso (8 px)", 8) }, () => _penWidth, w => _penWidth = w);
        ToolSplit(Tool.Highlighter, 0xE7E6, "Resaltador", hlColors, () => _hlColor, c => _hlColor = c,
            new (string, float)[] { ("12 px", 12), ("18 px", 18), ("28 px", 28) }, () => _hlWidth, w => _hlWidth = w);
        ToolBtn(Tool.Eraser, 0xE75C, "Borrador");
        ToolBtn(Tool.Arrow, 0xE72A, "Flecha", PenInk, -45);
        ToolBtn(Tool.Rect, 0xE739, "Rectángulo", PenInk);
        ToolSplit(Tool.Text, 0xE8D2, "Texto (Enter confirma, Mayús+Enter nueva línea, Esc cancela)", penColors, PenInk, c => _penColor = c,
            new (string, float)[] { ("Pequeño (16 px)", 16), ("Mediano (24 px)", 24), ("Grande (36 px)", 36) }, () => _textSize, w => _textSize = w);
        ToolBtn(Tool.Crop, 0xE7A8, "Recortar");
        _strip.Items.Add(Theme.Separator(_s));
        _strip.Items.Add(_btnUndo = Theme.Button(_s, Glyph(0xE7A7), "Deshacer (Ctrl+Z)", (_, _) => Undo()));
        _strip.Items.Add(_btnRedo = Theme.Button(_s, Glyph(0xE7A6), "Rehacer (Ctrl+Y)", (_, _) => Redo()));

        _imgCopy = Glyph(0xE8C8);
        _imgDone = Glyph(0xE73E);
        _btnCopy = Theme.Button(_s, _imgCopy, "Copiar (Ctrl+C)", (_, _) => CopyToClipboard(), "Copiar");
        _btnCopy.Tag = Theme.Primary;
        AddRight(_strip, _btnCopy, Theme.Button(_s, Glyph(0xE74E), "Guardar (Ctrl+S)", (_, _) => Save()));

        // --- status bar ---
        _status = new ToolStrip { Dock = DockStyle.Bottom, Padding = new Padding(S(8), S(3), S(8), S(3)) };
        _status.Items.Add(_sizeLabel = new ToolStripLabel { ForeColor = Theme.Muted, Margin = new Padding(S(8), 0, 0, 0) });
        _btnZoom = Theme.Button(_s, null, "Tamaño real (Ctrl+0)", (_, _) => SetZoom(1), "800 %");   // MS: 2026-12-22: el ancho sale del texto mas largo
        var zoomIn = Theme.Button(_s, Glyph(0xE710, 16), "Acercar (Ctrl++)", (_, _) => ZoomBy(ZoomStep));
        var zoomOut = Theme.Button(_s, Glyph(0xE738, 16), "Alejar (Ctrl+-)", (_, _) => ZoomBy(1 / ZoomStep));
        zoomIn.Width = zoomOut.Width = S(28);
        zoomIn.Height = zoomOut.Height = _btnZoom.Height = S(26);
        AddRight(_status, zoomIn, _btnZoom, zoomOut);

        foreach (var strip in new[] { _strip, _status })
        {
            // MS: 2026-12-22: los botones de solo icono no tienen texto para el lector de pantalla.
            foreach (ToolStripItem i in strip.Items) if (string.IsNullOrEmpty(i.Text)) i.AccessibleName = i.ToolTipText;
            Theme.Style(strip, _s);
        }
        Controls.Add(_panel);
        Controls.Add(_strip);
        Controls.Add(_status);

        // --- placement: image at initial zoom, clamped to 92 % of the working area of the cursor's screen ---
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        int bars = _strip.PreferredSize.Height + _status.PreferredSize.Height, air = 2 * S(24);
        int maxW = (int)(wa.Width * 0.92), maxH = (int)(wa.Height * 0.92) - bars;
        // MS: 2026-12-22: si entra al 100 % se muestra al 100 % (nitida) aunque quede menos aire; si no, se ajusta con la mitad del aire para verla lo mas grande posible.
        if (image.Width > maxW || image.Height > maxH)
        {
            air /= 2;
            _zoom = Math.Clamp(Math.Min((maxW - air) / (double)image.Width, (maxH - air) / (double)image.Height), MinZoom, 1.0);
        }
        // MS: 2026-12-22: el tope maxW/maxH nunca deja menos lugar que el canvas (el zoom ya lo respeta): con 1 px menos aparecian ambas barras.
        var cs = CanvasSize();
        // MS: 2026-12-22: ancho minimo = lo que piden los items (mas aire entre los dos grupos): ninguno cae en el menu de desborde.
        int minW = _strip.PreferredSize.Width + S(16);
        MinimumSize = SizeFromClientSize(new Size(minW, S(240)));
        ClientSize = new Size(Math.Max(Math.Min(cs.Width + air, maxW), minW), Math.Max(Math.Min(cs.Height + air, maxH) + bars, S(400)));
        Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);

        _canvas.Size = cs;
        _btnZoom.Text = ZoomText();
        UpdateTitle();
        UpdateTools();
        UpdateUndoRedo();

        // MS: 2026-12-18: misma secuencia que ResizeCanvas; sin rehacer el layout el rango de scroll queda con el centrado anterior.
        _panel.Resize += (_, _) => { _canvas.Location = _panel.AutoScrollPosition; _panel.PerformLayout(); Reposition(); };
        // MS: 2026-12-22: borra el borde viejo del recorte y, con un aviso a la vista, los pixeles que arrastro el scroll.
        void Moved(object? s, EventArgs e) => _panel.Invalidate(_toast != null);
        _canvas.Move += Moved;
        _canvas.Resize += Moved;
        _panel.Resize += Moved;
        // MS: 2026-12-18: si se pierde la captura a mitad de un gesto (WM_CANCELMODE, otro boton) se cancela el gesto.
        _canvas.MouseCaptureChanged += (_, _) => { if (_down && !_canvas.Capture) { _down = false; _pts.Clear(); _canvas.Invalidate(); } };
        _panel.Paint += PaintPanel;
        _canvas.Paint += PaintCanvas;
        _canvas.MouseDown += CanvasDown;
        // MS: 2026-12-22: el margen alrededor de la imagen tambien sirve para empezar un recorte desde afuera y para confirmar una nota.
        // Los demas trazos no: un clic en el margen dejaria un punto invisible.
        _panel.MouseDown += (_, e) =>
        {
            if (_tb == null && _tool != Tool.Crop) return;
            CanvasDown(null, new MouseEventArgs(e.Button, e.Clicks, e.X - _canvas.Left, e.Y - _canvas.Top, 0));
            if (_down) _canvas.Capture = true;
        };
        _canvas.MouseMove += CanvasMove;
        _canvas.MouseUp += CanvasUp;
        _canvas.MouseWheel += CanvasWheel;
        _canvas.MouseEnter += (_, _) => { if (ActiveForm == this && _tb == null && !_canvas.Focused) _canvas.Focus(); };
        _toastTimer.Tick += ToastTick;
        FormClosing += OnFormClosing;
        FormClosed += OnFormClosed;
    }

    // ------------------------------------------------------------------ toolbar helpers

    int S(double px) => (int)Math.Round(px * _s);

    Bitmap Keep(Bitmap b) { _imgs.Add(b); return b; }

    Bitmap Glyph(int code, int px = 20, float angle = 0) => Keep(Theme.Icon(code, S(px), Theme.Text, angle));

    // MS: 2026-12-18: los items alineados a la derecha se apilan desde el borde: el primero agregado queda mas a la derecha.
    static void AddRight(ToolStrip strip, params ToolStripItem[] items)
    {
        foreach (var it in items) { it.Alignment = ToolStripItemAlignment.Right; strip.Items.Add(it); }
    }

    void ToolBtn(Tool t, int code, string name, Func<Color>? ink = null, float angle = 0)
    {
        var b = Theme.Button(_s, Glyph(code, 20, angle), name, (_, _) => SelectTool(t));
        b.Tag = ink;
        _toolItems[t] = b;
        _strip.Items.Add(b);
    }

    // MS: 2026-12-22: herramienta con menu de colores y tamaños; cada item lleva su valor en Tag.
    void ToolSplit(Tool t, int code, string name, (string Name, Color Color)[] colors, Func<Color> getColor, Action<Color> setColor,
        (string Name, float W)[] sizes, Func<float> getWidth, Action<float> setWidth)
    {
        var b = Theme.SplitButton(_s, Glyph(code), name, getColor, (_, _) => SelectTool(t));
        var items = b.DropDownItems;
        foreach (var (text, c) in colors)
            items.Add(new ToolStripMenuItem(text, Sample(c, 16, 8), (_, _) => { setColor(c); SetTool(t); }) { Tag = c });
        var more = new ToolStripMenuItem("Más colores…", Glyph(0xE790, 16), (_, _) =>
        {
            using var dlg = new ColorDialog { Color = getColor(), FullOpen = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            setColor(dlg.Color);
            SetTool(t);
        });
        items.Add(more);
        items.Add(new ToolStripSeparator());
        foreach (var (text, w) in sizes)
        {
            var line = t == Tool.Pen ? Sample(Theme.Text, w, w / 2) : t == Tool.Highlighter ? Sample(Theme.Muted, w / 2, 2) : null;
            items.Add(new ToolStripMenuItem(text, line, (_, _) => { setWidth(w); SetTool(t); }) { Tag = w });
        }

        // MS: 2026-12-22: las tildes se calculan al abrir: Lápiz y Texto comparten el color y el otro menu quedaba con la tilde vieja.
        void Checks()
        {
            foreach (var m in items.OfType<ToolStripMenuItem>())
                m.Checked = m.Tag is Color c ? c.ToArgb() == getColor().ToArgb() : m.Tag is float w && w == getWidth();
            more.Checked = !colors.Any(c => c.Color.ToArgb() == getColor().ToArgb());
        }
        Checks();
        b.DropDown.Opening += (_, _) => Checks();
        _toolItems[t] = b;
        _strip.Items.Add(b);
    }

    // MS: 2026-12-22: muestra de 16 px para los menus: un circulo (h = 16) para los colores o una linea de grosor h para los tamaños.
    Bitmap Sample(Color c, float h, float radius)
    {
        var bmp = new Bitmap(S(16), S(16), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.PixelOffsetMode = PixelOffsetMode.Half;
        Theme.Fill(g, new RectangleF(0, (16 - h) / 2 * _s, 16 * _s, h * _s), radius * _s, c);
        if (h < 16) return Keep(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var ring = new Pen(Color.FromArgb(110, Theme.Text), _s);   // MS: 2026-12-22: asi el negro y el blanco se ven en cualquier tema
        g.DrawEllipse(ring, _s / 2, _s / 2, 15 * _s, 15 * _s);
        return Keep(bmp);
    }

    // ------------------------------------------------------------------ tools

    void SelectTool(Tool t) => SetTool(t == _tool ? Tool.None : t);

    void SetTool(Tool t)
    {
        EndText(true);
        _tool = t;
        UpdateTools();
        _canvas.Cursor = t == Tool.None ? Cursors.Default : t == Tool.Text ? Cursors.IBeam : Cursors.Cross;
        _panel.Cursor = t == Tool.Crop ? Cursors.Cross : Cursors.Default;
    }

    void UpdateTools()
    {
        foreach (var (t, item) in _toolItems)
        {
            if (item is ToolStripButton b) b.Checked = t == _tool;
            else if (item is Theme.Split s) s.Active = t == _tool;
        }
        _strip.Invalidate();   // MS: 2026-12-22: Active y las lineas de color no avisan cuando cambian
    }

    // ------------------------------------------------------------------ geometry (pure helpers)

    internal static float DistanceToSegment(PointF p, PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len2 = dx * dx + dy * dy;
        float t = len2 <= 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0f, 1f);
        float cx = a.X + t * dx - p.X, cy = a.Y + t * dy - p.Y;
        return MathF.Sqrt(cx * cx + cy * cy);
    }

    // MS: 2026-12-18: el radio efectivo es radius + Width/2 (el grosor del trazo cuenta como zona de impacto).
    internal static bool HitStroke(Stroke s, PointF p, float radius)
    {
        float r = radius + s.Width / 2;
        var pts = s.Points;
        if (pts.Length == 0) return false;
        switch (s.Kind)
        {
            case Kind.Rect:
            {
                if (pts.Length < 2) return false;
                float x0 = Math.Min(pts[0].X, pts[1].X), x1 = Math.Max(pts[0].X, pts[1].X);
                float y0 = Math.Min(pts[0].Y, pts[1].Y), y1 = Math.Max(pts[0].Y, pts[1].Y);
                PointF a = new(x0, y0), b = new(x1, y0), c = new(x1, y1), d = new(x0, y1);
                return DistanceToSegment(p, a, b) <= r || DistanceToSegment(p, b, c) <= r
                    || DistanceToSegment(p, c, d) <= r || DistanceToSegment(p, d, a) <= r;
            }
            case Kind.Arrow:
                return pts.Length >= 2 && DistanceToSegment(p, pts[0], pts[1]) <= r;
            case Kind.Text:
                return pts.Length >= 2 && p.X >= pts[0].X - radius && p.X <= pts[1].X + radius
                    && p.Y >= pts[0].Y - radius && p.Y <= pts[1].Y + radius;
            default:
                if (pts.Length == 1) return DistanceToSegment(p, pts[0], pts[0]) <= r;
                for (int i = 1; i < pts.Length; i++)
                    if (DistanceToSegment(p, pts[i - 1], pts[i]) <= r) return true;
                return false;
        }
    }

    // MS: 2026-12-18: fuente y formato unicos para medir y dibujar texto, asi los limites medidos coinciden con lo dibujado.
    static Font TextFont(float size) => new("Segoe UI Semibold", size, FontStyle.Regular, GraphicsUnit.Pixel);

    static StringFormat TextFmt() => new(StringFormat.GenericTypographic);

    static bool Light(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 140;

    internal static SizeF MeasureText(string text, float size)
    {
        using var bm = new Bitmap(1, 1);
        using var g = Graphics.FromImage(bm);
        using var font = TextFont(size);
        using var fmt = TextFmt();
        return g.MeasureString(text, font, PointF.Empty, fmt);
    }

    static void DrawStroke(Graphics g, Stroke s)
    {
        var pts = s.Points;
        if (pts.Length == 0) return;
        Color col = s.Kind == Kind.Highlighter ? Color.FromArgb((int)HlAlphaMax, s.Color) : s.Color;
        using var pen = new Pen(col, s.Width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        switch (s.Kind)
        {
            case Kind.Pen:
            case Kind.Highlighter:
                if (pts.Length == 1)
                {
                    using var br = new SolidBrush(col);
                    g.FillEllipse(br, pts[0].X - s.Width / 2, pts[0].Y - s.Width / 2, s.Width, s.Width);
                }
                else g.DrawLines(pen, pts);   // ONE call: no darkening where a highlighter overlaps itself
                break;
            case Kind.Arrow:
                if (pts.Length < 2) return;
                // MS: 2026-12-18: la punta se mide en multiplos del grosor; con trazo fino se agranda para que se vea.
                using (var cap = new AdjustableArrowCap(s.Width < 4 ? 4f : 3f, s.Width < 4 ? 4f : 3f, true))
                {
                    pen.CustomEndCap = cap;
                    g.DrawLine(pen, pts[0], pts[1]);
                }
                break;
            case Kind.Rect:
                if (pts.Length < 2) return;
                pen.LineJoin = LineJoin.Miter;
                g.DrawRectangle(pen, Math.Min(pts[0].X, pts[1].X), Math.Min(pts[0].Y, pts[1].Y),
                    Math.Abs(pts[1].X - pts[0].X), Math.Abs(pts[1].Y - pts[0].Y));
                break;
            case Kind.Text:
                if (pts.Length < 2 || string.IsNullOrEmpty(s.Text)) return;
                // MS: 2026-12-18: contorno (negro para colores claros, blanco para oscuros) y luego relleno, para que se lea sobre cualquier fondo.
                using (var font = TextFont(s.Width))
                using (var fmt = TextFmt())
                using (var path = new GraphicsPath())
                using (var outline = new Pen(Light(col) ? Color.Black : Color.White, Math.Max(1.5f, s.Width / 12)) { LineJoin = LineJoin.Round })
                using (var fill = new SolidBrush(col))
                {
                    path.AddString(s.Text, font.FontFamily, (int)font.Style, s.Width, pts[0], fmt);
                    g.DrawPath(outline, path);
                    g.FillPath(fill, path);
                }
                break;
        }
    }

    internal static Bitmap Flatten(Bitmap image, IEnumerable<Stroke> strokes)
    {
        var bmp = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (var s in strokes) DrawStroke(g, s);
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    static Bitmap CropBitmap(Bitmap src, Rectangle r)
    {
        var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.DrawImage(src, new Rectangle(0, 0, r.Width, r.Height), r.X, r.Y, r.Width, r.Height, GraphicsUnit.Pixel);
        return bmp;
    }

    // ------------------------------------------------------------------ canvas layout / zoom

    Size CanvasSize() => new(Math.Max(1, (int)Math.Ceiling(_image.Width * _zoom)), Math.Max(1, (int)Math.Ceiling(_image.Height * _zoom)));

    string ZoomText() => $"{Math.Round(_zoom * 100)} %";

    void UpdateTitle()
    {
        Text = $"Recorte {_image.Width} × {_image.Height} — Recortador";
        _sizeLabel.Text = $"{_image.Width} × {_image.Height} px";
    }

    // Centers the canvas when smaller than the viewport; when larger the panel's scroll position drives it.
    void Reposition()
    {
        var cs = _panel.ClientSize;
        var sp = _panel.AutoScrollPosition;
        int x = _canvas.Width < cs.Width ? (cs.Width - _canvas.Width) / 2 : sp.X;
        int y = _canvas.Height < cs.Height ? (cs.Height - _canvas.Height) / 2 : sp.Y;
        if (_canvas.Left != x || _canvas.Top != y) _canvas.Location = new Point(x, y);
    }

    void ResizeCanvas()
    {
        var sp = _panel.AutoScrollPosition;
        _canvas.Location = sp;              // drop any stale centering offset before the scroll area is recomputed
        _canvas.Size = CanvasSize();
        _panel.PerformLayout();
        Reposition();
        _canvas.Invalidate();
        _btnZoom.Text = ZoomText();
        UpdateTitle();
    }

    void ZoomBy(double factor, Point? anchor = null) => SetZoom(_zoom * factor, anchor);

    void SetZoom(double z, Point? anchor = null)
    {
        EndText(true);
        z = Math.Clamp(z, MinZoom, MaxZoom);
        if (Math.Abs(z - 1) < 0.001) z = 1;
        if (z == _zoom) return;
        // anchor is in panel client coordinates; the image point under it must stay put
        Point a = anchor ?? new Point(_panel.ClientSize.Width / 2, _panel.ClientSize.Height / 2);
        float ix = Math.Clamp((float)((a.X - _canvas.Left) / _zoom), 0, _image.Width);
        float iy = Math.Clamp((float)((a.Y - _canvas.Top) / _zoom), 0, _image.Height);
        _zoom = z;
        ResizeCanvas();
        _panel.AutoScrollPosition = new Point(Math.Max(0, (int)Math.Round(ix * z - a.X)), Math.Max(0, (int)Math.Round(iy * z - a.Y)));
        Reposition();
    }

    PointF ToImage(Point p) => new((float)(p.X / _zoom), (float)(p.Y / _zoom));

    PointF ClampToImage(PointF p) => new(Math.Clamp(p.X, 0, _image.Width), Math.Clamp(p.Y, 0, _image.Height));

    void CanvasWheel(object? sender, MouseEventArgs e)
    {
        if (e is HandledMouseEventArgs h) h.Handled = true;
        if ((ModifierKeys & Keys.Control) != 0)
        {
            ZoomBy(Math.Pow(ZoomStep, e.Delta / 120.0), new Point(_canvas.Left + e.X, _canvas.Top + e.Y));
            return;
        }
        var pos = _panel.AutoScrollPosition;
        // MS: 2026-12-18: se acumula el resto para que ruedas/touchpads de alta resolucion (Delta < 120) tambien desplacen.
        _wheelRest += e.Delta * 60; int d = _wheelRest / 120; _wheelRest -= d * 120;
        _panel.AutoScrollPosition = (ModifierKeys & Keys.Shift) != 0
            ? new Point(-pos.X - d, -pos.Y)
            : new Point(-pos.X, -pos.Y - d);
    }

    // ------------------------------------------------------------------ painting

    Stroke? Current()
    {
        if (!_down) return null;
        return _tool switch
        {
            Tool.Pen => new Stroke(Kind.Pen, _penColor, _penWidth, _pts.ToArray()),
            Tool.Highlighter => new Stroke(Kind.Highlighter, _hlColor, _hlWidth, _pts.ToArray()),
            Tool.Arrow => new Stroke(Kind.Arrow, _penColor, _penWidth, new[] { _p0, _p1 }),
            Tool.Rect => new Stroke(Kind.Rect, _penColor, _penWidth, new[] { _p0, _p1 }),
            _ => null,
        };
    }

    void PaintPanel(object? sender, PaintEventArgs e)
    {
        using (var line = new Pen(Theme.Line)) e.Graphics.DrawRectangle(line, _canvas.Left - 1, _canvas.Top - 1, _canvas.Width + 1, _canvas.Height + 1);
        PaintToast(e.Graphics, Point.Empty);
    }

    void PaintCanvas(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        float z = (float)_zoom;
        int w = _image.Width, h = _image.Height;
        // MS: 2026-12-22: con NearestNeighbor un zoom no entero (125 %, 156 %...) duplica unos pixeles y otros no: letras desparejas.
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        // MS: 2026-12-22: a 100 %, Half + ImageAttributes corre la imagen una fraccion de pixel (error de hasta 9/255); con Default es exacta.
        g.PixelOffsetMode = z == 1 ? PixelOffsetMode.Default : PixelOffsetMode.Half;
        g.ScaleTransform(z, z);
        using (var ia = new ImageAttributes())
        {
            ia.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(_image, new Rectangle(0, 0, w, h), 0, 0, w, h, GraphicsUnit.Pixel, ia);
        }
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (var s in _strokes) DrawStroke(g, s);

        if (_tb != null) PaintText(g, z);
        if (Current() is Stroke cur) DrawStroke(g, cur);
        else if (_down && _tool == Tool.Crop)
        {
            var r = RectF(_p0, _p1);
            using (var dim = new SolidBrush(Color.FromArgb(130, 0, 0, 0)))
            {
                g.SetClip(r, CombineMode.Exclude);
                g.FillRectangle(dim, -1, -1, w + 2, h + 2);   // MS: 2026-12-22: 1 px de mas: si no, la primera fila y columna quedan sin oscurecer
                g.ResetClip();
            }
            float lw = 1f / z;
            using var white = new Pen(Color.White, lw);
            using var dash = new Pen(Color.Black, lw) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(white, r.X, r.Y, r.Width, r.Height);
            g.DrawRectangle(dash, r.X, r.Y, r.Width, r.Height);
        }
        PaintToast(g, _canvas.Location);
    }

    static RectangleF RectF(PointF a, PointF b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    // ------------------------------------------------------------------ mouse gestures

    void CanvasDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_tb != null)
        {
            var ip = ToImage(e.Location);
            if (!TextFrame().Contains(ip)) { EndText(true); return; }
            // MS: 2026-12-18: clic dentro del marco sigue editando y lleva el cursor a la letra mas cercana; fuera confirma
            _tb.Focus();
            _tb.Select(CaretIndexAt(new PointF(ip.X - _tbAt.X, ip.Y - _tbAt.Y)), 0);
            InvalidateText();
            return;
        }
        if (_tool == Tool.None) return;
        var p = ToImage(e.Location);
        if (_tool == Tool.Text) { BeginText(p); return; }
        _down = true;
        _eraseSnap = false;
        switch (_tool)
        {
            case Tool.Pen:
            case Tool.Highlighter:
                _pts.Clear();
                _pts.Add(p);
                break;
            case Tool.Eraser:
                Erase(p);
                break;
            case Tool.Crop:
                p = ClampToImage(p);
                _p0 = _p1 = p;
                break;
            default:
                _p0 = _p1 = p;
                break;
        }
        _canvas.Invalidate();
    }

    void CanvasMove(object? sender, MouseEventArgs e)
    {
        if (!_down) return;
        var p = ToImage(e.Location);
        RectangleF dirty;
        switch (_tool)
        {
            case Tool.Pen:
            case Tool.Highlighter:
                var last = _pts[^1];
                if (Dist(p, last) < 1) return;
                _pts.Add(p);
                dirty = RectF(last, p);
                break;
            case Tool.Eraser:
                Erase(p);   // Erase invalida solo si borró algo
                return;
            default:        // Arrow, Rect, Crop: forma anterior ∪ forma nueva
                dirty = RectF(_p0, _p1);
                _p1 = _tool == Tool.Crop ? ClampToImage(p) : p;
                dirty = RectangleF.Union(dirty, RectF(_p0, _p1));
                break;
        }
        // MS: 2026-12-18: solo se repinta lo que cambió; repintar entero un recorte grande (4 megapíxeles) en cada movimiento cuesta ~20 ms.
        float pad = _tool == Tool.Highlighter ? _hlWidth : 4 * _penWidth;   // medio grosor, punta de flecha (hasta 4x el grosor) y borde del recorte
        dirty.Inflate(pad, pad);
        _canvas.Invalidate(Rectangle.FromLTRB((int)Math.Floor(dirty.Left * _zoom) - 2, (int)Math.Floor(dirty.Top * _zoom) - 2,
            (int)Math.Ceiling(dirty.Right * _zoom) + 2, (int)Math.Ceiling(dirty.Bottom * _zoom) + 2));
    }

    void CanvasUp(object? sender, MouseEventArgs e)
    {
        if (!_down || e.Button != MouseButtons.Left) return;
        var cur = Current();
        _down = false;
        switch (_tool)
        {
            case Tool.Pen:
            case Tool.Highlighter:
                Commit(cur!);
                break;
            case Tool.Arrow:
                if (Dist(_p0, _p1) >= 3) Commit(cur!);
                break;
            case Tool.Rect:
                if (Math.Abs(_p1.X - _p0.X) >= 3 && Math.Abs(_p1.Y - _p0.Y) >= 3) Commit(cur!);
                break;
            case Tool.Crop:
                DoCrop();
                break;
        }
        _pts.Clear();
        _canvas.Invalidate();
    }

    static float Dist(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    void Commit(Stroke s)
    {
        PushUndo();
        _strokes.Add(s);
        _dirty = true;
        UpdateUndoRedo();
    }

    // MS: 2026-12-18: el TextBox es solo el motor de entrada (foco, teclas muertas, atajos); va fuera del area visible y el texto
    // se pinta en el canvas con DrawStroke, asi el fondo es transparente y la vista previa es identica al resultado.
    void BeginText(PointF at)
    {
        _tbAt = at;
        _tbSize = _textSize;
        _tbCol = _penColor;
        _tb = new TextBox { Multiline = true, AcceptsReturn = true, AcceptsTab = true, WordWrap = false, BorderStyle = BorderStyle.None, Location = new Point(-20000, -20000) };
        _tb.TextChanged += (_, _) => InvalidateText();
        _tb.KeyDown += (_, _) => InvalidateText();   // el cursor se mueve con flechas/Inicio/Fin sin cambiar el texto
        _tb.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; EndText(true); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; EndText(false); }
        };
        _canvas.Controls.Add(_tb);
        _tb.Focus();
        _tbLast = RectangleF.Empty;
        InvalidateText();
    }

    // Marco del texto en edicion (coords de imagen); con un minimo para que el cuadro vacio se vea.
    RectangleF TextFrame()
    {
        string t = _tb!.Text.Replace("\r\n", "\n");
        var m = MeasureText(t, _tbSize);
        float lh = MeasureText("A", _tbSize).Height;
        int lines = t.Count(c => c == '\n') + 1;
        float w = t.Split('\n').Max(l => CaretPos(l, _tbSize).X);   // MS: 2026-12-18: ancho con espacios finales, asi el cursor queda dentro del marco y de la zona invalidada
        return new RectangleF(_tbAt.X, _tbAt.Y, Math.Max(Math.Max(m.Width, w), _tbSize * 2), Math.Max(m.Height, lines * lh));
    }

    // Posicion del cursor: x = ancho de la linea previa al cursor (con espacios finales), y = linea * alto de linea.
    internal static PointF CaretPos(string prefix, float size)
    {
        prefix = prefix.Replace("\r\n", "\n");
        int line = prefix.Count(c => c == '\n');
        string last = prefix[(prefix.LastIndexOf('\n') + 1)..];
        float x = 0;
        if (last.Length > 0)
        {
            using var bm = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bm);
            using var font = TextFont(size);
            using var fmt = TextFmt();
            fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            x = g.MeasureString(last, font, PointF.Empty, fmt).Width;
        }
        return new PointF(x, line * MeasureText("A", size).Height);
    }

    // MS: 2026-12-18: indice de la letra mas cercana a un punto (relativo al ancla del texto), para ubicar el cursor con un clic.
    int CaretIndexAt(PointF p)
    {
        string t = _tb!.Text;
        int line = Math.Max(0, (int)(p.Y / MeasureText("A", _tbSize).Height)), start = 0;
        for (int i = 0; i < line; i++) { int nl = t.IndexOf("\r\n", start); if (nl < 0) break; start = nl + 2; }
        int end = t.IndexOf("\r\n", start); if (end < 0) end = t.Length;
        int best = start; float bestD = float.MaxValue;
        for (int i = start; i <= end; i++)
        {
            float d = Math.Abs(CaretPos(t[..i], _tbSize).X - p.X);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    void PaintText(Graphics g, float z)
    {
        var f = TextFrame();
        DrawStroke(g, new Stroke(Kind.Text, _tbCol, _tbSize, new[] { _tbAt, new PointF(f.Right, f.Bottom) }, _tb!.Text.Replace("\r\n", "\n")));
        float lw = 1f / z;
        using var white = new Pen(Color.White, lw);
        using var dash = new Pen(Color.Black, lw) { DashStyle = DashStyle.Dash };
        g.DrawRectangle(white, f.X, f.Y, f.Width, f.Height);
        g.DrawRectangle(dash, f.X, f.Y, f.Width, f.Height);
        var c = CaretPos(_tb.Text[..Math.Min(_tb.SelectionStart, _tb.Text.Length)], _tbSize);
        float lh = MeasureText("A", _tbSize).Height;
        // MS: 2026-12-18: la seleccion se pinta translucida, linea por linea
        string all = _tb.Text; int s0 = Math.Min(_tb.SelectionStart, all.Length), s1 = Math.Min(s0 + _tb.SelectionLength, all.Length);
        using (var hi = new SolidBrush(Color.FromArgb(100, SystemColors.Highlight)))
            for (int i = s0; i < s1;)
            {
                int eol = all.IndexOf("\r\n", i); if (eol < 0 || eol > s1) eol = s1;
                PointF a = CaretPos(all[..i], _tbSize), b = CaretPos(all[..eol], _tbSize);
                g.FillRectangle(hi, _tbAt.X + a.X, _tbAt.Y + a.Y, Math.Max(b.X - a.X, 4 / z), lh);
                i = eol + 2;
            }
        g.DrawLine(white, _tbAt.X + c.X, _tbAt.Y + c.Y, _tbAt.X + c.X, _tbAt.Y + c.Y + lh);
        g.DrawLine(dash, _tbAt.X + c.X, _tbAt.Y + c.Y, _tbAt.X + c.X, _tbAt.Y + c.Y + lh);
    }

    // Invalida solo la union de la region vieja y la nueva (marco + contorno + cursor), sin dejar fantasmas.
    void InvalidateText()
    {
        var r = RectangleF.Inflate(TextFrame(), _tbSize / 6 + 4, _tbSize / 6 + 4);
        var u = _tbLast.IsEmpty ? r : RectangleF.Union(_tbLast, r);
        _tbLast = r;
        float z = (float)_zoom;
        _canvas.Invalidate(Rectangle.Inflate(Rectangle.Ceiling(new RectangleF(u.X * z, u.Y * z, u.Width * z, u.Height * z)), 2, 2));
    }

    // MS: 2026-12-18: cierra el cuadro de texto; con commit agrega el trazo (medido una sola vez aca, con la misma fuente que DrawStroke).
    void EndText(bool commit)
    {
        if (_tb is not { } tb) return;
        _tb = null;
        string text = tb.Text.Replace("\r\n", "\n").TrimEnd();
        _canvas.Controls.Remove(tb);
        tb.Dispose();
        _canvas.Focus();
        _canvas.Invalidate();   // borra marco y cursor
        if (!commit || string.IsNullOrWhiteSpace(text)) return;
        var m = MeasureText(text, _tbSize);
        Commit(new Stroke(Kind.Text, _tbCol, _tbSize, new[] { _tbAt, new PointF(_tbAt.X + m.Width, _tbAt.Y + m.Height) }, text));
    }

    void NewSnip()
    {
        EndText(true);
        HideToast();
        _newSnip(this);
    }

    void Erase(PointF p)
    {
        float radius = (float)(8 / _zoom);
        if (!_strokes.Any(s => HitStroke(s, p, radius))) return;
        if (!_eraseSnap) { PushUndo(); _eraseSnap = true; }   // one snapshot per gesture
        _strokes.RemoveAll(s => HitStroke(s, p, radius));
        _canvas.Invalidate();   // MS: 2026-12-18: CanvasMove ya no invalida todo; Erase invalida solo si borro algo.
        _dirty = true;
        UpdateUndoRedo();
    }

    void DoCrop()
    {
        var f = RectF(_p0, _p1);
        int x0 = (int)Math.Floor(f.Left), y0 = (int)Math.Floor(f.Top);
        int x1 = Math.Min(_image.Width, (int)Math.Ceiling(f.Right)), y1 = Math.Min(_image.Height, (int)Math.Ceiling(f.Bottom));
        var r = Rectangle.FromLTRB(Math.Max(0, x0), Math.Max(0, y0), x1, y1);
        if (r.Width < 2 || r.Height < 2) return;
        Bitmap cropped;
        using (var flat = Flatten(_image, _strokes)) cropped = CropBitmap(flat, r);
        PushUndo();
        _owned.Add(cropped);
        _image = cropped;
        _strokes = new List<Stroke>();
        _dirty = true;
        UpdateUndoRedo();
        ResizeCanvas();
    }

    // ------------------------------------------------------------------ undo / redo

    void PushUndo()
    {
        _undo.Push(new Snapshot(_image, _strokes.ToArray()));
        _redo.Clear();
        // MS: 2026-12-18: los bitmaps que solo estaban en _redo quedan inalcanzables: se liberan ahora y no al cerrar.
        foreach (var b in _owned.Where(b => _undo.All(s => s.Image != b)).ToList()) { _owned.Remove(b); b.Dispose(); }
    }

    void Undo()
    {
        EndText(true);
        if (_down || _undo.Count == 0) return;
        _redo.Push(new Snapshot(_image, _strokes.ToArray()));
        Apply(_undo.Pop());
    }

    void Redo()
    {
        EndText(true);
        if (_down || _redo.Count == 0) return;
        _undo.Push(new Snapshot(_image, _strokes.ToArray()));
        Apply(_redo.Pop());
    }

    void Apply(Snapshot s)
    {
        _image = s.Image;
        _strokes = new List<Stroke>(s.Strokes);
        _dirty = true;
        UpdateUndoRedo();
        ResizeCanvas();
    }

    void UpdateUndoRedo()
    {
        _btnUndo.Enabled = _undo.Count > 0;
        _btnRedo.Enabled = _redo.Count > 0;
    }

    // ------------------------------------------------------------------ copy / save

    void CopyToClipboard()
    {
        EndText(true);
        try
        {
            using var flat = Flatten(_image, _strokes);
            using var png = new MemoryStream();
            flat.Save(png, ImageFormat.Png);
            png.Position = 0;
            // MS: 2026-12-18: CF_DIB como stream en vez de SetImage: en .NET 11 SetImage pierde un HBITMAP (un bitmap entero de memoria) por copia.
            byte[] bmpFile;
            using (var bmp24 = flat.Clone(new Rectangle(0, 0, flat.Width, flat.Height), PixelFormat.Format24bppRgb))
            using (var ms = new MemoryStream())
            {
                bmp24.Save(ms, ImageFormat.Bmp);
                bmpFile = ms.ToArray();
            }
            using var dib = new MemoryStream(bmpFile[14..]); // sin los 14 bytes de BITMAPFILEHEADER
            var data = new DataObject();
            data.SetData(DataFormats.Dib, false, dib);
            data.SetData("PNG", false, png);
            Clipboard.SetDataObject(data, true, 10, 100);
            _dirty = false;
            ShowToast(CopiedText);
        }
        catch (ExternalException)
        {
            MessageBox.Show(this, "No se pudo copiar al portapapeles.", "Recortador", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // MS: 2026-12-22: PNG y BMP no pierden nada. El JPEG de GDI+ sale por defecto en calidad media y ensucia las letras al ampliar: va al maximo.
    internal static void SaveImage(Bitmap bmp, string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".jpg" or ".jpeg":
                using (var q = new EncoderParameters(1))
                {
                    q.Param[0] = new EncoderParameter(Encoder.Quality, 100L);
                    bmp.Save(path, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), q);
                }
                break;
            case ".gif": bmp.Save(path, ImageFormat.Gif); break;
            case ".bmp": bmp.Save(path, ImageFormat.Bmp); break;
            default: bmp.Save(path, ImageFormat.Png); break;
        }
    }

    bool Save()
    {
        EndText(true);
        using var dlg = new SaveFileDialog
        {
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            FileName = $"Recorte {DateTime.Now:yyyy-MM-dd HHmmss}",
            Filter = "PNG sin pérdida (*.png)|*.png|JPEG (*.jpg)|*.jpg;*.jpeg|GIF (*.gif)|*.gif|BMP (*.bmp)|*.bmp",
            FilterIndex = 1,
            DefaultExt = "png",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return false;
        try
        {
            using var flat = Flatten(_image, _strokes);
            SaveImage(flat, dlg.FileName);
            _dirty = false;
            ShowToast("Guardado");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or ArgumentException)
        {
            MessageBox.Show(this, "No se pudo guardar el recorte: " + ex.Message, "Recortador", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    // ------------------------------------------------------------------ copy / save confirmation

    // MS: 2026-12-22: cuadro de la animacion a los ms: opacidad, cuanto le falta subir (px de diseño) y parte ya dibujada de la tilde.
    internal static (float Alpha, float Rise, float Check) ToastAt(int ms)
    {
        static float Part(int t, float length) => Math.Clamp(t / length, 0, 1);
        float up = 1 - MathF.Pow(1 - Part(ms, 180), 3);
        return (Math.Min(up, Part(ToastEnd - ms, 250)), 10 * (1 - up), Part(ms - 120, 200));
    }

    void ShowToast(string text)
    {
        InvalidateToast();   // MS: 2026-12-22: borra el anterior, que puede tener otro ancho
        _toast = text;
        _toastAt = default;
        _btnCopy.Image = text == CopiedText ? _imgDone : _imgCopy;
        _toastClock.Reset();
        _toastTimer.Start();
    }

    void HideToast()
    {
        _toastTimer.Stop();
        if (_toast == null) return;
        _toast = null;
        _btnCopy.Image = _imgCopy;
        _panel.Invalidate(true);   // MS: 2026-12-22: entero y no solo la pildora: con zoom, el bicubico por partes da hasta 2/255 de diferencia
    }

    void ToastTick(object? sender, EventArgs e)
    {
        _toastClock.Start();   // MS: 2026-12-22: el tiempo corre desde el primer tick: si la primera pintada de una captura grande tarda, no se come la entrada
        int ms = (int)_toastClock.ElapsedMilliseconds;
        var now = ToastAt(ms);
        if (ms >= ToastEnd) HideToast();
        else if (now != _toastAt) { _toastAt = now; InvalidateToast(); }
    }

    // MS: 2026-12-22: lugar final de la pildora, en coordenadas del panel.
    Rectangle ToastRect()
    {
        int w = S(10 + 20 + 10 + 18) + TextRenderer.MeasureText(_toast, Theme.Strong, Size.Empty, TextFormatFlags.NoPadding).Width, h = S(40);
        return new Rectangle((_panel.ClientSize.Width - w) / 2, _panel.ClientSize.Height - h - S(20), w, h);
    }

    void InvalidateToast() => _panel.Invalidate(Rectangle.Inflate(ToastRect(), S(20), S(20)), true);

    // MS: 2026-12-22: at = posicion, dentro del panel, del control que se esta pintando: cada uno dibuja su parte de la misma pildora.
    void PaintToast(Graphics g, Point at)
    {
        var (alpha, rise, check) = _toastAt;
        if (_toast == null || alpha <= 0) return;
        Color C(double a, Color c) => Color.FromArgb((int)Math.Round(255 * a * alpha), c);
        g.ResetTransform();
        g.TranslateTransform(-at.X, -at.Y + rise * _s);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        RectangleF r = ToastRect();
        for (int i = 8; i > 0; i--)   // MS: 2026-12-22: sombra suave: capas que se suman hacia el centro
        {
            var sh = RectangleF.Inflate(r, i * _s, i * _s);
            sh.Offset(0, 3 * _s);
            Theme.Fill(g, sh, sh.Height, C(0.035, Color.Black));
        }
        Theme.Fill(g, r, r.Height, C(0.95, Color.FromArgb(0x20, 0x20, 0x20)));
        using (var edge = Theme.Round(RectangleF.Inflate(r, -_s / 2, -_s / 2), r.Height))
        using (var pen = new Pen(C(0.14, Color.White), _s)) g.DrawPath(pen, edge);

        var dot = new RectangleF(r.X + 10 * _s, r.Y + 10 * _s, 20 * _s, 20 * _s);
        Theme.Fill(g, dot, dot.Height, C(1, Theme.Ok));
        if (check > 0)
        {
            using var pen = new Pen(C(1, Theme.Dark ? Color.FromArgb(0x20, 0x20, 0x20) : Color.White), 1.8f * _s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round, DashCap = DashCap.Round };
            pen.DashPattern = new[] { 1 + 7 * check, 100 };   // MS: 2026-12-22: un solo guion que crece: el trazo entero mide 7 grosores y las puntas redondas restan 1
            g.DrawLines(pen, new PointF[] { new(dot.X + 5.8f * _s, dot.Y + 10.4f * _s), new(dot.X + 8.8f * _s, dot.Y + 13.4f * _s), new(dot.X + 14.4f * _s, dot.Y + 7.2f * _s) });
        }
        using var white = new SolidBrush(C(1, Color.White));
        using var fmt = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
        g.DrawString(_toast, Theme.Strong, white, new RectangleF(dot.Right + 10 * _s, r.Y, r.Width, r.Height), fmt);
    }

    // ------------------------------------------------------------------ form events

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Reposition();
        if (!_copied) { _copied = true; CopyToClipboard(); }
    }

    void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        EndText(true);
        HideToast();
        if (!_dirty || e.CloseReason is not (CloseReason.UserClosing or CloseReason.ApplicationExitCall)) return;
        var r = MessageBox.Show(this, "¿Querés guardar los cambios de este recorte?", "Recortador",
            MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (r == DialogResult.Cancel || (r == DialogResult.Yes && !Save())) e.Cancel = true;
    }

    void OnFormClosed(object? sender, FormClosedEventArgs e)
    {
        _canvas.Paint -= PaintCanvas;
        _toastTimer.Dispose();
        foreach (var b in _owned) b.Dispose();
        _owned.Clear();
        _undo.Clear();
        _redo.Clear();
        foreach (var b in _imgs) b.Dispose();
        _imgs.Clear();
        // MS: 2026-12-18: la app queda inactiva en la bandeja y sin un GC retiene cientos de MB de buffers del portapapeles (LOH).
        GC.Collect();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // MS: 2026-12-18: con el cuadro de texto enfocado, Ctrl+C/V/Z/A etc. son del cuadro.
        // MS: 2026-12-22: salvo Ctrl+S, Ctrl+N y Ctrl+C sin nada seleccionado: en el cuadro no hacen nada, y sin esto copiar o guardar
        // con la nota todavia abierta no hacia nada ni avisaba. Los tres confirman la nota antes de actuar.
        if (_tb is { Focused: true } && keyData is not (Keys.Control | Keys.S) and not (Keys.Control | Keys.N)
            && !(keyData == (Keys.Control | Keys.C) && _tb.SelectionLength == 0)) return base.ProcessCmdKey(ref msg, keyData);
        switch (keyData)
        {
            case Keys.Control | Keys.N: NewSnip(); return true;
            case Keys.Control | Keys.Z: Undo(); return true;
            case Keys.Control | Keys.Y:
            case Keys.Control | Keys.Shift | Keys.Z: Redo(); return true;
            case Keys.Control | Keys.C: CopyToClipboard(); return true;
            case Keys.Control | Keys.S: Save(); return true;
            case Keys.Control | Keys.Oemplus:
            case Keys.Control | Keys.Shift | Keys.Oemplus:
            case Keys.Control | Keys.Add: ZoomBy(ZoomStep); return true;
            case Keys.Control | Keys.OemMinus:
            case Keys.Control | Keys.Subtract: ZoomBy(1 / ZoomStep); return true;
            case Keys.Control | Keys.D0:
            case Keys.Control | Keys.NumPad0: SetZoom(1); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
