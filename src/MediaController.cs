using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Control;

namespace SpotifyVolumeKnob
{
    public enum ShuffleModeState
    {
        Off = 0,
        On = 1,
        Smart = 2
    }

    public enum RepeatModeState
    {
        None = 0,
        List = 1,
        Track = 2
    }

    public struct PlaybackExtrasState
    {
        public bool HasSession;
        public bool ShuffleActive;
        public ShuffleModeState ShuffleMode;
        public bool ShuffleSupported;
        public RepeatModeState RepeatMode;
        public bool RepeatSupported;
    }

    public struct TrackTimeline
    {
        public bool HasTimeline;
        public double PositionSec;
        public double DurationSec;
        public DateTime LastUpdatedUtc;
    }

    /// <summary>
    /// Sends Play/Pause, Next and Previous straight to the Spotify window (WM_APPCOMMAND),
    /// so other players (YouTube in a browser etc.) are not affected. Falls back to
    /// global media keys if no Spotify window is found.
    /// </summary>
    public static class MediaController
    {
        private const uint WM_APPCOMMAND = 0x0319;
        private const int APPCOMMAND_MEDIA_NEXTTRACK = 11;
        private const int APPCOMMAND_MEDIA_PREVIOUSTRACK = 12;
        private const int APPCOMMAND_MEDIA_PLAY_PAUSE = 14;
        private static readonly object _shortcutLock = new object();

        public static void Send(ActionKind action)
        {
            int cmd;
            ushort fallbackVk;
            switch (action)
            {
                case ActionKind.PlayPause:
                    cmd = APPCOMMAND_MEDIA_PLAY_PAUSE;
                    fallbackVk = 0xB3;
                    break;
                case ActionKind.NextTrack:
                    cmd = APPCOMMAND_MEDIA_NEXTTRACK;
                    fallbackVk = 0xB0;
                    break;
                case ActionKind.PrevTrack:
                    cmd = APPCOMMAND_MEDIA_PREVIOUSTRACK;
                    fallbackVk = 0xB1;
                    break;
                default:
                    return;
            }

            IntPtr hwnd = FindSpotifyWindow();
            if (hwnd != IntPtr.Zero)
            {
                if (Native.PostMessage(hwnd, WM_APPCOMMAND, hwnd, new IntPtr(cmd << 16)))
                {
                    return;
                }
            }

            Native.SendKeyTap(fallbackVk);
        }

        /// <summary>
        /// Deterministically pauses Spotify without ever accidentally resuming a paused track.
        /// Prefers Windows SMTC TryPauseAsync() (checks PlaybackStatus == Playing first),
        /// and falls back to WM_APPCOMMAND only when SMTC is unavailable and fallbackIsPlaying is true.
        /// </summary>
        public static void PauseIfPlaying(bool fallbackIsPlaying, Action onDone)
        {
            SetPlaybackState(false, fallbackIsPlaying, onDone);
        }

        /// <summary>
        /// Deterministically resumes Spotify without ever accidentally pausing a playing track.
        /// Prefers Windows SMTC TryPlayAsync() (checks PlaybackStatus != Playing first),
        /// and falls back to WM_APPCOMMAND only when SMTC is unavailable and fallbackIsPaused is true.
        /// </summary>
        public static void ResumeIfPaused(bool fallbackIsPaused, Action onDone)
        {
            SetPlaybackState(true, fallbackIsPaused, onDone);
        }

        public static void ReadTimelineAsync(Action<TrackTimeline> onResult)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                TrackTimeline tl = new TrackTimeline();
                try
                {
                    GlobalSystemMediaTransportControlsSessionManager mgr =
                        AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (mgr != null)
                    {
                        GlobalSystemMediaTransportControlsSession session = FindSpotifySmtcSession(mgr);
                        if (session != null)
                        {
                            GlobalSystemMediaTransportControlsSessionTimelineProperties tp = session.GetTimelineProperties();
                            if (tp != null)
                            {
                                double dur = (tp.EndTime - tp.StartTime).TotalSeconds;
                                double pos = (tp.Position - tp.StartTime).TotalSeconds;
                                if (dur > 1.0)
                                {
                                    tl.HasTimeline = true;
                                    tl.DurationSec = dur;
                                    tl.PositionSec = Math.Max(0.0, Math.Min(dur, pos));
                                    DateTime updated = tp.LastUpdatedTime.UtcDateTime;
                                    tl.LastUpdatedUtc = (updated > DateTime.UtcNow.AddMinutes(-10) && updated <= DateTime.UtcNow.AddSeconds(5))
                                        ? updated : DateTime.UtcNow;
                                }
                            }
                        }
                    }
                }
                catch { }
                if (onResult != null) onResult(tl);
            });
        }

        private static void SetPlaybackState(bool wantPlay, bool fallbackAllowed, Action onDone)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool handledBySmtc = false;
                try
                {
                    GlobalSystemMediaTransportControlsSessionManager mgr =
                        AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (mgr != null)
                    {
                        GlobalSystemMediaTransportControlsSession session = FindSpotifySmtcSession(mgr);
                        if (session != null)
                        {
                            GlobalSystemMediaTransportControlsSessionPlaybackInfo pb = session.GetPlaybackInfo();
                            if (pb != null)
                            {
                                handledBySmtc = true;
                                bool isPlaying = (pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
                                if (wantPlay && !isPlaying)
                                {
                                    AwaitWinRt(session.TryPlayAsync());
                                }
                                else if (!wantPlay && isPlaying)
                                {
                                    AwaitWinRt(session.TryPauseAsync());
                                }
                            }
                        }
                    }
                }
                catch
                {
                    handledBySmtc = false;
                }

                if (!handledBySmtc && fallbackAllowed)
                {
                    Send(ActionKind.PlayPause);
                }

                if (onDone != null) onDone();
            });
        }

        public static void SeekAsync(double positionSec, Action<bool> onDone)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                try
                {
                    GlobalSystemMediaTransportControlsSessionManager mgr = AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (mgr != null)
                    {
                        GlobalSystemMediaTransportControlsSession session = FindSpotifySmtcSession(mgr);
                        if (session != null)
                        {
                            long ticks = (long)Math.Round(Math.Max(0.0, positionSec) * 10000000.0);
                            ok = AwaitWinRt(session.TryChangePlaybackPositionAsync(ticks));
                        }
                    }
                }
                catch { }
                if (onDone != null) onDone(ok);
            });
        }

        private static PlaybackExtrasState ReadExtrasFromSession(GlobalSystemMediaTransportControlsSession session)
        {
            PlaybackExtrasState state = new PlaybackExtrasState();
            if (session == null) return state;
            try
            {
                GlobalSystemMediaTransportControlsSessionPlaybackInfo pb = session.GetPlaybackInfo();
                if (pb == null) return state;
                state.HasSession = true;
                if (pb.IsShuffleActive.HasValue)
                {
                    state.ShuffleActive = pb.IsShuffleActive.Value;
                    state.ShuffleMode = state.ShuffleActive ? ShuffleModeState.On : ShuffleModeState.Off;
                }
                if (pb.AutoRepeatMode.HasValue)
                {
                    switch (pb.AutoRepeatMode.Value)
                    {
                        case MediaPlaybackAutoRepeatMode.List: state.RepeatMode = RepeatModeState.List; break;
                        case MediaPlaybackAutoRepeatMode.Track: state.RepeatMode = RepeatModeState.Track; break;
                        default: state.RepeatMode = RepeatModeState.None; break;
                    }
                }
                if (pb.Controls != null)
                {
                    state.ShuffleSupported = pb.Controls.IsShuffleEnabled;
                    state.RepeatSupported = pb.Controls.IsRepeatEnabled;
                }
            }
            catch { }
            return state;
        }

        public static void ReadPlaybackExtrasAsync(Action<PlaybackExtrasState> onResult)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                PlaybackExtrasState st = new PlaybackExtrasState();
                try
                {
                    GlobalSystemMediaTransportControlsSessionManager mgr = AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (mgr != null)
                    {
                        st = ReadExtrasFromSession(FindSpotifySmtcSession(mgr));
                    }
                }
                catch { }
                if (onResult != null) onResult(st);
            });
        }

        public static void ToggleShuffleAsync(bool desiredActive, Action<PlaybackExtrasState> onResult)
        {
            CycleShuffleAsync(desiredActive ? ShuffleModeState.On : ShuffleModeState.Off, onResult);
        }

        /// <summary>
        /// Cycles Spotify's native Shuffle modes (Off -> Shuffle -> Smart Shuffle -> Off) via Spotify Desktop's
        /// official Ctrl+S shortcut (serialized safely so rapid clicks never collide), falling back to SMTC
        /// when no Spotify window is available, then verifying actual SMTC shuffle state to auto-detect whether
        /// Spotify entered Smart Shuffle or turned Off.
        /// </summary>
        public static void CycleShuffleAsync(ShuffleModeState desiredMode, Action<PlaybackExtrasState> onResult)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                PlaybackExtrasState st = new PlaybackExtrasState();
                try
                {
                    bool sentShortcut = SendSpotifyShortcut(0x11, 0, 0x53); // Ctrl + S
                    if (sentShortcut)
                    {
                        Thread.Sleep(95);
                    }

                    GlobalSystemMediaTransportControlsSessionManager mgr = AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (mgr != null)
                    {
                        GlobalSystemMediaTransportControlsSession session = FindSpotifySmtcSession(mgr);
                        if (session != null)
                        {
                            if (!sentShortcut)
                            {
                                AwaitWinRt(session.TryChangeShuffleActiveAsync(desiredMode != ShuffleModeState.Off));
                                Thread.Sleep(70);
                            }
                            st = ReadExtrasFromSession(session);
                            if (st.HasSession)
                            {
                                if (!st.ShuffleActive)
                                {
                                    st.ShuffleMode = ShuffleModeState.Off;
                                }
                                else if (desiredMode == ShuffleModeState.Smart)
                                {
                                    st.ShuffleMode = ShuffleModeState.Smart;
                                }
                                else
                                {
                                    st.ShuffleMode = ShuffleModeState.On;
                                }
                            }
                        }
                    }
                }
                catch { }
                if (onResult != null) onResult(st);
            });
        }

        public static void SetRepeatModeAsync(RepeatModeState mode, Action<PlaybackExtrasState> onResult)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                PlaybackExtrasState st = new PlaybackExtrasState();
                try
                {
                    GlobalSystemMediaTransportControlsSessionManager mgr = AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                    if (mgr != null)
                    {
                        GlobalSystemMediaTransportControlsSession session = FindSpotifySmtcSession(mgr);
                        if (session != null)
                        {
                            MediaPlaybackAutoRepeatMode target = MediaPlaybackAutoRepeatMode.None;
                            if (mode == RepeatModeState.List) target = MediaPlaybackAutoRepeatMode.List;
                            else if (mode == RepeatModeState.Track) target = MediaPlaybackAutoRepeatMode.Track;
                            AwaitWinRt(session.TryChangeAutoRepeatModeAsync(target));
                            Thread.Sleep(70);
                            st = ReadExtrasFromSession(session);
                        }
                    }
                }
                catch { }
                if (onResult != null) onResult(st);
            });
        }

        /// <summary>
        /// Triggers Spotify Desktop's official Like / Save to Liked Songs shortcut (Alt+Shift+B)
        /// by briefly routing focus to the Spotify window and immediately restoring the prior window.
        /// </summary>
        public static void ToggleLikeAsync(Action<bool> onDone)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = SendSpotifyShortcut(0x12, 0x10, 0x42); // Alt + Shift + B
                if (onDone != null) onDone(ok);
            });
        }

        private static bool SendSpotifyShortcut(ushort mod1, ushort mod2, ushort vk)
        {
            lock (_shortcutLock)
            {
                try
                {
                    IntPtr spotifyHwnd = FindSpotifyWindow();
                    if (spotifyHwnd == IntPtr.Zero || !Native.IsWindow(spotifyHwnd)) return false;

                    IntPtr prevFg = Native.GetForegroundWindow();
                    bool alreadyFg = (prevFg == spotifyHwnd);
                    bool wasMinimized = Native.IsIconic(spotifyHwnd);

                    uint curTid = Native.GetCurrentThreadId();
                    uint fgPid;
                    uint fgTid = (prevFg != IntPtr.Zero) ? Native.GetWindowThreadProcessId(prevFg, out fgPid) : 0;
                    uint spPid;
                    uint spTid = Native.GetWindowThreadProcessId(spotifyHwnd, out spPid);

                    if (!alreadyFg)
                    {
                        if (fgTid != 0 && fgTid != curTid) Native.AttachThreadInput(curTid, fgTid, true);
                        if (spTid != 0 && spTid != curTid) Native.AttachThreadInput(curTid, spTid, true);
                        try
                        {
                            if (wasMinimized)
                            {
                                Native.ShowWindow(spotifyHwnd, Native.SW_RESTORE);
                                Thread.Sleep(55);
                            }
                            Native.SetForegroundWindow(spotifyHwnd);
                        }
                        finally
                        {
                            if (spTid != 0 && spTid != curTid) Native.AttachThreadInput(curTid, spTid, false);
                            if (fgTid != 0 && fgTid != curTid) Native.AttachThreadInput(curTid, fgTid, false);
                        }
                        Thread.Sleep(50);
                    }

                    if (mod2 != 0) Native.SendKeyCombo(mod1, mod2, vk);
                    else Native.SendKeyCombo(mod1, vk);

                    if (!alreadyFg)
                    {
                        Thread.Sleep(55);
                        if (wasMinimized)
                        {
                            Native.ShowWindow(spotifyHwnd, Native.SW_MINIMIZE);
                        }
                        if (prevFg != IntPtr.Zero && Native.IsWindow(prevFg))
                        {
                            uint pPid;
                            uint pTid = Native.GetWindowThreadProcessId(prevFg, out pPid);
                            if (pTid != 0 && pTid != curTid) Native.AttachThreadInput(curTid, pTid, true);
                            try { Native.SetForegroundWindow(prevFg); }
                            finally { if (pTid != 0 && pTid != curTid) Native.AttachThreadInput(curTid, pTid, false); }
                        }
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        private static GlobalSystemMediaTransportControlsSession FindSpotifySmtcSession(GlobalSystemMediaTransportControlsSessionManager mgr)
        {
            try
            {
                IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions = mgr.GetSessions();
                if (sessions != null)
                {
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        string id = sessions[i].SourceAppUserModelId ?? "";
                        if (id.IndexOf("Spotify", StringComparison.OrdinalIgnoreCase) >= 0) return sessions[i];
                    }
                }
                GlobalSystemMediaTransportControlsSession cur = mgr.GetCurrentSession();
                if (cur != null)
                {
                    string id = cur.SourceAppUserModelId ?? "";
                    if (id.IndexOf("Spotify", StringComparison.OrdinalIgnoreCase) >= 0) return cur;
                }
            }
            catch { }
            return null;
        }

        private static T AwaitWinRt<T>(IAsyncOperation<T> op)
        {
            if (op == null) return default(T);
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            using (ManualResetEvent ev = new ManualResetEvent(false))
            {
                op.Completed = delegate { try { ev.Set(); } catch { } };
                if (op.Status == AsyncStatus.Started) ev.WaitOne(2500);
            }
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            return default(T);
        }

        private static IntPtr FindSpotifyWindow()
        {
            HashSet<uint> pids = new HashSet<uint>();
            try
            {
                Process[] procs = Process.GetProcessesByName("Spotify");
                for (int i = 0; i < procs.Length; i++)
                {
                    pids.Add((uint)procs[i].Id);
                    procs[i].Dispose();
                }
            }
            catch { }

            if (pids.Count == 0) return IntPtr.Zero;

            IntPtr titled = IntPtr.Zero;
            IntPtr anyChrome = IntPtr.Zero;
            StringBuilder cls = new StringBuilder(256);

            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid)) return true;

                cls.Length = 0;
                Native.GetClassName(h, cls, cls.Capacity);
                string className = cls.ToString();
                bool isMain = className.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) ||
                              className.Equals("SpotifyMainWindow", StringComparison.Ordinal);
                if (!isMain) return true;

                if (anyChrome == IntPtr.Zero) anyChrome = h;
                if (Native.GetWindowTextLength(h) > 0)
                {
                    titled = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return titled != IntPtr.Zero ? titled : anyChrome;
        }
    }
}
