using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Recortador;

// MS: 2026-12-22: colores, iconos y dibujo de barras y menus en un solo lugar, asi todas las ventanas se ven iguales.
static class Theme
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

    // Se lee una vez: Program.Main ya fijo el modo de color antes de crear la primera ventana.
    internal static readonly bool Dark = Application.IsDarkModeEnabled;
    static Color C(int dark, int light) => Color.FromArgb(unchecked((int)0xFF000000) | (Dark ? dark : light));

    internal static readonly Color
        Bar = C(0x202020, 0xF7F7F7), Work = C(0x131313, 0xE6E6E6), Menu = C(0x2B2B2B, 0xFCFCFC), Line = C(0x393939, 0xD8D8D8),
        Text = C(0xF2F2F2, 0x1B1B1B), Muted = C(0xA6A6A6, 0x5C5C5C),
        Accent = Color.FromArgb(0, 0x78, 0xD4),          // relleno; siempre con texto blanco
        AccentInk = C(0x60CDFF, 0x005FB8),               // iconos y tildes sobre el fondo
        Ok = C(0x6CCB5F, 0x0F7B0F),
        Hover = Dark ? Color.FromArgb(24, Color.White) : Color.FromArgb(15, Color.Black),
        Press = Dark ? Color.FromArgb(14, Color.White) : Color.FromArgb(26, Color.Black);

    static string Family(string wanted, string fallback) { using var f = new Font(wanted, 10f); return f.Name == wanted ? wanted : fallback; }
    internal static readonly string IconFont = Family("Segoe Fluent Icons", "Segoe MDL2 Assets");
    internal static readonly Font Body = new(Family("Segoe UI Variable Text", "Segoe UI"), 9.75f);
    internal static readonly Font Strong = new(Family("Segoe UI Variable Text Semibold", "Segoe UI Semibold"), 9.75f);

    // Trae todos los tamaños: la barra de titulo y la bandeja usan el dibujo hecho para 16 px, no uno achicado.
    internal static readonly Icon App = new(typeof(Theme).Assembly.GetManifestResourceStream("Recortador.app.ico")!);

    // El glifo se dibuja a su tamaño de diseño (em = px): achicarlo dentro del cuadro le desenfoca los trazos.
    internal static Bitmap Icon(int code, int px, Color color, float angle = 0)
    {
        if (!Nudge.TryGetValue((code, px, angle), out var at)) Nudge[(code, px, angle)] = at = Sharpest(code, px, angle);
        return Glyph(code, px, color, angle, at);
    }

    // Un trazo que cae entre dos pixeles sale en dos columnas grises: se prueba correr el glifo medio pixel y queda la posicion con mas pixeles plenos.
    static readonly Dictionary<(int, int, float), PointF> Nudge = new();
    static PointF Sharpest(int code, int px, float angle)
    {
        PointF best = default;
        float top = 0, ink = 0;
        foreach (var o in new PointF[] { new(0, 0), new(0.5f, 0.5f), new(0.5f, 0), new(0, 0.5f) })
        {
            using var b = Glyph(code, px, Color.Black, angle, o);
            float all = 0, solid = 0;
            for (int y = 0; y < px; y++) for (int x = 0; x < px; x++) { int a = b.GetPixel(x, y).A; all += a; if (a > 200) solid += a; }
            if (ink == 0) ink = all;
            if (all >= ink * 0.99f && all > 0 && solid / all > top + 0.15f) { top = solid / all; best = o; }   // solo si gana claramente, y sin recortarlo contra el borde
        }
        return best;
    }

    static Bitmap Glyph(int code, int px, Color color, float angle, PointF at)
    {
        var bmp = new Bitmap(px, px, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(at.X, at.Y);
        if (angle != 0) { g.TranslateTransform(px / 2f, px / 2f); g.RotateTransform(angle); g.TranslateTransform(-px / 2f, -px / 2f); }
        using var font = new Font(IconFont, px, GraphicsUnit.Pixel);
        using var br = new SolidBrush(color);
        g.DrawString(char.ConvertFromUtf32(code), font, br, 0, 0, StringFormat.GenericTypographic);
        return bmp;
    }

    internal static GraphicsPath Round(RectangleF r, float rad)
    {
        float d = Math.Max(0.1f, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    internal static void Fill(Graphics g, RectangleF r, float rad, Color c)
    {
        var (sm, po) = (g.SmoothingMode, g.PixelOffsetMode);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;        // si no, los bordes de arriba y de la izquierda caen a medio pixel y salen borrosos
        using (var br = new SolidBrush(c)) using (var p = Round(r, rad)) g.FillPath(br, p);
        (g.SmoothingMode, g.PixelOffsetMode) = (sm, po);
    }

    // Icono de la app y barra de titulo del color de la barra de herramientas (Windows 11; versiones anteriores lo ignoran).
    internal static void Chrome(Form f)
    {
        f.Icon = App;
        f.BackColor = Bar;
        f.ForeColor = Text;
        f.Font = Body;
        f.HandleCreated += (_, _) => { int c = ColorTranslator.ToWin32(Bar); DwmSetWindowAttribute(f.Handle, 35, ref c, 4); };
    }

    // ---- barras y menus ----

    internal const string Primary = "primary";           // Tag de un boton relleno con el acento
    // Boton con flecha que se puede marcar como activo. Tag = Func<Color>: el dibujo pone debajo del icono una linea de ese color.
    internal sealed class Split : ToolStripSplitButton { internal bool Active; }

    static int S(double v, float s) => (int)Math.Round(v * s);

    internal static ToolStripButton Button(float s, Image? icon, string tip, EventHandler click, string? text = null) =>
        Fit(new ToolStripButton(text, icon, click) { ToolTipText = tip }, s, 36);

    internal static Split SplitButton(float s, Image icon, string tip, Func<Color> ink, EventHandler click)
    {
        var b = Fit(new Split { Image = icon, ToolTipText = tip, DropDownButtonWidth = S(16, s), Tag = ink }, s, 52);
        b.ButtonClick += click;
        return b;
    }

    // Solo icono: ancho fijo. Con texto: ancho segun el texto. Alto parejo de 36 px en toda la barra.
    static T Fit<T>(T it, float s, int w) where T : ToolStripItem
    {
        bool text = !string.IsNullOrEmpty(it.Text);
        it.DisplayStyle = !text ? ToolStripItemDisplayStyle.Image : it.Image == null ? ToolStripItemDisplayStyle.Text : ToolStripItemDisplayStyle.ImageAndText;
        it.ImageScaling = ToolStripItemImageScaling.None;
        it.Margin = new Padding(S(1, s), 0, S(1, s), 0);
        it.AutoSize = false;
        it.Size = new Size(S(w, s), S(36, s));
        if (text) FitText(it, s);
        return it;
    }

    // Ancho para icono, 8 px y texto con 12 px de aire a cada lado (mas la flecha si es desplegable). Volver a llamarlo si cambia el texto.
    internal static void FitText(ToolStripItem it, float s) =>
        it.Width = TextWidth(it) + (it.Image == null ? 0 : it.Image.Width + S(8, s)) + S(it is ToolStripDropDownButton ? 40 : 24, s);

    static int TextWidth(ToolStripItem it) => TextRenderer.MeasureText((it.Text ?? "").Replace("&", ""), Body, Size.Empty, TextFormatFlags.NoPadding).Width;

    internal static ToolStripSeparator Separator(float s) => new() { AutoSize = false, Size = new Size(S(17, s), S(36, s)) };

    // Se llama al final del constructor, con todos los items ya agregados; alcanza tambien a los menus desplegables.
    internal static void Style(ToolStrip strip, float s)
    {
        strip.Renderer = Look;
        strip.Font = Body;
        strip.ForeColor = Text;
        strip.BackColor = strip is ToolStripDropDown ? Menu : Bar;
        if (strip is ToolStripDropDownMenu m)
        {
            m.ShowCheckMargin = m.Items.OfType<ToolStripMenuItem>().Any(i => i.Checked || i.CheckOnClick);
            m.ShowImageMargin = m.Items.OfType<ToolStripMenuItem>().Any(i => i.Image != null);
            m.Padding = new Padding(S(4, s));
            foreach (ToolStripItem i in m.Items) if (i is ToolStripMenuItem) i.Padding = new Padding(S(4, s), S(6, s), S(4, s), S(6, s));
            m.HandleCreated += (_, _) =>
            {
                int round = 2, border = ColorTranslator.ToWin32(Line);
                DwmSetWindowAttribute(m.Handle, 33, ref round, 4);
                DwmSetWindowAttribute(m.Handle, 34, ref border, 4);
            };
        }
        else strip.GripStyle = ToolStripGripStyle.Hidden;
        foreach (ToolStripItem i in strip.Items) if (i is ToolStripDropDownItem { HasDropDownItems: true } d) Style(d.DropDown, s);
    }

    static readonly ToolStripRenderer Look = new Renderer();

    sealed class Renderer : ToolStripProfessionalRenderer
    {
        internal Renderer() => RoundedEdges = false;     // si no, la linea divisoria se corta antes del borde derecho

        static float Sc(ToolStripItem i) => (i.Owner?.DeviceDpi ?? 96) / 96f;
        static bool IsPrimary(ToolStripItem i) => i.Tag as string == Primary;
        static bool IsOn(ToolStripItem i) => i is ToolStripButton { Checked: true } or Split { Active: true };

        static bool IsTool(ToolStripItem i) => i is ToolStripButton or ToolStripDropDownItem and not ToolStripMenuItem;

        // WinForms ignora el Padding y pega el contenido a un borde: aca se centra el conjunto, con el icono al lado o encima del texto.
        static (Rectangle Image, Rectangle Text) Place(ToolStripItem it)
        {
            float s = Sc(it);
            int w = it is ToolStripSplitButton b ? b.ButtonBounds.Width : it is ToolStripDropDownButton ? it.Width - S(16, s) : it.Width;
            var img = it.Image?.Size ?? Size.Empty;
            bool text = (it.DisplayStyle & ToolStripItemDisplayStyle.Text) != 0, both = text && it.Image != null;
            int tw = text ? TextWidth(it) : 0;
            if (it.TextImageRelation == TextImageRelation.ImageAboveText)
            {
                int gap = both ? S(4, s) : 0, y = (it.Height - img.Height - gap - Body.Height) / 2;
                return (new Rectangle(new Point((w - img.Width) / 2, y), img), new Rectangle((w - tw) / 2, y + img.Height + gap, tw, Body.Height));
            }
            int x = (w - img.Width - (both ? S(8, s) : 0) - tw) / 2;
            int up = it.Tag is Func<Color> ? S(2, s) : 0;    // deja lugar a la linea de color
            return (new Rectangle(new Point(x, (it.Height - img.Height) / 2 - up), img), new Rectangle(x + img.Width + (both ? S(8, s) : 0), 0, tw, it.Height));
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) => e.Graphics.Clear(e.ToolStrip.BackColor);

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is ToolStripDropDown || e.ToolStrip.Dock is not (DockStyle.Top or DockStyle.Bottom)) return;
            using var p = new Pen(Line);
            int y = e.ToolStrip.Dock == DockStyle.Top ? e.ToolStrip.Height - 1 : 0;
            e.Graphics.DrawLine(p, 0, y, e.ToolStrip.Width, y);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e) => Face(e.Graphics, e.Item);
        protected override void OnRenderDropDownButtonBackground(ToolStripItemRenderEventArgs e) => Face(e.Graphics, e.Item);

        protected override void OnRenderSplitButtonBackground(ToolStripItemRenderEventArgs e)
        {
            Face(e.Graphics, e.Item);
            Chevron(e.Graphics, ((ToolStripSplitButton)e.Item).DropDownButtonBounds, Sc(e.Item), Muted);
        }

        static void Face(Graphics g, ToolStripItem it)
        {
            float s = Sc(it);
            bool hot = it.Enabled && it.Selected, down = it.Enabled && it.Pressed;
            var r = new RectangleF(0, 0, it.Width, it.Height);
            if (IsPrimary(it)) Fill(g, r, 5 * s, down ? ControlPaint.Dark(Accent, 0.02f) : hot ? Color.FromArgb(0x10, 0x6E, 0xBE) : Accent);   // mas oscuro al pasar: aclararlo deja el texto blanco en 3,3:1
            else if (IsOn(it)) Fill(g, r, 5 * s, Color.FromArgb(hot ? 62 : 44, AccentInk));
            else if (down || hot) Fill(g, r, 5 * s, down ? Press : Hover);
            if (it.Tag is not Func<Color> ink) return;
            float w = it is ToolStripSplitButton b ? b.ButtonBounds.Width : it.Width;
            var bar = new RectangleF((w - 16 * s) / 2, it.Height - 7 * s, 16 * s, 3 * s);
            Fill(g, RectangleF.Inflate(bar, 0.8f * s, 0.8f * s), 2.3f * s, Color.FromArgb(90, Text));   // borde: el negro se perderia sobre la barra oscura
            Fill(g, bar, 1.5f * s, ink());
        }

        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Image == null) return;
            var r = IsTool(e.Item) ? Place(e.Item).Image : e.ImageRectangle;
            if (e.Item is ToolStripMenuItem) r.Y = (e.Item.Height - r.Height) / 2;
            Color? tint = e.Item is ToolStripMenuItem ? null : IsPrimary(e.Item) ? Color.White : IsOn(e.Item) ? AccentInk : null;
            if (tint == null && e.Item.Enabled) { e.Graphics.DrawImage(e.Image, r); return; }
            var c = tint ?? Text;
            using var ia = new ImageAttributes();
            ia.SetColorMatrix(new ColorMatrix(new[]
            {
                new float[5], new float[5], new float[5], new[] { 0, 0, 0, e.Item.Enabled ? 1f : 0.32f, 0 },
                new[] { c.R / 255f, c.G / 255f, c.B / 255f, 0, 1f },
            }));
            e.Graphics.DrawImage(e.Image, r, 0, 0, e.Image.Width, e.Image.Height, GraphicsUnit.Pixel, ia);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Muted : IsPrimary(e.Item) ? Color.White : IsOn(e.Item) ? AccentInk : e.Item.ForeColor;
            // WinForms no centra el texto de un menu con filas mas altas que la letra; el -1 lo alinea a la vista con los iconos
            if (e.Item is ToolStripMenuItem) { e.TextRectangle = new Rectangle(e.TextRectangle.X, -1, e.TextRectangle.Width, e.Item.Height); e.TextFormat |= TextFormatFlags.VerticalCenter; }
            else if (IsTool(e.Item)) { e.TextRectangle = Place(e.Item).Text; e.TextFormat = (e.TextFormat & TextFormatFlags.HidePrefix) | TextFormatFlags.NoPadding | TextFormatFlags.NoClipping | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter; }
            base.OnRenderItemText(e);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled || e.ToolStrip == null) return;
            float s = Sc(e.Item), x = 4 * s - e.Item.Bounds.X;
            Fill(e.Graphics, new RectangleF(x, 1, e.ToolStrip.Width - 8 * s, e.Item.Height - 2), 4 * s, Hover);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            // Tilde sola, sin recuadro; en los menus con muestra de color va en su propia columna.
            int px = S(14, Sc(e.Item));
            var r = e.ImageRectangle;
            using var tick = Icon(0xE73E, px, AccentInk);
            e.Graphics.DrawImage(tick, r.X + (r.Width - px) / 2, (e.Item.Height - px) / 2, px, px);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            if (e.Item == null) return;
            var r = e.ArrowRectangle;
            if (e.Item is ToolStripDropDownButton) r.X -= S(8, Sc(e.Item));      // mismo aire a los dos lados del boton
            Chevron(e.Graphics, r, Sc(e.Item), Muted);
        }

        static void Chevron(Graphics g, Rectangle r, float s, Color c)
        {
            float x = r.X + r.Width / 2f - 1.5f * s, y = r.Y + r.Height / 2f, w = 3.5f * s, h = 1.8f * s;
            var sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(c, 1.3f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(p, new PointF[] { new(x - w, y - h), new(x, y + h), new(x + w, y - h) });
            g.SmoothingMode = sm;
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            float s = Sc(e.Item);
            using var p = new Pen(Line);
            if (e.Vertical) e.Graphics.DrawLine(p, e.Item.Width / 2, S(8, s), e.Item.Width / 2, e.Item.Height - S(8, s));
            else e.Graphics.DrawLine(p, S(8, s), e.Item.Height / 2, e.Item.Width - S(8, s), e.Item.Height / 2);
        }
    }
}
