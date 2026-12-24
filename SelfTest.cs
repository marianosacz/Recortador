using System.Drawing;
using System.Drawing.Imaging;
using Kind = Recortador.EditorForm.Kind;
using Stroke = Recortador.EditorForm.Stroke;

namespace Recortador;

static class SelfTest
{
    static int _fail;

    static void Check(string name, Action body)
    {
        try { body(); Console.WriteLine("PASS " + name); }
        catch (Exception e) { _fail++; Console.WriteLine("FAIL " + name + ": " + e.Message); }
    }

    static void Eq<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception($"{what}: esperado {expected}, real {actual}");
    }

    static void True(bool cond, string what) { if (!cond) throw new Exception(what); }

    static void Near(float exp, float act, string what)
    {
        if (MathF.Abs(exp - act) > 0.001f) throw new Exception($"{what}: esperado {exp}, real {act}");
    }

    // 100x80 bitmap where every pixel encodes its own coordinates.
    static Bitmap Gradient()
    {
        var b = new Bitmap(100, 80, PixelFormat.Format32bppArgb);
        for (int y = 0; y < 80; y++) for (int x = 0; x < 100; x++) b.SetPixel(x, y, Color.FromArgb(255, x * 2, y * 3, 7));
        return b;
    }

    static Bitmap Solid(int w, int h, Color c)
    {
        var b = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(b);
        g.Clear(c);
        return b;
    }

    public static int Run()
    {
        Check("CaptureScreen virtual screen", () =>
        {
            var vs = SystemInformation.VirtualScreen;
            using var b = CaptureOverlay.CaptureScreen(vs);
            Eq(vs.Size, b.Size, "tamaño");
            var seen = new HashSet<int>();
            for (int y = 0; y < b.Height; y += Math.Max(1, b.Height / 20))
                for (int x = 0; x < b.Width; x += Math.Max(1, b.Width / 40)) seen.Add(b.GetPixel(x, y).ToArgb());
            True(seen.Count > 1, "todos los píxeles muestreados son idénticos (captura vacía)");
        });

        Check("Normalize corner order", () =>
        {
            var exp = new Rectangle(-30, -20, 50, 70);
            Point a = new(-30, -20), b = new(20, 50), c = new(-30, 50), d = new(20, -20);
            Eq(exp, CaptureOverlay.Normalize(a, b), "a,b");
            Eq(exp, CaptureOverlay.Normalize(b, a), "b,a");
            Eq(exp, CaptureOverlay.Normalize(c, d), "c,d");
            Eq(exp, CaptureOverlay.Normalize(d, c), "d,c");
        });

        Check("Crop inside/clamp/outside", () =>
        {
            using var src = Gradient();
            using (var c = CaptureOverlay.Crop(src, new Rectangle(10, 20, 30, 20)))
            {
                Eq(new Size(30, 20), c.Size, "tamaño");
                Eq(PixelFormat.Format32bppArgb, c.PixelFormat, "formato");
                foreach (var (x, y) in new[] { (0, 0), (29, 19), (15, 7) })
                {
                    Eq(src.GetPixel(10 + x, 20 + y), c.GetPixel(x, y), $"pixel ({x},{y})");
                    Eq(255, (int)c.GetPixel(x, y).A, "alfa");
                }
            }
            using (var c = CaptureOverlay.Crop(src, new Rectangle(90, 70, 50, 50)))
            {
                Eq(new Size(10, 10), c.Size, "recorte parcial");
                Eq(src.GetPixel(95, 75), c.GetPixel(5, 5), "pixel parcial");
            }
            using (var c = CaptureOverlay.Crop(src, new Rectangle(500, 500, 10, 10))) Eq(new Size(1, 1), c.Size, "fuera");
        });

        Check("CropFreeForm triangle", () =>
        {
            var red = Color.FromArgb(255, 200, 30, 30);
            using var src = Solid(200, 200, red);
            var tri = new[] { new Point(50, 50), new Point(150, 50), new Point(50, 150) };
            using var c = CaptureOverlay.CropFreeForm(src, tri);
            Eq(new Size(100, 100), c.Size, "tamaño bbox");
            Eq(red, c.GetPixel(10, 10), "interior conserva color");
            // MS: 2026-12-18: (95,95) is the bbox corner opposite the right angle, outside the triangle.
            Eq(Color.White.ToArgb(), c.GetPixel(95, 95).ToArgb(), "esquina exterior blanca");
        });

        Check("CropFreeForm <3 points", () =>
        {
            using var src = Gradient();
            using (var c = CaptureOverlay.CropFreeForm(src, new[] { new Point(10, 10), new Point(40, 30) }))
            {
                Eq(new Size(30, 20), c.Size, "bbox de 2 puntos");
                Eq(src.GetPixel(20, 20), c.GetPixel(10, 10), "sin máscara, copia plana");
            }
            using (var c = CaptureOverlay.CropFreeForm(src, Array.Empty<Point>())) Eq(new Size(1, 1), c.Size, "vacío");
        });

        Check("DistanceToSegment", () =>
        {
            Near(5, EditorForm.DistanceToSegment(new(5, 5), new(0, 0), new(10, 0)), "perpendicular");
            Near(5, EditorForm.DistanceToSegment(new(13, 4), new(0, 0), new(10, 0)), "más allá del extremo");
            Near(5, EditorForm.DistanceToSegment(new(3, 4), new(0, 0), new(0, 0)), "segmento de largo cero");
        });

        Check("HitStroke Pen width", () =>
        {
            var s = new Stroke(Kind.Pen, Color.Red, 6, new PointF[] { new(10, 10), new(100, 10), new(100, 60) });
            True(EditorForm.HitStroke(s, new(50, 14), 2), "a 4px con radio efectivo 5 debe pegar");
            True(!EditorForm.HitStroke(s, new(50, 16), 2), "a 6px debe fallar");
            True(EditorForm.HitStroke(s, new(103, 40), 2), "segundo tramo");
        });

        Check("HitStroke Rect edge not middle", () =>
        {
            var s = new Stroke(Kind.Rect, Color.Red, 4, new PointF[] { new(10, 10), new(210, 210) });
            True(EditorForm.HitStroke(s, new(10, 100), 3), "borde izquierdo");
            True(EditorForm.HitStroke(s, new(100, 212), 3), "borde inferior");
            True(!EditorForm.HitStroke(s, new(110, 110), 3), "el centro no debe pegar");
        });

        Check("HitStroke Arrow", () =>
        {
            var s = new Stroke(Kind.Arrow, Color.Red, 4, new PointF[] { new(0, 0), new(100, 100) });
            True(EditorForm.HitStroke(s, new(50, 52), 2), "sobre la línea");
            True(!EditorForm.HitStroke(s, new(80, 20), 2), "lejos de la línea");
        });

        Check("Flatten", () =>
        {
            using var src = Solid(100, 100, Color.White);
            var s = new Stroke(Kind.Pen, Color.Red, 10, new PointF[] { new(10, 50), new(90, 50) });
            using var f = EditorForm.Flatten(src, new[] { s });
            Eq(src.Size, f.Size, "tamaño");
            Eq(PixelFormat.Format32bppArgb, f.PixelFormat, "formato");
            True(f.GetPixel(50, 50).ToArgb() != Color.White.ToArgb(), "el trazo debe cambiar el pixel del camino");
            Eq(Color.White.ToArgb(), f.GetPixel(50, 90).ToArgb(), "pixel lejano intacto");
            Eq(Color.White.ToArgb(), src.GetPixel(50, 50).ToArgb(), "la entrada no se modifica");
        });

        Check("Captura sin perdida hasta el PNG", () =>
        {
            // MS: 2026-12-22: ruido al azar: cualquier remuestreo o cambio de color en la cadena recorte -> aplanado -> archivo salta en algun pixel.
            var rnd = new Random(7);
            using var src = new Bitmap(120, 90, PixelFormat.Format32bppRgb);
            for (int y = 0; y < 90; y++) for (int x = 0; x < 120; x++) src.SetPixel(x, y, Color.FromArgb(rnd.Next(256), rnd.Next(256), rnd.Next(256)));
            string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".png");
            try
            {
                using (var c = CaptureOverlay.Crop(src, new Rectangle(7, 5, 101, 77)))
                using (var f = EditorForm.Flatten(c, Array.Empty<Stroke>())) EditorForm.SaveImage(f, path);
                using var back = new Bitmap(path);
                Eq(new Size(101, 77), back.Size, "tamaño");
                for (int y = 0; y < 77; y++) for (int x = 0; x < 101; x++) Eq(src.GetPixel(7 + x, 5 + y).ToArgb(), back.GetPixel(x, y).ToArgb(), $"pixel ({x},{y})");
            }
            finally { File.Delete(path); }
        });

        Check("HitStroke Text", () =>
        {
            var s = new Stroke(Kind.Text, Color.Red, 24, new PointF[] { new(20, 20), new(120, 50) }, "Hola");
            True(EditorForm.HitStroke(s, new(60, 35), 2), "dentro de los limites");
            True(EditorForm.HitStroke(s, new(121, 35), 2), "justo afuera, dentro del radio");
            True(!EditorForm.HitStroke(s, new(200, 35), 2), "lejos de los limites");
        });

        Check("Flatten Text", () =>
        {
            using var src = Solid(200, 100, Color.White);
            var m = EditorForm.MeasureText("Hola", 24);
            True(m.Width > 10 && m.Height > 10, "medida del texto");
            var s = new Stroke(Kind.Text, Color.Black, 24, new PointF[] { new(10, 10), new(10 + m.Width, 10 + m.Height) }, "Hola");
            using var f = EditorForm.Flatten(src, new[] { s });
            bool changed = false;
            for (int y = 10; y < 10 + (int)m.Height && !changed; y++)
                for (int x = 10; x < 10 + (int)m.Width; x++)
                    if (f.GetPixel(x, y).ToArgb() != Color.White.ToArgb()) { changed = true; break; }
            True(changed, "el texto debe cambiar pixeles dentro de sus limites");
            Eq(Color.White.ToArgb(), f.GetPixel(190, 95).ToArgb(), "pixel lejano intacto");
        });

        Check("ToastAt", () =>
        {
            Eq(0f, EditorForm.ToastAt(0).Alpha, "invisible al empezar");
            foreach (int ms in new[] { 320, 400, 1500 }) Eq((1f, 0f, 1f), EditorForm.ToastAt(ms), $"quieto y con la tilde completa a los {ms} ms");
            foreach (int ms in new[] { 1750, 1751, 60000 }) Eq(0f, EditorForm.ToastAt(ms).Alpha, $"invisible a los {ms} ms");
            for (int ms = 0; ms <= 2000; ms++)
            {
                var (alpha, rise, check) = EditorForm.ToastAt(ms);
                True(alpha is >= 0 and <= 1 && rise is >= 0 and <= 10 && check is >= 0 and <= 1, $"fuera de rango a los {ms} ms");
            }
        });

        Check("VisibleWindowRects", () =>
        {
            foreach (var r in CaptureOverlay.VisibleWindowRects()) True(r.Width > 0 && r.Height > 0, "rect vacío " + r);
        });

        Check("ModeText/DelayText", () =>
        {
            foreach (SnipMode m in Enum.GetValues<SnipMode>()) True(!string.IsNullOrWhiteSpace(MainForm.ModeText(m)), "ModeText " + m);
            foreach (int d in new[] { 0, 1, 3, 5, 10 }) True(!string.IsNullOrWhiteSpace(MainForm.DelayText(d)), "DelayText " + d);
            // MS: 2026-12-18: read-only registry read; SetAutostart is never called from tests.
            _ = MainForm.AutostartEnabled();
        });

        Console.WriteLine(_fail == 0 ? "OK: todos los checks pasaron" : $"FALLARON {_fail} checks");
        return _fail == 0 ? 0 : 1;
    }
}
