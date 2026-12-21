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

            _albumArt = new AlbumArtProvider(_uiInvoker);
            _albumArt.ArtLoaded += OnAlbumArtLoaded;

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

        private void OnTrackChanged(TrackInfo info, int direction)
        {
            bool pop = _settings.ShowOsd && _settings.ShowTrackInfo && _settings.ShowOnTrackChange;
            _osd.UpdateTrack(info, direction, pop);
            _albumArt.RequestForTrack(info, false);
            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                _settingsForm.UpdateLiveTrack(info, null);
                _settingsForm.SyncFromSettings();
            }
        }

        private void OnPlaybackStateChanged(TrackInfo info)
        {
            _osd.UpdateTrack(info, 1, false);
            if (_settingsForm != null && !_settingsForm.IsDisposed)
            {
                _settingsForm.UpdateLiveTrack(info, null);
            }
            if (info.HasTrack && info.IsPlaying)
            {
                _albumArt.RequestForTrack(info, false);
            }
        }

        private void OnAlbumArtLoaded(AlbumArtResult res)
        {
            bool settingsVisible = _settingsForm != null && !_settingsForm.IsDisposed && _settingsForm.Visible;
            Bitmap coverCopy = null;
            if (settingsVisible && res.Cover != null)
            {
                try { coverCopy = (Bitmap)res.Cover.Clone(); } catch { }
            }
            _osd.SetAlbumArt(res.Cover, res.HasColor, res.DominantColor);
            UpdateTrayAccent();
            if (settingsVisible)
            {
                _settingsForm.UpdateLiveTrack(_trackMonitor.Current, coverCopy);
                _settingsForm.SyncFromSettings();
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
                            if (_settings.ShowOsd) _osd.ShowVolume(prev);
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
                            if (_settings.ShowOsd) _osd.ShowVolume(st);
                            if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(st);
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
                            if (_settings.ShowOsd) _osd.ShowVolume(st);
                            if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(st);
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
                            if (_settings.ShowOsd) _osd.ShowVolume(prev);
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
                            if (_settings.ShowOsd) _osd.ShowVolume(st);
                            if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(st);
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
                            if (_settings.ShowOsd) _osd.ShowVolume(st);
                            if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(st);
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
                        if (_settings.ShowOsd) _osd.ShowVolume(st);
                        if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(st);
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
                            if (_settings.ShowOsd) _osd.ShowPreset(prev);
                            break;
                        }

                        SpotifyAudioState targetState = new SpotifyAudioState();
                        targetState.Found = true;
                        targetState.Volume = level;
                        targetState.Muted = (level <= 0.005f) && prev.Muted;

                        if (_settings.ShowOsd) _osd.ShowPreset(targetState);
                        if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.UpdateLiveVolume(targetState);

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
                        if (_settings.ShowOsd)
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
                if (_trackMonitor.Current.HasTrack)
                {
                    _settingsForm.UpdateLiveTrack(_trackMonitor.Current, null);
                }
            }
        }

        private void ToggleSettingsFlyout()
        {
            EnsureSettingsForm();
            _settingsForm.ToggleFlyout();
        }

        private void OpenSettingsWindow()
        {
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
            if (_settings.ShowOsd && _settings.AlwaysShowOverlay) _osd.EnsureAlwaysVisible();
            else if (!_settings.ShowOsd && _osd.IsOverlayVisible) _osd.HideImmediately();
            _osd.RefreshLanguage();
            UpdateTrayAccent();

            RefreshTrayUi();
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

                LiquidGlass.DrawOrb(g, new RectangleF(1, 1, 30, 30), accent, 1f);

                Color fg = Gfx.ContrastText(accent);
                using (Pen pen = new Pen(Color.FromArgb(230, fg), 2.5f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawArc(pen, 7, 8, 18, 11, 222, 96);
                    g.DrawArc(pen, 9, 13, 14, 9, 222, 96);
                    g.DrawArc(pen, 11, 18, 10, 7, 222, 96);
                }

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
                if (_settingsForm != null) _settingsForm.Dispose();
                _sharedBackdrop.Dispose();
                _uiInvoker.Dispose();
                if (_customIcon != null) _customIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
