using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SpotifyVolumeKnob
{
    /// <summary>
    /// Lightweight on-demand WASAPI loopback audio analyzer (zero external dependencies).
    /// Shares SpotifyAudioController's single MMDeviceEnumerator RCW to prevent COM singleton
    /// cast conflicts. Runs ONLY while the overlay is visible in Equalizer or Waveform mode
    /// during active playback. Produces 24 logarithmic FFT spectrum bands and smoothed
    /// bass/mid/treble/energy envelopes for silky-smooth audio-reactive animation.
    /// </summary>
    internal sealed class AudioReactiveMeter : IDisposable
    {
        public const int SpectrumBands = 24;
        private const int FftSize = 1024;
        private const int FftBits = 10;

        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new Guid("00000003-0000-0010-8000-00aa00389b71");
        private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new Guid("00000001-0000-0010-8000-00aa00389b71");

        private readonly object _lock = new object();
        private readonly float[] _spectrum = new float[SpectrumBands];
        private readonly float[] _ring = new float[FftSize];
        private readonly float[] _hann = new float[FftSize];
        private readonly float[] _re = new float[FftSize];
        private readonly float[] _im = new float[FftSize];
        private readonly float[] _mag = new float[FftSize / 2];
        private readonly float[] _bandWork = new float[SpectrumBands];
        private readonly float[] _bandMinHz = new float[SpectrumBands];
        private readonly float[] _bandMaxHz = new float[SpectrumBands];

        private float _bassSmooth;
        private float _midSmooth;
        private float _trebleSmooth;
        private float _energySmooth;
        private volatile float _sensitivity = 1.5f;

        private int _ringPos;
        private volatile bool _wantActive;
        private volatile bool _disposed;
        private volatile bool _hasSignal;
        private volatile bool _captureOk;
        private long _lastSignalTick;
        private float _peakEnv = 0.045f;
        private float _waveRefEnv = 0.008f;
        private Thread _thread;

        public AudioReactiveMeter()
        {
            for (int i = 0; i < FftSize; i++)
            {
                _hann[i] = 0.5f * (1f - (float)Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
            }

            // Logarithmic spacing across 45 Hz – 12.5 kHz for balanced musical response
            const double fMin = 45.0;
            const double fMax = 12500.0;
            for (int b = 0; b < SpectrumBands; b++)
            {
                double t0 = b / (double)SpectrumBands;
                double t1 = (b + 1) / (double)SpectrumBands;
                _bandMinHz[b] = (float)(fMin * Math.Pow(fMax / fMin, t0));
                _bandMaxHz[b] = (float)(fMin * Math.Pow(fMax / fMin, t1));
            }
        }

        public float Sensitivity
        {
            get { return _sensitivity; }
            set { _sensitivity = value < 0.5f ? 0.5f : (value > 3.0f ? 3.0f : value); }
        }

        public bool HasSignal
        {
            get
            {
                if (!_wantActive || !_captureOk || !_hasSignal) return false;
                return unchecked(Environment.TickCount - (int)Interlocked.Read(ref _lastSignalTick)) < 500;
            }
        }

        public bool CaptureActive { get { return _wantActive && _captureOk; } }

        public void SetActive(bool active)
        {
            if (_disposed) return;
            lock (_lock)
            {
                if (_wantActive == active) return;
                _wantActive = active;
                if (active)
                {
                    if (_thread == null || !_thread.IsAlive)
                    {
                        _thread = new Thread(CaptureLoop);
                        _thread.IsBackground = true;
                        _thread.Priority = ThreadPriority.BelowNormal;
                        _thread.Name = "SpotiDial audio meter";
                        _thread.Start();
                    }
                }
                else
                {
                    _hasSignal = false;
                    _captureOk = false;
                    Array.Clear(_spectrum, 0, SpectrumBands);
                    _bassSmooth = 0f;
                    _midSmooth = 0f;
                    _trebleSmooth = 0f;
                    _energySmooth = 0f;
                    _waveRefEnv = 0.008f;
                }
            }
        }

        public bool CopySpectrum(float[] dst)
        {
            if (dst == null || dst.Length < SpectrumBands) return false;
            lock (_lock)
            {
                Array.Copy(_spectrum, dst, SpectrumBands);
            }
            return HasSignal;
        }

        public bool CopyWaveEnergies(out float bass, out float mid, out float treble, out float energy)
        {
            lock (_lock)
            {
                bass = _bassSmooth;
                mid = _midSmooth;
                treble = _trebleSmooth;
                energy = _energySmooth;
            }
            return HasSignal;
        }

        private void CaptureLoop()
        {
            byte[] sampleBytes = null;
            while (!_disposed && _wantActive)
            {
                IAudioClient client = null;
                IAudioCaptureClient capture = null;
                IntPtr mixFmtPtr = IntPtr.Zero;
                bool started = false;

                try
                {
                    object clientObj;
                    if (!SpotifyAudioController.TryActivateDefaultLoopback(IID_IAudioClient, out clientObj) || clientObj == null)
                    {
                        Thread.Sleep(500);
                        continue;
                    }
                    client = clientObj as IAudioClient;
                    if (client == null) { Thread.Sleep(500); continue; }

                    if (client.GetMixFormat(out mixFmtPtr) != 0 || mixFmtPtr == IntPtr.Zero)
                    {
                        Thread.Sleep(500);
                        continue;
                    }

                    int channels, sampleRate, bitsPerSample, blockAlign;
                    bool isFloat;
                    if (!ParseMixFormat(mixFmtPtr, out channels, out sampleRate, out bitsPerSample, out blockAlign, out isFloat))
                    {
                        Thread.Sleep(500);
                        continue;
                    }

                    // 40 ms shared loopback buffer
                    long bufferDuration = 400000;
                    int hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, bufferDuration, 0, mixFmtPtr, IntPtr.Zero);
                    if (hr != 0)
                    {
                        Thread.Sleep(500);
                        continue;
                    }

                    Guid iidCapture = IID_IAudioCaptureClient;
                    object capObj;
                    if (client.GetService(ref iidCapture, out capObj) != 0 || capObj == null)
                    {
                        Thread.Sleep(500);
                        continue;
                    }
                    capture = capObj as IAudioCaptureClient;
                    if (capture == null) { Thread.Sleep(500); continue; }

                    if (client.Start() != 0) { Thread.Sleep(500); continue; }
                    started = true;
                    _captureOk = true;

                    int silentReads = 0;
                    while (!_disposed && _wantActive)
                    {
                        uint packetSize;
                        hr = capture.GetNextPacketSize(out packetSize);
                        if (hr == AUDCLNT_E_DEVICE_INVALIDATED || hr < 0) break;

                        bool gotFrames = false;
                        while (packetSize > 0 && !_disposed && _wantActive)
                        {
                            IntPtr dataPtr;
                            uint frames;
                            uint flags;
                            ulong devPos, qpcPos;
                            hr = capture.GetBuffer(out dataPtr, out frames, out flags, out devPos, out qpcPos);
                            if (hr != 0) break;

                            try
                            {
                                if (frames > 0)
                                {
                                    gotFrames = true;
                                    if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero)
                                    {
                                        PushSilence((int)frames);
                                    }
                                    else
                                    {
                                        int byteCount = (int)frames * blockAlign;
                                        if (sampleBytes == null || sampleBytes.Length < byteCount)
                                            sampleBytes = new byte[byteCount];
                                        Marshal.Copy(dataPtr, sampleBytes, 0, byteCount);
                                        PushFrames(sampleBytes, (int)frames, channels, blockAlign, bitsPerSample, isFloat);
                                    }
                                }
                            }
                            finally
                            {
                                capture.ReleaseBuffer(frames);
                            }

                            hr = capture.GetNextPacketSize(out packetSize);
                            if (hr != 0) break;
                        }

                        if (gotFrames)
                        {
                            silentReads = 0;
                            AnalyzeAndPublish(sampleRate);
                        }
                        else
                        {
                            silentReads++;
                            if (silentReads > 10 && (_hasSignal || _energySmooth > 0.001f))
                            {
                                DecayToZero();
                            }
                        }

                        // 50 Hz capture cadence fits cleanly inside the 40 ms WASAPI buffer while halving FFT CPU
                        Thread.Sleep(20);
                    }
                }
                catch
                {
                    if (_wantActive && !_disposed) Thread.Sleep(500);
                }
                finally
                {
                    _captureOk = false;
                    if (started && client != null) { try { client.Stop(); } catch { } }
                    if (mixFmtPtr != IntPtr.Zero) { try { Marshal.FreeCoTaskMem(mixFmtPtr); } catch { } }
                    if (capture != null) { try { Marshal.ReleaseComObject(capture); } catch { } }
                    if (client != null) { try { Marshal.ReleaseComObject(client); } catch { } }
                }
            }
        }

        private static bool ParseMixFormat(IntPtr ptr, out int channels, out int sampleRate, out int bits, out int blockAlign, out bool isFloat)
        {
            channels = 0; sampleRate = 48000; bits = 32; blockAlign = 4; isFloat = true;
            short tag = Marshal.ReadInt16(ptr, 0);
            channels = Marshal.ReadInt16(ptr, 2);
            sampleRate = Marshal.ReadInt32(ptr, 4);
            blockAlign = Marshal.ReadInt16(ptr, 12);
            bits = Marshal.ReadInt16(ptr, 14);
            if (channels <= 0 || sampleRate <= 0 || blockAlign <= 0) return false;

            if (tag == 3 && bits == 32) { isFloat = true; return true; }
            if (tag == 1 && bits == 16) { isFloat = false; return true; }
            if (tag == unchecked((short)0xFFFE)) // WAVE_FORMAT_EXTENSIBLE
            {
                short cbSize = Marshal.ReadInt16(ptr, 16);
                if (cbSize >= 22)
                {
                    byte[] guidBytes = new byte[16];
                    Marshal.Copy(IntPtr.Add(ptr, 24), guidBytes, 0, 16);
                    Guid sub = new Guid(guidBytes);
                    if (sub == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && bits == 32) { isFloat = true; return true; }
                    if (sub == KSDATAFORMAT_SUBTYPE_PCM && bits == 16) { isFloat = false; return true; }
                }
            }
            return false;
        }

        private void PushSilence(int frames)
        {
            int n = Math.Min(frames, FftSize);
            for (int i = 0; i < n; i++)
            {
                _ring[_ringPos] = 0f;
                _ringPos = (_ringPos + 1) & (FftSize - 1);
            }
        }

        private void PushFrames(byte[] buf, int frames, int channels, int blockAlign, int bits, bool isFloat)
        {
            int chStep = isFloat ? 4 : 2;
            float invCh = 1f / channels;
            for (int f = 0; f < frames; f++)
            {
                int off = f * blockAlign;
                float sum = 0f;
                if (isFloat && bits == 32)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToSingle(buf, off + c * chStep);
                    }
                }
                else
                {
                    for (int c = 0; c < channels; c++)
                    {
                        sum += BitConverter.ToInt16(buf, off + c * chStep) / 32768f;
                    }
                }
                float mono = sum * invCh;
                if (float.IsNaN(mono) || float.IsInfinity(mono)) mono = 0f;
                _ring[_ringPos] = mono;
                _ringPos = (_ringPos + 1) & (FftSize - 1);
            }
        }

        private void AnalyzeAndPublish(int sampleRate)
        {
            float sumSq = 0f;
            float absMax = 0f;
            for (int i = 0; i < FftSize; i++)
            {
                float s = _ring[(_ringPos + i) & (FftSize - 1)];
                sumSq += s * s;
                float a = s < 0f ? -s : s;
                if (a > absMax) absMax = a;
                _re[i] = s * _hann[i];
                _im[i] = 0f;
            }

            float rms = (float)Math.Sqrt(sumSq / FftSize);
            // Low threshold so quiet tracks and low system volumes still animate naturally
            if (rms > 0.00018f || absMax > 0.0008f)
            {
                _hasSignal = true;
                Interlocked.Exchange(ref _lastSignalTick, Environment.TickCount);
            }
            else if (unchecked(Environment.TickCount - (int)Interlocked.Read(ref _lastSignalTick)) > 500)
            {
                _hasSignal = false;
                DecayToZero();
                return;
            }

            ComputeFftInPlace(_re, _im);

            int half = FftSize / 2;
            float scale = 2.0f / FftSize;
            for (int i = 1; i < half; i++)
            {
                _mag[i] = (float)Math.Sqrt(_re[i] * _re[i] + _im[i] * _im[i]) * scale;
            }

            float sens = _sensitivity;
            float binHz = sampleRate / (float)FftSize;
            float framePeak = 0.01f;
            for (int b = 0; b < SpectrumBands; b++)
            {
                float loF = _bandMinHz[b] / binHz;
                float hiF = _bandMaxHz[b] / binHz;
                int lo = Math.Max(1, Math.Min(half - 2, (int)Math.Floor(loF)));
                int hi = Math.Max(lo, Math.Min(half - 1, (int)Math.Ceiling(hiF)));

                float v;
                if (hi == lo)
                {
                    float midF = 0.5f * (loF + hiF);
                    int idx = Math.Max(1, Math.Min(half - 2, (int)Math.Floor(midF)));
                    float frac = Math.Max(0f, Math.Min(1f, midF - idx));
                    v = _mag[idx] + (_mag[idx + 1] - _mag[idx]) * frac;
                }
                else
                {
                    float peak = 0f;
                    float avg = 0f;
                    int cnt = 0;
                    for (int k = lo; k <= hi; k++)
                    {
                        float m = _mag[k];
                        if (m > peak) peak = m;
                        avg += m;
                        cnt++;
                    }
                    avg /= Math.Max(1, cnt);
                    v = peak * 0.65f + avg * 0.35f;
                }

                // Gentle treble tilt so highs balance visually with bass
                float tilt = 1f + (b / (float)(SpectrumBands - 1)) * 2.2f;
                v *= tilt;
                _bandWork[b] = v;
                if (v > framePeak) framePeak = v;
            }

            // Adaptive envelope with low floor so quiet songs and low volumes react richly
            if (framePeak > _peakEnv) _peakEnv = _peakEnv * 0.68f + framePeak * 0.32f;
            else _peakEnv = Math.Max(0.004f, _peakEnv * 0.985f);

            float invPeak = sens / _peakEnv;
            float bassAcc = 0f, midAcc = 0f, trebleAcc = 0f, sumAcc = 0f, maxBand = 0f;
            for (int b = 0; b < SpectrumBands; b++)
            {
                float norm = Math.Max(0f, Math.Min(1.6f, _bandWork[b] * invPeak));
                // Soft-knee boost lifts quiet passages while preventing harsh clipping on drops
                float boosted = (float)Math.Min(1.0, Math.Pow(Math.Min(1f, norm), 0.56));
                if (norm > 1f) boosted = Math.Min(1f, 1f - 0.15f / norm);
                _bandWork[b] = boosted;

                sumAcc += boosted;
                if (boosted > maxBand) maxBand = boosted;
                if (b < 7) bassAcc += boosted;
                else if (b < 16) midAcc += boosted;
                else trebleAcc += boosted;
            }

            // Auto-calibrated slow-ceiling loudness tracker so Waveform works at ANY Windows master volume
            // (even rms=0.002 on low system volume!) while keeping huge quiet-to-loud dynamic contrast!
            float instSig = rms * 0.60f + absMax * 0.40f;
            if (instSig > _waveRefEnv) _waveRefEnv = _waveRefEnv * 0.88f + instSig * 0.12f;
            else _waveRefEnv = Math.Max(0.0012f, _waveRefEnv * 0.9965f); // slow ~6s ceiling decay preserves beat & verse contrast

            float sensGain = 0.42f + 0.48f * sens; // 50%->0.66, 150%->1.14, 300%->1.86
            float rel = (instSig / Math.Max(0.0006f, _waveRefEnv)) * sensGain;
            // Gate quiet background and expand peaks so quiet parts stay small/slow and loud beats rocket up!
            float gated = Math.Max(0f, Math.Min(1f, (rel - 0.24f) / 0.76f));
            float dynLoud = (float)Math.Pow(gated, 1.85);

            float dynScale = 0.08f + 0.92f * dynLoud;
            float tgtBass = (bassAcc / 7f) * dynScale;
            float tgtMid = (midAcc / 9f) * dynScale;
            float tgtTreble = (trebleAcc / 8f) * dynScale;
            float tgtEnergy = dynLoud;

            lock (_lock)
            {
                for (int b = 0; b < SpectrumBands; b++)
                {
                    float cur = _spectrum[b];
                    float tgt = _bandWork[b];
                    _spectrum[b] = tgt > cur ? (cur + (tgt - cur) * 0.45f) : (cur + (tgt - cur) * 0.18f);
                }
                // Punchy yet silky Waveform dynamics: rockets up fast on loud beats, glides smoothly down on quiet gaps
                _bassSmooth = tgtBass > _bassSmooth ? (_bassSmooth + (tgtBass - _bassSmooth) * 0.56f) : (_bassSmooth + (tgtBass - _bassSmooth) * 0.18f);
                _midSmooth = tgtMid > _midSmooth ? (_midSmooth + (tgtMid - _midSmooth) * 0.50f) : (_midSmooth + (tgtMid - _midSmooth) * 0.16f);
                _trebleSmooth = tgtTreble > _trebleSmooth ? (_trebleSmooth + (tgtTreble - _trebleSmooth) * 0.44f) : (_trebleSmooth + (tgtTreble - _trebleSmooth) * 0.15f);
                _energySmooth = tgtEnergy > _energySmooth ? (_energySmooth + (tgtEnergy - _energySmooth) * 0.62f) : (_energySmooth + (tgtEnergy - _energySmooth) * 0.19f);
            }
        }

        private void DecayToZero()
        {
            lock (_lock)
            {
                for (int b = 0; b < SpectrumBands; b++) _spectrum[b] *= 0.85f;
                _bassSmooth *= 0.90f;
                _midSmooth *= 0.90f;
                _trebleSmooth *= 0.90f;
                _energySmooth *= 0.90f;
            }
        }

        private static void ComputeFftInPlace(float[] re, float[] im)
        {
            int n = re.Length;
            for (int i = 0; i < n; i++)
            {
                int j = 0;
                int x = i;
                for (int b = 0; b < FftBits; b++)
                {
                    j = (j << 1) | (x & 1);
                    x >>= 1;
                }
                if (j > i)
                {
                    float tr = re[i]; re[i] = re[j]; re[j] = tr;
                    float ti = im[i]; im[i] = im[j]; im[j] = ti;
                }
            }

            for (int size = 2; size <= n; size <<= 1)
            {
                int half = size >> 1;
                double angStep = -2.0 * Math.PI / size;
                float wMulR = (float)Math.Cos(angStep);
                float wMulI = (float)Math.Sin(angStep);

                for (int start = 0; start < n; start += size)
                {
                    float wr = 1f;
                    float wi = 0f;
                    for (int k = 0; k < half; k++)
                    {
                        int i1 = start + k;
                        int i2 = i1 + half;
                        float tr = wr * re[i2] - wi * im[i2];
                        float ti = wr * im[i2] + wi * re[i2];
                        re[i2] = re[i1] - tr;
                        im[i2] = im[i1] - ti;
                        re[i1] += tr;
                        im[i1] += ti;

                        float nwr = wr * wMulR - wi * wMulI;
                        wi = wr * wMulI + wi * wMulR;
                        wr = nwr;
                    }
                }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _wantActive = false;
            Thread t = _thread;
            if (t != null && t.IsAlive)
            {
                try { t.Join(300); } catch { }
            }
        }

        #region Minimal WASAPI Capture COM Interop (uses CoreAudio's shared MMDeviceEnumerator)

        [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
            [PreserveSig] int GetStreamLatency(out long phnsLatency);
            [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
            [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
            [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            [PreserveSig] int ReleaseBuffer(uint NumFramesRead);
            [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        #endregion
    }
}
