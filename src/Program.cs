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
        private readonly DarkMenuRenderer _menuRenderer;
        private Icon _customIcon;
        private Color _lastTrayAccent = Color.Empty;
        private SettingsForm _settingsForm;
        private System.Windows.Forms.Timer _startupTrimTimer;

        private ToolStripMenuItem _headerItem;
        private ToolStripMenuItem _openSettingsItem;
        private ToolStripMenuItem _moveOverlayItem;
        private ToolStripMenuItem _previewItem;
        private ToolStripMenuItem _reloadHooksItem;
        private ToolStripMenuItem _checkUpdatesItem;
        private ToolStripMenuItem _updateAvailableItem;
        private ToolStripMenuItem _osdItem;
        private ToolStripMenuItem _startupItem;
        private ToolStripMenuItem _exitItem;

        public TrayAppContext(float dpi, bool justUpdated)
        {
            _dpi = dpi;
            _settings = AppSettings.LoadWithRecovery(dpi, justUpdated);
            Lang.Current = _settings.Language;

            // Hidden control on the UI thread for safe BeginInvoke from the input hook thread
            _uiInvoker = new Control();
            IntPtr handle = _uiInvoker.Handle;

            _sharedBackdrop = new BackdropCapture(1.32f);
            _osd = new VolumeOsdForm(_dpi, _sharedBackdrop);
            _osd.ApplyAppearance(_settings.Accent, _settings.OsdScalePercent, _settings.AutoHideMs, _settings.ShowTrackInfo, _settings.IconMode, _settings.UseCoverColor, _settings.PlaybackControlsMode, _settings.SongProgressMode, _settings.AlwaysShowOverlay, _settings.AudioSensitivityPercent);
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
            _updater.StateChanged += RefreshTrayUi;
            _updater.UpdateFound += delegate(UpdateInfo info)
            {
                _trayIcon.ShowBalloonTip(4000, Lang.T("app.title"), Lang.F("upd.found", info.VersionText), ToolTipIcon.Info);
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

            _menuRenderer = new DarkMenuRenderer(_settings.Accent);
            _customIcon = CreateTrayIcon(_settings.Accent);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = _customIcon;
            _trayIcon.ContextMenuStrip = BuildContextMenu();
            _trayIcon.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ToggleSettingsFlyout();
            };
            _trayIcon.DoubleClick += delegate { OpenSettingsWindow(); };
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
                if (!_osd.IsOverlayVisible && (_settingsForm == null || _settingsForm.IsDisposed || !_settingsForm.Visible))
                {
                    _sharedBackdrop.ReleaseAll();
                    MemoryOptimizer.TrimIdle(true);
                }
            };
            _startupTrimTimer.Start();
        }

        private void OnWindowHiddenIdle()
        {
            if (!_osd.IsOverlayVisible && (_settingsForm == null || _settingsForm.IsDisposed || !_settingsForm.Visible))
            {
                _sharedBackdrop.ReleaseAll();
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
            _menuRenderer.Accent = eff;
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
            _input.Configure(_settings.Bindings, _settings.MainHold, _settings.MouseWheelEnabled);
            _osd.ApplyAppearance(_settings.Accent, _settings.OsdScalePercent, _settings.AutoHideMs, _settings.ShowTrackInfo, _settings.IconMode, _settings.UseCoverColor, _settings.PlaybackControlsMode, _settings.SongProgressMode, _settings.AlwaysShowOverlay, _settings.AudioSensitivityPercent);
            if (_settings.ShowOsd && _settings.AlwaysShowOverlay) _osd.EnsureAlwaysVisible();
            else if (!_settings.ShowOsd && _osd.IsOverlayVisible) _osd.HideImmediately();
            _osd.RefreshLanguage();
            UpdateTrayAccent();

            RefreshTrayUi();
        }

        private ContextMenuStrip BuildContextMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = _menuRenderer;
            menu.BackColor = Color.FromArgb(22, 24, 30);
            menu.ForeColor = Color.FromArgb(240, 242, 248);
            menu.Font = new Font("Segoe UI", 9.0f, FontStyle.Regular);
            menu.ShowImageMargin = true;
            menu.Padding = new Padding(4, 6, 4, 6);

            _headerItem = new ToolStripMenuItem();
            _headerItem.Enabled = false;
            _headerItem.Font = new Font("Segoe UI Semibold", 9.0f, FontStyle.Regular);
            menu.Items.Add(_headerItem);
            menu.Items.Add(new ToolStripSeparator());

            _openSettingsItem = new ToolStripMenuItem();
            _openSettingsItem.Font = new Font("Segoe UI Semibold", 9.0f, FontStyle.Regular);
            _openSettingsItem.Click += delegate { OpenSettingsWindow(); };
            menu.Items.Add(_openSettingsItem);

            _moveOverlayItem = new ToolStripMenuItem();
            _moveOverlayItem.Click += delegate { _osd.EnterMoveMode(); };
            menu.Items.Add(_moveOverlayItem);

            _previewItem = new ToolStripMenuItem();
            _previewItem.Click += delegate { _osd.ShowPreview(); };
            menu.Items.Add(_previewItem);

            _reloadHooksItem = new ToolStripMenuItem();
            _reloadHooksItem.Click += delegate
            {
                _input.ReinstallHooks();
                _osd.ShowPreview();
            };
            menu.Items.Add(_reloadHooksItem);

            _checkUpdatesItem = new ToolStripMenuItem();
            _checkUpdatesItem.Click += delegate { _updater.CheckNow(true); };
            menu.Items.Add(_checkUpdatesItem);

            _updateAvailableItem = new ToolStripMenuItem();
            _updateAvailableItem.Font = new Font("Segoe UI Semibold", 9.0f, FontStyle.Regular);
            _updateAvailableItem.Visible = false;
            _updateAvailableItem.Click += delegate { _updater.StartDownloadAndInstall(); };
            menu.Items.Add(_updateAvailableItem);

            menu.Items.Add(new ToolStripSeparator());

            _osdItem = new ToolStripMenuItem();
            _osdItem.Click += delegate
            {
                _settings.ShowOsd = !_settings.ShowOsd;
                _settings.Save();
                OnSettingsChanged();
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
            };
            menu.Items.Add(_osdItem);

            _startupItem = new ToolStripMenuItem();
            _startupItem.Click += delegate
            {
                AppSettings.SetStartupEnabled(!AppSettings.IsStartupEnabled());
                RefreshTrayUi();
                if (_settingsForm != null && !_settingsForm.IsDisposed) _settingsForm.SyncFromSettings();
            };
            menu.Items.Add(_startupItem);

            menu.Items.Add(new ToolStripSeparator());

            _exitItem = new ToolStripMenuItem();
            _exitItem.Click += delegate
            {
                _trayIcon.Visible = false;
                ExitThread();
            };
            menu.Items.Add(_exitItem);

            return menu;
        }

        private void RefreshTrayUi()
        {
            string hk = Lang.HoldName(_settings.MainHold, _settings.MainHold);
            _headerItem.Text = Lang.F("tray.header", hk);
            _openSettingsItem.Text = Lang.T("tray.settings");
            _moveOverlayItem.Text = Lang.T("tray.move");
            _previewItem.Text = Lang.T("tray.preview");
            _reloadHooksItem.Text = Lang.T("tray.reload");
            _checkUpdatesItem.Text = Lang.T("upd.check");
            bool showUpd = (_updater != null && _updater.Available != null &&
                (_updater.Status == UpdateStatus.Available || _updater.Status == UpdateStatus.Error));
            _updateAvailableItem.Visible = showUpd;
            if (showUpd)
            {
                _updateAvailableItem.Text = Lang.F("upd.tray.update", _updater.Available.VersionText);
            }
            _osdItem.Text = Lang.T("tray.osd");
            _osdItem.Checked = _settings.ShowOsd;
            _startupItem.Text = Lang.T("tray.startup");
            _startupItem.Checked = AppSettings.IsStartupEnabled();
            _exitItem.Text = Lang.T("tray.exit");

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
                _osd.Dispose();
                if (_settingsForm != null) _settingsForm.Dispose();
                _sharedBackdrop.Dispose();
                _uiInvoker.Dispose();
                if (_customIcon != null) _customIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public Color Accent { get; set; }

        public DarkMenuRenderer(Color accent) : base(new DarkColorTable())
        {
            Accent = accent;
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            RectangleF r = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);

            if (e.Item.Selected && e.Item.Enabled)
            {
                using (GraphicsPath path = Gfx.RoundRect(r, 7f))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(46, 50, 62)))
                {
                    g.FillPath(b, path);
                }
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Gfx.Lighten(Accent, 0.15f) : Color.FromArgb(240, 242, 248);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            using (Pen p = new Pen(Accent, 2.1f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawLine(p, r.Left + 3, r.Top + r.Height / 2, r.Left + 6, r.Bottom - 4);
                g.DrawLine(p, r.Left + 6, r.Bottom - 4, r.Right - 3, r.Top + 4);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (Pen p = new Pen(Color.FromArgb(44, 47, 56), 1f))
            {
                int y = e.Item.Height / 2;
                e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
            }
        }
    }

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Color.FromArgb(22, 24, 30); } }
        public override Color ImageMarginGradientBegin { get { return Color.FromArgb(22, 24, 30); } }
        public override Color ImageMarginGradientMiddle { get { return Color.FromArgb(22, 24, 30); } }
        public override Color ImageMarginGradientEnd { get { return Color.FromArgb(22, 24, 30); } }
        public override Color MenuBorder { get { return Color.FromArgb(52, 56, 68); } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
    }
}
