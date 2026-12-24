using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace SpotifyVolumeKnob
{
    public enum UpdateStatus
    {
        Idle,
        Checking,
        Available,
        Downloading,
        Installing,
        Error
    }

    public sealed class UpdateInfo
    {
        public Version Version;
        public string VersionText;
        public string Tag;
        public string DownloadUrl;
        public string ExpectedSha256;
        public string ReleaseUrl;
        public string ReleaseNotes;
    }

    /// <summary>
    /// Lightweight, zero-dependency GitHub Releases auto-updater.
    /// Checks on startup and hourly against GitHub Releases API (with version.json fallback),
    /// verifies PE header + version + optional SHA-256, and performs an atomic NTFS swap.
    /// </summary>
    public sealed class AppUpdater : IDisposable
    {
        public const string RepoOwner = "SplxtSmly";
        public const string RepoName = "Audial";
        public const string AssetName = "Audial.exe";
        public const string LegacyAssetName = "SpotifyVolumeKnob.exe";
        public const string LatestApiUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
        public const string ManifestRawUrl = "https://raw.githubusercontent.com/" + RepoOwner + "/" + RepoName + "/main/version.json";

        private readonly ISynchronizeInvoke _ui;
        private readonly System.Windows.Forms.Timer _hourlyTimer;
        private readonly System.Windows.Forms.Timer _startupTimer;
        private volatile bool _disposed;
        private volatile bool _busy;

        private string _apiUrl = LatestApiUrl;
        private string _manifestUrl = ManifestRawUrl;
        private bool _allowLocalTestUrls;
        private Version _overrideCurrentVersion;
        private bool _notifiedBalloonForCurrentVersion;
        private string _lastNotifiedTag;

        public UpdateStatus Status { get; private set; }
        public UpdateInfo Available { get; private set; }
        public int ProgressPercent { get; private set; }
        public string ErrorMessage { get; private set; }

        public event Action StateChanged;
        public event Action<UpdateInfo> UpdateFound;
        public event Action<UpdateInfo> DownloadStarted;
        public event Action<bool, string> ManualCheckCompleted; // (updateFound, message)
        public event Action<string> ReadyToRestart; // passes targetExePath

        public static Version CurrentVersion
        {
            get
            {
                try
                {
                    Version v = Assembly.GetExecutingAssembly().GetName().Version;
                    return NormalizeVersion(v);
                }
                catch
                {
                    return new Version(0, 0, 0);
                }
            }
        }

        public static string CurrentVersionText
        {
            get
            {
                Version v = CurrentVersion;
                return v.Major + "." + v.Minor + "." + v.Build;
            }
        }

        public AppUpdater(ISynchronizeInvoke ui)
        {
            _ui = ui;
            Status = UpdateStatus.Idle;
            EnsureTls12();

            _startupTimer = new System.Windows.Forms.Timer();
            _startupTimer.Interval = 4000;
            _startupTimer.Tick += delegate
            {
                _startupTimer.Stop();
                CheckNow(false);
            };

            _hourlyTimer = new System.Windows.Forms.Timer();
            _hourlyTimer.Interval = 300000; // 5 minutes (lightweight manifest check, no GitHub API rate limit)
            _hourlyTimer.Tick += delegate
            {
                CheckNow(false);
            };
        }

        public void SetLastNotifiedTag(string tag)
        {
            if (!string.IsNullOrEmpty(tag))
            {
                _lastNotifiedTag = tag.Trim();
                _notifiedBalloonForCurrentVersion = true;
            }
        }

        internal void ConfigureForTest(string apiUrl, string manifestUrl, Version currentVersionOverride)
        {
            _apiUrl = apiUrl;
            _manifestUrl = manifestUrl;
            _overrideCurrentVersion = currentVersionOverride;
            _allowLocalTestUrls = true;
        }

        private Version ActiveCurrentVersion
        {
            get { return _overrideCurrentVersion != null ? NormalizeVersion(_overrideCurrentVersion) : CurrentVersion; }
        }

        public void StartSchedule(bool delayStartupCheck)
        {
            if (_disposed) return;
            _hourlyTimer.Start();
            if (delayStartupCheck)
            {
                _startupTimer.Start();
            }
        }

        public static void CleanupOldBackups()
        {
            try
            {
                string tmp = Path.GetTempPath();
                string[] tmpFiles = Directory.GetFiles(tmp, "SpotiDial_old_*.exe");
                for (int i = 0; i < tmpFiles.Length; i++)
                {
                    try { File.Delete(tmpFiles[i]); } catch { }
                }
                string[] dlFiles = Directory.GetFiles(tmp, "SpotiDial_update_*.exe");
                for (int i = 0; i < dlFiles.Length; i++)
                {
                    try { File.Delete(dlFiles[i]); } catch { }
                }
            }
            catch { }

            try
            {
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string[] localOld = Directory.GetFiles(dir, ".SpotiDial_old_*.exe");
                    for (int i = 0; i < localOld.Length; i++)
                    {
                        try { File.Delete(localOld[i]); } catch { }
                    }
                }
            }
            catch { }
        }

        public void CheckNow(bool manual)
        {
            if (_disposed || _busy) return;
            if (Status == UpdateStatus.Downloading || Status == UpdateStatus.Installing) return;

            _busy = true;
            UpdateStatus prevStatus = Status;
            if (manual && Status == UpdateStatus.Idle)
            {
                Status = UpdateStatus.Checking;
                ErrorMessage = null;
                RaiseStateChanged();
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                CheckWorker(manual, prevStatus);
            });
        }

        public void StartDownloadAndInstall()
        {
            UpdateInfo info = Available;
            if (_disposed || info == null || string.IsNullOrEmpty(info.DownloadUrl)) return;
            if (Status == UpdateStatus.Downloading || Status == UpdateStatus.Installing) return;

            _busy = true;
            Status = UpdateStatus.Downloading;
            ProgressPercent = 0;
            ErrorMessage = null;
            RaiseStateChanged();
            Action<UpdateInfo> ds = DownloadStarted;
            if (ds != null) ds(info);

            ThreadPool.QueueUserWorkItem(delegate
            {
                InstallWorker(info);
            });
        }

        private void CheckWorker(bool manual, UpdateStatus prevStatus)
        {
            try
            {
                EnsureTls12();
                UpdateInfo remote = null;
                if (manual)
                {
                    remote = FetchFromReleasesApi();
                    if (remote == null) remote = FetchFromManifest(true);
                }
                else
                {
                    // Background 5-minute poll: read tiny 269-byte version.json first (no 60/hr GitHub API rate limit),
                    // and only query GitHub Releases API when a newer version is actually out so we pull full release notes!
                    UpdateInfo manifest = FetchFromManifest(true);
                    if (manifest != null && manifest.Version != null)
                    {
                        if (manifest.Version > ActiveCurrentVersion)
                        {
                            UpdateInfo api = FetchFromReleasesApi();
                            if (api != null && api.Version != null && api.Version >= manifest.Version)
                            {
                                if (string.IsNullOrEmpty(api.ExpectedSha256) && !string.IsNullOrEmpty(manifest.ExpectedSha256) && api.Version == manifest.Version)
                                {
                                    api.ExpectedSha256 = manifest.ExpectedSha256;
                                }
                                remote = api;
                            }
                            else
                            {
                                remote = manifest;
                            }
                        }
                        else
                        {
                            remote = manifest;
                        }
                    }
                    else
                    {
                        remote = FetchFromReleasesApi();
                    }
                }

                if (remote == null || remote.Version == null)
                {
                    PostToUi(delegate
                    {
                        _busy = false;
                        if (prevStatus == UpdateStatus.Available && Available != null)
                        {
                            Status = UpdateStatus.Available;
                        }
                        else
                        {
                            Status = manual ? UpdateStatus.Error : UpdateStatus.Idle;
                            if (manual) ErrorMessage = Lang.T("upd.checkfail");
                        }
                        RaiseStateChanged();
                        if (manual) RaiseManualCheck(false, Lang.T("upd.checkfail"));
                    });
                    return;
                }

                bool isNewer = remote.Version > ActiveCurrentVersion;
                PostToUi(delegate
                {
                    _busy = false;
                    if (isNewer)
                    {
                        Available = remote;
                        Status = UpdateStatus.Available;
                        ErrorMessage = null;
                        RaiseStateChanged();

                        if (!_notifiedBalloonForCurrentVersion || !string.Equals(_lastNotifiedTag, remote.Tag, StringComparison.Ordinal))
                        {
                            _notifiedBalloonForCurrentVersion = true;
                            _lastNotifiedTag = remote.Tag;
                            Action<UpdateInfo> uf = UpdateFound;
                            if (uf != null) uf(remote);
                        }
                        if (manual) RaiseManualCheck(true, Lang.F("upd.found", remote.VersionText));
                    }
                    else
                    {
                        Available = null;
                        Status = UpdateStatus.Idle;
                        ErrorMessage = null;
                        RaiseStateChanged();
                        if (manual) RaiseManualCheck(false, Lang.F("upd.uptodate", CurrentVersionText));
                    }
                });
            }
            catch
            {
                PostToUi(delegate
                {
                    _busy = false;
                    Status = (prevStatus == UpdateStatus.Available && Available != null) ? UpdateStatus.Available : UpdateStatus.Idle;
                    RaiseStateChanged();
                    if (manual) RaiseManualCheck(false, Lang.T("upd.checkfail"));
                });
            }
        }

        private UpdateInfo FetchFromReleasesApi()
        {
            if (string.IsNullOrEmpty(_apiUrl)) return null;
            string json = HttpGetString(_apiUrl, 8000);
            if (string.IsNullOrEmpty(json)) return null;
            return ParseGitHubReleaseJson(json, _allowLocalTestUrls);
        }

        private UpdateInfo FetchFromManifest(bool bustCache)
        {
            if (string.IsNullOrEmpty(_manifestUrl)) return null;
            string url = _manifestUrl;
            if (bustCache && !_allowLocalTestUrls)
            {
                long minuteBucket = DateTime.UtcNow.Ticks / (TimeSpan.TicksPerSecond * 60L);
                url = url + (url.IndexOf('?') >= 0 ? "&t=" : "?t=") + minuteBucket.ToString();
            }
            string json = HttpGetString(url, 8000);
            if (string.IsNullOrEmpty(json)) return null;
            return ParseManifestJson(json, _allowLocalTestUrls);
        }

        public static UpdateInfo ParseGitHubReleaseJson(string json, bool allowLocalUrl)
        {
            string tag = MatchJsonString(json, "tag_name");
            Version v = ParseVersion(tag);
            if (v == null) return null;

            string htmlUrl = MatchJsonString(json, "html_url");

            // Prefer Audial.exe, with automatic fallback to legacy SpotifyVolumeKnob.exe
            string downloadUrl = null;
            string sha256 = null;
            string[] preferredAssets = new string[] { AssetName, LegacyAssetName };
            MatchCollection assets = Regex.Matches(json, "\"name\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
            for (int pi = 0; pi < preferredAssets.Length && string.IsNullOrEmpty(downloadUrl); pi++)
            {
                foreach (Match m in assets)
                {
                    if (!string.Equals(m.Groups[1].Value, preferredAssets[pi], StringComparison.OrdinalIgnoreCase)) continue;
                    int start = Math.Max(0, m.Index - 20);
                    int end = Math.Min(json.Length, m.Index + 1200);
                    string slice = json.Substring(start, end - start);
                    string candidate = MatchJsonString(slice, "browser_download_url");
                    if (!string.IsNullOrEmpty(candidate) && IsAllowedDownloadUrl(candidate, allowLocalUrl))
                    {
                        downloadUrl = candidate;
                        string digest = MatchJsonString(slice, "digest");
                        if (!string.IsNullOrEmpty(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            sha256 = digest.Substring(7).Trim().ToLowerInvariant();
                        }
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(downloadUrl))
            {
                string fallback = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/download/" + tag + "/" + AssetName;
                if (IsAllowedDownloadUrl(fallback, allowLocalUrl)) downloadUrl = fallback;
            }

            UpdateInfo info = new UpdateInfo();
            info.Version = v;
            info.VersionText = v.Major + "." + v.Minor + "." + v.Build;
            info.Tag = string.IsNullOrEmpty(tag) ? ("v" + info.VersionText) : tag;
            info.DownloadUrl = downloadUrl;
            info.ExpectedSha256 = sha256;
            info.ReleaseUrl = htmlUrl;
            info.ReleaseNotes = MatchJsonString(json, "body");
            return info;
        }

        public static void FetchAllReleasesAsync(Action<System.Collections.Generic.List<ChangelogEntry>> onDone)
        {
            if (onDone == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                System.Collections.Generic.List<ChangelogEntry> results = null;
                try
                {
                    EnsureTls12();
                    string url = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases?per_page=30";
                    string json = HttpGetString(url, 8000);
                    if (!string.IsNullOrEmpty(json))
                    {
                        results = ParseReleaseListJson(json);
                    }
                }
                catch { }
                onDone(results);
            });
        }

        public static System.Collections.Generic.List<ChangelogEntry> ParseReleaseListJson(string json)
        {
            System.Collections.Generic.List<ChangelogEntry> list = new System.Collections.Generic.List<ChangelogEntry>();
            if (string.IsNullOrEmpty(json)) return list;

            int depth = 0;
            int objStart = -1;
            bool inStr = false;
            bool esc = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == '{')
                {
                    if (depth == 0) objStart = i;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && objStart >= 0)
                    {
                        string obj = json.Substring(objStart, i - objStart + 1);
                        string tag = MatchJsonString(obj, "tag_name");
                        if (!string.IsNullOrEmpty(tag))
                        {
                            string pub = MatchJsonString(obj, "published_at");
                            string body = MatchJsonString(obj, "body");
                            string html = MatchJsonString(obj, "html_url");
                            string name = MatchJsonString(obj, "name");
                            ChangelogEntry e = new ChangelogEntry();
                            e.Tag = tag;
                            e.VersionText = tag.TrimStart('v', 'V');
                            e.DateText = (!string.IsNullOrEmpty(pub) && pub.Length >= 10) ? pub.Substring(0, 10) : "";
                            e.Title = string.IsNullOrEmpty(name) ? tag : name;
                            e.ReleaseUrl = string.IsNullOrEmpty(html) ? ChangelogData.ReleaseUrlForTag(tag) : html;
                            string[] hl = ChangelogData.ParseImportantFeatures(body, 5);
                            e.Highlights = hl.Length > 0 ? hl : new string[] { e.Title };
                            list.Add(e);
                        }
                        objStart = -1;
                    }
                }
            }
            return list;
        }

        public static UpdateInfo ParseManifestJson(string json, bool allowLocalUrl)
        {
            string verStr = MatchJsonString(json, "version");
            string tag = MatchJsonString(json, "tag");
            Version v = ParseVersion(!string.IsNullOrEmpty(verStr) ? verStr : tag);
            if (v == null) return null;

            string url = MatchJsonString(json, "url");
            if (string.IsNullOrEmpty(url))
            {
                url = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/download/" + (string.IsNullOrEmpty(tag) ? ("v" + v.Major + "." + v.Minor + "." + v.Build) : tag) + "/" + AssetName;
            }
            if (!IsAllowedDownloadUrl(url, allowLocalUrl)) return null;

            string sha = MatchJsonString(json, "sha256");
            UpdateInfo info = new UpdateInfo();
            info.Version = v;
            info.VersionText = v.Major + "." + v.Minor + "." + v.Build;
            info.Tag = string.IsNullOrEmpty(tag) ? ("v" + info.VersionText) : tag;
            info.DownloadUrl = url;
            info.ExpectedSha256 = string.IsNullOrEmpty(sha) ? null : sha.Trim().ToLowerInvariant();
            info.ReleaseUrl = "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/tag/" + info.Tag;
            return info;
        }

        private static bool IsAllowedDownloadUrl(string url, bool allowLocalUrl)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (allowLocalUrl && url.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)) return true;
            return url.StartsWith("https://github.com/" + RepoOwner + "/" + RepoName + "/", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);
        }

        private void InstallWorker(UpdateInfo info)
        {
            string tempExe = Path.Combine(Path.GetTempPath(), "Audial_update_" + info.VersionText + ".exe");
            try
            {
                EnsureTls12();
                DownloadFileWithProgress(info.DownloadUrl, tempExe);

                PostToUi(delegate
                {
                    Status = UpdateStatus.Installing;
                    ProgressPercent = 100;
                    RaiseStateChanged();
                });

                if (!VerifyDownloadedExe(tempExe, info.Version, info.ExpectedSha256))
                {
                    TryDelete(tempExe);
                    FailInstall(Lang.T("upd.verifyfail"));
                    return;
                }

                string targetExe = Application.ExecutablePath;
                if (!SwapExecutable(targetExe, tempExe))
                {
                    TryDelete(tempExe);
                    FailInstall(Lang.T("upd.writefail"));
                    return;
                }

                PostToUi(delegate
                {
                    _busy = false;
                    Action<string> restart = ReadyToRestart;
                    if (restart != null) restart(targetExe);
                });
            }
            catch
            {
                TryDelete(tempExe);
                FailInstall(Lang.T("upd.dlfail"));
            }
        }

        internal static bool VerifyDownloadedExe(string path, Version expectedMinVersion, string expectedSha256)
        {
            if (!File.Exists(path)) return false;
            FileInfo fi = new FileInfo(path);
            if (fi.Length < 40960 || fi.Length > 50 * 1024 * 1024) return false;

            using (FileStream fs = File.OpenRead(path))
            {
                int b0 = fs.ReadByte();
                int b1 = fs.ReadByte();
                if (b0 != 0x4D || b1 != 0x5A) return false; // Must start with 'MZ'
            }

            if (!string.IsNullOrEmpty(expectedSha256) && expectedSha256.Length == 64)
            {
                string actual = ComputeSha256(path);
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)) return false;
            }

            if (expectedMinVersion != null)
            {
                try
                {
                    FileVersionInfo vi = FileVersionInfo.GetVersionInfo(path);
                    Version fileVer = ParseVersion(vi.FileVersion);
                    if (fileVer == null || fileVer < expectedMinVersion) return false;
                }
                catch
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool SwapExecutable(string currentExe, string newExe)
        {
            string currentDir = Path.GetDirectoryName(currentExe);
            string tempDir = Path.GetTempPath();
            bool sameVolume = string.Equals(
                Path.GetPathRoot(currentExe),
                Path.GetPathRoot(tempDir),
                StringComparison.OrdinalIgnoreCase);

            string backupExe = sameVolume
                ? Path.Combine(tempDir, "Audial_old_" + Guid.NewGuid().ToString("N") + ".exe")
                : Path.Combine(currentDir, ".Audial_old_" + Guid.NewGuid().ToString("N") + ".exe");

            try
            {
                // NTFS allows renaming a running executable out of the way
                File.Move(currentExe, backupExe);
            }
            catch
            {
                return false;
            }

            try
            {
                if (string.Equals(Path.GetPathRoot(newExe), Path.GetPathRoot(currentExe), StringComparison.OrdinalIgnoreCase))
                {
                    File.Move(newExe, currentExe);
                }
                else
                {
                    File.Copy(newExe, currentExe, true);
                    TryDelete(newExe);
                }
                return true;
            }
            catch
            {
                // Roll back cleanly so the app is never left missing on disk
                try { File.Move(backupExe, currentExe); } catch { }
                return false;
            }
        }

        public static string ComputeSha256(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                char[] hex = new char[hash.Length * 2];
                const string chars = "0123456789abcdef";
                for (int i = 0; i < hash.Length; i++)
                {
                    hex[i * 2] = chars[hash[i] >> 4];
                    hex[i * 2 + 1] = chars[hash[i] & 0x0F];
                }
                return new string(hex);
            }
        }

        private void DownloadFileWithProgress(string url, string destPath)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.UserAgent = "Audial-Updater/" + CurrentVersionText;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 20000;
            req.AllowAutoRedirect = true;

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream src = resp.GetResponseStream())
            using (FileStream dst = File.Create(destPath))
            {
                long total = resp.ContentLength;
                byte[] buf = new byte[16384];
                long readTotal = 0;
                int lastPct = -1;
                int read;
                while ((read = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, read);
                    readTotal += read;
                    if (total > 0)
                    {
                        int pct = (int)Math.Min(99, (readTotal * 100L) / total);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            int pCopy = pct;
                            PostToUi(delegate
                            {
                                ProgressPercent = pCopy;
                                RaiseStateChanged();
                            });
                        }
                    }
                }
            }
        }

        private static string HttpGetString(string url, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.UserAgent = "Audial-Updater/" + CurrentVersionText;
            req.Accept = "application/vnd.github+json, application/json";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream stream = resp.GetResponseStream())
            using (StreamReader sr = new StreamReader(stream))
            {
                return sr.ReadToEnd();
            }
        }

        public static Version ParseVersion(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            Match m = Regex.Match(s, "^(\\d+)\\.(\\d+)(?:\\.(\\d+))?");
            if (!m.Success) return null;
            int maj = int.Parse(m.Groups[1].Value);
            int min = int.Parse(m.Groups[2].Value);
            int build = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
            return new Version(maj, min, build);
        }

        private static Version NormalizeVersion(Version v)
        {
            if (v == null) return new Version(0, 0, 0);
            return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
        }

        private static string MatchJsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return UnescapeJsonString(m.Groups[1].Value);
        }

        private static string UnescapeJsonString(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s;
            System.Text.StringBuilder sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
                char n = s[++i];
                switch (n)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (i + 4 < s.Length)
                        {
                            int code;
                            if (int.TryParse(s.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out code))
                            {
                                sb.Append((char)code);
                                i += 4;
                                break;
                            }
                        }
                        sb.Append("\\u");
                        break;
                    default: sb.Append(n); break;
                }
            }
            return sb.ToString();
        }

        private static void EnsureTls12()
        {
            try
            {
                // 3072 = TLS 1.2 (defined explicitly so code compiles cleanly on .NET 4.0 headers too)
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            }
            catch { }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private void FailInstall(string msg)
        {
            PostToUi(delegate
            {
                _busy = false;
                Status = UpdateStatus.Error;
                ErrorMessage = msg;
                RaiseStateChanged();
            });
        }

        private void PostToUi(Action act)
        {
            if (_disposed) return;
            try
            {
                if (_ui != null)
                {
                    Control ctrl = _ui as Control;
                    if (ctrl != null && (ctrl.IsDisposed || !ctrl.IsHandleCreated))
                    {
                        return;
                    }
                    _ui.BeginInvoke(act, null);
                }
                else
                {
                    act();
                }
            }
            catch { }
        }

        private void RaiseStateChanged()
        {
            Action h = StateChanged;
            if (h != null) h();
        }

        private void RaiseManualCheck(bool found, string msg)
        {
            Action<bool, string> h = ManualCheckCompleted;
            if (h != null) h(found, msg);
        }

        public void Dispose()
        {
            _disposed = true;
            _startupTimer.Stop();
            _startupTimer.Dispose();
            _hourlyTimer.Stop();
            _hourlyTimer.Dispose();
        }
    }
}
