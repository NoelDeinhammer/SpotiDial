using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    /// <summary>
    /// High-precision 120 FPS frame pacer using Windows 10/11 CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
    /// (sub-ms jitter, zero global timer overhead, 0% CPU when idle). Falls back to
    /// timeBeginPeriod(1) + Thread.Sleep on older Windows builds.
    /// </summary>
    internal sealed class FramePacer : IDisposable
    {
        private readonly Control _ui;
        private readonly Action _tick;
        private readonly int _maxFps;
        private volatile float _frameMs;
        private readonly Thread _thread;
        private readonly ManualResetEvent _wake = new ManualResetEvent(false);
        private IntPtr _hiResTimer = IntPtr.Zero;
        private volatile bool _running;
        private volatile bool _disposed;
        private int _pending;
        private bool _timerPeriodActive;

        public FramePacer(Control ui, int targetFps, Action tick)
        {
            _ui = ui;
            _maxFps = Math.Max(60, Math.Min(240, targetFps));
            _frameMs = 1000f / _maxFps;
            _tick = tick;

            try
            {
                _hiResTimer = Native.CreateWaitableTimerEx(IntPtr.Zero, null, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
            }
            catch
            {
                _hiResTimer = IntPtr.Zero;
            }

            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Priority = ThreadPriority.Normal;
            _thread.Name = "SpotifyVolumeKnob frame pacer";
            _thread.Start();
        }

        public int MaxFps { get { return _maxFps; } }
        public bool IsRunning { get { return _running; } }

        public void SetTargetFps(int fps)
        {
            int clamped = Math.Max(15, Math.Min(_maxFps, fps));
            _frameMs = 1000f / clamped;
        }

        public void Start()
        {
            if (_disposed || _running) return;
            _running = true;
            if (_hiResTimer == IntPtr.Zero) SetPeriod(true);
            try { _wake.Set(); } catch { }
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            SetPeriod(false);
        }

        private void SetPeriod(bool on)
        {
            if (on && !_timerPeriodActive)
            {
                _timerPeriodActive = true;
                try { Native.timeBeginPeriod(1); } catch { }
            }
            else if (!on && _timerPeriodActive)
            {
                _timerPeriodActive = false;
                try { Native.timeEndPeriod(1); } catch { }
            }
        }

        private void WaitMilliseconds(double ms)
        {
            if (_hiResTimer != IntPtr.Zero)
            {
                // Relative negative due time in 100-nanosecond units
                long due = -(long)Math.Max(1000.0, ms * 10000.0);
                if (Native.SetWaitableTimer(_hiResTimer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    Native.WaitForSingleObject(_hiResTimer, 50);
                    return;
                }
            }
            int sleepMs = (int)Math.Floor(ms);
            if (sleepMs >= 1) Thread.Sleep(sleepMs);
        }

        private void Loop()
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            double nextTarget = sw.Elapsed.TotalMilliseconds;

            while (!_disposed)
            {
                if (!_running)
                {
                    _wake.Reset();
                    if (!_running && !_disposed)
                    {
                        _wake.WaitOne(Timeout.Infinite);
                    }
                    nextTarget = sw.Elapsed.TotalMilliseconds;
                    continue;
                }

                double now = sw.Elapsed.TotalMilliseconds;
                double wait = nextTarget - now;
                double frameMs = _frameMs;

                if (wait > 0.25)
                {
                    WaitMilliseconds(wait);
                    continue;
                }

                // Advance target smoothly; never allow back-to-back burst frames after a stall
                nextTarget += frameMs;
                if (nextTarget < now + frameMs * 0.5)
                {
                    nextTarget = now + frameMs;
                }

                if (Interlocked.CompareExchange(ref _pending, 1, 0) == 0)
                {
                    try
                    {
                        if (!_disposed && _running && _ui != null && _ui.IsHandleCreated)
                        {
                            _ui.BeginInvoke(new Action(InvokeTick));
                        }
                        else
                        {
                            Interlocked.Exchange(ref _pending, 0);
                        }
                    }
                    catch
                    {
                        Interlocked.Exchange(ref _pending, 0);
                    }
                }
            }
        }

        private void InvokeTick()
        {
            try
            {
                if (!_disposed && _running)
                {
                    _tick();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _pending, 0);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            SetPeriod(false);
            try { _wake.Set(); } catch { }
            try { _thread.Join(200); } catch { }
            if (_hiResTimer != IntPtr.Zero)
            {
                try { Native.CloseHandle(_hiResTimer); } catch { }
                _hiResTimer = IntPtr.Zero;
            }
            _wake.Close();
        }
    }

    /// <summary>
    /// Persistent top-down 32-bit PArgb DIB section for zero-allocation, zero-copy
    /// UpdateLayeredWindow rendering.
    /// </summary>
    internal sealed class LayeredSurface : IDisposable
    {
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _hBitmap = IntPtr.Zero;
        private IntPtr _oldBitmap = IntPtr.Zero;
        private IntPtr _bits = IntPtr.Zero;
        private Bitmap _bitmap;
        private int _width;
        private int _height;

        public int Width { get { return _width; } }
        public int Height { get { return _height; } }
        public IntPtr MemDc { get { return _memDc; } }
        public IntPtr Bits { get { return _bits; } }

        public void BindForGdiText()
        {
            Gfx.SetActiveSurface(_memDc, _bits, _width, _height);
        }

        public void UnbindForGdiText()
        {
            Gfx.ClearActiveSurface();
        }

        public Bitmap BeginDraw(int width, int height)
        {
            if (width < 1) width = 1;
            if (height < 1) height = 1;

            if (_bitmap == null || _width != width || _height != height)
            {
                ReleaseBuffers();
                Allocate(width, height);
            }
            return _bitmap;
        }

        private void Allocate(int width, int height)
        {
            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                _memDc = Native.CreateCompatibleDC(screenDc);
                Native.BITMAPINFO bmi = new Native.BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = width;
                bmi.bmiHeader.biHeight = -height; // negative = top-down DIB matching GDI+ Bitmap
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0; // BI_RGB

                _hBitmap = Native.CreateDIBSection(screenDc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
                _oldBitmap = Native.SelectObject(_memDc, _hBitmap);
                _bitmap = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, _bits);
                _width = width;
                _height = height;
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public void Present(IntPtr hwnd, Point topLeft, byte opacity)
        {
            if (_memDc == IntPtr.Zero || _bitmap == null) return;

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                Native.SIZE size = new Native.SIZE(_width, _height);
                Native.POINT srcPos = new Native.POINT(0, 0);
                Native.POINT dstPos = new Native.POINT(topLeft.X, topLeft.Y);

                Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
                blend.BlendOp = 0;
                blend.BlendFlags = 0;
                blend.SourceConstantAlpha = opacity;
                blend.AlphaFormat = 1;

                Native.UpdateLayeredWindow(hwnd, screenDc, ref dstPos, ref size, _memDc, ref srcPos, 0, ref blend, 2);
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void ReleaseBuffers()
        {
            if (_bitmap != null)
            {
                _bitmap.Dispose();
                _bitmap = null;
            }
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBitmap != IntPtr.Zero)
                {
                    Native.SelectObject(_memDc, _oldBitmap);
                    _oldBitmap = IntPtr.Zero;
                }
                if (_hBitmap != IntPtr.Zero)
                {
                    Native.DeleteObject(_hBitmap);
                    _hBitmap = IntPtr.Zero;
                }
                Native.DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
            _bits = IntPtr.Zero;
            _width = 0;
            _height = 0;
        }

        public void Release()
        {
            ReleaseBuffers();
        }

        public void Dispose()
        {
            ReleaseBuffers();
        }
    }

    internal static class Gfx
    {
        public static GraphicsPath RoundRect(RectangleF b, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(b.Width, b.Height));
            if (d <= 0.5f)
            {
                p.AddRectangle(b);
                return p;
            }
            p.AddArc(b.X, b.Y, d, d, 180, 90);
            p.AddArc(b.Right - d, b.Y, d, d, 270, 90);
            p.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
            p.AddArc(b.X, b.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static RectangleF Inset(RectangleF r, float d)
        {
            return new RectangleF(r.X + d, r.Y + d, Math.Max(0f, r.Width - d * 2f), Math.Max(0f, r.Height - d * 2f));
        }

        public static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        public static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        public static Color A(Color c, float mul)
        {
            return Color.FromArgb(Clamp((int)Math.Round(c.A * Clamp01(mul)), 0, 255), c.R, c.G, c.B);
        }

        public static Color WithA(Color c, int alpha)
        {
            return Color.FromArgb(Clamp(alpha, 0, 255), c.R, c.G, c.B);
        }

        public static Color Lerp(Color a, Color b, float t)
        {
            t = Clamp01(t);
            return Color.FromArgb(
                (int)Math.Round(a.A + (b.A - a.A) * t),
                (int)Math.Round(a.R + (b.R - a.R) * t),
                (int)Math.Round(a.G + (b.G - a.G) * t),
                (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        public static Color ApproachColor(Color a, Color b, float t)
        {
            if (a.A == b.A && a.R == b.R && a.G == b.G && a.B == b.B) return b;
            t = Clamp01(t);
            int da = b.A - a.A, dr = b.R - a.R, dg = b.G - a.G, db = b.B - a.B;
            int sa = (int)Math.Round(da * t); if (sa == 0 && da != 0) sa = Math.Sign(da);
            int sr = (int)Math.Round(dr * t); if (sr == 0 && dr != 0) sr = Math.Sign(dr);
            int sg = (int)Math.Round(dg * t); if (sg == 0 && dg != 0) sg = Math.Sign(dg);
            int sb = (int)Math.Round(db * t); if (sb == 0 && db != 0) sb = Math.Sign(db);
            return Color.FromArgb(a.A + sa, a.R + sr, a.G + sg, a.B + sb);
        }

        public static Color Lighten(Color c, float amount)
        {
            return Lerp(c, Color.FromArgb(c.A, 255, 255, 255), amount);
        }

        public static Color Darken(Color c, float amount)
        {
            return Lerp(c, Color.FromArgb(c.A, 0, 0, 0), amount);
        }

        public static float Luma(Color c)
        {
            return (0.2126f * c.R + 0.7152f * c.G + 0.0722f * c.B) / 255f;
        }

        public static Color ContrastText(Color background)
        {
            return Luma(background) > 0.62f ? Color.FromArgb(255, 14, 16, 20) : Color.FromArgb(255, 255, 255, 255);
        }

        public static float Approach(float current, float target, float dt, float speed)
        {
            float k = 1f - (float)Math.Exp(-dt * speed);
            float v = current + (target - current) * k;
            if (Math.Abs(target - v) < 0.0008f) v = target;
            return v;
        }

        public static float EaseOutCubic(float t)
        {
            t = Clamp01(t);
            float u = 1f - t;
            return 1f - u * u * u;
        }

        public static float EaseInCubic(float t)
        {
            t = Clamp01(t);
            return t * t * t;
        }

        public static float EaseOutBack(float t)
        {
            t = Clamp01(t);
            const float c1 = 1.70158f;
            const float c3 = c1 + 1f;
            float u = t - 1f;
            return 1f + c3 * u * u * u + c1 * u * u;
        }

        private static readonly bool HasSegoeVar = CheckFontInstalled("Segoe UI Variable Text");
        private static readonly bool HasSegoeVarDisplay = CheckFontInstalled("Segoe UI Variable Display");

        [ThreadStatic] private static IntPtr _activeDc;
        [ThreadStatic] private static IntPtr _activeBits;
        [ThreadStatic] private static int _activeW;
        [ThreadStatic] private static int _activeH;
        [ThreadStatic] private static int[] _gdiRowBuf;
        [ThreadStatic] private static byte[] _gdiAlphaBuf;
        private static readonly System.Collections.Generic.Dictionary<string, IntPtr> _hFontCache =
            new System.Collections.Generic.Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _fontLoadLock = new object();
        public static AppFont ActiveFont = AppFont.SpaceGrotesk;
        private static bool _customFontsTried;
        private static bool _customFontsLoaded;
        private static PrivateFontCollection _privateFonts;
        private static FontFamily _famSpaceReg;
        private static FontFamily _famSpaceMed;
        private static FontFamily _famDotoMed;
        private static FontFamily _famDotoSemi;
        private static FontFamily _famOxaniumReg;
        private static FontFamily _famOxaniumMed;
        private static FontFamily _famUnboundedReg;
        private static FontFamily _famUnboundedMed;

        private static void EnsureCustomFontsLoaded()
        {
            if (_customFontsTried) return;
            lock (_fontLoadLock)
            {
                if (_customFontsTried) return;
                _customFontsTried = true;
                try
                {
                    System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                    string cacheDir = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "SpotiDial", "fonts");
                    System.IO.Directory.CreateDirectory(cacheDir);

                    _privateFonts = new PrivateFontCollection();
                    string[] resNames = new string[]
                    {
                        "SpaceGrotesk-Regular.ttf",
                        "SpaceGrotesk-Medium.ttf",
                        "SpaceGrotesk-Bold.ttf",
                        "Doto-Rounded-Medium.ttf",
                        "Doto-Rounded-SemiBold.ttf",
                        "Oxanium-Regular.ttf",
                        "Oxanium-Medium.ttf",
                        "Oxanium-Bold.ttf",
                        "Unbounded-Regular.ttf",
                        "Unbounded-Medium.ttf",
                        "Unbounded-Bold.ttf"
                    };

                    // Extract embedded TTFs once to %LOCALAPPDATA%\SpotiDial\fonts\ and use AddFontFile + FR_PRIVATE.
                    // (Avoids a notorious GDI+ PrivateFontCollection.AddMemoryFont bug that randomly drops fonts.)
                    int loaded = 0;
                    for (int i = 0; i < resNames.Length; i++)
                    {
                        string name = resNames[i];
                        string filePath = System.IO.Path.Combine(cacheDir, name);
                        using (System.IO.Stream st = asm.GetManifestResourceStream(name))
                        {
                            if (st == null) continue;
                            bool needWrite = true;
                            if (System.IO.File.Exists(filePath))
                            {
                                try
                                {
                                    System.IO.FileInfo fi = new System.IO.FileInfo(filePath);
                                    if (fi.Length == st.Length) needWrite = false;
                                }
                                catch { needWrite = true; }
                            }
                            if (needWrite)
                            {
                                string tmp = filePath + ".tmp";
                                using (System.IO.FileStream fs = System.IO.File.Create(tmp))
                                {
                                    st.CopyTo(fs);
                                }
                                if (System.IO.File.Exists(filePath))
                                {
                                    try { System.IO.File.Replace(tmp, filePath, null); }
                                    catch { try { System.IO.File.Delete(tmp); } catch { } }
                                }
                                else
                                {
                                    try { System.IO.File.Move(tmp, filePath); }
                                    catch { try { System.IO.File.Delete(tmp); } catch { } }
                                }
                            }
                        }

                        if (System.IO.File.Exists(filePath))
                        {
                            Native.AddFontResourceExW(filePath, Native.FR_PRIVATE, IntPtr.Zero);
                            _privateFonts.AddFontFile(filePath);
                            loaded++;
                        }
                    }

                    if (loaded > 0)
                    {
                        FontFamily[] fams = _privateFonts.Families;
                        for (int i = 0; i < fams.Length; i++)
                        {
                            string n = fams[i].Name;
                            if (string.Equals(n, "Space Grotesk", StringComparison.OrdinalIgnoreCase)) _famSpaceReg = fams[i];
                            else if (string.Equals(n, "Space Grotesk Medium", StringComparison.OrdinalIgnoreCase)) _famSpaceMed = fams[i];
                            else if (string.Equals(n, "Doto Rounded Medium", StringComparison.OrdinalIgnoreCase)) _famDotoMed = fams[i];
                            else if (string.Equals(n, "Doto Rounded SemiBold", StringComparison.OrdinalIgnoreCase)) _famDotoSemi = fams[i];
                            else if (string.Equals(n, "Oxanium", StringComparison.OrdinalIgnoreCase)) _famOxaniumReg = fams[i];
                            else if (string.Equals(n, "Oxanium Medium", StringComparison.OrdinalIgnoreCase)) _famOxaniumMed = fams[i];
                            else if (string.Equals(n, "Unbounded", StringComparison.OrdinalIgnoreCase)) _famUnboundedReg = fams[i];
                            else if (string.Equals(n, "Unbounded Medium", StringComparison.OrdinalIgnoreCase)) _famUnboundedMed = fams[i];
                        }
                        if (_famSpaceMed == null) _famSpaceMed = _famSpaceReg;
                        if (_famDotoSemi == null) _famDotoSemi = _famDotoMed;
                        if (_famDotoMed == null) _famDotoMed = _famDotoSemi;
                        if (_famOxaniumMed == null) _famOxaniumMed = _famOxaniumReg;
                        if (_famUnboundedMed == null) _famUnboundedMed = _famUnboundedReg;
                        _customFontsLoaded = (_famSpaceReg != null || _famDotoMed != null || _famOxaniumReg != null || _famUnboundedReg != null);
                    }
                }
                catch
                {
                    _customFontsLoaded = false;
                }
            }
        }

        private static FontFamily ResolveFamily(AppFont family, bool semibold, bool bold, out FontStyle outStyle)
        {
            outStyle = bold ? FontStyle.Bold : FontStyle.Regular;
            if (!_customFontsLoaded) return null;
            switch (family)
            {
                case AppFont.Doto:
                    if (_famDotoMed != null)
                    {
                        // Pre-instantiated static ROND=100 weights (500 Medium / 600 SemiBold)
                        // keep crisp circular LED dots with dark gaps; never apply synthetic bold.
                        outStyle = FontStyle.Regular;
                        return (semibold || bold) ? _famDotoSemi : _famDotoMed;
                    }
                    break;
                case AppFont.Oxanium:
                    if (_famOxaniumReg != null)
                        return bold ? _famOxaniumReg : (semibold ? _famOxaniumMed : _famOxaniumReg);
                    break;
                case AppFont.Unbounded:
                    if (_famUnboundedReg != null)
                        return bold ? _famUnboundedReg : (semibold ? _famUnboundedMed : _famUnboundedReg);
                    break;
                default:
                    if (_famSpaceReg != null)
                        return bold ? _famSpaceReg : (semibold ? _famSpaceMed : _famSpaceReg);
                    break;
            }
            if (_famSpaceReg != null)
                return bold ? _famSpaceReg : (semibold ? _famSpaceMed : _famSpaceReg);
            return null;
        }

        [ThreadStatic] internal static bool TransparentSurfaceText;
        private static LayeredSurface _scaledTextScratch;
        private static int[] _scaledZeroRow;
        private static int[] _scaledWorkRow;

        internal static void SetActiveSurface(IntPtr memDc, IntPtr bits, int width, int height)
        {
            _activeDc = memDc;
            _activeBits = bits;
            _activeW = width;
            _activeH = height;
        }

        internal static void ClearActiveSurface()
        {
            _activeDc = IntPtr.Zero;
            _activeBits = IntPtr.Zero;
            _activeW = 0;
            _activeH = 0;
        }

        private static IntPtr GetCachedHFont(Font font)
        {
            string key = font.Name + "|" + ((int)Math.Round(font.Size)).ToString() + "|" + (font.Bold ? "700" : "0");
            lock (_hFontCache)
            {
                IntPtr existing;
                if (_hFontCache.TryGetValue(key, out existing)) return existing;

                int physPx = Math.Max(9, (int)Math.Round(font.Size));
                string face = font.Name;
                int weight = 400;
                uint quality = Native.CLEARTYPE_NATURAL_QUALITY;
                if (face.IndexOf("Doto Rounded SemiBold", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = 600;
                    face = "Doto Rounded SemiBold";
                    // Grayscale AA eliminates heavy orange/cyan ClearType fringing on round LED dots
                    quality = Native.ANTIALIASED_QUALITY;
                }
                else if (face.IndexOf("Doto", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = 500;
                    face = "Doto Rounded Medium";
                    quality = Native.ANTIALIASED_QUALITY;
                }
                else if (face.IndexOf("Oxanium Medium", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = 500;
                    face = "Oxanium Medium";
                }
                else if (face.IndexOf("Oxanium", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = font.Bold ? 700 : 400;
                    face = "Oxanium";
                }
                else if (face.IndexOf("Unbounded Medium", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = 500;
                    face = "Unbounded Medium";
                }
                else if (face.IndexOf("Unbounded", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = font.Bold ? 700 : 400;
                    face = "Unbounded";
                }
                else if (face.IndexOf("Space Grotesk Medium", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = 500;
                    face = "Space Grotesk Medium";
                }
                else if (face.IndexOf("Space Grotesk", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = font.Bold ? 700 : 400;
                    face = "Space Grotesk";
                }
                else if (face.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    weight = 600;
                    face = "Segoe UI Semibold";
                }
                else if (font.Bold)
                {
                    weight = 700;
                    face = "Segoe UI";
                }
                else if (face.StartsWith("Segoe UI", StringComparison.OrdinalIgnoreCase))
                {
                    face = "Segoe UI";
                }

                IntPtr hf = Native.CreateFontW(
                    -physPx, 0, 0, 0, weight,
                    font.Italic ? 1u : 0u, 0u, 0u,
                    Native.DEFAULT_CHARSET, 0u, 0u,
                    quality, 0u, face);
                _hFontCache[key] = hf;
                return hf;
            }
        }

        private static Color BlendOverRgb(Color bg, Color fg)
        {
            float a = fg.A / 255f;
            int r = Clamp((int)Math.Round(bg.R + (fg.R - bg.R) * a), 0, 255);
            int g = Clamp((int)Math.Round(bg.G + (fg.G - bg.G) * a), 0, 255);
            int b = Clamp((int)Math.Round(bg.B + (fg.B - bg.B) * a), 0, 255);
            return Color.FromArgb(255, r, g, b);
        }

        private static void DrawGdiTextOnActiveSurface(Graphics g, string text, Font physFont, Color color, RectangleF physRect, uint fmt, bool clipToRect)
        {
            IntPtr dc = _activeDc;
            IntPtr bits = _activeBits;
            int surfW = _activeW;
            int surfH = _activeH;
            if (dc == IntPtr.Zero || bits == IntPtr.Zero || surfW <= 0 || surfH <= 0) return;

            g.Flush(FlushIntention.Sync);

            RectangleF visClip = g.VisibleClipBounds;
            int cl = Math.Max(0, (int)Math.Floor(visClip.Left));
            int ct = Math.Max(0, (int)Math.Floor(visClip.Top));
            int cr = Math.Min(surfW, (int)Math.Ceiling(visClip.Right));
            int cb = Math.Min(surfH, (int)Math.Ceiling(visClip.Bottom));
            if (cr <= cl || cb <= ct) return;

            int rl = (int)Math.Round(physRect.X);
            int rt = (int)Math.Round(physRect.Y);
            int rr = (int)Math.Round(physRect.Right);
            int rb = (int)Math.Round(physRect.Bottom);
            if (rr <= rl || rb <= rt) return;

            // Clamp alpha-snapshot region strictly to the clipped draw box
            int sl = Math.Max(cl, rl);
            int st = Math.Max(ct, rt);
            int sr = Math.Min(cr, rr);
            int sb = Math.Min(cb, rb);
            if (sr <= sl || sb <= st) return;

            int rw = sr - sl;
            int rh = sb - st;
            if (_gdiRowBuf == null || _gdiRowBuf.Length < rw) _gdiRowBuf = new int[rw];
            if (_gdiAlphaBuf == null || _gdiAlphaBuf.Length < rw * rh) _gdiAlphaBuf = new byte[rw * rh];
            int[] rowBuf = _gdiRowBuf;
            byte[] alphaBuf = _gdiAlphaBuf;

            int strideBytes = surfW * 4;
            int sumR = 0, sumG = 0, sumB = 0, sumCnt = 0;
            bool allOpaque = true;
            int midY = rh >> 1;
            int midX = rw >> 1;
            int lastY = rh - 1;
            int lastX = rw - 1;

            for (int y = 0; y < rh; y++)
            {
                IntPtr rowPtr = IntPtr.Add(bits, (st + y) * strideBytes + sl * 4);
                Marshal.Copy(rowPtr, rowBuf, 0, rw);
                int aOff = y * rw;
                for (int x = 0; x < rw; x++)
                {
                    byte oa = (byte)((rowBuf[x] >> 24) & 0xFF);
                    alphaBuf[aOff + x] = oa;
                    if (oa < 255) allOpaque = false;
                }
                if (y == 0 || y == lastY || y == midY)
                {
                    int p0 = rowBuf[0];
                    if (((p0 >> 24) & 0xFF) >= 240) { sumR += (p0 >> 16) & 0xFF; sumG += (p0 >> 8) & 0xFF; sumB += p0 & 0xFF; sumCnt++; }
                    if (lastX > 0)
                    {
                        int p1 = rowBuf[lastX];
                        if (((p1 >> 24) & 0xFF) >= 240) { sumR += (p1 >> 16) & 0xFF; sumG += (p1 >> 8) & 0xFF; sumB += p1 & 0xFF; sumCnt++; }
                    }
                    if (y == midY && midX > 0 && midX < lastX)
                    {
                        int pm = rowBuf[midX];
                        if (((pm >> 24) & 0xFF) >= 240) { sumR += (pm >> 16) & 0xFF; sumG += (pm >> 8) & 0xFF; sumB += pm & 0xFF; sumCnt++; }
                    }
                }
            }

            Color bgSample = sumCnt > 0
                ? Color.FromArgb(255, sumR / sumCnt, sumG / sumCnt, sumB / sumCnt)
                : Color.FromArgb(255, 24, 26, 32);
            Color drawCol = color;
            if (color.A < 255)
            {
                drawCol = BlendOverRgb(bgSample, color);
            }

            // Dot-matrix Doto has far less ink coverage per glyph than solid sans fonts;
            // lift muted/secondary light text slightly over dark backgrounds so dots stay crisp & legible.
            bool isDoto = (ActiveFont == AppFont.Doto) ||
                (physFont.Size >= 17f && physFont.Name.IndexOf("Doto", StringComparison.OrdinalIgnoreCase) >= 0);
            if (isDoto)
            {
                int bgLum = (bgSample.R * 299 + bgSample.G * 587 + bgSample.B * 114) / 1000;
                int fgLum = (drawCol.R * 299 + drawCol.G * 587 + drawCol.B * 114) / 1000;
                if (bgLum < 96 && fgLum > bgLum + 24 && fgLum < 228)
                {
                    float lift = (fgLum < 165) ? 0.45f : 0.28f;
                    drawCol = Lerp(drawCol, Color.FromArgb(255, 246, 248, 252), lift);
                }
            }

            int savedDc = Native.SaveDC(dc);
            if (clipToRect) Native.IntersectClipRect(dc, sl, st, sr, sb);
            else Native.IntersectClipRect(dc, cl, ct, cr, cb);

            IntPtr hFont = GetCachedHFont(physFont);
            IntPtr oldFont = Native.SelectObject(dc, hFont);
            Native.SetBkMode(dc, Native.GDI_TRANSPARENT);
            Native.SetTextColor(dc, (uint)(drawCol.R | (drawCol.G << 8) | (drawCol.B << 16)));

            Native.RECT rect = new Native.RECT(rl, rt, rr, rb);
            Native.DrawTextW(dc, text, text.Length, ref rect, fmt);

            Native.SelectObject(dc, oldFont);
            Native.RestoreDC(dc, savedDc);

            // Restore exact original alpha bytes so UpdateLayeredWindow never shows transparent holes!
            if (allOpaque)
            {
                for (int y = 0; y < rh; y++)
                {
                    IntPtr rowPtr = IntPtr.Add(bits, (st + y) * strideBytes + sl * 4);
                    Marshal.Copy(rowPtr, rowBuf, 0, rw);
                    for (int x = 0; x < rw; x++)
                    {
                        rowBuf[x] = unchecked((int)0xFF000000) | (rowBuf[x] & 0x00FFFFFF);
                    }
                    Marshal.Copy(rowBuf, 0, rowPtr, rw);
                }
            }
            else
            {
                for (int y = 0; y < rh; y++)
                {
                    IntPtr rowPtr = IntPtr.Add(bits, (st + y) * strideBytes + sl * 4);
                    Marshal.Copy(rowPtr, rowBuf, 0, rw);
                    int aOff = y * rw;
                    for (int x = 0; x < rw; x++)
                    {
                        int oa = alphaBuf[aOff + x];
                        int px = rowBuf[x];
                        if (oa < 255)
                        {
                            if (oa == 0)
                            {
                                rowBuf[x] = 0;
                            }
                            else
                            {
                                int r = (((px >> 16) & 0xFF) * oa + 127) / 255;
                                int gv = (((px >> 8) & 0xFF) * oa + 127) / 255;
                                int b = ((px & 0xFF) * oa + 127) / 255;
                                rowBuf[x] = (oa << 24) | (r << 16) | (gv << 8) | b;
                            }
                        }
                        else
                        {
                            rowBuf[x] = unchecked((int)0xFF000000) | (px & 0x00FFFFFF);
                        }
                    }
                    Marshal.Copy(rowBuf, 0, rowPtr, rw);
                }
            }
        }

        private static Size MeasureGdiSize(string text, Font physFont)
        {
            IntPtr dc = _activeDc;
            if (dc == IntPtr.Zero) return Size.Empty;
            IntPtr hFont = GetCachedHFont(physFont);
            IntPtr oldFont = Native.SelectObject(dc, hFont);
            Native.RECT r = new Native.RECT(0, 0, 4000, 200);
            Native.DrawTextW(dc, text, text.Length, ref r, Native.DT_CALCRECT | Native.DT_SINGLELINE | Native.DT_NOPREFIX);
            Native.SelectObject(dc, oldFont);
            return new Size(Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));
        }

        private static bool CheckFontInstalled(string familyName)
        {
            try
            {
                using (FontFamily ff = new FontFamily(familyName))
                {
                    return string.Equals(ff.Name, familyName, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        public static Font PxFont(string family, float px, FontStyle style)
        {
            try
            {
                return new Font(family, Math.Max(8f, (float)Math.Round(px)), style, GraphicsUnit.Pixel);
            }
            catch
            {
                return new Font(FontFamily.GenericSansSerif, Math.Max(8f, (float)Math.Round(px)), style, GraphicsUnit.Pixel);
            }
        }

        /// <summary>
        /// Creates a razor-sharp UI font for the requested embedded family (falling back cleanly to Segoe UI)
        /// rendered with Win32 GDI CLEARTYPE_NATURAL_QUALITY at exact integer pixel size.
        /// </summary>
        public static Font UiFontFor(AppFont family, float logicalPx, bool semibold, bool bold, float scale)
        {
            EnsureCustomFontsLoaded();
            float adjPx = logicalPx;
            if (family == AppFont.Doto)
            {
                // Round LED dots separate cleanly starting ~15–16px; gently lift smaller UI sizes
                // while keeping tiny badges (<=11px) compact enough to fit inside circular pills.
                if (logicalPx <= 10.5f) adjPx = 12f;
                else if (logicalPx <= 11.5f) adjPx = 14f;
                else if (logicalPx <= 12.5f) adjPx = 15.5f;
                else if (logicalPx < 19f) adjPx = Math.Max(16f, logicalPx + 2f);
            }
            int physPx = Math.Max(9, (int)Math.Round(adjPx * scale));
            FontStyle style;
            FontFamily ff = ResolveFamily(family, semibold, bold, out style);
            if (ff != null)
            {
                return new Font(ff, physPx, style, GraphicsUnit.Pixel);
            }
            if (bold) return new Font("Segoe UI", physPx, FontStyle.Bold, GraphicsUnit.Pixel);
            return new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", physPx, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        public static Font UiFont(float logicalPx, bool semibold, bool display, float scale)
        {
            return UiFontFor(ActiveFont, logicalPx, semibold, false, scale);
        }

        public static Font UiFontBold(float logicalPx, float scale)
        {
            return UiFontFor(ActiveFont, logicalPx, false, true, scale);
        }

        public static Font MenuFont(float ptSize, bool semibold)
        {
            EnsureCustomFontsLoaded();
            FontStyle style;
            FontFamily ff = ResolveFamily(ActiveFont, semibold, false, out style);
            if (ff != null)
            {
                return new Font(ff, ptSize, style, GraphicsUnit.Point);
            }
            return new Font(semibold ? "Segoe UI Semibold" : "Segoe UI", ptSize, FontStyle.Regular, GraphicsUnit.Point);
        }

        private static StringFormat CreateTypographicFormat(StringFormat src)
        {
            StringFormat fmt = new StringFormat(StringFormat.GenericTypographic);
            fmt.FormatFlags &= ~(StringFormatFlags.NoClip | StringFormatFlags.LineLimit);
            fmt.FormatFlags |= StringFormatFlags.NoWrap;
            if (src != null)
            {
                fmt.Alignment = src.Alignment;
                fmt.LineAlignment = src.LineAlignment;
                fmt.Trimming = src.Trimming;
                if ((src.FormatFlags & StringFormatFlags.NoWrap) == 0)
                    fmt.FormatFlags &= ~StringFormatFlags.NoWrap;
                if ((src.FormatFlags & StringFormatFlags.NoClip) != 0)
                    fmt.FormatFlags |= StringFormatFlags.NoClip;
            }
            return fmt;
        }

        private static bool ShouldDrawTransparentShadow(Color color)
        {
            return TransparentSurfaceText && color.A > 20 && Luma(color) > 0.35f;
        }

        /// <summary>
        /// Renders pixel-grid-snapped Win32 GDI ClearType text directly onto the active
        /// LayeredSurface DIB (preserving exact pixel alpha and blending semi-transparent
        /// text cleanly over the real blurred backdrop). Falls back to GDI+ on non-surface
        /// or per-pixel transparent surfaces.
        /// </summary>
        public static void DrawCrispText(Graphics g, string text, Font physFont, Color color, float lx, float ly, float scale)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 4) return;
            GraphicsState st = g.Save();
            g.ResetTransform();
            float px = (float)Math.Round(lx * scale);
            float py = (float)Math.Round(ly * scale);

            if (!TransparentSurfaceText && _activeDc != IntPtr.Zero && _activeBits != IntPtr.Zero)
            {
                Size sz = MeasureGdiSize(text, physFont);
                RectangleF pr = new RectangleF(px, py, sz.Width + 4f, Math.Max(sz.Height + 2f, physFont.Size + 4f));
                DrawGdiTextOnActiveSurface(g, text, physFont, color, pr, Native.DT_LEFT | Native.DT_SINGLELINE | Native.DT_NOPREFIX | Native.DT_NOCLIP, false);
                g.Restore(st);
                return;
            }

            g.TextRenderingHint = (!TransparentSurfaceText && color.A >= 220) ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
            if (ShouldDrawTransparentShadow(color))
            {
                float sx = Math.Max(1f, 0.9f * scale);
                float sy = Math.Max(1f, 1.15f * scale);
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(Clamp((int)(color.A * 0.72f), 0, 210), 0, 0, 0)))
                {
                    g.DrawString(text, physFont, sh, px + sx, py + sy, StringFormat.GenericTypographic);
                }
            }
            using (SolidBrush br = new SolidBrush(color))
            {
                g.DrawString(text, physFont, br, px, py, StringFormat.GenericTypographic);
            }
            g.Restore(st);
        }

        public static void DrawCrispText(Graphics g, string text, Font physFont, Color color, RectangleF logicalRect, float scale, StringFormat sf)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 4) return;
            GraphicsState st = g.Save();
            g.ResetTransform();
            RectangleF pr = new RectangleF(
                (float)Math.Round(logicalRect.X * scale),
                (float)Math.Round(logicalRect.Y * scale),
                (float)Math.Round(logicalRect.Width * scale),
                (float)Math.Round(logicalRect.Height * scale));

            if (!TransparentSurfaceText && _activeDc != IntPtr.Zero && _activeBits != IntPtr.Zero)
            {
                uint fmt = Native.DT_SINGLELINE | Native.DT_NOPREFIX;
                if (sf != null)
                {
                    if (sf.Alignment == StringAlignment.Center) fmt |= Native.DT_CENTER;
                    else if (sf.Alignment == StringAlignment.Far) fmt |= Native.DT_RIGHT;
                    else fmt |= Native.DT_LEFT;

                    if (sf.LineAlignment == StringAlignment.Center) fmt |= Native.DT_VCENTER;
                    else if (sf.LineAlignment == StringAlignment.Far) fmt |= Native.DT_BOTTOM;

                    if (sf.Trimming == StringTrimming.EllipsisCharacter || sf.Trimming == StringTrimming.EllipsisWord)
                        fmt |= Native.DT_END_ELLIPSIS;
                }
                DrawGdiTextOnActiveSurface(g, text, physFont, color, pr, fmt, true);
                g.Restore(st);
                return;
            }

            g.TextRenderingHint = (!TransparentSurfaceText && color.A >= 220) ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
            using (StringFormat drawSf = CreateTypographicFormat(sf))
            {
                if (ShouldDrawTransparentShadow(color))
                {
                    float sx = Math.Max(1f, 0.9f * scale);
                    float sy = Math.Max(1f, 1.15f * scale);
                    RectangleF spr = new RectangleF(pr.X + sx, pr.Y + sy, pr.Width, pr.Height);
                    using (SolidBrush sh = new SolidBrush(Color.FromArgb(Clamp((int)(color.A * 0.72f), 0, 210), 0, 0, 0)))
                    {
                        g.DrawString(text, physFont, sh, spr, drawSf);
                    }
                }
                using (SolidBrush br = new SolidBrush(color))
                {
                    g.DrawString(text, physFont, br, pr, drawSf);
                }
            }
            g.Restore(st);
        }

        /// <summary>
        /// Draws text with silky sub-pixel fractional scaling around its alignment anchor
        /// using the exact same Win32 GDI HFONT + DrawTextW metrics/kerning/baseline as DrawCrispText
        /// (eliminating any GDI+/GDI rasterizer snap or flicker when fading back to 1.0x rest scale).
        /// </summary>
        public static void DrawScaledText(Graphics g, string text, Font physFont, Color color, RectangleF logicalRect, float dpiScale, StringFormat sf, float textScale)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 4) return;
            if (Math.Abs(textScale - 1f) < 0.002f)
            {
                DrawCrispText(g, text, physFont, color, logicalRect, dpiScale, sf);
                return;
            }

            float px = (float)Math.Round(logicalRect.X * dpiScale);
            float py = (float)Math.Round(logicalRect.Y * dpiScale);
            float pw = (float)Math.Round(logicalRect.Width * dpiScale);
            float ph = (float)Math.Round(logicalRect.Height * dpiScale);

            StringAlignment hAlign = (sf != null) ? sf.Alignment : StringAlignment.Near;
            StringAlignment vAlign = (sf != null) ? sf.LineAlignment : StringAlignment.Near;

            float ax = (hAlign == StringAlignment.Center) ? (px + pw * 0.5f)
                     : (hAlign == StringAlignment.Far ? (px + pw) : px);
            float ay = (vAlign == StringAlignment.Center) ? (py + ph * 0.5f)
                     : (vAlign == StringAlignment.Far ? (py + ph) : py);

            if (!TransparentSurfaceText && _activeDc != IntPtr.Zero && _activeBits != IntPtr.Zero && pw >= 2f && ph >= 2f)
            {
                int ipw = Math.Max(4, Math.Min(1160, (int)pw));
                int iph = Math.Max(4, Math.Min(140, (int)ph));
                int pad = 4;
                int sw = ipw + pad * 2;
                int sh = iph + pad * 2;

                if (_scaledTextScratch == null) _scaledTextScratch = new LayeredSurface();
                int capW = Math.Max(_scaledTextScratch.Width, sw);
                int capH = Math.Max(_scaledTextScratch.Height, sh);
                Bitmap scratchBmp = _scaledTextScratch.BeginDraw(capW, capH);
                IntPtr sDc = _scaledTextScratch.MemDc;
                IntPtr sBits = _scaledTextScratch.Bits;

                if (scratchBmp != null && sDc != IntPtr.Zero && sBits != IntPtr.Zero)
                {
                    if (_scaledZeroRow == null || _scaledZeroRow.Length < sw) _scaledZeroRow = new int[sw];
                    if (_scaledWorkRow == null || _scaledWorkRow.Length < sw) _scaledWorkRow = new int[sw];
                    int strideBytes = capW * 4;

                    // Clear only the tiny sw x sh work area to pure black (0)
                    for (int y = 0; y < sh; y++)
                    {
                        Marshal.Copy(_scaledZeroRow, 0, IntPtr.Add(sBits, y * strideBytes), sw);
                    }

                    uint fmt = Native.DT_SINGLELINE | Native.DT_NOPREFIX;
                    if (hAlign == StringAlignment.Center) fmt |= Native.DT_CENTER;
                    else if (hAlign == StringAlignment.Far) fmt |= Native.DT_RIGHT;
                    else fmt |= Native.DT_LEFT;

                    if (vAlign == StringAlignment.Center) fmt |= Native.DT_VCENTER;
                    else if (vAlign == StringAlignment.Far) fmt |= Native.DT_BOTTOM;

                    if (sf != null && (sf.Trimming == StringTrimming.EllipsisCharacter || sf.Trimming == StringTrimming.EllipsisWord))
                        fmt |= Native.DT_END_ELLIPSIS;

                    int savedDc = Native.SaveDC(sDc);
                    Native.IntersectClipRect(sDc, 0, 0, sw, sh);
                    IntPtr hFont = GetCachedHFont(physFont);
                    IntPtr oldFont = Native.SelectObject(sDc, hFont);
                    Native.SetBkMode(sDc, Native.GDI_TRANSPARENT);
                    Native.SetTextColor(sDc, 0x00FFFFFFu);
                    Native.RECT tr = new Native.RECT(pad, pad, pad + ipw, pad + iph);
                    Native.DrawTextW(sDc, text, text.Length, ref tr, fmt);
                    Native.SelectObject(sDc, oldFont);
                    Native.RestoreDC(sDc, savedDc);

                    // Convert Win32 GDI glyph coverage (white-on-black) to exact premultiplied ARGB color.
                    // Compensate for sRGB bilinear thin-stem energy loss proportionally to |scale - 1|
                    // so hovered/scaled text keeps the exact same perceived brightness as 1.0x ClearType!
                    int cR = color.R;
                    int cG = color.G;
                    int cB = color.B;
                    int cA = color.A;
                    float blurAmt = Clamp01(Math.Abs(textScale - 1f) / 0.045f);
                    float boost = (Luma(color) >= 0.45f ? 0.88f : 0.48f) * blurAmt;
                    int[] row = _scaledWorkRow;
                    for (int y = 0; y < sh; y++)
                    {
                        IntPtr rp = IntPtr.Add(sBits, y * strideBytes);
                        Marshal.Copy(rp, row, 0, sw);
                        for (int x = 0; x < sw; x++)
                        {
                            int p = row[x];
                            if ((p & 0x00FFFFFF) == 0)
                            {
                                row[x] = 0;
                                continue;
                            }
                            int cov = (((p >> 16) & 0xFF) + ((p >> 8) & 0xFF) + (p & 0xFF) + 1) / 3;
                            if (boost > 0.001f && cov > 0 && cov < 255)
                            {
                                cov = Math.Min(255, cov + (int)(boost * cov * (255 - cov) / 255f + 0.5f));
                            }
                            int a = (cov * cA + 127) / 255;
                            if (a <= 0)
                            {
                                row[x] = 0;
                            }
                            else
                            {
                                int pr = (cR * a + 127) / 255;
                                int pg = (cG * a + 127) / 255;
                                int pb = (cB * a + 127) / 255;
                                row[x] = (a << 24) | (pr << 16) | (pg << 8) | pb;
                            }
                        }
                        Marshal.Copy(row, 0, rp, sw);
                    }

                    float dw = sw * textScale;
                    float dh = sh * textScale;
                    float dx = ax + (px - pad - ax) * textScale;
                    float dy = ay + (py - pad - ay) * textScale;

                    GraphicsState gSt = g.Save();
                    g.ResetTransform();
                    InterpolationMode prevInterp = g.InterpolationMode;
                    PixelOffsetMode prevPom = g.PixelOffsetMode;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(scratchBmp,
                        new RectangleF(dx, dy, dw, dh),
                        new RectangleF(0f, 0f, sw, sh),
                        GraphicsUnit.Pixel);
                    g.InterpolationMode = prevInterp;
                    g.PixelOffsetMode = prevPom;
                    g.Restore(gSt);
                    return;
                }
            }

            GraphicsState st = g.Save();
            g.ResetTransform();
            g.TranslateTransform(ax, ay);
            g.ScaleTransform(textScale, textScale);
            g.TranslateTransform(-ax, -ay);

            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            using (StringFormat drawSf = new StringFormat(StringFormat.GenericTypographic))
            {
                drawSf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
                drawSf.Alignment = hAlign;
                drawSf.LineAlignment = vAlign;
                RectangleF pr = new RectangleF(px, py + 0.5f * dpiScale, pw, ph);
                if (ShouldDrawTransparentShadow(color))
                {
                    float sx = Math.Max(1f, 0.9f * dpiScale);
                    float sy = Math.Max(1f, 1.15f * dpiScale);
                    RectangleF spr = new RectangleF(pr.X + sx, pr.Y + sy, pr.Width, pr.Height);
                    using (SolidBrush sh = new SolidBrush(Color.FromArgb(Clamp((int)(color.A * 0.72f), 0, 210), 0, 0, 0)))
                    {
                        g.DrawString(text, physFont, sh, spr, drawSf);
                    }
                }
                using (SolidBrush br = new SolidBrush(color))
                {
                    g.DrawString(text, physFont, br, pr, drawSf);
                }
            }
            g.Restore(st);
        }

        public static float MeasureCrispWidth(Graphics g, string text, Font physFont, float scale)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            if (_activeDc != IntPtr.Zero)
            {
                Size sz = MeasureGdiSize(text, physFont);
                return sz.Width / Math.Max(0.1f, scale);
            }
            GraphicsState st = g.Save();
            g.ResetTransform();
            SizeF gsz = g.MeasureString(text, physFont, 4000, StringFormat.GenericTypographic);
            g.Restore(st);
            return gsz.Width / Math.Max(0.1f, scale);
        }

        public static float MeasureWrappedHeight(string text, Font physFont, float logicalWidth, float scale)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            float s = Math.Max(0.1f, scale);
            int physW = Math.Max(16, (int)Math.Floor(logicalWidth * s));
            if (_activeDc != IntPtr.Zero)
            {
                IntPtr hFont = GetCachedHFont(physFont);
                IntPtr oldFont = Native.SelectObject(_activeDc, hFont);
                Native.RECT r = new Native.RECT(0, 0, physW, 2000);
                Native.DrawTextW(_activeDc, text, text.Length, ref r, Native.DT_LEFT | Native.DT_WORDBREAK | Native.DT_CALCRECT | Native.DT_NOPREFIX);
                Native.SelectObject(_activeDc, oldFont);
                return Math.Max(0f, (r.Bottom - r.Top) / s);
            }
            return (physFont.Height * 1.4f) / s;
        }

        public static void DrawWrappedText(Graphics g, string text, Font physFont, Color color, RectangleF logicalRect, float scale)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 4) return;
            GraphicsState st = g.Save();
            g.ResetTransform();
            RectangleF pr = new RectangleF(
                (float)Math.Round(logicalRect.X * scale),
                (float)Math.Round(logicalRect.Y * scale),
                (float)Math.Round(logicalRect.Width * scale),
                (float)Math.Round(logicalRect.Height * scale));

            if (_activeDc != IntPtr.Zero && _activeBits != IntPtr.Zero)
            {
                DrawGdiTextOnActiveSurface(g, text, physFont, color, pr, Native.DT_LEFT | Native.DT_WORDBREAK | Native.DT_NOPREFIX, true);
                g.Restore(st);
                return;
            }

            g.TextRenderingHint = (color.A >= 220) ? TextRenderingHint.ClearTypeGridFit : TextRenderingHint.AntiAliasGridFit;
            using (SolidBrush br = new SolidBrush(color))
            using (StringFormat sf = new StringFormat())
            {
                g.DrawString(text, physFont, br, pr, sf);
            }
            g.Restore(st);
        }

        public static Color FromHsv(float hueDeg, float sat, float val)
        {
            float h = ((hueDeg % 360f) + 360f) % 360f / 60f;
            int i = (int)Math.Floor(h);
            float f = h - i;
            float p = val * (1f - sat);
            float q = val * (1f - sat * f);
            float t = val * (1f - sat * (1f - f));
            float r, g, b;
            switch (i)
            {
                case 0: r = val; g = t; b = p; break;
                case 1: r = q; g = val; b = p; break;
                case 2: r = p; g = val; b = t; break;
                case 3: r = p; g = q; b = val; break;
                case 4: r = t; g = p; b = val; break;
                default: r = val; g = p; b = q; break;
            }
            return Color.FromArgb(255, (int)(r * 255), (int)(g * 255), (int)(b * 255));
        }

        public static void DrawShadowOutside(Graphics g, RectangleF r, float radius, float strength)
        {
            GraphicsState st = g.Save();
            using (GraphicsPath innerClip = RoundRect(Inset(r, 0.5f), Math.Max(1f, radius - 0.5f)))
            {
                g.SetClip(innerClip, CombineMode.Exclude);

                for (int i = 5; i >= 1; i--)
                {
                    float spread = i * 3.0f;
                    float yOff = 2.0f + i * 1.5f;
                    int alpha = (int)((6 + (6 - i) * 5.0f) * strength);
                    RectangleF s = new RectangleF(r.X - spread, r.Y - spread + yOff, r.Width + spread * 2f, r.Height + spread * 2f);
                    using (GraphicsPath sp = RoundRect(s, radius + spread))
                    using (SolidBrush sb = new SolidBrush(Color.FromArgb(Clamp(alpha, 0, 255), 0, 0, 0)))
                    {
                        g.FillPath(sb, sp);
                    }
                }
            }
            g.Restore(st);
        }
    }

    internal static class MemoryOptimizer
    {
        private static int _lastTrimTick;

        /// <summary>
        /// Releases unused managed heap pages and asks Windows to evict clean/idle pages
        /// from the working set. Call ONLY on rare idle transitions (startup settle,
        /// drag end, window close) — never during active animations.
        /// </summary>
        public static void TrimIdle(bool force)
        {
            try
            {
                int now = Environment.TickCount;
                if (!force && unchecked(now - _lastTrimTick) < 1200) return;
                _lastTrimTick = now;

                GC.Collect(GC.MaxGeneration, force ? GCCollectionMode.Forced : GCCollectionMode.Optimized, false);
                if (force)
                {
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false);
                }

                Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        }
    }

    /// <summary>
    /// High-speed blurred screen backdrop atlas.
    /// Captures the virtual desktop (all monitors) ONCE at drag-start into a transient
    /// Win32 DIB section, downscales in 8-row strips (~116 KB — zero LOH allocations!),
    /// blurs to a tiny 1/8th-resolution bitmap (~0.42 MiB), and frees the raw capture immediately.
    /// </summary>
    internal sealed class BackdropCapture : IDisposable
    {
        private const int AtlasScale = 8;
        private readonly float _saturation;
        private readonly ImageAttributes _attrTile;

        private Bitmap _blurredAtlas;
        private IntPtr _atlasDc = IntPtr.Zero;
        private IntPtr _hAtlasBmp = IntPtr.Zero;
        private IntPtr _oldAtlasBmp = IntPtr.Zero;
        private IntPtr _atlasBits = IntPtr.Zero;
        private Rectangle _atlasScreenBounds;
        private byte[] _bufA;
        private byte[] _bufB;
        private int _atlasW;
        private int _atlasH;

        private Bitmap _smallSingle;
        private Rectangle _singleScreenBounds;
        private Bitmap _prevSingle;
        private Rectangle _prevSingleBounds;
        private byte[] _lastSinglePixels;
        private float _singleFadeT = 1f;
        private readonly ImageAttributes _attrColor;
        private readonly ImageAttributes _attrFade;
        private readonly ColorMatrix _fadeMatrix = new ColorMatrix();

        public BackdropCapture(float saturation)
        {
            _saturation = saturation;

            _attrTile = new ImageAttributes();
            _attrTile.SetWrapMode(WrapMode.TileFlipXY);

            _attrColor = new ImageAttributes();
            _attrColor.SetWrapMode(WrapMode.TileFlipXY);
            _attrColor.SetColorMatrix(CreateVibrancyMatrix(saturation));

            _attrFade = new ImageAttributes();
            _attrFade.SetWrapMode(WrapMode.TileFlipXY);
        }

        public float Saturation { get { return _saturation; } }
        public bool IsFading { get { return _singleFadeT < 0.995f && _prevSingle != null; } }
        public bool HasAtlas { get { return _blurredAtlas != null; } }
        public bool HasSingle { get { return _smallSingle != null; } }
        public bool HasImage { get { return _blurredAtlas != null || _smallSingle != null; } }
        public Bitmap AtlasBitmap { get { return _blurredAtlas; } }
        public Rectangle AtlasScreenBounds { get { return _atlasScreenBounds; } }
        public Bitmap SingleBitmap { get { return _smallSingle; } }
        public ImageAttributes TileAttributes { get { return _attrTile; } }

        private static ColorMatrix CreateVibrancyMatrix(float s)
        {
            const float lr = 0.2126f;
            const float lg = 0.7152f;
            const float lb = 0.0722f;
            float sr = (1f - s) * lr;
            float sg = (1f - s) * lg;
            float sb = (1f - s) * lb;

            return new ColorMatrix(new float[][]
            {
                new float[] { sr + s, sr, sr, 0, 0 },
                new float[] { sg, sg + s, sg, 0, 0 },
                new float[] { sb, sb, sb + s, 0, 0 },
                new float[] { 0, 0, 0, 1, 0 },
                new float[] { 0, 0, 0, 0, 1 }
            });
        }

        private static void Ensure(ref Bitmap bmp, int w, int h, PixelFormat fmt)
        {
            if (bmp != null && bmp.Width == w && bmp.Height == h) return;
            if (bmp != null) bmp.Dispose();
            bmp = new Bitmap(w, h, fmt);
        }

        /// <summary>
        /// Captures the entire virtual screen (all monitors) once into a transient DIB section
        /// and produces a silky 1/8th-resolution blurred atlas (~0.42 MiB) using an 8-row strip
        /// buffer (~116 KB — zero Large Object Heap allocations!). Raw capture is freed immediately.
        /// </summary>
        public bool CaptureAtlas()
        {
            Rectangle vs = SystemInformation.VirtualScreen;
            if (vs.Width < 16 || vs.Height < 16) return false;

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            IntPtr bits = IntPtr.Zero;

            try
            {
                screenDc = Native.GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return false;
                memDc = Native.CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return false;

                Native.BITMAPINFO bmi = new Native.BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = vs.Width;
                bmi.bmiHeader.biHeight = -vs.Height; // top-down DIB
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0; // BI_RGB

                hBmp = Native.CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return false;
                oldBmp = Native.SelectObject(memDc, hBmp);

                if (!Native.BitBlt(memDc, 0, 0, vs.Width, vs.Height, screenDc, vs.X, vs.Y, Native.SRCCOPY))
                {
                    return false;
                }

                int aw = Math.Max(8, vs.Width / AtlasScale);
                int ah = Math.Max(8, vs.Height / AtlasScale);

                if (_blurredAtlas == null || _atlasW != aw || _atlasH != ah)
                {
                    ReleaseAtlas();
                    IntPtr aSdc = Native.GetDC(IntPtr.Zero);
                    try
                    {
                        _atlasDc = Native.CreateCompatibleDC(aSdc);
                        Native.BITMAPINFO abmi = new Native.BITMAPINFO();
                        abmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                        abmi.bmiHeader.biWidth = aw;
                        abmi.bmiHeader.biHeight = -ah;
                        abmi.bmiHeader.biPlanes = 1;
                        abmi.bmiHeader.biBitCount = 32;
                        abmi.bmiHeader.biCompression = 0;
                        _hAtlasBmp = Native.CreateDIBSection(aSdc, ref abmi, 0, out _atlasBits, IntPtr.Zero, 0);
                        _oldAtlasBmp = Native.SelectObject(_atlasDc, _hAtlasBmp);
                        _blurredAtlas = new Bitmap(aw, ah, aw * 4, PixelFormat.Format32bppPArgb, _atlasBits);
                    }
                    finally
                    {
                        Native.ReleaseDC(IntPtr.Zero, aSdc);
                    }
                    _atlasW = aw;
                    _atlasH = ah;
                    _bufA = new byte[aw * ah * 4];
                    _bufB = new byte[aw * ah * 4];
                }

                // Read only 8 rows at a time (~116 KB on 3640px wide!) instead of a 27 MB LOH array
                int rawStride = vs.Width * 4;
                int stripRows = AtlasScale;
                byte[] strip = new byte[rawStride * stripRows];
                int maxX = vs.Width - 1;
                int maxY = vs.Height - 1;
                byte[] dst = _bufA;
                int di = 0;

                for (int ay = 0; ay < ah; ay++)
                {
                    int baseY = ay * AtlasScale;
                    int rowsToCopy = Math.Min(stripRows, vs.Height - baseY);
                    IntPtr rowPtr = new IntPtr(bits.ToInt64() + (long)baseY * rawStride);
                    Marshal.Copy(rowPtr, strip, 0, rowsToCopy * rawStride);

                    for (int ax = 0; ax < aw; ax++)
                    {
                        int baseX = ax * AtlasScale;
                        int sb = 0, sg = 0, sr = 0;

                        // 4x4 grid inside each 8x8 cell (16 samples -> shift right by 4)
                        for (int oy = 1; oy < AtlasScale; oy += 2)
                        {
                            int ly = (baseY + oy > maxY) ? (rowsToCopy - 1) : oy;
                            if (ly >= rowsToCopy) ly = rowsToCopy - 1;
                            int rowOff = ly * rawStride;
                            for (int ox = 1; ox < AtlasScale; ox += 2)
                            {
                                int sx = baseX + ox;
                                if (sx > maxX) sx = maxX;
                                int si = rowOff + sx * 4;
                                sb += strip[si];
                                sg += strip[si + 1];
                                sr += strip[si + 2];
                            }
                        }

                        dst[di++] = (byte)(sb >> 4);
                        dst[di++] = (byte)(sg >> 4);
                        dst[di++] = (byte)(sr >> 4);
                        dst[di++] = 255;
                    }
                }

                // 2-pass separable box blur (radius 2 => creamy frosted bokeh at ~2ms!)
                BoxBlurHorizontal(_bufA, _bufB, aw, ah, 2);
                BoxBlurVertical(_bufB, _bufA, aw, ah, 2);
                BoxBlurHorizontal(_bufA, _bufB, aw, ah, 2);
                BoxBlurVertical(_bufB, _bufA, aw, ah, 2);

                // Subtle saturation vibrancy boost in-place (zero brightness haze!)
                if (Math.Abs(_saturation - 1f) > 0.02f)
                {
                    float s = _saturation;
                    int total = aw * ah * 4;
                    for (int i = 0; i < total; i += 4)
                    {
                        float b = _bufA[i];
                        float g = _bufA[i + 1];
                        float r = _bufA[i + 2];
                        float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;

                        int nr = (int)(l + (r - l) * s);
                        int ng = (int)(l + (g - l) * s);
                        int nb = (int)(l + (b - l) * s);

                        _bufA[i] = (byte)(nb < 0 ? 0 : (nb > 255 ? 255 : nb));
                        _bufA[i + 1] = (byte)(ng < 0 ? 0 : (ng > 255 ? 255 : ng));
                        _bufA[i + 2] = (byte)(nr < 0 ? 0 : (nr > 255 ? 255 : nr));
                    }
                }

                if (_atlasBits != IntPtr.Zero)
                {
                    Marshal.Copy(_bufA, 0, _atlasBits, aw * ah * 4);
                }

                _atlasScreenBounds = vs;
                // Invalidate single-rect snapshot so newly sampled atlas takes priority while dragging
                if (_smallSingle != null)
                {
                    _smallSingle.Dispose();
                    _smallSingle = null;
                }

                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (memDc != IntPtr.Zero && oldBmp != IntPtr.Zero) Native.SelectObject(memDc, oldBmp);
                if (hBmp != IntPtr.Zero) Native.DeleteObject(hBmp);
                if (memDc != IntPtr.Zero) Native.DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int radius)
        {
            int diam = radius * 2 + 1;
            int stride = w * 4;

            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                int sb = 0, sg = 0, sr = 0;

                // Prime accumulator
                for (int k = -radius; k <= radius; k++)
                {
                    int x = k < 0 ? 0 : (k >= w ? w - 1 : k);
                    int idx = row + x * 4;
                    sb += src[idx];
                    sg += src[idx + 1];
                    sr += src[idx + 2];
                }

                for (int x = 0; x < w; x++)
                {
                    int outIdx = row + x * 4;
                    dst[outIdx] = (byte)(sb / diam);
                    dst[outIdx + 1] = (byte)(sg / diam);
                    dst[outIdx + 2] = (byte)(sr / diam);
                    dst[outIdx + 3] = 255;

                    int xRem = x - radius;
                    if (xRem < 0) xRem = 0;
                    int xAdd = x + radius + 1;
                    if (xAdd >= w) xAdd = w - 1;

                    int remIdx = row + xRem * 4;
                    int addIdx = row + xAdd * 4;
                    sb += src[addIdx] - src[remIdx];
                    sg += src[addIdx + 1] - src[remIdx + 1];
                    sr += src[addIdx + 2] - src[remIdx + 2];
                }
            }
        }

        private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int radius)
        {
            int diam = radius * 2 + 1;
            int stride = w * 4;

            for (int x = 0; x < w; x++)
            {
                int col = x * 4;
                int sb = 0, sg = 0, sr = 0;

                for (int k = -radius; k <= radius; k++)
                {
                    int y = k < 0 ? 0 : (k >= h ? h - 1 : k);
                    int idx = y * stride + col;
                    sb += src[idx];
                    sg += src[idx + 1];
                    sr += src[idx + 2];
                }

                for (int y = 0; y < h; y++)
                {
                    int outIdx = y * stride + col;
                    dst[outIdx] = (byte)(sb / diam);
                    dst[outIdx + 1] = (byte)(sg / diam);
                    dst[outIdx + 2] = (byte)(sr / diam);
                    dst[outIdx + 3] = 255;

                    int yRem = y - radius;
                    if (yRem < 0) yRem = 0;
                    int yAdd = y + radius + 1;
                    if (yAdd >= h) yAdd = h - 1;

                    int remIdx = yRem * stride + col;
                    int addIdx = yAdd * stride + col;
                    sb += src[addIdx] - src[remIdx];
                    sg += src[addIdx + 1] - src[remIdx + 1];
                    sr += src[addIdx + 2] - src[remIdx + 2];
                }
            }
        }

        /// <summary>
        /// Computes a padded virtual-screen patch around cardScreenRect aligned to the 1/8th atlas grid
        /// so live background changes (videos, animated wallpapers, window updates) can be patched
        /// seamlessly into _atlasBits while dragging at 240 Hz!
        /// </summary>
        public bool ComputeAtlasPatchRegion(
            Rectangle cardScreenRect,
            out Rectangle captureScreenRect,
            out int patchAx, out int patchAy, out int patchW, out int patchH,
            out int trimLeft, out int trimTop, out int trimRight, out int trimBottom)
        {
            captureScreenRect = Rectangle.Empty;
            patchAx = patchAy = patchW = patchH = 0;
            trimLeft = trimTop = trimRight = trimBottom = 0;

            if (_atlasBits == IntPtr.Zero || _atlasW < 4 || _atlasH < 4) return false;

            const int PadCells = 16; // +128 px around the card in every direction
            const int Apron = 4;     // trim clamped outer blur border on interior seams

            int cx0 = (int)Math.Floor((cardScreenRect.X - _atlasScreenBounds.X) / (float)AtlasScale);
            int cy0 = (int)Math.Floor((cardScreenRect.Y - _atlasScreenBounds.Y) / (float)AtlasScale);
            int cx1 = (int)Math.Ceiling((cardScreenRect.Right - _atlasScreenBounds.X) / (float)AtlasScale);
            int cy1 = (int)Math.Ceiling((cardScreenRect.Bottom - _atlasScreenBounds.Y) / (float)AtlasScale);

            patchAx = Math.Max(0, Math.Min(_atlasW - 1, cx0 - PadCells));
            patchAy = Math.Max(0, Math.Min(_atlasH - 1, cy0 - PadCells));
            int ax1 = Math.Max(patchAx + 1, Math.Min(_atlasW, cx1 + PadCells));
            int ay1 = Math.Max(patchAy + 1, Math.Min(_atlasH, cy1 + PadCells));
            patchW = ax1 - patchAx;
            patchH = ay1 - patchAy;
            if (patchW < 4 || patchH < 4) return false;

            if (patchW > Apron * 2 + 2)
            {
                trimLeft = (patchAx > 0) ? Apron : 0;
                trimRight = (ax1 < _atlasW) ? Apron : 0;
            }
            if (patchH > Apron * 2 + 2)
            {
                trimTop = (patchAy > 0) ? Apron : 0;
                trimBottom = (ay1 < _atlasH) ? Apron : 0;
            }

            int sx = _atlasScreenBounds.X + patchAx * AtlasScale;
            int sy = _atlasScreenBounds.Y + patchAy * AtlasScale;
            int swPx = Math.Min(_atlasScreenBounds.Right - sx, patchW * AtlasScale);
            int shPx = Math.Min(_atlasScreenBounds.Bottom - sy, patchH * AtlasScale);
            if (swPx < 8 || shPx < 8) return false;

            captureScreenRect = new Rectangle(sx, sy, swPx, shPx);
            return true;
        }

        /// <summary>
        /// Thread-safe, zero-LOH capture and 2-pass blur of a local live screen patch aligned to AtlasScale.
        /// Runs off the UI thread (~5 ms) so 240 Hz dragging never stalls.
        /// </summary>
        public static byte[] CaptureAtlasPatchBytes(Rectangle r, int patchW, int patchH, float saturation)
        {
            if (r.Width < 8 || r.Height < 8 || patchW < 2 || patchH < 2) return null;

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            IntPtr bits = IntPtr.Zero;

            try
            {
                screenDc = Native.GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return null;
                memDc = Native.CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;

                Native.BITMAPINFO bmi = new Native.BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = r.Width;
                bmi.bmiHeader.biHeight = -r.Height;
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                hBmp = Native.CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return null;
                oldBmp = Native.SelectObject(memDc, hBmp);

                if (!Native.BitBlt(memDc, 0, 0, r.Width, r.Height, screenDc, r.X, r.Y, Native.SRCCOPY))
                {
                    return null;
                }

                int rawStride = r.Width * 4;
                byte[] rowBuf = new byte[rawStride];
                int[] accB = new int[patchW];
                int[] accG = new int[patchW];
                int[] accR = new int[patchW];
                int[] sampleX = new int[patchW * 4];
                int maxX = r.Width - 1;
                int maxY = r.Height - 1;

                for (int ax = 0; ax < patchW; ax++)
                {
                    int baseX = ax * AtlasScale;
                    for (int ox = 0; ox < 4; ox++)
                    {
                        int sx = baseX + 1 + ox * 2;
                        if (sx > maxX) sx = maxX;
                        sampleX[ax * 4 + ox] = sx * 4;
                    }
                }

                byte[] bufA = new byte[patchW * patchH * 4];
                byte[] bufB = new byte[patchW * patchH * 4];
                int di = 0;

                for (int ay = 0; ay < patchH; ay++)
                {
                    Array.Clear(accB, 0, patchW);
                    Array.Clear(accG, 0, patchW);
                    Array.Clear(accR, 0, patchW);
                    int baseY = ay * AtlasScale;

                    for (int oy = 0; oy < 4; oy++)
                    {
                        int sy = baseY + 1 + oy * 2;
                        if (sy > maxY) sy = maxY;
                        IntPtr rowPtr = new IntPtr(bits.ToInt64() + (long)sy * rawStride);
                        Marshal.Copy(rowPtr, rowBuf, 0, rawStride);

                        for (int ax = 0; ax < patchW; ax++)
                        {
                            int bi = ax * 4;
                            int i0 = sampleX[bi];
                            int i1 = sampleX[bi + 1];
                            int i2 = sampleX[bi + 2];
                            int i3 = sampleX[bi + 3];
                            accB[ax] += rowBuf[i0] + rowBuf[i1] + rowBuf[i2] + rowBuf[i3];
                            accG[ax] += rowBuf[i0 + 1] + rowBuf[i1 + 1] + rowBuf[i2 + 1] + rowBuf[i3 + 1];
                            accR[ax] += rowBuf[i0 + 2] + rowBuf[i1 + 2] + rowBuf[i2 + 2] + rowBuf[i3 + 2];
                        }
                    }

                    for (int ax = 0; ax < patchW; ax++)
                    {
                        bufA[di++] = (byte)(accB[ax] >> 4);
                        bufA[di++] = (byte)(accG[ax] >> 4);
                        bufA[di++] = (byte)(accR[ax] >> 4);
                        bufA[di++] = 255;
                    }
                }

                BoxBlurHorizontal(bufA, bufB, patchW, patchH, 2);
                BoxBlurVertical(bufB, bufA, patchW, patchH, 2);
                BoxBlurHorizontal(bufA, bufB, patchW, patchH, 2);
                BoxBlurVertical(bufB, bufA, patchW, patchH, 2);

                if (Math.Abs(saturation - 1f) > 0.02f)
                {
                    int total = patchW * patchH * 4;
                    for (int i = 0; i < total; i += 4)
                    {
                        float b = bufA[i];
                        float g = bufA[i + 1];
                        float rv = bufA[i + 2];
                        float l = 0.2126f * rv + 0.7152f * g + 0.0722f * b;

                        int nr = (int)(l + (rv - l) * saturation);
                        int ng = (int)(l + (g - l) * saturation);
                        int nb = (int)(l + (b - l) * saturation);

                        bufA[i] = (byte)(nb < 0 ? 0 : (nb > 255 ? 255 : nb));
                        bufA[i + 1] = (byte)(ng < 0 ? 0 : (ng > 255 ? 255 : ng));
                        bufA[i + 2] = (byte)(nr < 0 ? 0 : (nr > 255 ? 255 : nr));
                        bufA[i + 3] = 255;
                    }
                }

                return bufA;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (memDc != IntPtr.Zero && oldBmp != IntPtr.Zero) Native.SelectObject(memDc, oldBmp);
                if (hBmp != IntPtr.Zero) Native.DeleteObject(hBmp);
                if (memDc != IntPtr.Zero) Native.DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>
        /// Stamps the clean interior of a freshly captured live patch directly into _atlasBits on the UI thread.
        /// Returns true if any atlas pixel changed noticeably.
        /// </summary>
        public bool ApplyAtlasPatchBytes(
            byte[] patchBytes,
            int patchAx, int patchAy, int patchW, int patchH,
            int trimLeft, int trimTop, int trimRight, int trimBottom)
        {
            if (_atlasBits == IntPtr.Zero || _bufA == null || patchBytes == null) return false;
            if (patchAx < 0 || patchAy < 0 || patchAx + patchW > _atlasW || patchAy + patchH > _atlasH) return false;
            if (patchBytes.Length < patchW * patchH * 4) return false;

            int x0 = trimLeft;
            int y0 = trimTop;
            int x1 = patchW - trimRight;
            int y1 = patchH - trimBottom;
            int copyW = x1 - x0;
            if (copyW <= 0 || y1 <= y0) return false;

            int copyBytes = copyW * 4;
            int srcStride = patchW * 4;
            int dstStride = _atlasW * 4;
            bool changed = false;

            for (int y = y0; y < y1; y++)
            {
                int srcOff = y * srcStride + x0 * 4;
                int dstRow = (patchAy + y) * dstStride + (patchAx + x0) * 4;
                if (!changed)
                {
                    for (int k = 0; k < copyBytes; k += 4)
                    {
                        int db = patchBytes[srcOff + k] - _bufA[dstRow + k]; if (db < 0) db = -db;
                        int dg = patchBytes[srcOff + k + 1] - _bufA[dstRow + k + 1]; if (dg < 0) dg = -dg;
                        int dr = patchBytes[srcOff + k + 2] - _bufA[dstRow + k + 2]; if (dr < 0) dr = -dr;
                        if (db > 2 || dg > 2 || dr > 2) { changed = true; break; }
                    }
                }
                Buffer.BlockCopy(patchBytes, srcOff, _bufA, dstRow, copyBytes);
                Marshal.Copy(patchBytes, srcOff, new IntPtr(_atlasBits.ToInt64() + dstRow), copyBytes);
            }

            return changed;
        }

        /// <summary>
        /// Thread-safe, zero-LOH capture of a single screen rectangle into a tiny 1/8th-scale
        /// 2-pass blurred thumbnail (~2–4 KB). Safe to run on a background ThreadPool worker.
        /// </summary>
        public static Bitmap CaptureBlurredThumbnail(Rectangle r, float saturation, out byte[] rawPixels)
        {
            rawPixels = null;
            if (r.Width < 8 || r.Height < 8) return null;

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBmp = IntPtr.Zero;
            IntPtr oldBmp = IntPtr.Zero;
            IntPtr bits = IntPtr.Zero;

            try
            {
                screenDc = Native.GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) return null;
                memDc = Native.CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) return null;

                Native.BITMAPINFO bmi = new Native.BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = r.Width;
                bmi.bmiHeader.biHeight = -r.Height; // top-down DIB
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0;

                hBmp = Native.CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hBmp == IntPtr.Zero || bits == IntPtr.Zero) return null;
                oldBmp = Native.SelectObject(memDc, hBmp);

                if (!Native.BitBlt(memDc, 0, 0, r.Width, r.Height, screenDc, r.X, r.Y, Native.SRCCOPY))
                {
                    return null;
                }

                int sw = Math.Max(12, Math.Min(r.Width, r.Width / AtlasScale));
                int sh = Math.Max(8, Math.Min(r.Height, r.Height / AtlasScale));
                int rawStride = r.Width * 4;
                byte[] rowBuf = new byte[rawStride];
                int[] accB = new int[sw];
                int[] accG = new int[sw];
                int[] accR = new int[sw];
                int[] sampleX = new int[sw * 4];

                float stepX = r.Width / (float)sw;
                float stepY = r.Height / (float)sh;
                int maxX = r.Width - 1;
                int maxY = r.Height - 1;

                for (int ax = 0; ax < sw; ax++)
                {
                    float x0 = ax * stepX;
                    for (int ox = 0; ox < 4; ox++)
                    {
                        int sx = (int)(x0 + (ox + 0.5f) * 0.25f * stepX);
                        if (sx > maxX) sx = maxX;
                        sampleX[ax * 4 + ox] = sx * 4;
                    }
                }

                byte[] bufA = new byte[sw * sh * 4];
                byte[] bufB = new byte[sw * sh * 4];
                int di = 0;

                for (int ay = 0; ay < sh; ay++)
                {
                    Array.Clear(accB, 0, sw);
                    Array.Clear(accG, 0, sw);
                    Array.Clear(accR, 0, sw);
                    float y0 = ay * stepY;

                    for (int oy = 0; oy < 4; oy++)
                    {
                        int sy = (int)(y0 + (oy + 0.5f) * 0.25f * stepY);
                        if (sy > maxY) sy = maxY;
                        IntPtr rowPtr = new IntPtr(bits.ToInt64() + (long)sy * rawStride);
                        Marshal.Copy(rowPtr, rowBuf, 0, rawStride);

                        for (int ax = 0; ax < sw; ax++)
                        {
                            int baseIx = ax * 4;
                            int i0 = sampleX[baseIx];
                            int i1 = sampleX[baseIx + 1];
                            int i2 = sampleX[baseIx + 2];
                            int i3 = sampleX[baseIx + 3];
                            accB[ax] += rowBuf[i0] + rowBuf[i1] + rowBuf[i2] + rowBuf[i3];
                            accG[ax] += rowBuf[i0 + 1] + rowBuf[i1 + 1] + rowBuf[i2 + 1] + rowBuf[i3 + 1];
                            accR[ax] += rowBuf[i0 + 2] + rowBuf[i1 + 2] + rowBuf[i2 + 2] + rowBuf[i3 + 2];
                        }
                    }

                    for (int ax = 0; ax < sw; ax++)
                    {
                        bufA[di++] = (byte)(accB[ax] >> 4);
                        bufA[di++] = (byte)(accG[ax] >> 4);
                        bufA[di++] = (byte)(accR[ax] >> 4);
                        bufA[di++] = 255;
                    }
                }

                // 2-pass separable box blur (identical creamy frosted bokeh to live dragging!)
                BoxBlurHorizontal(bufA, bufB, sw, sh, 2);
                BoxBlurVertical(bufB, bufA, sw, sh, 2);
                BoxBlurHorizontal(bufA, bufB, sw, sh, 2);
                BoxBlurVertical(bufB, bufA, sw, sh, 2);

                if (Math.Abs(saturation - 1f) > 0.02f)
                {
                    int total = sw * sh * 4;
                    for (int i = 0; i < total; i += 4)
                    {
                        float b = bufA[i];
                        float g = bufA[i + 1];
                        float rv = bufA[i + 2];
                        float l = 0.2126f * rv + 0.7152f * g + 0.0722f * b;

                        int nr = (int)(l + (rv - l) * saturation);
                        int ng = (int)(l + (g - l) * saturation);
                        int nb = (int)(l + (b - l) * saturation);

                        bufA[i] = (byte)(nb < 0 ? 0 : (nb > 255 ? 255 : nb));
                        bufA[i + 1] = (byte)(ng < 0 ? 0 : (ng > 255 ? 255 : ng));
                        bufA[i + 2] = (byte)(nr < 0 ? 0 : (nr > 255 ? 255 : nr));
                        bufA[i + 3] = 255;
                    }
                }

                Bitmap thumb = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb);
                BitmapData bd = thumb.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    int dstStride = Math.Abs(bd.Stride);
                    int srcStride = sw * 4;
                    if (dstStride == srcStride)
                    {
                        Marshal.Copy(bufA, 0, bd.Scan0, bufA.Length);
                    }
                    else
                    {
                        for (int y = 0; y < sh; y++)
                        {
                            Marshal.Copy(bufA, y * srcStride, new IntPtr(bd.Scan0.ToInt64() + (long)y * dstStride), srcStride);
                        }
                    }
                }
                finally
                {
                    thumb.UnlockBits(bd);
                }

                rawPixels = bufA;
                return thumb;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (memDc != IntPtr.Zero && oldBmp != IntPtr.Zero) Native.SelectObject(memDc, oldBmp);
                if (hBmp != IntPtr.Zero) Native.DeleteObject(hBmp);
                if (memDc != IntPtr.Zero) Native.DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>
        /// Commits a freshly captured blurred thumbnail on the UI thread.
        /// Returns false (disposing nextThumb) when the backdrop is effectively unchanged,
        /// avoiding redundant overlay repaints; otherwise begins a silky ~140 ms cross-fade.
        /// </summary>
        public bool CommitCapturedSingle(Bitmap nextThumb, byte[] nextPixels, Rectangle screenRect)
        {
            if (nextThumb == null) return false;

            bool sameBounds =
                Math.Abs(screenRect.X - _singleScreenBounds.X) <= 2 &&
                Math.Abs(screenRect.Y - _singleScreenBounds.Y) <= 2 &&
                Math.Abs(screenRect.Width - _singleScreenBounds.Width) <= 2 &&
                Math.Abs(screenRect.Height - _singleScreenBounds.Height) <= 2;

            if (sameBounds && _smallSingle != null && _lastSinglePixels != null &&
                nextPixels != null && _lastSinglePixels.Length == nextPixels.Length)
            {
                int maxDiff = 0;
                long sumDiff = 0;
                int len = nextPixels.Length;
                for (int i = 0; i < len; i += 4)
                {
                    int db = nextPixels[i] - _lastSinglePixels[i]; if (db < 0) db = -db;
                    int dg = nextPixels[i + 1] - _lastSinglePixels[i + 1]; if (dg < 0) dg = -dg;
                    int dr = nextPixels[i + 2] - _lastSinglePixels[i + 2]; if (dr < 0) dr = -dr;
                    if (db > maxDiff) maxDiff = db;
                    if (dg > maxDiff) maxDiff = dg;
                    if (dr > maxDiff) maxDiff = dr;
                    sumDiff += db + dg + dr;
                }
                float avgDiff = sumDiff / (float)Math.Max(1, (len / 4) * 3);
                if (maxDiff <= 3 && avgDiff < 1.0f)
                {
                    nextThumb.Dispose();
                    return false;
                }
            }

            if (_prevSingle != null) { _prevSingle.Dispose(); _prevSingle = null; }
            if (_smallSingle != null)
            {
                _prevSingle = _smallSingle;
                _prevSingleBounds = _singleScreenBounds;
                _singleFadeT = 0f;
            }
            else
            {
                _singleFadeT = 1f;
            }

            _smallSingle = nextThumb;
            _singleScreenBounds = screenRect;
            _lastSinglePixels = nextPixels;
            return true;
        }

        public void StepFade(float dt)
        {
            if (_singleFadeT >= 1f) return;
            _singleFadeT = Math.Min(1f, _singleFadeT + dt * 15.0f);
            if (_singleFadeT >= 1f && _prevSingle != null)
            {
                _prevSingle.Dispose();
                _prevSingle = null;
            }
        }

        /// <summary>
        /// Fast single-rectangle capture when stationary. Uses zero-LOH native DIB capture
        /// and 2-pass blur matching the live drag atlas.
        /// </summary>
        public bool CaptureSingle(Rectangle r)
        {
            if (r.Width < 8 || r.Height < 8) return false;
            byte[] px;
            Bitmap thumb = CaptureBlurredThumbnail(r, _saturation, out px);
            if (thumb == null) return false;

            if (_prevSingle != null) { _prevSingle.Dispose(); _prevSingle = null; }
            if (_smallSingle != null) _smallSingle.Dispose();
            _smallSingle = thumb;
            _singleScreenBounds = r;
            _lastSinglePixels = px;
            _singleFadeT = 1f;
            return true;
        }

        private static void ForceOpaqueAlpha(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            try
            {
                int bytes = Math.Abs(bd.Stride) * h;
                byte[] buf = new byte[bytes];
                Marshal.Copy(bd.Scan0, buf, 0, bytes);
                int stride = Math.Abs(bd.Stride);
                for (int y = 0; y < h; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < w; x++)
                    {
                        buf[row + x * 4 + 3] = 255;
                    }
                }
                Marshal.Copy(buf, 0, bd.Scan0, bytes);
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
        }

        public bool CaptureAtlasExcluding(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return CaptureAtlas();
            bool excluded = Native.TrySetCaptureExcluded(hwnd, true);
            try
            {
                if (excluded)
                {
                    try { Native.DwmFlush(); Native.DwmFlush(); } catch { }
                }
                return CaptureAtlas();
            }
            finally
            {
                if (excluded) Native.TrySetCaptureExcluded(hwnd, false);
            }
        }

        public bool CaptureSingleExcluding(IntPtr hwnd, Rectangle r)
        {
            if (hwnd == IntPtr.Zero) return CaptureSingle(r);
            bool excluded = Native.TrySetCaptureExcluded(hwnd, true);
            try
            {
                return CaptureSingle(r);
            }
            finally
            {
                if (excluded) Native.TrySetCaptureExcluded(hwnd, false);
            }
        }

        public bool BakeSingleFromAtlas(Rectangle screenRect)
        {
            if (_blurredAtlas == null || screenRect.Width < 8 || screenRect.Height < 8) return false;

            int sw = Math.Max(12, Math.Min(screenRect.Width, screenRect.Width / 8));
            int sh = Math.Max(8, Math.Min(screenRect.Height, screenRect.Height / 8));
            Ensure(ref _smallSingle, sw, sh, PixelFormat.Format32bppPArgb);

            float sx = (screenRect.X - _atlasScreenBounds.X) / (float)AtlasScale;
            float sy = (screenRect.Y - _atlasScreenBounds.Y) / (float)AtlasScale;
            float rw = screenRect.Width / (float)AtlasScale;
            float rh = screenRect.Height / (float)AtlasScale;
            if (sx < 0f) sx = 0f;
            if (sy < 0f) sy = 0f;
            if (sx + rw > _atlasW) rw = _atlasW - sx;
            if (sy + rh > _atlasH) rh = _atlasH - sy;
            if (rw < 1f) rw = 1f;
            if (rh < 1f) rh = 1f;

            using (Graphics g = Graphics.FromImage(_smallSingle))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(_blurredAtlas, new RectangleF(0, 0, sw, sh), new RectangleF(sx, sy, rw, rh), GraphicsUnit.Pixel);
            }

            if (_prevSingle != null) { _prevSingle.Dispose(); _prevSingle = null; }
            _singleFadeT = 1f;
            _lastSinglePixels = null;
            _singleScreenBounds = screenRect;
            return true;
        }

        public void ReleaseAtlas()
        {
            if (_blurredAtlas != null)
            {
                _blurredAtlas.Dispose();
                _blurredAtlas = null;
            }
            if (_atlasDc != IntPtr.Zero)
            {
                if (_oldAtlasBmp != IntPtr.Zero) { Native.SelectObject(_atlasDc, _oldAtlasBmp); _oldAtlasBmp = IntPtr.Zero; }
                if (_hAtlasBmp != IntPtr.Zero) { Native.DeleteObject(_hAtlasBmp); _hAtlasBmp = IntPtr.Zero; }
                Native.DeleteDC(_atlasDc);
                _atlasDc = IntPtr.Zero;
            }
            _atlasBits = IntPtr.Zero;
            _bufA = null;
            _bufB = null;
            _atlasW = 0;
            _atlasH = 0;
        }

        public void ReleaseAll()
        {
            ReleaseAtlas();
            if (_prevSingle != null)
            {
                _prevSingle.Dispose();
                _prevSingle = null;
            }
            if (_smallSingle != null)
            {
                _smallSingle.Dispose();
                _smallSingle = null;
            }
            _lastSinglePixels = null;
            _singleFadeT = 1f;
        }

        private static void DrawSingleBitmap(Graphics g, Bitmap bmp, Rectangle srcBounds, RectangleF destRect, Rectangle screenRect, ImageAttributes attrs)
        {
            float sx = (screenRect.X - srcBounds.X) * (bmp.Width / (float)Math.Max(1, srcBounds.Width));
            float sy = (screenRect.Y - srcBounds.Y) * (bmp.Height / (float)Math.Max(1, srcBounds.Height));
            float sw = screenRect.Width * (bmp.Width / (float)Math.Max(1, srcBounds.Width));
            float sh = screenRect.Height * (bmp.Height / (float)Math.Max(1, srcBounds.Height));
            if (sx < 0f) sx = 0f;
            if (sy < 0f) sy = 0f;
            if (sx + sw > bmp.Width) sw = bmp.Width - sx;
            if (sy + sh > bmp.Height) sh = bmp.Height - sy;
            if (sw < 1f) sw = 1f;
            if (sh < 1f) sh = 1f;

            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(bmp, Rectangle.Round(destRect), sx, sy, sw, sh, GraphicsUnit.Pixel, attrs);
        }

        /// <summary>
        /// Draws the live blurred backdrop for screenRect into logical destRect.
        /// Prefers the instant virtual-screen atlas (smooth live drag!) when available.
        /// </summary>
        public bool DrawForScreenRect(Graphics g, RectangleF destRect, Rectangle screenRect, bool preferAtlas)
        {
            if (preferAtlas && _blurredAtlas != null)
            {
                DrawFromAtlas(g, destRect, screenRect);
                return true;
            }

            if (_smallSingle != null)
            {
                if (_singleFadeT < 0.995f && _prevSingle != null)
                {
                    DrawSingleBitmap(g, _prevSingle, _prevSingleBounds, destRect, screenRect, _attrTile);
                    _fadeMatrix.Matrix33 = Gfx.EaseOutCubic(_singleFadeT);
                    _attrFade.SetColorMatrix(_fadeMatrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    DrawSingleBitmap(g, _smallSingle, _singleScreenBounds, destRect, screenRect, _attrFade);
                }
                else
                {
                    DrawSingleBitmap(g, _smallSingle, _singleScreenBounds, destRect, screenRect, _attrTile);
                }
                return true;
            }

            if (_blurredAtlas != null)
            {
                DrawFromAtlas(g, destRect, screenRect);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Native GDI StretchBlt from the pre-blurred 1/8th DIB atlas (~0.3 ms — zero GDI+ stalls!).
        /// </summary>
        public bool BlitAtlasGdi(IntPtr dstDc, Rectangle dstPx, Rectangle screenRect)
        {
            if (_atlasDc == IntPtr.Zero || _atlasW < 2 || _atlasH < 2) return false;
            int sx = (int)Math.Floor((screenRect.X - _atlasScreenBounds.X) / (float)AtlasScale);
            int sy = (int)Math.Floor((screenRect.Y - _atlasScreenBounds.Y) / (float)AtlasScale);
            int sw = Math.Max(1, (int)Math.Ceiling(screenRect.Width / (float)AtlasScale));
            int sh = Math.Max(1, (int)Math.Ceiling(screenRect.Height / (float)AtlasScale));
            if (sx < 0) sx = 0;
            if (sy < 0) sy = 0;
            if (sx + sw > _atlasW) sx = Math.Max(0, _atlasW - sw);
            if (sy + sh > _atlasH) sy = Math.Max(0, _atlasH - sh);
            if (sw > _atlasW) sw = _atlasW;
            if (sh > _atlasH) sh = _atlasH;

            Native.SetStretchBltMode(dstDc, Native.HALFTONE);
            return Native.StretchBlt(dstDc, dstPx.X, dstPx.Y, dstPx.Width, dstPx.Height, _atlasDc, sx, sy, sw, sh, Native.SRCCOPY);
        }

        private void DrawFromAtlas(Graphics g, RectangleF destRect, Rectangle screenRect)
        {
            float sx = (screenRect.X - _atlasScreenBounds.X) / (float)AtlasScale;
            float sy = (screenRect.Y - _atlasScreenBounds.Y) / (float)AtlasScale;
            float sw = screenRect.Width / (float)AtlasScale;
            float sh = screenRect.Height / (float)AtlasScale;

            // Clamp safely inside atlas bounds
            if (sx < 0f) sx = 0f;
            if (sy < 0f) sy = 0f;
            if (sx + sw > _atlasW) sw = _atlasW - sx;
            if (sy + sh > _atlasH) sh = _atlasH - sy;
            if (sw < 1f) sw = 1f;
            if (sh < 1f) sh = 1f;

            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_blurredAtlas, Rectangle.Round(destRect), sx, sy, sw, sh, GraphicsUnit.Pixel, _attrTile);
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }

        public void Dispose()
        {
            ReleaseAll();
            _attrTile.Dispose();
            _attrColor.Dispose();
            _attrFade.Dispose();
        }
    }

    /// <summary>
    /// Pre-matted native DIB foreground layer (Smith-Blinn two-background extraction) composited
    /// with native GDI StretchBlt + msimg32 AlphaBlend in ~0.8 ms/frame (>1,000 FPS capacity)
    /// for rock-solid 240 Hz live-blur dragging with zero GDI+ stalls.
    /// </summary>
    internal sealed class DragLayerCache : IDisposable
    {
        private IntPtr _fgDc = IntPtr.Zero;
        private IntPtr _hFgBmp = IntPtr.Zero;
        private IntPtr _oldFgBmp = IntPtr.Zero;
        private IntPtr _fgBits = IntPtr.Zero;
        private int[] _zeros;
        private int[] _rowTmp;
        private int _width;
        private int _height;

        public bool IsReady { get { return _fgDc != IntPtr.Zero && _width > 0 && _height > 0; } }

        public void Capture(int width, int height, Action<LayeredSurface> renderCallback)
        {
            Release();
            if (width < 2 || height < 2 || renderCallback == null) return;

            using (LayeredSurface sBlack = new LayeredSurface())
            using (LayeredSurface sWhite = new LayeredSurface())
            {
                Bitmap bBlack = sBlack.BeginDraw(width, height);
                LiquidGlass.DragMatteBg = Color.FromArgb(255, 0, 0, 0);
                try { renderCallback(sBlack); } finally { LiquidGlass.DragMatteBg = null; }

                Bitmap bWhite = sWhite.BeginDraw(width, height);
                LiquidGlass.DragMatteBg = Color.FromArgb(255, 255, 255, 255);
                try { renderCallback(sWhite); } finally { LiquidGlass.DragMatteBg = null; }

                IntPtr sdc = Native.GetDC(IntPtr.Zero);
                try
                {
                    _fgDc = Native.CreateCompatibleDC(sdc);
                    Native.BITMAPINFO bmi = new Native.BITMAPINFO();
                    bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                    bmi.bmiHeader.biWidth = width;
                    bmi.bmiHeader.biHeight = -height;
                    bmi.bmiHeader.biPlanes = 1;
                    bmi.bmiHeader.biBitCount = 32;
                    bmi.bmiHeader.biCompression = 0;
                    _hFgBmp = Native.CreateDIBSection(sdc, ref bmi, 0, out _fgBits, IntPtr.Zero, 0);
                    _oldFgBmp = Native.SelectObject(_fgDc, _hFgBmp);
                }
                finally
                {
                    Native.ReleaseDC(IntPtr.Zero, sdc);
                }
                _width = width;
                _height = height;

                int len = width * height;
                int[] pxB = new int[len];
                int[] pxW = new int[len];
                int[] pxO = new int[len];
                Marshal.Copy(sBlack.Bits, pxB, 0, len);
                Marshal.Copy(sWhite.Bits, pxW, 0, len);

                for (int i = 0; i < len; i++)
                {
                    int b = pxB[i];
                    int w = pxW[i];
                    int origA = (b >> 24) & 0xFF;
                    if (origA < 255)
                    {
                        pxO[i] = b;
                        continue;
                    }
                    int bR = (b >> 16) & 0xFF, bG = (b >> 8) & 0xFF, bB = b & 0xFF;
                    int wR = (w >> 16) & 0xFF, wG = (w >> 8) & 0xFF, wB = w & 0xFF;
                    int invA = ((wR - bR) + (wG - bG) + (wB - bB) + 1) / 3;
                    if (invA <= 0)
                    {
                        pxO[i] = b;
                        continue;
                    }
                    if (invA >= 255)
                    {
                        pxO[i] = 0;
                        continue;
                    }
                    int a = 255 - invA;
                    int oR = bR > a ? a : bR;
                    int oG = bG > a ? a : bG;
                    int oB = bB > a ? a : bB;
                    pxO[i] = (a << 24) | (oR << 16) | (oG << 8) | oB;
                }
                Marshal.Copy(pxO, 0, _fgBits, len);
                _zeros = new int[len];
                _rowTmp = new int[width];
            }
        }

        public void CompositeFast(LayeredSurface target, BackdropCapture bd, IntPtr clipRgn, Rectangle cardPx, Rectangle screenRect)
        {
            if (!IsReady || target == null) return;
            target.BeginDraw(_width, _height);
            IntPtr dstDc = target.MemDc;
            IntPtr dstBits = target.Bits;
            if (dstDc == IntPtr.Zero || dstBits == IntPtr.Zero) return;

            Marshal.Copy(_zeros, 0, dstBits, _width * _height);

            if (bd != null && clipRgn != IntPtr.Zero)
            {
                Native.SelectClipRgn(dstDc, clipRgn);
                bd.BlitAtlasGdi(dstDc, cardPx, screenRect);
                Native.SelectClipRgn(dstDc, IntPtr.Zero);

                // Ensure copied atlas pixels inside cardPx have A=255 (HALFTONE StretchBlt can leave byte 3 = 0)
                int l = Math.Max(0, cardPx.Left);
                int t = Math.Max(0, cardPx.Top);
                int r = Math.Min(_width, cardPx.Right);
                int bt = Math.Min(_height, cardPx.Bottom);
                int rw = r - l;
                if (rw > 0)
                {
                    if (_rowTmp == null || _rowTmp.Length < rw) _rowTmp = new int[rw];
                    int[] row = _rowTmp;
                    int strideBytes = _width * 4;
                    for (int y = t; y < bt; y++)
                    {
                        IntPtr ptr = IntPtr.Add(dstBits, y * strideBytes + l * 4);
                        Marshal.Copy(ptr, row, 0, rw);
                        for (int x = 0; x < rw; x++)
                        {
                            if (row[x] != 0) row[x] |= unchecked((int)0xFF000000);
                        }
                        Marshal.Copy(row, 0, ptr, rw);
                    }
                }
            }

            Native.BLENDFUNCTION bf = new Native.BLENDFUNCTION();
            bf.BlendOp = 0;
            bf.BlendFlags = 0;
            bf.SourceConstantAlpha = 255;
            bf.AlphaFormat = 1;
            Native.AlphaBlend(dstDc, 0, 0, _width, _height, _fgDc, 0, 0, _width, _height, bf);
        }

        public void Release()
        {
            if (_fgDc != IntPtr.Zero)
            {
                if (_oldFgBmp != IntPtr.Zero) { Native.SelectObject(_fgDc, _oldFgBmp); _oldFgBmp = IntPtr.Zero; }
                if (_hFgBmp != IntPtr.Zero) { Native.DeleteObject(_hFgBmp); _hFgBmp = IntPtr.Zero; }
                Native.DeleteDC(_fgDc);
                _fgDc = IntPtr.Zero;
            }
            _fgBits = IntPtr.Zero;
            _zeros = null;
            _rowTmp = null;
            _width = 0;
            _height = 0;
        }

        public void Dispose()
        {
            Release();
        }
    }

    /// <summary>
    /// Calm, minimal smoked-glass surface renderer: zero neon glow, zero milky glare,
    /// zero plastic gloss — pure blurred desktop depth with crisp 1px architectural hairlines.
    /// </summary>
    internal static class LiquidGlass
    {
        [ThreadStatic] public static Color? DragMatteBg;

        public static void DrawGlassBase(
            Graphics g,
            RectangleF r,
            float radius,
            BackdropCapture bd,
            Rectangle screenRect,
            bool preferAtlas,
            Color tint,
            Color accent,
            int unusedGlowAlpha,
            bool unusedDualGlow)
        {
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            {
                GraphicsState st = g.Save();
                g.SetClip(path);

                if (DragMatteBg.HasValue)
                {
                    using (SolidBrush matte = new SolidBrush(DragMatteBg.Value))
                    {
                        g.FillRectangle(matte, r);
                    }
                }
                else
                {
                    // Opaque dark foundation guarantees A=255 everywhere inside the glass card
                    // so Win32 GDI ClearType and UpdateLayeredWindow always remain valid PArgb!
                    using (SolidBrush baseBrush = new SolidBrush(Color.FromArgb(255, 20, 22, 26)))
                    {
                        g.FillRectangle(baseBrush, r);
                    }

                    if (bd != null)
                    {
                        bd.DrawForScreenRect(g, r, screenRect, preferAtlas);
                    }
                }

                // Clean, calm neutral dark glass tint (keeps background 100% opaque A=255 for crisp ClearType!)
                using (SolidBrush tb = new SolidBrush(tint))
                {
                    g.FillRectangle(tb, r);
                }

                g.Restore(st);
            }
        }

        public static void DrawGlassRim(Graphics g, RectangleF r, float radius, float lightAngle, float strength)
        {
            DrawGlassRimColored(g, r, radius, Color.White, 46f, 22f, strength);
        }

        public static void DrawGlassRimTinted(Graphics g, RectangleF r, float radius, Color accent, float strength)
        {
            Color tintRim = Gfx.Lerp(Color.White, accent, 0.35f);
            DrawGlassRimColored(g, r, radius, tintRim, 54f, 24f, strength);
        }

        private static void DrawGlassRimColored(Graphics g, RectangleF r, float radius, Color rimColor, float topAlpha, float botAlpha, float strength)
        {
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            {
                // Crisp dark outer hairline so the window separates cleanly from any wallpaper
                using (GraphicsPath outer = Gfx.RoundRect(Gfx.Inset(r, -0.5f), radius + 0.5f))
                using (Pen dark = new Pen(Color.FromArgb(Gfx.Clamp((int)(110 * strength), 0, 255), 0, 0, 0), 1f))
                {
                    g.DrawPath(dark, outer);
                }

                // Subtle, even, calm 1px inner edge (no loud flashing corner shine)
                using (LinearGradientBrush rim = new LinearGradientBrush(Gfx.Inset(r, -1f),
                    Color.FromArgb(Gfx.Clamp((int)(topAlpha * strength), 0, 255), rimColor.R, rimColor.G, rimColor.B),
                    Color.FromArgb(Gfx.Clamp((int)(botAlpha * strength), 0, 255), rimColor.R, rimColor.G, rimColor.B), 90f))
                using (Pen rp = new Pen(rim, 1.0f))
                {
                    g.DrawPath(rp, path);
                }
            }
        }

        public static void DrawBentoCard(Graphics g, RectangleF r, float radius, float alpha)
        {
            // Clean solid matte neutral-graphite surface (zero milky blur / fake white gradient rim)
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            using (SolidBrush fill = new SolidBrush(Color.FromArgb((int)(255 * alpha), 26, 26, 30)))
            using (Pen rim = new Pen(Color.FromArgb((int)(255 * alpha), 39, 39, 46), 1.0f))
            {
                g.FillPath(fill, path);
                g.DrawPath(rim, path);
            }
        }

        public static void DrawRecessedWell(Graphics g, RectangleF r, float radius, float alpha)
        {
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            using (SolidBrush fill = new SolidBrush(Color.FromArgb((int)(255 * alpha), 17, 17, 20)))
            using (Pen rim = new Pen(Color.FromArgb((int)(255 * alpha), 35, 35, 42), 1.0f))
            {
                g.FillPath(fill, path);
                g.DrawPath(rim, path);
            }
        }

        /// <summary>
        /// Clean matte circular dot / badge / knob with subtle hairline edge (no plastic bubble gloss!).
        /// </summary>
        public static void DrawOrb(Graphics g, RectangleF r, Color c, float alpha)
        {
            using (SolidBrush body = new SolidBrush(Gfx.A(c, alpha)))
            {
                g.FillEllipse(body, r);
            }

            bool bright = Gfx.Luma(c) > 0.65f;
            Color edge = bright
                ? Color.FromArgb((int)(90 * alpha), 0, 0, 0)
                : Color.FromArgb((int)(42 * alpha), 255, 255, 255);
            using (Pen rim = new Pen(edge, 1f))
            {
                g.DrawEllipse(rim, r);
            }
        }

        public static void DrawThumb(Graphics g, RectangleF r, float alpha)
        {
            RectangleF sh = new RectangleF(r.X, r.Y + 1f, r.Width, r.Height);
            using (SolidBrush sb = new SolidBrush(Color.FromArgb((int)(70 * alpha), 0, 0, 0)))
            {
                g.FillEllipse(sb, sh);
            }
            using (SolidBrush body = new SolidBrush(Color.FromArgb((int)(250 * alpha), 248, 249, 252)))
            {
                g.FillEllipse(body, r);
            }
            using (Pen rim = new Pen(Color.FromArgb((int)(55 * alpha), 0, 0, 0), 1f))
            {
                g.DrawEllipse(rim, r);
            }
        }

        /// <summary>
        /// Audial C1 dynamic brand mark: matte-obsidian squircle, recessed groove,
        /// tapered luminous volume sweep arc (dynamically colored by accent / cover color),
        /// and matte-graphite dial core with crisp white pill notch.
        /// </summary>
        public static void DrawAudialLogo(Graphics g, RectangleF r, Color accent, bool drawSquircle)
        {
            float size = Math.Min(r.Width, r.Height);
            if (size < 6f) return;
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            bool compact = size <= 38f;

            if (drawSquircle)
            {
                float rad = size * 0.235f;
                using (GraphicsPath sq = Gfx.RoundRect(r, rad))
                using (LinearGradientBrush bg = new LinearGradientBrush(
                    new PointF(r.X, r.Y),
                    new PointF(r.X, r.Bottom),
                    Color.FromArgb(255, 29, 31, 39),
                    Color.FromArgb(255, 15, 16, 21)))
                {
                    g.FillPath(bg, sq);
                    using (Pen rim = new Pen(Color.FromArgb(compact ? 58 : 44, 255, 255, 255), Math.Max(0.8f, size * 0.018f)))
                    {
                        g.DrawPath(rim, sq);
                    }
                }
            }

            float arcR = size * (compact ? 0.345f : 0.335f);
            float minHalfW = size * (compact ? 0.022f : 0.015f);
            float maxHalfW = size * (compact ? 0.088f : 0.072f);

            // Recessed full-sweep groove
            using (Pen groove = new Pen(Color.FromArgb(34, 255, 255, 255), size * (compact ? 0.056f : 0.044f)))
            {
                groove.StartCap = LineCap.Round;
                groove.EndCap = LineCap.Round;
                g.DrawArc(groove, cx - arcR, cy - arcR, arcR * 2f, arcR * 2f, 132f, 276f);
            }

            // Tapered volume sweep arc (thin bottom-left 135 deg -> thick upper-right +245 deg)
            const int segs = 36;
            const float startDeg = 135f;
            const float sweepDeg = 245f;
            PointF[] outer = new PointF[segs + 1];
            PointF[] inner = new PointF[segs + 1];
            for (int i = 0; i <= segs; i++)
            {
                double u = (double)i / segs;
                double radA = (startDeg + sweepDeg * u) * Math.PI / 180.0;
                float hw = minHalfW + (maxHalfW - minHalfW) * (float)Math.Pow(u, 1.35);
                float cos = (float)Math.Cos(radA);
                float sin = (float)Math.Sin(radA);
                outer[i] = new PointF(cx + (arcR + hw) * cos, cy + (arcR + hw) * sin);
                inner[i] = new PointF(cx + (arcR - hw) * cos, cy + (arcR - hw) * sin);
            }

            using (GraphicsPath arcPath = new GraphicsPath())
            {
                arcPath.AddLines(outer);
                PointF[] innerRev = new PointF[segs + 1];
                for (int i = 0; i <= segs; i++) innerRev[i] = inner[segs - i];
                arcPath.AddLines(innerRev);
                arcPath.CloseFigure();

                Color hi = Gfx.Lighten(accent, 0.28f);
                RectangleF gradBox = new RectangleF(cx - arcR - maxHalfW, cy - arcR - maxHalfW, (arcR + maxHalfW) * 2f, (arcR + maxHalfW) * 2f);
                using (LinearGradientBrush ab = new LinearGradientBrush(gradBox, accent, hi, 315f))
                {
                    g.FillPath(ab, arcPath);

                    // Rounded start & end caps
                    double sRad = startDeg * Math.PI / 180.0;
                    float sx = cx + arcR * (float)Math.Cos(sRad);
                    float sy = cy + arcR * (float)Math.Sin(sRad);
                    g.FillEllipse(ab, sx - minHalfW, sy - minHalfW, minHalfW * 2f, minHalfW * 2f);

                    double eRad = (startDeg + sweepDeg) * Math.PI / 180.0;
                    float ex = cx + arcR * (float)Math.Cos(eRad);
                    float ey = cy + arcR * (float)Math.Sin(eRad);
                    g.FillEllipse(ab, ex - maxHalfW, ey - maxHalfW, maxHalfW * 2f, maxHalfW * 2f);
                }
            }

            // Matte-graphite center dial core
            float dialR = arcR * (compact ? 0.55f : 0.585f);
            RectangleF dialRect = new RectangleF(cx - dialR, cy - dialR, dialR * 2f, dialR * 2f);
            using (LinearGradientBrush db = new LinearGradientBrush(
                new PointF(cx, cy - dialR),
                new PointF(cx, cy + dialR),
                Color.FromArgb(255, 42, 44, 54),
                Color.FromArgb(255, 22, 24, 31)))
            {
                g.FillEllipse(db, dialRect);
            }
            using (Pen drim = new Pen(Color.FromArgb(46, 255, 255, 255), Math.Max(0.75f, size * 0.015f)))
            {
                g.DrawEllipse(drim, dialRect);
            }

            // Crisp white pill notch pointing at 20 deg (matches upper-right thick arc end)
            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(20f);
            float notchThick = Math.Max(1.6f, dialR * (compact ? 0.28f : 0.22f));
            float notchLen = dialR * (compact ? 0.52f : 0.48f);
            RectangleF notchR = new RectangleF(dialR * 0.30f, -notchThick * 0.5f, notchLen, notchThick);
            using (GraphicsPath np = Gfx.RoundRect(notchR, notchThick * 0.5f))
            using (SolidBrush nb = new SolidBrush(Color.FromArgb(245, 248, 250, 255)))
            {
                g.FillPath(nb, np);
            }
            g.Restore(st);
        }
    }
}
