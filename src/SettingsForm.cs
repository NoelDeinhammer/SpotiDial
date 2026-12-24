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
    /// <summary>
    /// Modern, calm Control-Center style tray flyout for Spotify Volume Knob.
    /// - Hidden from Taskbar & Alt+Tab (WS_EX_TOOLWINDOW + ShowInTaskbar = false)
    /// - Crisp pixel-grid-snapped Windows 11 typography (Segoe UI Variable + ClearTypeGridFit)
    /// - Clean matte translucent surfaces with zero neon glow & zero glare
    /// - Real-time live-updating blurred backdrop EVERY frame while dragging
    /// </summary>
    public sealed class SettingsForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;

        private const float WinW = 876f;
        private const float WinH = 672f;
        private const float RailW = 226f;
        private new const float Margin = 24f;
        private const float Radius = 18f;

        private static readonly Color[] AccentSwatches = new Color[]
        {
            Color.FromArgb(255, 30, 215, 96),   // Spotify Green
            Color.FromArgb(255, 56, 189, 248),  // Sky Blue
            Color.FromArgb(255, 168, 85, 247),  // Violet
            Color.FromArgb(255, 244, 63, 94),   // Rose
            Color.FromArgb(255, 251, 146, 60),  // Amber
            Color.FromArgb(255, 20, 184, 166),  // Teal
            Color.FromArgb(255, 236, 72, 153),  // Pink
            Color.FromArgb(255, 226, 232, 240)  // Ice Silver
        };

        private sealed class HitItem
        {
            public string Id;
            public RectangleF Rect;
            public object Tag;
            public HitItem(string id, RectangleF rect, object tag)
            {
                Id = id;
                Rect = rect;
                Tag = tag;
            }
        }

        private sealed class SpringVal
        {
            public float Pos;
            public float Vel;
            public float Target;
        }

        private sealed class SegState
        {
            public float Pos;
            public float Vel;
            public float Target;
            public float Alpha;
            public bool TargetVisible;
        }

        private sealed class ClickPulse
        {
            public string Id;
            public float NormX;
            public float NormY;
            public float Progress;
            public bool UseAccent;
        }

        private readonly AppSettings _settings;
        private readonly InputEngine _input;
        private readonly VolumeOsdForm _osd;
        private readonly BackdropCapture _backdrop;
        private readonly AppUpdater _updater;
        private readonly Action _onChanged;
        private readonly float _dpi;

        private readonly FramePacer _pacer;
        private readonly Stopwatch _clock;
        private readonly LayeredSurface _surface;
        private readonly DragLayerCache _dragCache = new DragLayerCache();
        private IntPtr _dragClipRgn = IntPtr.Zero;
        private Bitmap _shadowCache;
        private double _lastTickMs;
        private double _lastDragRenderMs;

        private int _winX;
        private int _winY;
        private bool _draggingWin;
        private Point _dragStartMouse;
        private Point _dragStartWin;
        private Point _lastDragMouse;

        // Live state snapshot for sidebar Now-Playing mini-card
        private TrackInfo _track;
        private Bitmap _miniCover;
        private int _liveVolPct = -1;
        private bool _liveMuted;
        private bool _liveFound;
        private double _lastAudioPollMs = -10000;

        // Smooth animation state
        private float _openAnim;
        private bool _closing;
        private int _activeTab;
        private float _tabIndicator;
        private float _tabFade = 1f;
        private Color _accentShown;

        private struct ToggleAnim
        {
            public float Pos;
            public float Vel;
            public float SnapPulse;
            public bool LastTarget;
            public bool PulseArmed;

            public static ToggleAnim Initial(bool on)
            {
                ToggleAnim t = new ToggleAnim();
                t.Pos = on ? 1f : 0f;
                t.LastTarget = on;
                return t;
            }
        }

        private ToggleAnim _togWheel;
        private ToggleAnim _togStartup;
        private bool _startupEnabledCached;
        private ToggleAnim _togPauseZero;
        private ToggleAnim _togIdleFs;
        private ToggleAnim _togCustomPresets;
        private float _clickThroughReveal;
        private ToggleAnim _togTrackPop;
        private ToggleAnim _togExtraControls;

        // Interactive sliders & mini-screen
        private string _activeDrag;
        private RectangleF _hueRect;
        private RectangleF _sizeRect;
        private RectangleF _hideRect;
        private RectangleF _sensRect;
        private RectangleF _opacityRect;
        private RectangleF _fsBgOpacityRect;
        private RectangleF _fsIdleMinRect;
        private RectangleF _miniScreenRect;
        private float _currentHue = 141f;

        // Shortcuts tab scroll & recording
        private float _scrollY;
        private float _scrollTarget;
        private float _maxScroll;
        private bool _isRecordingUi;
        private ActionKind _recAction;
        private KeyBinding _recReplaceTarget;
        private string _statusMessage;
        private double _statusUntilMs;
        private string _editingNumId;
        private string _editingNumBuf;

        // Temporary tabs: 5 = Changelog (from clicking version), 6 = What's new (while updating)
        private List<ChangelogEntry> _changelogEntries;
        private bool _changelogRemoteStarted;
        private ChangelogEntry _whatsNewEntry;
        private bool _whatsNewInstalled;
        private bool _whatsNewRemoteStarted;
        private float _shownUpdatePct;
        private float _clScrollY;
        private float _clScrollTarget;
        private float _clMaxScroll;
        private string _clLastLang;

        // Hit testing & micro-animations
        private readonly List<HitItem> _hits = new List<HitItem>();
        private string _hoveredId;
        private string _pressedId;
        private RectangleF _closeRect;
        private RectangleF _previewBtnRect;
        private RectangleF _fullscreenBtnRect;
        private readonly Dictionary<string, float> _hoverAnim = new Dictionary<string, float>();
        private readonly Dictionary<string, SpringVal> _hoverSpring = new Dictionary<string, SpringVal>();
        private readonly Dictionary<string, float> _pressAnim = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _clickKick = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _flashAnim = new Dictionary<string, float>();
        private readonly Dictionary<string, SpringVal> _nudgeAnim = new Dictionary<string, SpringVal>();
        private readonly Dictionary<string, SegState> _segStates = new Dictionary<string, SegState>();
        private readonly List<ClickPulse> _pulses = new List<ClickPulse>();
        private readonly List<string> _animKeyBuf = new List<string>();
        private float _eyeBlink;
        private bool _miniPillInit;
        private float _miniPillX;
        private float _miniPillY;
        private string _tooltipText;
        private PointF _tooltipAnchor;
        private float _tooltipAnim;

        // Crisp physical-pixel embedded fonts (rebuilt live when switching font family)
        private Font _fBrand;
        private Font _fPageTitle;
        private Font _fBadge;
        private Font _fNav;
        private Font _fSection;
        private Font _fLabel;
        private Font _fSub;
        private Font _fPill;
        private Font _fPillSel;
        private Font _fChip;
        private Font _fMiniTitle;
        private Font _fMiniSub;
        private Font _fPrevSpace;
        private Font _fPrevDoto;
        private Font _fPrevOxanium;
        private Font _fPrevUnbounded;
        private AppFont _fontBuiltFamily = (AppFont)(-1);

        public event Action HiddenIdle;
        public event Action FullscreenRequested;

        public Point WindowCenterScreen()
        {
            return new Point(
                _winX + (int)Math.Round(WinW * _dpi * 0.5f),
                _winY + (int)Math.Round(WinH * _dpi * 0.5f));
        }

        public void HideImmediatelyForFullscreen()
        {
            if (_isRecordingUi)
            {
                _isRecordingUi = false;
                _input.CancelRecording();
            }
            _closing = false;
            _pacer.Stop();
            if (Visible) Hide();
        }

        internal void ReleaseIdleResources()
        {
            _surface.Release();
            _dragCache.Release();
            if (_shadowCache != null)
            {
                _shadowCache.Dispose();
                _shadowCache = null;
            }
            if (_miniCover != null)
            {
                _miniCover.Dispose();
                _miniCover = null;
            }
        }

        internal SettingsForm(AppSettings settings, InputEngine input, VolumeOsdForm osd, BackdropCapture sharedBackdrop, Action onChanged, float dpiScale)
            : this(settings, input, osd, sharedBackdrop, null, onChanged, dpiScale)
        {
        }

        internal SettingsForm(AppSettings settings, InputEngine input, VolumeOsdForm osd, BackdropCapture sharedBackdrop, AppUpdater updater, Action onChanged, float dpiScale)
        {
            _settings = settings;
            _input = input;
            _osd = osd;
            _backdrop = sharedBackdrop;
            _updater = updater;
            _onChanged = onChanged;
            _dpi = dpiScale <= 0f ? 1f : dpiScale;

            Text = "Audial";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            Size = new Size(CanvasPixelW, CanvasPixelH);

            _clock = Stopwatch.StartNew();
            _surface = new LayeredSurface();
            _accentShown = EffectiveUiAccent();
            _currentHue = RgbToHue(settings.Accent);

            _togWheel = ToggleAnim.Initial(settings.MouseWheelEnabled);
            _startupEnabledCached = AppSettings.IsStartupEnabled();
            _togStartup = ToggleAnim.Initial(_startupEnabledCached);
            _togPauseZero = ToggleAnim.Initial(settings.PauseAtZero);
            _togIdleFs = ToggleAnim.Initial(settings.IdleFullscreenEnabled);
            _togCustomPresets = ToggleAnim.Initial(settings.CustomPresetsEnabled);
            _clickThroughReveal = (settings.ShowOsd && settings.AlwaysShowOverlay) ? 1f : 0f;
            _togTrackPop = ToggleAnim.Initial(settings.ShowOnTrackChange);
            _togExtraControls = ToggleAnim.Initial(settings.ShowExtraControls);

            RebuildFonts();

            _closeRect = new RectangleF(Margin + WinW - 44f, Margin + 16f, 28f, 28f);
            _previewBtnRect = new RectangleF(Margin + WinW - 78f, Margin + 16f, 28f, 28f);
            _fullscreenBtnRect = new RectangleF(Margin + WinW - 112f, Margin + 16f, 28f, 28f);

            LoadInitialPosition();
            BuildShadowCache();

            _input.RecordingFinished += OnRecordingFinished;
            if (_updater != null) _updater.StateChanged += OnUpdaterStateChanged;
            _pacer = new FramePacer(this, Native.GetPrimaryRefreshRateHz(), OnTick);
        }

        public void ShowFullscreenTab()
        {
            CommitNumberEdit();
            _whatsNewInstalled = false;
            if (_activeTab != 3)
            {
                _activeTab = 3;
                _tabFade = 0f;
                _tooltipAnim = 0f;
                _tooltipText = null;
            }
            if (!Visible || _closing)
            {
                ShowAnimated();
                _activeTab = 3;
                _tabIndicator = 3f;
                _tabFade = 0f;
            }
            BringToForegroundSafe();
            StartLoop();
            RenderLayered(false);
        }

        public void ShowChangelogTab()
        {
            EnsureChangelogEntries();
            CommitNumberEdit();
            _clScrollY = 0f;
            _clScrollTarget = 0f;
            if (_activeTab != 5)
            {
                _activeTab = 5;
                _tabFade = 0f;
                _tooltipAnim = 0f;
                _tooltipText = null;
            }
            if (!Visible || _closing)
            {
                ShowAnimated();
                _activeTab = 5;
                _tabIndicator = 5f;
                _tabFade = 0f;
            }
            StartLoop();
            RenderLayered(false);
        }

        public void ShowWhatsNewTab(UpdateInfo info)
        {
            _whatsNewEntry = ChangelogData.CreateFromUpdate(info);
            _whatsNewInstalled = false;
            _whatsNewRemoteStarted = false;
            _shownUpdatePct = (_updater != null) ? _updater.ProgressPercent : 0f;
            CommitNumberEdit();
            _clScrollY = 0f;
            _clScrollTarget = 0f;
            if (!Visible || _closing)
            {
                ShowAnimated();
                _tabIndicator = 5f;
            }
            _activeTab = 6;
            _tabFade = 0f;
            _tooltipAnim = 0f;
            _tooltipText = null;
            BringToForegroundSafe();
            StartLoop();
            RenderLayered(false);
        }

        public void ShowWhatsNewInstalled(ChangelogEntry entry, bool fetchRemoteNotes)
        {
            if (entry == null)
            {
                bool needsRemote;
                entry = ChangelogData.ConsumePendingUpdate(out needsRemote);
                fetchRemoteNotes = needsRemote;
            }
            _whatsNewEntry = entry;
            _whatsNewInstalled = true;
            _shownUpdatePct = 100f;
            CommitNumberEdit();
            _clScrollY = 0f;
            _clScrollTarget = 0f;
            if (!Visible || _closing)
            {
                ShowAnimated();
                _tabIndicator = 5f;
            }
            _activeTab = 6;
            _tabFade = 0f;
            _tooltipAnim = 0f;
            _tooltipText = null;
            BringToForegroundSafe();
            StartLoop();
            RenderLayered(false);

            if (fetchRemoteNotes && !_whatsNewRemoteStarted && _whatsNewEntry != null)
            {
                _whatsNewRemoteStarted = true;
                string wantTag = _whatsNewEntry.Tag;
                AppUpdater.FetchAllReleasesAsync(delegate(List<ChangelogEntry> remote)
                {
                    if (IsDisposed || !IsHandleCreated || remote == null || remote.Count == 0) return;
                    ChangelogEntry match = null;
                    for (int i = 0; i < remote.Count; i++)
                    {
                        if (remote[i] != null && string.Equals(remote[i].Tag, wantTag, StringComparison.OrdinalIgnoreCase))
                        {
                            match = remote[i];
                            break;
                        }
                    }
                    if (match == null || match.Highlights == null || match.Highlights.Length == 0) return;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (IsDisposed || !_whatsNewInstalled || _whatsNewEntry == null) return;
                            if (!string.Equals(_whatsNewEntry.Tag, wantTag, StringComparison.OrdinalIgnoreCase)) return;
                            match.IsCurrent = true;
                            match.IsIncoming = false;
                            _whatsNewEntry = match;
                            if (Visible && _activeTab == 6 && !_closing) RenderLayered(false);
                        }));
                    }
                    catch { }
                });
            }
        }

        private void BringToForegroundSafe()
        {
            try
            {
                TopMost = true;
                BringToFront();
                Native.SetForegroundWindow(Handle);
                Activate();
            }
            catch { }
        }

        private void EnsureChangelogEntries()
        {
            if (_changelogEntries == null || _clLastLang != Lang.Current)
            {
                _clLastLang = Lang.Current;
                _changelogEntries = ChangelogData.GetBuiltInHistory();
            }
            if (!_changelogRemoteStarted)
            {
                _changelogRemoteStarted = true;
                AppUpdater.FetchAllReleasesAsync(delegate(List<ChangelogEntry> remote)
                {
                    if (IsDisposed || !IsHandleCreated) return;
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            if (IsDisposed || remote == null || remote.Count == 0) return;
                            _changelogEntries = ChangelogData.MergeWithRemote(ChangelogData.GetBuiltInHistory(), remote);
                            if (Visible && _activeTab == 5 && !_closing) RenderLayered(false);
                        }));
                    }
                    catch { }
                });
            }
        }

        private static void OpenGitHubUrl(string url)
        {
            try
            {
                if (string.IsNullOrEmpty(url) || !url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) return;
                ProcessStartInfo psi = new ProcessStartInfo(url);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch { }
        }

        private void OnUpdaterStateChanged()
        {
            if (Visible && !_closing && !_draggingWin)
            {
                if (!_pacer.IsRunning && _clock.Elapsed.TotalMilliseconds - _lastDragRenderMs >= 16.0)
                {
                    _lastDragRenderMs = _clock.Elapsed.TotalMilliseconds;
                    RenderLayered(false);
                }
                else
                {
                    StartLoop();
                }
            }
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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Keep WDA_NONE so OBS, Discord screen share, and screenshots can capture the flyout!
            Native.TrySetCaptureExcluded(Handle, false);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (_editingNumId != null)
            {
                int digit = -1;
                if (e.KeyCode >= Keys.D0 && e.KeyCode <= Keys.D9) digit = (int)(e.KeyCode - Keys.D0);
                else if (e.KeyCode >= Keys.NumPad0 && e.KeyCode <= Keys.NumPad9) digit = (int)(e.KeyCode - Keys.NumPad0);

                if (digit >= 0)
                {
                    if (_editingNumBuf == null) _editingNumBuf = "";
                    if (_editingNumBuf.Length < 3) _editingNumBuf += digit.ToString();
                    e.Handled = true; e.SuppressKeyPress = true;
                    RenderLayered(false);
                    return;
                }
                if (e.KeyCode == Keys.Back)
                {
                    if (!string.IsNullOrEmpty(_editingNumBuf))
                        _editingNumBuf = _editingNumBuf.Substring(0, _editingNumBuf.Length - 1);
                    e.Handled = true; e.SuppressKeyPress = true;
                    RenderLayered(false);
                    return;
                }
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Return)
                {
                    CommitNumberEdit();
                    e.Handled = true; e.SuppressKeyPress = true;
                    RenderLayered(false);
                    StartLoop();
                    return;
                }
                if (e.KeyCode == Keys.Escape)
                {
                    _editingNumId = null; _editingNumBuf = null;
                    e.Handled = true; e.SuppressKeyPress = true;
                    RenderLayered(false);
                    return;
                }
                if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down)
                {
                    int delta = (e.KeyCode == Keys.Up ? 1 : -1) * (e.Shift ? 5 : 1);
                    StepNumberTarget(_editingNumId, delta);
                    _editingNumBuf = GetNumberTarget(_editingNumId).ToString();
                    TriggerNudge(_editingNumId, delta > 0 ? 1f : -1f);
                    e.Handled = true; e.SuppressKeyPress = true;
                    return;
                }
            }
            if (e.KeyCode == Keys.Escape && !_isRecordingUi)
            {
                CloseAnimated();
            }
            else if (!_isRecordingUi && _editingNumId == null && (e.KeyCode == Keys.F11 || (e.Control && e.KeyCode == Keys.F)))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                Action fs = FullscreenRequested;
                if (fs != null) fs();
            }
        }

        private int GetNumberTarget(string id)
        {
            if (id == "step") return _settings.StepPercent;
            if (id != null && id.StartsWith("preset:"))
            {
                int idx;
                if (int.TryParse(id.Substring(7), out idx)) return _settings.GetPresetPercent(AppSettings.PresetActionAt(idx));
            }
            return 0;
        }

        private void StepNumberTarget(string id, int delta)
        {
            if (id == "step")
            {
                _settings.StepPercent = Gfx.Clamp(_settings.StepPercent + delta, 1, 50);
                _settings.Save();
                NotifyChanged();
                return;
            }
            if (id != null && id.StartsWith("preset:"))
            {
                int idx;
                if (int.TryParse(id.Substring(7), out idx))
                {
                    int cur = _settings.GetPresetPercent(AppSettings.PresetActionAt(idx));
                    _settings.SetPresetPercent(idx, cur + delta);
                    _settings.Save();
                    NotifyChanged();
                }
            }
        }

        private void CommitNumberEdit()
        {
            string id = _editingNumId;
            string buf = _editingNumBuf;
            _editingNumId = null;
            _editingNumBuf = null;
            if (id == null || string.IsNullOrEmpty(buf)) return;

            int val;
            if (!int.TryParse(buf, out val)) return;
            if (id == "step")
            {
                _settings.StepPercent = Gfx.Clamp(val, 1, 50);
            }
            else if (id.StartsWith("preset:"))
            {
                int idx;
                if (int.TryParse(id.Substring(7), out idx)) _settings.SetPresetPercent(idx, val);
            }
            _settings.Save();
            NotifyChanged();
        }

        private int CanvasPixelW { get { return (int)Math.Ceiling((WinW + Margin * 2f) * _dpi); } }
        private int CanvasPixelH { get { return (int)Math.Ceiling((WinH + Margin * 2f + 8f) * _dpi); } }

        private Color EffectiveUiAccent()
        {
            if (_settings.UseCoverColor && _osd.HasCoverColor)
            {
                return _osd.CurrentCoverColor;
            }
            return _settings.Accent;
        }

        private Rectangle WindowCardScreenRect()
        {
            return new Rectangle(_winX, _winY, (int)Math.Round(WinW * _dpi), (int)Math.Round(WinH * _dpi));
        }

        private void LoadInitialPosition()
        {
            if (_settings.HasFlyoutPosition)
            {
                Point clamped = ClampToVisibleScreens(new Point(_settings.FlyoutX, _settings.FlyoutY));
                _winX = clamped.X;
                _winY = clamped.Y;
            }
            else
            {
                DockToTray();
            }
        }

        private void DockToTray()
        {
            Screen target = Screen.FromPoint(Control.MousePosition);
            Rectangle wa = target.WorkingArea;
            int w = (int)Math.Round(WinW * _dpi);
            int h = (int)Math.Round(WinH * _dpi);
            int pad = (int)Math.Round(16 * _dpi);
            _winX = wa.Right - w - pad;
            _winY = wa.Bottom - h - pad;
        }

        private Point ClampToVisibleScreens(Point pt)
        {
            int w = (int)Math.Round(WinW * _dpi);
            int h = (int)Math.Round(WinH * _dpi);
            Rectangle r = new Rectangle(pt, new Size(w, h));
            Screen[] screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                Rectangle inter = Rectangle.Intersect(screens[i].WorkingArea, r);
                if (inter.Width >= w * 0.5f && inter.Height >= h * 0.5f) return pt;
            }
            Rectangle wa = Screen.FromPoint(pt).WorkingArea;
            return new Point(
                Math.Max(wa.Left + 8, Math.Min(pt.X, wa.Right - w - 8)),
                Math.Max(wa.Top + 8, Math.Min(pt.Y, wa.Bottom - h - 8)));
        }

        public void UpdateLiveTrack(TrackInfo info, Bitmap coverCopy)
        {
            _track = info;
            if (coverCopy != null)
            {
                if (_miniCover != null) _miniCover.Dispose();
                _miniCover = coverCopy;
            }
            else if (!info.HasTrack && _miniCover != null)
            {
                _miniCover.Dispose();
                _miniCover = null;
            }

            if (Visible && !_closing && !_draggingWin)
            {
                if (!_pacer.IsRunning && _clock.Elapsed.TotalMilliseconds - _lastDragRenderMs >= 16.0)
                {
                    _lastDragRenderMs = _clock.Elapsed.TotalMilliseconds;
                    RenderLayered(false);
                }
                else
                {
                    StartLoop();
                }
            }
        }

        public void UpdateLiveVolume(SpotifyAudioState st)
        {
            _liveFound = st.Found;
            _liveVolPct = st.Found ? (int)Math.Round(st.Volume * 100f) : -1;
            _liveMuted = st.Muted;
            _lastAudioPollMs = _clock.Elapsed.TotalMilliseconds;
            if (Visible && !_closing && !_draggingWin)
            {
                if (!_pacer.IsRunning && _clock.Elapsed.TotalMilliseconds - _lastDragRenderMs >= 16.0)
                {
                    _lastDragRenderMs = _clock.Elapsed.TotalMilliseconds;
                    RenderLayered(false);
                }
                else
                {
                    StartLoop();
                }
            }
        }

        public void ToggleFlyout()
        {
            if (Visible && !_closing && _openAnim > 0.1f) CloseAnimated();
            else ShowAnimated();
        }

        public void ShowAnimated()
        {
            _closing = false;
            _openAnim = 0f;
            _hoveredId = null;
            _pressedId = null;
            _hoverAnim.Clear();
            _hoverSpring.Clear();
            _pressAnim.Clear();
            _clickKick.Clear();
            _flashAnim.Clear();
            _nudgeAnim.Clear();
            _segStates.Clear();
            _pulses.Clear();
            _eyeBlink = 0f;
            _miniPillInit = false;
            _tooltipText = null;
            _tooltipAnim = 0f;
            Cursor = Cursors.Default;

            LoadInitialPosition();
            PollAudioIfNeeded(true);
            SyncFromSettings();
            if (_miniCover == null && _track.HasTrack)
            {
                _miniCover = _osd.CloneCover();
            }

            if (!Visible) Show();
            Activate();
            BringToFront();

            StartLoop();
            RenderLayered(false);
        }

        public void CloseAnimated()
        {
            if (_isRecordingUi)
            {
                _isRecordingUi = false;
                _input.CancelRecording();
            }
            _closing = true;
            StartLoop();
        }

        public void RebuildFonts()
        {
            if (_fLabel != null && _fontBuiltFamily == Gfx.ActiveFont) return;
            DisposeFonts();
            // Slightly larger integer-snapped sizes reduce blurriness across all 4 embedded fonts
            _fBrand = Gfx.UiFont(14f, true, false, _dpi);
            _fPageTitle = Gfx.UiFont(21f, true, true, _dpi);
            _fBadge = Gfx.UiFont(11f, true, false, _dpi);
            _fNav = Gfx.UiFont(14f, false, false, _dpi);
            _fSection = Gfx.UiFontBold(12f, _dpi);
            _fLabel = Gfx.UiFont(14f, true, false, _dpi);
            _fSub = Gfx.UiFont(12f, false, false, _dpi);
            _fPill = Gfx.UiFont(13f, false, false, _dpi);
            _fPillSel = Gfx.UiFont(13f, true, false, _dpi);
            _fChip = Gfx.UiFont(12f, false, false, _dpi);
            _fMiniTitle = Gfx.UiFont(13f, true, false, _dpi);
            _fMiniSub = Gfx.UiFont(12f, false, false, _dpi);
            _fPrevSpace = Gfx.UiFontFor(AppFont.SpaceGrotesk, 13f, true, false, _dpi);
            _fPrevDoto = Gfx.UiFontFor(AppFont.Doto, 16f, true, false, _dpi);
            _fPrevOxanium = Gfx.UiFontFor(AppFont.Oxanium, 13f, true, false, _dpi);
            _fPrevUnbounded = Gfx.UiFontFor(AppFont.Unbounded, 12.5f, true, false, _dpi);
            _fontBuiltFamily = Gfx.ActiveFont;
        }

        private void DisposeFonts()
        {
            if (_fBrand != null) { _fBrand.Dispose(); _fBrand = null; }
            if (_fPageTitle != null) { _fPageTitle.Dispose(); _fPageTitle = null; }
            if (_fBadge != null) { _fBadge.Dispose(); _fBadge = null; }
            if (_fNav != null) { _fNav.Dispose(); _fNav = null; }
            if (_fSection != null) { _fSection.Dispose(); _fSection = null; }
            if (_fLabel != null) { _fLabel.Dispose(); _fLabel = null; }
            if (_fSub != null) { _fSub.Dispose(); _fSub = null; }
            if (_fPill != null) { _fPill.Dispose(); _fPill = null; }
            if (_fPillSel != null) { _fPillSel.Dispose(); _fPillSel = null; }
            if (_fChip != null) { _fChip.Dispose(); _fChip = null; }
            if (_fMiniTitle != null) { _fMiniTitle.Dispose(); _fMiniTitle = null; }
            if (_fMiniSub != null) { _fMiniSub.Dispose(); _fMiniSub = null; }
            if (_fPrevSpace != null) { _fPrevSpace.Dispose(); _fPrevSpace = null; }
            if (_fPrevDoto != null) { _fPrevDoto.Dispose(); _fPrevDoto = null; }
            if (_fPrevOxanium != null) { _fPrevOxanium.Dispose(); _fPrevOxanium = null; }
            if (_fPrevUnbounded != null) { _fPrevUnbounded.Dispose(); _fPrevUnbounded = null; }
        }

        public void SyncFromSettings()
        {
            _currentHue = RgbToHue(_settings.Accent);
            _startupEnabledCached = AppSettings.IsStartupEnabled();
            RebuildFonts();
            if (Visible)
            {
                StartLoop();
                RenderLayered(_draggingWin);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                CloseAnimated();
                return;
            }
            base.OnFormClosing(e);
        }

        private void StartLoop()
        {
            if (!_pacer.IsRunning)
            {
                _lastTickMs = _clock.Elapsed.TotalMilliseconds;
                _pacer.SetTargetFps(_draggingWin ? _pacer.MaxFps : Math.Min(120, _pacer.MaxFps));
                _pacer.Start();
            }
        }

        private void PollAudioIfNeeded(bool force)
        {
            double now = _clock.Elapsed.TotalMilliseconds;
            if (!force && now - _lastAudioPollMs < 1200.0) return;
            _lastAudioPollMs = now;
            SpotifyAudioState st = SpotifyAudioController.GetState();
            _liveFound = st.Found;
            _liveVolPct = st.Found ? (int)Math.Round(st.Volume * 100f) : -1;
            _liveMuted = st.Muted;
        }

        #region Animation loop

        private void OnTick()
        {
            if (_draggingWin)
            {
                _pacer.SetTargetFps(_pacer.MaxFps);
                Point cur = Control.MousePosition;
                if (cur != _lastDragMouse)
                {
                    _lastDragMouse = cur;
                    _winX = _dragStartWin.X + (cur.X - _dragStartMouse.X);
                    _winY = _dragStartWin.Y + (cur.Y - _dragStartMouse.Y);
                    int m = (int)Math.Round(Margin * _dpi);
                    Native.MoveWindowFast(Handle, new Point(_winX - m, _winY - m));
                }
                return;
            }

            double now = _clock.Elapsed.TotalMilliseconds;
            float dt = (float)Math.Min(0.05, Math.Max(0.0005, (now - _lastTickMs) / 1000.0));
            _lastTickMs = now;

            bool stillAnimating = false;

            if (_closing)
            {
                _openAnim = Math.Max(0f, _openAnim - dt * 6.8f);
                stillAnimating = true;
                if (_openAnim <= 0.01f)
                {
                    _openAnim = 0f;
                    _closing = false;
                    _pacer.Stop();
                    Hide();
                    ReleaseIdleResources();
                    Action idle = HiddenIdle;
                    if (idle != null) idle();
                    return;
                }
            }
            else if (_openAnim < 1f)
            {
                _openAnim = Math.Min(1f, _openAnim + dt * 6.2f);
                if (_openAnim < 1f) stillAnimating = true;
            }

            float targetTabSlot = (_activeTab >= 5) ? 5f : _activeTab;
            if (Math.Abs(_tabIndicator - targetTabSlot) > 0.0015f)
            {
                _tabIndicator = Gfx.Approach(_tabIndicator, targetTabSlot, dt, 20f);
                stillAnimating = true;
            }
            else _tabIndicator = targetTabSlot;

            if (_tabFade < 0.999f)
            {
                _tabFade = Gfx.Approach(_tabFade, 1f, dt, 16f);
                stillAnimating = true;
            }
            else _tabFade = 1f;

            if (StepToggleAnim(ref _togWheel, _settings.MouseWheelEnabled, dt)) stillAnimating = true;
            if (StepToggleAnim(ref _togStartup, _startupEnabledCached, dt)) stillAnimating = true;
            if (StepToggleAnim(ref _togPauseZero, _settings.PauseAtZero, dt)) stillAnimating = true;
            if (StepToggleAnim(ref _togIdleFs, _settings.IdleFullscreenEnabled, dt)) stillAnimating = true;
            if (StepToggleAnim(ref _togCustomPresets, _settings.CustomPresetsEnabled, dt)) stillAnimating = true;
            float ctTgt = (_settings.ShowOsd && _settings.AlwaysShowOverlay) ? 1f : 0f;
            if (Math.Abs(_clickThroughReveal - ctTgt) > 0.002f)
            {
                _clickThroughReveal = Gfx.Approach(_clickThroughReveal, ctTgt, dt, 16f);
                stillAnimating = true;
            }
            else _clickThroughReveal = ctTgt;
            if (StepToggleAnim(ref _togTrackPop, _settings.ShowOnTrackChange, dt)) stillAnimating = true;
            if (StepToggleAnim(ref _togExtraControls, _settings.ShowExtraControls, dt)) stillAnimating = true;

            if (Math.Abs(_scrollY - _scrollTarget) > 0.15f)
            {
                _scrollY = Gfx.Approach(_scrollY, _scrollTarget, dt, 22f);
                stillAnimating = true;
            }
            else _scrollY = _scrollTarget;

            if (Math.Abs(_clScrollY - _clScrollTarget) > 0.15f)
            {
                _clScrollY = Gfx.Approach(_clScrollY, _clScrollTarget, dt, 20f);
                stillAnimating = true;
            }
            else _clScrollY = _clScrollTarget;

            if (_activeTab == 6 && !_whatsNewInstalled && _updater != null)
            {
                float targetPct = (_updater.Status == UpdateStatus.Installing) ? 100f : _updater.ProgressPercent;
                if (Math.Abs(_shownUpdatePct - targetPct) > 0.2f)
                {
                    _shownUpdatePct = Gfx.Approach(_shownUpdatePct, targetPct, dt, 14f);
                    stillAnimating = true;
                }
                else _shownUpdatePct = targetPct;
            }

            Color targetAccent = EffectiveUiAccent();
            if (ColorDist(_accentShown, targetAccent) > 0)
            {
                _accentShown = Gfx.ApproachColor(_accentShown, targetAccent, 1f - (float)Math.Exp(-dt * 16f));
                if (ColorDist(_accentShown, targetAccent) > 0) stillAnimating = true;
            }
            else _accentShown = targetAccent;

            if (_isRecordingUi) stillAnimating = true;
            else if (_statusUntilMs > 0)
            {
                if (now >= _statusUntilMs) { _statusUntilMs = 0; _statusMessage = null; }
                else stillAnimating = true;
            }

            if (StepMicroAnimations(dt)) stillAnimating = true;

            RenderLayered(false);

            if (!stillAnimating) _pacer.Stop();
        }

        private bool StepMicroAnimations(float dt)
        {
            bool active = false;
            int subSteps = dt > 0.018f ? 2 : 1;
            float sdt = dt / subSteps;

            // 1. Smooth hover fade (monotonic 0..1 for color/opacity blending)
            if (_hoveredId != null && !_hoverAnim.ContainsKey(_hoveredId)) _hoverAnim[_hoveredId] = 0f;
            if (_hoverAnim.Count > 0)
            {
                _animKeyBuf.Clear();
                foreach (string k in _hoverAnim.Keys) _animKeyBuf.Add(k);
                for (int i = 0; i < _animKeyBuf.Count; i++)
                {
                    string k = _animKeyBuf[i];
                    float target = (k == _hoveredId) ? 1f : 0f;
                    float cur = _hoverAnim[k];
                    if (Math.Abs(cur - target) > 0.002f)
                    {
                        cur = Gfx.Approach(cur, target, dt, 18f);
                        _hoverAnim[k] = cur;
                        active = true;
                    }
                    else if (target <= 0f) _hoverAnim.Remove(k);
                    else _hoverAnim[k] = 1f;
                }
            }

            // 2. Spring hover motion (rotations, pops, icon animations with crisp settle)
            if (_hoveredId != null && !_hoverSpring.ContainsKey(_hoveredId)) _hoverSpring[_hoveredId] = new SpringVal();
            if (_hoverSpring.Count > 0)
            {
                _animKeyBuf.Clear();
                foreach (string k in _hoverSpring.Keys) _animKeyBuf.Add(k);
                for (int i = 0; i < _animKeyBuf.Count; i++)
                {
                    string k = _animKeyBuf[i];
                    SpringVal s = _hoverSpring[k];
                    float target = (k == _hoveredId) ? 1f : 0f;
                    if (target <= 0f)
                    {
                        // Smooth monotonic ease-out on hover leave (zero negative bounce or text flicker)
                        if (s.Pos > 0.002f)
                        {
                            s.Pos = Gfx.Approach(s.Pos, 0f, dt, 13f);
                            s.Vel = 0f;
                            active = true;
                        }
                        else
                        {
                            _hoverSpring.Remove(k);
                        }
                    }
                    else if (Math.Abs(target - s.Pos) > 0.002f || Math.Abs(s.Vel) > 0.015f)
                    {
                        for (int st = 0; st < subSteps; st++)
                        {
                            float force = (target - s.Pos) * 320f;
                            s.Vel = (s.Vel + force * sdt) * (float)Math.Exp(-32f * sdt);
                            s.Pos += s.Vel * sdt;
                        }
                        active = true;
                    }
                    else { s.Pos = 1f; s.Vel = 0f; }
                }
            }

            // 3. Click kick decay (guarantees crisp push-and-release even on ultra-fast taps)
            if (_clickKick.Count > 0)
            {
                _animKeyBuf.Clear();
                foreach (string k in _clickKick.Keys) _animKeyBuf.Add(k);
                for (int i = 0; i < _animKeyBuf.Count; i++)
                {
                    string k = _animKeyBuf[i];
                    float v = _clickKick[k] - dt * 6.5f;
                    if (v > 0.001f) { _clickKick[k] = v; active = true; }
                    else _clickKick.Remove(k);
                }
            }

            // 4. Tactile press depression
            if (_pressedId != null && !_pressAnim.ContainsKey(_pressedId)) _pressAnim[_pressedId] = 0f;
            if (_pressAnim.Count > 0)
            {
                _animKeyBuf.Clear();
                foreach (string k in _pressAnim.Keys) _animKeyBuf.Add(k);
                for (int i = 0; i < _animKeyBuf.Count; i++)
                {
                    string k = _animKeyBuf[i];
                    float kick;
                    _clickKick.TryGetValue(k, out kick);
                    float target = (k == _pressedId || kick > 0.42f) ? 1f : 0f;
                    float cur = _pressAnim[k];
                    if (Math.Abs(cur - target) > 0.002f)
                    {
                        cur = Gfx.Approach(cur, target, dt, target > cur ? 34f : 22f);
                        _pressAnim[k] = cur;
                        active = true;
                    }
                    else if (target <= 0f) _pressAnim.Remove(k);
                    else _pressAnim[k] = 1f;
                }
            }

            // 5. Confirmation flash decay (e.g. preset default reset, reload hotkeys)
            if (_flashAnim.Count > 0)
            {
                _animKeyBuf.Clear();
                foreach (string k in _flashAnim.Keys) _animKeyBuf.Add(k);
                for (int i = 0; i < _animKeyBuf.Count; i++)
                {
                    string k = _animKeyBuf[i];
                    float v = _flashAnim[k] - dt * 2.3f;
                    if (v > 0.001f) { _flashAnim[k] = v; active = true; }
                    else _flashAnim.Remove(k);
                }
            }

            // 6. Stepper horizontal value nudge springs
            if (_nudgeAnim.Count > 0)
            {
                _animKeyBuf.Clear();
                foreach (string k in _nudgeAnim.Keys) _animKeyBuf.Add(k);
                for (int i = 0; i < _animKeyBuf.Count; i++)
                {
                    string k = _animKeyBuf[i];
                    SpringVal s = _nudgeAnim[k];
                    if (Math.Abs(s.Pos) > 0.003f || Math.Abs(s.Vel) > 0.02f)
                    {
                        for (int st = 0; st < subSteps; st++)
                        {
                            float force = -s.Pos * 380f;
                            s.Vel = (s.Vel + force * sdt) * (float)Math.Exp(-22f * sdt);
                            s.Pos += s.Vel * sdt;
                        }
                        active = true;
                    }
                    else _nudgeAnim.Remove(k);
                }
            }

            // 7. Segmented group spring-gliding selection pills
            if (_segStates.Count > 0)
            {
                foreach (SegState seg in _segStates.Values)
                {
                    if (Math.Abs(seg.Target - seg.Pos) > 0.002f || Math.Abs(seg.Vel) > 0.015f)
                    {
                        for (int st = 0; st < subSteps; st++)
                        {
                            float force = (seg.Target - seg.Pos) * 380f;
                            seg.Vel = (seg.Vel + force * sdt) * (float)Math.Exp(-28f * sdt);
                            seg.Pos += seg.Vel * sdt;
                        }
                        active = true;
                    }
                    else { seg.Pos = seg.Target; seg.Vel = 0f; }

                    float targetA = seg.TargetVisible ? 1f : 0f;
                    if (Math.Abs(seg.Alpha - targetA) > 0.002f)
                    {
                        seg.Alpha = Gfx.Approach(seg.Alpha, targetA, dt, 20f);
                        active = true;
                    }
                    else seg.Alpha = targetA;
                }
            }

            // 8. Click ripples
            for (int i = _pulses.Count - 1; i >= 0; i--)
            {
                _pulses[i].Progress += dt * 3.0f;
                if (_pulses[i].Progress >= 1f) _pulses.RemoveAt(i);
                else active = true;
            }

            // 9. Preview eye blink
            if (_eyeBlink > 0f)
            {
                _eyeBlink = Math.Max(0f, _eyeBlink - dt * 4.4f);
                if (_eyeBlink > 0f) active = true;
            }

            // 10. Mini-screen pill smooth glide (on snap presets / reset)
            if (_activeTab == 1 && _miniPillInit && _activeDrag != "miniscreen")
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Point cp = _osd.CardPosition;
                Size cs = _osd.CardPixelSize;
                float tx = Gfx.Clamp01((cp.X - wa.Left) / (float)Math.Max(1, wa.Width - cs.Width));
                float ty = Gfx.Clamp01((cp.Y - wa.Top) / (float)Math.Max(1, wa.Height - cs.Height));
                if (Math.Abs(_miniPillX - tx) > 0.0015f || Math.Abs(_miniPillY - ty) > 0.0015f)
                {
                    _miniPillX = Gfx.Approach(_miniPillX, tx, dt, 18f);
                    _miniPillY = Gfx.Approach(_miniPillY, ty, dt, 18f);
                    active = true;
                }
                else { _miniPillX = tx; _miniPillY = ty; }
            }

            // 11. Help "?" & header tooltip smooth fade & slide
            bool wantTip = (_hoveredId != null &&
                (_hoveredId.StartsWith("help:") || _hoveredId == "fullscreen_hdr") &&
                !string.IsNullOrEmpty(_tooltipText));
            float tipTgt = wantTip ? 1f : 0f;
            if (Math.Abs(_tooltipAnim - tipTgt) > 0.002f)
            {
                _tooltipAnim = Gfx.Approach(_tooltipAnim, tipTgt, dt, wantTip ? 20f : 18f);
                active = true;
            }
            else
            {
                _tooltipAnim = tipTgt;
                if (!wantTip) _tooltipText = null;
            }

            return active;
        }

        private float HoverT(string id)
        {
            if (id == null) return 0f;
            float v;
            return _hoverAnim.TryGetValue(id, out v) ? v : 0f;
        }

        private float HoverSpring(string id)
        {
            if (id == null) return 0f;
            SpringVal s;
            return _hoverSpring.TryGetValue(id, out s) ? s.Pos : 0f;
        }

        private float PressT(string id)
        {
            if (id == null) return 0f;
            float v;
            return _pressAnim.TryGetValue(id, out v) ? v : 0f;
        }

        private float ClickKick(string id)
        {
            if (id == null) return 0f;
            float v;
            return _clickKick.TryGetValue(id, out v) ? v : 0f;
        }

        private float FlashT(string id)
        {
            if (id == null) return 0f;
            float v;
            return _flashAnim.TryGetValue(id, out v) ? v : 0f;
        }

        private float NudgeT(string id)
        {
            if (id == null) return 0f;
            SpringVal s;
            return _nudgeAnim.TryGetValue(id, out s) ? s.Pos : 0f;
        }

        private void TriggerNudge(string id, float dir)
        {
            SpringVal s;
            if (!_nudgeAnim.TryGetValue(id, out s))
            {
                s = new SpringVal();
                _nudgeAnim[id] = s;
            }
            s.Pos = Gfx.Clamp01(Math.Abs(s.Pos + dir * 0.45f)) * (dir >= 0f ? 1f : -1f);
            s.Vel = dir * 16f;
            StartLoop();
        }

        private void TriggerClick(string id, RectangleF rect, PointF pt, bool accentPulse)
        {
            if (string.IsNullOrEmpty(id)) return;
            _pressedId = id;
            _clickKick[id] = 1f;
            _pressAnim[id] = Math.Max(PressT(id), 0.35f);

            float nx = rect.Width > 1f ? Gfx.Clamp01((pt.X - rect.X) / rect.Width) : 0.5f;
            float ny = rect.Height > 1f ? Gfx.Clamp01((pt.Y - rect.Y) / rect.Height) : 0.5f;
            if (_pulses.Count >= 10) _pulses.RemoveAt(0);
            ClickPulse p = new ClickPulse();
            p.Id = id;
            p.NormX = nx;
            p.NormY = ny;
            p.Progress = 0f;
            p.UseAccent = accentPulse;
            _pulses.Add(p);
            StartLoop();
        }

        private void DrawButtonPulses(Graphics g, string id, RectangleF r, float radius, float a)
        {
            if (_pulses.Count == 0 || string.IsNullOrEmpty(id)) return;
            for (int i = 0; i < _pulses.Count; i++)
            {
                ClickPulse p = _pulses[i];
                if (p.Id != id) continue;
                float eased = Gfx.EaseOutCubic(p.Progress);
                float cx = r.X + p.NormX * r.Width;
                float cy = r.Y + p.NormY * r.Height;
                float maxRad = (float)Math.Sqrt(r.Width * r.Width + r.Height * r.Height) * 0.92f;
                float rad = 4f + eased * maxRad;
                int alpha = Gfx.Clamp((int)((1f - p.Progress) * (p.UseAccent ? 70f : 44f) * a), 0, 255);
                if (alpha <= 1 || rad < 2f) continue;

                Color col = p.UseAccent ? _accentShown : Color.White;
                GraphicsState st = g.Save();
                using (GraphicsPath clip = Gfx.RoundRect(r, radius))
                {
                    g.SetClip(clip, CombineMode.Intersect);
                    RectangleF er = new RectangleF(cx - rad, cy - rad, rad * 2f, rad * 2f);
                    using (GraphicsPath ep = new GraphicsPath())
                    {
                        ep.AddEllipse(er);
                        using (PathGradientBrush pgb = new PathGradientBrush(ep))
                        {
                            pgb.CenterColor = Color.FromArgb(alpha, col);
                            pgb.SurroundColors = new Color[] { Color.FromArgb(0, col) };
                            g.FillPath(pgb, ep);
                        }
                    }
                }
                g.Restore(st);
            }
        }

        private static int ColorDist(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        }

        #endregion

        #region Mouse & Drag

        private PointF ToLogical(Point p) { return new PointF(p.X / _dpi, p.Y / _dpi); }

        private HitItem HitTest(PointF pt)
        {
            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                if (_hits[i].Rect.Contains(pt)) return _hits[i];
            }
            return null;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            PointF pt = ToLogical(e.Location);
            HitItem hit = HitTest(pt);
            if (hit != null && hit.Id.StartsWith("numedit:"))
            {
                string target = hit.Id.Substring(8);
                int delta = (e.Delta > 0 ? 1 : -1) * ((Control.ModifierKeys & Keys.Shift) != 0 ? 5 : 1);
                StepNumberTarget(target, delta);
                if (_editingNumId == target) _editingNumBuf = GetNumberTarget(target).ToString();
                TriggerNudge(target, delta > 0 ? 1f : -1f);
                return;
            }
            if (_activeTab == 4 && _maxScroll > 0f)
            {
                _scrollTarget -= e.Delta * 0.38f;
                if (_scrollTarget < 0f) _scrollTarget = 0f;
                if (_scrollTarget > _maxScroll) _scrollTarget = _maxScroll;
                StartLoop();
            }
            else if ((_activeTab == 5 || _activeTab == 6) && _clMaxScroll > 0f)
            {
                _clScrollTarget -= e.Delta * 0.42f;
                if (_clScrollTarget < 0f) _clScrollTarget = 0f;
                if (_clScrollTarget > _clMaxScroll) _clScrollTarget = _clMaxScroll;
                StartLoop();
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            PointF pt = ToLogical(e.Location);
            RectangleF topBar = new RectangleF(Margin, Margin, WinW - 86f, 48f);
            if (topBar.Contains(pt) && HitTest(pt) == null)
            {
                _settings.HasFlyoutPosition = false;
                _settings.Save();
                DockToTray();
                RenderLayered(false);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;

            if (_isRecordingUi)
            {
                _isRecordingUi = false;
                _input.CancelRecording();
                ShowStatus(null);
                RenderLayered(false);
                return;
            }

            PointF pt = ToLogical(e.Location);

            if (_editingNumId != null)
            {
                HitItem numCheck = HitTest(pt);
                if (numCheck == null || numCheck.Id != ("numedit:" + _editingNumId))
                {
                    CommitNumberEdit();
                    RenderLayered(false);
                }
            }

            if (_closeRect.Contains(pt)) { TriggerClick("close", _closeRect, pt, false); CloseAnimated(); return; }
            if (_previewBtnRect.Contains(pt)) { TriggerClick("preview_hdr", _previewBtnRect, pt, true); _eyeBlink = 1f; _osd.ShowPreview(); return; }
            if (_fullscreenBtnRect.Contains(pt))
            {
                TriggerClick("fullscreen_hdr", _fullscreenBtnRect, pt, true);
                Action fs = FullscreenRequested;
                if (fs != null) fs();
                return;
            }

            if (_activeTab == 1 || _activeTab == 2 || _activeTab == 3)
            {
                if (_activeTab == 2 && Gfx.Inset(_hueRect, -6f).Contains(pt)) { _activeDrag = "hue"; Capture = true; StartLoop(); UpdateSliderFromPoint("hue", pt); return; }
                if (_activeTab == 2 && Gfx.Inset(_sizeRect, -6f).Contains(pt)) { _activeDrag = "size"; Capture = true; StartLoop(); UpdateSliderFromPoint("size", pt); return; }
                if (_activeTab == 2 && !_settings.AlwaysShowOverlay && Gfx.Inset(_hideRect, -6f).Contains(pt)) { _activeDrag = "hide"; Capture = true; StartLoop(); UpdateSliderFromPoint("hide", pt); return; }
                if (_activeTab == 2 && Gfx.Inset(_sensRect, -6f).Contains(pt)) { _activeDrag = "sens"; Capture = true; StartLoop(); UpdateSliderFromPoint("sens", pt); return; }
                if (_activeTab == 2 && _settings.BackgroundMode != OverlayBackgroundMode.Transparent && Gfx.Inset(_opacityRect, -6f).Contains(pt)) { _activeDrag = "opacity"; Capture = true; StartLoop(); UpdateSliderFromPoint("opacity", pt); return; }
                if (_activeTab == 3 && Gfx.Inset(_fsBgOpacityRect, -6f).Contains(pt)) { _activeDrag = "fsbgopacity"; Capture = true; StartLoop(); UpdateSliderFromPoint("fsbgopacity", pt); return; }
                if (_activeTab == 3 && _settings.IdleFullscreenEnabled && Gfx.Inset(_fsIdleMinRect, -6f).Contains(pt)) { _activeDrag = "fsidlemin"; Capture = true; StartLoop(); UpdateSliderFromPoint("fsidlemin", pt); return; }
                if (_activeTab == 1 && _miniScreenRect.Contains(pt))
                {
                    HitItem snapHit = HitTest(pt);
                    if (snapHit != null && snapHit.Id.StartsWith("snap:")) { TriggerClick(snapHit.Id, snapHit.Rect, pt, true); HandleClick(snapHit); return; }
                    _activeDrag = "miniscreen"; Capture = true; UpdateMiniScreenFromPoint(pt, false); return;
                }
            }

            HitItem hit = HitTest(pt);
            if (hit != null)
            {
                if (hit.Id.StartsWith("help:")) return;
                bool accentPulse = hit.Id == "btn:reload" || hit.Id == "btn:resetctl" || hit.Id.StartsWith("presetdef:") || hit.Id.StartsWith("chip:add:") || hit.Id.StartsWith("font:");
                TriggerClick(hit.Id, hit.Rect, pt, accentPulse);
                HandleClick(hit);
                return;
            }

            RectangleF topBar = new RectangleF(Margin, Margin, WinW, 50f);
            RectangleF railEmpty = new RectangleF(Margin, Margin, RailW, WinH);
            if (topBar.Contains(pt) || railEmpty.Contains(pt))
            {
                _draggingWin = true;
                _dragStartMouse = Control.MousePosition;
                _lastDragMouse = _dragStartMouse;
                _dragStartWin = new Point(_winX, _winY);
                Capture = true;
                StartLoop();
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
                    if (_shadowCache != null) g.DrawImageUnscaled(_shadowCache, 0, 0);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.ScaleTransform(_dpi, _dpi);

                    RectangleF card = new RectangleF(Margin, Margin, WinW, WinH);
                    LiquidGlass.DrawGlassBase(g, card, Radius, null, WindowCardScreenRect(), false,
                        Color.FromArgb(255, 20, 20, 22), _accentShown, 0, false);
                    DrawShellAndContent(g, card);
                    DrawWindowRim(g, card, Radius);
                }
            }
            finally
            {
                target.UnbindForGdiText();
            }
        }

        private void RenderDragFast()
        {
            if (!IsHandleCreated || !_dragCache.IsReady)
            {
                RenderLayered(true);
                return;
            }

            int m = (int)Math.Round(Margin * _dpi);
            Rectangle cardPx = new Rectangle(m, m, (int)Math.Round(WinW * _dpi), (int)Math.Round(WinH * _dpi));
            _dragCache.CompositeFast(_surface, _backdrop, _dragClipRgn, cardPx, WindowCardScreenRect());
            _surface.Present(Handle, new Point(_winX - m, _winY - m), 255);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            PointF pt = ToLogical(e.Location);

            if (_draggingWin)
            {
                // Position updates run on the monitor-refresh FramePacer cadence (e.g. 240 Hz)
                return;
            }

            if (_activeDrag != null)
            {
                if (_activeDrag == "miniscreen") UpdateMiniScreenFromPoint(pt, false);
                else UpdateSliderFromPoint(_activeDrag, pt);
                return;
            }

            HitItem hit = HitTest(pt);
            string newHover = _closeRect.Contains(pt) ? "close"
                            : (_previewBtnRect.Contains(pt) ? "preview_hdr"
                            : (_fullscreenBtnRect.Contains(pt) ? "fullscreen_hdr"
                            : (hit != null ? hit.Id : null)));
            if (newHover == null)
            {
                if (_activeTab == 2)
                {
                    if (Gfx.Inset(_hueRect, -7f).Contains(pt)) newHover = "slider:hue";
                    else if (Gfx.Inset(_sizeRect, -7f).Contains(pt)) newHover = "slider:size";
                    else if (!_settings.AlwaysShowOverlay && Gfx.Inset(_hideRect, -7f).Contains(pt)) newHover = "slider:hide";
                    else if (Gfx.Inset(_sensRect, -7f).Contains(pt)) newHover = "slider:sens";
                    else if (_settings.BackgroundMode != OverlayBackgroundMode.Transparent && Gfx.Inset(_opacityRect, -7f).Contains(pt)) newHover = "slider:opacity";
                }
                else if (_activeTab == 3)
                {
                    if (Gfx.Inset(_fsBgOpacityRect, -7f).Contains(pt)) newHover = "slider:fsbgopacity";
                    else if (_settings.IdleFullscreenEnabled && Gfx.Inset(_fsIdleMinRect, -7f).Contains(pt)) newHover = "slider:fsidlemin";
                }
            }
            if (newHover != _hoveredId)
            {
                _hoveredId = newHover;
                bool isHelp = (newHover != null && newHover.StartsWith("help:"));
                Cursor = isHelp ? Cursors.Help : Cursors.Default;
                if (isHelp && hit != null && hit.Tag is string)
                {
                    _tooltipText = (string)hit.Tag;
                    _tooltipAnchor = new PointF(hit.Rect.X + hit.Rect.Width * 0.5f, hit.Rect.Y + 2f);
                }
                else if (newHover == "fullscreen_hdr")
                {
                    _tooltipText = Lang.T("fs.open.tip");
                    _tooltipAnchor = new PointF(_fullscreenBtnRect.X + _fullscreenBtnRect.Width * 0.5f, _fullscreenBtnRect.Y + 12f);
                }
                StartLoop();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            Cursor = Cursors.Default;
            if (_hoveredId != null || _pressedId != null)
            {
                _hoveredId = null;
                if (_activeDrag == null && !_draggingWin) _pressedId = null;
                StartLoop();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_pressedId != null)
            {
                _pressedId = null;
                StartLoop();
            }
            if (_draggingWin)
            {
                _draggingWin = false;
                Capture = false;
                _pacer.Stop();
                _dragCache.Release();

                Point cur = Control.MousePosition;
                _winX = _dragStartWin.X + (cur.X - _dragStartMouse.X);
                _winY = _dragStartWin.Y + (cur.Y - _dragStartMouse.Y);
                Point clamped = ClampToVisibleScreens(new Point(_winX, _winY));
                _winX = clamped.X;
                _winY = clamped.Y;
                _settings.HasFlyoutPosition = true;
                _settings.FlyoutX = _winX;
                _settings.FlyoutY = _winY;
                _settings.Save();
                RenderLayered(false);
            }

            if (_activeDrag != null)
            {
                string finished = _activeDrag;
                _activeDrag = null;
                Capture = false;
                _settings.Save();
                StartLoop();
                if (finished == "miniscreen" || finished == "size" || finished == "opacity") _osd.ShowPreview();
            }
        }

        private void UpdateSliderFromPoint(string which, PointF pt)
        {
            if (which == "hue")
            {
                float t = Gfx.Clamp01((pt.X - _hueRect.X) / Math.Max(1f, _hueRect.Width));
                _currentHue = t * 360f;
                _settings.Accent = Gfx.FromHsv(_currentHue, 0.72f, 0.90f);
                _settings.UseCoverColor = false;
                _accentShown = _settings.Accent;
                NotifyChanged();
                RenderLayered(false);
            }
            else if (which == "size")
            {
                float t = Gfx.Clamp01((pt.X - _sizeRect.X) / Math.Max(1f, _sizeRect.Width));
                int pct = (int)Math.Round((75f + t * 75f) / 5f) * 5;
                if (pct != _settings.OsdScalePercent)
                {
                    _settings.OsdScalePercent = pct;
                    NotifyChanged();
                    RenderLayered(false);
                }
            }
            else if (which == "hide")
            {
                float t = Gfx.Clamp01((pt.X - _hideRect.X) / Math.Max(1f, _hideRect.Width));
                int ms = (int)Math.Round((600f + t * 4400f) / 200f) * 200;
                if (ms != _settings.AutoHideMs)
                {
                    _settings.AutoHideMs = ms;
                    NotifyChanged();
                    RenderLayered(false);
                }
            }
            else if (which == "sens")
            {
                float t = Gfx.Clamp01((pt.X - _sensRect.X) / Math.Max(1f, _sensRect.Width));
                int pct = (int)Math.Round((50f + t * 250f) / 10f) * 10;
                if (pct != _settings.AudioSensitivityPercent)
                {
                    _settings.AudioSensitivityPercent = pct;
                    NotifyChanged();
                    RenderLayered(false);
                }
            }
            else if (which == "opacity")
            {
                float t = Gfx.Clamp01((pt.X - _opacityRect.X) / Math.Max(1f, _opacityRect.Width));
                int pct = (int)Math.Round((t * 100f) / 5f) * 5;
                if (pct != _settings.OverlayOpacityPercent)
                {
                    _settings.OverlayOpacityPercent = pct;
                    NotifyChanged();
                    RenderLayered(false);
                }
            }
            else if (which == "fsbgopacity")
            {
                float t = Gfx.Clamp01((pt.X - _fsBgOpacityRect.X) / Math.Max(1f, _fsBgOpacityRect.Width));
                int pct = (int)Math.Round((15f + t * 85f) / 5f) * 5;
                if (pct != _settings.FullscreenBgOpacityPercent)
                {
                    _settings.FullscreenBgOpacityPercent = pct;
                    NotifyChanged();
                    RenderLayered(false);
                }
            }
            else if (which == "fsidlemin")
            {
                float t = Gfx.Clamp01((pt.X - _fsIdleMinRect.X) / Math.Max(1f, _fsIdleMinRect.Width));
                int mins = Gfx.Clamp((int)Math.Round(1f + t * 29f), 1, 30);
                if (mins != _settings.IdleFullscreenMinutes)
                {
                    _settings.IdleFullscreenMinutes = mins;
                    NotifyChanged();
                    RenderLayered(false);
                }
            }
        }

        private void UpdateMiniScreenFromPoint(PointF pt, bool preview)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Size cs = _osd.CardPixelSize;
            float rx = Gfx.Clamp01((pt.X - _miniScreenRect.X) / Math.Max(1f, _miniScreenRect.Width));
            float ry = Gfx.Clamp01((pt.Y - _miniScreenRect.Y) / Math.Max(1f, _miniScreenRect.Height));

            int x = wa.Left + (int)Math.Round(rx * Math.Max(1, wa.Width - cs.Width));
            int y = wa.Top + (int)Math.Round(ry * Math.Max(1, wa.Height - cs.Height));

            Point clamped = _osd.SetCardPosition(x, y, preview);
            _settings.HasCustomPosition = true;
            _settings.CardX = clamped.X;
            _settings.CardY = clamped.Y;
            _miniPillX = Gfx.Clamp01((clamped.X - wa.Left) / (float)Math.Max(1, wa.Width - cs.Width));
            _miniPillY = Gfx.Clamp01((clamped.Y - wa.Top) / (float)Math.Max(1, wa.Height - cs.Height));
            _miniPillInit = true;
            RenderLayered(false);
        }

        private void HandleClick(HitItem hit)
        {
            string id = hit.Id;

            if (id.StartsWith("tab:"))
            {
                CommitNumberEdit();
                int idx = (int)hit.Tag;
                if (idx != _activeTab)
                {
                    if (idx < 5) _whatsNewInstalled = false;
                    _activeTab = idx;
                    _tabFade = 0f;
                    _tooltipAnim = 0f;
                    _tooltipText = null;
                    Cursor = Cursors.Default;
                    StartLoop();
                }
                return;
            }
            if (id.StartsWith("hold:")) { _settings.MainHold = (HoldKind)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id.StartsWith("step:")) { _editingNumId = null; _settings.StepPercent = (int)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id.StartsWith("numdec:")) { int d = (Control.ModifierKeys & Keys.Shift) != 0 ? -5 : -1; string tgt = id.Substring(7); StepNumberTarget(tgt, d); TriggerNudge(tgt, -1f); return; }
            if (id.StartsWith("numinc:")) { int d = (Control.ModifierKeys & Keys.Shift) != 0 ? 5 : 1; string tgt = id.Substring(7); StepNumberTarget(tgt, d); TriggerNudge(tgt, 1f); return; }
            if (id.StartsWith("numedit:")) { _editingNumId = id.Substring(8); _editingNumBuf = ""; StartLoop(); return; }
            if (id.StartsWith("presetdef:"))
            {
                int idx;
                if (int.TryParse(id.Substring(10), out idx) && idx >= 0 && idx < 4)
                {
                    if (_editingNumId == ("preset:" + idx)) { _editingNumId = null; _editingNumBuf = null; }
                    _settings.SetPresetPercent(idx, (idx + 1) * 25);
                    _settings.Save();
                    NotifyChanged();
                    _flashAnim["preset:" + idx] = 1f;
                    _flashAnim[id] = 1f;
                    StartLoop();
                }
                return;
            }
            if (id == "tog:custompresets") { CommitNumberEdit(); _settings.CustomPresetsEnabled = !_settings.CustomPresetsEnabled; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:wheel") { _settings.MouseWheelEnabled = !_settings.MouseWheelEnabled; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:startup")
            {
                bool next = !_startupEnabledCached;
                AppSettings.SetStartupEnabled(next);
                _startupEnabledCached = AppSettings.IsStartupEnabled();
                NotifyChanged();
                StartLoop();
                return;
            }
            if (id == "tog:pausezero") { _settings.PauseAtZero = !_settings.PauseAtZero; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "vis:off") { _settings.ShowOsd = false; _settings.AlwaysShowOverlay = false; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "vis:auto") { _settings.ShowOsd = true; _settings.AlwaysShowOverlay = false; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id == "vis:always") { _settings.ShowOsd = true; _settings.AlwaysShowOverlay = true; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "ctmode:off" && _settings.ShowOsd && _settings.AlwaysShowOverlay) { _settings.ClickThroughOverlay = false; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "ctmode:controls" && _settings.ShowOsd && _settings.AlwaysShowOverlay) { _settings.ClickThroughOverlay = true; _settings.ClickThroughAllowControls = true; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "ctmode:full" && _settings.ShowOsd && _settings.AlwaysShowOverlay) { _settings.ClickThroughOverlay = true; _settings.ClickThroughAllowControls = false; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "titlemode:off") { _settings.ShowTrackInfo = false; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id == "titlemode:trim") { _settings.ShowTrackInfo = true; _settings.ScrollLongTitles = false; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id == "titlemode:scroll") { _settings.ShowTrackInfo = true; _settings.ScrollLongTitles = true; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id == "tog:trackpop") { _settings.ShowOnTrackChange = !_settings.ShowOnTrackChange; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:extracontrols") { _settings.ShowExtraControls = !_settings.ShowExtraControls; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("lang:")) { _settings.Language = (string)hit.Tag; Lang.Current = _settings.Language; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "btn:changelog") { ShowChangelogTab(); return; }
            if (id.StartsWith("gh:")) { OpenGitHubUrl(hit.Tag as string); return; }
            if (id == "btn:reload") { _input.ReinstallHooks(); _flashAnim["btn:reload"] = 1f; StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("iconmode:")) { _settings.IconMode = (OverlayIconMode)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("ctrlmode:")) { _settings.PlaybackControlsMode = (OverlayRevealMode)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("progmode:")) { _settings.SongProgressMode = (OverlayRevealMode)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("bgmode:")) { _settings.BackgroundMode = (OverlayBackgroundMode)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("fsstage:")) { _settings.FullscreenMode = (FullscreenStage)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id.StartsWith("fsbg:")) { _settings.FullscreenBackground = (FullscreenBackgroundMode)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:idlefs") { _settings.IdleFullscreenEnabled = !_settings.IdleFullscreenEnabled; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "btn:fslaunch") { Action fs = FullscreenRequested; if (fs != null) fs(); return; }
            if (id.StartsWith("colormode:")) { _settings.UseCoverColor = (bool)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id.StartsWith("font:"))
            {
                _settings.UiFont = (AppFont)hit.Tag;
                Gfx.ActiveFont = _settings.UiFont;
                _settings.Save();
                RebuildFonts();
                NotifyChanged();
                StartLoop();
                _osd.ShowPreview();
                return;
            }
            if (id.StartsWith("swatch:"))
            {
                _settings.Accent = (Color)hit.Tag;
                _settings.UseCoverColor = false;
                _currentHue = RgbToHue(_settings.Accent);
                _settings.Save();
                NotifyChanged();
                StartLoop();
                _osd.ShowPreview();
                return;
            }
            if (id == "btn:reposition") { StartLoop(); _osd.EnterMoveMode(); return; }
            if (id == "btn:resetpos") { _settings.HasCustomPosition = false; _settings.CardX = 0; _settings.CardY = 0; _settings.Save(); _osd.ResetToDefaultPosition(true); StartLoop(); return; }
            if (id.StartsWith("snap:"))
            {
                OsdSnapPreset preset = (OsdSnapPreset)hit.Tag;
                Point pt = _osd.ComputePresetPosition(preset);
                Point clamped = _osd.SetCardPosition(pt.X, pt.Y, true);
                _settings.HasCustomPosition = true;
                _settings.CardX = clamped.X;
                _settings.CardY = clamped.Y;
                _settings.Save();
                StartLoop();
                return;
            }
            if (id.StartsWith("chip:del:")) { _settings.Bindings.Remove((KeyBinding)hit.Tag); _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id.StartsWith("chip:edit:")) { KeyBinding b = (KeyBinding)hit.Tag; BeginRecording(b.Action, b); return; }
            if (id.StartsWith("chip:add:")) { BeginRecording((ActionKind)hit.Tag, null); return; }
            if (id == "btn:resetctl") { _settings.Bindings = Bindings.CreateDefaults(); _settings.Save(); NotifyChanged(); _flashAnim["btn:resetctl"] = 1f; ShowStatus(Lang.T("ctl.restored")); StartLoop(); return; }
            if (id == "btn:update" && _updater != null)
            {
                if (_updater.Status == UpdateStatus.Available || (_updater.Status == UpdateStatus.Error && _updater.Available != null))
                {
                    _updater.StartDownloadAndInstall();
                }
                else if (_updater.Status == UpdateStatus.Error)
                {
                    _updater.CheckNow(true);
                }
                return;
            }
        }

        private void BeginRecording(ActionKind action, KeyBinding replaceTarget)
        {
            _isRecordingUi = true;
            _recAction = action;
            _recReplaceTarget = replaceTarget;
            ShowStatus(Lang.T("ctl.recording"));
            _input.StartRecording();
            StartLoop();
        }

        private void OnRecordingFinished(KeyBinding captured)
        {
            _isRecordingUi = false;
            if (captured == null) { ShowStatus(null); RenderLayered(false); return; }

            if ((captured.Input == InputKind.MouseLeft || captured.Input == InputKind.MouseRight) && captured.Hold == HoldKind.None)
            {
                ShowStatus(Lang.T("ctl.invalid"));
                StartLoop();
                return;
            }

            HoldKind storeHold = (captured.Hold == _settings.MainHold) ? HoldKind.Main : captured.Hold;
            KeyBinding created = new KeyBinding(_recAction, storeHold, captured.Input, captured.Vk);

            bool movedFromElsewhere = false;
            for (int i = _settings.Bindings.Count - 1; i >= 0; i--)
            {
                KeyBinding existing = _settings.Bindings[i];
                if (existing == _recReplaceTarget) continue;
                if (Bindings.SameTrigger(existing, created, _settings.MainHold))
                {
                    if (existing.Action != _recAction) movedFromElsewhere = true;
                    _settings.Bindings.RemoveAt(i);
                }
            }

            if (_recReplaceTarget != null)
            {
                int idx = _settings.Bindings.IndexOf(_recReplaceTarget);
                if (idx >= 0) _settings.Bindings[idx] = created;
                else _settings.Bindings.Add(created);
            }
            else _settings.Bindings.Add(created);

            _settings.Save();
            NotifyChanged();
            ShowStatus(movedFromElsewhere ? Lang.T("ctl.replaced") : Lang.T("ctl.saved"));
            StartLoop();
        }

        private void ShowStatus(string msg)
        {
            _statusMessage = msg;
            _statusUntilMs = string.IsNullOrEmpty(msg) ? 0 : (_clock.Elapsed.TotalMilliseconds + 3200.0);
        }

        private void NotifyChanged()
        {
            if (_onChanged != null) _onChanged();
        }

        #endregion

        #region Rendering

        private void BuildShadowCache()
        {
            int w = CanvasPixelW;
            int h = CanvasPixelH;
            if (_shadowCache != null) _shadowCache.Dispose();
            _shadowCache = new Bitmap(w, h, PixelFormat.Format32bppPArgb);

            using (Graphics g = Graphics.FromImage(_shadowCache))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(_dpi, _dpi);

                RectangleF card = new RectangleF(Margin, Margin, WinW, WinH);
                Gfx.DrawShadowOutside(g, card, Radius, 0.92f);
            }
        }

        private void RenderLayered(bool isDragging)
        {
            if (!IsHandleCreated || _openAnim <= 0.005f) return;
            if (_shadowCache == null) BuildShadowCache();

            _hits.Clear();
            Bitmap bmp = _surface.BeginDraw(CanvasPixelW, CanvasPixelH);
            _surface.BindForGdiText();
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.Clear(Color.Transparent);
                    g.CompositingMode = CompositingMode.SourceOver;

                    g.DrawImageUnscaled(_shadowCache, 0, 0);

                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.ScaleTransform(_dpi, _dpi);

                    RectangleF card = new RectangleF(Margin, Margin, WinW, WinH);

                    // Crisp solid matte neutral-graphite surface (zero muddy desktop blur bleed)
                    using (GraphicsPath cp = Gfx.RoundRect(card, Radius))
                    using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 20, 20, 22)))
                    {
                        g.FillPath(bg, cp);
                    }

                    DrawShellAndContent(g, card);

                    DrawWindowRim(g, card, Radius);
                }
            }
            finally
            {
                _surface.UnbindForGdiText();
            }

            int m = (int)Math.Round(Margin * _dpi);
            float eased = Gfx.EaseOutCubic(_openAnim);
            int slideY = (int)Math.Round((1f - eased) * 12f * _dpi);
            byte alpha = (byte)Gfx.Clamp((int)Math.Round(eased * 255f), 0, 255);
            _surface.Present(Handle, new Point(_winX - m, _winY - m + slideY), alpha);
        }

        private static void DrawWindowRim(Graphics g, RectangleF r, float radius)
        {
            using (GraphicsPath outer = Gfx.RoundRect(Gfx.Inset(r, -0.5f), radius + 0.5f))
            using (Pen dark = new Pen(Color.FromArgb(135, 0, 0, 0), 1f))
            {
                g.DrawPath(dark, outer);
            }
            using (GraphicsPath path = Gfx.RoundRect(r, radius))
            using (Pen rim = new Pen(Color.FromArgb(255, 42, 42, 49), 1f))
            {
                g.DrawPath(rim, path);
            }
        }

        private void DrawShellAndContent(Graphics g, RectangleF card)
        {
            // Solid recessed tonal sidebar
            GraphicsState st = g.Save();
            using (GraphicsPath clip = Gfx.RoundRect(card, Radius))
            {
                g.SetClip(clip);
                using (SolidBrush railBg = new SolidBrush(Color.FromArgb(255, 15, 15, 17)))
                {
                    g.FillRectangle(railBg, card.X, card.Y, RailW, card.Height);
                }
            }
            g.Restore(st);

            // Crisp hairline divider
            using (Pen div = new Pen(Color.FromArgb(255, 34, 34, 39), 1f))
            {
                g.DrawLine(div, card.X + RailW, card.Y, card.X + RailW, card.Bottom);
            }

            DrawSidebar(g, new RectangleF(card.X, card.Y, RailW, card.Height));

            // Right content area
            float contentX = card.X + RailW + 22f;
            float contentW = card.Width - RailW - 44f;

            string[] titles = new string[]
            {
                Lang.T("tab.general"), Lang.T("tab.overlay"), Lang.T("tab.style"),
                Lang.T("tab.fullscreen"), Lang.T("tab.controls"),
                Lang.T("tab.changelog"), Lang.T("tab.whatsnew")
            };
            int titleIdx = Math.Max(0, Math.Min(titles.Length - 1, _activeTab));

            Gfx.DrawCrispText(g, titles[titleIdx], _fPageTitle, Color.FromArgb(255, 244, 244, 246), contentX, card.Y + 16f, _dpi);

            DrawFullscreenHeaderButton(g, _fullscreenBtnRect);
            DrawHeaderIconButton(g, "preview_hdr", _previewBtnRect, false);
            DrawHeaderIconButton(g, "close", _closeRect, true);

            float pageAlpha = Gfx.EaseOutCubic(_tabFade);
            float pageSlide = (1f - pageAlpha) * 6f;
            RectangleF body = new RectangleF(contentX, card.Y + 56f + pageSlide, contentW, card.Height - 74f);

            if (_activeTab == 0) DrawGeneralTab(g, body, pageAlpha);
            else if (_activeTab == 1) DrawOverlayTab(g, body, pageAlpha);
            else if (_activeTab == 2) DrawStyleTab(g, body, pageAlpha);
            else if (_activeTab == 3) DrawFullscreenTab(g, body, pageAlpha);
            else if (_activeTab == 4) DrawControlsTab(g, body, pageAlpha);
            else if (_activeTab == 5) DrawChangelogTab(g, body, pageAlpha);
            else DrawWhatsNewTab(g, body, pageAlpha);

            DrawHelpTooltip(g, card);
        }

        private void DrawSidebar(Graphics g, RectangleF rail)
        {
            // Dynamic Audial C1 brand mark (tracks accent / cover color live)
            RectangleF mark = new RectangleF(rail.X + 16f, rail.Y + 17f, 30f, 30f);
            LiquidGlass.DrawAudialLogo(g, mark, _accentShown, true);

            Gfx.DrawCrispText(g, Lang.T("app.short"), _fBrand, Color.FromArgb(255, 242, 242, 245), rail.X + 54f, rail.Y + 15f, _dpi);

            // Subtle clickable version link — reads as quiet metadata at rest, gently wakes up on hover
            string verTxt = Lang.T("tag.version");
            float verW = Gfx.MeasureCrispWidth(g, verTxt, _fBadge, _dpi);
            float verX = rail.X + 54f;
            float verY = rail.Y + 34f;
            RectangleF verHit = new RectangleF(verX - 5f, verY - 2f, verW + 22f, 20f);
            _hits.Add(new HitItem("btn:changelog", verHit, null));
            float vHov = HoverT("btn:changelog");
            float vPress = PressT("btn:changelog");
            if (vHov > 0.01f)
            {
                using (GraphicsPath vp = Gfx.RoundRect(verHit, 5f))
                using (SolidBrush vb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(20 * vHov), 0, 255), 255, 255, 255)))
                    g.FillPath(vb, vp);
            }
            if (_hoveredId == "btn:changelog")
            {
                _tooltipText = Lang.T("cl.tip");
                _tooltipAnchor = new PointF(verHit.Right + 2f, verHit.Y + verHit.Height * 0.5f);
            }
            Color verCol = Gfx.Lerp(Color.FromArgb(255, 134, 134, 146), Color.FromArgb(255, 236, 238, 244), vHov);
            Gfx.DrawCrispText(g, verTxt, _fBadge, verCol, verX, verY + 1f + vPress * 0.5f, _dpi);

            // Subtle animated hairline underline on hover
            if (vHov > 0.02f)
            {
                using (Pen up = new Pen(Gfx.WithA(verCol, (int)(130 * vHov)), 1f))
                    g.DrawLine(up, verX, verY + 15.5f, verX + verW * vHov, verY + 15.5f);
            }

            // Minimal quiet chevron hints clickability without looking like a button box
            float chx = verX + verW + 6f + vHov * 2f;
            float chy = verY + 7.5f + vPress * 0.5f;
            Color chCol = Gfx.Lerp(Color.FromArgb(255, 96, 96, 108), Color.FromArgb(255, 224, 226, 234), vHov);
            using (Pen cp = new Pen(chCol, 1.25f))
            {
                cp.StartCap = LineCap.Round; cp.EndCap = LineCap.Round; cp.LineJoin = LineJoin.Round;
                g.DrawLine(cp, chx, chy - 2.6f, chx + 2.6f, chy);
                g.DrawLine(cp, chx + 2.6f, chy, chx, chy + 2.6f);
            }

            // Clean neutral vertical nav selector + subtle accent bar
            float navX = rail.X + 11f;
            float navW = rail.Width - 22f;
            float navTop = rail.Y + 68f;
            float navH = 38f;
            float navGap = 5f;

            float tempExtraOffset = (_tabIndicator > 4.01f) ? (Math.Min(1f, _tabIndicator - 4f) * 11f) : 0f;
            float indY = navTop + _tabIndicator * (navH + navGap) + tempExtraOffset;
            RectangleF indRect = new RectangleF(navX, indY, navW, navH);
            using (GraphicsPath ip = Gfx.RoundRect(indRect, 8f))
            using (SolidBrush ib = new SolidBrush(Color.FromArgb(255, 27, 27, 32)))
            using (Pen irim = new Pen(Color.FromArgb(255, 43, 43, 50), 1f))
            {
                g.FillPath(ib, ip);
                g.DrawPath(irim, ip);
            }
            float activeSlot = (_activeTab >= 5) ? 5f : _activeTab;
            float travel = Math.Min(1f, Math.Abs(_tabIndicator - activeSlot));
            float pipH = 18f + travel * 8f;
            float pipY = indRect.Y + (indRect.Height - pipH) * 0.5f;
            using (GraphicsPath pip = Gfx.RoundRect(new RectangleF(indRect.X + 2f, pipY, 2.5f, pipH), 1.25f))
            using (SolidBrush pb = new SolidBrush(_accentShown))
            {
                g.FillPath(pb, pip);
            }

            string[] navLabels = new string[]
            {
                Lang.T("tab.general"), Lang.T("tab.overlay"), Lang.T("tab.style"),
                Lang.T("tab.fullscreen"), Lang.T("tab.controls")
            };
            for (int i = 0; i < 5; i++)
            {
                RectangleF nr = new RectangleF(navX, navTop + i * (navH + navGap), navW, navH);
                string nid = "tab:" + i;
                _hits.Add(new HitItem(nid, nr, i));

                float activeBlend = Gfx.Clamp01(1f - Math.Abs(_tabIndicator - i));
                float hovRaw = HoverT(nid);
                float hovSp = HoverSpring(nid);
                float pressT = PressT(nid);
                float hovT = hovRaw * (1f - activeBlend);
                RectangleF drawNr = Gfx.Inset(nr, pressT * 1.1f - hovSp * 0.6f * (1f - activeBlend));
                if (hovT > 0.01f)
                {
                    using (GraphicsPath hp = Gfx.RoundRect(drawNr, 8f))
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(255 * hovT), 26, 26, 31)))
                    {
                        g.FillPath(hb, hp);
                    }
                }
                DrawButtonPulses(g, nid, drawNr, 8f, 1f);

                Color ic = Gfx.Lerp(Color.FromArgb(255, 146, 146, 158), Color.White, activeBlend);
                Color tc = Gfx.Lerp(Color.FromArgb(255, 184, 184, 194), Color.White, activeBlend);

                float iconAnim = hovSp + ClickKick(nid) * 0.55f;
                DrawNavIcon(g, i, nr.X + 14f, nr.Y + 10f, ic, iconAnim);
                float navTextScale = 1f + hovSp * 0.065f - pressT * 0.055f;
                using (StringFormat sf = LeftMiddleFormat())
                {
                    Gfx.DrawScaledText(g, navLabels[i], _fNav, tc, new RectangleF(nr.X + 38f, nr.Y, nr.Width - 44f, nr.Height), _dpi, sf, navTextScale);
                }
            }

            // Temporary sidebar tab (ONLY visible while viewing Changelog or What's new; vanishes when switching tabs)
            if (_activeTab == 5 || _activeTab == 6)
            {
                float sepY = navTop + 5f * (navH + navGap) + 2f;
                using (Pen sp = new Pen(Color.FromArgb(255, 34, 34, 41), 1f))
                    g.DrawLine(sp, navX + 6f, sepY, navX + navW - 6f, sepY);

                RectangleF tr = new RectangleF(navX, navTop + 5f * (navH + navGap) + 11f, navW, navH);
                string tLabel = (_activeTab == 5) ? Lang.T("tab.changelog") : Lang.T("tab.whatsnew");
                float activeBlend = Gfx.Clamp01(1f - Math.Abs(_tabIndicator - 5f));
                Color ic = (_activeTab == 6) ? Gfx.Lerp(Color.FromArgb(255, 180, 184, 196), _accentShown, activeBlend)
                                             : Gfx.Lerp(Color.FromArgb(255, 130, 130, 140), Color.White, activeBlend);
                Color tc = Gfx.Lerp(Color.FromArgb(255, 162, 162, 172), Color.White, activeBlend);
                DrawNavIcon(g, _activeTab, tr.X + 14f, tr.Y + 10f, ic, 0f);
                using (StringFormat sf = LeftMiddleFormat())
                {
                    Gfx.DrawCrispText(g, tLabel, _fNav, tc, new RectangleF(tr.X + 38f, tr.Y, tr.Width - 44f, tr.Height), _dpi, sf);
                }
            }

            // Live Spotify Mini Now-Playing Card pinned at bottom of rail
            RectangleF mini = new RectangleF(rail.X + 12f, rail.Bottom - 78f, rail.Width - 24f, 64f);
            DrawSidebarUpdateCard(g, new RectangleF(rail.X + 12f, mini.Y - 60f, rail.Width - 24f, 50f));
            LiquidGlass.DrawBentoCard(g, mini, 10f, 1f);

            RectangleF covR = new RectangleF(mini.X + 8f, mini.Y + 8f, 48f, 48f);
            if (_miniCover != null)
            {
                using (GraphicsPath cp = Gfx.RoundRect(covR, 7f))
                {
                    GraphicsState cst = g.Save();
                    g.SetClip(cp);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(_miniCover, covR);
                    g.Restore(cst);
                    using (Pen pen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f)) g.DrawPath(pen, cp);
                }
            }
            else
            {
                using (GraphicsPath cp = Gfx.RoundRect(covR, 7f))
                using (SolidBrush cb = new SolidBrush(Color.FromArgb(255, 34, 34, 40)))
                {
                    g.FillPath(cb, cp);
                }
                DrawMiniWaves(g, Gfx.Inset(covR, 6f), Color.FromArgb(255, 196, 196, 206));
            }

            float tx = covR.Right + 8f;
            float tw = mini.Right - 6f - tx;
            string songText = _track.HasTrack ? (_track.Title ?? "Spotify") : "Spotify";
            using (StringFormat clip = new StringFormat(StringFormatFlags.NoWrap))
            {
                clip.Trimming = StringTrimming.EllipsisCharacter;
                Gfx.DrawCrispText(g, songText, _fMiniTitle, Color.FromArgb(242, 244, 247), new RectangleF(tx, mini.Y + 12f, tw, 20f), _dpi, clip);

                Color dotCol = !_liveFound ? Color.FromArgb(118, 124, 136)
                             : (_liveMuted ? Color.FromArgb(228, 92, 92)
                             : (_track.IsPlaying ? _accentShown : Color.FromArgb(204, 178, 86)));
                using (SolidBrush db = new SolidBrush(dotCol))
                {
                    g.FillEllipse(db, tx, mini.Y + 38f, 6f, 6f);
                }

                string sub = _liveMuted ? Lang.T("osd.muted")
                           : (_liveVolPct >= 0 ? (_liveVolPct + "%") : Lang.T("status.idle"));
                Gfx.DrawCrispText(g, sub, _fMiniSub, Color.FromArgb(255, 140, 140, 150), new RectangleF(tx + 10f, mini.Y + 32f, tw - 10f, 18f), _dpi, clip);
            }
        }

        private void DrawSidebarUpdateCard(Graphics g, RectangleF r)
        {
            if (_updater == null) return;
            UpdateStatus st = _updater.Status;
            if (st == UpdateStatus.Idle || st == UpdateStatus.Checking) return;

            bool isErr = (st == UpdateStatus.Error);
            bool isBusy = (st == UpdateStatus.Downloading || st == UpdateStatus.Installing);
            float hovT = isBusy ? 0f : HoverT("btn:update");
            float hovSp = isBusy ? 0f : HoverSpring("btn:update");
            Color baseCol = isErr ? Color.FromArgb(255, 228, 92, 92) : _accentShown;

            if (!isBusy)
            {
                _hits.Add(new HitItem("btn:update", r, null));
            }

            Color cardBg = Gfx.Lerp(Color.FromArgb(255, 27, 27, 33), Color.FromArgb(255, 36, 36, 43), hovT);
            using (GraphicsPath rp = Gfx.RoundRect(r, 9f))
            using (SolidBrush bg = new SolidBrush(cardBg))
            using (Pen rim = new Pen(Gfx.WithA(baseCol, (int)(120 + 68 * hovT)), 1f))
            {
                g.FillPath(bg, rp);
                g.DrawPath(rim, rp);
            }
            DrawButtonPulses(g, "btn:update", r, 9f, 1f);

            // Minimal downward arrow icon left (bounces smoothly down on hover)
            float ix = r.X + 16f;
            float iy = r.Y + 15f;
            float ay = iy + hovSp * 1.6f;
            using (Pen ip = new Pen(baseCol, 1.8f))
            {
                ip.StartCap = LineCap.Round; ip.EndCap = LineCap.Round; ip.LineJoin = LineJoin.Round;
                g.DrawLine(ip, ix, ay, ix, ay + 10.5f);
                g.DrawLine(ip, ix - 4f, ay + 6.5f, ix, ay + 10.5f);
                g.DrawLine(ip, ix + 4f, ay + 6.5f, ix, ay + 10.5f);
                g.DrawLine(ip, ix - 4.5f, iy + 14.5f, ix + 4.5f, iy + 14.5f);
            }

            string ver = (_updater.Available != null) ? _updater.Available.VersionText : "";
            string title = isErr ? Lang.T("upd.err.short")
                         : (st == UpdateStatus.Installing ? Lang.T("upd.installing")
                         : (st == UpdateStatus.Downloading ? Lang.F("upd.downloading", _updater.ProgressPercent)
                         : Lang.F("upd.title", ver)));
            string sub = isErr ? Lang.T("upd.retry")
                       : (isBusy ? (ver.Length > 0 ? ("v" + ver) : "") : Lang.T("upd.sub"));

            float tx = r.X + 30f;
            float tw = r.Right - 8f - tx;
            using (StringFormat clip = new StringFormat(StringFormatFlags.NoWrap))
            {
                clip.Trimming = StringTrimming.EllipsisCharacter;
                Gfx.DrawCrispText(g, title, _fMiniTitle, Color.FromArgb(244, 246, 249), new RectangleF(tx, isBusy ? (r.Y + 7f) : (r.Y + 8f), tw, 17f), _dpi, clip);
                if (!string.IsNullOrEmpty(sub))
                {
                    Gfx.DrawCrispText(g, sub, _fMiniSub, Color.FromArgb(190, 198, 210), new RectangleF(tx, isBusy ? (r.Y + 23f) : (r.Y + 25f), tw, 15f), _dpi, clip);
                }
            }

            if (isBusy)
            {
                RectangleF barBg = new RectangleF(r.X + 10f, r.Bottom - 6f, r.Width - 20f, 3f);
                float frac = st == UpdateStatus.Installing ? 1f : Gfx.Clamp01(_updater.ProgressPercent / 100f);
                using (GraphicsPath bp = Gfx.RoundRect(barBg, 1.5f))
                using (SolidBrush bb = new SolidBrush(Color.FromArgb(46, 255, 255, 255)))
                {
                    g.FillPath(bb, bp);
                }
                if (frac > 0.02f)
                {
                    RectangleF barFill = new RectangleF(barBg.X, barBg.Y, Math.Max(3f, barBg.Width * frac), barBg.Height);
                    using (GraphicsPath fp = Gfx.RoundRect(barFill, 1.5f))
                    using (SolidBrush fb = new SolidBrush(baseCol))
                    {
                        g.FillPath(fb, fp);
                    }
                }
            }
        }

        private static void DrawNavIcon(Graphics g, int idx, float x, float y, Color c, float anim)
        {
            using (Pen p = new Pen(c, 1.45f))
            using (SolidBrush b = new SolidBrush(c))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;

                if (idx == 0)
                {
                    g.DrawLine(p, x + 1f, y + 3.5f, x + 14.5f, y + 3.5f);
                    g.DrawLine(p, x + 1f, y + 8.5f, x + 14.5f, y + 8.5f);
                    g.DrawLine(p, x + 1f, y + 13.5f, x + 14.5f, y + 13.5f);
                    g.FillEllipse(b, x + 3.8f + anim * 2.8f, y + 1.5f, 4f, 4f);
                    g.FillEllipse(b, x + 9.2f - anim * 3.0f, y + 6.5f, 4f, 4f);
                    g.FillEllipse(b, x + 5.2f + anim * 2.5f, y + 11.5f, 4f, 4f);
                }
                else if (idx == 1)
                {
                    using (GraphicsPath sp = Gfx.RoundRect(new RectangleF(x + 0.5f, y + 2f, 15f, 11f), 2.5f))
                    {
                        g.DrawPath(p, sp);
                    }
                    float pw = 9f + anim * 1.4f;
                    float px = x + 8f - pw * 0.5f;
                    float py = y + 8f - anim * 1.8f;
                    using (GraphicsPath pp = Gfx.RoundRect(new RectangleF(px, py, pw, 3f), 1.5f))
                    {
                        g.FillPath(b, pp);
                    }
                }
                else if (idx == 2)
                {
                    GraphicsState st = g.Save();
                    g.TranslateTransform(x + 8f, y + 8f);
                    g.RotateTransform(anim * 34f);
                    g.DrawEllipse(p, -6.5f, -6.5f, 13f, 13f);
                    g.FillEllipse(b, -3.2f, -3.2f, 2.3f, 2.3f);
                    g.FillEllipse(b, 0.8f, -3.0f, 2.2f, 2.2f);
                    g.FillEllipse(b, -3.2f, 1.0f, 2.3f, 2.3f);
                    g.Restore(st);
                }
                else if (idx == 3)
                {
                    // Fullscreen expand-corners icon
                    float sp = anim * 1.1f;
                    g.DrawLine(p, x + 2f - sp, y + 5.5f - sp, x + 2f - sp, y + 2f - sp);
                    g.DrawLine(p, x + 2f - sp, y + 2f - sp, x + 5.5f - sp, y + 2f - sp);
                    g.DrawLine(p, x + 10.5f + sp, y + 2f - sp, x + 14f + sp, y + 2f - sp);
                    g.DrawLine(p, x + 14f + sp, y + 2f - sp, x + 14f + sp, y + 5.5f - sp);
                    g.DrawLine(p, x + 14f + sp, y + 10.5f + sp, x + 14f + sp, y + 14f + sp);
                    g.DrawLine(p, x + 14f + sp, y + 14f + sp, x + 10.5f + sp, y + 14f + sp);
                    g.DrawLine(p, x + 5.5f - sp, y + 14f + sp, x + 2f - sp, y + 14f + sp);
                    g.DrawLine(p, x + 2f - sp, y + 14f + sp, x + 2f - sp, y + 10.5f + sp);
                }
                else if (idx == 5)
                {
                    // Clock/history icon for temporary Changelog tab
                    g.DrawEllipse(p, x + 1f, y + 1f, 14f, 14f);
                    g.DrawLine(p, x + 8f, y + 4.5f, x + 8f, y + 8.3f);
                    g.DrawLine(p, x + 8f, y + 8.3f, x + 11f, y + 10f);
                }
                else if (idx == 6)
                {
                    // 4-point sparkle icon for temporary What's new tab
                    PointF[] sp = new PointF[]
                    {
                        new PointF(x + 8f, y + 0.8f),
                        new PointF(x + 9.9f, y + 6.1f),
                        new PointF(x + 15.2f, y + 8f),
                        new PointF(x + 9.9f, y + 9.9f),
                        new PointF(x + 8f, y + 15.2f),
                        new PointF(x + 6.1f, y + 9.9f),
                        new PointF(x + 0.8f, y + 8f),
                        new PointF(x + 6.1f, y + 6.1f)
                    };
                    g.DrawPolygon(p, sp);
                }
                else
                {
                    using (GraphicsPath kp = Gfx.RoundRect(new RectangleF(x + 0.5f, y + 2.5f, 15f, 11f), 2.5f))
                    {
                        g.DrawPath(p, kp);
                    }
                    float d1 = anim * 0.9f;
                    float d2 = anim * 0.45f;
                    g.FillRectangle(b, x + 3.2f, y + 5.5f + d1, 1.8f, 1.6f);
                    g.FillRectangle(b, x + 7.1f, y + 5.5f - d2, 1.8f, 1.6f);
                    g.FillRectangle(b, x + 11f, y + 5.5f + d1, 1.8f, 1.6f);
                    g.DrawLine(p, x + 4.5f - anim * 0.6f, y + 10.2f, x + 11.5f + anim * 0.6f, y + 10.2f);
                }
            }
        }

        private void DrawFullscreenHeaderButton(Graphics g, RectangleF r)
        {
            const string id = "fullscreen_hdr";
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            float grow = hovSp * 1.5f - pressT * 1.7f;
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + pressT * 0.6f, r.Width, r.Height), -grow);

            if (hovT > 0.01f)
            {
                using (GraphicsPath p = Gfx.RoundRect(dr, 7.5f))
                using (SolidBrush bg = new SolidBrush(Color.FromArgb((int)(255 * hovT), 39, 39, 47)))
                {
                    g.FillPath(bg, p);
                }
            }
            DrawButtonPulses(g, id, dr, 7.5f, 1f);

            float cx = dr.X + dr.Width * 0.5f;
            float cy = dr.Y + dr.Height * 0.5f;
            float spread = 4.5f + hovSp * 1.0f - pressT * 0.7f;
            float arm = 2.8f;
            Color strokeCol = Gfx.Lerp(Color.FromArgb(255, 148, 148, 158), Color.White, hovT);
            using (Pen pen = new Pen(strokeCol, 1.45f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                // 4 outward fullscreen expand corners
                g.DrawLine(pen, cx - spread, cy - spread + arm, cx - spread, cy - spread);
                g.DrawLine(pen, cx - spread, cy - spread, cx - spread + arm, cy - spread);

                g.DrawLine(pen, cx + spread - arm, cy - spread, cx + spread, cy - spread);
                g.DrawLine(pen, cx + spread, cy - spread, cx + spread, cy - spread + arm);

                g.DrawLine(pen, cx + spread, cy + spread - arm, cx + spread, cy + spread);
                g.DrawLine(pen, cx + spread, cy + spread, cx + spread - arm, cy + spread);

                g.DrawLine(pen, cx - spread + arm, cy + spread, cx - spread, cy + spread);
                g.DrawLine(pen, cx - spread, cy + spread, cx - spread, cy + spread - arm);
            }
        }

        private void DrawHeaderIconButton(Graphics g, string id, RectangleF r, bool isClose)
        {
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            float grow = hovSp * 1.5f - pressT * 1.7f;
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + pressT * 0.6f, r.Width, r.Height), -grow);

            if (hovT > 0.01f)
            {
                Color bgCol = isClose
                    ? Color.FromArgb((int)(228 * hovT), 205, 58, 58)
                    : Color.FromArgb((int)(255 * hovT), 39, 39, 47);
                using (GraphicsPath p = Gfx.RoundRect(dr, 7.5f))
                using (SolidBrush bg = new SolidBrush(bgCol))
                {
                    g.FillPath(bg, p);
                }
            }
            DrawButtonPulses(g, id, dr, 7.5f, 1f);

            float cx = dr.X + dr.Width * 0.5f;
            float cy = dr.Y + dr.Height * 0.5f;
            Color strokeCol = Gfx.Lerp(Color.FromArgb(255, 148, 148, 158), Color.White, hovT);
            using (Pen pen = new Pen(strokeCol, 1.45f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (isClose)
                {
                    GraphicsState st = g.Save();
                    g.TranslateTransform(cx, cy);
                    g.RotateTransform(hovSp * 90f);
                    float sc = 1f + hovSp * 0.16f - pressT * 0.15f;
                    g.ScaleTransform(sc, sc);
                    g.DrawLine(pen, -4f, -4f, 4f, 4f);
                    g.DrawLine(pen, 4f, -4f, -4f, 4f);
                    g.Restore(st);
                }
                else
                {
                    // Crisp blink on click + gentle scale & pupil dilation on hover
                    float blinkClose = _eyeBlink > 0f ? (float)Math.Sin(_eyeBlink * Math.PI) : 0f;
                    float openScale = Math.Max(0.12f, 1f - blinkClose * 0.88f);
                    float sc = 1f + hovSp * 0.14f - pressT * 0.13f;
                    GraphicsState st = g.Save();
                    g.TranslateTransform(cx, cy);
                    g.ScaleTransform(sc, openScale * sc);
                    g.DrawArc(pen, -6.5f, -3.5f, 13f, 7.5f, 200, 140);
                    g.DrawArc(pen, -6.5f, -4f, 13f, 7.5f, 20, 140);
                    float pr = 2.0f + hovSp * 0.45f;
                    Color dotCol = Gfx.Lerp(Color.FromArgb(255, 170, 176, 188), Color.White, hovT);
                    using (SolidBrush dot = new SolidBrush(dotCol))
                    {
                        g.FillEllipse(dot, -pr, -pr, pr * 2f, pr * 2f);
                    }
                    g.Restore(st);
                }
            }
        }

        private const float HdrH = 36f;

        // Bold white card header + hairline rule underneath
        private void DrawCardHeader(Graphics g, RectangleF card, string title, float a)
        {
            DrawHeaderTitle(g, card.X + 16f, card.Y + 11f, title, a);
            DrawHeaderRule(g, card, a);
        }

        private void DrawHeaderRule(Graphics g, RectangleF card, float a)
        {
            using (Pen p = new Pen(Color.FromArgb((int)(255 * a), 38, 38, 45), 1f))
            {
                g.DrawLine(p, card.X + 1f, card.Y + HdrH, card.Right - 1f, card.Y + HdrH);
            }
        }

        private void DrawHeaderTitle(Graphics g, float x, float y, string text, float a)
        {
            Gfx.DrawCrispText(g, text, _fSection, Color.FromArgb((int)(255 * a), 255, 255, 255), x, y, _dpi);
        }

        private void DrawGeneralTab(Graphics g, RectangleF body, float a)
        {
            float gap = 12f;
            float holdW = body.Width * 0.62f;
            float stepW = body.Width - holdW - gap;

            // HOLD HOTKEY — header + recessed well with 3x2 keycaps
            RectangleF cHold = new RectangleF(body.X, body.Y, holdW, 168f);
            LiquidGlass.DrawBentoCard(g, cHold, 10f, a);
            DrawCardHeader(g, cHold, Lang.T("sec.hotkey"), a);

            RectangleF holdWell = new RectangleF(cHold.X + 16f, cHold.Y + HdrH + 12f, cHold.Width - 32f, cHold.Height - HdrH - 24f);
            LiquidGlass.DrawRecessedWell(g, holdWell, 8f, a);
            float hGap = 6f;
            float hPad = 6f;
            float bw = (holdWell.Width - hPad * 2f - hGap * 2f) / 3f;
            float bh = (holdWell.Height - hPad * 2f - hGap) / 2f;
            for (int i = 0; i < Bindings.MainHoldChoices.Length; i++)
            {
                HoldKind hk = Bindings.MainHoldChoices[i];
                int col = i % 3;
                int row = i / 3;
                RectangleF r = new RectangleF(holdWell.X + hPad + col * (bw + hGap), holdWell.Y + hPad + row * (bh + hGap), bw, bh);
                DrawKeycapChoice(g, "hold:" + hk, r, Lang.HoldName(hk, hk), _settings.MainHold == hk, a, hk);
            }

            // VOLUME STEP — segmented presets + inline stepper (bottom edges flush with the hotkey well)
            RectangleF cStep = new RectangleF(body.X + holdW + gap, body.Y, stepW, 168f);
            LiquidGlass.DrawBentoCard(g, cStep, 10f, a);
            DrawCardHeader(g, cStep, Lang.T("sec.step"), a);

            int[] steps = new int[] { 2, 4, 5, 10 };
            bool isQuick = false;
            string[] stepIds = new string[steps.Length];
            string[] stepLabels = new string[steps.Length];
            object[] stepTags = new object[steps.Length];
            int stepSelIdx = -1;
            for (int i = 0; i < steps.Length; i++)
            {
                stepIds[i] = "step:" + steps[i];
                stepLabels[i] = steps[i] + "%";
                stepTags[i] = steps[i];
                if (_settings.StepPercent == steps[i]) { isQuick = true; stepSelIdx = i; }
            }
            float sy = cStep.Y + HdrH + 12f;
            DrawSegmentedGroup(g, new RectangleF(cStep.X + 16f, sy, cStep.Width - 32f, 44f), stepIds, stepLabels, stepTags, stepSelIdx, a);
            DrawNumberStepper(g, "step", new RectangleF(cStep.X + 16f, sy + 56f, cStep.Width - 32f, 48f),
                _settings.StepPercent, !isQuick, false, a);

            // BEHAVIOR — three clean single-line toggle rows (descriptions in "?" hover tooltips)
            RectangleF cBeh = new RectangleF(body.X, cHold.Bottom + gap, body.Width, HdrH + 4f + 3f * 48f + 4f);
            LiquidGlass.DrawBentoCard(g, cBeh, 10f, a);
            DrawCardHeader(g, cBeh, Lang.T("sec.behavior"), a);
            float ry = cBeh.Y + HdrH + 4f;
            DrawToggleRow(g, "tog:wheel", cBeh.X + 16f, ry, cBeh.Width - 32f,
                Lang.T("opt.wheel"), Lang.T("opt.wheel.sub"), _togWheel, a, 47f);
            DrawDivider(g, cBeh.X + 16f, ry + 47.5f, cBeh.Width - 32f, a);
            DrawToggleRow(g, "tog:startup", cBeh.X + 16f, ry + 48f, cBeh.Width - 32f,
                Lang.T("opt.startup"), Lang.T("opt.startup.sub"), _togStartup, a, 47f);
            DrawDivider(g, cBeh.X + 16f, ry + 95.5f, cBeh.Width - 32f, a);
            DrawToggleRow(g, "tog:pausezero", cBeh.X + 16f, ry + 96f, cBeh.Width - 32f,
                Lang.T("opt.pausezero"), Lang.T("opt.pausezero.sub"), _togPauseZero, a, 47f);

            // LANGUAGE — segmented toggle + reload action on the right
            RectangleF cLang = new RectangleF(body.X, cBeh.Bottom + gap, body.Width, 106f);
            LiquidGlass.DrawBentoCard(g, cLang, 10f, a);
            DrawCardHeader(g, cLang, Lang.T("sec.language"), a);
            float ly = cLang.Y + HdrH + 15f;
            DrawSegmentedGroup(g, new RectangleF(cLang.X + 16f, ly, 256f, 38f),
                new string[] { "lang:de", "lang:en" },
                new string[] { Lang.T("lang.de"), Lang.T("lang.en") },
                new object[] { "de", "en" },
                _settings.Language == "de" ? 0 : 1, a);
            DrawPill(g, "btn:reload", new RectangleF(cLang.Right - 16f - 208f, ly, 208f, 38f), Lang.T("btn.reload"), false, false, a, null);
        }

        private void DrawInlineSegmentedRow(Graphics g, float x, float y, float w, float h, string label, string helpId, string helpTip, float segW, string[] segIds, string[] segLabels, int selIdx, float a)
        {
            float segH = 30f;
            float segX = x + w - segW;
            float segY = y + (h - segH) * 0.5f;
            using (StringFormat lsf = LeftMiddleFormat())
            {
                Gfx.DrawCrispText(g, label, _fLabel, Color.FromArgb((int)(255 * a), 235, 235, 238),
                    new RectangleF(x, y, Math.Max(40f, segX - x - 26f), h), _dpi, lsf);
            }
            if (!string.IsNullOrEmpty(helpTip))
            {
                float lblW = Gfx.MeasureCrispWidth(g, label, _fLabel, _dpi);
                float qCx = Math.Min(x + lblW + 14f, segX - 16f);
                DrawHelpBadge(g, helpId, qCx, y + h * 0.5f, helpTip, a);
            }
            DrawSegmentedGroup(g, new RectangleF(segX, segY, segW, segH), segIds, segLabels, new object[segIds.Length], selIdx, a);
        }

        private void DrawOverlayTab(Graphics g, RectangleF body, float a)
        {
            float gap = 10f;
            float y = body.Y;

            // DISPLAY — bundled 3-way segmented controls (Visibility, conditional Click-through, Song title) + track popup toggle
            float rowH = 41f;
            float segW = 342f;
            float ctEased = Gfx.EaseOutCubic(_clickThroughReveal);
            float ctExtraH = rowH * ctEased;
            RectangleF cDisp = new RectangleF(body.X, y, body.Width, HdrH + 5f + 2f * rowH + ctExtraH + 39f + 4f);
            LiquidGlass.DrawBentoCard(g, cDisp, 10f, a);
            DrawCardHeader(g, cDisp, Lang.T("sec.display"), a);

            float ry = cDisp.Y + HdrH + 5f;
            int visIdx = !_settings.ShowOsd ? 0 : (_settings.AlwaysShowOverlay ? 2 : 1);
            DrawInlineSegmentedRow(g, cDisp.X + 16f, ry, cDisp.Width - 32f, rowH,
                Lang.T("opt.visibility"), "help:visibility", Lang.T("opt.visibility.sub"), segW,
                new string[] { "vis:off", "vis:auto", "vis:always" },
                new string[] { Lang.T("vis.off"), Lang.T("vis.auto"), Lang.T("vis.always") },
                visIdx, a);

            ry += rowH;
            if (ctExtraH > 1.5f)
            {
                GraphicsState ctClip = g.Save();
                g.SetClip(new RectangleF(cDisp.X + 8f, ry, cDisp.Width - 16f, ctExtraH));

                float subY = ry + (ctExtraH - rowH) * 0.5f;
                float subAlpha = a * ctEased;
                float stemX = cDisp.X + 22f;
                float midY = subY + rowH * 0.5f;
                bool ctActive = _settings.ClickThroughOverlay;
                Color stemCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 72, 74, 86), _accentShown, ctActive ? 0.65f : 0f), subAlpha * 0.85f);
                using (Pen stemPen = new Pen(stemCol, 1.35f))
                {
                    stemPen.StartCap = LineCap.Round;
                    stemPen.EndCap = LineCap.Round;
                    stemPen.LineJoin = LineJoin.Round;
                    g.DrawLine(stemPen, stemX, ry + 1f, stemX, midY);
                    g.DrawLine(stemPen, stemX, midY, stemX + 8f, midY);
                }

                int ctIdx = !_settings.ClickThroughOverlay ? 0 : (_settings.ClickThroughAllowControls ? 1 : 2);
                DrawInlineSegmentedRow(g, cDisp.X + 34f, subY, cDisp.Width - 50f, rowH,
                    Lang.T("opt.clickthrough"), "help:clickthrough", Lang.T("opt.clickthrough.sub"), segW,
                    new string[] { "ctmode:off", "ctmode:controls", "ctmode:full" },
                    new string[] { Lang.T("ct.off"), Lang.T("ct.controls"), Lang.T("ct.full") },
                    ctIdx, subAlpha);

                g.Restore(ctClip);
            }

            ry += ctExtraH;
            DrawDivider(g, cDisp.X + 16f, ry - 0.5f, cDisp.Width - 32f, a);
            int titleIdx = !_settings.ShowTrackInfo ? 0 : (_settings.ScrollLongTitles ? 2 : 1);
            DrawInlineSegmentedRow(g, cDisp.X + 16f, ry, cDisp.Width - 32f, rowH,
                Lang.T("opt.titlemode"), "help:titlemode", Lang.T("opt.titlemode.sub"), segW,
                new string[] { "titlemode:off", "titlemode:trim", "titlemode:scroll" },
                new string[] { Lang.T("title.off"), Lang.T("title.trim"), Lang.T("title.scroll") },
                titleIdx, a);

            ry += rowH;
            DrawDivider(g, cDisp.X + 16f, ry - 0.5f, cDisp.Width - 32f, a);
            float popAlpha = (!_settings.ShowOsd || _settings.AlwaysShowOverlay) ? (a * 0.45f) : a;
            DrawToggleRow(g, "tog:trackpop", cDisp.X + 16f, ry, cDisp.Width - 32f,
                Lang.T("opt.trackpop"), Lang.T("opt.trackpop.sub"), _togTrackPop, popAlpha, 38f);

            y = cDisp.Bottom + gap;

            // PLAYBACK CONTROLS | PROGRESS & TIME + Extra buttons toggle
            RectangleF cRev = new RectangleF(body.X, y, body.Width, HdrH + 10f + 32f + 10f + 38f + 4f);
            LiquidGlass.DrawBentoCard(g, cRev, 10f, a);
            float halfW = (cRev.Width - 32f - 16f) * 0.5f;
            float x1 = cRev.X + 16f;
            float x2 = x1 + halfW + 16f;
            DrawHeaderTitle(g, x1, cRev.Y + 11f, Lang.T("sec.osdcontrols"), a);
            DrawHeaderTitle(g, x2, cRev.Y + 11f, Lang.T("sec.osdprogress"), a);
            DrawHeaderRule(g, cRev, a);
            DrawRevealModeGroup(g, "ctrlmode:", x1, cRev.Y + HdrH + 10f, halfW, _settings.PlaybackControlsMode, a);
            DrawRevealModeGroup(g, "progmode:", x2, cRev.Y + HdrH + 10f, halfW, _settings.SongProgressMode, a);

            float exDivY = cRev.Y + HdrH + 51f;
            DrawDivider(g, cRev.X + 16f, exDivY, cRev.Width - 32f, a);
            float extraAlpha = (_settings.PlaybackControlsMode == OverlayRevealMode.Off) ? (a * 0.45f) : a;
            DrawToggleRow(g, "tog:extracontrols", cRev.X + 16f, exDivY + 1f, cRev.Width - 32f,
                Lang.T("opt.extracontrols"), Lang.T("opt.extracontrols.sub"), _togExtraControls, extraAlpha, 37f);
            y = cRev.Bottom + gap;

            // POSITION — mini screen on the left, actions on the right
            RectangleF cPos = new RectangleF(body.X, y, body.Width, HdrH + 11f + 128f + 13f);
            LiquidGlass.DrawBentoCard(g, cPos, 10f, a);
            DrawCardHeader(g, cPos, Lang.T("sec.position"), a);

            _miniScreenRect = new RectangleF(cPos.X + 16f, cPos.Y + HdrH + 11f, 330f, 128f);
            LiquidGlass.DrawRecessedWell(g, _miniScreenRect, 8f, a);

            OsdSnapPreset[] snaps = new OsdSnapPreset[]
            {
                OsdSnapPreset.TopLeft, OsdSnapPreset.TopCenter, OsdSnapPreset.TopRight,
                OsdSnapPreset.BottomLeft, OsdSnapPreset.BottomCenter, OsdSnapPreset.BottomRight
            };
            for (int i = 0; i < snaps.Length; i++)
            {
                float nx = (i % 3 == 0) ? 0.14f : (i % 3 == 1 ? 0.5f : 0.86f);
                float ny = (i < 3) ? 0.24f : 0.76f;
                float dx = _miniScreenRect.X + nx * _miniScreenRect.Width;
                float dy = _miniScreenRect.Y + ny * _miniScreenRect.Height;
                string sid = "snap:" + snaps[i];
                _hits.Add(new HitItem(sid, new RectangleF(dx - 9f, dy - 9f, 18f, 18f), snaps[i]));
                float sHov = HoverT(sid);
                float sSp = HoverSpring(sid);
                int dAlpha = Gfx.Clamp((int)((80f + 165f * sHov) * a), 0, 255);
                using (SolidBrush db = new SolidBrush(Color.FromArgb(dAlpha, 255, 255, 255)))
                {
                    float rad = 2.3f + sSp * 1.85f;
                    g.FillEllipse(db, dx - rad, dy - rad, rad * 2f, rad * 2f);
                }
            }

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Point cp = _osd.CardPosition;
            Size cs = _osd.CardPixelSize;
            float px = Gfx.Clamp01((cp.X - wa.Left) / (float)Math.Max(1, wa.Width - cs.Width));
            float py = Gfx.Clamp01((cp.Y - wa.Top) / (float)Math.Max(1, wa.Height - cs.Height));
            if (!_miniPillInit) { _miniPillX = px; _miniPillY = py; _miniPillInit = true; }
            float mpW = 40f, mpH = 12f;
            RectangleF miniPill = new RectangleF(
                _miniScreenRect.X + 8f + _miniPillX * (_miniScreenRect.Width - mpW - 16f),
                _miniScreenRect.Y + 8f + _miniPillY * (_miniScreenRect.Height - mpH - 16f),
                mpW, mpH);
            using (GraphicsPath mpp = Gfx.RoundRect(miniPill, 6f))
            using (SolidBrush mpb = new SolidBrush(Gfx.A(_accentShown, a)))
            {
                g.FillPath(mpb, mpp);
            }

            float colX = _miniScreenRect.Right + 16f;
            float colW = cPos.Right - 16f - colX;
            DrawPill(g, "btn:reposition", new RectangleF(colX, _miniScreenRect.Y, colW, 36f), Lang.T("btn.move"), false, true, a, null);
            DrawPill(g, "btn:resetpos", new RectangleF(colX, _miniScreenRect.Y + 44f, colW, 36f), Lang.T("btn.reset"), false, false, a, null);
        }

        private RectangleF DrawSliderRow(Graphics g, string sliderId, float x, float w, float rowY, string label, string value, float t, float a)
        {
            Gfx.DrawCrispText(g, label, _fLabel, Color.FromArgb((int)(255 * a), 235, 235, 238), x, rowY, _dpi);
            DrawRightValue(g, value, x + w, rowY + 1f, a);
            RectangleF r = new RectangleF(x, rowY + 28f, w, 5f);
            DrawSlider(g, sliderId, r, t, a);
            return r;
        }

        private void DrawBgModeGroup(Graphics g, float x, float y, float w, OverlayBackgroundMode current, float a)
        {
            OverlayBackgroundMode[] vals = new OverlayBackgroundMode[]
            {
                OverlayBackgroundMode.Glass, OverlayBackgroundMode.Tinted, OverlayBackgroundMode.Transparent
            };
            string[] ids = new string[] { "bgmode:" + vals[0], "bgmode:" + vals[1], "bgmode:" + vals[2] };
            string[] labels = new string[] { Lang.T("bg.glass"), Lang.T("bg.tinted"), Lang.T("bg.transparent") };
            object[] tags = new object[] { vals[0], vals[1], vals[2] };
            int selIdx = Array.IndexOf(vals, current);
            DrawSegmentedGroup(g, new RectangleF(x, y, w, 32f), ids, labels, tags, selIdx, a);
        }

        private void DrawHelpBadge(Graphics g, string helpId, float qCx, float qCy, string tip, float a)
        {
            RectangleF helpHitR = new RectangleF(qCx - 10f, qCy - 10f, 20f, 20f);
            _hits.Add(new HitItem(helpId, helpHitR, tip));

            if (_hoveredId == helpId)
            {
                _tooltipText = tip;
                _tooltipAnchor = new PointF(qCx, qCy - 8f);
            }

            float qHov = HoverT(helpId);
            float qSp = HoverSpring(helpId);
            float qRad = 7.8f + qSp * 1.4f;
            RectangleF qCircle = new RectangleF(qCx - qRad, qCy - qRad, qRad * 2f, qRad * 2f);

            Color qFill = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 29, 29, 35), Color.FromArgb(255, 52, 52, 64), qHov), a);
            Color qBorder = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 54, 54, 65), Color.FromArgb(255, 118, 118, 136), qHov), a);
            Color qText = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 142, 142, 154), Color.White, qHov), a);

            using (SolidBrush qb = new SolidBrush(qFill))
            using (Pen qp = new Pen(qBorder, 1f))
            {
                g.FillEllipse(qb, qCircle);
                g.DrawEllipse(qp, qCircle);
            }
            using (StringFormat csf = CenterFormat())
            {
                Gfx.DrawScaledText(g, "?", _fBadge, qText, qCircle, _dpi, csf, 1f + qSp * 0.16f);
            }
        }

        private void DrawFullscreenTab(Graphics g, RectangleF body, float a)
        {
            float gap = 10f;
            float y = body.Y;

            // 1. FULLSCREEN VIEW - Cover | Vinyl | Ambient gliding segmented selector
            RectangleF cStage = new RectangleF(body.X, y, body.Width, HdrH + 54f);
            LiquidGlass.DrawBentoCard(g, cStage, 10f, a);
            DrawCardHeader(g, cStage, Lang.T("sec.fs.stage"), a);

            RectangleF stageTrack = new RectangleF(cStage.X + 16f, cStage.Y + HdrH + 10f, cStage.Width - 32f, 34f);
            int stageIdx = (int)_settings.FullscreenMode;
            if (stageIdx < 0 || stageIdx > 2) stageIdx = 0;
            DrawSegmentedGroup(g, stageTrack,
                new string[] { "fsstage:Cover", "fsstage:Vinyl", "fsstage:Ambient" },
                new string[] { Lang.T("fs.stage.cover"), Lang.T("fs.stage.vinyl"), Lang.T("fs.stage.ambient") },
                new object[] { FullscreenStage.Cover, FullscreenStage.Vinyl, FullscreenStage.Ambient },
                stageIdx, a);

            y = cStage.Bottom + gap;

            // 2. ALBUM ARTWORK BACKGROUND - 3 choosable artwork modes + Intensity slider
            float optRowH = 44f;
            float optGap = 5f;
            float wellPad = 5f;
            float wellH = wellPad * 2f + 3f * optRowH + 2f * optGap;
            float sliderAreaH = 54f;
            RectangleF cBg = new RectangleF(body.X, y, body.Width, HdrH + 10f + wellH + 10f + sliderAreaH);
            LiquidGlass.DrawBentoCard(g, cBg, 10f, a);
            DrawCardHeader(g, cBg, Lang.T("sec.fs.bg"), a);

            RectangleF bgWell = new RectangleF(cBg.X + 16f, cBg.Y + HdrH + 10f, cBg.Width - 32f, wellH);
            LiquidGlass.DrawRecessedWell(g, bgWell, 8f, a);

            FullscreenBackgroundMode[] bgModes = new FullscreenBackgroundMode[]
            {
                FullscreenBackgroundMode.Artwork,
                FullscreenBackgroundMode.Spinning,
                FullscreenBackgroundMode.Atmospheric
            };
            string[] bgTitles = new string[]
            {
                Lang.T("fs.bg.artwork"),
                Lang.T("fs.bg.spinning"),
                Lang.T("fs.bg.atmospheric")
            };
            string[] bgSubs = new string[]
            {
                Lang.T("fs.bg.artwork.sub"),
                Lang.T("fs.bg.spinning.sub"),
                Lang.T("fs.bg.atmospheric.sub")
            };

            for (int i = 0; i < 3; i++)
            {
                RectangleF r = new RectangleF(bgWell.X + wellPad, bgWell.Y + wellPad + i * (optRowH + optGap), bgWell.Width - wellPad * 2f, optRowH);
                string id = "fsbg:" + bgModes[i].ToString();
                bool sel = (_settings.FullscreenBackground == bgModes[i]);
                _hits.Add(new HitItem(id, r, bgModes[i]));

                float hovT = HoverT(id);
                float pressT = PressT(id);
                RectangleF dr = Gfx.Inset(r, pressT * 1.1f);

                Color fillCol = sel
                    ? Color.FromArgb((int)(255 * a), 34, 34, 42)
                    : Gfx.A(Gfx.Lerp(Color.FromArgb(255, 22, 22, 27), Color.FromArgb(255, 29, 29, 36), hovT), a);
                Color rimCol = sel
                    ? Gfx.A(Gfx.Lerp(_accentShown, Color.White, 0.16f), a * 0.85f)
                    : Gfx.A(Gfx.Lerp(Color.FromArgb(255, 40, 40, 48), Color.FromArgb(255, 62, 62, 74), hovT), a);

                using (GraphicsPath rp = Gfx.RoundRect(dr, 7f))
                using (SolidBrush fb = new SolidBrush(fillCol))
                using (Pen rpen = new Pen(rimCol, sel ? 1.25f : 1f))
                {
                    g.FillPath(fb, rp);
                    g.DrawPath(rpen, rp);
                }
                DrawButtonPulses(g, id, dr, 7f, a);

                float icx = dr.X + 22f;
                float icy = dr.Y + dr.Height * 0.5f;
                Color icCol = sel ? _accentShown : Gfx.Lerp(Color.FromArgb(255, 134, 138, 152), Color.White, hovT);
                using (Pen ip = new Pen(Gfx.A(icCol, a), 1.45f))
                using (SolidBrush ib = new SolidBrush(Gfx.A(icCol, a)))
                {
                    ip.StartCap = LineCap.Round; ip.EndCap = LineCap.Round;
                    if (i == 0)
                    {
                        using (GraphicsPath fr = Gfx.RoundRect(new RectangleF(icx - 7.5f, icy - 7.5f, 15f, 15f), 3f))
                            g.DrawPath(ip, fr);
                        g.FillEllipse(ib, icx - 2.4f, icy - 2.4f, 4.8f, 4.8f);
                    }
                    else if (i == 1)
                    {
                        g.DrawArc(ip, icx - 7.5f, icy - 7.5f, 15f, 15f, -35, 240);
                        g.DrawArc(ip, icx - 4.2f, icy - 4.2f, 8.4f, 8.4f, 145, 210);
                        g.FillEllipse(ib, icx - 1.6f, icy - 1.6f, 3.2f, 3.2f);
                    }
                    else
                    {
                        using (SolidBrush soft = new SolidBrush(Gfx.WithA(icCol, Gfx.Clamp((int)(64 * a), 0, 255))))
                            g.FillEllipse(soft, icx - 8.5f, icy - 8.5f, 17f, 17f);
                        using (SolidBrush mid = new SolidBrush(Gfx.WithA(icCol, Gfx.Clamp((int)(128 * a), 0, 255))))
                            g.FillEllipse(mid, icx - 5.2f, icy - 5.2f, 10.4f, 10.4f);
                        g.FillEllipse(ib, icx - 2.2f, icy - 2.2f, 4.4f, 4.4f);
                    }
                }

                float tx = dr.X + 44f;
                float tw = dr.Width - 78f;
                Color tCol = Gfx.A(sel ? Color.White : Color.FromArgb(255, 226, 228, 236), a);
                Color sCol = Gfx.A(Color.FromArgb(255, 142, 146, 160), a);
                Gfx.DrawCrispText(g, bgTitles[i], _fLabel, tCol, tx, dr.Y + 6f, _dpi);
                using (StringFormat clip = new StringFormat(StringFormatFlags.NoWrap))
                {
                    clip.Trimming = StringTrimming.EllipsisCharacter;
                    Gfx.DrawCrispText(g, bgSubs[i], _fSub, sCol, new RectangleF(tx, dr.Y + 24f, tw, 16f), _dpi, clip);
                }

                float rcx = dr.Right - 18f;
                float rcy = dr.Y + dr.Height * 0.5f;
                if (sel)
                {
                    using (SolidBrush halo = new SolidBrush(Gfx.WithA(_accentShown, Gfx.Clamp((int)(62 * a), 0, 255))))
                        g.FillEllipse(halo, rcx - 7.5f, rcy - 7.5f, 15f, 15f);
                    using (SolidBrush dot = new SolidBrush(Gfx.A(_accentShown, a)))
                        g.FillEllipse(dot, rcx - 4f, rcy - 4f, 8f, 8f);
                }
                else
                {
                    using (Pen ring = new Pen(Gfx.A(Color.FromArgb(255, 76, 78, 92), a), 1.35f))
                        g.DrawEllipse(ring, rcx - 4.2f, rcy - 4.2f, 8.4f, 8.4f);
                }
            }

            float slTop = bgWell.Bottom + 10f;
            DrawDivider(g, cBg.X + 16f, slTop - 5f, cBg.Width - 32f, a);
            Gfx.DrawCrispText(g, Lang.T("lbl.fs.bgopacity"), _fLabel, Color.FromArgb((int)(255 * a), 232, 234, 240), cBg.X + 16f, slTop + 2f, _dpi);
            string opTxt = _settings.FullscreenBgOpacityPercent.ToString() + "%";
            using (StringFormat rsf = new StringFormat(StringFormatFlags.NoWrap))
            {
                rsf.Alignment = StringAlignment.Far;
                rsf.LineAlignment = StringAlignment.Center;
                Gfx.DrawCrispText(g, opTxt, _fPill, Color.FromArgb((int)(255 * a), 192, 196, 210),
                    new RectangleF(cBg.Right - 72f, slTop + 1f, 56f, 20f), _dpi, rsf);
            }
            _fsBgOpacityRect = new RectangleF(cBg.X + 16f, slTop + 28f, cBg.Width - 32f, 6f);
            float opT = (_settings.FullscreenBgOpacityPercent - 15f) / 85f;
            DrawSlider(g, "slider:fsbgopacity", _fsBgOpacityRect, opT, a);

            y = cBg.Bottom + gap;

            // 3. AUTO SCREENSAVER (Idle Fullscreen toggle + delay minutes slider)
            RectangleF cIdle = new RectangleF(body.X, y, body.Width, HdrH + 44f + 50f);
            LiquidGlass.DrawBentoCard(g, cIdle, 10f, a);
            DrawCardHeader(g, cIdle, Lang.T("sec.fs.idle"), a);

            DrawToggleRow(g, "tog:idlefs", cIdle.X + 16f, cIdle.Y + HdrH + 4f, cIdle.Width - 32f,
                Lang.T("opt.fs.idle"), Lang.T("opt.fs.idle.sub"), _togIdleFs, a, 36f);

            float idleSlTop = cIdle.Y + HdrH + 46f;
            float idleA = _settings.IdleFullscreenEnabled ? a : a * 0.42f;
            DrawDivider(g, cIdle.X + 16f, idleSlTop - 4f, cIdle.Width - 32f, a * 0.85f);
            Gfx.DrawCrispText(g, Lang.T("lbl.fs.idledelay"), _fLabel, Color.FromArgb((int)(255 * idleA), 232, 234, 240), cIdle.X + 16f, idleSlTop + 2f, _dpi);
            string minTxt = Lang.F("lbl.fs.mins", _settings.IdleFullscreenMinutes);
            using (StringFormat rsf = new StringFormat(StringFormatFlags.NoWrap))
            {
                rsf.Alignment = StringAlignment.Far;
                rsf.LineAlignment = StringAlignment.Center;
                Gfx.DrawCrispText(g, minTxt, _fPill, Color.FromArgb((int)(255 * idleA), 192, 196, 210),
                    new RectangleF(cIdle.Right - 96f, idleSlTop + 1f, 80f, 20f), _dpi, rsf);
            }
            _fsIdleMinRect = new RectangleF(cIdle.X + 16f, idleSlTop + 28f, cIdle.Width - 32f, 6f);
            float minT = (_settings.IdleFullscreenMinutes - 1f) / 29f;
            DrawSlider(g, "slider:fsidlemin", _fsIdleMinRect, minT, idleA);

            y = cIdle.Bottom + gap;

            // 4. Clean Launch Fullscreen action pill
            DrawPill(g, "btn:fslaunch", new RectangleF(body.X, y, body.Width, 38f), Lang.T("btn.fs.launch"), false, true, a, null);
        }

        private void DrawStyleTab(Graphics g, RectangleF body, float a)
        {
            float gap = 8f;
            float y = body.Y;

            // OVERLAY STYLE (3x3 grid of 9 styles) | PILL COLOR (aligned flush on right)
            RectangleF c2 = new RectangleF(body.X, y, body.Width, HdrH + 9f + 91f + 10f);
            LiquidGlass.DrawBentoCard(g, c2, 10f, a);

            float availW = c2.Width - 32f;
            float leftW = availW * 0.68f;
            float rightW = availW - leftW - 16f;
            float gx = c2.X + 16f;
            float cmX = gx + leftW + 16f;
            DrawHeaderTitle(g, gx, c2.Y + 11f, Lang.T("sec.iconmode"), a);
            DrawHeaderTitle(g, cmX, c2.Y + 11f, Lang.T("sec.colormode"), a);
            DrawHeaderRule(g, c2, a);

            float gy = c2.Y + HdrH + 9f;
            OverlayIconMode[] modes = new OverlayIconMode[]
            {
                OverlayIconMode.AlbumCover, OverlayIconMode.SpotifyLogo, OverlayIconMode.VolumeKnob,
                OverlayIconMode.Vinyl, OverlayIconMode.Equalizer, OverlayIconMode.Waveform,
                OverlayIconMode.Cassette, OverlayIconMode.SplitFlap, OverlayIconMode.HiFiReceiver
            };
            string[] modeKeys = new string[]
            {
                "icon.cover.short", "icon.spotify.short", "icon.knob.short",
                "icon.vinyl.short", "icon.eq.short", "icon.wave.short",
                "icon.cassette.short", "icon.splitflap.short", "icon.hifi.short"
            };
            float iw = (leftW - 12f) / 3f;
            for (int i = 0; i < modes.Length; i++)
            {
                int col = i % 3;
                int row = i / 3;
                RectangleF mr = new RectangleF(gx + col * (iw + 6f), gy + row * 32f, iw, 27f);
                DrawPill(g, "iconmode:" + modes[i], mr, Lang.T(modeKeys[i]), _settings.IconMode == modes[i], false, a, modes[i]);
            }

            DrawPill(g, "colormode:cover", new RectangleF(cmX, gy, rightW, 43f),
                Lang.T("color.cover.short"), _settings.UseCoverColor, false, a, true);
            DrawPill(g, "colormode:fixed", new RectangleF(cmX, gy + 48f, rightW, 43f),
                Lang.T("color.fixed.short"), !_settings.UseCoverColor, false, a, false);

            if (_osd.HasCoverColor)
            {
                float cPress = PressT("colormode:cover");
                using (SolidBrush db = new SolidBrush(Gfx.A(_osd.CurrentCoverColor, a)))
                {
                    g.FillEllipse(db, cmX + 11f, gy + 17f + cPress * 1.0f, 9f, 9f);
                }
            }
            y = c2.Bottom + gap;

            // FONT — 2x2 radio buttons, each previewing its own embedded typeface
            RectangleF cFont = new RectangleF(body.X, y, body.Width, HdrH + 8f + 30f + 6f + 30f + 8f);
            LiquidGlass.DrawBentoCard(g, cFont, 10f, a);
            DrawCardHeader(g, cFont, Lang.T("sec.font"), a);

            AppFont[] fontChoices = new AppFont[] { AppFont.SpaceGrotesk, AppFont.Doto, AppFont.Oxanium, AppFont.Unbounded };
            Font[] prevFonts = new Font[] { _fPrevSpace, _fPrevDoto, _fPrevOxanium, _fPrevUnbounded };
            float fw = (availW - 8f) * 0.5f;
            float fy = cFont.Y + HdrH + 8f;
            for (int i = 0; i < fontChoices.Length; i++)
            {
                int col = i % 2;
                int row = i / 2;
                AppFont af = fontChoices[i];
                RectangleF fr = new RectangleF(gx + col * (fw + 8f), fy + row * 36f, fw, 30f);
                DrawFontRadio(g, "font:" + af, fr, Lang.T("font." + af), prevFonts[i] ?? _fLabel, _settings.UiFont == af, a, af);
            }
            y = cFont.Bottom + gap;

            // ACCENT COLOR — swatches + hue bar
            RectangleF cAcc = new RectangleF(body.X, y, body.Width, HdrH + 11f + 20f + 14f + 8f + 11f);
            LiquidGlass.DrawBentoCard(g, cAcc, 10f, a);
            DrawCardHeader(g, cAcc, Lang.T("sec.accent"), a);

            float swY = cAcc.Y + HdrH + 11f;
            float swSize = 20f;
            float swSpace = (availW - swSize) / (AccentSwatches.Length - 1);
            for (int i = 0; i < AccentSwatches.Length; i++)
            {
                Color sw = AccentSwatches[i];
                RectangleF r = new RectangleF(gx + i * swSpace, swY, swSize, swSize);
                string sid = "swatch:" + i;
                _hits.Add(new HitItem(sid, r, sw));
                bool sel = !_settings.UseCoverColor && ColorDist(sw, _settings.Accent) < 12;
                float hovT = HoverT(sid);
                float hovSp = HoverSpring(sid);
                float pressT = PressT(sid);
                float grow = hovSp * 2.2f - pressT * 2.0f;
                RectangleF dr = Gfx.Inset(r, -grow);

                float ringStrength = sel ? 1f : (hovT * 0.55f);
                if (ringStrength > 0.02f)
                {
                    using (Pen rp = new Pen(Color.FromArgb(Gfx.Clamp((int)(235 * ringStrength * a), 0, 255), 255, 255, 255), sel ? 1.8f : 1.3f))
                    {
                        g.DrawEllipse(rp, Gfx.Inset(dr, -2.5f));
                    }
                }
                LiquidGlass.DrawOrb(g, dr, sw, _settings.UseCoverColor ? (a * (0.55f + 0.35f * hovT)) : a);
            }

            _hueRect = new RectangleF(gx, swY + swSize + 14f, availW, 8f);
            using (GraphicsPath hp = Gfx.RoundRect(_hueRect, 4f))
            using (LinearGradientBrush hb = new LinearGradientBrush(Gfx.Inset(_hueRect, -1f), Color.Red, Color.Red, 0f))
            {
                ColorBlend cb = new ColorBlend(7);
                cb.Colors = new Color[]
                {
                    Color.FromArgb((int)(255 * a), 235, 72, 72),
                    Color.FromArgb((int)(255 * a), 240, 212, 72),
                    Color.FromArgb((int)(255 * a), 64, 210, 108),
                    Color.FromArgb((int)(255 * a), 60, 198, 224),
                    Color.FromArgb((int)(255 * a), 90, 122, 238),
                    Color.FromArgb((int)(255 * a), 208, 86, 224),
                    Color.FromArgb((int)(255 * a), 235, 72, 72)
                };
                cb.Positions = new float[] { 0f, 1f / 6f, 2f / 6f, 3f / 6f, 4f / 6f, 5f / 6f, 1f };
                hb.InterpolationColors = cb;
                g.FillPath(hb, hp);
            }
            float htx = _hueRect.X + (_currentHue / 360f) * _hueRect.Width;
            float hty = _hueRect.Y + _hueRect.Height * 0.5f;
            float hueDrag = (_activeDrag == "hue") ? 1f : 0f;
            float hueHov = Math.Max(HoverT("slider:hue"), hueDrag);
            float hueRad = 6.5f + hueHov * 1.2f + hueDrag * 0.6f;
            if (hueHov > 0.02f)
            {
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(_accentShown, Gfx.Clamp((int)((hueHov * 56f + hueDrag * 44f) * a), 0, 255))))
                {
                    float hr = hueRad + 3.5f;
                    g.FillEllipse(halo, htx - hr, hty - hr, hr * 2f, hr * 2f);
                }
            }
            LiquidGlass.DrawThumb(g, new RectangleF(htx - hueRad, hty - hueRad, hueRad * 2f, hueRad * 2f), a);
            y = cAcc.Bottom + gap;

            // APPEARANCE & TIMING — Background style selector + 2x2 slider grid
            RectangleF cTune = new RectangleF(body.X, y, body.Width, HdrH + 9f + 156f);
            LiquidGlass.DrawBentoCard(g, cTune, 10f, a);
            DrawCardHeader(g, cTune, Lang.T("sec.tuning"), a);
            float by = cTune.Y + HdrH + 9f;

            // Background style row (Glass / Tinted / Transparent)
            float bgSegW = 366f;
            float bgSegX = cTune.Right - 16f - bgSegW;
            string bgLbl = Lang.T("lbl.bgstyle");
            using (StringFormat lsf = LeftMiddleFormat())
            {
                Gfx.DrawCrispText(g, bgLbl, _fLabel, Color.FromArgb((int)(255 * a), 235, 235, 238),
                    new RectangleF(cTune.X + 16f, by, bgSegX - (cTune.X + 44f), 32f), _dpi, lsf);
            }
            float bgLblW = Gfx.MeasureCrispWidth(g, bgLbl, _fLabel, _dpi);
            DrawHelpBadge(g, "help:bgstyle", Math.Min(cTune.X + 16f + bgLblW + 16f, bgSegX - 18f), by + 16f, Lang.T("lbl.bgstyle.sub"), a);
            DrawBgModeGroup(g, bgSegX, by, bgSegW, _settings.BackgroundMode, a);

            DrawDivider(g, cTune.X + 16f, by + 40f, cTune.Width - 32f, a);

            float colGap = 24f;
            float colW = (cTune.Width - 32f - colGap) * 0.5f;
            float cx1 = cTune.X + 16f;
            float cx2 = cx1 + colW + colGap;

            _sizeRect = DrawSliderRow(g, "slider:size", cx1, colW, by + 48f, Lang.T("lbl.size"), _settings.OsdScalePercent + "%",
                (_settings.OsdScalePercent - 75f) / 75f, a);

            bool bgTransparent = (_settings.BackgroundMode == OverlayBackgroundMode.Transparent);
            float opAlpha = bgTransparent ? (a * 0.42f) : a;
            string opVal = bgTransparent ? Lang.T("opacity.off") : (_settings.OverlayOpacityPercent + "%");
            _opacityRect = DrawSliderRow(g, "slider:opacity", cx2, colW, by + 48f, Lang.T("lbl.opacity"), opVal,
                _settings.OverlayOpacityPercent / 100f, opAlpha);

            float hideAlpha = _settings.AlwaysShowOverlay ? (a * 0.42f) : a;
            string hideVal = _settings.AlwaysShowOverlay ? Lang.T("autohide.disabled") : ((_settings.AutoHideMs / 1000f).ToString("0.0") + " s");
            _hideRect = DrawSliderRow(g, "slider:hide", cx1, colW, by + 102f, Lang.T("lbl.autohide"), hideVal,
                (_settings.AutoHideMs - 600f) / 4400f, hideAlpha);

            _sensRect = DrawSliderRow(g, "slider:sens", cx2, colW, by + 102f, Lang.T("lbl.sensitivity"), _settings.AudioSensitivityPercent + "%",
                (_settings.AudioSensitivityPercent - 50f) / 250f, a);
        }

        private void DrawFontRadio(Graphics g, string id, RectangleF r, string label, Font previewFont, bool selected, float a, AppFont tag)
        {
            _hits.Add(new HitItem(id, r, tag));
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            float grow = hovSp * 0.9f - pressT * 1.1f;
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + pressT * 0.4f, r.Width, r.Height), -grow);

            Color fill = selected
                ? Gfx.Lerp(Color.FromArgb(255, 42, 42, 51), Color.FromArgb(255, 50, 50, 61), hovT)
                : Gfx.Lerp(Color.FromArgb(255, 22, 22, 27), Color.FromArgb(255, 34, 34, 42), hovT);
            Color border = selected
                ? Gfx.Lerp(Color.FromArgb(255, 86, 86, 102), Color.FromArgb(255, 114, 114, 132), hovT)
                : Gfx.Lerp(Color.FromArgb(255, 40, 40, 48), Color.FromArgb(255, 64, 64, 76), hovT);

            using (GraphicsPath bp = Gfx.RoundRect(dr, 7f))
            using (SolidBrush fb = new SolidBrush(Gfx.A(fill, a)))
            using (Pen bpPen = new Pen(Gfx.A(border, a), 1f))
            {
                g.FillPath(fb, bp);
                g.DrawPath(bpPen, bp);
            }
            DrawButtonPulses(g, id, dr, 7f, a);

            // Crisp matte radio indicator (accent ring + centered inner dot when active)
            float rad = 7f;
            float cx = dr.X + 18f;
            float cy = dr.Y + dr.Height * 0.5f;
            RectangleF outerR = new RectangleF(cx - rad, cy - rad, rad * 2f, rad * 2f);
            Color ringCol = selected
                ? _accentShown
                : Gfx.Lerp(Color.FromArgb(255, 92, 92, 106), Color.FromArgb(255, 168, 168, 182), hovT);
            using (SolidBrush rb = new SolidBrush(Gfx.A(Color.FromArgb(255, 17, 17, 20), a)))
            using (Pen rp = new Pen(Gfx.A(ringCol, a), selected ? 1.7f : 1.3f))
            {
                g.FillEllipse(rb, outerR);
                g.DrawEllipse(rp, outerR);
            }
            if (selected)
            {
                float dotRad = 3.25f + hovSp * 0.4f - pressT * 0.5f;
                using (SolidBrush db = new SolidBrush(Gfx.A(_accentShown, a)))
                {
                    g.FillEllipse(db, cx - dotRad, cy - dotRad, dotRad * 2f, dotRad * 2f);
                }
            }

            Color textCol = selected
                ? Color.FromArgb((int)(255 * a), 255, 255, 255)
                : Color.FromArgb((int)(255 * a), 210, 210, 220);
            RectangleF textR = new RectangleF(cx + rad + 10f, dr.Y, dr.Right - (cx + rad + 18f), dr.Height);
            float textScale = 1f + hovSp * 0.055f - pressT * 0.05f;
            using (StringFormat lsf = LeftMiddleFormat())
            {
                Gfx.DrawScaledText(g, label, previewFont, textCol, textR, _dpi, lsf, textScale);
            }
        }

        private void DrawRevealModeGroup(Graphics g, string idPrefix, float x, float y, float w, OverlayRevealMode current, float a)
        {
            OverlayRevealMode[] vals = new OverlayRevealMode[] { OverlayRevealMode.Off, OverlayRevealMode.Hover, OverlayRevealMode.Always };
            string[] ids = new string[] { idPrefix + vals[0], idPrefix + vals[1], idPrefix + vals[2] };
            string[] labels = new string[] { Lang.T("reveal.off"), Lang.T("reveal.hover"), Lang.T("reveal.always") };
            object[] tags = new object[] { vals[0], vals[1], vals[2] };
            int selIdx = Array.IndexOf(vals, current);
            DrawSegmentedGroup(g, new RectangleF(x, y, w, 32f), ids, labels, tags, selIdx, a);
        }

        private void DrawSegmentedGroup(Graphics g, RectangleF track, string[] ids, string[] labels, object[] tags, int selectedIdx, float a)
        {
            int count = ids.Length;
            if (count <= 0) return;

            LiquidGlass.DrawRecessedWell(g, track, 8f, a);

            string first = ids[0];
            int colon = first.IndexOf(':');
            string groupKey = colon > 0 ? first.Substring(0, colon) : first;
            SegState seg;
            if (!_segStates.TryGetValue(groupKey, out seg))
            {
                seg = new SegState();
                seg.Pos = selectedIdx >= 0 ? selectedIdx : 0f;
                seg.Target = seg.Pos;
                seg.Alpha = selectedIdx >= 0 ? 1f : 0f;
                seg.TargetVisible = selectedIdx >= 0;
                _segStates[groupKey] = seg;
            }
            else
            {
                bool changed = false;
                if (selectedIdx >= 0)
                {
                    if (!seg.TargetVisible && seg.Alpha < 0.05f) { seg.Pos = selectedIdx; seg.Vel = 0f; }
                    if (Math.Abs(seg.Target - selectedIdx) > 0.001f || !seg.TargetVisible) changed = true;
                    seg.Target = selectedIdx;
                    seg.TargetVisible = true;
                }
                else
                {
                    if (seg.TargetVisible) changed = true;
                    seg.TargetVisible = false;
                }
                if (changed) StartLoop();
            }

            float pad = 3f;
            float segW = (track.Width - pad * 2f) / count;
            float segH = track.Height - pad * 2f;

            // Hairline dividers gracefully fade as the sliding selection pill glides across them
            for (int i = 1; i < count; i++)
            {
                float dist = Math.Abs(seg.Pos - (i - 0.5f));
                float vis = seg.Alpha > 0.01f ? Gfx.Clamp01((dist - 0.45f) * 2.2f) : 1f;
                vis = 1f - seg.Alpha * (1f - vis);
                if (vis <= 0.02f) continue;
                float dx = track.X + pad + i * segW;
                using (Pen sp = new Pen(Color.FromArgb(Gfx.Clamp((int)(255 * vis * a), 0, 255), 38, 38, 45), 1f))
                {
                    g.DrawLine(sp, dx, track.Y + 8f, dx, track.Bottom - 8f);
                }
            }

            // Register hitboxes and draw subtle hover washes under unselected segments
            for (int i = 0; i < count; i++)
            {
                RectangleF sr = new RectangleF(track.X + pad + i * segW, track.Y + pad, segW, segH);
                _hits.Add(new HitItem(ids[i], sr, tags[i]));
                float selBlend = seg.Alpha * Gfx.Clamp01(1f - Math.Abs(seg.Pos - i));
                float hovT = HoverT(ids[i]) * (1f - selBlend);
                if (hovT > 0.01f)
                {
                    RectangleF hcap = new RectangleF(sr.X + 1f, sr.Y, sr.Width - 2f, sr.Height);
                    using (GraphicsPath hp = Gfx.RoundRect(hcap, 6f))
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(255 * hovT * a), 0, 255), 31, 31, 37)))
                    {
                        g.FillPath(hb, hp);
                    }
                }
                DrawButtonPulses(g, ids[i], new RectangleF(sr.X + 1f, sr.Y, sr.Width - 2f, sr.Height), 6f, a);
            }

            // Spring-gliding elevated selection cap (elastic motion stretch + hover grow + press shrink)
            if (seg.Alpha > 0.01f)
            {
                float capX = track.X + pad + seg.Pos * segW + 1f;
                float selHov = (selectedIdx >= 0 && selectedIdx < count) ? HoverT(ids[selectedIdx]) : 0f;
                float selHovSp = (selectedIdx >= 0 && selectedIdx < count) ? HoverSpring(ids[selectedIdx]) : 0f;
                float selPress = (selectedIdx >= 0 && selectedIdx < count) ? PressT(ids[selectedIdx]) : 0f;
                float velStretch = Math.Min(2.0f, Math.Abs(seg.Vel) * 0.14f);
                float growX = selHovSp * 0.8f - selPress * 1.2f + velStretch;
                float growY = selHovSp * 0.6f - selPress * 1.1f - velStretch * 0.45f;
                RectangleF cap = new RectangleF(
                    capX - growX,
                    track.Y + pad - growY + selPress * 0.5f,
                    (segW - 2f) + growX * 2f,
                    segH + growY * 2f);
                Color capFill = Gfx.Lerp(Color.FromArgb(255, 54, 54, 64), Color.FromArgb(255, 65, 65, 77), selHov);
                float ca = seg.Alpha * a;
                using (GraphicsPath cp = Gfx.RoundRect(cap, 6f))
                using (SolidBrush cb = new SolidBrush(Gfx.A(capFill, ca)))
                using (Pen cpen = new Pen(Gfx.A(Gfx.Lerp(Color.FromArgb(255, 90, 90, 104), Color.FromArgb(255, 114, 114, 132), selHov), ca), 1f))
                {
                    g.FillPath(cb, cp);
                    g.DrawPath(cpen, cp);
                }
                if (selectedIdx >= 0 && selectedIdx < count)
                {
                    DrawButtonPulses(g, ids[selectedIdx], cap, 6f, ca);
                }
            }

            // Crisp centered labels grow & brighten pure white on hover, shrink slightly on press
            for (int i = 0; i < count; i++)
            {
                RectangleF sr = new RectangleF(track.X + pad + i * segW, track.Y + pad, segW, segH);
                float selBlend = seg.Alpha * Gfx.Clamp01(1f - Math.Abs(seg.Pos - i));
                float hovT = HoverT(ids[i]);
                float hovSp = HoverSpring(ids[i]);
                float pressT = PressT(ids[i]);
                Color tc = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 192, 192, 202), Color.White, selBlend), a);
                RectangleF tr = new RectangleF(sr.X, sr.Y + pressT * 0.5f, sr.Width, sr.Height);
                float textScale = 1f + hovSp * 0.11f - pressT * 0.10f;
                using (StringFormat sf = CenterFormat())
                {
                    Gfx.DrawScaledText(g, labels[i], (selBlend > 0.5f) ? _fPillSel : _fPill, tc, tr, _dpi, sf, textScale);
                }
            }
        }

        private void DrawKeycapChoice(Graphics g, string id, RectangleF r, string text, bool selected, float a, object tag)
        {
            _hits.Add(new HitItem(id, r, tag));
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            float yShift = pressT * 1.3f - hovT * 0.45f * (1f - pressT);
            float grow = hovSp * 1.15f - pressT * 1.35f;
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + yShift, r.Width, r.Height), -grow);

            // Physical mechanical bottom lip compresses cleanly when pressed
            float lipOffset = Math.Max(0.2f, 1.5f - pressT * 1.2f + hovT * 0.35f * (1f - pressT));
            using (GraphicsPath lip = Gfx.RoundRect(new RectangleF(dr.X, dr.Y + lipOffset, dr.Width, dr.Height), 6.5f))
            using (SolidBrush lb = new SolidBrush(Color.FromArgb((int)((selected ? 125 : 95) * a), 0, 0, 0)))
            {
                g.FillPath(lb, lip);
            }

            Color fill = selected
                ? Gfx.Lerp(Color.FromArgb(255, 54, 54, 64), Color.FromArgb(255, 66, 66, 78), hovT)
                : Gfx.Lerp(Color.FromArgb(255, 29, 29, 34), Color.FromArgb(255, 43, 43, 52), hovT);
            Color border = selected
                ? Gfx.Lerp(Color.FromArgb(255, 92, 92, 106), Color.FromArgb(255, 118, 118, 136), hovT)
                : Gfx.Lerp(Color.FromArgb(255, 42, 42, 50), Color.FromArgb(255, 68, 68, 82), hovT);
            Color textCol = selected
                ? Color.White
                : Color.FromArgb(255, 204, 204, 214);

            using (GraphicsPath p = Gfx.RoundRect(dr, 6.5f))
            using (SolidBrush fb = new SolidBrush(Gfx.A(fill, a)))
            using (Pen bp = new Pen(Gfx.A(border, a), 1f))
            {
                g.FillPath(fb, p);
                g.DrawPath(bp, p);
            }
            DrawButtonPulses(g, id, dr, 6.5f, a);

            float textScale = 1f + hovSp * 0.105f - pressT * 0.095f;
            using (StringFormat sf = CenterFormat())
            {
                Gfx.DrawScaledText(g, text, selected ? _fPillSel : _fPill, Gfx.A(textCol, a), dr, _dpi, sf, textScale);
            }
        }

        private void DrawControlsTab(Graphics g, RectangleF body, float a)
        {
            // Top bar with Custom Volume Presets mode toggle
            RectangleF modeBar = new RectangleF(body.X, body.Y, body.Width, 44f);
            LiquidGlass.DrawBentoCard(g, modeBar, 10f, a);
            _hits.Add(new HitItem("tog:custompresets", modeBar, null));
            float cpHov = HoverT("tog:custompresets");
            if (cpHov > 0.01f)
            {
                using (GraphicsPath hp = Gfx.RoundRect(Gfx.Inset(modeBar, 1f), 9f))
                using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(14 * cpHov * a), 0, 255), 255, 255, 255)))
                {
                    g.FillPath(hb, hp);
                }
            }
            DrawButtonPulses(g, "tog:custompresets", modeBar, 10f, a);
            using (StringFormat lsf = LeftMiddleFormat())
            {
                Gfx.DrawCrispText(g, Lang.T("ctl.custompresets"), _fLabel, Gfx.A(Gfx.Lerp(Color.FromArgb(255, 235, 235, 238), Color.White, cpHov), a), new RectangleF(modeBar.X + 16f, modeBar.Y, modeBar.Width - 118f, modeBar.Height), _dpi, lsf);
            }
            RectangleF tr = new RectangleF(modeBar.Right - 16f - 82f, modeBar.Y + (modeBar.Height - 26f) * 0.5f, 82f, 26f);
            DrawToggleSwitch(g, tr, _togCustomPresets, cpHov, PressT("tog:custompresets"), a);

            RectangleF listPane = new RectangleF(body.X, modeBar.Bottom + 10f, body.Width, body.Height - 54f - 44f);
            LiquidGlass.DrawBentoCard(g, listPane, 10f, a);

            float rowH = 46f;
            float totalH = Bindings.AllActions.Length * rowH + 10f;
            _maxScroll = Math.Max(0f, totalH - listPane.Height);
            if (_scrollTarget > _maxScroll) _scrollTarget = _maxScroll;

            GraphicsState saved = g.Save();
            using (GraphicsPath clip = Gfx.RoundRect(Gfx.Inset(listPane, 2f), 10f))
            {
                g.SetClip(clip);
                float ry = listPane.Y + 5f - _scrollY;
                for (int i = 0; i < Bindings.AllActions.Length; i++)
                {
                    if (ry + rowH >= listPane.Y && ry <= listPane.Bottom)
                    {
                        DrawControlRow(g, listPane, Bindings.AllActions[i], ry, rowH, i < Bindings.AllActions.Length - 1, a);
                    }
                    ry += rowH;
                }
            }
            g.Restore(saved);

            if (_maxScroll > 1f)
            {
                float barH = Math.Max(28f, listPane.Height * (listPane.Height / totalH));
                float barY = listPane.Y + 6f + (_scrollY / _maxScroll) * (listPane.Height - barH - 12f);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(listPane.Right - 6f, barY, 3f, barH), 1.5f))
                using (SolidBrush bb = new SolidBrush(Color.FromArgb((int)(85 * a), 255, 255, 255)))
                {
                    g.FillPath(bb, bp);
                }
            }

            float botY = listPane.Bottom + 11f;
            double now = _clock.Elapsed.TotalMilliseconds;
            string status = _isRecordingUi ? Lang.T("ctl.recording") : (now < _statusUntilMs ? _statusMessage : null);
            if (!string.IsNullOrEmpty(status))
            {
                Color sc = _isRecordingUi ? _accentShown : Color.FromArgb(255, 160, 160, 170);
                Gfx.DrawCrispText(g, status, _fSub, Gfx.A(sc, a), body.X + 2f, botY + 8f, _dpi);
            }

            string resetTxt = Lang.T("ctl.reset");
            float resetW = Math.Max(244f, Gfx.MeasureCrispWidth(g, resetTxt, _fPill, _dpi) + 32f);
            DrawPill(g, "btn:resetctl", new RectangleF(body.Right - resetW, botY, resetW, 32f), resetTxt, false, false, a, null);
        }

        // TAB 4 — Archival vertical timeline layout for full version history (Changelog)
        private void DrawChangelogTab(Graphics g, RectangleF body, float a)
        {
            EnsureChangelogEntries();
            List<ChangelogEntry> entries = _changelogEntries ?? new List<ChangelogEntry>();

            // Quiet summary strip: count left, All releases link right
            string cntTxt = Lang.F("cl.count", entries.Count);
            Gfx.DrawCrispText(g, cntTxt, _fBadge, Color.FromArgb((int)(255 * a), 138, 140, 152), body.X + 2f, body.Y + 4f, _dpi);

            string allLbl = Lang.T("cl.all.github");
            float allW = Gfx.MeasureCrispWidth(g, allLbl, _fSub, _dpi) + 4f;
            RectangleF allR = new RectangleF(body.Right - allW, body.Y, allW, 22f);
            _hits.Add(new HitItem("gh:all", allR, ChangelogData.AllReleasesUrl));
            bool allHov = (_hoveredId == "gh:all");
            Color allCol = allHov ? Color.White : Gfx.Lerp(Color.FromArgb(255, 194, 200, 214), _accentShown, 0.52f);
            using (StringFormat rsf = new StringFormat(StringFormat.GenericTypographic))
            {
                rsf.FormatFlags |= StringFormatFlags.NoWrap;
                rsf.Alignment = StringAlignment.Far;
                rsf.LineAlignment = StringAlignment.Center;
                Gfx.DrawCrispText(g, allLbl, _fSub, Gfx.A(allCol, a), allR, _dpi, rsf);
            }
            if (allHov)
            {
                using (Pen up = new Pen(Gfx.WithA(allCol, (int)(200 * a)), 1f))
                    g.DrawLine(up, allR.X, allR.Bottom - 2f, allR.Right - 1f, allR.Bottom - 2f);
            }

            RectangleF viewport = new RectangleF(body.X, body.Y + 28f, body.Width, body.Height - 28f);
            float railX = viewport.X + 10f;
            float cardX = viewport.X + 28f;
            float cardW = viewport.Width - 28f - 10f;
            float pad = 14f;
            float bulletW = cardW - pad * 2f - 14f;

            float[] heights = new float[entries.Count];
            float totalH = 0f;
            for (int i = 0; i < entries.Count; i++)
            {
                float ch = 40f;
                string[] hl = entries[i].Highlights ?? new string[0];
                for (int j = 0; j < hl.Length; j++)
                    ch += Math.Max(17f, Gfx.MeasureWrappedHeight(hl[j], _fSub, bulletW, _dpi)) + 5f;
                ch += 10f;
                heights[i] = ch;
                totalH += ch + 12f;
            }
            _clMaxScroll = Math.Max(0f, totalH - viewport.Height);
            if (_clScrollTarget > _clMaxScroll) _clScrollTarget = _clMaxScroll;

            GraphicsState saved = g.Save();
            g.SetClip(viewport);

            // Continuous thin vertical timeline spine connecting every release
            if (totalH > 20f)
            {
                using (Pen spine = new Pen(Color.FromArgb((int)(255 * a), 42, 42, 50), 1.5f))
                    g.DrawLine(spine, railX, viewport.Y + 18f - _clScrollY, railX, viewport.Y + totalH - 28f - _clScrollY);
            }

            float y = viewport.Y - _clScrollY;
            for (int i = 0; i < entries.Count; i++)
            {
                ChangelogEntry e = entries[i];
                float ch = heights[i];
                RectangleF er = new RectangleF(cardX, y, cardW, ch);
                if (er.Bottom >= viewport.Y - 4f && er.Y <= viewport.Bottom + 4f)
                {
                    // Timeline milestone dot
                    float dy = er.Y + 16f;
                    Color dotCol = e.IsCurrent ? _accentShown : Color.FromArgb(255, 86, 88, 102);
                    using (SolidBrush halo = new SolidBrush(Color.FromArgb((int)(255 * a), 20, 20, 22)))
                        g.FillEllipse(halo, railX - 6f, dy - 6f, 12f, 12f);
                    using (SolidBrush db = new SolidBrush(Gfx.A(dotCol, a)))
                        g.FillEllipse(db, railX - (e.IsCurrent ? 4.5f : 3.5f), dy - (e.IsCurrent ? 4.5f : 3.5f), e.IsCurrent ? 9f : 7f, e.IsCurrent ? 9f : 7f);

                    LiquidGlass.DrawBentoCard(g, er, 10f, a);

                    float tx = er.X + pad;
                    Gfx.DrawCrispText(g, e.Tag, _fSection, Color.FromArgb((int)(255 * a), 255, 255, 255), tx, er.Y + 10f, _dpi);
                    float tw = Gfx.MeasureCrispWidth(g, e.Tag, _fSection, _dpi);
                    float nx = tx + tw + 10f;

                    if (e.IsCurrent)
                    {
                        string curLbl = Lang.T("cl.current");
                        float cw = Gfx.MeasureCrispWidth(g, curLbl, _fBadge, _dpi) + 12f;
                        RectangleF cb = new RectangleF(nx, er.Y + 8f, cw, 18f);
                        using (GraphicsPath cp = Gfx.RoundRect(cb, 5f))
                        using (SolidBrush cf = new SolidBrush(Gfx.WithA(_accentShown, (int)(44 * a))))
                        using (Pen cr = new Pen(Gfx.WithA(_accentShown, (int)(145 * a)), 1f))
                        {
                            g.FillPath(cf, cp);
                            g.DrawPath(cr, cp);
                        }
                        using (StringFormat csf = CenterFormat())
                            Gfx.DrawCrispText(g, curLbl, _fBadge, Gfx.A(_accentShown, a), cb, _dpi, csf);
                        nx = cb.Right + 10f;
                    }

                    if (!string.IsNullOrEmpty(e.DateText))
                        Gfx.DrawCrispText(g, e.DateText, _fBadge, Color.FromArgb((int)(255 * a), 130, 132, 144), nx, er.Y + 10f, _dpi);

                    string ghTxt = "GitHub ↗";
                    float ghW = Gfx.MeasureCrispWidth(g, ghTxt, _fBadge, _dpi) + 6f;
                    RectangleF ghR = new RectangleF(er.Right - pad - ghW, er.Y + 7f, ghW, 20f);
                    string ghId = "gh:" + e.Tag;
                    if (ghR.Bottom > viewport.Y && ghR.Y < viewport.Bottom)
                        _hits.Add(new HitItem(ghId, ghR, e.ReleaseUrl));
                    bool ghHov = (_hoveredId == ghId);
                    using (StringFormat rsf = CenterFormat())
                        Gfx.DrawCrispText(g, ghTxt, _fBadge, Gfx.A(ghHov ? _accentShown : Color.FromArgb(255, 144, 148, 162), a), ghR, _dpi, rsf);
                    if (ghHov)
                    {
                        using (Pen up = new Pen(Gfx.WithA(_accentShown, (int)(190 * a)), 1f))
                            g.DrawLine(up, ghR.X + 2f, ghR.Bottom - 2f, ghR.Right - 2f, ghR.Bottom - 2f);
                    }

                    using (Pen rule = new Pen(Color.FromArgb((int)(255 * a), 36, 36, 43), 1f))
                        g.DrawLine(rule, er.X + 1f, er.Y + 32f, er.Right - 1f, er.Y + 32f);

                    float by = er.Y + 40f;
                    string[] hl = e.Highlights ?? new string[0];
                    for (int j = 0; j < hl.Length; j++)
                    {
                        float bh = Math.Max(17f, Gfx.MeasureWrappedHeight(hl[j], _fSub, bulletW, _dpi));
                        using (SolidBrush bdot = new SolidBrush(Gfx.A(e.IsCurrent ? _accentShown : Color.FromArgb(255, 114, 118, 132), a)))
                            g.FillEllipse(bdot, er.X + pad, by + 6f, 4f, 4f);
                        Gfx.DrawWrappedText(g, hl[j], _fSub, Color.FromArgb((int)(255 * a), 216, 218, 226),
                            new RectangleF(er.X + pad + 12f, by, bulletW, bh + 3f), _dpi);
                        by += bh + 5f;
                    }
                }
                y += ch + 12f;
            }
            g.Restore(saved);

            if (_clMaxScroll > 1f)
            {
                float barH = Math.Max(28f, viewport.Height * (viewport.Height / (viewport.Height + _clMaxScroll)));
                float barY = viewport.Y + 4f + (_clScrollY / _clMaxScroll) * (viewport.Height - barH - 8f);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(viewport.Right - 3f, barY, 3f, barH), 1.5f))
                using (SolidBrush bb = new SolidBrush(Color.FromArgb((int)(90 * a), 255, 255, 255)))
                    g.FillPath(bb, bp);
            }
        }

        // TAB 5 — Distinct hero update showcase layout for active downloads (What's new)
        private void DrawWhatsNewTab(Graphics g, RectangleF body, float a)
        {
            ChangelogEntry entry = _whatsNewEntry ?? ChangelogData.CreateFromUpdate(_updater != null ? _updater.Available : null);
            UpdateStatus st = (_updater != null) ? _updater.Status : UpdateStatus.Downloading;
            bool isDone = _whatsNewInstalled;
            bool isAvail = !isDone && (st == UpdateStatus.Available);
            bool isErr = !isDone && (st == UpdateStatus.Error);
            bool isInst = !isDone && (st == UpdateStatus.Installing);

            // 1. Hero update banner with live progress bar (or 1-click Install button when previewing available update)
            RectangleF hero = new RectangleF(body.X, body.Y, body.Width, isAvail ? 128f : 112f);
            Color heroBorder = isErr ? Color.FromArgb(255, 200, 74, 74) : Gfx.Lerp(Color.FromArgb(255, 44, 44, 52), _accentShown, 0.42f);
            using (GraphicsPath hp = Gfx.RoundRect(hero, 12f))
            using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(255 * a), 24, 24, 29)))
            using (Pen hr = new Pen(Gfx.A(heroBorder, a), 1f))
            {
                g.FillPath(hb, hp);
                g.DrawPath(hr, hp);
            }

            // Accent pill tag ("NEW UPDATE" / "UPDATED")
            string tagTxt = isDone ? Lang.T("cl.updated.badge") : Lang.T("cl.newupdate");
            float tagW = Gfx.MeasureCrispWidth(g, tagTxt, _fBadge, _dpi) + 14f;
            RectangleF tagR = new RectangleF(hero.X + 18f, hero.Y + 16f, tagW, 20f);
            Color tagAccent = isErr ? Color.FromArgb(255, 228, 92, 92) : _accentShown;
            using (GraphicsPath tp = Gfx.RoundRect(tagR, 5f))
            using (SolidBrush tf = new SolidBrush(Gfx.WithA(tagAccent, (int)(44 * a))))
            using (Pen tr = new Pen(Gfx.WithA(tagAccent, (int)(150 * a)), 1f))
            {
                g.FillPath(tf, tp);
                g.DrawPath(tr, tp);
            }
            using (StringFormat csf = CenterFormat())
                Gfx.DrawCrispText(g, tagTxt, _fBadge, Gfx.A(tagAccent, a), tagR, _dpi, csf);

            string statusTxt = isDone ? Lang.T("cl.installed")
                             : isAvail ? Lang.T("upd.ready")
                             : isErr ? Lang.T("upd.err.short")
                             : (isInst ? Lang.T("upd.installing")
                             : Lang.F("upd.downloading", (int)Math.Round(_shownUpdatePct)));
            float stW = Gfx.MeasureCrispWidth(g, statusTxt, _fSub, _dpi);
            Gfx.DrawCrispText(g, statusTxt, _fSub, Gfx.A(isErr ? Color.FromArgb(255, 234, 108, 108) : Color.FromArgb(255, 196, 200, 212), a),
                hero.Right - 18f - stW, hero.Y + 18f, _dpi);

            // Big version headline
            Gfx.DrawCrispText(g, "Audial " + entry.Tag, _fPageTitle, Color.FromArgb((int)(255 * a), 255, 255, 255), hero.X + 18f, hero.Y + 44f, _dpi);

            if (isAvail)
            {
                RectangleF btnR = new RectangleF(hero.X + 18f, hero.Bottom - 40f, hero.Width - 36f, 28f);
                _hits.Add(new HitItem("btn:update", btnR, null));
                float uHov = HoverT("btn:update");
                float uSp = HoverSpring("btn:update");
                float uPr = PressT("btn:update");
                RectangleF dr = Gfx.Inset(btnR, -(uSp * 1.4f - uPr * 1.5f));
                Color bCol = Gfx.Lerp(_accentShown, Gfx.Lighten(_accentShown, 0.14f), uHov);
                if (uPr > 0.01f) bCol = Gfx.Lerp(bCol, Gfx.Darken(bCol, 0.10f), uPr);
                using (GraphicsPath bp = Gfx.RoundRect(dr, 7f))
                using (SolidBrush bb = new SolidBrush(Gfx.A(bCol, a)))
                    g.FillPath(bb, bp);
                using (StringFormat csf = CenterFormat())
                    Gfx.DrawScaledText(g, Lang.F("upd.installbtn", entry.VersionText), _fLabel, Gfx.A(Gfx.ContrastText(bCol), a), dr, _dpi, csf, 1f + uSp * 0.04f - uPr * 0.04f);
            }
            else
            {
                // Full-width live progress bar
                RectangleF pTrack = new RectangleF(hero.X + 18f, hero.Bottom - 24f, hero.Width - 36f, 6f);
                using (GraphicsPath ptPath = Gfx.RoundRect(pTrack, 3f))
                using (SolidBrush ptBr = new SolidBrush(Color.FromArgb((int)(255 * a), 38, 38, 46)))
                    g.FillPath(ptBr, ptPath);
                float frac = isDone ? 1f : Gfx.Clamp01(_shownUpdatePct / 100f);
                if (frac > 0.01f)
                {
                    RectangleF pFill = new RectangleF(pTrack.X, pTrack.Y, Math.Max(6f, pTrack.Width * frac), pTrack.Height);
                    using (GraphicsPath pfPath = Gfx.RoundRect(pFill, 3f))
                    using (SolidBrush pfBr = new SolidBrush(Gfx.A(tagAccent, a)))
                        g.FillPath(pfBr, pfPath);
                }
            }

            // 2. Numbered feature highlight tiles (distinct from Changelog timeline!)
            float secY = hero.Bottom + 18f;
            Gfx.DrawCrispText(g, Lang.T("cl.highlights"), _fSection, Color.FromArgb((int)(255 * a), 255, 255, 255), body.X + 2f, secY, _dpi);

            float footerH = 40f;
            RectangleF viewport = new RectangleF(body.X, secY + 24f, body.Width, body.Bottom - footerH - (secY + 24f));
            string[] items = entry.Highlights ?? new string[0];
            float[] ths = new float[items.Length];
            float totalH = 0f;
            float tileTextW = viewport.Width - 68f;
            for (int i = 0; i < items.Length; i++)
            {
                float h = Math.Max(24f, Gfx.MeasureWrappedHeight(items[i], _fLabel, tileTextW, _dpi));
                ths[i] = h + 24f;
                totalH += ths[i] + 10f;
            }
            _clMaxScroll = Math.Max(0f, totalH - viewport.Height);
            if (_clScrollTarget > _clMaxScroll) _clScrollTarget = _clMaxScroll;

            GraphicsState saved = g.Save();
            g.SetClip(viewport);
            float y = viewport.Y - _clScrollY;
            for (int i = 0; i < items.Length; i++)
            {
                float th = ths[i];
                RectangleF tr = new RectangleF(viewport.X, y, viewport.Width - (_clMaxScroll > 1f ? 10f : 0f), th);
                if (tr.Bottom >= viewport.Y - 4f && tr.Y <= viewport.Bottom + 4f)
                {
                    LiquidGlass.DrawBentoCard(g, tr, 10f, a);
                    RectangleF numR = new RectangleF(tr.X + 14f, tr.Y + (tr.Height - 28f) * 0.5f, 28f, 28f);
                    using (GraphicsPath np = Gfx.RoundRect(numR, 7f))
                    using (SolidBrush nf = new SolidBrush(Gfx.WithA(_accentShown, (int)(32 * a))))
                    using (Pen nr = new Pen(Gfx.WithA(_accentShown, (int)(120 * a)), 1f))
                    {
                        g.FillPath(nf, np);
                        g.DrawPath(nr, np);
                    }
                    using (StringFormat csf = CenterFormat())
                        Gfx.DrawCrispText(g, (i + 1).ToString("00"), _fBadge, Gfx.A(_accentShown, a), numR, _dpi, csf);

                    float textH = Math.Max(20f, Gfx.MeasureWrappedHeight(items[i], _fLabel, tileTextW, _dpi));
                    float textY = tr.Y + (tr.Height - textH) * 0.5f;
                    Gfx.DrawWrappedText(g, items[i], _fLabel, Color.FromArgb((int)(255 * a), 238, 240, 244),
                        new RectangleF(numR.Right + 14f, textY, tileTextW, textH + 4f), _dpi);
                }
                y += th + 10f;
            }
            g.Restore(saved);

            if (_clMaxScroll > 1f)
            {
                float barH = Math.Max(28f, viewport.Height * (viewport.Height / (viewport.Height + _clMaxScroll)));
                float barY = viewport.Y + 4f + (_clScrollY / _clMaxScroll) * (viewport.Height - barH - 8f);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(viewport.Right - 3f, barY, 3f, barH), 1.5f))
                using (SolidBrush bb = new SolidBrush(Color.FromArgb((int)(90 * a), 255, 255, 255)))
                    g.FillPath(bb, bp);
            }

            // 3. Bottom strip: clickable GitHub link + auto-restart note
            float fy = body.Bottom - 26f;
            string ghFull = Lang.T("cl.full.github");
            float gw = Gfx.MeasureCrispWidth(g, ghFull, _fSub, _dpi) + 4f;
            RectangleF gr = new RectangleF(body.X + 2f, fy, gw, 24f);
            _hits.Add(new HitItem("gh:update", gr, entry.ReleaseUrl));
            bool gHov = (_hoveredId == "gh:update");
            Color gCol = gHov ? Color.White : Gfx.Lerp(Color.FromArgb(255, 198, 204, 218), _accentShown, 0.55f);
            using (StringFormat lsf = LeftMiddleFormat())
                Gfx.DrawCrispText(g, ghFull, _fSub, Gfx.A(gCol, a), gr, _dpi, lsf);
            if (gHov)
            {
                using (Pen up = new Pen(Gfx.WithA(gCol, (int)(200 * a)), 1f))
                    g.DrawLine(up, gr.X, gr.Bottom - 2f, gr.Right - 2f, gr.Bottom - 2f);
            }

            string note = isDone ? Lang.T("cl.allset") : (isAvail ? Lang.T("upd.clickhint") : Lang.T("cl.autorestart"));
            float nw = Gfx.MeasureCrispWidth(g, note, _fBadge, _dpi);
            Gfx.DrawCrispText(g, note, _fBadge, Color.FromArgb((int)(255 * a), 130, 134, 146), body.Right - nw, fy + 5f, _dpi);
        }

        private void DrawNumberStepper(Graphics g, string targetId, RectangleF r, int value, bool accentActive, bool compact, float a)
        {
            float rad = compact ? 6.5f : 8f;
            float btnW = compact ? 24f : 38f;
            float valW = Math.Max(36f, r.Width - btnW * 2f);
            RectangleF decR = new RectangleF(r.X, r.Y, btnW, r.Height);
            RectangleF valR = new RectangleF(decR.Right, r.Y, valW, r.Height);
            RectangleF incR = new RectangleF(valR.Right, r.Y, btnW, r.Height);

            bool editing = (_editingNumId == targetId);
            string decId = "numdec:" + targetId;
            string editId = "numedit:" + targetId;
            string incId = "numinc:" + targetId;
            _hits.Add(new HitItem(decId, decR, null));
            _hits.Add(new HitItem(editId, valR, targetId));
            _hits.Add(new HitItem(incId, incR, null));

            float decHovT = HoverT(decId);
            float valHovT = HoverT(editId);
            float incHovT = HoverT(incId);
            float decSp = HoverSpring(decId);
            float incSp = HoverSpring(incId);
            float decPress = PressT(decId);
            float incPress = PressT(incId);
            float flashT = FlashT(targetId);

            // Unified recessed bar (no separate floating buttons, no loud tinted box)
            Color wellBg = Color.FromArgb((int)(255 * a), 17, 17, 20);
            Color baseBorder = editing
                ? Gfx.WithA(_accentShown, (int)(225 * a))
                : (accentActive
                    ? Gfx.WithA(_accentShown, (int)(135 * a))
                    : Gfx.A(Gfx.Lerp(Color.FromArgb(255, 38, 38, 45), Color.FromArgb(255, 58, 58, 68), valHovT), a));
            Color border = flashT > 0.01f ? Gfx.Lerp(baseBorder, Gfx.A(_accentShown, a), flashT * 0.9f) : baseBorder;

            GraphicsState st = g.Save();
            using (GraphicsPath clip = Gfx.RoundRect(r, rad))
            {
                g.SetClip(clip, CombineMode.Intersect);
                using (SolidBrush bgb = new SolidBrush(wellBg)) g.FillRectangle(bgb, r);
                if (decHovT > 0.01f)
                {
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(255 * decHovT * a), 0, 255), 35, 35, 42))) g.FillRectangle(hb, decR);
                }
                if (incHovT > 0.01f)
                {
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(255 * incHovT * a), 0, 255), 35, 35, 42))) g.FillRectangle(hb, incR);
                }
                if (valHovT > 0.01f && !editing)
                {
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(255 * valHovT * a), 0, 255), 25, 25, 30))) g.FillRectangle(hb, valR);
                }
                if (flashT > 0.01f)
                {
                    using (SolidBrush fb = new SolidBrush(Gfx.WithA(_accentShown, Gfx.Clamp((int)(34 * flashT * a), 0, 255)))) g.FillRectangle(fb, valR);
                }
                DrawButtonPulses(g, decId, decR, 2f, a);
                DrawButtonPulses(g, editId, valR, 2f, a);
                DrawButtonPulses(g, incId, incR, 2f, a);
                // Crisp vertical hairline dividers
                using (Pen div = new Pen(Color.FromArgb((int)(255 * a), 36, 36, 43), 1f))
                {
                    g.DrawLine(div, decR.Right, r.Y + 6f, decR.Right, r.Bottom - 6f);
                    g.DrawLine(div, incR.X, r.Y + 6f, incR.X, r.Bottom - 6f);
                }
            }
            g.Restore(st);

            using (GraphicsPath bp = Gfx.RoundRect(r, rad))
            using (Pen bpen = new Pen(border, (editing || flashT > 0.1f) ? 1.25f : 1f))
            {
                g.DrawPath(bpen, bp);
            }

            // Crisp animated vector "−" and "+" icons ("+" rotates 90 deg + pops on hover, "−" expands)
            float arm = compact ? 3.4f : 4.4f;
            float stroke = compact ? 1.45f : 1.6f;

            Color decCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 178, 178, 188), Color.White, decHovT), a);
            using (Pen dp = new Pen(decCol, stroke))
            {
                dp.StartCap = LineCap.Round; dp.EndCap = LineCap.Round;
                float dcx = decR.X + decR.Width * 0.5f;
                float dcy = decR.Y + decR.Height * 0.5f + decPress * 0.5f;
                float dArm = arm * (1f + decSp * 0.22f - decPress * 0.16f);
                g.DrawLine(dp, dcx - dArm, dcy, dcx + dArm, dcy);
            }

            Color incCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 178, 178, 188), Color.White, incHovT), a);
            using (Pen ip = new Pen(incCol, stroke))
            {
                ip.StartCap = LineCap.Round; ip.EndCap = LineCap.Round;
                float icx = incR.X + incR.Width * 0.5f;
                float icy = incR.Y + incR.Height * 0.5f + incPress * 0.5f;
                GraphicsState ist = g.Save();
                g.TranslateTransform(icx, icy);
                g.RotateTransform(incSp * 90f);
                float isc = 1f + incSp * 0.22f - incPress * 0.16f;
                g.ScaleTransform(isc, isc);
                g.DrawLine(ip, -arm, 0f, arm, 0f);
                g.DrawLine(ip, 0f, -arm, 0f, arm);
                g.Restore(ist);
            }

            using (StringFormat sf = CenterFormat())
            {
                string text = editing ? ((string.IsNullOrEmpty(_editingNumBuf) ? "" : _editingNumBuf) + "|") : (value + "%");
                float valSp = HoverSpring(editId);
                float valPress = PressT(editId);
                float nudge = NudgeT(targetId);
                Color baseValCol = (editing || accentActive)
                    ? Color.FromArgb(255, 245, 245, 247)
                    : Gfx.Lerp(Color.FromArgb(255, 198, 198, 206), Color.White, valHovT);
                Color valCol = flashT > 0.01f ? Gfx.Lerp(baseValCol, _accentShown, flashT * 0.75f) : baseValCol;
                float nudgeX = nudge * 3.5f;
                float valPop = Math.Min(1f, Math.Abs(nudge) * 1.5f + flashT);
                float valScale = 1f + valSp * 0.10f + valPop * 0.12f - valPress * 0.08f;
                RectangleF nudgeValR = new RectangleF(valR.X + nudgeX, valR.Y, valR.Width, valR.Height);
                Gfx.DrawScaledText(g, text, compact ? _fChip : (accentActive || editing ? _fPillSel : _fPill), Gfx.A(valCol, a), nudgeValR, _dpi, sf, valScale);
            }
        }

        private void DrawControlRow(Graphics g, RectangleF listPane, ActionKind action, float y, float h, bool divider, float a)
        {
            int presetIdx = AppSettings.PresetIndex(action);
            bool customPreset = (presetIdx >= 0 && _settings.CustomPresetsEnabled);
            float minChipLeft = listPane.X + 116f;

            if (customPreset)
            {
                string presetLbl = Lang.F("ctl.preset.custom", presetIdx + 1);
                Gfx.DrawCrispText(g, presetLbl, _fLabel, Color.FromArgb((int)(255 * a), 235, 235, 238), listPane.X + 16f, y + 12f, _dpi);
                int defVal = (presetIdx + 1) * 25;
                int curVal = _settings.GetPresetPercent(action);
                float stepX = listPane.X + Math.Max(88f, Gfx.MeasureCrispWidth(g, presetLbl, _fLabel, _dpi) + 26f);
                RectangleF stepR = new RectangleF(stepX, y + 8f, 108f, 28f);
                string defText = Lang.T("btn.default");
                float defW = Math.Max(58f, Gfx.MeasureCrispWidth(g, defText, _fChip, _dpi) + 18f);
                RectangleF defR = new RectangleF(stepR.Right + 6f, y + 8f, defW, 28f);
                minChipLeft = defR.Right + 8f;

                if (stepR.Bottom > listPane.Y && stepR.Y < listPane.Bottom)
                {
                    DrawNumberStepper(g, "preset:" + presetIdx, stepR, curVal, true, true, a);
                    DrawPresetDefaultButton(g, "presetdef:" + presetIdx, defR, defText, curVal != defVal, a);
                }
            }
            else
            {
                string actionLbl = Lang.ActionName(action);
                minChipLeft = listPane.X + Math.Max(116f, Gfx.MeasureCrispWidth(g, actionLbl, _fLabel, _dpi) + 28f);
                Gfx.DrawCrispText(g, actionLbl, _fLabel, Color.FromArgb((int)(255 * a), 235, 235, 238), listPane.X + 16f, y + 13f, _dpi);
            }

            List<KeyBinding> list = new List<KeyBinding>();
            for (int i = 0; i < _settings.Bindings.Count; i++)
            {
                if (_settings.Bindings[i].Action == action) list.Add(_settings.Bindings[i]);
            }

            float rightX = listPane.Right - 16f;
            float chipY = y + 8f;
            float chipH = 28f;

            if (list.Count < Bindings.MaxPerAction)
            {
                bool recAdd = _isRecordingUi && _recAction == action && _recReplaceTarget == null;
                float addW = recAdd ? 96f : 28f;
                RectangleF addRect = new RectangleF(rightX - addW, chipY, addW, chipH);
                string addId = "chip:add:" + action;
                if (addRect.Bottom > listPane.Y && addRect.Y < listPane.Bottom) _hits.Add(new HitItem(addId, addRect, action));
                DrawKeycap(g, addId, null, addRect, recAdd ? Lang.T("ctl.press") : "+", recAdd, a, false);
                rightX = addRect.X - 6f;
            }

            for (int i = list.Count - 1; i >= 0; i--)
            {
                KeyBinding b = list[i];
                bool recThis = _isRecordingUi && _recReplaceTarget == b;
                string txt = recThis ? Lang.T("ctl.press") : Lang.BindingText(b, _settings.MainHold);
                float tw = Gfx.MeasureCrispWidth(g, txt, _fChip, _dpi);
                float chipW = Math.Max(44f, tw + (recThis ? 20f : 32f));

                if (rightX - chipW < minChipLeft) break;

                RectangleF chipRect = new RectangleF(rightX - chipW, chipY, chipW, chipH);
                string editId = "chip:edit:" + action + ":" + i;
                string delId = "chip:del:" + action + ":" + i;
                RectangleF delRect = new RectangleF(chipRect.Right - 19f, chipRect.Y + 3f, 17f, 20f);

                if (chipRect.Bottom > listPane.Y && chipRect.Y < listPane.Bottom)
                {
                    _hits.Add(new HitItem(editId, chipRect, b));
                    if (!recThis) _hits.Add(new HitItem(delId, delRect, b));
                }
                DrawKeycap(g, editId, delId, chipRect, txt, recThis, a, !recThis);
                rightX = chipRect.X - 6f;
            }

            if (divider) DrawDivider(g, listPane.X + 14f, y + h - 0.5f, listPane.Width - 28f, a);
        }

        private void DrawPresetDefaultButton(Graphics g, string id, RectangleF r, string text, bool modified, float a)
        {
            _hits.Add(new HitItem(id, r, null));
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            float flashT = FlashT(id);
            float grow = hovSp * 1.25f - pressT * 1.45f;
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + pressT * 0.6f, r.Width, r.Height), -grow);

            Color fill = modified
                ? Gfx.Lerp(Color.FromArgb(255, 32, 32, 37), Color.FromArgb(255, 46, 46, 55), hovT)
                : Gfx.Lerp(Color.FromArgb(255, 23, 23, 27), Color.FromArgb(255, 34, 34, 41), hovT);
            Color border = modified
                ? Gfx.Lerp(Color.FromArgb(255, 48, 48, 56), Color.FromArgb(255, 74, 74, 88), hovT)
                : Gfx.Lerp(Color.FromArgb(255, 36, 36, 43), Color.FromArgb(255, 56, 56, 66), hovT);
            if (flashT > 0.01f) border = Gfx.Lerp(border, _accentShown, flashT * 0.75f);
            Color textCol = modified
                ? Color.FromArgb(255, 226, 226, 234)
                : Color.FromArgb(255, 146, 146, 156);

            using (GraphicsPath p = Gfx.RoundRect(dr, 6.5f))
            using (SolidBrush fb = new SolidBrush(Gfx.A(fill, a)))
            using (Pen bp = new Pen(Gfx.A(border, a), 1f))
            {
                g.FillPath(fb, p);
                g.DrawPath(bp, p);
            }
            DrawButtonPulses(g, id, dr, 6.5f, a);

            float textScale = 1f + hovSp * 0.115f - pressT * 0.10f;
            using (StringFormat sf = CenterFormat())
            {
                Gfx.DrawScaledText(g, text, _fChip, Gfx.A(textCol, a), dr, _dpi, sf, textScale);
            }
        }

        private void DrawKeycap(Graphics g, string id, string delId, RectangleF r, string text, bool recording, float a, bool showClose)
        {
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            bool isPlus = (text == "+" && !recording);
            float yShift = pressT * 1.3f - hovT * 0.35f * (1f - pressT);
            float grow = hovSp * (isPlus ? 1.45f : 1.15f) - pressT * (isPlus ? 1.6f : 1.35f);
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + yShift, r.Width, r.Height), -grow);

            float recPulse = recording ? (0.58f + 0.42f * (float)Math.Sin(_clock.Elapsed.TotalSeconds * 5.8)) : 0f;

            // Tactile solid matte hardware keycap (zero neon haze)
            Color bg = recording
                ? Color.FromArgb(255, 34, 34, 41)
                : Gfx.Lerp(Color.FromArgb(255, 32, 32, 37), Color.FromArgb(255, 45, 45, 55), hovT);
            Color border = recording
                ? Gfx.WithA(_accentShown, Gfx.Clamp((int)((130f + 115f * recPulse) * a), 0, 255))
                : Gfx.A(Gfx.Lerp(Color.FromArgb(255, 46, 46, 54), Color.FromArgb(255, 74, 74, 88), hovT), a);

            if (!recording)
            {
                float lipOffset = Math.Max(0.2f, 1.5f - pressT * 1.2f + hovT * 0.3f * (1f - pressT));
                using (GraphicsPath lip = Gfx.RoundRect(new RectangleF(dr.X, dr.Y + lipOffset, dr.Width, dr.Height), 6f))
                using (SolidBrush lb = new SolidBrush(Color.FromArgb((int)(110 * a), 0, 0, 0)))
                {
                    g.FillPath(lb, lip);
                }
            }

            using (GraphicsPath p = Gfx.RoundRect(dr, 6f))
            using (SolidBrush bb = new SolidBrush(Gfx.A(bg, a)))
            using (Pen bp = new Pen(border, recording ? 1.35f : 1f))
            {
                g.FillPath(bb, p);
                g.DrawPath(bp, p);
            }
            DrawButtonPulses(g, id, dr, 6f, a);

            if (isPlus)
            {
                // Vector "+" smoothly rotates 90 deg + grows on hover, shrinks on click
                float cx = dr.X + dr.Width * 0.5f;
                float cy = dr.Y + dr.Height * 0.5f;
                Color plusCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 196, 196, 206), Color.White, hovT), a);
                GraphicsState pst = g.Save();
                g.TranslateTransform(cx, cy);
                g.RotateTransform(hovSp * 90f);
                float sc = 1f + hovSp * 0.22f - pressT * 0.16f;
                g.ScaleTransform(sc, sc);
                using (Pen pp = new Pen(plusCol, 1.65f))
                {
                    pp.StartCap = LineCap.Round;
                    pp.EndCap = LineCap.Round;
                    g.DrawLine(pp, -4.2f, 0f, 4.2f, 0f);
                    g.DrawLine(pp, 0f, -4.2f, 0f, 4.2f);
                }
                g.Restore(pst);
                return;
            }

            RectangleF textRect = showClose ? new RectangleF(dr.X + 9f, dr.Y, dr.Width - 25f, dr.Height) : dr;
            float chipTextScale = 1f + hovSp * 0.085f - pressT * 0.08f;
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap;
                sf.Alignment = showClose ? StringAlignment.Near : StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                Color tc = Gfx.A(Color.FromArgb(255, 236, 236, 242), a);
                Gfx.DrawScaledText(g, text, _fChip, tc, textRect, _dpi, sf, chipTextScale);
            }

            if (showClose)
            {
                float delHovT = HoverT(delId);
                float delSp = HoverSpring(delId);
                float delPress = PressT(delId);
                float cx = dr.Right - 10.5f;
                float cy = dr.Y + dr.Height * 0.5f;
                Color xc = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 124, 124, 134), Color.FromArgb(255, 248, 112, 112), delHovT), a);
                GraphicsState xst = g.Save();
                g.TranslateTransform(cx, cy);
                g.RotateTransform(delSp * 90f);
                float xsc = 1f + delSp * 0.22f - delPress * 0.16f;
                g.ScaleTransform(xsc, xsc);
                using (Pen xp = new Pen(xc, 1.35f))
                {
                    xp.StartCap = LineCap.Round;
                    xp.EndCap = LineCap.Round;
                    g.DrawLine(xp, -2.6f, -2.6f, 2.6f, 2.6f);
                    g.DrawLine(xp, 2.6f, -2.6f, -2.6f, 2.6f);
                }
                g.Restore(xst);
            }
        }

        private void DrawSectionTitle(Graphics g, string text, float x, float y, float a)
        {
            Gfx.DrawCrispText(g, text, _fSection, Color.FromArgb((int)(255 * a), 255, 255, 255), x, y, _dpi);
        }

        private void DrawRightValue(Graphics g, string text, float rightX, float y, float a)
        {
            float w = Gfx.MeasureCrispWidth(g, text, _fPill, _dpi);
            Gfx.DrawCrispText(g, text, _fPill, Color.FromArgb((int)(255 * a), 214, 214, 222), rightX - w, y, _dpi);
        }

        private static void DrawDivider(Graphics g, float x, float y, float w, float a)
        {
            using (Pen p = new Pen(Color.FromArgb((int)(255 * a), 37, 37, 43), 1f))
            {
                g.DrawLine(p, x, y, x + w, y);
            }
        }

        private void DrawPill(Graphics g, string id, RectangleF r, string text, bool selected, bool primary, float a, object tag)
        {
            _hits.Add(new HitItem(id, r, tag));
            float hovT = HoverT(id);
            float hovSp = HoverSpring(id);
            float pressT = PressT(id);
            float flashT = FlashT(id);
            float grow = hovSp * (primary ? 1.6f : 1.3f) - pressT * (primary ? 1.7f : 1.45f);
            RectangleF dr = Gfx.Inset(new RectangleF(r.X, r.Y + pressT * 0.6f, r.Width, r.Height), -grow);

            Color fill, border, textCol;
            if (primary)
            {
                Color baseC = Gfx.Lerp(_accentShown, Gfx.Lighten(_accentShown, 0.14f), hovT);
                if (pressT > 0.01f) baseC = Gfx.Lerp(baseC, Gfx.Darken(baseC, 0.10f), pressT);
                fill = Gfx.A(baseC, a);
                border = Color.Transparent;
                Color contrast = Gfx.ContrastText(_accentShown);
                if (Gfx.ActiveFont == AppFont.Doto && contrast.R < 128) contrast = Color.Black;
                textCol = Gfx.A(contrast, a);
            }
            else if (selected)
            {
                fill = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 54, 54, 64), Color.FromArgb(255, 66, 66, 78), hovT), a);
                border = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 92, 92, 106), Color.FromArgb(255, 118, 118, 136), hovT), a);
                textCol = Color.FromArgb((int)(255 * a), 255, 255, 255);
            }
            else
            {
                fill = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 30, 30, 36), Color.FromArgb(255, 44, 44, 53), hovT), a);
                Color baseBorder = Gfx.Lerp(Color.FromArgb(255, 44, 44, 52), Color.FromArgb(255, 70, 70, 84), hovT);
                if (flashT > 0.01f) baseBorder = Gfx.Lerp(baseBorder, _accentShown, flashT * 0.8f);
                border = Gfx.A(baseBorder, a);
                textCol = Color.FromArgb((int)(255 * a), 218, 218, 226);
            }

            using (GraphicsPath p = Gfx.RoundRect(dr, 7f))
            using (SolidBrush fb = new SolidBrush(fill))
            {
                g.FillPath(fb, p);
                if (border.A > 0)
                {
                    using (Pen bp = new Pen(border, 1f)) g.DrawPath(bp, p);
                }
            }
            DrawButtonPulses(g, id, dr, 7f, a);

            float textScale = 1f + hovSp * 0.10f - pressT * 0.095f;
            using (StringFormat sf = CenterFormat())
            {
                Gfx.DrawScaledText(g, text, (selected || primary) ? _fPillSel : _fPill, textCol, dr, _dpi, sf, textScale);
            }
        }

        private static bool StepToggleAnim(ref ToggleAnim t, bool targetOn, float dt)
        {
            float target = targetOn ? 1f : 0f;
            if (targetOn != t.LastTarget)
            {
                t.LastTarget = targetOn;
                // Snappy mechanical shutter impulse; arm lock/impact pulse for arrival
                t.Vel += targetOn ? 2.8f : -2.8f;
                t.PulseArmed = true;
            }

            bool active = false;
            if (Math.Abs(target - t.Pos) > 0.0012f || Math.Abs(t.Vel) > 0.015f)
            {
                int sub = dt > 0.016f ? 2 : 1;
                float h = dt / sub;
                for (int i = 0; i < sub; i++)
                {
                    float force = (target - t.Pos) * 410f - t.Vel * 25.5f;
                    t.Vel += force * h;
                    t.Pos += t.Vel * h;
                }
                if (t.PulseArmed && ((targetOn && t.Pos >= 0.86f) || (!targetOn && t.Pos <= 0.08f)))
                {
                    t.PulseArmed = false;
                    t.SnapPulse = 0.001f;
                }
                active = true;
            }
            else
            {
                t.Pos = target;
                t.Vel = 0f;
                if (t.PulseArmed)
                {
                    t.PulseArmed = false;
                    t.SnapPulse = 0.001f;
                    active = true;
                }
            }

            if (t.SnapPulse > 0f)
            {
                t.SnapPulse += dt * 3.8f;
                if (t.SnapPulse >= 1f) t.SnapPulse = 0f;
                else active = true;
            }

            return active;
        }

        private void DrawToggleRow(Graphics g, string id, float x, float y, float w, string title, string sub, ToggleAnim anim, float a, float rowH = 34f)
        {
            RectangleF hitR = new RectangleF(x, y, w, rowH);
            _hits.Add(new HitItem(id, hitR, null));
            float hovT = HoverT(id);
            float pressT = PressT(id);

            RectangleF washR = new RectangleF(x - 8f, y + 2f, w + 16f, rowH - 4f);
            if (hovT > 0.01f)
            {
                using (GraphicsPath hp = Gfx.RoundRect(washR, 7f))
                using (SolidBrush hb = new SolidBrush(Color.FromArgb(Gfx.Clamp((int)(14 * hovT * a), 0, 255), 255, 255, 255)))
                {
                    g.FillPath(hb, hp);
                }
            }
            DrawButtonPulses(g, id, washR, 7f, a);

            Color titleCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 232, 232, 238), Color.White, hovT), a);
            using (StringFormat lsf = LeftMiddleFormat())
            {
                Gfx.DrawCrispText(g, title, _fLabel, titleCol, new RectangleF(x, y, w - 116f, rowH), _dpi, lsf);
            }

            if (!string.IsNullOrEmpty(sub))
            {
                float titleW = Gfx.MeasureCrispWidth(g, title, _fLabel, _dpi);
                float qCx = Math.Min(x + titleW + 16f, x + w - 98f);
                float qCy = y + rowH * 0.5f;
                string helpId = "help:" + id;
                RectangleF helpHitR = new RectangleF(qCx - 10f, qCy - 10f, 20f, 20f);
                _hits.Add(new HitItem(helpId, helpHitR, sub));

                if (_hoveredId == helpId)
                {
                    _tooltipText = sub;
                    _tooltipAnchor = new PointF(qCx, qCy - 8f);
                }

                float qHov = HoverT(helpId);
                float qSp = HoverSpring(helpId);
                float qRad = 7.8f + qSp * 1.4f;
                RectangleF qCircle = new RectangleF(qCx - qRad, qCy - qRad, qRad * 2f, qRad * 2f);

                Color qFill = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 29, 29, 35), Color.FromArgb(255, 52, 52, 64), qHov), a);
                Color qBorder = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 54, 54, 65), Color.FromArgb(255, 118, 118, 136), qHov), a);
                Color qText = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 142, 142, 154), Color.White, qHov), a);

                using (SolidBrush qb = new SolidBrush(qFill))
                using (Pen qp = new Pen(qBorder, 1f))
                {
                    g.FillEllipse(qb, qCircle);
                    g.DrawEllipse(qp, qCircle);
                }
                using (StringFormat csf = CenterFormat())
                {
                    Gfx.DrawScaledText(g, "?", _fBadge, qText, qCircle, _dpi, csf, 1f + qSp * 0.16f);
                }
            }

            RectangleF tr = new RectangleF(x + w - 82f, y + (rowH - 26f) * 0.5f, 82f, 26f);
            DrawToggleSwitch(g, tr, anim, hovT, pressT, a);
        }

        private void DrawHelpTooltip(Graphics g, RectangleF card)
        {
            if (_tooltipAnim <= 0.01f || string.IsNullOrEmpty(_tooltipText)) return;

            float eased = Gfx.EaseOutCubic(_tooltipAnim);
            bool sideRight = (_tooltipAnchor.X < card.X + RailW);
            float padX = 11f;
            float maxAvailW = card.Width - RailW - 28f;
            float maxWrapW = Math.Min(maxAvailW, 430f);
            bool hasNewlines = (_tooltipText.IndexOf('\n') >= 0);
            float singleW = hasNewlines ? 0f : Gfx.MeasureCrispWidth(g, _tooltipText, _fSub, _dpi);
            bool multiLine = !sideRight && (hasNewlines || (singleW + padX * 2f > maxAvailW));

            float tipW;
            float tipH;
            if (multiLine)
            {
                float maxLineW = 0f;
                string[] lines = _tooltipText.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    float lw = Gfx.MeasureCrispWidth(g, lines[i], _fSub, _dpi);
                    if (lw > maxLineW) maxLineW = lw;
                }
                tipW = Math.Min(maxWrapW, Math.Max(96f, maxLineW + padX * 2f + 4f));
                float innerW = Math.Max(40f, tipW - padX * 2f);
                float wrappedH = Gfx.MeasureWrappedHeight(_tooltipText, _fSub, innerW, _dpi);
                tipH = Math.Max(30f, (float)Math.Ceiling(wrappedH) + 16f);
            }
            else
            {
                tipW = Math.Min(maxAvailW, Math.Max(72f, singleW + 22f));
                tipH = sideRight ? 24f : 30f;
            }
            float arrowH = 5.5f;
            float slide = (1f - eased) * 5f;
            float tipX, tipY;
            bool placeBelow = false;
            if (sideRight)
            {
                tipX = _tooltipAnchor.X + arrowH + 4f - slide;
                tipY = Math.Max(card.Y + 35f, _tooltipAnchor.Y - tipH * 0.5f + 4f);
            }
            else
            {
                float minX = card.X + RailW + 12f;
                float maxX = card.Right - 12f - tipW;
                tipX = Math.Max(minX, Math.Min(maxX, _tooltipAnchor.X - tipW * 0.5f));
                placeBelow = (_tooltipAnchor.Y - tipH - arrowH - 6f) < (card.Y + 8f);
                tipY = placeBelow
                    ? (_tooltipAnchor.Y + 16f + arrowH + 4f - slide)
                    : (_tooltipAnchor.Y - tipH - arrowH - 4f + slide);
            }

            RectangleF tipR = new RectangleF(tipX, tipY, tipW, tipH);
            float ax = Math.Max(tipR.X + 11f, Math.Min(tipR.Right - 11f, _tooltipAnchor.X));

            Gfx.DrawShadowOutside(g, tipR, 7f, 0.58f * eased);

            Color bgCol = Color.FromArgb(Gfx.Clamp((int)(252 * eased), 0, 255), 18, 18, 22);
            Color rimCol = Color.FromArgb(Gfx.Clamp((int)(255 * eased), 0, 255), 72, 72, 86);
            Color txtCol = Color.FromArgb(Gfx.Clamp((int)(255 * eased), 0, 255), 242, 242, 246);

            using (GraphicsPath bp = Gfx.RoundRect(tipR, 7f))
            using (SolidBrush bb = new SolidBrush(bgCol))
            using (Pen rp = new Pen(rimCol, 1f))
            {
                g.FillPath(bb, bp);
                g.DrawPath(rp, bp);

                // Seamless pointer caret aimed directly at the badge or version link
                PointF[] tri;
                if (sideRight)
                {
                    float ay = Math.Max(tipR.Top + 7f, Math.Min(tipR.Bottom - 7f, _tooltipAnchor.Y));
                    tri = new PointF[]
                    {
                        new PointF(tipR.Left + 1f, ay - 5.5f),
                        new PointF(tipR.Left - arrowH, ay),
                        new PointF(tipR.Left + 1f, ay + 5.5f)
                    };
                }
                else if (placeBelow)
                {
                    tri = new PointF[]
                    {
                        new PointF(ax - 5.5f, tipR.Top + 1f),
                        new PointF(ax, tipR.Top - arrowH),
                        new PointF(ax + 5.5f, tipR.Top + 1f)
                    };
                }
                else
                {
                    tri = new PointF[]
                    {
                        new PointF(ax - 5.5f, tipR.Bottom - 1f),
                        new PointF(ax, tipR.Bottom + arrowH),
                        new PointF(ax + 5.5f, tipR.Bottom - 1f)
                    };
                }
                g.FillPolygon(bb, tri);
                g.DrawLine(rp, tri[0], tri[1]);
                g.DrawLine(rp, tri[1], tri[2]);
            }

            if (multiLine)
            {
                Gfx.DrawWrappedText(g, _tooltipText, _fSub, txtCol,
                    new RectangleF(tipR.X + padX, tipR.Y + 8f, tipR.Width - padX * 2f, tipR.Height - 10f), _dpi);
            }
            else
            {
                using (StringFormat csf = CenterFormat())
                {
                    csf.Trimming = StringTrimming.EllipsisCharacter;
                    Gfx.DrawCrispText(g, _tooltipText, _fSub, txtCol, new RectangleF(tipR.X + 8f, tipR.Y, tipR.Width - 16f, tipR.Height), _dpi, csf);
                }
            }
        }

        /// <summary>
        /// Dual-Blade Mechanical Shutter Switch (82x26 matte graphite bento hardware control):
        /// Hovering when OFF cracks the center seam open so your accent color peeks from within;
        /// clicking parts both milled blades outward from the center—splitting "OFF" across the
        /// doors—to expose the recessed accent chamber & popping "ON" label, while closing claps
        /// both doors shut with a physical center-seam rebound & crisp metallic glint.
        /// </summary>
        private void DrawToggleSwitch(Graphics g, RectangleF tr, ToggleAnim anim, float hovT, float pressT, float a)
        {
            float rawPos = anim.Pos;
            // Reflect tiny negative spring undershoot into a realistic door-impact rebound!
            float baseOpen = (rawPos < 0f) ? Math.Min(0.14f, -rawPos * 1.15f) : Math.Min(1.06f, rawPos);
            float hoverPeek = (!anim.LastTarget && rawPos < 0.05f) ? (hovT * (1f - pressT * 0.5f) * 0.135f) : 0f;
            float hoverGuard = (anim.LastTarget && rawPos > 0.95f) ? (hovT * (1f - pressT * 0.5f) * 0.085f) : 0f;
            float openFrac = Gfx.Clamp01(baseOpen + hoverPeek - hoverGuard);

            float rad = 7f;
            float grow = hovT * 0.65f - pressT * 1.0f;
            RectangleF dr = Gfx.Inset(tr, -grow);
            float cx = dr.X + dr.Width * 0.5f;
            float halfW = dr.Width * 0.5f;
            float slide = openFrac * (halfW + 1.5f);

            Color activeAcc = Gfx.Lerp(_accentShown, Gfx.Lighten(_accentShown, 0.09f), hovT);
            if (pressT > 0.01f && anim.LastTarget) activeAcc = Gfx.Lerp(activeAcc, Gfx.Darken(activeAcc, 0.10f), pressT);

            // 1. Expanding outer lock-in frame pulse (when turning ON)
            if (anim.LastTarget && anim.SnapPulse > 0.001f && anim.SnapPulse < 1f)
            {
                float pe = Gfx.EaseOutCubic(anim.SnapPulse);
                float exp = 0.8f + pe * 4.2f;
                int pa = Gfx.Clamp((int)((1f - pe) * 145f * a), 0, 255);
                if (pa > 2)
                {
                    using (GraphicsPath pp = Gfx.RoundRect(Gfx.Inset(dr, -exp), rad + exp * 0.55f))
                    using (Pen ppen = new Pen(Gfx.WithA(activeAcc, pa), 1.2f))
                    {
                        g.DrawPath(ppen, pp);
                    }
                }
            }

            using (GraphicsPath clipPath = Gfx.RoundRect(dr, rad))
            {
                GraphicsState st = g.Save();
                g.SetClip(clipPath, CombineMode.Intersect);

                // 2. Recessed accent chamber underneath the shutter blades (only paint when cracked open so closed OFF has zero seam bleed!)
                if (slide > 0.15f)
                {
                    using (SolidBrush chBr = new SolidBrush(Gfx.A(activeAcc, a)))
                    {
                        g.FillRectangle(chBr, dr);
                    }
                    // Subtle top recessed depth lip inside chamber
                    using (SolidBrush topSh = new SolidBrush(Color.FromArgb((int)(34 * a), 0, 0, 0)))
                    {
                        g.FillRectangle(topSh, dr.X, dr.Y, dr.Width, 2f);
                    }

                    // Crisp contrasting "ON" label pops cleanly inside the revealed center aperture
                    float onVis = Gfx.Clamp01((openFrac - 0.18f) / 0.62f);
                    if (onVis > 0.01f)
                    {
                        float onPop = 0.82f + 0.18f * Gfx.EaseOutCubic(onVis) + Math.Max(0f, rawPos - 1f) * 0.55f;
                        Color onTxt = Gfx.A(Gfx.ContrastText(activeAcc), a * onVis);
                        using (StringFormat csf = CenterFormat())
                        {
                            Gfx.DrawScaledText(g, Lang.T("tog.on"), _fPillSel, onTxt, dr, _dpi, csf, onPop);
                        }
                    }
                }

                // 3. Two opposing milled matte-graphite shutter blades parting symmetrically from center!
                if (slide < halfW + 0.5f)
                {
                    float seal = (slide <= 0.15f) ? 0.6f : 0f;
                    RectangleF leftBlade = new RectangleF(dr.X - slide, dr.Y, halfW + seal, dr.Height);
                    RectangleF rightBlade = new RectangleF(dr.X + halfW + slide - seal, dr.Y, halfW + seal, dr.Height);

                    // Cast depth shadows onto the recessed accent chamber behind each door's leading edge
                    if (slide > 0.35f)
                    {
                        int shA = Gfx.Clamp((int)(88 * Math.Min(1f, slide / 4f) * a), 0, 255);
                        using (SolidBrush bsh = new SolidBrush(Color.FromArgb(shA, 0, 0, 0)))
                        {
                            g.FillRectangle(bsh, leftBlade.Right, dr.Y, 2.6f, dr.Height);
                            g.FillRectangle(bsh, rightBlade.Left - 2.6f, dr.Y, 2.6f, dr.Height);
                        }
                    }

                    Color bladeFill = Gfx.Lerp(Color.FromArgb(255, 30, 30, 37), Color.FromArgb(255, 40, 40, 49), hovT);
                    if (pressT > 0.01f && !anim.LastTarget) bladeFill = Gfx.Lerp(bladeFill, Color.FromArgb(255, 24, 24, 30), pressT);
                    using (SolidBrush bb = new SolidBrush(Gfx.A(bladeFill, a)))
                    {
                        g.FillRectangle(bb, leftBlade);
                        g.FillRectangle(bb, rightBlade);
                    }

                    // Crisp 1px machined bevel highlight along each blade's inner facing lip
                    int lipA = Gfx.Clamp((int)((slide > 0.35f ? 62f : 22f) * a), 0, 255);
                    using (Pen lipPen = new Pen(Color.FromArgb(lipA, 255, 255, 255), 1f))
                    {
                        g.DrawLine(lipPen, leftBlade.Right - 0.5f, dr.Y, leftBlade.Right - 0.5f, dr.Bottom);
                        g.DrawLine(lipPen, rightBlade.Left + 0.5f, dr.Y, rightBlade.Left + 0.5f, dr.Bottom);
                    }

                    // Subtle machined outer grip notches on each blade (left & right ends)
                    int gripA = Gfx.Clamp((int)((44f + 26f * hovT) * a), 0, 255);
                    using (Pen gp = new Pen(Color.FromArgb(gripA, 255, 255, 255), 1f))
                    {
                        float gy0 = dr.Y + 8.5f, gy1 = dr.Bottom - 8.5f;
                        g.DrawLine(gp, leftBlade.X + 7.5f, gy0, leftBlade.X + 7.5f, gy1);
                        g.DrawLine(gp, rightBlade.Right - 7.5f, gy0, rightBlade.Right - 7.5f, gy1);
                    }

                    // Laser-etched "OFF" label physically splits in half and pulls apart on the two doors!
                    float offVis = Gfx.Clamp01(1f - openFrac * 2.0f);
                    if (offVis > 0.02f)
                    {
                        string offLbl = Lang.T("tog.off");
                        Color offCol = Gfx.A(Gfx.Lerp(Color.FromArgb(255, 142, 142, 156), Color.FromArgb(255, 214, 216, 228), hovT), a * offVis);
                        using (StringFormat csf = CenterFormat())
                        {
                            if (slide < 0.25f)
                            {
                                Gfx.DrawCrispText(g, offLbl, _fBadge, offCol, dr, _dpi, csf);
                            }
                            else
                            {
                                // Left door carries the left half of "OFF"
                                GraphicsState ls = g.Save();
                                g.SetClip(leftBlade, CombineMode.Intersect);
                                Gfx.DrawCrispText(g, offLbl, _fBadge, offCol, new RectangleF(dr.X - slide, dr.Y, dr.Width, dr.Height), _dpi, csf);
                                g.Restore(ls);

                                // Right door carries the right half of "OFF"
                                GraphicsState rs = g.Save();
                                g.SetClip(rightBlade, CombineMode.Intersect);
                                Gfx.DrawCrispText(g, offLbl, _fBadge, offCol, new RectangleF(dr.X + slide, dr.Y, dr.Width, dr.Height), _dpi, csf);
                                g.Restore(rs);
                            }
                        }
                    }

                    // Hairline center seam when doors sit flush shut
                    if (slide < 0.5f)
                    {
                        using (Pen seam = new Pen(Color.FromArgb((int)(115 * a), 0, 0, 0), 1f))
                        {
                            g.DrawLine(seam, cx, dr.Y + 2f, cx, dr.Bottom - 2f);
                        }
                    }

                    // Crisp metallic impact glint right down the center seam when slamming OFF!
                    if (!anim.LastTarget && anim.SnapPulse > 0.001f && anim.SnapPulse < 1f)
                    {
                        float ie = Gfx.EaseOutCubic(anim.SnapPulse);
                        int ia = Gfx.Clamp((int)((1f - ie) * 185f * a), 0, 255);
                        if (ia > 2)
                        {
                            float halfH = (dr.Height * 0.5f - 2f) * (0.35f + 0.65f * ie);
                            float midY = dr.Y + dr.Height * 0.5f;
                            using (Pen glint = new Pen(Color.FromArgb(ia, 240, 244, 255), 1.3f))
                            {
                                g.DrawLine(glint, cx, midY - halfH, cx, midY + halfH);
                            }
                        }
                    }
                }

                g.Restore(st);

                // 4. Clean architectural outer bezel hairline
                Color offRim = Gfx.Lerp(Color.FromArgb(255, 52, 52, 64), Color.FromArgb(255, 86, 86, 104), hovT);
                Color onRim = Gfx.Lerp(Gfx.Lighten(activeAcc, 0.18f), Color.White, hovT * 0.35f);
                Color rimCol = Gfx.Lerp(offRim, onRim, Gfx.Clamp01(openFrac));
                float rimA = a * (0.95f - 0.25f * openFrac);
                using (Pen rp = new Pen(Gfx.A(rimCol, rimA), 1f))
                {
                    g.DrawPath(rp, clipPath);
                }
            }
        }

        private void DrawSlider(Graphics g, string sliderId, RectangleF r, float t, float a)
        {
            t = Gfx.Clamp01(t);
            string dragName = (sliderId != null && sliderId.StartsWith("slider:")) ? sliderId.Substring(7) : null;
            float drag = (dragName != null && _activeDrag == dragName) ? 1f : 0f;
            float hov = Math.Max(HoverT(sliderId), drag);

            float th = r.Height + hov * 0.8f;
            RectangleF tr = new RectangleF(r.X, r.Y + (r.Height - th) * 0.5f, r.Width, th);

            using (GraphicsPath tp = Gfx.RoundRect(tr, th * 0.5f))
            using (SolidBrush tb = new SolidBrush(Gfx.A(Gfx.Lerp(Color.FromArgb(255, 42, 42, 50), Color.FromArgb(255, 50, 50, 60), hov), a)))
            {
                g.FillPath(tb, tp);
            }

            float fw = Math.Max(th, tr.Width * t);
            RectangleF fill = new RectangleF(tr.X, tr.Y, fw, th);
            Color fillCol = drag > 0f ? Gfx.Lighten(_accentShown, 0.08f) : _accentShown;
            using (GraphicsPath fp = Gfx.RoundRect(fill, th * 0.5f))
            using (SolidBrush fb = new SolidBrush(Gfx.A(fillCol, a)))
            {
                g.FillPath(fb, fp);
            }

            float kx = r.X + r.Width * t;
            float ky = r.Y + r.Height * 0.5f;
            float kRad = 7f + hov * 1.2f + drag * 0.6f;
            if (hov > 0.02f)
            {
                using (SolidBrush halo = new SolidBrush(Gfx.WithA(_accentShown, Gfx.Clamp((int)((hov * 58f + drag * 44f) * a), 0, 255))))
                {
                    float hr = kRad + 3.6f;
                    g.FillEllipse(halo, kx - hr, ky - hr, hr * 2f, hr * 2f);
                }
            }
            LiquidGlass.DrawThumb(g, new RectangleF(kx - kRad, ky - kRad, kRad * 2f, kRad * 2f), a);
        }

        private static void DrawMiniWaves(Graphics g, RectangleF orb, Color c)
        {
            float cx = orb.X + orb.Width * 0.5f;
            float cy = orb.Y + orb.Height * 0.5f;
            float s = orb.Width / 32f;
            using (Pen p = new Pen(c, 2.1f * s))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawArc(p, cx - 8.5f * s, cy - 6.5f * s, 17f * s, 10f * s, 222, 96);
                g.DrawArc(p, cx - 6.5f * s, cy - 1.5f * s, 13f * s, 8f * s, 222, 96);
                g.DrawArc(p, cx - 4.5f * s, cy + 3f * s, 9f * s, 6.5f * s, 222, 96);
            }
        }

        private static StringFormat CenterFormat()
        {
            StringFormat sf = new StringFormat(StringFormatFlags.NoWrap);
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;
            return sf;
        }

        private static StringFormat LeftMiddleFormat()
        {
            StringFormat sf = new StringFormat(StringFormatFlags.NoWrap);
            sf.Alignment = StringAlignment.Near;
            sf.LineAlignment = StringAlignment.Center;
            return sf;
        }

        private static float RgbToHue(Color c)
        {
            float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f;
            float max = Math.Max(r, Math.Max(g, b));
            float min = Math.Min(r, Math.Min(g, b));
            float d = max - min;
            if (d < 0.001f) return 141f;
            float h;
            if (max == r) h = 60f * (((g - b) / d) % 6f);
            else if (max == g) h = 60f * (((b - r) / d) + 2f);
            else h = 60f * (((r - g) / d) + 4f);
            return h < 0f ? h + 360f : h;
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _input.RecordingFinished -= OnRecordingFinished;
                if (_updater != null) _updater.StateChanged -= OnUpdaterStateChanged;
                _pacer.Dispose();
                _dragCache.Dispose();
                if (_dragClipRgn != IntPtr.Zero) { Native.DeleteObject(_dragClipRgn); _dragClipRgn = IntPtr.Zero; }
                _surface.Dispose();
                if (_shadowCache != null) _shadowCache.Dispose();
                if (_miniCover != null) _miniCover.Dispose();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }
    }
}
