using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    internal enum TrayMenuItemKind
    {
        Action,
        Toggle,
        Radio,
        Update,
        Danger
    }

    internal sealed class TrayMenuEntry
    {
        public string Id;
        public string Text;
        public string Icon;
        public TrayMenuItemKind Kind;
        public bool Checked;
        public bool Primary;
        public bool SeparatorBefore;
        public Action OnClick;

        public TrayMenuEntry(string id, string text, string icon, TrayMenuItemKind kind, Action onClick)
        {
            Id = id;
            Text = text;
            Icon = icon;
            Kind = kind;
            OnClick = onClick;
        }
    }

    /// <summary>
    /// Clean, borderless, matte-obsidian layered tray context menu rendered with
    /// Win32 GDI ClearType typography to match the redesigned Settings window.
    /// </summary>
    internal sealed class TrayMenuForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private const float MarginPx = 14f;
        private const float Radius = 11f;
        private const float HeaderH = 34f;
        private const float RowH = 30f;
        private const float SepH = 9f;
        private const float PadX = 6f;
        private const float PadBottom = 6f;

        private sealed class LayoutRow
        {
            public TrayMenuEntry Entry;
            public RectangleF Rect;
            public float SepY;
            public bool HasSep;
        }

        private readonly float _dpi;
        private readonly LayeredSurface _surface;
        private Font _fHeader;
        private Font _fBadge;
        private Font _fItem;
        private Font _fItemMed;
        private AppFont _fontBuiltFamily = (AppFont)(-1);

        private readonly List<TrayMenuEntry> _entries = new List<TrayMenuEntry>();
        private readonly List<LayoutRow> _rows = new List<LayoutRow>();

        private Color _accent = Color.FromArgb(255, 30, 215, 96);
        private string _headerTitle = "Spotify Volume Knob";
        private string _holdBadge = "Ctrl";

        private float _menuW = 248f;
        private float _menuH = 220f;
        private int _hoverIdx = -1;
        private int _posX;
        private int _posY;
        private long _lastClosedTick;

        public Color Accent
        {
            get { return _accent; }
            set { _accent = value; }
        }

        public bool RecentlyClosed
        {
            get { return (Environment.TickCount - _lastClosedTick) >= 0 && (Environment.TickCount - _lastClosedTick) < 180; }
        }

        public TrayMenuForm(float dpiScale)
        {
            _dpi = dpiScale <= 0f ? 1f : dpiScale;
            _surface = new LayeredSurface();

            RefreshFonts();

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = false;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return false; }
        }

        public void RefreshFonts()
        {
            if (_fItem != null && _fontBuiltFamily == Gfx.ActiveFont) return;
            DisposeFonts();
            _fHeader = Gfx.UiFont(12f, true, false, _dpi);
            _fBadge = Gfx.UiFont(11f, true, false, _dpi);
            _fItem = Gfx.UiFont(13f, false, false, _dpi);
            _fItemMed = Gfx.UiFont(13f, true, false, _dpi);
            _fontBuiltFamily = Gfx.ActiveFont;
        }

        private void DisposeFonts()
        {
            if (_fHeader != null) { _fHeader.Dispose(); _fHeader = null; }
            if (_fBadge != null) { _fBadge.Dispose(); _fBadge = null; }
            if (_fItem != null) { _fItem.Dispose(); _fItem = null; }
            if (_fItemMed != null) { _fItemMed.Dispose(); _fItemMed = null; }
        }

        public void SetHeader(string title, string holdBadge)
        {
            _headerTitle = string.IsNullOrEmpty(title) ? "Spotify Volume Knob" : title;
            _holdBadge = holdBadge ?? "";
        }

        public void SetEntries(IList<TrayMenuEntry> entries)
        {
            _entries.Clear();
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i] != null) _entries.Add(entries[i]);
                }
            }
            ComputeLayout();
        }

        private void ComputeLayout()
        {
            float maxTextW = 148f;
            using (Bitmap probe = new Bitmap(16, 16, PixelFormat.Format32bppPArgb))
            using (Graphics pg = Graphics.FromImage(probe))
            {
                pg.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                float hdrW = pg.MeasureString(_headerTitle, _fHeader, 1000, StringFormat.GenericTypographic).Width / _dpi;
                float bdgW = string.IsNullOrEmpty(_holdBadge)
                    ? 0f
                    : (pg.MeasureString(_holdBadge, _fBadge, 1000, StringFormat.GenericTypographic).Width / _dpi + 20f);
                if (hdrW + bdgW + 30f > maxTextW) maxTextW = hdrW + bdgW + 30f;

                for (int i = 0; i < _entries.Count; i++)
                {
                    TrayMenuEntry e = _entries[i];
                    Font f = e.Primary || e.Kind == TrayMenuItemKind.Update ? _fItemMed : _fItem;
                    float tw = pg.MeasureString(e.Text ?? "", f, 1000, StringFormat.GenericTypographic).Width / _dpi;
                    float extra = (e.Kind == TrayMenuItemKind.Toggle) ? 80f : (e.Kind == TrayMenuItemKind.Update ? 64f : 52f);
                    if (tw + extra > maxTextW) maxTextW = tw + extra;
                }
            }

            _menuW = (float)Math.Ceiling(Math.Max(246f, Math.Min(380f, maxTextW)));

            _rows.Clear();
            float y = HeaderH;
            for (int i = 0; i < _entries.Count; i++)
            {
                TrayMenuEntry e = _entries[i];
                LayoutRow row = new LayoutRow();
                row.Entry = e;
                if (e.SeparatorBefore)
                {
                    row.HasSep = true;
                    row.SepY = y + SepH * 0.5f;
                    y += SepH;
                }
                row.Rect = new RectangleF(PadX, y, _menuW - PadX * 2f, RowH);
                _rows.Add(row);
                y += RowH + 1f;
            }
            _menuH = y + PadBottom;
        }

        private int CanvasW { get { return (int)Math.Ceiling((_menuW + MarginPx * 2f) * _dpi); } }
        private int CanvasH { get { return (int)Math.Ceiling((_menuH + MarginPx * 2f) * _dpi); } }

        public void ShowAtCursor(Point screenPt)
        {
            RefreshFonts();
            ComputeLayout();
            _hoverIdx = -1;

            int cw = CanvasW;
            int ch = CanvasH;
            Size = new Size(cw, ch);

            int m = (int)Math.Round(MarginPx * _dpi);
            int mw = (int)Math.Round(_menuW * _dpi);
            int mh = (int)Math.Round(_menuH * _dpi);

            Screen scr = Screen.FromPoint(screenPt);
            Rectangle wa = scr.WorkingArea;
            int gap = (int)Math.Round(6f * _dpi);

            // Prefer popping downward-right if cursor is in upper half of screen, upward-left near tray
            int px, py;
            if (screenPt.Y < wa.Top + wa.Height * 0.55f)
            {
                px = screenPt.X + gap;
                py = screenPt.Y + gap;
                if (px + mw > wa.Right - gap) px = screenPt.X - mw - gap;
            }
            else
            {
                px = screenPt.X - mw + (int)Math.Round(10f * _dpi);
                py = screenPt.Y - mh - gap;
            }

            if (px + mw > wa.Right - gap) px = wa.Right - mw - gap;
            if (px < wa.Left + gap) px = wa.Left + gap;
            if (py < wa.Top + gap) py = screenPt.Y + gap;
            if (py + mh > wa.Bottom - gap) py = wa.Bottom - mh - gap;

            _posX = px - m;
            _posY = py - m;

            Render();
            if (!Visible) Show();
            Native.SetForegroundWindow(Handle);
            Activate();
        }

        public void Dismiss()
        {
            if (!Visible) return;
            _lastClosedTick = Environment.TickCount;
            _hoverIdx = -1;
            Hide();
            _surface.Release();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Dismiss();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            float lx = e.X / _dpi - MarginPx;
            float ly = e.Y / _dpi - MarginPx;
            int hit = -1;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Rect.Contains(lx, ly))
                {
                    hit = i;
                    break;
                }
            }
            if (hit != _hoverIdx)
            {
                _hoverIdx = hit;
                Render();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIdx != -1)
            {
                _hoverIdx = -1;
                Render();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            float lx = e.X / _dpi - MarginPx;
            float ly = e.Y / _dpi - MarginPx;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Rect.Contains(lx, ly))
                {
                    ActivateRow(i);
                    return;
                }
            }
            Dismiss();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                Dismiss();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                if (_rows.Count > 0)
                {
                    _hoverIdx = (_hoverIdx + 1) % _rows.Count;
                    Render();
                }
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up)
            {
                if (_rows.Count > 0)
                {
                    _hoverIdx = (_hoverIdx <= 0) ? (_rows.Count - 1) : (_hoverIdx - 1);
                    Render();
                }
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
            {
                if (_hoverIdx >= 0 && _hoverIdx < _rows.Count)
                {
                    ActivateRow(_hoverIdx);
                }
                e.Handled = true;
            }
        }

        private void ActivateRow(int index)
        {
            if (index < 0 || index >= _rows.Count) return;
            Action cb = _rows[index].Entry.OnClick;
            Dismiss();
            if (cb != null) cb();
        }

        private void Render()
        {
            int cw = CanvasW;
            int ch = CanvasH;
            Bitmap bmp = _surface.BeginDraw(cw, ch);
            _surface.BindForGdiText();
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.ScaleTransform(_dpi, _dpi);

                    RectangleF card = new RectangleF(MarginPx, MarginPx, _menuW, _menuH);

                    // Soft natural shadow (no boxy Win32 classic border)
                    Gfx.DrawShadowOutside(g, card, Radius, 0.78f);

                    // Crisp solid matte obsidian surface — zero blur haze
                    using (GraphicsPath outer = Gfx.RoundRect(Gfx.Inset(card, -0.5f), Radius + 0.5f))
                    using (SolidBrush shEdge = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                    {
                        g.FillPath(shEdge, outer);
                    }

                    using (GraphicsPath cp = Gfx.RoundRect(card, Radius))
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 22, 22, 25)))
                    using (Pen rim = new Pen(Color.FromArgb(255, 44, 44, 51), 1f))
                    {
                        g.FillPath(bg, cp);
                        g.DrawPath(rim, cp);
                    }

                    // Compact header row: muted app name + tactile hold-key cap
                    float hdrCy = card.Y + HeaderH * 0.5f;
                    RectangleF titleRect = new RectangleF(card.X + 13f, card.Y, card.Width - 82f, HeaderH);
                    using (StringFormat sfL = LeftMidFormat())
                    {
                        Gfx.DrawCrispText(g, _headerTitle, _fHeader, Color.FromArgb(255, 138, 138, 148), titleRect, _dpi, sfL);
                    }

                    if (!string.IsNullOrEmpty(_holdBadge))
                    {
                        float bw = Math.Max(30f, Gfx.MeasureCrispWidth(g, _holdBadge, _fBadge, _dpi) + 14f);
                        RectangleF badgeR = new RectangleF(card.Right - 11f - bw, hdrCy - 9.5f, bw, 19f);
                        using (GraphicsPath bp = Gfx.RoundRect(badgeR, 5f))
                        using (SolidBrush bb = new SolidBrush(Color.FromArgb(255, 32, 32, 37)))
                        using (Pen bpen = new Pen(Color.FromArgb(255, 50, 50, 58), 1f))
                        {
                            g.FillPath(bb, bp);
                            g.DrawPath(bpen, bp);
                        }
                        using (StringFormat sfC = CenterFormat())
                        {
                            Gfx.DrawCrispText(g, _holdBadge, _fBadge, Color.FromArgb(255, 212, 212, 220), badgeR, _dpi, sfC);
                        }
                    }

                    // Menu items
                    for (int i = 0; i < _rows.Count; i++)
                    {
                        LayoutRow row = _rows[i];
                        TrayMenuEntry entry = row.Entry;

                        if (row.HasSep)
                        {
                            float sy = card.Y + row.SepY;
                            using (Pen sp = new Pen(Color.FromArgb(255, 36, 36, 42), 1f))
                            {
                                g.DrawLine(sp, card.X + 10f, sy, card.Right - 10f, sy);
                            }
                        }

                        RectangleF r = new RectangleF(card.X + row.Rect.X, card.Y + row.Rect.Y, row.Rect.Width, row.Rect.Height);
                        bool hov = (i == _hoverIdx);
                        bool isDanger = (entry.Kind == TrayMenuItemKind.Danger);
                        bool isUpdate = (entry.Kind == TrayMenuItemKind.Update);

                        if (hov || isUpdate)
                        {
                            Color hFill;
                            Color hBorder = Color.Transparent;
                            if (isDanger)
                            {
                                hFill = Color.FromArgb(255, 52, 26, 29);
                            }
                            else if (isUpdate)
                            {
                                hFill = hov
                                    ? Color.FromArgb(255, 42, 42, 49)
                                    : Color.FromArgb(255, 31, 31, 37);
                                hBorder = Gfx.WithA(_accent, hov ? 165 : 105);
                            }
                            else
                            {
                                hFill = Color.FromArgb(255, 39, 39, 46);
                            }

                            using (GraphicsPath hp = Gfx.RoundRect(r, 7f))
                            using (SolidBrush hb = new SolidBrush(hFill))
                            {
                                g.FillPath(hb, hp);
                                if (hBorder.A > 0)
                                {
                                    using (Pen bp = new Pen(hBorder, 1f)) g.DrawPath(bp, hp);
                                }
                            }
                        }

                        Color iconCol = isDanger
                            ? (hov ? Color.FromArgb(255, 240, 132, 132) : Color.FromArgb(255, 148, 148, 158))
                            : (isUpdate
                                ? _accent
                                : (hov ? Color.FromArgb(255, 242, 242, 245) : (entry.Primary ? Color.FromArgb(255, 200, 200, 208) : Color.FromArgb(255, 144, 144, 154))));

                        Color textCol = isDanger
                            ? (hov ? Color.FromArgb(255, 246, 152, 152) : Color.FromArgb(255, 196, 196, 204))
                            : (hov || entry.Primary || isUpdate
                                ? Color.FromArgb(255, 242, 242, 245)
                                : Color.FromArgb(255, 212, 212, 220));

                        DrawIcon(g, entry.Icon, r.X + 9f, r.Y + (r.Height - 13f) * 0.5f, iconCol);

                        float rightReserve = (entry.Kind == TrayMenuItemKind.Toggle) ? 54f : ((isUpdate || entry.Kind == TrayMenuItemKind.Radio) ? 26f : 10f);
                        RectangleF textRect = new RectangleF(r.X + 30f, r.Y, r.Width - 30f - rightReserve, r.Height);
                        Font f = (entry.Primary || isUpdate) ? _fItemMed : _fItem;
                        using (StringFormat sf = LeftMidFormat())
                        {
                            Gfx.DrawCrispText(g, entry.Text, f, textCol, textRect, _dpi, sf);
                        }

                        if (entry.Kind == TrayMenuItemKind.Toggle)
                        {
                            // Matching mini Dual-Blade Mechanical Shutter switch
                            RectangleF tr = new RectangleF(r.Right - 46f, r.Y + (r.Height - 18f) * 0.5f, 38f, 18f);
                            float tRad = 5f;
                            using (GraphicsPath tp = Gfx.RoundRect(tr, tRad))
                            {
                                GraphicsState tst = g.Save();
                                g.SetClip(tp, CombineMode.Intersect);
                                float halfW = tr.Width * 0.5f;
                                float peek = (!entry.Checked && hov) ? 2.5f : 0f;
                                if (entry.Checked || peek > 0.1f)
                                {
                                    using (SolidBrush cb = new SolidBrush(_accent)) g.FillRectangle(cb, tr);
                                }
                                if (!entry.Checked)
                                {
                                    Color bf = hov ? Color.FromArgb(255, 42, 42, 52) : Color.FromArgb(255, 32, 32, 39);
                                    float seal = (peek <= 0.1f) ? 0.6f : 0f;
                                    using (SolidBrush bb = new SolidBrush(bf))
                                    {
                                        g.FillRectangle(bb, tr.X - peek, tr.Y, halfW + seal, tr.Height);
                                        g.FillRectangle(bb, tr.X + halfW + peek - seal, tr.Y, halfW + seal, tr.Height);
                                    }
                                    if (peek <= 0.1f)
                                    {
                                        using (Pen sm = new Pen(Color.FromArgb(115, 0, 0, 0), 1f))
                                            g.DrawLine(sm, tr.X + halfW, tr.Y + 2f, tr.X + halfW, tr.Bottom - 2f);
                                    }
                                    else
                                    {
                                        using (Pen lp = new Pen(Color.FromArgb(65, 255, 255, 255), 1f))
                                        {
                                            g.DrawLine(lp, tr.X + halfW - peek - 0.5f, tr.Y, tr.X + halfW - peek - 0.5f, tr.Bottom);
                                            g.DrawLine(lp, tr.X + halfW + peek + 0.5f, tr.Y, tr.X + halfW + peek + 0.5f, tr.Bottom);
                                        }
                                    }
                                }
                                else
                                {
                                    Color ctxt = Gfx.ContrastText(_accent);
                                    using (Pen bar = new Pen(ctxt, 1.7f))
                                    {
                                        bar.StartCap = LineCap.Round;
                                        bar.EndCap = LineCap.Round;
                                        float midX = tr.X + tr.Width * 0.5f;
                                        g.DrawLine(bar, midX, tr.Y + 5f, midX, tr.Bottom - 5f);
                                    }
                                }
                                g.Restore(tst);
                                Color rCol = entry.Checked ? Gfx.Lighten(_accent, 0.18f) : Color.FromArgb(255, 56, 56, 68);
                                using (Pen rp = new Pen(Gfx.WithA(rCol, entry.Checked ? 175 : 255), 1f)) g.DrawPath(rp, tp);
                            }
                        }
                        else if (entry.Kind == TrayMenuItemKind.Radio)
                        {
                            float dotR = 3.5f;
                            float dcx = r.Right - 14f;
                            float dcy = r.Y + r.Height * 0.5f;
                            if (entry.Checked)
                            {
                                using (SolidBrush halo = new SolidBrush(Gfx.WithA(_accent, 64)))
                                    g.FillEllipse(halo, dcx - dotR * 1.8f, dcy - dotR * 1.8f, dotR * 3.6f, dotR * 3.6f);
                                using (SolidBrush db = new SolidBrush(_accent))
                                    g.FillEllipse(db, dcx - dotR, dcy - dotR, dotR * 2f, dotR * 2f);
                            }
                            else
                            {
                                using (Pen rp = new Pen(Color.FromArgb(255, 68, 68, 82), 1.15f))
                                    g.DrawEllipse(rp, dcx - dotR, dcy - dotR, dotR * 2f, dotR * 2f);
                            }
                        }
                        else if (isUpdate)
                        {
                            using (SolidBrush db = new SolidBrush(_accent))
                            {
                                g.FillEllipse(db, r.Right - 14f, r.Y + (r.Height - 6f) * 0.5f, 6f, 6f);
                            }
                        }
                    }
                }
            }
            finally
            {
                _surface.UnbindForGdiText();
            }

            if (Handle != IntPtr.Zero)
            {
                _surface.Present(Handle, new Point(_posX, _posY), 255);
            }
        }

        private static void DrawIcon(Graphics g, string kind, float x, float y, Color c)
        {
            using (Pen p = new Pen(c, 1.35f))
            using (SolidBrush b = new SolidBrush(c))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;

                if (kind == "settings")
                {
                    g.DrawLine(p, x + 1f, y + 2.5f, x + 12f, y + 2.5f);
                    g.DrawLine(p, x + 1f, y + 6.5f, x + 12f, y + 6.5f);
                    g.DrawLine(p, x + 1f, y + 10.5f, x + 12f, y + 10.5f);
                    g.FillEllipse(b, x + 3.0f, y + 0.9f, 3.2f, 3.2f);
                    g.FillEllipse(b, x + 7.4f, y + 4.9f, 3.2f, 3.2f);
                    g.FillEllipse(b, x + 4.2f, y + 8.9f, 3.2f, 3.2f);
                }
                else if (kind == "move")
                {
                    float cx = x + 6.5f;
                    float cy = y + 6.5f;
                    g.DrawLine(p, cx, y + 1f, cx, y + 12f);
                    g.DrawLine(p, x + 1f, cy, x + 12f, cy);
                    g.DrawLine(p, cx - 2f, y + 3f, cx, y + 1f);
                    g.DrawLine(p, cx + 2f, y + 3f, cx, y + 1f);
                    g.DrawLine(p, cx - 2f, y + 10f, cx, y + 12f);
                    g.DrawLine(p, cx + 2f, y + 10f, cx, y + 12f);
                    g.DrawLine(p, x + 3f, cy - 2f, x + 1f, cy);
                    g.DrawLine(p, x + 3f, cy + 2f, x + 1f, cy);
                    g.DrawLine(p, x + 10f, cy - 2f, x + 12f, cy);
                    g.DrawLine(p, x + 10f, cy + 2f, x + 12f, cy);
                }
                else if (kind == "preview")
                {
                    float cx = x + 6.5f;
                    float cy = y + 6.5f;
                    g.DrawArc(p, x + 0.5f, y + 2.8f, 12f, 7.4f, 200, 140);
                    g.DrawArc(p, x + 0.5f, y + 2.4f, 12f, 7.4f, 20, 140);
                    g.FillEllipse(b, cx - 1.7f, cy - 1.7f, 3.4f, 3.4f);
                }
                else if (kind == "fullscreen")
                {
                    g.DrawLine(p, x + 1.5f, y + 4.5f, x + 1.5f, y + 1.5f);
                    g.DrawLine(p, x + 1.5f, y + 1.5f, x + 4.5f, y + 1.5f);
                    g.DrawLine(p, x + 8.5f, y + 1.5f, x + 11.5f, y + 1.5f);
                    g.DrawLine(p, x + 11.5f, y + 1.5f, x + 11.5f, y + 4.5f);
                    g.DrawLine(p, x + 11.5f, y + 8.5f, x + 11.5f, y + 11.5f);
                    g.DrawLine(p, x + 11.5f, y + 11.5f, x + 8.5f, y + 11.5f);
                    g.DrawLine(p, x + 4.5f, y + 11.5f, x + 1.5f, y + 11.5f);
                    g.DrawLine(p, x + 1.5f, y + 11.5f, x + 1.5f, y + 8.5f);
                }
                else if (kind == "vinyl")
                {
                    g.DrawEllipse(p, x + 1.2f, y + 1.2f, 10.6f, 10.6f);
                    g.FillEllipse(b, x + 4.9f, y + 4.9f, 3.2f, 3.2f);
                }
                else if (kind == "cover")
                {
                    using (GraphicsPath rp = Gfx.RoundRect(new RectangleF(x + 1.5f, y + 1.5f, 10f, 10f), 2.2f))
                        g.DrawPath(p, rp);
                    g.FillEllipse(b, x + 4.6f, y + 4.6f, 3.8f, 3.8f);
                }
                else if (kind == "ambient")
                {
                    g.DrawArc(p, x + 1.2f, y + 3.2f, 5.4f, 6.6f, 180, 180);
                    g.DrawArc(p, x + 6.4f, y + 3.2f, 5.4f, 6.6f, 0, 180);
                }
                else if (kind == "backdrop")
                {
                    g.DrawEllipse(p, x + 1.5f, y + 1.5f, 10f, 10f);
                    g.DrawArc(p, x + 3.8f, y + 3.8f, 5.4f, 5.4f, -45, 220);
                }
                else if (kind == "pin")
                {
                    g.DrawEllipse(p, x + 2.5f, y + 1.5f, 8f, 8f);
                    g.DrawLine(p, x + 6.5f, y + 9.5f, x + 6.5f, y + 12.2f);
                }
                else if (kind == "clickthrough")
                {
                    g.DrawLine(p, x + 2.2f, y + 2.0f, x + 10.8f, y + 10.8f);
                    g.DrawLine(p, x + 2.2f, y + 2.0f, x + 6.8f, y + 3.4f);
                    g.DrawLine(p, x + 2.2f, y + 2.0f, x + 3.6f, y + 6.6f);
                }
                else if (kind == "reload")
                {
                    g.DrawArc(p, x + 1.5f, y + 1.5f, 10f, 10f, -60, 290);
                    g.DrawLine(p, x + 8.5f, y + 0.8f, x + 10.6f, y + 3.2f);
                    g.DrawLine(p, x + 10.6f, y + 3.2f, x + 7.6f, y + 4.1f);
                }
                else if (kind == "update")
                {
                    float cx = x + 6.5f;
                    g.DrawLine(p, cx, y + 1.2f, cx, y + 8.8f);
                    g.DrawLine(p, cx - 3f, y + 6.0f, cx, y + 8.8f);
                    g.DrawLine(p, cx + 3f, y + 6.0f, cx, y + 8.8f);
                    g.DrawLine(p, x + 2.2f, y + 11.4f, x + 10.8f, y + 11.4f);
                }
                else if (kind == "overlay")
                {
                    using (GraphicsPath rp = Gfx.RoundRect(new RectangleF(x + 1f, y + 2f, 11f, 8f), 2f))
                    {
                        g.DrawPath(p, rp);
                    }
                    g.DrawLine(p, x + 4.5f, y + 11.8f, x + 8.5f, y + 11.8f);
                }
                else if (kind == "startup")
                {
                    g.DrawArc(p, x + 1.8f, y + 2f, 9.4f, 9.4f, -50, 280);
                    g.DrawLine(p, x + 6.5f, y + 0.8f, x + 6.5f, y + 5.8f);
                }
                else if (kind == "exit")
                {
                    g.DrawLine(p, x + 5.2f, y + 1.6f, x + 1.8f, y + 1.6f);
                    g.DrawLine(p, x + 1.8f, y + 1.6f, x + 1.8f, y + 11.4f);
                    g.DrawLine(p, x + 1.8f, y + 11.4f, x + 5.2f, y + 11.4f);
                    g.DrawLine(p, x + 5.2f, y + 6.5f, x + 11.6f, y + 6.5f);
                    g.DrawLine(p, x + 9.0f, y + 3.9f, x + 11.6f, y + 6.5f);
                    g.DrawLine(p, x + 9.0f, y + 9.1f, x + 11.6f, y + 6.5f);
                }
            }
        }

        private static StringFormat LeftMidFormat()
        {
            StringFormat sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.NoWrap;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.Alignment = StringAlignment.Near;
            sf.LineAlignment = StringAlignment.Center;
            return sf;
        }

        private static StringFormat CenterFormat()
        {
            StringFormat sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.NoWrap;
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            return sf;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _surface.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }
}
