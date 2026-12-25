using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Windows.Automation;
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
        public bool ShuffleModeKnown;
        public bool ShuffleSupported;
        public RepeatModeState RepeatMode;
        public bool RepeatSupported;
        public bool LikedKnown;
        public bool IsLiked;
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
        private static readonly object _uiaLock = new object();
        private static IntPtr _uiaCachedHwnd;
        private static IntPtr _uiaLastWakeHwnd;
        private static AutomationElement _uiaNowPlayingBar;
        private static AutomationElement _uiaNowPlayingWidget;
        private static AutomationElement _uiaPlayerControls;
        private static DateTime _uiaLastFailUtc = DateTime.MinValue;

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
            ReadPlaybackExtrasAsync(null, onResult);
        }

        public static void ReadPlaybackExtrasAsync(string expectedTitle, Action<PlaybackExtrasState> onResult)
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

                try
                {
                    IntPtr spotifyHwnd = FindSpotifyWindow();
                    bool likedKnown;
                    bool isLiked;
                    if (TryReadSpotifyLikeState(spotifyHwnd, expectedTitle, false, out likedKnown, out isLiked) && likedKnown)
                    {
                        st.LikedKnown = true;
                        st.IsLiked = isLiked;
                    }

                    ShuffleModeState uiShuffle;
                    if (TryReadSpotifyShuffleState(spotifyHwnd, false, out uiShuffle))
                    {
                        st.HasSession = true;
                        st.ShuffleModeKnown = true;
                        st.ShuffleMode = uiShuffle;
                        st.ShuffleActive = (uiShuffle != ShuffleModeState.Off);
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
        /// Cycles Spotify's native Shuffle modes (Off -> Shuffle -> Smart Shuffle -> Off) by directly invoking
        /// Spotify Desktop's Shuffle button via UI Automation InvokePattern (zero focus steal, works even when
        /// minimized, and truly activates Smart Shuffle unlike Ctrl+S which only toggles 2-state Shuffle).
        /// Falls back to Ctrl+S / SMTC only when Spotify's UIA button is unavailable.
        /// </summary>
        public static void CycleShuffleAsync(ShuffleModeState desiredMode, Action<PlaybackExtrasState> onResult)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                PlaybackExtrasState st = new PlaybackExtrasState();
                try
                {
                    IntPtr spotifyHwnd = FindSpotifyWindow();
                    ShuffleModeState uiShuffle;
                    bool invokedUia = TryInvokeSpotifyShuffle(spotifyHwnd, out uiShuffle);

                    if (!invokedUia)
                    {
                        // Never pop Spotify's window up on screen: fall back cleanly to silent Windows SMTC
                        GlobalSystemMediaTransportControlsSessionManager mgr = AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                        if (mgr != null)
                        {
                            GlobalSystemMediaTransportControlsSession session = FindSpotifySmtcSession(mgr);
                            if (session != null)
                            {
                                AwaitWinRt(session.TryChangeShuffleActiveAsync(desiredMode != ShuffleModeState.Off));
                                Thread.Sleep(70);
                                st = ReadExtrasFromSession(session);
                                if (st.HasSession)
                                {
                                    if (!st.ShuffleActive) st.ShuffleMode = ShuffleModeState.Off;
                                    else if (desiredMode == ShuffleModeState.Smart) st.ShuffleMode = ShuffleModeState.Smart;
                                    else st.ShuffleMode = ShuffleModeState.On;
                                }
                            }
                        }
                    }
                    else
                    {
                        // Also grab current Repeat state from SMTC without overwriting authoritative UIA ShuffleMode
                        try
                        {
                            GlobalSystemMediaTransportControlsSessionManager mgr = AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                            if (mgr != null)
                            {
                                st = ReadExtrasFromSession(FindSpotifySmtcSession(mgr));
                            }
                        }
                        catch { }

                        st.HasSession = true;
                        st.ShuffleModeKnown = true;
                        st.ShuffleMode = uiShuffle;
                        st.ShuffleActive = (uiShuffle != ShuffleModeState.Off);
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
                    ShuffleModeState uiShuffle;
                    if (TryReadSpotifyShuffleState(FindSpotifyWindow(), false, out uiShuffle))
                    {
                        st.HasSession = true;
                        st.ShuffleModeKnown = true;
                        st.ShuffleMode = uiShuffle;
                        st.ShuffleActive = (uiShuffle != ShuffleModeState.Off);
                    }
                }
                catch { }
                if (onResult != null) onResult(st);
            });
        }

        /// <summary>
        /// Triggers Spotify Desktop's official Like / Save to Liked Songs shortcut (Alt+Shift+B)
        /// by briefly routing focus to the Spotify window and immediately restoring the prior window,
        /// then verifying the real post-toggle Liked state via Spotify's UI Automation tree.
        /// </summary>
        public static void ToggleLikeAsync(Action<bool> onDone)
        {
            ToggleLikeAsync(null, null, delegate(bool ok, bool likedKnown, bool isLiked)
            {
                if (onDone != null) onDone(ok);
            });
        }

        public static void ToggleLikeAsync(string expectedTitle, bool? desiredLiked, Action<bool, bool, bool> onDone)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                bool afterKnown = false;
                bool afterLiked = false;

                lock (_shortcutLock)
                {
                    try
                    {
                        IntPtr spotifyHwnd = FindSpotifyWindow();
                        if (spotifyHwnd != IntPtr.Zero && Native.IsWindow(spotifyHwnd))
                        {
                            // Primary path: invoke Spotify's real Like button directly via UI Automation
                            // (zero focus steal, zero window restore/minimize flicker!).
                            bool uiaHandled = TryInvokeSpotifyLikeButton(spotifyHwnd, expectedTitle, desiredLiked, out ok, out afterKnown, out afterLiked);

                            if (!uiaHandled)
                            {
                                IntPtr prevFg = Native.GetForegroundWindow();
                                bool alreadyFg = (prevFg == spotifyHwnd);
                                bool wasMinimized = Native.IsIconic(spotifyHwnd);

                                bool beforeKnown = false;
                                bool beforeLiked = false;
                                TryReadSpotifyLikeState(spotifyHwnd, expectedTitle, false, out beforeKnown, out beforeLiked);

                                if (desiredLiked.HasValue && beforeKnown && beforeLiked == desiredLiked.Value)
                                {
                                    ok = true;
                                    afterKnown = true;
                                    afterLiked = beforeLiked;
                                }
                                else
                                {
                                    uint curTid = Native.GetCurrentThreadId();
                                    uint fgPid;
                                    uint fgTid = (prevFg != IntPtr.Zero) ? Native.GetWindowThreadProcessId(prevFg, out fgPid) : 0;
                                    uint spPid;
                                    uint spTid = Native.GetWindowThreadProcessId(spotifyHwnd, out spPid);

                                    int prevEx = 0;
                                    bool hidWindow = false;
                                    try
                                    {
                                        if (!alreadyFg)
                                        {
                                            // Keep Spotify 100% invisible while briefly routing Alt+Shift+B so it NEVER flashes/pops up!
                                            hidWindow = Native.BeginInvisibleWindow(spotifyHwnd, out prevEx);
                                            if (fgTid != 0 && fgTid != curTid) Native.AttachThreadInput(curTid, fgTid, true);
                                            if (spTid != 0 && spTid != curTid) Native.AttachThreadInput(curTid, spTid, true);
                                            try
                                            {
                                                if (wasMinimized)
                                                {
                                                    Native.ShowWindow(spotifyHwnd, Native.SW_RESTORE);
                                                    Thread.Sleep(110);
                                                }
                                                Native.SetForegroundWindow(spotifyHwnd);
                                            }
                                            finally
                                            {
                                                if (spTid != 0 && spTid != curTid) Native.AttachThreadInput(curTid, spTid, false);
                                                if (fgTid != 0 && fgTid != curTid) Native.AttachThreadInput(curTid, fgTid, false);
                                            }
                                            Thread.Sleep(70);
                                        }

                                        if (wasMinimized && !beforeKnown)
                                        {
                                            for (int r = 0; r < 2 && !beforeKnown; r++)
                                            {
                                                TryReadSpotifyLikeState(spotifyHwnd, expectedTitle, true, out beforeKnown, out beforeLiked);
                                                if (!beforeKnown) Thread.Sleep(75);
                                            }
                                        }

                                        if (desiredLiked.HasValue && beforeKnown && beforeLiked == desiredLiked.Value)
                                        {
                                            ok = true;
                                            afterKnown = true;
                                            afterLiked = beforeLiked;
                                        }
                                        else
                                        {
                                            Native.SendKeyCombo(0x12, 0x10, 0x42); // Alt + Shift + B
                                            ok = true;

                                            int[] waits = wasMinimized ? new int[] { 100, 120, 150 } : new int[] { 80, 110, 150 };
                                            for (int w = 0; w < waits.Length; w++)
                                            {
                                                Thread.Sleep(waits[w]);
                                                bool k, l;
                                                if (TryReadSpotifyLikeState(spotifyHwnd, expectedTitle, true, out k, out l) && k)
                                                {
                                                    if (!beforeKnown || l != beforeLiked)
                                                    {
                                                        afterKnown = true;
                                                        afterLiked = l;
                                                        break;
                                                    }
                                                }
                                            }
                                        }

                                        if (!alreadyFg)
                                        {
                                            if (!wasMinimized && !(desiredLiked.HasValue && beforeKnown && beforeLiked == desiredLiked.Value))
                                            {
                                                Thread.Sleep(55);
                                            }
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
                                    }
                                    finally
                                    {
                                        if (hidWindow)
                                        {
                                            Native.EndInvisibleWindow(spotifyHwnd, prevEx);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        ok = false;
                    }
                }

                if (onDone != null) onDone(ok, afterKnown, afterLiked);
            });
        }

        /// <summary>
        /// Reads the real live Liked / Saved state of the currently playing song straight from
        /// Spotify Desktop's Now Playing Bar via cached Windows UI Automation (~0-4ms repeat cost).
        /// </summary>
        public static bool TryReadSpotifyLikeState(IntPtr hwnd, string expectedTitle, bool forceRetry, out bool likedKnown, out bool isLiked)
        {
            likedKnown = false;
            isLiked = false;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;

            lock (_uiaLock)
            {
                try
                {
                    AutomationElement widget = EnsureSpotifyNowPlayingWidget(hwnd, forceRetry);
                    if (widget == null) return false;

                    // Guard against stale DOM during track skips or while Spotify is minimized
                    if (!string.IsNullOrEmpty(expectedTitle))
                    {
                        string widgetName = "";
                        try { widgetName = widget.Current.Name ?? ""; } catch { }
                        string needle = expectedTitle.Trim().Replace('\u2019', '\'');
                        string hay = widgetName.Replace('\u2019', '\'');
                        if (hay.Length > 0 && needle.Length > 0 &&
                            hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            int cut = Math.Min(needle.Length, 10);
                            if (cut < 4 || hay.IndexOf(needle.Substring(0, cut), StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                return false;
                            }
                        }
                    }

                    Condition condBtns = new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));

                    AutomationElementCollection btns = widget.FindAll(TreeScope.Descendants, condBtns);
                    if (btns == null || btns.Count == 0)
                    {
                        // Cached widget may have gone stale after Spotify reload
                        ClearUiaCache();
                        return false;
                    }

                    AutomationElement likeBtn = null;
                    for (int i = 0; i < btns.Count; i++)
                    {
                        AutomationElement b = btns[i];
                        string cls = "";
                        string nm = "";
                        try
                        {
                            cls = b.Current.ClassName ?? "";
                            nm = b.Current.Name ?? "";
                        }
                        catch { continue; }

                        if (ContainsIgnoreCase(cls, "coverArt") ||
                            ContainsIgnoreCase(cls, "spicetify") ||
                            ContainsIgnoreCase(cls, "SpicyLyrics") ||
                            ContainsIgnoreCase(cls, "custom") ||
                            ContainsIgnoreCase(cls, "context-item-link"))
                        {
                            continue;
                        }

                        if (ContainsIgnoreCase(nm, "ausblenden") ||
                            ContainsIgnoreCase(nm, "hide") ||
                            ContainsIgnoreCase(nm, "dislike") ||
                            ContainsIgnoreCase(nm, "ansicht") ||
                            ContainsIgnoreCase(nm, "expand") ||
                            ContainsIgnoreCase(nm, "collapse") ||
                            ContainsIgnoreCase(nm, "miniplayer") ||
                            ContainsIgnoreCase(nm, "picture-in-picture") ||
                            ContainsIgnoreCase(nm, "bild-in-bild"))
                        {
                            continue;
                        }

                        if (ContainsIgnoreCase(cls, "addButton") || ContainsIgnoreCase(cls, "heart"))
                        {
                            likeBtn = b;
                            break;
                        }

                        // In modern Spotify Desktop, the Save/Like button is the rightmost tertiary button in the widget
                        likeBtn = b;
                    }

                    if (likeBtn == null) return false;

                    object pat;
                    if (likeBtn.TryGetCurrentPattern(TogglePattern.Pattern, out pat) && pat is TogglePattern)
                    {
                        ToggleState ts = ((TogglePattern)pat).Current.ToggleState;
                        isLiked = (ts == ToggleState.On);
                        likedKnown = true;
                        return true;
                    }

                    string likeCls = "";
                    string likeName = "";
                    try
                    {
                        likeCls = likeBtn.Current.ClassName ?? "";
                        likeName = likeBtn.Current.Name ?? "";
                    }
                    catch { return false; }

                    // Primary check: Spotify Encore semantic color class (language-independent & Spicetify-safe)
                    if (ContainsIgnoreCase(likeCls, "bright-accent") ||
                        ContainsIgnoreCase(likeCls, "addButton-active") ||
                        ContainsIgnoreCase(likeCls, "--active"))
                    {
                        isLiked = true;
                        likedKnown = true;
                        return true;
                    }
                    if (ContainsIgnoreCase(likeCls, "subdued"))
                    {
                        isLiked = false;
                        likedKnown = true;
                        return true;
                    }

                    // Fallback check: localized button label
                    if (ContainsIgnoreCase(likeName, "remove") ||
                        ContainsIgnoreCase(likeName, "entfernen") ||
                        ContainsIgnoreCase(likeName, "add to playlist") ||
                        ContainsIgnoreCase(likeName, "zur playlist") ||
                        ContainsIgnoreCase(likeName, "saved") ||
                        ContainsIgnoreCase(likeName, "gespeichert"))
                    {
                        isLiked = true;
                        likedKnown = true;
                        return true;
                    }
                    if (ContainsIgnoreCase(likeName, "add to liked") ||
                        ContainsIgnoreCase(likeName, "zu lieblingssongs") ||
                        ContainsIgnoreCase(likeName, "save to") ||
                        ContainsIgnoreCase(likeName, "als lieblingssong") ||
                        ContainsIgnoreCase(likeName, "speichern"))
                    {
                        isLiked = false;
                        likedKnown = true;
                        return true;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    ClearUiaCache();
                }
                catch { }
            }
            return false;
        }

        private static bool TryParseLikeButtonState(AutomationElement likeBtn, out bool isLiked)
        {
            isLiked = false;
            if (likeBtn == null) return false;
            try
            {
                object pat;
                if (likeBtn.TryGetCurrentPattern(TogglePattern.Pattern, out pat) && pat is TogglePattern)
                {
                    ToggleState ts = ((TogglePattern)pat).Current.ToggleState;
                    isLiked = (ts == ToggleState.On);
                    return true;
                }
                string likeCls = likeBtn.Current.ClassName ?? "";
                string likeName = likeBtn.Current.Name ?? "";

                if (ContainsIgnoreCase(likeCls, "bright-accent") ||
                    ContainsIgnoreCase(likeCls, "addButton-active") ||
                    ContainsIgnoreCase(likeCls, "--active"))
                {
                    isLiked = true;
                    return true;
                }
                if (ContainsIgnoreCase(likeCls, "subdued"))
                {
                    isLiked = false;
                    return true;
                }
                if (ContainsIgnoreCase(likeName, "remove") ||
                    ContainsIgnoreCase(likeName, "entfernen") ||
                    ContainsIgnoreCase(likeName, "add to playlist") ||
                    ContainsIgnoreCase(likeName, "zur playlist") ||
                    ContainsIgnoreCase(likeName, "saved") ||
                    ContainsIgnoreCase(likeName, "gespeichert"))
                {
                    isLiked = true;
                    return true;
                }
                if (ContainsIgnoreCase(likeName, "add to liked") ||
                    ContainsIgnoreCase(likeName, "zu lieblingssongs") ||
                    ContainsIgnoreCase(likeName, "save to") ||
                    ContainsIgnoreCase(likeName, "als lieblingssong") ||
                    ContainsIgnoreCase(likeName, "speichern"))
                {
                    isLiked = false;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool TryInvokeSpotifyLikeButton(IntPtr hwnd, string expectedTitle, bool? desiredLiked, out bool ok, out bool afterKnown, out bool afterLiked)
        {
            ok = false;
            afterKnown = false;
            afterLiked = false;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;

            bool invoked = false;
            bool beforeKnown = false;
            bool beforeLiked = false;

            lock (_uiaLock)
            {
                try
                {
                    AutomationElement widget = EnsureSpotifyNowPlayingWidget(hwnd, true);
                    if (widget == null) return false;

                    if (!string.IsNullOrEmpty(expectedTitle))
                    {
                        string widgetName = "";
                        try { widgetName = widget.Current.Name ?? ""; } catch { }
                        string needle = expectedTitle.Trim().Replace('\u2019', '\'');
                        string hay = widgetName.Replace('\u2019', '\'');
                        if (hay.Length > 0 && needle.Length > 0 &&
                            hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            int cut = Math.Min(needle.Length, 10);
                            if (cut < 4 || hay.IndexOf(needle.Substring(0, cut), StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                return false;
                            }
                        }
                    }

                    Condition condBtns = new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));

                    AutomationElementCollection btns = widget.FindAll(TreeScope.Descendants, condBtns);
                    if (btns == null || btns.Count == 0)
                    {
                        ClearUiaCache();
                        return false;
                    }

                    AutomationElement likeBtn = null;
                    for (int i = 0; i < btns.Count; i++)
                    {
                        AutomationElement b = btns[i];
                        string cls = "";
                        string nm = "";
                        try { cls = b.Current.ClassName ?? ""; nm = b.Current.Name ?? ""; }
                        catch { continue; }

                        if (ContainsIgnoreCase(cls, "coverArt") ||
                            ContainsIgnoreCase(cls, "spicetify") ||
                            ContainsIgnoreCase(cls, "SpicyLyrics") ||
                            ContainsIgnoreCase(cls, "custom") ||
                            ContainsIgnoreCase(cls, "context-item-link"))
                            continue;

                        if (ContainsIgnoreCase(nm, "ausblenden") ||
                            ContainsIgnoreCase(nm, "hide") ||
                            ContainsIgnoreCase(nm, "dislike") ||
                            ContainsIgnoreCase(nm, "ansicht") ||
                            ContainsIgnoreCase(nm, "expand") ||
                            ContainsIgnoreCase(nm, "collapse") ||
                            ContainsIgnoreCase(nm, "miniplayer") ||
                            ContainsIgnoreCase(nm, "picture-in-picture") ||
                            ContainsIgnoreCase(nm, "bild-in-bild"))
                            continue;

                        if (ContainsIgnoreCase(cls, "addButton") || ContainsIgnoreCase(cls, "heart"))
                        {
                            likeBtn = b;
                            break;
                        }
                        likeBtn = b;
                    }

                    if (likeBtn == null) return false;

                    beforeKnown = TryParseLikeButtonState(likeBtn, out beforeLiked);
                    if (desiredLiked.HasValue && beforeKnown && beforeLiked == desiredLiked.Value)
                    {
                        ok = true;
                        afterKnown = true;
                        afterLiked = beforeLiked;
                        return true;
                    }

                    object pat;
                    if (likeBtn.TryGetCurrentPattern(TogglePattern.Pattern, out pat) && pat is TogglePattern)
                    {
                        ((TogglePattern)pat).Toggle();
                        invoked = true;
                    }
                    else if (likeBtn.TryGetCurrentPattern(InvokePattern.Pattern, out pat) && pat is InvokePattern)
                    {
                        ((InvokePattern)pat).Invoke();
                        invoked = true;
                    }
                    else if (beforeKnown && !beforeLiked &&
                             likeBtn.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out pat) && pat is ExpandCollapsePattern)
                    {
                        // Modern Spotify Desktop uses ExpandCollapsePattern on the "Add to Liked Songs" button
                        ((ExpandCollapsePattern)pat).Expand();
                        invoked = true;
                    }
                }
                catch (ElementNotAvailableException)
                {
                    ClearUiaCache();
                    return false;
                }
                catch
                {
                    return false;
                }
            }

            if (!invoked) return false;
            ok = true;

            int[] waits = new int[] { 70, 100, 140, 190 };
            for (int w = 0; w < waits.Length; w++)
            {
                Thread.Sleep(waits[w]);
                bool k, l;
                if (TryReadSpotifyLikeState(hwnd, expectedTitle, true, out k, out l) && k)
                {
                    if (!beforeKnown || l != beforeLiked)
                    {
                        afterKnown = true;
                        afterLiked = l;
                        return true;
                    }
                }
            }

            // Do NOT return stale beforeLiked as afterKnown=true; keep optimistic UI state while Spotify syncs!
            afterKnown = false;
            return true;
        }

        /// <summary>
        /// Reads Spotify Desktop's true 3-state Shuffle mode (Off / On / Smart) directly from the
        /// player-controls Shuffle button via cached Windows UI Automation (~1ms warm).
        /// </summary>
        public static bool TryReadSpotifyShuffleState(IntPtr hwnd, bool forceRetry, out ShuffleModeState mode)
        {
            mode = ShuffleModeState.Off;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;

            lock (_uiaLock)
            {
                try
                {
                    AutomationElement shufBtn = FindSpotifyShuffleButton(hwnd, forceRetry);
                    if (shufBtn == null) return false;
                    return ParseSpotifyShuffleButton(shufBtn, out mode);
                }
                catch (ElementNotAvailableException)
                {
                    ClearUiaCache();
                }
                catch { }
            }
            return false;
        }

        /// <summary>
        /// Invokes Spotify Desktop's actual Shuffle button via UIA InvokePattern (zero focus steal,
        /// works while minimized, and natively cycles Off -> Shuffle -> Smart Shuffle -> Off), then
        /// waits briefly for the DOM state to update and returns the verified ShuffleModeState.
        /// </summary>
        public static bool TryInvokeSpotifyShuffle(IntPtr hwnd, out ShuffleModeState newMode)
        {
            newMode = ShuffleModeState.Off;
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;

            lock (_uiaLock)
            {
                try
                {
                    AutomationElement shufBtn = FindSpotifyShuffleButton(hwnd, true);
                    if (shufBtn == null) return false;

                    ShuffleModeState beforeMode;
                    bool hadBefore = ParseSpotifyShuffleButton(shufBtn, out beforeMode);

                    object pat;
                    if (!shufBtn.TryGetCurrentPattern(InvokePattern.Pattern, out pat) || !(pat is InvokePattern))
                    {
                        return false;
                    }

                    ((InvokePattern)pat).Invoke();

                    // Smart Shuffle can take ~150-450ms to toggle while Spotify updates the queue/DOM
                    int[] waits = new int[] { 85, 110, 140, 180, 220 };
                    for (int w = 0; w < waits.Length; w++)
                    {
                        Thread.Sleep(waits[w]);
                        ShuffleModeState curMode;
                        if (ParseSpotifyShuffleButton(shufBtn, out curMode))
                        {
                            newMode = curMode;
                            if (!hadBefore || curMode != beforeMode) return true;
                        }
                    }

                    // Even if state appeared unchanged, check once more with fresh lookup
                    AutomationElement refreshed = FindSpotifyShuffleButton(hwnd, true);
                    if (refreshed != null && ParseSpotifyShuffleButton(refreshed, out newMode))
                    {
                        return true;
                    }
                    return hadBefore;
                }
                catch (ElementNotAvailableException)
                {
                    ClearUiaCache();
                }
                catch { }
            }
            return false;
        }

        private static AutomationElement FindSpotifyShuffleButton(IntPtr hwnd, bool forceRetry)
        {
            if (!EnsureSpotifyNowPlayingBar(hwnd, forceRetry) || _uiaPlayerControls == null) return null;

            Condition condBtns = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox));

            AutomationElementCollection btns = _uiaPlayerControls.FindAll(TreeScope.Descendants, condBtns);
            if (btns == null || btns.Count == 0)
            {
                ClearUiaCache();
                return null;
            }

            // Prefer explicit Shuffle button by accessible name; fall back to button [0] in player-controls
            for (int i = 0; i < btns.Count; i++)
            {
                try
                {
                    string nm = btns[i].Current.Name ?? "";
                    if (ContainsIgnoreCase(nm, "shuffle") ||
                        ContainsIgnoreCase(nm, "aléatoire") ||
                        ContainsIgnoreCase(nm, "aleatoria") ||
                        ContainsIgnoreCase(nm, "casuale") ||
                        ContainsIgnoreCase(nm, "losow") ||
                        ContainsIgnoreCase(nm, "シャッフル"))
                    {
                        return btns[i];
                    }
                }
                catch { }
            }
            return btns[0];
        }

        private static bool ParseSpotifyShuffleButton(AutomationElement btn, out ShuffleModeState mode)
        {
            mode = ShuffleModeState.Off;
            if (btn == null) return false;
            string cls = "";
            string nm = "";
            try
            {
                cls = btn.Current.ClassName ?? "";
                nm = btn.Current.Name ?? "";
            }
            catch { return false; }

            bool isActive = ContainsIgnoreCase(cls, "bright-accent") || ContainsIgnoreCase(cls, "--active");
            if (!isActive)
            {
                if (ContainsIgnoreCase(cls, "subdued"))
                {
                    mode = ShuffleModeState.Off;
                    return true;
                }
                object pat;
                if (btn.TryGetCurrentPattern(TogglePattern.Pattern, out pat) && pat is TogglePattern)
                {
                    if (((TogglePattern)pat).Current.ToggleState == ToggleState.Off)
                    {
                        mode = ShuffleModeState.Off;
                        return true;
                    }
                    isActive = true;
                }
                else
                {
                    return false;
                }
            }

            // Active: distinguish Smart Shuffle vs Normal Shuffle via accessible button label.
            // Check disable verbs BEFORE enable verbs (e.g. German "deaktivieren" contains "aktivieren").
            bool mentionsSmart = ContainsIgnoreCase(nm, "smart") ||
                                 ContainsIgnoreCase(nm, "intellig") ||
                                 ContainsIgnoreCase(nm, "スマート");
            bool isDisableAction = ContainsIgnoreCase(nm, "deaktivier") ||
                                   ContainsIgnoreCase(nm, "disable") ||
                                   ContainsIgnoreCase(nm, "turn off") ||
                                   ContainsIgnoreCase(nm, "désactiv") ||
                                   ContainsIgnoreCase(nm, "desactiv") ||
                                   ContainsIgnoreCase(nm, "disattiv") ||
                                   ContainsIgnoreCase(nm, "wyłącz") ||
                                   ContainsIgnoreCase(nm, "uitschakel") ||
                                   ContainsIgnoreCase(nm, "オフ");

            mode = (mentionsSmart && isDisableAction) ? ShuffleModeState.Smart : ShuffleModeState.On;
            return true;
        }

        private static void ClearUiaCache()
        {
            _uiaNowPlayingBar = null;
            _uiaNowPlayingWidget = null;
            _uiaPlayerControls = null;
            _uiaCachedHwnd = IntPtr.Zero;
        }

        private static bool EnsureSpotifyNowPlayingBar(IntPtr hwnd, bool forceRetry)
        {
            if (_uiaCachedHwnd == hwnd && _uiaNowPlayingBar != null && _uiaNowPlayingWidget != null)
            {
                try
                {
                    ControlType ct = _uiaNowPlayingWidget.Current.ControlType;
                    if (ct != null) return true;
                }
                catch
                {
                    ClearUiaCache();
                }
            }

            if (!forceRetry && (DateTime.UtcNow - _uiaLastFailUtc).TotalMilliseconds < 2500.0) return false;

            AutomationElement root = AutomationElement.FromHandle(hwnd);
            if (root == null) { _uiaLastFailUtc = DateTime.UtcNow; return false; }

            PropertyCondition condDoc = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);
            AutomationElement doc = root.FindFirst(TreeScope.Descendants, condDoc);
            if (doc == null && (_uiaLastWakeHwnd != hwnd || forceRetry))
            {
                // Chromium/CEF wakes its UIA tree lazily right after the first accessibility query
                _uiaLastWakeHwnd = hwnd;
                Thread.Sleep(140);
                doc = root.FindFirst(TreeScope.Descendants, condDoc);
            }
            if (doc == null) { _uiaLastFailUtc = DateTime.UtcNow; return false; }

            PropertyCondition condGroup = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group);
            AutomationElementCollection groups = doc.FindAll(TreeScope.Descendants, condGroup);
            AutomationElement bar = null;
            if (groups != null)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    try
                    {
                        string cls = groups[i].Current.ClassName ?? "";
                        if (ContainsIgnoreCase(cls, "main-nowPlayingBar-container"))
                        {
                            bar = groups[i];
                            break;
                        }
                    }
                    catch { }
                }
            }

            if (bar == null) { _uiaLastFailUtc = DateTime.UtcNow; return false; }

            AutomationElement widget = TreeWalker.ControlViewWalker.GetFirstChild(bar);
            if (widget == null) { _uiaLastFailUtc = DateTime.UtcNow; return false; }

            AutomationElement playerControls = null;
            AutomationElementCollection barGroups = bar.FindAll(TreeScope.Descendants, condGroup);
            if (barGroups != null)
            {
                for (int i = 0; i < barGroups.Count; i++)
                {
                    try
                    {
                        string cls = barGroups[i].Current.ClassName ?? "";
                        if (ContainsIgnoreCase(cls, "player-controls"))
                        {
                            playerControls = barGroups[i];
                            break;
                        }
                    }
                    catch { }
                }
            }

            _uiaCachedHwnd = hwnd;
            _uiaNowPlayingBar = bar;
            _uiaNowPlayingWidget = widget;
            _uiaPlayerControls = playerControls;
            return true;
        }

        private static AutomationElement EnsureSpotifyNowPlayingWidget(IntPtr hwnd, bool forceRetry)
        {
            return EnsureSpotifyNowPlayingBar(hwnd, forceRetry) ? _uiaNowPlayingWidget : null;
        }

        private static bool ContainsIgnoreCase(string text, string value)
        {
            return !string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(value) &&
                   text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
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

                    int prevEx = 0;
                    bool hidWindow = false;
                    try
                    {
                        if (!alreadyFg)
                        {
                            hidWindow = Native.BeginInvisibleWindow(spotifyHwnd, out prevEx);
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
                    }
                    finally
                    {
                        if (hidWindow)
                        {
                            Native.EndInvisibleWindow(spotifyHwnd, prevEx);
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
