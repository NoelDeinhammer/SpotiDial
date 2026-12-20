using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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

        private new const float Margin = 24f;
        private const float DialSize = 148f;
        private const float DialGap = 10f;
        private const float DialPillH = 48f;
        private const float ProgBarRowH = 22f;
        private const float CtrlBtnRowH = 32f;

        private enum AnimState { Hidden, Showing, Visible, Hiding }
        private enum OverlayDragMode { None, MoveWindow, VolumeBar, VolumeDial, Seek }

        private readonly FramePacer _pacer;
        private readonly Stopwatch _clock;
        private readonly BackdropCapture _backdrop;
        private readonly LayeredSurface _surface;
        private double _lastTickMs;
        private double _lastDragRenderMs;

        private readonly float _dpi;
        private float _userScale = 1f;
        private float _scale = 1f;
        private Color _accent = AppSettings.DefaultAccent;
        private Color _accentShown = AppSettings.DefaultAccent;
        private int _autoHideMs = 1600;
        private bool _alwaysShowOverlay;
        private bool _showTrackInfo = true;
        private OverlayIconMode _iconMode = OverlayIconMode.AlbumCover;
        private OverlayRevealMode _ctrlMode = OverlayRevealMode.Hover;
        private OverlayRevealMode _progMode = OverlayRevealMode.Hover;
        private bool _useCoverColor = true;
        private float _ctrlReveal;
        private float _progReveal;
        private TrackTimeline _timeline;
        private double _lastTimelinePollMs = -10000;
        private bool _timelinePollBusy;
        private RectangleF _btnPrevRect;
        private RectangleF _btnPlayRect;
        private RectangleF _btnNextRect;
        private RectangleF _volBarRect;
        private RectangleF _progBarRect;
        private PointF _dialCenter;
        private float _dialRadius;
        private int _hoveredCtrl = -1; // -1 none, 0 prev, 1 play/pause, 2 next
        private string _hoveredZone; // null, "volbar", "dial", "seek", "ctrl"
        private OverlayDragMode _dragMode = OverlayDragMode.None;
        private float _seekFrac = -1f;
        private double _lastVolDragPushMs;
        private float _lastVolDragSent = -1f;

        private readonly AudioReactiveMeter _audioMeter = new AudioReactiveMeter();
        private readonly float[] _liveSpec = new float[AudioReactiveMeter.SpectrumBands];
        private float _waveFlowPhase;
        private float _waveDispAmp = 0.08f;
        private float _waveEchoAmp = 0.04f;
        private float _waveRipple;
        private int _audioSensitivityPct = 150;

        // Album cover & extracted dominant color state
        private Bitmap _cover;
        private Bitmap _prevCover;
        private float _coverTransT = 1f;
        private bool _hasCoverColor;
        private Color _coverColor = AppSettings.DefaultAccent;
        private double _mediaOverlayUntilMs;

        private AnimState _state = AnimState.Hidden;
        private double _stateStartMs;
        private double _lastActivityMs;
        private float _opacity;
        private float _slide = 10f;
        private float _pop = 0.95f;
        private float _hoverGlow;
        private float _currentW = 336f;
        private float _currentH = 94f;

        private bool _found = true;
        private float _targetVolume = 0.5f;
        private float _displayVolume = 0.5f;
        private bool _muted;
        private float _muteBlend;
        private OsdIcon _icon = OsdIcon.Volume;
        private float _iconT = 1f;
        private string _actionText;

        // Now Playing track + fluid 120 FPS motion state
        private TrackInfo _track;
        private bool _isPreviewTrack;
        private string _prevTitle;
        private string _prevArtist;
        private float _trackTransT = 1f;
        private int _trackTransDir = 1;
        private double _marqueeStartMs;
        private double _eqPhase;
        private float _eqEnergy;
        private double _vinylAngle;
        private float _vinylSpeed;
        private float _armPos; // 0 = parked off record, 1 = engaged on grooves

        private bool _hasCustomPos;
        private int _cardX;
        private int _cardY;

        private bool _hovered;
        private bool _dragging;
        private bool _moveMode;
        private Point _dragStartMouse;
        private Point _dragStartCard;
        private bool _doneHovered;

        // Crisp physical-pixel Segoe UI Variable fonts
        private Font _fontTitle;
        private Font _fontPillTitle;
        private Font _fontArtist;
        private Font _fontValue;
        private Font _fontDialPct;
        private Font _fontDialSub;
        private Font _fontHint;
        private Font _fontButton;
        private float _fontBuiltScale = -1f;

        public event Action<int, int> PositionCommitted;
        public event Action HiddenIdle;
        public event Action<ActionKind> MediaActionClicked;
        public event Action<float> VolumeDragChanged;
        public event Action<float> VolumeDragCommitted;
        public event Action<double> SeekRequested;

        public bool IsOverlayVisible { get { return _state != AnimState.Hidden; } }

        public Bitmap CloneCover()
        {
            if (_cover == null) return null;
            try { return (Bitmap)_cover.Clone(); } catch { return null; }
        }

        internal void ReleaseIdleResources()
        {
            _surface.Release();
        }

        internal VolumeOsdForm(float dpiScale, BackdropCapture sharedBackdrop)
        {
            _dpi = dpiScale <= 0f ? 1f : dpiScale;
            _scale = _dpi;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;

            _clock = Stopwatch.StartNew();
            _backdrop = sharedBackdrop;
            _surface = new LayeredSurface();
            _pacer = new FramePacer(this, 120, OnTick);

            RebuildFonts();

            _currentW = TargetW;
            _currentH = TargetH;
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
            // Keep WDA_NONE so OBS, Discord screen share, and screenshots can capture the overlay!
            Native.TrySetCaptureExcluded(Handle, false);
        }

        private void RebuildFonts()
        {
            if (Math.Abs(_fontBuiltScale - _scale) < 0.01f) return;
            DisposeFonts();
            _fontTitle = Gfx.UiFont(14f, true, false, _scale);
            _fontPillTitle = Gfx.UiFont(13f, true, false, _scale);
            _fontArtist = Gfx.UiFont(11f, false, false, _scale);
            _fontValue = Gfx.UiFont(13f, true, false, _scale);
            _fontDialPct = Gfx.UiFont(26f, true, true, _scale);
            _fontDialSub = Gfx.UiFont(10f, true, false, _scale);
            _fontHint = Gfx.UiFont(11f, false, false, _scale);
            _fontButton = Gfx.UiFont(11f, true, false, _scale);
            _fontBuiltScale = _scale;
        }

        private void DisposeFonts()
        {
            if (_fontTitle != null) { _fontTitle.Dispose(); _fontTitle = null; }
            if (_fontPillTitle != null) { _fontPillTitle.Dispose(); _fontPillTitle = null; }
            if (_fontArtist != null) { _fontArtist.Dispose(); _fontArtist = null; }
            if (_fontValue != null) { _fontValue.Dispose(); _fontValue = null; }
            if (_fontDialPct != null) { _fontDialPct.Dispose(); _fontDialPct = null; }
            if (_fontDialSub != null) { _fontDialSub.Dispose(); _fontDialSub = null; }
            if (_fontHint != null) { _fontHint.Dispose(); _fontHint = null; }
            if (_fontButton != null) { _fontButton.Dispose(); _fontButton = null; }
        }

        #region Per-Layout Dimensions & Hit Testing

        private bool ShouldShowTrackRow
        {
            get { return _showTrackInfo && (_track.HasTrack || _isPreviewTrack) && !_moveMode; }
        }

        private float GetLayoutWidth(OverlayIconMode mode)
        {
            switch (mode)
            {
                case OverlayIconMode.SpotifyLogo: return 284f;
                case OverlayIconMode.VolumeKnob: return 264f;
                case OverlayIconMode.Vinyl: return 190f;
                case OverlayIconMode.Equalizer: return 328f;
                case OverlayIconMode.Waveform: return 328f;
                default: return 336f;
            }
        }

        private bool HasValidTimeline
        {
            get { return _showTrackInfo && !_moveMode && (_isPreviewTrack || (_timeline.HasTimeline && _timeline.DurationSec > 1.0)); }
        }

        private bool ShouldShowProgressTarget
        {
            get { return HasValidTimeline && (_progMode == OverlayRevealMode.Always || (_progMode == OverlayRevealMode.Hover && _hovered)); }
        }

        private bool ShouldShowControlsTarget
        {
            get { return !_moveMode && _found && (_ctrlMode == OverlayRevealMode.Always || (_ctrlMode == OverlayRevealMode.Hover && _hovered)); }
        }

        private float MaxExtraH
        {
            get
            {
                float h = 0f;
                if (_progMode != OverlayRevealMode.Off) h += ProgBarRowH;
                if (_ctrlMode != OverlayRevealMode.Off) h += CtrlBtnRowH;
                return h;
            }
        }

        private float ExtraProgH { get { return ProgBarRowH * _progReveal; } }
        private float ExtraCtrlH { get { return CtrlBtnRowH * _ctrlReveal; } }
        private float CurrentExtraH { get { return ExtraProgH + ExtraCtrlH; } }

        private float GetLayoutMaxHeight(OverlayIconMode mode)
        {
            float baseH;
            switch (mode)
            {
                case OverlayIconMode.SpotifyLogo: baseH = 54f; break;
                case OverlayIconMode.VolumeKnob: baseH = DialSize + DialGap + DialPillH; break;
                case OverlayIconMode.Vinyl: baseH = 244f; break;
                case OverlayIconMode.Equalizer: baseH = 106f; break;
                case OverlayIconMode.Waveform: baseH = 102f; break;
                default: baseH = 94f; break;
            }
            return baseH + MaxExtraH;
        }

        private float TargetW { get { return GetLayoutWidth(_iconMode); } }

        private float TargetH
        {
            get
            {
                bool track = ShouldShowTrackRow;
                float extra = (ShouldShowProgressTarget ? ProgBarRowH : 0f) + (ShouldShowControlsTarget ? CtrlBtnRowH : 0f);
                switch (_iconMode)
                {
                    case OverlayIconMode.SpotifyLogo: return (track ? 54f : 44f) + extra;
                    case OverlayIconMode.VolumeKnob:
                        {
                            float pill = (track ? DialPillH : 0f) + extra;
                            return DialSize + (pill > 0.5f ? (DialGap + pill) : 0f);
                        }
                    case OverlayIconMode.Vinyl: return (track ? 244f : 192f) + extra;
                    case OverlayIconMode.Equalizer: return (track ? 106f : 78f) + extra;
                    case OverlayIconMode.Waveform: return (track ? 102f : 74f) + extra;
                    default: return (track ? 94f : 74f) + extra;
                }
            }
        }

        private Color EffectiveAccent
        {
            get
            {
                if (_useCoverColor)
                {
                    if (_hasCoverColor) return _coverColor;
                    if (_isPreviewTrack) return Color.FromArgb(255, 168, 85, 247);
                }
                return _accent;
            }
        }

        public bool HasCoverColor { get { return _hasCoverColor; } }
        public Color CurrentCoverColor { get { return _coverColor; } }

        private float LogicalBoxW { get { return GetLayoutWidth(_iconMode); } }
        private float LogicalMaxH { get { return GetLayoutMaxHeight(_iconMode); } }
        private int CanvasPixelW { get { return (int)Math.Ceiling((LogicalBoxW + Margin * 2f) * _scale); } }
        private int CanvasPixelH { get { return (int)Math.Ceiling((LogicalMaxH + Margin * 2f + 8f) * _scale); } }
        public Size CardPixelSize { get { return new Size((int)Math.Round(LogicalBoxW * _scale), (int)Math.Round(LogicalMaxH * _scale)); } }
        public Point CardPosition { get { return new Point(_cardX, _cardY); } }
        public bool HasCustomPosition { get { return _hasCustomPos; } }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, _ctrlMode, _progMode, _alwaysShowOverlay, _audioSensitivityPct);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, _alwaysShowOverlay, _audioSensitivityPct);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, _audioSensitivityPct);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent)
        {
            bool layoutChanged = (iconMode != _iconMode || controlsMode != _ctrlMode || progressMode != _progMode);
            bool prevAlways = _alwaysShowOverlay;

            _accent = accent;
            _userScale = Math.Max(0.7f, Math.Min(1.6f, scalePercent / 100f));
            _scale = _userScale * _dpi;
            _autoHideMs = Math.Max(300, autoHideMs);
            _alwaysShowOverlay = alwaysShowOverlay;
            _audioSensitivityPct = Math.Max(50, Math.Min(300, audioSensitivityPercent));
            _audioMeter.Sensitivity = _audioSensitivityPct / 100f;
            _showTrackInfo = showTrackInfo;
            _iconMode = iconMode;
            _useCoverColor = useCoverColor;
            _ctrlMode = controlsMode;
            _progMode = progressMode;

            RebuildFonts();

            if (layoutChanged)
            {
                _ctrlReveal = ShouldShowControlsTarget ? 1f : 0f;
                _progReveal = ShouldShowProgressTarget ? 1f : 0f;
                _currentW = TargetW;
                _currentH = TargetH;
            }

            if (prevAlways && !alwaysShowOverlay)
            {
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
            }

            Size = new Size(CanvasPixelW, CanvasPixelH);
            EnsureValidPosition();
            if (_state != AnimState.Hidden)
            {
                if (layoutChanged) _backdrop.CaptureSingleExcluding(Handle, CurrentCardScreenRect());
                if (_progMode != OverlayRevealMode.Off) RequestTimelinePoll(true);
                WakeLoop();
                RenderLayered();
            }
        }

        public void EnsureAlwaysVisible()
        {
            if (!_alwaysShowOverlay) return;
            if (_state == AnimState.Hidden || _state == AnimState.Hiding)
            {
                SpotifyAudioState st = SpotifyAudioController.GetState();
                ShowVolume(st);
            }
            else
            {
                WakeLoop();
            }
        }

        public void HideImmediately()
        {
            if (_state == AnimState.Hidden) return;
            _state = AnimState.Hidden;
            _opacity = 0f;
            _isPreviewTrack = false;
            _audioMeter.SetActive(false);
            _pacer.Stop();
            Hide();
            ReleaseIdleResources();
            Action idle = HiddenIdle;
            if (idle != null) idle();
        }

        private void WakeLoop()
        {
            if (!_pacer.IsRunning && _state != AnimState.Hidden)
            {
                _lastTickMs = _clock.Elapsed.TotalMilliseconds;
                _pacer.Start();
            }
        }

        public void SetAlbumArt(Bitmap cover, bool hasColor, Color dominantColor)
        {
            if (_prevCover != null) { _prevCover.Dispose(); _prevCover = null; }

            if (_cover != null && _state != AnimState.Hidden)
            {
                _prevCover = _cover;
                _coverTransT = 0f;
            }
            else
            {
                if (_cover != null) _cover.Dispose();
                _coverTransT = 1f;
            }

            _cover = cover;
            _hasCoverColor = hasColor;
            if (hasColor) _coverColor = dominantColor;

            if (_state != AnimState.Hidden)
            {
                WakeLoop();
                RenderLayered();
            }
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
            else if (_state != AnimState.Hidden)
            {
                WakeLoop();
                RenderLayered();
            }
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

        private RectangleF CurrentBoundsLogical()
        {
            float yOff = LogicalMaxH - _currentH; // keep bottom edge grounded when expanding on hover
            float xOff = (LogicalBoxW - _currentW) * 0.5f;
            return new RectangleF(Margin + xOff, Margin + yOff, _currentW, _currentH);
        }

        private Rectangle CurrentCardScreenRect()
        {
            int slidePx = (int)Math.Round(_slide * _scale);
            int w = (int)Math.Round(_currentW * _scale);
            int h = (int)Math.Round(_currentH * _scale);
            int xShift = (int)Math.Round((LogicalBoxW - _currentW) * 0.5f * _scale);
            int yShift = (int)Math.Round((LogicalMaxH - _currentH) * _scale);
            return new Rectangle(_cardX + xShift, _cardY + yShift + slidePx, w, h);
        }

        private RectangleF GetDoneButtonRect()
        {
            RectangleF b = CurrentBoundsLogical();
            switch (_iconMode)
            {
                case OverlayIconMode.VolumeKnob:
                    return new RectangleF(b.X + (b.Width - 62f) * 0.5f, b.Y + DialSize * 0.5f + 8f, 62f, 24f);
                case OverlayIconMode.Vinyl:
                    return new RectangleF(b.X + (b.Width - 68f) * 0.5f, b.Bottom - 36f, 68f, 24f);
                case OverlayIconMode.SpotifyLogo:
                    return new RectangleF(b.Right - 64f, b.Y + (b.Height - 24f) * 0.5f, 56f, 24f);
                default:
                    return new RectangleF(b.Right - 72f, b.Y + 12f, 56f, 24f);
            }
        }

        private bool HitTestInteractive(PointF p)
        {
            RectangleF b = CurrentBoundsLogical();
            if (_iconMode == OverlayIconMode.VolumeKnob)
            {
                RectangleF dial = new RectangleF(b.X + (b.Width - DialSize) * 0.5f, b.Y, DialSize, DialSize);
                float dx = p.X - (dial.X + DialSize * 0.5f);
                float dy = p.Y - (dial.Y + DialSize * 0.5f);
                if (dx * dx + dy * dy <= (DialSize * 0.5f) * (DialSize * 0.5f)) return true;
                if (ShouldShowTrackRow || CurrentExtraH > 1f)
                {
                    float pillH = (ShouldShowTrackRow ? DialPillH : 0f) + CurrentExtraH;
                    return new RectangleF(b.X, dial.Bottom + DialGap, b.Width, pillH).Contains(p);
                }
                return false;
            }
            return b.Contains(p);
        }

        #endregion

        #region Public Show / Track API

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
                _timeline = new TrackTimeline();
                if (_progMode != OverlayRevealMode.Off) RequestTimelinePoll(true);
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
                WakeLoop();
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
            _mediaOverlayUntilMs = _clock.Elapsed.TotalMilliseconds + 850.0;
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
                _accentShown = EffectiveAccent;
                _ctrlReveal = ShouldShowControlsTarget ? 1f : 0f;
                _progReveal = ShouldShowProgressTarget ? 1f : 0f;
                _currentW = TargetW;
                _currentH = TargetH;
                _marqueeStartMs = _clock.Elapsed.TotalMilliseconds;
                if (_progMode != OverlayRevealMode.Off) RequestTimelinePoll(true);
                bool playing = (_isPreviewTrack || _track.IsPlaying) && !_muted && _displayVolume > 0.01f;
                _armPos = playing ? 1f : 0f;
                _vinylSpeed = playing ? 58f : 0f;
                _eqEnergy = playing ? 1f : 0f;
            }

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
            if (_targetVolume <= 0.01f) { _targetVolume = 0.65f; _displayVolume = 0.65f; }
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
                _slide = 10f;
                _pop = 0.95f;
                _state = AnimState.Showing;
                _stateStartMs = now;

                // Capture clean blurred backdrop ONCE before showing (zero mid-animation stutter!)
                _backdrop.CaptureSingle(CurrentCardScreenRect());

                if (!Visible) Show();
            }
            else if (_state == AnimState.Hiding)
            {
                _state = AnimState.Showing;
                _stateStartMs = now - _opacity * 190.0;
            }

            if (!_pacer.IsRunning)
            {
                _lastTickMs = now;
                _pacer.Start();
                RenderLayered();
            }
            else if (now - _lastTickMs >= 8.3)
            {
                // Advance animation even under a flood of rapid volume ticks (prevents freeze!)
                OnTick();
            }
        }

        #endregion

        #region Silky 120 FPS Animation Loop

        private void OnTick()
        {
            if (_dragging) return;

            double now = _clock.Elapsed.TotalMilliseconds;
            float dt = (float)Math.Min(0.05, Math.Max(0.0005, (now - _lastTickMs) / 1000.0));
            _lastTickMs = now;

            float volSpeed = Math.Abs(_targetVolume - _displayVolume) > 0.15f ? 11.5f : 20f;
            _displayVolume = Gfx.Approach(_displayVolume, _targetVolume, dt, volSpeed);
            _muteBlend = Gfx.Approach(_muteBlend, _muted ? 1f : 0f, dt, 14f);
            _hoverGlow = Gfx.Approach(_hoverGlow, (_hovered || _moveMode) ? 1f : 0f, dt, 14f);
            _ctrlReveal = Gfx.Approach(_ctrlReveal, ShouldShowControlsTarget ? 1f : 0f, dt, 16f);
            _progReveal = Gfx.Approach(_progReveal, ShouldShowProgressTarget ? 1f : 0f, dt, 16f);
            _iconT = Gfx.Approach(_iconT, 1f, dt, 18f);
            _accentShown = Gfx.Lerp(_accentShown, EffectiveAccent, 1f - (float)Math.Exp(-dt * 11f));
            _currentW = Gfx.Approach(_currentW, TargetW, dt, 16f);
            _currentH = Gfx.Approach(_currentH, TargetH, dt, 16f);

            if (_progMode != OverlayRevealMode.Off && !_isPreviewTrack && _track.HasTrack && now - _lastTimelinePollMs >= 1500.0)
            {
                RequestTimelinePoll(false);
            }

            if (_trackTransT < 1f) _trackTransT = Math.Min(1f, _trackTransT + dt * 3.6f);

            if (_coverTransT < 1f)
            {
                _coverTransT = Math.Min(1f, _coverTransT + dt * 3.8f);
                if (_coverTransT >= 1f && _prevCover != null)
                {
                    _prevCover.Dispose();
                    _prevCover = null;
                }
            }

            bool mediaPlaying = (_isPreviewTrack || _track.IsPlaying) && !_muted && _displayVolume > 0.01f;
            bool wantMeter = _state != AnimState.Hidden && mediaPlaying &&
                (_iconMode == OverlayIconMode.Equalizer || _iconMode == OverlayIconMode.Waveform);
            _audioMeter.SetActive(wantMeter);
            _eqEnergy = Gfx.Approach(_eqEnergy, mediaPlaying ? 1f : 0f, dt, 10f);
            if (_eqEnergy > 0.01f) _eqPhase += dt * 7.6;

            // Silky-smooth wave ribbon envelope updated at full 120 FPS (zero oscilloscope shaking!)
            if (_iconMode == OverlayIconMode.Waveform)
            {
                float bass, mid, treble, energy;
                bool liveWave = _audioMeter.CopyWaveEnergies(out bass, out mid, out treble, out energy);
                float tgtAmp = liveWave ? Gfx.Clamp01(bass * 0.65f + mid * 0.35f)
                             : (_isPreviewTrack ? (0.55f * _eqEnergy) : 0.06f * _eqEnergy);
                float tgtEcho = liveWave ? Gfx.Clamp01(mid * 0.68f + treble * 0.32f)
                              : (_isPreviewTrack ? (0.38f * _eqEnergy) : 0.0f);
                float tgtRipple = liveWave ? treble : (_isPreviewTrack ? 0.25f * _eqEnergy : 0f);
                _waveDispAmp = Gfx.Approach(_waveDispAmp, tgtAmp, dt, tgtAmp > _waveDispAmp ? 12f : 5.5f);
                _waveEchoAmp = Gfx.Approach(_waveEchoAmp, tgtEcho, dt, tgtEcho > _waveEchoAmp ? 11f : 5.0f);
                _waveRipple = Gfx.Approach(_waveRipple, tgtRipple, dt, 7f);
                float flowRate = liveWave ? (2.2f + energy * 3.0f) : (_isPreviewTrack ? 3.2f : 1.0f);
                _waveFlowPhase += dt * flowRate;
            }

            // Smooth vinyl spin + swinging turntable tonearm!
            float targetVinylSpeed = mediaPlaying ? 62f : 0f;
            _vinylSpeed = Gfx.Approach(_vinylSpeed, targetVinylSpeed, dt, 5f);
            if (_vinylSpeed > 0.1f) _vinylAngle = (_vinylAngle + _vinylSpeed * dt) % 360.0;
            _armPos = Gfx.Approach(_armPos, mediaPlaying ? 1f : 0f, dt, 8f);

            if (_state == AnimState.Showing)
            {
                float t = (float)Math.Min(1.0, (now - _stateStartMs) / 190.0);
                float eased = Gfx.EaseOutCubic(t);
                _opacity = eased;
                _slide = (1f - eased) * 10f;
                _pop = 0.95f + 0.05f * eased;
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
                if (!_alwaysShowOverlay && !_moveMode && !_hovered && (now - _lastActivityMs) >= _autoHideMs)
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
                    _stateStartMs = now - _opacity * 190.0;
                }
                else
                {
                    float t = (float)Math.Min(1.0, (now - _stateStartMs) / 220.0);
                    float eased = Gfx.EaseInCubic(t);
                    _opacity = 1f - eased;
                    _slide = eased * 8f;
                    _pop = 1f - eased * 0.03f;
                    if (t >= 1f)
                    {
                        _state = AnimState.Hidden;
                        _opacity = 0f;
                        _isPreviewTrack = false;
                        _audioMeter.SetActive(false);
                        _pacer.Stop();
                        Hide();
                        ReleaseIdleResources();
                        Action idle = HiddenIdle;
                        if (idle != null) idle();
                        return;
                    }
                }
            }

            RenderLayered();

            // When pinned Always-On and completely settled/paused, park the frame pacer to keep idle CPU at ~0%
            if (_alwaysShowOverlay && _state == AnimState.Visible && !_moveMode && !mediaPlaying &&
                _trackTransT >= 1f && _coverTransT >= 1f && _iconT >= 1f &&
                _vinylSpeed <= 0.2f && _eqEnergy <= 0.02f &&
                Math.Abs(_armPos) <= 0.01f &&
                Math.Abs(_displayVolume - _targetVolume) <= 0.001f &&
                Math.Abs(_muteBlend - (_muted ? 1f : 0f)) <= 0.002f &&
                Math.Abs(_hoverGlow - (_hovered ? 1f : 0f)) <= 0.002f &&
                Math.Abs(_ctrlReveal - (ShouldShowControlsTarget ? 1f : 0f)) <= 0.002f &&
                Math.Abs(_progReveal - (ShouldShowProgressTarget ? 1f : 0f)) <= 0.002f &&
                Math.Abs(_currentW - TargetW) <= 0.1f && Math.Abs(_currentH - TargetH) <= 0.1f &&
                Math.Abs(_accentShown.R - EffectiveAccent.R) + Math.Abs(_accentShown.G - EffectiveAccent.G) + Math.Abs(_accentShown.B - EffectiveAccent.B) <= 2)
            {
                _pacer.Stop();
            }
        }

        #endregion

        #region Mouse & Drag (with real-time live backdrop)

        private PointF ToLogical(Point p) { return new PointF(p.X / _scale, p.Y / _scale); }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Cursor = Cursors.SizeAll;
            WakeLoop();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_dragging && _dragMode == OverlayDragMode.None)
            {
                _hovered = false;
                _doneHovered = false;
                _hoveredCtrl = -1;
                _hoveredZone = null;
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                Cursor = Cursors.Default;
                WakeLoop();
            }
        }

        private int HitTestPlaybackButton(PointF p)
        {
            if (_moveMode || _ctrlReveal < 0.35f) return -1;
            if (!_btnPrevRect.IsEmpty && _btnPrevRect.Contains(p)) return 0;
            if (!_btnPlayRect.IsEmpty && _btnPlayRect.Contains(p)) return 1;
            if (!_btnNextRect.IsEmpty && _btnNextRect.Contains(p)) return 2;
            return -1;
        }

        private bool HitTestSeekBar(PointF p)
        {
            if (_moveMode || !HasValidTimeline || _progReveal < 0.35f || _progBarRect.IsEmpty) return false;
            return new RectangleF(_progBarRect.X - 4f, _progBarRect.Y - 7f, _progBarRect.Width + 8f, _progBarRect.Height + 14f).Contains(p);
        }

        private bool HitTestVolumeBar(PointF p)
        {
            if (_moveMode || _volBarRect.IsEmpty) return false;
            bool bigMeter = (_iconMode == OverlayIconMode.Equalizer || _iconMode == OverlayIconMode.Waveform);
            float padY = bigMeter ? 2f : 8f;
            return new RectangleF(_volBarRect.X - 4f, _volBarRect.Y - padY, _volBarRect.Width + 8f, _volBarRect.Height + padY * 2f).Contains(p);
        }

        private bool HitTestDialRing(PointF p)
        {
            if (_moveMode || _iconMode != OverlayIconMode.VolumeKnob || _dialRadius < 20f) return false;
            float dx = p.X - _dialCenter.X;
            float dy = p.Y - _dialCenter.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            return dist >= _dialRadius * 0.42f && dist <= _dialRadius * 1.03f;
        }

        private float VolumeFromBarPoint(PointF p)
        {
            return Gfx.Clamp01((p.X - _volBarRect.X) / Math.Max(1f, _volBarRect.Width));
        }

        private float SeekFromBarPoint(PointF p)
        {
            return Gfx.Clamp01((p.X - _progBarRect.X) / Math.Max(1f, _progBarRect.Width));
        }

        private float VolumeFromDialPoint(PointF p)
        {
            double deg = Math.Atan2(p.Y - _dialCenter.Y, p.X - _dialCenter.X) * 180.0 / Math.PI;
            if (deg < 0.0) deg += 360.0;
            // Active sweep runs 135° (bottom-left, 0%) clockwise 270° to 45° (bottom-right, 100%)
            double rel = deg - 135.0;
            if (rel < 0.0) rel += 360.0;
            if (rel <= 270.0) return Gfx.Clamp01((float)(rel / 270.0));
            // Clamp dead zone (270°..360° -> bottom gap) to nearest endpoint
            return (rel < 315.0) ? 1f : 0f;
        }

        private void ApplyLiveVolumeDrag(float level, bool forceEmit)
        {
            level = (float)Math.Round(Gfx.Clamp01(level), 2);
            _found = true;
            _targetVolume = level;
            _displayVolume = level;
            _muted = false;
            _muteBlend = 0f;
            _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

            double now = _clock.Elapsed.TotalMilliseconds;
            if (forceEmit || Math.Abs(level - _lastVolDragSent) >= 0.005f && (now - _lastVolDragPushMs >= 10.0))
            {
                _lastVolDragSent = level;
                _lastVolDragPushMs = now;
                Action<float> handler = VolumeDragChanged;
                if (handler != null) handler(level);
            }
            RenderLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            PointF p = ToLogical(e.Location);

            if (e.Button == MouseButtons.Right && _moveMode) { ExitMoveMode(); return; }
            if (e.Button != MouseButtons.Left) return;
            if (_moveMode && GetDoneButtonRect().Contains(p)) { ExitMoveMode(); return; }

            int ctrlHit = HitTestPlaybackButton(p);
            if (ctrlHit >= 0)
            {
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                ActionKind act = ctrlHit == 0 ? ActionKind.PrevTrack : (ctrlHit == 1 ? ActionKind.PlayPause : ActionKind.NextTrack);
                Action<ActionKind> handler = MediaActionClicked;
                if (handler != null) handler(act);
                RequestTimelinePoll(true);
                RenderLayered();
                return;
            }

            if (HitTestSeekBar(p))
            {
                _dragMode = OverlayDragMode.Seek;
                _seekFrac = SeekFromBarPoint(p);
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                Capture = true;
                RenderLayered();
                return;
            }

            if (HitTestVolumeBar(p))
            {
                _dragMode = OverlayDragMode.VolumeBar;
                _lastVolDragSent = -1f;
                Capture = true;
                ApplyLiveVolumeDrag(VolumeFromBarPoint(p), true);
                return;
            }

            if (HitTestDialRing(p))
            {
                _dragMode = OverlayDragMode.VolumeDial;
                _lastVolDragSent = -1f;
                Capture = true;
                ApplyLiveVolumeDrag(VolumeFromDialPoint(p), true);
                return;
            }

            if (HitTestInteractive(p))
            {
                _dragging = true;
                _dragMode = OverlayDragMode.MoveWindow;
                _dragStartMouse = Control.MousePosition;
                _dragStartCard = new Point(_cardX, _cardY);
                Capture = true;
                _backdrop.CaptureAtlasExcluding(Handle);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            PointF pt = ToLogical(e.Location);

            if (_dragMode == OverlayDragMode.Seek)
            {
                _seekFrac = SeekFromBarPoint(pt);
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                RenderLayered();
                return;
            }

            if (_dragMode == OverlayDragMode.VolumeBar)
            {
                ApplyLiveVolumeDrag(VolumeFromBarPoint(pt), false);
                return;
            }

            if (_dragMode == OverlayDragMode.VolumeDial)
            {
                ApplyLiveVolumeDrag(VolumeFromDialPoint(pt), false);
                return;
            }

            if (_dragging)
            {
                Point cur = Control.MousePosition;
                _cardX = _dragStartCard.X + (cur.X - _dragStartMouse.X);
                _cardY = _dragStartCard.Y + (cur.Y - _dragStartMouse.Y);
                _hasCustomPos = true;

                double now = _clock.Elapsed.TotalMilliseconds;
                if (now - _lastDragRenderMs >= 6.0)
                {
                    _lastDragRenderMs = now;
                    RenderLayered();
                }
                return;
            }

            if (_moveMode)
            {
                bool over = GetDoneButtonRect().Contains(pt);
                if (over != _doneHovered)
                {
                    _doneHovered = over;
                    Cursor = over ? Cursors.Hand : Cursors.SizeAll;
                    RenderLayered();
                }
                return;
            }

            int newCtrl = HitTestPlaybackButton(pt);
            string newZone = newCtrl >= 0 ? "ctrl"
                           : (HitTestSeekBar(pt) ? "seek"
                           : (HitTestVolumeBar(pt) ? "volbar"
                           : (HitTestDialRing(pt) ? "dial" : null)));
            if (newCtrl != _hoveredCtrl || newZone != _hoveredZone)
            {
                _hoveredCtrl = newCtrl;
                _hoveredZone = newZone;
                Cursor = (newZone == "ctrl" || newZone == "seek" || newZone == "dial") ? Cursors.Hand
                       : (newZone == "volbar" ? Cursors.SizeWE : Cursors.SizeAll);
                RenderLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;

            if (_dragMode == OverlayDragMode.Seek)
            {
                float frac = Gfx.Clamp01(_seekFrac);
                _dragMode = OverlayDragMode.None;
                _seekFrac = -1f;
                Capture = false;
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

                if (!_isPreviewTrack && _timeline.HasTimeline && _timeline.DurationSec > 1.0)
                {
                    double targetSec = frac * _timeline.DurationSec;
                    _timeline.PositionSec = targetSec;
                    _timeline.LastUpdatedUtc = DateTime.UtcNow;
                    Action<double> seekHandler = SeekRequested;
                    if (seekHandler != null) seekHandler(targetSec);
                }
                RenderLayered();
                return;
            }

            if (_dragMode == OverlayDragMode.VolumeBar || _dragMode == OverlayDragMode.VolumeDial)
            {
                float finalVol = _targetVolume;
                _dragMode = OverlayDragMode.None;
                Capture = false;
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                Action<float> commit = VolumeDragCommitted;
                if (commit != null) commit(finalVol);
                RenderLayered();
                return;
            }

            if (!_dragging) return;

            _dragging = false;
            _dragMode = OverlayDragMode.None;
            Capture = false;
            Point p = ClampToScreens(new Point(_cardX, _cardY));
            _cardX = p.X;
            _cardY = p.Y;
            _hasCustomPos = true;
            _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

            if (!_backdrop.BakeSingleFromAtlas(CurrentCardScreenRect()))
            {
                _backdrop.CaptureSingleExcluding(Handle, CurrentCardScreenRect());
            }
            _backdrop.ReleaseAtlas();
            MemoryOptimizer.TrimIdle(false);

            Action<int, int> handler = PositionCommitted;
            if (handler != null) handler(_cardX, _cardY);
            RenderLayered();
        }

        #endregion

        #region Master Render Dispatch (6 completely distinct layouts!)

        private void RenderLayered()
        {
            if (!IsHandleCreated || _opacity <= 0.003f) return;

            Bitmap bmp = _surface.BeginDraw(CanvasPixelW, CanvasPixelH);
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
                    g.ScaleTransform(_scale, _scale);

                    RectangleF bounds = CurrentBoundsLogical();

                    if (Math.Abs(_pop - 1f) > 0.001f)
                    {
                        float cx = bounds.X + bounds.Width * 0.5f;
                        float cy = bounds.Y + bounds.Height * 0.5f;
                        g.TranslateTransform(cx, cy);
                        g.ScaleTransform(_pop, _pop);
                        g.TranslateTransform(-cx, -cy);
                    }

                    double now = _clock.Elapsed.TotalMilliseconds;
                    Color mutedCol = Color.FromArgb(255, 228, 92, 92);
                    Color accent = _found ? Gfx.Lerp(_accentShown, mutedCol, _muteBlend) : Color.FromArgb(255, 148, 154, 166);
                    _btnPrevRect = RectangleF.Empty;
                    _btnPlayRect = RectangleF.Empty;
                    _btnNextRect = RectangleF.Empty;
                    _volBarRect = RectangleF.Empty;
                    _progBarRect = RectangleF.Empty;
                    _dialRadius = 0f;

                    switch (_iconMode)
                    {
                        case OverlayIconMode.SpotifyLogo:
                            DrawCompactCapsuleLayout(g, bounds, accent, now);
                            break;
                        case OverlayIconMode.VolumeKnob:
                            DrawRotaryDialLayout(g, bounds, accent, now);
                            break;
                        case OverlayIconMode.Vinyl:
                            DrawTurntableLayout(g, bounds, accent, now);
                            break;
                        case OverlayIconMode.Equalizer:
                            DrawSpectrumLayout(g, bounds, accent, now);
                            break;
                        case OverlayIconMode.Waveform:
                            DrawWaveformLayout(g, bounds, accent, now);
                            break;
                        default:
                            DrawAlbumCardLayout(g, bounds, accent, now);
                            break;
                    }
                }
            }
            finally
            {
                _surface.UnbindForGdiText();
            }

            int m = (int)Math.Round(Margin * _scale);
            Point pos = new Point(_cardX - m, _cardY - m + (int)Math.Round(_slide * _scale));
            byte alpha = (byte)Gfx.Clamp((int)Math.Round(_opacity * 255f), 0, 255);
            _surface.Present(Handle, pos, alpha);
        }

        private void DrawGlassCard(Graphics g, RectangleF card, RectangleF bounds, float radius)
        {
            Rectangle screenRect = LogicalToScreenRect(card, bounds);
            Gfx.DrawShadowOutside(g, card, radius, 0.9f);
            LiquidGlass.DrawGlassBase(g, card, radius, _backdrop, screenRect, _dragging, Color.FromArgb(196, 20, 22, 26), _accentShown, 0, false);
            LiquidGlass.DrawGlassRim(g, card, radius, -90f, 1f);

            if (_hoverGlow > 0.02f)
            {
                using (GraphicsPath p = Gfx.RoundRect(card, radius))
                using (Pen pen = new Pen(Color.FromArgb((int)(52 * _hoverGlow), 255, 255, 255), 1.15f))
                {
                    g.DrawPath(pen, p);
                }
            }
        }

        private float DrawTopRightValueOrDone(Graphics g, RectangleF card, float rightPad, float topY, Color accent)
        {
            if (_moveMode)
            {
                RectangleF doneRect = GetDoneButtonRect();
                Color btn = _doneHovered ? Gfx.Lighten(_accentShown, 0.12f) : _accentShown;
                using (GraphicsPath bp = Gfx.RoundRect(doneRect, 7f))
                using (SolidBrush bb = new SolidBrush(btn))
                {
                    g.FillPath(bb, bp);
                }
                using (StringFormat csf = CenterFormat())
                {
                    Gfx.DrawCrispText(g, Lang.T("osd.done"), _fontButton, Gfx.ContrastText(btn), doneRect, _scale, csf);
                }
                return doneRect.X - 8f;
            }

            string valueText = (_actionText != null) ? _actionText
                             : (!_found ? "--"
                             : (_muted ? Lang.T("osd.muted") : ((int)Math.Round(_displayVolume * 100f)).ToString() + "%"));
            Color vc = Gfx.Lerp(Color.FromArgb(246, 248, 250), Color.FromArgb(255, 236, 110, 110), _muteBlend);
            float vw = Gfx.MeasureCrispWidth(g, valueText, _fontValue, _scale);
            float vx = card.Right - rightPad - vw;
            Gfx.DrawCrispText(g, valueText, _fontValue, vc, vx, topY, _scale);
            return vx - 8f;
        }

        #endregion

        #region Layout 1: Album Card (Classic Horizontal)

        private void DrawAlbumCardLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 18f);
            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);

            float badgeSize = ShouldShowTrackRow ? 54f : 46f;
            RectangleF covR = new RectangleF(top.X + 14f, top.Y + (top.Height - badgeSize) * 0.5f, badgeSize, badgeSize);
            bool mediaFlash = (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs) || _muteBlend > 0.15f;

            if (_cover != null || _isPreviewTrack) DrawAlbumCoverBadge(g, covR, now, mediaFlash);
            else DrawSpotifyDot(g, covR, accent);

            float cx = covR.Right + 14f;
            float right = top.Right - 18f;

            if (!_found && !_moveMode && !ShouldShowTrackRow)
            {
                Gfx.DrawCrispText(g, "Spotify", _fontTitle, Color.FromArgb(246, 248, 250), cx, top.Y + 17f, _scale);
                Gfx.DrawCrispText(g, Lang.T("osd.nosession"), _fontHint, Color.FromArgb(164, 170, 182), cx, top.Y + 39f, _scale);
                return;
            }

            float rightLimit = DrawTopRightValueOrDone(g, top, 18f, top.Y + 14f, accent);

            if (ShouldShowTrackRow)
            {
                DrawTrackLines(g, cx, rightLimit, right, top.Y + 13f, top.Y + 35f, true, accent, now);
            }
            else
            {
                string leftTitle = _moveMode ? Lang.T("osd.dragplace")
                                 : ((_hovered && _actionText == null) ? Lang.T("osd.dragmove") : "Spotify");
                Font leftFont = (_moveMode || (_hovered && _actionText == null)) ? _fontHint : _fontTitle;
                float leftY = (_moveMode || (_hovered && _actionText == null)) ? (top.Y + 16f) : (top.Y + 14f);
                DrawSingleTrimmed(g, leftTitle, leftFont, Color.FromArgb(246, 248, 250), cx, leftY, Math.Max(40f, rightLimit - cx));
            }

            DrawHorizontalBar(g, new RectangleF(cx, top.Bottom - 20f, right - cx, 5f), accent);
            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, 16f, accent);
        }

        #endregion

        #region Layout 2: Compact Floating Capsule (Dynamic-Island inspired)

        private void DrawCompactCapsuleLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);
            float rad = extra > 2f ? Math.Min(22f, top.Height * 0.5f) : (card.Height * 0.5f);
            DrawGlassCard(g, card, card, rad);

            // Small circular Spotify badge left
            float dotSize = top.Height - 16f;
            RectangleF dot = new RectangleF(top.X + 8f, top.Y + 8f, dotSize, dotSize);
            DrawSpotifyDot(g, dot, accent);

            float cx = dot.Right + 11f;
            float rightLimit = DrawTopRightValueOrDone(g, top, 15f, top.Y + (top.Height - 18f) * 0.5f, accent);
            float midW = Math.Max(40f, rightLimit - cx);

            if (ShouldShowTrackRow && !_moveMode)
            {
                string curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
                double marqueeAgeSec = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);
                DrawClippedMarquee(g, curTitle, _fontPillTitle, Color.FromArgb(246, 248, 250),
                    new RectangleF(cx, top.Y + 8f, midW, 19f), 0f, marqueeAgeSec);
                DrawHorizontalBar(g, new RectangleF(cx, top.Bottom - 14f, midW, 4f), accent);
            }
            else if (_moveMode)
            {
                DrawSingleTrimmed(g, Lang.T("osd.dragplace"), _fontHint, Color.FromArgb(220, 224, 232), cx, top.Y + (top.Height - 16f) * 0.5f, midW);
            }
            else
            {
                DrawHorizontalBar(g, new RectangleF(cx, top.Y + (top.Height - 5f) * 0.5f, midW, 5f), accent);
            }
            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, 14f, accent);
        }

        #endregion

        #region Layout 3: Full-Circle Rotary Dial + Floating Track Capsule

        private void DrawRotaryDialLayout(Graphics g, RectangleF bounds, Color accent, double now)
        {
            RectangleF dial = new RectangleF(bounds.X + (bounds.Width - DialSize) * 0.5f, bounds.Y, DialSize, DialSize);
            float dialRad = DialSize * 0.5f;
            float cx = dial.X + dialRad;
            float cy = dial.Y + dialRad;
            _dialCenter = new PointF(cx, cy);
            _dialRadius = dialRad;

            DrawGlassCard(g, dial, bounds, dialRad);

            float vol = Gfx.Clamp01(_displayVolume);
            float activeSweep = vol * 270f;
            const int Ticks = 26;
            for (int i = 0; i <= Ticks; i++)
            {
                float frac = i / (float)Ticks;
                double rad = (135f + frac * 270f) * Math.PI / 180.0;
                bool major = (i % 6 == 0 || i == Ticks);
                bool lit = frac <= vol + 0.015f && vol > 0.005f;
                float rOuter = dialRad - 10f;
                float rInner = rOuter - (major ? 6f : 3.8f);
                Color tc = lit ? accent : Color.FromArgb(major ? 68 : 34, 255, 255, 255);
                using (Pen tp = new Pen(tc, major ? 1.6f : 1.15f))
                {
                    tp.StartCap = LineCap.Round; tp.EndCap = LineCap.Round;
                    g.DrawLine(tp,
                        cx + (float)Math.Cos(rad) * rInner, cy + (float)Math.Sin(rad) * rInner,
                        cx + (float)Math.Cos(rad) * rOuter, cy + (float)Math.Sin(rad) * rOuter);
                }
            }

            RectangleF innerWell = Gfx.Inset(dial, 24f);
            using (SolidBrush wellBg = new SolidBrush(Color.FromArgb(56, 0, 0, 0)))
            using (Pen wellRim = new Pen(Color.FromArgb(20, 255, 255, 255), 1f))
            {
                g.FillEllipse(wellBg, innerWell);
                g.DrawEllipse(wellRim, innerWell);
            }

            RectangleF arcRect = Gfx.Inset(dial, 22f);
            using (Pen bgArc = new Pen(Color.FromArgb(38, 255, 255, 255), 4.0f))
            {
                bgArc.StartCap = LineCap.Round; bgArc.EndCap = LineCap.Round;
                g.DrawArc(bgArc, arcRect, 135f, 270f);
            }
            if (activeSweep > 1.5f)
            {
                using (Pen actArc = new Pen(accent, 4.2f))
                {
                    actArc.StartCap = LineCap.Round; actArc.EndCap = LineCap.Round;
                    g.DrawArc(actArc, arcRect, 135f, activeSweep);
                }
            }

            double knobRad = (135.0 + activeSweep) * Math.PI / 180.0;
            float arcR = arcRect.Width * 0.5f;
            LiquidGlass.DrawThumb(g, new RectangleF(
                cx + (float)Math.Cos(knobRad) * arcR - 5.5f,
                cy + (float)Math.Sin(knobRad) * arcR - 5.5f, 11f, 11f), 1f);

            using (StringFormat csf = CenterFormat())
            {
                if (_moveMode)
                {
                    using (StringFormat wrapSf = new StringFormat())
                    {
                        wrapSf.Alignment = StringAlignment.Center;
                        wrapSf.LineAlignment = StringAlignment.Center;
                        Gfx.DrawCrispText(g, Lang.T("osd.dragplace"), _fontHint, Color.FromArgb(220, 224, 232),
                            new RectangleF(cx - 42f, cy - 31f, 84f, 34f), _scale, wrapSf);
                    }
                    RectangleF doneRect = GetDoneButtonRect();
                    Color btn = _doneHovered ? Gfx.Lighten(_accentShown, 0.12f) : _accentShown;
                    using (GraphicsPath bp = Gfx.RoundRect(doneRect, 7f))
                    using (SolidBrush bb = new SolidBrush(btn)) g.FillPath(bb, bp);
                    Gfx.DrawCrispText(g, Lang.T("osd.done"), _fontButton, Gfx.ContrastText(btn), doneRect, _scale, csf);
                }
                else if (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs)
                {
                    DrawIcon(g, new RectangleF(cx - 24f, cy - 28f, 48f, 44f), Color.FromArgb(245, 247, 250), _icon);
                    if (!string.IsNullOrEmpty(_actionText))
                    {
                        Gfx.DrawCrispText(g, _actionText, _fontDialSub, Color.FromArgb(215, 220, 230),
                            new RectangleF(cx - 48f, cy + 16f, 96f, 18f), _scale, csf);
                    }
                }
                else
                {
                    string mainText = _muted ? Lang.T("osd.muted") : ((int)Math.Round(vol * 100f)).ToString() + "%";
                    Font mainFont = _muted ? _fontTitle : _fontDialPct;
                    Color mainCol = Gfx.Lerp(Color.FromArgb(248, 249, 252), Color.FromArgb(255, 236, 110, 110), _muteBlend);
                    Gfx.DrawCrispText(g, mainText, mainFont, mainCol, new RectangleF(cx - 48f, cy - 22f, 96f, 34f), _scale, csf);
                    Gfx.DrawCrispText(g, !_found ? "OFFLINE" : (_hovered ? Lang.T("osd.dragmove") : "SPOTIFY"),
                        _fontDialSub, Color.FromArgb(164, 170, 182), new RectangleF(cx - 48f, cy + 14f, 96f, 18f), _scale, csf);
                }
            }

            float extra = CurrentExtraH;
            if (ShouldShowTrackRow || extra > 1f)
            {
                float basePillH = ShouldShowTrackRow ? DialPillH : 0f;
                RectangleF pill = new RectangleF(bounds.X, bounds.Y + DialSize + DialGap, bounds.Width, basePillH + extra);
                DrawGlassCard(g, pill, bounds, 16f);
                if (ShouldShowTrackRow)
                {
                    DrawMiniEqualizer(g, pill.X + 16f, pill.Y + (DialPillH - 12f) * 0.5f, accent, 12f);
                    DrawTrackLines(g, pill.X + 36f, pill.Right - 16f, pill.Right - 16f, pill.Y + 6f, pill.Y + 24f, false, accent, now);
                }
                if (extra > 1f) DrawFooterRows(g, pill, pill.Y + basePillH, 14f, accent);
            }
        }

        #endregion

        #region Layout 4: Vertical Square Turntable Card (Spinning Record + Tonearm!)

        private void DrawTurntableLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 20f);

            // Platter recess + big spinning vinyl disc centered in upper area
            float discSize = 132f;
            float discX = card.X + (card.Width - discSize) * 0.5f - 4f;
            float discY = card.Y + 18f;
            RectangleF discR = new RectangleF(discX, discY, discSize, discSize);
            float dcx = discR.X + discSize * 0.5f;
            float dcy = discR.Y + discSize * 0.5f;

            using (SolidBrush well = new SolidBrush(Color.FromArgb(52, 0, 0, 0)))
            {
                g.FillEllipse(well, Gfx.Inset(discR, -5f));
            }
            using (SolidBrush disc = new SolidBrush(Color.FromArgb(255, 20, 21, 24)))
            {
                g.FillEllipse(disc, discR);
            }
            using (Pen groove = new Pen(Color.FromArgb(26, 255, 255, 255), 0.75f))
            {
                for (float d = 6f; d < discSize * 0.29f; d += 4.2f)
                {
                    g.DrawEllipse(groove, Gfx.Inset(discR, d));
                }
            }

            // Rotating satin sheen & circular album cover label
            GraphicsState st = g.Save();
            g.TranslateTransform(dcx, dcy);
            g.RotateTransform((float)_vinylAngle);
            using (GraphicsPath sheenPath = new GraphicsPath())
            {
                sheenPath.AddEllipse(-discSize * 0.5f, -discSize * 0.5f, discSize, discSize);
                g.SetClip(sheenPath);
                using (SolidBrush sheen = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
                {
                    g.FillPie(sheen, -discSize * 0.5f, -discSize * 0.5f, discSize, discSize, -30f, 34f);
                    g.FillPie(sheen, -discSize * 0.5f, -discSize * 0.5f, discSize, discSize, 150f, 34f);
                }
            }
            float labelSize = discSize * 0.44f;
            RectangleF labelR = new RectangleF(-labelSize * 0.5f, -labelSize * 0.5f, labelSize, labelSize);
            using (GraphicsPath lp = new GraphicsPath())
            {
                lp.AddEllipse(labelR);
                g.SetClip(lp);
                if (_cover != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(_cover, labelR);
                    g.InterpolationMode = InterpolationMode.Bilinear;
                }
                else
                {
                    using (SolidBrush lb = new SolidBrush(accent)) g.FillEllipse(lb, labelR);
                }
            }
            g.Restore(st);

            // Center spindle + outer disc hairline
            using (SolidBrush sp = new SolidBrush(Color.FromArgb(255, 22, 24, 28)))
            using (Pen spRim = new Pen(Color.FromArgb(120, 255, 255, 255), 1f))
            using (Pen discRim = new Pen(Color.FromArgb(52, 255, 255, 255), 1f))
            {
                g.FillEllipse(sp, dcx - 5f, dcy - 5f, 10f, 10f);
                g.DrawEllipse(spRim, dcx - 5f, dcy - 5f, 10f, 10f);
                g.DrawEllipse(discRim, discR);
            }

            // Minimalist animated pivoting Tonearm (swings onto record when playing, parks outward when paused!)
            float pivotX = card.Right - 22f;
            float pivotY = card.Y + 28f;
            float armAngle = 6f + _armPos * 20f; // degrees from vertical down-left
            GraphicsState armSt = g.Save();
            g.TranslateTransform(pivotX, pivotY);
            g.RotateTransform(armAngle);
            using (Pen armShadow = new Pen(Color.FromArgb(80, 0, 0, 0), 3.6f))
            using (Pen armPen = new Pen(Color.FromArgb(230, 212, 218, 226), 2.4f))
            {
                armShadow.StartCap = LineCap.Round; armShadow.EndCap = LineCap.Round;
                armPen.StartCap = LineCap.Round; armPen.EndCap = LineCap.Round;
                g.DrawLine(armShadow, 1f, 2f, 1f, 76f);
                g.DrawLine(armPen, 0f, 0f, 0f, 74f);
                g.DrawLine(armPen, 0f, 74f, -7f, 84f);
            }
            using (SolidBrush head = new SolidBrush(Color.FromArgb(245, 232, 236, 242)))
            {
                g.FillRectangle(head, -11f, 80f, 7f, 11f);
            }
            g.Restore(armSt);
            // Pivot base
            LiquidGlass.DrawOrb(g, new RectangleF(pivotX - 9f, pivotY - 9f, 18f, 18f), Color.FromArgb(255, 62, 66, 76), 1f);
            using (SolidBrush pin = new SolidBrush(Color.FromArgb(220, 212, 218, 226)))
            {
                g.FillEllipse(pin, pivotX - 3f, pivotY - 3f, 6f, 6f);
            }

            // Brief media icon flash over disc
            if (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs)
            {
                using (GraphicsPath clip = new GraphicsPath())
                {
                    clip.AddEllipse(discR);
                    GraphicsState ms = g.Save();
                    g.SetClip(clip);
                    DrawBadgeMediaOverlay(g, discR, now);
                    g.Restore(ms);
                }
            }

            // Centered Track Title + Artist below record
            if (ShouldShowTrackRow)
            {
                string curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
                string curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
                if (!_isPreviewTrack && !_track.IsPlaying)
                    curArtist = string.IsNullOrEmpty(curArtist) ? Lang.T("osd.paused") : (curArtist + " · " + Lang.T("osd.paused"));
                else if (string.IsNullOrEmpty(curArtist)) curArtist = "Spotify";

                using (StringFormat csf = CenterFormat())
                {
                    csf.Trimming = StringTrimming.EllipsisCharacter;
                    Gfx.DrawCrispText(g, curTitle, _fontPillTitle, Color.FromArgb(246, 248, 250),
                        new RectangleF(card.X + 14f, discR.Bottom + 12f, card.Width - 28f, 19f), _scale, csf);
                    Gfx.DrawCrispText(g, curArtist, _fontArtist, Color.FromArgb(164, 170, 182),
                        new RectangleF(card.X + 14f, discR.Bottom + 31f, card.Width - 28f, 17f), _scale, csf);
                }
            }

            // Bottom slim volume bar + percentage (or Done button in move mode)
            if (_moveMode)
            {
                RectangleF doneRect = GetDoneButtonRect();
                Color btn = _doneHovered ? Gfx.Lighten(_accentShown, 0.12f) : _accentShown;
                using (GraphicsPath bp = Gfx.RoundRect(doneRect, 7f))
                using (SolidBrush bb = new SolidBrush(btn)) g.FillPath(bb, bp);
                using (StringFormat csf = CenterFormat())
                {
                    Gfx.DrawCrispText(g, Lang.T("osd.done"), _fontButton, Gfx.ContrastText(btn), doneRect, _scale, csf);
                }
            }
            else
            {
                float extra = CurrentExtraH;
                if (extra > 1f) DrawFooterRows(g, card, card.Bottom - 28f - extra, 14f, accent);

                string vt = _muted ? Lang.T("osd.muted") : ((int)Math.Round(_displayVolume * 100f)).ToString() + "%";
                float vw = Gfx.MeasureCrispWidth(g, vt, _fontDialSub, _scale);
                float barY = card.Bottom - 20f;
                float barRight = card.Right - 16f - vw - 8f;
                DrawHorizontalBar(g, new RectangleF(card.X + 16f, barY, Math.Max(40f, barRight - (card.X + 16f)), 4f), accent);
                using (StringFormat vsf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    vsf.Alignment = StringAlignment.Far;
                    vsf.LineAlignment = StringAlignment.Center;
                    Gfx.DrawCrispText(g, vt, _fontDialSub, Color.FromArgb(228, 232, 238),
                        new RectangleF(barRight, barY - 6f, card.Right - 16f - barRight, 16f), _scale, vsf);
                }
            }
        }

        #endregion

        #region Layout 5: Full-Width 24-Bar Spectrum Visualizer (IS the volume meter!)

        private void DrawSpectrumLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 18f);

            float padX = 16f;
            float rightLimit = DrawTopRightValueOrDone(g, card, padX, card.Y + 13f, accent);

            if (ShouldShowTrackRow)
            {
                DrawTrackLines(g, card.X + padX, rightLimit, card.Right - padX, card.Y + 11f, card.Y + 30f, false, accent, now);
            }
            else
            {
                string leftTitle = _moveMode ? Lang.T("osd.dragplace") : (_hovered ? Lang.T("osd.dragmove") : "Spotify");
                bool isHint = _moveMode || _hovered;
                DrawSingleTrimmed(g, leftTitle, isHint ? _fontHint : _fontTitle,
                    isHint ? Color.FromArgb(220, 224, 232) : Color.FromArgb(246, 248, 250),
                    card.X + padX, isHint ? (card.Y + 16f) : (card.Y + 13f), Math.Max(40f, rightLimit - (card.X + padX)));
            }

            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);

            // Full-width 24-bar audio spectrum — bars left of vol% are vividly colored, right are muted!
            const int Bars = 24;
            float specTop = ShouldShowTrackRow ? (top.Y + 56f) : (top.Y + 40f);
            float specBottom = top.Bottom - 14f;
            float maxH = Math.Max(18f, specBottom - specTop);
            float minH = 4f;
            float specW = top.Width - padX * 2f;
            float gap = 3.5f;
            float barW = (specW - gap * (Bars - 1)) / Bars;
            float vol = Gfx.Clamp01(_displayVolume);
            _volBarRect = new RectangleF(top.X + padX, specTop, specW, maxH);
            bool hasLiveAudio = _audioMeter.CopySpectrum(_liveSpec);

            for (int i = 0; i < Bars; i++)
            {
                float frac = (i + 0.5f) / Bars;
                bool lit = frac <= vol + 0.008f && vol > 0.005f;
                float h;
                if (hasLiveAudio)
                {
                    h = minH + _liveSpec[i] * (maxH - minH);
                }
                else if (_isPreviewTrack)
                {
                    double env = 0.55 + 0.45 * Math.Sin(frac * Math.PI);
                    double wave = 0.5 + 0.5 * Math.Sin(_eqPhase * (0.9 + (i % 5) * 0.22) + i * 0.72);
                    double hVal = (0.28 + 0.72 * wave) * env;
                    h = minH + (float)(hVal * (maxH - minH)) * (0.25f + 0.75f * _eqEnergy);
                }
                else
                {
                    double rest = 0.16 + 0.10 * Math.Sin(frac * Math.PI);
                    h = minH + (float)(rest * maxH) * (0.2f + 0.25f * _eqEnergy);
                }

                float bx = top.X + padX + i * (barW + gap);
                float by = specBottom - h;
                Color bc = lit ? accent : Color.FromArgb(46, 255, 255, 255);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(bx, by, barW, h), Math.Min(2.5f, barW * 0.5f)))
                using (SolidBrush sb = new SolidBrush(bc))
                {
                    g.FillPath(sb, bp);
                }
            }
            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, padX, accent);
        }

        #endregion

        #region Layout 6: Full-Width Dual Silk Waveform Ribbon (IS the volume meter!)

        private void DrawWaveformLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 18f);

            float padX = 16f;
            float rightLimit = DrawTopRightValueOrDone(g, card, padX, card.Y + 13f, accent);

            if (ShouldShowTrackRow)
            {
                DrawTrackLines(g, card.X + padX, rightLimit, card.Right - padX, card.Y + 11f, card.Y + 30f, false, accent, now);
            }
            else
            {
                string leftTitle = _moveMode ? Lang.T("osd.dragplace") : (_hovered ? Lang.T("osd.dragmove") : "Spotify");
                bool isHint = _moveMode || _hovered;
                DrawSingleTrimmed(g, leftTitle, isHint ? _fontHint : _fontTitle,
                    isHint ? Color.FromArgb(220, 224, 232) : Color.FromArgb(246, 248, 250),
                    card.X + padX, isHint ? (card.Y + 16f) : (card.Y + 13f), Math.Max(40f, rightLimit - (card.X + padX)));
            }

            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);

            float waveTop = ShouldShowTrackRow ? (top.Y + 56f) : (top.Y + 38f);
            float waveBot = top.Bottom - 14f;
            float midY = (waveTop + waveBot) * 0.5f;
            float waveW = top.Width - padX * 2f;
            _volBarRect = new RectangleF(top.X + padX, waveTop, waveW, Math.Max(14f, waveBot - waveTop));
            float maxWaveAmp = (waveBot - waveTop) * 0.45f;
            float primaryAmp = Math.Max(1.6f, maxWaveAmp * _waveDispAmp);
            float echoAmp = maxWaveAmp * 0.72f * _waveEchoAmp;

            const int Pts = 52;
            PointF[] w1 = new PointF[Pts];
            PointF[] w2 = new PointF[Pts];
            for (int i = 0; i < Pts; i++)
            {
                float t = i / (float)(Pts - 1);
                float win = (float)Math.Sin(t * Math.PI);
                float x = top.X + padX + t * waveW;
                double s1 = Math.Sin(t * Math.PI * 4.2 + _waveFlowPhase)
                          + 0.24 * _waveRipple * Math.Sin(t * Math.PI * 7.8 - _waveFlowPhase * 1.35 + 0.6);
                double s2 = Math.Sin(t * Math.PI * 3.2 - _waveFlowPhase * 0.82 + 1.4)
                          + 0.20 * _waveRipple * Math.Sin(t * Math.PI * 6.4 + _waveFlowPhase * 1.15);
                w1[i] = new PointF(x, midY + (float)s1 * primaryAmp * win * 0.85f);
                w2[i] = new PointF(x, midY + (float)s2 * echoAmp * win * 0.85f);
            }

            float vol = Gfx.Clamp01(_displayVolume);
            float splitX = top.X + padX + waveW * vol;

            // Unlit right half (calm translucent gray)
            GraphicsState rightSt = g.Save();
            g.SetClip(new RectangleF(splitX, waveTop - 4f, top.Right - splitX, waveBot - waveTop + 8f));
            using (Pen dim1 = new Pen(Color.FromArgb(52, 255, 255, 255), 1.8f))
            using (Pen dim2 = new Pen(Color.FromArgb(28, 255, 255, 255), 1.3f))
            {
                dim1.StartCap = LineCap.Round; dim1.EndCap = LineCap.Round;
                g.DrawCurve(dim2, w2);
                g.DrawCurve(dim1, w1);
            }
            g.Restore(rightSt);

            // Lit left half (crisp accent/cover color!)
            GraphicsState leftSt = g.Save();
            g.SetClip(new RectangleF(top.X, waveTop - 4f, Math.Max(0f, splitX - top.X), waveBot - waveTop + 8f));
            using (Pen lit1 = new Pen(accent, 2.2f))
            using (Pen lit2 = new Pen(Gfx.WithA(accent, 110), 1.5f))
            {
                lit1.StartCap = LineCap.Round; lit1.EndCap = LineCap.Round;
                g.DrawCurve(lit2, w2);
                g.DrawCurve(lit1, w1);
            }
            g.Restore(leftSt);

            // Crisp thin vertical marker line + matte white handle dot right at exact volume %
            using (Pen marker = new Pen(Color.FromArgb(145, 255, 255, 255), 1.1f))
            {
                g.DrawLine(marker, splitX, waveTop + 2f, splitX, waveBot - 2f);
            }
            LiquidGlass.DrawThumb(g, new RectangleF(splitX - 4.5f, midY - 4.5f, 9f, 9f), 1f);
            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, padX, accent);
        }

        #endregion

        #region Progress Bar & Playback Controls Footer

        private void RequestTimelinePoll(bool force)
        {
            if (_timelinePollBusy || _isPreviewTrack) return;
            double now = _clock.Elapsed.TotalMilliseconds;
            if (!force && now - _lastTimelinePollMs < 1200.0) return;
            _lastTimelinePollMs = now;
            _timelinePollBusy = true;

            MediaController.ReadTimelineAsync(delegate(TrackTimeline tl)
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _timelinePollBusy = false;
                            _timeline = tl;
                        }));
                    }
                    else
                    {
                        _timelinePollBusy = false;
                    }
                }
                catch
                {
                    _timelinePollBusy = false;
                }
            });
        }

        private void DrawFooterRows(Graphics g, RectangleF card, float startY, float padX, Color accent)
        {
            float alpha = Math.Max(_progReveal, _ctrlReveal);
            if (alpha > 0.05f)
            {
                using (Pen div = new Pen(Color.FromArgb((int)(16 * alpha), 255, 255, 255), 1f))
                {
                    g.DrawLine(div, card.X + padX, startY, card.Right - padX, startY);
                }
            }

            float y = startY;
            if (_progReveal > 0.02f && HasValidTimeline)
            {
                DrawProgressStrip(g, card.X + padX, y + 3f, card.Width - padX * 2f, accent, _progReveal);
                y += ExtraProgH;
            }
            if (_ctrlReveal > 0.02f)
            {
                DrawPlaybackControlsRow(g, card.X + card.Width * 0.5f, y + ExtraCtrlH * 0.5f, accent, _ctrlReveal);
            }
        }

        private void DrawProgressStrip(Graphics g, float x, float y, float w, Color accent, float alpha)
        {
            double dur = _isPreviewTrack ? 243.0 : _timeline.DurationSec;
            double pos = _isPreviewTrack ? 84.0 : _timeline.PositionSec;
            bool seeking = (_dragMode == OverlayDragMode.Seek && _seekFrac >= 0f);
            if (seeking)
            {
                pos = _seekFrac * dur;
            }
            else if (!_isPreviewTrack && _track.IsPlaying && dur > 0.0)
            {
                pos += (DateTime.UtcNow - _timeline.LastUpdatedUtc).TotalSeconds;
            }
            pos = Math.Max(0.0, Math.Min(dur, pos));
            float frac = seeking ? Gfx.Clamp01(_seekFrac) : (dur > 0.1 ? Gfx.Clamp01((float)(pos / dur)) : 0f);

            string leftT = FormatTime(pos);
            string rightT = FormatTime(dur);
            Color tc = Color.FromArgb((int)(196 * alpha), 208, 214, 224);
            float lw = Gfx.MeasureCrispWidth(g, leftT, _fontDialSub, _scale);
            float rw = Gfx.MeasureCrispWidth(g, rightT, _fontDialSub, _scale);

            using (StringFormat lsf = new StringFormat(StringFormat.GenericTypographic))
            using (StringFormat rsf = new StringFormat(StringFormat.GenericTypographic))
            {
                lsf.FormatFlags |= StringFormatFlags.NoWrap;
                rsf.FormatFlags |= StringFormatFlags.NoWrap;
                lsf.LineAlignment = StringAlignment.Center;
                rsf.Alignment = StringAlignment.Far;
                rsf.LineAlignment = StringAlignment.Center;
                Gfx.DrawCrispText(g, leftT, _fontDialSub, tc, new RectangleF(x, y, lw + 10f, 15f), _scale, lsf);
                Gfx.DrawCrispText(g, rightT, _fontDialSub, tc, new RectangleF(x + w - rw - 10f, y, rw + 10f, 15f), _scale, rsf);
            }

            float barX = x + lw + 10f;
            float barW = Math.Max(18f, w - lw - rw - 20f);
            bool hot = seeking || _hoveredZone == "seek";
            float barH = hot ? 4.5f : 3f;
            RectangleF bar = new RectangleF(barX, y + 7.5f - barH * 0.5f, barW, barH);
            _progBarRect = bar;
            using (GraphicsPath tp = Gfx.RoundRect(bar, barH * 0.5f))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)((hot ? 62 : 40) * alpha), 255, 255, 255)))
            {
                g.FillPath(tb, tp);
            }
            if (frac > 0.005f)
            {
                float fw = Math.Max(barH, bar.Width * frac);
                using (GraphicsPath fp = Gfx.RoundRect(new RectangleF(bar.X, bar.Y, fw, bar.Height), barH * 0.5f))
                using (SolidBrush fb = new SolidBrush(Gfx.A(accent, alpha)))
                {
                    g.FillPath(fb, fp);
                }
            }
            if (hot)
            {
                float kx = bar.X + bar.Width * frac;
                LiquidGlass.DrawThumb(g, new RectangleF(kx - 4.5f, bar.Y + bar.Height * 0.5f - 4.5f, 9f, 9f), alpha);
            }
        }

        private void DrawPlaybackControlsRow(Graphics g, float centerX, float centerY, Color accent, float alpha)
        {
            float gap = 14f;
            float sideSz = 23f;
            float playSz = 26f;
            _btnPlayRect = new RectangleF(centerX - playSz * 0.5f, centerY - playSz * 0.5f, playSz, playSz);
            _btnPrevRect = new RectangleF(_btnPlayRect.X - gap - sideSz, centerY - sideSz * 0.5f, sideSz, sideSz);
            _btnNextRect = new RectangleF(_btnPlayRect.Right + gap, centerY - sideSz * 0.5f, sideSz, sideSz);

            bool playing = _isPreviewTrack || _track.IsPlaying;

            // Prev button
            DrawCtrlButton(g, _btnPrevRect, _hoveredCtrl == 0, false, accent, alpha, 0, playing);
            // Play/Pause button (slightly larger subtle tinted circle)
            DrawCtrlButton(g, _btnPlayRect, _hoveredCtrl == 1, true, accent, alpha, 1, playing);
            // Next button
            DrawCtrlButton(g, _btnNextRect, _hoveredCtrl == 2, false, accent, alpha, 2, playing);
        }

        private static void DrawCtrlButton(Graphics g, RectangleF r, bool hovered, bool primary, Color accent, float alpha, int which, bool playing)
        {
            Color bg = primary
                ? Color.FromArgb((int)((hovered ? 235 : 195) * alpha), accent.R, accent.G, accent.B)
                : Color.FromArgb((int)((hovered ? 48 : 20) * alpha), 255, 255, 255);
            Color fg = primary ? Gfx.A(Gfx.ContrastText(accent), alpha) : Color.FromArgb((int)((hovered ? 250 : 220) * alpha), 240, 244, 248);

            using (SolidBrush br = new SolidBrush(bg)) g.FillEllipse(br, r);
            if (!primary && hovered)
            {
                using (Pen rim = new Pen(Color.FromArgb((int)(56 * alpha), 255, 255, 255), 1f)) g.DrawEllipse(rim, r);
            }

            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            using (SolidBrush ib = new SolidBrush(fg))
            {
                if (which == 0) // Prev
                {
                    g.FillRectangle(ib, cx - 4.8f, cy - 4.5f, 1.8f, 9f);
                    FillTriangle(g, ib, cx - 2.4f, cy - 4.5f, 6.8f, 9f, true);
                }
                else if (which == 2) // Next
                {
                    FillTriangle(g, ib, cx - 4.4f, cy - 4.5f, 6.8f, 9f, false);
                    g.FillRectangle(ib, cx + 3.0f, cy - 4.5f, 1.8f, 9f);
                }
                else if (playing) // Pause bars
                {
                    g.FillRectangle(ib, cx - 4.0f, cy - 4.8f, 2.8f, 9.6f);
                    g.FillRectangle(ib, cx + 1.2f, cy - 4.8f, 2.8f, 9.6f);
                }
                else // Play triangle
                {
                    FillTriangle(g, ib, cx - 3.2f, cy - 5.2f, 8.2f, 10.4f, false);
                }
            }
        }

        private static string FormatTime(double totalSec)
        {
            int s = Math.Max(0, (int)Math.Floor(totalSec));
            int h = s / 3600;
            int m = (s % 3600) / 60;
            int sec = s % 60;
            if (h > 0) return string.Format("{0}:{1:D2}:{2:D2}", h, m, sec);
            return string.Format("{0}:{1:D2}", m, sec);
        }

        #endregion

        #region Shared Drawing Helpers

        private void DrawSpotifyDot(Graphics g, RectangleF r, Color accent)
        {
            using (SolidBrush bg = new SolidBrush(accent)) g.FillEllipse(bg, r);
            DrawIcon(g, r, Gfx.ContrastText(accent), _icon);
        }

        private void DrawHorizontalBar(Graphics g, RectangleF track, Color accent)
        {
            _volBarRect = track;
            using (GraphicsPath tp = Gfx.RoundRect(track, track.Height * 0.5f))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(44, 255, 255, 255)))
            {
                g.FillPath(tb, tp);
            }

            float vol = Gfx.Clamp01(_displayVolume);
            float fw = track.Width * vol;
            if (fw > 0.5f)
            {
                if (fw < track.Height) fw = track.Height;
                RectangleF fill = new RectangleF(track.X, track.Y, fw, track.Height);
                using (GraphicsPath fp = Gfx.RoundRect(fill, track.Height * 0.5f))
                using (SolidBrush fb = new SolidBrush(accent))
                {
                    g.FillPath(fb, fp);
                }

                if (fw >= 8f)
                {
                    float ts = track.Height + 6.5f;
                    LiquidGlass.DrawThumb(g, new RectangleF(fill.Right - ts * 0.5f, fill.Y + fill.Height * 0.5f - ts * 0.5f, ts, ts), 1f);
                }
            }
        }

        private void DrawAlbumCoverBadge(Graphics g, RectangleF r, double now, bool mediaFlash)
        {
            using (GraphicsPath clip = Gfx.RoundRect(r, 11f))
            {
                GraphicsState st = g.Save();
                g.SetClip(clip);

                if (_cover != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    if (_coverTransT < 0.99f && _prevCover != null)
                    {
                        g.DrawImage(_prevCover, r);
                        DrawBitmapWithAlpha(g, _cover, r, Gfx.EaseOutCubic(_coverTransT));
                    }
                    else g.DrawImage(_cover, r);
                    g.InterpolationMode = InterpolationMode.Bilinear;
                }
                else
                {
                    using (LinearGradientBrush pg = new LinearGradientBrush(Gfx.Inset(r, -1f),
                        Color.FromArgb(255, 88, 62, 146), Color.FromArgb(255, 28, 42, 74), 45f))
                    {
                        g.FillRectangle(pg, r);
                    }
                    using (SolidBrush sun = new SolidBrush(Color.FromArgb(140, 224, 128, 168)))
                    {
                        g.FillEllipse(sun, r.X + r.Width * 0.25f, r.Y + r.Height * 0.22f, r.Width * 0.5f, r.Height * 0.5f);
                    }
                }

                if (mediaFlash) DrawBadgeMediaOverlay(g, r, now);
                g.Restore(st);

                using (Pen border = new Pen(Color.FromArgb(46, 255, 255, 255), 1f)) g.DrawPath(border, clip);
            }
        }

        private void DrawBadgeMediaOverlay(Graphics g, RectangleF r, double now)
        {
            bool mediaActive = (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs);
            float overlayA = mediaActive ? Gfx.Clamp01((float)((_mediaOverlayUntilMs - now) / 220.0)) : _muteBlend;
            using (SolidBrush dim = new SolidBrush(Color.FromArgb((int)(155 * overlayA), 12, 14, 18))) g.FillRectangle(dim, r);
            DrawIcon(g, r, Gfx.A(Color.White, overlayA), mediaActive ? _icon : OsdIcon.Volume);
        }

        private static void DrawBitmapWithAlpha(Graphics g, Bitmap bmp, RectangleF dst, float alpha)
        {
            ColorMatrix cm = new ColorMatrix();
            cm.Matrix33 = Gfx.Clamp01(alpha);
            using (ImageAttributes ia = new ImageAttributes())
            {
                ia.SetColorMatrix(cm, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                PointF[] pts = new PointF[] { new PointF(dst.Left, dst.Top), new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) };
                g.DrawImage(bmp, pts, new RectangleF(0, 0, bmp.Width, bmp.Height), GraphicsUnit.Pixel, ia);
            }
        }

        private void DrawTrackLines(Graphics g, float x, float titleRightX, float artistRightX, float titleY, float artistY, bool withMiniEq, Color accent, double now)
        {
            string curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
            string curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
            bool isPaused = !_isPreviewTrack && !_track.IsPlaying;
            if (isPaused) curArtist = string.IsNullOrEmpty(curArtist) ? Lang.T("osd.paused") : (curArtist + "  ·  " + Lang.T("osd.paused"));
            else if (string.IsNullOrEmpty(curArtist)) curArtist = "Spotify";

            float titleW = Math.Max(44f, titleRightX - x);
            float artistX = x;
            if (withMiniEq)
            {
                DrawMiniEqualizer(g, x, artistY + 2.5f, accent, 10f);
                artistX = x + 17f;
            }
            float artistW = Math.Max(44f, artistRightX - artistX);

            float transEased = Gfx.EaseOutCubic(_trackTransT);
            if (_trackTransT < 0.99f && !string.IsNullOrEmpty(_prevTitle))
            {
                float outAlpha = 1f - transEased;
                float outDx = -_trackTransDir * 22f * transEased;
                DrawClippedMarquee(g, _prevTitle, _fontPillTitle, Color.FromArgb((int)(246 * outAlpha), 246, 248, 250),
                    new RectangleF(x, titleY, titleW, 20f), outDx, 0.0);
                if (!string.IsNullOrEmpty(_prevArtist))
                {
                    DrawClippedMarquee(g, _prevArtist, _fontArtist, Color.FromArgb((int)(168 * outAlpha), 174, 182, 194),
                        new RectangleF(artistX, artistY, artistW, 18f), outDx, 0.0);
                }
            }

            float inAlpha = (_trackTransT < 0.99f) ? transEased : 1f;
            float inDx = (_trackTransT < 0.99f) ? (_trackTransDir * 22f * (1f - transEased)) : 0f;
            double marqueeAgeSec = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);

            DrawClippedMarquee(g, curTitle, _fontPillTitle, Color.FromArgb((int)(246 * inAlpha), 246, 248, 250),
                new RectangleF(x, titleY, titleW, 20f), inDx, marqueeAgeSec);
            DrawClippedMarquee(g, curArtist, _fontArtist, Color.FromArgb((int)(168 * inAlpha), 174, 182, 194),
                new RectangleF(artistX, artistY, artistW, 18f), inDx, marqueeAgeSec);
        }

        private void DrawMiniEqualizer(Graphics g, float x, float y, Color accent, float maxH)
        {
            float barW = 2.4f;
            float gap = 2.0f;
            for (int i = 0; i < 3; i++)
            {
                double wave = 0.5 + 0.5 * Math.Sin(_eqPhase * (1.0 + i * 0.27) + i * 2.1);
                float h = 2.5f + (float)(wave * (maxH - 2.5f)) * _eqEnergy;
                Color barCol = Gfx.Lerp(Color.FromArgb(128, 168, 174, 186), accent, _eqEnergy);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(x + i * (barW + gap), y + (maxH - h), barW, h), barW * 0.5f))
                using (SolidBrush br = new SolidBrush(barCol))
                {
                    g.FillPath(br, bp);
                }
            }
        }

        private void DrawSingleTrimmed(Graphics g, string text, Font font, Color color, float x, float y, float width)
        {
            using (StringFormat clipSf = new StringFormat(StringFormatFlags.NoWrap))
            {
                clipSf.Trimming = StringTrimming.EllipsisCharacter;
                Gfx.DrawCrispText(g, text, font, color, new RectangleF(x, y, width, 22f), _scale, clipSf);
            }
        }

        private void DrawClippedMarquee(Graphics g, string text, Font physFont, Color color, RectangleF box, float slideOffsetX, double ageSec)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 2) return;

            float textW = Gfx.MeasureCrispWidth(g, text, physFont, _scale) + 2f;
            float scrollX = 0f;
            float gap = 36f;
            bool scrolling = (textW > box.Width && ageSec > 1.2);
            if (!scrolling && Math.Abs(slideOffsetX) < 0.1f)
            {
                using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
                {
                    sf.FormatFlags |= StringFormatFlags.NoWrap;
                    Gfx.DrawCrispText(g, text, physFont, color, box, _scale, sf);
                }
                return;
            }
            if (scrolling) scrollX = (float)(((ageSec - 1.2) * 32.0) % (textW + gap));

            GraphicsState st = g.Save();
            g.ResetTransform();
            RectangleF physBox = new RectangleF(box.X * _scale, box.Y * _scale, box.Width * _scale, box.Height * _scale);
            g.SetClip(physBox);
            g.TextRenderingHint = (color.A >= 220 && !scrolling && Math.Abs(slideOffsetX) < 0.1f)
                ? TextRenderingHint.ClearTypeGridFit
                : TextRenderingHint.AntiAliasGridFit;

            float drawX = (box.X + slideOffsetX - scrollX) * _scale;
            float drawY = box.Y * _scale;
            if (!scrolling && Math.Abs(slideOffsetX) < 0.1f)
            {
                drawX = (float)Math.Round(drawX);
                drawY = (float)Math.Round(drawY);
            }

            using (SolidBrush br = new SolidBrush(color))
            {
                g.DrawString(text, physFont, br, drawX, drawY, StringFormat.GenericTypographic);
                if (scrolling)
                {
                    float secondX = drawX + (textW + gap) * _scale;
                    if (secondX < physBox.Right) g.DrawString(text, physFont, br, secondX, drawY, StringFormat.GenericTypographic);
                }
            }

            g.Restore(st);
        }

        private void DrawIcon(Graphics g, RectangleF orb, Color iconColor, OsdIcon which)
        {
            float cx = orb.X + orb.Width * 0.5f;
            float cy = orb.Y + orb.Height * 0.5f;
            float a = Gfx.Clamp01(_iconT);
            float s = (orb.Width / 48f) * (0.82f + 0.18f * Gfx.EaseOutCubic(a));
            Color c = Gfx.A(Color.FromArgb(240, iconColor), a);

            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(s, s);

            using (Pen pen = new Pen(c, 2.5f))
            using (SolidBrush br = new SolidBrush(c))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                switch (which)
                {
                    case OsdIcon.Volume:
                        g.DrawArc(pen, -12f, -9f, 24f, 14f, 222, 96);
                        g.DrawArc(pen, -9.5f, -2.5f, 19f, 11f, 222, 96);
                        g.DrawArc(pen, -7f, 3.5f, 14f, 9f, 222, 96);
                        if (_muteBlend > 0.1f)
                        {
                            using (Pen sp = new Pen(Gfx.A(c, _muteBlend), 2.7f))
                            {
                                sp.StartCap = LineCap.Round; sp.EndCap = LineCap.Round;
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

        private static StringFormat CenterFormat()
        {
            StringFormat sf = new StringFormat(StringFormatFlags.NoWrap);
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            return sf;
        }

        private Rectangle LogicalToScreenRect(RectangleF part, RectangleF cardBounds)
        {
            Rectangle cr = CurrentCardScreenRect();
            int x = cr.X + (int)Math.Round((part.X - cardBounds.X) * _scale);
            int y = cr.Y + (int)Math.Round((part.Y - cardBounds.Y) * _scale);
            int w = Math.Max(4, (int)Math.Round(part.Width * _scale));
            int h = Math.Max(4, (int)Math.Round(part.Height * _scale));
            return new Rectangle(x, y, w, h);
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pacer.Dispose();
                _audioMeter.Dispose();
                _surface.Dispose();
                if (_cover != null) _cover.Dispose();
                if (_prevCover != null) _prevCover.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }
}
