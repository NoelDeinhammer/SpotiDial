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

        private const float WinW = 700f;
        private const float WinH = 596f;
        private const float RailW = 180f;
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
        private Bitmap _shadowCache;
        private double _lastTickMs;
        private double _lastDragRenderMs;

        private int _winX;
        private int _winY;
        private bool _draggingWin;
        private Point _dragStartMouse;
        private Point _dragStartWin;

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

        private float _togWheel;
        private float _togStartup;
        private float _togPauseZero;
        private float _togCustomPresets;
        private float _togOsd;
        private float _togAlwaysShow;
        private float _togTrack;
        private float _togTrackPop;

        // Interactive sliders & mini-screen
        private string _activeDrag;
        private RectangleF _hueRect;
        private RectangleF _sizeRect;
        private RectangleF _hideRect;
        private RectangleF _sensRect;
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

        // Hit testing
        private readonly List<HitItem> _hits = new List<HitItem>();
        private string _hoveredId;
        private RectangleF _closeRect;
        private RectangleF _previewBtnRect;

        // Crisp physical-pixel Segoe UI Variable fonts
        private readonly Font _fBrand;
        private readonly Font _fPageTitle;
        private readonly Font _fPageSub;
        private readonly Font _fBadge;
        private readonly Font _fNav;
        private readonly Font _fSection;
        private readonly Font _fLabel;
        private readonly Font _fSub;
        private readonly Font _fPill;
        private readonly Font _fChip;
        private readonly Font _fMiniTitle;
        private readonly Font _fMiniSub;

        public event Action HiddenIdle;

        internal void ReleaseIdleResources()
        {
            _surface.Release();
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

            Text = "Spotify Volume Knob";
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

            _togWheel = settings.MouseWheelEnabled ? 1f : 0f;
            _togStartup = AppSettings.IsStartupEnabled() ? 1f : 0f;
            _togPauseZero = settings.PauseAtZero ? 1f : 0f;
            _togCustomPresets = settings.CustomPresetsEnabled ? 1f : 0f;
            _togOsd = settings.ShowOsd ? 1f : 0f;
            _togAlwaysShow = settings.AlwaysShowOverlay ? 1f : 0f;
            _togTrack = settings.ShowTrackInfo ? 1f : 0f;
            _togTrackPop = settings.ShowOnTrackChange ? 1f : 0f;

            // Exact Windows native fonts rendered with Win32 GDI CLEARTYPE_NATURAL_QUALITY
            _fBrand = Gfx.UiFont(13f, true, false, _dpi);
            _fPageTitle = Gfx.UiFont(19f, true, true, _dpi);
            _fPageSub = Gfx.UiFont(12f, false, false, _dpi);
            _fBadge = Gfx.UiFont(10f, true, false, _dpi);
            _fNav = Gfx.UiFont(13f, false, false, _dpi);
            _fSection = Gfx.UiFontBold(11f, _dpi);
            _fLabel = Gfx.UiFont(13f, true, false, _dpi);
            _fSub = Gfx.UiFont(11f, false, false, _dpi);
            _fPill = Gfx.UiFont(12f, false, false, _dpi);
            _fChip = Gfx.UiFont(11f, false, false, _dpi);
            _fMiniTitle = Gfx.UiFont(12f, true, false, _dpi);
            _fMiniSub = Gfx.UiFont(11f, false, false, _dpi);

            _closeRect = new RectangleF(Margin + WinW - 44f, Margin + 16f, 28f, 28f);
            _previewBtnRect = new RectangleF(Margin + WinW - 78f, Margin + 16f, 28f, 28f);

            LoadInitialPosition();
            BuildShadowCache();

            _input.RecordingFinished += OnRecordingFinished;
            if (_updater != null) _updater.StateChanged += OnUpdaterStateChanged;
            _pacer = new FramePacer(this, 120, OnTick);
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
                    e.Handled = true; e.SuppressKeyPress = true;
                    RenderLayered(false);
                    return;
                }
            }
            if (e.KeyCode == Keys.Escape && !_isRecordingUi)
            {
                CloseAnimated();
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

            LoadInitialPosition();
            PollAudioIfNeeded(true);
            SyncFromSettings();
            if (_miniCover == null && _track.HasTrack)
            {
                _miniCover = _osd.CloneCover();
            }

            if (Visible) _backdrop.CaptureSingleExcluding(Handle, WindowCardScreenRect());
            else _backdrop.CaptureSingle(WindowCardScreenRect());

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

        public void SyncFromSettings()
        {
            _currentHue = RgbToHue(_settings.Accent);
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
            if (_draggingWin) return;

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

            if (Math.Abs(_tabIndicator - _activeTab) > 0.0015f)
            {
                _tabIndicator = Gfx.Approach(_tabIndicator, _activeTab, dt, 20f);
                stillAnimating = true;
            }
            else _tabIndicator = _activeTab;

            if (_tabFade < 0.999f)
            {
                _tabFade = Gfx.Approach(_tabFade, 1f, dt, 16f);
                stillAnimating = true;
            }
            else _tabFade = 1f;

            float targetWheel = _settings.MouseWheelEnabled ? 1f : 0f;
            float targetStartup = AppSettings.IsStartupEnabled() ? 1f : 0f;
            float targetPauseZero = _settings.PauseAtZero ? 1f : 0f;
            float targetCustomPresets = _settings.CustomPresetsEnabled ? 1f : 0f;
            float targetOsd = _settings.ShowOsd ? 1f : 0f;
            float targetAlwaysShow = _settings.AlwaysShowOverlay ? 1f : 0f;
            float targetTrack = _settings.ShowTrackInfo ? 1f : 0f;
            float targetTrackPop = _settings.ShowOnTrackChange ? 1f : 0f;

            if (Math.Abs(_togWheel - targetWheel) > 0.0015f) { _togWheel = Gfx.Approach(_togWheel, targetWheel, dt, 22f); stillAnimating = true; } else _togWheel = targetWheel;
            if (Math.Abs(_togStartup - targetStartup) > 0.0015f) { _togStartup = Gfx.Approach(_togStartup, targetStartup, dt, 22f); stillAnimating = true; } else _togStartup = targetStartup;
            if (Math.Abs(_togPauseZero - targetPauseZero) > 0.0015f) { _togPauseZero = Gfx.Approach(_togPauseZero, targetPauseZero, dt, 22f); stillAnimating = true; } else _togPauseZero = targetPauseZero;
            if (Math.Abs(_togCustomPresets - targetCustomPresets) > 0.0015f) { _togCustomPresets = Gfx.Approach(_togCustomPresets, targetCustomPresets, dt, 22f); stillAnimating = true; } else _togCustomPresets = targetCustomPresets;
            if (Math.Abs(_togOsd - targetOsd) > 0.0015f) { _togOsd = Gfx.Approach(_togOsd, targetOsd, dt, 22f); stillAnimating = true; } else _togOsd = targetOsd;
            if (Math.Abs(_togAlwaysShow - targetAlwaysShow) > 0.0015f) { _togAlwaysShow = Gfx.Approach(_togAlwaysShow, targetAlwaysShow, dt, 22f); stillAnimating = true; } else _togAlwaysShow = targetAlwaysShow;
            if (Math.Abs(_togTrack - targetTrack) > 0.0015f) { _togTrack = Gfx.Approach(_togTrack, targetTrack, dt, 22f); stillAnimating = true; } else _togTrack = targetTrack;
            if (Math.Abs(_togTrackPop - targetTrackPop) > 0.0015f) { _togTrackPop = Gfx.Approach(_togTrackPop, targetTrackPop, dt, 22f); stillAnimating = true; } else _togTrackPop = targetTrackPop;

            if (Math.Abs(_scrollY - _scrollTarget) > 0.15f)
            {
                _scrollY = Gfx.Approach(_scrollY, _scrollTarget, dt, 22f);
                stillAnimating = true;
            }
            else _scrollY = _scrollTarget;

            Color targetAccent = EffectiveUiAccent();
            if (ColorDist(_accentShown, targetAccent) > 2)
            {
                _accentShown = Gfx.Lerp(_accentShown, targetAccent, 1f - (float)Math.Exp(-dt * 16f));
                stillAnimating = true;
            }
            else _accentShown = targetAccent;

            if (_isRecordingUi) stillAnimating = true;
            else if (_statusUntilMs > 0)
            {
                if (now >= _statusUntilMs) { _statusUntilMs = 0; _statusMessage = null; }
                else stillAnimating = true;
            }

            RenderLayered(false);

            if (!stillAnimating) _pacer.Stop();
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
                RenderLayered(false);
                return;
            }
            if (_activeTab == 2 && _maxScroll > 0f)
            {
                _scrollTarget -= e.Delta * 0.38f;
                if (_scrollTarget < 0f) _scrollTarget = 0f;
                if (_scrollTarget > _maxScroll) _scrollTarget = _maxScroll;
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
                _backdrop.CaptureSingleExcluding(Handle, WindowCardScreenRect());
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

            if (_closeRect.Contains(pt)) { CloseAnimated(); return; }
            if (_previewBtnRect.Contains(pt)) { _osd.ShowPreview(); return; }

            if (_activeTab == 1)
            {
                if (Gfx.Inset(_hueRect, -6f).Contains(pt)) { _activeDrag = "hue"; Capture = true; UpdateSliderFromPoint("hue", pt); return; }
                if (Gfx.Inset(_sizeRect, -6f).Contains(pt)) { _activeDrag = "size"; Capture = true; UpdateSliderFromPoint("size", pt); return; }
                if (!_settings.AlwaysShowOverlay && Gfx.Inset(_hideRect, -6f).Contains(pt)) { _activeDrag = "hide"; Capture = true; UpdateSliderFromPoint("hide", pt); return; }
                if (Gfx.Inset(_sensRect, -6f).Contains(pt)) { _activeDrag = "sens"; Capture = true; UpdateSliderFromPoint("sens", pt); return; }
                if (_miniScreenRect.Contains(pt))
                {
                    HitItem snapHit = HitTest(pt);
                    if (snapHit != null && snapHit.Id.StartsWith("snap:")) { HandleClick(snapHit); return; }
                    _activeDrag = "miniscreen"; Capture = true; UpdateMiniScreenFromPoint(pt, false); return;
                }
            }

            HitItem hit = HitTest(pt);
            if (hit != null) { HandleClick(hit); return; }

            RectangleF topBar = new RectangleF(Margin, Margin, WinW, 50f);
            RectangleF railEmpty = new RectangleF(Margin, Margin, RailW, WinH);
            if (topBar.Contains(pt) || railEmpty.Contains(pt))
            {
                _draggingWin = true;
                _dragStartMouse = Control.MousePosition;
                _dragStartWin = new Point(_winX, _winY);
                Capture = true;
                _backdrop.CaptureAtlasExcluding(Handle);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            PointF pt = ToLogical(e.Location);

            if (_draggingWin)
            {
                Point cur = Control.MousePosition;
                _winX = _dragStartWin.X + (cur.X - _dragStartMouse.X);
                _winY = _dragStartWin.Y + (cur.Y - _dragStartMouse.Y);

                double now = _clock.Elapsed.TotalMilliseconds;
                if (now - _lastDragRenderMs >= 7.0)
                {
                    _lastDragRenderMs = now;
                    RenderLayered(true);
                }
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
                            : (hit != null ? hit.Id : null));
            if (newHover != _hoveredId)
            {
                _hoveredId = newHover;
                Cursor = (newHover != null) ? Cursors.Hand : Cursors.Default;
                if (!_pacer.IsRunning) RenderLayered(false);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_draggingWin)
            {
                _draggingWin = false;
                Capture = false;

                Point clamped = ClampToVisibleScreens(new Point(_winX, _winY));
                _winX = clamped.X;
                _winY = clamped.Y;
                _settings.HasFlyoutPosition = true;
                _settings.FlyoutX = _winX;
                _settings.FlyoutY = _winY;
                _settings.Save();

                if (!_backdrop.BakeSingleFromAtlas(WindowCardScreenRect()))
                {
                    _backdrop.CaptureSingleExcluding(Handle, WindowCardScreenRect());
                }
                _backdrop.ReleaseAtlas();
                MemoryOptimizer.TrimIdle(false);
                RenderLayered(false);
            }

            if (_activeDrag != null)
            {
                string finished = _activeDrag;
                _activeDrag = null;
                Capture = false;
                _settings.Save();
                if (finished == "miniscreen" || finished == "size") _osd.ShowPreview();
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
            RenderLayered(false);
        }

        private void HandleClick(HitItem hit)
        {
            string id = hit.Id;

            if (id.StartsWith("tab:"))
            {
                CommitNumberEdit();
                int idx = (int)hit.Tag;
                if (idx != _activeTab) { _activeTab = idx; _tabFade = 0f; StartLoop(); }
                return;
            }
            if (id.StartsWith("hold:")) { _settings.MainHold = (HoldKind)hit.Tag; _settings.Save(); NotifyChanged(); RenderLayered(false); return; }
            if (id.StartsWith("step:")) { _editingNumId = null; _settings.StepPercent = (int)hit.Tag; _settings.Save(); NotifyChanged(); RenderLayered(false); return; }
            if (id.StartsWith("numdec:")) { int d = (Control.ModifierKeys & Keys.Shift) != 0 ? -5 : -1; StepNumberTarget(id.Substring(7), d); RenderLayered(false); return; }
            if (id.StartsWith("numinc:")) { int d = (Control.ModifierKeys & Keys.Shift) != 0 ? 5 : 1; StepNumberTarget(id.Substring(7), d); RenderLayered(false); return; }
            if (id.StartsWith("numedit:")) { _editingNumId = id.Substring(8); _editingNumBuf = ""; RenderLayered(false); return; }
            if (id == "tog:custompresets") { CommitNumberEdit(); _settings.CustomPresetsEnabled = !_settings.CustomPresetsEnabled; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:wheel") { _settings.MouseWheelEnabled = !_settings.MouseWheelEnabled; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:startup") { AppSettings.SetStartupEnabled(!AppSettings.IsStartupEnabled()); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:pausezero") { _settings.PauseAtZero = !_settings.PauseAtZero; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:osd") { _settings.ShowOsd = !_settings.ShowOsd; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:alwaysshow") { _settings.AlwaysShowOverlay = !_settings.AlwaysShowOverlay; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id == "tog:track") { _settings.ShowTrackInfo = !_settings.ShowTrackInfo; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
            if (id == "tog:trackpop") { _settings.ShowOnTrackChange = !_settings.ShowOnTrackChange; _settings.Save(); NotifyChanged(); StartLoop(); return; }
            if (id.StartsWith("lang:")) { _settings.Language = (string)hit.Tag; Lang.Current = _settings.Language; _settings.Save(); NotifyChanged(); RenderLayered(false); return; }
            if (id == "btn:reload") { _input.ReinstallHooks(); _osd.ShowPreview(); return; }
            if (id.StartsWith("iconmode:")) { _settings.IconMode = (OverlayIconMode)hit.Tag; _settings.Save(); NotifyChanged(); RenderLayered(false); _osd.ShowPreview(); return; }
            if (id.StartsWith("ctrlmode:")) { _settings.PlaybackControlsMode = (OverlayRevealMode)hit.Tag; _settings.Save(); NotifyChanged(); RenderLayered(false); _osd.ShowPreview(); return; }
            if (id.StartsWith("progmode:")) { _settings.SongProgressMode = (OverlayRevealMode)hit.Tag; _settings.Save(); NotifyChanged(); RenderLayered(false); _osd.ShowPreview(); return; }
            if (id.StartsWith("colormode:")) { _settings.UseCoverColor = (bool)hit.Tag; _settings.Save(); NotifyChanged(); StartLoop(); _osd.ShowPreview(); return; }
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
            if (id == "btn:reposition") { _osd.EnterMoveMode(); return; }
            if (id == "btn:resetpos") { _settings.HasCustomPosition = false; _settings.CardX = 0; _settings.CardY = 0; _settings.Save(); _osd.ResetToDefaultPosition(true); RenderLayered(false); return; }
            if (id.StartsWith("snap:"))
            {
                OsdSnapPreset preset = (OsdSnapPreset)hit.Tag;
                Point pt = _osd.ComputePresetPosition(preset);
                Point clamped = _osd.SetCardPosition(pt.X, pt.Y, true);
                _settings.HasCustomPosition = true;
                _settings.CardX = clamped.X;
                _settings.CardY = clamped.Y;
                _settings.Save();
                RenderLayered(false);
                return;
            }
            if (id.StartsWith("chip:del:")) { _settings.Bindings.Remove((KeyBinding)hit.Tag); _settings.Save(); NotifyChanged(); RenderLayered(false); return; }
            if (id.StartsWith("chip:edit:")) { KeyBinding b = (KeyBinding)hit.Tag; BeginRecording(b.Action, b); return; }
            if (id.StartsWith("chip:add:")) { BeginRecording((ActionKind)hit.Tag, null); return; }
            if (id == "btn:resetctl") { _settings.Bindings = Bindings.CreateDefaults(); _settings.Save(); NotifyChanged(); ShowStatus(Lang.T("ctl.restored")); StartLoop(); return; }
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
                    Rectangle screenRect = WindowCardScreenRect();

                    // Clean matte smoked translucent glass — NO neon glow, NO glare!
                    LiquidGlass.DrawGlassBase(g, card, Radius, _backdrop, screenRect, isDragging,
                        Color.FromArgb(196, 20, 22, 26), _accentShown, 0, false);

                    DrawShellAndContent(g, card);

                    LiquidGlass.DrawGlassRim(g, card, Radius, -90f, 1f);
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

        private void DrawShellAndContent(Graphics g, RectangleF card)
        {
            // Calm tonal left sidebar
            GraphicsState st = g.Save();
            using (GraphicsPath clip = Gfx.RoundRect(card, Radius))
            {
                g.SetClip(clip);
                using (SolidBrush railBg = new SolidBrush(Color.FromArgb(62, 0, 0, 0)))
                {
                    g.FillRectangle(railBg, card.X, card.Y, RailW, card.Height);
                }
            }
            g.Restore(st);

            // Subtle vertical hairline divider
            using (Pen div = new Pen(Color.FromArgb(20, 255, 255, 255), 1f))
            {
                g.DrawLine(div, card.X + RailW, card.Y, card.X + RailW, card.Bottom);
            }

            DrawSidebar(g, new RectangleF(card.X, card.Y, RailW, card.Height));

            // Right content area
            float contentX = card.X + RailW + 22f;
            float contentW = card.Width - RailW - 44f;

            string[] titles = new string[] { Lang.T("tab.general"), Lang.T("tab.appearance"), Lang.T("tab.controls") };
            string[] subs = new string[] { Lang.T("sub.general"), Lang.T("sub.appearance"), Lang.T("sub.controls") };

            Gfx.DrawCrispText(g, titles[_activeTab], _fPageTitle, Color.FromArgb(248, 249, 252), contentX, card.Y + 14f, _dpi);
            Gfx.DrawCrispText(g, subs[_activeTab], _fPageSub, Color.FromArgb(182, 188, 200), contentX, card.Y + 39f, _dpi);

            DrawHeaderIconButton(g, _previewBtnRect, _hoveredId == "preview_hdr", false);
            DrawHeaderIconButton(g, _closeRect, _hoveredId == "close", true);

            RectangleF body = new RectangleF(contentX, card.Y + 66f, contentW, card.Height - 82f);
            float pageAlpha = Gfx.EaseOutCubic(_tabFade);

            if (_activeTab == 0) DrawGeneralTab(g, body, pageAlpha);
            else if (_activeTab == 1) DrawAppearanceTab(g, body, pageAlpha);
            else DrawControlsTab(g, body, pageAlpha);
        }

        private void DrawSidebar(Graphics g, RectangleF rail)
        {
            // Minimal brand mark (matte solid accent circle — no glossy shine)
            RectangleF mark = new RectangleF(rail.X + 16f, rail.Y + 17f, 30f, 30f);
            using (SolidBrush mb = new SolidBrush(_accentShown))
            {
                g.FillEllipse(mb, mark);
            }
            DrawMiniWaves(g, mark, Gfx.ContrastText(_accentShown));

            Gfx.DrawCrispText(g, Lang.T("app.short"), _fBrand, Color.FromArgb(246, 248, 250), rail.X + 54f, rail.Y + 17f, _dpi);
            Gfx.DrawCrispText(g, Lang.T("tag.version"), _fBadge, Color.FromArgb(172, 180, 194), rail.X + 54f, rail.Y + 35f, _dpi);

            // Clean neutral vertical nav selector + subtle accent bar
            float navX = rail.X + 11f;
            float navW = rail.Width - 22f;
            float navTop = rail.Y + 76f;
            float navH = 38f;
            float navGap = 5f;

            float indY = navTop + _tabIndicator * (navH + navGap);
            RectangleF indRect = new RectangleF(navX, indY, navW, navH);
            using (GraphicsPath ip = Gfx.RoundRect(indRect, 8f))
            using (SolidBrush ib = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
            {
                g.FillPath(ib, ip);
            }
            using (GraphicsPath pip = Gfx.RoundRect(new RectangleF(indRect.X + 2f, indRect.Y + 9f, 3f, 18f), 1.5f))
            using (SolidBrush pb = new SolidBrush(_accentShown))
            {
                g.FillPath(pb, pip);
            }

            string[] navLabels = new string[] { Lang.T("tab.general"), Lang.T("tab.appearance"), Lang.T("tab.controls") };
            for (int i = 0; i < 3; i++)
            {
                RectangleF nr = new RectangleF(navX, navTop + i * (navH + navGap), navW, navH);
                string nid = "tab:" + i;
                _hits.Add(new HitItem(nid, nr, i));

                float activeBlend = Gfx.Clamp01(1f - Math.Abs(_tabIndicator - i));
                if (_hoveredId == nid && activeBlend < 0.5f)
                {
                    using (GraphicsPath hp = Gfx.RoundRect(nr, 8f))
                    using (SolidBrush hb = new SolidBrush(Color.FromArgb(14, 255, 255, 255)))
                    {
                        g.FillPath(hb, hp);
                    }
                }

                Color ic = Gfx.Lerp(Color.FromArgb(150, 156, 168), Color.FromArgb(244, 246, 248), activeBlend);
                Color tc = Gfx.Lerp(Color.FromArgb(172, 178, 190), Color.FromArgb(246, 247, 249), activeBlend);

                DrawNavIcon(g, i, nr.X + 14f, nr.Y + 10f, ic);
                using (StringFormat sf = LeftMiddleFormat())
                {
                    Gfx.DrawCrispText(g, navLabels[i], _fNav, tc, new RectangleF(nr.X + 38f, nr.Y, nr.Width - 44f, nr.Height), _dpi, sf);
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
                using (SolidBrush cb = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
                {
                    g.FillPath(cb, cp);
                }
                DrawMiniWaves(g, Gfx.Inset(covR, 6f), Color.FromArgb(210, 216, 226));
            }

            float tx = covR.Right + 9f;
            float tw = mini.Right - 8f - tx;
            string songText = _track.HasTrack ? (_track.Title ?? "Spotify") : "Spotify";
            using (StringFormat clip = new StringFormat(StringFormatFlags.NoWrap))
            {
                clip.Trimming = StringTrimming.EllipsisCharacter;
                Gfx.DrawCrispText(g, songText, _fMiniTitle, Color.FromArgb(242, 244, 247), new RectangleF(tx, mini.Y + 13f, tw, 18f), _dpi, clip);

                Color dotCol = !_liveFound ? Color.FromArgb(118, 124, 136)
                             : (_liveMuted ? Color.FromArgb(228, 92, 92)
                             : (_track.IsPlaying ? _accentShown : Color.FromArgb(204, 178, 86)));
                using (SolidBrush db = new SolidBrush(dotCol))
                {
                    g.FillEllipse(db, tx, mini.Y + 37f, 6f, 6f);
                }

                string sub = _liveMuted ? Lang.T("osd.muted")
                           : (_liveVolPct >= 0 ? (_liveVolPct + "%") : Lang.T("status.idle"));
                Gfx.DrawCrispText(g, sub, _fMiniSub, Color.FromArgb(168, 174, 186), new RectangleF(tx + 10f, mini.Y + 32f, tw - 10f, 16f), _dpi, clip);
            }
        }

        private void DrawSidebarUpdateCard(Graphics g, RectangleF r)
        {
            if (_updater == null) return;
            UpdateStatus st = _updater.Status;
            if (st == UpdateStatus.Idle || st == UpdateStatus.Checking) return;

            bool isErr = (st == UpdateStatus.Error);
            bool isBusy = (st == UpdateStatus.Downloading || st == UpdateStatus.Installing);
            bool hovered = (_hoveredId == "btn:update" && !isBusy);
            Color baseCol = isErr ? Color.FromArgb(255, 228, 92, 92) : _accentShown;

            if (!isBusy)
            {
                _hits.Add(new HitItem("btn:update", r, null));
            }

            using (GraphicsPath rp = Gfx.RoundRect(r, 10f))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(hovered ? 48 : 30, baseCol.R, baseCol.G, baseCol.B)))
            using (Pen rim = new Pen(Color.FromArgb(hovered ? 150 : 104, baseCol.R, baseCol.G, baseCol.B), 1f))
            {
                g.FillPath(bg, rp);
                g.DrawPath(rim, rp);
            }

            // Minimal downward arrow icon left
            float ix = r.X + 16f;
            float iy = r.Y + 15f;
            using (Pen ip = new Pen(baseCol, 1.8f))
            {
                ip.StartCap = LineCap.Round; ip.EndCap = LineCap.Round; ip.LineJoin = LineJoin.Round;
                g.DrawLine(ip, ix, iy, ix, iy + 11f);
                g.DrawLine(ip, ix - 4f, iy + 7f, ix, iy + 11f);
                g.DrawLine(ip, ix + 4f, iy + 7f, ix, iy + 11f);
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

        private static void DrawNavIcon(Graphics g, int idx, float x, float y, Color c)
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
                    g.FillEllipse(b, x + 3.8f, y + 1.5f, 4f, 4f);
                    g.FillEllipse(b, x + 9.2f, y + 6.5f, 4f, 4f);
                    g.FillEllipse(b, x + 5.2f, y + 11.5f, 4f, 4f);
                }
                else if (idx == 1)
                {
                    g.DrawEllipse(p, x + 1.5f, y + 1.5f, 13f, 13f);
                    g.FillEllipse(b, x + 4.8f, y + 4.8f, 2.3f, 2.3f);
                    g.FillEllipse(b, x + 8.8f, y + 5.0f, 2.2f, 2.2f);
                    g.FillEllipse(b, x + 4.8f, y + 9.0f, 2.3f, 2.3f);
                }
                else
                {
                    using (GraphicsPath kp = Gfx.RoundRect(new RectangleF(x + 0.5f, y + 2.5f, 15f, 11f), 2.5f))
                    {
                        g.DrawPath(p, kp);
                    }
                    g.FillRectangle(b, x + 3.2f, y + 5.5f, 1.8f, 1.6f);
                    g.FillRectangle(b, x + 7.1f, y + 5.5f, 1.8f, 1.6f);
                    g.FillRectangle(b, x + 11f, y + 5.5f, 1.8f, 1.6f);
                    g.DrawLine(p, x + 4.5f, y + 10.2f, x + 11.5f, y + 10.2f);
                }
            }
        }

        private void DrawHeaderIconButton(Graphics g, RectangleF r, bool hovered, bool isClose)
        {
            if (hovered)
            {
                using (GraphicsPath p = Gfx.RoundRect(r, 7f))
                using (SolidBrush bg = new SolidBrush(isClose ? Color.FromArgb(180, 210, 62, 62) : Color.FromArgb(28, 255, 255, 255)))
                {
                    g.FillPath(bg, p);
                }
            }

            float cx = r.X + r.Width * 0.5f;
            float cy = r.Y + r.Height * 0.5f;
            using (Pen pen = new Pen(hovered ? Color.White : Color.FromArgb(166, 172, 184), 1.45f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (isClose)
                {
                    g.DrawLine(pen, cx - 4f, cy - 4f, cx + 4f, cy + 4f);
                    g.DrawLine(pen, cx + 4f, cy - 4f, cx - 4f, cy + 4f);
                }
                else
                {
                    g.DrawArc(pen, cx - 6.5f, cy - 3.5f, 13f, 7.5f, 200, 140);
                    g.DrawArc(pen, cx - 6.5f, cy - 4f, 13f, 7.5f, 20, 140);
                    using (SolidBrush dot = new SolidBrush(hovered ? Color.White : Color.FromArgb(170, 176, 188)))
                    {
                        g.FillEllipse(dot, cx - 2f, cy - 2f, 4f, 4f);
                    }
                }
            }
        }

        private void DrawGeneralTab(Graphics g, RectangleF body, float a)
        {
            float gap = 12f;
            float holdW = body.Width * 0.56f;
            float stepW = body.Width - holdW - gap;

            // Hold Hotkey (3x2 grid — generous space for "Strg+Shift")
            RectangleF cHold = new RectangleF(body.X, body.Y, holdW, 146f);
            LiquidGlass.DrawBentoCard(g, cHold, 12f, a);
            DrawSectionTitle(g, Lang.T("sec.hotkey"), cHold.X + 16f, cHold.Y + 13f, a);

            float bw = (cHold.Width - 32f - 14f) / 3f;
            for (int i = 0; i < Bindings.MainHoldChoices.Length; i++)
            {
                HoldKind hk = Bindings.MainHoldChoices[i];
                int col = i % 3;
                int row = i / 3;
                RectangleF r = new RectangleF(cHold.X + 16f + col * (bw + 7f), cHold.Y + 40f + row * 44f, bw, 36f);
                DrawPill(g, "hold:" + hk, r, Lang.HoldName(hk, hk), _settings.MainHold == hk, false, a, hk);
            }

            // Volume Step (quick pills + custom inline stepper 1-50%)
            RectangleF cStep = new RectangleF(body.X + holdW + gap, body.Y, stepW, 146f);
            LiquidGlass.DrawBentoCard(g, cStep, 12f, a);
            DrawSectionTitle(g, Lang.T("sec.step"), cStep.X + 16f, cStep.Y + 13f, a);

            int[] steps = new int[] { 2, 4, 5, 10 };
            float qGap = 5f;
            float sw = (cStep.Width - 32f - qGap * 3f) / 4f;
            bool isQuick = false;
            for (int i = 0; i < steps.Length; i++)
            {
                bool sel = (_settings.StepPercent == steps[i]);
                if (sel) isQuick = true;
                RectangleF r = new RectangleF(cStep.X + 16f + i * (sw + qGap), cStep.Y + 40f, sw, 36f);
                DrawPill(g, "step:" + steps[i], r, steps[i] + "%", sel, false, a, steps[i]);
            }
            DrawNumberStepper(g, "step", new RectangleF(cStep.X + 16f, cStep.Y + 84f, cStep.Width - 32f, 36f),
                _settings.StepPercent, !isQuick, false, a);

            // Behavior (3 spacious toggle rows)
            RectangleF cBeh = new RectangleF(body.X, cHold.Bottom + gap, body.Width, 196f);
            LiquidGlass.DrawBentoCard(g, cBeh, 12f, a);
            DrawSectionTitle(g, Lang.T("sec.behavior"), cBeh.X + 16f, cBeh.Y + 13f, a);
            DrawToggleRow(g, "tog:wheel", cBeh.X + 16f, cBeh.Y + 36f, cBeh.Width - 32f,
                Lang.T("opt.wheel"), Lang.T("opt.wheel.sub"), _togWheel, a, 50f);
            DrawDivider(g, cBeh.X + 16f, cBeh.Y + 87f, cBeh.Width - 32f, a);
            DrawToggleRow(g, "tog:startup", cBeh.X + 16f, cBeh.Y + 88f, cBeh.Width - 32f,
                Lang.T("opt.startup"), Lang.T("opt.startup.sub"), _togStartup, a, 50f);
            DrawDivider(g, cBeh.X + 16f, cBeh.Y + 139f, cBeh.Width - 32f, a);
            DrawToggleRow(g, "tog:pausezero", cBeh.X + 16f, cBeh.Y + 140f, cBeh.Width - 32f,
                Lang.T("opt.pausezero"), Lang.T("opt.pausezero.sub"), _togPauseZero, a, 50f);

            // Language + Reload
            RectangleF cLang = new RectangleF(body.X, cBeh.Bottom + gap, body.Width, 88f);
            LiquidGlass.DrawBentoCard(g, cLang, 12f, a);
            DrawSectionTitle(g, Lang.T("sec.language"), cLang.X + 16f, cLang.Y + 13f, a);
            DrawPill(g, "lang:de", new RectangleF(cLang.X + 16f, cLang.Y + 38f, 114f, 34f), Lang.T("lang.de"), _settings.Language == "de", false, a, "de");
            DrawPill(g, "lang:en", new RectangleF(cLang.X + 138f, cLang.Y + 38f, 114f, 34f), Lang.T("lang.en"), _settings.Language == "en", false, a, "en");
            DrawPill(g, "btn:reload", new RectangleF(cLang.Right - 166f, cLang.Y + 38f, 150f, 34f), Lang.T("btn.reload"), false, false, a, null);

            Gfx.DrawCrispText(g, Lang.T("tip.dock"), _fSub, Color.FromArgb((int)(140 * a), 166, 174, 186), body.X + 2f, body.Bottom - 19f, _dpi);
        }

        private void DrawAppearanceTab(Graphics g, RectangleF body, float a)
        {
            float gap = 10f;
            float y = body.Y;

            // Card 1: Display Toggles (4 clean rows incl. Keep overlay visible)
            RectangleF c1 = new RectangleF(body.X, y, body.Width, 158f);
            LiquidGlass.DrawBentoCard(g, c1, 12f, a);
            DrawToggleRow(g, "tog:osd", c1.X + 16f, c1.Y + 4f, c1.Width - 32f,
                Lang.T("opt.osd"), Lang.T("opt.osd.sub"), _togOsd, a, 37f);
            DrawDivider(g, c1.X + 16f, c1.Y + 41f, c1.Width - 32f, a);
            DrawToggleRow(g, "tog:alwaysshow", c1.X + 16f, c1.Y + 42f, c1.Width - 32f,
                Lang.T("opt.alwaysshow"), Lang.T("opt.alwaysshow.sub"), _togAlwaysShow, a, 37f);
            DrawDivider(g, c1.X + 16f, c1.Y + 79f, c1.Width - 32f, a);
            DrawToggleRow(g, "tog:track", c1.X + 16f, c1.Y + 80f, c1.Width - 32f,
                Lang.T("opt.track"), Lang.T("opt.track.sub"), _togTrack, a, 37f);
            DrawDivider(g, c1.X + 16f, c1.Y + 117f, c1.Width - 32f, a);
            DrawToggleRow(g, "tog:trackpop", c1.X + 16f, c1.Y + 118f, c1.Width - 32f,
                Lang.T("opt.trackpop"), Lang.T("opt.trackpop.sub"), _togTrackPop, a, 37f);
            y = c1.Bottom + gap;

            // Card 1b: Playback Controls + Song Progress (3-way Off / Hover / Always)
            RectangleF cRev = new RectangleF(body.X, y, body.Width, 60f);
            LiquidGlass.DrawBentoCard(g, cRev, 12f, a);
            float halfW = (cRev.Width - 32f - 14f) * 0.5f;
            DrawRevealModeGroup(g, "ctrlmode:", cRev.X + 16f, cRev.Y + 9f, halfW, Lang.T("sec.osdcontrols"), _settings.PlaybackControlsMode, a);
            DrawRevealModeGroup(g, "progmode:", cRev.X + 16f + halfW + 14f, cRev.Y + 9f, halfW, Lang.T("sec.osdprogress"), _settings.SongProgressMode, a);
            y = cRev.Bottom + gap;

            // Card 2: 6 Icon Modes (3x2) + Color Mode + Swatches + Hue
            RectangleF c2 = new RectangleF(body.X, y, body.Width, 132f);
            LiquidGlass.DrawBentoCard(g, c2, 12f, a);

            float availW = c2.Width - 32f;
            float leftW = availW * 0.64f;
            float rightW = availW - leftW - 14f;

            DrawSectionTitle(g, Lang.T("sec.iconmode"), c2.X + 16f, c2.Y + 8f, a);
            OverlayIconMode[] modes = new OverlayIconMode[]
            {
                OverlayIconMode.AlbumCover, OverlayIconMode.SpotifyLogo, OverlayIconMode.VolumeKnob,
                OverlayIconMode.Vinyl, OverlayIconMode.Equalizer, OverlayIconMode.Waveform
            };
            string[] modeKeys = new string[]
            {
                "icon.cover.short", "icon.spotify.short", "icon.knob.short",
                "icon.vinyl.short", "icon.eq.short", "icon.wave.short"
            };
            float iw = (leftW - 12f) / 3f;
            for (int i = 0; i < modes.Length; i++)
            {
                int col = i % 3;
                int row = i / 3;
                RectangleF mr = new RectangleF(c2.X + 16f + col * (iw + 6f), c2.Y + 25f + row * 28f, iw, 24f);
                DrawPill(g, "iconmode:" + modes[i], mr, Lang.T(modeKeys[i]), _settings.IconMode == modes[i], false, a, modes[i]);
            }

            float cmX = c2.X + 16f + leftW + 14f;
            DrawSectionTitle(g, Lang.T("sec.colormode"), cmX, c2.Y + 8f, a);
            DrawPill(g, "colormode:cover", new RectangleF(cmX, c2.Y + 25f, rightW, 24f),
                Lang.T("color.cover.short"), _settings.UseCoverColor, false, a, true);
            DrawPill(g, "colormode:fixed", new RectangleF(cmX, c2.Y + 53f, rightW, 24f),
                Lang.T("color.fixed.short"), !_settings.UseCoverColor, false, a, false);

            if (_osd.HasCoverColor)
            {
                using (SolidBrush db = new SolidBrush(Gfx.A(_osd.CurrentCoverColor, a)))
                {
                    g.FillEllipse(db, cmX + 11f, c2.Y + 32.5f, 9f, 9f);
                }
            }

            // 8 clean matte swatches
            float swSize = 20f;
            float swSpace = (availW - swSize) / (AccentSwatches.Length - 1);
            for (int i = 0; i < AccentSwatches.Length; i++)
            {
                Color sw = AccentSwatches[i];
                RectangleF r = new RectangleF(c2.X + 16f + i * swSpace, c2.Y + 84f, swSize, swSize);
                string sid = "swatch:" + i;
                _hits.Add(new HitItem(sid, r, sw));
                bool sel = !_settings.UseCoverColor && ColorDist(sw, _settings.Accent) < 12;
                if (sel || _hoveredId == sid)
                {
                    using (Pen rp = new Pen(Color.FromArgb((int)((sel ? 235 : 120) * a), 255, 255, 255), sel ? 1.8f : 1.2f))
                    {
                        g.DrawEllipse(rp, Gfx.Inset(r, -2.5f));
                    }
                }
                LiquidGlass.DrawOrb(g, r, sw, _settings.UseCoverColor ? (a * 0.55f) : a);
            }

            // Clean slim hue bar
            _hueRect = new RectangleF(c2.X + 16f, c2.Y + 113f, availW, 8f);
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
            LiquidGlass.DrawThumb(g, new RectangleF(htx - 6.5f, _hueRect.Y - 2.5f, 13f, 13f), a);
            y = c2.Bottom + gap;

            // Card 3: Bottom split (Size + Auto-hide | Mini-Screen Pad)
            float bH = body.Bottom - y;
            float leftCardW = body.Width * 0.45f;
            float rightCardW = body.Width - leftCardW - gap;

            RectangleF cTune = new RectangleF(body.X, y, leftCardW, bH);
            LiquidGlass.DrawBentoCard(g, cTune, 12f, a);

            DrawSectionTitle(g, Lang.T("sec.size"), cTune.X + 16f, cTune.Y + 10f, a);
            DrawRightValue(g, _settings.OsdScalePercent + "%", cTune.Right - 16f, cTune.Y + 9f, a);
            _sizeRect = new RectangleF(cTune.X + 16f, cTune.Y + 30f, cTune.Width - 32f, 5f);
            DrawSlider(g, _sizeRect, (_settings.OsdScalePercent - 75f) / 75f, a);

            float hideAlpha = _settings.AlwaysShowOverlay ? (a * 0.42f) : a;
            DrawSectionTitle(g, Lang.T("sec.autohide"), cTune.X + 16f, cTune.Y + 49f, hideAlpha);
            string hideVal = _settings.AlwaysShowOverlay ? Lang.T("autohide.disabled") : ((_settings.AutoHideMs / 1000f).ToString("0.0") + " s");
            DrawRightValue(g, hideVal, cTune.Right - 16f, cTune.Y + 48f, hideAlpha);
            _hideRect = new RectangleF(cTune.X + 16f, cTune.Y + 69f, cTune.Width - 32f, 5f);
            DrawSlider(g, _hideRect, (_settings.AutoHideMs - 600f) / 4400f, hideAlpha);

            DrawSectionTitle(g, Lang.T("sec.sensitivity"), cTune.X + 16f, cTune.Y + 89f, a);
            DrawRightValue(g, _settings.AudioSensitivityPercent + "%", cTune.Right - 16f, cTune.Y + 88f, a);
            _sensRect = new RectangleF(cTune.X + 16f, cTune.Y + 110f, cTune.Width - 32f, 5f);
            DrawSlider(g, _sensRect, (_settings.AudioSensitivityPercent - 50f) / 250f, a);

            RectangleF cPos = new RectangleF(body.X + leftCardW + gap, y, rightCardW, bH);
            LiquidGlass.DrawBentoCard(g, cPos, 12f, a);

            _miniScreenRect = new RectangleF(cPos.X + 14f, cPos.Y + 10f, cPos.Width - 28f, Math.Max(46f, bH - 50f));
            using (GraphicsPath msp = Gfx.RoundRect(_miniScreenRect, 8f))
            using (SolidBrush msb = new SolidBrush(Color.FromArgb((int)(88 * a), 0, 0, 0)))
            using (Pen mspen = new Pen(Color.FromArgb((int)(34 * a), 255, 255, 255), 1f))
            {
                g.FillPath(msb, msp);
                g.DrawPath(mspen, msp);
            }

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
                bool hov = _hoveredId == sid;
                using (SolidBrush db = new SolidBrush(Color.FromArgb((int)((hov ? 235 : 80) * a), 255, 255, 255)))
                {
                    float rad = hov ? 3.8f : 2.3f;
                    g.FillEllipse(db, dx - rad, dy - rad, rad * 2f, rad * 2f);
                }
            }

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Point cp = _osd.CardPosition;
            Size cs = _osd.CardPixelSize;
            float px = Gfx.Clamp01((cp.X - wa.Left) / (float)Math.Max(1, wa.Width - cs.Width));
            float py = Gfx.Clamp01((cp.Y - wa.Top) / (float)Math.Max(1, wa.Height - cs.Height));
            float mpW = 34f, mpH = 11f;
            RectangleF miniPill = new RectangleF(
                _miniScreenRect.X + 8f + px * (_miniScreenRect.Width - mpW - 16f),
                _miniScreenRect.Y + 8f + py * (_miniScreenRect.Height - mpH - 16f),
                mpW, mpH);
            using (GraphicsPath mpp = Gfx.RoundRect(miniPill, 5.5f))
            using (SolidBrush mpb = new SolidBrush(Gfx.A(_accentShown, a)))
            {
                g.FillPath(mpb, mpp);
            }

            float btnY = _miniScreenRect.Bottom + 8f;
            float btnAvail = cPos.Width - 28f - 8f;
            float btnW = btnAvail * 0.49f;
            float rstW = btnAvail - btnW;
            DrawPill(g, "btn:reposition", new RectangleF(cPos.X + 14f, btnY, btnW, 24f), Lang.T("btn.move"), false, true, a, null);
            DrawPill(g, "btn:resetpos", new RectangleF(cPos.X + 14f + btnW + 8f, btnY, rstW, 24f), Lang.T("btn.reset"), false, false, a, null);
        }

        private void DrawRevealModeGroup(Graphics g, string idPrefix, float x, float y, float w, string title, OverlayRevealMode current, float a)
        {
            DrawSectionTitle(g, title, x, y, a);
            OverlayRevealMode[] vals = new OverlayRevealMode[] { OverlayRevealMode.Off, OverlayRevealMode.Hover, OverlayRevealMode.Always };
            string[] keys = new string[] { "reveal.off", "reveal.hover", "reveal.always" };
            float gap = 5f;
            float pw = (w - gap * 2f) / 3f;
            for (int i = 0; i < 3; i++)
            {
                RectangleF pr = new RectangleF(x + i * (pw + gap), y + 18f, pw, 24f);
                DrawPill(g, idPrefix + vals[i], pr, Lang.T(keys[i]), current == vals[i], false, a, vals[i]);
            }
        }

        private void DrawControlsTab(Graphics g, RectangleF body, float a)
        {
            // Top bar with Custom Presets mode toggle
            RectangleF modeBar = new RectangleF(body.X, body.Y, body.Width, 42f);
            LiquidGlass.DrawBentoCard(g, modeBar, 10f, a);
            _hits.Add(new HitItem("tog:custompresets", modeBar, null));
            Gfx.DrawCrispText(g, Lang.T("ctl.custompresets"), _fLabel, Color.FromArgb((int)(242 * a), 242, 244, 248), modeBar.X + 16f, modeBar.Y + 12f, _dpi);
            float lblW = Gfx.MeasureCrispWidth(g, Lang.T("ctl.custompresets"), _fLabel, _dpi);
            Gfx.DrawCrispText(g, Lang.T("ctl.custompresets.hint"), _fSub, Color.FromArgb((int)(148 * a), 166, 172, 184), modeBar.X + 28f + lblW, modeBar.Y + 14f, _dpi);
            RectangleF tr = new RectangleF(modeBar.Right - 54f, modeBar.Y + 10f, 40f, 22f);
            Color track = Gfx.Lerp(Color.FromArgb((int)(38 * a), 255, 255, 255), Gfx.A(_accentShown, a), _togCustomPresets);
            using (GraphicsPath tp = Gfx.RoundRect(tr, 11f))
            using (SolidBrush tb = new SolidBrush(track)) g.FillPath(tb, tp);
            float ks = 16f;
            float kx = tr.X + 3f + _togCustomPresets * (tr.Width - ks - 6f);
            LiquidGlass.DrawThumb(g, new RectangleF(kx, tr.Y + 3f, ks, ks), a);

            RectangleF listPane = new RectangleF(body.X, modeBar.Bottom + 10f, body.Width, body.Height - 52f - 42f);
            LiquidGlass.DrawBentoCard(g, listPane, 12f, a);

            float rowH = 44f;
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
                Color sc = _isRecordingUi ? _accentShown : Color.FromArgb(186, 192, 204);
                Gfx.DrawCrispText(g, status, _fSub, Gfx.A(sc, a), body.X + 2f, botY + 8f, _dpi);
            }

            DrawPill(g, "btn:resetctl", new RectangleF(body.Right - 180f, botY, 180f, 30f), Lang.T("ctl.reset"), false, false, a, null);
        }

        private void DrawNumberStepper(Graphics g, string targetId, RectangleF r, int value, bool accentActive, bool compact, float a)
        {
            float btnW = compact ? 22f : 32f;
            float gap = compact ? 3f : 6f;
            float valW = Math.Max(36f, r.Width - btnW * 2f - gap * 2f);
            RectangleF decR = new RectangleF(r.X, r.Y, btnW, r.Height);
            RectangleF valR = new RectangleF(decR.Right + gap, r.Y, valW, r.Height);
            RectangleF incR = new RectangleF(valR.Right + gap, r.Y, btnW, r.Height);

            bool editing = (_editingNumId == targetId);
            DrawPill(g, "numdec:" + targetId, decR, "−", false, false, a, null);

            _hits.Add(new HitItem("numedit:" + targetId, valR, targetId));
            bool valHov = (_hoveredId == "numedit:" + targetId);
            Color bg = editing
                ? Color.FromArgb((int)(42 * a), _accentShown.R, _accentShown.G, _accentShown.B)
                : (accentActive
                    ? Color.FromArgb((int)(28 * a), _accentShown.R, _accentShown.G, _accentShown.B)
                    : Color.FromArgb((int)((valHov ? 32 : 16) * a), 255, 255, 255));
            Color border = editing
                ? Gfx.WithA(_accentShown, (int)(220 * a))
                : (accentActive
                    ? Gfx.WithA(_accentShown, (int)(120 * a))
                    : Color.FromArgb((int)((valHov ? 58 : 28) * a), 255, 255, 255));

            using (GraphicsPath vp = Gfx.RoundRect(valR, 7f))
            using (SolidBrush vb = new SolidBrush(bg))
            using (Pen vpen = new Pen(border, editing ? 1.25f : 1f))
            {
                g.FillPath(vb, vp);
                g.DrawPath(vpen, vp);
            }

            string text = editing ? ((string.IsNullOrEmpty(_editingNumBuf) ? "" : _editingNumBuf) + "|") : (value + "%");
            using (StringFormat sf = CenterFormat())
            {
                Gfx.DrawCrispText(g, text, compact ? _fChip : _fPill, Color.FromArgb((int)(244 * a), 244, 246, 250), valR, _dpi, sf);
            }

            DrawPill(g, "numinc:" + targetId, incR, "+", false, false, a, null);
        }

        private void DrawControlRow(Graphics g, RectangleF listPane, ActionKind action, float y, float h, bool divider, float a)
        {
            int presetIdx = AppSettings.PresetIndex(action);
            bool customPreset = (presetIdx >= 0 && _settings.CustomPresetsEnabled);

            if (customPreset)
            {
                Gfx.DrawCrispText(g, Lang.F("ctl.preset.custom", presetIdx + 1), _fLabel, Color.FromArgb((int)(238 * a), 240, 244), listPane.X + 16f, y + 13f, _dpi);
                RectangleF stepR = new RectangleF(listPane.X + 90f, y + 8f, 104f, 28f);
                if (stepR.Bottom > listPane.Y && stepR.Y < listPane.Bottom)
                {
                    DrawNumberStepper(g, "preset:" + presetIdx, stepR, _settings.GetPresetPercent(action), true, true, a);
                }
            }
            else
            {
                Gfx.DrawCrispText(g, Lang.ActionName(action), _fLabel, Color.FromArgb((int)(238 * a), 240, 244), listPane.X + 16f, y + 13f, _dpi);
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
                DrawKeycap(g, addRect, recAdd ? Lang.T("ctl.press") : "+", recAdd, _hoveredId == addId, a, false, false);
                rightX = addRect.X - 6f;
            }

            float minChipLeft = listPane.X + (customPreset ? 204f : 116f);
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
                DrawKeycap(g, chipRect, txt, recThis, _hoveredId == editId, a, !recThis, _hoveredId == delId);
                rightX = chipRect.X - 6f;
            }

            if (divider) DrawDivider(g, listPane.X + 14f, y + h - 0.5f, listPane.Width - 28f, a);
        }

        private void DrawKeycap(Graphics g, RectangleF r, string text, bool recording, bool hovered, float a, bool showClose, bool closeHovered)
        {
            // Tactile physical keycap look (subtle raised surface + 1px bottom lip, zero neon glow)
            Color bg = recording
                ? Gfx.WithA(_accentShown, (int)(55 * a))
                : Color.FromArgb((int)((hovered ? 38 : 22) * a), 255, 255, 255);
            Color border = recording
                ? Gfx.WithA(_accentShown, (int)(220 * a))
                : Color.FromArgb((int)((hovered ? 68 : 34) * a), 255, 255, 255);

            // Subtle 1px bottom keycap thickness shadow
            if (!recording)
            {
                using (GraphicsPath lip = Gfx.RoundRect(new RectangleF(r.X, r.Y + 1.5f, r.Width, r.Height), 6f))
                using (SolidBrush lb = new SolidBrush(Color.FromArgb((int)(85 * a), 0, 0, 0)))
                {
                    g.FillPath(lb, lip);
                }
            }

            using (GraphicsPath p = Gfx.RoundRect(r, 6f))
            using (SolidBrush bb = new SolidBrush(bg))
            using (Pen bp = new Pen(border, recording ? 1.3f : 1f))
            {
                g.FillPath(bb, p);
                g.DrawPath(bp, p);
            }

            RectangleF textRect = showClose ? new RectangleF(r.X + 9f, r.Y, r.Width - 25f, r.Height) : r;
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap;
                sf.Alignment = showClose ? StringAlignment.Near : StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                Gfx.DrawCrispText(g, text, _fChip, Color.FromArgb((int)(242 * a), 240, 242, 246), textRect, _dpi, sf);
            }

            if (showClose)
            {
                float cx = r.Right - 10.5f;
                float cy = r.Y + r.Height * 0.5f;
                Color xc = closeHovered ? Color.FromArgb((int)(255 * a), 240, 100, 100) : Color.FromArgb((int)(135 * a), 188, 194, 206);
                using (Pen xp = new Pen(xc, 1.3f))
                {
                    xp.StartCap = LineCap.Round;
                    xp.EndCap = LineCap.Round;
                    g.DrawLine(xp, cx - 2.6f, cy - 2.6f, cx + 2.6f, cy + 2.6f);
                    g.DrawLine(xp, cx + 2.6f, cy - 2.6f, cx - 2.6f, cy + 2.6f);
                }
            }
        }

        private void DrawSectionTitle(Graphics g, string text, float x, float y, float a)
        {
            Gfx.DrawCrispText(g, text, _fSection, Color.FromArgb((int)(246 * a), 236, 240, 248), x, y, _dpi);
        }

        private void DrawRightValue(Graphics g, string text, float rightX, float y, float a)
        {
            float w = Gfx.MeasureCrispWidth(g, text, _fPill, _dpi);
            Gfx.DrawCrispText(g, text, _fPill, Color.FromArgb((int)(235 * a), 232, 236, 242), rightX - w, y, _dpi);
        }

        private static void DrawDivider(Graphics g, float x, float y, float w, float a)
        {
            using (Pen p = new Pen(Color.FromArgb((int)(16 * a), 255, 255, 255), 1f))
            {
                g.DrawLine(p, x, y, x + w, y);
            }
        }

        private void DrawPill(Graphics g, string id, RectangleF r, string text, bool selected, bool primary, float a, object tag)
        {
            _hits.Add(new HitItem(id, r, tag));
            bool hovered = _hoveredId == id;

            Color fill, border, textCol;
            if (primary)
            {
                Color baseC = hovered ? Gfx.Lighten(_accentShown, 0.12f) : _accentShown;
                fill = Gfx.A(baseC, a);
                border = Color.Transparent;
                textCol = Gfx.A(Gfx.ContrastText(baseC), a);
            }
            else if (selected)
            {
                // Crisp, refined matte neutral-white selected pill (zero neon glow!)
                Color selBg = hovered ? Color.FromArgb(252, 252, 253) : Color.FromArgb(238, 240, 244);
                fill = Gfx.A(selBg, a);
                border = Color.Transparent;
                textCol = Color.FromArgb((int)(255 * a), 18, 20, 24);
            }
            else
            {
                fill = Color.FromArgb((int)((hovered ? 34 : 18) * a), 255, 255, 255);
                border = Color.FromArgb((int)((hovered ? 52 : 24) * a), 255, 255, 255);
                textCol = Color.FromArgb((int)(232 * a), 228, 232, 238);
            }

            using (GraphicsPath p = Gfx.RoundRect(r, 7f))
            using (SolidBrush fb = new SolidBrush(fill))
            {
                g.FillPath(fb, p);
                if (border.A > 0)
                {
                    using (Pen bp = new Pen(border, 1f)) g.DrawPath(bp, p);
                }
            }

            using (StringFormat sf = CenterFormat())
            {
                Gfx.DrawCrispText(g, text, _fPill, textCol, r, _dpi, sf);
            }
        }

        private void DrawToggleRow(Graphics g, string id, float x, float y, float w, string title, string sub, float animPos, float a, float rowH = 34f)
        {
            _hits.Add(new HitItem(id, new RectangleF(x, y, w, rowH), null));

            float textTop = y + (rowH - 32f) * 0.5f;
            Gfx.DrawCrispText(g, title, _fLabel, Color.FromArgb((int)(242 * a), 242, 244, 248), x, textTop, _dpi);
            Gfx.DrawCrispText(g, sub, _fSub, Color.FromArgb((int)(164 * a), 174, 182, 196), x, textTop + 17f, _dpi);

            RectangleF tr = new RectangleF(x + w - 40f, y + (rowH - 22f) * 0.5f, 40f, 22f);
            Color track = Gfx.Lerp(Color.FromArgb((int)(38 * a), 255, 255, 255), Gfx.A(_accentShown, a), animPos);
            using (GraphicsPath tp = Gfx.RoundRect(tr, 11f))
            using (SolidBrush tb = new SolidBrush(track))
            {
                g.FillPath(tb, tp);
            }

            float ks = 16f;
            float kx = tr.X + 3f + animPos * (tr.Width - ks - 6f);
            LiquidGlass.DrawThumb(g, new RectangleF(kx, tr.Y + 3f, ks, ks), a);
        }

        private void DrawSlider(Graphics g, RectangleF r, float t, float a)
        {
            t = Gfx.Clamp01(t);
            using (GraphicsPath tp = Gfx.RoundRect(r, r.Height * 0.5f))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(42 * a), 255, 255, 255)))
            {
                g.FillPath(tb, tp);
            }

            float fw = Math.Max(r.Height, r.Width * t);
            RectangleF fill = new RectangleF(r.X, r.Y, fw, r.Height);
            using (GraphicsPath fp = Gfx.RoundRect(fill, r.Height * 0.5f))
            using (SolidBrush fb = new SolidBrush(Gfx.A(_accentShown, a)))
            {
                g.FillPath(fb, fp);
            }

            float kx = r.X + r.Width * t;
            LiquidGlass.DrawThumb(g, new RectangleF(kx - 7f, r.Y + r.Height * 0.5f - 7f, 14f, 14f), a);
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
                _surface.Dispose();
                if (_shadowCache != null) _shadowCache.Dispose();
                if (_miniCover != null) _miniCover.Dispose();
                _fBrand.Dispose();
                _fPageTitle.Dispose();
                _fPageSub.Dispose();
                _fBadge.Dispose();
                _fNav.Dispose();
                _fSection.Dispose();
                _fLabel.Dispose();
                _fSub.Dispose();
                _fPill.Dispose();
                _fChip.Dispose();
                _fMiniTitle.Dispose();
                _fMiniSub.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
