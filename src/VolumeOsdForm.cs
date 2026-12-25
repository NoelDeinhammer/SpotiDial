using System;
using System.Collections.Generic;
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
        private const int WS_EX_TRANSPARENT = 0x00000020;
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
        private readonly DragLayerCache _dragCache = new DragLayerCache();
        private readonly Bitmap[] _shadowBuf = new Bitmap[2];
        private readonly string[] _shadowKey = new string[2];
        private int _shadowNextSlot;
        private Bitmap _vinylDiscCache;
        private int _vinylDiscCachePx;
        private Bitmap _coverLabelCache;
        private Bitmap _coverLabelSrc;
        private int _coverLabelCachePx;
        private IntPtr _dragClipRgn = IntPtr.Zero;
        private double _lastTickMs;
        private readonly System.Windows.Forms.Timer _backdropTimer;
        private readonly System.Windows.Forms.Timer _clickThroughHitTimer;
        private Point _lastCtMouseScreen = new Point(int.MinValue, int.MinValue);
        private bool _backdropRefreshBusy;
        private bool _refreshExcluded;
        private int _backdropReqGen;
        private double _lastBackdropRefreshMs;
        private double _backdropBurstUntilMs;
        private IntPtr _lastFgHwnd;
        private Native.RECT _lastFgRect;
        private Rectangle _lastCapturedRect;

        private readonly float _dpi;
        private float _userScale = 1f;
        private float _scale = 1f;
        private Color _accent = AppSettings.DefaultAccent;
        private Color _accentShown = AppSettings.DefaultAccent;
        private int _autoHideMs = 1600;
        private bool _alwaysShowOverlay;
        private bool _clickThrough;
        private bool _clickThroughAllowControls;
        private bool _appliedClickThrough;
        private bool IsSelectiveClickThrough { get { return _alwaysShowOverlay && _clickThrough && _clickThroughAllowControls && !_moveMode; } }
        private bool _showTrackInfo = true;
        private bool _scrollLongTitles;
        private bool _marqueeActive;
        private OverlayIconMode _iconMode = OverlayIconMode.AlbumCover;
        private OverlayRevealMode _ctrlMode = OverlayRevealMode.Hover;
        private bool _showExtraControls = true;
        private OverlayRevealMode _progMode = OverlayRevealMode.Hover;
        private bool _useCoverColor = true;
        private float _ctrlReveal;
        private float _progReveal;
        private TrackTimeline _timeline;
        private double _lastTimelinePollMs = -10000;
        private bool _timelinePollBusy;
        private PlaybackExtrasState _extras;
        private int _shuffleReqGen;
        private double _shuffleHoldUntilMs;
        private int _likeReqGen;
        private double _likeHoldUntilMs;
        private double _extrasFollowUpDueMs;
        private double _lastExtrasPollMs = -10000;
        private bool _extrasPollBusy;
        private readonly HashSet<string> _likedTracks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private RectangleF _btnPrevRect;
        private RectangleF _btnPlayRect;
        private RectangleF _btnNextRect;
        private RectangleF _btnShuffleRect;
        private RectangleF _btnRepeatRect;
        private RectangleF _btnLikeRect;
        private RectangleF _volBarRect;
        private RectangleF _progBarRect;
        private PointF _dialCenter;
        private float _dialRadius;
        private int _hoveredCtrl = -1; // -1 none, 0 prev, 1 play/pause, 2 next, 3 shuffle, 4 repeat, 5 like
        private int _pressedCtrl = -1;
        private string _hoveredZone; // null, "volbar", "dial", "seek", "ctrl"
        private OverlayDragMode _dragMode = OverlayDragMode.None;
        private float _seekFrac = -1f;
        private double _lastVolDragPushMs;
        private float _lastVolDragSent = -1f;

        // Tactile grow/shrink/pop micro-animation state
        private readonly float[] _ctrlHov = new float[6];
        private readonly float[] _ctrlSp = new float[6];
        private readonly float[] _ctrlSpVel = new float[6];
        private readonly float[] _ctrlPress = new float[6];
        private readonly float[] _ctrlKick = new float[6];
        private readonly float[] _ctrlRipple = new float[6];
        private float _repeatSpin;
        private float _smartSparklePop;
        private float _smartSparklePopVel;
        private float _heartPop;
        private float _heartPopVel;
        private float _doneHov;
        private float _doneSp;
        private float _doneSpVel;
        private float _donePress;
        private float _seekHov;
        private float _seekSp;
        private float _seekSpVel;
        private float _volBarHov;
        private float _volBarSp;
        private float _volBarSpVel;
        private float _dialHov;
        private float _dialSp;
        private float _dialSpVel;
        private float _volPop;
        private float _volPopVel;
        private float _hoverScale = 1f;
        private float _hoverScaleVel;
        private float _coverZoom;

        private readonly AudioReactiveMeter _audioMeter = new AudioReactiveMeter();
        private readonly float[] _liveSpec = new float[AudioReactiveMeter.SpectrumBands];
        private float _waveFlowPhase;
        private float _waveFlowSpeed = 1.4f;
        private float _waveDispAmp = 0.08f;
        private float _waveEchoAmp = 0.04f;
        private float _waveRipple;
        private int _audioSensitivityPct = 150;
        private OverlayBackgroundMode _bgMode = OverlayBackgroundMode.Glass;
        private int _overlayOpacityPct = 75;
        private bool IsTransparentBg { get { return _bgMode == OverlayBackgroundMode.Transparent; } }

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
        private float _armLift; // 0 = resting on record, 1 = lifted off platter during swap
        private float _vinylSwapT = 1f; // 0..1 when swapping old/new vinyl on track skip
        private int _vinylSwapDir = 1;  // +1 = next (old right, new from left), -1 = prev (old left, new from right)
        private double _vinylSwapStartMs;
        private bool _vinylWaitingArt;
        private Bitmap _vinylOutLabel;
        private Color _vinylOutAccent = AppSettings.DefaultAccent;
        private double _vinylOutAngle;

        // Cassette Deck animation state (reel inertia + mechanical eject/reload swap)
        private double _cassReelAngle;
        private float _cassReelSpeed;
        private float _cassSwapT = 1f;
        private int _cassSwapDir = 1;
        private double _cassSwapStartMs;
        private bool _cassWaitingArt;
        private string _cassOutTitle;
        private string _cassOutArtist;
        private Color _cassOutAccent = AppSettings.DefaultAccent;
        private float _cassOutProg = 0.38f;
        private double _cassOutAngle;

        // Split-Flap Display animation state (per-digit volume flips + rapid track cascade + 3D cover flip)
        private readonly string[] _flapVolOld = new string[] { "6", "8", "" };
        private readonly string[] _flapVolCur = new string[] { "6", "8", "" };
        private readonly float[] _flapVolT = new float[] { 1f, 1f, 1f };
        private readonly float[] _flapVolDelay = new float[] { 0f, 0f, 0f };
        private int _flapVolCount = 2;
        private string _flapLastVolKey;
        private float _flapTrackT = 1f;
        private string _flapTrackOldTitle;
        private string _flapTrackOldArtist;
        private string _flapTrackDrum1;
        private string _flapTrackDrum2;
        private float _flapCoverT = 1f;
        private bool _flapCoverTwoStage;
        private bool _flapCoverWaitingArt;
        private double _flapCoverStartMs;
        private Bitmap _flapOutCover;

        // Hi-Fi Receiver animation state (stereo L/R LED bars, peak-hold decay, power-on sweep, VFD scan-wipe)
        private float _hifiLedL;
        private float _hifiLedR;
        private float _hifiPeakL;
        private float _hifiPeakR;
        private float _hifiPeakHoldL;
        private float _hifiPeakHoldR;
        private float _hifiBootT = 1f;
        private float _hifiWipeT = 1f;
        private int _hifiWipeDir = 1;
        private string _hifiOutTitle;
        private string _hifiOutArtist;

        private bool _hasCustomPos;
        private int _cardX;
        private int _cardY;

        private bool _hovered;
        private bool _dragging;
        private bool _moveMode;
        private Point _dragStartMouse;
        private Point _dragStartCard;
        private Point _lastDragMouse;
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
        private Font _fontTiny;
        private Font _fontFlapDigit;
        private Font _fontFlapTitle;
        private float _fontBuiltScale = -1f;
        private AppFont _fontBuiltFamily = (AppFont)(-1);

        public event Action<int, int> PositionCommitted;
        public event Action HiddenIdle;
        public event Action<ActionKind> MediaActionClicked;
        public event Action<float> VolumeDragChanged;
        public event Action<float> VolumeDragCommitted;
        public event Action<double> SeekRequested;
        public event Action<Point> ContextMenuRequested;
        public event Action<string, bool> LikeStateChanged;
        public event Action<ShuffleModeState> ShuffleStateChanged;

        public bool IsOverlayVisible { get { return _state != AnimState.Hidden; } }
        public PlaybackExtrasState CurrentExtras { get { return _extras; } }
        public bool IsCurrentTrackLiked { get { return _track.HasTrack && _likedTracks.Contains(CurrentTrackLikeKey()); } }

        public void SyncShuffleState(ShuffleModeState mode)
        {
            bool changed = (_extras.ShuffleMode != mode || _extras.ShuffleActive != (mode != ShuffleModeState.Off));
            _extras.ShuffleMode = mode;
            _extras.ShuffleActive = (mode != ShuffleModeState.Off);
            if (changed && _state != AnimState.Hidden)
            {
                WakeLoop();
                RenderLayered();
            }
        }

        public void SyncLikedState(string trackKey, bool liked)
        {
            if (string.IsNullOrEmpty(trackKey)) return;
            bool changed = liked ? _likedTracks.Add(trackKey) : _likedTracks.Remove(trackKey);
            if (changed && _state != AnimState.Hidden)
            {
                WakeLoop();
                RenderLayered();
            }
        }

        public Bitmap CloneCover()
        {
            if (_cover == null) return null;
            try { return (Bitmap)_cover.Clone(); } catch { return null; }
        }

        internal void ReleaseIdleResources()
        {
            _surface.Release();
            _dragCache.Release();
            for (int i = 0; i < _shadowBuf.Length; i++)
            {
                if (_shadowBuf[i] != null) { _shadowBuf[i].Dispose(); _shadowBuf[i] = null; }
                _shadowKey[i] = null;
            }
            if (_vinylDiscCache != null) { _vinylDiscCache.Dispose(); _vinylDiscCache = null; _vinylDiscCachePx = 0; }
            if (_coverLabelCache != null) { _coverLabelCache.Dispose(); _coverLabelCache = null; _coverLabelSrc = null; _coverLabelCachePx = 0; }
            if (_vinylOutLabel != null) { _vinylOutLabel.Dispose(); _vinylOutLabel = null; }
            _vinylSwapT = 1f;
            _vinylWaitingArt = false;
            _armLift = 0f;
            _cassSwapT = 1f;
            _cassWaitingArt = false;
            _flapTrackT = 1f;
            _flapCoverT = 1f;
            _flapCoverWaitingArt = false;
            if (_flapOutCover != null) { _flapOutCover.Dispose(); _flapOutCover = null; }
            for (int i = 0; i < 3; i++) { _flapVolT[i] = 1f; _flapVolDelay[i] = 0f; }
            _hifiBootT = 1f;
            _hifiWipeT = 1f;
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
            _pacer = new FramePacer(this, Native.GetPrimaryRefreshRateHz(), OnTick);
            _backdropTimer = new System.Windows.Forms.Timer();
            _backdropTimer.Interval = 30;
            _backdropTimer.Tick += OnBackdropTimerTick;

            _clickThroughHitTimer = new System.Windows.Forms.Timer();
            _clickThroughHitTimer.Interval = 30;
            _clickThroughHitTimer.Tick += delegate { PollSelectiveClickThrough(false); };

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
                if (_alwaysShowOverlay && _clickThrough && !_moveMode) cp.ExStyle |= WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Keep WDA_NONE so OBS, Discord screen share, and screenshots can capture the overlay!
            Native.TrySetCaptureExcluded(Handle, false);
            _appliedClickThrough = false;
            UpdateClickThroughStyle();
        }

        private void UpdateClickThroughStyle()
        {
            bool pureCt = _alwaysShowOverlay && _clickThrough && !_clickThroughAllowControls && !_moveMode;
            bool selectiveCt = IsSelectiveClickThrough;

            if (selectiveCt && _state != AnimState.Hidden)
            {
                _lastCtMouseScreen = new Point(int.MinValue, int.MinValue);
                if (!_clickThroughHitTimer.Enabled) _clickThroughHitTimer.Start();
                PollSelectiveClickThrough(true);
                return;
            }

            if (_clickThroughHitTimer.Enabled) _clickThroughHitTimer.Stop();

            if (pureCt)
            {
                _hovered = false;
                _doneHovered = false;
                _hoveredCtrl = -1;
                _pressedCtrl = -1;
                _hoveredZone = null;
            }
            if (!IsHandleCreated) return;
            if (pureCt == _appliedClickThrough && Native.IsClickThrough(Handle) == pureCt) return;
            _appliedClickThrough = pureCt;
            Native.SetClickThrough(Handle, pureCt);
        }

        internal void PollSelectiveClickThroughAt(Point screenPt, bool force)
        {
            if (!IsSelectiveClickThrough || !IsHandleCreated || _state == AnimState.Hidden) return;
            if (_dragMode != OverlayDragMode.None)
            {
                if (_appliedClickThrough || Native.IsClickThrough(Handle))
                {
                    _appliedClickThrough = false;
                    Native.SetClickThrough(Handle, false);
                }
                return;
            }

            if (!force && screenPt == _lastCtMouseScreen) return;
            _lastCtMouseScreen = screenPt;

            Rectangle cardScreen = CurrentCardScreenRect();
            Rectangle paddedCard = Rectangle.Inflate(cardScreen, 8, 8);
            bool insideCard = paddedCard.Contains(screenPt);
            bool overControl = false;

            if (insideCard)
            {
                PointF pt = ToLogical(PointToClient(screenPt));
                int ctrl = HitTestPlaybackButton(pt);
                string zone = ctrl >= 0 ? "ctrl"
                            : (HitTestSeekBar(pt) ? "seek"
                            : (HitTestVolumeBar(pt) ? "volbar"
                            : (HitTestDialRing(pt) ? "dial" : null)));
                overControl = (zone != null);

                bool stateDirty = false;
                if (!_hovered)
                {
                    _hovered = true;
                    if (_showExtraControls && _ctrlMode != OverlayRevealMode.Off) RequestExtrasPoll(false);
                    stateDirty = true;
                }
                if (ctrl != _hoveredCtrl || zone != _hoveredZone)
                {
                    _hoveredCtrl = ctrl;
                    _hoveredZone = zone;
                    stateDirty = true;
                }
                if (stateDirty) WakeLoop();
            }
            else if (_hovered || _hoveredCtrl >= 0 || _hoveredZone != null)
            {
                _hovered = false;
                _doneHovered = false;
                _hoveredCtrl = -1;
                _pressedCtrl = -1;
                _hoveredZone = null;
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                WakeLoop();
            }

            bool wantCt = !overControl;
            if (wantCt != _appliedClickThrough || Native.IsClickThrough(Handle) != wantCt)
            {
                _appliedClickThrough = wantCt;
                Native.SetClickThrough(Handle, wantCt);
            }
        }

        private void PollSelectiveClickThrough(bool force)
        {
            PollSelectiveClickThroughAt(Control.MousePosition, force);
        }

        private void RebuildFonts()
        {
            if (Math.Abs(_fontBuiltScale - _scale) < 0.01f && _fontBuiltFamily == Gfx.ActiveFont) return;
            DisposeFonts();
            _fontTitle = Gfx.UiFont(14f, true, false, _scale);
            _fontPillTitle = Gfx.UiFont(13f, true, false, _scale);
            _fontArtist = Gfx.UiFont(11f, false, false, _scale);
            _fontValue = Gfx.UiFont(13f, true, false, _scale);
            _fontDialPct = Gfx.UiFont(26f, true, true, _scale);
            _fontDialSub = Gfx.UiFont(10f, true, false, _scale);
            _fontHint = Gfx.UiFont(11f, false, false, _scale);
            _fontButton = Gfx.UiFont(11f, true, false, _scale);
            _fontTiny = Gfx.UiFont(8.5f, true, false, _scale);
            _fontFlapDigit = Gfx.UiFontBold(27f, _scale);
            _fontFlapTitle = Gfx.UiFont(12.5f, true, false, _scale);
            _fontBuiltScale = _scale;
            _fontBuiltFamily = Gfx.ActiveFont;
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
            if (_fontTiny != null) { _fontTiny.Dispose(); _fontTiny = null; }
            if (_fontFlapDigit != null) { _fontFlapDigit.Dispose(); _fontFlapDigit = null; }
            if (_fontFlapTitle != null) { _fontFlapTitle.Dispose(); _fontFlapTitle = null; }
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
                case OverlayIconMode.Cassette: return 278f;
                case OverlayIconMode.SplitFlap: return 352f;
                case OverlayIconMode.HiFiReceiver: return 364f;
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
                case OverlayIconMode.Waveform: baseH = 124f; break;
                case OverlayIconMode.Cassette: baseH = 174f; break;
                case OverlayIconMode.SplitFlap: baseH = 106f; break;
                case OverlayIconMode.HiFiReceiver: baseH = 112f; break;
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
                    case OverlayIconMode.Waveform: return (track ? 124f : 94f) + extra;
                    case OverlayIconMode.Cassette: return (track ? 174f : 168f) + extra;
                    case OverlayIconMode.SplitFlap: return (track ? 106f : 94f) + extra;
                    case OverlayIconMode.HiFiReceiver: return (track ? 112f : 96f) + extra;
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
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, audioSensitivityPercent, _showExtraControls);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent, bool showExtraControls)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, audioSensitivityPercent, showExtraControls, _overlayOpacityPct);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent, bool showExtraControls, int overlayOpacityPercent)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, audioSensitivityPercent, showExtraControls, overlayOpacityPercent, _bgMode);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent, bool showExtraControls, int overlayOpacityPercent, OverlayBackgroundMode backgroundMode)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, audioSensitivityPercent, showExtraControls, overlayOpacityPercent, backgroundMode, _clickThrough);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent, bool showExtraControls, int overlayOpacityPercent, OverlayBackgroundMode backgroundMode, bool clickThrough)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, audioSensitivityPercent, showExtraControls, overlayOpacityPercent, backgroundMode, clickThrough, _clickThroughAllowControls);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent, bool showExtraControls, int overlayOpacityPercent, OverlayBackgroundMode backgroundMode, bool clickThrough, bool clickThroughAllowControls)
        {
            ApplyAppearance(accent, scalePercent, autoHideMs, showTrackInfo, iconMode, useCoverColor, controlsMode, progressMode, alwaysShowOverlay, audioSensitivityPercent, showExtraControls, overlayOpacityPercent, backgroundMode, clickThrough, clickThroughAllowControls, _scrollLongTitles);
        }

        public void ApplyAppearance(Color accent, int scalePercent, int autoHideMs, bool showTrackInfo, OverlayIconMode iconMode, bool useCoverColor, OverlayRevealMode controlsMode, OverlayRevealMode progressMode, bool alwaysShowOverlay, int audioSensitivityPercent, bool showExtraControls, int overlayOpacityPercent, OverlayBackgroundMode backgroundMode, bool clickThrough, bool clickThroughAllowControls, bool scrollLongTitles)
        {
            bool layoutChanged = (iconMode != _iconMode || controlsMode != _ctrlMode || progressMode != _progMode);
            bool bgChanged = (backgroundMode != _bgMode);
            bool opacityRevealed = (_overlayOpacityPct >= 100 && overlayOpacityPercent < 100);
            bool prevAlways = _alwaysShowOverlay;
            bool scrollTurnedOn = (!_scrollLongTitles && scrollLongTitles);

            _accent = accent;
            _userScale = Math.Max(0.7f, Math.Min(1.6f, scalePercent / 100f));
            _scale = _userScale * _dpi;
            _autoHideMs = Math.Max(300, autoHideMs);
            _alwaysShowOverlay = alwaysShowOverlay;
            _clickThrough = clickThrough;
            _clickThroughAllowControls = clickThroughAllowControls;
            _audioSensitivityPct = Math.Max(50, Math.Min(300, audioSensitivityPercent));
            _audioMeter.Sensitivity = _audioSensitivityPct / 100f;
            _bgMode = backgroundMode;
            _overlayOpacityPct = Math.Max(0, Math.Min(100, overlayOpacityPercent));
            _showTrackInfo = showTrackInfo;
            _scrollLongTitles = scrollLongTitles;
            if (scrollTurnedOn) _marqueeStartMs = _clock.Elapsed.TotalMilliseconds;
            _iconMode = iconMode;
            _useCoverColor = useCoverColor;
            _ctrlMode = controlsMode;
            _showExtraControls = showExtraControls;
            _progMode = progressMode;

            UpdateClickThroughStyle();
            RebuildFonts();

            if (layoutChanged)
            {
                _ctrlReveal = ShouldShowControlsTarget ? 1f : 0f;
                _progReveal = ShouldShowProgressTarget ? 1f : 0f;
                _currentW = TargetW;
                _currentH = TargetH;
                if (_iconMode == OverlayIconMode.SplitFlap)
                {
                    SyncSplitFlapVolumeDigits(true);
                }
                else if (_iconMode == OverlayIconMode.HiFiReceiver)
                {
                    _hifiBootT = 0f;
                    _hifiLedL = 0f;
                    _hifiLedR = 0f;
                    _hifiPeakL = 0f;
                    _hifiPeakR = 0f;
                }
            }

            if (prevAlways && !alwaysShowOverlay)
            {
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
            }

            Size = new Size(CanvasPixelW, CanvasPixelH);
            EnsureValidPosition();
            if (_state != AnimState.Hidden)
            {
                if ((layoutChanged || bgChanged || opacityRevealed) && !IsTransparentBg && _overlayOpacityPct < 100)
                {
                    CancelPendingBackdropRefresh();
                    Rectangle capRect = RestingCardScreenRect();
                    _backdrop.CaptureSingleExcluding(Handle, capRect);
                    _lastCapturedRect = capRect;
                    _lastBackdropRefreshMs = _clock.Elapsed.TotalMilliseconds;
                    _backdropBurstUntilMs = _lastBackdropRefreshMs + 600.0;
                }
                else if (IsTransparentBg || _overlayOpacityPct >= 100)
                {
                    CancelPendingBackdropRefresh();
                }
                UpdateBackdropTimerState();
                if (_progMode != OverlayRevealMode.Off) RequestTimelinePoll(true);
                if (_showExtraControls && _ctrlMode != OverlayRevealMode.Off) RequestExtrasPoll(true);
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
            CancelPendingBackdropRefresh();
            _backdropTimer.Stop();
            _clickThroughHitTimer.Stop();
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
                _pacer.SetTargetFps(_dragging ? _pacer.MaxFps : Math.Min(120, _pacer.MaxFps));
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
            _coverLabelSrc = null;
            if (_coverLabelCache != null) { _coverLabelCache.Dispose(); _coverLabelCache = null; _coverLabelCachePx = 0; }
            if (_vinylWaitingArt)
            {
                _vinylWaitingArt = false;
                // Keep new vinyl ready with the freshly loaded cover before it slides onto the platter
            }
            if (_cassWaitingArt)
            {
                _cassWaitingArt = false;
            }
            if (_iconMode == OverlayIconMode.SplitFlap && _state != AnimState.Hidden)
            {
                if (_flapCoverWaitingArt)
                {
                    _flapCoverWaitingArt = false;
                }
                else if (_prevCover != null && _flapCoverT >= 0.98f)
                {
                    BeginSplitFlapCoverFlip(false, _prevCover);
                }
            }
            else
            {
                _flapCoverWaitingArt = false;
            }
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
            bool wasVisible = (_state != AnimState.Hidden);
            if (preview) ShowPreview();
            else if (wasVisible)
            {
                WakeLoop();
                RenderLayered();
            }
            if (wasVisible && NeedsLiveBackdrop)
            {
                RequestAsyncBackdropRefresh(RestingCardScreenRect());
            }
            return p;
        }

        public void ResetToDefaultPosition(bool preview)
        {
            _hasCustomPos = false;
            EnsureValidPosition();
            bool wasVisible = (_state != AnimState.Hidden);
            if (preview) ShowPreview();
            if (wasVisible && NeedsLiveBackdrop)
            {
                RequestAsyncBackdropRefresh(RestingCardScreenRect());
            }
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

        private Rectangle RestingCardScreenRect()
        {
            int w = (int)Math.Round(_currentW * _scale);
            int h = (int)Math.Round(_currentH * _scale);
            int xShift = (int)Math.Round((LogicalBoxW - _currentW) * 0.5f * _scale);
            int yShift = (int)Math.Round((LogicalMaxH - _currentH) * _scale);
            return new Rectangle(_cardX + xShift, _cardY + yShift, w, h);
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
                case OverlayIconMode.Cassette:
                    return new RectangleF(b.X + (b.Width - 68f) * 0.5f, b.Bottom - 36f, 68f, 24f);
                case OverlayIconMode.SpotifyLogo:
                    return new RectangleF(b.Right - 64f, b.Y + (b.Height - 24f) * 0.5f, 56f, 24f);
                case OverlayIconMode.SplitFlap:
                    return new RectangleF(b.Right - 72f, b.Y + 28f, 58f, 24f);
                case OverlayIconMode.HiFiReceiver:
                    return new RectangleF(b.Right - 73f, b.Y + (b.Height - CurrentExtraH - 24f) * 0.5f, 58f, 24f);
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

                if (_iconMode == OverlayIconMode.Vinyl)
                {
                    BeginVinylSwap(_trackTransDir);
                }
                else if (_iconMode == OverlayIconMode.Cassette)
                {
                    BeginCassetteSwap(_trackTransDir);
                }
                else if (_iconMode == OverlayIconMode.SplitFlap)
                {
                    BeginSplitFlapTrackCascade(info.Title, info.Artist);
                    BeginSplitFlapCoverFlip(true, _cover);
                }
                else if (_iconMode == OverlayIconMode.HiFiReceiver)
                {
                    _hifiOutTitle = _track.Title;
                    _hifiOutArtist = _track.Artist;
                    _hifiWipeDir = _trackTransDir;
                    _hifiWipeT = 0f;
                }
            }
            else if (changed)
            {
                _prevTitle = null;
                _prevArtist = null;
                _trackTransT = 1f;
                _vinylSwapT = 1f;
                _vinylWaitingArt = false;
                _cassSwapT = 1f;
                _cassWaitingArt = false;
                _flapTrackT = 1f;
                _flapCoverT = 1f;
                _flapCoverWaitingArt = false;
                _hifiWipeT = 1f;
            }

            _track = info;
            _isPreviewTrack = false;
            if (changed)
            {
                double nowMs = _clock.Elapsed.TotalMilliseconds;
                _marqueeStartMs = nowMs;
                _timeline = new TrackTimeline();
                _likeHoldUntilMs = 0;
                if (_progMode != OverlayRevealMode.Off) RequestTimelinePoll(true);
                if (_showExtraControls && _ctrlMode != OverlayRevealMode.Off)
                {
                    RequestExtrasPoll(true);
                    _extrasFollowUpDueMs = nowMs + 420.0;
                }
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
            bool volChanged = !wasHidden && (Math.Abs(st.Volume - _targetVolume) > 0.003f || st.Muted != _muted);
            _found = st.Found;
            _targetVolume = st.Volume;
            _muted = st.Muted;

            if (volChanged)
            {
                _volPopVel = Math.Min(3.4f, _volPopVel + 2.4f);
            }

            if (icon != _icon) _iconT = 0f;
            _icon = icon;
            _actionText = actionText;

            if (wasHidden)
            {
                _displayVolume = st.Volume;
                _muteBlend = st.Muted ? 1f : 0f;
                _iconT = 1f;
                _volPop = 0f;
                _volPopVel = 0f;
                _hoverScale = 1f;
                _hoverScaleVel = 0f;
                _coverZoom = 0f;
                _pressedCtrl = -1;
                _donePress = 0f;
                _repeatSpin = 0f;
                _smartSparklePop = 0f;
                _smartSparklePopVel = 0f;
                _heartPop = 0f;
                _heartPopVel = 0f;
                for (int i = 0; i < 6; i++)
                {
                    _ctrlHov[i] = 0f; _ctrlSp[i] = 0f; _ctrlSpVel[i] = 0f;
                    _ctrlPress[i] = 0f; _ctrlKick[i] = 0f; _ctrlRipple[i] = 0f;
                }
                _accentShown = EffectiveAccent;
                _ctrlReveal = ShouldShowControlsTarget ? 1f : 0f;
                _progReveal = ShouldShowProgressTarget ? 1f : 0f;
                _currentW = TargetW;
                _currentH = TargetH;
                _marqueeStartMs = _clock.Elapsed.TotalMilliseconds;
                if (_progMode != OverlayRevealMode.Off) RequestTimelinePoll(true);
                if (_showExtraControls && _ctrlMode != OverlayRevealMode.Off) RequestExtrasPoll(true);
                bool playing = (_isPreviewTrack || _track.IsPlaying) && !_muted && _displayVolume > 0.01f;
                _armPos = playing ? 1f : 0f;
                _vinylSpeed = playing ? 58f : 0f;
                _cassReelSpeed = playing ? 128f : 0f;
                _eqEnergy = playing ? 1f : 0f;
                SyncSplitFlapVolumeDigits(true);
                _hifiBootT = (_iconMode == OverlayIconMode.HiFiReceiver) ? 0f : 1f;
                _hifiLedL = 0f;
                _hifiLedR = 0f;
                _hifiPeakL = 0f;
                _hifiPeakR = 0f;
                _hifiPeakHoldL = 0f;
                _hifiPeakHoldR = 0f;
            }

            EnsureValidPosition();
            TriggerShow();
        }

        public void EnterMoveMode()
        {
            _moveMode = true;
            UpdateClickThroughStyle();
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
            UpdateClickThroughStyle();
            RenderLayered();
        }

        public void RefreshLanguage()
        {
            RebuildFonts();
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

                // Capture clean blurred backdrop ONCE before showing (skip in pure Transparent mode!)
                if (!IsTransparentBg && _overlayOpacityPct < 100)
                {
                    Rectangle capRect = RestingCardScreenRect();
                    _backdrop.CaptureSingle(capRect);
                    _lastCapturedRect = capRect;
                    _lastBackdropRefreshMs = now;
                    _backdropBurstUntilMs = now + 800.0;
                    _lastFgHwnd = Native.GetForegroundWindow();
                    if (_lastFgHwnd != IntPtr.Zero) Native.GetWindowRect(_lastFgHwnd, out _lastFgRect);
                }

                if (!Visible) Show();
                UpdateBackdropTimerState();
                UpdateClickThroughStyle();
            }
            else if (_state == AnimState.Hiding)
            {
                _state = AnimState.Showing;
                _stateStartMs = now - _opacity * 190.0;
                UpdateBackdropTimerState();
                UpdateClickThroughStyle();
            }

            if (!_pacer.IsRunning)
            {
                _lastTickMs = now;
                _pacer.SetTargetFps(Math.Min(120, _pacer.MaxFps));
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

        #region Live Adaptive Backdrop Refresh (Glass & Tinted modes)

        private bool NeedsLiveBackdrop
        {
            get { return _state == AnimState.Visible && !IsTransparentBg && _overlayOpacityPct < 100 && !_dragging; }
        }

        private void UpdateBackdropTimerState()
        {
            bool want = (_state == AnimState.Visible || _state == AnimState.Showing) && !IsTransparentBg && _overlayOpacityPct < 100;
            if (want)
            {
                if (!_backdropTimer.Enabled) _backdropTimer.Start();
            }
            else
            {
                if (_backdropTimer.Enabled) _backdropTimer.Stop();
            }
        }

        private void CancelPendingBackdropRefresh()
        {
            _backdropReqGen++;
            if (_refreshExcluded)
            {
                if (!IsDisposed && IsHandleCreated) Native.TrySetCaptureExcluded(Handle, false);
                _refreshExcluded = false;
            }
        }

        private void OnBackdropTimerTick(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) { _backdropTimer.Stop(); return; }
            if (_state == AnimState.Hidden || IsTransparentBg || _overlayOpacityPct >= 100)
            {
                _backdropTimer.Stop();
                return;
            }
            if (_backdropRefreshBusy) return;

            double now = _clock.Elapsed.TotalMilliseconds;

            // Live ~20 Hz local screen patching during 240 Hz dragging so videos, animated wallpapers,
            // and changing windows behind the dragged overlay update live instead of showing a frozen drag-start frame!
            if (_dragging)
            {
                if (now - _lastBackdropRefreshMs >= 48.0)
                {
                    RequestAsyncDragAtlasPatch();
                }
                return;
            }

            if (_state != AnimState.Visible) return;
            // Wait until smooth hover expand/collapse finishes before re-sampling dimensions
            if (Math.Abs(_currentW - TargetW) > 1.5f || Math.Abs(_currentH - TargetH) > 1.5f) return;

            Rectangle curRect = RestingCardScreenRect();
            bool forceImmediate =
                Math.Abs(curRect.X - _lastCapturedRect.X) > 2 ||
                Math.Abs(curRect.Y - _lastCapturedRect.Y) > 2 ||
                Math.Abs(curRect.Width - _lastCapturedRect.Width) > 2 ||
                Math.Abs(curRect.Height - _lastCapturedRect.Height) > 2;
            if (forceImmediate)
            {
                _backdropBurstUntilMs = Math.Max(_backdropBurstUntilMs, now + 600.0);
            }

            IntPtr fg = Native.GetForegroundWindow();
            Native.RECT fgRect = new Native.RECT();
            if (fg != IntPtr.Zero) Native.GetWindowRect(fg, out fgRect);
            if (fg != _lastFgHwnd ||
                fgRect.Left != _lastFgRect.Left || fgRect.Top != _lastFgRect.Top ||
                fgRect.Right != _lastFgRect.Right || fgRect.Bottom != _lastFgRect.Bottom)
            {
                _lastFgHwnd = fg;
                _lastFgRect = fgRect;
                forceImmediate = true;
                // Keep high-rate 18 Hz live updates for 1.2s while newly opened/moved apps finish animating & painting
                _backdropBurstUntilMs = Math.Max(_backdropBurstUntilMs, now + 1200.0);
            }

            double elapsed = now - _lastBackdropRefreshMs;
            if (!forceImmediate)
            {
                uint lastInputTick;
                bool userActive = Native.TryGetLastInputTick(out lastInputTick) &&
                    (unchecked((uint)Environment.TickCount - lastInputTick) < 2500u);
                double intervalMs = (now < _backdropBurstUntilMs) ? 55.0
                                  : (userActive ? 100.0 : 220.0);
                if (elapsed < intervalMs) return;
            }

            RequestAsyncBackdropRefresh(curRect);
        }

        private void RequestAsyncDragAtlasPatch()
        {
            if (_backdropRefreshBusy || IsDisposed || !IsHandleCreated || !_dragging || IsTransparentBg || _overlayOpacityPct >= 100) return;

            Rectangle capRect;
            int patchAx, patchAy, patchW, patchH, trimL, trimT, trimR, trimB;
            if (!_backdrop.ComputeAtlasPatchRegion(CurrentCardScreenRect(), out capRect,
                out patchAx, out patchAy, out patchW, out patchH,
                out trimL, out trimT, out trimR, out trimB))
            {
                return;
            }

            _backdropRefreshBusy = true;
            _lastBackdropRefreshMs = _clock.Elapsed.TotalMilliseconds;
            int gen = _backdropReqGen;
            float sat = _backdrop.Saturation;

            bool excluded = Native.TrySetCaptureExcluded(Handle, true);
            _refreshExcluded = excluded;

            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                byte[] patchBytes = null;
                try
                {
                    patchBytes = BackdropCapture.CaptureAtlasPatchBytes(capRect, patchW, patchH, sat);
                }
                catch { patchBytes = null; }

                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _backdropRefreshBusy = false;
                            if (_refreshExcluded)
                            {
                                Native.TrySetCaptureExcluded(Handle, false);
                                _refreshExcluded = false;
                            }

                            if (gen != _backdropReqGen || IsDisposed || !_dragging || IsTransparentBg || patchBytes == null)
                            {
                                return;
                            }

                            if (_backdrop.ApplyAtlasPatchBytes(patchBytes, patchAx, patchAy, patchW, patchH, trimL, trimT, trimR, trimB))
                            {
                                RenderDragFast();
                            }
                        }));
                    }
                }
                catch { }
            });
        }

        private void RequestAsyncBackdropRefresh(Rectangle rect)
        {
            if (_backdropRefreshBusy || IsDisposed || !IsHandleCreated || !NeedsLiveBackdrop) return;
            if (rect.Width < 8 || rect.Height < 8) return;

            _backdropRefreshBusy = true;
            _lastBackdropRefreshMs = _clock.Elapsed.TotalMilliseconds;
            _lastCapturedRect = rect;
            int gen = _backdropReqGen;
            float sat = _backdrop.Saturation;

            bool excluded = Native.TrySetCaptureExcluded(Handle, true);
            _refreshExcluded = excluded;

            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                byte[] px = null;
                Bitmap thumb = null;
                try
                {
                    thumb = BackdropCapture.CaptureBlurredThumbnail(rect, sat, out px);
                }
                catch
                {
                    if (thumb != null) { thumb.Dispose(); thumb = null; }
                }

                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            _backdropRefreshBusy = false;
                            if (_refreshExcluded)
                            {
                                Native.TrySetCaptureExcluded(Handle, false);
                                _refreshExcluded = false;
                            }

                            if (gen != _backdropReqGen || IsDisposed || !NeedsLiveBackdrop || thumb == null)
                            {
                                if (thumb != null) thumb.Dispose();
                                return;
                            }

                            bool changed = _backdrop.CommitCapturedSingle(thumb, px, rect);
                            if (changed)
                            {
                                _backdropBurstUntilMs = Math.Max(_backdropBurstUntilMs, _clock.Elapsed.TotalMilliseconds + 900.0);
                                WakeLoop();
                                RenderLayered();
                            }
                        }));
                        return;
                    }
                }
                catch { }

                if (thumb != null) thumb.Dispose();
            });
        }

        #endregion

        #region Silky 120 FPS Animation Loop

        private void OnTick()
        {
            if (_dragging)
            {
                _pacer.SetTargetFps(_pacer.MaxFps);
                Point cur = Control.MousePosition;
                if (cur != _lastDragMouse)
                {
                    _lastDragMouse = cur;
                    _cardX = _dragStartCard.X + (cur.X - _dragStartMouse.X);
                    _cardY = _dragStartCard.Y + (cur.Y - _dragStartMouse.Y);
                    _hasCustomPos = true;
                    RenderDragFast();
                }
                return;
            }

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
            _accentShown = Gfx.ApproachColor(_accentShown, EffectiveAccent, 1f - (float)Math.Exp(-dt * 11f));
            _currentW = Gfx.Approach(_currentW, TargetW, dt, 16f);
            _currentH = Gfx.Approach(_currentH, TargetH, dt, 16f);
            if (_backdrop.IsFading) _backdrop.StepFade(dt);

            if (_progMode != OverlayRevealMode.Off && !_isPreviewTrack && _track.HasTrack && now - _lastTimelinePollMs >= 1500.0)
            {
                RequestTimelinePoll(false);
            }
            if (_showExtraControls && _ctrlMode != OverlayRevealMode.Off && !_isPreviewTrack)
            {
                if (_extrasFollowUpDueMs > 0 && now >= _extrasFollowUpDueMs)
                {
                    _extrasFollowUpDueMs = 0;
                    RequestExtrasPoll(true);
                }
                else if (now - _lastExtrasPollMs >= 1800.0)
                {
                    RequestExtrasPoll(false);
                }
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

            // Cassette Deck reel inertia + mechanical eject & reload swap
            if (_iconMode == OverlayIconMode.Cassette)
            {
                if (_cassSwapT < 1f)
                {
                    const float CassSwapSec = 1.04f;
                    float nextT = _cassSwapT + dt / CassSwapSec;
                    if (_cassWaitingArt && nextT >= 0.48f)
                    {
                        if ((now - _cassSwapStartMs) < 380.0) nextT = 0.48f;
                        else _cassWaitingArt = false;
                    }
                    _cassSwapT = Math.Min(1f, nextT);
                    if (_cassSwapT < 0.46f)
                    {
                        float outSpd = mediaPlaying ? 68f * (1f - Gfx.Clamp01(_cassSwapT / 0.42f)) : 0f;
                        _cassOutAngle = (_cassOutAngle + outSpd * dt) % 360.0;
                    }
                    float inSpd = (_cassSwapT > 0.78f && mediaPlaying) ? 132f * Gfx.Clamp01((_cassSwapT - 0.78f) / 0.22f) : 0f;
                    _cassReelSpeed = inSpd;
                    if (_cassReelSpeed > 0.1f) _cassReelAngle = (_cassReelAngle + _cassReelSpeed * dt) % 360.0;
                    if (_cassSwapT >= 1f) _cassWaitingArt = false;
                }
                else
                {
                    float targetCassSpeed = mediaPlaying ? 132f : 0f;
                    _cassReelSpeed = Gfx.Approach(_cassReelSpeed, targetCassSpeed, dt, mediaPlaying ? 6.5f : 5.2f);
                    if (_cassReelSpeed > 0.1f) _cassReelAngle = (_cassReelAngle + _cassReelSpeed * dt) % 360.0;
                }
            }
            else if (_cassReelSpeed > 0.05f)
            {
                _cassReelSpeed = Gfx.Approach(_cassReelSpeed, 0f, dt, 8f);
            }

            // Split-Flap Display: independent 3D digit flips, rapid track cascade, and 3D cover flip
            bool anyFlapVolFlipping = false;
            if (_iconMode == OverlayIconMode.SplitFlap)
            {
                SyncSplitFlapVolumeDigits(false);
                for (int i = 0; i < 3; i++)
                {
                    if (_flapVolDelay[i] > 0f)
                    {
                        _flapVolDelay[i] = Math.Max(0f, _flapVolDelay[i] - dt);
                        anyFlapVolFlipping = true;
                    }
                    else if (_flapVolT[i] < 1f)
                    {
                        _flapVolT[i] = Math.Min(1f, _flapVolT[i] + dt / 0.145f);
                        if (_flapVolT[i] < 1f) anyFlapVolFlipping = true;
                    }
                }
                if (_flapTrackT < 1f)
                {
                    _flapTrackT = Math.Min(1f, _flapTrackT + dt / 0.50f);
                }
                if (_flapCoverT < 1f)
                {
                    float dur = _flapCoverTwoStage ? 0.42f : 0.24f;
                    float nextC = _flapCoverT + dt / dur;
                    if (_flapCoverTwoStage && _flapCoverWaitingArt && nextC >= 0.48f)
                    {
                        if ((now - _flapCoverStartMs) < 320.0) nextC = 0.48f;
                        else _flapCoverWaitingArt = false;
                    }
                    _flapCoverT = Math.Min(1f, nextC);
                    if (_flapCoverT >= 1f)
                    {
                        _flapCoverWaitingArt = false;
                        _flapCoverTwoStage = false;
                        if (_flapOutCover != null) { _flapOutCover.Dispose(); _flapOutCover = null; }
                    }
                }
            }

            // Hi-Fi Receiver: animated volume-driven stereo L/R VU groove, lingering peak-hold, boot sweep & relay track-skip wave
            if (_iconMode == OverlayIconMode.HiFiReceiver)
            {
                if (_hifiBootT < 1f) _hifiBootT = Math.Min(1f, _hifiBootT + dt / 0.42f);
                if (_hifiWipeT < 1f) _hifiWipeT = Math.Min(1f, _hifiWipeT + dt / 0.42f);

                float tgtL = 0f;
                float tgtR = 0f;
                if (mediaPlaying)
                {
                    float vol = Gfx.Clamp01(_displayVolume);
                    double p = _eqPhase;
                    float grooveL = (float)(0.52 * Math.Sin(p * 0.95) + 0.32 * Math.Sin(p * 2.15 + 0.7) + 0.16 * Math.Sin(p * 3.45 + 1.9));
                    float grooveR = (float)(0.52 * Math.Sin(p * 0.90 + 0.85) + 0.32 * Math.Sin(p * 2.02 + 2.1) + 0.16 * Math.Sin(p * 3.25 + 0.4));
                    float swing = (0.04f + 0.13f * (float)Math.Sqrt(vol)) * _eqEnergy;
                    float volKick = Math.Max(0f, _volPop) * 0.25f;
                    tgtL = Gfx.Clamp01(vol * 0.90f + grooveL * swing + volKick);
                    tgtR = Gfx.Clamp01(vol * 0.88f + grooveR * swing + volKick);
                }
                _hifiLedL = Gfx.Approach(_hifiLedL, tgtL, dt, tgtL > _hifiLedL ? 26f : 14f);
                _hifiLedR = Gfx.Approach(_hifiLedR, tgtR, dt, tgtR > _hifiLedR ? 26f : 14f);

                if (_hifiLedL >= _hifiPeakL) { _hifiPeakL = _hifiLedL; _hifiPeakHoldL = 0.36f; }
                else if (_hifiPeakHoldL > 0f) { _hifiPeakHoldL = Math.Max(0f, _hifiPeakHoldL - dt); }
                else { _hifiPeakL = Math.Max(_hifiLedL, _hifiPeakL - dt * 1.25f); }

                if (_hifiLedR >= _hifiPeakR) { _hifiPeakR = _hifiLedR; _hifiPeakHoldR = 0.36f; }
                else if (_hifiPeakHoldR > 0f) { _hifiPeakHoldR = Math.Max(0f, _hifiPeakHoldR - dt); }
                else { _hifiPeakR = Math.Max(_hifiLedR, _hifiPeakR - dt * 1.25f); }
            }
            else if (_hifiLedL > 0.005f || _hifiLedR > 0.005f || _hifiPeakL > 0.005f || _hifiPeakR > 0.005f)
            {
                _hifiLedL = Gfx.Approach(_hifiLedL, 0f, dt, 14f);
                _hifiLedR = Gfx.Approach(_hifiLedR, 0f, dt, 14f);
                _hifiPeakL = Gfx.Approach(_hifiPeakL, 0f, dt, 14f);
                _hifiPeakR = Gfx.Approach(_hifiPeakR, 0f, dt, 14f);
            }

            // Silky-smooth wave ribbon with dramatic dynamic contrast: calm/small/slow when quiet, soaring/fast/vivid when loud!
            if (_iconMode == OverlayIconMode.Waveform)
            {
                float bass, mid, treble, energy;
                bool liveWave = _audioMeter.CopyWaveEnergies(out bass, out mid, out treble, out energy);
                float volScale = 0.22f + 0.78f * (float)Math.Pow(Gfx.Clamp01(_displayVolume), 0.70);
                float previewSwell = 0.5f + 0.5f * (float)Math.Sin(_eqPhase * 0.28);
                float liveDyn = Gfx.Clamp01((energy * 0.82f + Math.Max(bass, mid) * 0.26f) * volScale);
                float tgtAmp = liveWave ? liveDyn
                             : (_isPreviewTrack ? ((0.10f + 0.86f * previewSwell) * volScale * _eqEnergy) : 0.04f * _eqEnergy);
                float tgtEcho = liveWave ? Gfx.Clamp01((energy * 0.68f + mid * 0.28f + treble * 0.18f) * volScale)
                              : (_isPreviewTrack ? ((0.06f + 0.64f * previewSwell) * volScale * _eqEnergy) : 0.0f);
                float tgtRipple = liveWave ? Gfx.Clamp01((energy * 0.65f + treble * 0.45f) * volScale)
                                : (_isPreviewTrack ? (0.55f * previewSwell * _eqEnergy) : 0f);
                _waveDispAmp = Gfx.Approach(_waveDispAmp, tgtAmp, dt, tgtAmp > _waveDispAmp ? 24f : 6.2f);
                _waveEchoAmp = Gfx.Approach(_waveEchoAmp, tgtEcho, dt, tgtEcho > _waveEchoAmp ? 18f : 5.5f);
                _waveRipple = Gfx.Approach(_waveRipple, tgtRipple, dt, 10f);
                float speedDrive = liveWave ? Gfx.Clamp01(energy * volScale) : (previewSwell * volScale);
                float tgtSpeed = liveWave ? (0.70f + (float)Math.Pow(speedDrive, 1.05) * 11.8f)
                               : (_isPreviewTrack ? (0.95f + speedDrive * 7.5f) : 0.65f);
                _waveFlowSpeed = Gfx.Approach(_waveFlowSpeed, tgtSpeed, dt, tgtSpeed > _waveFlowSpeed ? 14f : 4.2f);
                _waveFlowPhase += dt * _waveFlowSpeed;
            }

            // Smooth vinyl spin + mechanical skip swap (arm lifts -> old disc slides out -> new disc slides in -> arm drops!)
            bool swappingVinyl = (_iconMode == OverlayIconMode.Vinyl && _vinylSwapT < 1f);
            if (swappingVinyl)
            {
                const float SwapDurationSec = 1.02f;
                float nextT = _vinylSwapT + dt / SwapDurationSec;
                // Wait briefly (up to 420 ms) while platter is clear so the incoming disc wears the new track's cover!
                if (_vinylWaitingArt && nextT >= 0.44f)
                {
                    if ((now - _vinylSwapStartMs) < 420.0)
                    {
                        nextT = 0.44f;
                    }
                    else
                    {
                        _vinylWaitingArt = false;
                    }
                }
                _vinylSwapT = Math.Min(1f, nextT);

                float t = _vinylSwapT;
                float armTarget;
                float liftTarget;
                if (t < 0.22f)
                {
                    armTarget = (1f - Gfx.EaseOutCubic(t / 0.22f)) * (mediaPlaying ? 1f : 0f);
                    liftTarget = Gfx.EaseOutCubic(Math.Min(1f, t / 0.14f));
                }
                else if (t < 0.78f)
                {
                    armTarget = 0f;
                    liftTarget = 1f;
                }
                else
                {
                    float p = (t - 0.78f) / 0.22f;
                    armTarget = Gfx.EaseOutCubic(p) * (mediaPlaying ? 1f : 0f);
                    liftTarget = (t < 0.84f) ? 1f : (1f - Gfx.EaseInCubic((t - 0.84f) / 0.16f));
                }
                _armPos = armTarget;
                _armLift = liftTarget * (mediaPlaying || t < 0.84f ? 1f : 0f);

                // Gently coast the old disc down during exit and spin the new disc up as needle drops
                float outSpeed = (t < 0.46f) ? (mediaPlaying ? 38f : 0f) : 0f;
                _vinylOutAngle = (_vinylOutAngle + outSpeed * dt) % 360.0;
                float inSpeed = (t > 0.76f && mediaPlaying) ? (62f * Gfx.Clamp01((t - 0.76f) / 0.24f)) : 0f;
                _vinylSpeed = inSpeed;
                if (_vinylSpeed > 0.1f) _vinylAngle = (_vinylAngle + _vinylSpeed * dt) % 360.0;

                if (_vinylSwapT >= 1f)
                {
                    _vinylWaitingArt = false;
                    _armLift = 0f;
                    if (_vinylOutLabel != null) { _vinylOutLabel.Dispose(); _vinylOutLabel = null; }
                }
            }
            else
            {
                float targetVinylSpeed = mediaPlaying ? 62f : 0f;
                _vinylSpeed = Gfx.Approach(_vinylSpeed, targetVinylSpeed, dt, 5f);
                if (_vinylSpeed > 0.1f) _vinylAngle = (_vinylAngle + _vinylSpeed * dt) % 360.0;
                _armPos = Gfx.Approach(_armPos, mediaPlaying ? 1f : 0f, dt, 8f);
                _armLift = Gfx.Approach(_armLift, 0f, dt, 10f);
            }

            bool microActive = StepOsdMicroAnimations(dt);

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
                        CancelPendingBackdropRefresh();
                        _backdropTimer.Stop();
                        _clickThroughHitTimer.Stop();
                        _pacer.Stop();
                        Hide();
                        ReleaseIdleResources();
                        Action idle = HiddenIdle;
                        if (idle != null) idle();
                        return;
                    }
                }
            }

            if (_actionText != null && now >= _mediaOverlayUntilMs)
            {
                _actionText = null;
                _icon = OsdIcon.Volume;
            }

            RenderLayered();

            bool transitioning =
                _state != AnimState.Visible || _moveMode || _hovered || microActive || _backdrop.IsFading ||
                _actionText != null || (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs) ||
                _trackTransT < 1f || _coverTransT < 1f || _iconT < 1f || _vinylSwapT < 1f ||
                _cassSwapT < 1f || _flapTrackT < 1f || _flapCoverT < 1f || anyFlapVolFlipping ||
                _hifiBootT < 1f || _hifiWipeT < 1f ||
                Math.Abs(_displayVolume - _targetVolume) > 0.002f ||
                Math.Abs(_muteBlend - (_muted ? 1f : 0f)) > 0.004f ||
                Math.Abs(_hoverGlow - (_hovered ? 1f : 0f)) > 0.004f ||
                Math.Abs(_ctrlReveal - (ShouldShowControlsTarget ? 1f : 0f)) > 0.004f ||
                Math.Abs(_progReveal - (ShouldShowProgressTarget ? 1f : 0f)) > 0.004f ||
                Math.Abs(_currentW - TargetW) > 0.2f || Math.Abs(_currentH - TargetH) > 0.2f ||
                Math.Abs(_accentShown.R - EffectiveAccent.R) + Math.Abs(_accentShown.G - EffectiveAccent.G) + Math.Abs(_accentShown.B - EffectiveAccent.B) > 2;

            // When pinned Always-On and completely settled/paused, park the frame pacer to keep idle CPU at ~0%
            if (_alwaysShowOverlay && !transitioning && !mediaPlaying && _vinylSpeed <= 0.2f && _cassReelSpeed <= 0.2f &&
                _eqEnergy <= 0.02f && Math.Abs(_armPos) <= 0.01f && _hifiLedL <= 0.01f && _hifiLedR <= 0.01f &&
                _hifiPeakL <= 0.01f && _hifiPeakR <= 0.01f)
            {
                _pacer.Stop();
            }
            else if (transitioning)
            {
                _pacer.SetTargetFps(Math.Min(120, _pacer.MaxFps));
            }
            else
            {
                // Steady ambient playback: 45 FPS for smooth Vinyl spin, 40 FPS for live EQ/Wave or marquee, 30 FPS for Cassette/Hi-Fi, 24 FPS otherwise
                int ambFps = (_iconMode == OverlayIconMode.Vinyl) ? 45
                           : ((_iconMode == OverlayIconMode.Equalizer || _iconMode == OverlayIconMode.Waveform || _marqueeActive) ? 40
                           : ((_iconMode == OverlayIconMode.Cassette || _iconMode == OverlayIconMode.HiFiReceiver) ? 30 : 24));
                _pacer.SetTargetFps(ambFps);
            }
        }

        private static bool StepSpring(ref float pos, ref float vel, float target, float dt, float stiffness, float damping)
        {
            if (Math.Abs(target - pos) <= 0.0015f && Math.Abs(vel) <= 0.012f)
            {
                pos = target;
                vel = 0f;
                return false;
            }
            int sub = dt > 0.018f ? 2 : 1;
            float sdt = dt / sub;
            for (int i = 0; i < sub; i++)
            {
                float f = (target - pos) * stiffness;
                vel = (vel + f * sdt) * (float)Math.Exp(-damping * sdt);
                pos += vel * sdt;
            }
            return true;
        }

        private bool StepOsdMicroAnimations(float dt)
        {
            bool active = false;

            // Playback controls (Prev / Play-Pause / Next / Shuffle / Repeat / Like)
            for (int i = 0; i < 6; i++)
            {
                float hTgt = (_hoveredCtrl == i) ? 1f : 0f;
                if (Math.Abs(_ctrlHov[i] - hTgt) > 0.002f) { _ctrlHov[i] = Gfx.Approach(_ctrlHov[i], hTgt, dt, 18f); active = true; }
                else _ctrlHov[i] = hTgt;

                if (StepSpring(ref _ctrlSp[i], ref _ctrlSpVel[i], hTgt, dt, 360f, 21f)) active = true;

                if (_ctrlKick[i] > 0.001f)
                {
                    _ctrlKick[i] = Math.Max(0f, _ctrlKick[i] - dt * 6.0f);
                    active = true;
                }
                else _ctrlKick[i] = 0f;

                float pTgt = (_pressedCtrl == i || _ctrlKick[i] > 0.42f) ? 1f : 0f;
                if (Math.Abs(_ctrlPress[i] - pTgt) > 0.002f)
                {
                    _ctrlPress[i] = Gfx.Approach(_ctrlPress[i], pTgt, dt, pTgt > _ctrlPress[i] ? 34f : 22f);
                    active = true;
                }
                else _ctrlPress[i] = pTgt;

                if (_ctrlRipple[i] > 0f)
                {
                    _ctrlRipple[i] += dt * 3.1f;
                    if (_ctrlRipple[i] >= 1f) _ctrlRipple[i] = 0f;
                    else active = true;
                }
            }

            if (_repeatSpin > 0.001f)
            {
                _repeatSpin = Math.Max(0f, _repeatSpin - dt * 3.2f);
                active = true;
            }
            else _repeatSpin = 0f;

            if (StepSpring(ref _smartSparklePop, ref _smartSparklePopVel, 0f, dt, 340f, 18f))
            {
                if (_smartSparklePop > 0.40f) { _smartSparklePop = 0.40f; if (_smartSparklePopVel > 0f) _smartSparklePopVel *= 0.25f; }
                else if (_smartSparklePop < -0.25f) { _smartSparklePop = -0.25f; if (_smartSparklePopVel < 0f) _smartSparklePopVel *= 0.25f; }
                active = true;
            }

            if (StepSpring(ref _heartPop, ref _heartPopVel, 0f, dt, 340f, 18f))
            {
                if (_heartPop > 0.35f) { _heartPop = 0.35f; if (_heartPopVel > 0f) _heartPopVel *= 0.25f; }
                else if (_heartPop < -0.25f) { _heartPop = -0.25f; if (_heartPopVel < 0f) _heartPopVel *= 0.25f; }
                active = true;
            }

            // Move-mode Done button
            float dTgt = (_moveMode && _doneHovered) ? 1f : 0f;
            if (Math.Abs(_doneHov - dTgt) > 0.002f) { _doneHov = Gfx.Approach(_doneHov, dTgt, dt, 18f); active = true; }
            else _doneHov = dTgt;
            if (StepSpring(ref _doneSp, ref _doneSpVel, dTgt, dt, 350f, 21f)) active = true;
            if (_donePress > 0.002f) { _donePress = Gfx.Approach(_donePress, 0f, dt, 22f); active = true; }
            else _donePress = 0f;

            // Seek bar, Volume bar, Rotary dial hover/drag springs
            float seekTgt = (_dragMode == OverlayDragMode.Seek || _hoveredZone == "seek") ? 1f : 0f;
            if (Math.Abs(_seekHov - seekTgt) > 0.002f) { _seekHov = Gfx.Approach(_seekHov, seekTgt, dt, 18f); active = true; }
            else _seekHov = seekTgt;
            if (StepSpring(ref _seekSp, ref _seekSpVel, seekTgt, dt, 340f, 22f)) active = true;

            float volTgt = (_dragMode == OverlayDragMode.VolumeBar || _hoveredZone == "volbar") ? 1f : 0f;
            if (Math.Abs(_volBarHov - volTgt) > 0.002f) { _volBarHov = Gfx.Approach(_volBarHov, volTgt, dt, 18f); active = true; }
            else _volBarHov = volTgt;
            if (StepSpring(ref _volBarSp, ref _volBarSpVel, volTgt, dt, 340f, 22f)) active = true;

            float dialTgt = (_dragMode == OverlayDragMode.VolumeDial || _hoveredZone == "dial") ? 1f : 0f;
            if (Math.Abs(_dialHov - dialTgt) > 0.002f) { _dialHov = Gfx.Approach(_dialHov, dialTgt, dt, 18f); active = true; }
            else _dialHov = dialTgt;
            if (StepSpring(ref _dialSp, ref _dialSpVel, dialTgt, dt, 340f, 22f)) active = true;

            // Volume % change spring pop
            if (StepSpring(ref _volPop, ref _volPopVel, 0f, dt, 320f, 20f))
            {
                if (_volPop > 0.18f) { _volPop = 0.18f; if (_volPopVel > 0f) _volPopVel *= 0.3f; }
                active = true;
            }

            // Subtle whole-overlay hover lift / drag press (keep rock-steady in selective click-through!)
            float hsTgt = _dragging ? 0.986f : ((_hovered && !_moveMode && !IsSelectiveClickThrough) ? 1.015f : 1f);
            if (StepSpring(ref _hoverScale, ref _hoverScaleVel, hsTgt, dt, 290f, 24f)) active = true;

            // Subtle album art hover zoom
            float czTgt = (_hovered && !_moveMode) ? 1f : 0f;
            if (Math.Abs(_coverZoom - czTgt) > 0.002f) { _coverZoom = Gfx.Approach(_coverZoom, czTgt, dt, 12f); active = true; }
            else _coverZoom = czTgt;

            return active;
        }

        #endregion

        #region Mouse & Drag (with real-time live backdrop)

        private PointF ToLogical(Point p) { return new PointF(p.X / _scale, p.Y / _scale); }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _hovered = true;
            Cursor = Cursors.Default;
            if (_showExtraControls && _ctrlMode != OverlayRevealMode.Off) RequestExtrasPoll(false);
            WakeLoop();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_dragging && _dragMode == OverlayDragMode.None)
            {
                if (IsSelectiveClickThrough)
                {
                    Rectangle paddedCard = Rectangle.Inflate(CurrentCardScreenRect(), 8, 8);
                    _hovered = paddedCard.Contains(Control.MousePosition);
                }
                else
                {
                    _hovered = false;
                }
                _doneHovered = false;
                _hoveredCtrl = -1;
                _pressedCtrl = -1;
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
            if (_showExtraControls)
            {
                if (!_btnShuffleRect.IsEmpty && _btnShuffleRect.Contains(p)) return 3;
                if (!_btnRepeatRect.IsEmpty && _btnRepeatRect.Contains(p)) return 4;
                if (!_btnLikeRect.IsEmpty && _btnLikeRect.Contains(p)) return 5;
            }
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
            if (_moveMode || _dialRadius < 12f) return false;
            float dx = p.X - _dialCenter.X;
            float dy = p.Y - _dialCenter.Y;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            if (_iconMode == OverlayIconMode.VolumeKnob)
            {
                return dist >= _dialRadius * 0.42f && dist <= _dialRadius * 1.03f;
            }
            if (_iconMode == OverlayIconMode.HiFiReceiver)
            {
                return dist <= _dialRadius * 1.18f;
            }
            return false;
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
            if (Math.Abs(level - _targetVolume) > 0.004f)
            {
                _volPopVel = Math.Min(2.4f, _volPopVel + 1.1f);
            }
            _found = true;
            _targetVolume = level;
            _displayVolume = level;
            _muted = false;
            _muteBlend = 0f;
            if (_iconMode == OverlayIconMode.SplitFlap) SyncSplitFlapVolumeDigits(false);
            _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

            double now = _clock.Elapsed.TotalMilliseconds;
            if (forceEmit || Math.Abs(level - _lastVolDragSent) >= 0.005f && (now - _lastVolDragPushMs >= 10.0))
            {
                _lastVolDragSent = level;
                _lastVolDragPushMs = now;
                Action<float> handler = VolumeDragChanged;
                if (handler != null) handler(level);
            }
            WakeLoop();
            RenderLayered();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            PointF p = ToLogical(e.Location);

            if (e.Button == MouseButtons.Right && _moveMode) { ExitMoveMode(); return; }
            if (e.Button != MouseButtons.Left) return;
            if (_moveMode && GetDoneButtonRect().Contains(p)) { _donePress = 1f; ExitMoveMode(); return; }

            int ctrlHit = HitTestPlaybackButton(p);
            if (ctrlHit >= 0)
            {
                _pressedCtrl = ctrlHit;
                _ctrlKick[ctrlHit] = 1f;
                _ctrlPress[ctrlHit] = Math.Max(_ctrlPress[ctrlHit], 0.4f);
                _ctrlRipple[ctrlHit] = 0.001f;
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

                if (ctrlHit <= 2)
                {
                    ActionKind act = ctrlHit == 0 ? ActionKind.PrevTrack : (ctrlHit == 1 ? ActionKind.PlayPause : ActionKind.NextTrack);
                    Action<ActionKind> handler = MediaActionClicked;
                    if (handler != null) handler(act);
                    RequestTimelinePoll(true);
                }
                else if (ctrlHit == 3)
                {
                    ShuffleModeState curMode = _extras.ShuffleMode;
                    if (curMode == ShuffleModeState.Off && _extras.ShuffleActive) curMode = ShuffleModeState.On;
                    ShuffleModeState nextMode = curMode == ShuffleModeState.Off
                        ? ShuffleModeState.On
                        : (curMode == ShuffleModeState.On ? ShuffleModeState.Smart : ShuffleModeState.Off);
                    _extras.ShuffleMode = nextMode;
                    _extras.ShuffleActive = (nextMode != ShuffleModeState.Off);
                    if (nextMode == ShuffleModeState.Smart) _smartSparklePopVel = 7.4f;
                    else if (nextMode == ShuffleModeState.On) _smartSparklePopVel = 3.8f;

                    int reqGen = ++_shuffleReqGen;
                    _shuffleHoldUntilMs = _clock.Elapsed.TotalMilliseconds + 1400.0;
                    Action<ShuffleModeState> evSh = ShuffleStateChanged;
                    if (evSh != null && !_isPreviewTrack) evSh(nextMode);
                    if (!_isPreviewTrack)
                    {
                        MediaController.CycleShuffleAsync(nextMode, delegate(PlaybackExtrasState st)
                        {
                            ApplyShuffleCycleResult(st, reqGen);
                        });
                    }
                }
                else if (ctrlHit == 4)
                {
                    RepeatModeState nextRep = _extras.RepeatMode == RepeatModeState.None
                        ? RepeatModeState.List
                        : (_extras.RepeatMode == RepeatModeState.List ? RepeatModeState.Track : RepeatModeState.None);
                    _extras.RepeatMode = nextRep;
                    _repeatSpin = 1f;
                    if (!_isPreviewTrack)
                    {
                        MediaController.SetRepeatModeAsync(nextRep, delegate(PlaybackExtrasState st)
                        {
                            ApplyExtrasResult(st);
                        });
                    }
                }
                else if (ctrlHit == 5)
                {
                    string key = CurrentTrackLikeKey();
                    string title = _track.HasTrack ? _track.Title : null;
                    bool nowLiked;
                    if (_likedTracks.Contains(key)) { _likedTracks.Remove(key); nowLiked = false; }
                    else { _likedTracks.Add(key); nowLiked = true; }
                    _heartPopVel = nowLiked ? 7.2f : 4.2f;
                    Action<string, bool> evLike = LikeStateChanged;
                    if (evLike != null && !_isPreviewTrack) evLike(key, nowLiked);

                    if (!_isPreviewTrack)
                    {
                        int gen = ++_likeReqGen;
                        _likeHoldUntilMs = _clock.Elapsed.TotalMilliseconds + 2600.0;
                        MediaController.ToggleLikeAsync(title, nowLiked, delegate(bool ok, bool likedKnown, bool realLiked)
                        {
                            try
                            {
                                if (!IsDisposed && IsHandleCreated)
                                {
                                    BeginInvoke(new Action(delegate
                                    {
                                        if (gen != _likeReqGen) return;
                                        if (likedKnown)
                                        {
                                            _likeHoldUntilMs = 0;
                                            if (realLiked) _likedTracks.Add(key);
                                            else _likedTracks.Remove(key);
                                            Action<string, bool> ev2 = LikeStateChanged;
                                            if (ev2 != null) ev2(key, realLiked);
                                            WakeLoop();
                                        }
                                    }));
                                }
                            }
                            catch { }
                        });
                    }
                }

                WakeLoop();
                return;
            }

            if (HitTestSeekBar(p))
            {
                _dragMode = OverlayDragMode.Seek;
                _seekFrac = SeekFromBarPoint(p);
                _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                Capture = true;
                WakeLoop();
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

            if (!IsSelectiveClickThrough && HitTestInteractive(p))
            {
                _dragging = true;
                _dragMode = OverlayDragMode.MoveWindow;
                _dragStartMouse = Control.MousePosition;
                _lastDragMouse = _dragStartMouse;
                _dragStartCard = new Point(_cardX, _cardY);
                Capture = true;
                CancelPendingBackdropRefresh();
                if (IsTransparentBg)
                {
                    _backdropTimer.Stop();
                    RenderLayered();
                }
                else
                {
                    _backdrop.CaptureAtlasExcluding(Handle);
                    BuildDragClipPath();
                    _dragCache.Capture(CanvasPixelW, CanvasPixelH, DrawMattePass);
                    RenderDragFast();
                    _lastBackdropRefreshMs = _clock.Elapsed.TotalMilliseconds;
                    UpdateBackdropTimerState();
                }
                WakeLoop();
            }
        }

        private void BuildDragClipPath()
        {
            if (_dragClipRgn != IntPtr.Zero) { Native.DeleteObject(_dragClipRgn); _dragClipRgn = IntPtr.Zero; }
            RectangleF bounds = CurrentBoundsLogical();
            if (_iconMode == OverlayIconMode.VolumeKnob)
            {
                int dx = (int)Math.Round((bounds.X + (bounds.Width - DialSize) * 0.5f) * _scale);
                int dy = (int)Math.Round(bounds.Y * _scale);
                int dw = (int)Math.Round(DialSize * _scale);
                _dragClipRgn = Native.CreateEllipticRgn(dx + 1, dy + 1, dx + dw, dy + dw);
                float extra = CurrentExtraH;
                if (ShouldShowTrackRow || extra > 1f)
                {
                    float basePillH = ShouldShowTrackRow ? DialPillH : 0f;
                    int px = (int)Math.Round(bounds.X * _scale);
                    int py = (int)Math.Round((bounds.Y + DialSize + DialGap) * _scale);
                    int pw = (int)Math.Round(bounds.Width * _scale);
                    int ph = (int)Math.Round((basePillH + extra) * _scale);
                    int pd = (int)Math.Round(32f * _scale);
                    IntPtr pillRgn = Native.CreateRoundRectRgn(px + 1, py + 1, px + pw, py + ph, pd, pd);
                    Native.CombineRgn(_dragClipRgn, _dragClipRgn, pillRgn, Native.RGN_OR);
                    Native.DeleteObject(pillRgn);
                }
            }
            else
            {
                float rad = _iconMode == OverlayIconMode.SpotifyLogo
                    ? (CurrentExtraH > 2f ? Math.Min(22f, (bounds.Height - CurrentExtraH) * 0.5f) : bounds.Height * 0.5f)
                    : ((_iconMode == OverlayIconMode.Vinyl || _iconMode == OverlayIconMode.Cassette) ? 20f
                    : (_iconMode == OverlayIconMode.HiFiReceiver ? 16f : 18f));
                int x = (int)Math.Round(bounds.X * _scale);
                int y = (int)Math.Round(bounds.Y * _scale);
                int w = (int)Math.Round(bounds.Width * _scale);
                int h = (int)Math.Round(bounds.Height * _scale);
                int diam = (int)Math.Round(rad * 2f * _scale);
                _dragClipRgn = Native.CreateRoundRectRgn(x + 1, y + 1, x + w, y + h, diam, diam);
            }
        }

        private void DrawMattePass(LayeredSurface target)
        {
            Bitmap bmp = target.BeginDraw(CanvasPixelW, CanvasPixelH);
            target.BindForGdiText();
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.ScaleTransform(_scale, _scale);

                    RectangleF bounds = CurrentBoundsLogical();
                    double now = _clock.Elapsed.TotalMilliseconds;
                    Color mutedCol = Color.FromArgb(255, 228, 92, 92);
                    Color accent = _found ? Gfx.Lerp(_accentShown, mutedCol, _muteBlend) : Color.FromArgb(255, 148, 154, 166);
                    switch (_iconMode)
                    {
                        case OverlayIconMode.SpotifyLogo: DrawCompactCapsuleLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.VolumeKnob: DrawRotaryDialLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.Vinyl: DrawTurntableLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.Equalizer: DrawSpectrumLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.Waveform: DrawWaveformLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.Cassette: DrawCassetteLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.SplitFlap: DrawSplitFlapLayout(g, bounds, accent, now); break;
                        case OverlayIconMode.HiFiReceiver: DrawHiFiReceiverLayout(g, bounds, accent, now); break;
                        default: DrawAlbumCardLayout(g, bounds, accent, now); break;
                    }
                }
            }
            finally
            {
                target.UnbindForGdiText();
            }
        }

        private void RenderDragFast()
        {
            if (!IsHandleCreated) return;
            if (IsTransparentBg)
            {
                int tm = (int)Math.Round(Margin * _scale);
                byte tAlpha = (byte)Gfx.Clamp((int)Math.Round(_opacity * 255f), 0, 255);
                _surface.Present(Handle, new Point(_cardX - tm, _cardY - tm + (int)Math.Round(_slide * _scale)), tAlpha);
                return;
            }
            if (!_dragCache.IsReady)
            {
                RenderLayered();
                return;
            }

            RectangleF bounds = CurrentBoundsLogical();
            Rectangle cardPx = new Rectangle(
                (int)Math.Round(bounds.X * _scale),
                (int)Math.Round(bounds.Y * _scale),
                (int)Math.Round(bounds.Width * _scale),
                (int)Math.Round(bounds.Height * _scale));
            _dragCache.CompositeFast(_surface, _backdrop, _dragClipRgn, cardPx, CurrentCardScreenRect());

            int m = (int)Math.Round(Margin * _scale);
            byte alpha = (byte)Gfx.Clamp((int)Math.Round(_opacity * 255f), 0, 255);
            _surface.Present(Handle, new Point(_cardX - m, _cardY - m + (int)Math.Round(_slide * _scale)), alpha);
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
                // Position updates run on the monitor-refresh FramePacer cadence (e.g. 240 Hz)
                return;
            }

            if (_moveMode)
            {
                bool over = GetDoneButtonRect().Contains(pt);
                if (over != _doneHovered)
                {
                    _doneHovered = over;
                    Cursor = Cursors.Default;
                    WakeLoop();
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
                Cursor = Cursors.Default;
                WakeLoop();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right)
            {
                if (_moveMode) { ExitMoveMode(); return; }
                // Right-click context menu is ONLY available when click-through is turned OFF
                if (!_clickThrough)
                {
                    _lastActivityMs = _clock.Elapsed.TotalMilliseconds;
                    Action<Point> ctx = ContextMenuRequested;
                    if (ctx != null) ctx(Cursor.Position);
                }
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            if (_pressedCtrl >= 0) { _pressedCtrl = -1; WakeLoop(); }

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
                WakeLoop();
                RenderLayered();
                if (IsSelectiveClickThrough) PollSelectiveClickThrough(true);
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
                WakeLoop();
                RenderLayered();
                if (IsSelectiveClickThrough) PollSelectiveClickThrough(true);
                return;
            }

            if (!_dragging) return;

            _dragging = false;
            _dragMode = OverlayDragMode.None;
            Capture = false;
            CancelPendingBackdropRefresh();
            _dragCache.Release();
            if (_dragClipRgn != IntPtr.Zero) { Native.DeleteObject(_dragClipRgn); _dragClipRgn = IntPtr.Zero; }
            Point cur = Control.MousePosition;
            _cardX = _dragStartCard.X + (cur.X - _dragStartMouse.X);
            _cardY = _dragStartCard.Y + (cur.Y - _dragStartMouse.Y);
            Point p = ClampToScreens(new Point(_cardX, _cardY));
            _cardX = p.X;
            _cardY = p.Y;
            _hasCustomPos = true;
            _lastActivityMs = _clock.Elapsed.TotalMilliseconds;

            if (!IsTransparentBg)
            {
                Rectangle finalRect = RestingCardScreenRect();
                if (!_backdrop.BakeSingleFromAtlas(finalRect))
                {
                    _backdrop.CaptureSingleExcluding(Handle, finalRect);
                }
                _backdrop.ReleaseAtlas();
                _lastCapturedRect = finalRect;
                _lastBackdropRefreshMs = _clock.Elapsed.TotalMilliseconds;
                _backdropBurstUntilMs = _lastBackdropRefreshMs + 500.0;
            }
            UpdateBackdropTimerState();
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
            Gfx.TransparentSurfaceText = IsTransparentBg;
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.ScaleTransform(_scale, _scale);

                    RectangleF bounds = CurrentBoundsLogical();

                    float totalPop = _pop * _hoverScale;
                    if (Math.Abs(totalPop - 1f) > 0.001f)
                    {
                        float cx = bounds.X + bounds.Width * 0.5f;
                        float cy = bounds.Y + bounds.Height * 0.5f;
                        g.TranslateTransform(cx, cy);
                        g.ScaleTransform(totalPop, totalPop);
                        g.TranslateTransform(-cx, -cy);
                    }

                    double now = _clock.Elapsed.TotalMilliseconds;
                    Color mutedCol = Color.FromArgb(255, 228, 92, 92);
                    Color accent = _found ? Gfx.Lerp(_accentShown, mutedCol, _muteBlend) : Color.FromArgb(255, 148, 154, 166);
                    _btnPrevRect = RectangleF.Empty;
                    _btnPlayRect = RectangleF.Empty;
                    _btnNextRect = RectangleF.Empty;
                    _btnShuffleRect = RectangleF.Empty;
                    _btnRepeatRect = RectangleF.Empty;
                    _btnLikeRect = RectangleF.Empty;
                    _volBarRect = RectangleF.Empty;
                    _progBarRect = RectangleF.Empty;
                    _dialRadius = 0f;
                    _marqueeActive = false;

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
                        case OverlayIconMode.Cassette:
                            DrawCassetteLayout(g, bounds, accent, now);
                            break;
                        case OverlayIconMode.SplitFlap:
                            DrawSplitFlapLayout(g, bounds, accent, now);
                            break;
                        case OverlayIconMode.HiFiReceiver:
                            DrawHiFiReceiverLayout(g, bounds, accent, now);
                            break;
                        default:
                            DrawAlbumCardLayout(g, bounds, accent, now);
                            break;
                    }
                }
            }
            finally
            {
                Gfx.TransparentSurfaceText = false;
                _surface.UnbindForGdiText();
            }

            int m = (int)Math.Round(Margin * _scale);
            Point pos = new Point(_cardX - m, _cardY - m + (int)Math.Round(_slide * _scale));
            byte alpha = (byte)Gfx.Clamp((int)Math.Round(_opacity * 255f), 0, 255);
            _surface.Present(Handle, pos, alpha);
        }

        private void DrawCachedCardShadow(Graphics g, RectangleF card, float radius)
        {
            if (Math.Abs(_pop * _hoverScale - 1f) > 0.002f)
            {
                Gfx.DrawShadowOutside(g, card, radius, 0.9f);
                return;
            }
            int cw = CanvasPixelW;
            int ch = CanvasPixelH;
            string key = cw + "|" + ch + "|" + (int)Math.Round(card.X * 2f) + "|" + (int)Math.Round(card.Y * 2f) + "|" +
                         (int)Math.Round(card.Width * 2f) + "|" + (int)Math.Round(card.Height * 2f) + "|" + (int)Math.Round(radius * 2f) + "|" + (int)Math.Round(_scale * 100f);
            int slot = -1;
            for (int i = 0; i < _shadowKey.Length; i++)
            {
                if (_shadowKey[i] == key && _shadowBuf[i] != null) { slot = i; break; }
            }
            if (slot < 0)
            {
                slot = _shadowNextSlot;
                _shadowNextSlot = (_shadowNextSlot + 1) % _shadowBuf.Length;
                if (_shadowBuf[slot] != null) _shadowBuf[slot].Dispose();
                Bitmap sb = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb);
                using (Graphics sg = Graphics.FromImage(sb))
                {
                    sg.CompositingMode = CompositingMode.SourceCopy;
                    sg.Clear(Color.Transparent);
                    sg.CompositingMode = CompositingMode.SourceOver;
                    sg.SmoothingMode = SmoothingMode.AntiAlias;
                    sg.ScaleTransform(_scale, _scale);
                    Gfx.DrawShadowOutside(sg, card, radius, 0.9f);
                }
                _shadowBuf[slot] = sb;
                _shadowKey[slot] = key;
            }
            GraphicsState st = g.Save();
            g.ResetTransform();
            g.DrawImageUnscaled(_shadowBuf[slot], 0, 0);
            g.Restore(st);
        }

        internal static Color ComputeAccentGlassTint(Color accent, int opacityPercent)
        {
            Color srcAcc = Gfx.Luma(accent) > 0.76f ? Gfx.Darken(accent, 0.24f) : accent;
            float p = Gfx.Clamp01(opacityPercent / 100f);
            // Subtle accent infusion: slightly stronger hue at low opacity so a faint tint remains,
            // settling into sleek dark smoked glass with a refined ~18% accent tint at default 75%.
            float mix = 0.28f - 0.12f * p;
            Color rgb = Gfx.Lerp(Color.FromArgb(255, 20, 22, 26), srcAcc, mix);
            int tintAlpha = Gfx.Clamp((int)Math.Round(26f + p * 229f), 0, 255);
            return Color.FromArgb(tintAlpha, rgb.R, rgb.G, rgb.B);
        }

        private void DrawGlassCard(Graphics g, RectangleF card, RectangleF bounds, float radius)
        {
            if (IsTransparentBg)
            {
                // Keep alpha = 1 inside the card path (visually 100% invisible, 1/255)
                // so Windows UpdateLayeredWindow hit-testing catches hover & drag cleanly!
                using (GraphicsPath tp = Gfx.RoundRect(card, radius))
                {
                    GraphicsState ts = g.Save();
                    g.SetClip(tp);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    using (SolidBrush hitBrush = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                    {
                        g.FillRectangle(hitBrush, card);
                    }
                    g.Restore(ts);

                    if (_moveMode)
                    {
                        using (SolidBrush mb = new SolidBrush(Color.FromArgb(34, 16, 18, 22)))
                        using (Pen mp = new Pen(Color.FromArgb(128, 255, 255, 255), 1.1f))
                        {
                            mp.DashStyle = DashStyle.Dash;
                            g.FillPath(mb, tp);
                            g.DrawPath(mp, tp);
                        }
                    }
                }
                return;
            }

            Rectangle screenRect = LogicalToScreenRect(card, bounds);
            DrawCachedCardShadow(g, card, radius);
            if (_bgMode == OverlayBackgroundMode.Tinted)
            {
                Color tintCol = ComputeAccentGlassTint(_accentShown, _overlayOpacityPct);
                LiquidGlass.DrawGlassBase(g, card, radius, _backdrop, screenRect, _dragging, tintCol, _accentShown, 0, false);
                LiquidGlass.DrawGlassRimTinted(g, card, radius, _accentShown, 1f);
            }
            else
            {
                int tintAlpha = Gfx.Clamp((int)Math.Round(_overlayOpacityPct * 2.55f), 0, 255);
                LiquidGlass.DrawGlassBase(g, card, radius, _backdrop, screenRect, _dragging, Color.FromArgb(tintAlpha, 20, 22, 26), _accentShown, 0, false);
                LiquidGlass.DrawGlassRim(g, card, radius, -90f, 1f);
            }

            if (_hoverGlow > 0.02f)
            {
                Color hCol = (_bgMode == OverlayBackgroundMode.Tinted)
                    ? Gfx.Lerp(Color.White, _accentShown, 0.40f)
                    : Color.White;
                using (GraphicsPath p = Gfx.RoundRect(card, radius))
                using (Pen pen = new Pen(Color.FromArgb((int)(52 * _hoverGlow), hCol.R, hCol.G, hCol.B), 1.15f))
                {
                    g.DrawPath(pen, p);
                }
            }
        }

        private void DrawDoneButton(Graphics g, RectangleF doneRect)
        {
            float grow = _doneSp * 1.7f - _donePress * 1.8f;
            RectangleF dr = Gfx.Inset(doneRect, -grow);
            Color btn = Gfx.Lerp(_accentShown, Gfx.Lighten(_accentShown, 0.14f), _doneHov);
            if (_donePress > 0.01f) btn = Gfx.Lerp(btn, Gfx.Darken(btn, 0.10f), _donePress);
            using (GraphicsPath bp = Gfx.RoundRect(dr, 7f))
            using (SolidBrush bb = new SolidBrush(btn))
            {
                g.FillPath(bb, bp);
            }
            float textScale = 1f + _doneSp * 0.105f - _donePress * 0.09f;
            using (StringFormat csf = CenterFormat())
            {
                Gfx.DrawScaledText(g, Lang.T("osd.done"), _fontButton, Gfx.ContrastText(btn), dr, _scale, csf, textScale);
            }
        }

        private float DrawTopRightValueOrDone(Graphics g, RectangleF card, float rightPad, float topY, Color accent)
        {
            if (_moveMode)
            {
                RectangleF doneRect = GetDoneButtonRect();
                DrawDoneButton(g, doneRect);
                return doneRect.X - 8f;
            }

            bool showAction = (_actionText != null && _clock.Elapsed.TotalMilliseconds < _mediaOverlayUntilMs);
            string valueText = showAction ? _actionText
                             : (!_found ? "--"
                             : (_muted ? Lang.T("osd.muted") : ((int)Math.Round(_displayVolume * 100f)).ToString() + "%"));
            float popMag = Gfx.Clamp01(Math.Abs(_volPop) * 6f);
            Color baseVc = Gfx.Lerp(Color.FromArgb(242, 244, 248), Color.White, Math.Max(popMag, _volBarHov));
            Color vc = Gfx.Lerp(baseVc, Color.FromArgb(255, 242, 112, 112), _muteBlend);
            float vw = Gfx.MeasureCrispWidth(g, valueText, _fontValue, _scale);
            float vx = card.Right - rightPad - vw;
            float valScale = 1f + _volPop * 0.85f + _volBarSp * 0.06f;
            using (StringFormat rsf = new StringFormat(StringFormatFlags.NoWrap))
            {
                rsf.Alignment = StringAlignment.Far;
                rsf.LineAlignment = StringAlignment.Center;
                Gfx.DrawScaledText(g, valueText, _fontValue, vc, new RectangleF(vx - 12f, topY - 1f, vw + 12f, 20f), _scale, rsf, valScale);
            }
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
                float rOuter = dialRad - 10f + (lit ? (_dialSp * 1.1f) : 0f);
                float rInner = rOuter - (major ? 6f : 3.8f) - (lit ? (_dialSp * 0.7f) : 0f);
                Color tc = lit ? accent
                         : (IsTransparentBg ? Color.FromArgb(major ? 165 : 108, 255, 255, 255) : Color.FromArgb(major ? 68 : 34, 255, 255, 255));
                float x1 = cx + (float)Math.Cos(rad) * rInner;
                float y1 = cy + (float)Math.Sin(rad) * rInner;
                float x2 = cx + (float)Math.Cos(rad) * rOuter;
                float y2 = cy + (float)Math.Sin(rad) * rOuter;
                if (IsTransparentBg && !lit)
                {
                    using (Pen sh = new Pen(Color.FromArgb(major ? 125 : 85, 0, 0, 0), major ? 2.4f : 1.9f))
                    {
                        sh.StartCap = LineCap.Round; sh.EndCap = LineCap.Round;
                        g.DrawLine(sh, x1, y1, x2, y2);
                    }
                }
                using (Pen tp = new Pen(tc, major ? 1.6f : 1.15f))
                {
                    tp.StartCap = LineCap.Round; tp.EndCap = LineCap.Round;
                    g.DrawLine(tp, x1, y1, x2, y2);
                }
            }

            if (!IsTransparentBg)
            {
                RectangleF innerWell = Gfx.Inset(dial, 24f);
                using (SolidBrush wellBg = new SolidBrush(Color.FromArgb(56, 0, 0, 0)))
                using (Pen wellRim = new Pen(Color.FromArgb(20, 255, 255, 255), 1f))
                {
                    g.FillEllipse(wellBg, innerWell);
                    g.DrawEllipse(wellRim, innerWell);
                }
            }

            RectangleF arcRect = Gfx.Inset(dial, 22f);
            float arcW = 4.2f + _dialSp * 1.5f;
            if (IsTransparentBg)
            {
                using (Pen bgSh = new Pen(Color.FromArgb((int)(120 + 25 * _dialHov), 12, 14, 18), 5.0f + _dialSp * 1.2f))
                {
                    bgSh.StartCap = LineCap.Round; bgSh.EndCap = LineCap.Round;
                    g.DrawArc(bgSh, arcRect, 135f, 270f);
                }
            }
            using (Pen bgArc = new Pen(Color.FromArgb((int)((IsTransparentBg ? 90 : 38) + 22 * _dialHov), 255, 255, 255), 4.0f + _dialSp * 1.2f))
            {
                bgArc.StartCap = LineCap.Round; bgArc.EndCap = LineCap.Round;
                g.DrawArc(bgArc, arcRect, 135f, 270f);
            }
            if (activeSweep > 1.5f)
            {
                using (Pen actArc = new Pen(accent, arcW))
                {
                    actArc.StartCap = LineCap.Round; actArc.EndCap = LineCap.Round;
                    g.DrawArc(actArc, arcRect, 135f, activeSweep);
                }
            }

            double knobRad = (135.0 + activeSweep) * Math.PI / 180.0;
            float arcR = arcRect.Width * 0.5f;
            float kx = cx + (float)Math.Cos(knobRad) * arcR;
            float ky = cy + (float)Math.Sin(knobRad) * arcR;
            float dialDrag = (_dragMode == OverlayDragMode.VolumeDial) ? 1f : 0f;
            float knobR = 5.5f + _dialSp * 2.1f + dialDrag * 0.8f + Math.Max(0f, _volPop) * 5.5f;
            if (_dialHov > 0.02f || _volPop > 0.01f)
            {
                int hAlpha = Gfx.Clamp((int)((_dialHov * 62f + dialDrag * 42f + Math.Max(0f, _volPop) * 180f)), 0, 255);
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(accent, hAlpha)))
                {
                    float hr = knobR + 3.4f;
                    g.FillEllipse(halo, kx - hr, ky - hr, hr * 2f, hr * 2f);
                }
            }
            LiquidGlass.DrawThumb(g, new RectangleF(kx - knobR, ky - knobR, knobR * 2f, knobR * 2f), 1f);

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
                    DrawDoneButton(g, GetDoneButtonRect());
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
                    Color mainCol = Gfx.Lerp(Color.FromArgb(248, 249, 252), Color.FromArgb(255, 240, 112, 112), _muteBlend);
                    float dialScale = 1f + _volPop * 0.9f + _dialSp * 0.06f;
                    Gfx.DrawScaledText(g, mainText, mainFont, mainCol, new RectangleF(cx - 48f, cy - 22f, 96f, 34f), _scale, csf, dialScale);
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

        private static Bitmap BuildCircularLabelBitmap(Bitmap cover, int labelPx)
        {
            if (cover == null || labelPx < 4) return null;
            Bitmap dst = new Bitmap(labelPx, labelPx, PixelFormat.Format32bppPArgb);
            using (Bitmap scaled = new Bitmap(labelPx, labelPx, PixelFormat.Format32bppPArgb))
            {
                using (Graphics sg = Graphics.FromImage(scaled))
                {
                    sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    sg.DrawImage(cover, 0, 0, labelPx, labelPx);
                }
                using (Graphics lg = Graphics.FromImage(dst))
                using (TextureBrush tb = new TextureBrush(scaled))
                {
                    lg.CompositingMode = CompositingMode.SourceCopy;
                    lg.Clear(Color.Transparent);
                    lg.CompositingMode = CompositingMode.SourceOver;
                    lg.SmoothingMode = SmoothingMode.AntiAlias;
                    lg.FillEllipse(tb, 0.5f, 0.5f, labelPx - 1f, labelPx - 1f);
                }
            }
            return dst;
        }

        private void BeginVinylSwap(int direction)
        {
            // Snapshot outgoing vinyl cover so it keeps the old song's artwork while sliding off!
            if (_vinylOutLabel != null) { _vinylOutLabel.Dispose(); _vinylOutLabel = null; }
            int labelPx = Math.Max(16, (int)Math.Ceiling(132f * 0.44f * _scale));
            if (_coverLabelCache != null)
            {
                try { _vinylOutLabel = (Bitmap)_coverLabelCache.Clone(); } catch { _vinylOutLabel = null; }
            }
            else if (_cover != null)
            {
                try { _vinylOutLabel = BuildCircularLabelBitmap(_cover, labelPx); } catch { _vinylOutLabel = null; }
            }

            _vinylOutAccent = _accentShown;
            _vinylOutAngle = _vinylAngle;
            _vinylSwapDir = (direction < 0) ? -1 : 1; // +1 next -> old exits right, new enters from left
            _vinylSwapT = 0f;
            _vinylSwapStartMs = _clock.Elapsed.TotalMilliseconds;
            _vinylWaitingArt = true;
        }

        private void EnsureVinylDiscCache(float discSize, int padLogical)
        {
            int discCachePx = Math.Max(16, (int)Math.Ceiling((discSize + padLogical * 2f) * _scale));
            if (_vinylDiscCache != null && _vinylDiscCachePx == discCachePx) return;
            if (_vinylDiscCache != null) _vinylDiscCache.Dispose();
            _vinylDiscCache = new Bitmap(discCachePx, discCachePx, PixelFormat.Format32bppPArgb);
            _vinylDiscCachePx = discCachePx;
            using (Graphics dg = Graphics.FromImage(_vinylDiscCache))
            {
                dg.CompositingMode = CompositingMode.SourceCopy;
                dg.Clear(Color.Transparent);
                dg.CompositingMode = CompositingMode.SourceOver;
                dg.SmoothingMode = SmoothingMode.AntiAlias;
                dg.ScaleTransform(_scale, _scale);
                RectangleF lr = new RectangleF(padLogical, padLogical, discSize, discSize);
                using (SolidBrush disc = new SolidBrush(Color.FromArgb(255, 20, 21, 24)))
                    dg.FillEllipse(disc, lr);
                using (Pen groove = new Pen(Color.FromArgb(26, 255, 255, 255), 0.75f))
                {
                    for (float d = 6f; d < discSize * 0.29f; d += 4.2f)
                        dg.DrawEllipse(groove, Gfx.Inset(lr, d));
                }
                using (Pen discRim = new Pen(Color.FromArgb(56, 255, 255, 255), 1f))
                    dg.DrawEllipse(discRim, lr);
            }
        }

        private void DrawSingleVinylDisc(Graphics g, float cx, float cy, float discSize, int padLogical, double angleDeg, Bitmap labelBmp, Color fallbackAccent, float liftP)
        {
            float sc = 1f + liftP * 0.015f;
            float liftY = 0f;
            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy + liftY);
            if (Math.Abs(sc - 1f) > 0.001f) g.ScaleTransform(sc, sc);

            // Soft drop shadow beneath disc when lifted off the platter mat
            if (liftP > 0.04f)
            {
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(72f * liftP), 0, 255), 0, 0, 0)))
                    g.FillEllipse(sh, -discSize * 0.5f + 2f, -discSize * 0.5f + 6f + liftP * 5f, discSize, discSize);
            }

            // Cached matte vinyl body + 8 grooves
            g.DrawImage(_vinylDiscCache, -discSize * 0.5f - padLogical, -discSize * 0.5f - padLogical, discSize + padLogical * 2f, discSize + padLogical * 2f);

            // Rotating satin sheen & circular album cover label
            g.RotateTransform((float)angleDeg);
            using (SolidBrush sheen = new SolidBrush(Color.FromArgb((int)(24 + 8 * liftP), 255, 255, 255)))
            {
                g.FillPie(sheen, -discSize * 0.5f, -discSize * 0.5f, discSize, discSize, -30f, 34f);
                g.FillPie(sheen, -discSize * 0.5f, -discSize * 0.5f, discSize, discSize, 150f, 34f);
            }
            float labelSize = discSize * 0.44f;
            RectangleF labelR = new RectangleF(-labelSize * 0.5f, -labelSize * 0.5f, labelSize, labelSize);
            if (labelBmp != null)
            {
                g.DrawImage(labelBmp, labelR);
            }
            else
            {
                using (SolidBrush lb = new SolidBrush(fallbackAccent)) g.FillEllipse(lb, labelR);
            }

            // Center spindle hole cutout on the record itself
            using (SolidBrush hole = new SolidBrush(Color.FromArgb(255, 18, 19, 23)))
            using (Pen holeRim = new Pen(Color.FromArgb(120, 255, 255, 255), 1f))
            {
                g.FillEllipse(hole, -5f, -5f, 10f, 10f);
                g.DrawEllipse(holeRim, -5f, -5f, 10f, 10f);
            }
            g.Restore(st);
        }

        private void DrawTurntableLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 20f);

            float discSize = 132f;
            float discX = card.X + (card.Width - discSize) * 0.5f - 4f;
            float discY = card.Y + 18f;
            RectangleF discR = new RectangleF(discX, discY, discSize, discSize);
            float dcx = discR.X + discSize * 0.5f;
            float dcy = discR.Y + discSize * 0.5f;
            int padLogical = 6;

            EnsureVinylDiscCache(discSize, padLogical);

            float labelSize = discSize * 0.44f;
            int labelPx = Math.Max(16, (int)Math.Ceiling(labelSize * _scale));
            if (_cover != null && (_coverLabelCache == null || _coverLabelSrc != _cover || _coverLabelCachePx != labelPx))
            {
                if (_coverLabelCache != null) _coverLabelCache.Dispose();
                _coverLabelCache = BuildCircularLabelBitmap(_cover, labelPx);
                _coverLabelSrc = _cover;
                _coverLabelCachePx = labelPx;
            }

            // Permanent recessed turntable platter mat underneath (skip in pure Transparent mode so only the disc floats!)
            if (!IsTransparentBg)
            {
                using (SolidBrush well = new SolidBrush(Color.FromArgb(62, 0, 0, 0)))
                    g.FillEllipse(well, Gfx.Inset(discR, -5f));
                using (Pen matRing = new Pen(Color.FromArgb(24, 255, 255, 255), 1f))
                    g.DrawEllipse(matRing, Gfx.Inset(discR, 14f));
                using (SolidBrush matHub = new SolidBrush(Color.FromArgb(140, 14, 15, 18)))
                    g.FillEllipse(matHub, dcx - 18f, dcy - 18f, 36f, 36f);
                using (SolidBrush pinBase = new SolidBrush(Color.FromArgb(255, 205, 210, 220)))
                    g.FillEllipse(pinBase, dcx - 2.6f, dcy - 2.6f, 5.2f, 5.2f);
            }

            // Clipped to rounded glass card so sliding records cleanly enter/exit the card edges
            bool swapping = (_vinylSwapT < 1f);
            if (swapping)
            {
                float t = _vinylSwapT;
                float slideDist = card.Width + 24f;
                GraphicsState cardClip = g.Save();
                using (GraphicsPath cp = Gfx.RoundRect(card, 20f))
                {
                    g.SetClip(cp, CombineMode.Intersect);

                    // Old vinyl lifts & slides OUT in _vinylSwapDir (next -> RIGHT, prev -> LEFT)
                    if (t < 0.56f)
                    {
                        float pOut = Gfx.Clamp01((t - 0.14f) / 0.36f);
                        float liftOut = Gfx.Clamp01(t / 0.16f);
                        float dxOut = _vinylSwapDir * slideDist * Gfx.EaseInCubic(pOut);
                        DrawSingleVinylDisc(g, dcx + dxOut, dcy, discSize, padLogical, _vinylOutAngle, _vinylOutLabel, _vinylOutAccent, liftOut);
                    }

                    // New vinyl slides IN from -_vinylSwapDir (next -> from LEFT, prev -> from RIGHT)
                    if (t > 0.44f)
                    {
                        float pIn = Gfx.Clamp01((t - 0.44f) / 0.38f);
                        float settle = 1f - Gfx.EaseOutCubic(pIn);
                        float dxIn = -_vinylSwapDir * slideDist * settle;
                        DrawSingleVinylDisc(g, dcx + dxIn, dcy, discSize, padLogical, _vinylAngle, _coverLabelCache, accent, settle);
                    }
                }
                g.Restore(cardClip);
            }
            else
            {
                DrawSingleVinylDisc(g, dcx, dcy, discSize, padLogical, _vinylAngle, _coverLabelCache, accent, 0f);
            }

            // Minimalist animated pivoting Tonearm (swings off & lifts on skip, drops back on new record!)
            float pivotX = card.Right - 22f;
            float pivotY = card.Y + 28f;
            float armAngle = 6f + _armPos * 20f; // degrees from vertical down-left
            GraphicsState armSt = g.Save();
            g.TranslateTransform(pivotX, pivotY);
            g.RotateTransform(armAngle);
            float armScale = 1f + _armLift * 0.04f;
            if (Math.Abs(armScale - 1f) > 0.001f) g.ScaleTransform(armScale, armScale);
            float shOff = 1f + _armLift * 3.5f;
            using (Pen armShadow = new Pen(Color.FromArgb((int)(80 - 24 * _armLift), 0, 0, 0), 3.6f + _armLift * 1.4f))
            using (Pen armPen = new Pen(Color.FromArgb(230, 212, 218, 226), 2.4f))
            {
                armShadow.StartCap = LineCap.Round; armShadow.EndCap = LineCap.Round;
                armPen.StartCap = LineCap.Round; armPen.EndCap = LineCap.Round;
                g.DrawLine(armShadow, shOff, 2f + shOff, shOff, 76f + shOff);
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
            if (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs && !swapping)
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

            // Centered Track Title + Artist below record (cross-slides cleanly in sync with the vinyl swap!)
            if (ShouldShowTrackRow)
            {
                string curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
                string curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
                if (!_isPreviewTrack && !_track.IsPlaying)
                    curArtist = string.IsNullOrEmpty(curArtist) ? Lang.T("osd.paused") : (curArtist + " · " + Lang.T("osd.paused"));
                else if (string.IsNullOrEmpty(curArtist)) curArtist = "Spotify";

                RectangleF textArea = new RectangleF(card.X + 14f, discR.Bottom + 10f, card.Width - 28f, 40f);
                if (swapping && !string.IsNullOrEmpty(_prevTitle))
                {
                    float t = _vinylSwapT;
                    GraphicsState tClip = g.Save();
                    g.SetClip(textArea);
                    using (StringFormat csf = CenterFormat())
                    {
                        csf.Trimming = StringTrimming.EllipsisCharacter;
                        if (t < 0.56f)
                        {
                            float pOut = Gfx.Clamp01((t - 0.14f) / 0.36f);
                            float eOut = Gfx.EaseInCubic(pOut);
                            float dx = _vinylSwapDir * 84f * eOut;
                            float al = 1f - eOut;
                            Gfx.DrawCrispText(g, _prevTitle, _fontPillTitle, Color.FromArgb((int)(255 * al), 246, 248, 250),
                                new RectangleF(card.X + 14f + dx, discR.Bottom + 12f, card.Width - 28f, 19f), _scale, csf);
                            Gfx.DrawCrispText(g, _prevArtist ?? "", _fontArtist, Color.FromArgb((int)(255 * al), 164, 170, 182),
                                new RectangleF(card.X + 14f + dx, discR.Bottom + 31f, card.Width - 28f, 17f), _scale, csf);
                        }
                        if (t > 0.44f)
                        {
                            float pIn = Gfx.Clamp01((t - 0.44f) / 0.38f);
                            float eIn = Gfx.EaseOutCubic(pIn);
                            float dx = -_vinylSwapDir * 84f * (1f - eIn);
                            Gfx.DrawCrispText(g, curTitle, _fontPillTitle, Color.FromArgb((int)(255 * eIn), 246, 248, 250),
                                new RectangleF(card.X + 14f + dx, discR.Bottom + 12f, card.Width - 28f, 19f), _scale, csf);
                            Gfx.DrawCrispText(g, curArtist, _fontArtist, Color.FromArgb((int)(255 * eIn), 164, 170, 182),
                                new RectangleF(card.X + 14f + dx, discR.Bottom + 31f, card.Width - 28f, 17f), _scale, csf);
                        }
                    }
                    g.Restore(tClip);
                }
                else
                {
                    double marqueeAgeSec = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);
                    DrawClippedMarquee(g, curTitle, _fontPillTitle, Color.FromArgb(246, 248, 250),
                        new RectangleF(card.X + 14f, discR.Bottom + 12f, card.Width - 28f, 19f), 0f, marqueeAgeSec, true);
                    DrawClippedMarquee(g, curArtist, _fontArtist, Color.FromArgb(164, 170, 182),
                        new RectangleF(card.X + 14f, discR.Bottom + 31f, card.Width - 28f, 17f), 0f, marqueeAgeSec, true);
                }
            }

            // Bottom slim volume bar + percentage (or Done button in move mode)
            if (_moveMode)
            {
                DrawDoneButton(g, GetDoneButtonRect());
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
                    Color vc = Gfx.Lerp(Color.FromArgb(228, 232, 238), Color.White, Math.Max(_volBarHov, Gfx.Clamp01(Math.Abs(_volPop) * 6f)));
                    float vtScale = 1f + _volPop * 0.85f + _volBarSp * 0.06f;
                    Gfx.DrawScaledText(g, vt, _fontDialSub, vc,
                        new RectangleF(barRight - 8f, barY - 6f, card.Right - 16f - barRight + 8f, 16f), _scale, vsf, vtScale);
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
                Color bc = lit ? accent
                         : (IsTransparentBg ? Color.FromArgb((int)(118 + 34 * _volBarHov), 130, 138, 152) : Color.FromArgb((int)(46 + 26 * _volBarHov), 255, 255, 255));
                if (IsTransparentBg && !lit)
                {
                    using (GraphicsPath sp = Gfx.RoundRect(new RectangleF(bx + 0.6f, by + 0.9f, barW, h), Math.Min(2.5f, barW * 0.5f)))
                    using (SolidBrush sh = new SolidBrush(Color.FromArgb(92, 0, 0, 0)))
                        g.FillPath(sh, sp);
                }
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

            float waveTop = ShouldShowTrackRow ? (top.Y + 48f) : (top.Y + 34f);
            float waveBot = top.Bottom - 10f;
            float midY = (waveTop + waveBot) * 0.5f;
            float waveW = top.Width - padX * 2f;
            _volBarRect = new RectangleF(top.X + padX, waveTop, waveW, Math.Max(20f, waveBot - waveTop));
            float maxWaveAmp = (waveBot - waveTop) * 0.48f;
            float primaryAmp = Math.Max(1.4f, maxWaveAmp * _waveDispAmp);
            float echoAmp = maxWaveAmp * 0.78f * _waveEchoAmp;

            // Dense 128-point high-resolution polyline with Round joins eliminates spline kinks & jagged segments
            const int Pts = 128;
            PointF[] w1 = new PointF[Pts];
            PointF[] w2 = new PointF[Pts];
            float inv = 1f / (Pts - 1);
            for (int i = 0; i < Pts; i++)
            {
                float t = i * inv;
                float sEnv = (float)Math.Sin(t * Math.PI);
                float win = (float)Math.Pow(sEnv, 0.72);
                float x = top.X + padX + t * waveW;
                double s1 = Math.Sin(t * Math.PI * 3.8 + _waveFlowPhase) * 0.84
                          + 0.20 * (0.35 + _waveRipple) * Math.Sin(t * Math.PI * 5.8 - _waveFlowPhase * 1.25 + 0.6);
                double s2 = Math.Sin(t * Math.PI * 2.9 - _waveFlowPhase * 0.78 + 1.4) * 0.86
                          + 0.16 * (0.35 + _waveRipple) * Math.Sin(t * Math.PI * 5.0 + _waveFlowPhase * 1.08);
                w1[i] = new PointF(x, midY + (float)s1 * primaryAmp * win * 0.94f);
                w2[i] = new PointF(x, midY + (float)s2 * echoAmp * win * 0.92f);
            }

            float vol = Gfx.Clamp01(_displayVolume);
            float splitX = top.X + padX + waveW * vol;

            // Unlit right half (calm translucent gray; subtle dark backing in Transparent mode)
            GraphicsState rightSt = g.Save();
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SetClip(new RectangleF(splitX, waveTop - 4f, top.Right - splitX, waveBot - waveTop + 8f));
            if (IsTransparentBg)
            {
                using (Pen sh1 = new Pen(Color.FromArgb(115, 0, 0, 0), 3.0f))
                using (Pen sh2 = new Pen(Color.FromArgb(72, 0, 0, 0), 2.3f))
                {
                    sh1.StartCap = LineCap.Round; sh1.EndCap = LineCap.Round; sh1.LineJoin = LineJoin.Round;
                    sh2.StartCap = LineCap.Round; sh2.EndCap = LineCap.Round; sh2.LineJoin = LineJoin.Round;
                    g.DrawLines(sh2, w2);
                    g.DrawLines(sh1, w1);
                }
            }
            using (Pen dim1 = new Pen(Color.FromArgb(IsTransparentBg ? 128 : 54, 255, 255, 255), 1.85f))
            using (Pen dim2 = new Pen(Color.FromArgb(IsTransparentBg ? 74 : 28, 255, 255, 255), 1.3f))
            {
                dim1.StartCap = LineCap.Round; dim1.EndCap = LineCap.Round; dim1.LineJoin = LineJoin.Round;
                dim2.StartCap = LineCap.Round; dim2.EndCap = LineCap.Round; dim2.LineJoin = LineJoin.Round;
                g.DrawLines(dim2, w2);
                g.DrawLines(dim1, w1);
            }
            g.Restore(rightSt);

            // Lit left half (silky glowing accent ribbon + crisp bright silk core)
            GraphicsState leftSt = g.Save();
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SetClip(new RectangleF(top.X, waveTop - 4f, Math.Max(0f, splitX - top.X), waveBot - waveTop + 8f));
            float litW1 = 1.85f + _waveDispAmp * 0.95f;
            float litW2 = 1.25f + _waveEchoAmp * 0.50f;
            using (Pen halo1 = new Pen(Gfx.WithA(accent, (int)(54 + 34 * _waveDispAmp)), litW1 + 2.8f))
            using (Pen lit1 = new Pen(Gfx.Lighten(accent, 0.10f), litW1))
            using (Pen core1 = new Pen(Color.FromArgb((int)(96 + 52 * _waveDispAmp), 255, 255, 255), 0.9f))
            using (Pen lit2 = new Pen(Gfx.WithA(accent, (int)(86 + 48 * _waveDispAmp)), litW2))
            {
                halo1.StartCap = LineCap.Round; halo1.EndCap = LineCap.Round; halo1.LineJoin = LineJoin.Round;
                lit1.StartCap = LineCap.Round; lit1.EndCap = LineCap.Round; lit1.LineJoin = LineJoin.Round;
                core1.StartCap = LineCap.Round; core1.EndCap = LineCap.Round; core1.LineJoin = LineJoin.Round;
                lit2.StartCap = LineCap.Round; lit2.EndCap = LineCap.Round; lit2.LineJoin = LineJoin.Round;
                g.DrawLines(lit2, w2);
                g.DrawLines(halo1, w1);
                g.DrawLines(lit1, w1);
                g.DrawLines(core1, w1);
            }
            g.Restore(leftSt);

            // Crisp thin vertical marker line + animated handle dot right at exact volume %
            using (Pen marker = new Pen(Color.FromArgb((int)(145 + 75 * _volBarHov), 255, 255, 255), 1.1f + _volBarSp * 0.4f))
            {
                g.DrawLine(marker, splitX, waveTop + 2f, splitX, waveBot - 2f);
            }
            float wDrag = (_dragMode == OverlayDragMode.VolumeBar) ? 1f : 0f;
            float wRad = 4.5f + _volBarSp * 2.1f + wDrag * 0.8f + Math.Max(0f, _volPop) * 5.0f;
            if (_volBarHov > 0.02f || _volPop > 0.01f)
            {
                int wAlpha = Gfx.Clamp((int)(_volBarHov * 64f + wDrag * 40f + Math.Max(0f, _volPop) * 180f), 0, 255);
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(accent, wAlpha)))
                {
                    float hr = wRad + 3.2f;
                    g.FillEllipse(halo, splitX - hr, midY - hr, hr * 2f, hr * 2f);
                }
            }
            LiquidGlass.DrawThumb(g, new RectangleF(splitX - wRad, midY - wRad, wRad * 2f, wRad * 2f), 1f);
            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, padX, accent);
        }

        #endregion

        #region Layout 7: Cassette Deck (Real-Life Eject/Reload + Inertia Reels + Linear Studio Fader)

        private float CurrentCassetteProgress()
        {
            if (_isPreviewTrack) return 0.38f;
            if (_timeline.HasTimeline && _timeline.DurationSec > 1.0)
            {
                double elapsed = _timeline.PositionSec;
                if (_track.IsPlaying && _timeline.LastUpdatedUtc > DateTime.MinValue)
                {
                    elapsed += Math.Max(0.0, (DateTime.UtcNow - _timeline.LastUpdatedUtc).TotalSeconds);
                }
                return Gfx.Clamp01((float)(elapsed / _timeline.DurationSec));
            }
            return 0.38f;
        }

        private void BeginCassetteSwap(int direction)
        {
            _cassOutTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
            _cassOutArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "Spotify");
            _cassOutAccent = _accentShown;
            _cassOutProg = CurrentCassetteProgress();
            _cassOutAngle = _cassReelAngle;
            _cassSwapDir = (direction < 0) ? -1 : 1;
            _cassSwapT = 0f;
            _cassSwapStartMs = _clock.Elapsed.TotalMilliseconds;
            _cassWaitingArt = true;
        }

        private void DrawGdiPlusLogicalText(Graphics g, string text, Font physFont, Color color, RectangleF logicalRect, StringFormat sf)
        {
            if (string.IsNullOrEmpty(text) || physFont == null || color.A <= 2) return;
            GraphicsState st = g.Save();
            TextRenderingHint prevHint = g.TextRenderingHint;
            try
            {
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.ScaleTransform(1f / _scale, 1f / _scale);
                RectangleF physRect = new RectangleF(
                    logicalRect.X * _scale,
                    logicalRect.Y * _scale,
                    logicalRect.Width * _scale,
                    logicalRect.Height * _scale);
                using (SolidBrush br = new SolidBrush(color))
                {
                    g.DrawString(text, physFont, br, physRect, sf);
                }
            }
            finally
            {
                g.TextRenderingHint = prevHint;
                g.Restore(st);
            }
        }

        private static void DrawSpokedReel(Graphics g, float cx, float cy, float hubR, double angleDeg, int alpha)
        {
            if (alpha <= 4) return;
            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform((float)angleDeg);

            // Outer translucent ivory/silver cassette reel flange
            using (SolidBrush flange = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(alpha * 0.94f), 0, 255), 226, 230, 238)))
            using (Pen rim = new Pen(Color.FromArgb(Gfx.Clamp((int)(alpha * 0.55f), 0, 255), 255, 255, 255), 0.9f))
            {
                g.FillEllipse(flange, -hubR, -hubR, hubR * 2f, hubR * 2f);
                g.DrawEllipse(rim, -hubR, -hubR, hubR * 2f, hubR * 2f);
            }

            // Inner recessed hub ring
            float innerR = hubR * 0.62f;
            using (SolidBrush hole = new SolidBrush(Color.FromArgb(Gfx.Clamp(alpha, 0, 255), 14, 16, 20)))
            {
                g.FillEllipse(hole, -innerR, -innerR, innerR * 2f, innerR * 2f);
            }

            // 6 precision cassette drive teeth pointing inward
            using (SolidBrush tooth = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(alpha * 0.92f), 0, 255), 232, 236, 244)))
            {
                for (int i = 0; i < 6; i++)
                {
                    GraphicsState ts = g.Save();
                    g.RotateTransform(i * 60f);
                    g.FillRectangle(tooth, -1.35f, -innerR - 0.6f, 2.7f, 3.3f);
                    g.Restore(ts);
                }
            }

            // 3 subtle radial spoke cutouts on the flange for unmistakable spin motion
            using (SolidBrush slot = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(alpha * 0.72f), 0, 255), 24, 27, 34)))
            {
                for (int i = 0; i < 3; i++)
                {
                    GraphicsState ss = g.Save();
                    g.RotateTransform(i * 120f + 30f);
                    g.FillRectangle(slot, -1.4f, -hubR + 1.2f, 2.8f, hubR - innerR - 1.5f);
                    g.Restore(ss);
                }
            }

            g.Restore(st);
        }

        private void DrawCassetteShell(Graphics g, RectangleF shellR, Color accent, string title, string artist, float progFrac, double reelAngleDeg, float alpha, float tiltDeg, double now, bool isStaticRest)
        {
            int a = Gfx.Clamp((int)Math.Round(alpha * 255f), 0, 255);
            if (a <= 4) return;

            GraphicsState shellSt = g.Save();
            if (Math.Abs(tiltDeg) > 0.05f)
            {
                float rcx = shellR.X + shellR.Width * 0.5f;
                float rcy = shellR.Y + shellR.Height * 0.5f;
                g.TranslateTransform(rcx, rcy);
                g.RotateTransform(tiltDeg);
                g.TranslateTransform(-rcx, -rcy);
            }

            // Soft floating shadow underneath cassette while ejecting / dropping in
            if (!isStaticRest)
            {
                using (GraphicsPath shP = Gfx.RoundRect(new RectangleF(shellR.X + 2f, shellR.Y + 6f, shellR.Width, shellR.Height), 10f))
                using (SolidBrush shB = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(alpha * 92f), 0, 255), 0, 0, 0)))
                {
                    g.FillPath(shB, shP);
                }
            }

            // Smoked translucent polycarbonate cassette housing
            using (GraphicsPath sp = Gfx.RoundRect(shellR, 10f))
            {
                Color bodyTop = Color.FromArgb(Gfx.Clamp((int)(a * 0.96f), 0, 255), 32, 35, 43);
                Color bodyBot = Color.FromArgb(Gfx.Clamp((int)(a * 0.98f), 0, 255), 18, 20, 26);
                using (LinearGradientBrush bodyBr = new LinearGradientBrush(Gfx.Inset(shellR, -1f), bodyTop, bodyBot, 90f))
                {
                    g.FillPath(bodyBr, sp);
                }
                using (Pen outerRim = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.22f), 0, 255), 255, 255, 255), 1f))
                {
                    g.DrawPath(outerRim, sp);
                }
            }

            // 4 tiny brushed metallic corner screws
            float scPad = 6.5f;
            float[] sxArr = new float[] { shellR.X + scPad, shellR.Right - scPad, shellR.X + scPad, shellR.Right - scPad };
            float[] syArr = new float[] { shellR.Y + scPad, shellR.Y + scPad, shellR.Bottom - scPad, shellR.Bottom - scPad };
            using (SolidBrush scFill = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(a * 0.55f), 0, 255), 110, 116, 128)))
            using (Pen scSlot = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.72f), 0, 255), 20, 22, 28), 0.8f))
            {
                for (int i = 0; i < 4; i++)
                {
                    g.FillEllipse(scFill, sxArr[i] - 2f, syArr[i] - 2f, 4f, 4f);
                    g.DrawLine(scSlot, sxArr[i] - 1.3f, syArr[i], sxArr[i] + 1.3f, syArr[i]);
                }
            }

            // Top cover-colored paper label strip
            RectangleF labelR = new RectangleF(shellR.X + 12f, shellR.Y + 7.5f, shellR.Width - 24f, 43.5f);
            using (GraphicsPath lp = Gfx.RoundRect(labelR, 6f))
            {
                GraphicsState lClip = g.Save();
                g.SetClip(lp);

                Color labelBg = Gfx.Lerp(Color.FromArgb(255, 24, 26, 33), accent, 0.14f);
                using (SolidBrush lb = new SolidBrush(Color.FromArgb(a, labelBg.R, labelBg.G, labelBg.B)))
                {
                    g.FillRectangle(lb, labelR);
                }

                // Bold top accent header band ("SIDE A" ... "C-60")
                RectangleF stripeR = new RectangleF(labelR.X, labelR.Y, labelR.Width, 12f);
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(a, accent.R, accent.G, accent.B)))
                {
                    g.FillRectangle(sb, stripeR);
                }
                // Crisp bottom accent rule along label edge
                using (SolidBrush rule = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(a * 0.85f), 0, 255), accent.R, accent.G, accent.B)))
                {
                    g.FillRectangle(rule, labelR.X, labelR.Bottom - 2f, labelR.Width, 2f);
                }

                Color stripeInk = Gfx.ContrastText(accent);
                Color stripeCol = Color.FromArgb(a, stripeInk.R, stripeInk.G, stripeInk.B);
                string rightTag = _muted ? "MUTE" : "C-60";
                using (StringFormat lsf = new StringFormat(StringFormatFlags.NoWrap))
                using (StringFormat rsf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    lsf.Alignment = StringAlignment.Near; lsf.LineAlignment = StringAlignment.Center;
                    rsf.Alignment = StringAlignment.Far; rsf.LineAlignment = StringAlignment.Center;
                    RectangleF sLeft = new RectangleF(stripeR.X + 6f, stripeR.Y, stripeR.Width * 0.5f, stripeR.Height);
                    RectangleF sRight = new RectangleF(stripeR.X + stripeR.Width * 0.5f, stripeR.Y, stripeR.Width * 0.5f - 6f, stripeR.Height);
                    if (isStaticRest)
                    {
                        Gfx.DrawCrispText(g, "SIDE A", _fontTiny, stripeCol, sLeft, _scale, lsf);
                        Gfx.DrawCrispText(g, rightTag, _fontTiny, stripeCol, sRight, _scale, rsf);
                    }
                    else
                    {
                        DrawGdiPlusLogicalText(g, "SIDE A", _fontTiny, stripeCol, sLeft, lsf);
                        DrawGdiPlusLogicalText(g, rightTag, _fontTiny, stripeCol, sRight, rsf);
                    }
                }

                // Track title + artist printed right on the cassette label
                RectangleF titleR = new RectangleF(labelR.X + 7f, labelR.Y + 13f, labelR.Width - 14f, 15.5f);
                RectangleF artistR = new RectangleF(labelR.X + 7f, labelR.Y + 27.5f, labelR.Width - 14f, 13f);
                Color tCol = Color.FromArgb(Gfx.Clamp((int)(a * 0.96f), 0, 255), 246, 248, 252);
                Color aCol = Color.FromArgb(Gfx.Clamp((int)(a * 0.72f), 0, 255), 184, 190, 202);
                if (isStaticRest)
                {
                    double age = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);
                    DrawClippedMarquee(g, title, _fontFlapTitle, tCol, titleR, 0f, age);
                    DrawClippedMarquee(g, artist, _fontArtist, aCol, artistR, 0f, age);
                }
                else
                {
                    using (StringFormat tsf = new StringFormat(StringFormatFlags.NoWrap))
                    {
                        tsf.Alignment = StringAlignment.Near;
                        tsf.LineAlignment = StringAlignment.Center;
                        tsf.Trimming = StringTrimming.EllipsisCharacter;
                        DrawGdiPlusLogicalText(g, title, _fontFlapTitle, tCol, titleR, tsf);
                        DrawGdiPlusLogicalText(g, artist, _fontArtist, aCol, artistR, tsf);
                    }
                }

                g.Restore(lClip);
                using (Pen lRim = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.24f), 0, 255), 255, 255, 255), 0.85f))
                {
                    g.DrawPath(lRim, lp);
                }
            }

            // Center dark smoked tape inspection window
            RectangleF winR = new RectangleF(shellR.X + 26f, shellR.Y + 56f, shellR.Width - 52f, 42f);
            float lx = winR.X + 37f;
            float rx = winR.Right - 37f;
            float ry = winR.Y + winR.Height * 0.5f;

            using (GraphicsPath wp = Gfx.RoundRect(winR, 8f))
            {
                using (SolidBrush wBg = new SolidBrush(Color.FromArgb(a, 10, 11, 15)))
                {
                    g.FillPath(wBg, wp);
                }

                GraphicsState wClip = g.Save();
                g.SetClip(wp);

                // Wound ferric-oxide magnetic tape spools shifting left -> right with real song progress
                float p = Gfx.Clamp01(progFrac);
                float leftPackR = 13.5f + (1f - p) * 14.5f;
                float rightPackR = 13.5f + p * 14.5f;

                using (SolidBrush packBr = new SolidBrush(Color.FromArgb(a, 46, 35, 31)))
                using (Pen packRing = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.45f), 0, 255), 76, 58, 50), 0.9f))
                using (Pen packOuter = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.80f), 0, 255), 26, 20, 18), 1.1f))
                {
                    g.FillEllipse(packBr, lx - leftPackR, ry - leftPackR, leftPackR * 2f, leftPackR * 2f);
                    g.DrawEllipse(packOuter, lx - leftPackR, ry - leftPackR, leftPackR * 2f, leftPackR * 2f);
                    for (float r = 16.5f; r < leftPackR - 1.5f; r += 3.6f)
                        g.DrawEllipse(packRing, lx - r, ry - r, r * 2f, r * 2f);

                    g.FillEllipse(packBr, rx - rightPackR, ry - rightPackR, rightPackR * 2f, rightPackR * 2f);
                    g.DrawEllipse(packOuter, rx - rightPackR, ry - rightPackR, rightPackR * 2f, rightPackR * 2f);
                    for (float r = 16.5f; r < rightPackR - 1.5f; r += 3.6f)
                        g.DrawEllipse(packRing, rx - r, ry - r, r * 2f, r * 2f);
                }

                // Thin tensioned magnetic tape ribbon running between the two spools
                using (Pen ribbon = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.82f), 0, 255), 70, 54, 48), 1.5f))
                {
                    g.DrawLine(ribbon, lx, Math.Min(winR.Bottom - 2f, ry + leftPackR * 0.72f), rx, Math.Min(winR.Bottom - 2f, ry + rightPackR * 0.72f));
                }

                // Two spinning 6-spoke cassette reels
                DrawSpokedReel(g, lx, ry, 11.2f, reelAngleDeg, a);
                DrawSpokedReel(g, rx, ry, 11.2f, reelAngleDeg * 1.16, a);

                // Center window tape meter ticks
                float midX = winR.X + winR.Width * 0.5f;
                using (Pen tickP = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.28f), 0, 255), 220, 226, 238), 1f))
                {
                    for (int i = -2; i <= 2; i++)
                    {
                        float tx = midX + i * 7.5f;
                        float th = (i == 0) ? 7f : 4.5f;
                        g.DrawLine(tickP, tx, ry - th * 0.5f, tx, ry + th * 0.5f);
                    }
                }

                // Subtle smoked acrylic reflection streak across top-left of window
                using (Pen glint = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.10f), 0, 255), 255, 255, 255), 5f))
                {
                    g.DrawLine(glint, winR.X + 8f, winR.Y - 4f, winR.X - 6f, winR.Bottom + 4f);
                    g.DrawLine(glint, winR.X + 22f, winR.Y - 4f, winR.X + 8f, winR.Bottom + 4f);
                }

                g.Restore(wClip);
                using (Pen wRim = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.24f), 0, 255), 255, 255, 255), 1f))
                {
                    g.DrawPath(wRim, wp);
                }
            }

            // Bottom molded trapezoid tape-head lip
            float trapWBot = 142f;
            float trapWTop = 122f;
            float trapH = 14f;
            float trapCx = shellR.X + shellR.Width * 0.5f;
            PointF[] trap = new PointF[]
            {
                new PointF(trapCx - trapWBot * 0.5f, shellR.Bottom - 0.5f),
                new PointF(trapCx - trapWTop * 0.5f, shellR.Bottom - trapH),
                new PointF(trapCx + trapWTop * 0.5f, shellR.Bottom - trapH),
                new PointF(trapCx + trapWBot * 0.5f, shellR.Bottom - 0.5f)
            };
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(a * 0.96f), 0, 255), 14, 16, 21)))
            using (Pen tp = new Pen(Color.FromArgb(Gfx.Clamp((int)(a * 0.18f), 0, 255), 255, 255, 255), 0.9f))
            {
                g.FillPolygon(tb, trap);
                g.DrawPolygon(tp, trap);
            }
            // Alignment pin holes & tape head opening
            using (SolidBrush pinH = new SolidBrush(Color.FromArgb(a, 7, 8, 11)))
            {
                g.FillEllipse(pinH, trapCx - 42f, shellR.Bottom - 9.5f, 5.2f, 5.2f);
                g.FillEllipse(pinH, trapCx + 36.8f, shellR.Bottom - 9.5f, 5.2f, 5.2f);
                g.FillRectangle(pinH, trapCx - 12f, shellR.Bottom - 9f, 24f, 5f);
            }

            g.Restore(shellSt);
        }

        private void DrawCassetteLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 20f);

            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);
            RectangleF bayR = new RectangleF(top.X + 14f, top.Y + 12f, top.Width - 28f, 118f);

            bool swapping = (_cassSwapT < 1f);

            // Recessed deck bay cavity + metallic drive spindles (revealed dramatically while swapping cassettes!)
            if (!IsTransparentBg || swapping)
            {
                int bayAlpha = IsTransparentBg ? 155 : 220;
                using (GraphicsPath bp = Gfx.RoundRect(Gfx.Inset(bayR, -1.5f), 11f))
                using (SolidBrush bBg = new SolidBrush(Color.FromArgb(bayAlpha, 9, 10, 14)))
                using (Pen bRim = new Pen(Color.FromArgb(IsTransparentBg ? 36 : 24, 255, 255, 255), 1f))
                {
                    g.FillPath(bBg, bp);
                    g.DrawPath(bRim, bp);
                }

                // Brushed metallic drive capstans inside bay
                float spY = bayR.Y + 77f;
                float spLx = bayR.X + 63f;
                float spRx = bayR.Right - 63f;
                using (SolidBrush hub = new SolidBrush(Color.FromArgb(bayAlpha, 56, 60, 70)))
                using (SolidBrush core = new SolidBrush(Color.FromArgb(bayAlpha, 165, 172, 186)))
                {
                    g.FillEllipse(hub, spLx - 10f, spY - 10f, 20f, 20f);
                    g.FillEllipse(core, spLx - 4f, spY - 4f, 8f, 8f);
                    g.FillEllipse(hub, spRx - 10f, spY - 10f, 20f, 20f);
                    g.FillEllipse(core, spRx - 4f, spY - 4f, 8f, 8f);
                }
                // Magnetic tape head block at bottom center of bay
                using (SolidBrush head = new SolidBrush(Color.FromArgb(bayAlpha, 44, 48, 56)))
                {
                    g.FillRectangle(head, bayR.X + bayR.Width * 0.5f - 22f, bayR.Bottom - 11f, 44f, 8f);
                }
            }

            string curTitle;
            string curArtist;
            if (_moveMode)
            {
                curTitle = Lang.T("osd.dragplace");
                curArtist = "Spotify";
            }
            else if (ShouldShowTrackRow)
            {
                curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
                curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
                if (!_isPreviewTrack && !_track.IsPlaying)
                    curArtist = string.IsNullOrEmpty(curArtist) ? Lang.T("osd.paused") : (curArtist + " · " + Lang.T("osd.paused"));
                else if (string.IsNullOrEmpty(curArtist)) curArtist = "Spotify";
            }
            else
            {
                curTitle = _hovered ? Lang.T("osd.dragmove") : "Spotify";
                curArtist = _muted ? Lang.T("osd.muted") : "Cassette Deck";
            }

            if (swapping)
            {
                float t = _cassSwapT;
                // Clip bottom flush to the bay floor while allowing headroom above card.Y so tape visibly pops OUT!
                GraphicsState swapClip = g.Save();
                g.SetClip(new RectangleF(card.X - 20f, card.Y - 24f, card.Width + 40f, (bayR.Bottom + 3f) - (card.Y - 24f)));

                // Outgoing old cassette pops up & ejects out keeping old cover color, title & tape state
                if (t < 0.50f)
                {
                    float dy, dx, tilt, al;
                    if (t < 0.14f)
                    {
                        float pPop = Gfx.EaseOutCubic(t / 0.14f);
                        dy = -6.0f * pPop;
                        dx = _cassSwapDir * 2.5f * pPop;
                        tilt = -_cassSwapDir * 1.6f * pPop;
                        al = 1f;
                    }
                    else
                    {
                        float pOut = Gfx.Clamp01((t - 0.14f) / 0.36f);
                        float eOut = Gfx.EaseInCubic(pOut);
                        dy = -6.0f - 32f * eOut;
                        dx = _cassSwapDir * (2.5f + 20f * eOut);
                        tilt = -_cassSwapDir * (1.6f + 6.8f * pOut);
                        al = 1f - eOut;
                    }
                    RectangleF outR = new RectangleF(bayR.X + dx, bayR.Y + dy, bayR.Width, bayR.Height);
                    DrawCassetteShell(g, outR, _cassOutAccent, _cassOutTitle ?? "Spotify", _cassOutArtist ?? "Spotify",
                        _cassOutProg, _cassOutAngle, al, tilt, now, false);
                }

                // Incoming new cassette drops smoothly into bay and clicks shut
                if (t > 0.48f)
                {
                    float dy, dx, tilt, al;
                    if (t < 0.86f)
                    {
                        float pIn = Gfx.Clamp01((t - 0.48f) / 0.38f);
                        float rem = 1f - Gfx.EaseOutCubic(pIn);
                        dy = -26f * rem;
                        dx = -_cassSwapDir * 14f * rem;
                        tilt = _cassSwapDir * 4.8f * rem;
                        al = Gfx.Clamp01(pIn * 1.65f);
                    }
                    else
                    {
                        float pLock = Gfx.Clamp01((t - 0.86f) / 0.14f);
                        dy = (float)Math.Sin(pLock * Math.PI) * 2.4f;
                        dx = 0f;
                        tilt = 0f;
                        al = 1f;
                    }
                    RectangleF inR = new RectangleF(bayR.X + dx, bayR.Y + dy, bayR.Width, bayR.Height);
                    DrawCassetteShell(g, inR, accent, curTitle, curArtist,
                        CurrentCassetteProgress(), _cassReelAngle, al, tilt, now, false);
                }

                g.Restore(swapClip);
            }
            else
            {
                DrawCassetteShell(g, bayR, accent, curTitle, curArtist, CurrentCassetteProgress(), _cassReelAngle, 1f, 0f, now, true);
            }

            // Brief media flash over the tape window
            if (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs && !swapping)
            {
                RectangleF winFlash = new RectangleF(bayR.X + 26f, bayR.Y + 56f, bayR.Width - 52f, 42f);
                using (GraphicsPath wp = Gfx.RoundRect(winFlash, 8f))
                {
                    GraphicsState ms = g.Save();
                    g.SetClip(wp);
                    DrawBadgeMediaOverlay(g, winFlash, now);
                    g.Restore(ms);
                }
            }

            // Bottom Linear Studio Volume Fader (or Done button in Move mode)
            if (_moveMode)
            {
                DrawDoneButton(g, GetDoneButtonRect());
            }
            else
            {
                float faderRowY = top.Bottom - 31f;
                string vt = _muted ? Lang.T("osd.muted") : ((int)Math.Round(_displayVolume * 100f)).ToString() + "%";
                float vw = Gfx.MeasureCrispWidth(g, vt, _fontDialSub, _scale);

                // Left tiny "VOL" label
                using (StringFormat lsf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    lsf.Alignment = StringAlignment.Near;
                    lsf.LineAlignment = StringAlignment.Center;
                    Gfx.DrawCrispText(g, "VOL", _fontTiny,
                        IsTransparentBg ? Color.FromArgb(220, 232, 238, 246) : Color.FromArgb(148, 162, 170, 184),
                        new RectangleF(top.X + 14f, faderRowY + 1f, 28f, 18f), _scale, lsf);
                }

                float faderLeft = top.X + 42f;
                float faderRight = top.Right - 14f - vw - 10f;
                float faderW = Math.Max(60f, faderRight - faderLeft);
                float trackH = 4.5f + _volBarSp * 1.1f;
                float faderMidY = faderRowY + 10f;
                RectangleF grooveR = new RectangleF(faderLeft, faderMidY - trackH * 0.5f, faderW, trackH);
                _volBarRect = new RectangleF(faderLeft, faderRowY + 2f, faderW, 16f);

                // Subtle recessed studio fader scale ticks
                using (Pen tickPen = new Pen(Color.FromArgb(IsTransparentBg ? 95 : 36, 255, 255, 255), 0.9f))
                {
                    for (int i = 0; i <= 8; i++)
                    {
                        float tx = faderLeft + (faderW * i) / 8f;
                        float tl = (i % 4 == 0) ? 3.5f : 2.2f;
                        g.DrawLine(tickPen, tx, faderMidY - 5.5f - tl, tx, faderMidY - 5.5f);
                        g.DrawLine(tickPen, tx, faderMidY + 5.5f, tx, faderMidY + 5.5f + tl);
                    }
                }

                // Recessed fader groove
                using (GraphicsPath gp = Gfx.RoundRect(grooveR, trackH * 0.5f))
                using (SolidBrush gb = new SolidBrush(IsTransparentBg ? Color.FromArgb(145, 22, 25, 32) : Color.FromArgb(190, 9, 10, 14)))
                using (Pen gRim = new Pen(Color.FromArgb(IsTransparentBg ? 68 : 28, 255, 255, 255), 0.85f))
                {
                    g.FillPath(gb, gp);
                    g.DrawPath(gRim, gp);
                }

                float vol = Gfx.Clamp01(_displayVolume);
                float fillW = faderW * vol;
                if (fillW > 1f)
                {
                    RectangleF fillR = new RectangleF(grooveR.X, grooveR.Y, Math.Max(trackH, fillW), trackH);
                    using (GraphicsPath fp = Gfx.RoundRect(fillR, trackH * 0.5f))
                    using (SolidBrush fb = new SolidBrush(accent))
                    {
                        g.FillPath(fb, fp);
                    }
                }

                // Machined rectangular studio fader cap
                float capW = 12f + _volBarSp * 1.6f + Math.Max(0f, _volPop) * 5f;
                float capH = 14f + _volBarSp * 1.4f + Math.Max(0f, _volPop) * 5f;
                float capCx = faderLeft + fillW;
                RectangleF capR = new RectangleF(capCx - capW * 0.5f, faderMidY - capH * 0.5f, capW, capH);
                using (GraphicsPath cSh = Gfx.RoundRect(new RectangleF(capR.X + 0.5f, capR.Y + 1.8f, capR.Width, capR.Height), 3f))
                using (SolidBrush sBr = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                {
                    g.FillPath(sBr, cSh);
                }
                using (GraphicsPath cp = Gfx.RoundRect(capR, 3f))
                using (LinearGradientBrush capBr = new LinearGradientBrush(Gfx.Inset(capR, -1f),
                    Color.FromArgb(255, 76, 82, 94), Color.FromArgb(255, 32, 35, 42), 90f))
                using (Pen capRim = new Pen(Color.FromArgb((int)(120 + 80 * _volBarHov), 255, 255, 255), 0.9f))
                {
                    g.FillPath(capBr, cp);
                    g.DrawPath(capRim, cp);
                }
                // Crisp center index notch on fader cap
                using (Pen notch = new Pen(Gfx.Lerp(Color.White, accent, 0.35f), 1.6f))
                {
                    g.DrawLine(notch, capCx, capR.Y + 2.5f, capCx, capR.Bottom - 2.5f);
                }

                // Right live volume %
                using (StringFormat vsf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    vsf.Alignment = StringAlignment.Far;
                    vsf.LineAlignment = StringAlignment.Center;
                    Color vc = Gfx.Lerp(Color.FromArgb(230, 234, 240), Color.White, Math.Max(_volBarHov, Gfx.Clamp01(Math.Abs(_volPop) * 6f)));
                    float vtScale = 1f + _volPop * 0.85f + _volBarSp * 0.06f;
                    Gfx.DrawScaledText(g, vt, _fontDialSub, vc,
                        new RectangleF(faderRight - 4f, faderRowY + 1f, top.Right - 14f - faderRight + 4f, 18f), _scale, vsf, vtScale);
                }
            }

            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, 14f, accent);
        }

        #endregion

        #region Layout 8: Split-Flap Display (3D Perspective Flipping Cover + Rapid Track Cascade + Independent Volume Digits)

        private void SyncSplitFlapVolumeDigits(bool immediate)
        {
            int volInt = Gfx.Clamp((int)Math.Round(_displayVolume * 100f), 0, 100);
            string key = _muted ? "--" : (volInt >= 100 ? "100" : volInt.ToString("00"));
            if (immediate || string.IsNullOrEmpty(_flapLastVolKey))
            {
                _flapLastVolKey = key;
                _flapVolCount = key.Length;
                for (int i = 0; i < 3; i++)
                {
                    string ch = (i < key.Length) ? key.Substring(i, 1) : "";
                    _flapVolOld[i] = ch;
                    _flapVolCur[i] = ch;
                    _flapVolT[i] = 1f;
                    _flapVolDelay[i] = 0f;
                }
                return;
            }
            if (string.Equals(key, _flapLastVolKey, StringComparison.Ordinal)) return;

            bool lenChanged = (key.Length != _flapVolCount);
            _flapLastVolKey = key;
            _flapVolCount = key.Length;
            int staggerIdx = 0;
            for (int i = 0; i < 3; i++)
            {
                string nextCh = (i < key.Length) ? key.Substring(i, 1) : "";
                if (i >= key.Length)
                {
                    _flapVolOld[i] = "";
                    _flapVolCur[i] = "";
                    _flapVolT[i] = 1f;
                    _flapVolDelay[i] = 0f;
                    continue;
                }
                if (lenChanged || !string.Equals(nextCh, _flapVolCur[i], StringComparison.Ordinal))
                {
                    string prevCh = string.IsNullOrEmpty(_flapVolCur[i]) ? "0" : _flapVolCur[i];
                    bool alreadyFlipping = (_flapVolT[i] < 0.98f);
                    _flapVolOld[i] = prevCh;
                    _flapVolCur[i] = nextCh;
                    _flapVolT[i] = alreadyFlipping ? 0.16f : 0f;
                    _flapVolDelay[i] = alreadyFlipping ? 0f : (staggerIdx * 0.024f);
                    staggerIdx++;
                }
            }
        }

        private static string BuildSolariDrumText(string oldTxt, string newTxt, int step)
        {
            const string Drum = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            string a = string.IsNullOrEmpty(oldTxt) ? "SPOTIFY" : oldTxt;
            string b = string.IsNullOrEmpty(newTxt) ? "SPOTIFY" : newTxt;
            int len = (step == 1)
                ? Math.Max(4, Math.Min(22, (a.Length * 2 + b.Length) / 3))
                : Math.Max(4, Math.Min(22, (a.Length + b.Length * 2) / 3));
            char[] buf = new char[len];
            for (int i = 0; i < len; i++)
            {
                char refCh = (step == 1)
                    ? (i < a.Length ? a[i] : (i < b.Length ? b[i] : ' '))
                    : (i < b.Length ? b[i] : (i < a.Length ? a[i] : ' '));
                if (refCh == ' ' || refCh == '-' || refCh == '(' || refCh == ')')
                {
                    buf[i] = refCh;
                    continue;
                }
                char upper = char.ToUpperInvariant(refCh);
                int idx = Drum.IndexOf(upper);
                if (idx < 0) idx = (i * 7 + step * 5) % Drum.Length;
                int shift = (step == 1) ? (5 + (i % 4) * 3) : (2 + (i % 3) * 2);
                char nextC = Drum[(idx + shift) % Drum.Length];
                buf[i] = char.IsLower(refCh) ? char.ToLowerInvariant(nextC) : nextC;
            }
            return new string(buf);
        }

        private void BeginSplitFlapTrackCascade(string newTitle, string newArtist)
        {
            _flapTrackOldTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
            _flapTrackOldArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "Spotify");
            _flapTrackDrum1 = BuildSolariDrumText(_flapTrackOldTitle, newTitle, 1);
            _flapTrackDrum2 = BuildSolariDrumText(_flapTrackOldTitle, newTitle, 2);
            _flapTrackT = 0f;
        }

        private void BeginSplitFlapCoverFlip(bool twoStage, Bitmap srcOldCover)
        {
            if (_flapOutCover != null) { _flapOutCover.Dispose(); _flapOutCover = null; }
            if (srcOldCover != null)
            {
                try { _flapOutCover = (Bitmap)srcOldCover.Clone(); } catch { _flapOutCover = null; }
            }
            _flapCoverTwoStage = twoStage;
            _flapCoverWaitingArt = twoStage;
            _flapCoverStartMs = _clock.Elapsed.TotalMilliseconds;
            _flapCoverT = 0f;
        }

        private static void FillSplitFlapPlate(Graphics g, RectangleF r, float rad, bool topHalf, int darkOverlayAlpha, Color rimAccent, float rimBoost)
        {
            using (GraphicsPath p = Gfx.RoundRect(r, rad))
            {
                Color c1 = topHalf ? Color.FromArgb(248, 30, 34, 42) : Color.FromArgb(248, 22, 25, 32);
                Color c2 = topHalf ? Color.FromArgb(248, 23, 26, 33) : Color.FromArgb(248, 17, 19, 25);
                using (LinearGradientBrush br = new LinearGradientBrush(Gfx.Inset(r, -1f), c1, c2, 90f))
                {
                    g.FillPath(br, p);
                }
                if (darkOverlayAlpha > 2)
                {
                    using (SolidBrush ov = new SolidBrush(Color.FromArgb(Gfx.Clamp(darkOverlayAlpha, 0, 210), 0, 0, 0)))
                    {
                        g.FillPath(ov, p);
                    }
                }
                Color rimCol = (rimBoost > 0.02f)
                    ? Gfx.Lerp(Color.FromArgb(46, 255, 255, 255), Gfx.WithA(rimAccent, 135), rimBoost)
                    : Color.FromArgb(42, 255, 255, 255);
                using (Pen rim = new Pen(rimCol, 0.9f))
                {
                    g.DrawPath(rim, p);
                }
            }
        }

        private static void DrawSplitFlapHingeOverlay(Graphics g, RectangleF r, bool strong)
        {
            float midY = r.Y + r.Height * 0.5f;
            using (Pen seam = new Pen(Color.FromArgb(strong ? 188 : 54, 4, 5, 8), strong ? 1.35f : 1.0f))
            {
                g.DrawLine(seam, r.X + 0.8f, midY, r.Right - 0.8f, midY);
            }
            using (Pen hl = new Pen(Color.FromArgb(strong ? 26 : 14, 255, 255, 255), 0.7f))
            {
                g.DrawLine(hl, r.X + 1.5f, midY + 1.0f, r.Right - 1.5f, midY + 1.0f);
            }
            // Tiny brushed-steel mechanical hinge pins on left & right sides
            using (SolidBrush pin = new SolidBrush(Color.FromArgb(strong ? 165 : 110, 168, 176, 190)))
            {
                g.FillRectangle(pin, r.X - 0.5f, midY - 2.3f, 2.2f, 4.6f);
                g.FillRectangle(pin, r.Right - 1.7f, midY - 2.3f, 2.2f, 4.6f);
            }
        }

        private void DrawSplitFlapTextTile(Graphics g, RectangleF tileR, string oldText, string curText, float flipT, Font physFont, Color textColor, StringAlignment align, float textPadX, bool allowMarquee, double marqueeAgeSec, float rad, Color rimAccent, float rimBoost, float textScaleX, bool strongHinge)
        {
            // Subtle outer recessed bay shadow
            using (GraphicsPath bayP = Gfx.RoundRect(Gfx.Inset(tileR, -0.8f), rad + 0.6f))
            using (SolidBrush bayB = new SolidBrush(Color.FromArgb(IsTransparentBg ? 150 : 185, 7, 8, 11)))
            {
                g.FillPath(bayB, bayP);
            }

            float midY = tileR.Y + tileR.Height * 0.5f;
            RectangleF topClip = new RectangleF(tileR.X - 1f, tileR.Y - 1f, tileR.Width + 2f, tileR.Height * 0.5f + 1.2f);
            RectangleF botClip = new RectangleF(tileR.X - 1f, midY, tileR.Width + 2f, tileR.Height * 0.5f + 1.2f);
            RectangleF textR = new RectangleF(tileR.X + textPadX, tileR.Y, Math.Max(8f, tileR.Width - textPadX * 2f), tileR.Height);

            using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.Alignment = align;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisCharacter;

                if (flipT >= 0.995f)
                {
                    // Stationary resting tile — split shading + razor-sharp ClearType / marquee text!
                    GraphicsState ts = g.Save();
                    g.SetClip(topClip);
                    FillSplitFlapPlate(g, tileR, rad, true, 0, rimAccent, rimBoost);
                    g.Restore(ts);

                    GraphicsState bs = g.Save();
                    g.SetClip(botClip);
                    FillSplitFlapPlate(g, tileR, rad, false, 0, rimAccent, rimBoost);
                    g.Restore(bs);

                    if (allowMarquee)
                    {
                        float lh = physFont.GetHeight(g) / _scale;
                        RectangleF mqR = new RectangleF(textR.X, textR.Y + (textR.Height - lh) * 0.5f, textR.Width, lh + 2f);
                        DrawClippedMarquee(g, curText, physFont, textColor, mqR, 0f, marqueeAgeSec);
                    }
                    else if (Math.Abs(textScaleX - 1f) > 0.01f)
                    {
                        Gfx.DrawScaledText(g, curText, physFont, textColor, textR, _scale, sf, textScaleX);
                    }
                    else
                    {
                        Gfx.DrawCrispText(g, curText, physFont, textColor, textR, _scale, sf);
                    }

                    DrawSplitFlapHingeOverlay(g, tileR, strongHinge);
                    return;
                }

                // 1) Stationary TOP half shows NEW text (revealed as old top flap folds away)
                GraphicsState stTop = g.Save();
                g.SetClip(topClip);
                FillSplitFlapPlate(g, tileR, rad, true, 0, rimAccent, rimBoost);
                if (Math.Abs(textScaleX - 1f) > 0.01f)
                {
                    float tcx = textR.X + textR.Width * 0.5f;
                    float tcy = textR.Y + textR.Height * 0.5f;
                    g.TranslateTransform(tcx, tcy);
                    g.ScaleTransform(textScaleX, textScaleX);
                    g.TranslateTransform(-tcx, -tcy);
                }
                DrawGdiPlusLogicalText(g, curText, physFont, textColor, textR, sf);
                g.Restore(stTop);

                // 2) Stationary BOTTOM half shows OLD text (until new bottom flap lands on top of it)
                GraphicsState stBot = g.Save();
                g.SetClip(botClip);
                FillSplitFlapPlate(g, tileR, rad, false, 0, rimAccent, rimBoost);
                if (Math.Abs(textScaleX - 1f) > 0.01f)
                {
                    float tcx = textR.X + textR.Width * 0.5f;
                    float tcy = textR.Y + textR.Height * 0.5f;
                    g.TranslateTransform(tcx, tcy);
                    g.ScaleTransform(textScaleX, textScaleX);
                    g.TranslateTransform(-tcx, -tcy);
                }
                DrawGdiPlusLogicalText(g, oldText, physFont, textColor, textR, sf);
                g.Restore(stBot);

                // 3) Active 3D perspective folding flap rotating around midY
                if (flipT < 0.5f)
                {
                    float p = flipT * 2f; // 0..1
                    float scaleY = Math.Max(0.03f, (float)Math.Cos(p * Math.PI * 0.5));
                    int shadeA = (int)((1f - scaleY) * 145f);

                    GraphicsState fl = g.Save();
                    g.SetClip(topClip);
                    g.TranslateTransform(0f, midY);
                    g.ScaleTransform(1f, scaleY);
                    g.TranslateTransform(0f, -midY);
                    FillSplitFlapPlate(g, tileR, rad, true, shadeA, rimAccent, rimBoost);
                    if (Math.Abs(textScaleX - 1f) > 0.01f)
                    {
                        float tcx = textR.X + textR.Width * 0.5f;
                        float tcy = textR.Y + textR.Height * 0.5f;
                        g.TranslateTransform(tcx, tcy);
                        g.ScaleTransform(textScaleX, textScaleX);
                        g.TranslateTransform(-tcx, -tcy);
                    }
                    Color flInk = Color.FromArgb(Gfx.Clamp((int)(textColor.A * (0.45f + 0.55f * scaleY)), 0, 255), textColor.R, textColor.G, textColor.B);
                    DrawGdiPlusLogicalText(g, oldText, physFont, flInk, textR, sf);
                    g.Restore(fl);
                }
                else
                {
                    float p = (flipT - 0.5f) * 2f; // 0..1
                    float scaleY = Math.Max(0.03f, (float)Math.Sin(p * Math.PI * 0.5));

                    // Cast shadow onto lower stationary flap as new flap swings down
                    GraphicsState shSt = g.Save();
                    g.SetClip(botClip);
                    float shH = Math.Min(tileR.Height * 0.5f, scaleY * tileR.Height * 0.5f + 4f);
                    using (SolidBrush castSh = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)((1f - p) * 115f), 0, 255), 0, 0, 0)))
                    {
                        g.FillRectangle(castSh, tileR.X, midY, tileR.Width, shH);
                    }
                    g.Restore(shSt);

                    // Unfolding bottom half of NEW text
                    int shadeA = (int)((1f - scaleY) * 95f);
                    GraphicsState fl = g.Save();
                    g.SetClip(botClip);
                    g.TranslateTransform(0f, midY);
                    g.ScaleTransform(1f, scaleY);
                    g.TranslateTransform(0f, -midY);
                    FillSplitFlapPlate(g, tileR, rad, false, shadeA, rimAccent, rimBoost);
                    if (Math.Abs(textScaleX - 1f) > 0.01f)
                    {
                        float tcx = textR.X + textR.Width * 0.5f;
                        float tcy = textR.Y + textR.Height * 0.5f;
                        g.TranslateTransform(tcx, tcy);
                        g.ScaleTransform(textScaleX, textScaleX);
                        g.TranslateTransform(-tcx, -tcy);
                    }
                    DrawGdiPlusLogicalText(g, curText, physFont, textColor, textR, sf);
                    // Crisp specular catch-light along the falling bottom edge
                    using (Pen edgeGlint = new Pen(Color.FromArgb(Gfx.Clamp((int)((1f - p) * 85f), 0, 255), 255, 255, 255), 1.0f))
                    {
                        g.DrawLine(edgeGlint, tileR.X + 2f, tileR.Bottom - 0.8f, tileR.Right - 2f, tileR.Bottom - 0.8f);
                    }
                    g.Restore(fl);
                }
            }

            DrawSplitFlapHingeOverlay(g, tileR, true);
        }

        private void DrawCoverHalfContent(Graphics g, RectangleF r, Bitmap bmp, bool blankDrumCard)
        {
            using (GraphicsPath clip = Gfx.RoundRect(r, 8f))
            {
                GraphicsState st = g.Save();
                g.SetClip(clip, CombineMode.Intersect);
                if (blankDrumCard)
                {
                    using (SolidBrush br = new SolidBrush(Color.FromArgb(255, 20, 22, 28))) g.FillRectangle(br, r);
                    using (Pen stripe = new Pen(Color.FromArgb(24, 255, 255, 255), 1f))
                    {
                        g.DrawLine(stripe, r.X + 8f, r.Y + r.Height * 0.5f, r.Right - 8f, r.Y + r.Height * 0.5f);
                    }
                }
                else if (bmp != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, r);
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
                g.Restore(st);
            }
        }

        private void DrawSplitFlapCoverTile(Graphics g, RectangleF covR, double now)
        {
            // Recessed mechanical cover frame
            using (GraphicsPath bayP = Gfx.RoundRect(Gfx.Inset(covR, -1f), 9f))
            using (SolidBrush bayB = new SolidBrush(Color.FromArgb(IsTransparentBg ? 155 : 190, 7, 8, 11)))
            {
                g.FillPath(bayB, bayP);
            }

            if (_flapCoverT >= 0.995f)
            {
                RectangleF imgR = _coverZoom > 0.005f ? Gfx.Inset(covR, -covR.Width * 0.035f * _coverZoom) : covR;
                using (GraphicsPath clip = Gfx.RoundRect(covR, 8f))
                {
                    GraphicsState st = g.Save();
                    g.SetClip(clip);
                    DrawCoverHalfContent(g, imgR, _cover, false);
                    bool mediaFlash = (_icon != OsdIcon.Volume && now < _mediaOverlayUntilMs) || _muteBlend > 0.05f;
                    if (mediaFlash) DrawBadgeMediaOverlay(g, covR, now);
                    g.Restore(st);
                    using (Pen border = new Pen(Color.FromArgb((int)(46 + 26 * _coverZoom), 255, 255, 255), 0.95f))
                        g.DrawPath(border, clip);
                }
                DrawSplitFlapHingeOverlay(g, covR, false);
                return;
            }

            // Determine sub-flip old/new bitmaps (2-stage track change flips old -> drum card -> new; 1-stage flips old -> new)
            Bitmap oldBmp;
            Bitmap newBmp;
            bool oldBlank = false;
            bool newBlank = false;
            float subT;
            if (_flapCoverTwoStage)
            {
                if (_flapCoverT < 0.48f)
                {
                    oldBmp = _flapOutCover;
                    newBmp = null;
                    newBlank = true;
                    subT = Gfx.Clamp01(_flapCoverT / 0.48f);
                }
                else
                {
                    oldBmp = null;
                    oldBlank = true;
                    newBmp = _cover;
                    subT = Gfx.Clamp01((_flapCoverT - 0.48f) / 0.52f);
                }
            }
            else
            {
                oldBmp = _flapOutCover ?? _prevCover;
                newBmp = _cover;
                subT = Gfx.Clamp01(_flapCoverT);
            }

            float midY = covR.Y + covR.Height * 0.5f;
            RectangleF topClip = new RectangleF(covR.X - 1f, covR.Y - 1f, covR.Width + 2f, covR.Height * 0.5f + 1.2f);
            RectangleF botClip = new RectangleF(covR.X - 1f, midY, covR.Width + 2f, covR.Height * 0.5f + 1.2f);

            // Stationary TOP = new cover, Stationary BOTTOM = old cover
            GraphicsState tSt = g.Save();
            g.SetClip(topClip);
            DrawCoverHalfContent(g, covR, newBmp, newBlank);
            g.Restore(tSt);

            GraphicsState bSt = g.Save();
            g.SetClip(botClip);
            DrawCoverHalfContent(g, covR, oldBmp, oldBlank);
            g.Restore(bSt);

            if (subT < 0.5f)
            {
                float p = subT * 2f;
                float scaleY = Math.Max(0.03f, (float)Math.Cos(p * Math.PI * 0.5));
                GraphicsState fl = g.Save();
                g.SetClip(topClip);
                g.TranslateTransform(0f, midY);
                g.ScaleTransform(1f, scaleY);
                g.TranslateTransform(0f, -midY);
                DrawCoverHalfContent(g, covR, oldBmp, oldBlank);
                using (GraphicsPath cp = Gfx.RoundRect(covR, 8f))
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)((1f - scaleY) * 150f), 0, 255), 0, 0, 0)))
                    g.FillPath(sh, cp);
                g.Restore(fl);
            }
            else
            {
                float p = (subT - 0.5f) * 2f;
                float scaleY = Math.Max(0.03f, (float)Math.Sin(p * Math.PI * 0.5));
                GraphicsState shSt = g.Save();
                g.SetClip(botClip);
                using (SolidBrush cast = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)((1f - p) * 115f), 0, 255), 0, 0, 0)))
                    g.FillRectangle(cast, covR.X, midY, covR.Width, scaleY * covR.Height * 0.5f + 3f);
                g.Restore(shSt);

                GraphicsState fl = g.Save();
                g.SetClip(botClip);
                g.TranslateTransform(0f, midY);
                g.ScaleTransform(1f, scaleY);
                g.TranslateTransform(0f, -midY);
                DrawCoverHalfContent(g, covR, newBmp, newBlank);
                using (GraphicsPath cp = Gfx.RoundRect(covR, 8f))
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)((1f - scaleY) * 85f), 0, 255), 0, 0, 0)))
                    g.FillPath(sh, cp);
                g.Restore(fl);
            }

            using (GraphicsPath rimP = Gfx.RoundRect(covR, 8f))
            using (Pen rim = new Pen(Color.FromArgb(56, 255, 255, 255), 0.95f))
                g.DrawPath(rim, rimP);
            DrawSplitFlapHingeOverlay(g, covR, true);
        }

        private void DrawSplitFlapLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 18f);

            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);
            float padX = 14f;

            // Left 54x54 Split-Flap Album Cover Tile
            RectangleF covR = new RectangleF(top.X + padX, top.Y + 14f, 54f, 54f);
            DrawSplitFlapCoverTile(g, covR, now);

            // Right Split-Flap Volume Digit Bay (or Done button in Move mode)
            int dCount = (_flapVolCount == 3) ? 3 : 2;
            float digitW = (dCount == 3) ? 26f : 34f;
            float digitGap = (dCount == 3) ? 3f : 4f;
            float digitBayW = _moveMode ? 62f : (dCount * digitW + (dCount - 1) * digitGap);
            float digitBayLeft = top.Right - padX - digitBayW;

            if (_moveMode)
            {
                DrawDoneButton(g, GetDoneButtonRect());
            }
            else
            {
                float rimBoost = Math.Max(_volBarHov, Gfx.Clamp01(Math.Abs(_volPop) * 5.5f));
                Color digitInk = _muted
                    ? Color.FromArgb(245, 232, 98, 98)
                    : Gfx.Lerp(Color.FromArgb(248, 245, 247, 252), Color.White, rimBoost);
                float digitScale = (dCount == 3 ? 0.82f : 1f) * (1f + Math.Max(0f, _volPop) * 0.45f);
                for (int i = 0; i < dCount; i++)
                {
                    float dx = digitBayLeft + i * (digitW + digitGap);
                    RectangleF dTile = new RectangleF(dx, top.Y + 14f, digitW, 54f);
                    float fT = (_flapVolDelay[i] > 0f) ? 0f : _flapVolT[i];
                    DrawSplitFlapTextTile(g, dTile, _flapVolOld[i], _flapVolCur[i], fT,
                        _fontFlapDigit, digitInk, StringAlignment.Center, 1f, false, 0.0, 6f, accent, rimBoost, digitScale, true);
                }
            }

            // Center Mechanical Track Title Flap Strip + Artist Subtitle Strip
            float centerX = covR.Right + 10f;
            float centerW = Math.Max(60f, digitBayLeft - 10f - centerX);

            string curTitle;
            string curArtist;
            if (_moveMode)
            {
                curTitle = Lang.T("osd.dragplace");
                curArtist = "Spotify";
            }
            else if (ShouldShowTrackRow)
            {
                curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
                curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
                if (!_isPreviewTrack && !_track.IsPlaying)
                    curArtist = string.IsNullOrEmpty(curArtist) ? Lang.T("osd.paused") : (curArtist + " · " + Lang.T("osd.paused"));
                else if (string.IsNullOrEmpty(curArtist)) curArtist = "Spotify";
            }
            else
            {
                curTitle = _hovered ? Lang.T("osd.dragmove") : "Spotify";
                curArtist = _muted ? Lang.T("osd.muted") : "Split-Flap";
            }

            // Rapid 3-stage mechanical track title cascade when skipping songs!
            string dispOldTitle = curTitle;
            string dispCurTitle = curTitle;
            float titleFlipT = 1f;
            if (_flapTrackT < 0.995f && !_moveMode)
            {
                if (_flapTrackT < 0.30f)
                {
                    dispOldTitle = _flapTrackOldTitle ?? curTitle;
                    dispCurTitle = _flapTrackDrum1 ?? curTitle;
                    titleFlipT = Gfx.Clamp01(_flapTrackT / 0.30f);
                }
                else if (_flapTrackT < 0.60f)
                {
                    dispOldTitle = _flapTrackDrum1 ?? curTitle;
                    dispCurTitle = _flapTrackDrum2 ?? curTitle;
                    titleFlipT = Gfx.Clamp01((_flapTrackT - 0.30f) / 0.30f);
                }
                else
                {
                    dispOldTitle = _flapTrackDrum2 ?? curTitle;
                    dispCurTitle = curTitle;
                    float rawP = Gfx.Clamp01((_flapTrackT - 0.60f) / 0.40f);
                    titleFlipT = Gfx.EaseOutCubic(rawP);
                }
            }

            double ageSec = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);
            RectangleF titleTile = new RectangleF(centerX, top.Y + 14f, centerW, 30f);
            DrawSplitFlapTextTile(g, titleTile, dispOldTitle, dispCurTitle, titleFlipT,
                _fontFlapTitle, Color.FromArgb(248, 246, 248, 252), StringAlignment.Near, 7f,
                titleFlipT >= 0.995f, ageSec, 5.5f, accent, 0f, 1f, false);

            // Bottom artist mechanical strip + breathing status LED dot
            float ledY = top.Y + 55.5f;
            bool playing = (_isPreviewTrack || _track.IsPlaying) && !_muted && _displayVolume > 0.01f;
            float ledPulse = playing ? (0.58f + 0.42f * (float)Math.Sin(_eqPhase * 0.55)) : (_muted ? 0.85f : 0.28f);
            Color ledCol = _muted ? Color.FromArgb(255, 232, 92, 92) : accent;
            using (SolidBrush ledGlow = new SolidBrush(Gfx.WithA(ledCol, (int)(55f * ledPulse))))
            using (SolidBrush ledCore = new SolidBrush(Gfx.WithA(ledCol, (int)(90f + 165f * ledPulse))))
            {
                g.FillEllipse(ledGlow, centerX - 1.5f, ledY - 1.5f, 8.5f, 8.5f);
                g.FillEllipse(ledCore, centerX + 0.3f, ledY + 0.3f, 5.0f, 5.0f);
            }

            string dispOldArtist = _flapTrackOldArtist ?? curArtist;
            float artistFlipT = (_flapTrackT < 0.995f && !_moveMode)
                ? Gfx.Clamp01((_flapTrackT - 0.32f) / 0.56f)
                : 1f;
            RectangleF artistTile = new RectangleF(centerX + 10f, top.Y + 48f, Math.Max(40f, centerW - 10f), 20f);
            DrawSplitFlapTextTile(g, artistTile, dispOldArtist, curArtist, artistFlipT,
                _fontArtist, Color.FromArgb(215, 178, 186, 200), StringAlignment.Near, 6f,
                artistFlipT >= 0.995f, ageSec, 4.5f, accent, 0f, 1f, false);

            // Slim interactive bottom volume bar (syncs live with the flipping digit tiles!)
            if (!_moveMode)
            {
                DrawHorizontalBar(g, new RectangleF(top.X + padX, top.Bottom - 16f, top.Width - padX * 2f, 4.5f), accent);
            }

            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, padX, accent);
        }

        #endregion

        #region Layout 9: Hi-Fi Receiver (Recessed VFD + Dual L/R 18-Seg Peak-Hold LEDs + Machined Rotary Knob)

        private void DrawHiFiLedRow(Graphics g, float x, float y, float w, float h, string chLabel, float level, float peak, float wavePos, Color accent)
        {
            using (StringFormat lsf = new StringFormat(StringFormatFlags.NoWrap))
            {
                lsf.Alignment = StringAlignment.Near;
                lsf.LineAlignment = StringAlignment.Center;
                Gfx.DrawCrispText(g, chLabel, _fontTiny, Color.FromArgb(172, 178, 190, 206),
                    new RectangleF(x, y - 0.2f, 11f, h + 0.8f), _scale, lsf);
            }

            const int Segs = 18;
            float sx0 = x + 12f;
            float barW = Math.Max(40f, w - 12f);
            float gap = 2.0f;
            float segW = (barW - gap * (Segs - 1)) / Segs;

            int litCount = (level > 0.015f) ? Gfx.Clamp((int)Math.Ceiling(level * Segs), 0, Segs) : 0;
            int peakIdx = (peak > 0.03f) ? Gfx.Clamp((int)Math.Ceiling(peak * Segs) - 1, 0, Segs - 1) : -1;

            Color amber = Color.FromArgb(255, 245, 166, 35);
            Color clipRed = Color.FromArgb(255, 239, 68, 68);
            Color offCol = Color.FromArgb(175, 27, 31, 40);

            for (int i = 0; i < Segs; i++)
            {
                float bx = sx0 + i * (segW + gap);
                RectangleF segR = new RectangleF(bx, y, segW, h);
                bool isLit = (i < litCount);
                bool isPeak = (i == peakIdx && peakIdx >= litCount);

                // Directional track-skip relay shimmer wave across LED segments
                float waveHit = 0f;
                if (wavePos >= -0.25f && wavePos <= 1.25f)
                {
                    float segFrac = i / (float)(Segs - 1);
                    float d = Math.Abs(segFrac - wavePos);
                    if (d < 0.16f) waveHit = 1f - d / 0.16f;
                }

                Color baseCol = (i >= 15) ? clipRed : ((i >= 12) ? amber : accent);
                Color fillCol = isLit ? baseCol : (isPeak ? Gfx.Lighten(baseCol, 0.16f) : offCol);
                if (waveHit > 0.05f)
                {
                    fillCol = Gfx.Lerp(fillCol, Gfx.Lighten(baseCol, 0.28f), waveHit * 0.85f);
                }

                using (GraphicsPath sp = Gfx.RoundRect(segR, 1.5f))
                using (SolidBrush sb = new SolidBrush(fillCol))
                {
                    g.FillPath(sb, sp);
                }

                if (isLit || isPeak || waveHit > 0.25f)
                {
                    using (SolidBrush topHi = new SolidBrush(Color.FromArgb(isPeak ? 120 : (waveHit > 0.25f ? 110 : 62), 255, 255, 255)))
                    {
                        g.FillRectangle(topHi, segR.X + 0.6f, segR.Y + 0.5f, Math.Max(1f, segR.Width - 1.2f), 1.3f);
                    }
                }
            }
        }

        private void DrawHiFiReceiverLayout(Graphics g, RectangleF card, Color accent, double now)
        {
            DrawGlassCard(g, card, card, 16f);

            float extra = CurrentExtraH;
            RectangleF top = new RectangleF(card.X, card.Y, card.Width, card.Height - extra);

            // Subtle machined studio faceplate micro-bezel & corner rack dots
            if (!IsTransparentBg)
            {
                using (GraphicsPath inner = Gfx.RoundRect(Gfx.Inset(top, 2.5f), 14f))
                using (Pen inRim = new Pen(Color.FromArgb(16, 255, 255, 255), 0.8f))
                {
                    g.DrawPath(inRim, inner);
                }
            }

            // Left Recessed VFD Glass Window
            float vfdW = top.Width - 102f;
            RectangleF vfdR = new RectangleF(top.X + 12f, top.Y + 11f, vfdW, top.Height - 22f);
            using (GraphicsPath vp = Gfx.RoundRect(vfdR, 9f))
            {
                using (SolidBrush vBg = new SolidBrush(Color.FromArgb(IsTransparentBg ? 178 : 222, 9, 11, 16)))
                {
                    g.FillPath(vBg, vp);
                }
                // Subtle top recessed glass shadow inside VFD
                GraphicsState vClip = g.Save();
                g.SetClip(vp);
                using (LinearGradientBrush topSh = new LinearGradientBrush(
                    new RectangleF(vfdR.X, vfdR.Y, vfdR.Width, 10f),
                    Color.FromArgb(90, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90f))
                {
                    g.FillRectangle(topSh, vfdR.X, vfdR.Y, vfdR.Width, 10f);
                }
                g.Restore(vClip);

                using (Pen vRim = new Pen(Color.FromArgb(IsTransparentBg ? 54 : 30, 255, 255, 255), 0.95f))
                {
                    g.DrawPath(vRim, vp);
                }
            }

            // Top VFD Row: HI-FI/MUTE phosphor badge + power LED + Track/Artist (with scan-wipe) + numeric %
            float badgeX = vfdR.X + 9f;
            float badgeY = vfdR.Y + 8.5f;
            Color badgeCol = _muted ? Color.FromArgb(255, 239, 68, 68) : accent;
            float pwrGlow = (_hifiBootT < 1f) ? Gfx.EaseOutCubic(_hifiBootT) : 1f;
            // Subtle hardware relay blink on track switch
            if (_hifiWipeT < 0.35f) pwrGlow *= (0.25f + 0.75f * Math.Abs((_hifiWipeT / 0.35f) * 2f - 1f));
            using (SolidBrush pwr = new SolidBrush(Gfx.WithA(badgeCol, (int)(255 * pwrGlow))))
            {
                g.FillEllipse(pwr, badgeX, badgeY + 4f, 4.5f, 4.5f);
            }
            RectangleF badgeR = new RectangleF(badgeX + 7.5f, badgeY, 32f, 13f);
            using (GraphicsPath bp = Gfx.RoundRect(badgeR, 3.5f))
            using (SolidBrush bFill = new SolidBrush(Gfx.WithA(badgeCol, 34)))
            using (Pen bRim = new Pen(Gfx.WithA(badgeCol, 155), 0.85f))
            {
                g.FillPath(bFill, bp);
                g.DrawPath(bRim, bp);
            }
            using (StringFormat csf = CenterFormat())
            {
                Gfx.DrawCrispText(g, _muted ? "MUTE" : "HI-FI", _fontTiny, Gfx.Lighten(badgeCol, 0.16f), badgeR, _scale, csf);
            }

            // Right numeric VFD volume readout
            string volTxt = _muted ? Lang.T("osd.muted") : ((int)Math.Round(_displayVolume * 100f)).ToString() + "%";
            float volW = Gfx.MeasureCrispWidth(g, volTxt, _fontValue, _scale);
            float volLeft = vfdR.Right - 9f - volW - 6f;
            using (StringFormat vsf = new StringFormat(StringFormatFlags.NoWrap))
            {
                vsf.Alignment = StringAlignment.Far;
                vsf.LineAlignment = StringAlignment.Center;
                Color vc = _muted
                    ? Color.FromArgb(255, 239, 96, 96)
                    : Gfx.Lerp(Color.FromArgb(242, 246, 252), Color.White, Math.Max(_dialHov, Gfx.Clamp01(Math.Abs(_volPop) * 6f)));
                float vtScale = 1f + _volPop * 0.9f + _dialSp * 0.055f;
                Gfx.DrawScaledText(g, volTxt, _fontValue, vc,
                    new RectangleF(volLeft - 4f, vfdR.Y + 6f, vfdR.Right - 9f - volLeft + 4f, 19f), _scale, vsf, vtScale);
            }

            // Track title + artist inside VFD (with crisp phosphor scan-wipe on skip!)
            float textX = badgeR.Right + 8f;
            float titleW = Math.Max(40f, volLeft - textX - 4f);
            float artistW = Math.Max(40f, vfdR.Right - 9f - textX);
            if (ShouldShowTrackRow)
            {
                string curTitle = _isPreviewTrack ? "Midnight City" : (_track.Title ?? "Spotify");
                string curArtist = _isPreviewTrack ? "M83" : (_track.Artist ?? "");
                if (!_isPreviewTrack && !_track.IsPlaying)
                    curArtist = string.IsNullOrEmpty(curArtist) ? Lang.T("osd.paused") : (curArtist + " · " + Lang.T("osd.paused"));
                else if (string.IsNullOrEmpty(curArtist)) curArtist = "Spotify";

                RectangleF titleRect = new RectangleF(textX, vfdR.Y + 6.5f, titleW, 18f);
                RectangleF artistRect = new RectangleF(textX, vfdR.Y + 23.5f, artistW, 15f);
                double age = Math.Max(0.0, (now - _marqueeStartMs) / 1000.0);

                if (_hifiWipeT < 0.99f && !string.IsNullOrEmpty(_hifiOutTitle))
                {
                    float e = Gfx.EaseOutCubic(_hifiWipeT);
                    float fullW = Math.Max(titleW, artistW);
                    float wipeX = (_hifiWipeDir >= 0) ? (textX + fullW * e) : (textX + fullW * (1f - e));

                    // Revealed side = NEW track
                    GraphicsState newSt = g.Save();
                    if (_hifiWipeDir >= 0) g.SetClip(new RectangleF(textX, vfdR.Y + 4f, Math.Max(0f, wipeX - textX), 36f));
                    else g.SetClip(new RectangleF(wipeX, vfdR.Y + 4f, Math.Max(0f, textX + fullW - wipeX), 36f));
                    DrawClippedMarquee(g, curTitle, _fontFlapTitle, Color.FromArgb(246, 246, 250, 255), titleRect, 0f, age);
                    DrawClippedMarquee(g, curArtist, _fontArtist, Color.FromArgb(182, 166, 176, 194), artistRect, 0f, age);
                    g.Restore(newSt);

                    // Remaining side = OLD track
                    GraphicsState oldSt = g.Save();
                    if (_hifiWipeDir >= 0) g.SetClip(new RectangleF(wipeX, vfdR.Y + 4f, Math.Max(0f, textX + fullW - wipeX), 36f));
                    else g.SetClip(new RectangleF(textX, vfdR.Y + 4f, Math.Max(0f, wipeX - textX), 36f));
                    DrawClippedMarquee(g, _hifiOutTitle, _fontFlapTitle, Color.FromArgb(190, 210, 218, 232), titleRect, 0f, 0.0);
                    DrawClippedMarquee(g, _hifiOutArtist ?? "", _fontArtist, Color.FromArgb(145, 150, 160, 178), artistRect, 0f, 0.0);
                    g.Restore(oldSt);

                    // Glowing VFD horizontal phosphor scan beam
                    using (Pen beam = new Pen(Gfx.WithA(accent, 215), 2.0f))
                    {
                        g.DrawLine(beam, wipeX, vfdR.Y + 7f, wipeX, vfdR.Y + 37f);
                    }
                }
                else
                {
                    DrawClippedMarquee(g, curTitle, _fontFlapTitle, Color.FromArgb(246, 246, 250, 255), titleRect, 0f, age);
                    DrawClippedMarquee(g, curArtist, _fontArtist, Color.FromArgb(182, 166, 176, 194), artistRect, 0f, age);
                }
            }
            else
            {
                string label = _moveMode ? Lang.T("osd.dragplace") : (_hovered ? Lang.T("osd.dragmove") : "SPOTIFY STEREO");
                DrawSingleTrimmed(g, label, (_moveMode || _hovered) ? _fontHint : _fontFlapTitle,
                    Color.FromArgb(232, 236, 244), textX, vfdR.Y + 8f, titleW);
            }

            // Bottom Dual L/R 18-Segment Animated Stereo LED Meter inside VFD
            float bootBoost = (_hifiBootT < 1f) ? (float)Math.Sin(_hifiBootT * Math.PI) * 0.96f : 0f;
            float dispL = _muted ? 0f : Math.Max(_hifiLedL, bootBoost);
            float dispR = _muted ? 0f : Math.Max(_hifiLedR, bootBoost * 0.94f);
            float peakL = _muted ? 0f : _hifiPeakL;
            float peakR = _muted ? 0f : _hifiPeakR;
            float waveL = -1f;
            float waveR = -1f;
            if (_hifiWipeT < 0.99f && !_muted)
            {
                float eW = Gfx.EaseOutCubic(_hifiWipeT);
                waveL = (_hifiWipeDir >= 0) ? (-0.12f + eW * 1.24f) : (1.12f - eW * 1.24f);
                waveR = (_hifiWipeDir >= 0) ? (-0.20f + eW * 1.28f) : (1.20f - eW * 1.28f);
            }

            float meterX = vfdR.X + 9f;
            float meterW = vfdR.Width - 18f;
            float meterY = vfdR.Bottom - 36f;
            DrawHiFiLedRow(g, meterX, meterY, meterW, 6.5f, "L", dispL, peakL, waveL, accent);
            DrawHiFiLedRow(g, meterX, meterY + 10.5f, meterW, 6.5f, "R", dispR, peakR, waveR, accent);

            // Calibrated dB scale markings underneath R bar
            float dbY = meterY + 19.5f;
            float barX0 = meterX + 12f;
            float barSpan = Math.Max(40f, meterW - 12f);
            string[] dbLabels = new string[] { "-24", "-12", "-6", "0", "+3" };
            float[] dbFracs = new float[] { 0.02f, 0.30f, 0.56f, 0.74f, 0.96f };
            using (StringFormat dsf = CenterFormat())
            {
                for (int i = 0; i < dbLabels.Length; i++)
                {
                    float lx = barX0 + barSpan * dbFracs[i];
                    Color dCol = (i == dbLabels.Length - 1)
                        ? Color.FromArgb(190, 239, 108, 108)
                        : Color.FromArgb(128, 168, 178, 194);
                    Gfx.DrawCrispText(g, dbLabels[i], _fontTiny, dCol,
                        new RectangleF(lx - 12f, dbY, 24f, 11f), _scale, dsf);
                }
            }

            // Hairline vertical machined divider between VFD & Rotary Attenuator bay
            float divX = vfdR.Right + 9f;
            using (Pen divP = new Pen(Color.FromArgb(IsTransparentBg ? 46 : 24, 255, 255, 255), 1f))
            {
                g.DrawLine(divP, divX, top.Y + 14f, divX, top.Bottom - 14f);
            }

            // Right Bay: Machined Anodized Rotary Volume Attenuator Knob (directly draggable!) or Done button
            if (_moveMode)
            {
                DrawDoneButton(g, GetDoneButtonRect());
            }
            else
            {
                float bayLeft = divX + 2f;
                float bayRight = top.Right - 8f;
                float kcx = (bayLeft + bayRight) * 0.5f;
                float kcy = top.Y + top.Height * 0.5f - 4f;
                float kRad = 22f + _dialSp * 1.1f;
                float tickInner = kRad + 3.8f;
                float tickOuter = kRad + 7.8f;

                _dialCenter = new PointF(kcx, kcy);
                _dialRadius = tickOuter;

                float vol = Gfx.Clamp01(_displayVolume);
                const int Ticks = 15;
                for (int i = 0; i < Ticks; i++)
                {
                    float frac = i / (float)(Ticks - 1);
                    double deg = 135.0 + frac * 270.0;
                    double rad = deg * Math.PI / 180.0;
                    bool bootTick = (_hifiBootT < 1f) && (frac <= _hifiBootT * 1.15f);
                    bool lit = (!_muted && vol > 0.005f && frac <= vol + 0.025f && (_hifiBootT >= 1f || bootTick))
                            || (_hifiBootT < 0.72f && bootTick && frac > _hifiBootT * 1.15f - 0.25f);
                    float r1 = tickInner;
                    float r2 = tickOuter + (lit ? (_dialHov * 1.2f + Math.Max(0f, _volPop) * 3.5f) : 0f);
                    float x1 = kcx + (float)Math.Cos(rad) * r1;
                    float y1 = kcy + (float)Math.Sin(rad) * r1;
                    float x2 = kcx + (float)Math.Cos(rad) * r2;
                    float y2 = kcy + (float)Math.Sin(rad) * r2;
                    if (IsTransparentBg && !lit)
                    {
                        using (Pen tsh = new Pen(Color.FromArgb(120, 0, 0, 0), 2.3f))
                        {
                            tsh.StartCap = LineCap.Round; tsh.EndCap = LineCap.Round;
                            g.DrawLine(tsh, x1 + 0.5f, y1 + 0.8f, x2 + 0.5f, y2 + 0.8f);
                        }
                    }
                    Color tc = lit ? accent : Color.FromArgb(IsTransparentBg ? 148 : 58, 224, 230, 240);
                    using (Pen tp = new Pen(tc, lit ? 1.75f : 1.15f))
                    {
                        tp.StartCap = LineCap.Round;
                        tp.EndCap = LineCap.Round;
                        g.DrawLine(tp, x1, y1, x2, y2);
                    }
                }

                // Soft machined drop shadow beneath knob
                using (SolidBrush kSh = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                {
                    g.FillEllipse(kSh, kcx - kRad, kcy - kRad + 2.5f, kRad * 2f, kRad * 2f);
                }

                // Outer chamfered anodized metallic ring
                RectangleF knobR = new RectangleF(kcx - kRad, kcy - kRad, kRad * 2f, kRad * 2f);
                using (LinearGradientBrush outerBr = new LinearGradientBrush(Gfx.Inset(knobR, -1f),
                    Color.FromArgb(255, 78, 84, 98), Color.FromArgb(255, 22, 25, 32), 135f))
                {
                    g.FillEllipse(outerBr, knobR);
                }
                using (Pen outerRim = new Pen(Color.FromArgb((int)(78 + 70 * _dialHov), 255, 255, 255), 0.95f))
                {
                    g.DrawEllipse(outerRim, knobR);
                }

                // Inner brushed dark face + rotating conical metallic sheen
                RectangleF faceR = Gfx.Inset(knobR, 3.0f);
                using (LinearGradientBrush faceBr = new LinearGradientBrush(Gfx.Inset(faceR, -1f),
                    Color.FromArgb(255, 32, 36, 44), Color.FromArgb(255, 16, 18, 24), 90f))
                {
                    g.FillEllipse(faceBr, faceR);
                }

                double knobDeg = 135.0 + vol * 270.0;
                GraphicsState sheenSt = g.Save();
                g.TranslateTransform(kcx, kcy);
                g.RotateTransform((float)knobDeg);
                float fr = faceR.Width * 0.5f;
                using (SolidBrush sheen = new SolidBrush(Color.FromArgb(22, 255, 255, 255)))
                {
                    g.FillPie(sheen, -fr, -fr, fr * 2f, fr * 2f, -26f, 42f);
                    g.FillPie(sheen, -fr, -fr, fr * 2f, fr * 2f, 154f, 42f);
                }

                // Crisp glowing radial indicator notch along the current volume angle
                Color notchCol = _muted ? Color.FromArgb(255, 232, 92, 92) : accent;
                using (Pen notchGlow = new Pen(Gfx.WithA(notchCol, 130), 3.6f))
                using (Pen notchCore = new Pen(Gfx.Lerp(notchCol, Color.White, 0.52f), 1.9f))
                {
                    notchGlow.StartCap = LineCap.Round; notchGlow.EndCap = LineCap.Round;
                    notchCore.StartCap = LineCap.Round; notchCore.EndCap = LineCap.Round;
                    g.DrawLine(notchGlow, 7.5f, 0f, fr - 2.2f, 0f);
                    g.DrawLine(notchCore, 7.5f, 0f, fr - 2.2f, 0f);
                }
                g.Restore(sheenSt);

                using (Pen innerRim = new Pen(Color.FromArgb(32, 255, 255, 255), 0.75f))
                {
                    g.DrawEllipse(innerRim, faceR);
                }

                // Tiny "VOL" label centered below knob gap
                using (StringFormat csf = CenterFormat())
                {
                    Gfx.DrawCrispText(g, "VOL", _fontTiny,
                        IsTransparentBg ? Color.FromArgb(220, 234, 240, 248) : Color.FromArgb(148, 168, 176, 192),
                        new RectangleF(kcx - 18f, kcy + kRad + 4.5f, 36f, 11f), _scale, csf);
                }
            }

            if (extra > 1f) DrawFooterRows(g, card, top.Bottom, 12f, accent);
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

        private string CurrentTrackLikeKey()
        {
            if (_isPreviewTrack) return "__preview__";
            if (_track.HasTrack && !string.IsNullOrEmpty(_track.RawTitle)) return _track.RawTitle;
            if (_track.HasTrack) return (_track.Artist ?? "") + " - " + (_track.Title ?? "");
            return "__current__";
        }

        private void ApplyExtrasResult(PlaybackExtrasState st)
        {
            ApplyExtrasResult(st, null);
        }

        private void ApplyExtrasResult(PlaybackExtrasState st, string polledTrackKey)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(new Action(delegate
                    {
                        _extrasPollBusy = false;
                        if (st.HasSession)
                        {
                            if (_clock.Elapsed.TotalMilliseconds < _shuffleHoldUntilMs)
                            {
                                // Keep pending Shuffle click intact while UIA invoke is in-flight
                                st.ShuffleMode = _extras.ShuffleMode;
                                st.ShuffleActive = _extras.ShuffleActive;
                            }
                            else if (st.ShuffleModeKnown)
                            {
                                // Authoritative 3-state Shuffle directly from Spotify Desktop UIA (Off / On / Smart)
                                st.ShuffleActive = (st.ShuffleMode != ShuffleModeState.Off);
                            }
                            else if (st.ShuffleActive && _extras.ShuffleMode == ShuffleModeState.Smart)
                            {
                                st.ShuffleMode = ShuffleModeState.Smart;
                            }
                            else
                            {
                                st.ShuffleMode = st.ShuffleActive ? ShuffleModeState.On : ShuffleModeState.Off;
                            }
                            ShuffleModeState prevSh = _extras.ShuffleMode;
                            _extras = st;
                            if (prevSh != _extras.ShuffleMode)
                            {
                                Action<ShuffleModeState> evSh = ShuffleStateChanged;
                                if (evSh != null) evSh(_extras.ShuffleMode);
                            }
                        }
                        if (st.LikedKnown && !_isPreviewTrack && _track.HasTrack &&
                            _clock.Elapsed.TotalMilliseconds >= _likeHoldUntilMs)
                        {
                            string curKey = CurrentTrackLikeKey();
                            if (string.IsNullOrEmpty(polledTrackKey) || string.Equals(polledTrackKey, curKey, StringComparison.OrdinalIgnoreCase))
                            {
                                bool changed = st.IsLiked ? _likedTracks.Add(curKey) : _likedTracks.Remove(curKey);
                                if (changed)
                                {
                                    Action<string, bool> ev = LikeStateChanged;
                                    if (ev != null) ev(curKey, st.IsLiked);
                                }
                            }
                        }
                        WakeLoop();
                    }));
                }
                else _extrasPollBusy = false;
            }
            catch { _extrasPollBusy = false; }
        }

        private void ApplyShuffleCycleResult(PlaybackExtrasState st, int reqGen)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (reqGen != _shuffleReqGen) return; // Superseded by a newer rapid click
                        _shuffleHoldUntilMs = 0;
                        if (st.HasSession)
                        {
                            _extras = st;
                            Action<ShuffleModeState> evSh = ShuffleStateChanged;
                            if (evSh != null) evSh(_extras.ShuffleMode);
                        }
                        WakeLoop();
                    }));
                }
            }
            catch { }
        }

        private void RequestExtrasPoll(bool force)
        {
            if (_extrasPollBusy || _isPreviewTrack) return;
            double now = _clock.Elapsed.TotalMilliseconds;
            if (!force && now - _lastExtrasPollMs < 1400.0) return;
            _lastExtrasPollMs = now;
            _extrasPollBusy = true;

            string polledKey = _track.HasTrack ? CurrentTrackLikeKey() : null;
            string polledTitle = _track.HasTrack ? _track.Title : null;

            MediaController.ReadPlaybackExtrasAsync(polledTitle, delegate(PlaybackExtrasState st)
            {
                ApplyExtrasResult(st, polledKey);
            });
        }

        private void DrawFooterRows(Graphics g, RectangleF card, float startY, float padX, Color accent)
        {
            float alpha = Math.Max(_progReveal, _ctrlReveal);
            if (alpha > 0.05f && !IsTransparentBg)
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
                DrawPlaybackControlsRow(g, card.X + card.Width * 0.5f, y + ExtraCtrlH * 0.5f, card.Width - padX * 2f, accent, _ctrlReveal);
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
            Color leftCol = Gfx.A(Gfx.Lerp(Color.FromArgb(196, 208, 214, 224), Color.White, _seekHov), alpha);
            Color rightCol = Color.FromArgb((int)(196 * alpha), 208, 214, 224);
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
                Gfx.DrawScaledText(g, leftT, _fontDialSub, leftCol, new RectangleF(x, y, lw + 10f, 15f), _scale, lsf, 1f + _seekSp * 0.085f);
                Gfx.DrawCrispText(g, rightT, _fontDialSub, rightCol, new RectangleF(x + w - rw - 10f, y, rw + 10f, 15f), _scale, rsf);
            }

            float barX = x + lw + 10f;
            float barW = Math.Max(18f, w - lw - rw - 20f);
            float barH = Math.Max(2.5f, 3f + _seekSp * 2.2f);
            RectangleF bar = new RectangleF(barX, y + 7.5f - barH * 0.5f, barW, barH);
            _progBarRect = bar;
            if (IsTransparentBg)
            {
                using (GraphicsPath sp = Gfx.RoundRect(new RectangleF(bar.X, bar.Y + 0.8f, bar.Width, bar.Height), barH * 0.5f))
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(105f * alpha), 0, 255), 0, 0, 0)))
                    g.FillPath(sh, sp);
            }
            Color progTrackCol = IsTransparentBg
                ? Color.FromArgb(Gfx.Clamp((int)((108f + 34f * _seekHov) * alpha), 0, 255), 165, 174, 188)
                : Color.FromArgb(Gfx.Clamp((int)((40f + 26f * _seekHov) * alpha), 0, 255), 255, 255, 255);
            using (GraphicsPath tp = Gfx.RoundRect(bar, barH * 0.5f))
            using (SolidBrush tb = new SolidBrush(progTrackCol))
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
            float thumbR = Math.Max(0f, _seekSp * 5.0f + (seeking ? 1.1f : 0f));
            if (thumbR > 0.6f)
            {
                float kx = bar.X + bar.Width * frac;
                float ky = bar.Y + bar.Height * 0.5f;
                int hAlpha = Gfx.Clamp((int)((_seekHov * 62f + (seeking ? 42f : 0f)) * alpha), 0, 255);
                if (hAlpha > 2)
                {
                    using (SolidBrush halo = new SolidBrush(Gfx.WithA(accent, hAlpha)))
                    {
                        float hr = thumbR + 3.0f;
                        g.FillEllipse(halo, kx - hr, ky - hr, hr * 2f, hr * 2f);
                    }
                }
                LiquidGlass.DrawThumb(g, new RectangleF(kx - thumbR, ky - thumbR, thumbR * 2f, thumbR * 2f), alpha * Gfx.Clamp01(_seekHov * 1.4f));
            }
        }

        private void DrawPlaybackControlsRow(Graphics g, float centerX, float centerY, float availW, Color accent, float alpha)
        {
            bool playing = _isPreviewTrack || _track.IsPlaying;

            if (!_showExtraControls)
            {
                float gap = 14f;
                float sideSz = 23f;
                float playSz = 26f;
                _btnPlayRect = new RectangleF(centerX - playSz * 0.5f, centerY - playSz * 0.5f, playSz, playSz);
                _btnPrevRect = new RectangleF(_btnPlayRect.X - gap - sideSz, centerY - sideSz * 0.5f, sideSz, sideSz);
                _btnNextRect = new RectangleF(_btnPlayRect.Right + gap, centerY - sideSz * 0.5f, sideSz, sideSz);

                DrawCtrlButton(g, _btnPrevRect, false, accent, alpha, 0, playing);
                DrawCtrlButton(g, _btnPlayRect, true, accent, alpha, 1, playing);
                DrawCtrlButton(g, _btnNextRect, false, accent, alpha, 2, playing);
                return;
            }

            bool tight = availW < 208f;
            float pSz = tight ? 24f : 26f;
            float sSz = tight ? 21f : 23f;
            float eSz = tight ? 20f : 22f;
            float baseW = eSz * 3f + sSz * 2f + pSz;
            float gGap = tight
                ? Math.Max(4.5f, Math.Min(7f, (availW - baseW) / 5.4f))
                : Math.Max(8f, Math.Min(12f, (availW - baseW - 4f) / 5.4f));
            float hGap = gGap + (tight ? 1.5f : 4f);
            float totalW = baseW + gGap * 4f + hGap;
            float x = centerX - totalW * 0.5f;

            _btnShuffleRect = new RectangleF(x, centerY - eSz * 0.5f, eSz, eSz); x += eSz + gGap;
            _btnPrevRect = new RectangleF(x, centerY - sSz * 0.5f, sSz, sSz); x += sSz + gGap;
            _btnPlayRect = new RectangleF(x, centerY - pSz * 0.5f, pSz, pSz); x += pSz + gGap;
            _btnNextRect = new RectangleF(x, centerY - sSz * 0.5f, sSz, sSz); x += sSz + gGap;
            _btnRepeatRect = new RectangleF(x, centerY - eSz * 0.5f, eSz, eSz); x += eSz + hGap;
            _btnLikeRect = new RectangleF(x, centerY - eSz * 0.5f, eSz, eSz);

            DrawCtrlButton(g, _btnShuffleRect, false, accent, alpha, 3, playing);
            DrawCtrlButton(g, _btnPrevRect, false, accent, alpha, 0, playing);
            DrawCtrlButton(g, _btnPlayRect, true, accent, alpha, 1, playing);
            DrawCtrlButton(g, _btnNextRect, false, accent, alpha, 2, playing);
            DrawCtrlButton(g, _btnRepeatRect, false, accent, alpha, 4, playing);
            DrawCtrlButton(g, _btnLikeRect, false, accent, alpha, 5, playing);
        }

        private void DrawCtrlButton(Graphics g, RectangleF r, bool primary, Color accent, float alpha, int which, bool playing)
        {
            float hovT = _ctrlHov[which];
            float sp = _ctrlSp[which];
            float pressT = _ctrlPress[which];
            float kick = _ctrlKick[which];
            float ripple = _ctrlRipple[which];

            bool smartShuffle = (which == 3 && _extras.ShuffleMode == ShuffleModeState.Smart);
            bool shuffleOn = (which == 3 && (_extras.ShuffleActive || _extras.ShuffleMode != ShuffleModeState.Off));
            bool repeatOn = (which == 4 && _extras.RepeatMode != RepeatModeState.None);
            bool liked = (which == 5 && _likedTracks.Contains(CurrentTrackLikeKey()));
            Color heartRose = Color.FromArgb(255, 244, 68, 104);

            float grow = sp * (primary ? 2.5f : 2.3f) - pressT * (primary ? 2.8f : 2.4f);
            RectangleF dr = Gfx.Inset(r, -grow);

            if (primary && hovT > 0.02f)
            {
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(accent, Gfx.Clamp((int)(52f * hovT * alpha), 0, 255))))
                {
                    g.FillEllipse(halo, Gfx.Inset(dr, -3.2f * hovT));
                }
            }
            else if (smartShuffle && hovT > 0.02f)
            {
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(accent, Gfx.Clamp((int)(52f * hovT * alpha), 0, 255))))
                {
                    g.FillEllipse(halo, Gfx.Inset(dr, -2.8f * hovT));
                }
            }
            else if (liked && hovT > 0.02f)
            {
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(heartRose, Gfx.Clamp((int)(46f * hovT * alpha), 0, 255))))
                {
                    g.FillEllipse(halo, Gfx.Inset(dr, -2.6f * hovT));
                }
            }

            Color bg;
            if (primary)
            {
                bg = Gfx.A(Gfx.Lerp(accent, Gfx.Lighten(accent, 0.14f), hovT), (0.80f + 0.20f * hovT) * alpha);
                if (pressT > 0.01f) bg = Gfx.Lerp(bg, Gfx.Darken(bg, 0.12f), pressT);
            }
            else if (shuffleOn || repeatOn)
            {
                bg = Gfx.WithA(accent, Gfx.Clamp((int)((30f + 34f * hovT) * alpha), 0, 255));
            }
            else if (liked)
            {
                bg = Gfx.WithA(heartRose, Gfx.Clamp((int)((30f + 34f * hovT) * alpha), 0, 255));
            }
            else
            {
                bg = IsTransparentBg
                    ? Color.FromArgb(Gfx.Clamp((int)((108f + 44f * hovT) * alpha), 0, 255), 14, 16, 20)
                    : Color.FromArgb(Gfx.Clamp((int)((20f + 36f * hovT) * alpha), 0, 255), 255, 255, 255);
            }

            Color fg;
            if (primary)
            {
                fg = Gfx.A(Gfx.ContrastText(accent), alpha);
            }
            else if (shuffleOn || repeatOn)
            {
                fg = Gfx.A(Gfx.Lerp(accent, Gfx.Lighten(accent, 0.22f), hovT), alpha);
            }
            else if (liked)
            {
                fg = Gfx.A(Gfx.Lerp(heartRose, Gfx.Lighten(heartRose, 0.16f), hovT), alpha);
            }
            else
            {
                fg = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 206, 212, 224), Color.White, hovT), alpha);
            }

            using (SolidBrush br = new SolidBrush(bg)) g.FillEllipse(br, dr);
            if (IsTransparentBg && !primary && hovT <= 0.02f)
            {
                using (Pen tRim = new Pen(Color.FromArgb(Gfx.Clamp((int)(56f * alpha), 0, 255), 255, 255, 255), 0.9f))
                    g.DrawEllipse(tRim, dr);
            }

            if (ripple > 0.001f && ripple < 1f)
            {
                float rEased = Gfx.EaseOutCubic(ripple);
                float rRad = (dr.Width * 0.5f) * (0.25f + rEased * 0.85f);
                int rAlpha = Gfx.Clamp((int)((1f - ripple) * 90f * alpha), 0, 255);
                if (rAlpha > 1)
                {
                    Color rCol = (which == 5 && liked) ? heartRose : ((shuffleOn || repeatOn) ? accent : Color.White);
                    GraphicsState rst = g.Save();
                    using (GraphicsPath clip = new GraphicsPath())
                    {
                        clip.AddEllipse(dr);
                        g.SetClip(clip, CombineMode.Intersect);
                        float rcx = dr.X + dr.Width * 0.5f;
                        float rcy = dr.Y + dr.Height * 0.5f;
                        using (SolidBrush rb = new SolidBrush(Color.FromArgb(rAlpha, rCol)))
                        {
                            g.FillEllipse(rb, rcx - rRad, rcy - rRad, rRad * 2f, rRad * 2f);
                        }
                    }
                    g.Restore(rst);
                }
            }

            if (!primary && hovT > 0.02f)
            {
                Color rimCol = liked ? heartRose : ((shuffleOn || repeatOn) ? accent : Color.White);
                using (Pen rim = new Pen(Gfx.WithA(rimCol, Gfx.Clamp((int)((liked || shuffleOn || repeatOn ? 110f : 68f) * hovT * alpha), 0, 255)), 1f))
                {
                    g.DrawEllipse(rim, dr);
                }
            }

            float cx = dr.X + dr.Width * 0.5f;
            float cy = dr.Y + dr.Height * 0.5f;
            float skipNudge = which == 0 ? (-sp * 1.3f - kick * 2.4f) : (which == 2 ? (sp * 1.3f + kick * 2.4f) : 0f);
            float iconScale = 1f + sp * 0.22f - pressT * 0.18f;
            if (which == 5) iconScale += _heartPop;

            GraphicsState ist = g.Save();
            g.TranslateTransform(cx + skipNudge, cy);
            g.ScaleTransform(iconScale, iconScale);

            using (SolidBrush ib = new SolidBrush(fg))
            {
                if (which == 0) // Prev
                {
                    g.FillRectangle(ib, -4.8f, -4.5f, 1.8f, 9f);
                    FillTriangle(g, ib, -2.4f, -4.5f, 6.8f, 9f, true);
                }
                else if (which == 2) // Next
                {
                    FillTriangle(g, ib, -4.4f, -4.5f, 6.8f, 9f, false);
                    g.FillRectangle(ib, 3.0f, -4.5f, 1.8f, 9f);
                }
                else if (which == 1)
                {
                    if (playing) // Pause bars
                    {
                        g.FillRectangle(ib, -4.0f, -4.8f, 2.8f, 9.6f);
                        g.FillRectangle(ib, 1.2f, -4.8f, 2.8f, 9.6f);
                    }
                    else // Play triangle
                    {
                        FillTriangle(g, ib, -3.2f, -5.2f, 8.2f, 10.4f, false);
                    }
                }
                else if (which == 3) // Shuffle (Off / Standard / Smart Shuffle ✨)
                {
                    float yOff = shuffleOn ? -0.9f : 0f;
                    if (smartShuffle)
                    {
                        // Shifted slightly right/down to leave clean breathing room for the top-left 4-point Smart Shuffle sparkle
                        GraphicsState shSt = g.Save();
                        g.TranslateTransform(1.0f, -0.2f);
                        g.ScaleTransform(0.88f, 0.88f);
                        using (Pen spen = new Pen(fg, 1.40f))
                        {
                            spen.StartCap = LineCap.Round; spen.EndCap = LineCap.Round; spen.LineJoin = LineJoin.Round;
                            g.DrawBezier(spen, -4.4f, -2.7f, -0.8f, -2.7f, 0.8f, 2.7f, 4.4f, 2.7f);
                            g.DrawBezier(spen, -4.4f, 2.7f, -0.8f, 2.7f, 0.8f, -2.7f, 4.4f, -2.7f);
                            g.DrawLine(spen, 2.9f, -4.2f, 4.7f, -2.7f);
                            g.DrawLine(spen, 2.9f, -1.2f, 4.7f, -2.7f);
                            g.DrawLine(spen, 2.9f, 1.2f, 4.7f, 2.7f);
                            g.DrawLine(spen, 2.9f, 4.2f, 4.7f, 2.7f);
                        }
                        g.Restore(shSt);

                        // Crisp Spotify-style 4-point sparkle star at top-left with spring pop/twinkle
                        GraphicsState spkSt = g.Save();
                        g.TranslateTransform(-4.3f, -3.7f);
                        float spkScale = 1f + _smartSparklePop * 0.9f;
                        g.ScaleTransform(spkScale, spkScale);
                        g.RotateTransform(_smartSparklePop * 42f);
                        float R = 2.95f;
                        float rIn = 0.82f;
                        PointF[] star = new PointF[]
                        {
                            new PointF(0f, -R), new PointF(rIn, -rIn),
                            new PointF(R, 0f), new PointF(rIn, rIn),
                            new PointF(0f, R), new PointF(-rIn, rIn),
                            new PointF(-R, 0f), new PointF(-rIn, -rIn)
                        };
                        Color spkCol = Gfx.A(Gfx.Lerp(fg, Color.White, 0.35f), alpha);
                        using (SolidBrush spkBr = new SolidBrush(spkCol))
                        {
                            g.FillPolygon(spkBr, star);
                        }
                        g.Restore(spkSt);
                    }
                    else
                    {
                        using (Pen spen = new Pen(fg, 1.35f))
                        {
                            spen.StartCap = LineCap.Round; spen.EndCap = LineCap.Round; spen.LineJoin = LineJoin.Round;
                            g.DrawBezier(spen, -4.8f, -2.9f + yOff, -0.8f, -2.9f + yOff, 0.8f, 2.9f + yOff, 4.4f, 2.9f + yOff);
                            g.DrawBezier(spen, -4.8f, 2.9f + yOff, -0.8f, 2.9f + yOff, 0.8f, -2.9f + yOff, 4.4f, -2.9f + yOff);
                            // Arrowheads
                            g.DrawLine(spen, 2.9f, -4.4f + yOff, 4.7f, -2.9f + yOff);
                            g.DrawLine(spen, 2.9f, -1.4f + yOff, 4.7f, -2.9f + yOff);
                            g.DrawLine(spen, 2.9f, 1.4f + yOff, 4.7f, 2.9f + yOff);
                            g.DrawLine(spen, 2.9f, 4.4f + yOff, 4.7f, 2.9f + yOff);
                        }
                    }
                    if (shuffleOn)
                    {
                        g.FillEllipse(ib, -1.2f, 5.2f, 2.4f, 2.4f);
                    }
                }
                else if (which == 4) // Repeat (Off / Playlist / Track 1)
                {
                    float yOff = repeatOn ? -0.9f : 0f;
                    float spinDeg = sp * 18f - (1f - Gfx.EaseOutCubic(1f - _repeatSpin)) * 180f;

                    // Rotate only the outer repeat arrows cleanly around the loop center
                    GraphicsState rstLoop = g.Save();
                    g.TranslateTransform(0f, yOff);
                    g.RotateTransform(spinDeg);
                    using (Pen rpen = new Pen(fg, 1.35f))
                    {
                        rpen.StartCap = LineCap.Round; rpen.EndCap = LineCap.Round; rpen.LineJoin = LineJoin.Round;
                        // Top loop path (left up -> right)
                        g.DrawLine(rpen, -4.7f, 0.0f, -4.7f, -1.7f);
                        g.DrawArc(rpen, -4.7f, -3.3f, 3.2f, 3.2f, 180f, 90f);
                        g.DrawLine(rpen, -3.1f, -3.3f, 4.2f, -3.3f);
                        g.DrawLine(rpen, 2.7f, -4.8f, 4.5f, -3.3f);
                        g.DrawLine(rpen, 2.7f, -1.8f, 4.5f, -3.3f);

                        // Bottom loop path (right down -> left)
                        g.DrawLine(rpen, 4.7f, 0.0f, 4.7f, 1.7f);
                        g.DrawArc(rpen, 1.5f, 0.1f, 3.2f, 3.2f, 0f, 90f);
                        g.DrawLine(rpen, 3.1f, 3.3f, -4.2f, 3.3f);
                        g.DrawLine(rpen, -2.7f, 1.8f, -4.5f, 3.3f);
                        g.DrawLine(rpen, -2.7f, 4.8f, -4.5f, 3.3f);
                    }
                    g.Restore(rstLoop);

                    if (_extras.RepeatMode == RepeatModeState.Track)
                    {
                        // Upright crisp tiny "1" in center for Repeat Track ("listen on repeat")
                        using (Pen onePen = new Pen(fg, 1.25f))
                        {
                            onePen.StartCap = LineCap.Round; onePen.EndCap = LineCap.Round;
                            g.DrawLine(onePen, 0.3f, -1.6f + yOff, 0.3f, 1.6f + yOff);
                            g.DrawLine(onePen, -0.8f, -0.7f + yOff, 0.3f, -1.6f + yOff);
                        }
                    }
                    if (repeatOn)
                    {
                        g.FillEllipse(ib, -1.2f, 5.2f, 2.4f, 2.4f);
                    }
                }
                else if (which == 5) // Heart / Like
                {
                    using (GraphicsPath hp = new GraphicsPath())
                    {
                        hp.AddBezier(0f, -2.1f, -1.3f, -4.3f, -5.0f, -3.9f, -5.0f, -0.8f);
                        hp.AddBezier(-5.0f, -0.8f, -5.0f, 1.6f, -2.1f, 3.3f, 0f, 4.8f);
                        hp.AddBezier(0f, 4.8f, 2.1f, 3.3f, 5.0f, 1.6f, 5.0f, -0.8f);
                        hp.AddBezier(5.0f, -0.8f, 5.0f, -3.9f, 1.3f, -4.3f, 0f, -2.1f);
                        hp.CloseFigure();

                        if (liked)
                        {
                            g.FillPath(ib, hp);
                        }
                        else
                        {
                            using (Pen hpen = new Pen(fg, 1.4f))
                            {
                                hpen.LineJoin = LineJoin.Round;
                                g.DrawPath(hpen, hp);
                            }
                        }
                    }

                    // Tiny celebratory rose burst ticks when liking
                    if (liked && ripple > 0.01f && ripple < 0.85f)
                    {
                        float bt = Gfx.EaseOutCubic(ripple / 0.85f);
                        int ba = Gfx.Clamp((int)((1f - bt) * 210f * alpha), 0, 255);
                        if (ba > 2)
                        {
                            using (Pen bp = new Pen(Color.FromArgb(ba, heartRose), 1.15f))
                            {
                                bp.StartCap = LineCap.Round; bp.EndCap = LineCap.Round;
                                float r1 = 5.4f + bt * 3.0f;
                                float r2 = r1 + 2.0f * (1f - bt * 0.6f);
                                for (int k = 0; k < 6; k++)
                                {
                                    double ang = (k * 60.0 + 30.0) * Math.PI / 180.0;
                                    float cs = (float)Math.Cos(ang);
                                    float sn = (float)Math.Sin(ang);
                                    g.DrawLine(bp, cs * r1, sn * r1, cs * r2, sn * r2);
                                }
                            }
                        }
                    }
                }
            }
            g.Restore(ist);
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
            float pulse = Math.Max(0f, _volPop) * 8f;
            RectangleF dr = pulse > 0.05f ? Gfx.Inset(r, -pulse) : r;
            using (SolidBrush bg = new SolidBrush(accent)) g.FillEllipse(bg, dr);
            DrawIcon(g, dr, Gfx.ContrastText(accent), _icon);
        }

        private void DrawHorizontalBar(Graphics g, RectangleF track, Color accent)
        {
            _volBarRect = track;
            float vDrag = (_dragMode == OverlayDragMode.VolumeBar) ? 1f : 0f;
            float th = Math.Max(3f, track.Height + _volBarSp * 1.8f);
            RectangleF tr = new RectangleF(track.X, track.Y + (track.Height - th) * 0.5f, track.Width, th);

            if (IsTransparentBg)
            {
                using (GraphicsPath sp = Gfx.RoundRect(new RectangleF(tr.X, tr.Y + 0.8f, tr.Width, tr.Height), th * 0.5f))
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(105, 0, 0, 0)))
                    g.FillPath(sh, sp);
            }
            Color trackBg = IsTransparentBg
                ? Color.FromArgb(Gfx.Clamp((int)(110f + 34f * _volBarHov), 0, 255), 165, 174, 188)
                : Color.FromArgb(Gfx.Clamp((int)(44f + 24f * _volBarHov), 0, 255), 255, 255, 255);
            using (GraphicsPath tp = Gfx.RoundRect(tr, th * 0.5f))
            using (SolidBrush tb = new SolidBrush(trackBg))
            {
                g.FillPath(tb, tp);
            }

            float vol = Gfx.Clamp01(_displayVolume);
            float fw = tr.Width * vol;
            if (fw > 0.5f)
            {
                if (fw < th) fw = th;
                RectangleF fill = new RectangleF(tr.X, tr.Y, fw, th);
                using (GraphicsPath fp = Gfx.RoundRect(fill, th * 0.5f))
                using (SolidBrush fb = new SolidBrush(accent))
                {
                    g.FillPath(fb, fp);
                }

                if (fw >= 8f)
                {
                    float ts = track.Height + 6.5f + _volBarSp * 3.6f + vDrag * 1.4f + Math.Max(0f, _volPop) * 11f;
                    float tx = fill.Right;
                    float ty = fill.Y + fill.Height * 0.5f;
                    if (_volBarHov > 0.02f || _volPop > 0.01f)
                    {
                        int hAlpha = Gfx.Clamp((int)(_volBarHov * 64f + vDrag * 42f + Math.Max(0f, _volPop) * 180f), 0, 255);
                        using (SolidBrush halo = new SolidBrush(Gfx.WithA(accent, hAlpha)))
                        {
                            float hr = ts * 0.5f + 3.2f;
                            g.FillEllipse(halo, tx - hr, ty - hr, hr * 2f, hr * 2f);
                        }
                    }
                    LiquidGlass.DrawThumb(g, new RectangleF(tx - ts * 0.5f, ty - ts * 0.5f, ts, ts), 1f);
                }
            }
        }

        private void DrawAlbumCoverBadge(Graphics g, RectangleF r, double now, bool mediaFlash)
        {
            using (GraphicsPath clip = Gfx.RoundRect(r, 11f))
            {
                GraphicsState st = g.Save();
                g.SetClip(clip);

                // Subtle Ken Burns-style zoom inside the clipped cover on hover
                RectangleF imgR = _coverZoom > 0.005f ? Gfx.Inset(r, -r.Width * 0.035f * _coverZoom) : r;
                if (_cover != null)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    if (_coverTransT < 0.99f && _prevCover != null)
                    {
                        g.DrawImage(_prevCover, imgR);
                        DrawBitmapWithAlpha(g, _cover, imgR, Gfx.EaseOutCubic(_coverTransT));
                    }
                    else g.DrawImage(_cover, imgR);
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
                        g.FillEllipse(sun, imgR.X + imgR.Width * 0.25f, imgR.Y + imgR.Height * 0.22f, imgR.Width * 0.5f, imgR.Height * 0.5f);
                    }
                }

                if (mediaFlash) DrawBadgeMediaOverlay(g, r, now);
                g.Restore(st);

                using (Pen border = new Pen(Color.FromArgb((int)(46 + 26 * _coverZoom), 255, 255, 255), 1f)) g.DrawPath(border, clip);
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
            DrawClippedMarquee(g, text, physFont, color, box, slideOffsetX, ageSec, false);
        }

        private void DrawClippedMarquee(Graphics g, string text, Font physFont, Color color, RectangleF box, float slideOffsetX, double ageSec, bool centerWhenFits)
        {
            if (string.IsNullOrEmpty(text) || color.A <= 2) return;

            float textW = Gfx.MeasureCrispWidth(g, text, physFont, _scale) + 2f;
            bool fits = (textW <= box.Width);
            bool canScroll = (_scrollLongTitles && !fits);

            if (!canScroll && Math.Abs(slideOffsetX) < 0.1f)
            {
                using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
                {
                    sf.FormatFlags |= StringFormatFlags.NoWrap;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    if (centerWhenFits)
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                    }
                    Gfx.DrawCrispText(g, text, physFont, color, box, _scale, sf);
                }
                return;
            }

            float gap = 36f;
            float scrollX = 0f;
            bool scrolling = false;
            if (canScroll)
            {
                _marqueeActive = true;
                const double PauseSec = 1.2;
                const double SpeedPx = 32.0;
                double cycleSec = PauseSec + (textW + gap) / SpeedPx;
                double phase = (ageSec >= 0.0) ? (ageSec % cycleSec) : 0.0;
                if (phase > PauseSec)
                {
                    scrolling = true;
                    scrollX = (float)((phase - PauseSec) * SpeedPx);
                }
            }

            if (!scrolling && Math.Abs(slideOffsetX) < 0.1f)
            {
                // Resting at start of marquee cycle: clean left-aligned clipped text (no "..." flash before scroll!)
                using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
                {
                    sf.FormatFlags |= StringFormatFlags.NoWrap;
                    if (centerWhenFits) sf.LineAlignment = StringAlignment.Center;
                    Gfx.DrawCrispText(g, text, physFont, color, box, _scale, sf);
                }
                return;
            }

            GraphicsState st = g.Save();
            g.ResetTransform();
            RectangleF physBox = new RectangleF(box.X * _scale, box.Y * _scale, box.Width * _scale, box.Height * _scale);
            g.SetClip(physBox);
            g.TextRenderingHint = (!Gfx.TransparentSurfaceText && color.A >= 220 && !scrolling && Math.Abs(slideOffsetX) < 0.1f)
                ? TextRenderingHint.ClearTypeGridFit
                : TextRenderingHint.AntiAliasGridFit;

            float drawX = (box.X + slideOffsetX - scrollX) * _scale;
            float drawY = box.Y * _scale;
            if (centerWhenFits)
            {
                float lh = physFont.GetHeight(g);
                drawY = physBox.Y + Math.Max(0f, (physBox.Height - lh) * 0.5f);
            }
            if (!scrolling && Math.Abs(slideOffsetX) < 0.1f)
            {
                drawX = (float)Math.Round(drawX);
                drawY = (float)Math.Round(drawY);
            }

            if (Gfx.TransparentSurfaceText && color.A > 20 && Gfx.Luma(color) > 0.35f)
            {
                float sx = Math.Max(1f, 0.9f * _scale);
                float sy = Math.Max(1f, 1.15f * _scale);
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(color.A * 0.72f), 0, 210), 0, 0, 0)))
                {
                    g.DrawString(text, physFont, sh, drawX + sx, drawY + sy, StringFormat.GenericTypographic);
                    if (scrolling)
                    {
                        float secondX = drawX + (textW + gap) * _scale;
                        if (secondX < physBox.Right) g.DrawString(text, physFont, sh, secondX + sx, drawY + sy, StringFormat.GenericTypographic);
                    }
                }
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
            float s = (orb.Width / 48f) * (0.72f + 0.28f * Gfx.EaseOutBack(a));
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
                CancelPendingBackdropRefresh();
                if (_backdropTimer != null) { _backdropTimer.Stop(); _backdropTimer.Dispose(); }
                if (_clickThroughHitTimer != null) { _clickThroughHitTimer.Stop(); _clickThroughHitTimer.Dispose(); }
                _pacer.Dispose();
                _dragCache.Dispose();
                for (int i = 0; i < _shadowBuf.Length; i++)
                {
                    if (_shadowBuf[i] != null) { _shadowBuf[i].Dispose(); _shadowBuf[i] = null; }
                }
                if (_dragClipRgn != IntPtr.Zero) { Native.DeleteObject(_dragClipRgn); _dragClipRgn = IntPtr.Zero; }
                _audioMeter.Dispose();
                _surface.Dispose();
                if (_cover != null) _cover.Dispose();
                if (_prevCover != null) _prevCover.Dispose();
                if (_vinylDiscCache != null) _vinylDiscCache.Dispose();
                if (_coverLabelCache != null) _coverLabelCache.Dispose();
                if (_vinylOutLabel != null) _vinylOutLabel.Dispose();
                if (_flapOutCover != null) _flapOutCover.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }
}
