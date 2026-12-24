using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Recortador;

static class Program
{
    // MS: 2026-12-18: referencias estáticas para que el mutex y el evento vivan todo el proceso.
    static Mutex? _mutex;

    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);
        // MS: 2026-12-22: queda fijo el tema del arranque: si Windows cambia con la app en la bandeja, las ventanas nuevas mezclarian los dos.
        Application.SetColorMode(Application.IsDarkModeEnabled ? SystemColorMode.Dark : SystemColorMode.Classic);
        if (args.Contains("--selftest")) { Environment.Exit(SelfTest.Run()); }

        _mutex = new Mutex(true, @"Local\Recortador-7d3f2a", out bool first);
        using var evt = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Recortador-7d3f2a-show");
        bool tray = args.Contains("--tray");
        if (!first)
        {
            if (!tray) evt.Set();
            _mutex.Dispose();
            return;
        }

        MainForm? form = null;
        RegisteredWaitHandle? wait = null, exitWait = null;
        // MS: 2026-12-18: install.ps1 señala este evento para cerrar la app limpio (sin icono fantasma en la bandeja).
        using var exitEvt = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Recortador-7d3f2a-exit");
        try
        {
            form = new MainForm();
            _ = form.Handle; // fuerza el handle para que se registre el atajo
            var f = form;
            wait = ThreadPool.RegisterWaitForSingleObject(evt, (_, _) =>
            {
                try { if (!f.IsDisposed) f.BeginInvoke(f.ShowMain); } catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, false);
            exitWait = ThreadPool.RegisterWaitForSingleObject(exitEvt, (_, _) =>
            {
                try { if (!f.IsDisposed) f.BeginInvoke(() => Application.Exit()); } catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, false);
            if (!tray) form.ShowMain();
            Application.Run(new ApplicationContext());
        }
        finally
        {
            wait?.Unregister(null);
            exitWait?.Unregister(null);
            form?.Dispose(); // oculta y libera el icono de la bandeja
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
            _mutex.Dispose();
        }
    }
}

sealed class MainForm : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "Recortador";
    const string HotkeyText = "Win+Shift+X";

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    const int WM_HOTKEY = 0x0312;

    // --- helpers puros (los usa SelfTest) ---
    internal static string ModeText(SnipMode m) => m switch
    {
        SnipMode.Rectangle => "Rectángulo",
        SnipMode.Window => "Ventana",
        SnipMode.FullScreen => "Pantalla completa",
        _ => "Forma libre",
    };

    internal static int ModeGlyph(SnipMode m) => m switch
    {
        SnipMode.Rectangle => 0xF407,
        SnipMode.Window => 0xF7ED,
        SnipMode.FullScreen => 0xE740,
        _ => 0xF408,
    };

    internal static string DelayText(int seconds) => seconds <= 0 ? "Sin retraso" : seconds + " segundos";

    internal static bool AutostartEnabled()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) != null;
    }

    internal static void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --tray");
        else k.DeleteValue(RunValue, false);
    }

    // --- estado ---
    SnipMode _mode = SnipMode.Rectangle;
    int _delay;
    bool _busy, _balloonShown, _hotkeyOk, _hintOk = true;
    readonly float _s;
    readonly List<Image> _images = new();
    readonly Icon _trayIcon;
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _menu;
    readonly ToolStripButton[] _modeBtns;
    readonly ToolStripDropDownButton _delayBtn;
    readonly ToolStripMenuItem[] _delayItems;
    readonly ToolStripMenuItem _autostartItem;
    readonly Panel _hint;
    static readonly int[] Delays = { 0, 3, 5, 10 };
    static readonly SnipMode[] Modes = { SnipMode.Rectangle, SnipMode.Window, SnipMode.FullScreen, SnipMode.FreeForm };
    static readonly string[] ModeButtonText = { "&Rectángulo", "&Ventana", "&Pantalla", "&Forma libre" };
    const TextFormatFlags HintFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

    public MainForm()
    {
        _s = DeviceDpi / 96f;
        Theme.Chrome(this);
        Text = "Recortador";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        // MS: 2026-12-22: los cuatro modos mandan el ancho: botones iguales, con lugar para el texto mas largo.
        int modeW = Math.Max(Px(92), ModeButtonText.Max(t => TextRenderer.MeasureText(t.Replace("&", ""), Theme.Body).Width) + Px(16));
        int rowW = Modes.Length * (modeW + 2 * Px(1)), margin = Px(12);

        var nuevo = Theme.Button(_s, Glyph(0xE710, 16), "Nuevo recorte (Ctrl+N)", (_, _) => StartSnip(null), "&Nuevo recorte");
        nuevo.Tag = Theme.Primary;

        _delayBtn = new ToolStripDropDownButton
        {
            Image = Glyph(0xE916, 16),
            ImageScaling = ToolStripItemImageScaling.None,
            Alignment = ToolStripItemAlignment.Right,
            AutoSize = false,
            Margin = new Padding(Px(1), 0, Px(1), 0),
        };
        _delayItems = new ToolStripMenuItem[Delays.Length];
        for (int i = 0; i < Delays.Length; i++)
        {
            int d = Delays[i];
            _delayItems[i] = new ToolStripMenuItem(DelayText(d), null, (_, _) => { _delay = d; RefreshChecks(); });
            _delayBtn.DropDownItems.Add(_delayItems[i]);
        }

        _modeBtns = new ToolStripButton[Modes.Length];
        for (int i = 0; i < Modes.Length; i++)
        {
            var m = Modes[i];
            var b = Theme.Button(_s, Glyph(ModeGlyph(m), 24), ModeText(m), (_, _) => { _mode = m; RefreshChecks(); }, ModeButtonText[i]);
            b.TextImageRelation = TextImageRelation.ImageAboveText;
            b.Size = new Size(modeW, Px(64));
            _modeBtns[i] = b;
        }

        var top = Strip(new Rectangle(margin, margin, rowW, Px(36)), nuevo, _delayBtn);
        var modes = Strip(new Rectangle(margin, top.Bottom + Px(8), rowW, Px(64)), _modeBtns);

        _hint = new Panel { Bounds = new Rectangle(0, modes.Bottom + margin, rowW + 2 * margin, Px(44)) };
        _hint.Paint += PaintHint;

        ClientSize = new Size(_hint.Width, _hint.Bottom);
        Controls.AddRange(new Control[] { top, modes, _hint });

        _autostartItem = new ToolStripMenuItem("Iniciar con Windows", null, OnToggleAutostart);
        _menu = new ContextMenuStrip { ImageScalingSize = new Size(Px(16), Px(16)) };
        _menu.Items.Add(new ToolStripMenuItem("Nuevo recorte", Glyph(0xF407, 16), (_, _) => StartSnip(null)) { Font = Theme.Strong });
        _menu.Items.Add("Abrir Recortador", Glyph(0xE8A7, 16), (_, _) => ShowMain());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_autostartItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Salir", Glyph(0xE711, 16), (_, _) => Application.Exit());
        _menu.Opening += (_, _) =>
        {
            try { _autostartItem.Checked = AutostartEnabled(); } catch (Exception) { _autostartItem.Checked = false; }
        };

        RefreshChecks();
        Theme.Style(top, _s);
        Theme.Style(modes, _s);
        Theme.Style(_menu, _s);
        _menu.ShowCheckMargin = true; // al armar el menu todavia no hay nada tildado

        _trayIcon = new Icon(Theme.App, SystemInformation.SmallIconSize);
        _tray = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Recortador (" + HotkeyText + ")",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) StartSnip(null); };
    }

    int Px(int v) => (int)Math.Round(v * _s);

    Bitmap Glyph(int cp, int size)
    {
        var b = Theme.Icon(cp, Px(size), Theme.Text);
        _images.Add(b);
        return b;
    }

    static ToolStrip Strip(Rectangle bounds, params ToolStripItem[] items) =>
        new(items) { Dock = DockStyle.None, AutoSize = false, CanOverflow = false, Padding = Padding.Empty, Bounds = bounds };

    void RefreshChecks()
    {
        for (int i = 0; i < Modes.Length; i++) _modeBtns[i].Checked = Modes[i] == _mode;
        for (int i = 0; i < Delays.Length; i++) _delayItems[i].Checked = Delays[i] == _delay;
        string delay = DelayText(_delay);
        _delayBtn.Text = delay.Replace("retraso", "re&traso");
        _delayBtn.ToolTipText = "Retraso antes de capturar (Alt+T)";
        _delayBtn.Height = Px(36);
        Theme.FitText(_delayBtn, _s);
    }

    void ShowHotkeyState(bool ok)
    {
        _hintOk = ok;
        _hint.AccessibleName = ok ? HotkeyText + " desde cualquier programa" : HotkeyText + " no está disponible: lo usa otro programa";
        _hint.Invalidate();
    }

    void PaintHint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        int mid = _hint.Height - 1, x = Px(13);   // alineado con el borde de los botones
        int capH = Px(22), capY = 1 + (mid - capH) / 2;
        using var line = new Pen(Theme.Line);
        g.DrawLine(line, 0, 0, _hint.Width, 0);

        void Write(string text, Color color)
        {
            int w = TextRenderer.MeasureText(g, text, Theme.Body, Size.Empty, HintFlags).Width;
            TextRenderer.DrawText(g, text, Theme.Body, new Rectangle(x, capY, w, capH), color, HintFlags | TextFormatFlags.VerticalCenter);
            x += w;
        }

        if (!_hintOk)
        {
            using var warn = Theme.Icon(0xE7BA, Px(16), Theme.Dark ? Color.FromArgb(0xFC, 0xC8, 0x3C) : Color.FromArgb(0x9D, 0x5D, 0x00));
            g.DrawImage(warn, new Rectangle(x, 1 + (mid - warn.Height) / 2, warn.Width, warn.Height));
            x += warn.Width + Px(8);
            Write(HotkeyText + " no está disponible: lo usa otro programa", Theme.Text);
            return;
        }

        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var edge = new Pen(Color.FromArgb(90, Theme.Muted));
        foreach (var key in HotkeyText.Split('+'))
        {
            int w = Math.Max(Px(24), TextRenderer.MeasureText(g, key, Theme.Body, Size.Empty, HintFlags).Width + Px(14));
            var cap = new Rectangle(x, capY, w, capH);
            using (var path = Theme.Round(new RectangleF(cap.X, cap.Y, cap.Width - 1, cap.Height - 1), 4 * _s)) g.DrawPath(edge, path);
            TextRenderer.DrawText(g, key, Theme.Body, cap, Theme.Text, HintFlags | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            x += w + Px(4);
        }
        x += Px(6);
        Write("desde cualquier programa", Theme.Muted);
    }

    void OnToggleAutostart(object? s, EventArgs e)
    {
        try { SetAutostart(!AutostartEnabled()); }
        catch (Exception ex) { MessageBox.Show("No se pudo cambiar el inicio con Windows: " + ex.Message, "Recortador", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    public void ShowMain()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.N)) { StartSnip(null); return true; }
        if (keyData == (Keys.Alt | Keys.T)) { _delayBtn.ShowDropDown(); return true; } // "3 segundos" no tiene letra para subrayar
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _hotkeyOk = RegisterHotKey(Handle, 1, 0x0008 | 0x0004 | 0x4000, 0x58);
        ShowHotkeyState(_hotkeyOk);
        if (!_hotkeyOk)
            _tray.ShowBalloonTip(5000, "Recortador", $"El atajo {HotkeyText} no está disponible (lo usa otra aplicación).", ToolTipIcon.Warning);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_hotkeyOk) { UnregisterHotKey(Handle, 1); _hotkeyOk = false; }
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam == 1) StartSnip(null);
        else base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!_balloonShown)
            {
                _balloonShown = true;
                _tray.ShowBalloonTip(3000, "Recortador", "Recortador sigue activo en la bandeja. Atajo: " + HotkeyText, ToolTipIcon.Info);
            }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            foreach (var i in _images) i.Dispose();
            _trayIcon.Dispose();
        }
        base.Dispose(disposing);
    }

    public async void StartSnip(Form? caller)
    {
        if (_busy) return;
        _busy = true;
        bool mainWasVisible = false, callerHidden = false;
        try
        {
            mainWasVisible = Visible;
            callerHidden = caller != null && !caller.IsDisposed && caller.Visible;
            if (mainWasVisible) Hide();
            if (callerHidden) caller!.Hide();
            if (mainWasVisible || callerHidden) await Task.Delay(300); // deja terminar la animación de DWM
            if (_delay > 0) await Task.Delay(_delay * 1000);
            var m = _mode;
            var bmp = CaptureOverlay.Snip(ref m);
            _mode = m;
            RefreshChecks();
            if (callerHidden && !caller!.IsDisposed) caller.Show();
            if (bmp != null)
            {
                try { new EditorForm(bmp, f => StartSnip(f)).Show(); }
                catch { bmp.Dispose(); throw; }
            }
            else if (mainWasVisible) ShowMain();
        }
        catch (Exception ex)
        {
            // MS: 2026-12-18: si la captura falla se vuelven a mostrar las ventanas ocultas; si no, el editor queda invisible.
            if (callerHidden && !caller!.IsDisposed) caller.Show();
            if (mainWasVisible) ShowMain();
            MessageBox.Show("No se pudo hacer la captura: " + ex.Message, "Recortador", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _busy = false; }
    }
}
