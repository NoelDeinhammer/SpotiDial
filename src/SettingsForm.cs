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
    public sealed class SettingsForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;

        private const float WinW = 524f;
        private const float WinH = 650f;
        private new const float Margin = 26f;
        private const float Radius = 26f;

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
        private readonly Action _onChanged;
        private readonly float _dpi;

        private readonly Timer _timer;
        private readonly Stopwatch _clock;
        private readonly BackdropCapture _backdrop;
        private readonly LayeredSurface _surface;
        private Bitmap _glassCache;
        private bool _glassDirty = true;
        private bool _liveCapture;
        private double _lastTickMs;

        private int _winX;
        private int _winY;
        private bool _draggingWin;
        private Point _dragStartMouse;
        private Point _dragStartWin;

        // Smooth animation state
        private float _openAnim;
        private bool _closing;
        private int _activeTab;
        private float _tabIndicator;
        private float _tabFade = 1f;
        private Color _accentShown;
        private Color _accentCached;
        private float _lightAngle = -135f;

        private float _togWheel;
        private float _togStartup;
        private float _togOsd;
        private float _togTrack;
        private float _togTrackPop;

        // Sliders & mini-screen
        private string _activeDrag;
        private RectangleF _hueRect;
        private RectangleF _sizeRect;
        private RectangleF _hideRect;
        private RectangleF _miniScreenRect;
        private float _currentHue = 141f;

        // Controls tab scroll & recording
        private float _scrollY;
        private float _scrollTarget;
        private float _maxScroll;
        private bool _isRecordingUi;
        private ActionKind _recAction;
        private KeyBinding _recReplaceTarget;
        private string _statusMessage;
        private double _statusUntilMs;

        // Hit testing
        private readonly List<HitItem> _hits = new List<HitItem>();
        private string _hoveredId;
        private RectangleF _closeRect;

        // Cached fonts
        private readonly Font _fTitle;
        private readonly Font _fTag;
        private readonly Font _fTab;
        private readonly Font _fSection;
        private readonly Font _fLabel;
        private readonly Font _fSub;
        private readonly Font _fPill;
        private readonly Font _fChip;

        public SettingsForm(AppSettings settings, InputEngine input, VolumeOsdForm osd, Action onChanged, float dpiScale)
        {
            _settings = settings;
            _input = input;
            _osd = osd;
            _onChanged = onChanged;
            _dpi = dpiScale <= 0f ? 1f : dpiScale;

            Text = "Spotify Volume Knob";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            Size = new Size(CanvasPixelW, CanvasPixelH);

            _clock = Stopwatch.StartNew();
            _backdrop = new BackdropCapture(52, 1.30f, 0.0f);
            _surface = new LayeredSurface();
            _accentShown = settings.Accent;
            _accentCached = settings.Accent;
            _currentHue = RgbToHue(settings.Accent);

            _togWheel = settings.MouseWheelEnabled ? 1f : 0f;
            _togStartup = AppSettings.IsStartupEnabled() ? 1f : 0f;
            _togOsd = settings.ShowOsd ? 1f : 0f;
            _togTrack = settings.ShowTrackInfo ? 1f : 0f;
            _togTrackPop = settings.ShowOnTrackChange ? 1f : 0f;

            _fTitle = Gfx.PxFont("Segoe UI Semibold", 16f, FontStyle.Regular);
            _fTag = Gfx.PxFont("Segoe UI Semibold", 10f, FontStyle.Regular);
            _fTab = Gfx.PxFont("Segoe UI Semibold", 12.5f, FontStyle.Regular);
            _fSection = Gfx.PxFont("Segoe UI Semibold", 10.5f, FontStyle.Regular);
            _fLabel = Gfx.PxFont("Segoe UI Semibold", 13f, FontStyle.Regular);
            _fSub = Gfx.PxFont("Segoe UI", 11f, FontStyle.Regular);
            _fPill = Gfx.PxFont("Segoe UI Semibold", 11.5f, FontStyle.Regular);
            _fChip = Gfx.PxFont("Segoe UI Semibold", 11f, FontStyle.Regular);

            _closeRect = new RectangleF(Margin + WinW - 44f, Margin + 16f, 28f, 28f);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            _winX = wa.Left + (wa.Width - (int)Math.Round(WinW * _dpi)) / 2;
            _winY = wa.Top + (wa.Height - (int)Math.Round(WinH * _dpi)) / 2;

            _input.RecordingFinished += OnRecordingFinished;

            _timer = new Timer();
            _timer.Interval = 16;
            _timer.Tick += OnTick;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _liveCapture = Native.TryExcludeFromCapture(Handle);
        }

        private int CanvasPixelW { get { return (int)Math.Ceiling((WinW + Margin * 2f) * _dpi); } }
        private int CanvasPixelH { get { return (int)Math.Ceiling((WinH + Margin * 2f + 8f) * _dpi); } }

        private Rectangle WindowCardScreenRect()
        {
            return new Rectangle(_winX, _winY, (int)Math.Round(WinW * _dpi), (int)Math.Round(WinH * _dpi));
        }

        public void ShowAnimated()
        {
            _closing = false;
            _openAnim = 0f;
            SyncFromSettings();

            _backdrop.Capture(WindowCardScreenRect());
            _glassDirty = true;

            if (!Visible) Show();
            Activate();
            BringToFront();

            StartLoop();
            RenderLayered();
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
                RenderLayered();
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
            if (!_timer.Enabled)
            {
                _lastTickMs = _clock.Elapsed.TotalMilliseconds;
                _timer.Start();
            }
        }

        #region Animation loop (demand-driven: 0% CPU when idle!)

        private void OnTick(object sender, EventArgs e)
        {
            if (_draggingWin) return;

            double now = _clock.Elapsed.TotalMilliseconds;
            float dt = (float)Math.Min(0.05, Math.Max(0.001, (now - _lastTickMs) / 1000.0));
            _lastTickMs = now;

            bool stillAnimating = false;

            if (_closing)
            {
                _openAnim = Math.Max(0f, _openAnim - dt * 5.8f);
                stillAnimating = true;
                if (_openAnim <= 0.01f)
                {
                    _openAnim = 0f;
                    _closing = false;
                    _timer.Stop();
                    Hide();
                    return;
                }
            }
            else if (_openAnim < 1f)
            {
                _openAnim = Math.Min(1f, _openAnim + dt * 5.2f);
                if (_openAnim < 1f) stillAnimating = true;
            }

            if (Math.Abs(_tabIndicator - _activeTab) > 0.002f)
            {
                _tabIndicator = Gfx.Approach(_tabIndicator, _activeTab, dt, 15f);
                stillAnimating = true;
            }
            else _tabIndicator = _activeTab;

            if (_tabFade < 0.999f)
            {
                _tabFade = Gfx.Approach(_tabFade, 1f, dt, 12f);
                stillAnimating = true;
            }
            else _tabFade = 1f;

            float targetWheel = _settings.MouseWheelEnabled ? 1f : 0f;
            float targetStartup = AppSettings.IsStartupEnabled() ? 1f : 0f;
            float targetOsd = _settings.ShowOsd ? 1f : 0f;
            float targetTrack = _settings.ShowTrackInfo ? 1f : 0f;
            float targetTrackPop = _settings.ShowOnTrackChange ? 1f : 0f;

            if (Math.Abs(_togWheel - targetWheel) > 0.002f) { _togWheel = Gfx.Approach(_togWheel, targetWheel, dt, 18f); stillAnimating = true; } else _togWheel = targetWheel;
            if (Math.Abs(_togStartup - targetStartup) > 0.002f) { _togStartup = Gfx.Approach(_togStartup, targetStartup, dt, 18f); stillAnimating = true; } else _togStartup = targetStartup;
            if (Math.Abs(_togOsd - targetOsd) > 0.002f) { _togOsd = Gfx.Approach(_togOsd, targetOsd, dt, 18f); stillAnimating = true; } else _togOsd = targetOsd;
            if (Math.Abs(_togTrack - targetTrack) > 0.002f) { _togTrack = Gfx.Approach(_togTrack, targetTrack, dt, 18f); stillAnimating = true; } else _togTrack = targetTrack;
            if (Math.Abs(_togTrackPop - targetTrackPop) > 0.002f) { _togTrackPop = Gfx.Approach(_togTrackPop, targetTrackPop, dt, 18f); stillAnimating = true; } else _togTrackPop = targetTrackPop;

            if (Math.Abs(_scrollY - _scrollTarget) > 0.2f)
            {
                _scrollY = Gfx.Approach(_scrollY, _scrollTarget, dt, 18f);
                stillAnimating = true;
            }
            else _scrollY = _scrollTarget;

            if (ColorDist(_accentShown, _settings.Accent) > 2)
            {
                _accentShown = Gfx.Lerp(_accentShown, _settings.Accent, 1f - (float)Math.Exp(-dt * 14f));
                if (ColorDist(_accentShown, _accentCached) > 6) _glassDirty = true;
                stillAnimating = true;
            }
            else if (_accentShown != _settings.Accent)
            {
                _accentShown = _settings.Accent;
                _glassDirty = true;
            }

            // Status toast expiration or recording pulse
            if (_isRecordingUi) stillAnimating = true;
            else if (_statusUntilMs > 0)
            {
                if (now >= _statusUntilMs) { _statusUntilMs = 0; _statusMessage = null; }
                else stillAnimating = true;
            }

            RenderLayered();

            if (!stillAnimating)
            {
                _timer.Stop();
            }
        }

        private static int ColorDist(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        }

        #endregion

        #region Mouse & Wheel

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
            if (_activeTab == 2 && _maxScroll > 0f)
            {
                _scrollTarget -= e.Delta * 0.38f;
                if (_scrollTarget < 0f) _scrollTarget = 0f;
                if (_scrollTarget > _maxScroll) _scrollTarget = _maxScroll;
                StartLoop();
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
                RenderLayered();
                return;
            }

            PointF pt = ToLogical(e.Location);

            if (_closeRect.Contains(pt))
            {
                CloseAnimated();
                return;
            }

            if (_activeTab == 1)
            {
                if (Gfx.Inset(_hueRect, -6f).Contains(pt))
                {
                    _activeDrag = "hue";
                    Capture = true;
                    UpdateSliderFromPoint("hue", pt);
                    return;
                }
                if (Gfx.Inset(_sizeRect, -6f).Contains(pt))
                {
                    _activeDrag = "size";
                    Capture = true;
                    UpdateSliderFromPoint("size", pt);
                    return;
                }
                if (Gfx.Inset(_hideRect, -6f).Contains(pt))
                {
                    _activeDrag = "hide";
                    Capture = true;
                    UpdateSliderFromPoint("hide", pt);
                    return;
                }
                if (_miniScreenRect.Contains(pt))
                {
                    // Check if user clicked one of the 6 snap dots inside the mini screen first
                    HitItem snapHit = HitTest(pt);
                    if (snapHit != null && snapHit.Id.StartsWith("snap:"))
                    {
                        HandleClick(snapHit);
                        return;
                    }
                    _activeDrag = "miniscreen";
                    Capture = true;
                    UpdateMiniScreenFromPoint(pt, false);
                    return;
                }
            }

            HitItem hit = HitTest(pt);
            if (hit != null)
            {
                HandleClick(hit);
                return;
            }

            RectangleF header = new RectangleF(Margin, Margin, WinW, 64f);
            if (header.Contains(pt))
            {
                _draggingWin = true;
                _dragStartMouse = Control.MousePosition;
                _dragStartWin = new Point(_winX, _winY);
                Capture = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            PointF pt = ToLogical(e.Location);

            if (_draggingWin)
            {
                // GPU-accelerated zero-CPU window move (144Hz buttery smooth!)
                Point cur = Control.MousePosition;
                _winX = _dragStartWin.X + (cur.X - _dragStartMouse.X);
                _winY = _dragStartWin.Y + (cur.Y - _dragStartMouse.Y);
                int m = (int)Math.Round(Margin * _dpi);
                Native.MoveWindowFast(Handle, new Point(_winX - m, _winY - m));
                return;
            }

            if (_activeDrag != null)
            {
                if (_activeDrag == "miniscreen") UpdateMiniScreenFromPoint(pt, false);
                else UpdateSliderFromPoint(_activeDrag, pt);
                return;
            }

            // Subtle specular rim angle tracking on hover (cheap redraw only when hover changes!)
            float lx = Gfx.Clamp01((pt.X - Margin) / WinW);
            float ly = Gfx.Clamp01((pt.Y - Margin) / WinH);
            float nextAngle = (float)(Math.Atan2(0.5f - ly, 0.5f - lx) * 180.0 / Math.PI);

            HitItem hit = HitTest(pt);
            string newHover = _closeRect.Contains(pt) ? "close" : (hit != null ? hit.Id : null);
            bool hoverChanged = newHover != _hoveredId;

            if (hoverChanged)
            {
                _hoveredId = newHover;
                Cursor = (newHover != null) ? Cursors.Hand : Cursors.Default;
                _lightAngle = nextAngle;
                if (!_timer.Enabled) RenderLayered();
            }
            else if (Math.Abs(nextAngle - _lightAngle) > 12f && !_timer.Enabled)
            {
                _lightAngle = nextAngle;
                RenderLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_draggingWin)
            {
                _draggingWin = false;
                Capture = false;

                // Grab one crisp fresh backdrop at the new position!
                if (_liveCapture)
                {
                    _backdrop.Capture(WindowCardScreenRect());
                }
                else
                {
                    int m = (int)Math.Round(Margin * _dpi);
                    _surface.Present(Handle, new Point(_winX - m, _winY - m), 0);
                    _backdrop.Capture(WindowCardScreenRect());
                }
                _glassDirty = true;
                StartLoop();
                RenderLayered();
            }

            if (_activeDrag != null)
            {
                string finished = _activeDrag;
                _activeDrag = null;
                Capture = false;
                _settings.Save();
                if (finished == "miniscreen" || finished == "size")
                {
                    _osd.ShowPreview();
                }
                else if (finished == "hue")
                {
                    _glassDirty = true;
                    RenderLayered();
                }
            }
        }

        private void UpdateSliderFromPoint(string which, PointF pt)
        {
            if (which == "hue")
            {
                float t = Gfx.Clamp01((pt.X - _hueRect.X) / Math.Max(1f, _hueRect.Width));
                _currentHue = t * 360f;
                _settings.Accent = Gfx.FromHsv(_currentHue, 0.78f, 0.94f);
                _accentShown = _settings.Accent;
                NotifyChanged();
                RenderLayered();
            }
            else if (which == "size")
            {
                float t = Gfx.Clamp01((pt.X - _sizeRect.X) / Math.Max(1f, _sizeRect.Width));
                int pct = (int)Math.Round((75f + t * 75f) / 5f) * 5;
                if (pct != _settings.OsdScalePercent)
                {
                    _settings.OsdScalePercent = pct;
                    NotifyChanged();
                    RenderLayered();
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
                    RenderLayered();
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
            RenderLayered();
        }

        private void HandleClick(HitItem hit)
        {
            string id = hit.Id;

            if (id.StartsWith("tab:"))
            {
                int idx = (int)hit.Tag;
                if (idx != _activeTab)
                {
                    _activeTab = idx;
                    _tabFade = 0f;
                    StartLoop();
                }
                return;
            }

            if (id.StartsWith("hold:"))
            {
                _settings.MainHold = (HoldKind)hit.Tag;
                _settings.Save();
                NotifyChanged();
                RenderLayered();
                return;
            }

            if (id.StartsWith("step:"))
            {
                _settings.StepPercent = (int)hit.Tag;
                _settings.Save();
                NotifyChanged();
                RenderLayered();
                return;
            }

            if (id == "tog:wheel")
            {
                _settings.MouseWheelEnabled = !_settings.MouseWheelEnabled;
                _settings.Save();
                NotifyChanged();
                StartLoop();
                return;
            }

            if (id == "tog:startup")
            {
                AppSettings.SetStartupEnabled(!AppSettings.IsStartupEnabled());
                NotifyChanged();
                StartLoop();
                return;
            }

            if (id == "tog:osd")
            {
                _settings.ShowOsd = !_settings.ShowOsd;
                _settings.Save();
                NotifyChanged();
                StartLoop();
                return;
            }

            if (id == "tog:track")
            {
                _settings.ShowTrackInfo = !_settings.ShowTrackInfo;
                _settings.Save();
                NotifyChanged();
                StartLoop();
                _osd.ShowPreview();
                return;
            }

            if (id == "tog:trackpop")
            {
                _settings.ShowOnTrackChange = !_settings.ShowOnTrackChange;
                _settings.Save();
                NotifyChanged();
                StartLoop();
                return;
            }

            if (id.StartsWith("lang:"))
            {
                _settings.Language = (string)hit.Tag;
                Lang.Current = _settings.Language;
                _settings.Save();
                NotifyChanged();
                RenderLayered();
                return;
            }

            if (id.StartsWith("swatch:"))
            {
                _settings.Accent = (Color)hit.Tag;
                _currentHue = RgbToHue(_settings.Accent);
                _settings.Save();
                NotifyChanged();
                StartLoop();
                _osd.ShowPreview();
                return;
            }

            if (id == "btn:reposition") { _osd.EnterMoveMode(); return; }
            if (id == "btn:preview") { _osd.ShowPreview(); return; }

            if (id == "btn:resetpos")
            {
                _settings.HasCustomPosition = false;
                _settings.CardX = 0;
                _settings.CardY = 0;
                _settings.Save();
                _osd.ResetToDefaultPosition(true);
                RenderLayered();
                return;
            }

            if (id.StartsWith("snap:"))
            {
                OsdSnapPreset preset = (OsdSnapPreset)hit.Tag;
                Point pt = _osd.ComputePresetPosition(preset);
                Point clamped = _osd.SetCardPosition(pt.X, pt.Y, true);
                _settings.HasCustomPosition = true;
                _settings.CardX = clamped.X;
                _settings.CardY = clamped.Y;
                _settings.Save();
                RenderLayered();
                return;
            }

            if (id.StartsWith("chip:del:"))
            {
                _settings.Bindings.Remove((KeyBinding)hit.Tag);
                _settings.Save();
                NotifyChanged();
                RenderLayered();
                return;
            }

            if (id.StartsWith("chip:edit:"))
            {
                KeyBinding b = (KeyBinding)hit.Tag;
                BeginRecording(b.Action, b);
                return;
            }

            if (id.StartsWith("chip:add:"))
            {
                BeginRecording((ActionKind)hit.Tag, null);
                return;
            }

            if (id == "btn:resetctl")
            {
                _settings.Bindings = Bindings.CreateDefaults();
                _settings.Save();
                NotifyChanged();
                ShowStatus(Lang.T("ctl.restored"));
                StartLoop();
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
            if (captured == null)
            {
                ShowStatus(null);
                RenderLayered();
                return;
            }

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
            else
            {
                _settings.Bindings.Add(created);
            }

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

        #region Rendering (cached static glass + lightweight dynamic foreground)

        private void RebuildGlassCache()
        {
            int w = CanvasPixelW;
            int h = CanvasPixelH;
            if (_glassCache == null || _glassCache.Width != w || _glassCache.Height != h)
            {
                if (_glassCache != null) _glassCache.Dispose();
                _glassCache = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            }

            using (Graphics g = Graphics.FromImage(_glassCache))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.ScaleTransform(_dpi, _dpi);

                RectangleF card = new RectangleF(Margin, Margin, WinW, WinH);
                Gfx.DrawShadowOutside(g, card, Radius, 1.05f);
                LiquidGlass.DrawGlassBase(g, card, Radius, _backdrop, Color.FromArgb(152, 12, 14, 22), _accentShown, 52, true);
            }

            _accentCached = _accentShown;
            _glassDirty = false;
        }

        private void RenderLayered()
        {
            if (!IsHandleCreated || _openAnim <= 0.005f) return;

            if (_glassDirty || _glassCache == null)
            {
                RebuildGlassCache();
            }

            _hits.Clear();
            Bitmap bmp = _surface.BeginDraw(CanvasPixelW, CanvasPixelH);

            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;

                // Fast 1-blit cached glass layer (shadow + blur + refraction + ambient glow!)
                g.DrawImageUnscaled(_glassCache, 0, 0);

                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.ScaleTransform(_dpi, _dpi);

                RectangleF card = new RectangleF(Margin, Margin, WinW, WinH);
                DrawForeground(g, card);
            }

            int m = (int)Math.Round(Margin * _dpi);
            float eased = Gfx.EaseOutCubic(_openAnim);
            int slideY = (int)Math.Round((1f - eased) * 10f * _dpi);
            byte alpha = (byte)Gfx.Clamp((int)Math.Round(eased * 255f), 0, 255);
            _surface.Present(Handle, new Point(_winX - m, _winY - m + slideY), alpha);
        }

        private void DrawForeground(Graphics g, RectangleF card)
        {
            LiquidGlass.DrawGlassRim(g, card, Radius, _lightAngle, 1f);

            // Header: orb icon + measured title + portable tag (never overlaps!) + close button
            RectangleF orb = new RectangleF(card.X + 20f, card.Y + 16f, 32f, 32f);
            LiquidGlass.DrawOrb(g, orb, _accentShown, 1f);
            DrawMiniWaves(g, orb, Gfx.ContrastText(_accentShown));

            string title = Lang.T("app.title");
            DrawShadowText(g, title, _fTitle, Color.FromArgb(250, 250, 254), card.X + 62f, card.Y + 20f);
            SizeF titleSz = g.MeasureString(title, _fTitle);

            RectangleF tagRect = new RectangleF(card.X + 66f + titleSz.Width, card.Y + 22f, 60f, 19f);
            using (GraphicsPath tp = Gfx.RoundRect(tagRect, 9.5f))
            using (SolidBrush tb = new SolidBrush(Gfx.WithA(_accentShown, 42)))
            using (Pen tpen = new Pen(Gfx.WithA(_accentShown, 140), 1f))
            using (SolidBrush tt = new SolidBrush(Gfx.Lighten(_accentShown, 0.25f)))
            using (StringFormat sf = CenterFormat())
            {
                g.FillPath(tb, tp);
                g.DrawPath(tpen, tp);
                g.DrawString(Lang.T("tag.portable"), _fTag, tt, tagRect, sf);
            }

            // Close button
            bool closeHover = _hoveredId == "close";
            using (GraphicsPath cp = Gfx.RoundRect(_closeRect, 14f))
            using (SolidBrush cb = new SolidBrush(Color.FromArgb(closeHover ? 60 : 22, 255, 255, 255)))
            {
                g.FillPath(cb, cp);
            }
            using (Pen xp = new Pen(closeHover ? Color.White : Color.FromArgb(190, 200, 215), 1.6f))
            {
                xp.StartCap = LineCap.Round;
                xp.EndCap = LineCap.Round;
                float cx = _closeRect.X + _closeRect.Width / 2f;
                float cy = _closeRect.Y + _closeRect.Height / 2f;
                g.DrawLine(xp, cx - 4.5f, cy - 4.5f, cx + 4.5f, cy + 4.5f);
                g.DrawLine(xp, cx + 4.5f, cy - 4.5f, cx - 4.5f, cy + 4.5f);
            }

            // Animated Segmented Tab Bar
            RectangleF tabBar = new RectangleF(card.X + 20f, card.Y + 62f, card.Width - 40f, 36f);
            using (GraphicsPath tbp = Gfx.RoundRect(tabBar, 18f))
            using (SolidBrush tbb = new SolidBrush(Color.FromArgb(65, 0, 0, 0)))
            using (Pen tbpen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f))
            {
                g.FillPath(tbb, tbp);
                g.DrawPath(tbpen, tbp);
            }

            float segW = (tabBar.Width - 6f) / 3f;
            RectangleF indRect = new RectangleF(tabBar.X + 3f + _tabIndicator * segW, tabBar.Y + 3f, segW, tabBar.Height - 6f);
            using (GraphicsPath ip = Gfx.RoundRect(indRect, 15f))
            using (LinearGradientBrush ib = new LinearGradientBrush(Gfx.Inset(indRect, -1f),
                Gfx.WithA(_accentShown, 200), Gfx.WithA(Gfx.Darken(_accentShown, 0.16f), 200), 90f))
            using (Pen ipen = new Pen(Color.FromArgb(120, 255, 255, 255), 1f))
            {
                g.FillPath(ib, ip);
                g.DrawPath(ipen, ip);
            }

            string[] tabLabels = new string[] { Lang.T("tab.general"), Lang.T("tab.appearance"), Lang.T("tab.controls") };
            for (int i = 0; i < 3; i++)
            {
                RectangleF sr = new RectangleF(tabBar.X + 3f + i * segW, tabBar.Y + 3f, segW, tabBar.Height - 6f);
                _hits.Add(new HitItem("tab:" + i, sr, i));
                float activeBlend = Gfx.Clamp01(1f - Math.Abs(_tabIndicator - i));
                Color tc = Gfx.Lerp(Color.FromArgb(205, 210, 222), Gfx.ContrastText(_accentShown), activeBlend);
                using (SolidBrush tb = new SolidBrush(tc))
                using (StringFormat sf = CenterFormat())
                {
                    g.DrawString(tabLabels[i], _fTab, tb, sr, sf);
                }
            }

            RectangleF body = new RectangleF(card.X + 20f, card.Y + 112f, card.Width - 40f, card.Height - 130f);
            float pageAlpha = Gfx.EaseOutCubic(_tabFade);

            if (_activeTab == 0) DrawGeneralTab(g, body, pageAlpha);
            else if (_activeTab == 1) DrawAppearanceTab(g, body, pageAlpha);
            else DrawControlsTab(g, body, pageAlpha);
        }

        private void DrawGeneralTab(Graphics g, RectangleF body, float a)
        {
            float y = body.Y;

            // Card 1: Hold Hotkey + Volume Step
            RectangleF c1 = new RectangleF(body.X, y, body.Width, 162f);
            LiquidGlass.DrawSubPane(g, c1, 16f, a);

            DrawSectionTitle(g, Lang.T("sec.hotkey"), c1.X + 16f, c1.Y + 14f, a);

            // Exact symmetric layout: 4 short + 2 combo pills fit 452px perfectly (zero overflow!)
            float availW = c1.Width - 32f;
            float gap = 6f;
            float comboW = 88f;
            float shortW = (availW - comboW * 2f - gap * 5f) / 4f;
            float bx = c1.X + 16f;
            float by = c1.Y + 36f;

            for (int i = 0; i < Bindings.MainHoldChoices.Length; i++)
            {
                HoldKind hk = Bindings.MainHoldChoices[i];
                string lbl = Lang.HoldName(hk, hk);
                float w = (i >= 4) ? comboW : shortW;
                RectangleF r = new RectangleF(bx, by, w, 30f);
                DrawGlassPill(g, "hold:" + hk.ToString(), r, lbl, _settings.MainHold == hk, false, a, hk);
                bx += w + gap;
            }

            DrawSectionTitle(g, Lang.T("sec.step"), c1.X + 16f, c1.Y + 84f, a);
            int[] steps = new int[] { 2, 4, 5, 10 };
            float stepW = (availW - gap * 3f) / 4f;
            bx = c1.X + 16f;
            by = c1.Y + 106f;
            for (int i = 0; i < steps.Length; i++)
            {
                RectangleF r = new RectangleF(bx, by, stepW, 30f);
                DrawGlassPill(g, "step:" + steps[i], r, steps[i] + "%", _settings.StepPercent == steps[i], false, a, steps[i]);
                bx += stepW + gap;
            }

            y += 176f;

            // Card 2: Behavior toggles
            RectangleF c2 = new RectangleF(body.X, y, body.Width, 134f);
            LiquidGlass.DrawSubPane(g, c2, 16f, a);

            DrawSectionTitle(g, Lang.T("sec.behavior"), c2.X + 16f, c2.Y + 14f, a);
            DrawToggleRow(g, "tog:wheel", c2.X + 16f, c2.Y + 38f, c2.Width - 32f,
                Lang.T("opt.wheel"), Lang.T("opt.wheel.sub"), _togWheel, a);
            DrawToggleRow(g, "tog:startup", c2.X + 16f, c2.Y + 84f, c2.Width - 32f,
                Lang.T("opt.startup"), Lang.T("opt.startup.sub"), _togStartup, a);

            y += 148f;

            // Card 3: Language
            RectangleF c3 = new RectangleF(body.X, y, body.Width, 82f);
            LiquidGlass.DrawSubPane(g, c3, 16f, a);

            DrawSectionTitle(g, Lang.T("sec.language"), c3.X + 16f, c3.Y + 14f, a);
            DrawGlassPill(g, "lang:de", new RectangleF(c3.X + 16f, c3.Y + 38f, 118f, 30f), Lang.T("lang.de"), _settings.Language == "de", false, a, "de");
            DrawGlassPill(g, "lang:en", new RectangleF(c3.X + 142f, c3.Y + 38f, 118f, 30f), Lang.T("lang.en"), _settings.Language == "en", false, a, "en");

            using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(145 * a), 195, 202, 218)))
            {
                g.DrawString(Lang.T("gen.tip"), _fSub, tb, body.X + 4f, body.Bottom - 20f);
            }
        }

        private void DrawAppearanceTab(Graphics g, RectangleF body, float a)
        {
            float y = body.Y;

            // Card 1: Overlay & Track Toggles + Accent Color
            RectangleF c1 = new RectangleF(body.X, y, body.Width, 234f);
            LiquidGlass.DrawSubPane(g, c1, 16f, a);

            DrawToggleRow(g, "tog:osd", c1.X + 16f, c1.Y + 12f, c1.Width - 32f,
                Lang.T("opt.osd"), Lang.T("opt.osd.sub"), _togOsd, a);
            DrawToggleRow(g, "tog:track", c1.X + 16f, c1.Y + 54f, c1.Width - 32f,
                Lang.T("opt.track"), Lang.T("opt.track.sub"), _togTrack, a);
            DrawToggleRow(g, "tog:trackpop", c1.X + 16f, c1.Y + 96f, c1.Width - 32f,
                Lang.T("opt.trackpop"), Lang.T("opt.trackpop.sub"), _togTrackPop, a);

            DrawSectionTitle(g, Lang.T("sec.accent"), c1.X + 16f, c1.Y + 144f, a);
            float swSize = 26f;
            float swSpacing = (c1.Width - 32f - swSize) / (AccentSwatches.Length - 1);
            float sy = c1.Y + 164f;
            for (int i = 0; i < AccentSwatches.Length; i++)
            {
                Color sw = AccentSwatches[i];
                RectangleF r = new RectangleF(c1.X + 16f + i * swSpacing, sy, swSize, swSize);
                string id = "swatch:" + i;
                _hits.Add(new HitItem(id, r, sw));

                bool selected = ColorDist(sw, _settings.Accent) < 12;
                if (selected || _hoveredId == id)
                {
                    using (Pen rp = new Pen(Color.FromArgb((int)((selected ? 235 : 130) * a), 255, 255, 255), selected ? 2.2f : 1.4f))
                    {
                        g.DrawEllipse(rp, Gfx.Inset(r, -3f));
                    }
                }
                LiquidGlass.DrawOrb(g, r, sw, a);
            }

            // Rainbow hue slider
            _hueRect = new RectangleF(c1.X + 16f, c1.Y + 206f, c1.Width - 32f, 12f);
            using (GraphicsPath hp = Gfx.RoundRect(_hueRect, 6f))
            using (LinearGradientBrush hb = new LinearGradientBrush(Gfx.Inset(_hueRect, -1f), Color.Red, Color.Red, 0f))
            {
                ColorBlend cb = new ColorBlend(7);
                cb.Colors = new Color[]
                {
                    Color.FromArgb((int)(255 * a), 255, 50, 50),
                    Color.FromArgb((int)(255 * a), 255, 230, 40),
                    Color.FromArgb((int)(255 * a), 40, 230, 90),
                    Color.FromArgb((int)(255 * a), 40, 220, 240),
                    Color.FromArgb((int)(255 * a), 80, 110, 255),
                    Color.FromArgb((int)(255 * a), 230, 60, 240),
                    Color.FromArgb((int)(255 * a), 255, 50, 50)
                };
                cb.Positions = new float[] { 0f, 1f / 6f, 2f / 6f, 3f / 6f, 4f / 6f, 5f / 6f, 1f };
                hb.InterpolationColors = cb;
                g.FillPath(hb, hp);
            }
            float hueThumbX = _hueRect.X + (_currentHue / 360f) * _hueRect.Width;
            LiquidGlass.DrawOrb(g, new RectangleF(hueThumbX - 9f, _hueRect.Y - 3f, 18f, 18f), _accentShown, a);

            y += 244f;

            // Card 2: Size + Auto-hide sliders
            RectangleF c2 = new RectangleF(body.X, y, body.Width, 102f);
            LiquidGlass.DrawSubPane(g, c2, 16f, a);

            DrawSectionTitle(g, Lang.T("sec.size"), c2.X + 16f, c2.Y + 10f, a);
            DrawRightValue(g, _settings.OsdScalePercent + "%", c2.Right - 16f, c2.Y + 8f, a);
            _sizeRect = new RectangleF(c2.X + 16f, c2.Y + 32f, c2.Width - 32f, 8f);
            DrawSlider(g, _sizeRect, (_settings.OsdScalePercent - 75f) / 75f, a);

            DrawSectionTitle(g, Lang.T("sec.autohide"), c2.X + 16f, c2.Y + 56f, a);
            DrawRightValue(g, (_settings.AutoHideMs / 1000f).ToString("0.0") + " s", c2.Right - 16f, c2.Y + 54f, a);
            _hideRect = new RectangleF(c2.X + 16f, c2.Y + 78f, c2.Width - 32f, 8f);
            DrawSlider(g, _hideRect, (_settings.AutoHideMs - 600f) / 4400f, a);

            y += 112f;

            // Card 3: Interactive Position Mini-Screen + Buttons
            RectangleF c3 = new RectangleF(body.X, y, body.Width, 164f);
            LiquidGlass.DrawSubPane(g, c3, 16f, a);

            DrawSectionTitle(g, Lang.T("sec.position"), c3.X + 16f, c3.Y + 12f, a);
            string posStr = _settings.HasCustomPosition
                ? Lang.F("pos.saved", _settings.CardX, _settings.CardY)
                : Lang.T("pos.default");
            using (SolidBrush sb = new SolidBrush(Color.FromArgb((int)(160 * a), 190, 198, 214)))
            {
                g.DrawString(posStr, _fSub, sb, c3.X + 16f, c3.Y + 30f);
            }

            _miniScreenRect = new RectangleF(c3.X + 16f, c3.Y + 52f, 192f, 84f);
            using (GraphicsPath msp = Gfx.RoundRect(_miniScreenRect, 10f))
            using (SolidBrush msb = new SolidBrush(Color.FromArgb((int)(85 * a), 0, 0, 0)))
            using (Pen mspen = new Pen(Color.FromArgb((int)(55 * a), 255, 255, 255), 1f))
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
                float ny = (i < 3) ? 0.2f : 0.8f;
                float dx = _miniScreenRect.X + nx * _miniScreenRect.Width;
                float dy = _miniScreenRect.Y + ny * _miniScreenRect.Height;
                RectangleF dr = new RectangleF(dx - 9f, dy - 9f, 18f, 18f);
                string sid = "snap:" + snaps[i];
                _hits.Add(new HitItem(sid, dr, snaps[i]));
                bool hov = _hoveredId == sid;
                using (SolidBrush db = new SolidBrush(Color.FromArgb((int)((hov ? 225 : 85) * a), 255, 255, 255)))
                {
                    float rad = hov ? 4.5f : 3f;
                    g.FillEllipse(db, dx - rad, dy - rad, rad * 2f, rad * 2f);
                }
            }

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Point cp = _osd.CardPosition;
            Size cs = _osd.CardPixelSize;
            float px = Gfx.Clamp01((cp.X - wa.Left) / (float)Math.Max(1, wa.Width - cs.Width));
            float py = Gfx.Clamp01((cp.Y - wa.Top) / (float)Math.Max(1, wa.Height - cs.Height));
            float pillW = 42f;
            float pillH = 14f;
            RectangleF miniPill = new RectangleF(
                _miniScreenRect.X + 8f + px * (_miniScreenRect.Width - pillW - 16f),
                _miniScreenRect.Y + 8f + py * (_miniScreenRect.Height - pillH - 16f),
                pillW, pillH);
            using (GraphicsPath mpp = Gfx.RoundRect(miniPill, 7f))
            using (SolidBrush mpb = new SolidBrush(Gfx.A(_accentShown, a)))
            {
                g.FillPath(mpb, mpp);
            }

            float rx = _miniScreenRect.Right + 14f;
            float rw = c3.Right - rx - 16f;
            DrawGlassPill(g, "btn:reposition", new RectangleF(rx, c3.Y + 56f, rw, 34f), Lang.T("btn.reposition"), false, true, a, null);
            DrawGlassPill(g, "btn:preview", new RectangleF(rx, c3.Y + 98f, (rw - 8f) / 2f, 32f), Lang.T("btn.preview"), false, false, a, null);
            DrawGlassPill(g, "btn:resetpos", new RectangleF(rx + (rw + 8f) / 2f, c3.Y + 98f, (rw - 8f) / 2f, 32f), Lang.T("btn.reset"), false, false, a, null);

            // Hint spans full bottom of card so German text never overflows!
            using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(145 * a), 185, 195, 212)))
            {
                g.DrawString(Lang.T("pos.hint"), _fSub, hb, c3.X + 16f, c3.Y + 142f);
            }
        }

        private void DrawControlsTab(Graphics g, RectangleF body, float a)
        {
            using (SolidBrush hb = new SolidBrush(Color.FromArgb((int)(175 * a), 205, 212, 226)))
            {
                g.DrawString(Lang.T("ctl.hint"), _fSub, hb, body.X + 2f, body.Y);
            }

            RectangleF listPane = new RectangleF(body.X, body.Y + 24f, body.Width, body.Height - 66f);
            LiquidGlass.DrawSubPane(g, listPane, 16f, a);

            float rowH = 44f;
            float totalH = Bindings.AllActions.Length * rowH + 12f;
            _maxScroll = Math.Max(0f, totalH - listPane.Height);
            if (_scrollTarget > _maxScroll) _scrollTarget = _maxScroll;

            GraphicsState saved = g.Save();
            using (GraphicsPath clip = Gfx.RoundRect(Gfx.Inset(listPane, 2f), 14f))
            {
                g.SetClip(clip);

                float ry = listPane.Y + 6f - _scrollY;
                for (int i = 0; i < Bindings.AllActions.Length; i++)
                {
                    ActionKind action = Bindings.AllActions[i];
                    if (ry + rowH >= listPane.Y && ry <= listPane.Bottom)
                    {
                        DrawControlRow(g, listPane, action, ry, rowH, i < Bindings.AllActions.Length - 1, a);
                    }
                    ry += rowH;
                }
            }
            g.Restore(saved);

            if (_maxScroll > 1f)
            {
                float barH = Math.Max(28f, listPane.Height * (listPane.Height / totalH));
                float barY = listPane.Y + 6f + (_scrollY / _maxScroll) * (listPane.Height - barH - 12f);
                using (GraphicsPath bp = Gfx.RoundRect(new RectangleF(listPane.Right - 7f, barY, 3.5f, barH), 2f))
                using (SolidBrush bb = new SolidBrush(Color.FromArgb((int)(95 * a), 255, 255, 255)))
                {
                    g.FillPath(bb, bp);
                }
            }

            float botY = listPane.Bottom + 10f;
            double now = _clock.Elapsed.TotalMilliseconds;
            string status = _isRecordingUi ? Lang.T("ctl.recording") : (now < _statusUntilMs ? _statusMessage : null);
            if (!string.IsNullOrEmpty(status))
            {
                Color sc = _isRecordingUi ? Gfx.Lighten(_accentShown, 0.2f) : Color.FromArgb(200, 210, 224);
                using (SolidBrush sb = new SolidBrush(Gfx.A(sc, a)))
                {
                    g.DrawString(status, _fSub, sb, body.X + 4f, botY + 8f);
                }
            }

            DrawGlassPill(g, "btn:resetctl", new RectangleF(body.Right - 164f, botY, 164f, 30f), Lang.T("ctl.reset"), false, false, a, null);
        }

        private void DrawControlRow(Graphics g, RectangleF listPane, ActionKind action, float y, float h, bool divider, float a)
        {
            using (SolidBrush lb = new SolidBrush(Color.FromArgb((int)(242 * a), 245, 247, 252)))
            {
                g.DrawString(Lang.ActionName(action), _fLabel, lb, listPane.X + 14f, y + 12f);
            }

            List<KeyBinding> list = new List<KeyBinding>();
            for (int i = 0; i < _settings.Bindings.Count; i++)
            {
                if (_settings.Bindings[i].Action == action) list.Add(_settings.Bindings[i]);
            }

            float rightX = listPane.Right - 14f;
            float chipY = y + 9f;
            float chipH = 26f;

            if (list.Count < Bindings.MaxPerAction)
            {
                bool recAdd = _isRecordingUi && _recAction == action && _recReplaceTarget == null;
                float addW = recAdd ? 98f : 26f;
                RectangleF addRect = new RectangleF(rightX - addW, chipY, addW, chipH);
                string addId = "chip:add:" + action;
                if (addRect.Bottom > listPane.Y && addRect.Y < listPane.Bottom)
                {
                    _hits.Add(new HitItem(addId, addRect, action));
                }

                DrawChipBox(g, addRect, recAdd ? Lang.T("ctl.press") : "+", recAdd, _hoveredId == addId, a, false, false);
                rightX = addRect.X - 6f;
            }

            for (int i = list.Count - 1; i >= 0; i--)
            {
                KeyBinding b = list[i];
                bool recThis = _isRecordingUi && _recReplaceTarget == b;
                string txt = recThis ? Lang.T("ctl.press") : Lang.BindingText(b, _settings.MainHold);
                SizeF ts = g.MeasureString(txt, _fChip);
                float chipW = Math.Max(46f, ts.Width + (recThis ? 18f : 28f));

                if (rightX - chipW < listPane.X + 128f) break;

                RectangleF chipRect = new RectangleF(rightX - chipW, chipY, chipW, chipH);
                string editId = "chip:edit:" + action + ":" + i;
                string delId = "chip:del:" + action + ":" + i;
                RectangleF delRect = new RectangleF(chipRect.Right - 20f, chipRect.Y + 3f, 18f, 20f);

                if (chipRect.Bottom > listPane.Y && chipRect.Y < listPane.Bottom)
                {
                    _hits.Add(new HitItem(editId, chipRect, b));
                    if (!recThis) _hits.Add(new HitItem(delId, delRect, b));
                }

                DrawChipBox(g, chipRect, txt, recThis, _hoveredId == editId, a, !recThis, _hoveredId == delId);
                rightX = chipRect.X - 6f;
            }

            if (divider)
            {
                using (Pen p = new Pen(Color.FromArgb((int)(20 * a), 255, 255, 255), 1f))
                {
                    g.DrawLine(p, listPane.X + 14f, y + h - 0.5f, listPane.Right - 14f, y + h - 0.5f);
                }
            }
        }

        private void DrawChipBox(Graphics g, RectangleF r, string text, bool recording, bool hovered, float a, bool showClose, bool closeHovered)
        {
            float pulse = recording ? (0.5f + 0.5f * (float)Math.Sin(_clock.Elapsed.TotalMilliseconds * 0.008)) : 0f;
            Color bg = recording
                ? Gfx.WithA(_accentShown, (int)((55 + 35 * pulse) * a))
                : Color.FromArgb((int)((hovered ? 52 : 28) * a), 255, 255, 255);
            Color border = recording
                ? Gfx.WithA(_accentShown, (int)((180 + 75 * pulse) * a))
                : Color.FromArgb((int)((hovered ? 110 : 48) * a), 255, 255, 255);

            using (GraphicsPath p = Gfx.RoundRect(r, 8f))
            using (SolidBrush bb = new SolidBrush(bg))
            using (Pen bp = new Pen(border, recording ? 1.5f : 1f))
            {
                g.FillPath(bb, p);
                g.DrawPath(bp, p);
            }

            RectangleF textRect = showClose ? new RectangleF(r.X + 8f, r.Y, r.Width - 24f, r.Height) : r;
            using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(245 * a), 245, 248, 252)))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = showClose ? StringAlignment.Near : StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(text, _fChip, tb, textRect, sf);
            }

            if (showClose)
            {
                float cx = r.Right - 11f;
                float cy = r.Y + r.Height / 2f;
                Color xc = closeHovered ? Color.FromArgb((int)(255 * a), 255, 110, 110) : Color.FromArgb((int)(155 * a), 205, 212, 224);
                using (Pen xp = new Pen(xc, 1.4f))
                {
                    xp.StartCap = LineCap.Round;
                    xp.EndCap = LineCap.Round;
                    g.DrawLine(xp, cx - 3f, cy - 3f, cx + 3f, cy + 3f);
                    g.DrawLine(xp, cx + 3f, cy - 3f, cx - 3f, cy + 3f);
                }
            }
        }

        private void DrawSectionTitle(Graphics g, string text, float x, float y, float a)
        {
            using (SolidBrush b = new SolidBrush(Color.FromArgb((int)(155 * a), 192, 200, 218)))
            {
                g.DrawString(text, _fSection, b, x, y);
            }
        }

        private void DrawRightValue(Graphics g, string text, float rightX, float y, float a)
        {
            SizeF sz = g.MeasureString(text, _fPill);
            using (SolidBrush b = new SolidBrush(Gfx.A(Gfx.Lighten(_accentShown, 0.25f), a)))
            {
                g.DrawString(text, _fPill, b, rightX - sz.Width + 2f, y);
            }
        }

        private void DrawGlassPill(Graphics g, string id, RectangleF r, string text, bool selected, bool primary, float a, object tag)
        {
            _hits.Add(new HitItem(id, r, tag));
            bool hovered = _hoveredId == id;

            Color fill, border, textCol;
            if (primary)
            {
                Color baseC = hovered ? Gfx.Lighten(_accentShown, 0.14f) : _accentShown;
                fill = Gfx.A(baseC, a);
                border = Color.FromArgb((int)(120 * a), 255, 255, 255);
                textCol = Gfx.A(Gfx.ContrastText(baseC), a);
            }
            else if (selected)
            {
                fill = Gfx.WithA(_accentShown, (int)((hovered ? 76 : 56) * a));
                border = Gfx.WithA(_accentShown, (int)(220 * a));
                textCol = Gfx.A(Gfx.Lighten(_accentShown, 0.35f), a);
            }
            else
            {
                fill = Color.FromArgb((int)((hovered ? 46 : 24) * a), 255, 255, 255);
                border = Color.FromArgb((int)((hovered ? 95 : 40) * a), 255, 255, 255);
                textCol = Color.FromArgb((int)(235 * a), 238, 244, 252);
            }

            using (GraphicsPath p = Gfx.RoundRect(r, r.Height / 2f))
            using (SolidBrush fb = new SolidBrush(fill))
            using (Pen bp = new Pen(border, 1.1f))
            using (SolidBrush tb = new SolidBrush(textCol))
            using (StringFormat sf = CenterFormat())
            {
                g.FillPath(fb, p);
                g.DrawPath(bp, p);
                g.DrawString(text, _fPill, tb, r, sf);
            }
        }

        private void DrawToggleRow(Graphics g, string id, float x, float y, float w, string title, string sub, float animPos, float a)
        {
            _hits.Add(new HitItem(id, new RectangleF(x, y, w, 38f), null));

            using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(245 * a), 246, 248, 252)))
            using (SolidBrush sb = new SolidBrush(Color.FromArgb((int)(150 * a), 192, 198, 212)))
            {
                g.DrawString(title, _fLabel, tb, x, y);
                g.DrawString(sub, _fSub, sb, x, y + 18f);
            }

            RectangleF tr = new RectangleF(x + w - 44f, y + 6f, 44f, 24f);
            Color track = Gfx.Lerp(Color.FromArgb((int)(65 * a), 255, 255, 255), Gfx.A(_accentShown, a), animPos);
            using (GraphicsPath tp = Gfx.RoundRect(tr, 12f))
            using (SolidBrush tb = new SolidBrush(track))
            using (Pen pen = new Pen(Color.FromArgb((int)(70 * a), 255, 255, 255), 1f))
            {
                g.FillPath(tb, tp);
                g.DrawPath(pen, tp);
            }

            float ks = 18f;
            float kx = tr.X + 3f + animPos * (tr.Width - ks - 6f);
            LiquidGlass.DrawOrb(g, new RectangleF(kx, tr.Y + 3f, ks, ks), Color.FromArgb(255, 250, 251, 255), a);
        }

        private void DrawSlider(Graphics g, RectangleF r, float t, float a)
        {
            t = Gfx.Clamp01(t);
            using (GraphicsPath tp = Gfx.RoundRect(r, r.Height / 2f))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb((int)(70 * a), 0, 0, 0)))
            using (Pen pen = new Pen(Color.FromArgb((int)(36 * a), 255, 255, 255), 1f))
            {
                g.FillPath(tb, tp);
                g.DrawPath(pen, tp);
            }

            float fw = Math.Max(r.Height, r.Width * t);
            RectangleF fill = new RectangleF(r.X, r.Y, fw, r.Height);
            using (GraphicsPath fp = Gfx.RoundRect(fill, r.Height / 2f))
            using (LinearGradientBrush fb = new LinearGradientBrush(Gfx.Inset(fill, -1f),
                Gfx.A(Gfx.Darken(_accentShown, 0.1f), a), Gfx.A(Gfx.Lighten(_accentShown, 0.2f), a), 0f))
            {
                g.FillPath(fb, fp);
            }

            float kx = r.X + r.Width * t;
            LiquidGlass.DrawOrb(g, new RectangleF(kx - 8f, r.Y + r.Height / 2f - 8f, 16f, 16f), Color.FromArgb(255, 248, 249, 252), a);
        }

        private static void DrawMiniWaves(Graphics g, RectangleF orb, Color c)
        {
            float cx = orb.X + orb.Width / 2f;
            float cy = orb.Y + orb.Height / 2f;
            using (Pen p = new Pen(Color.FromArgb(230, c), 2.1f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawArc(p, cx - 8.5f, cy - 6.5f, 17f, 10f, 222, 96);
                g.DrawArc(p, cx - 6.5f, cy - 1.5f, 13f, 8f, 222, 96);
                g.DrawArc(p, cx - 4.5f, cy + 3f, 9f, 6.5f, 222, 96);
            }
        }

        private static void DrawShadowText(Graphics g, string s, Font f, Color c, float x, float y)
        {
            using (SolidBrush sh = new SolidBrush(Color.FromArgb(80, 0, 0, 0))) g.DrawString(s, f, sh, x, y + 1f);
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, x, y);
        }

        private static StringFormat CenterFormat()
        {
            StringFormat sf = new StringFormat();
            sf.Alignment = StringAlignment.Center;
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
                _timer.Stop();
                _timer.Dispose();
                _backdrop.Dispose();
                _surface.Dispose();
                if (_glassCache != null) _glassCache.Dispose();
                _fTitle.Dispose();
                _fTag.Dispose();
                _fTab.Dispose();
                _fSection.Dispose();
                _fLabel.Dispose();
                _fSub.Dispose();
                _fPill.Dispose();
                _fChip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
