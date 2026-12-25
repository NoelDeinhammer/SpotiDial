using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    /// <summary>
    /// Minimal, premium Fullscreen Now-Playing studio view with 3 stages (Cover, Vinyl, Ambient)
    /// and 3 choosable album artwork backdrops (Album Artwork, Spinning Cover, Atmospheric Blur).
    /// Uses native GDI BitBlt / HALFTONE StretchBlt + pre-cached stage heroes (~2-4 ms/frame),
    /// seamless endless vinyl rotation, 0% idle CPU when paused, and zero idle RAM when closed.
    /// </summary>
    internal sealed class FullscreenForm : Form
    {
        private const int PassiveFps = 60;
        private const int MaxInteractiveFps = 120;

        private readonly Stopwatch _clock;
        private readonly FramePacer _pacer;
        private readonly int _interactiveFps;
        private readonly System.Windows.Forms.Timer _clockPollTimer;
        private readonly AudioReactiveMeter _audioMeter = new AudioReactiveMeter();
        private readonly float[] _liveSpec = new float[AudioReactiveMeter.SpectrumBands];
        private readonly float[] _specDisp = new float[AudioReactiveMeter.SpectrumBands];
        private readonly float[] _specPeak = new float[AudioReactiveMeter.SpectrumBands];
        private readonly float[] _specPeakHold = new float[AudioReactiveMeter.SpectrumBands];

        // Persistent native DIB surfaces for instant <0.3ms BitBlt & ~2ms HALFTONE StretchBlt
        private readonly LayeredSurface _bgSurface = new LayeredSurface();
        private readonly LayeredSurface _frameSurface = new LayeredSurface();
        private readonly LayeredSurface _spinWorkSurface = new LayeredSurface();
        private Bitmap _spinBgSprite;
        private Bitmap _spinScrimOverlay;
        private int _spinWorkW;
        private int _spinWorkH;
        private double _bgSpinAngle;
        private float _bgSpinSpeed;
        private double _lastSpinBlitAngle = -999.0;

        private bool _hasRenderedFrame;
        private Size _bgForSize;
        private Color _bgColorKey = Color.Empty;
        private FullscreenBackgroundMode _bgBuiltMode = (FullscreenBackgroundMode)(-1);
        private int _bgBuiltOpacity = -1;
        private bool _bgDirty = true;

        // Static per-stage hero caches (rebuilt ONLY on cover/track/accent/size change)
        private Bitmap _heroArtCache;
        private int _heroArtCacheSz;
        private Color _heroArtCacheAccent = Color.Empty;
        private bool _heroArtDirty = true;

        private Bitmap _vinylPlatterCache;
        private int _vinylPlatterDiam;
        private Bitmap _vinylLabelCache;
        private int _vinylLabelDiam;
        private Color _vinylLabelAccent = Color.Empty;
        private bool _vinylLabelDirty = true;

        private Bitmap _ambientCardCache;
        private string _ambientCardKey;
        private float _ambientCardScale = -1f;
        private Color _ambientCardAccent = Color.Empty;
        private bool _ambientCardDirty = true;

        // Track & playback state
        private TrackInfo _track;
        private TrackTimeline _timeline;
        private PlaybackExtrasState _extras;
        private readonly HashSet<string> _likedTracks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int _shuffleReqGen;
        private double _shuffleHoldUntilMs;
        private int _likeReqGen;
        private double _likeHoldUntilMs;
        private double _extrasFollowUpDueMs;
        private bool _volFound = true;
        private float _targetVol = 0.65f;
        private float _dispVol = 0.65f;
        private bool _muted;
        private float _muteBlend;
        private bool _useCoverColor = true;
        private Color _fixedAccent = AppSettings.DefaultAccent;
        private bool _hasCoverColor;
        private Color _coverColor = AppSettings.DefaultAccent;
        private Color _shownAccent = AppSettings.DefaultAccent;
        private int _audioSensitivityPct = 150;
        private FullscreenStage _stage = FullscreenStage.Cover;
        private FullscreenBackgroundMode _bgMode = FullscreenBackgroundMode.Atmospheric;
        private int _bgOpacityPct = 70;
        private float _stagePillPos;

        // Cover art state
        private Bitmap _cover;
        private float _trackSlideT = 1f;
        private int _trackDir = 1;

        // Opening / closing & chrome idle fade
        private float _openAnim;
        private bool _closing;
        private bool _isIdleSession;
        private Point _idleAnchorScreen;
        private uint _idleTriggerInputTick;
        private double _idleArmAtMs;
        private double _lastAppliedOpacity = -1.0;
        private float _chromeAlpha = 1f;
        private double _lastMouseMoveMs;
        private Point _lastMouseScreen;
        private double _lastTickMs;
        private double _lastTimelinePollMs;
        private double _lastExtrasPollMs;
        private string _lastClockMinute = "";

        // Vinyl animation state (seamless continuous 360-degree periodic rotation)
        private double _vinylAngle;
        private float _vinylSpeed;
        private float _armPos;
        private float _armLift;
        private float _vinylSwapT = 1f;
        private int _vinylSwapDir = 1;
        private Bitmap _vinylOutLabel;
        private Color _vinylOutAccent = AppSettings.DefaultAccent;
        private double _vinylOutAngle;

        // Ambient silk waveform state (240 smooth polyline samples -> zero visible segments)
        private float _waveFlowPhase;
        private float _waveFlowSpeed = 1.4f;
        private float _waveDispAmp = 0.08f;
        private float _waveEchoAmp = 0.04f;
        private float _waveRipple;
        private readonly PointF[] _waveBuf = new PointF[240];
        private readonly PointF[] _wavePoly = new PointF[242];

        // Interactive rects & drag state
        private readonly RectangleF[] _stageBtnRects = new RectangleF[3];
        private RectangleF _exitBtnRect;
        private RectangleF _seekTrackRect;
        private RectangleF _seekHitRect;
        private RectangleF _volTrackRect;
        private RectangleF _volHitRect;
        private RectangleF _muteBtnRect;
        private readonly RectangleF[] _ctrlRects = new RectangleF[6]; // 0=Prev,1=Play,2=Next,3=Shuffle,4=Repeat,5=Like

        // Spring micro-animations for interactive controls
        private readonly float[] _ctrlHov = new float[6];
        private readonly float[] _ctrlSp = new float[6];
        private readonly float[] _ctrlSpVel = new float[6];
        private readonly float[] _ctrlPress = new float[6];
        private readonly float[] _ctrlKick = new float[6];
        private readonly float[] _ctrlRipple = new float[6];
        private float _heartPop;
        private float _heartPopVel;
        private float _smartSparklePop;
        private float _smartSparklePopVel;
        private float _seekHov;
        private float _volHov;
        private float _muteHov;
        private float _exitHov;
        private readonly float[] _stageHov = new float[3];

        private bool _draggingSeek;
        private float _dragSeekFrac;
        private bool _draggingVol;
        private bool _seekHovering;
        private float _seekHoverFrac;
        private int _hoveredCtrl = -1;
        private int _pressedCtrl = -1;
        private int _hoveredStage = -1;
        private bool _muteHovering;
        private bool _volHovering;
        private bool _exitHovering;

        // Cached fonts rebuilt on font-family or scale change
        private AppFont _fontsForFamily = (AppFont)(-1);
        private float _fontsForScale = -1f;
        private Font _fTitleLg;
        private Font _fArtist;
        private Font _fArtistSm;
        private Font _fBadge;
        private Font _fPill;
        private Font _fTime;
        private Font _fVol;
        private Font _fClock;
        private Font _fDate;

        public event Action<ActionKind> MediaActionClicked;
        public event Action<float> VolumeDragChanged;
        public event Action<float> VolumeDragCommitted;
        public event Action MuteToggleRequested;
        public event Action<double> SeekRequested;
        public event Action<FullscreenStage> StageChanged;
        public event Action<Point> ContextMenuRequested;
        public event Action<string, bool> LikeStateChanged;
        public event Action<ShuffleModeState> ShuffleStateChanged;
        public event Action ExitRequested;

        public FullscreenStage Stage { get { return _stage; } }
        public FullscreenBackgroundMode BackgroundMode { get { return _bgMode; } }
        public bool IsFullscreenOpen { get { return Visible && !_closing; } }

        public FullscreenForm()
        {
            Text = "Audial Fullscreen";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            BackColor = Color.FromArgb(10, 11, 14);
            DoubleBuffered = false;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.Opaque |
                ControlStyles.ResizeRedraw,
                true);

            _clock = Stopwatch.StartNew();
            _lastTickMs = _clock.Elapsed.TotalMilliseconds;
            _lastMouseMoveMs = _lastTickMs;
            _stagePillPos = (float)_stage;

            int hz = Native.GetPrimaryRefreshRateHz();
            _interactiveFps = Math.Max(60, Math.Min(MaxInteractiveFps, hz));
            _pacer = new FramePacer(this, _interactiveFps, OnFrameTick);
            _pacer.SetTargetFps(PassiveFps);

            _clockPollTimer = new System.Windows.Forms.Timer();
            _clockPollTimer.Interval = 900;
            _clockPollTimer.Tick += OnClockPollTick;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.TrySetCaptureExcluded(Handle, false);
        }

        public void ApplySettings(Color accent, bool useCoverColor, int audioSensitivityPct, FullscreenStage stage, FullscreenBackgroundMode bgMode, int bgOpacityPct)
        {
            _fixedAccent = accent;
            _useCoverColor = useCoverColor;
            _audioSensitivityPct = Gfx.Clamp(audioSensitivityPct, 50, 300);
            _audioMeter.Sensitivity = _audioSensitivityPct / 100f;
            int clampedOp = Gfx.Clamp(bgOpacityPct, 15, 100);
            bool bgChanged = (_bgMode != bgMode) || (_bgOpacityPct != clampedOp);
            _bgMode = bgMode;
            _bgOpacityPct = clampedOp;

            if (_stage != stage)
            {
                _stage = stage;
                _stagePillPos = (float)stage;
            }
            if (bgChanged) _bgDirty = true;

            if (Visible)
            {
                RebuildFontsIfNeeded();
                Color tgt = TargetAccent();
                if (_bgColorKey.ToArgb() != tgt.ToArgb())
                {
                    _bgDirty = true;
                    _heroArtDirty = true;
                    _vinylLabelDirty = true;
                    _ambientCardDirty = true;
                }
                SyncAudioMeterState();
                RenderAndPresent();
                EnsureLoop(true);
            }
        }

        public void SetStage(FullscreenStage stage, bool notify)
        {
            if (_stage == stage) return;
            _stage = stage;
            SyncAudioMeterState();
            if (notify)
            {
                Action<FullscreenStage> h = StageChanged;
                if (h != null) h(stage);
            }
            EnsureLoop(true);
        }

        public void OpenOnScreen(Screen targetScreen, TrackInfo track, Bitmap coverCopy, bool hasCoverColor, Color coverColor, SpotifyAudioState volState)
        {
            OpenOnScreenInternal(targetScreen, track, coverCopy, hasCoverColor, coverColor, volState, false);
        }

        public void OpenIdleOnScreen(Screen targetScreen, TrackInfo track, Bitmap coverCopy, bool hasCoverColor, Color coverColor, SpotifyAudioState volState)
        {
            OpenOnScreenInternal(targetScreen, track, coverCopy, hasCoverColor, coverColor, volState, true);
        }

        private void ApplyWindowOpacity(double op)
        {
            if (op < 0.0) op = 0.0;
            else if (op > 1.0) op = 1.0;
            if (Math.Abs(op - _lastAppliedOpacity) > 0.004 || (op == 1.0 && _lastAppliedOpacity != 1.0) || (op == 0.0 && _lastAppliedOpacity != 0.0))
            {
                _lastAppliedOpacity = op;
                try { Opacity = op; } catch { }
            }
        }

        private void OpenOnScreenInternal(Screen targetScreen, TrackInfo track, Bitmap coverCopy, bool hasCoverColor, Color coverColor, SpotifyAudioState volState, bool isIdleMode)
        {
            Screen scr = targetScreen ?? Screen.PrimaryScreen;
            Rectangle bounds = scr.Bounds;

            _closing = false;
            _isIdleSession = isIdleMode;
            _openAnim = 0f;
            _chromeAlpha = isIdleMode ? 0.16f : 1f;
            _lastMouseMoveMs = _clock.Elapsed.TotalMilliseconds;
            _lastMouseScreen = Cursor.Position;
            _idleAnchorScreen = _lastMouseScreen;
            Native.TryGetLastInputTick(out _idleTriggerInputTick);
            _idleArmAtMs = _lastMouseMoveMs + 550.0;
            _lastTickMs = _lastMouseMoveMs;
            _draggingSeek = false;
            _draggingVol = false;
            _hoveredCtrl = -1;
            _pressedCtrl = -1;
            _hoveredStage = -1;
            _exitHovering = false;
            _muteHovering = false;
            _volHovering = false;
            _seekHovering = false;
            _hasRenderedFrame = false;
            Cursor = Cursors.Default;

            _track = track;
            _hasCoverColor = hasCoverColor;
            _coverColor = coverColor;
            _shownAccent = TargetAccent();

            _volFound = volState.Found;
            if (volState.Found)
            {
                _targetVol = Gfx.Clamp01(volState.Volume);
                _dispVol = _targetVol;
                _muted = volState.Muted;
                _muteBlend = _muted ? 1f : 0f;
            }

            if (_track.HasTrack && _track.IsPlaying)
            {
                _armPos = 1f;
                _vinylSpeed = 1f;
                _bgSpinSpeed = 1f;
            }
            else
            {
                _armPos = 0f;
                _vinylSpeed = 0f;
                _bgSpinSpeed = 0f;
            }
            _vinylSwapT = 1f;
            _trackSlideT = 1f;

            SetCoverInternal(coverCopy);

            Bounds = bounds;
            RebuildFontsIfNeeded();
            MarkAllHeroCachesDirty();
            _bgDirty = true;

            PollTimelineNow();
            PollExtrasNow();

            // Pre-render first frame while completely transparent so there is zero black pop/flash!
            ApplyWindowOpacity(0.0);
            if (!Visible) Show();
            if (!isIdleMode)
            {
                Native.SetForegroundWindow(Handle);
                Activate();
            }
            BringToFront();

            SyncAudioMeterState();
            _clockPollTimer.Start();
            RenderAndPresent();
            EnsureLoop(true);
        }

        public void CloseFullscreen()
        {
            if (!Visible || _closing) return;
            _closing = true;
            _draggingSeek = false;
            _draggingVol = false;
            Capture = false;
            _audioMeter.SetActive(false);
            EnsureLoop(true);
        }

        public void CloseImmediately()
        {
            _closing = false;
            _pacer.Stop();
            _clockPollTimer.Stop();
            _audioMeter.SetActive(false);
            if (Visible) Hide();
            ReleaseIdleBitmaps();
        }

        public void UpdateTrack(TrackInfo info, int direction)
        {
            bool changed = !string.Equals(_track.RawTitle, info.RawTitle, StringComparison.Ordinal) ||
                           (_track.HasTrack != info.HasTrack);

            if (changed && _track.HasTrack && info.HasTrack)
            {
                _trackDir = direction < 0 ? -1 : 1;
                _trackSlideT = 0f;

                if (_vinylOutLabel != null) { _vinylOutLabel.Dispose(); _vinylOutLabel = null; }
                if (_vinylLabelCache != null)
                {
                    try { _vinylOutLabel = (Bitmap)_vinylLabelCache.Clone(); } catch { }
                }
                _vinylOutAccent = TargetAccent();
                _vinylOutAngle = _vinylAngle;
                _vinylSwapDir = _trackDir;
                _vinylSwapT = 0f;

                _timeline = new TrackTimeline();
            }

            _track = info;
            if (changed)
            {
                _ambientCardDirty = true;
                _likeHoldUntilMs = 0;
            }

            if (Visible)
            {
                if (changed)
                {
                    PollTimelineNow();
                    PollExtrasNow();
                    _extrasFollowUpDueMs = _clock.Elapsed.TotalMilliseconds + 420.0;
                }
                SyncAudioMeterState();
                EnsureLoop(true);
            }
        }

        public void UpdateAlbumArt(Bitmap coverCopy, bool hasColor, Color dominantColor)
        {
            _hasCoverColor = hasColor;
            _coverColor = dominantColor;
            SetCoverInternal(coverCopy);
            MarkAllHeroCachesDirty();
            _bgDirty = true;
            if (Visible) EnsureLoop(true);
        }

        public void UpdateLiveVolume(SpotifyAudioState st)
        {
            _volFound = st.Found;
            if (st.Found)
            {
                if (!_draggingVol) _targetVol = Gfx.Clamp01(st.Volume);
                _muted = st.Muted;
            }
            if (Visible) EnsureLoop(true);
        }

        internal void RenderSnapshotTo(Bitmap targetBmp)
        {
            if (targetBmp == null) return;
            _openAnim = 1f;
            _closing = false;
            _chromeAlpha = 1f;
            _shownAccent = TargetAccent();
            _dispVol = _targetVol;
            _muteBlend = _muted ? 1f : 0f;
            _stagePillPos = (float)_stage;

            int w = targetBmp.Width;
            int h = targetBmp.Height;
            if (ClientSize.Width != w || ClientSize.Height != h)
            {
                Size = new Size(w, h);
                _bgDirty = true;
                MarkAllHeroCachesDirty();
            }

            RenderIntoSurface(w, h);
            using (Graphics g = Graphics.FromImage(targetBmp))
            {
                IntPtr dstHdc = g.GetHdc();
                try
                {
                    Native.BitBlt(dstHdc, 0, 0, w, h, _frameSurface.MemDc, 0, 0, Native.SRCCOPY);
                }
                finally
                {
                    g.ReleaseHdc(dstHdc);
                }
            }
        }

        internal void SetTestAudioState(float[] spectrum, float waveAmp, float wavePhase, double posSec, double durSec, ShuffleModeState shuffle, RepeatModeState repeat, bool liked)
        {
            if (spectrum != null)
            {
                int n = Math.Min(spectrum.Length, _specDisp.Length);
                for (int i = 0; i < n; i++)
                {
                    _specDisp[i] = Gfx.Clamp01(spectrum[i]);
                    _specPeak[i] = Math.Min(1f, _specDisp[i] + 0.08f);
                }
            }
            _waveDispAmp = Gfx.Clamp01(waveAmp);
            _waveEchoAmp = _waveDispAmp * 0.65f;
            _waveFlowPhase = wavePhase;
            _timeline.HasTimeline = durSec > 1.0;
            _timeline.PositionSec = posSec;
            _timeline.DurationSec = durSec;
            _timeline.LastUpdatedUtc = DateTime.UtcNow;
            _extras.HasSession = true;
            _extras.ShuffleMode = shuffle;
            _extras.ShuffleActive = (shuffle != ShuffleModeState.Off);
            _extras.RepeatMode = repeat;
            if (_track.HasTrack)
            {
                string key = CurrentTrackLikeKey();
                if (liked) _likedTracks.Add(key);
                else _likedTracks.Remove(key);
            }
        }

        public void SyncExtras(ShuffleModeState shuffle, RepeatModeState repeat, bool liked)
        {
            _extras.ShuffleMode = shuffle;
            _extras.ShuffleActive = (shuffle != ShuffleModeState.Off);
            _extras.RepeatMode = repeat;
            if (_track.HasTrack)
            {
                string key = CurrentTrackLikeKey();
                if (liked) _likedTracks.Add(key);
                else _likedTracks.Remove(key);
            }
            if (Visible && !_pacer.IsRunning) RenderAndPresent();
        }

        public void SyncLikedState(string trackKey, bool liked)
        {
            if (string.IsNullOrEmpty(trackKey)) return;
            bool changed = liked ? _likedTracks.Add(trackKey) : _likedTracks.Remove(trackKey);
            if (changed && Visible)
            {
                if (!_pacer.IsRunning) RenderAndPresent();
                else EnsureLoop(true);
            }
        }

        public void SyncShuffleState(ShuffleModeState mode)
        {
            bool changed = (_extras.ShuffleMode != mode || _extras.ShuffleActive != (mode != ShuffleModeState.Off));
            _extras.ShuffleMode = mode;
            _extras.ShuffleActive = (mode != ShuffleModeState.Off);
            if (changed && Visible)
            {
                if (!_pacer.IsRunning) RenderAndPresent();
                else EnsureLoop(true);
            }
        }

        private Color TargetAccent()
        {
            if (_useCoverColor && _hasCoverColor) return _coverColor;
            return _fixedAccent;
        }

        private string CurrentTrackLikeKey()
        {
            if (!string.IsNullOrEmpty(_track.RawTitle)) return _track.RawTitle;
            return (_track.Artist ?? "") + " - " + (_track.Title ?? "");
        }

        private void SetCoverInternal(Bitmap coverCopy)
        {
            if (_cover != null) _cover.Dispose();
            _cover = coverCopy;
        }

        private void MarkAllHeroCachesDirty()
        {
            _heroArtDirty = true;
            _vinylLabelDirty = true;
            _ambientCardDirty = true;
        }

        private void ReleaseHeroCaches()
        {
            if (_heroArtCache != null) { _heroArtCache.Dispose(); _heroArtCache = null; }
            if (_vinylPlatterCache != null) { _vinylPlatterCache.Dispose(); _vinylPlatterCache = null; }
            if (_vinylLabelCache != null) { _vinylLabelCache.Dispose(); _vinylLabelCache = null; }
            if (_ambientCardCache != null) { _ambientCardCache.Dispose(); _ambientCardCache = null; }
            if (_spinBgSprite != null) { _spinBgSprite.Dispose(); _spinBgSprite = null; }
            if (_spinScrimOverlay != null) { _spinScrimOverlay.Dispose(); _spinScrimOverlay = null; }
            _heroArtCacheSz = 0;
            _vinylPlatterDiam = 0;
            _vinylLabelDiam = 0;
            _ambientCardScale = -1f;
            _spinWorkW = 0;
            _spinWorkH = 0;
            MarkAllHeroCachesDirty();
        }

        private void ReleaseIdleBitmaps()
        {
            _hasRenderedFrame = false;
            _bgSurface.Release();
            _frameSurface.Release();
            _spinWorkSurface.Release();
            ReleaseHeroCaches();
            if (_cover != null) { _cover.Dispose(); _cover = null; }
            if (_vinylOutLabel != null) { _vinylOutLabel.Dispose(); _vinylOutLabel = null; }
            _bgForSize = Size.Empty;
            _bgDirty = true;
            _lastSpinBlitAngle = -999.0;
        }

        private void SyncAudioMeterState()
        {
            bool needAudio = Visible && !_closing && _track.HasTrack && _track.IsPlaying &&
                             (_stage == FullscreenStage.Cover || _stage == FullscreenStage.Ambient);
            _audioMeter.SetActive(needAudio);
        }

        private static bool IsPortrait(int w, int h)
        {
            return h > w || (w < h * 1.12f);
        }

        private float UiScale(int w, int h)
        {
            if (IsPortrait(w, h))
            {
                // Reference a 760x1280 portrait canvas so vertical monitors (1080x1920, 1440x2560, etc.)
                // stay bold, readable, and properly proportioned instead of shrinking to landscape width.
                float psx = w / 760f;
                float psy = h / 1280f;
                float ps = Math.Min(psx, psy);
                return Math.Max(0.85f, Math.Min(2.2f, ps));
            }
            float sx = w / 1280f;
            float sy = h / 720f;
            float s = Math.Min(sx, sy);
            return Math.Max(0.72f, Math.Min(2.2f, s));
        }

        private void RebuildFontsIfNeeded()
        {
            int w = Math.Max(320, ClientSize.Width);
            int h = Math.Max(200, ClientSize.Height);
            float sc = UiScale(w, h);
            if (_fTitleLg != null && _fontsForFamily == Gfx.ActiveFont && Math.Abs(_fontsForScale - sc) < 0.02f)
                return;

            DisposeFonts();
            _fontsForFamily = Gfx.ActiveFont;
            _fontsForScale = sc;
            _ambientCardDirty = true;

            float wideAdj = (Gfx.ActiveFont == AppFont.Unbounded) ? 0.84f : 1.0f;

            _fTitleLg = Gfx.UiFontBold(42f * wideAdj, sc);
            _fArtist = Gfx.UiFont(20f * wideAdj, false, false, sc);
            _fArtistSm = Gfx.UiFont(17f * wideAdj, false, false, sc);
            _fBadge = Gfx.UiFontBold(11f, sc);
            _fPill = Gfx.UiFont(13f, true, false, sc);
            _fTime = Gfx.UiFont(13f, true, false, sc);
            _fVol = Gfx.UiFont(13f, true, false, sc);
            _fClock = Gfx.UiFontBold(112f * wideAdj, sc);
            _fDate = Gfx.UiFont(18f * wideAdj, false, false, sc);
        }

        private void DisposeFonts()
        {
            if (_fTitleLg != null) { _fTitleLg.Dispose(); _fTitleLg = null; }
            if (_fArtist != null) { _fArtist.Dispose(); _fArtist = null; }
            if (_fArtistSm != null) { _fArtistSm.Dispose(); _fArtistSm = null; }
            if (_fBadge != null) { _fBadge.Dispose(); _fBadge = null; }
            if (_fPill != null) { _fPill.Dispose(); _fPill = null; }
            if (_fTime != null) { _fTime.Dispose(); _fTime = null; }
            if (_fVol != null) { _fVol.Dispose(); _fVol = null; }
            if (_fClock != null) { _fClock.Dispose(); _fClock = null; }
            if (_fDate != null) { _fDate.Dispose(); _fDate = null; }
        }

        #region 3 Choosable Album Artwork Backdrops (Artwork | Spinning | Atmospheric)

        private void EnsureBackdropBuilt(int w, int h)
        {
            Color accent = TargetAccent();
            if (!_bgDirty && _bgForSize.Width == w && _bgForSize.Height == h &&
                _bgColorKey.ToArgb() == accent.ToArgb() &&
                _bgBuiltMode == _bgMode && _bgBuiltOpacity == _bgOpacityPct &&
                ((_bgMode == FullscreenBackgroundMode.Spinning && _spinBgSprite != null && _spinScrimOverlay != null) ||
                 (_bgMode != FullscreenBackgroundMode.Spinning && _bgSurface.Width == w && _bgSurface.Height == h)))
                return;

            float intensity = Gfx.Clamp(_bgOpacityPct, 15, 100) / 100f;

            if (_bgMode == FullscreenBackgroundMode.Spinning)
            {
                BuildSpinningBackdropAssets(w, h, accent, intensity);
            }
            else if (_bgMode == FullscreenBackgroundMode.Artwork)
            {
                BuildDirectArtworkBackdrop(w, h, accent, intensity);
            }
            else
            {
                BuildAtmosphericBlurBackdrop(w, h, accent, intensity);
            }

            _bgForSize = new Size(w, h);
            _bgColorKey = accent;
            _bgBuiltMode = _bgMode;
            _bgBuiltOpacity = _bgOpacityPct;
            _bgDirty = false;
        }

        /// <summary>Mode 1: Current album artwork directly as the backdrop (with clean readability scrim).</summary>
        private void BuildDirectArtworkBackdrop(int w, int h, Color accent, float intensity)
        {
            Bitmap bgBmp = _bgSurface.BeginDraw(w, h);
            using (Graphics g = Graphics.FromImage(bgBmp))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.FromArgb(255, 8, 9, 13));
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                if (_cover != null)
                {
                    float exposure = 0.24f + 0.56f * intensity;
                    DrawAspectFillWithExposure(g, _cover, new Rectangle(0, 0, w, h), exposure, InterpolationMode.HighQualityBicubic);
                }
                else
                {
                    DrawFallbackAccentOrbs(g, w, h, accent, intensity);
                }

                DrawReadabilityScrimAndVignette(g, w, h, 0.72f + 0.28f * (1f - intensity));
            }
        }

        /// <summary>Mode 2: Subtly spinning blurred album artwork sprite + scrim cached into _bgSurface (~36Hz) + 0.25ms BitBlt.</summary>
        private void BuildSpinningBackdropAssets(int w, int h, Color accent, float intensity)
        {
            int sw, sh;
            if (h > w)
            {
                sh = 240;
                sw = Math.Max(110, (int)Math.Round(sh * (w / (double)Math.Max(1, h))));
            }
            else
            {
                sw = 240;
                sh = Math.Max(120, (int)Math.Round(sw * (h / (double)Math.Max(1, w))));
            }
            _spinWorkW = sw;
            _spinWorkH = sh;
            _lastSpinBlitAngle = -999.0;

            if (_spinBgSprite != null) { _spinBgSprite.Dispose(); _spinBgSprite = null; }
            if (_spinScrimOverlay != null) { _spinScrimOverlay.Dispose(); _spinScrimOverlay = null; }

            // Oversized soft-blurred square sprite (280x280) with subtle organic exposure
            int sprSz = 280;
            Bitmap spr = new Bitmap(sprSz, sprSz, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(spr))
            {
                g.Clear(Color.FromArgb(255, 10, 11, 15));
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;

                if (_cover != null)
                {
                    // Lush 2-pass blur so rotating artwork looks dreamy & smooth with zero pixelation
                    using (Bitmap p1 = new Bitmap(44, 44, PixelFormat.Format32bppPArgb))
                    using (Bitmap p2 = new Bitmap(22, 22, PixelFormat.Format32bppPArgb))
                    {
                        using (Graphics g1 = Graphics.FromImage(p1))
                        {
                            g1.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            DrawAspectFillSquare(g1, _cover, 44);
                        }
                        using (Graphics g2 = Graphics.FromImage(p2))
                        {
                            g2.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g2.DrawImage(p1, 0, 0, 22, 22);
                        }
                        float exp = 0.28f + 0.50f * intensity;
                        using (ImageAttributes ia = CreateExposureAttributes(exp, 1f))
                        {
                            g.DrawImage(p2, new Rectangle(0, 0, sprSz, sprSz), 0, 0, 22, 22, GraphicsUnit.Pixel, ia);
                        }
                    }
                }
                else
                {
                    // Rich asymmetric accent nebula so Spinning mode still breathes smoothly if no cover is loaded
                    using (GraphicsPath gp = new GraphicsPath())
                    {
                        gp.AddEllipse(-20, -20, 220, 220);
                        using (PathGradientBrush pgb = new PathGradientBrush(gp))
                        {
                            pgb.CenterColor = Color.FromArgb((int)(110 * intensity), accent.R, accent.G, accent.B);
                            pgb.SurroundColors = new Color[] { Color.FromArgb(0, accent.R, accent.G, accent.B) };
                            g.FillPath(pgb, gp);
                        }
                    }
                    using (GraphicsPath gp2 = new GraphicsPath())
                    {
                        gp2.AddEllipse(80, 90, 210, 210);
                        using (PathGradientBrush pgb2 = new PathGradientBrush(gp2))
                        {
                            Color alt = Gfx.Lighten(accent, 0.28f);
                            pgb2.CenterColor = Color.FromArgb((int)(80 * intensity), alt.R, alt.G, alt.B);
                            pgb2.SurroundColors = new Color[] { Color.FromArgb(0, alt.R, alt.G, alt.B) };
                            g.FillPath(pgb2, gp2);
                        }
                    }
                }
            }
            _spinBgSprite = spr;

            // Pre-bake dark readability scrim + seamless vignette overlay ONCE at compact work resolution
            Bitmap scrim = new Bitmap(sw, sh, PixelFormat.Format32bppPArgb);
            using (Graphics sg = Graphics.FromImage(scrim))
            {
                sg.Clear(Color.Transparent);
                sg.SmoothingMode = SmoothingMode.AntiAlias;
                DrawReadabilityScrimAndVignette(sg, sw, sh, 0.85f);
            }
            _spinScrimOverlay = scrim;
        }

        /// <summary>Mode 3: Partially transparent artwork with strong lush multi-pass blur & soft atmospheric glow.</summary>
        private void BuildAtmosphericBlurBackdrop(int w, int h, Color accent, float intensity)
        {
            int bw, bh;
            if (h > w)
            {
                bh = 384;
                bw = Math.Max(160, (int)Math.Round(bh * (w / (double)Math.Max(1, h))));
            }
            else
            {
                bw = 384;
                bh = Math.Max(160, (int)Math.Round(bw * (h / (double)Math.Max(1, w))));
            }

            using (Bitmap small = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.Clear(Color.FromArgb(255, 9, 10, 14));

                    if (_cover != null)
                    {
                        // Strong 3-stage gaussian-like blur (48px -> 18px -> 10px -> 384px) at partial transparency
                        int s1W = 48, s1H = Math.Max(22, (int)Math.Round(48.0 * bh / bw));
                        int s2W = 18, s2H = Math.Max(10, (int)Math.Round(18.0 * bh / bw));
                        int s3W = 11, s3H = Math.Max(6, (int)Math.Round(11.0 * bh / bw));
                        using (Bitmap p1 = new Bitmap(s1W, s1H, PixelFormat.Format32bppPArgb))
                        using (Bitmap p2 = new Bitmap(s2W, s2H, PixelFormat.Format32bppPArgb))
                        using (Bitmap p3 = new Bitmap(s3W, s3H, PixelFormat.Format32bppPArgb))
                        {
                            using (Graphics g1 = Graphics.FromImage(p1))
                            {
                                g1.InterpolationMode = InterpolationMode.HighQualityBilinear;
                                DrawAspectFillWithExposure(g1, _cover, new Rectangle(0, 0, s1W, s1H), 1f, InterpolationMode.HighQualityBilinear);
                            }
                            using (Graphics g2 = Graphics.FromImage(p2))
                            {
                                g2.InterpolationMode = InterpolationMode.HighQualityBilinear;
                                g2.DrawImage(p1, 0, 0, s2W, s2H);
                            }
                            using (Graphics g3 = Graphics.FromImage(p3))
                            {
                                g3.InterpolationMode = InterpolationMode.HighQualityBilinear;
                                g3.DrawImage(p2, 0, 0, s3W, s3H);
                            }

                            float exp = 0.26f + 0.44f * intensity;
                            float alpha = 0.55f + 0.40f * intensity;
                            using (ImageAttributes ia = CreateExposureAttributes(exp, alpha))
                            {
                                g.DrawImage(p3, new Rectangle(0, 0, bw, bh), 0, 0, s3W, s3H, GraphicsUnit.Pixel, ia);
                            }
                        }
                    }

                    DrawFallbackAccentOrbs(g, bw, bh, accent, _cover != null ? (intensity * 0.65f) : intensity);
                    DrawReadabilityScrimAndVignette(g, bw, bh, 0.92f);
                }

                Bitmap bgBmp = _bgSurface.BeginDraw(w, h);
                using (Graphics bgG = Graphics.FromImage(bgBmp))
                {
                    bgG.CompositingMode = CompositingMode.SourceCopy;
                    bgG.InterpolationMode = InterpolationMode.Bilinear;
                    bgG.PixelOffsetMode = PixelOffsetMode.Half;
                    bgG.DrawImage(small, new Rectangle(0, 0, w, h));
                }
            }
        }

        private void BlitSpinningBackdropToFrame(int w, int h, bool skipRefresh)
        {
            if (_spinBgSprite == null || _spinScrimOverlay == null || _spinWorkW <= 0 || _spinWorkH <= 0)
            {
                EnsureBackdropBuilt(w, h);
            }

            double diff = Math.Abs(_bgSpinAngle - _lastSpinBlitAngle);
            if (diff > 180.0) diff = 360.0 - diff;
            bool hasCache = (_bgSurface.Width == w && _bgSurface.Height == h && _lastSpinBlitAngle > -100.0);
            bool needRefresh = !hasCache || (!skipRefresh && diff >= 0.16);

            if (needRefresh)
            {
                int sw = _spinWorkW;
                int sh = _spinWorkH;
                Bitmap workBmp = _spinWorkSurface.BeginDraw(sw, sh);

                // Diagonal oversized square covers 100% of corners at ALL rotation angles (0..360 seamless!)
                float diag = (float)Math.Ceiling(Math.Sqrt(sw * sw + sh * sh)) + 8f;
                float halfDiag = diag * 0.5f;

                using (Graphics g = Graphics.FromImage(workBmp))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.FromArgb(255, 9, 10, 14));
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.InterpolationMode = InterpolationMode.Low;
                    g.PixelOffsetMode = PixelOffsetMode.Half;

                    GraphicsState st = g.Save();
                    g.TranslateTransform(sw * 0.5f, sh * 0.5f);
                    g.RotateTransform((float)_bgSpinAngle);
                    g.DrawImage(_spinBgSprite, -halfDiag, -halfDiag, diag, diag);
                    g.Restore(st);

                    g.DrawImageUnscaled(_spinScrimOverlay, 0, 0);
                }

                // Cache HALFTONE upscaled frame in _bgSurface (~36Hz for smooth 5.8 deg/s rotation)
                _bgSurface.BeginDraw(w, h);
                Native.SetStretchBltMode(_bgSurface.MemDc, Native.STRETCH_HALFTONE);
                Native.SetBrushOrgEx(_bgSurface.MemDc, 0, 0, IntPtr.Zero);
                Native.StretchBlt(_bgSurface.MemDc, 0, 0, w, h, _spinWorkSurface.MemDc, 0, 0, sw, sh, Native.SRCCOPY);
                _lastSpinBlitAngle = _bgSpinAngle;
            }

            // Instant 0.25ms BitBlt on every frame (120 FPS interactive hover/drag even in Spinning mode!)
            Native.BitBlt(_frameSurface.MemDc, 0, 0, w, h, _bgSurface.MemDc, 0, 0, Native.SRCCOPY);
        }

        private static ImageAttributes CreateExposureAttributes(float exposure, float alpha)
        {
            ImageAttributes ia = new ImageAttributes();
            ColorMatrix cm = new ColorMatrix(new float[][]
            {
                new float[] { exposure, 0f, 0f, 0f, 0f },
                new float[] { 0f, exposure, 0f, 0f, 0f },
                new float[] { 0f, 0f, exposure, 0f, 0f },
                new float[] { 0f, 0f, 0f, alpha, 0f },
                new float[] { 0f, 0f, 0f, 0f, 1f }
            });
            ia.SetColorMatrix(cm);
            ia.SetWrapMode(WrapMode.TileFlipXY);
            return ia;
        }

        private static void DrawAspectFillSquare(Graphics g, Bitmap bmp, int sideDst)
        {
            int side = Math.Min(bmp.Width, bmp.Height);
            int sx = (bmp.Width - side) / 2;
            int sy = (bmp.Height - side) / 2;
            g.DrawImage(bmp, new Rectangle(0, 0, sideDst, sideDst), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
        }

        private static void DrawAspectFillWithExposure(Graphics g, Bitmap bmp, Rectangle dst, float exposure, InterpolationMode interp)
        {
            InterpolationMode old = g.InterpolationMode;
            g.InterpolationMode = interp;
            float imgAsp = bmp.Width / (float)Math.Max(1, bmp.Height);
            float dstAsp = dst.Width / (float)Math.Max(1, dst.Height);
            RectangleF src;
            if (imgAsp > dstAsp)
            {
                float sw = bmp.Height * dstAsp;
                src = new RectangleF((bmp.Width - sw) * 0.5f, 0f, sw, bmp.Height);
            }
            else
            {
                float sh = bmp.Width / dstAsp;
                src = new RectangleF(0f, (bmp.Height - sh) * 0.5f, bmp.Width, sh);
            }
            if (exposure >= 0.995f)
            {
                g.DrawImage(bmp, dst, src, GraphicsUnit.Pixel);
            }
            else
            {
                using (ImageAttributes ia = CreateExposureAttributes(exposure, 1f))
                {
                    g.DrawImage(bmp,
                        new PointF[] { new PointF(dst.X, dst.Y), new PointF(dst.Right, dst.Y), new PointF(dst.X, dst.Bottom) },
                        src, GraphicsUnit.Pixel, ia);
                }
            }
            g.InterpolationMode = old;
        }

        private static void DrawFallbackAccentOrbs(Graphics g, int bw, int bh, Color accent, float strength)
        {
            strength = Gfx.Clamp01(strength);
            using (GraphicsPath gp1 = new GraphicsPath())
            {
                gp1.AddEllipse(-bw * 0.18f, -bh * 0.25f, bw * 0.85f, bh * 1.05f);
                using (PathGradientBrush pgb = new PathGradientBrush(gp1))
                {
                    pgb.CenterColor = Color.FromArgb(Gfx.Clamp((int)(78 * strength), 0, 255), accent.R, accent.G, accent.B);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(0, accent.R, accent.G, accent.B) };
                    g.FillPath(pgb, gp1);
                }
            }
            using (GraphicsPath gp2 = new GraphicsPath())
            {
                gp2.AddEllipse(bw * 0.36f, bh * 0.22f, bw * 0.82f, bh * 0.98f);
                using (PathGradientBrush pgb = new PathGradientBrush(gp2))
                {
                    Color deep = Gfx.Darken(accent, 0.25f);
                    pgb.CenterColor = Color.FromArgb(Gfx.Clamp((int)(58 * strength), 0, 255), deep.R, deep.G, deep.B);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(0, deep.R, deep.G, deep.B) };
                    g.FillPath(pgb, gp2);
                }
            }
        }

        private static void DrawReadabilityScrimAndVignette(Graphics g, int bw, int bh, float scrimMul)
        {
            using (LinearGradientBrush scrim = new LinearGradientBrush(
                new Rectangle(0, 0, bw, bh),
                Color.FromArgb(80, 7, 8, 12),
                Color.FromArgb(220, 7, 8, 12),
                90f))
            {
                ColorBlend cb = new ColorBlend();
                cb.Positions = new float[] { 0f, 0.30f, 0.68f, 1f };
                cb.Colors = new Color[]
                {
                    Color.FromArgb(Gfx.Clamp((int)(96 * scrimMul), 0, 255), 7, 8, 12),
                    Color.FromArgb(Gfx.Clamp((int)(54 * scrimMul), 0, 255), 8, 9, 13),
                    Color.FromArgb(Gfx.Clamp((int)(140 * scrimMul), 0, 255), 7, 8, 12),
                    Color.FromArgb(Gfx.Clamp((int)(226 * scrimMul), 0, 255), 6, 7, 10)
                };
                scrim.InterpolationColors = cb;
                g.FillRectangle(scrim, 0, 0, bw, bh);
            }

            using (GraphicsPath vig = new GraphicsPath())
            {
                vig.AddEllipse(-bw * 0.28f, -bh * 0.28f, bw * 1.56f, bh * 1.56f);
                using (PathGradientBrush pgb = new PathGradientBrush(vig))
                {
                    pgb.FocusScales = new PointF(0.38f, 0.38f);
                    pgb.CenterColor = Color.FromArgb(0, 0, 0, 0);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(Gfx.Clamp((int)(145 * scrimMul), 0, 255), 4, 5, 8) };
                    g.FillPath(pgb, vig);
                }
            }
        }

        #endregion

        private void EnsureLoop(bool boostInteractive)
        {
            if (boostInteractive) _pacer.SetTargetFps(_interactiveFps);
            if (!_pacer.IsRunning)
            {
                _lastTickMs = _clock.Elapsed.TotalMilliseconds;
                _pacer.Start();
            }
        }

        private void OnClockPollTick(object sender, EventArgs e)
        {
            if (!Visible || _closing)
            {
                _clockPollTimer.Stop();
                return;
            }
            double now = _clock.Elapsed.TotalMilliseconds;
            if (_track.HasTrack && _track.IsPlaying && (now - _lastTimelinePollMs) > 2800.0) PollTimelineNow();
            if (_track.HasTrack)
            {
                if (_extrasFollowUpDueMs > 0 && now >= _extrasFollowUpDueMs)
                {
                    _extrasFollowUpDueMs = 0;
                    PollExtrasNow();
                }
                else if ((now - _lastExtrasPollMs) > 2200.0)
                {
                    PollExtrasNow();
                }
            }

            string minKey = DateTime.Now.ToString("HH:mm");
            if (minKey != _lastClockMinute)
            {
                _lastClockMinute = minKey;
                if (!_pacer.IsRunning) RenderAndPresent();
            }
            if (_chromeAlpha > 0.23f && !_draggingSeek && !_draggingVol && _hoveredStage < 0 && !_exitHovering && (now - _lastMouseMoveMs) > 3500.0)
            {
                EnsureLoop(false);
            }
        }

        private void PollTimelineNow()
        {
            _lastTimelinePollMs = _clock.Elapsed.TotalMilliseconds;
            MediaController.ReadTimelineAsync(delegate(TrackTimeline tl)
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (!IsDisposed && !_draggingSeek)
                            {
                                _timeline = tl;
                                if (Visible && !_pacer.IsRunning) RenderAndPresent();
                            }
                        }));
                    }
                }
                catch { }
            });
        }

        private void PollExtrasNow()
        {
            _lastExtrasPollMs = _clock.Elapsed.TotalMilliseconds;
            string polledKey = _track.HasTrack ? CurrentTrackLikeKey() : null;
            string polledTitle = _track.HasTrack ? _track.Title : null;

            MediaController.ReadPlaybackExtrasAsync(polledTitle, delegate(PlaybackExtrasState st)
            {
                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (IsDisposed) return;
                            bool dirty = false;
                            if (st.HasSession)
                            {
                                if (_clock.Elapsed.TotalMilliseconds < _shuffleHoldUntilMs)
                                {
                                    st.ShuffleMode = _extras.ShuffleMode;
                                    st.ShuffleActive = _extras.ShuffleActive;
                                }
                                else if (st.ShuffleModeKnown)
                                {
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
                                dirty = true;
                                if (prevSh != _extras.ShuffleMode)
                                {
                                    Action<ShuffleModeState> evSh = ShuffleStateChanged;
                                    if (evSh != null) evSh(_extras.ShuffleMode);
                                }
                            }
                            if (st.LikedKnown && _track.HasTrack &&
                                _clock.Elapsed.TotalMilliseconds >= _likeHoldUntilMs)
                            {
                                string curKey = CurrentTrackLikeKey();
                                if (string.IsNullOrEmpty(polledKey) || string.Equals(polledKey, curKey, StringComparison.OrdinalIgnoreCase))
                                {
                                    bool changed = st.IsLiked ? _likedTracks.Add(curKey) : _likedTracks.Remove(curKey);
                                    if (changed)
                                    {
                                        dirty = true;
                                        Action<string, bool> ev = LikeStateChanged;
                                        if (ev != null) ev(curKey, st.IsLiked);
                                    }
                                }
                            }
                            if (dirty && Visible && !_pacer.IsRunning) RenderAndPresent();
                        }));
                    }
                }
                catch { }
            });
        }

        private double CurrentPositionSec()
        {
            if (!_timeline.HasTimeline) return 0.0;
            if (_draggingSeek) return _dragSeekFrac * _timeline.DurationSec;
            double pos = _timeline.PositionSec;
            if (_track.HasTrack && _track.IsPlaying && _timeline.LastUpdatedUtc > DateTime.MinValue)
            {
                double elapsed = (DateTime.UtcNow - _timeline.LastUpdatedUtc).TotalSeconds;
                if (elapsed > 0.0 && elapsed < 30.0) pos += elapsed;
            }
            return Math.Max(0.0, Math.Min(_timeline.DurationSec, pos));
        }

        private float CurrentProgressFraction()
        {
            if (_draggingSeek) return Gfx.Clamp01(_dragSeekFrac);
            if (!_timeline.HasTimeline || _timeline.DurationSec <= 1.0) return 0.35f;
            return Gfx.Clamp01((float)(CurrentPositionSec() / _timeline.DurationSec));
        }

        private void OnFrameTick()
        {
            if (IsDisposed || !Visible)
            {
                _pacer.Stop();
                return;
            }

            double now = _clock.Elapsed.TotalMilliseconds;
            float dt = (float)((now - _lastTickMs) / 1000.0);
            if (dt < 0.001f) dt = 0.001f;
            if (dt > 0.05f) dt = 0.05f;
            _lastTickMs = now;

            bool active = false;
            bool interactiveAnim = _draggingSeek || _draggingVol;

            if (_isIdleSession && !_closing && now >= _idleArmAtMs)
            {
                uint curInputTick;
                if (Native.TryGetLastInputTick(out curInputTick) && curInputTick != _idleTriggerInputTick)
                {
                    Point curScr = Cursor.Position;
                    int dx = Math.Abs(curScr.X - _idleAnchorScreen.X);
                    int dy = Math.Abs(curScr.Y - _idleAnchorScreen.Y);
                    // Dismiss on any keyboard press (cursor didn't move) or intentional mouse move (>16px)
                    if ((dx == 0 && dy == 0) || dx > 16 || dy > 16)
                    {
                        CloseFullscreen();
                    }
                    else
                    {
                        _idleTriggerInputTick = curInputTick;
                    }
                }
            }

            if (_closing)
            {
                _openAnim = Math.Max(0f, _openAnim - dt / 0.34f);
                ApplyWindowOpacity(Gfx.EaseOutCubic(_openAnim));
                active = true;
                interactiveAnim = true;
                if (_openAnim <= 0.01f)
                {
                    _openAnim = 0f;
                    _closing = false;
                    _isIdleSession = false;
                    ApplyWindowOpacity(0.0);
                    _pacer.Stop();
                    _clockPollTimer.Stop();
                    _audioMeter.SetActive(false);
                    Hide();
                    ReleaseIdleBitmaps();
                    Action ex = ExitRequested;
                    if (ex != null) ex();
                    return;
                }
            }
            else if (_openAnim < 0.998f)
            {
                float openDur = _isIdleSession ? 1.45f : 0.38f;
                _openAnim = Math.Min(1f, _openAnim + dt / openDur);
                double winOp = _isIdleSession
                    ? Gfx.EaseOutCubic(Gfx.Clamp01(_openAnim / 0.56f))
                    : Gfx.EaseOutCubic(_openAnim);
                ApplyWindowOpacity(winOp);
                active = true;
                interactiveAnim = true;
            }
            else
            {
                _openAnim = 1f;
                ApplyWindowOpacity(1.0);
            }

            Color tgtAcc = TargetAccent();
            if (_shownAccent.ToArgb() != tgtAcc.ToArgb())
            {
                _shownAccent = Gfx.ApproachColor(_shownAccent, tgtAcc, 1f - (float)Math.Exp(-dt * 11f));
                active = true;
            }

            if (_trackSlideT < 0.998f)
            {
                _trackSlideT = Math.Min(1f, _trackSlideT + dt / 0.28f);
                active = true;
                interactiveAnim = true;
            }
            else _trackSlideT = 1f;

            float pillTgt = (float)_stage;
            if (Math.Abs(_stagePillPos - pillTgt) > 0.002f)
            {
                _stagePillPos = Gfx.Approach(_stagePillPos, pillTgt, dt, 18f);
                active = true;
                interactiveAnim = true;
            }
            else _stagePillPos = pillTgt;

            if (Math.Abs(_dispVol - _targetVol) > 0.001f)
            {
                _dispVol = Gfx.Approach(_dispVol, _targetVol, dt, 22f);
                active = true;
                interactiveAnim = true;
            }
            else _dispVol = _targetVol;

            float muteTgt = _muted ? 1f : 0f;
            if (Math.Abs(_muteBlend - muteTgt) > 0.002f)
            {
                _muteBlend = Gfx.Approach(_muteBlend, muteTgt, dt, 18f);
                active = true;
                interactiveAnim = true;
            }
            else _muteBlend = muteTgt;

            bool keepChromeBright = _draggingSeek || _draggingVol || _hoveredStage >= 0 || _exitHovering || (now - _lastMouseMoveMs) < 3500.0;
            float chromeTgt = keepChromeBright ? 1f : 0.22f;
            if (Math.Abs(_chromeAlpha - chromeTgt) > 0.004f)
            {
                _chromeAlpha = Gfx.Approach(_chromeAlpha, chromeTgt, dt, keepChromeBright ? 16f : 3.6f);
                active = true;
            }
            else _chromeAlpha = chromeTgt;

            // Hover & spring micro-animations
            for (int i = 0; i < 6; i++)
            {
                float hTgt = (_hoveredCtrl == i) ? 1f : 0f;
                if (Math.Abs(_ctrlHov[i] - hTgt) > 0.003f) { _ctrlHov[i] = Gfx.Approach(_ctrlHov[i], hTgt, dt, 22f); active = true; interactiveAnim = true; }
                else _ctrlHov[i] = hTgt;

                float pTgt = (_pressedCtrl == i) ? 1f : 0f;
                if (Math.Abs(_ctrlPress[i] - pTgt) > 0.003f) { _ctrlPress[i] = Gfx.Approach(_ctrlPress[i], pTgt, dt, 30f); active = true; interactiveAnim = true; }
                else _ctrlPress[i] = pTgt;

                float spF = (hTgt - _ctrlSp[i]) * 290f - _ctrlSpVel[i] * 22f;
                _ctrlSpVel[i] += spF * dt;
                _ctrlSp[i] += _ctrlSpVel[i] * dt;
                if (Math.Abs(hTgt - _ctrlSp[i]) > 0.003f || Math.Abs(_ctrlSpVel[i]) > 0.01f) { active = true; interactiveAnim = true; }
                else { _ctrlSp[i] = hTgt; _ctrlSpVel[i] = 0f; }

                if (_ctrlKick[i] > 0.003f) { _ctrlKick[i] = Gfx.Approach(_ctrlKick[i], 0f, dt, 16f); active = true; interactiveAnim = true; }
                else _ctrlKick[i] = 0f;

                if (_ctrlRipple[i] > 0f && _ctrlRipple[i] < 1f)
                {
                    _ctrlRipple[i] = Math.Min(1f, _ctrlRipple[i] + dt * 3.0f);
                    active = true; interactiveAnim = true;
                    if (_ctrlRipple[i] >= 1f) _ctrlRipple[i] = 0f;
                }
            }

            if (Math.Abs(_heartPop) > 0.002f || Math.Abs(_heartPopVel) > 0.01f)
            {
                float f = -_heartPop * 340f - _heartPopVel * 19f;
                _heartPopVel += f * dt;
                _heartPop += _heartPopVel * dt;
                active = true; interactiveAnim = true;
            }
            else { _heartPop = 0f; _heartPopVel = 0f; }

            if (Math.Abs(_smartSparklePop) > 0.002f || Math.Abs(_smartSparklePopVel) > 0.01f)
            {
                float f = -_smartSparklePop * 310f - _smartSparklePopVel * 18f;
                _smartSparklePopVel += f * dt;
                _smartSparklePop += _smartSparklePopVel * dt;
                active = true; interactiveAnim = true;
            }
            else { _smartSparklePop = 0f; _smartSparklePopVel = 0f; }

            float shTgt = (_seekHovering || _draggingSeek) ? 1f : 0f;
            if (Math.Abs(_seekHov - shTgt) > 0.003f) { _seekHov = Gfx.Approach(_seekHov, shTgt, dt, 22f); active = true; interactiveAnim = true; } else _seekHov = shTgt;
            float vhTgt = (_volHovering || _draggingVol) ? 1f : 0f;
            if (Math.Abs(_volHov - vhTgt) > 0.003f) { _volHov = Gfx.Approach(_volHov, vhTgt, dt, 22f); active = true; interactiveAnim = true; } else _volHov = vhTgt;
            float mhTgt = _muteHovering ? 1f : 0f;
            if (Math.Abs(_muteHov - mhTgt) > 0.003f) { _muteHov = Gfx.Approach(_muteHov, mhTgt, dt, 22f); active = true; interactiveAnim = true; } else _muteHov = mhTgt;
            float ehTgt = _exitHovering ? 1f : 0f;
            if (Math.Abs(_exitHov - ehTgt) > 0.003f) { _exitHov = Gfx.Approach(_exitHov, ehTgt, dt, 22f); active = true; interactiveAnim = true; } else _exitHov = ehTgt;
            for (int i = 0; i < 3; i++)
            {
                float st = (_hoveredStage == i) ? 1f : 0f;
                if (Math.Abs(_stageHov[i] - st) > 0.003f) { _stageHov[i] = Gfx.Approach(_stageHov[i], st, dt, 22f); active = true; interactiveAnim = true; }
                else _stageHov[i] = st;
            }

            bool playing = _track.HasTrack && _track.IsPlaying;

            // Background subtle continuous spin (Mode 2: Spinning Cover)
            if (_bgMode == FullscreenBackgroundMode.Spinning)
            {
                float bgSpdTgt = playing ? 1f : 0f;
                _bgSpinSpeed = Gfx.Approach(_bgSpinSpeed, bgSpdTgt, dt, bgSpdTgt > _bgSpinSpeed ? 2.5f : 1.8f);
                if (_bgSpinSpeed > 0.004f)
                {
                    _bgSpinAngle = (_bgSpinAngle + dt * 5.8 * _bgSpinSpeed) % 360.0;
                    active = true;
                }
            }

            // Stage-specific animations
            if (_stage == FullscreenStage.Cover)
            {
                bool hasLive = playing && _audioMeter.CopySpectrum(_liveSpec);
                for (int b = 0; b < AudioReactiveMeter.SpectrumBands; b++)
                {
                    float tgt = 0f;
                    if (playing)
                    {
                        if (hasLive) tgt = Gfx.Clamp01(_liveSpec[b]);
                        else
                        {
                            double t = now * 0.0045;
                            float shape = (float)Math.Sin(b / (float)(AudioReactiveMeter.SpectrumBands - 1) * Math.PI);
                            tgt = (0.14f + 0.12f * (float)Math.Sin(t + b * 0.55) + 0.07f * (float)Math.Cos(t * 1.7 - b * 0.35)) * (0.45f + 0.55f * shape);
                        }
                    }

                    float cur = _specDisp[b];
                    float next = Gfx.Approach(cur, tgt, dt, (tgt > cur) ? 38f : 14f);
                    if (next < 0.002f && !playing) next = 0f;
                    _specDisp[b] = next;

                    if (next >= _specPeak[b]) { _specPeak[b] = next; _specPeakHold[b] = 0.22f; }
                    else if (_specPeakHold[b] > 0f) _specPeakHold[b] = Math.Max(0f, _specPeakHold[b] - dt);
                    else _specPeak[b] = Math.Max(next, _specPeak[b] - dt * 0.72f);

                    if (next > 0.002f || _specPeak[b] > 0.002f) active = true;
                }
                if (playing) active = true;
            }
            else if (_stage == FullscreenStage.Vinyl)
            {
                if (_vinylSwapT < 1f)
                {
                    _vinylSwapT = Math.Min(1f, _vinylSwapT + dt / 0.68f);
                    active = true;
                    interactiveAnim = true;
                    if (_vinylSwapT >= 1f && _vinylOutLabel != null)
                    {
                        _vinylOutLabel.Dispose();
                        _vinylOutLabel = null;
                    }
                }

                // Perfectly continuous, seamless endless rotation at steady 45 deg/sec (zero snap at 360!)
                float speedTgt = (playing && _vinylSwapT >= 0.72f) ? 1f : 0f;
                _vinylSpeed = Gfx.Approach(_vinylSpeed, speedTgt, dt, speedTgt > _vinylSpeed ? 4.5f : 2.8f);
                if (_vinylSpeed > 0.004f)
                {
                    _vinylAngle = (_vinylAngle + dt * 45.0 * _vinylSpeed) % 360.0;
                    active = true;
                }

                float armTgt = (playing && _vinylSwapT >= 0.78f) ? 1f : 0f;
                float liftTgt = (_vinylSwapT < 0.80f) ? 1f : 0f;
                if (Math.Abs(_armPos - armTgt) > 0.002f) { _armPos = Gfx.Approach(_armPos, armTgt, dt, 8.5f); active = true; } else _armPos = armTgt;
                if (Math.Abs(_armLift - liftTgt) > 0.002f) { _armLift = Gfx.Approach(_armLift, liftTgt, dt, 12f); active = true; } else _armLift = liftTgt;
            }
            else if (_stage == FullscreenStage.Ambient)
            {
                float bass = 0f, mid = 0f, treble = 0f, energy = 0f;
                bool hasWave = playing && _audioMeter.CopyWaveEnergies(out bass, out mid, out treble, out energy);
                float tgtAmp = 0.02f;
                float tgtSpeed = 0.85f;
                if (playing)
                {
                    if (hasWave)
                    {
                        float peak = Math.Max(energy, bass * 0.88f + mid * 0.25f);
                        tgtAmp = Gfx.Clamp01(0.05f + peak * 0.95f);
                        tgtSpeed = 1.15f + peak * 7.8f + treble * 2.2f;
                    }
                    else
                    {
                        tgtAmp = 0.14f + 0.06f * (float)Math.Sin(now * 0.0025);
                        tgtSpeed = 1.6f;
                    }
                    active = true;
                }
                _waveDispAmp = Gfx.Approach(_waveDispAmp, tgtAmp, dt, tgtAmp > _waveDispAmp ? 22f : 6.5f);
                _waveEchoAmp = Gfx.Approach(_waveEchoAmp, _waveDispAmp * 0.72f, dt, 4.8f);
                _waveFlowSpeed = Gfx.Approach(_waveFlowSpeed, tgtSpeed, dt, 9f);
                _waveFlowPhase += dt * _waveFlowSpeed;
                _waveRipple = Gfx.Approach(_waveRipple, hasWave ? treble : 0f, dt, 10f);
                if (_waveDispAmp > 0.03f) active = true;
            }

            if (playing && _timeline.HasTimeline) active = true;

            _pacer.SetTargetFps(interactiveAnim ? _interactiveFps : PassiveFps);
            RenderAndPresent();

            if (!active) _pacer.Stop();
        }

        private void RenderIntoSurface(int w, int h)
        {
            if (w <= 0 || h <= 0) return;

            RebuildFontsIfNeeded();
            bool inMechSwap = (_stage == FullscreenStage.Vinyl && _vinylSwapT < 0.98f);
            bool needSizeBuild = (_bgMode == FullscreenBackgroundMode.Spinning)
                ? (_spinBgSprite == null || _spinScrimOverlay == null)
                : (_bgSurface.Width != w || _bgSurface.Height != h);

            if (!inMechSwap || needSizeBuild)
            {
                EnsureBackdropBuilt(w, h);
            }

            Bitmap frameBmp = _frameSurface.BeginDraw(w, h);

            if (_bgMode == FullscreenBackgroundMode.Spinning)
            {
                BlitSpinningBackdropToFrame(w, h, inMechSwap);
            }
            else
            {
                Native.BitBlt(_frameSurface.MemDc, 0, 0, w, h, _bgSurface.MemDc, 0, 0, Native.SRCCOPY);
            }

            using (Graphics g = Graphics.FromImage(frameBmp))
            {
                PaintForeground(g, w, h);
            }
            _hasRenderedFrame = true;
        }

        private void RenderAndPresent()
        {
            if (!Visible || IsDisposed || !IsHandleCreated) return;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;

            RenderIntoSurface(w, h);

            IntPtr winDc = Native.GetDC(Handle);
            if (winDc != IntPtr.Zero)
            {
                try
                {
                    Native.BitBlt(winDc, 0, 0, w, h, _frameSurface.MemDc, 0, 0, Native.SRCCOPY);
                }
                finally
                {
                    Native.ReleaseDC(Handle, winDc);
                }
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (ClientSize.Width > 100 && ClientSize.Height > 100)
            {
                RebuildFontsIfNeeded();
                _bgDirty = true;
                MarkAllHeroCachesDirty();
                if (Visible) RenderAndPresent();
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;

            if (!_hasRenderedFrame || _frameSurface.Width != w || _frameSurface.Height != h)
            {
                RenderIntoSurface(w, h);
            }

            Rectangle cr = e.ClipRectangle;
            if (cr.Width <= 0 || cr.Height <= 0) cr = new Rectangle(0, 0, w, h);
            IntPtr dstHdc = e.Graphics.GetHdc();
            try
            {
                Native.BitBlt(dstHdc, cr.X, cr.Y, cr.Width, cr.Height, _frameSurface.MemDc, cr.X, cr.Y, Native.SRCCOPY);
            }
            finally
            {
                e.Graphics.ReleaseHdc(dstHdc);
            }
        }

        private void PaintForeground(Graphics g, int w, int h)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.CompositingQuality = CompositingQuality.HighSpeed;

            float s = UiScale(w, h);
            float open = Gfx.EaseOutCubic(_openAnim);
            Color accent = _shownAccent;

            if (open > 0.02f)
            {
                bool portrait = IsPortrait(w, h);
                float topPad = (float)Math.Round((portrait ? 28f : 24f) * s);
                float topH = (float)Math.Round(44f * s);
                float sidePad = portrait
                    ? Math.Max(26f * s, Math.Min(w * 0.065f, 76f * s))
                    : Math.Max(36f * s, Math.Min(w * 0.07f, 110f * s));
                float dockMaxW = Math.Min(w - sidePad * 2f, 1080f * s);
                bool stackedDock = portrait || (dockMaxW < 700f * s);
                float dockH = (float)Math.Round((stackedDock ? 196f : 128f) * s);
                float dockBottomPad = (float)Math.Round((portrait ? 34f : 26f) * s);
                float dockTop = h - dockH - dockBottomPad;

                float stageTop = topPad + topH + (float)Math.Round((portrait ? 20f : 14f) * s);
                float stageH = Math.Max(140f, dockTop - stageTop - (float)Math.Round((portrait ? 18f : 12f) * s));
                RectangleF stageRect = new RectangleF(sidePad, stageTop, w - sidePad * 2f, stageH);

                float stageReveal = _isIdleSession
                    ? Gfx.EaseOutCubic(Gfx.Clamp01((_openAnim - 0.14f) / 0.62f))
                    : Gfx.EaseOutCubic(_openAnim);
                float dockReveal = _isIdleSession
                    ? Gfx.EaseOutCubic(Gfx.Clamp01((_openAnim - 0.34f) / 0.66f))
                    : Gfx.EaseOutCubic(_openAnim);

                if (stageReveal > 0.01f)
                {
                    GraphicsState stHero = g.Save();
                    float liftY = (1f - stageReveal) * (_isIdleSession ? 38f : 14f) * s;
                    float sc = 1f - (1f - stageReveal) * (_isIdleSession ? 0.065f : 0.025f);
                    float hcx = stageRect.X + stageRect.Width * 0.5f;
                    float hcy = stageRect.Y + stageRect.Height * 0.5f;
                    g.TranslateTransform(hcx, hcy + liftY);
                    g.ScaleTransform(sc, sc);
                    g.TranslateTransform(-hcx, -hcy);

                    switch (_stage)
                    {
                        case FullscreenStage.Cover:
                            DrawCoverStage(g, stageRect, accent, s, portrait);
                            break;
                        case FullscreenStage.Vinyl:
                            DrawVinylStage(g, stageRect, w, accent, s, portrait);
                            break;
                        case FullscreenStage.Ambient:
                            DrawAmbientStage(g, stageRect, w, accent, s, portrait);
                            break;
                    }
                    g.Restore(stHero);
                }

                if (dockReveal > 0.01f)
                {
                    GraphicsState stDock = g.Save();
                    float dockLift = (1f - dockReveal) * (_isIdleSession ? 22f : 10f) * s;
                    g.TranslateTransform(0f, dockLift);

                    DrawTopBar(g, w, topPad, topH, sidePad, accent, s);

                    RectangleF dockRect = new RectangleF((w - dockMaxW) * 0.5f, dockTop, dockMaxW, dockH);
                    DrawBottomDock(g, dockRect, accent, s, stackedDock);
                    g.Restore(stDock);
                }
            }
        }

        #region Minimal Top Bar (3-Stage Switcher | Clean Exit Button)

        private void DrawTopBar(Graphics g, int w, float topPad, float topH, float sidePad, Color accent, float s)
        {
            float cy = topPad + topH * 0.5f;
            float chromeA = _chromeAlpha;

            string[] stageNames = new string[]
            {
                Lang.T("fs.stage.cover"),
                Lang.T("fs.stage.vinyl"),
                Lang.T("fs.stage.ambient")
            };

            float exitSz = 34f * s;
            float maxPillW = Math.Max(180f * s, w - (sidePad + exitSz + 18f * s) * 2f);
            float segPad = 4f * s;
            float segW = Math.Min(96f * s, (maxPillW - segPad * 2f) / 3f);
            float pillH = 34f * s;
            float pillW = segW * 3f + segPad * 2f;
            RectangleF swRect = new RectangleF((w - pillW) * 0.5f, cy - pillH * 0.5f, pillW, pillH);

            using (GraphicsPath swP = Gfx.RoundRect(swRect, pillH * 0.5f))
            using (SolidBrush swBg = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(145 * chromeA), 0, 255), 16, 18, 24)))
            using (Pen swRim = new Pen(Color.FromArgb(Gfx.Clamp((int)(42 * chromeA), 0, 255), 255, 255, 255), 1f))
            {
                g.FillPath(swBg, swP);
                g.DrawPath(swRim, swP);
            }

            RectangleF activeSeg = new RectangleF(swRect.X + segPad + _stagePillPos * segW, swRect.Y + segPad, segW, pillH - segPad * 2f);
            using (GraphicsPath ap = Gfx.RoundRect(activeSeg, activeSeg.Height * 0.5f))
            using (SolidBrush ab = new SolidBrush(Gfx.WithA(accent, Gfx.Clamp((int)(210 * chromeA), 0, 255))))
            {
                g.FillPath(ab, ap);
            }

            Color activeInk = Gfx.ContrastText(accent);
            for (int i = 0; i < 3; i++)
            {
                RectangleF r = new RectangleF(swRect.X + segPad + i * segW, swRect.Y + segPad, segW, pillH - segPad * 2f);
                _stageBtnRects[i] = r;
                float selWeight = Math.Max(0f, 1f - Math.Abs(_stagePillPos - i));
                float hov = _stageHov[i];
                if (selWeight < 0.25f && hov > 0.02f)
                {
                    using (GraphicsPath hp = Gfx.RoundRect(r, r.Height * 0.5f))
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(26 * hov * chromeA), 0, 255), 255, 255, 255)))
                        g.FillPath(hb, hp);
                }
                Color idleCol = Gfx.Lerp(Color.FromArgb(255, 178, 184, 198), Color.White, hov);
                Color tc = Gfx.A(Gfx.Lerp(idleCol, activeInk, selWeight), chromeA);
                DrawDisplayText(g, stageNames[i], _fPill, tc, r, StringAlignment.Center, StringAlignment.Center, false);
            }

            _exitBtnRect = new RectangleF(w - sidePad - exitSz, cy - exitSz * 0.5f, exitSz, exitSz);

            RectangleF exDr = Gfx.Inset(_exitBtnRect, -_exitHov * 2f * s);
            Color exBg = Gfx.Lerp(
                Color.FromArgb(Gfx.Clamp((int)(120 * chromeA), 0, 255), 20, 22, 29),
                Color.FromArgb(215, 198, 56, 62),
                _exitHov);
            using (SolidBrush eb = new SolidBrush(exBg)) g.FillEllipse(eb, exDr);
            using (Pen er = new Pen(Color.FromArgb(Gfx.Clamp((int)((42 + 75 * _exitHov) * chromeA), 0, 255), 255, 255, 255), 1f))
                g.DrawEllipse(er, exDr);

            float ecx = exDr.X + exDr.Width * 0.5f;
            float ecy = exDr.Y + exDr.Height * 0.5f;
            float d = 4.6f * s;
            Color xCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 200, 206, 218), Color.White, _exitHov), Math.Max(chromeA, _exitHov));
            using (Pen xp = new Pen(xCol, 1.7f * s))
            {
                xp.StartCap = LineCap.Round; xp.EndCap = LineCap.Round;
                g.DrawLine(xp, ecx - d, ecy - d, ecx + d, ecy + d);
                g.DrawLine(xp, ecx + d, ecy - d, ecx - d, ecy + d);
            }
        }

        #endregion

        #region Stage 1: Editorial Album Cover + Live 24-Band Studio Spectrum

        private void EnsureHeroArtCache(int artSz, Color accent, float s)
        {
            if (!_heroArtDirty && _heroArtCache != null && _heroArtCacheSz == artSz && _heroArtCacheAccent.ToArgb() == accent.ToArgb())
                return;

            if (_heroArtCache != null) { _heroArtCache.Dispose(); _heroArtCache = null; }

            int pad = (int)Math.Ceiling(26f * s);
            int total = artSz + pad * 2;
            Bitmap bmp = new Bitmap(total, total, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                RectangleF r = new RectangleF(pad, pad, artSz, artSz);
                float rad = 22f * s;

                using (GraphicsPath glowP = Gfx.RoundRect(Gfx.Inset(r, -16f * s), rad + 12f * s))
                using (PathGradientBrush pgb = new PathGradientBrush(glowP))
                {
                    pgb.CenterColor = Gfx.WithA(accent, 52);
                    pgb.SurroundColors = new Color[] { Color.FromArgb(0, accent.R, accent.G, accent.B) };
                    g.FillPath(pgb, glowP);
                }
                for (int k = 3; k >= 1; k--)
                {
                    float spread = k * 7f * s;
                    RectangleF sr = new RectangleF(r.X - spread * 0.35f, r.Y + spread * 0.65f, r.Width + spread * 0.7f, r.Height + spread * 0.7f);
                    using (GraphicsPath sp = Gfx.RoundRect(sr, rad + spread * 0.3f))
                    using (SolidBrush sb = new SolidBrush(Color.FromArgb(48 / k, 0, 0, 0)))
                        g.FillPath(sb, sp);
                }

                using (GraphicsPath clipP = Gfx.RoundRect(r, rad))
                {
                    GraphicsState st = g.Save();
                    g.SetClip(clipP);

                    using (LinearGradientBrush fb = new LinearGradientBrush(r,
                        Gfx.Lerp(Color.FromArgb(255, 24, 26, 34), accent, 0.20f),
                        Color.FromArgb(255, 13, 14, 19), 135f))
                    {
                        g.FillRectangle(fb, r);
                    }

                    if (_cover != null) DrawCoverFitted(g, _cover, r);
                    else DrawIdleEmblem(g, r, accent);

                    using (LinearGradientBrush sheen = new LinearGradientBrush(
                        new RectangleF(r.X, r.Y, r.Width, r.Height * 0.38f),
                        Color.FromArgb(22, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255), 90f))
                    {
                        g.FillRectangle(sheen, r.X, r.Y, r.Width, r.Height * 0.38f);
                    }

                    g.Restore(st);
                    using (Pen rim = new Pen(Color.FromArgb(52, 255, 255, 255), Math.Max(1f, 1.2f * s)))
                        g.DrawPath(rim, clipP);
                }
            }

            _heroArtCache = bmp;
            _heroArtCacheSz = artSz;
            _heroArtCacheAccent = accent;
            _heroArtDirty = false;
        }

        private void DrawCoverStage(Graphics g, RectangleF stage, Color accent, float s, bool portrait)
        {
            string title = _track.HasTrack ? (_track.Title ?? "Spotify") : Lang.T("status.idle");
            string artist = _track.HasTrack ? (_track.Artist ?? "") : Lang.T("fs.idle.sub");
            float slideX = (1f - Gfx.EaseOutCubic(_trackSlideT)) * 18f * s * _trackDir;

            if (portrait)
            {
                // Portrait vertical editorial stack: bold centered artwork -> centered Title/Artist -> full-width Spectrum
                int artSz = (int)Math.Round(Math.Max(210f * s, Math.Min(stage.Width * 0.80f, stage.Height * 0.45f)));
                float metaGap = 32f * s;
                float textW = stage.Width * 0.94f;
                float estTitleH = 98f * s;
                float artistH = 34f * s;
                float specGap = 28f * s;
                float specH = Math.Max(82f * s, Math.Min(138f * s, stage.Height - artSz - metaGap - estTitleH - artistH - specGap - 24f * s));
                float totalH = artSz + metaGap + estTitleH + 10f * s + artistH + specGap + specH;
                float artY = (float)Math.Round(stage.Y + Math.Max(0f, (stage.Height - totalH) * 0.46f));
                float artX = (float)Math.Round(stage.X + (stage.Width - artSz) * 0.5f);

                EnsureHeroArtCache(artSz, TargetAccent(), s);
                int pPad = (_heroArtCache.Width - artSz) / 2;
                g.DrawImageUnscaled(_heroArtCache, (int)artX - pPad, (int)artY - pPad);

                float tx = stage.X + (stage.Width - textW) * 0.5f;
                float metaTop = artY + artSz + metaGap;
                RectangleF titleR = new RectangleF(tx + slideX, metaTop, textW, 118f * s);
                float titleH = DrawWrappedHeroTitle(g, title, _fTitleLg, Color.FromArgb(252, 248, 250, 254), titleR, StringAlignment.Center, 2);

                float artistY = metaTop + titleH + 10f * s;
                RectangleF artistR = new RectangleF(tx + slideX, artistY, textW, artistH);
                DrawDisplayText(g, artist, _fArtist, Color.FromArgb(196, 206, 212, 226),
                    artistR, StringAlignment.Center, StringAlignment.Near, true);

                float specW = stage.Width * 0.90f;
                float specX = stage.X + (stage.Width - specW) * 0.5f;
                float specY = Math.Min(stage.Bottom - specH, artistY + artistH + specGap);
                DrawStudioSpectrum(g, new RectangleF(specX, specY, specW, specH), accent, s);
                return;
            }

            int lArtSz = (int)Math.Round(Math.Max(160f * s, Math.Min(460f * s, Math.Min(stage.Height * 0.78f, stage.Width * 0.36f))));
            float gap = Math.Max(34f * s, Math.Min(68f * s, stage.Width * 0.055f));
            float rightW = Math.Min(stage.Width - lArtSz - gap, Math.Max(340f * s, stage.Width * 0.50f));
            float totalW = lArtSz + gap + rightW;
            float startX = (float)Math.Round(stage.X + (stage.Width - totalW) * 0.5f);
            float lArtY = (float)Math.Round(stage.Y + (stage.Height - lArtSz) * 0.5f);

            EnsureHeroArtCache(lArtSz, TargetAccent(), s);
            int pad = (_heroArtCache.Width - lArtSz) / 2;
            g.DrawImageUnscaled(_heroArtCache, (int)startX - pad, (int)lArtY - pad);

            RectangleF artRect = new RectangleF(startX, lArtY, lArtSz, lArtSz);
            float rx = artRect.Right + gap;
            float lSpecH = Math.Min(142f * s, lArtSz * 0.37f);
            float lMetaTop = artRect.Y + lArtSz * 0.10f;

            RectangleF lTitleR = new RectangleF(rx + slideX, lMetaTop, rightW, lArtSz * 0.36f);
            float lTitleH = DrawWrappedHeroTitle(g, title, _fTitleLg, Color.FromArgb(252, 248, 250, 254), lTitleR, StringAlignment.Near, 2);

            float lArtistY = lMetaTop + lTitleH + 8f * s;
            RectangleF lArtistR = new RectangleF(rx + slideX, lArtistY, rightW, 34f * s);
            DrawDisplayText(g, artist, _fArtist, Color.FromArgb(196, 206, 212, 226),
                lArtistR, StringAlignment.Near, StringAlignment.Near, true);

            RectangleF specRect = new RectangleF(rx, artRect.Bottom - lSpecH, rightW, lSpecH);
            DrawStudioSpectrum(g, specRect, accent, s);
        }

        private void DrawStudioSpectrum(Graphics g, RectangleF r, Color accent, float s)
        {
            int bands = AudioReactiveMeter.SpectrumBands;
            float gap = Math.Max(3f, r.Width / (bands * 3.1f));
            float barW = Math.Max(4f, (r.Width - gap * (bands - 1)) / bands);
            float baseY = r.Y + r.Height * 0.74f;
            float maxUp = r.Height * 0.70f;
            float maxRef = r.Height * 0.24f;
            float capH = Math.Max(2f, 2.5f * s);

            using (Pen bl = new Pen(Color.FromArgb(42, 255, 255, 255), 1f))
                g.DrawLine(bl, r.X, baseY, r.Right, baseY);

            Color topCol = Gfx.Lighten(accent, 0.36f);
            Color botCol = Gfx.Darken(accent, 0.14f);

            using (LinearGradientBrush barBr = new LinearGradientBrush(
                new RectangleF(r.X, baseY - maxUp - 1f, Math.Max(4f, r.Width), maxUp + 2f),
                Color.FromArgb(245, topCol.R, topCol.G, topCol.B),
                Color.FromArgb(195, botCol.R, botCol.G, botCol.B),
                90f))
            using (LinearGradientBrush refBr = new LinearGradientBrush(
                new RectangleF(r.X, baseY + 1f, Math.Max(4f, r.Width), maxRef + 3f),
                Gfx.WithA(accent, 74),
                Gfx.WithA(accent, 0),
                90f))
            using (SolidBrush capBr = new SolidBrush(Color.FromArgb(215, 245, 248, 255)))
            {
                SmoothingMode prevSm = g.SmoothingMode;
                float halfW = barW * 0.5f;

                for (int b = 0; b < bands; b++)
                {
                    float v = Gfx.Clamp01(_specDisp[b]);
                    float pk = Gfx.Clamp01(_specPeak[b]);
                    float bx = r.X + b * (barW + gap);
                    float bh = Math.Max(4f * s, v * maxUp);
                    float by = baseY - bh;

                    if (bh > barW)
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.FillEllipse(barBr, bx, by, barW, barW);
                        g.SmoothingMode = SmoothingMode.None;
                        g.FillRectangle(barBr, bx, by + halfW, barW, bh - halfW);
                    }
                    else
                    {
                        g.SmoothingMode = SmoothingMode.None;
                        g.FillRectangle(barBr, bx, by, barW, bh);
                    }

                    if (pk > 0.03f)
                    {
                        float py = baseY - Math.Max(bh + 3f * s, pk * maxUp);
                        g.SmoothingMode = SmoothingMode.None;
                        g.FillRectangle(capBr, bx, py - capH, barW, capH);
                    }

                    float refH = Math.Max(2f * s, v * maxRef);
                    g.SmoothingMode = SmoothingMode.None;
                    g.FillRectangle(refBr, bx, baseY + 2f * s, barW, refH);
                }

                g.SmoothingMode = prevSm;
            }
        }

        #endregion

        #region Stage 2: Minimal Hi-Fi Vinyl Turntable (Seamless Endless Rotation)

        private void EnsureVinylCaches(int platterDiam, float s, Color accent)
        {
            if (_vinylPlatterCache == null || _vinylPlatterDiam != platterDiam)
            {
                if (_vinylPlatterCache != null) _vinylPlatterCache.Dispose();
                int pad = (int)Math.Ceiling(24f * s);
                int total = platterDiam + pad * 2;
                Bitmap bmp = new Bitmap(total, total, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    float cx = total * 0.5f;
                    float cy = total * 0.5f;
                    float r = platterDiam * 0.5f;

                    using (SolidBrush baseSh = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                        g.FillEllipse(baseSh, cx - r * 1.06f, cy - r * 1.02f + 10f * s, r * 2.12f, r * 2.12f);
                    using (SolidBrush deckRing = new SolidBrush(Color.FromArgb(195, 18, 20, 26)))
                    using (Pen deckEdge = new Pen(Color.FromArgb(46, 255, 255, 255), 1.3f * s))
                    {
                        g.FillEllipse(deckRing, cx - r * 1.045f, cy - r * 1.045f, r * 2.09f, r * 2.09f);
                        g.DrawEllipse(deckEdge, cx - r * 1.045f, cy - r * 1.045f, r * 2.09f, r * 2.09f);
                    }

                    using (GraphicsPath discP = new GraphicsPath())
                    {
                        discP.AddEllipse(cx - r, cy - r, r * 2f, r * 2f);
                        using (PathGradientBrush vb = new PathGradientBrush(discP))
                        {
                            vb.CenterColor = Color.FromArgb(255, 28, 30, 36);
                            vb.SurroundColors = new Color[] { Color.FromArgb(255, 11, 12, 16) };
                            g.FillPath(vb, discP);
                        }
                        using (Pen groove = new Pen(Color.FromArgb(22, 255, 255, 255), Math.Max(0.8f, 0.9f * s)))
                        using (Pen darkGroove = new Pen(Color.FromArgb(68, 0, 0, 0), Math.Max(0.8f, 0.9f * s)))
                        {
                            float startR = r * 0.43f;
                            float endR = r * 0.955f;
                            float step = Math.Max(4.5f, r * 0.045f);
                            int idx = 0;
                            for (float gr = startR; gr < endR; gr += step)
                            {
                                g.DrawEllipse((idx % 2 == 0) ? groove : darkGroove, cx - gr, cy - gr, gr * 2f, gr * 2f);
                                idx++;
                            }
                        }
                        using (Pen edge = new Pen(Color.FromArgb(62, 255, 255, 255), Math.Max(1f, 1.2f * s)))
                            g.DrawPath(edge, discP);
                    }
                }
                _vinylPlatterCache = bmp;
                _vinylPlatterDiam = platterDiam;
            }

            int lblDiam = Math.Max(48, (int)Math.Round(platterDiam * 0.37f));
            if (_vinylLabelDirty || _vinylLabelCache == null || _vinylLabelDiam != lblDiam || _vinylLabelAccent.ToArgb() != accent.ToArgb())
            {
                if (_vinylLabelCache != null) _vinylLabelCache.Dispose();
                Bitmap lbl = new Bitmap(lblDiam, lblDiam, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(lbl))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    RectangleF lr = new RectangleF(1f, 1f, lblDiam - 2f, lblDiam - 2f);
                    using (GraphicsPath lp = new GraphicsPath())
                    {
                        lp.AddEllipse(lr);
                        GraphicsState st = g.Save();
                        g.SetClip(lp);
                        using (SolidBrush fb = new SolidBrush(accent)) g.FillEllipse(fb, lr);
                        if (_cover != null) DrawCoverFitted(g, _cover, lr);
                        g.Restore(st);
                        using (Pen rim = new Pen(Color.FromArgb(130, 0, 0, 0), Math.Max(1.5f, 2f * s)))
                            g.DrawPath(rim, lp);
                    }
                }
                _vinylLabelCache = lbl;
                _vinylLabelDiam = lblDiam;
                _vinylLabelAccent = accent;
                _vinylLabelDirty = false;
            }
        }

        private void DrawVinylStage(Graphics g, RectangleF stage, int fullW, Color accent, float s, bool portrait)
        {
            string title = _track.HasTrack ? (_track.Title ?? "Spotify") : Lang.T("status.idle");
            string artist = _track.HasTrack ? (_track.Artist ?? "") : Lang.T("fs.idle.sub");
            float slideX = (1f - Gfx.EaseOutCubic(_trackSlideT)) * 16f * s * _trackDir;

            if (portrait)
            {
                // Portrait vertical Hi-Fi Turntable: big optically centered platter + tonearm -> centered Title/Artist
                int pDiam = (int)Math.Round(Math.Max(230f * s, Math.Min(stage.Width * 0.70f, stage.Height * 0.50f)));
                float pArmExtra = pDiam * 0.16f;
                float textGap = 40f * s;
                float textBlockH = 140f * s;
                float totalH = pDiam + textGap + textBlockH;
                float topY = (float)Math.Round(stage.Y + Math.Max(0f, (stage.Height - totalH) * 0.45f));

                // Center the vinyl platter spindle dead-center on screen (let tonearm extend gracefully into right margin)
                float pcx = (float)Math.Round(stage.X + stage.Width * 0.5f);
                float pcy = (float)Math.Round(topY + pDiam * 0.5f);
                float pr = pDiam * 0.5f;

                EnsureVinylCaches(pDiam, s, TargetAccent());

                if (_vinylSwapT < 1f)
                {
                    float t = _vinylSwapT;
                    float travel = Math.Max(pDiam * 1.45f, fullW * 0.85f);
                    GraphicsState vClip = g.Save();
                    g.SetClip(new RectangleF(0f, stage.Y - 32f * s, fullW, stage.Height + 64f * s));
                    if (t < 0.52f)
                    {
                        float outP = Gfx.EaseInCubic(Gfx.Clamp01((t - 0.05f) / 0.44f));
                        float outX = pcx + _vinylSwapDir * outP * travel;
                        float outY = pcy - (float)Math.Sin(outP * Math.PI) * 28f * s;
                        if (outP < 0.99f)
                            DrawCachedVinylAt(g, outX, outY, pr, _vinylOutAngle, _vinylOutLabel, _vinylOutAccent);
                    }
                    if (t > 0.28f)
                    {
                        float inP = Gfx.EaseOutCubic(Gfx.Clamp01((t - 0.28f) / 0.62f));
                        float inX = pcx - _vinylSwapDir * (1f - inP) * travel;
                        float inY = pcy - (float)Math.Sin((1f - inP) * Math.PI) * 20f * s;
                        DrawCachedVinylAt(g, inX, inY, pr, _vinylAngle, _vinylLabelCache, accent);
                    }
                    g.Restore(vClip);
                }
                else
                {
                    DrawCachedVinylAt(g, pcx, pcy, pr, _vinylAngle, _vinylLabelCache, accent);
                }

                DrawTonearm(g, pcx, pcy, pr, s);

                float pTextW = stage.Width * 0.94f;
                float ptx = stage.X + (stage.Width - pTextW) * 0.5f;
                float pty = pcy + pr + textGap;
                float pTitleH = DrawWrappedHeroTitle(g, title, _fTitleLg, Color.FromArgb(252, 248, 250, 254),
                    new RectangleF(ptx + slideX, pty, pTextW, 124f * s), StringAlignment.Center, 2);
                DrawDisplayText(g, artist, _fArtist, Color.FromArgb(196, 206, 212, 226),
                    new RectangleF(ptx + slideX, pty + 10f * s + pTitleH, pTextW, 34f * s), StringAlignment.Center, StringAlignment.Near, true);
                return;
            }

            int platterDiam = (int)Math.Round(Math.Max(200f * s, Math.Min(520f * s, Math.Min(stage.Height * 0.86f, stage.Width * 0.42f))));
            float armExtra = platterDiam * 0.16f;
            float gap = Math.Max(40f * s, stage.Width * 0.055f);
            float textW = Math.Min(stage.Width - platterDiam - armExtra - gap, Math.Max(300f * s, stage.Width * 0.44f));
            float totalW = platterDiam + armExtra + gap + textW;
            float leftX = (float)Math.Round(stage.X + (stage.Width - totalW) * 0.5f);

            float cx = leftX + platterDiam * 0.5f;
            float cy = (float)Math.Round(stage.Y + stage.Height * 0.5f);
            float r = platterDiam * 0.5f;

            EnsureVinylCaches(platterDiam, s, TargetAccent());

            if (_vinylSwapT < 1f)
            {
                float t = _vinylSwapT;
                float travel = platterDiam * 1.45f;
                GraphicsState vClip = g.Save();
                g.SetClip(new RectangleF(0f, stage.Y - 32f * s, leftX + platterDiam + armExtra + 18f * s, stage.Height + 64f * s));
                if (t < 0.52f)
                {
                    float outP = Gfx.EaseInCubic(Gfx.Clamp01((t - 0.05f) / 0.44f));
                    float outX = cx + _vinylSwapDir * outP * travel;
                    float outY = cy - (float)Math.Sin(outP * Math.PI) * 28f * s;
                    if (outP < 0.99f)
                        DrawCachedVinylAt(g, outX, outY, r, _vinylOutAngle, _vinylOutLabel, _vinylOutAccent);
                }
                if (t > 0.28f)
                {
                    float inP = Gfx.EaseOutCubic(Gfx.Clamp01((t - 0.28f) / 0.62f));
                    float inX = cx - _vinylSwapDir * (1f - inP) * travel;
                    float inY = cy - (float)Math.Sin((1f - inP) * Math.PI) * 20f * s;
                    DrawCachedVinylAt(g, inX, inY, r, _vinylAngle, _vinylLabelCache, accent);
                }
                g.Restore(vClip);
            }
            else
            {
                DrawCachedVinylAt(g, cx, cy, r, _vinylAngle, _vinylLabelCache, accent);
            }

            DrawTonearm(g, cx, cy, r, s);

            // Clean minimal editorial Title + Artist ONLY (no RPM/Stereo text, no decorative lines)
            float tx = leftX + platterDiam + armExtra + gap;
            float blockH = 120f * s;
            float ty = stage.Y + (stage.Height - blockH) * 0.5f;

            float titleH = DrawWrappedHeroTitle(g, title, _fTitleLg, Color.FromArgb(252, 248, 250, 254),
                new RectangleF(tx + slideX, ty, textW, 118f * s), StringAlignment.Near, 2);

            DrawDisplayText(g, artist, _fArtist, Color.FromArgb(196, 206, 212, 226),
                new RectangleF(tx + slideX, ty + 10f * s + titleH, textW, 34f * s), StringAlignment.Near, StringAlignment.Near, true);
        }

        private void DrawCachedVinylAt(Graphics g, float cx, float cy, float r, double angleDeg, Bitmap labelBmp, Color accent)
        {
            if (_vinylPlatterCache == null) return;
            float halfW = _vinylPlatterCache.Width * 0.5f;
            g.DrawImageUnscaled(_vinylPlatterCache, (int)Math.Round(cx - halfW), (int)Math.Round(cy - halfW));

            // Studio specular light reflection anchored to room lamp (-32 deg) with exact 360-periodic subtle shimmer (ZERO jump at 360!)
            double rad = angleDeg * (Math.PI / 180.0);
            float shimmer = (float)(Math.Sin(rad * 2.0) * 1.8);
            GraphicsState sheenSt = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(-32f + shimmer);
            using (SolidBrush wedge = new SolidBrush(Color.FromArgb(22, 255, 255, 255)))
            {
                g.FillPie(wedge, -r + 2f, -r + 2f, (r - 2f) * 2f, (r - 2f) * 2f, -16, 32);
                g.FillPie(wedge, -r + 2f, -r + 2f, (r - 2f) * 2f, (r - 2f) * 2f, 164, 32);
            }
            using (SolidBrush wedge2 = new SolidBrush(Color.FromArgb(13, accent.R, accent.G, accent.B)))
            {
                g.FillPie(wedge2, -r + 2f, -r + 2f, (r - 2f) * 2f, (r - 2f) * 2f, 46, 26);
                g.FillPie(wedge2, -r + 2f, -r + 2f, (r - 2f) * 2f, (r - 2f) * 2f, 226, 26);
            }
            g.Restore(sheenSt);

            // Endlessly seamless rotating center album cover label (exact 360-degree periodicity)
            if (labelBmp != null)
            {
                float lh = labelBmp.Width * 0.5f;
                GraphicsState rotSt = g.Save();
                g.TranslateTransform(cx, cy);
                g.RotateTransform((float)angleDeg);
                g.DrawImage(labelBmp, -lh, -lh, labelBmp.Width, labelBmp.Height);
                g.Restore(rotSt);
            }

            float spR = Math.Max(5f, r * 0.048f);
            using (SolidBrush spOut = new SolidBrush(Color.FromArgb(255, 14, 15, 20)))
            using (SolidBrush spPin = new SolidBrush(Color.FromArgb(255, 208, 214, 224)))
            {
                g.FillEllipse(spOut, cx - spR * 1.45f, cy - spR * 1.45f, spR * 2.9f, spR * 2.9f);
                g.FillEllipse(spPin, cx - spR * 0.65f, cy - spR * 0.65f, spR * 1.3f, spR * 1.3f);
            }
        }

        private void DrawTonearm(Graphics g, float cx, float cy, float r, float s)
        {
            float px = cx + r * 1.04f;
            float py = cy - r * 0.74f;
            float pivotR = r * 0.105f;

            using (SolidBrush pSh = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                g.FillEllipse(pSh, px - pivotR * 1.1f, py - pivotR * 0.95f + 4f * s, pivotR * 2.2f, pivotR * 2.2f);
            using (LinearGradientBrush pb = new LinearGradientBrush(
                new RectangleF(px - pivotR, py - pivotR, pivotR * 2f, pivotR * 2f),
                Color.FromArgb(245, 94, 98, 112),
                Color.FromArgb(245, 36, 38, 46), 135f))
            {
                g.FillEllipse(pb, px - pivotR, py - pivotR, pivotR * 2f, pivotR * 2f);
            }
            using (Pen pr = new Pen(Color.FromArgb(90, 255, 255, 255), 1.2f * s))
                g.DrawEllipse(pr, px - pivotR, py - pivotR, pivotR * 2f, pivotR * 2f);

            float progSweep = CurrentProgressFraction() * 12f;
            float armDeg = 2f + _armPos * (21f + progSweep) - _armLift * 15f;
            float armLen = r * 1.26f;

            GraphicsState ast = g.Save();
            g.TranslateTransform(px, py);
            g.RotateTransform(armDeg);

            float liftShift = _armLift * 6f * s;
            using (Pen sh = new Pen(Color.FromArgb(85, 0, 0, 0), Math.Max(4f, r * 0.032f)))
            {
                sh.StartCap = LineCap.Round; sh.EndCap = LineCap.Round;
                g.DrawLine(sh, 3f * s + liftShift, -r * 0.16f + 6f * s, -r * 0.08f + liftShift, armLen + 6f * s);
            }

            RectangleF cwR = new RectangleF(-r * 0.055f, -r * 0.24f, r * 0.11f, r * 0.14f);
            using (GraphicsPath cwp = Gfx.RoundRect(cwR, 3f * s))
            using (SolidBrush cwb = new SolidBrush(Color.FromArgb(240, 62, 66, 78)))
                g.FillPath(cwb, cwp);

            using (Pen wand = new Pen(Color.FromArgb(235, 212, 218, 228), Math.Max(3.5f, r * 0.026f)))
            {
                wand.StartCap = LineCap.Round; wand.EndCap = LineCap.Round;
                g.DrawLine(wand, 0f, -r * 0.14f, 0f, armLen * 0.84f);
                g.DrawLine(wand, 0f, armLen * 0.84f, -r * 0.11f, armLen);
            }

            GraphicsState hst = g.Save();
            g.TranslateTransform(-r * 0.11f, armLen);
            g.RotateTransform(24f);
            RectangleF headR = new RectangleF(-r * 0.042f, -r * 0.02f, r * 0.084f, r * 0.135f);
            using (GraphicsPath hp = Gfx.RoundRect(headR, 3f * s))
            using (SolidBrush hb = new SolidBrush(Color.FromArgb(250, 32, 35, 44)))
            using (Pen hr = new Pen(Color.FromArgb(110, 255, 255, 255), 1f))
            {
                g.FillPath(hb, hp);
                g.DrawPath(hr, hp);
            }
            g.Restore(hst);
            g.Restore(ast);

            using (SolidBrush cap = new SolidBrush(Color.FromArgb(235, 218, 224, 236)))
                g.FillEllipse(cap, px - pivotR * 0.36f, py - pivotR * 0.36f, pivotR * 0.72f, pivotR * 0.72f);
        }

        #endregion

        #region Stage 3: Ambient Desk-Lounge Clock + 240-Point Silk Waveform

        private void EnsureAmbientCardCache(Graphics measureG, float maxStageW, Color accent, float s, bool portrait)
        {
            string title = _track.HasTrack ? (_track.Title ?? "Spotify") : Lang.T("status.idle");
            string artist = _track.HasTrack ? (_track.Artist ?? "") : Lang.T("fs.idle.sub");
            string key = title + "|" + artist + "|" + _fontsForFamily.ToString() + "|" + ((int)Math.Round(maxStageW)).ToString() + "|" + (portrait ? "P" : "L");

            if (!_ambientCardDirty && _ambientCardCache != null &&
                Math.Abs(_ambientCardScale - s) < 0.01f &&
                _ambientCardAccent.ToArgb() == accent.ToArgb() &&
                string.Equals(_ambientCardKey, key, StringComparison.Ordinal))
                return;

            if (_ambientCardCache != null) _ambientCardCache.Dispose();

            float thumbSz = (portrait ? 74f : 68f) * s;
            float pad = 12f * s;
            float maxCardInner = maxStageW - thumbSz - pad * 2f - 30f * s;
            float textMaxW = Math.Max(140f * s, Math.Min(maxCardInner, Math.Min(maxStageW * (portrait ? 0.72f : 0.56f), 520f * s)));
            float titleW = Math.Min(textMaxW, MeasureDisplayWidth(measureG, title, _fArtist));
            float artW = Math.Min(textMaxW, MeasureDisplayWidth(measureG, artist, _fArtistSm));
            float innerTextW = Math.Max(150f * s, Math.Min(textMaxW, Math.Max(titleW, artW) + 8f * s));
            int cardW = (int)Math.Ceiling(pad + thumbSz + 16f * s + innerTextW + pad + 10f * s);
            int cardH = (int)Math.Ceiling(thumbSz + pad * 2f);

            Bitmap bmp = new Bitmap(cardW + 2, cardH + 2, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                RectangleF cardR = new RectangleF(1f, 1f, cardW, cardH);

                using (GraphicsPath cp = Gfx.RoundRect(cardR, 18f * s))
                using (SolidBrush cb = new SolidBrush(Color.FromArgb(140, 14, 16, 22)))
                using (Pen cr = new Pen(Color.FromArgb(40, 255, 255, 255), 1f))
                {
                    g.FillPath(cb, cp);
                    g.DrawPath(cr, cp);
                }

                RectangleF thumbR = new RectangleF(cardR.X + pad, cardR.Y + pad, thumbSz, thumbSz);
                using (GraphicsPath tp = Gfx.RoundRect(thumbR, 11f * s))
                {
                    GraphicsState ts = g.Save();
                    g.SetClip(tp);
                    using (SolidBrush fb = new SolidBrush(Gfx.Lerp(Color.FromArgb(255, 24, 26, 34), accent, 0.25f)))
                        g.FillRectangle(fb, thumbR);
                    if (_cover != null) DrawCoverFitted(g, _cover, thumbR);
                    else DrawIdleEmblem(g, thumbR, accent);
                    g.Restore(ts);
                    using (Pen tr = new Pen(Color.FromArgb(46, 255, 255, 255), 1f)) g.DrawPath(tr, tp);
                }

                float tx = thumbR.Right + 16f * s;
                DrawDisplayText(g, title, _fArtist, Color.FromArgb(250, 248, 250, 254),
                    new RectangleF(tx, thumbR.Y + 6f * s, innerTextW, 30f * s), StringAlignment.Near, StringAlignment.Center, true);
                DrawDisplayText(g, artist, _fArtistSm, Color.FromArgb(178, 192, 198, 214),
                    new RectangleF(tx, thumbR.Y + 36f * s, innerTextW, 24f * s), StringAlignment.Near, StringAlignment.Center, true);
            }

            _ambientCardCache = bmp;
            _ambientCardKey = key;
            _ambientCardScale = s;
            _ambientCardAccent = accent;
            _ambientCardDirty = false;
        }

        private void DrawAmbientStage(Graphics g, RectangleF stage, int fullW, Color accent, float s, bool portrait)
        {
            float waveH = portrait
                ? Math.Min(250f * s, stage.Height * 0.30f)
                : Math.Min(170f * s, stage.Height * 0.38f);
            RectangleF waveRect = new RectangleF(0f, stage.Bottom - waveH, fullW, waveH);
            DrawAmbientSilkWave(g, waveRect, accent, s);

            DateTime now = DateTime.Now;
            string clockTxt = now.ToString("HH:mm");
            CultureInfo ci = new CultureInfo(Lang.Current == "de" ? "de-DE" : "en-US");
            string dateTxt = now.ToString(Lang.Current == "de" ? "dddd, d. MMMM" : "dddd, MMMM d", ci);

            float upperH = stage.Height - waveH * (portrait ? 0.88f : 0.72f);
            float blockH = (portrait ? 310f : 278f) * s;
            float topY = stage.Y + Math.Max(0f, (upperH - blockH) * (portrait ? 0.54f : 0.42f));

            RectangleF clockR = new RectangleF(stage.X, topY, stage.Width, 146f * s);
            DrawDisplayText(g, clockTxt, _fClock, Color.FromArgb(115, 0, 0, 0),
                new RectangleF(clockR.X, clockR.Y + 3f * s, clockR.Width, clockR.Height), StringAlignment.Center, StringAlignment.Center, false);
            DrawDisplayText(g, clockTxt, _fClock, Color.FromArgb(250, 248, 250, 254),
                clockR, StringAlignment.Center, StringAlignment.Center, false);

            RectangleF dateR = new RectangleF(stage.X, clockR.Bottom - 6f * s, stage.Width, 32f * s);
            DrawDisplayText(g, dateTxt, _fDate, Color.FromArgb(135, 0, 0, 0),
                new RectangleF(dateR.X, dateR.Y + 2f * s, dateR.Width, dateR.Height), StringAlignment.Center, StringAlignment.Center, false);
            DrawDisplayText(g, dateTxt, _fDate, Color.FromArgb(230, 236, 240, 248),
                dateR, StringAlignment.Center, StringAlignment.Center, false);

            EnsureAmbientCardCache(g, stage.Width, TargetAccent(), s, portrait);
            if (_ambientCardCache != null)
            {
                int cx = (int)Math.Round(stage.X + (stage.Width - _ambientCardCache.Width) * 0.5f);
                int cy = (int)Math.Round(dateR.Bottom + (portrait ? 34f : 24f) * s);
                g.DrawImageUnscaled(_ambientCardCache, cx, cy);
            }
        }

        private void DrawAmbientSilkWave(Graphics g, RectangleF r, Color accent, float s)
        {
            float cy = r.Y + r.Height * 0.56f;
            float maxAmp = r.Height * 0.44f;
            float amp = Math.Max(3.5f * s, _waveDispAmp * maxAmp);
            float echoAmp = Math.Max(2.5f * s, _waveEchoAmp * maxAmp * 0.85f);
            float ph = _waveFlowPhase;

            PixelOffsetMode oldPom = g.PixelOffsetMode;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            BuildWavePoints(_waveBuf, r.X, r.Width, cy, echoAmp, ph * 0.72f + 1.4f, 1.85f, 0.30f);
            using (Pen pEcho = new Pen(Gfx.WithA(accent, 76), Math.Max(1.6f, 2.0f * s)))
            {
                pEcho.LineJoin = LineJoin.Round; pEcho.StartCap = LineCap.Round; pEcho.EndCap = LineCap.Round;
                g.DrawLines(pEcho, _waveBuf);
            }

            BuildWavePoints(_waveBuf, r.X, r.Width, cy, amp, ph, 2.25f, 0.34f + _waveRipple * 0.28f);

            int n = _waveBuf.Length;
            for (int i = 0; i < n; i++) _wavePoly[i] = _waveBuf[i];
            _wavePoly[n] = new PointF(r.Right, r.Bottom);
            _wavePoly[n + 1] = new PointF(r.X, r.Bottom);

            using (LinearGradientBrush fb = new LinearGradientBrush(
                new RectangleF(r.X, cy - maxAmp, r.Width, maxAmp + (r.Bottom - cy) + 2f),
                Gfx.WithA(accent, Gfx.Clamp((int)(56f * (0.28f + 0.72f * _waveDispAmp)), 0, 255)),
                Gfx.WithA(accent, 0),
                90f))
            {
                g.FillPolygon(fb, _wavePoly);
            }

            using (Pen pHalo = new Pen(Gfx.WithA(accent, 66), Math.Max(4f, 5.2f * s)))
            using (Pen pMain = new Pen(Gfx.WithA(Gfx.Lighten(accent, 0.16f), 236), Math.Max(2.2f, 2.7f * s)))
            using (Pen pRidge = new Pen(Color.FromArgb(152, 255, 255, 255), Math.Max(1f, 1.1f * s)))
            {
                pHalo.LineJoin = LineJoin.Round; pHalo.StartCap = LineCap.Round; pHalo.EndCap = LineCap.Round;
                pMain.LineJoin = LineJoin.Round; pMain.StartCap = LineCap.Round; pMain.EndCap = LineCap.Round;
                pRidge.LineJoin = LineJoin.Round; pRidge.StartCap = LineCap.Round; pRidge.EndCap = LineCap.Round;
                g.DrawLines(pHalo, _waveBuf);
                g.DrawLines(pMain, _waveBuf);
                g.DrawLines(pRidge, _waveBuf);
            }

            g.PixelOffsetMode = oldPom;
        }

        private static void BuildWavePoints(PointF[] buf, float x0, float w, float cy, float amp, float phase, float freq, float harm)
        {
            int n = buf.Length;
            float inv = 1f / (n - 1);
            const float twoPi = (float)(Math.PI * 2.0);
            for (int i = 0; i < n; i++)
            {
                float u = i * inv;
                float env = (float)Math.Sin(u * Math.PI);
                env = env * (float)Math.Sqrt(env);
                float a = u * twoPi * freq;
                float y = (float)(Math.Sin(a - phase) * 0.68
                    + Math.Sin(a * 1.92f + phase * 1.35f) * (0.24 * harm + 0.14)
                    + Math.Cos(a * 3.1f - phase * 0.85f) * (0.12 * harm));
                buf[i] = new PointF(x0 + u * w, cy + y * amp * env);
            }
        }

        #endregion

        #region Shared Image Helpers

        private static void DrawCoverFitted(Graphics g, Bitmap bmp, RectangleF dst)
        {
            if (bmp == null) return;
            InterpolationMode oldMode = g.InterpolationMode;
            PixelOffsetMode oldPom = g.PixelOffsetMode;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float srcAsp = bmp.Width / (float)Math.Max(1, bmp.Height);
            float dstAsp = dst.Width / Math.Max(1f, dst.Height);
            RectangleF src;
            if (srcAsp > dstAsp)
            {
                float sw = bmp.Height * dstAsp;
                src = new RectangleF((bmp.Width - sw) * 0.5f, 0f, sw, bmp.Height);
            }
            else
            {
                float sh = bmp.Width / dstAsp;
                src = new RectangleF(0f, (bmp.Height - sh) * 0.5f, bmp.Width, sh);
            }
            using (ImageAttributes ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(bmp,
                    new PointF[] { new PointF(dst.X, dst.Y), new PointF(dst.Right, dst.Y), new PointF(dst.X, dst.Bottom) },
                    src, GraphicsUnit.Pixel, ia);
            }
            g.PixelOffsetMode = oldPom;
            g.InterpolationMode = oldMode;
        }

        private static void DrawIdleEmblem(Graphics g, RectangleF r, Color accent)
        {
            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            float orbR = Math.Min(r.Width, r.Height) * 0.22f;
            using (SolidBrush ob = new SolidBrush(Gfx.WithA(accent, 215)))
                g.FillEllipse(ob, cx - orbR, cy - orbR, orbR * 2f, orbR * 2f);

            Color ink = Gfx.ContrastText(accent);
            using (Pen wp = new Pen(Gfx.WithA(ink, 230), Math.Max(2.2f, orbR * 0.14f)))
            {
                wp.StartCap = LineCap.Round; wp.EndCap = LineCap.Round;
                g.DrawArc(wp, cx - orbR * 0.56f, cy - orbR * 0.42f, orbR * 1.12f, orbR * 0.65f, 224, 92);
                g.DrawArc(wp, cx - orbR * 0.44f, cy - orbR * 0.12f, orbR * 0.88f, orbR * 0.54f, 224, 92);
                g.DrawArc(wp, cx - orbR * 0.32f, cy + orbR * 0.16f, orbR * 0.64f, orbR * 0.42f, 224, 92);
            }
        }

        #endregion

        #region Bottom Interactive Control Dock (Seek Bar + Transport + Live Volume)

        private void DrawBottomDock(Graphics g, RectangleF dock, Color accent, float s, bool stacked)
        {
            float barRowY = dock.Y + 14f * s;
            float timeW = 54f * s;
            float barX = dock.X + timeW + 12f * s;
            float barW = dock.Width - (timeW + 12f * s) * 2f;
            float barH = (5f + _seekHov * 3f) * s;

            _seekTrackRect = new RectangleF(barX, barRowY - barH * 0.5f, barW, barH);
            _seekHitRect = new RectangleF(barX - 8f * s, barRowY - 15f * s, barW + 16f * s, 30f * s);

            double posSec = CurrentPositionSec();
            double durSec = _timeline.HasTimeline ? _timeline.DurationSec : 0.0;
            float prog = _timeline.HasTimeline ? Gfx.Clamp01((float)(posSec / Math.Max(1.0, durSec))) : 0f;

            string leftTime = _timeline.HasTimeline ? FormatTime(posSec) : "--:--";
            string rightTime = _timeline.HasTimeline ? FormatTime(durSec) : "--:--";
            Color timeCol = Color.FromArgb(185, 198, 204, 218);

            DrawDisplayText(g, leftTime, _fTime, timeCol, new RectangleF(dock.X, barRowY - 12f * s, timeW, 24f * s), StringAlignment.Far, StringAlignment.Center, false);
            DrawDisplayText(g, rightTime, _fTime, timeCol, new RectangleF(barX + barW + 12f * s, barRowY - 12f * s, timeW, 24f * s), StringAlignment.Near, StringAlignment.Center, false);

            using (GraphicsPath tp = Gfx.RoundRect(_seekTrackRect, barH * 0.5f))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
                g.FillPath(tb, tp);

            if (_seekHovering && !_draggingSeek && _timeline.HasTimeline)
            {
                float hw = barW * Gfx.Clamp01(_seekHoverFrac);
                if (hw > 1f)
                {
                    using (GraphicsPath hp = Gfx.RoundRect(new RectangleF(barX, _seekTrackRect.Y, hw, barH), barH * 0.5f))
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(42, 255, 255, 255)))
                        g.FillPath(hb, hp);
                }
            }

            float fillW = barW * prog;
            if (fillW > 1f)
            {
                RectangleF fillR = new RectangleF(barX, _seekTrackRect.Y, Math.Max(barH, fillW), barH);
                using (GraphicsPath fp = Gfx.RoundRect(fillR, barH * 0.5f))
                using (LinearGradientBrush fb = new LinearGradientBrush(
                    new RectangleF(barX, _seekTrackRect.Y, Math.Max(8f, barW), barH),
                    Gfx.WithA(accent, 232),
                    Gfx.Lighten(accent, 0.22f),
                    0f))
                {
                    g.FillPath(fb, fp);
                }
            }

            if (_timeline.HasTimeline)
            {
                float thumbR = (4.5f + _seekHov * 3.5f) * s;
                float kx = barX + fillW;
                if (_seekHov > 0.05f)
                {
                    using (SolidBrush glow = new SolidBrush(Gfx.WithA(accent, Gfx.Clamp((int)(78 * _seekHov), 0, 255))))
                        g.FillEllipse(glow, kx - thumbR * 1.65f, barRowY - thumbR * 1.65f, thumbR * 3.3f, thumbR * 3.3f);
                }
                using (SolidBrush kb = new SolidBrush(Color.FromArgb(255, 252, 253, 255)))
                    g.FillEllipse(kb, kx - thumbR, barRowY - thumbR, thumbR * 2f, thumbR * 2f);

                if (_seekHovering && !_draggingSeek && durSec > 1.0)
                {
                    string hTime = FormatTime(_seekHoverFrac * durSec);
                    float bw = 46f * s;
                    float bh = 22f * s;
                    float bx = Math.Max(barX, Math.Min(barX + barW - bw, barX + barW * _seekHoverFrac - bw * 0.5f));
                    RectangleF tipR = new RectangleF(bx, barRowY - bh - 12f * s, bw, bh);
                    using (GraphicsPath tipP = Gfx.RoundRect(tipR, 6f * s))
                    using (SolidBrush tipBg = new SolidBrush(Color.FromArgb(228, 18, 20, 26)))
                    using (Pen tipRim = new Pen(Color.FromArgb(55, 255, 255, 255), 1f))
                    {
                        g.FillPath(tipBg, tipP);
                        g.DrawPath(tipRim, tipP);
                    }
                    DrawDisplayText(g, hTime, _fBadge, Color.FromArgb(245, 245, 248, 255),
                        tipR, StringAlignment.Center, StringAlignment.Center, false);
                }
            }

            float ctrlY = dock.Y + (stacked ? 82f : 76f) * s;

            if (!stacked && _stage != FullscreenStage.Ambient)
            {
                string clockStr = DateTime.Now.ToString("HH:mm");
                DrawDisplayText(g, clockStr, _fVol, Color.FromArgb(140, 186, 192, 208),
                    new RectangleF(dock.X + 4f * s, ctrlY - 14f * s, 90f * s, 28f * s), StringAlignment.Near, StringAlignment.Center, false);
            }

            float pSz = (stacked ? 60f : 56f) * s;
            float sSz = (stacked ? 44f : 42f) * s;
            float eSz = (stacked ? 38f : 36f) * s;
            float gGap = (stacked ? 16f : 14f) * s;
            float eGap = (stacked ? 18f : 16f) * s;
            // Anchor the primary Play/Pause button dead-center so it aligns vertically with Cover, Vinyl spindle, Clock, and Top Switcher
            float midX = dock.X + dock.Width * 0.5f;
            float playX = midX - pSz * 0.5f;
            float prevX = playX - gGap - sSz;
            float shufX = prevX - eGap - eSz;
            float nextX = midX + pSz * 0.5f + gGap;
            float repX = nextX + sSz + eGap;
            float likeX = repX + eSz + eGap;

            _ctrlRects[3] = new RectangleF(shufX, ctrlY - eSz * 0.5f, eSz, eSz);
            _ctrlRects[0] = new RectangleF(prevX, ctrlY - sSz * 0.5f, sSz, sSz);
            _ctrlRects[1] = new RectangleF(playX, ctrlY - pSz * 0.5f, pSz, pSz);
            _ctrlRects[2] = new RectangleF(nextX, ctrlY - sSz * 0.5f, sSz, sSz);
            _ctrlRects[4] = new RectangleF(repX, ctrlY - eSz * 0.5f, eSz, eSz);
            _ctrlRects[5] = new RectangleF(likeX, ctrlY - eSz * 0.5f, eSz, eSz);

            bool playing = _track.HasTrack && _track.IsPlaying;
            DrawTransportButton(g, 3, _ctrlRects[3], false, accent, s, playing);
            DrawTransportButton(g, 0, _ctrlRects[0], false, accent, s, playing);
            DrawTransportButton(g, 1, _ctrlRects[1], true, accent, s, playing);
            DrawTransportButton(g, 2, _ctrlRects[2], false, accent, s, playing);
            DrawTransportButton(g, 4, _ctrlRects[4], false, accent, s, playing);
            DrawTransportButton(g, 5, _ctrlRects[5], false, accent, s, playing);

            float volRowY = stacked ? (dock.Y + 152f * s) : ctrlY;
            float volPctW = 48f * s;
            float muteSz = 32f * s;
            float volSliderW;
            float muteX, sliderX, pctX;
            if (stacked)
            {
                volSliderW = Math.Max(140f * s, Math.Min(320f * s, dock.Width * 0.56f));
                float volTotalW = muteSz + 12f * s + volSliderW + 12f * s + volPctW;
                muteX = dock.X + (dock.Width - volTotalW) * 0.5f;
                sliderX = muteX + muteSz + 12f * s;
                pctX = sliderX + volSliderW + 12f * s;
            }
            else
            {
                volSliderW = Math.Min(148f * s, dock.Width * 0.19f);
                float rightEnd = dock.Right - 4f * s;
                pctX = rightEnd - volPctW;
                sliderX = pctX - 10f * s - volSliderW;
                muteX = sliderX - 10f * s - muteSz;
            }

            _muteBtnRect = new RectangleF(muteX, volRowY - muteSz * 0.5f, muteSz, muteSz);
            float vBarH = (5f + _volHov * 2.5f) * s;
            _volTrackRect = new RectangleF(sliderX, volRowY - vBarH * 0.5f, volSliderW, vBarH);
            _volHitRect = new RectangleF(sliderX - 6f * s, volRowY - 15f * s, volSliderW + 12f * s, 30f * s);

            if (_muteHov > 0.02f)
            {
                using (SolidBrush mb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(34 * _muteHov), 0, 255), 255, 255, 255)))
                    g.FillEllipse(mb, Gfx.Inset(_muteBtnRect, -2f * _muteHov * s));
            }
            Color spkCol = _muted
                ? Color.FromArgb(235, 240, 102, 112)
                : Gfx.Lerp(Color.FromArgb(255, 198, 204, 218), Color.White, _muteHov);
            DrawSpeakerIcon(g, _muteBtnRect.X + _muteBtnRect.Width * 0.5f, volRowY, s, spkCol, _muted, _dispVol);

            using (GraphicsPath vp = Gfx.RoundRect(_volTrackRect, vBarH * 0.5f))
            using (SolidBrush vb = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
                g.FillPath(vb, vp);

            float effVol = _volFound ? (_muted ? 0f : _dispVol) : 0f;
            float vFillW = volSliderW * effVol;
            if (vFillW > 1f)
            {
                RectangleF vfr = new RectangleF(sliderX, _volTrackRect.Y, Math.Max(vBarH, vFillW), vBarH);
                using (GraphicsPath vfp = Gfx.RoundRect(vfr, vBarH * 0.5f))
                using (SolidBrush vfb = new SolidBrush(Gfx.WithA(accent, 238)))
                    g.FillPath(vfb, vfp);
            }

            float vThumbR = (4.5f + _volHov * 2.8f) * s;
            float vkx = sliderX + vFillW;
            using (SolidBrush vkb = new SolidBrush(Color.FromArgb(252, 250, 252, 255)))
                g.FillEllipse(vkb, vkx - vThumbR, volRowY - vThumbR, vThumbR * 2f, vThumbR * 2f);

            string volTxt = !_volFound ? "--" : (_muted ? Lang.T("osd.muted") : (((int)Math.Round(_dispVol * 100f)).ToString() + "%"));
            Color volTxtCol = _muted ? Color.FromArgb(228, 240, 114, 122) : Color.FromArgb(225, 232, 236, 244);
            DrawDisplayText(g, volTxt, _fVol, volTxtCol, new RectangleF(pctX, volRowY - 14f * s, volPctW, 28f * s), StringAlignment.Far, StringAlignment.Center, false);
        }

        private void DrawTransportButton(Graphics g, int which, RectangleF r, bool primary, Color accent, float s, bool playing)
        {
            float hovT = _ctrlHov[which];
            float sp = _ctrlSp[which];
            float pressT = _ctrlPress[which];
            float kick = _ctrlKick[which];
            float ripple = _ctrlRipple[which];

            bool smartShuffle = (which == 3 && _extras.ShuffleMode == ShuffleModeState.Smart);
            bool shuffleOn = (which == 3 && (_extras.ShuffleActive || _extras.ShuffleMode != ShuffleModeState.Off));
            bool repeatOn = (which == 4 && _extras.RepeatMode != RepeatModeState.None);
            bool liked = (which == 5 && _track.HasTrack && _likedTracks.Contains(CurrentTrackLikeKey()));
            Color heartRose = Color.FromArgb(255, 244, 68, 104);

            float grow = (sp * (primary ? 3.2f : 2.6f) - pressT * (primary ? 3.5f : 2.8f)) * s;
            RectangleF dr = Gfx.Inset(r, -grow);

            if ((primary || smartShuffle || liked) && hovT > 0.02f)
            {
                Color hCol = liked ? heartRose : accent;
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(hCol, Gfx.Clamp((int)(56f * hovT), 0, 255))))
                    g.FillEllipse(halo, Gfx.Inset(dr, -4.5f * hovT * s));
            }

            Color bg;
            if (primary)
            {
                bg = Gfx.Lerp(accent, Gfx.Lighten(accent, 0.14f), hovT);
                if (pressT > 0.01f) bg = Gfx.Lerp(bg, Gfx.Darken(bg, 0.12f), pressT);
            }
            else if (shuffleOn || repeatOn)
            {
                bg = Gfx.WithA(accent, Gfx.Clamp((int)(34f + 42f * hovT), 0, 255));
            }
            else if (liked)
            {
                bg = Gfx.WithA(heartRose, Gfx.Clamp((int)(34f + 42f * hovT), 0, 255));
            }
            else
            {
                bg = Color.FromArgb(Gfx.Clamp((int)(18f + 38f * hovT), 0, 255), 255, 255, 255);
            }

            Color fg;
            if (primary) fg = Gfx.ContrastText(accent);
            else if (shuffleOn || repeatOn) fg = Gfx.Lerp(accent, Gfx.Lighten(accent, 0.22f), hovT);
            else if (liked) fg = Gfx.Lerp(heartRose, Gfx.Lighten(heartRose, 0.16f), hovT);
            else fg = Gfx.Lerp(Color.FromArgb(255, 206, 212, 224), Color.White, hovT);

            using (SolidBrush br = new SolidBrush(bg)) g.FillEllipse(br, dr);

            if (ripple > 0.001f && ripple < 1f)
            {
                float rEased = Gfx.EaseOutCubic(ripple);
                float rRad = (dr.Width * 0.5f) * (0.25f + rEased * 0.85f);
                int rA = Gfx.Clamp((int)((1f - ripple) * 95f), 0, 255);
                if (rA > 1)
                {
                    Color rCol = (which == 5 && liked) ? heartRose : ((shuffleOn || repeatOn) ? accent : Color.White);
                    GraphicsState rst = g.Save();
                    using (GraphicsPath clip = new GraphicsPath())
                    {
                        clip.AddEllipse(dr);
                        g.SetClip(clip, CombineMode.Intersect);
                        using (SolidBrush rb = new SolidBrush(Color.FromArgb(rA, rCol)))
                            g.FillEllipse(rb, dr.X + dr.Width * 0.5f - rRad, dr.Y + dr.Height * 0.5f - rRad, rRad * 2f, rRad * 2f);
                    }
                    g.Restore(rst);
                }
            }

            if (!primary && hovT > 0.02f)
            {
                Color rimCol = liked ? heartRose : ((shuffleOn || repeatOn) ? accent : Color.White);
                using (Pen rim = new Pen(Gfx.WithA(rimCol, Gfx.Clamp((int)(88f * hovT), 0, 255)), 1f))
                    g.DrawEllipse(rim, dr);
            }

            float cx = dr.X + dr.Width * 0.5f;
            float cy = dr.Y + dr.Height * 0.5f;
            float skipNudge = (which == 0 ? (-sp * 1.8f - kick * 3.2f) : (which == 2 ? (sp * 1.8f + kick * 3.2f) : 0f)) * s;
            float iconBase = (primary ? 1.55f : 1.32f) * s;
            float iconScale = iconBase * (1f + sp * 0.16f - pressT * 0.14f + (which == 5 ? _heartPop : 0f));

            GraphicsState ist = g.Save();
            g.TranslateTransform(cx + skipNudge, cy);
            g.ScaleTransform(iconScale, iconScale);

            using (SolidBrush ib = new SolidBrush(fg))
            {
                if (which == 0)
                {
                    g.FillRectangle(ib, -5.0f, -4.6f, 1.9f, 9.2f);
                    FillTriangle(g, ib, -2.5f, -4.6f, 7.0f, 9.2f, true);
                }
                else if (which == 2)
                {
                    FillTriangle(g, ib, -4.5f, -4.6f, 7.0f, 9.2f, false);
                    g.FillRectangle(ib, 3.1f, -4.6f, 1.9f, 9.2f);
                }
                else if (which == 1)
                {
                    if (playing)
                    {
                        g.FillRectangle(ib, -4.1f, -5.0f, 2.9f, 10.0f);
                        g.FillRectangle(ib, 1.2f, -5.0f, 2.9f, 10.0f);
                    }
                    else
                    {
                        FillTriangle(g, ib, -3.2f, -5.4f, 8.6f, 10.8f, false);
                    }
                }
                else if (which == 3)
                {
                    if (smartShuffle)
                    {
                        GraphicsState shSt = g.Save();
                        g.TranslateTransform(1.0f, -0.2f);
                        g.ScaleTransform(0.88f, 0.88f);
                        DrawShuffleGlyph(g, fg, 0f);
                        g.Restore(shSt);

                        GraphicsState spkSt = g.Save();
                        g.TranslateTransform(-4.3f, -3.7f);
                        float spkSc = 1f + _smartSparklePop * 0.85f;
                        g.ScaleTransform(spkSc, spkSc);
                        g.RotateTransform(_smartSparklePop * 42f);
                        float R = 2.95f, rIn = 0.82f;
                        PointF[] star = new PointF[]
                        {
                            new PointF(0f, -R), new PointF(rIn, -rIn), new PointF(R, 0f), new PointF(rIn, rIn),
                            new PointF(0f, R), new PointF(-rIn, rIn), new PointF(-R, 0f), new PointF(-rIn, -rIn)
                        };
                        using (SolidBrush sb = new SolidBrush(Gfx.Lerp(fg, Color.White, 0.35f)))
                            g.FillPolygon(sb, star);
                        g.Restore(spkSt);
                        g.FillEllipse(ib, -1.1f, 4.1f, 2.2f, 2.2f);
                    }
                    else
                    {
                        DrawShuffleGlyph(g, fg, shuffleOn ? -0.9f : 0f);
                        if (shuffleOn) g.FillEllipse(ib, -1.1f, 3.9f, 2.2f, 2.2f);
                    }
                }
                else if (which == 4)
                {
                    float yOff = repeatOn ? -0.7f : 0f;
                    using (Pen rp = new Pen(fg, 1.35f))
                    {
                        rp.StartCap = LineCap.Round; rp.EndCap = LineCap.Round; rp.LineJoin = LineJoin.Round;
                        g.DrawArc(rp, -4.8f, -3.4f + yOff, 3.2f, 3.6f, 180, 90);
                        g.DrawLine(rp, -3.2f, -3.4f + yOff, 3.4f, -3.4f + yOff);
                        g.DrawLine(rp, 2.0f, -4.8f + yOff, 3.8f, -3.4f + yOff);
                        g.DrawLine(rp, 2.0f, -2.0f + yOff, 3.8f, -3.4f + yOff);

                        g.DrawArc(rp, 1.6f, -0.2f + yOff, 3.2f, 3.6f, 0, 90);
                        g.DrawLine(rp, 3.2f, 3.4f + yOff, -3.4f, 3.4f + yOff);
                        g.DrawLine(rp, -2.0f, 2.0f + yOff, -3.8f, 3.4f + yOff);
                        g.DrawLine(rp, -2.0f, 4.8f + yOff, -3.8f, 3.4f + yOff);
                    }
                    if (_extras.RepeatMode == RepeatModeState.Track)
                    {
                        using (Pen p1 = new Pen(fg, 1.25f))
                        {
                            p1.StartCap = LineCap.Round; p1.EndCap = LineCap.Round;
                            g.DrawLine(p1, 0f, -1.5f + yOff, 0f, 1.6f + yOff);
                            g.DrawLine(p1, -0.9f, -0.9f + yOff, 0f, -1.5f + yOff);
                        }
                    }
                    if (repeatOn) g.FillEllipse(ib, -1.1f, 4.2f, 2.2f, 2.2f);
                }
                else if (which == 5)
                {
                    using (GraphicsPath hp = CreateHeartPath())
                    {
                        if (liked) g.FillPath(ib, hp);
                        else
                        {
                            using (Pen hpen = new Pen(fg, 1.35f))
                            {
                                hpen.LineJoin = LineJoin.Round;
                                g.DrawPath(hpen, hp);
                            }
                        }
                    }
                }
            }
            g.Restore(ist);
        }

        private static void DrawShuffleGlyph(Graphics g, Color fg, float yOff)
        {
            using (Pen sp = new Pen(fg, 1.38f))
            {
                sp.StartCap = LineCap.Round; sp.EndCap = LineCap.Round; sp.LineJoin = LineJoin.Round;
                g.DrawBezier(sp, -4.4f, -2.6f + yOff, -0.8f, -2.6f + yOff, 0.8f, 2.6f + yOff, 4.4f, 2.6f + yOff);
                g.DrawBezier(sp, -4.4f, 2.6f + yOff, -0.8f, 2.6f + yOff, 0.8f, -2.6f + yOff, 4.4f, -2.6f + yOff);
                g.DrawLine(sp, 2.9f, -4.1f + yOff, 4.7f, -2.6f + yOff);
                g.DrawLine(sp, 2.9f, -1.1f + yOff, 4.7f, -2.6f + yOff);
                g.DrawLine(sp, 2.9f, 1.1f + yOff, 4.7f, 2.6f + yOff);
                g.DrawLine(sp, 2.9f, 4.1f + yOff, 4.7f, 2.6f + yOff);
            }
        }

        private static GraphicsPath CreateHeartPath()
        {
            GraphicsPath p = new GraphicsPath();
            p.AddBezier(0f, -1.7f, -0.4f, -4.4f, -4.9f, -4.2f, -4.9f, -0.6f);
            p.AddBezier(-4.9f, -0.6f, -4.9f, 2.0f, -1.8f, 3.6f, 0f, 5.0f);
            p.AddBezier(0f, 5.0f, 1.8f, 3.6f, 4.9f, 2.0f, 4.9f, -0.6f);
            p.AddBezier(4.9f, -0.6f, 4.9f, -4.2f, 0.4f, -4.4f, 0f, -1.7f);
            p.CloseFigure();
            return p;
        }

        private static void DrawSpeakerIcon(Graphics g, float cx, float cy, float s, Color c, bool muted, float vol)
        {
            GraphicsState st = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(s, s);
            PointF[] cone = new PointF[]
            {
                new PointF(-7.5f, -2.6f), new PointF(-4.2f, -2.6f),
                new PointF(-0.8f, -5.6f), new PointF(-0.8f, 5.6f),
                new PointF(-4.2f, 2.6f), new PointF(-7.5f, 2.6f)
            };
            using (SolidBrush sb = new SolidBrush(c)) g.FillPolygon(sb, cone);
            using (Pen p = new Pen(c, 1.55f))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                if (muted || vol <= 0.005f)
                {
                    g.DrawLine(p, 2.2f, -3.0f, 7.2f, 3.0f);
                    g.DrawLine(p, 7.2f, -3.0f, 2.2f, 3.0f);
                }
                else
                {
                    if (vol > 0.05f) g.DrawArc(p, -1.0f, -3.4f, 5.4f, 6.8f, -50, 100);
                    if (vol > 0.45f) g.DrawArc(p, -1.0f, -5.8f, 8.8f, 11.6f, -52, 104);
                }
            }
            g.Restore(st);
        }

        private static void FillTriangle(Graphics g, Brush br, float x, float y, float w, float h, bool left)
        {
            PointF[] pts = left
                ? new PointF[] { new PointF(x + w, y), new PointF(x, y + h * 0.5f), new PointF(x + w, y + h) }
                : new PointF[] { new PointF(x, y), new PointF(x + w, y + h * 0.5f), new PointF(x, y + h) };
            g.FillPolygon(br, pts);
        }

        #endregion

        #region Display Typography Helpers

        private static void DrawDisplayText(Graphics g, string text, Font font, Color color, RectangleF rect, StringAlignment hAlign, StringAlignment vAlign, bool ellipsis)
        {
            if (string.IsNullOrEmpty(text) || font == null || color.A <= 4) return;
            g.TextRenderingHint = (font.Size >= 24f || Gfx.ActiveFont == AppFont.Doto)
                ? TextRenderingHint.AntiAlias
                : TextRenderingHint.AntiAliasGridFit;
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap;
                if (!ellipsis) sf.FormatFlags |= StringFormatFlags.NoClip;
                sf.Alignment = hAlign;
                sf.LineAlignment = vAlign;
                sf.Trimming = ellipsis ? StringTrimming.EllipsisCharacter : StringTrimming.None;
                using (SolidBrush br = new SolidBrush(color))
                {
                    g.DrawString(text, font, br, rect, sf);
                }
            }
        }

        private static float DrawWrappedHeroTitle(Graphics g, string text, Font font, Color color, RectangleF rect, StringAlignment hAlign, int maxLines)
        {
            if (string.IsNullOrEmpty(text) || font == null || color.A <= 4) return 0f;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            float lineH = font.GetHeight(g);
            float maxH = Math.Min(rect.Height, lineH * maxLines + 4f);
            RectangleF drawR = new RectangleF(rect.X, rect.Y, rect.Width, maxH);
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.Alignment = hAlign;
                sf.LineAlignment = StringAlignment.Near;
                sf.Trimming = StringTrimming.EllipsisWord;
                sf.FormatFlags &= ~StringFormatFlags.NoWrap;
                SizeF measured = g.MeasureString(text, font, new SizeF(drawR.Width, maxH), sf);
                using (SolidBrush br = new SolidBrush(color))
                {
                    g.DrawString(text, font, br, drawR, sf);
                }
                return Math.Min(maxH, Math.Max(lineH, measured.Height));
            }
        }

        private static float MeasureDisplayWidth(Graphics g, string text, Font font)
        {
            if (string.IsNullOrEmpty(text) || font == null) return 0f;
            return g.MeasureString(text, font, 2000, StringFormat.GenericTypographic).Width;
        }

        private static string FormatTime(double sec)
        {
            if (sec < 0.0 || double.IsNaN(sec) || double.IsInfinity(sec)) sec = 0.0;
            int total = (int)Math.Floor(sec + 0.001);
            int mins = total / 60;
            int secs = total % 60;
            return mins.ToString() + ":" + secs.ToString("00");
        }

        #endregion

        #region Input Handling (Mouse, Right-Click Quick Settings, Drag, Wheel & Keyboard)

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point scr = Cursor.Position;
            if (_isIdleSession && !_closing && _clock.Elapsed.TotalMilliseconds >= _idleArmAtMs)
            {
                if (Math.Abs(scr.X - _idleAnchorScreen.X) > 16 || Math.Abs(scr.Y - _idleAnchorScreen.Y) > 16)
                {
                    CloseFullscreen();
                    return;
                }
            }
            if (Math.Abs(scr.X - _lastMouseScreen.X) > 2 || Math.Abs(scr.Y - _lastMouseScreen.Y) > 2)
            {
                _lastMouseScreen = scr;
                _lastMouseMoveMs = _clock.Elapsed.TotalMilliseconds;
            }

            PointF pt = new PointF(e.X, e.Y);

            if (_draggingSeek)
            {
                _dragSeekFrac = Gfx.Clamp01((pt.X - _seekTrackRect.X) / Math.Max(1f, _seekTrackRect.Width));
                EnsureLoop(true);
                return;
            }

            if (_draggingVol)
            {
                float lvl = Gfx.Clamp01((pt.X - _volTrackRect.X) / Math.Max(1f, _volTrackRect.Width));
                _targetVol = lvl;
                _dispVol = lvl;
                _muted = false;
                Action<float> vh = VolumeDragChanged;
                if (vh != null) vh(lvl);
                EnsureLoop(true);
                return;
            }

            int nextCtrl = -1;
            for (int i = 0; i < 6; i++)
            {
                if (_ctrlRects[i].Contains(pt)) { nextCtrl = i; break; }
            }
            int nextStage = -1;
            for (int i = 0; i < 3; i++)
            {
                if (_stageBtnRects[i].Contains(pt)) { nextStage = i; break; }
            }
            bool nextExit = _exitBtnRect.Contains(pt);
            bool nextMute = _muteBtnRect.Contains(pt);
            bool nextVol = _volHitRect.Contains(pt);
            bool nextSeek = _seekHitRect.Contains(pt);

            bool changed = (nextCtrl != _hoveredCtrl) || (nextStage != _hoveredStage) ||
                           (nextExit != _exitHovering) || (nextMute != _muteHovering) ||
                           (nextVol != _volHovering) || (nextSeek != _seekHovering);

            _hoveredCtrl = nextCtrl;
            _hoveredStage = nextStage;
            _exitHovering = nextExit;
            _muteHovering = nextMute;
            _volHovering = nextVol;
            _seekHovering = nextSeek;
            if (nextSeek)
            {
                _seekHoverFrac = Gfx.Clamp01((pt.X - _seekTrackRect.X) / Math.Max(1f, _seekTrackRect.Width));
                changed = true;
            }

            if (changed || _chromeAlpha < 0.99f) EnsureLoop(true);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            _lastMouseMoveMs = _clock.Elapsed.TotalMilliseconds;
            PointF pt = new PointF(e.X, e.Y);

            if (_exitBtnRect.Contains(pt)) { CloseFullscreen(); return; }

            for (int i = 0; i < 3; i++)
            {
                if (_stageBtnRects[i].Contains(pt))
                {
                    SetStage((FullscreenStage)i, true);
                    return;
                }
            }

            if (_seekHitRect.Contains(pt) && _timeline.HasTimeline && _timeline.DurationSec > 1.0)
            {
                _draggingSeek = true;
                _dragSeekFrac = Gfx.Clamp01((pt.X - _seekTrackRect.X) / Math.Max(1f, _seekTrackRect.Width));
                Capture = true;
                EnsureLoop(true);
                return;
            }

            if (_volHitRect.Contains(pt))
            {
                _draggingVol = true;
                float lvl = Gfx.Clamp01((pt.X - _volTrackRect.X) / Math.Max(1f, _volTrackRect.Width));
                _targetVol = lvl;
                _dispVol = lvl;
                _muted = false;
                Capture = true;
                Action<float> vh = VolumeDragChanged;
                if (vh != null) vh(lvl);
                EnsureLoop(true);
                return;
            }

            if (_muteBtnRect.Contains(pt))
            {
                Action mh = MuteToggleRequested;
                if (mh != null) mh();
                EnsureLoop(true);
                return;
            }

            for (int i = 0; i < 6; i++)
            {
                if (_ctrlRects[i].Contains(pt))
                {
                    _pressedCtrl = i;
                    TriggerTransportButton(i);
                    EnsureLoop(true);
                    return;
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right)
            {
                _lastMouseMoveMs = _clock.Elapsed.TotalMilliseconds;
                Action<Point> ctx = ContextMenuRequested;
                if (ctx != null) ctx(Cursor.Position);
                return;
            }
            if (_pressedCtrl >= 0) { _pressedCtrl = -1; EnsureLoop(true); }
            if (_draggingSeek)
            {
                _draggingSeek = false;
                Capture = false;
                double targetSec = _dragSeekFrac * _timeline.DurationSec;
                _timeline.PositionSec = targetSec;
                _timeline.LastUpdatedUtc = DateTime.UtcNow;
                Action<double> sh = SeekRequested;
                if (sh != null) sh(targetSec);
                EnsureLoop(true);
            }
            if (_draggingVol)
            {
                _draggingVol = false;
                Capture = false;
                Action<float> vc = VolumeDragCommitted;
                if (vc != null) vc(_targetVol);
                EnsureLoop(true);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta == 0) return;
            float delta = (e.Delta > 0 ? 0.05f : -0.05f);
            float lvl = Gfx.Clamp01(_targetVol + delta);
            _targetVol = lvl;
            _muted = false;
            Action<float> vc = VolumeDragCommitted;
            if (vc != null) vc(lvl);
            EnsureLoop(true);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Tab || k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down)
                return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (_isIdleSession && !_closing)
            {
                CloseFullscreen();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.F11 || (e.Control && e.KeyCode == Keys.F))
            {
                CloseFullscreen();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.D1 || e.KeyCode == Keys.NumPad1) { SetStage(FullscreenStage.Cover, true); e.Handled = true; return; }
            if (e.KeyCode == Keys.D2 || e.KeyCode == Keys.NumPad2) { SetStage(FullscreenStage.Vinyl, true); e.Handled = true; return; }
            if (e.KeyCode == Keys.D3 || e.KeyCode == Keys.NumPad3) { SetStage(FullscreenStage.Ambient, true); e.Handled = true; return; }

            if (e.KeyCode == Keys.Tab)
            {
                int next = ((int)_stage + (e.Shift ? 2 : 1)) % 3;
                SetStage((FullscreenStage)next, true);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.MediaPlayPause)
            {
                TriggerTransportButton(1);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.MediaPreviousTrack) { TriggerTransportButton(0); e.Handled = true; return; }
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.MediaNextTrack) { TriggerTransportButton(2); e.Handled = true; return; }
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)
            {
                float step = e.Shift ? 0.10f : 0.05f;
                float lvl = Gfx.Clamp01(_targetVol + (e.KeyCode == Keys.Up ? step : -step));
                _targetVol = lvl;
                _muted = false;
                Action<float> vc = VolumeDragCommitted;
                if (vc != null) vc(lvl);
                EnsureLoop(true);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.M) { Action mh = MuteToggleRequested; if (mh != null) mh(); e.Handled = true; return; }
            if (e.KeyCode == Keys.S) { TriggerTransportButton(3); e.Handled = true; return; }
            if (e.KeyCode == Keys.R) { TriggerTransportButton(4); e.Handled = true; return; }
            if (e.KeyCode == Keys.L) { TriggerTransportButton(5); e.Handled = true; return; }
        }

        private void TriggerTransportButton(int which)
        {
            if (which < 0 || which >= 6) return;
            _ctrlKick[which] = 1f;
            _ctrlRipple[which] = 0.01f;
            _ctrlSpVel[which] += 6.5f;

            if (which == 0) { Action<ActionKind> h = MediaActionClicked; if (h != null) h(ActionKind.PrevTrack); }
            else if (which == 1) { Action<ActionKind> h = MediaActionClicked; if (h != null) h(ActionKind.PlayPause); }
            else if (which == 2) { Action<ActionKind> h = MediaActionClicked; if (h != null) h(ActionKind.NextTrack); }
            else if (which == 3)
            {
                ShuffleModeState cur = _extras.ShuffleMode;
                if (cur == ShuffleModeState.Off && _extras.ShuffleActive) cur = ShuffleModeState.On;
                ShuffleModeState next = cur == ShuffleModeState.Off
                    ? ShuffleModeState.On
                    : (cur == ShuffleModeState.On ? ShuffleModeState.Smart : ShuffleModeState.Off);
                _extras.ShuffleMode = next;
                _extras.ShuffleActive = (next != ShuffleModeState.Off);
                if (next == ShuffleModeState.Smart) _smartSparklePopVel = 7.4f;
                else if (next == ShuffleModeState.On) _smartSparklePopVel = 3.8f;

                int reqGen = ++_shuffleReqGen;
                _shuffleHoldUntilMs = _clock.Elapsed.TotalMilliseconds + 1400.0;
                Action<ShuffleModeState> evSh0 = ShuffleStateChanged;
                if (evSh0 != null) evSh0(next);

                MediaController.CycleShuffleAsync(next, delegate(PlaybackExtrasState st)
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (IsDisposed || reqGen != _shuffleReqGen) return;
                                _shuffleHoldUntilMs = 0;
                                if (st.HasSession)
                                {
                                    _extras = st;
                                    Action<ShuffleModeState> evSh = ShuffleStateChanged;
                                    if (evSh != null) evSh(_extras.ShuffleMode);
                                    if (Visible)
                                    {
                                        if (!_pacer.IsRunning) RenderAndPresent();
                                        else EnsureLoop(true);
                                    }
                                }
                            }));
                        }
                    }
                    catch { }
                });
            }
            else if (which == 4)
            {
                RepeatModeState next = _extras.RepeatMode == RepeatModeState.None
                    ? RepeatModeState.List
                    : (_extras.RepeatMode == RepeatModeState.List ? RepeatModeState.Track : RepeatModeState.None);
                _extras.RepeatMode = next;
                MediaController.SetRepeatModeAsync(next, delegate(PlaybackExtrasState st)
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (!IsDisposed && st.HasSession)
                                {
                                    if (st.ShuffleActive && _extras.ShuffleMode == ShuffleModeState.Smart)
                                        st.ShuffleMode = ShuffleModeState.Smart;
                                    _extras = st;
                                    if (Visible && !_pacer.IsRunning) RenderAndPresent();
                                }
                            }));
                        }
                    }
                    catch { }
                });
            }
            else if (which == 5)
            {
                string key = _track.HasTrack ? CurrentTrackLikeKey() : null;
                string title = _track.HasTrack ? _track.Title : null;
                bool? desiredLiked = null;
                if (key != null)
                {
                    bool nowLiked;
                    if (_likedTracks.Contains(key)) { _likedTracks.Remove(key); nowLiked = false; }
                    else { _likedTracks.Add(key); nowLiked = true; _heartPopVel = 6.8f; }
                    desiredLiked = nowLiked;
                    Action<string, bool> evLike = LikeStateChanged;
                    if (evLike != null) evLike(key, nowLiked);
                }
                int gen = ++_likeReqGen;
                _likeHoldUntilMs = _clock.Elapsed.TotalMilliseconds + 2600.0;
                MediaController.ToggleLikeAsync(title, desiredLiked, delegate(bool ok, bool likedKnown, bool realLiked)
                {
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (IsDisposed || gen != _likeReqGen) return;
                                if (likedKnown && key != null)
                                {
                                    _likeHoldUntilMs = 0;
                                    bool changed = realLiked ? _likedTracks.Add(key) : _likedTracks.Remove(key);
                                    if (realLiked && changed) _heartPopVel = 5.4f;
                                    Action<string, bool> ev2 = LikeStateChanged;
                                    if (ev2 != null) ev2(key, realLiked);
                                    if (Visible)
                                    {
                                        if (!_pacer.IsRunning) RenderAndPresent();
                                        else EnsureLoop(true);
                                    }
                                }
                            }));
                        }
                    }
                    catch { }
                });
            }

            EnsureLoop(true);
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pacer.Dispose();
                _clockPollTimer.Stop();
                _clockPollTimer.Dispose();
                _audioMeter.Dispose();
                ReleaseIdleBitmaps();
                _bgSurface.Dispose();
                _frameSurface.Dispose();
                _spinWorkSurface.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }
}
