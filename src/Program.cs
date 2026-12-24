using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    internal static class Program
    {
        private static Mutex _singleInstanceMutex;

        [STAThread]
        private static void Main(string[] args)
        {
            Native.SetProcessDPIAware();

            bool justUpdated = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--updated", StringComparison.OrdinalIgnoreCase))
                    {
                        justUpdated = true;
                        break;
                    }
                }
            }

            AppUpdater.CleanupOldBackups();

            bool createdNew = false;
            _singleInstanceMutex = new Mutex(true, "Global\\SpotifyVolumeKnob_SingleInstance_Mutex", out createdNew);
            if (!createdNew && justUpdated)
            {
                try { createdNew = _singleInstanceMutex.WaitOne(3500); } catch { createdNew = false; }
            }
            if (!createdNew)
            {
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            float dpi = DetectDpiScale();
            using (TrayAppContext ctx = new TrayAppContext(dpi, justUpdated))
            {
                Application.Run(ctx);
            }

            ReleaseSingleInstanceMutex();
            Environment.Exit(0);
        }

        internal static void ReleaseSingleInstanceMutex()
        {
            if (_singleInstanceMutex != null)
            {
                try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                try { _singleInstanceMutex.Dispose(); } catch { }
                _singleInstanceMutex = null;
            }
        }

        private static float DetectDpiScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    return Math.Max(1f, g.DpiX / 96f);
                }
            }
            catch
            {
                return 1f;
            }
        }
    }

    internal sealed class TrayAppContext : ApplicationContext
    {
        private readonly float _dpi;
        private readonly AppSettings _settings;
        private readonly Control _uiInvoker;
        private readonly InputEngine _input;
        private readonly BackdropCapture _sharedBackdrop;
        private readonly VolumeOsdForm _osd;
        private readonly SpotifyTrackMonitor _trackMonitor;
        private readonly AlbumArtProvider _albumArt;
        private readonly AppUpdater _updater;
        private readonly VolumeFader _fader;
        private readonly NotifyIcon _trayIcon;
        private readonly TrayMenuForm _trayMenu;
        private Icon _customIcon;
        private Color _lastTrayAccent = Color.Empty;
        private SettingsForm _settingsForm;
        private FullscreenForm _fullscreenForm;
        private System.Windows.Forms.Timer _idleFullscreenTimer;
        private uint _idleDismissedInputTick;
        private bool _returnToSettingsAfterFullscreen;
        private UpdateInfo _lastDownloadInfo;
        private System.Windows.Forms.Timer _postUpdateShowTimer;
        private System.Windows.Forms.Timer _startupTrimTimer;

        public TrayAppContext(float dpi, bool justUpdated)
        {
            _dpi = dpi;
            _settings = AppSettings.LoadWithRecovery(dpi, justUpdated);
            Lang.Current = _settings.Language;
            Gfx.ActiveFont = _settings.UiFont;

            // Hidden control on the UI thread for safe BeginInvoke from the input hook thread
            _uiInvoker = new Control();
            IntPtr handle = _uiInvoker.Handle;

            _sharedBackdrop = new BackdropCapture(1.32f);
            _osd = new VolumeOsdForm(_dpi, _sharedBackdrop);
            _osd.ApplyAppearance(_settings.Accent, _settings.OsdScalePercent, _settings.AutoHideMs, _settings.ShowTrackInfo, _settings.IconMode, _settings.UseCoverColor, _settings.PlaybackControlsMode, _settings.SongProgressMode, _settings.AlwaysShowOverlay, _settings.AudioSensitivityPercent, _settings.ShowExtraControls, _settings.OverlayOpacityPercent, _settings.BackgroundMode, _settings.ClickThroughOverlay, _settings.ClickThroughAllowControls, _settings.ScrollLongTitles);
            _osd.LoadSavedPosition(_settings.HasCustomPosition, _settings.CardX, _settings.CardY);
            _osd.PositionCommitted += OnOverlayPositionCommitted;
            _osd.HiddenIdle += OnWindowHiddenIdle;
            _osd.MediaActionClicked += OnOverlayMediaClicked;
            _osd.VolumeDragChanged += OnOverlayVolumeDragChanged;
            _osd.VolumeDragCommitted += OnOverlayVolumeDragCommitted;
            _osd.SeekRequested += OnOverlaySeekRequested;
            _osd.ContextMenuRequested += ShowOverlayContextMenu;
            _osd.LikeStateChanged += delegate(string key, bool liked)
            {
                if (_fullscreenForm != null && !_fullscreenForm.IsDisposed)
                    _fullscreenForm.SyncLikedState(key, liked);
            };
            _osd.ShuffleStateChanged += delegate(ShuffleModeState mode)
            {
                if (_fullscreenForm != null && !_fullscreenForm.IsDisposed)
                    _fullscreenForm.SyncShuffleState(mode);
            };

            _albumArt = new AlbumArtProvider(_uiInvoker);
            _albumArt.ArtLoaded += OnAlbumArtLoaded;
            _albumArt.HiResArtLoaded += OnHiResArtLoaded;

            _fader = new VolumeFader();

            _updater = new AppUpdater(_uiInvoker);
            _updater.SetLastNotifiedTag(_settings.LastNotifiedUpdateTag);
            _updater.StateChanged += RefreshTrayUi;
            _updater.UpdateFound += delegate(UpdateInfo info)
            {
                if (!string.Equals(_settings.LastNotifiedUpdateTag, info.Tag, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.LastNotifiedUpdateTag = info.Tag ?? "";
                    _settings.Save();
                }
                _trayIcon.ShowBalloonTip(7000, Lang.F("upd.notify.title", info.VersionText), Lang.F("upd.found", info.VersionText), ToolTipIcon.Info);
            };
            _updater.DownloadStarted += delegate(UpdateInfo info)
            {
                _lastDownloadInfo = info;
                EnsureSettingsForm();
                _settingsForm.ShowWhatsNewTab(info);
            };
            _updater.ManualCheckCompleted += delegate(bool found, string msg)
            {
                if (!found)
                {
                    _trayIcon.ShowBalloonTip(3000, Lang.T("app.title"), msg, ToolTipIcon.Info);
                }
            };
            _updater.ReadyToRestart += OnUpdaterRestart;

            _trackMonitor = new SpotifyTrackMonitor();
            _trackMonitor.TrackChanged += OnTrackChanged;
            _trackMonitor.PlaybackStateChanged += OnPlaybackStateChanged;
            _trackMonitor.Start();
            if (_trackMonitor.Current.HasTrack)
            {
                _osd.UpdateTrack(_trackMonitor.Current, 1, false);
                _albumArt.RequestForTrack(_trackMonitor.Current, true);
            }

            _input = new InputEngine(_uiInvoker);
            _input.Configure(_settings.Bindings, _settings.MainHold, _settings.MouseWheelEnabled);
            _input.ActionTriggered += OnActionTriggered;

            _trayMenu = new TrayMenuForm(_dpi);
            _trayMenu.Accent = _settings.Accent;
            _customIcon = CreateTrayIcon(_settings.Accent);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = _customIcon;
            _trayIcon.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ToggleSettingsFlyout();
            };
            _trayIcon.MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right) ShowTrayMenu();
            };
            _trayIcon.DoubleClick += delegate { OpenSettingsWindow(); };
            _trayIcon.BalloonTipClicked += delegate
            {
                if (_updater != null && _updater.Available != null)
                {
                    EnsureSettingsForm();
                    _settingsForm.ShowWhatsNewTab(_updater.Available);
                }
                else
                {
                    OpenSettingsWindow();
                }
            };
            _trayIcon.Visible = true;
            RefreshTrayUi();

            _idleFullscreenTimer = new System.Windows.Forms.Timer();
            _idleFullscreenTimer.Interval = 2000;
            _idleFullscreenTimer.Tick += OnIdleFullscreenTick;
            if (_settings.IdleFullscreenEnabled) _idleFullscreenTimer.Start();

            string hk = Lang.HoldName(_settings.MainHold, _settings.MainHold);
            if (justUpdated)
            {
                _trayIcon.ShowBalloonTip(
                    3200,
                    Lang.T("app.title"),
                    Lang.F("upd.updated", AppUpdater.CurrentVersionText),
                    ToolTipIcon.Info);

                bool needsRemoteNotes;
                ChangelogEntry installedEntry = ChangelogData.ConsumePendingUpdate(out needsRemoteNotes);
                _postUpdateShowTimer = new System.Windows.Forms.Timer();
                _postUpdateShowTimer.Interval = 180;
                _postUpdateShowTimer.Tick += delegate
                {
                    if (_postUpdateShowTimer != null)
                    {
                        _postUpdateShowTimer.Stop();
                        _postUpdateShowTimer.Dispose();
                        _postUpdateShowTimer = null;
                    }
                    EnsureSettingsForm();
                    _settingsForm.ShowWhatsNewInstalled(installedEntry, needsRemoteNotes);
                };
                _postUpdateShowTimer.Start();
            }
            else
            {
                _trayIcon.ShowBalloonTip(
                    2600,
                    Lang.T("app.title"),
                    Lang.F("balloon", hk),
                    ToolTipIcon.None);
            }

            _updater.StartSchedule(!justUpdated);

            if (_settings.ShowOsd && _settings.AlwaysShowOverlay)
            {
                _osd.EnsureAlwaysVisible();
            }

            _startupTrimTimer = new System.Windows.Forms.Timer();
            _startupTrimTimer.Interval = 2200;
            _startupTrimTimer.Tick += delegate
            {
                _startupTrimTimer.Stop();
                _startupTrimTimer.Dispose();
                _startupTrimTimer = null;
                bool settingsHidden = (_settingsForm == null || _settingsForm.IsDisposed || !_settingsForm.Visible);
                if (settingsHidden)
                {
                    if (!_osd.IsOverlayVisible) _sharedBackdrop.ReleaseAll();
                    // Trim cold JIT/startup/WinRT pages even when AlwaysShowOverlay stays visible!
                    MemoryOptimizer.TrimIdle(true);
                }
            };
            _startupTrimTimer.Start();
        }

        private void OnWindowHiddenIdle()
        {
            bool settingsHidden = (_settingsForm == null || _settingsForm.IsDisposed || !_settingsForm.Visible);
            if (settingsHidden)
            {
                if (!_osd.IsOverlayVisible) _sharedBackdrop.ReleaseAll();
                MemoryOptimizer.TrimIdle(false);
            }
        }

        private void OnOverlayMediaClicked(ActionKind action)
        {
            if (action == ActionKind.NextTrack) _trackMonitor.HintDirection(1);
            else if (action == ActionKind.PrevTrack) _trackMonitor.HintDirection(-1);
            MediaController.Send(action);
            _trackMonitor.TriggerQuickRefresh();
        }

        private void OnOverlayVolumeDragChanged(float level)
        {
            _fader.Cancel();
            SpotifyAudioState prev;
            SpotifyAudioState st = SpotifyAudioController.SetVolume(level, out prev);
            if (_settingsForm != null && !_settingsForm.IsDisposed && st.Found)
            {
                _settingsForm.UpdateLiveVolume(st);
            }
            if (_fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible && st.Found)
            {
                _fullscreenForm.UpdateLiveVolume(st);
            }
            if (ShouldResumeFromZero(_settings.PauseAtZero, prev, st))
            {
                MediaController.ResumeIfPaused(!_trackMonitor.Current.IsPlaying, delegate
                {
                    try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                });
            }
        }

        private void OnOverlayVolumeDragCommitted(float level)
        {
            _fader.Cancel();
            SpotifyAudioState prev;
            SpotifyAudioState st = SpotifyAudioController.SetVolume(level, out prev);
            if (_settingsForm != null && !_settingsForm.IsDisposed && st.Found)
            {
                _settingsForm.UpdateLiveVolume(st);
            }
            if (_fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible && st.Found)
            {
                _fullscreenForm.UpdateLiveVolume(st);
            }
            if (_settings.PauseAtZero && st.Found && st.Volume <= 0.005f)
            {
                MediaController.PauseIfPlaying(_trackMonitor.Current.IsPlaying, delegate
                {
                    try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                });
            }
        }

        private void OnOverlaySeekRequested(double targetSec)
        {
            MediaController.SeekAsync(targetSec, delegate
            {
                try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
            });
        }

        private void OnOverlayPositionCommitted(int x, int y)
        {
            _settings.HasCustomPosition = true;
            _settings.CardX = x;
            _settings.CardY = y;
            _settings.Save();

            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                _settingsForm.SyncFromSettings();
            }
        }

        private bool IsFullscreenActive { get { return _fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.IsFullscreenOpen; } }

        private void OnTrackChanged(TrackInfo info, int direction)
        {
            bool pop = _settings.ShowOsd && _settings.ShowTrackInfo && _settings.ShowOnTrackChange && !IsFullscreenActive;
            _osd.UpdateTrack(info, direction, pop);
            _albumArt.RequestForTrack(info, false);
            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                _settingsForm.UpdateLiveTrack(info, null);
                _settingsForm.SyncFromSettings();
            }
            if (_fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible)
            {
                _fullscreenForm.UpdateTrack(info, direction);
            }
        }

        private void OnPlaybackStateChanged(TrackInfo info)
        {
            _osd.UpdateTrack(info, 1, false);
            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                _settingsForm.UpdateLiveTrack(info, null);
            }
            if (_fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible)
            {
                _fullscreenForm.UpdateTrack(info, 1);
            }
            if (info.HasTrack && info.IsPlaying)
            {
                _albumArt.RequestForTrack(info, false);
            }
        }

        private void OnAlbumArtLoaded(AlbumArtResult res)
        {
            bool settingsVisible = _settingsForm != null && !_settingsForm.IsDisposed && _settingsForm.Visible;
            bool fsVisible = _fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible;
            Bitmap coverCopy = null;
            Bitmap fsCover = res.HiResCover;
            res.HiResCover = null;

            if (settingsVisible && res.Cover != null)
            {
                try { coverCopy = (Bitmap)res.Cover.Clone(); } catch { }
            }
            if (fsVisible)
            {
                if (fsCover == null && res.Cover != null)
                {
                    try { fsCover = (Bitmap)res.Cover.Clone(); } catch { }
                }
            }
            else if (fsCover != null)
            {
                fsCover.Dispose();
                fsCover = null;
            }

            _osd.SetAlbumArt(res.Cover, res.HasColor, res.DominantColor);
            UpdateTrayAccent();
            if (settingsVisible)
            {
                _settingsForm.UpdateLiveTrack(_trackMonitor.Current, coverCopy);
                _settingsForm.SyncFromSettings();
            }
            if (fsVisible)
            {
                _fullscreenForm.UpdateAlbumArt(fsCover, res.HasColor, res.DominantColor);
            }
        }

        private void OnHiResArtLoaded(AlbumArtResult res)
        {
            if (res == null) return;
            Bitmap hi = res.HiResCover;
            res.HiResCover = null;
            bool fsVisible = _fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible;
            if (fsVisible && hi != null && string.Equals(res.RawTitle, _trackMonitor.Current.RawTitle, StringComparison.Ordinal))
            {
                _fullscreenForm.UpdateAlbumArt(hi, res.HasColor, res.DominantColor);
            }
            else if (hi != null)
            {
                hi.Dispose();
            }
        }

        internal static bool ShouldPauseAtZero(bool enabled, SpotifyAudioState prev, SpotifyAudioState cur)
        {
            return enabled && cur.Found && cur.Volume <= 0.005f && (!prev.Found || prev.Volume > 0.005f);
        }

        internal static bool ShouldResumeFromZero(bool enabled, SpotifyAudioState prev, SpotifyAudioState cur)
        {
            return enabled && cur.Found && prev.Found && prev.Volume <= 0.005f && cur.Volume > 0.005f;
        }

        private void NotifyLiveVolumeUi(SpotifyAudioState st, bool isPreset)
        {
            if (_settings.ShowOsd && !IsFullscreenActive)
            {
                if (isPreset) _osd.ShowPreset(st);
                else _osd.ShowVolume(st);
            }
            if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(st);
            if (_fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible) _fullscreenForm.UpdateLiveVolume(st);
        }

        private void OnActionTriggered(ActionKind action)
        {
            switch (action)
            {
                case ActionKind.VolumeUp:
                    {
                        bool useFade = _settings.StepPercent >= 8;
                        SpotifyAudioState prev = SpotifyAudioController.GetState();
                        if (!prev.Found)
                        {
                            NotifyLiveVolumeUi(prev, false);
                            break;
                        }
                        float baseVol = (_fader.PendingTarget >= 0f) ? _fader.PendingTarget : prev.Volume;
                        float target = (float)Math.Round(Math.Max(0f, Math.Min(1f, baseVol + _settings.StepPercent / 100f)), 2);
                        SpotifyAudioState st = new SpotifyAudioState();
                        st.Found = true;
                        st.Volume = target;
                        st.Muted = false;

                        if (useFade && Math.Abs(target - prev.Volume) > 0.015f)
                        {
                            int durMs = Math.Max(80, Math.Min(180, (int)(Math.Abs(target - prev.Volume) * 600f)));
                            NotifyLiveVolumeUi(st, false);
                            if (ShouldResumeFromZero(_settings.PauseAtZero, prev, st))
                            {
                                MediaController.ResumeIfPaused(!_trackMonitor.Current.IsPlaying, delegate
                                {
                                    try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                                });
                            }
                            _fader.FadeTo(prev.Volume, target, durMs, delegate(float v) { SpotifyAudioController.SetVolume(v); }, null);
                        }
                        else
                        {
                            _fader.Cancel();
                            st = SpotifyAudioController.AdjustVolume(_settings.StepPercent / 100f, out prev);
                            NotifyLiveVolumeUi(st, false);
                            if (ShouldResumeFromZero(_settings.PauseAtZero, prev, st))
                            {
                                MediaController.ResumeIfPaused(!_trackMonitor.Current.IsPlaying, delegate
                                {
                                    try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                                });
                            }
                        }
                        break;
                    }
                case ActionKind.VolumeDown:
                    {
                        bool useFade = _settings.StepPercent >= 8;
                        SpotifyAudioState prev = SpotifyAudioController.GetState();
                        if (!prev.Found)
                        {
                            NotifyLiveVolumeUi(prev, false);
                            break;
                        }
                        float baseVol = (_fader.PendingTarget >= 0f) ? _fader.PendingTarget : prev.Volume;
                        float target = (float)Math.Round(Math.Max(0f, Math.Min(1f, baseVol - _settings.StepPercent / 100f)), 2);
                        SpotifyAudioState st = new SpotifyAudioState();
                        st.Found = true;
                        st.Volume = target;
                        st.Muted = prev.Muted;

                        if (useFade && Math.Abs(target - prev.Volume) > 0.015f)
                        {
                            int durMs = Math.Max(80, Math.Min(180, (int)(Math.Abs(target - prev.Volume) * 600f)));
                            NotifyLiveVolumeUi(st, false);
                            bool pauseAtEnd = ShouldPauseAtZero(_settings.PauseAtZero, prev, st);
                            _fader.FadeTo(prev.Volume, target, durMs, delegate(float v) { SpotifyAudioController.SetVolume(v); }, delegate
                            {
                                if (pauseAtEnd)
                                {
                                    MediaController.PauseIfPlaying(_trackMonitor.Current.IsPlaying, delegate
                                    {
                                        try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                                    });
                                }
                            });
                        }
                        else
                        {
                            _fader.Cancel();
                            st = SpotifyAudioController.AdjustVolume(-_settings.StepPercent / 100f, out prev);
                            NotifyLiveVolumeUi(st, false);
                            if (ShouldPauseAtZero(_settings.PauseAtZero, prev, st))
                            {
                                MediaController.PauseIfPlaying(_trackMonitor.Current.IsPlaying, delegate
                                {
                                    try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                                });
                            }
                        }
                        break;
                    }
                case ActionKind.Mute:
                    {
                        _fader.Cancel();
                        SpotifyAudioState st = SpotifyAudioController.ToggleMute();
                        NotifyLiveVolumeUi(st, false);
                        break;
                    }
                case ActionKind.Preset25:
                case ActionKind.Preset50:
                case ActionKind.Preset75:
                case ActionKind.Preset100:
                    {
                        float level = _settings.GetPresetPercent(action) / 100f;
                        SpotifyAudioState prev = SpotifyAudioController.GetState();
                        if (!prev.Found)
                        {
                            NotifyLiveVolumeUi(prev, true);
                            break;
                        }

                        SpotifyAudioState targetState = new SpotifyAudioState();
                        targetState.Found = true;
                        targetState.Volume = level;
                        targetState.Muted = (level <= 0.005f) && prev.Muted;

                        NotifyLiveVolumeUi(targetState, true);

                        bool resumeNow = ShouldResumeFromZero(_settings.PauseAtZero, prev, targetState);
                        bool pauseAtEnd = ShouldPauseAtZero(_settings.PauseAtZero, prev, targetState);

                        if (resumeNow)
                        {
                            MediaController.ResumeIfPaused(!_trackMonitor.Current.IsPlaying, delegate
                            {
                                try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                            });
                        }

                        float dist = Math.Abs(level - prev.Volume);
                        int durMs = dist <= 0.015f ? 0 : Math.Max(140, Math.Min(380, (int)(dist * 360f)));
                        _fader.FadeTo(prev.Volume, level, durMs, delegate(float v)
                        {
                            SpotifyAudioController.SetVolume(v);
                        }, delegate
                        {
                            if (pauseAtEnd)
                            {
                                MediaController.PauseIfPlaying(_trackMonitor.Current.IsPlaying, delegate
                                {
                                    try { _uiInvoker.BeginInvoke(new Action(_trackMonitor.TriggerQuickRefresh)); } catch { }
                                });
                            }
                        });
                        break;
                    }
                case ActionKind.PlayPause:
                case ActionKind.NextTrack:
                case ActionKind.PrevTrack:
                    {
                        if (action == ActionKind.NextTrack) _trackMonitor.HintDirection(1);
                        else if (action == ActionKind.PrevTrack) _trackMonitor.HintDirection(-1);
                        MediaController.Send(action);
                        _trackMonitor.TriggerQuickRefresh();
                        if (_settings.ShowOsd && !IsFullscreenActive)
                        {
                            SpotifyAudioState st = SpotifyAudioController.GetState();
                            _osd.ShowMedia(st, action);
                        }
                        break;
                    }
            }
        }

        private void OnUpdaterRestart(string targetExe)
        {
            try { _settings.Save(); } catch { }
            try { _settings.SaveRestartSnapshot(); } catch { }
            try { ChangelogData.SavePendingUpdate(_lastDownloadInfo ?? _updater.Available); } catch { }
            try { _trayIcon.Visible = false; } catch { }
            try { _input.Dispose(); } catch { }
            try { _trackMonitor.Dispose(); } catch { }
            try { _albumArt.Dispose(); } catch { }
            try { _fader.Dispose(); } catch { }
            try { _updater.Dispose(); } catch { }
            Program.ReleaseSingleInstanceMutex();

            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = targetExe;
                psi.Arguments = "--updated";
                psi.WorkingDirectory = System.IO.Path.GetDirectoryName(targetExe);
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
            }
            catch { }

            Environment.Exit(0);
        }

        private void EnsureSettingsForm()
        {
            if (_settingsForm == null || _settingsForm.IsDisposed)
            {
                _settingsForm = new SettingsForm(_settings, _input, _osd, _sharedBackdrop, _updater, OnSettingsChanged, _dpi);
                _settingsForm.HiddenIdle += OnWindowHiddenIdle;
                _settingsForm.FullscreenRequested += delegate { EnterFullscreen(true); };
                if (_trackMonitor.Current.HasTrack)
                {
                    _settingsForm.UpdateLiveTrack(_trackMonitor.Current, null);
                }
            }
        }

        private void EnsureFullscreenForm()
        {
            if (_fullscreenForm == null || _fullscreenForm.IsDisposed)
            {
                _fullscreenForm = new FullscreenForm();
                _fullscreenForm.MediaActionClicked += OnOverlayMediaClicked;
                _fullscreenForm.VolumeDragChanged += OnOverlayVolumeDragChanged;
                _fullscreenForm.VolumeDragCommitted += OnOverlayVolumeDragCommitted;
                _fullscreenForm.MuteToggleRequested += delegate
                {
                    _fader.Cancel();
                    SpotifyAudioState st = SpotifyAudioController.ToggleMute();
                    NotifyLiveVolumeUi(st, false);
                };
                _fullscreenForm.SeekRequested += OnOverlaySeekRequested;
                _fullscreenForm.StageChanged += delegate(FullscreenStage st)
                {
                    _settings.FullscreenMode = st;
                    _settings.Save();
                };
                _fullscreenForm.ContextMenuRequested += delegate(Point pt)
                {
                    ShowFullscreenQuickSettingsMenu(pt, true);
                };
                _fullscreenForm.LikeStateChanged += delegate(string key, bool liked)
                {
                    _osd.SyncLikedState(key, liked);
                };
                _fullscreenForm.ShuffleStateChanged += delegate(ShuffleModeState mode)
                {
                    _osd.SyncShuffleState(mode);
                };
                _fullscreenForm.ExitRequested += OnFullscreenExited;
            }
        }

        private void EnterFullscreen(bool fromSettings)
        {
            EnterFullscreen(fromSettings, false);
        }

        private void EnterFullscreen(bool fromSettings, bool idleMode)
        {
            EnsureFullscreenForm();
            if (_fullscreenForm.IsFullscreenOpen)
            {
                if (!idleMode) _fullscreenForm.CloseFullscreen();
                return;
            }

            Screen targetScr;
            if (fromSettings && _settingsForm != null && !_settingsForm.IsDisposed && _settingsForm.Visible)
            {
                _returnToSettingsAfterFullscreen = true;
                targetScr = Screen.FromPoint(_settingsForm.WindowCenterScreen());
                _settingsForm.HideImmediatelyForFullscreen();
            }
            else
            {
                _returnToSettingsAfterFullscreen = false;
                targetScr = Screen.FromPoint(Cursor.Position);
            }

            // Temporarily hide floating OSD pill while fullscreen is active
            if (_osd.IsOverlayVisible)
            {
                _osd.HideImmediately();
            }

            _fullscreenForm.ApplySettings(_settings.Accent, _settings.UseCoverColor, _settings.AudioSensitivityPercent, _settings.FullscreenMode, _settings.FullscreenBackground, _settings.FullscreenBgOpacityPercent);
            SpotifyAudioState volState = SpotifyAudioController.GetState();
            Bitmap coverCopy = _osd.CloneCover();
            _albumArt.WantHiRes = true;
            if (idleMode)
            {
                _fullscreenForm.OpenIdleOnScreen(targetScr, _trackMonitor.Current, coverCopy, _osd.HasCoverColor, _osd.CurrentCoverColor, volState);
            }
            else
            {
                _fullscreenForm.OpenOnScreen(targetScr, _trackMonitor.Current, coverCopy, _osd.HasCoverColor, _osd.CurrentCoverColor, volState);
            }
            _fullscreenForm.SyncExtras(_osd.CurrentExtras.ShuffleMode, _osd.CurrentExtras.RepeatMode, _osd.IsCurrentTrackLiked);
            if (_trackMonitor.Current.HasTrack)
            {
                _albumArt.RequestForTrack(_trackMonitor.Current, true);
            }
        }

        private void OnIdleFullscreenTick(object sender, EventArgs e)
        {
            if (!_settings.IdleFullscreenEnabled) return;
            if (IsFullscreenActive) return;
            if (!_trackMonitor.Current.HasTrack || !_trackMonitor.Current.IsPlaying) return;
            if (_settingsForm != null && !_settingsForm.IsDisposed && _settingsForm.Visible) return;

            uint lastTick;
            if (!Native.TryGetLastInputTick(out lastTick)) return;
            if (lastTick == _idleDismissedInputTick) return;

            uint idleMs = unchecked(Native.GetTickCount() - lastTick);
            uint thresholdMs = (uint)Math.Max(1, _settings.IdleFullscreenMinutes) * 60000u;
            if (idleMs >= thresholdMs)
            {
                _idleDismissedInputTick = lastTick;
                EnterFullscreen(false, true);
            }
        }

        private void OnFullscreenExited()
        {
            _albumArt.WantHiRes = false;
            if (_settings.ShowOsd && _settings.AlwaysShowOverlay)
            {
                _osd.EnsureAlwaysVisible();
            }
            if (_returnToSettingsAfterFullscreen)
            {
                _returnToSettingsAfterFullscreen = false;
                OpenSettingsWindow();
            }
            else
            {
                OnWindowHiddenIdle();
            }
        }

        private void ToggleSettingsFlyout()
        {
            if (IsFullscreenActive)
            {
                _returnToSettingsAfterFullscreen = true;
                _fullscreenForm.CloseFullscreen();
                return;
            }
            EnsureSettingsForm();
            _settingsForm.ToggleFlyout();
        }

        private void OpenSettingsWindow()
        {
            if (IsFullscreenActive)
            {
                _returnToSettingsAfterFullscreen = true;
                _fullscreenForm.CloseFullscreen();
                return;
            }
            EnsureSettingsForm();
            _settingsForm.ShowAnimated();
        }

        private Color EffectiveAccent()
        {
            return (_settings.UseCoverColor && _osd.HasCoverColor) ? _osd.CurrentCoverColor : _settings.Accent;
        }

        private void UpdateTrayAccent()
        {
            Color eff = EffectiveAccent();
            _trayMenu.Accent = eff;
            if (_lastTrayAccent.ToArgb() == eff.ToArgb() && _customIcon != null) return;
            _lastTrayAccent = eff;

            Icon nextIcon = CreateTrayIcon(eff);
            _trayIcon.Icon = nextIcon;
            if (_customIcon != null) _customIcon.Dispose();
            _customIcon = nextIcon;
        }

        private void OnSettingsChanged()
        {
            Lang.Current = _settings.Language;
            Gfx.ActiveFont = _settings.UiFont;
            _trayMenu.RefreshFonts();
            _input.Configure(_settings.Bindings, _settings.MainHold, _settings.MouseWheelEnabled);
            _osd.ApplyAppearance(_settings.Accent, _settings.OsdScalePercent, _settings.AutoHideMs, _settings.ShowTrackInfo, _settings.IconMode, _settings.UseCoverColor, _settings.PlaybackControlsMode, _settings.SongProgressMode, _settings.AlwaysShowOverlay, _settings.AudioSensitivityPercent, _settings.ShowExtraControls, _settings.OverlayOpacityPercent, _settings.BackgroundMode, _settings.ClickThroughOverlay, _settings.ClickThroughAllowControls, _settings.ScrollLongTitles);
            if (_settings.ShowOsd && _settings.AlwaysShowOverlay && !IsFullscreenActive) _osd.EnsureAlwaysVisible();
            else if ((!_settings.ShowOsd || IsFullscreenActive) && _osd.IsOverlayVisible) _osd.HideImmediately();
            _osd.RefreshLanguage();
            if (_fullscreenForm != null && !_fullscreenForm.IsDisposed)
            {
                _fullscreenForm.ApplySettings(_settings.Accent, _settings.UseCoverColor, _settings.AudioSensitivityPercent, _settings.FullscreenMode, _settings.FullscreenBackground, _settings.FullscreenBgOpacityPercent);
            }
            if (_idleFullscreenTimer != null)
            {
                if (_settings.IdleFullscreenEnabled && !_idleFullscreenTimer.Enabled) _idleFullscreenTimer.Start();
                else if (!_settings.IdleFullscreenEnabled && _idleFullscreenTimer.Enabled) _idleFullscreenTimer.Stop();
            }
            UpdateTrayAccent();

            RefreshTrayUi();
        }

        private void OpenFullscreenSettingsTab()
        {
            if (IsFullscreenActive)
            {
                _returnToSettingsAfterFullscreen = false;
                _fullscreenForm.CloseImmediately();
                if (_settings.ShowOsd && _settings.AlwaysShowOverlay) _osd.EnsureAlwaysVisible();
                _albumArt.WantHiRes = false;
            }
            EnsureSettingsForm();
            _settingsForm.ShowFullscreenTab();
        }

        private void ShowOverlayContextMenu(Point screenPt)
        {
            // Strictly only available when click-through is turned OFF
            if (_settings.ClickThroughOverlay && _settings.AlwaysShowOverlay) return;

            string hk = Lang.HoldName(_settings.MainHold, _settings.MainHold);
            _trayMenu.Accent = EffectiveAccent();
            _trayMenu.SetHeader(Lang.T("ctx.overlay.title"), hk);

            System.Collections.Generic.List<TrayMenuEntry> items = new System.Collections.Generic.List<TrayMenuEntry>();

            TrayMenuEntry fsOpen = new TrayMenuEntry("fs_open", Lang.T("ctx.fs.open"), "fullscreen", TrayMenuItemKind.Action, delegate
            {
                EnterFullscreen(false);
            });
            fsOpen.Primary = true;
            fsOpen.SeparatorBefore = true;
            items.Add(fsOpen);

            items.Add(new TrayMenuEntry("fs_quick", Lang.T("ctx.fs.quick"), "backdrop", TrayMenuItemKind.Action, delegate
            {
                Point ptCopy = screenPt;
                try { _uiInvoker.BeginInvoke(new Action(delegate { ShowFullscreenQuickSettingsMenu(ptCopy, false); })); } catch { }
            }));
            items.Add(new TrayMenuEntry("move", Lang.T("tray.move"), "move", TrayMenuItemKind.Action, delegate { _osd.EnterMoveMode(); }));
            items.Add(new TrayMenuEntry("settings", Lang.T("tray.settings"), "settings", TrayMenuItemKind.Action, delegate { OpenSettingsWindow(); }));

            TrayMenuEntry alwaysEntry = new TrayMenuEntry("always", Lang.T("ctx.always"), "pin", TrayMenuItemKind.Toggle, delegate
            {
                _settings.ShowOsd = true;
                _settings.AlwaysShowOverlay = !_settings.AlwaysShowOverlay;
                if (!_settings.AlwaysShowOverlay) _settings.ClickThroughOverlay = false;
                _settings.Save();
                OnSettingsChanged();
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
            });
            alwaysEntry.Checked = _settings.ShowOsd && _settings.AlwaysShowOverlay;
            alwaysEntry.SeparatorBefore = true;
            items.Add(alwaysEntry);

            TrayMenuEntry ctEntry = new TrayMenuEntry("clickthrough", Lang.T("ctx.clickthrough"), "clickthrough", TrayMenuItemKind.Toggle, delegate
            {
                _settings.ShowOsd = true;
                _settings.AlwaysShowOverlay = true;
                _settings.ClickThroughOverlay = true;
                _settings.ClickThroughAllowControls = false;
                _settings.Save();
                OnSettingsChanged();
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
            });
            ctEntry.Checked = _settings.AlwaysShowOverlay && _settings.ClickThroughOverlay;
            items.Add(ctEntry);

            _trayMenu.SetEntries(items);
            _trayMenu.ShowAtCursor(screenPt);
        }

        private void ShowFullscreenQuickSettingsMenu(Point screenPt, bool fromInsideFullscreen)
        {
            _trayMenu.Accent = EffectiveAccent();
            _trayMenu.SetHeader(Lang.T("ctx.fs.title"), "F11");

            System.Collections.Generic.List<TrayMenuEntry> items = new System.Collections.Generic.List<TrayMenuEntry>();

            if (!fromInsideFullscreen)
            {
                TrayMenuEntry fsOpen = new TrayMenuEntry("fs_open", Lang.T("ctx.fs.open"), "fullscreen", TrayMenuItemKind.Action, delegate
                {
                    EnterFullscreen(false);
                });
                fsOpen.Primary = true;
                fsOpen.SeparatorBefore = true;
                items.Add(fsOpen);
            }

            FullscreenStage[] stages = new FullscreenStage[] { FullscreenStage.Cover, FullscreenStage.Vinyl, FullscreenStage.Ambient };
            string[] stageNames = new string[] { Lang.T("fs.stage.cover"), Lang.T("fs.stage.vinyl"), Lang.T("fs.stage.ambient") };
            string[] stageIcons = new string[] { "cover", "vinyl", "ambient" };
            for (int i = 0; i < 3; i++)
            {
                FullscreenStage stChoice = stages[i];
                TrayMenuEntry e = new TrayMenuEntry("fs_st_" + i, stageNames[i], stageIcons[i], TrayMenuItemKind.Radio, delegate
                {
                    _settings.FullscreenMode = stChoice;
                    _settings.Save();
                    OnSettingsChanged();
                    if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
                    if (fromInsideFullscreen && _fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible)
                        _fullscreenForm.Activate();
                });
                e.Checked = (_settings.FullscreenMode == stChoice);
                if (i == 0) e.SeparatorBefore = true;
                items.Add(e);
            }

            FullscreenBackgroundMode[] bgs = new FullscreenBackgroundMode[]
            {
                FullscreenBackgroundMode.Artwork,
                FullscreenBackgroundMode.Spinning,
                FullscreenBackgroundMode.Atmospheric
            };
            string[] bgNames = new string[] { Lang.T("fs.bg.artwork"), Lang.T("fs.bg.spinning"), Lang.T("fs.bg.atmospheric") };
            string[] bgIcons = new string[] { "cover", "vinyl", "backdrop" };
            for (int i = 0; i < 3; i++)
            {
                FullscreenBackgroundMode bgChoice = bgs[i];
                TrayMenuEntry e = new TrayMenuEntry("fs_bg_" + i, bgNames[i], bgIcons[i], TrayMenuItemKind.Radio, delegate
                {
                    _settings.FullscreenBackground = bgChoice;
                    _settings.Save();
                    OnSettingsChanged();
                    if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
                    if (fromInsideFullscreen && _fullscreenForm != null && !_fullscreenForm.IsDisposed && _fullscreenForm.Visible)
                        _fullscreenForm.Activate();
                });
                e.Checked = (_settings.FullscreenBackground == bgChoice);
                if (i == 0) e.SeparatorBefore = true;
                items.Add(e);
            }

            TrayMenuEntry allSettings = new TrayMenuEntry("fs_all", Lang.T("ctx.fs.settings"), "settings", TrayMenuItemKind.Action, delegate
            {
                OpenFullscreenSettingsTab();
            });
            allSettings.SeparatorBefore = true;
            items.Add(allSettings);

            if (fromInsideFullscreen)
            {
                TrayMenuEntry exitFs = new TrayMenuEntry("fs_exit", Lang.T("ctx.fs.exit"), "exit", TrayMenuItemKind.Danger, delegate
                {
                    if (_fullscreenForm != null && !_fullscreenForm.IsDisposed) _fullscreenForm.CloseFullscreen();
                });
                exitFs.SeparatorBefore = true;
                items.Add(exitFs);
            }

            _trayMenu.SetEntries(items);
            _trayMenu.ShowAtCursor(screenPt);
        }

        private void ShowTrayMenu()
        {
            if (_trayMenu.Visible)
            {
                _trayMenu.Dismiss();
                return;
            }
            if (_trayMenu.RecentlyClosed) return;

            string hk = Lang.HoldName(_settings.MainHold, _settings.MainHold);
            _trayMenu.Accent = EffectiveAccent();
            _trayMenu.SetHeader(Lang.T("app.title"), hk);

            System.Collections.Generic.List<TrayMenuEntry> items = new System.Collections.Generic.List<TrayMenuEntry>();

            TrayMenuEntry openEntry = new TrayMenuEntry("settings", Lang.T("tray.settings"), "settings", TrayMenuItemKind.Action, delegate { OpenSettingsWindow(); });
            openEntry.Primary = true;
            openEntry.SeparatorBefore = true;
            items.Add(openEntry);

            items.Add(new TrayMenuEntry("fullscreen", Lang.T("tray.fullscreen"), "fullscreen", TrayMenuItemKind.Action, delegate { EnterFullscreen(false); }));
            items.Add(new TrayMenuEntry("move", Lang.T("tray.move"), "move", TrayMenuItemKind.Action, delegate { _osd.EnterMoveMode(); }));
            items.Add(new TrayMenuEntry("preview", Lang.T("tray.preview"), "preview", TrayMenuItemKind.Action, delegate { _osd.ShowPreview(); }));
            items.Add(new TrayMenuEntry("reload", Lang.T("tray.reload"), "reload", TrayMenuItemKind.Action, delegate
            {
                _input.ReinstallHooks();
                _osd.ShowPreview();
            }));
            items.Add(new TrayMenuEntry("checkupd", Lang.T("upd.check"), "update", TrayMenuItemKind.Action, delegate { _updater.CheckNow(true); }));

            bool showUpd = (_updater != null && _updater.Available != null &&
                (_updater.Status == UpdateStatus.Available || _updater.Status == UpdateStatus.Error));
            if (showUpd)
            {
                items.Add(new TrayMenuEntry("update", Lang.F("upd.tray.update", _updater.Available.VersionText), "update", TrayMenuItemKind.Update, delegate { _updater.StartDownloadAndInstall(); }));
            }

            TrayMenuEntry osdEntry = new TrayMenuEntry("osd", Lang.T("tray.osd"), "overlay", TrayMenuItemKind.Toggle, delegate
            {
                _settings.ShowOsd = !_settings.ShowOsd;
                _settings.Save();
                OnSettingsChanged();
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
            });
            osdEntry.Checked = _settings.ShowOsd;
            osdEntry.SeparatorBefore = true;
            items.Add(osdEntry);

            TrayMenuEntry startupEntry = new TrayMenuEntry("startup", Lang.T("tray.startup"), "startup", TrayMenuItemKind.Toggle, delegate
            {
                AppSettings.SetStartupEnabled(!AppSettings.IsStartupEnabled());
                RefreshTrayUi();
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
            });
            startupEntry.Checked = AppSettings.IsStartupEnabled();
            items.Add(startupEntry);

            TrayMenuEntry exitEntry = new TrayMenuEntry("exit", Lang.T("tray.exit"), "exit", TrayMenuItemKind.Danger, delegate
            {
                _trayIcon.Visible = false;
                ExitThread();
            });
            exitEntry.SeparatorBefore = true;
            items.Add(exitEntry);

            _trayMenu.SetEntries(items);
            _trayMenu.ShowAtCursor(Cursor.Position);
        }

        private void RefreshTrayUi()
        {
            string hk = Lang.HoldName(_settings.MainHold, _settings.MainHold);
            string tip = Lang.F("tray.tooltip", hk);
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _trayIcon.Text = tip;
        }

        private static Icon CreateTrayIcon(Color accent)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                LiquidGlass.DrawAudialLogo(g, new RectangleF(1f, 1f, 30f, 30f), accent, true);

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon tmp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    Native.DestroyIcon(hIcon);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_postUpdateShowTimer != null)
                {
                    _postUpdateShowTimer.Stop();
                    _postUpdateShowTimer.Dispose();
                    _postUpdateShowTimer = null;
                }
                if (_startupTrimTimer != null)
                {
                    _startupTrimTimer.Stop();
                    _startupTrimTimer.Dispose();
                    _startupTrimTimer = null;
                }
                _fader.Dispose();
                _updater.Dispose();
                _albumArt.Dispose();
                _trackMonitor.Dispose();
                _input.Dispose();
                SpotifyAudioController.Shutdown();
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                if (_trayMenu != null) _trayMenu.Dispose();
                _osd.Dispose();
                if (_fullscreenForm != null) _fullscreenForm.Dispose();
                if (_settingsForm != null) _settingsForm.Dispose();
                _sharedBackdrop.Dispose();
                _uiInvoker.Dispose();
                if (_customIcon != null) _customIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
