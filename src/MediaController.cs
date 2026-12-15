using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace SpotifyVolumeKnob
{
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
