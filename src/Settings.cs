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
        Waveform
    }

    public sealed class AppSettings
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "SpotifyVolumeKnob";
        public static readonly Color DefaultAccent = Color.FromArgb(255, 30, 215, 96);

        public HoldKind MainHold { get; set; }
        public int StepPercent { get; set; }
        public bool MouseWheelEnabled { get; set; }
        public bool PauseAtZero { get; set; }
        public bool ShowOsd { get; set; }
        public bool ShowTrackInfo { get; set; }
        public bool ShowOnTrackChange { get; set; }
        public OverlayIconMode IconMode { get; set; }
        public bool UseCoverColor { get; set; }
        public Color Accent { get; set; }
        public int OsdScalePercent { get; set; }
        public int AutoHideMs { get; set; }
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
            ShowOsd = true;
            ShowTrackInfo = true;
            ShowOnTrackChange = true;
            IconMode = OverlayIconMode.AlbumCover;
            UseCoverColor = true;
            Accent = DefaultAccent;
            OsdScalePercent = 100;
            AutoHideMs = 1600;
            Language = Lang.DetectDefault();
            HasCustomPosition = false;
            CardX = 0;
            CardY = 0;
            HasFlyoutPosition = false;
            FlyoutX = 0;
            FlyoutY = 0;
            Bindings = SpotifyVolumeKnob.Bindings.CreateDefaults();
        }

        private static string GetSettingsPath()
        {
            // Portable mode: settings.ini lives right next to the executable
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string portablePath = Path.Combine(exeDir, "settings.ini");

            if (File.Exists(portablePath) || IsDirectoryWritable(exeDir))
            {
                return portablePath;
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, AppName), "settings.ini");
        }

        private static bool IsDirectoryWritable(string dirPath)
        {
            try
            {
                string testFile = Path.Combine(dirPath, ".svk_write_test_" + Guid.NewGuid().ToString("N") + ".tmp");
                using (FileStream fs = File.Create(testFile, 1, FileOptions.DeleteOnClose))
                {
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static AppSettings Load(float dpiScale)
        {
            AppSettings s = new AppSettings();
            string path = GetSettingsPath();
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
                    string line = lines[i].Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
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
                            if (int.TryParse(val, out iv) && iv >= 1 && iv <= 25) s.StepPercent = iv;
                            break;
                        case "mousewheelenabled":
                            if (bool.TryParse(val, out bv)) s.MouseWheelEnabled = bv;
                            break;
                        case "pauseatzero":
                            if (bool.TryParse(val, out bv)) s.PauseAtZero = bv;
                            break;
                        case "showosd":
                            if (bool.TryParse(val, out bv)) s.ShowOsd = bv;
                            break;
                        case "showtrackinfo":
                            if (bool.TryParse(val, out bv)) s.ShowTrackInfo = bv;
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
                        case "usecovercolor":
                            if (bool.TryParse(val, out bv)) s.UseCoverColor = bv;
                            break;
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

        public void Save()
        {
            try
            {
                string path = GetSettingsPath();
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                StringBuilder sb = new StringBuilder();
                sb.AppendLine("MainHold=" + MainHold.ToString());
                sb.AppendLine("StepPercent=" + StepPercent.ToString());
                sb.AppendLine("MouseWheelEnabled=" + MouseWheelEnabled.ToString());
                sb.AppendLine("PauseAtZero=" + PauseAtZero.ToString());
                sb.AppendLine("ShowOsd=" + ShowOsd.ToString());
                sb.AppendLine("ShowTrackInfo=" + ShowTrackInfo.ToString());
                sb.AppendLine("ShowOnTrackChange=" + ShowOnTrackChange.ToString());
                sb.AppendLine("IconMode=" + IconMode.ToString());
                sb.AppendLine("UseCoverColor=" + UseCoverColor.ToString());
                sb.AppendLine("Accent=" + (Accent.ToArgb() & 0xFFFFFF).ToString("X6"));
                sb.AppendLine("OsdScale=" + OsdScalePercent.ToString());
                sb.AppendLine("AutoHideMs=" + AutoHideMs.ToString());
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

                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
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
                    return key.GetValue(AppName) != null;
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
