using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace SpotifyVolumeKnob
{
    public sealed class AlbumArtResult
    {
        public string RawTitle;
        public Bitmap Cover;
        public bool HasColor;
        public Color DominantColor;
    }

    /// <summary>
    /// Fetches Spotify's live album cover thumbnail locally via Windows SMTC (zero web requests)
    /// on a background thread and extracts a luminous dominant accent color.
    /// </summary>
    public sealed class AlbumArtProvider : IDisposable
    {
        private readonly ISynchronizeInvoke _ui;
        private int _generation;
        private string _lastRawTitle;
        private string _lastSmtcKey;
        private volatile bool _disposed;

        public event Action<AlbumArtResult> ArtLoaded;

        public AlbumArtProvider(ISynchronizeInvoke ui)
        {
            _ui = ui;
        }

        public void RequestForTrack(TrackInfo track, bool force)
        {
            if (_disposed || !track.HasTrack || string.IsNullOrEmpty(track.RawTitle)) return;
            if (!force && string.Equals(_lastRawTitle, track.RawTitle, StringComparison.Ordinal)) return;

            _lastRawTitle = track.RawTitle;
            int gen = Interlocked.Increment(ref _generation);
            string expectedTitle = track.Title ?? "";
            string rawTitle = track.RawTitle;

            ThreadPool.QueueUserWorkItem(delegate
            {
                FetchWorker(gen, rawTitle, expectedTitle);
            });
        }

        private static T AwaitWinRt<T>(IAsyncOperation<T> op)
        {
            if (op == null) return default(T);
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            using (ManualResetEvent ev = new ManualResetEvent(false))
            {
                op.Completed = delegate { try { ev.Set(); } catch { } };
                if (op.Status == AsyncStatus.Started)
                {
                    ev.WaitOne(4000);
                }
            }
            if (op.Status == AsyncStatus.Completed) return op.GetResults();
            return default(T);
        }

        private void FetchWorker(int gen, string rawTitle, string expectedTitle)
        {
            try
            {
                GlobalSystemMediaTransportControlsSessionManager mgr =
                    AwaitWinRt(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                if (mgr == null || _disposed || gen != _generation) return;

                // Retry briefly if Spotify hasn't updated its SMTC metadata/thumbnail yet after a skip
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (_disposed || gen != _generation) return;

                    GlobalSystemMediaTransportControlsSession session = FindSpotifySession(mgr);
                    if (session == null)
                    {
                        Thread.Sleep(250);
                        continue;
                    }

                    GlobalSystemMediaTransportControlsSessionMediaProperties props =
                        AwaitWinRt(session.TryGetMediaPropertiesAsync());
                    if (props == null)
                    {
                        Thread.Sleep(250);
                        continue;
                    }

                    string smtcTitle = props.Title ?? "";
                    string smtcArtist = props.Artist ?? "";
                    string smtcKey = smtcArtist + "|" + smtcTitle;

                    bool titleMatches = string.IsNullOrEmpty(expectedTitle) ||
                        smtcTitle.Equals(expectedTitle, StringComparison.OrdinalIgnoreCase) ||
                        expectedTitle.IndexOf(smtcTitle, StringComparison.OrdinalIgnoreCase) >= 0;

                    // If SMTC still reports the previous song right after skipping, wait briefly for Spotify to flush it
                    if (attempt < 3 && !titleMatches && string.Equals(smtcKey, _lastSmtcKey, StringComparison.Ordinal))
                    {
                        Thread.Sleep(280);
                        continue;
                    }

                    IRandomAccessStreamReference thumbRef = props.Thumbnail;
                    if (thumbRef == null)
                    {
                        if (attempt < 3)
                        {
                            Thread.Sleep(280);
                            continue;
                        }
                        return;
                    }

                    Bitmap cover = LoadThumbBitmap(thumbRef);
                    if (cover == null)
                    {
                        if (attempt < 3)
                        {
                            Thread.Sleep(250);
                            continue;
                        }
                        return;
                    }

                    if (_disposed || gen != _generation)
                    {
                        cover.Dispose();
                        return;
                    }

                    _lastSmtcKey = smtcKey;
                    Color dom;
                    bool hasColor = ExtractVibrantColor(cover, out dom);

                    AlbumArtResult res = new AlbumArtResult();
                    res.RawTitle = rawTitle;
                    res.Cover = cover;
                    res.HasColor = hasColor;
                    res.DominantColor = dom;

                    DispatchResult(res);
                    return;
                }
            }
            catch
            {
                // Graceful fallback if SMTC is unavailable
            }
        }

        private static GlobalSystemMediaTransportControlsSession FindSpotifySession(GlobalSystemMediaTransportControlsSessionManager mgr)
        {
            try
            {
                IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions = mgr.GetSessions();
                if (sessions != null)
                {
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        string id = sessions[i].SourceAppUserModelId ?? "";
                        if (id.IndexOf("Spotify", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return sessions[i];
                        }
                    }
                }

                GlobalSystemMediaTransportControlsSession cur = mgr.GetCurrentSession();
                if (cur != null)
                {
                    string id = cur.SourceAppUserModelId ?? "";
                    if (id.IndexOf("Spotify", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return cur;
                    }
                }
            }
            catch { }
            return null;
        }

        private static Bitmap LoadThumbBitmap(IRandomAccessStreamReference thumbRef)
        {
            try
            {
                using (IRandomAccessStreamWithContentType winrtStream = AwaitWinRt(thumbRef.OpenReadAsync()))
                {
                    if (winrtStream == null || winrtStream.Size == 0 || winrtStream.Size > 16 * 1024 * 1024) return null;
                    uint size = (uint)winrtStream.Size;
                    byte[] bytes = new byte[size];

                    using (DataReader reader = new DataReader(winrtStream.GetInputStreamAt(0)))
                    {
                        uint loaded = AwaitWinRt(reader.LoadAsync(size));
                        if (loaded == 0) return null;
                        if (loaded < size) bytes = new byte[loaded];
                        reader.ReadBytes(bytes);
                    }

                    using (MemoryStream ms = new MemoryStream(bytes))
                    using (Image raw = Image.FromStream(ms))
                    {
                        // Center-crop to square and resize cleanly to 96x96 PArgb
                        int side = Math.Min(raw.Width, raw.Height);
                        int sx = (raw.Width - side) / 2;
                        int sy = (raw.Height - side) / 2;

                        Bitmap dst = new Bitmap(96, 96, PixelFormat.Format32bppPArgb);
                        using (Graphics g = Graphics.FromImage(dst))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.SmoothingMode = SmoothingMode.HighQuality;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(raw, new Rectangle(0, 0, 96, 96), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
                        }
                        return dst;
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts the most vivid dominant color from the cover using 18 hue buckets,
        /// normalized into a luminous accent range that pops cleanly on dark liquid glass.
        /// </summary>
        public static bool ExtractVibrantColor(Bitmap bmp, out Color result)
        {
            result = AppSettings.DefaultAccent;
            if (bmp == null) return false;

            const int Buckets = 18; // 20-degree hue slices
            float[] score = new float[Buckets];
            float[] hueSin = new float[Buckets];
            float[] hueCos = new float[Buckets];
            float[] satSum = new float[Buckets];
            float[] valSum = new float[Buckets];
            float[] weightSum = new float[Buckets];

            int bw = bmp.Width;
            int hgt = bmp.Height;
            int stepX = Math.Max(1, bw / 24);
            int stepY = Math.Max(1, hgt / 24);

            BitmapData data = bmp.LockBits(new Rectangle(0, 0, bw, hgt), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] px;
            int stride;
            try
            {
                stride = data.Stride;
                px = new byte[stride * hgt];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, px, 0, px.Length);
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            for (int y = 0; y < hgt; y += stepY)
            {
                int rowOff = y * stride;
                for (int x = 0; x < bw; x += stepX)
                {
                    int idx = rowOff + x * 4;
                    float b = px[idx] / 255f;
                    float g = px[idx + 1] / 255f;
                    float r = px[idx + 2] / 255f;

                    float max = Math.Max(r, Math.Max(g, b));
                    float min = Math.Min(r, Math.Min(g, b));
                    float d = max - min;
                    float v = max;
                    float s = (max > 0.001f) ? (d / max) : 0f;

                    // Ignore near-black, near-white, and desaturated grays
                    if (v < 0.16f || s < 0.18f || (v > 0.94f && s < 0.25f)) continue;

                    float h;
                    if (d < 0.0001f) h = 0f;
                    else if (max == r) h = 60f * (((g - b) / d) % 6f);
                    else if (max == g) h = 60f * (((b - r) / d) + 2f);
                    else h = 60f * (((r - g) / d) + 4f);
                    if (h < 0f) h += 360f;

                    int bucket = ((int)(h / 20f)) % Buckets;
                    float w = (s * s) * (0.4f + 0.6f * v);

                    score[bucket] += w;
                    double rad = h * Math.PI / 180.0;
                    hueSin[bucket] += (float)Math.Sin(rad) * w;
                    hueCos[bucket] += (float)Math.Cos(rad) * w;
                    satSum[bucket] += s * w;
                    valSum[bucket] += v * w;
                    weightSum[bucket] += w;
                }
            }

            int best = -1;
            float bestScore = 0f;
            for (int i = 0; i < Buckets; i++)
            {
                if (score[i] > bestScore)
                {
                    bestScore = score[i];
                    best = i;
                }
            }

            if (best < 0 || weightSum[best] < 0.25f)
            {
                return false; // Monochrome / grayscale cover -> keep crisp fallback
            }

            float avgHue = (float)(Math.Atan2(hueSin[best], hueCos[best]) * 180.0 / Math.PI);
            if (avgHue < 0f) avgHue += 360f;

            float avgSat = satSum[best] / weightSum[best];
            float avgVal = valSum[best] / weightSum[best];

            // Keep color vibrant and readable on dark glass
            float finalSat = Math.Max(0.55f, Math.Min(0.88f, avgSat * 1.1f));
            float finalVal = Math.Max(0.74f, Math.Min(0.96f, Math.Max(avgVal, 0.78f)));

            result = Gfx.FromHsv(avgHue, finalSat, finalVal);
            return true;
        }

        private void DispatchResult(AlbumArtResult res)
        {
            if (_disposed || _ui == null)
            {
                if (res.Cover != null) res.Cover.Dispose();
                return;
            }

            try
            {
                _ui.BeginInvoke(new Action<AlbumArtResult>(RaiseArtLoaded), new object[] { res });
            }
            catch
            {
                if (res.Cover != null) res.Cover.Dispose();
            }
        }

        private void RaiseArtLoaded(AlbumArtResult res)
        {
            if (_disposed)
            {
                if (res.Cover != null) res.Cover.Dispose();
                return;
            }

            Action<AlbumArtResult> handler = ArtLoaded;
            if (handler != null) handler(res);
            else if (res.Cover != null) res.Cover.Dispose();
        }

        public void Dispose()
        {
            _disposed = true;
            Interlocked.Increment(ref _generation);
        }
    }
}
