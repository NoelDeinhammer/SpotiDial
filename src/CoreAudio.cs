using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SpotifyVolumeKnob
{
    public struct SpotifyAudioState
    {
        public bool Found;
        public float Volume; // 0.0 to 1.0
        public bool Muted;
    }

    /// <summary>
    /// Smooth cubic ease-out volume ramp for preset jumps (e.g. 5% -> 100%) and large steps.
    /// Zero background CPU when idle; immediately cancellable when another hotkey arrives.
    /// </summary>
    public sealed class VolumeFader : IDisposable
    {
        private int _generation;
        private float _activeTarget = -1f;
        private volatile bool _disposed;

        public float PendingTarget
        {
            get { return _activeTarget; }
        }

        public void Cancel()
        {
            Interlocked.Increment(ref _generation);
            _activeTarget = -1f;
        }

        public void FadeTo(float startVol, float targetVol, int durationMs, Action<float> applyStep, Action onComplete)
        {
            if (_disposed) return;
            startVol = Clamp01(startVol);
            targetVol = Clamp01(targetVol);
            int gen = Interlocked.Increment(ref _generation);
            _activeTarget = targetVol;

            if (durationMs <= 16 || Math.Abs(targetVol - startVol) <= 0.015f)
            {
                _activeTarget = -1f;
                if (applyStep != null) applyStep(targetVol);
                if (onComplete != null) onComplete();
                return;
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    double dur = durationMs;
                    float lastSent = startVol;

                    while (!_disposed && gen == _generation)
                    {
                        double elapsed = sw.Elapsed.TotalMilliseconds;
                        float t = (float)Math.Min(1.0, Math.Max(0.0, elapsed / dur));
                        float inv = 1f - t;
                        float eased = 1f - inv * inv * inv; // EaseOutCubic
                        float v = startVol + (targetVol - startVol) * eased;
                        v = (float)Math.Round(Clamp01(v), 3);

                        if (Math.Abs(v - lastSent) >= 0.004f || t >= 1f)
                        {
                            lastSent = (t >= 1f) ? targetVol : v;
                            if (applyStep != null) applyStep(lastSent);
                        }

                        if (t >= 1f)
                        {
                            if (gen == _generation)
                            {
                                _activeTarget = -1f;
                                if (onComplete != null) onComplete();
                            }
                            return;
                        }

                        Thread.Sleep(8);
                    }
                }
                catch
                {
                    if (gen == _generation) _activeTarget = -1f;
                }
            });
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        public void Dispose()
        {
            _disposed = true;
            Cancel();
        }
    }

    public static class SpotifyAudioController
    {
        private const int eRender = 0;
        private const int DEVICE_STATE_ACTIVE = 0x00000001;
        private const int CLSCTX_ALL = 23;
        private static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        // Single shared COM enumerator owner so CoreAudio and AudioReactiveMeter never clash RCWs!
        private static readonly object _enumLock = new object();
        private static IMMDeviceEnumerator _sharedEnumerator;

        private static IMMDeviceEnumerator GetSharedEnumerator()
        {
            lock (_enumLock)
            {
                if (_sharedEnumerator == null)
                {
                    _sharedEnumerator = (IMMDeviceEnumerator)(new MMDeviceEnumerator());
                }
                return _sharedEnumerator;
            }
        }

        internal static bool TryActivateDefaultLoopback(Guid iidAudioClient, out object audioClient)
        {
            audioClient = null;
            IMMDevice device = null;
            try
            {
                IMMDeviceEnumerator enumerator = GetSharedEnumerator();
                if (enumerator == null) return false;
                const int eMultimedia = 1;
                if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device) != 0 || device == null)
                {
                    return false;
                }
                object obj;
                if (device.Activate(ref iidAudioClient, CLSCTX_ALL, IntPtr.Zero, out obj) == 0 && obj != null)
                {
                    audioClient = obj;
                    return true;
                }
                return false;
            }
            catch
            {
                lock (_enumLock) { _sharedEnumerator = null; }
                return false;
            }
            finally
            {
                if (device != null)
                {
                    try { Marshal.ReleaseComObject(device); } catch { }
                }
            }
        }

        // Short-lived cached Spotify audio session interfaces (avoids full COM + Process enumeration per tick!)
        private static readonly object _cacheLock = new object();
        private static List<ISimpleAudioVolume> _cachedVolumes;
        private static int _cacheTick;
        private const int CacheTtlMs = 2000;

        public static void Shutdown()
        {
            lock (_cacheLock)
            {
                ClearCacheLocked();
            }
        }

        private static void ClearCacheLocked()
        {
            if (_cachedVolumes != null)
            {
                for (int i = 0; i < _cachedVolumes.Count; i++)
                {
                    try { Marshal.ReleaseComObject(_cachedVolumes[i]); } catch { }
                }
                _cachedVolumes = null;
            }
        }

        public static SpotifyAudioState AdjustVolume(float delta)
        {
            SpotifyAudioState prev;
            return AdjustVolume(delta, out prev);
        }

        public static SpotifyAudioState AdjustVolume(float delta, out SpotifyAudioState previous)
        {
            SpotifyAudioState prevState = new SpotifyAudioState();
            SpotifyAudioState result = ApplyToSpotifySessions(delegate(List<ISimpleAudioVolume> volumes, out bool ok)
            {
                ok = false;
                float currentVol = 0.0f;
                bool currentMute = false;
                if (volumes[0].GetMasterVolume(out currentVol) != 0) return new SpotifyAudioState();
                volumes[0].GetMute(out currentMute);

                prevState.Found = true;
                prevState.Volume = (float)Math.Round(currentVol, 2);
                prevState.Muted = currentMute;

                float newVol = currentVol + delta;
                if (newVol < 0.0f) newVol = 0.0f;
                if (newVol > 1.0f) newVol = 1.0f;

                // Round to nearest 1% to prevent floating point drift (e.g. 0.5999999)
                newVol = (float)Math.Round(newVol, 2);

                bool newMute = currentMute;
                if (delta > 0.0f && currentMute)
                {
                    newMute = false;
                }

                Guid ctx = Guid.Empty;
                int anyOk = 0;
                for (int i = 0; i < volumes.Count; i++)
                {
                    if (volumes[i].SetMasterVolume(newVol, ref ctx) == 0) anyOk++;
                    if (newMute != currentMute)
                    {
                        volumes[i].SetMute(newMute, ref ctx);
                    }
                }
                if (anyOk == 0) return new SpotifyAudioState();

                ok = true;
                SpotifyAudioState state = new SpotifyAudioState();
                state.Found = true;
                state.Volume = newVol;
                state.Muted = newMute;
                return state;
            });
            previous = prevState;
            return result;
        }

        public static SpotifyAudioState ToggleMute()
        {
            return ApplyToSpotifySessions(delegate(List<ISimpleAudioVolume> volumes, out bool ok)
            {
                ok = false;
                float currentVol = 0.0f;
                bool currentMute = false;
                if (volumes[0].GetMasterVolume(out currentVol) != 0) return new SpotifyAudioState();
                volumes[0].GetMute(out currentMute);

                bool newMute = !currentMute;
                Guid ctx = Guid.Empty;
                int anyOk = 0;
                for (int i = 0; i < volumes.Count; i++)
                {
                    if (volumes[i].SetMute(newMute, ref ctx) == 0) anyOk++;
                }
                if (anyOk == 0) return new SpotifyAudioState();

                ok = true;
                SpotifyAudioState state = new SpotifyAudioState();
                state.Found = true;
                state.Volume = (float)Math.Round(currentVol, 2);
                state.Muted = newMute;
                return state;
            });
        }

        public static SpotifyAudioState GetState()
        {
            return ApplyToSpotifySessions(delegate(List<ISimpleAudioVolume> volumes, out bool ok)
            {
                ok = false;
                float currentVol = 0.0f;
                bool currentMute = false;
                if (volumes[0].GetMasterVolume(out currentVol) != 0) return new SpotifyAudioState();
                volumes[0].GetMute(out currentMute);

                ok = true;
                SpotifyAudioState state = new SpotifyAudioState();
                state.Found = true;
                state.Volume = (float)Math.Round(currentVol, 2);
                state.Muted = currentMute;
                return state;
            });
        }

        public static SpotifyAudioState SetVolume(float level)
        {
            SpotifyAudioState prev;
            return SetVolume(level, out prev);
        }

        public static SpotifyAudioState SetVolume(float level, out SpotifyAudioState previous)
        {
            if (level < 0.0f) level = 0.0f;
            if (level > 1.0f) level = 1.0f;
            level = (float)Math.Round(level, 2);

            SpotifyAudioState prevState = new SpotifyAudioState();
            SpotifyAudioState result = ApplyToSpotifySessions(delegate(List<ISimpleAudioVolume> volumes, out bool ok)
            {
                ok = false;
                float curVol = 0.0f;
                bool curMute = false;
                if (volumes[0].GetMasterVolume(out curVol) == 0)
                {
                    volumes[0].GetMute(out curMute);
                    prevState.Found = true;
                    prevState.Volume = (float)Math.Round(curVol, 2);
                    prevState.Muted = curMute;
                }

                Guid ctx = Guid.Empty;
                int anyOk = 0;
                for (int i = 0; i < volumes.Count; i++)
                {
                    if (volumes[i].SetMasterVolume(level, ref ctx) == 0) anyOk++;
                    if (level > 0.0f)
                    {
                        volumes[i].SetMute(false, ref ctx);
                    }
                }
                if (anyOk == 0) return new SpotifyAudioState();

                ok = true;
                SpotifyAudioState state = new SpotifyAudioState();
                state.Found = true;
                state.Volume = level;
                state.Muted = false;
                return state;
            });
            previous = prevState;
            return result;
        }

        private delegate SpotifyAudioState SessionAction(List<ISimpleAudioVolume> volumes, out bool ok);

        private static SpotifyAudioState ApplyToSpotifySessions(SessionAction action)
        {
            lock (_cacheLock)
            {
                int now = Environment.TickCount;
                if (_cachedVolumes != null && _cachedVolumes.Count > 0 && unchecked(now - _cacheTick) < CacheTtlMs)
                {
                    try
                    {
                        bool ok;
                        SpotifyAudioState fast = action(_cachedVolumes, out ok);
                        if (ok) return fast;
                    }
                    catch { }
                    ClearCacheLocked();
                }

                List<ISimpleAudioVolume> found = DiscoverSpotifyVolumes();
                if (found.Count == 0)
                {
                    ClearCacheLocked();
                    SpotifyAudioState miss = new SpotifyAudioState();
                    miss.Found = false;
                    return miss;
                }

                ClearCacheLocked();
                _cachedVolumes = found;
                _cacheTick = Environment.TickCount;

                try
                {
                    bool ok;
                    SpotifyAudioState res = action(_cachedVolumes, out ok);
                    if (ok) return res;
                }
                catch { }

                ClearCacheLocked();
                SpotifyAudioState fail = new SpotifyAudioState();
                fail.Found = false;
                return fail;
            }
        }

        private static List<ISimpleAudioVolume> DiscoverSpotifyVolumes()
        {
            IMMDeviceCollection devices = null;
            List<object> comObjectsToRelease = new List<object>();
            List<ISimpleAudioVolume> spotifyVolumes = new List<ISimpleAudioVolume>();

            try
            {
                IMMDeviceEnumerator enumerator = GetSharedEnumerator();
                if (enumerator == null) return spotifyVolumes;
                int hr = enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out devices);
                if (hr != 0 || devices == null)
                {
                    return spotifyVolumes;
                }

                uint deviceCount = 0;
                devices.GetCount(out deviceCount);

                for (uint d = 0; d < deviceCount; d++)
                {
                    IMMDevice device = null;
                    try
                    {
                        if (devices.Item(d, out device) != 0 || device == null)
                            continue;

                        comObjectsToRelease.Add(device);

                        Guid iid = IID_IAudioSessionManager2;
                        object mgrObj = null;
                        if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out mgrObj) != 0 || mgrObj == null)
                            continue;

                        comObjectsToRelease.Add(mgrObj);
                        IAudioSessionManager2 sessionManager = mgrObj as IAudioSessionManager2;
                        if (sessionManager == null)
                            continue;

                        IAudioSessionEnumerator sessionEnum = null;
                        if (sessionManager.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum == null)
                            continue;

                        comObjectsToRelease.Add(sessionEnum);

                        int sessionCount = 0;
                        sessionEnum.GetCount(out sessionCount);

                        for (int s = 0; s < sessionCount; s++)
                        {
                            IAudioSessionControl ctrl = null;
                            if (sessionEnum.GetSession(s, out ctrl) != 0 || ctrl == null)
                                continue;

                            IAudioSessionControl2 ctrl2 = ctrl as IAudioSessionControl2;
                            if (ctrl2 != null && IsSpotifySession(ctrl2))
                            {
                                ISimpleAudioVolume vol = ctrl as ISimpleAudioVolume;
                                if (vol != null)
                                {
                                    // Keep alive in cache; released cleanly on ClearCacheLocked()
                                    spotifyVolumes.Add(vol);
                                    continue;
                                }
                            }
                            comObjectsToRelease.Add(ctrl);
                        }
                    }
                    catch
                    {
                        // Skip any device that fails to enumerate
                    }
                }
            }
            catch
            {
            }
            finally
            {
                for (int i = comObjectsToRelease.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        if (comObjectsToRelease[i] != null)
                            Marshal.ReleaseComObject(comObjectsToRelease[i]);
                    }
                    catch { }
                }

                if (devices != null)
                {
                    try { Marshal.ReleaseComObject(devices); } catch { }
                }
            }

            return spotifyVolumes;
        }

        private static bool IsSpotifySession(IAudioSessionControl2 ctrl2)
        {
            uint pid = 0;
            if (ctrl2.GetProcessId(out pid) == 0 && pid != 0)
            {
                try
                {
                    using (Process proc = Process.GetProcessById((int)pid))
                    {
                        if (proc.ProcessName.Equals("Spotify", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                catch
                {
                    // Process may have exited or access denied
                }
            }

            try
            {
                string sessionId = null;
                if (ctrl2.GetSessionIdentifier(out sessionId) == 0 && !string.IsNullOrEmpty(sessionId))
                {
                    if (sessionId.IndexOf("Spotify.exe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sessionId.IndexOf("SpotifyAB.SpotifyMusic", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            catch { }

            return false;
        }

        #region Core Audio COM Interop

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator
        {
        }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint pcDevices);

            [PreserveSig]
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig]
            int GetAudioSessionControl(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr SessionControl);

            [PreserveSig]
            int GetSimpleAudioVolume(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr AudioVolume);

            [PreserveSig]
            int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig]
            int GetCount(out int SessionCount);

            [PreserveSig]
            int GetSession(int SessionCount, out IAudioSessionControl Session);
        }

        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            [PreserveSig]
            int GetState(out int pRetVal);

            [PreserveSig]
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid pRetVal);

            [PreserveSig]
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr NewNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        }

        [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl methods
            [PreserveSig]
            int GetState(out int pRetVal);

            [PreserveSig]
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid pRetVal);

            [PreserveSig]
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr NewNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);

            // IAudioSessionControl2 methods
            [PreserveSig]
            int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);

            [PreserveSig]
            int GetProcessId(out uint pRetVal);

            [PreserveSig]
            int IsSystemSoundsSession();

            [PreserveSig]
            int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig]
            int SetMasterVolume(float fLevel, ref Guid EventContext);

            [PreserveSig]
            int GetMasterVolume(out float pfLevel);

            [PreserveSig]
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);

            [PreserveSig]
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        #endregion
    }
}
