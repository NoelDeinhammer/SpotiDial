using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    public enum OsdIcon
    {
        Volume,
        PlayPause,
        Next,
        Prev
    }

    public sealed class VolumeOsdForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private const float CardW = 336f;
        private const float CompactCardH = 82f;
        private const float TrackCardH = 100f;
        private new const float Margin = 28f;
        private const float Radius = 28f;

        private enum AnimState { Hidden, Showing, Visible, Hiding }

        private readonly Timer _timer;
        private readonly Stopwatch _clock;
        private readonly BackdropCapture _backdrop;
        private readonly LayeredSurface _surface;
        private double _lastTickMs;
        private double _lastCaptureMs = -1000;
        private bool _liveCapture;

        private readonly float _dpi;
        private float _userScale = 1f;
        private float _scale = 1f;
        private Color _accent = AppSettings.DefaultAccent;
        private Color _accentShown = AppSettings.DefaultAccent;
        private int _autoHideMs = 1600;
        private bool _showTrackInfo = true;

        private AnimState _state = AnimState.Hidden;
        private double _stateStartMs;
        private double _lastActivityMs;
        private double _pulseMs = -10000;
        private float _opacity;
        private float _slide = 14f;
        private float _pop = 0.92f;
        private float _hoverGlow;
        private float _currentCardH = CompactCardH;

        private bool _found = true;
        private float _targetVolume = 0.5f;
        private float _displayVolume = 0.5f;
        private bool _muted;
        private float _muteBlend;
        private OsdIcon _icon = OsdIcon.Volume;
        private float _iconT = 1f;
        private string _actionText;

        // Now Playing track + smooth transition + marquee + equalizer state
        private TrackInfo _track;
        private bool _isPreviewTrack;
        private string _prevTitle;
        private string _prevArtist;
        private float _trackTransT = 1f;
        private int _trackTransDir = 1;
        private double _marqueeStartMs;
        private double _eqPhase;
        private float _eqEnergy;

        private float _lightX = 0.2f;
        private float _lightY = 0.1f;

        private bool _hasCustomPos;
        private int _cardX;
        private int _cardY;

        private bool _hovered;
        private bool _dragging;
        private bool _moveMode;
        private Point _dragStartMouse;
        private Point _dragStartCard;
        private RectangleF _doneRect;
        private bool _doneHovered;

        private readonly Font _fontTitle;
        private readonly Font _fontArtist;
        private readonly Font _fontValue;
        private readonly Font _fontHint;
        private readonly Font _fontButton;

        public event Action<int, int> PositionCommitted;

        public VolumeOsdForm(float dpiScale)
        {
            _dpi = dpiScale <= 0f ? 1f : dpiScale;
            _scale = _dpi;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;

            _clock = Stopwatch.StartNew();
            _backdrop = new BackdropCapture(44, 1.35f, 0.0f);
            _surface = new LayeredSurface();

            _fontTitle = Gfx.PxFont("Segoe UI Semibold", 14.5f, FontStyle.Regular);
            _fontArtist = Gfx.PxFont("Segoe UI", 11.5f, FontStyle.Regular);
            _fontValue = Gfx.PxFont("Segoe UI Semibold", 13.5f, FontStyle.Regular);
            _fontHint = Gfx.PxFont("Segoe UI", 11f, FontStyle.Regular);
            _fontButton = Gfx.PxFont("Segoe UI Semibold", 11.5f, FontStyle.Regular);

            _doneRect = new RectangleF(Margin + CardW - 74f, Margin + 13f, 58f, 24f);

            _timer = new Timer();
            _timer.Interval = 16;
            _timer.Tick += OnTick;

            Size = new Size(CanvasPixelW, CanvasPixelH);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _liveCapture = Native.TryExcludeFromCapture(Handle);
        }

        #region Sizing / positioning

        private bool ShouldShowTrackRow
        {
            get { return _showTrackInfo && (_track.HasTrack || _isPreviewTrack) && !_moveMode; }
        }

        private float TargetCardH
        {
            get { return ShouldShowTrackRow ? TrackCardH : CompactCardH; }
        }

        private int CanvasPixelW { get { return (int)Math.Ceiling((CardW + Margin * 2f) * _scale); } }
        private int CanvasPixelH { get { return (int)Math.Ceiling((TrackCardH + Margin * 2f + 8f) * _scale); } }
        public Size CardPixelSize { get { return new Size((int)Math.Round(CardW * _scale), (int)Math.Round(TrackCardH * _scale)); } }
        public Point CardPosition { get { return new Point(_cardX, _cardY); } }
        public bool HasCustomPosition { get { return _hasCustomPos; } }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo)
        {
            _accent = accent;
            _userScale = Math.Max(0.7f, Math.Min(1.6f, scalePercent / 100f));
            _scale = _userScale * _dpi;
            _autoHideMs = Math.Max(300, autoHideMs);
            _showTrackInfo = showTrackInfo;
            Size = new Size(CanvasPixelW, CanvasPixelH);
            EnsureValidPosition();
            if (_state != AnimState.Hidden) RenderLayered();
        }

        public void LoadSavedPosition(bool hasCustom, int cardX, int cardY)
        {
            _hasCustomPos = hasCustom;
            _cardX = cardX;
            _cardY = cardY;
            EnsureValidPosition();
        }

        public Point ComputePresetPosition(OsdSnapPreset preset)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Size cs = CardPixelSize;
            int m = (int)Math.Round(24 * _dpi);
            int left = wa.Left + m;
            int center = wa.Left + (wa.Width - cs.Width) / 2;
            int right = wa.Right - cs.Width - m;
            int top = wa.Top + m;
            int bottom = wa.Bottom - cs.Height - m;

            switch (preset)
            {
                case OsdSnapPreset.TopLeft: return new Point(left, top);
                case OsdSnapPreset.TopCenter: return new Point(center, top);
                case OsdSnapPreset.TopRight: return new Point(right, top);
                case OsdSnapPreset.BottomLeft: return new Point(left, bottom);
                case OsdSnapPreset.BottomRight: return new Point(right, bottom);
                default: return new Point(center, bottom);
            }
        }

        public Point SetCardPosition(int x, int y, bool preview)
        {
            Point p = ClampToScreens(new Point(x, y));
            _cardX = p.X;
            _cardY = p.Y;
            _hasCustomPos = true;
            if (preview) ShowPreview();
            else if (_state != AnimState.Hidden) RenderLayered();
            return p;
        }

        public void ResetToDefaultPosition(bool preview)
        {
            _hasCustomPos = false;
            EnsureValidPosition();
            if (preview) ShowPreview();
        }

        private void EnsureValidPosition()
        {
            if (!_hasCustomPos)
            {
                Point p = ComputePresetPosition(OsdSnapPreset.BottomCenter);
                _cardX = p.X;
                _cardY = p.Y;
            }
            else
            {
                Point p = ClampToScreens(new Point(_cardX, _cardY));
                _cardX = p.X;
                _cardY = p.Y;
            }
        }

        private Point ClampToScreens(Point card)
        {
            Size cs = CardPixelSize;
            Rectangle rect = new Rectangle(card, cs);
            Screen[] screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                Rectangle inter = Rectangle.Intersect(screens[i].WorkingArea, rect);
                if (inter.Width >= cs.Width * 0.6f && inter.Height >= cs.Height * 0.6f) return card;
            }

            Screen target = Screen.FromPoint(new Point(card.X + cs.Width / 2, card.Y + cs.Height / 2));
            Rectangle wa = target.WorkingArea;
            int x = Math.Max(wa.Left + 8, Math.Min(card.X, wa.Right - cs.Width - 8));
            int y = Math.Max(wa.Top + 8, Math.Min(card.Y, wa.Bottom - cs.Height - 8));
            return new Point(x, y);
        }

        private Rectangle CurrentCardScreenRect()
        {
            int slidePx = (int)Math.Round(_slide * _scale);
            int w = (int)Math.Round(CardW * _scale);
            int h = (int)Math.Round(_currentCardH * _scale);
            int yShift = (int)Math.Round((TrackCardH - _currentCardH) * 0.5f * _scale);
            return new Rectangle(_cardX, _cardY + yShift + slidePx, w, h);
        }

        #endregion

        #region Track & Public Show API

        public void UpdateTrack(TrackInfo info, int direction, bool popOverlay)
        {
            bool changed = info.HasTrack &&
                (!_track.HasTrack || !string.Equals(_track.RawTitle, info.RawTitle, StringComparison.Ordinal));

            if (changed && _track.HasTrack && _state != AnimState.Hidden)
            {
                _prevTitle = _track.Title;
                _prevArtist = _track.Artist;
                _trackTransDir = direction < 0 ? -1 : 1;
                _trackTransT = 0f;
            }
            else if (changed)
            {
                _prevTitle = null;
                _prevArtist = null;
                _trackTransT = 1f;
            }

            _track = info;
            _isPreviewTrack = false;
            if (changed)
            {
                _marqueeStartMs = _clock.Elapsed.TotalMilliseconds;
                _pulseMs = _clock.Elapsed.TotalMilliseconds;
            }

            if (popOverlay && _showTrackInfo && info.HasTrack)
            {
                SpotifyAudioState st = SpotifyAudioController.GetState();
                if (!st.Found)
                {
                    st.Found = true;
                    st.Volume = _targetVolume > 0.01f ? _targetVolume : 0.7f;
                    st.Muted = _muted;
                }
                ShowState(st, OsdIcon.Volume, null);
            }
            else if (_state != AnimState.Hidden)
            {
                RenderLayered();
            }
        }

        public void ShowPreview()
        {
            SpotifyAudioState st = SpotifyAudioController.GetState();
            if (!st.Found)
            {
                st.Found = true;
                st.Volume = 0.68f;
                st.Muted = false;
            }
            if (!_track.HasTrack && _showTrackInfo)
            {
                _isPreviewTrack = true;
                _marqueeStartMs = _clock.Elapsed.TotalMilliseconds;
            }
            ShowState(st, OsdIcon.Volume, null);
        }

        public void ShowVolume(SpotifyAudioState st)
        {
            _isPreviewTrack = false;
            ShowState(st, OsdIcon.Volume, null);
        }

        public void ShowMedia(SpotifyAudioState st, ActionKind action)
        {
            _isPreviewTrack = false;
            OsdIcon icon = action == ActionKind.NextTrack ? OsdIcon.Next :
                           action == ActionKind.PrevTrack ? OsdIcon.Prev : OsdIcon.PlayPause;
            if (!st.Found)
            {
                st.Found = true;
                st.Volume = _targetVolume;
            }
            ShowState(st, icon, Lang.ActionName(action));
        }

        public void ShowPreset(SpotifyAudioState st)
        {
            _isPreviewTrack = false;
            ShowState(st, OsdIcon.Volume, null);
        }

        private void ShowState(SpotifyAudioState st, OsdIcon icon, string actionText)
        {
            bool wasHidden = _state == AnimState.Hidden;
            _found = st.Found;
            _targetVolume = st.Volume;
            _muted = st.Muted;

            if (icon != _icon) _iconT = 0f;
            _icon = icon;
            _actionText = actionText;

            if (wasHidden)
            {
                _displayVolume = st.Volume;
                _muteBlend = st.Muted ? 1f : 0f;
                _iconT = 1f;
                _accentShown = _accent;
                _currentCardH = TargetCardH;
                _marqueeStartMs = _clock.Elapsed.TotalMilliseconds;
            }

            _pulseMs = _clock.Elapsed.TotalMilliseconds;
            EnsureValidPosition();
            TriggerShow();
        }

        public void EnterMoveMode()
        {
            _moveMode = true;
            _isPreviewTrack = false;
            _found = true;
            _icon = OsdIcon.Volume;
            _actionText = null;
            if (_targetVolume <= 0.01f)
            {
                _targetVolume = 0.65f;
                _displayVolume = 0.65f;
            }
            _muted = false;
            EnsureValidPosition();
            TriggerShow();
        }

        public void ExitMoveMode()
        {
            if (!_moveMode) return;
            _moveMode = false;
            _doneHovered = false;
            _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
            RenderLayered();
        }

        public void RefreshLanguage()
        {
            if (_state != AnimState.Hidden) RenderLayered();
        }

        private void TriggerShow()
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            _lastActivityMs = now;

            if (_state == AnimState.Hidden)
            {
                _opacity = 0f;
                _slide = 12f;
                _pop = 0.92f;
                _state = AnimState.Showing;
                _stateStartMs = now;

                _backdrop.Capture(CurrentCardScreenRect());
                _lastCaptureMs = now;

                if (!Visible) Show();
            }
            else if (_state == AnimState.Hiding)
            {
                _state = AnimState.Showing;
                _stateStartMs = now - _opacity * 240.0;
            }

            if (!_timer.Enabled)
            {
                _lastTickMs = now;
                _timer.Start();
            }

            RenderLayered();
        }

        #endregion

        #region Animation loop

        private void OnTick(object sender, EventArgs e)
        {
            if (_dragging) return;

            double now = _clock.Elapsed.TotalMilliseconds;
            float dt = (float)Math.Min(0.05, Math.Max(0.001, (now - _lastTickMs) / 1000.0));
            _lastTickMs = now;

            _displayVolume = Gfx.Approach(_displayVolume, _targetVolume, dt, 16f);
            _muteBlend = Gfx.Approach(_muteBlend, _muted ? 1f : 0f, dt, 12f);
            _hoverGlow = Gfx.Approach(_hoverGlow, (_hovered || _moveMode) ? 1f : 0f, dt, 12f);
            _iconT = Gfx.Approach(_iconT, 1f, dt, 14f);
            _accentShown = Gfx.Lerp(_accentShown, _accent, 1f - (float)Math.Exp(-dt * 10f));
            _currentCardH = Gfx.Approach(_currentCardH, TargetCardH, dt, 14f);

            if (_trackTransT < 1f)
            {
                _trackTransT = Math.Min(1f, _trackTransT + dt * 3.1f); // ~320ms smooth slide/fade
            }

            bool eqActive = ShouldShowTrackRow && (_isPreviewTrack || _track.IsPlaying) && !_muted && _displayVolume > 0.01f;
            _eqEnergy = Gfx.Approach(_eqEnergy, eqActive ? 1f : 0f, dt, 8f);
            if (_eqEnergy > 0.01f)
            {
                _eqPhase += dt * 7.2;
            }

            Rectangle cr = CurrentCardScreenRect();
            Point mp = Control.MousePosition;
            float lx = Gfx.Clamp01((mp.X - cr.Left) / (float)Math.Max(1, cr.Width));
            float ly = Gfx.Clamp01((mp.Y - cr.Top) / (float)Math.Max(1, cr.Height));
            _lightX = Gfx.Approach(_lightX, lx, dt, 7f);
            _lightY = Gfx.Approach(_lightY, ly, dt, 7f);

            if (_state == AnimState.Showing)
            {
                float t = (float)Math.Min(1.0, (now - _stateStartMs) / 240.0);
                _opacity = Gfx.EaseOutCubic(t);
                _slide = (1f - Gfx.EaseOutCubic(t)) * 12f;
                _pop = 0.92f + 0.08f * Gfx.EaseOutBack(t);
                if (t >= 1f)
                {
                    _state = AnimState.Visible;
                    _opacity = 1f;
                    _slide = 0f;
                    _pop = 1f;
                }
            }
            else if (_state == AnimState.Visible)
            {
                if (!_moveMode && !_hovered && (now - _lastActivityMs) >= _autoHideMs)
                {
                    _state = AnimState.Hiding;
                    _stateStartMs = now;
                }
            }
            else if (_state == AnimState.Hiding)
            {
                if (_hovered || _moveMode)
                {
                    _state = AnimState.Showing;
                    _stateStartMs = now - _opacity * 240.0;
                }
                else
                {
                    float t = (float)Math.Min(1.0, (now - _stateStartMs) / 260.0);
                    float eased = Gfx.EaseInCubic(t);
                    _opacity = 1f - eased;
                    _slide = eased * 10f;
                    _pop = 1f - eased * 0.04f;
                    if (t >= 1f)
                    {
                        _state = AnimState.Hidden;
                        _opacity = 0f;
                        _isPreviewTrack = false;
                        _timer.Stop();
                        Hide();
                        return;
                    }
                }
            }

            if (_liveCapture && now - _lastCaptureMs > 180)
            {
                _backdrop.Capture(CurrentCardScreenRect());
                _lastCaptureMs = now;
            }

            RenderLayered();
        }

        #endregion

        #region Mouse

        private PointF ToLogical(Point p) { return new PointF(p.X / _scale, p.Y / _scale); }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Cursor = Cursors.SizeAll;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_dragging)
            {
                _hovered = false;
                _doneHovered = false;
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                Cursor = Cursors.Default;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            PointF p = ToLogical(e.Location);

            if (e.Button == MouseButtons.Right && _moveMode)
            {
                ExitMoveMode();
                return;
            }

            if (e.Button != MouseButtons.Left) return;

            float yOff = (TrackCardH - _currentCardH) * 0.5f;
            RectangleF doneRect = new RectangleF(_doneRect.X, _doneRect.Y + yOff, _doneRect.Width, _doneRect.Height);
            if (_moveMode && doneRect.Contains(p))
            {
                ExitMoveMode();
                return;
            }

            RectangleF card = new RectangleF(Margin, Margin + yOff, CardW, _currentCardH);
            if (card.Contains(p))
            {
                _dragging = true;
                _dragStartMouse = Control.MousePosition;
                _dragStartCard = new Point(_cardX, _cardY);
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (_dragging)
            {
                Point cur = Control.MousePosition;
                _cardX = _dragStartCard.X + (cur.X - _dragStartMouse.X);
                _cardY = _dragStartCard.Y + (cur.Y - _dragStartMouse.Y);
                _hasCustomPos = true;

                int m = (int)Math.Round(Margin * _scale);
                Native.MoveWindowFast(Handle, new Point(_cardX - m, _cardY - m));
                return;
            }

            if (_moveMode)
            {
                float yOff = (TrackCardH - _currentCardH) * 0.5f;
                RectangleF doneRect = new RectangleF(_doneRect.X, _doneRect.Y + yOff, _doneRect.Width, _doneRect.Height);
                bool over = doneRect.Contains(ToLogical(e.Location));
                if (over != _doneHovered)
                {
                    _doneHovered = over;
                    Cursor = over ? Cursors.Hand : Cursors.SizeAll;
                    RenderLayered();
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_dragging || e.Button != MouseButtons.Left) return;

            _dragging = false;
            Capture = false;
            Point p = ClampToScreens(new Point(_cardX, _cardY));
            _cardX = p.X;
            _cardY = p.Y;
            _hasCustomPos = true;
            _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

            if (_liveCapture)
            {
                _backdrop.Capture(CurrentCardScreenRect());
                _lastCaptureMs = _clock.Elapsed.TotalMilliseconds;
            }
            else
            {
                int m = (int)Math.Round(Margin * _scale);
                _surface.Present(Handle, new Point(_cardX - m, _cardY - m), 0);
                _backdrop.Capture(CurrentCardScreenRect());
            }

            Action<int, int> handler = PositionCommitted;
            if (handler != null) handler(_cardX, _cardY);
            RenderLayered();
        }

        #endregion

        #region Rendering

        private void RenderLayered()
        {
            if (!IsHandleCreated || _opacity <= 0.003f) return;

            Bitmap bmp = _surface.BeginDraw(CanvasPixelW, CanvasPixelH);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;

                g.ScaleTransform(_scale, _scale);
                float yOff = (TrackCardH - _currentCardH) * 0.5f;
                RectangleF card = new RectangleF(Margin, Margin + yOff, CardW, _currentCardH);

                if (Math.Abs(_pop - 1f) > 0.001f)
                {
                    float cx = card.X + card.Width / 2f;
                    float cy = card.Y + card.Height / 2f;
                    g.TranslateTransform(cx, cy);
                    g.ScaleTransform(_pop, _pop);
                    g.TranslateTransform(-cx, -cy);
                }

                DrawOverlay(g, card);
            }

            int m = (int)Math.Round(Margin * _scale);
            Point pos = new Point(_cardX - m, _cardY - m + (int)Math.Round(_slide * _scale));
            byte alpha = (byte)Gfx.Clamp((int)Math.Round(_opacity * 255f), 0, 255);
            _surface.Present(Handle, pos, alpha);
        }

        private void DrawOverlay(Graphics g, RectangleF card)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            Color mutedColor = Color.FromArgb(255, 240, 96, 96);
            Color accent = _found ? Gfx.Lerp(_accentShown, mutedColor, _muteBlend) : Color.FromArgb(255, 150, 156, 168);

            Gfx.DrawShadowOutside(g, card, Radius, 1f);
            LiquidGlass.DrawGlassBase(g, card, Radius, _backdrop, Color.FromArgb(136, 12, 14, 22), accent, 60, false);

            float lightAngle = (float)(Math.Atan2(0.5f - _lightY, (0.5f - _lightX) * (CardW / _currentCardH)) * 180.0 / Math.PI);
            LiquidGlass.DrawGlassRim(g, card, Radius, lightAngle, 1f);

            if (_hoverGlow > 0.01f)
            {
                using (GraphicsPath p = Gfx.RoundRect(Gfx.Inset(card, 0.5f), Radius - 0.5f))
                using (Pen pen = new Pen(Gfx.WithA(accent, (int)(165 * _hoverGlow)), 1.5f))
                {
                    g.DrawPath(pen, p);
                }
            }

            // Orb badge with pulse
            double pulseAge = now - _pulseMs;
            float pulse = (pulseAge >= 0 && pulseAge < 240) ? (float)Math.Sin(pulseAge / 240.0 * Math.PI) * 2.8f : 0f;
            float orbSize = (ShouldShowTrackRow ? 50f : 46f) + pulse;
            RectangleF orb = new RectangleF(card.X + 16f - pulse / 2f, card.Y + (card.Height - orbSize) / 2f, orbSize, orbSize);
            LiquidGlass.DrawOrb(g, orb, accent, 1f);
            DrawIcon(g, orb, Gfx.ContrastText(accent));

            float cx = card.X + (ShouldShowTrackRow ? 78f : 74f);
            float right = card.Right - 18f;

            if (!_found && !_moveMode && !ShouldShowTrackRow)
            {
                DrawText(g, "Spotify", _fontTitle, Color.FromArgb(250, 250, 252), cx, card.Y + 17f);
                DrawText(g, Lang.T("osd.nosession"), _fontHint, Color.FromArgb(200, 205, 214), cx, card.Y + 42f);
                return;
            }

            // Right side (Done button or percentage / action) measured first so left title never collides!
            float rightReservedX;
            if (_moveMode)
            {
                RectangleF doneRect = new RectangleF(_doneRect.X, card.Y + 13f, _doneRect.Width, _doneRect.Height);
                Color btn = _doneHovered ? Gfx.Lighten(_accentShown, 0.15f) : _accentShown;
                using (GraphicsPath bp = Gfx.RoundRect(doneRect, 12f))
                using (SolidBrush bb = new SolidBrush(btn))
                using (SolidBrush bt = new SolidBrush(Gfx.ContrastText(btn)))
                using (StringFormat sf = new StringFormat())
                {
                    g.FillPath(bb, bp);
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(Lang.T("osd.done"), _fontButton, bt, doneRect, sf);
                }
                rightReservedX = doneRect.X - 8f;
            }
            else
            {
                string valueText = (_actionText != null) ? _actionText
                                 : (_muted ? Lang.T("osd.muted") : ((int)Math.Round(_displayVolume * 100f)).ToString() + "%");
                Color vc = Gfx.Lerp(Color.FromArgb(252, 252, 254), Color.FromArgb(255, 255, 130, 130), _muteBlend);
                SizeF vs = g.MeasureString(valueText, _fontValue);
                float vx = right - vs.Width + 2f;
                DrawText(g, valueText, _fontValue, vc, vx, card.Y + 14f);
                rightReservedX = vx - 8f;
            }

            if (ShouldShowTrackRow)
            {
                DrawNowPlayingBlock(g, card, cx, rightReservedX, right, accent, now);
            }
            else
            {
                string leftTitle = _moveMode ? Lang.T("osd.dragplace")
                                 : ((_hovered && _actionText == null) ? Lang.T("osd.dragmove") : "Spotify");
                Font leftFont = (_moveMode || (_hovered && _actionText == null)) ? _fontHint : _fontTitle;
                float leftY = (_moveMode || (_hovered && _actionText == null)) ? (card.Y + 17f) : (card.Y + 14f);

                using (StringFormat clipSf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    clipSf.Trimming = StringTrimming.EllipsisCharacter;
                    RectangleF leftRect = new RectangleF(cx, leftY, Math.Max(40f, rightReservedX - cx), 24f);
                    using (SolidBrush sh = new SolidBrush(Color.FromArgb(90, 0, 0, 0)))
                    using (SolidBrush br = new SolidBrush(Color.FromArgb(252, 252, 254)))
                    {
                        g.DrawString(leftTitle, leftFont, sh, new RectangleF(leftRect.X, leftRect.Y + 1f, leftRect.Width, leftRect.Height), clipSf);
                        g.DrawString(leftTitle, leftFont, br, leftRect, clipSf);
                    }
                }
            }

            // Volume bar at bottom of card
            float barY = card.Bottom - 23f;
            RectangleF track = new RectangleF(cx, barY, right - cx, 8f);
            using (GraphicsPath tp = Gfx.RoundRect(track, 4f))
            {
                using (SolidBrush tb = new SolidBrush(Color.FromArgb(72, 0, 0, 0))) g.FillPath(tb, tp);
                using (Pen tpen = new Pen(Color.FromArgb(34, 255, 255, 255), 1f)) g.DrawPath(tpen, tp);
            }

            float vol = Gfx.Clamp01(_displayVolume);
            float fw = track.Width * vol;
            if (fw > 0.5f)
            {
                if (fw < 8f) fw = 8f;
                RectangleF fill = new RectangleF(track.X, track.Y, fw, track.Height);

                using (GraphicsPath gp = Gfx.RoundRect(Gfx.Inset(fill, -2.5f), 6.5f))
                using (SolidBrush gb = new SolidBrush(Gfx.WithA(accent, 58)))
                {
                    g.FillPath(gb, gp);
                }

                using (GraphicsPath fp = Gfx.RoundRect(fill, 4f))
                {
                    using (LinearGradientBrush fb = new LinearGradientBrush(Gfx.Inset(fill, -1f), Gfx.Darken(accent, 0.12f), Gfx.Lighten(accent, 0.24f), 0f))
                    {
                        g.FillPath(fb, fp);
                    }
                    RectangleF hl = new RectangleF(fill.X + 2f, fill.Y + 1f, Math.Max(0f, fill.Width - 4f), 2.4f);
                    if (hl.Width > 1f)
                    {
                        using (SolidBrush hb = new SolidBrush(Color.FromArgb(110, 255, 255, 255))) g.FillRectangle(hb, hl);
                    }
                }

                if (fw >= 12f)
                {
                    RectangleF knob = new RectangleF(fill.Right - 7f, fill.Y + fill.Height / 2f - 7f, 14f, 14f);
                    using (SolidBrush ks = new SolidBrush(Color.FromArgb(58, 0, 0, 0)))
                    {
                        g.FillEllipse(ks, knob.X, knob.Y + 1.2f, knob.Width, knob.Height);
                    }
                    LiquidGlass.DrawOrb(g, knob, Color.FromArgb(255, 246, 248, 252), 1f);
                }
            }
        }

        private void DrawNowPlayingBlock(Graphics g, RectangleF card, float cx, float titleRightX, float artistRightX, Color accent, double now)
        {
            string curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
            string curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
            bool isPaused = !_isPreviewTrack && !_track.IsPlaying;
            if (isPaused)
            {
                curArtist = string.IsNullOrEmpty(curArtist)
                    ? Lang.T("osd.paused")
                    : (curArtist + "  ·  " + Lang.T("osd.paused"));
            }
            else if (string.IsNullOrEmpty(curArtist))
            {
                curArtist = "Spotify";
            }

            float titleW = Math.Max(48f, titleRightX - cx);
            float titleY = card.Y + 13f;
            float artistY = card.Y + 38f;

            // Animated 3-bar equalizer beside the artist line
            DrawEqualizerBars(g, cx, artistY + 3f, accent);
            float artistX = cx + 18f;
            float artistW = Math.Max(48f, artistRightX - artistX);

            float transEased = Gfx.EaseOutCubic(_trackTransT);

            // Outgoing track sliding out during track change
            if (_trackTransT < 0.99f && !string.IsNullOrEmpty(_prevTitle))
            {
                float outAlpha = 1f - transEased;
                float outDx = -_trackTransDir * 22f * transEased;
                DrawClippedMarquee(g, _prevTitle, _fontTitle, Color.FromArgb((int)(252 * outAlpha), 252, 252, 254),
                    new RectangleF(cx, titleY, titleW, 22f), outDx, 0.0);
                if (!string.IsNullOrEmpty(_prevArtist))
                {
                    DrawClippedMarquee(g, _prevArtist, _fontArtist, Color.FromArgb((int)(190 * outAlpha), 196, 204, 218),
                        new RectangleF(artistX, artistY, artistW, 19f), outDx, 0.0);
                }
            }

            // Incoming / active track sliding in + smooth marquee scroll if long
            float inAlpha = (_trackTransT < 0.99f) ? transEased : 1f;
            float inDx = (_trackTransT < 0.99f) ? (_trackTransDir * 22f * (1f - transEased)) : 0f;
            double marqueeAgeSec = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);

            DrawClippedMarquee(g, curTitle, _fontTitle, Color.FromArgb((int)(252 * inAlpha), 252, 252, 254),
                new RectangleF(cx, titleY, titleW, 22f), inDx, marqueeAgeSec);
            DrawClippedMarquee(g, curArtist, _fontArtist, Color.FromArgb((int)(192 * inAlpha), 196, 204, 218),
                new RectangleF(artistX, artistY, artistW, 19f), inDx, marqueeAgeSec);
        }

        private void DrawEqualizerBars(Graphics g, float x, float y, Color accent)
        {
            float maxH = 11f;
            float barW = 2.6f;
            float gap = 2.1f;

            for (int i = 0; i < 3; i++)
            {
                double wave = 0.5 + 0.5 * Math.Sin(_eqPhase * (1.0 + i * 0.27) + i * 2.1);
                float h = 2.8f + (float)(wave * (maxH - 2.8f)) * _eqEnergy;
                float bx = x + i * (barW + gap);
                float by = y + (maxH - h);
                Color barCol = Gfx.Lerp(Color.FromArgb(140, 175, 182, 198), Gfx.Lighten(accent, 0.18f), _eqEnergy);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(bx, by, barW, h), barW * 0.5f))
                using (SolidBrush br = new SolidBrush(barCol))
                {
                    g.FillPath(br, bp);
                }
            }
        }

        private static void DrawClippedMarquee(Graphics g, string text, Font font, Color color, RectangleF box, float slideOffsetX, double ageSec)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 2) return;

            SizeF measured = g.MeasureString(text, font, 2000, StringFormat.GenericTypographic);
            float textW = measured.Width + 2f;
            float scrollX = 0f;
            float gap = 36f;
            bool scrolling = (textW > box.Width && ageSec > 1.1);

            if (scrolling)
            {
                float cycle = textW + gap;
                scrollX = (float)(((ageSec - 1.1) * 32.0) % cycle);
            }

            GraphicsState st = g.Save();
            g.SetClip(box);

            using (SolidBrush sh = new SolidBrush(Color.FromArgb(Math.Min((int)color.A, 90), 0, 0, 0)))
            using (SolidBrush br = new SolidBrush(color))
            {
                float drawX = box.X + slideOffsetX - scrollX;
                g.DrawString(text, font, sh, drawX, box.Y + 1f, StringFormat.GenericTypographic);
                g.DrawString(text, font, br, drawX, box.Y, StringFormat.GenericTypographic);

                if (scrolling)
                {
                    float secondX = drawX + textW + gap;
                    if (secondX < box.Right)
                    {
                        g.DrawString(text, font, sh, secondX, box.Y + 1f, StringFormat.GenericTypographic);
                        g.DrawString(text, font, br, secondX, box.Y, StringFormat.GenericTypographic);
                    }
                }
            }

            g.Restore(st);
        }

        private void DrawIcon(Graphics g, RectangleF orb, Color iconColor)
        {
            float cx = orb.X + orb.Width / 2f;
            float cy = orb.Y + orb.Height / 2f;
            float a = Gfx.Clamp01(_iconT);
            float s = 0.75f + 0.25f * Gfx.EaseOutBack(a);
            Color c = Gfx.A(Color.FromArgb(235, iconColor), a);

            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(s, s);

            using (Pen pen = new Pen(c, 2.6f))
            using (SolidBrush br = new SolidBrush(c))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                switch (_icon)
                {
                    case OsdIcon.Volume:
                        g.DrawArc(pen, -12f, -9f, 24f, 14f, 222, 96);
                        g.DrawArc(pen, -9.5f, -2.5f, 19f, 11f, 222, 96);
                        g.DrawArc(pen, -7f, 3.5f, 14f, 9f, 222, 96);
                        if (_muteBlend > 0.1f)
                        {
                            using (Pen sp = new Pen(Gfx.A(c, _muteBlend), 2.8f))
                            {
                                sp.StartCap = LineCap.Round;
                                sp.EndCap = LineCap.Round;
                                g.DrawLine(sp, -10f, -10f, 10f, 10f);
                            }
                        }
                        break;

                    case OsdIcon.PlayPause:
                        FillTriangle(g, br, -10f, -8f, 10f, 16f, false);
                        g.FillRectangle(br, 2.5f, -8f, 3.2f, 16f);
                        g.FillRectangle(br, 7.5f, -8f, 3.2f, 16f);
                        break;

                    case OsdIcon.Next:
                        FillTriangle(g, br, -11f, -8f, 9f, 16f, false);
                        FillTriangle(g, br, -2f, -8f, 9f, 16f, false);
                        g.FillRectangle(br, 7.5f, -8f, 3f, 16f);
                        break;

                    case OsdIcon.Prev:
                        g.FillRectangle(br, -10.5f, -8f, 3f, 16f);
                        FillTriangle(g, br, -7f, -8f, 9f, 16f, true);
                        FillTriangle(g, br, 2f, -8f, 9f, 16f, true);
                        break;
                }
            }

            g.Restore(st);
        }

        private static void FillTriangle(Graphics g, Brush b, float x, float y, float w, float h, bool pointLeft)
        {
            PointF[] pts = pointLeft
                ? new PointF[] { new PointF(x + w, y), new PointF(x + w, y + h), new PointF(x, y + h / 2f) }
                : new PointF[] { new PointF(x, y), new PointF(x, y + h), new PointF(x + w, y + h / 2f) };
            g.FillPolygon(b, pts);
        }

        private static void DrawText(Graphics g, string s, Font f, Color c, float x, float y)
        {
            using (SolidBrush sh = new SolidBrush(Color.FromArgb(90, 0, 0, 0))) g.DrawString(s, f, sh, x, y + 1f);
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, x, y);
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Stop();
                _timer.Dispose();
                _backdrop.Dispose();
                _surface.Dispose();
                _fontTitle.Dispose();
                _fontArtist.Dispose();
                _fontValue.Dispose();
                _fontHint.Dispose();
                _fontButton.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
