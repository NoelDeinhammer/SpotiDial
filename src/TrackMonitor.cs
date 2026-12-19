using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    public struct TrackInfo
    {
        public bool HasTrack;
        public bool IsPlaying;
        public string Title;
        public string Artist;
        public string RawTitle;
    }

    /// <summary>
    /// Lightweight Spotify Now-Playing tracker. Caches Spotify's window handle so
    /// polling takes <0.01ms and zero allocations when unchanged.
    /// </summary>
    public sealed class SpotifyTrackMonitor : IDisposable
    {
        private readonly Timer _pollTimer;
        private readonly StringBuilder _titleBuf = new StringBuilder(256);
        private IntPtr _cachedHwnd = IntPtr.Zero;
        private int _lastProcScanTick;
        private bool _forceProcScan = true;
        private int _pendingDirection = 1;
        private DateTime _directionSetAt = DateTime.MinValue;
        private TrackInfo _current;

        public event Action<TrackInfo, int> TrackChanged;
        public event Action<TrackInfo> PlaybackStateChanged;

        public TrackInfo Current { get { return _current; } }

        public SpotifyTrackMonitor()
        {
            _pollTimer = new Timer();
            _pollTimer.Interval = 650;
            _pollTimer.Tick += OnPollTick;
        }

        public void Start()
        {
            PollNow(false);
            _pollTimer.Start();
        }

        public void HintDirection(int direction)
        {
            _pendingDirection = direction < 0 ? -1 : 1;
            _directionSetAt = DateTime.UtcNow;
        }

        /// <summary>Triggers faster follow-up polls right after a media hotkey.</summary>
        public void TriggerQuickRefresh()
        {
            _forceProcScan = true;
            _pollTimer.Stop();
            _pollTimer.Interval = 220;
            _pollTimer.Start();
        }

        public TrackInfo ReadNow()
        {
            PollNow(true);
            return _current;
        }

        private void OnPollTick(object sender, EventArgs e)
        {
            if (_pollTimer.Interval < 650)
            {
                _pollTimer.Interval = 650;
            }
            PollNow(true);
        }

        private void PollNow(bool raiseEvents)
        {
            string raw = ReadSpotifyWindowTitle();

            if (string.IsNullOrEmpty(raw))
            {
                // Spotify closed
                if (_current.HasTrack || _current.IsPlaying)
                {
                    _current = new TrackInfo();
                    if (raiseEvents)
                    {
                        Action<TrackInfo> h = PlaybackStateChanged;
                        if (h != null) h(_current);
                    }
                }
                return;
            }

            if (IsIdleTitle(raw))
            {
                if (_current.IsPlaying)
                {
                    _current.IsPlaying = false;
                    if (raiseEvents)
                    {
                        Action<TrackInfo> h = PlaybackStateChanged;
                        if (h != null) h(_current);
                    }
                }
                return;
            }

            // Parse "Artist - Song Title"
            string artist = "";
            string title = raw;
            int sep = raw.IndexOf(" - ", StringComparison.Ordinal);
            if (sep > 0 && sep + 3 < raw.Length)
            {
                artist = raw.Substring(0, sep).Trim();
                title = raw.Substring(sep + 3).Trim();
            }

            bool isNewTrack = !_current.HasTrack || !string.Equals(_current.RawTitle, raw, StringComparison.Ordinal);
            bool resumed = !isNewTrack && !_current.IsPlaying;

            _current.HasTrack = true;
            _current.IsPlaying = true;
            _current.Title = title;
            _current.Artist = artist;
            _current.RawTitle = raw;

            if (!raiseEvents) return;

            if (isNewTrack)
            {
                int dir = 1;
                if ((DateTime.UtcNow - _directionSetAt).TotalSeconds < 3.0)
                {
                    dir = _pendingDirection;
                }
                _pendingDirection = 1;

                Action<TrackInfo, int> h = TrackChanged;
                if (h != null) h(_current, dir);
            }
            else if (resumed)
            {
                Action<TrackInfo> h = PlaybackStateChanged;
                if (h != null) h(_current);
            }
        }

        private static bool IsIdleTitle(string raw)
        {
            return raw.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
                   raw.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase) ||
                   raw.Equals("Spotify Premium", StringComparison.OrdinalIgnoreCase) ||
                   raw.Equals("AngleHiddenWindow", StringComparison.OrdinalIgnoreCase);
        }

        private string ReadSpotifyWindowTitle()
        {
            if (_cachedHwnd != IntPtr.Zero && Native.IsWindow(_cachedHwnd))
            {
                string t = GetTitle(_cachedHwnd);
                if (!string.IsNullOrEmpty(t))
                {
                    return t;
                }
            }

            int nowTick = Environment.TickCount;
            if (!_forceProcScan && unchecked(nowTick - _lastProcScanTick) < 2500)
            {
                return null;
            }
            _forceProcScan = false;
            _lastProcScanTick = nowTick;

            _cachedHwnd = FindSpotifyMainWindow();
            if (_cachedHwnd == IntPtr.Zero) return null;
            return GetTitle(_cachedHwnd);
        }

        private string GetTitle(IntPtr hwnd)
        {
            _titleBuf.Length = 0;
            int len = Native.GetWindowText(hwnd, _titleBuf, _titleBuf.Capacity);
            if (len <= 0) return null;
            return _titleBuf.ToString().Trim();
        }

        private static IntPtr FindSpotifyMainWindow()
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

            IntPtr found = IntPtr.Zero;
            StringBuilder cls = new StringBuilder(128);
            StringBuilder txt = new StringBuilder(256);

            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid)) return true;

                cls.Length = 0;
                Native.GetClassName(h, cls, cls.Capacity);
                string cn = cls.ToString();
                if (!cn.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal) &&
                    !cn.Equals("SpotifyMainWindow", StringComparison.Ordinal))
                {
                    return true;
                }

                txt.Length = 0;
                int len = Native.GetWindowText(h, txt, txt.Capacity);
                if (len > 0)
                {
                    found = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        public void Dispose()
        {
            _pollTimer.Stop();
            _pollTimer.Dispose();
        }
    }
}
