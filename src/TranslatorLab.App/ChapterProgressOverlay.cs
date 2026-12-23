using System.Runtime.InteropServices;

namespace TranslatorLab.App;

// A small per-pixel-alpha surface owned by TranslatorLAB. Never subclass the
// game's HWND, change its z-order, or inject UI into the game/rollback state.
internal sealed class ChapterProgressOverlay : IDisposable
{
    private const uint Passive = 0x08000000 | 0x00080000 | 0x00000080 | 0x00000020;
    // WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
    private nint _window;
    private Surface? _surface;
    private bool _visible;

    internal void Hide()
    {
        if (_visible) ShowWindow(_window, 0);
        _visible = false;
    }

    internal bool Present(nint game, ChapterProgress.Frame frame, long now, bool belowNotice)
    {
        if (game == 0 || GetForegroundWindow() != game || IsIconic(game) ||
            !IsWindowVisible(game) || !GetClientRect(game, out var client) ||
            client.Right < 100 || client.Bottom < 100)
        {
            Hide();
            return false;
        }
        var origin = new Point();
        if (!ClientToScreen(game, ref origin))
        {
            Hide();
            return false;
        }
        var shortSide = Math.Min(client.Right, client.Bottom);
        var dpi = Math.Clamp(GetDpiForWindow(game), 96u, 288u) / 96.0;
        var diameter = (int)Math.Clamp(Math.Round(shortSide * .08), 40, 58 * dpi);
        var inset = Math.Min((int)Math.Round(16 * dpi), shortSide / 42);
        var x = origin.X + client.Right - diameter - inset;
        var y = origin.Y + inset;
        if (belowNotice) y += Math.Min(client.Bottom - 2 * inset - diameter,
            (int)Math.Min(116 * dpi, shortSide * .24));
        Draw(x, y, diameter, frame, now);
        if (!_visible)
        {
            if (GetForegroundWindow() != game) return false;
            ShowWindow(_window, 4); // SW_SHOWNOACTIVATE
            _visible = true;
        }
        return true;
    }

    // Drawing and presentation are separate so the exact GDI/alpha path can
    // also be exercised with a hidden window in the isolated smoke test.
    internal void Draw(int x, int y, int diameter, ChapterProgress.Frame frame, long now)
    {
        if (_window == 0)
        {
            const uint topmost = 8, popup = 0x80000000;
            _window = CreateWindowExW(Passive | topmost, "STATIC", "", popup,
                x, y, diameter, diameter, 0, 0, 0, 0);
            if (_window == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        if (_surface?.Diameter != diameter)
        {
            _surface?.Dispose();
            _surface = new Surface(diameter);
        }
        _surface.Render(frame.Percent, (now % 1300) / 1300.0);
        var dest = new Point { X = x, Y = y };
        var size = new Point { X = diameter, Y = diameter };
        var source = new Point();
        var blend = new Blend { Alpha = frame.Opacity, Format = 1 };
        if (!UpdateLayeredWindow(_window, 0, ref dest, ref size, _surface.Dc, ref source, 0, ref blend, 2))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose()
    {
        Hide();
        if (_window != 0) DestroyWindow(_window);
        _window = 0;
        _surface?.Dispose();
        _surface = null;
    }

    private sealed class Surface : IDisposable
    {
        private readonly record struct Edge(int Pixel, double Turn, double Coverage);
        private readonly int[] _pixels;
        private readonly List<Edge> _ring = [];
        private int _label = -1;
        private nint _dib, _previous, _bits;
        internal nint Dc { get; private set; }
        internal int Diameter { get; }

        internal Surface(int size)
        {
            Diameter = size;
            _pixels = new int[size * size];
            var header = new BitmapInfo
            {
                Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = size, Height = -size,
                Planes = 1, BitCount = 32
            };
            Dc = CreateCompatibleDC(0);
            if (Dc != 0) _dib = CreateDIBSection(Dc, ref header, 0, out _bits, 0, 0);
            if (_dib != 0) _previous = SelectObject(Dc, _dib);
            if (_previous == 0 || _bits == 0)
            {
                Dispose();
                throw new InvalidOperationException("Chapter progress surface unavailable.");
            }
            // Cache polar coordinates once per size. Only the thin ring needs
            // recalculation per frame, and the label never rotates.
            var radius = size * .438;
            for (int i = 0; i < _pixels.Length; ++i)
            {
                double x = i % size + .5 - size * .5, y = i / size + .5 - size * .5;
                var distance = Math.Sqrt(x * x + y * y);
                var coverage = Math.Clamp(size * .029 + .5 - Math.Abs(distance - radius), 0, 1);
                if (coverage > 0)
                    _ring.Add(new Edge(i, Math.Atan2(x, -y) / Math.Tau, coverage));
            }
        }

        private static int Pixel(int a, int r, int g, int b) =>
            a << 24 | (r * a / 255) << 16 | (g * a / 255) << 8 | b * a / 255;

        private void Label(int percent)
        {
            var size = Diameter;
            var fontSize = (int)Math.Round(size * (percent == 100 ? .241 : .274));
            var font = CreateFontW(-fontSize, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
            if (font == 0) throw new InvalidOperationException("Chapter progress font unavailable.");
            var previous = SelectObject(Dc, font);
            try
            {
                Array.Clear(_pixels);
                Marshal.Copy(_pixels, 0, _bits, _pixels.Length);
                SetBkMode(Dc, 1); // Grayscale antialiasing on a black mask.
                SetTextColor(Dc, 0xffffff);
                var rect = new Rect { Right = size, Bottom = size };
                var text = percent.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%";
                if (DrawTextW(Dc, text, -1, ref rect, 1 | 4 | 0x20 | 0x800) == 0)
                    throw new InvalidOperationException("Chapter progress label unavailable.");
                GdiFlush();
                Marshal.Copy(_bits, _pixels, 0, _pixels.Length);
            }
            finally
            {
                if (previous != 0) SelectObject(Dc, previous);
                DeleteObject(font);
            }
            for (int i = 0; i < _pixels.Length; ++i)
            {
                var ink = (_pixels[i] & 255) / 255.0;
                double x = i % size + .5 - size * .5, y = i / size + .5 - size * .5;
                var edge = Math.Clamp(size * .486 + .5 - Math.Sqrt(x * x + y * y), 0, 1);
                _pixels[i] = Pixel((int)((224 + 31 * ink) * edge), 11 + (int)(244 * ink),
                    22 + (int)(233 * ink), 36 + (int)(219 * ink));
            }
            _label = percent;
        }

        internal void Render(int percent, double phase)
        {
            if (_label != percent) Label(percent);
            foreach (var point in _ring)
            {
                var lag = phase - point.Turn;
                lag -= Math.Floor(lag);
                var weight = percent == 100 ? 1 : Math.Max(0, 1 - lag / .76);
                var strength = weight * weight;
                var blend = point.Coverage;
                _pixels[point.Pixel] = Pixel(224 + (int)(31 * blend),
                    11 + (int)(blend * (41 + 31 * strength)),
                    22 + (int)(blend * (55 + 170 * strength)),
                    36 + (int)(blend * (55 + (percent == 100 ? 87 : 164) * strength)));
            }
            Marshal.Copy(_pixels, 0, _bits, _pixels.Length);
        }

        public void Dispose()
        {
            if (_previous != 0) SelectObject(Dc, _previous);
            if (_dib != 0) DeleteObject(_dib);
            if (Dc != 0) DeleteDC(Dc);
            _previous = _bits = _dib = Dc = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Blend { internal byte Operation, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, BitCount;
        internal uint Compression, Bytes;
        internal int Horizontal, Vertical;
        internal uint Colors, Important;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(nint hwnd, nint destDc, ref Point dest, ref Point size,
        nint srcDc, ref Point source, uint key, ref Blend blend, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int mode);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DrawTextW(nint dc, string text, int length, ref Rect rect, uint format);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo header,
        uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateFontW(int height, int width, int escapement, int orientation,
        int weight, uint italic, uint underline, uint strike, uint charset, uint precision,
        uint clip, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
