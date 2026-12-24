using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SpotifyVolumeKnob
{
    public enum OsdSnapPreset
    {
        TopLeft,
        TopCenter,
        TopRight,
        BottomLeft,
        BottomCenter,
        BottomRight
    }

    public enum OverlayIconMode
    {
        AlbumCover,
        SpotifyLogo,
        VolumeKnob,
        Vinyl,
        Equalizer,
        Waveform,
        Cassette,
        SplitFlap,
        HiFiReceiver
    }

    public enum OverlayRevealMode
    {
        Off,
        Hover,
        Always
    }

    public enum OverlayBackgroundMode
    {
        Glass,
        Tinted,
        Transparent
    }

    public enum AppFont
    {
        SpaceGrotesk,
        Doto,
        Oxanium,
        Unbounded
    }

    public enum FullscreenStage
    {
        Cover,
        Vinyl,
        Ambient
    }

    public enum FullscreenBackgroundMode
    {
        Artwork,
        Spinning,
        Atmospheric
    }

    public sealed class AppSettings
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "Audial";
        private const string LegacyAppName = "SpotifyVolumeKnob";
        private const string GlobalDirName = "Audial";
        private const string LegacyGlobalDirName = "SpotiDial";
        public static readonly Color DefaultAccent = Color.FromArgb(255, 30, 215, 96);

        public HoldKind MainHold { get; set; }
        public int StepPercent { get; set; }
        public bool MouseWheelEnabled { get; set; }
        public bool PauseAtZero { get; set; }
        public bool CustomPresetsEnabled { get; set; }
        public int[] PresetPercents { get; set; }
        public bool ShowOsd { get; set; }
        public bool AlwaysShowOverlay { get; set; }
        public bool ClickThroughOverlay { get; set; }
        public bool ClickThroughAllowControls { get; set; }
        public bool ShowTrackInfo { get; set; }
        public bool ScrollLongTitles { get; set; }
        public bool ShowOnTrackChange { get; set; }
        public OverlayIconMode IconMode { get; set; }
        public OverlayRevealMode PlaybackControlsMode { get; set; }
        public bool ShowExtraControls { get; set; }
        public OverlayRevealMode SongProgressMode { get; set; }
        public bool UseCoverColor { get; set; }
        public AppFont UiFont { get; set; }
        public Color Accent { get; set; }
        public int OsdScalePercent { get; set; }
        public int AutoHideMs { get; set; }
        public int AudioSensitivityPercent { get; set; }
        public OverlayBackgroundMode BackgroundMode { get; set; }
        public int OverlayOpacityPercent { get; set; }
        public FullscreenStage FullscreenMode { get; set; }
        public FullscreenBackgroundMode FullscreenBackground { get; set; }
        public int FullscreenBgOpacityPercent { get; set; }
        public bool IdleFullscreenEnabled { get; set; }
        public int IdleFullscreenMinutes { get; set; }
        public string LastNotifiedUpdateTag { get; set; }
        public string Language { get; set; }
        public bool HasCustomPosition { get; set; }
        public int CardX { get; set; }
        public int CardY { get; set; }
        public bool HasFlyoutPosition { get; set; }
        public int FlyoutX { get; set; }
        public int FlyoutY { get; set; }
        public List<KeyBinding> Bindings { get; set; }

        public AppSettings()
        {
            MainHold = HoldKind.Ctrl;
            StepPercent = 5;
            MouseWheelEnabled = false;
            PauseAtZero = false;
            CustomPresetsEnabled = false;
            PresetPercents = new int[] { 25, 50, 75, 100 };
            ShowOsd = true;
            AlwaysShowOverlay = false;
            ClickThroughOverlay = false;
            ClickThroughAllowControls = false;
            ShowTrackInfo = true;
            ScrollLongTitles = false;
            ShowOnTrackChange = true;
            IconMode = OverlayIconMode.AlbumCover;
            PlaybackControlsMode = OverlayRevealMode.Hover;
            ShowExtraControls = true;
            SongProgressMode = OverlayRevealMode.Hover;
            UseCoverColor = true;
            UiFont = AppFont.SpaceGrotesk;
            Accent = DefaultAccent;
            OsdScalePercent = 100;
            AutoHideMs = 1600;
            AudioSensitivityPercent = 150;
            BackgroundMode = OverlayBackgroundMode.Glass;
            OverlayOpacityPercent = 75;
            FullscreenMode = FullscreenStage.Cover;
            FullscreenBackground = FullscreenBackgroundMode.Atmospheric;
            FullscreenBgOpacityPercent = 70;
            IdleFullscreenEnabled = false;
            IdleFullscreenMinutes = 5;
            LastNotifiedUpdateTag = "";
            Language = Lang.DetectDefault();
            HasCustomPosition = false;
            CardX = 0;
            CardY = 0;
            HasFlyoutPosition = false;
            FlyoutX = 0;
            FlyoutY = 0;
            Bindings = SpotifyVolumeKnob.Bindings.CreateDefaults();
        }

        public int GetPresetPercent(ActionKind action)
        {
            int idx = PresetIndex(action);
            if (idx < 0) return 25;
            if (!CustomPresetsEnabled || PresetPercents == null || PresetPercents.Length < 4)
            {
                return (idx + 1) * 25;
            }
            return Gfx.Clamp(PresetPercents[idx], 0, 100);
        }

        public void SetPresetPercent(int index, int value)
        {
            if (PresetPercents == null || PresetPercents.Length < 4)
            {
                PresetPercents = new int[] { 25, 50, 75, 100 };
            }
            if (index >= 0 && index < 4)
            {
                PresetPercents[index] = Gfx.Clamp(value, 0, 100);
            }
        }

        public static int PresetIndex(ActionKind action)
        {
            switch (action)
            {
                case ActionKind.Preset25: return 0;
                case ActionKind.Preset50: return 1;
                case ActionKind.Preset75: return 2;
                case ActionKind.Preset100: return 3;
                default: return -1;
            }
        }

        public static ActionKind PresetActionAt(int index)
        {
            switch (index)
            {
                case 0: return ActionKind.Preset25;
                case 1: return ActionKind.Preset50;
                case 2: return ActionKind.Preset75;
                default: return ActionKind.Preset100;
            }
        }

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static string GetExeDir()
        {
            try
            {
                string dir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!string.IsNullOrEmpty(dir)) return dir;
            }
            catch { }
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        private static string GetLegacyAppDataSettingsPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, LegacyAppName), "settings.ini");
        }

        private static string GetLegacySpotiDialSettingsPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, LegacyGlobalDirName), "settings.ini");
        }

        private static string GetAppDataSettingsPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, GlobalDirName), "settings.ini");
        }

        internal static string GetRestartSnapshotPath()
        {
            return Path.Combine(Path.GetTempPath(), "Audial_restart_settings.ini");
        }

        private static string GetSettingsPath()
        {
            // Global shared location (%AppData%\Audial\settings.ini) so every exe copy/version
            // shares the exact same settings and zero files clutter the executable folder.
            return GetAppDataSettingsPath();
        }

        public static AppSettings Load(float dpiScale)
        {
            return LoadFromPath(dpiScale, null);
        }

        internal static AppSettings LoadWithRecovery(float dpiScale, bool justUpdated)
        {
            string snapshot = GetRestartSnapshotPath();
            string legacySnapshot = Path.Combine(Path.GetTempPath(), "SpotiDial_restart_settings.ini");
            string primary = GetSettingsPath();
            string chosen = primary;

            if (!HasUsableSettingsFile(chosen))
            {
                string bak = primary + ".bak";
                string legacySpotiDial = GetLegacySpotiDialSettingsPath();
                string legacyAppData = GetLegacyAppDataSettingsPath();
                string legacyPortable = Path.Combine(GetExeDir(), "settings.ini");

                if (justUpdated && HasUsableSettingsFile(snapshot)) chosen = snapshot;
                else if (justUpdated && HasUsableSettingsFile(legacySnapshot)) chosen = legacySnapshot;
                else if (HasUsableSettingsFile(bak)) chosen = bak;
                else if (HasUsableSettingsFile(legacySpotiDial)) chosen = legacySpotiDial;
                else if (HasUsableSettingsFile(legacyPortable) && HasUsableSettingsFile(legacyAppData))
                {
                    chosen = (File.GetLastWriteTimeUtc(legacyPortable) >= File.GetLastWriteTimeUtc(legacyAppData))
                        ? legacyPortable : legacyAppData;
                }
                else if (HasUsableSettingsFile(legacyPortable)) chosen = legacyPortable;
                else if (HasUsableSettingsFile(legacyAppData)) chosen = legacyAppData;
            }

            AppSettings loaded = LoadFromPath(dpiScale, chosen);

            // Persist immediately into %AppData%\Audial\settings.ini if migrated/recovered
            if (!string.Equals(chosen, primary, StringComparison.OrdinalIgnoreCase) && HasUsableSettingsFile(chosen))
            {
                loaded.Save();
            }

            if (File.Exists(snapshot))
            {
                try { File.Delete(snapshot); } catch { }
            }
            if (File.Exists(legacySnapshot))
            {
                try { File.Delete(legacySnapshot); } catch { }
            }

            // Migrate legacy Windows startup entry ("SpotifyVolumeKnob" -> "Audial") transparently
            if (IsStartupEnabled())
            {
                SetStartupEnabled(true);
            }

            return loaded;
        }

        internal static bool HasUsableSettingsFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                FileInfo fi = new FileInfo(path);
                return fi.Length >= 20;
            }
            catch
            {
                return false;
            }
        }

        public void SaveRestartSnapshot()
        {
            try
            {
                string snap = GetRestartSnapshotPath();
                WriteAtomic(snap, BuildIniText(), false);
            }
            catch { }
        }

        private static AppSettings LoadFromPath(float dpiScale, string overridePath)
        {
            AppSettings s = new AppSettings();
            string path = string.IsNullOrEmpty(overridePath) ? GetSettingsPath() : overridePath;
            if (!File.Exists(path))
            {
                return s;
            }

            bool hasBindingSection = false;
            List<KeyBinding> loadedBindings = new List<KeyBinding>();
            bool hasLegacyPos = false;
            int legacyX = 0, legacyY = 0;
            bool hasCardPos = false;

            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim().TrimStart('\uFEFF');
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim().TrimStart('\uFEFF');
                    string val = line.Substring(eq + 1).Trim();
                    int iv;
                    bool bv;

                    switch (key.ToLowerInvariant())
                    {
                        case "hotkey":
                        case "mainhold":
                            {
                                HoldKind h;
                                if (Enum.TryParse<HoldKind>(val, true, out h) && Array.IndexOf(SpotifyVolumeKnob.Bindings.MainHoldChoices, h) >= 0)
                                    s.MainHold = h;
                                break;
                            }
                        case "steppercent":
                            if (int.TryParse(val, out iv) && iv >= 1 && iv <= 50) s.StepPercent = iv;
                            break;
                        case "mousewheelenabled":
                            if (bool.TryParse(val, out bv)) s.MouseWheelEnabled = bv;
                            break;
                        case "pauseatzero":
                            if (bool.TryParse(val, out bv)) s.PauseAtZero = bv;
                            break;
                        case "custompresetsenabled":
                            if (bool.TryParse(val, out bv)) s.CustomPresetsEnabled = bv;
                            break;
                        case "presetvalues":
                            {
                                string[] parts = val.Split(',');
                                for (int p = 0; p < 4 && p < parts.Length; p++)
                                {
                                    int pv;
                                    if (int.TryParse(parts[p].Trim(), out pv)) s.SetPresetPercent(p, pv);
                                }
                                break;
                            }
                        case "showosd":
                            if (bool.TryParse(val, out bv)) s.ShowOsd = bv;
                            break;
                        case "alwaysshowoverlay":
                            if (bool.TryParse(val, out bv)) s.AlwaysShowOverlay = bv;
                            break;
                        case "clickthroughoverlay":
                            if (bool.TryParse(val, out bv)) s.ClickThroughOverlay = bv;
                            break;
                        case "clickthroughallowcontrols":
                            if (bool.TryParse(val, out bv)) s.ClickThroughAllowControls = bv;
                            break;
                        case "showtrackinfo":
                            if (bool.TryParse(val, out bv)) s.ShowTrackInfo = bv;
                            break;
                        case "scrolllongtitles":
                            if (bool.TryParse(val, out bv)) s.ScrollLongTitles = bv;
                            break;
                        case "showontrackchange":
                            if (bool.TryParse(val, out bv)) s.ShowOnTrackChange = bv;
                            break;
                        case "iconmode":
                            {
                                OverlayIconMode im;
                                if (Enum.TryParse<OverlayIconMode>(val, true, out im)) s.IconMode = im;
                                break;
                            }
                        case "playbackcontrolsmode":
                            {
                                OverlayRevealMode rm;
                                if (Enum.TryParse<OverlayRevealMode>(val, true, out rm)) s.PlaybackControlsMode = rm;
                                break;
                            }
                        case "showextracontrols":
                            if (bool.TryParse(val, out bv)) s.ShowExtraControls = bv;
                            break;
                        case "songprogressmode":
                            {
                                OverlayRevealMode rm;
                                if (Enum.TryParse<OverlayRevealMode>(val, true, out rm)) s.SongProgressMode = rm;
                                break;
                            }
                        case "usecovercolor":
                            if (bool.TryParse(val, out bv)) s.UseCoverColor = bv;
                            break;
                        case "font":
                            {
                                AppFont af;
                                if (Enum.TryParse<AppFont>(val, true, out af)) s.UiFont = af;
                                break;
                            }
                        case "accent":
                            {
                                int argb;
                                if (int.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out argb))
                                    s.Accent = Color.FromArgb(255, Color.FromArgb(argb));
                                break;
                            }
                        case "osdscale":
                            if (int.TryParse(val, out iv) && iv >= 70 && iv <= 160) s.OsdScalePercent = iv;
                            break;
                        case "autohidems":
                            if (int.TryParse(val, out iv) && iv >= 300 && iv <= 10000) s.AutoHideMs = iv;
                            break;
                        case "audiosensitivity":
                            if (int.TryParse(val, out iv) && iv >= 50 && iv <= 300) s.AudioSensitivityPercent = iv;
                            break;
                        case "overlaybackgroundmode":
                            {
                                OverlayBackgroundMode bm;
                                if (Enum.TryParse<OverlayBackgroundMode>(val, true, out bm)) s.BackgroundMode = bm;
                                break;
                            }
                        case "overlayopacity":
                            if (int.TryParse(val, out iv) && iv >= 0 && iv <= 100) s.OverlayOpacityPercent = iv;
                            break;
                        case "fullscreenmode":
                            {
                                FullscreenStage fs;
                                if (Enum.TryParse<FullscreenStage>(val, true, out fs)) s.FullscreenMode = fs;
                                break;
                            }
                        case "fullscreenbackground":
                            {
                                FullscreenBackgroundMode fbg;
                                if (Enum.TryParse<FullscreenBackgroundMode>(val, true, out fbg)) s.FullscreenBackground = fbg;
                                break;
                            }
                        case "fullscreenbgopacity":
                            if (int.TryParse(val, out iv) && iv >= 15 && iv <= 100) s.FullscreenBgOpacityPercent = iv;
                            break;
                        case "idlefullscreen":
                            if (bool.TryParse(val, out bv)) s.IdleFullscreenEnabled = bv;
                            else s.IdleFullscreenEnabled = (val == "1");
                            break;
                        case "idlefullscreenminutes":
                            if (int.TryParse(val, out iv) && iv >= 1 && iv <= 30) s.IdleFullscreenMinutes = iv;
                            break;
                        case "lastnotifiedupdatetag":
                            s.LastNotifiedUpdateTag = val ?? "";
                            break;
                        case "language":
                            s.Language = val == "de" ? "de" : "en";
                            break;
                        case "hascustomposition":
                            if (bool.TryParse(val, out bv)) s.HasCustomPosition = bv;
                            break;
                        case "cardx":
                            if (int.TryParse(val, out iv)) { s.CardX = iv; hasCardPos = true; }
                            break;
                        case "cardy":
                            if (int.TryParse(val, out iv)) { s.CardY = iv; hasCardPos = true; }
                            break;
                        case "hasflyoutposition":
                            if (bool.TryParse(val, out bv)) s.HasFlyoutPosition = bv;
                            break;
                        case "flyoutx":
                            if (int.TryParse(val, out iv)) s.FlyoutX = iv;
                            break;
                        case "flyouty":
                            if (int.TryParse(val, out iv)) s.FlyoutY = iv;
                            break;
                        case "osdx":
                            if (int.TryParse(val, out iv)) { legacyX = iv; hasLegacyPos = true; }
                            break;
                        case "osdy":
                            if (int.TryParse(val, out iv)) { legacyY = iv; hasLegacyPos = true; }
                            break;
                        case "bindingsversion":
                            hasBindingSection = true;
                            break;
                        case "binding":
                            {
                                KeyBinding b = KeyBinding.TryParse(val);
                                if (b != null) loadedBindings.Add(b);
                                break;
                            }
                    }
                }
            }
            catch { }

            // Migrate positions saved by v1.1 (window anchor in unscaled pixels incl. 22px shadow margin)
            if (!hasCardPos && hasLegacyPos)
            {
                s.CardX = (int)Math.Round((legacyX + 22) * dpiScale);
                s.CardY = (int)Math.Round((legacyY + 22) * dpiScale);
            }

            if (hasBindingSection)
            {
                s.Bindings = loadedBindings;
            }

            return s;
        }

        private string BuildIniText()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("MainHold=" + MainHold.ToString());
            sb.AppendLine("StepPercent=" + StepPercent.ToString());
            sb.AppendLine("MouseWheelEnabled=" + MouseWheelEnabled.ToString());
            sb.AppendLine("PauseAtZero=" + PauseAtZero.ToString());
            sb.AppendLine("CustomPresetsEnabled=" + CustomPresetsEnabled.ToString());
            int[] pv = (PresetPercents != null && PresetPercents.Length >= 4) ? PresetPercents : new int[] { 25, 50, 75, 100 };
            sb.AppendLine("PresetValues=" + pv[0] + "," + pv[1] + "," + pv[2] + "," + pv[3]);
            sb.AppendLine("ShowOsd=" + ShowOsd.ToString());
            sb.AppendLine("AlwaysShowOverlay=" + AlwaysShowOverlay.ToString());
            sb.AppendLine("ClickThroughOverlay=" + ClickThroughOverlay.ToString());
            sb.AppendLine("ClickThroughAllowControls=" + ClickThroughAllowControls.ToString());
            sb.AppendLine("ShowTrackInfo=" + ShowTrackInfo.ToString());
            sb.AppendLine("ScrollLongTitles=" + ScrollLongTitles.ToString());
            sb.AppendLine("ShowOnTrackChange=" + ShowOnTrackChange.ToString());
            sb.AppendLine("IconMode=" + IconMode.ToString());
            sb.AppendLine("PlaybackControlsMode=" + PlaybackControlsMode.ToString());
            sb.AppendLine("ShowExtraControls=" + ShowExtraControls.ToString());
            sb.AppendLine("SongProgressMode=" + SongProgressMode.ToString());
            sb.AppendLine("UseCoverColor=" + UseCoverColor.ToString());
            sb.AppendLine("Font=" + UiFont.ToString());
            sb.AppendLine("Accent=" + (Accent.ToArgb() & 0xFFFFFF).ToString("X6"));
            sb.AppendLine("OsdScale=" + OsdScalePercent.ToString());
            sb.AppendLine("AutoHideMs=" + AutoHideMs.ToString());
            sb.AppendLine("AudioSensitivity=" + AudioSensitivityPercent.ToString());
            sb.AppendLine("OverlayBackgroundMode=" + BackgroundMode.ToString());
            sb.AppendLine("OverlayOpacity=" + OverlayOpacityPercent.ToString());
            sb.AppendLine("FullscreenMode=" + FullscreenMode.ToString());
            sb.AppendLine("FullscreenBackground=" + FullscreenBackground.ToString());
            sb.AppendLine("FullscreenBgOpacity=" + FullscreenBgOpacityPercent.ToString());
            sb.AppendLine("IdleFullscreen=" + IdleFullscreenEnabled.ToString());
            sb.AppendLine("IdleFullscreenMinutes=" + IdleFullscreenMinutes.ToString());
            if (!string.IsNullOrEmpty(LastNotifiedUpdateTag)) sb.AppendLine("LastNotifiedUpdateTag=" + LastNotifiedUpdateTag);
            sb.AppendLine("Language=" + Language);
            sb.AppendLine("HasCustomPosition=" + HasCustomPosition.ToString());
            sb.AppendLine("CardX=" + CardX.ToString());
            sb.AppendLine("CardY=" + CardY.ToString());
            sb.AppendLine("HasFlyoutPosition=" + HasFlyoutPosition.ToString());
            sb.AppendLine("FlyoutX=" + FlyoutX.ToString());
            sb.AppendLine("FlyoutY=" + FlyoutY.ToString());
            sb.AppendLine("BindingsVersion=2");
            for (int i = 0; i < Bindings.Count; i++)
            {
                sb.AppendLine("Binding=" + Bindings[i].Serialize());
            }
            return sb.ToString();
        }

        private static void WriteAtomic(string path, string content, bool keepBackup)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            if (File.Exists(path))
            {
                if (keepBackup)
                {
                    try { File.Copy(path, path + ".bak", true); } catch { }
                }
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }

        public void Save()
        {
            string text = BuildIniText();
            try
            {
                WriteAtomic(GetSettingsPath(), text, true);
            }
            catch { }
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    return key.GetValue(AppName) != null || key.GetValue(LegacyAppName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetStartupEnabled(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    if (key.GetValue(LegacyAppName) != null)
                    {
                        key.DeleteValue(LegacyAppName, false);
                    }
                    if (enabled)
                    {
                        key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                    }
                    else if (key.GetValue(AppName) != null)
                    {
                        key.DeleteValue(AppName, false);
                    }
                }
            }
            catch { }
        }
    }
}
