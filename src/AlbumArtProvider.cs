using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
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
        public Bitmap HiResCover;
        public bool HasColor;
        public Color DominantColor;
    }

    /// <summary>
    /// Fetches Spotify's live album cover thumbnail locally via Windows SMTC on a background
    /// thread and extracts a luminous dominant accent color. When Fullscreen mode requests
    /// high-resolution artwork (WantHiRes = true), preserves SMTC's full native resolution
    /// immediately and upgrades smaller SMTC thumbnails (<520px) asynchronously to crisp
    /// 800x800 artwork via exact-matched iTunes Search lookup.
    /// </summary>
    public sealed class AlbumArtProvider : IDisposable
    {
        private readonly ISynchronizeInvoke _ui;
        private int _generation;
        private string _lastRawTitle;
        private string _lastSmtcKey;
        private volatile bool _disposed;
        private volatile bool _wantHiRes;

        public event Action<AlbumArtResult> ArtLoaded;
        public event Action<AlbumArtResult> HiResArtLoaded;

        public bool WantHiRes
        {
            get { return _wantHiRes; }
            set { _wantHiRes = value; }
        }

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
            string expectedArtist = track.Artist ?? "";
            string rawTitle = track.RawTitle;
            bool wantHiRes = _wantHiRes;

            ThreadPool.QueueUserWorkItem(delegate
            {
                FetchWorker(gen, rawTitle, expectedArtist, expectedTitle, wantHiRes);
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

        private void FetchWorker(int gen, string rawTitle, string expectedArtist, string expectedTitle, bool wantHiRes)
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
                    string smtcAlbum = props.AlbumTitle ?? "";
                    string smtcKey = smtcArtist + "|" + smtcTitle;

                    bool titleMatches = string.IsNullOrEmpty(expectedTitle) ||
                        smtcTitle.Equals(expectedTitle, StringComparison.OrdinalIgnoreCase) ||
                        expectedTitle.IndexOf(smtcTitle, StringComparison.OrdinalIgnoreCase) >= 0;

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

                    bool fetchHiResNow = wantHiRes || _wantHiRes;
                    Bitmap smallCover;
                    Bitmap hiResNative;
                    int nativeSide;
                    if (!LoadThumbBitmaps(thumbRef, fetchHiResNow, out smallCover, out hiResNative, out nativeSide) || smallCover == null)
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
                        smallCover.Dispose();
                        if (hiResNative != null) hiResNative.Dispose();
                        return;
                    }

                    _lastSmtcKey = smtcKey;
                    Color dom;
                    bool hasColor = ExtractVibrantColor(smallCover, out dom);

                    AlbumArtResult res = new AlbumArtResult();
                    res.RawTitle = rawTitle;
                    res.Cover = smallCover;
                    res.HiResCover = hiResNative;
                    res.HasColor = hasColor;
                    res.DominantColor = dom;

                    DispatchResult(res, false);

                    // If Fullscreen is active and Spotify SMTC only delivered a small thumbnail (<520px),
                    // asynchronously upgrade to crisp 800x800 artwork verified by artist + title match.
                    if ((fetchHiResNow || _wantHiRes) && nativeSide < 520)
                    {
                        string qArtist = !string.IsNullOrEmpty(smtcArtist) ? smtcArtist : expectedArtist;
                        string qTitle = !string.IsNullOrEmpty(smtcTitle) ? smtcTitle : expectedTitle;
                        TryFetchHiResUpgrade(gen, rawTitle, qArtist, qTitle, smtcAlbum, hasColor, dom);
                    }
                    return;
                }
            }
            catch
            {
                // Graceful fallback if SMTC is unavailable
            }
        }

        private void TryFetchHiResUpgrade(int gen, string rawTitle, string artist, string title, string album, bool hasColor, Color dom)
        {
            if (_disposed || !_wantHiRes || gen != _generation) return;
            if (string.IsNullOrEmpty(title)) return;

            try
            {
                try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }

                string query = string.IsNullOrEmpty(artist) ? title : (artist + " " + title);
                string url = "https://itunes.apple.com/search?term=" + Uri.EscapeDataString(query) + "&media=music&entity=song&limit=6";
                string json = DownloadStringQuick(url, 3800);
                if (string.IsNullOrEmpty(json) || _disposed || !_wantHiRes || gen != _generation) return;

                string artUrl = FindMatchingItunesArtworkUrl(json, artist, title, album);
                if (string.IsNullOrEmpty(artUrl) || _disposed || !_wantHiRes || gen != _generation) return;

                // Upgrade iTunes 100x100 thumbnail URL to crisp 800x800 square JPEG
                string hiUrl = Regex.Replace(artUrl, @"\d+x\d+bb\.", "800x800bb.", RegexOptions.IgnoreCase);
                byte[] imgBytes = DownloadBytesQuick(hiUrl, 4500);
                if (imgBytes == null || imgBytes.Length < 2048 || _disposed || !_wantHiRes || gen != _generation) return;

                Bitmap hiBmp = null;
                using (MemoryStream ms = new MemoryStream(imgBytes))
                using (Image raw = Image.FromStream(ms))
                {
                    int side = Math.Min(raw.Width, raw.Height);
                    if (side < 400) return;
                    int dstSide = Math.Min(800, side);
                    int sx = (raw.Width - side) / 2;
                    int sy = (raw.Height - side) / 2;
                    hiBmp = new Bitmap(dstSide, dstSide, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(hiBmp))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(raw, new Rectangle(0, 0, dstSide, dstSide), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
                    }
                }

                if (_disposed || !_wantHiRes || gen != _generation)
                {
                    if (hiBmp != null) hiBmp.Dispose();
                    return;
                }

                AlbumArtResult up = new AlbumArtResult();
                up.RawTitle = rawTitle;
                up.HiResCover = hiBmp;
                up.HasColor = hasColor;
                up.DominantColor = dom;
                DispatchResult(up, true);
            }
            catch
            {
                // Silent fallback: native SMTC cover stays displayed
            }
        }

        private static string DownloadStringQuick(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "SpotiDial/3.2";
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream st = resp.GetResponseStream())
            using (StreamReader sr = new StreamReader(st, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static byte[] DownloadBytesQuick(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "SpotiDial/3.2";
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream st = resp.GetResponseStream())
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                int read;
                int total = 0;
                while ((read = st.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > 6 * 1024 * 1024) return null;
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }

        private static string FindMatchingItunesArtworkUrl(string json, string wantArtist, string wantTitle, string wantAlbum)
        {
            string normTitle = NormalizeForMatch(wantTitle);
            string normArtist = NormalizeForMatch(wantArtist);
            string normAlbum = NormalizeForMatch(wantAlbum);
            if (string.IsNullOrEmpty(normTitle)) return null;

            // Split lightweight JSON result objects safely without external JSON dependencies
            string[] blocks = Regex.Split(json, @"\{\s*""wrapperType""");
            string bestUrl = null;
            int bestScore = 0;

            for (int i = 1; i < blocks.Length; i++)
            {
                string blk = blocks[i];
                string trackName = ExtractJsonField(blk, "trackName");
                string artistName = ExtractJsonField(blk, "artistName");
                string albumName = ExtractJsonField(blk, "collectionName");
                string artUrl = ExtractJsonField(blk, "artworkUrl100");
                if (string.IsNullOrEmpty(artUrl)) continue;

                string nt = NormalizeForMatch(trackName);
                string na = NormalizeForMatch(artistName);
                string nal = NormalizeForMatch(albumName);

                bool titleOk = !string.IsNullOrEmpty(nt) &&
                    (nt == normTitle || nt.Contains(normTitle) || normTitle.Contains(nt));
                if (!titleOk) continue;

                bool artistOk = string.IsNullOrEmpty(normArtist) ||
                    (!string.IsNullOrEmpty(na) && (na == normArtist || na.Contains(normArtist) || normArtist.Contains(na)));
                if (!artistOk) continue;

                int score = 10;
                if (nt == normTitle) score += 8;
                if (!string.IsNullOrEmpty(normArtist) && na == normArtist) score += 8;
                if (!string.IsNullOrEmpty(normAlbum) && !string.IsNullOrEmpty(nal) &&
                    (nal == normAlbum || nal.Contains(normAlbum) || normAlbum.Contains(nal)))
                    score += 12;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestUrl = artUrl.Replace("\\/", "/");
                }
            }
            return bestUrl;
        }

        private static string ExtractJsonField(string block, string fieldName)
        {
            Match m = Regex.Match(block, "\"" + fieldName + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            if (!m.Success) return "";
            string raw = m.Groups[1].Value;
            return Regex.Unescape(raw);
        }

        private static string NormalizeForMatch(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            // Strip parenthetical remix/remaster tags for flexible title matching
            string stripped = Regex.Replace(s, @"\s*[\(\[].*?[\)\]]", " ");
            StringBuilder sb = new StringBuilder(stripped.Length);
            for (int i = 0; i < stripped.Length; i++)
            {
                char c = char.ToLowerInvariant(stripped[i]);
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            string res = sb.ToString();
            if (res.Length >= 2) return res;
            // Fallback keeping content inside parentheses if whole title was parenthesized
            sb.Length = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = char.ToLowerInvariant(s[i]);
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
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

        private static bool LoadThumbBitmaps(IRandomAccessStreamReference thumbRef, bool includeHiRes, out Bitmap small96, out Bitmap hiResNative, out int nativeSide)
        {
            small96 = null;
            hiResNative = null;
            nativeSide = 0;
            try
            {
                using (IRandomAccessStreamWithContentType winrtStream = AwaitWinRt(thumbRef.OpenReadAsync()))
                {
                    if (winrtStream == null || winrtStream.Size == 0 || winrtStream.Size > 16 * 1024 * 1024) return false;
                    uint size = (uint)winrtStream.Size;
                    byte[] bytes = new byte[size];

                    using (DataReader reader = new DataReader(winrtStream.GetInputStreamAt(0)))
                    {
                        uint loaded = AwaitWinRt(reader.LoadAsync(size));
                        if (loaded == 0) return false;
                        if (loaded < size) bytes = new byte[loaded];
                        reader.ReadBytes(bytes);
                    }

                    using (MemoryStream ms = new MemoryStream(bytes))
                    using (Image raw = Image.FromStream(ms))
                    {
                        int side = Math.Min(raw.Width, raw.Height);
                        nativeSide = side;
                        int sx = (raw.Width - side) / 2;
                        int sy = (raw.Height - side) / 2;

                        // Compact 96x96 for the lightweight floating overlay
                        small96 = new Bitmap(96, 96, PixelFormat.Format32bppPArgb);
                        using (Graphics g = Graphics.FromImage(small96))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.SmoothingMode = SmoothingMode.HighQuality;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(raw, new Rectangle(0, 0, 96, 96), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
                        }

                        // Full native SMTC square resolution (up to 640px) when Fullscreen is open!
                        if (includeHiRes && side > 0)
                        {
                            int hiSide = Math.Min(640, side);
                            hiResNative = new Bitmap(hiSide, hiSide, PixelFormat.Format32bppPArgb);
                            using (Graphics g = Graphics.FromImage(hiResNative))
                            {
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.SmoothingMode = SmoothingMode.HighQuality;
                                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                                g.DrawImage(raw, new Rectangle(0, 0, hiSide, hiSide), new Rectangle(sx, sy, side, side), GraphicsUnit.Pixel);
                            }
                        }
                        return true;
                    }
                }
            }
            catch
            {
                if (small96 != null) { small96.Dispose(); small96 = null; }
                if (hiResNative != null) { hiResNative.Dispose(); hiResNative = null; }
                return false;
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

            const int Buckets = 18;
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
                return false;
            }

            float avgHue = (float)(Math.Atan2(hueSin[best], hueCos[best]) * 180.0 / Math.PI);
            if (avgHue < 0f) avgHue += 360f;

            float avgSat = satSum[best] / weightSum[best];
            float avgVal = valSum[best] / weightSum[best];

            float finalSat = Math.Max(0.55f, Math.Min(0.88f, avgSat * 1.1f));
            float finalVal = Math.Max(0.74f, Math.Min(0.96f, Math.Max(avgVal, 0.78f)));

            result = Gfx.FromHsv(avgHue, finalSat, finalVal);
            return true;
        }

        private void DispatchResult(AlbumArtResult res, bool isHiResUpgrade)
        {
            if (_disposed || _ui == null)
            {
                DisposeResult(res);
                return;
            }

            try
            {
                if (isHiResUpgrade)
                    _ui.BeginInvoke(new Action<AlbumArtResult>(RaiseHiResArtLoaded), new object[] { res });
                else
                    _ui.BeginInvoke(new Action<AlbumArtResult>(RaiseArtLoaded), new object[] { res });
            }
            catch
            {
                DisposeResult(res);
            }
        }

        private static void DisposeResult(AlbumArtResult res)
        {
            if (res == null) return;
            if (res.Cover != null) { res.Cover.Dispose(); res.Cover = null; }
            if (res.HiResCover != null) { res.HiResCover.Dispose(); res.HiResCover = null; }
        }

        private void RaiseArtLoaded(AlbumArtResult res)
        {
            if (_disposed)
            {
                DisposeResult(res);
                return;
            }

            Action<AlbumArtResult> handler = ArtLoaded;
            if (handler != null) handler(res);
            else DisposeResult(res);
        }

        private void RaiseHiResArtLoaded(AlbumArtResult res)
        {
            if (_disposed)
            {
                DisposeResult(res);
                return;
            }

            Action<AlbumArtResult> handler = HiResArtLoaded;
            if (handler != null) handler(res);
            else DisposeResult(res);
        }

        public void Dispose()
        {
            _disposed = true;
            _wantHiRes = false;
            Interlocked.Increment(ref _generation);
        }
    }
}
