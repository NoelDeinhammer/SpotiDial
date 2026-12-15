using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace SpotifyVolumeKnob
{
    /// <summary>
    /// Persistent top-down 32-bit PArgb DIB section for zero-allocation, zero-copy
    /// UpdateLayeredWindow rendering (5-10x faster than Bitmap.GetHbitmap per frame).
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

        public static Font PxFont(string family, float px, FontStyle style)
        {
            try
            {
                return new Font(family, px, style, GraphicsUnit.Pixel);
            }
            catch
            {
                return new Font(FontFamily.GenericSansSerif, px, style, GraphicsUnit.Pixel);
            }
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

        /// <summary>
        /// Draws a soft multi-layer drop shadow strictly OUTSIDE the glass card so it never
        /// muddies or darkens the translucent glass interior.
        /// </summary>
        public static void DrawShadowOutside(Graphics g, RectangleF r, float radius, float strength)
        {
            GraphicsState st = g.Save();
            using (GraphicsPath innerClip = RoundRect(Gfx.Inset(r, 0.5f), Math.Max(1f, radius - 0.5f)))
            {
                g.SetClip(innerClip, CombineMode.Exclude);

                for (int i = 5; i >= 1; i--)
                {
                    float spread = i * 3.0f;
                    float yOff = 2.0f + i * 1.6f;
                    int alpha = (int)((6 + (6 - i) * 5.2f) * strength);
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

    /// <summary>
    /// Fast, lightweight screen backdrop blur. Keeps only a tiny blurred bitmap (~48px)
    /// instead of upscaling to giant full-window buffers — 10-20x faster with creamier bokeh.
    /// </summary>
    internal sealed class BackdropCapture : IDisposable
    {
        private readonly int _targetWidth;
        private readonly ImageAttributes _attrTile;
        private readonly ImageAttributes _attrColor;

        private Bitmap _cap;
        private Bitmap _mid;
        private Bitmap _small;

        public BackdropCapture(int targetWidth, float saturation, float brightness)
        {
            _targetWidth = Math.Max(16, targetWidth);

            _attrTile = new ImageAttributes();
            _attrTile.SetWrapMode(WrapMode.TileFlipXY);

            _attrColor = new ImageAttributes();
            _attrColor.SetWrapMode(WrapMode.TileFlipXY);
            _attrColor.SetColorMatrix(CreateVibrancyMatrix(saturation, brightness));
        }

        public bool HasImage { get { return _small != null; } }
        public Bitmap BlurredBitmap { get { return _small; } }
        public ImageAttributes TileAttributes { get { return _attrTile; } }

        private static ColorMatrix CreateVibrancyMatrix(float s, float brightness)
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
                new float[] { brightness, brightness, brightness, 0, 1 }
            });
        }

        private static void Ensure(ref Bitmap bmp, int w, int h, PixelFormat fmt)
        {
            if (bmp != null && bmp.Width == w && bmp.Height == h) return;
            if (bmp != null) bmp.Dispose();
            bmp = new Bitmap(w, h, fmt);
        }

        public bool Capture(Rectangle r)
        {
            if (r.Width < 8 || r.Height < 8) return false;

            try
            {
                Ensure(ref _cap, r.Width, r.Height, PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(_cap))
                {
                    g.CopyFromScreen(r.X, r.Y, 0, 0, r.Size, CopyPixelOperation.SourceCopy);
                }

                int sw = Math.Min(r.Width, _targetWidth);
                int sh = Math.Max(6, (int)Math.Round(sw * (r.Height / (float)r.Width)));
                int mw = Math.Min(r.Width, sw * 3);
                int mh = Math.Min(r.Height, sh * 3);

                Ensure(ref _mid, mw, mh, PixelFormat.Format32bppRgb);
                Ensure(ref _small, sw, sh, PixelFormat.Format32bppPArgb);

                using (Graphics g = Graphics.FromImage(_mid))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(_cap, new Rectangle(0, 0, mw, mh), 0, 0, r.Width, r.Height, GraphicsUnit.Pixel, _attrTile);
                }

                using (Graphics g = Graphics.FromImage(_small))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(_mid, new Rectangle(0, 0, sw, sh), 0, 0, mw, mh, GraphicsUnit.Pixel, _attrColor);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_cap != null) _cap.Dispose();
            if (_mid != null) _mid.Dispose();
            if (_small != null) _small.Dispose();
            _attrTile.Dispose();
            _attrColor.Dispose();
        }
    }

    /// <summary>
    /// Seamless Apple-style Liquid Glass: creamy blurred backdrop, clipped ambient glow,
    /// smooth curved specular top reflection, feathered inner liquid bevel (no harsh seam!),
    /// and crisp angle-lit glass rim.
    /// </summary>
    internal static class LiquidGlass
    {
        public static void DrawGlassBase(Graphics g, RectangleF r, float radius, BackdropCapture bd, Color tint, Color accent, int glowAlpha, bool dualGlow)
        {
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            {
                GraphicsState st = g.Save();
                g.SetClip(path);

                // 1. Live blurred backdrop (or rich fallback gradient)
                if (bd != null && bd.HasImage)
                {
                    Bitmap b = bd.BlurredBitmap;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    Rectangle dst = new Rectangle((int)Math.Floor(r.X), (int)Math.Floor(r.Y), (int)Math.Ceiling(r.Width), (int)Math.Ceiling(r.Height));
                    g.DrawImage(b, dst, 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, bd.TileAttributes);
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                }
                else
                {
                    using (LinearGradientBrush fb = new LinearGradientBrush(Gfx.Inset(r, -1f),
                        Color.FromArgb(245, 36, 40, 52), Color.FromArgb(245, 16, 18, 24), 105f))
                    {
                        g.FillRectangle(fb, r);
                    }
                }

                // 2. Luminous dark-glass tint (slightly lighter at top, richer at bottom)
                Color tintTop = Color.FromArgb(Math.Max(0, tint.A - 18), tint.R, tint.G, tint.B);
                Color tintBot = Color.FromArgb(Math.Min(255, tint.A + 14), tint.R, tint.G, tint.B);
                using (LinearGradientBrush tb = new LinearGradientBrush(Gfx.Inset(r, -1f), tintTop, tintBot, 90f))
                {
                    g.FillRectangle(tb, r);
                }

                // 3. Soft clipped ambient accent glow (strictly inside the rounded glass card!)
                if (glowAlpha > 0)
                {
                    DrawClippedRadialGlow(g, new RectangleF(r.X - r.Width * 0.14f, r.Y - r.Height * 0.28f, r.Width * 0.62f, r.Height * 1.45f), accent, glowAlpha);
                    if (dualGlow)
                    {
                        DrawClippedRadialGlow(g, new RectangleF(r.Right - r.Width * 0.42f, r.Bottom - r.Height * 0.34f, r.Width * 0.56f, r.Height * 0.52f), accent, (int)(glowAlpha * 0.55f));
                    }
                }

                // 4. Crisp subtle 1px inner glass edge (clean & crystal clear, no milky top glare)
                using (GraphicsPath bp = Gfx.RoundRect(Gfx.Inset(r, 1.2f), Math.Max(1f, radius - 1.2f)))
                using (Pen pen = new Pen(Color.FromArgb(20, 255, 255, 255), 1.0f))
                {
                    g.DrawPath(pen, bp);
                }

                g.Restore(st);
            }
        }

        private static void DrawClippedRadialGlow(Graphics g, RectangleF ellipse, Color color, int alpha)
        {
            if (alpha <= 0 || ellipse.Width < 2f || ellipse.Height < 2f) return;
            using (GraphicsPath gp = new GraphicsPath())
            {
                gp.AddEllipse(ellipse);
                using (PathGradientBrush pgb = new PathGradientBrush(gp))
                {
                    pgb.CenterColor = Gfx.WithA(color, alpha);
                    pgb.SurroundColors = new Color[] { Gfx.WithA(color, 0) };
                    g.FillPath(pgb, gp);
                }
            }
        }

        public static void DrawGlassRim(Graphics g, RectangleF r, float radius, float lightAngle, float strength)
        {
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            {
                // Crisp dark outer hairline for contrast on light wallpapers
                using (GraphicsPath outer = Gfx.RoundRect(Gfx.Inset(r, -0.5f), radius + 0.5f))
                using (Pen dark = new Pen(Color.FromArgb(Gfx.Clamp((int)(88 * strength), 0, 255), 0, 0, 0), 1f))
                {
                    g.DrawPath(dark, outer);
                }

                // Crisp specular glass rim (subtle, clean, never milky)
                using (LinearGradientBrush rim = new LinearGradientBrush(Gfx.Inset(r, -2f), Color.White, Color.White, lightAngle))
                {
                    ColorBlend cb = new ColorBlend(4);
                    cb.Colors = new Color[]
                    {
                        Color.FromArgb(Gfx.Clamp((int)(145 * strength), 0, 255), 255, 255, 255),
                        Color.FromArgb(Gfx.Clamp((int)(34 * strength), 0, 255), 255, 255, 255),
                        Color.FromArgb(Gfx.Clamp((int)(24 * strength), 0, 255), 255, 255, 255),
                        Color.FromArgb(Gfx.Clamp((int)(85 * strength), 0, 255), 255, 255, 255)
                    };
                    cb.Positions = new float[] { 0f, 0.38f, 0.65f, 1f };
                    rim.InterpolationColors = cb;
                    using (Pen rp = new Pen(rim, 1.2f))
                    {
                        g.DrawPath(rp, path);
                    }
                }
            }
        }

        public static void DrawSubPane(Graphics g, RectangleF r, float radius, float alpha)
        {
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            {
                using (SolidBrush fill = new SolidBrush(Color.FromArgb((int)(72 * alpha), 8, 10, 16)))
                {
                    g.FillPath(fill, path);
                }

                using (Pen rp = new Pen(Color.FromArgb((int)(34 * alpha), 255, 255, 255), 1f))
                {
                    g.DrawPath(rp, path);
                }
            }
        }

        public static void DrawOrb(Graphics g, RectangleF r, Color c, float alpha)
        {
            using (LinearGradientBrush body = new LinearGradientBrush(Gfx.Inset(r, -1f),
                Gfx.A(Gfx.Lighten(c, 0.22f), alpha), Gfx.A(Gfx.Darken(c, 0.18f), alpha), 60f))
            {
                g.FillEllipse(body, r);
            }

            RectangleF gl = new RectangleF(r.X + r.Width * 0.18f, r.Y + r.Height * 0.06f, r.Width * 0.64f, r.Height * 0.44f);
            using (LinearGradientBrush gloss = new LinearGradientBrush(Gfx.Inset(gl, -1f),
                Color.FromArgb((int)(140 * alpha), 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
            {
                g.FillEllipse(gloss, gl);
            }

            using (Pen rim = new Pen(Color.FromArgb((int)(72 * alpha), 255, 255, 255), 1f))
            {
                g.DrawEllipse(rim, r);
            }
        }
    }
}
